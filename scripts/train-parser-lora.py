#!/usr/bin/env python3
"""
Model A (Tiny Semantic Input Router / Parser) LoRA trainer for Qwen3-0.6B / Qwen3-1.7B.

Trains completion-only bf16 LoRA adapters with `enable_thinking=False` so the
model emits strict compact JSON immediately on token 1 (`{"kind":...}`).
"""

from __future__ import annotations

import argparse
import inspect
import json
import math
import sys
from collections import Counter
from pathlib import Path
from typing import Any


def load_jsonl(path: Path) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    with path.open("r", encoding="utf-8") as fh:
        for line_no, raw in enumerate(fh, start=1):
            trimmed = raw.strip()
            if not trimmed:
                continue
            try:
                rows.append(json.loads(trimmed))
            except json.JSONDecodeError as exc:
                raise ValueError(f"{path}:{line_no}: invalid JSON ({exc})") from exc
    return rows


def validate_rows(rows: list[dict[str, Any]], label: str) -> dict[str, Any]:
    errors: list[str] = []
    kinds = Counter()
    char_lengths: list[int] = []

    for idx, row in enumerate(rows, start=1):
        msgs = row.get("messages")
        if not isinstance(msgs, list) or len(msgs) != 3:
            errors.append(f"{label}[{idx}]: expected 3-message [system, user, assistant]")
            continue
        if [m.get("role") for m in msgs] != ["system", "user", "assistant"]:
            errors.append(f"{label}[{idx}]: roles must be [system, user, assistant]")
            continue
        try:
            parsed = json.loads(msgs[2]["content"])
        except Exception as exc:
            errors.append(f"{label}[{idx}]: invalid assistant JSON ({exc})")
            continue
        k = parsed.get("kind")
        if k not in ("command", "clarify", "unmapped_intent"):
            errors.append(f"{label}[{idx}]: invalid kind {k!r}")
            continue
        kinds[k] += 1
        char_lengths.append(sum(len(str(m.get("content", ""))) for m in msgs))

    char_lengths.sort()
    p50 = char_lengths[len(char_lengths) // 2] if char_lengths else 0
    p95 = char_lengths[min(len(char_lengths) - 1, int(len(char_lengths) * 0.95))] if char_lengths else 0
    pmax = char_lengths[-1] if char_lengths else 0
    return {
        "label": label,
        "count": len(rows),
        "errors": errors,
        "kinds": dict(kinds),
        "chars_p50": p50,
        "chars_p95": p95,
        "chars_max": pmax,
        "est_tokens_p95": math.ceil(p95 / 3.6) if p95 else 0,
        "est_tokens_max": math.ceil(pmax / 3.6) if pmax else 0,
    }


def render_no_think_prompt_completion(rows: list[dict[str, Any]], tokenizer: Any) -> list[dict[str, str]]:
    """
    Renders [system, user, assistant] with Qwen3 `enable_thinking=False` into exact
    {prompt, completion} pairs so TRL `completion_only_loss=True` trains strictly
    on the JSON completion after `<think>\n\n</think>\n\n`.
    """
    sig = inspect.signature(tokenizer.apply_chat_template).parameters
    extra_kw = {"enable_thinking": False} if "enable_thinking" in sig else {}
    # Some HF tokenizers accept **kwargs for template vars (like Qwen3's enable_thinking)
    try:
        tokenizer.apply_chat_template(
            [{"role": "user", "content": "hi"}],
            tokenize=False,
            add_generation_prompt=True,
            enable_thinking=False,
        )
        extra_kw = {"enable_thinking": False}
    except TypeError:
        extra_kw = {}

    converted: list[dict[str, str]] = []
    for idx, row in enumerate(rows):
        msgs = row["messages"]
        prompt_str = tokenizer.apply_chat_template(
            msgs[:-1],
            tokenize=False,
            add_generation_prompt=True,
            **extra_kw,
        )
        full_str = tokenizer.apply_chat_template(
            msgs,
            tokenize=False,
            **extra_kw,
        )
        if not full_str.startswith(prompt_str):
            # Fallback: construct directly if template differs slightly on empty think tag
            completion_str = msgs[-1]["content"] + (tokenizer.eos_token or "") + "\n"
        else:
            completion_str = full_str[len(prompt_str):]
        converted.append({"prompt": prompt_str, "completion": completion_str})
    return converted


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Train Model A (Semantic Input Router) LoRA on Qwen3-0.6B / 1.7B.")
    p.add_argument("--train", required=True, type=Path)
    p.add_argument("--val", required=False, type=Path, default=None)
    p.add_argument("--model", required=True, help="e.g. Qwen/Qwen3-0.6B or Qwen/Qwen3-1.7B")
    p.add_argument("--out", required=True, type=Path)
    p.add_argument("--merge-out", type=Path, default=None)
    p.add_argument("--epochs", type=float, default=4.0)
    p.add_argument("--lr", type=float, default=2.0e-4)
    p.add_argument("--batch-size", type=int, default=4)
    p.add_argument("--grad-accum", type=int, default=4)
    p.add_argument("--max-seq-len", type=int, default=1536)
    p.add_argument("--lora-r", type=int, default=32)
    p.add_argument("--lora-alpha", type=int, default=64)
    p.add_argument("--lora-dropout", type=float, default=0.05)
    p.add_argument("--seed", type=int, default=42)
    p.add_argument("--attn-impl", default="sdpa", choices=["sdpa", "eager", "flash_attention_2"])
    p.add_argument("--no-grad-checkpoint", action="store_true")
    p.add_argument("--dry-run", action="store_true")
    return p.parse_args()


def main() -> None:
    args = parse_args()
    train_rows = load_jsonl(args.train)
    val_rows = load_jsonl(args.val) if args.val and args.val.exists() else []

    tr_stats = validate_rows(train_rows, "train")
    val_stats = validate_rows(val_rows, "val") if val_rows else None
    print("=== Dataset Validation ===")
    print(json.dumps(tr_stats, indent=2))
    if val_stats:
        print(json.dumps(val_stats, indent=2))

    errs = list(tr_stats["errors"]) + (list(val_stats["errors"]) if val_stats else [])
    if errs:
        print(f"ERROR: {len(errs)} validation errors (first 10):", file=sys.stderr)
        for e in errs[:10]:
            print(f"  - {e}", file=sys.stderr)
        sys.exit(1)

    if args.dry_run:
        print(f"[dry-run] OK: {len(train_rows)} train + {len(val_rows)} val valid examples.")
        return

    import torch
    import transformers as _tf
    from datasets import Dataset
    from peft import LoraConfig, PeftModel
    from transformers import AutoModelForCausalLM, AutoTokenizer
    from trl import SFTConfig, SFTTrainer

    print(f"Loading tokenizer & model: {args.model}")
    tokenizer = AutoTokenizer.from_pretrained(args.model, trust_remote_code=False)
    if tokenizer.pad_token is None:
        tokenizer.pad_token = tokenizer.eos_token

    dtype = (
        torch.bfloat16
        if torch.cuda.is_available() and torch.cuda.get_device_capability()[0] >= 8 and torch.cuda.is_bf16_supported()
        else torch.float16
    )
    major_tf = int(str(_tf.__version__).split(".", 1)[0])
    dtype_kw = {"dtype": dtype} if major_tf >= 5 else {"torch_dtype": dtype}

    model = AutoModelForCausalLM.from_pretrained(
        args.model,
        **dtype_kw,
        device_map="auto",
        attn_implementation=args.attn_impl,
    )
    model.config.use_cache = False

    train_items = render_no_think_prompt_completion(train_rows, tokenizer)
    val_items = render_no_think_prompt_completion(val_rows, tokenizer) if val_rows else None
    print(f"Sample completion[0]: {train_items[0]['completion']!r}")

    train_ds = Dataset.from_list(train_items)
    val_ds = Dataset.from_list(val_items) if val_items else None

    peft_config = LoraConfig(
        r=args.lora_r,
        lora_alpha=args.lora_alpha,
        lora_dropout=args.lora_dropout,
        bias="none",
        task_type="CAUSAL_LM",
        target_modules=["q_proj", "k_proj", "v_proj", "o_proj", "gate_proj", "up_proj", "down_proj"],
    )

    args.out.mkdir(parents=True, exist_ok=True)
    sft_params = inspect.signature(SFTConfig.__init__).parameters
    warmup_kw = {"warmup_ratio": 0.06} if "warmup_ratio" in sft_params else {"warmup_steps": 0.06}

    sft_config = SFTConfig(
        output_dir=str(args.out),
        num_train_epochs=args.epochs,
        learning_rate=args.lr,
        lr_scheduler_type="cosine",
        **warmup_kw,
        per_device_train_batch_size=args.batch_size,
        per_device_eval_batch_size=args.batch_size,
        gradient_accumulation_steps=args.grad_accum,
        gradient_checkpointing=not args.no_grad_checkpoint,
        bf16=(dtype == torch.bfloat16),
        fp16=(dtype == torch.float16),
        max_length=args.max_seq_len,
        completion_only_loss=True,
        logging_steps=10,
        eval_strategy="epoch" if val_ds is not None else "no",
        save_strategy="epoch",
        save_total_limit=1,
        load_best_model_at_end=(val_ds is not None),
        metric_for_best_model="eval_loss" if val_ds is not None else None,
        seed=args.seed,
        report_to="none",
    )

    trainer = SFTTrainer(
        model=model,
        args=sft_config,
        train_dataset=train_ds,
        eval_dataset=val_ds,
        processing_class=tokenizer,
        peft_config=peft_config,
    )

    trainer.train()
    trainer.save_model(str(args.out))
    tokenizer.save_pretrained(str(args.out))
    print(f"Saved LoRA adapter -> {args.out.resolve()}")

    if args.merge_out:
        print(f"Merging LoRA into standalone bf16 weights -> {args.merge_out}")
        args.merge_out.mkdir(parents=True, exist_ok=True)
        base = AutoModelForCausalLM.from_pretrained(args.model, **dtype_kw, device_map="cpu")
        merged = PeftModel.from_pretrained(base, str(args.out)).merge_and_unload()
        merged.save_pretrained(str(args.merge_out), safe_serialization=True)
        tokenizer.save_pretrained(str(args.merge_out))
        print(f"Merged checkpoint saved -> {args.merge_out.resolve()}")


if __name__ == "__main__":
    main()
