#!/usr/bin/env python3
"""
Fine-Tune Project #1 (#11694): Narrow Tactical Play Delegate LoRA trainer.

Trains a bf16 LoRA adapter on a dense 2B-4B instruct model (e.g. Qwen3-4B-Instruct /
Qwen3.5-4B / Gemma-3-4B-IT) using `train.jsonl` / `eval.jsonl` produced by:
  node scripts/tales-eval.ts build-dataset <traces...> --out-dir <dir>

Key properties:
  - Trains ONLY on assistant JSON tool-call completions (never on `[LIVE GAME STATE]` prompts).
  - Supports `--dry-run` on CPU-only machines to verify dataset schema, strict JSON
    validity of every assistant target, and sequence-length percentiles before GPU launch.
  - Supports `--merge-out <dir>` to merge the trained LoRA adapter into a standalone
    HuggingFace checkpoint ready for `llama.cpp/convert_hf_to_gguf.py --outtype q8_0`
    and Lemonade serving (`--delegate-model`).

Install on 5090 box:
  pip install "torch>=2.5" "transformers>=4.51" "datasets>=3.0" "peft>=0.14" "trl>=0.16" accelerate

Example:
  python3 scripts/train-delegate-lora.py \
    --train .runtime/finetune/v1-dataset/train.jsonl \
    --eval  .runtime/finetune/v1-dataset/eval.jsonl \
    --model Qwen/Qwen3-4B-Instruct-2507 \
    --out   .runtime/finetune/v1-lora \
    --merge-out .runtime/finetune/v1-merged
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


def validate_dataset_rows(rows: list[dict[str, Any]], label: str) -> dict[str, Any]:
    errors: list[str] = []
    kinds = Counter()
    tools = Counter()
    char_lengths: list[int] = []
    assistant_char_lengths: list[int] = []

    for idx, row in enumerate(rows, start=1):
        msgs = row.get("messages")
        if not isinstance(msgs, list) or len(msgs) < 3:
            errors.append(f"{label}[{idx}]: expected messages list of length >= 3")
            continue
        if msgs[0].get("role") != "system" or msgs[-1].get("role") != "assistant":
            errors.append(f"{label}[{idx}]: expected first role='system' and final role='assistant'")
            continue

        final_content = msgs[-1].get("content", "")
        if not isinstance(final_content, str):
            errors.append(f"{label}[{idx}]: final assistant content must be a string")
            continue
        try:
            parsed = json.loads(final_content)
        except json.JSONDecodeError as exc:
            errors.append(f"{label}[{idx}]: final assistant content is not valid JSON ({exc})")
            continue
        if not isinstance(parsed, dict) or not isinstance(parsed.get("tool"), str) or not isinstance(parsed.get("args"), dict):
            errors.append(f"{label}[{idx}]: final assistant JSON must have string 'tool' and object 'args'")
            continue

        kinds[str(row.get("kind", "unknown"))] += 1
        tools[parsed["tool"]] += 1
        total_chars = sum(len(str(m.get("content", ""))) for m in msgs)
        char_lengths.append(total_chars)
        assistant_char_lengths.append(len(final_content))

    char_lengths.sort()
    p50 = char_lengths[len(char_lengths) // 2] if char_lengths else 0
    p95 = char_lengths[min(len(char_lengths) - 1, int(len(char_lengths) * 0.95))] if char_lengths else 0
    pmax = char_lengths[-1] if char_lengths else 0

    return {
        "label": label,
        "count": len(rows),
        "errors": errors,
        "kinds": dict(kinds),
        "tools": dict(tools),
        "chars_p50": p50,
        "chars_p95": p95,
        "chars_max": pmax,
        "est_tokens_p95": math.ceil(p95 / 3.6) if p95 else 0,
        "est_tokens_max": math.ceil(pmax / 3.6) if pmax else 0,
        "assistant_chars_avg": round(sum(assistant_char_lengths) / max(1, len(assistant_char_lengths)), 1),
    }


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Train a bf16 LoRA tactical play delegate for Rusty Tales.")
    p.add_argument("--train", required=True, type=Path, help="Path to train.jsonl from tales-eval.ts build-dataset")
    p.add_argument("--eval", required=False, type=Path, default=None, help="Optional path to eval.jsonl")
    p.add_argument("--model", default="Qwen/Qwen3-4B-Instruct-2507", help="Base HF instruct model ID or local path")
    p.add_argument("--out", type=Path, default=Path(".runtime/finetune/delegate-lora"), help="Output LoRA adapter dir")
    p.add_argument("--merge-out", type=Path, default=None, help="Optional directory to save merged full bf16 weights")
    p.add_argument("--epochs", type=float, default=3.0, help="Number of training epochs (default: 3.0)")
    p.add_argument("--lr", type=float, default=1.5e-4, help="Peak learning rate (default: 1.5e-4)")
    p.add_argument("--batch-size", type=int, default=2, help="Per-device train batch size (default: 2)")
    p.add_argument("--grad-accum", type=int, default=8, help="Gradient accumulation steps (default: 8 -> eff batch 16)")
    p.add_argument("--max-seq-len", type=int, default=4096, help="Max sequence length in tokens (default: 4096)")
    p.add_argument("--lora-r", type=int, default=16, help="LoRA rank (default: 16)")
    p.add_argument("--lora-alpha", type=int, default=32, help="LoRA alpha (default: 32)")
    p.add_argument("--lora-dropout", type=float, default=0.05, help="LoRA dropout (default: 0.05)")
    p.add_argument("--seed", type=int, default=42, help="Random seed (default: 42)")
    p.add_argument(
        "--attn-impl",
        default="sdpa",
        choices=["sdpa", "eager", "flash_attention_2"],
        help="Attention backend (default: sdpa; use eager if ROCm SDPA faults)",
    )
    p.add_argument(
        "--max-steps",
        type=int,
        default=-1,
        help="Optional hard cap on optimizer steps (default: -1 for full --epochs; useful for 2-step GPU smoke tests)",
    )
    p.add_argument(
        "--no-grad-checkpoint",
        action="store_true",
        help="Disable gradient checkpointing for ~30%% faster training when VRAM/unified RAM has headroom (e.g. 5090 32GB or Strix Halo 128GB)",
    )
    p.add_argument("--dry-run", action="store_true", help="Validate datasets and print stats without importing torch/GPU")
    return p.parse_args()


def to_prompt_completion(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """
    Converts each chat-messages example into TRL's conversational prompt/completion
    format so `completion_only_loss=True` masks loss strictly onto the final
    assistant JSON tool call (works identically for 3-msg steps and 5-msg
    refusal-recovery pairs, without needing custom chat-template response tags).
    """
    converted: list[dict[str, Any]] = []
    for row in rows:
        msgs = row["messages"]
        converted.append(
            {
                "prompt": msgs[:-1],
                "completion": [msgs[-1]],
            }
        )
    return converted


def main() -> None:
    args = parse_args()

    train_rows = load_jsonl(args.train)
    train_stats = validate_dataset_rows(train_rows, "train")
    eval_rows = load_jsonl(args.eval) if args.eval and args.eval.exists() else []
    eval_stats = validate_dataset_rows(eval_rows, "eval") if eval_rows else None

    print("=== Dataset Validation ===")
    print(json.dumps(train_stats, indent=2))
    if eval_stats:
        print(json.dumps(eval_stats, indent=2))

    all_errors = list(train_stats["errors"]) + (list(eval_stats["errors"]) if eval_stats else [])
    if all_errors:
        print(f"ERROR: Found {len(all_errors)} dataset schema/JSON errors (first 10):", file=sys.stderr)
        for err in all_errors[:10]:
            print(f"  - {err}", file=sys.stderr)
        sys.exit(1)

    if len(train_rows) == 0:
        print("ERROR: train.jsonl has 0 examples.", file=sys.stderr)
        sys.exit(1)

    if args.dry_run:
        print(
            f"\n[dry-run] OK: {len(train_rows)} train + {len(eval_rows)} eval valid examples; "
            f"recommended --max-seq-len >= {max(2048, train_stats['est_tokens_p95'] + 256)} "
            f"(configured: {args.max_seq_len})."
        )
        return

    # Lazy-import heavy GPU training libraries only when actually training.
    import torch
    from datasets import Dataset
    from peft import LoraConfig, PeftModel
    from transformers import AutoModelForCausalLM, AutoTokenizer
    from trl import SFTConfig, SFTTrainer

    if not torch.cuda.is_available():
        print("WARNING: CUDA is not available; training on CPU will be very slow.", file=sys.stderr)

    print(f"Loading tokenizer & base model: {args.model}")
    tokenizer = AutoTokenizer.from_pretrained(args.model, trust_remote_code=False)
    if tokenizer.pad_token is None:
        tokenizer.pad_token = tokenizer.eos_token

    dtype = torch.bfloat16 if torch.cuda.is_available() and torch.cuda.is_bf16_supported() else torch.float16
    model = AutoModelForCausalLM.from_pretrained(
        args.model,
        torch_dtype=dtype,
        device_map="auto",
        attn_implementation=args.attn_impl,
    )
    model.config.use_cache = False

    train_ds = Dataset.from_list(to_prompt_completion(train_rows))
    eval_ds = Dataset.from_list(to_prompt_completion(eval_rows)) if eval_rows else None

    peft_config = LoraConfig(
        r=args.lora_r,
        lora_alpha=args.lora_alpha,
        lora_dropout=args.lora_dropout,
        bias="none",
        task_type="CAUSAL_LM",
        target_modules=[
            "q_proj",
            "k_proj",
            "v_proj",
            "o_proj",
            "gate_proj",
            "up_proj",
            "down_proj",
        ],
    )

    args.out.mkdir(parents=True, exist_ok=True)
    sft_params = inspect.signature(SFTConfig.__init__).parameters
    warmup_kw = {"warmup_ratio": 0.06} if "warmup_ratio" in sft_params else {"warmup_steps": 0.06}
    smoke_mode = args.max_steps > 0
    sft_config = SFTConfig(
        output_dir=str(args.out),
        num_train_epochs=args.epochs,
        max_steps=args.max_steps,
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
        logging_steps=1 if (smoke_mode and args.max_steps < 10) else 10,
        eval_strategy="no" if (eval_ds is None or smoke_mode) else "epoch",
        save_strategy="no" if smoke_mode else "epoch",
        save_total_limit=2,
        seed=args.seed,
        report_to="none",
    )

    trainer = SFTTrainer(
        model=model,
        args=sft_config,
        train_dataset=train_ds,
        eval_dataset=eval_ds,
        processing_class=tokenizer,
        peft_config=peft_config,
    )

    trainer.train()
    trainer.save_model(str(args.out))
    tokenizer.save_pretrained(str(args.out))
    print(f"Saved LoRA adapter -> {args.out.resolve()}")

    if args.merge_out:
        print(f"Merging LoRA adapter into standalone bf16 weights -> {args.merge_out}")
        args.merge_out.mkdir(parents=True, exist_ok=True)
        base = AutoModelForCausalLM.from_pretrained(args.model, torch_dtype=dtype, device_map="cpu")
        merged = PeftModel.from_pretrained(base, str(args.out)).merge_and_unload()
        merged.save_pretrained(str(args.merge_out), safe_serialization=True)
        tokenizer.save_pretrained(str(args.merge_out))
        print(
            f"Merged checkpoint saved to {args.merge_out.resolve()}.\n"
            f"Next: convert to Q8_0 GGUF with llama.cpp:\n"
            f"  python3 convert_hf_to_gguf.py {args.merge_out.resolve()} --outtype q8_0 --outfile tales-delegate-q8_0.gguf"
        )


if __name__ == "__main__":
    main()
