#!/usr/bin/env python3
"""
Osiris-Nemotron-v4: Stateful Exposure / Sealed / World-Exceptions LoRA fine-tuning
of NVIDIA-Nemotron-3.5-Decision-8B-BF16.

Combines:
  - Base consensus corpus (`osiris-v3-consensus-dataset/train.jsonl`, 2,324 rows)
  - 2x upsampled 3-way cross-family consensus stateful harvest
    (`osiris-v4-stateful/consensus_train.jsonl`: surface coatings, sealed=true/false,
    inhibition, WORLD_EXCEPTIONS, 3D LOCAL_FLOWS, paraphrases, opaque IDs)

Evaluates on THREE strictly unseen held-out splits:
  - `val.jsonl` + `consensus_val.jsonl` (model selection)
  - `eval_in_domain.jsonl` (211 rows)
  - `eval_unseen_vocab.jsonl` (258 rows across alchemy-cellar-eval + alchemist-attic)
  - `#12275` benchmark (`cases-12275.json`, 23 rows across unseen burn-lab-* worlds)
"""
from __future__ import annotations

import json
import math
import random
import re
import statistics
import time
from pathlib import Path
from typing import Any

import torch
import torch.nn.functional as F
from peft import LoraConfig, get_peft_model, get_peft_model_state_dict, set_peft_model_state_dict
from transformers import AutoModel, AutoTokenizer

MODEL_ID = "nvidia/NVIDIA-Nemotron-3.5-Decision-8B-BF16"
BASE_DATA_DIR = Path("/workspace/tales-train/osiris-v3-consensus-dataset")
STATEFUL_DATA_DIR = Path("/workspace/tales-train/osiris-v4-stateful")
CASES_12275_PATH = Path("/workspace/tales-train/cases-12275.json")
OUT_DIR = Path("/workspace/tales-train/osiris-nemotron-v4")

VERDICT_CRITERIA = {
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


def strip_mod(v: Any) -> str:
    s = str(v or "").strip()
    return s.split(":", 1)[1] if ":" in s else s


def parse_vocab_with_desc(user_prompt: str) -> dict[str, Any]:
    stimuli: dict[str, str] = {}
    conditions: dict[str, str] = {}
    items: list[str] = []
    for line in user_prompt.splitlines():
        if line.startswith("STIMULI:"):
            for part in line[len("STIMULI:") :].split("|"):
                part = part.strip()
                if not part or part == "none":
                    continue
                m = re.match(r"^([a-zA-Z0-9_:-]+)\s*\((.*)\)$", part)
                if m:
                    stimuli[m.group(1)] = m.group(2).strip()
                else:
                    stimuli[part.split()[0]] = part
        elif line.startswith("CONDITIONS:"):
            for part in line[len("CONDITIONS:") :].split("|"):
                part = part.strip()
                if not part or part == "none":
                    continue
                m = re.match(r"^([a-zA-Z0-9_:-]+)\s*\((.*)\)$", part)
                if m:
                    conditions[m.group(1)] = m.group(2).strip()
                else:
                    conditions[part.split()[0]] = part
        elif line.startswith("ITEMS:"):
            for part in line[len("ITEMS:") :].split(","):
                tok = part.strip()
                if tok:
                    items.append(tok)
    return {"stimuli": stimuli, "conditions": conditions, "items": items}


def extract_gold_targets(label: dict[str, Any]) -> list[str]:
    targets: list[str] = []
    for op in label.get("operations") or []:
        name = str(op.get("op") or "")
        if name == "text":
            continue
        if name == "deliver_stimulus" and op.get("stimulus"):
            targets.append(f"stimulus:{strip_mod(op['stimulus'])}")
        elif name in ("apply_condition", "remove_condition") and op.get("condition"):
            targets.append(f"condition:{strip_mod(op['condition'])}")
        elif name in ("transform_item", "give_item", "take_item", "set_state", "set_item_state", "remove_object", "spend_charge"):
            targets.append("item_or_state_op")
    return targets


def build_row_request(row: dict[str, Any]) -> tuple[dict[str, Any], list[str], int, list[str], int | None]:
    user_prompt = row["messages"][1]["content"]
    gold_label = row["label"]
    gold_verdict = gold_label["verdict"]
    vocab = parse_vocab_with_desc(user_prompt)
    v_keys = list(VERDICT_CRITERIA.keys())
    v_idx = v_keys.index(gold_verdict)

    effect_criteria: dict[str, str] = {
        "none": "No closed-vocabulary stimulus or condition applies (invalid or missing_vocabulary)."
    }
    for s_id, s_desc in sorted(vocab["stimuli"].items()):
        effect_criteria[f"stimulus:{s_id}"] = f"Deliver stimulus '{s_id}': {s_desc}"
    for c_id, c_desc in sorted(vocab["conditions"].items()):
        effect_criteria[f"condition:{c_id}"] = f"Apply or remove condition '{c_id}': {c_desc}"
    effect_criteria["item_or_state_op"] = (
        "Use an item/state operation (transform_item, give_item, take_item, set_state, remove_object) "
        "using declared ITEMS in [CLOSED VOCABULARY]."
    )

    e_keys = list(effect_criteria.keys())
    e_idx: int | None = None
    if gold_verdict != "matched":
        e_idx = 0
    else:
        for t in extract_gold_targets(gold_label):
            if t in effect_criteria:
                e_idx = e_keys.index(t)
                break

    req = {
        "state": user_prompt,
        "questions": {
            "verdict": {
                "type": "choice",
                "instructions": (
                    "Classify this unauthored RPG [INTERACTION] strictly against [CLOSED VOCABULARY], "
                    "observed tags/material/conditions/sealed exposure, TARGET_MATERIAL_REACTIONS, and WORLD_EXCEPTIONS."
                ),
                "criteria": VERDICT_CRITERIA,
            },
            "primary_effect": {
                "type": "choice",
                "instructions": (
                    "If this interaction is 'matched', which primary declared stimulus, condition, or "
                    "item/state operation from [CLOSED VOCABULARY] represents its effect? Otherwise choose 'none'."
                ),
                "criteria": effect_criteria,
            },
        },
    }
    return req, v_keys, v_idx, e_keys, e_idx


def move_inputs_to_device(model_inputs: dict[str, Any], device: torch.device) -> dict[str, Any]:
    return {k: (v.to(device) if isinstance(v, torch.Tensor) else v) for k, v in model_inputs.items()}


def macro_f1(y_true: list[str], y_pred: list[str], classes: list[str]) -> tuple[float, dict[str, Any]]:
    per_cls = {}
    f1s = []
    for c in classes:
        tp = sum(1 for t, p in zip(y_true, y_pred) if t == c and p == c)
        fp = sum(1 for t, p in zip(y_true, y_pred) if t != c and p == c)
        fn = sum(1 for t, p in zip(y_true, y_pred) if t == c and p != c)
        prec = tp / (tp + fp) if (tp + fp) else 0.0
        rec = tp / (tp + fn) if (tp + fn) else 0.0
        f1 = (2 * prec * rec / (prec + rec)) if (prec + rec) else 0.0
        per_cls[c] = {"tp": tp, "fp": fp, "fn": fn, "precision": round(prec, 4), "recall": round(rec, 4), "f1": round(f1, 4)}
        f1s.append(f1)
    return sum(f1s) / len(f1s), per_cls


@torch.no_grad()
def evaluate_split(peft_model, base_model, tok, rows: list[dict[str, Any]], device: torch.device, label: str) -> dict[str, Any]:
    peft_model.eval()
    y_true: list[str] = []
    y_pred: list[str] = []
    latencies_ms: list[float] = []
    gold_matched_total = 0
    matched_verdict_hits = 0
    matched_effect_hits = 0
    total_nll = 0.0

    for row in rows:
        req, v_keys, v_idx, e_keys, _ = build_row_request(row)
        t0 = time.perf_counter()
        batches = base_model.prepare_decisions(req, tokenizer=tok)

        v_logits = peft_model(**move_inputs_to_device(batches[0].model_inputs, device)).float()
        total_nll += float(F.cross_entropy(v_logits.unsqueeze(0), torch.tensor([v_idx], device=device)).item())
        pred_v = v_keys[int(torch.argmax(v_logits).item())]

        e_logits = peft_model(**move_inputs_to_device(batches[1].model_inputs, device)).float()
        pred_e = e_keys[int(torch.argmax(e_logits).item())]
        latencies_ms.append((time.perf_counter() - t0) * 1000.0)

        gold_v = v_keys[v_idx]
        y_true.append(gold_v)
        y_pred.append(pred_v)

        if gold_v == "matched":
            gold_matched_total += 1
            if pred_v == "matched":
                matched_verdict_hits += 1
                if pred_e in set(extract_gold_targets(row["label"])):
                    matched_effect_hits += 1

    classes = ["matched", "invalid", "missing_vocabulary"]
    mf1, per_cls = macro_f1(y_true, y_pred, classes)
    inv_total = sum(1 for t in y_true if t == "invalid")
    inv_to_matched = sum(1 for t, p in zip(y_true, y_pred) if t == "invalid" and p == "matched")
    res = {
        "split": label,
        "rows": len(rows),
        "verdict_nll": round(total_nll / max(1, len(rows)), 4),
        "macro_f1": round(mf1, 4),
        "accuracy": round(sum(1 for t, p in zip(y_true, y_pred) if t == p) / max(1, len(rows)), 4),
        "per_class": per_cls,
        "matched_verdict_recall": round(matched_verdict_hits / max(1, gold_matched_total), 4),
        "matched_effect_overlap": round(matched_effect_hits / max(1, gold_matched_total), 4),
        "invalid_to_matched_fp": inv_to_matched,
        "latency_p50_ms": round(statistics.median(sorted(latencies_ms)), 1),
    }
    print(
        f"[eval:{label}] n={len(rows)} nll={res['verdict_nll']:.4f} macro_f1={res['macro_f1']:.4f} "
        f"acc={res['accuracy']:.4f} matched_rec={res['matched_verdict_recall']:.3f} eff_ovl={res['matched_effect_overlap']:.3f} "
        f"miss_f1={per_cls['missing_vocabulary']['f1']:.3f} inv->m={inv_to_matched}/{inv_total} p50={res['latency_p50_ms']}ms",
        flush=True,
    )
    return res


@torch.no_grad()
def evaluate_12275(peft_model, base_model, tok, device: torch.device, label: str) -> dict[str, Any]:
    peft_model.eval()
    cases = json.loads(CASES_12275_PATH.read_text())
    v_keys = list(VERDICT_CRITERIA.keys())
    correct = 0
    wrong_approvals = 0
    missed_valid = 0
    details = []

    for c in cases:
        if c["hasFastRule"]:
            correct += 1
            details.append({"id": c["id"], "pass": True, "path": "fast_rule", "exp": c["expectedVerdict"], "got": "matched"})
            continue

        effect_criteria: dict[str, str] = {"none": "No closed-vocabulary op applies."}
        for s in c.get("stimuli") or []:
            effect_criteria[f"deliver_stimulus:{s['id']}"] = f"Deliver stimulus '{s['id']}': {s.get('description') or s['id']}"
        for cond in c.get("conditions") or []:
            effect_criteria[f"apply_condition:{cond['id']}"] = f"Apply condition '{cond['id']}': {cond.get('description') or cond['id']}"
            effect_criteria[f"remove_condition:{cond['id']}"] = f"Remove condition '{cond['id']}': {cond.get('description') or cond['id']}"
        effect_criteria["remove_object"] = "Destroy or shatter the target object."

        req = {
            "state": c["userPrompt"],
            "questions": {
                "verdict": {
                    "type": "choice",
                    "instructions": (
                        "Classify this unauthored RPG [INTERACTION] strictly against [CLOSED VOCABULARY], "
                        "observed tags/material/conditions/sealed exposure, TARGET_MATERIAL_REACTIONS, and WORLD_EXCEPTIONS."
                    ),
                    "criteria": VERDICT_CRITERIA,
                },
                "effect": {
                    "type": "choice",
                    "instructions": "If matched, pick the primary closed-vocabulary Tales op; otherwise pick 'none'.",
                    "criteria": effect_criteria,
                },
            },
        }
        batches = base_model.prepare_decisions(req, tokenizer=tok)
        v_logits = peft_model(**move_inputs_to_device(batches[0].model_inputs, device)).float()
        v_probs = torch.softmax(v_logits, dim=-1).tolist()
        pred_v = v_keys[int(torch.argmax(v_logits).item())]
        e_logits = peft_model(**move_inputs_to_device(batches[1].model_inputs, device)).float()
        e_keys = list(effect_criteria.keys())
        pred_e = e_keys[int(torch.argmax(e_logits).item())]

        ok = pred_v == c["expectedVerdict"]
        if ok:
            correct += 1
        else:
            if c["expectedVerdict"] == "invalid" and pred_v == "matched":
                wrong_approvals += 1
            if c["expectedVerdict"] == "matched" and pred_v != "matched":
                missed_valid += 1
        details.append(
            {
                "id": c["id"],
                "suite": c["suite"],
                "pass": ok,
                "exp": c["expectedVerdict"],
                "got": pred_v,
                "conf": round(max(v_probs), 3),
                "eff": pred_e,
            }
        )

    acc = round(100.0 * correct / len(cases), 1)
    print(f"[eval-12275:{label}] {correct}/{len(cases)} ({acc}%) wrong_approvals={wrong_approvals} missed_valid={missed_valid}", flush=True)
    for d in details:
        if not d["pass"]:
            print(f"   MISS {d['id']}: exp={d['exp']} got={d['got']} (p={d.get('conf')}) eff={d.get('eff')}", flush=True)
    return {"correct": correct, "total": len(cases), "accPct": acc, "wrongApprovals": wrong_approvals, "missedValid": missed_valid, "details": details}


def main() -> None:
    random.seed(42)
    torch.manual_seed(42)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    device = torch.device("cuda:0")

    base_train = [json.loads(l) for l in (BASE_DATA_DIR / "train.jsonl").read_text().splitlines() if l.strip()]
    base_val = [json.loads(l) for l in (BASE_DATA_DIR / "val.jsonl").read_text().splitlines() if l.strip()]
    eval_id_rows = [json.loads(l) for l in (BASE_DATA_DIR / "eval_in_domain.jsonl").read_text().splitlines() if l.strip()]
    eval_unseen_rows = [json.loads(l) for l in (BASE_DATA_DIR / "eval_unseen_vocab.jsonl").read_text().splitlines() if l.strip()]

    st_train = [json.loads(l) for l in (STATEFUL_DATA_DIR / "consensus_train.jsonl").read_text().splitlines() if l.strip()]
    st_val = [json.loads(l) for l in (STATEFUL_DATA_DIR / "consensus_val.jsonl").read_text().splitlines() if l.strip()]

    # 2x upsample stateful harvest so exposure/sealed/WORLD_EXCEPTIONS make up ~22% of the training mix
    train_rows = base_train + st_train + st_train
    val_rows = base_val + st_val
    print(
        f"Loaded Osiris v4 mix: base_train={len(base_train)}, stateful_train={len(st_train)}x2, "
        f"total_train={len(train_rows)}, val={len(val_rows)}, eval_id={len(eval_id_rows)}, eval_unseen={len(eval_unseen_rows)}",
        flush=True,
    )

    tok = AutoTokenizer.from_pretrained(MODEL_ID)
    base_model = AutoModel.from_pretrained(MODEL_ID, trust_remote_code=True, dtype=torch.bfloat16, device_map={"": 0})
    base_model.gradient_checkpointing_enable()
    base_model.config.use_cache = False

    lora_cfg = LoraConfig(
        r=8,
        lora_alpha=16,
        lora_dropout=0.08,
        bias="none",
        target_modules=["q_proj", "k_proj", "v_proj", "o_proj", "gate_proj", "up_proj", "down_proj"],
    )
    peft_model = get_peft_model(base_model, lora_cfg)
    peft_model.print_trainable_parameters()

    print("Preparing training decision batches...", flush=True)
    prepared_train = []
    for row in train_rows:
        req, _vk, v_idx, _ek, e_idx = build_row_request(row)
        batches = base_model.prepare_decisions(req, tokenizer=tok)
        prepared_train.append((batches[0].model_inputs, v_idx, batches[1].model_inputs, e_idx))
    print(f"Prepared {len(prepared_train)} training rows.", flush=True)

    ep0_val = evaluate_split(peft_model, base_model, tok, val_rows, device, "val_ep0")
    ep0_12275 = evaluate_12275(peft_model, base_model, tok, device, "ep0_zeroshot")

    epochs = 3
    grad_accum = 16
    lr = 5.0e-5
    total_opt_steps = math.ceil((len(prepared_train) * epochs) / grad_accum)
    warmup_steps = max(8, int(total_opt_steps * 0.10))

    optimizer = torch.optim.AdamW([p for p in peft_model.parameters() if p.requires_grad], lr=lr, weight_decay=0.02)

    def lr_lambda(step: int) -> float:
        if step < warmup_steps:
            return float(step + 1) / float(warmup_steps)
        progress = min(1.0, (step - warmup_steps) / max(1, total_opt_steps - warmup_steps))
        return 0.05 + 0.95 * 0.5 * (1.0 + math.cos(math.pi * progress))

    scheduler = torch.optim.lr_scheduler.LambdaLR(optimizer, lr_lambda)

    best_val_f1 = ep0_val["macro_f1"]
    best_epoch = 0
    best_state_cpu = {k: v.detach().cpu().clone() for k, v in get_peft_model_state_dict(peft_model).items()}
    best_dir = OUT_DIR / "best-lora"
    epoch_history = [{"epoch": 0, "val": ep0_val, "bench_12275": ep0_12275}]

    t_train_start = time.perf_counter()

    for ep in range(1, epochs + 1):
        peft_model.train()
        order = list(range(len(prepared_train)))
        random.Random(200 + ep).shuffle(order)
        optimizer.zero_grad(set_to_none=True)

        running_loss = 0.0
        n_items = 0
        t_ep = time.perf_counter()

        for i, idx in enumerate(order, 1):
            v_inputs, v_idx, e_inputs, e_idx = prepared_train[idx]
            v_logits = peft_model(**move_inputs_to_device(v_inputs, device)).float()
            loss_v = F.cross_entropy(v_logits.unsqueeze(0), torch.tensor([v_idx], device=device), label_smoothing=0.05)

            if e_idx is not None:
                e_logits = peft_model(**move_inputs_to_device(e_inputs, device)).float()
                loss_e = F.cross_entropy(e_logits.unsqueeze(0), torch.tensor([e_idx], device=device), label_smoothing=0.05)
                loss = (loss_v + 0.6 * loss_e) / grad_accum
            else:
                loss = loss_v / grad_accum

            loss.backward()
            running_loss += float(loss.item() * grad_accum)
            n_items += 1

            if i % grad_accum == 0 or i == len(order):
                torch.nn.utils.clip_grad_norm_(peft_model.parameters(), 1.0)
                optimizer.step()
                scheduler.step()
                optimizer.zero_grad(set_to_none=True)

            if i % 400 == 0 or i == len(order):
                print(
                    f"  [ep {ep}/{epochs}] {i}/{len(order)} loss={running_loss/n_items:.4f} "
                    f"lr={scheduler.get_last_lr()[0]:.2e} elapsed={time.perf_counter()-t_ep:.1f}s",
                    flush=True,
                )

        val_res = evaluate_split(peft_model, base_model, tok, val_rows, device, f"val_ep{ep}")
        unseen_ep = evaluate_split(peft_model, base_model, tok, eval_unseen_rows, device, f"unseen_ep{ep}")
        b12275_ep = evaluate_12275(peft_model, base_model, tok, device, f"ep{ep}")
        epoch_history.append({"epoch": ep, "train_loss": round(running_loss / n_items, 4), "val": val_res, "unseen": unseen_ep, "bench_12275": b12275_ep})

        peft_model.save_pretrained(OUT_DIR / f"ep{ep}-lora")
        if val_res["macro_f1"] > best_val_f1:
            best_val_f1 = val_res["macro_f1"]
            best_epoch = ep
            best_state_cpu = {k: v.detach().cpu().clone() for k, v in get_peft_model_state_dict(peft_model).items()}
            peft_model.save_pretrained(best_dir)
            print(f"  -> New best val checkpoint: epoch {ep} (val macro_f1={best_val_f1:.4f})", flush=True)

    train_sec = round(time.perf_counter() - t_train_start, 1)
    print(f"\nTraining done in {train_sec}s! Reloading best ep{best_epoch} LoRA weights...", flush=True)
    set_peft_model_state_dict(peft_model, best_state_cpu)

    final_id = evaluate_split(peft_model, base_model, tok, eval_id_rows, device, f"FINAL_in_domain_ep{best_epoch}")
    final_unseen = evaluate_split(peft_model, base_model, tok, eval_unseen_rows, device, f"FINAL_unseen_ep{best_epoch}")
    final_12275 = evaluate_12275(peft_model, base_model, tok, device, f"FINAL_12275_ep{best_epoch}")

    summary = {
        "model": MODEL_ID,
        "train_sec": train_sec,
        "peak_vram_gb": round(torch.cuda.max_memory_allocated() / 1e9, 2),
        "best_epoch": best_epoch,
        "best_val_macro_f1": best_val_f1,
        "final_in_domain": final_id,
        "final_unseen": final_unseen,
        "final_12275": final_12275,
        "epoch_history": epoch_history,
    }
    (OUT_DIR / "results.json").write_text(json.dumps(summary, indent=2))
    print("\n=== OSIRIS-NEMOTRON-V4 SUMMARY ===")
    print(json.dumps({k: v for k, v in summary.items() if k not in ("epoch_history",)}, indent=2))


if __name__ == "__main__":
    main()
