#!/usr/bin/env python3
"""
Lightweight HTTP decision server for Porter:
  1) HF Nemotron Decision mode (default): NVIDIA-Nemotron-3.5-Decision-8B-BF16 + LoRA
  2) OpenAI/GGUF mode (--openai-url): fronts Lemonade/llama.cpp Porter-Mini-1.7B (zero torch needed!)

Exposes:
  GET  /health -> {"ok": true, "model": ..., "lora": ..., "vram_gb": ..., "requests": N}
  POST /decide -> {"state": str, "question": str, "instructions": str, "criteria": {id: desc}}
                  => {"ok": true, "choice": id, "confidence": float, "probs": {id: float}, "latency_ms": float}
"""
from __future__ import annotations

import argparse
import json
import math
import re
import threading
import time
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any

PORTER_MINI_SYSTEM = (
    "You are Porter-Mini, the Rusty Tales fast tactical RPG decision model.\n"
    'Given [GAME STATE], [DECISION], and numbered [OPTIONS], output ONLY ONE compact JSON object with the chosen option ID: {"choice":"<exact option_id>"}'
)


class OpenAiPorterEngine:
    def __init__(self, openai_url: str, model_id: str) -> None:
        self.openai_url = openai_url.rstrip("/")
        self.endpoint = (
            self.openai_url if self.openai_url.endswith("/chat/completions") else f"{self.openai_url}/chat/completions"
        )
        self.model_id = model_id
        self.lora_dir = None
        self.load_sec = 0.0
        self.requests = 0
        self.lock = threading.Lock()

    def vram_gb(self) -> float:
        return 0.0

    def decide(self, state: str, question: str, instructions: str, criteria: dict[str, str]) -> dict[str, Any]:
        if not criteria:
            raise ValueError("criteria must be a non-empty object")
        keys = list(criteria.keys())
        if len(keys) == 1:
            return {"ok": True, "choice": keys[0], "confidence": 1.0, "probs": {keys[0]: 1.0}, "latency_ms": 0.0}

        options = "\n".join(f"- {k}: {v}" for k, v in criteria.items())
        payload = {
            "model": self.model_id,
            "temperature": 0.0,
            "max_tokens": 24,
            "logprobs": True,
            "top_logprobs": 5,
            "chat_template_kwargs": {"enable_thinking": False},
            "messages": [
                {"role": "system", "content": PORTER_MINI_SYSTEM},
                {
                    "role": "user",
                    "content": f"{state}\n\n[DECISION: {question}]\n{instructions}\n\n[OPTIONS]\n{options}\n[/OPTIONS]",
                },
            ],
        }
        t0 = time.perf_counter()
        req = urllib.request.Request(
            self.endpoint,
            data=json.dumps(payload).encode("utf-8"),
            headers={"Content-Type": "application/json"},
        )
        with urllib.request.urlopen(req, timeout=30) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        dt_ms = round((time.perf_counter() - t0) * 1000.0, 1)
        with self.lock:
            self.requests += 1

        ch = (data.get("choices") or [{}])[0]
        content = str((ch.get("message") or {}).get("content") or "").strip()
        choice = ""
        try:
            obj = json.loads(content)
            if isinstance(obj, dict) and isinstance(obj.get("choice"), str):
                choice = obj["choice"].strip()
        except Exception:
            m = re.search(r'"choice"\s*:\s*"([^"]+)"', content)
            if m:
                choice = m.group(1).strip()

        valid = choice in criteria
        final_choice = choice if valid else keys[0]
        conf = 0.65 if valid else 0.0
        lp_items = ((ch.get("logprobs") or {}).get("content")) or []
        if valid and isinstance(lp_items, list):
            prefix = ""
            sum_lp = 0.0
            tok_n = 0
            v_start = content.find(f'"{choice}"')
            i_start = v_start + 1 if v_start >= 0 else -1
            i_end = i_start + len(choice) if i_start >= 0 else -1
            for it in lp_items:
                tok = str(it.get("token") or "")
                lp = it.get("logprob")
                ts = len(prefix)
                te = ts + len(tok)
                prefix += tok
                if i_start >= 0 and isinstance(lp, (int, float)) and tok and te > i_start and ts < i_end:
                    sum_lp += float(lp)
                    tok_n += 1
            if tok_n > 0:
                conf = max(0.0, min(1.0, math.exp(sum_lp)))

        return {
            "ok": True,
            "choice": final_choice,
            "confidence": round(conf, 4),
            "probs": {final_choice: round(conf, 4)},
            "latency_ms": dt_ms,
        }


class PorterEngine:
    def __init__(self, model_id: str, lora_dir: str | None) -> None:
        import torch
        from peft import PeftModel
        from transformers import AutoModel, AutoTokenizer

        self._torch = torch
        t0 = time.perf_counter()
        self.model_id = model_id
        self.lora_dir = lora_dir or None
        self.device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        self.lock = threading.Lock()
        self.requests = 0

        self.tokenizer = AutoTokenizer.from_pretrained(model_id, trust_remote_code=True)
        self.base_model = AutoModel.from_pretrained(
            model_id,
            trust_remote_code=True,
            dtype=torch.bfloat16 if self.device.type == "cuda" else torch.float32,
        ).to(self.device)
        if self.lora_dir:
            self.model = PeftModel.from_pretrained(self.base_model, self.lora_dir).to(self.device)
        else:
            self.model = self.base_model
        self.model.eval()
        self.load_sec = round(time.perf_counter() - t0, 1)

    def vram_gb(self) -> float:
        if self.device.type != "cuda":
            return 0.0
        return round(self._torch.cuda.memory_allocated() / 1e9, 2)

    def decide(self, state: str, question: str, instructions: str, criteria: dict[str, str]) -> dict[str, Any]:
        torch = self._torch
        import torch.nn.functional as F

        if not criteria:
            raise ValueError("criteria must be a non-empty object")
        keys = list(criteria.keys())
        if len(keys) == 1:
            return {
                "ok": True,
                "choice": keys[0],
                "confidence": 1.0,
                "probs": {keys[0]: 1.0},
                "latency_ms": 0.0,
            }

        req = {
            "state": state,
            "questions": {
                question: {
                    "type": "choice",
                    "instructions": instructions,
                    "criteria": criteria,
                }
            },
        }
        with self.lock, torch.no_grad():
            t0 = time.perf_counter()
            batches = self.base_model.prepare_decisions(req, tokenizer=self.tokenizer)
            m_inputs = {
                k: (v.to(self.device) if isinstance(v, torch.Tensor) else v)
                for k, v in batches[0].model_inputs.items()
            }
            logits = self.model(**m_inputs).float()
            probs = F.softmax(logits, dim=-1).cpu().tolist()
            best_idx = int(torch.argmax(logits).item())
            dt_ms = round((time.perf_counter() - t0) * 1000.0, 1)
            self.requests += 1

        return {
            "ok": True,
            "choice": keys[best_idx],
            "confidence": round(float(probs[best_idx]), 4),
            "probs": {k: round(float(p), 4) for k, p in zip(keys, probs)},
            "latency_ms": dt_ms,
        }


def parse_openai_porter_messages(messages: list[dict[str, Any]]) -> tuple[str, str, str, dict[str, str]]:
    """Parse buildPorterOpenAiMessages() user prompt back into (state, question, instructions, criteria)."""
    user_text = ""
    for m in reversed(messages):
        if isinstance(m, dict) and m.get("role") == "user":
            user_text = str(m.get("content") or "")
            break
    if not user_text:
        raise ValueError("missing user message")

    m_dec = re.search(r"\[DECISION:\s*([^\]]+)\]\s*\n(.*?)\n\s*\[OPTIONS\]\s*\n(.*?)\n\s*\[/OPTIONS\]", user_text, re.DOTALL)
    if not m_dec:
        raise ValueError("user message is not a Porter [DECISION]/[OPTIONS] prompt")

    state = user_text[: m_dec.start()].strip()
    question = m_dec.group(1).strip() or "action"
    instructions = m_dec.group(2).strip() or "Select the best option."
    criteria: dict[str, str] = {}
    for line in m_dec.group(3).splitlines():
        s = line.strip()
        if not s:
            continue
        m_opt = re.match(r"^-\s*([^:\s]+)\s*:\s*(.*)$", s)
        if m_opt:
            criteria[m_opt.group(1).strip()] = m_opt.group(2).strip()
    if not criteria:
        raise ValueError("no options parsed from [OPTIONS] block")
    return state, question, instructions, criteria


def make_handler(engine: PorterEngine | OpenAiPorterEngine, serve_models: list[str]):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args: Any) -> None:
            return  # quiet per-request spam; summary logged selectively

        def _send_json(self, code: int, payload: dict[str, Any]) -> None:
            raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self) -> None:
            if self.path in ("/health", "/v1/health"):
                self._send_json(
                    200,
                    {
                        "ok": True,
                        "model": engine.model_id,
                        "lora": engine.lora_dir,
                        "vram_gb": engine.vram_gb(),
                        "load_sec": engine.load_sec,
                        "requests": engine.requests,
                        "serve_models": serve_models,
                    },
                )
                return
            if self.path in ("/v1/models", "/api/v1/models"):
                self._send_json(
                    200,
                    {
                        "object": "list",
                        "data": [
                            {"id": mid, "object": "model", "owned_by": "porter-teacher"}
                            for mid in serve_models
                        ],
                    },
                )
                return
            self._send_json(404, {"ok": False, "error": "not found"})

        def do_POST(self) -> None:
            if self.path == "/decide":
                try:
                    length = int(self.headers.get("Content-Length", "0"))
                    body = json.loads(self.rfile.read(length).decode("utf-8"))
                    state = str(body.get("state") or "")
                    question = str(body.get("question") or "action")
                    instructions = str(body.get("instructions") or "Select the best option.")
                    criteria = body.get("criteria")
                    if not isinstance(criteria, dict) or not criteria:
                        self._send_json(400, {"ok": False, "error": "criteria must be a non-empty dict"})
                        return
                    res = engine.decide(state, question, instructions, {str(k): str(v) for k, v in criteria.items()})
                    self._send_json(200, res)
                except Exception as exc:
                    self._send_json(500, {"ok": False, "error": str(exc)})
                return

            if self.path in ("/v1/chat/completions", "/api/v1/chat/completions"):
                try:
                    length = int(self.headers.get("Content-Length", "0"))
                    body = json.loads(self.rfile.read(length).decode("utf-8"))
                    messages = body.get("messages")
                    if not isinstance(messages, list):
                        self._send_json(400, {"error": "messages must be a list"})
                        return
                    state, question, instructions, criteria = parse_openai_porter_messages(messages)
                    res = engine.decide(state, question, instructions, criteria)
                    choice = str(res["choice"])
                    conf = max(1e-9, min(1.0, float(res["confidence"])))
                    content = json.dumps({"choice": choice}, separators=(",", ":"))
                    self._send_json(
                        200,
                        {
                            "id": f"porter-teacher-{engine.requests}",
                            "object": "chat.completion",
                            "created": int(time.time()),
                            "model": str(body.get("model") or serve_models[0]),
                            "choices": [
                                {
                                    "index": 0,
                                    "message": {"role": "assistant", "content": content},
                                    "finish_reason": "stop",
                                    "logprobs": {
                                        "content": [
                                            {"token": '{"choice":"', "logprob": 0.0},
                                            {"token": choice, "logprob": round(math.log(conf), 6)},
                                            {"token": '"}', "logprob": 0.0},
                                        ]
                                    },
                                }
                            ],
                            "porter_teacher": {
                                "model": engine.model_id,
                                "lora": engine.lora_dir,
                                "probs": res.get("probs"),
                                "latency_ms": res.get("latency_ms"),
                            },
                        },
                    )
                except ValueError as exc:
                    self._send_json(400, {"error": str(exc)})
                except Exception as exc:
                    self._send_json(500, {"error": str(exc)})
                return

            self._send_json(404, {"ok": False, "error": "not found"})

    return Handler


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--openai-url", default="", help="Optional OpenAI/Lemonade base URL for GGUF Porter-Mini mode")
    ap.add_argument("--model", default="nvidia/NVIDIA-Nemotron-3.5-Decision-8B-BF16")
    ap.add_argument("--lora", default="/workspace/tales-train/porter-nemotron-v2/best-lora")
    ap.add_argument("--serve-models", default="porter-teacher,porter-accurate,porter-speedy")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=13310)
    args = ap.parse_args()

    serve_models = [s.strip() for s in args.serve_models.split(",") if s.strip()]
    if args.openai_url.strip():
        print(f"[porter-server] OpenAI/GGUF mode: model={args.model} url={args.openai_url}", flush=True)
        engine: PorterEngine | OpenAiPorterEngine = OpenAiPorterEngine(args.openai_url.strip(), args.model)
    else:
        print(f"[porter-server] loading {args.model} (lora={args.lora or 'none'})...", flush=True)
        engine = PorterEngine(args.model, args.lora.strip() or None)
    print(
        f"[porter-server] ready in {engine.load_sec}s on http://{args.host}:{args.port} "
        f"(VRAM={engine.vram_gb()}GB, models={serve_models})",
        flush=True,
    )
    server = ThreadingHTTPServer((args.host, args.port), make_handler(engine, serve_models))
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
