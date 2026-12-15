#!/usr/bin/env python3
"""
Zero-shot unseen-campaign evaluator for Model A (Tiny Semantic Input Router).

Runs greedy inference (`enable_thinking=False`, `do_sample=False`) over
`eval_unseen.jsonl` for an untuned or merged HF checkpoint (on GPU or CPU)
and reports:
  - Strict JSON validity rate
  - 3-way class accuracy & macro-F1 (command / clarify / unmapped_intent)
  - Exact command-sequence match & normalized command match (on gold command rows)
  - Per-campaign breakdown (e.g. u6-cover vs sample-crypt)
  - Median / P95 inference latency (ms/call)
"""

from __future__ import annotations

import argparse
import json
import re
import time
from collections import Counter
from pathlib import Path
from typing import Any


def parse_router_json(raw: str) -> dict[str, Any] | None:
    cleaned = re.sub(r"<think>[\s\S]*?</think>", "", raw, flags=re.IGNORECASE)
    cleaned = re.sub(r"^```(?:json)?\s*", "", cleaned.strip(), flags=re.IGNORECASE)
    cleaned = re.sub(r"\s*```\s*$", "", cleaned.strip(), flags=re.IGNORECASE).strip()
    s = cleaned.find("{")
    e = cleaned.rfind("}")
    if s < 0 or e <= s:
        return None
    try:
        obj = json.loads(cleaned[s : e + 1])
    except Exception:
        return None
    if not isinstance(obj, dict):
        return None
    kind = obj.get("kind")
    if kind == "command":
        cmds = obj.get("cmds")
        if not isinstance(cmds, list) or not cmds or not all(isinstance(c, str) and c.strip() for c in cmds):
            return None
        return {"kind": "command", "cmds": [re.sub(r"\s+", " ", c.strip()) for c in cmds]}
    if kind == "clarify":
        msg = obj.get("msg")
        if not isinstance(msg, str) or not msg.strip():
            return None
        return {"kind": "clarify", "msg": msg.strip()}
    if kind == "unmapped_intent":
        verb = obj.get("verb")
        reason = obj.get("reason")
        if not isinstance(verb, str) or not verb.strip() or not isinstance(reason, str) or not reason.strip():
            return None
        return {
            "kind": "unmapped_intent",
            "verb": verb.strip().lower(),
            "item": obj.get("item"),
            "target": obj.get("target"),
            "reason": reason.strip(),
        }
    return None


def norm_cmds(cmds: list[str]) -> list[str]:
    out = []
    for c in cmds:
        s = re.sub(r"\s+", " ", c.strip().lower())
        # Normalize common Tales verb aliases
        s = re.sub(r"^(pickup|get|grab)\b", "take", s)
        s = re.sub(r"^(examine)\b", "look at", s)
        out.append(s)
    return out


def compute_macro_f1(y_true: list[str], y_pred: list[str], classes: list[str]) -> tuple[float, dict[str, dict[str, float]]]:
    per_cls: dict[str, dict[str, float]] = {}
    f1s: list[float] = []
    for c in classes:
        tp = sum(1 for t, p in zip(y_true, y_pred) if t == c and p == c)
        fp = sum(1 for t, p in zip(y_true, y_pred) if t != c and p == c)
        fn = sum(1 for t, p in zip(y_true, y_pred) if t == c and p != c)
        prec = tp / (tp + fp) if (tp + fp) else 0.0
        rec = tp / (tp + fn) if (tp + fn) else 0.0
        f1 = 2 * prec * rec / (prec + rec) if (prec + rec) else 0.0
        per_cls[c] = {"precision": round(prec, 4), "recall": round(rec, 4), "f1": round(f1, 4), "support": tp + fn}
        if (tp + fn) > 0:
            f1s.append(f1)
    return (round(sum(f1s) / len(f1s), 4) if f1s else 0.0), per_cls


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--model", required=True, help="HF model id or merged checkpoint path")
    p.add_argument("--eval", required=True, type=Path, help="Path to eval_unseen.jsonl")
    p.add_argument("--out", required=False, type=Path, default=None, help="Optional predictions JSONL")
    p.add_argument("--label", default="", help="Display label for report")
    p.add_argument("--max-new-tokens", type=int, default=96)
    p.add_argument("--limit", type=int, default=0, help="Optional cap on eval rows")
    args = p.parse_args()

    rows = [json.loads(line) for line in args.eval.read_text("utf-8").splitlines() if line.strip()]
    if args.limit > 0:
        rows = rows[: args.limit]

    import torch
    import transformers as _tf
    from transformers import AutoModelForCausalLM, AutoTokenizer

    tokenizer = AutoTokenizer.from_pretrained(args.model, trust_remote_code=False)
    if tokenizer.pad_token is None:
        tokenizer.pad_token = tokenizer.eos_token

    dtype = torch.bfloat16 if torch.cuda.is_available() and torch.cuda.is_bf16_supported() else torch.float16
    major_tf = int(str(_tf.__version__).split(".", 1)[0])
    dtype_kw = {"dtype": dtype} if major_tf >= 5 else {"torch_dtype": dtype}
    model = AutoModelForCausalLM.from_pretrained(args.model, **dtype_kw, device_map="auto")
    model.eval()

    try:
        tokenizer.apply_chat_template(
            [{"role": "user", "content": "hi"}],
            tokenize=False,
            add_generation_prompt=True,
            enable_thinking=False,
        )
        tmpl_kw = {"enable_thinking": False}
    except TypeError:
        tmpl_kw = {}

    y_true: list[str] = []
    y_pred: list[str] = []
    valid_json = 0
    cmd_gold_total = 0
    cmd_exact = 0
    cmd_norm_exact = 0
    cmd_first_verb_match = 0
    latencies_ms: list[float] = []
    confusion = Counter()
    by_campaign: dict[str, dict[str, int]] = {}
    preds_out: list[dict[str, Any]] = []

    with torch.inference_mode():
        for idx, row in enumerate(rows):
            msgs = row["messages"][:-1]
            gold = row["label"]
            prompt = tokenizer.apply_chat_template(msgs, tokenize=False, add_generation_prompt=True, **tmpl_kw)
            inputs = tokenizer(prompt, return_tensors="pt").to(model.device)

            t0 = time.perf_counter()
            out_ids = model.generate(
                **inputs,
                max_new_tokens=args.max_new_tokens,
                do_sample=False,
                pad_token_id=tokenizer.pad_token_id,
                eos_token_id=tokenizer.eos_token_id,
            )
            if torch.cuda.is_available():
                torch.cuda.synchronize()
            dt_ms = (time.perf_counter() - t0) * 1000.0
            latencies_ms.append(dt_ms)

            gen_ids = out_ids[0][inputs["input_ids"].shape[1] :]
            raw_text = tokenizer.decode(gen_ids, skip_special_tokens=True).strip()
            pred = parse_router_json(raw_text)

            gold_kind = gold["kind"]
            pred_kind = pred["kind"] if pred else "INVALID"
            y_true.append(gold_kind)
            y_pred.append(pred_kind)
            confusion[f"{gold_kind}->{pred_kind}"] += 1

            camp = str(row.get("campaign", "unknown"))
            cstats = by_campaign.setdefault(camp, {"n": 0, "valid": 0, "cls_ok": 0, "cmd_n": 0, "cmd_exact": 0})
            cstats["n"] += 1

            if pred is not None:
                valid_json += 1
                cstats["valid"] += 1
            if pred_kind == gold_kind:
                cstats["cls_ok"] += 1

            exact_hit = False
            if gold_kind == "command":
                cmd_gold_total += 1
                cstats["cmd_n"] += 1
                if pred and pred["kind"] == "command":
                    if pred["cmds"] == gold["cmds"]:
                        cmd_exact += 1
                        cstats["cmd_exact"] += 1
                        exact_hit = True
                    if norm_cmds(pred["cmds"]) == norm_cmds(gold["cmds"]):
                        cmd_norm_exact += 1
                    g0 = gold["cmds"][0].split()[0].lower()
                    p0 = pred["cmds"][0].split()[0].lower()
                    if g0 == p0:
                        cmd_first_verb_match += 1

            preds_out.append(
                {
                    "index": idx,
                    "campaign": camp,
                    "utterance": row.get("utterance"),
                    "gold": gold,
                    "pred": pred,
                    "raw": raw_text,
                    "exact_cmd": exact_hit,
                    "latency_ms": round(dt_ms, 1),
                }
            )

    classes = ["command", "clarify", "unmapped_intent"]
    macro_f1, per_cls = compute_macro_f1(y_true, y_pred, classes)
    latencies_ms.sort()
    p50_ms = latencies_ms[len(latencies_ms) // 2] if latencies_ms else 0.0
    p95_ms = latencies_ms[min(len(latencies_ms) - 1, int(len(latencies_ms) * 0.95))] if latencies_ms else 0.0

    report = {
        "label": args.label or args.model,
        "model": args.model,
        "n": len(rows),
        "json_valid_pct": round(100.0 * valid_json / max(1, len(rows)), 2),
        "class_acc_pct": round(100.0 * sum(1 for t, p in zip(y_true, y_pred) if t == p) / max(1, len(rows)), 2),
        "macro_f1": macro_f1,
        "per_class": per_cls,
        "cmd_gold_n": cmd_gold_total,
        "cmd_exact_pct": round(100.0 * cmd_exact / max(1, cmd_gold_total), 2),
        "cmd_norm_exact_pct": round(100.0 * cmd_norm_exact / max(1, cmd_gold_total), 2),
        "cmd_verb_match_pct": round(100.0 * cmd_first_verb_match / max(1, cmd_gold_total), 2),
        "latency_p50_ms": round(p50_ms, 1),
        "latency_p95_ms": round(p95_ms, 1),
        "confusion": dict(confusion),
        "by_campaign": by_campaign,
    }
    print(json.dumps(report, indent=2))
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text("\n".join(json.dumps(x) for x in preds_out) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
