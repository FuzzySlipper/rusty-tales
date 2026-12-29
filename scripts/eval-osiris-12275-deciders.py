#!/usr/bin/env python3
"""
Den #12275 System-One Typed Decision Bakeoff on GPU Lab (RTX 5090):
Evaluates:
  - nvidia/NVIDIA-Nemotron-3.5-Decision-8B-BF16 (zero-shot)
  - osiris-nemotron-v3 (fine-tuned LoRA over Nemotron-3.5-Decision-8B)
  - MachinePulseAI/karpo-decision-31B-NVFP4 (#1 Decision Index single model, Gemma 4 31B NVFP4)
  - MachinePulseAI/karpo-decision-12B or karpo-decision-4B (optional via --models)

All models answer the exact same 3 typed System-One questions per #12275 case
(verdict, closed-vocabulary effect, recipient) in ONE zero-generation forward pass.
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import statistics
import time
from pathlib import Path
from typing import Any

import torch


def build_systemone_request(case: dict[str, Any]) -> dict[str, Any]:
    verdict_criteria = {
        "matched": (
            "The interaction makes genuine physical/in-world sense AND can be faithfully represented using ONLY "
            "the declared STIMULI, CONDITIONS, MATERIALS reactions, or ITEMS in [CLOSED VOCABULARY]. "
            "Includes exposed surface films (e.g. cond=oiled on water, or sealed=false containers), pouring/coating "
            "onto a surface when a matching condition exists (e.g. oiled/lubricated), and explicit WORLD_EXCEPTIONS "
            "(e.g. volatile_spirit overriding ordinary water physics)."
        ),
        "invalid": (
            "The combination is nonsensical, inert, physically blocked (e.g. sealed=true container blocking flame, "
            "wet condition blocking a small match, lighting bare water or stone), or pointless with no meaningful effect."
        ),
        "missing_vocabulary": (
            "The interaction SHOULD produce a real, concrete in-world physical consequence (such as freezing water "
            "into ice or ringing a bell), BUT [CLOSED VOCABULARY] lacks the required stimulus, condition, or state "
            "transition needed to represent that effect honestly."
        ),
    }

    effect_criteria: dict[str, str] = {
        "none": "No closed-vocabulary operation applies (verdict is invalid or missing_vocabulary).",
    }
    for s in case.get("stimuli") or []:
        sid = s["id"]
        desc = s.get("description") or sid
        effect_criteria[f"deliver_stimulus:{sid}"] = f"Deliver stimulus '{sid}' ({desc})."
    for c in case.get("conditions") or []:
        cid = c["id"]
        desc = c.get("description") or cid
        effect_criteria[f"apply_condition:{cid}"] = f"Apply condition '{cid}' ({desc})."
        effect_criteria[f"remove_condition:{cid}"] = f"Remove condition '{cid}' ({desc})."
    effect_criteria["remove_object"] = "Destroy or shatter the target object (remove_object)."

    recipient_criteria = {
        "target": "Apply the primary effect to the target entity.",
        "subject": "Apply the primary effect to the subject item.",
        "cell": "Apply the primary effect to the tile/cell.",
        "adjacent": "Radiate or spill the primary effect to adjacent entities.",
    }

    return {
        "state": case["userPrompt"],
        "questions": {
            "verdict": {
                "type": "choice",
                "instructions": (
                    "Classify this unauthored RPG [INTERACTION] strictly against [CLOSED VOCABULARY], "
                    "observed tags/material/conditions/sealed exposure, TARGET_MATERIAL_REACTIONS, and WORLD_EXCEPTIONS."
                ),
                "criteria": verdict_criteria,
            },
            "effect": {
                "type": "choice",
                "instructions": (
                    "If matched, pick the primary closed-vocabulary Tales operation to execute; "
                    "if invalid or missing_vocabulary, pick 'none'."
                ),
                "criteria": effect_criteria,
            },
            "recipient": {
                "type": "choice",
                "instructions": "Pick the primary recipient for the operation (usually 'target').",
                "criteria": recipient_criteria,
            },
        },
    }


def extract_answer(ans: Any) -> tuple[str, float, dict[str, float]]:
    if isinstance(ans, dict):
        if "choice" in ans and isinstance(ans.get("probs"), dict):
            ch = str(ans["choice"])
            probs = {str(k): float(v) for k, v in ans["probs"].items()}
            return ch, probs.get(ch, 0.0), probs
        if "answer" in ans and isinstance(ans.get("probabilities"), dict):
            ch = str(ans["answer"])
            probs = {str(k): float(v) for k, v in ans["probabilities"].items()}
            return ch, probs.get(ch, 0.0), probs
        # Fallback: dict of label -> prob
        if ans and all(isinstance(v, (int, float)) for v in ans.values()):
            probs = {str(k): float(v) for k, v in ans.items()}
            ch = max(probs, key=probs.get)
            return ch, probs[ch], probs
        # karpo_decision returns {"answer": ..., "scores": {...}} or {"value": ..., "probs": {...}}
        for k_ans in ("choice", "answer", "value", "label", "prediction"):
            if k_ans in ans:
                ch = str(ans[k_ans])
                for k_prob in ("probs", "probabilities", "scores", "distribution"):
                    if isinstance(ans.get(k_prob), dict):
                        probs = {str(k): float(v) for k, v in ans[k_prob].items()}
                        return ch, probs.get(ch, 0.0), probs
                return ch, float(ans.get("confidence", ans.get("probability", 1.0))), {}
    return str(ans), 1.0, {}


def pct(vals: list[float], q: float) -> float:
    if not vals:
        return 0.0
    s = sorted(vals)
    idx = max(0, min(len(s) - 1, int(len(s) * q + 0.9999) - 1))
    return round(s[idx], 2)


def score_run(model_name: str, cases: list[dict[str, Any]], decide_fn) -> dict[str, Any]:
    rows = []
    latencies = []
    cache: dict[str, tuple[str, str, str]] = {}
    fast_hits = 0
    cache_hits = 0
    escalations = 0
    combined_lats: list[float] = []

    for c in cases:
        req = build_systemone_request(c)
        t0 = time.perf_counter()
        out = decide_fn(req)
        lat_ms = round((time.perf_counter() - t0) * 1000.0, 2)
        latencies.append(lat_ms)

        answers = out.get("answers", out)
        verdict, v_conf, v_probs = extract_answer(answers["verdict"])
        effect, e_conf, _ = extract_answer(answers["effect"])
        recipient, r_conf, _ = extract_answer(answers["recipient"])

        # Simulate combined path (fast_rule -> state cache -> decider)
        skey = c["stateKey"]
        if c["hasFastRule"]:
            path = "fast_rule"
            comb_verdict = "matched"
            comb_lat = 0.05
            fast_hits += 1
        elif skey in cache:
            path = "cache"
            comb_verdict = cache[skey][0]
            comb_lat = 0.02
            cache_hits += 1
        else:
            path = "osiris"
            comb_verdict = verdict
            comb_lat = lat_ms
            cache[skey] = (verdict, effect, recipient)
            escalations += 1
        combined_lats.append(comb_lat)

        # Check recipient when expected
        recip_ok = True
        if c["expectedVerdict"] == "matched" and comb_verdict == "matched" and c.get("expectedRecipient"):
            recip_ok = recipient == c["expectedRecipient"]

        rows.append(
            {
                "id": c["id"],
                "suite": c["suite"],
                "expected": c["expectedVerdict"],
                "deciderVerdict": verdict,
                "combinedVerdict": comb_verdict,
                "verdictConf": round(v_conf, 4),
                "effect": effect,
                "effectConf": round(e_conf, 4),
                "recipient": recipient,
                "recipientOk": recip_ok,
                "latencyMs": lat_ms,
                "combinedPath": path,
                "combinedLatencyMs": comb_lat,
                "pass": comb_verdict == c["expectedVerdict"] and recip_ok,
            }
        )

    def summarize(use_combined: bool) -> dict[str, Any]:
        correct = 0
        wrong_approvals = 0
        missed_valid = 0
        wrong_recips = 0
        vocab_caught = 0
        vocab_total = 0
        for r in rows:
            got = r["combinedVerdict"] if use_combined else r["deciderVerdict"]
            exp = r["expected"]
            if exp == "missing_vocabulary":
                vocab_total += 1
                if got == "missing_vocabulary":
                    vocab_caught += 1
            if got == exp and r["recipientOk"]:
                correct += 1
            else:
                if exp == "invalid" and got == "matched":
                    wrong_approvals += 1
                if exp == "matched" and got != "matched":
                    missed_valid += 1
                if exp == "matched" and got == "matched" and not r["recipientOk"]:
                    wrong_recips += 1
        lats = combined_lats if use_combined else latencies
        return {
            "total": len(rows),
            "correct": correct,
            "accPct": round(100.0 * correct / len(rows), 1),
            "wrongApprovals": wrong_approvals,
            "missedValid": missed_valid,
            "wrongRecipients": wrong_recips,
            "vocabGapsCaught": vocab_caught,
            "vocabGapsTotal": vocab_total,
            "p50Ms": pct(lats, 0.50),
            "p95Ms": pct(lats, 0.95),
        }

    suites: dict[str, str] = {}
    for s in sorted({r["suite"] for r in rows}):
        sub = [r for r in rows if r["suite"] == s]
        ok = sum(1 for r in sub if r["pass"])
        suites[s] = f"{ok}/{len(sub)} ({round(100 * ok / len(sub))}%)"

    report = {
        "model": model_name,
        "osiris_only": summarize(False),
        "combined": {
            **summarize(True),
            "fastRuleHits": fast_hits,
            "cacheHits": cache_hits,
            "osirisEscalations": escalations,
        },
        "suites": suites,
        "rows": rows,
    }
    print(f"\n=== #12275 SYSTEM-ONE SUMMARY: {model_name} ===")
    print(json.dumps({k: v for k, v in report.items() if k != "rows"}, indent=2))
    for r in rows:
        tag = "PASS" if r["pass"] else "MISS"
        print(
            f"[{tag}] {r['id']} ({r['combinedPath']}, {r['combinedLatencyMs']}ms): "
            f"exp={r['expected']} got={r['deciderVerdict']} (p={r['verdictConf']:.2f}) "
            f"eff={r['effect']} (p={r['effectConf']:.2f}) to={r['recipient']}"
        )
    return report


def run_nemotron(cases: list[dict[str, Any]], lora_dir: str | None, label: str) -> dict[str, Any]:
    from transformers import pipeline

    model_id = "nvidia/NVIDIA-Nemotron-3.5-Decision-8B-BF16"
    print(f"\n[load] {label} ({model_id}, lora={lora_dir})...", flush=True)
    pipe = pipeline(
        "decision",
        model=model_id,
        trust_remote_code=True,
        torch_dtype=torch.bfloat16,
        device_map="cuda",
    )
    if lora_dir:
        from peft import PeftModel

        pipe.model = PeftModel.from_pretrained(pipe.model, lora_dir).merge_and_unload()
        pipe.model.eval()
    # Warmup
    _ = pipe(build_systemone_request(cases[0]))
    report = score_run(label, cases, lambda req: pipe(req))
    del pipe
    gc.collect()
    torch.cuda.empty_cache()
    return report


def run_karpo(cases: list[dict[str, Any]], repo_id: str) -> dict[str, Any]:
    from huggingface_hub import snapshot_download
    from karpo_decision.decider import Decider

    print(f"\n[load] {repo_id} (HF_HOME={os.environ.get('HF_HOME')})...", flush=True)
    local_dir = snapshot_download(repo_id)
    decider = Decider.from_pretrained(local_dir, device="cuda")
    # Warmup
    _ = decider.decide(build_systemone_request(cases[0]))
    report = score_run(repo_id, cases, lambda req: decider.decide(req))
    del decider
    gc.collect()
    torch.cuda.empty_cache()
    return report


def score_harvest_tuples(tuples_path: str, out_jsonl: str, repo_id: str) -> None:
    from huggingface_hub import snapshot_download
    from karpo_decision.decider import Decider

    records = json.loads(Path(tuples_path).read_text())
    print(f"[karpo-harvest] Loading {repo_id} for {len(records)} tuples...", flush=True)
    local_dir = snapshot_download(repo_id)
    decider = Decider.from_pretrained(local_dir, device="cuda")
    _ = decider.decide(build_systemone_request(records[0]))

    out_lines = []
    t_start = time.perf_counter()
    for idx, rec in enumerate(records):
        t0 = time.perf_counter()
        out = decider.decide(build_systemone_request(rec))
        lat_ms = round((time.perf_counter() - t0) * 1000.0, 2)
        answers = out.get("answers", out)
        verdict, v_conf, v_probs = extract_answer(answers["verdict"])
        effect, e_conf, _ = extract_answer(answers["effect"])
        recipient, r_conf, _ = extract_answer(answers["recipient"])
        out_lines.append(
            json.dumps(
                {
                    "tupleId": rec["tupleId"],
                    "moduleId": rec["moduleId"],
                    "model": repo_id,
                    "latencyMs": lat_ms,
                    "verdict": verdict,
                    "verdictConf": round(v_conf, 4),
                    "verdictProbs": {k: round(v, 4) for k, v in v_probs.items()},
                    "effect": effect,
                    "effectConf": round(e_conf, 4),
                    "recipient": recipient,
                    "recipientConf": round(r_conf, 4),
                }
            )
        )
        if (idx + 1) % 50 == 0 or idx + 1 == len(records):
            elapsed = time.perf_counter() - t_start
            print(f"[karpo-harvest] {idx + 1}/{len(records)} ({elapsed:.1f}s)", flush=True)

    Path(out_jsonl).write_text("\n".join(out_lines) + "\n")
    print(f"[karpo-harvest] DONE -> {out_jsonl}", flush=True)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--cases", default="/workspace/tales-train/cases-12275.json")
    ap.add_argument("--out", default="/workspace/tales-train/bakeoff-12275-gpu.json")
    ap.add_argument("--score-tuples", default="", help="Score harvest tuples JSON and write JSONL to --out")
    ap.add_argument("--karpo-repo", default="MachinePulseAI/karpo-decision-31B-NVFP4")
    ap.add_argument(
        "--models",
        default="nemotron-base,osiris-nemotron-v3,karpo-31b-nvfp4",
        help="Comma-separated list from: nemotron-base, osiris-nemotron-v3, karpo-31b-nvfp4, karpo-12b, karpo-4b",
    )
    args = ap.parse_args()

    if args.score_tuples:
        score_harvest_tuples(args.score_tuples, args.out, args.karpo_repo)
        return

    cases = json.loads(Path(args.cases).read_text())
    results: dict[str, Any] = {}
    selected = [m.strip() for m in args.models.split(",") if m.strip()]

    for m in selected:
        try:
            if m == "nemotron-base":
                results[m] = run_nemotron(cases, None, "NVIDIA-Nemotron-3.5-Decision-8B (zero-shot)")
            elif m == "osiris-nemotron-v3":
                results[m] = run_nemotron(
                    cases,
                    "/workspace/tales-train/osiris-nemotron-v3/best-lora",
                    "osiris-nemotron-v3 (fine-tuned LoRA)",
                )
            elif m == "karpo-31b-nvfp4":
                results[m] = run_karpo(cases, "MachinePulseAI/karpo-decision-31B-NVFP4")
            elif m == "karpo-12b":
                results[m] = run_karpo(cases, "MachinePulseAI/karpo-decision-12B")
            elif m == "karpo-4b":
                results[m] = run_karpo(cases, "MachinePulseAI/karpo-decision-4B")
            else:
                print(f"[warn] unknown model key: {m}")
        except Exception as e:
            print(f"[error] {m} failed: {e}", flush=True)
            results[m] = {"error": str(e)}

    Path(args.out).write_text(json.dumps(results, indent=2))
    print(f"\nSaved bakeoff results to {args.out}")


if __name__ == "__main__":
    main()
