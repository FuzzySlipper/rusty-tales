#!/usr/bin/env python3
"""Live `.sir.jsonl` harvester, invariant verifier, and class-prior-guarded dataset merger.

Turns real live Sir refusal telemetry (written by `scripts/pi-tales-harness.ts` with
`room_context`) into verified Sir SFT training rows while enforcing the exact runtime
safety invariants (`validate_sir_rewrite`) and 3-way class-prior guardrails
(`command` / `clarify` / `unmapped_intent` within tolerance of organic `parser-v3`).
"""
from __future__ import annotations

import argparse
import hashlib
import json
import random
import re
from collections import Counter
from pathlib import Path
from typing import Any

SIR_SYSTEM_PROMPT = "\n".join([
    "You are the Rusty Tales Semantic Input Router.",
    "Given [ROOM STATE] and a player's natural-language [INPUT], output ONLY one compact JSON object with no markdown fences and no extra prose.",
    "",
    "Allowed output shapes:",
    '1) {"kind":"command","cmds":["<exact tales command>", ...]}',
    "   Use when the player's intent can be executed using exact commands, IDs, slots, topics, menu numbers, or verbs present in [ROOM STATE].",
    "   Keep cmds minimal (usually 1 command; up to 3 when a single adjacent step + action is unambiguously needed, e.g. moving 1 tile onto a floor item and taking it, or talking to an adjacent NPC and asking a topic).",
    '2) {"kind":"clarify","msg":"<concise 1-sentence reason or question>"}',
    "   Use when the request is ambiguous (multiple matching targets), references something not present, lacks a required item/prerequisite shown in [ROOM STATE], or is invalid for the current screen.",
    '3) {"kind":"unmapped_intent","verb":"<lowercase verb>","item":"<item_id or null>","target":"<entity_id or null>","reason":"<short phrase>"}',
    "   Use when the player attempts a plausible physical or world interaction with real entities/items present in [ROOM STATE], but no matching verb or command exists in [ROOM STATE].",
])

RE_NO_INPUT = re.compile(r"^(?:choose\s+)?(?:no|nope|nah|decline|refuse|deny)$", re.IGNORECASE)
RE_YES_INPUT = re.compile(r"^(?:choose\s+)?(?:yes|yep|yeah|accept|agree|confirm)$", re.IGNORECASE)
RE_VERTICAL_ONLY = re.compile(r"^(?:go\s+)?(?:up|down|u|d|upstairs|downstairs)$", re.IGNORECASE)
RE_DESTRUCTIVE_TRANSITION_CMD = re.compile(
    r"^(?:act\s+)?(?:next[-_]call|dispatch|abandon|quit|exit|load|restart|reset|new[-_]game|surrender|retire|forfeit)\b",
    re.IGNORECASE,
)
RE_RAW_WANTS_TRANSITION = re.compile(
    r"\b(?:next|call|dispatch|abandon|quit|exit|load|restart|reset|new\s+game|surrender|retire|forfeit|skip\s+call|end\s+call|finish\s+call|leave\s+call)\b",
    re.IGNORECASE,
)
CARDINALS = {"north", "south", "east", "west", "n", "s", "e", "w"}


def validate_sir_rewrite(raw_command: str, cmds: list[str]) -> tuple[bool, str | None]:
    """Python mirror of `validateSirRewrite` from `scripts/parser-router-core.ts`."""
    raw = raw_command.strip().lower()
    cleaned = [c.strip() for c in cmds if isinstance(c, str) and c.strip()]
    if not cleaned:
        return False, "empty_cmds"
    if len(cleaned) > 3:
        return False, "too_many_cmds"
    if len(cleaned) == 1 and cleaned[0].lower() == raw:
        return False, "noop_rewrite"

    joined = " ; ".join(c.lower() for c in cleaned)
    if RE_NO_INPUT.match(raw) and re.search(r"\b(?:ask\s+)?yes\b", joined):
        return False, "polarity_flip_no_to_yes"
    if RE_YES_INPUT.match(raw) and re.search(r"\b(?:ask\s+)?no\b", joined):
        return False, "polarity_flip_yes_to_no"
    if RE_VERTICAL_ONLY.match(raw) and all(c.lower() in CARDINALS for c in cleaned):
        return False, "vertical_cardinal_guess"
    if not RE_RAW_WANTS_TRANSITION.search(raw) and any(RE_DESTRUCTIVE_TRANSITION_CMD.match(c) for c in cleaned):
        return False, "unsafe_transition_rewrite"

    return True, None


def validate_sir_label(raw_command: str, label: dict[str, Any]) -> tuple[bool, str | None]:
    kind = label.get("kind")
    if kind == "command":
        cmds = label.get("cmds")
        if not isinstance(cmds, list) or not all(isinstance(c, str) for c in cmds):
            return False, "invalid_cmds_list"
        return validate_sir_rewrite(raw_command, cmds)
    if kind == "clarify":
        msg = str(label.get("msg") or "").strip()
        if len(msg) < 6:
            return False, "empty_clarify_msg"
        return True, None
    if kind == "unmapped_intent":
        verb = str(label.get("verb") or "").strip()
        reason = str(label.get("reason") or "").strip()
        if not verb or len(reason) < 4:
            return False, "invalid_unmapped_fields"
        return True, None
    return False, f"unknown_kind:{kind}"


def harvest_sir_logs(
    paths: list[Path],
    include_unverified_non_command: bool = False,
) -> tuple[list[dict[str, Any]], dict[str, int]]:
    """Harvest verified Sir SFT rows from `.sir.jsonl` logs that include `room_context`."""
    stats: Counter[str] = Counter()
    seen_keys: set[str] = set()
    kept: list[dict[str, Any]] = []

    for path in paths:
        with path.open(encoding="utf-8") as fh:
            lines = fh.readlines()
        for line in lines:
            line = line.strip()
            if not line:
                continue
            stats["total_raw"] += 1
            rec = json.loads(line)
            if not rec.get("ok"):
                stats["drop_not_ok"] += 1
                continue
            room_ctx = str(rec.get("room_context") or "").strip()
            raw_cmd = str(rec.get("raw_command") or "").strip()
            if not room_ctx or not raw_cmd:
                stats["drop_missing_room_context"] += 1
                continue
            if rec.get("skipped"):
                stats["drop_skipped_guard"] += 1
                continue

            kind = str(rec.get("kind") or "")
            label: dict[str, Any]
            if kind == "command":
                # Strict execution verification gate: only harvest commands that actually succeeded in Tales!
                if not rec.get("auto_accepted"):
                    stats["drop_command_not_auto_accepted"] += 1
                    continue
                cmds = rec.get("executed_cmds") or rec.get("cmds") or []
                label = {"kind": "command", "cmds": [str(c).strip() for c in cmds if str(c).strip()]}
            elif kind == "clarify":
                if not include_unverified_non_command and not rec.get("audited_ok"):
                    stats["drop_unaudited_clarify"] += 1
                    continue
                label = {"kind": "clarify", "msg": str(rec.get("msg") or "").strip()}
            elif kind == "unmapped_intent":
                if not include_unverified_non_command and not rec.get("audited_ok"):
                    stats["drop_unaudited_unmapped"] += 1
                    continue
                label = {
                    "kind": "unmapped_intent",
                    "verb": str(rec.get("verb") or "").strip().lower(),
                    "item": rec.get("item"),
                    "target": rec.get("target"),
                    "reason": str(rec.get("reason") or "").strip(),
                }
            else:
                stats["drop_unknown_kind"] += 1
                continue

            ok, reason = validate_sir_label(raw_cmd, label)
            if not ok:
                stats[f"drop_invariant:{reason}"] += 1
                continue

            dedup_key = hashlib.sha256(f"{room_ctx}\n---\n{raw_cmd.lower()}".encode("utf-8")).hexdigest()[:16]
            if dedup_key in seen_keys:
                stats["drop_duplicate"] += 1
                continue
            seen_keys.add(dedup_key)

            user_content = f"{room_ctx}\n\n[INPUT]\n{raw_cmd}\n[/INPUT]"
            asst_content = json.dumps(label, separators=(",", ":"), ensure_ascii=False)
            kept.append({
                "schema": "tales-parser-sft-live-v1",
                "source_log": path.name,
                "area": rec.get("area"),
                "screen": rec.get("screen"),
                "kind": kind,
                "execVerified": kind == "command",
                "utterance": raw_cmd,
                "label": label,
                "messages": [
                    {"role": "system", "content": SIR_SYSTEM_PROMPT},
                    {"role": "user", "content": user_content},
                    {"role": "assistant", "content": asst_content},
                ],
            })
            stats["kept"] += 1
            stats[f"kept:{kind}"] += 1

    return kept, dict(stats)


def audit_sir_dataset(
    rows: list[dict[str, Any]],
    baseline_rows: list[dict[str, Any]] | None = None,
    max_kind_drift_pct: float = 1.5,
) -> dict[str, Any]:
    """Verify every Sir row passes schema + rewrite invariants and class priors stay centered."""
    violations: Counter[str] = Counter()
    kinds: Counter[str] = Counter()
    for r in rows:
        msgs = r.get("messages") or []
        if len(msgs) < 3:
            violations["bad_messages_len"] += 1
            continue
        try:
            label = json.loads(msgs[-1]["content"])
        except Exception:
            violations["invalid_assistant_json"] += 1
            continue
        utt = str(r.get("utterance") or "")
        if not utt:
            m = re.search(r"\[INPUT\]\n(.*?)\n\[/INPUT\]", str(msgs[1].get("content") or ""), re.DOTALL)
            utt = m.group(1).strip() if m else ""
        ok, reason = validate_sir_label(utt, label)
        if not ok:
            # Organic parser-v3 may contain 1-word exact commands like "look" when testing natural-language passthrough;
            # flag polarity flips & vertical guesses strictly, count noop only as informational.
            if reason == "noop_rewrite":
                violations["info_noop_passthrough"] += 1
            else:
                violations[reason or "invalid_label"] += 1
        kinds[str(label.get("kind") or "unknown")] += 1

    total = max(1, len(rows))
    pcts = {k: round(100.0 * v / total, 2) for k, v in kinds.items()}
    drift_warnings: list[str] = []
    if baseline_rows:
        b_kinds = Counter(json.loads(r["messages"][-1]["content"])["kind"] for r in baseline_rows)
        b_tot = max(1, len(baseline_rows))
        b_pcts = {k: 100.0 * v / b_tot for k, v in b_kinds.items()}
        for k in ("command", "clarify", "unmapped_intent"):
            delta = pcts.get(k, 0.0) - b_pcts.get(k, 0.0)
            if abs(delta) > max_kind_drift_pct:
                drift_warnings.append(f"{k}: {b_pcts.get(k, 0.0):.2f}% -> {pcts.get(k, 0.0):.2f}% ({delta:+.2f} pts)")

    hard_violations = {k: v for k, v in violations.items() if not k.startswith("info_")}
    return {
        "n": len(rows),
        "passed": len(hard_violations) == 0 and len(drift_warnings) == 0,
        "hard_violations": hard_violations,
        "info_counts": {k: v for k, v in violations.items() if k.startswith("info_")},
        "kinds": dict(kinds),
        "kind_pcts": pcts,
        "drift_warnings": drift_warnings,
    }


def merge_with_prior_guard(
    base_rows: list[dict[str, Any]],
    add_rows: list[dict[str, Any]],
    max_add_share: float = 0.08,
    max_kind_drift_pct: float = 1.5,
    seed: int = 42,
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    """Merge new Sir rows onto base organic rows while enforcing class-prior balance."""
    rng = random.Random(seed)
    pool = list(add_rows)
    rng.shuffle(pool)
    max_add = max(1, int(len(base_rows) * max_add_share / max(1e-6, 1.0 - max_add_share)))
    if len(pool) > max_add:
        pool = pool[:max_add]
    merged = list(base_rows) + pool
    rng.shuffle(merged)
    report = audit_sir_dataset(merged, baseline_rows=base_rows, max_kind_drift_pct=max_kind_drift_pct)
    report["added"] = len(pool)
    report["dropped_for_budget"] = max(0, len(add_rows) - len(pool))
    return merged, report


def main() -> int:
    ap = argparse.ArgumentParser(description="Harvest & audit live .sir.jsonl telemetry")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_h = sub.add_parser("harvest", help="Harvest verified rows from one or more .sir.jsonl files")
    p_h.add_argument("logs", nargs="+", type=Path)
    p_h.add_argument("--include-unverified-non-command", action="store_true")
    p_h.add_argument("--out", type=Path, required=True)

    p_a = sub.add_parser("audit", help="Audit a Sir JSONL dataset against baseline priors")
    p_a.add_argument("dataset", type=Path)
    p_a.add_argument("--baseline", type=Path, default=None)
    p_a.add_argument("--max-kind-drift", type=float, default=1.5)

    args = ap.parse_args()
    if args.cmd == "harvest":
        kept, stats = harvest_sir_logs(args.logs, include_unverified_non_command=args.include_unverified_non_command)
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("w", encoding="utf-8") as f:
            for r in kept:
                f.write(json.dumps(r, ensure_ascii=False) + "\n")
        print(json.dumps({"out": str(args.out), "stats": stats}, indent=2))
        return 0

    rows = [json.loads(l) for l in args.dataset.open(encoding="utf-8") if l.strip()]
    base = [json.loads(l) for l in args.baseline.open(encoding="utf-8") if l.strip()] if args.baseline else None
    rep = audit_sir_dataset(rows, baseline_rows=base, max_kind_drift_pct=args.max_kind_drift)
    print(json.dumps(rep, indent=2))
    return 0 if rep["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
