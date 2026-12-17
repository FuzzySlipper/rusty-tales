#!/usr/bin/env python3
"""
Lightweight HTTP decision server for Porter (NVIDIA-Nemotron-3.5-Decision-8B-BF16 + LoRA).

Exposes:
  GET  /health -> {"ok": true, "model": ..., "lora": ..., "vram_gb": ..., "requests": N}
  POST /decide -> {"state": str, "question": str, "instructions": str, "criteria": {id: desc}}
                  => {"ok": true, "choice": id, "confidence": float, "probs": {id: float}, "latency_ms": float}
"""
from __future__ import annotations

import argparse
import json
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any

import torch
import torch.nn.functional as F
from peft import PeftModel
from transformers import AutoModel, AutoTokenizer


class PorterEngine:
    def __init__(self, model_id: str, lora_dir: str | None) -> None:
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
        return round(torch.cuda.memory_allocated() / 1e9, 2)

    @torch.no_grad()
    def decide(self, state: str, question: str, instructions: str, criteria: dict[str, str]) -> dict[str, Any]:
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
        with self.lock:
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


def make_handler(engine: PorterEngine):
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
            if self.path == "/health":
                self._send_json(
                    200,
                    {
                        "ok": True,
                        "model": engine.model_id,
                        "lora": engine.lora_dir,
                        "vram_gb": engine.vram_gb(),
                        "load_sec": engine.load_sec,
                        "requests": engine.requests,
                    },
                )
                return
            self._send_json(404, {"ok": False, "error": "not found"})

        def do_POST(self) -> None:
            if self.path != "/decide":
                self._send_json(404, {"ok": False, "error": "not found"})
                return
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

    return Handler


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", default="nvidia/NVIDIA-Nemotron-3.5-Decision-8B-BF16")
    ap.add_argument("--lora", default="/workspace/tales-train/porter-nemotron-v1/best-lora")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=8000)
    args = ap.parse_args()

    print(f"[porter-server] loading {args.model} (lora={args.lora or 'none'})...", flush=True)
    engine = PorterEngine(args.model, args.lora.strip() or None)
    print(
        f"[porter-server] ready in {engine.load_sec}s on http://{args.host}:{args.port} (VRAM={engine.vram_gb()}GB)",
        flush=True,
    )
    server = ThreadingHTTPServer((args.host, args.port), make_handler(engine))
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
