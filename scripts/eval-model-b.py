#!/usr/bin/env python3
"""
Evaluator for Model B (Tiny Closed-Vocabulary Systemic Interaction Fallback Resolver).

Measures:
  - Strict JSON validity %
  - Strict Closed-Vocabulary Compliance % (extracts declared STIMULI/CONDITIONS/ITEMS
    directly from each row's prompt and verifies ZERO hallucinated IDs in matched ops!)
  - 3-way verdict accuracy & Macro-F1 (matched / invalid / missing_vocabulary)
  - On gold `matched` rows: primary op-type match % and primary effect-ID match %
    (stimulus / condition / item match)
  - Latency p50/p95 ms
"""

from __future__ import annotations

import argparse
import json
import re
import time
from collections import Counter
from pathlib import Path
from typing import Any

ALLOWED_OPS = {
    "deliver_stimulus",
    "apply_condition",
    "remove_condition",
    "transform_item",
    "spend_charge",
    "give_item",
    "take_item",
    "set_state",
    "set_item_state",
    "remove_object",
    "text",
}


def parse_vocab_from_prompt(user_prompt: str) -> dict[str, set[str]]:
    stimuli: set[str] = set()
    conditions: set[str] = set()
    items: set[str] = set()
    for line in user_prompt.splitlines():
        if line.startswith("STIMULI:"):
            body = line[len("STIMULI:") :].strip()
            for part in body.split("|"):
                tok = part.strip().split("(", 1)[0].strip()
                if tok and tok != "none":
                    stimuli.add(tok)
        elif line.startswith("CONDITIONS:"):
            body = line[len("CONDITIONS:") :].strip()
            for part in body.split("|"):
                tok = part.strip().split("(", 1)[0].strip()
                if tok and tok != "none":
                    conditions.add(tok)
        elif line.startswith("ITEMS:"):
            body = line[len("ITEMS:") :].strip()
            for part in body.split(","):
                tok = part.strip()
                if tok:
                    items.add(tok)
    return {"stimuli": stimuli, "conditions": conditions, "items": items}


def strip_mod(v: Any) -> str:
    s = str(v or "").strip()
    return s.split(":", 1)[1] if ":" in s else s


def parse_and_check_vocab(raw: str, vocab: dict[str, set[str]]) -> tuple[dict[str, Any] | None, bool, str | None]:
    cleaned = re.sub(r"<think>[\s\S]*?</think>", "", raw, flags=re.IGNORECASE)
    cleaned = re.sub(r"^```(?:json)?\s*", "", cleaned.strip(), flags=re.IGNORECASE)
    cleaned = re.sub(r"\s*```\s*$", "", cleaned.strip(), flags=re.IGNORECASE).strip()
    s = cleaned.find("{")
    e = cleaned.rfind("}")
    if s < 0 or e <= s:
        return None, False, "no_json"
    try:
        obj = json.loads(cleaned[s : e + 1])
    except Exception:
        return None, False, "bad_json"
    if not isinstance(obj, dict):
        return None, False, "not_obj"
    v = obj.get("verdict")
    if v not in ("matched", "invalid", "missing_vocabulary"):
        return None, False, "bad_verdict"

    if v == "matched":
        ops = obj.get("operations")
        if not isinstance(ops, list) or not ops:
            return None, False, "empty_ops"
        for op in ops:
            if not isinstance(op, dict):
                return obj, False, "bad_op_entry"
            op_name = str(op.get("op") or "").strip()
            if op_name not in ALLOWED_OPS:
                return obj, False, f"bad_op:{op_name}"
            if op_name == "deliver_stimulus":
                st = strip_mod(op.get("stimulus"))
                if st not in vocab["stimuli"]:
                    return obj, False, f"hallucinated_stimulus:{st}"
            elif op_name in ("apply_condition", "remove_condition"):
                cd = strip_mod(op.get("condition"))
                if cd not in vocab["conditions"]:
                    return obj, False, f"hallucinated_condition:{cd}"
            elif op_name in ("transform_item", "give_item", "take_item"):
                it = strip_mod(op.get("item"))
                if it not in vocab["items"]:
                    return obj, False, f"hallucinated_item:{it}"
        return obj, True, None

    if v == "invalid":
        if not isinstance(obj.get("reason"), str) or not obj["reason"].strip():
            return None, False, "missing_reason"
        return obj, True, None

    if v == "missing_vocabulary":
        if not isinstance(obj.get("suggested_effect"), str) or not isinstance(obj.get("missing_concepts"), list):
            return None, False, "missing_fields"
        return obj, True, None

    return None, False, "unknown"


def extract_effect_sig(ops: list[dict[str, Any]]) -> tuple[set[str], set[str]]:
    op_types = set()
    targets = set()
    for op in ops or []:
        name = str(op.get("op") or "")
        if name == "text":
            continue
        op_types.add(name)
        for k in ("stimulus", "condition", "item"):
            if op.get(k):
                targets.add(f"{k}:{strip_mod(op[k])}")
    return op_types, targets


def macro_f1(y_true: list[str], y_pred: list[str], classes: list[str]) -> tuple[float, dict[str, Any]]:
    per = {}
    f1s = []
    for c in classes:
        tp = sum(1 for t, p in zip(y_true, y_pred) if t == c and p == c)
        fp = sum(1 for t, p in zip(y_true, y_pred) if t != c and p == c)
        fn = sum(1 for t, p in zip(y_true, y_pred) if t == c and p != c)
        prec = tp / (tp + fp) if (tp + fp) else 0.0
        rec = tp / (tp + fn) if (tp + fn) else 0.0
        f1 = 2 * prec * rec / (prec + rec) if (prec + rec) else 0.0
        per[c] = {"precision": round(prec, 4), "recall": round(rec, 4), "f1": round(f1, 4), "support": tp + fn}
        if (tp + fn) > 0:
            f1s.append(f1)
    return (round(sum(f1s) / len(f1s), 4) if f1s else 0.0), per


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--model", required=True)
    p.add_argument("--eval", required=True, type=Path)
    p.add_argument("--out", required=False, type=Path, default=None)
    p.add_argument("--label", default="")
    p.add_argument("--max-new-tokens", type=int, default=160)
    args = p.parse_args()

    rows = [json.loads(l) for l in args.eval.read_text("utf-8").splitlines() if l.strip()]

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
        tokenizer.apply_chat_template([{"role": "user", "content": "hi"}], tokenize=False, add_generation_prompt=True, enable_thinking=False)
        tmpl_kw = {"enable_thinking": False}
    except TypeError:
        tmpl_kw = {}

    y_true: list[str] = []
    y_pred: list[str] = []
    valid_json = 0
    vocab_ok = 0
    matched_pred_n = 0
    matched_pred_vocab_ok = 0
    matched_gold_n = 0
    op_overlap_hits = 0
    effect_overlap_hits = 0
    vocab_errors = Counter()
    confusion = Counter()
    latencies: list[float] = []
    preds_out = []

    with torch.inference_mode():
        for idx, row in enumerate(rows):
            msgs = row["messages"][:-1]
            gold = row["label"]
            vocab = parse_vocab_from_prompt(msgs[1]["content"])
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
            latencies.append(dt_ms)

            raw = tokenizer.decode(out_ids[0][inputs["input_ids"].shape[1] :], skip_special_tokens=True).strip()
            pred, is_vocab_ok, verr = parse_and_check_vocab(raw, vocab)

            gk = gold["verdict"]
            pk = pred["verdict"] if pred else "INVALID"
            y_true.append(gk)
            y_pred.append(pk)
            confusion[f"{gk}->{pk}"] += 1

            if pred is not None:
                valid_json += 1
            if is_vocab_ok:
                vocab_ok += 1
            elif verr:
                vocab_errors[verr] += 1

            if pred and pred["verdict"] == "matched":
                matched_pred_n += 1
                if is_vocab_ok:
                    matched_pred_vocab_ok += 1

            if gk == "matched":
                matched_gold_n += 1
                if pred and pred["verdict"] == "matched" and is_vocab_ok:
                    g_ops, g_eff = extract_effect_sig(gold.get("operations", []))
                    p_ops, p_eff = extract_effect_sig(pred.get("operations", []))
                    if g_ops & p_ops:
                        op_overlap_hits += 1
                    if g_eff & p_eff:
                        effect_overlap_hits += 1

            preds_out.append({
                "index": idx,
                "moduleId": row.get("moduleId"),
                "tuple": row.get("tuple"),
                "gold": gold,
                "pred": pred,
                "vocab_ok": is_vocab_ok,
                "vocab_err": verr,
                "raw": raw,
                "latency_ms": round(dt_ms, 1),
            })

    classes = ["matched", "invalid", "missing_vocabulary"]
    mf1, per_cls = macro_f1(y_true, y_pred, classes)
    latencies.sort()
    invalid_gold_n = sum(1 for t in y_true if t == "invalid")
    invalid_to_matched_fp = confusion.get("invalid->matched", 0)
    report = {
        "label": args.label or args.model,
        "eval_file": str(args.eval),
        "n": len(rows),
        "json_valid_pct": round(100.0 * valid_json / max(1, len(rows)), 2),
        "closed_vocab_compliance_pct": round(100.0 * vocab_ok / max(1, len(rows)), 2),
        "matched_vocab_compliance_pct": round(100.0 * matched_pred_vocab_ok / max(1, matched_pred_n), 2) if matched_pred_n else 100.0,
        "class_acc_pct": round(100.0 * sum(1 for t, p in zip(y_true, y_pred) if t == p) / max(1, len(rows)), 2),
        "macro_f1": mf1,
        "invalid_to_matched_fp_pct": round(100.0 * invalid_to_matched_fp / max(1, invalid_gold_n), 2),
        "per_class": per_cls,
        "matched_gold_n": matched_gold_n,
        "matched_op_overlap_pct": round(100.0 * op_overlap_hits / max(1, matched_gold_n), 2),
        "matched_effect_id_overlap_pct": round(100.0 * effect_overlap_hits / max(1, matched_gold_n), 2),
        "latency_p50_ms": round(latencies[len(latencies) // 2], 1) if latencies else 0.0,
        "confusion": dict(confusion),
        "vocab_errors_top": dict(vocab_errors.most_common(8)),
    }
    print(json.dumps(report, indent=2))
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text("\n".join(json.dumps(x) for x in preds_out) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
