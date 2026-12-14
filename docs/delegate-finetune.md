# Fine-Tune Project #1: Small-Model Tactical Play Delegate (Runbook)

This runbook covers the end-to-end pipeline for **Fine-Tune Project #1 (`#11691`)**:
collecting clean teacher trajectories on training seeds, assembling strictly
seed-isolated SFT datasets (`step` + synthetic `escalate` + multi-turn
refusal-`recovery`), training a bf16 LoRA on a single 5090 (2B–4B dense instruct
model), exporting a `Q8_0` GGUF for Lemonade, and benchmarking against the
untuned base model on strictly held-out seeds (`7–10`).

---

## 0. Isolated Pinned Playtest Worktree (Recommended)

Active edits or builds on `main` can trigger `rusty dev` hot-reloads or drift
rules/modules mid-experiment. Pin a dedicated sibling git worktree at a
known-good commit and run all long collection/eval suites from it:

```bash
# Create ../rusty-tales-playtest pinned to HEAD and build its isolated CLI
scripts/playtest-env.sh init

# Check pinned commit, build state, and active live instances
scripts/playtest-env.sh status

# Deliberately roll the pin forward between benchmark rounds
# (refuses while eval-* / playtest-* instances are active unless --force)
scripts/playtest-env.sh sync main
```

Every trace header automatically stamps `gitCommit`, and `tales-eval.ts` /
`tales-pi-agent.ts` resolve `REPO_ROOT` from their own path — so running
`node ../rusty-tales-playtest/scripts/tales-eval.ts ...` runs `rusty dev`,
`tales`, and `modules/` strictly out of the pinned worktree.

---

## 1. Collect Fresh Teacher Trajectories (Training Seeds `1–6`)

Keep training seeds (`1–6`) and held-out eval seeds (`7–10`) strictly disjoint.
Reusable suite definitions live in `scripts/eval-suites/`:

```bash
# Batch 1: training seeds 1-2 across 4 campaign shapes
node ../rusty-tales-playtest/scripts/tales-eval.ts run \
  --suite ../rusty-tales-playtest/scripts/eval-suites/train-collection.json \
  --out-dir .runtime/finetune/v1-traces \
  --verify-replay

# Batch 2: training seeds 3-4 (plus sample-crypt seeds 2-3)
node ../rusty-tales-playtest/scripts/tales-eval.ts run \
  --suite ../rusty-tales-playtest/scripts/eval-suites/train-collection-s3-s4.json \
  --out-dir .runtime/finetune/v1-traces-s3-s4 \
  --verify-replay
```

You can also add individual training runs on seeds `3–6` with either
`deepseek/deepseek-flash` or local `Qwen4 Q8` (`--seed 3`, `--seed 4`, etc.)
into the same `.runtime/finetune/v1-traces/` directory.

---

## 2. Build Strictly Seed-Isolated SFT Datasets (`train.jsonl` / `eval.jsonl`)

`scripts/tales-eval.ts build-dataset` scans any combination of `.trace.jsonl`
files and directories, validates every line against the Slice 5 schema, enforces
strict train/eval seed isolation, deduplicates, and mixes three example classes:

1. **Clean tactical steps (`step`):** accepted `tales_play`, `tales_walk_to`,
   `tales_move_steps`, `tales_act`, and `delegate_finish`.
2. **Synthetic escalation boundaries (`escalate`):** turns where `[LIVE GAME STATE]`
   shows open NPC dialogue (`Ask ...`), a decision `Menu:`, low party HP
   (`<= 40%`), an `area_transition`, `hazard_damage`, or `[ENDED]`, paired with
   `delegate_finish(status: "escalate", reason, summary)`.
3. **Multi-turn refusal-recovery pairs (`recovery`):** 5-message turns pairing a
   refused command and its refusal message with the immediately following
   accepted corrective action.

```bash
node scripts/tales-eval.ts build-dataset \
  .runtime/finetune/v1-traces \
  .runtime/evals \
  --out-dir .runtime/finetune/v1-dataset \
  --train-seeds 1,2,3,4,5,6 \
  --eval-seeds 7,8,9,10 \
  --track delegate

# Inspect exact campaign/seed/class/tool histograms
cat .runtime/finetune/v1-dataset/dataset-manifest.json
```

---

## 3. Dry-Run & Train bf16 LoRA on a Single 5090 (32 GB VRAM)

First validate every JSON target and check sequence-length percentiles (runs on
any CPU machine, zero GPU dependencies):

```bash
python3 scripts/train-delegate-lora.py \
  --train .runtime/finetune/v1-dataset/train.jsonl \
  --eval  .runtime/finetune/v1-dataset/eval.jsonl \
  --dry-run
```

Then run bf16 LoRA training on the 5090 (~4–10 minutes for ~3K–4K examples on a
2B–4B dense model; loss is masked strictly onto the final assistant JSON tool
call via TRL's `completion_only_loss=True`):

```bash
pip install "torch>=2.5" "transformers>=4.51" "datasets>=3.0" "peft>=0.14" "trl>=0.16" accelerate

python3 scripts/train-delegate-lora.py \
  --train .runtime/finetune/v1-dataset/train.jsonl \
  --eval  .runtime/finetune/v1-dataset/eval.jsonl \
  --model Qwen/Qwen3-4B-Instruct-2507 \
  --out   .runtime/finetune/v1-lora \
  --merge-out .runtime/finetune/v1-merged \
  --epochs 3 \
  --lr 1.5e-4 \
  --batch-size 4 \
  --grad-accum 4 \
  --lora-r 16 \
  --lora-alpha 32 \
  --max-seq-len 2048
```

---

## 4. Convert to `Q8_0` GGUF & Serve on Lemonade

```bash
# Using llama.cpp's converter
python3 /path/to/llama.cpp/convert_hf_to_gguf.py \
  .runtime/finetune/v1-merged \
  --outtype q8_0 \
  --outfile tales-delegate-4b-q8_0.gguf
```

Register `tales-delegate-4b-q8_0.gguf` on `lemonade-23` / `lemonade-24` (with
`ctx_size >= 32768`, e.g. `65536`), then plug it straight into the tiered
embedded Pi runner:

```bash
node scripts/tales-pi-agent.ts --solo \
  --instance eval-test \
  --model deepseek/deepseek-flash \
  --delegate-model lemonade-23/tales-delegate-4b-q8_0
```

---

## 5. Held-Out Benchmark Comparison (Seeds `7–10`)

Compare the untuned base 4B model, the fine-tuned delegate, and the tiered
`strategist + delegate` pair on strictly held-out seeds:

```bash
node scripts/tales-eval.ts run \
  --suite scripts/eval-suites/heldout-eval.json \
  --out-dir .runtime/finetune/v1-heldout-eval \
  --verify-replay

node scripts/tales-eval.ts summary \
  .runtime/finetune/v1-heldout-eval/*.trace.jsonl \
  --extended --verify-replay
```
