#!/usr/bin/env python3
"""Build a clean `eval_combat_active.jsonl` benchmark free of stale pre-c81be6d1 lazy `end_turn` gold labels.

Reads one or more Porter eval JSONL files, extracts all `head == "combat_action"` rows,
separates out legacy rows where `gold_choice == "end_turn"` even though active attack,
spell, item, or move options were available, and writes the clean active-combat eval split
plus a JSON audit report.
"""
from __future__ import annotations

import argparse
import json
from collections import Counter
from pathlib import Path
from typing import Any


def filter_active_combat_rows(
    rows: list[dict[str, Any]],
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], dict[str, Any]]:
    active: list[dict[str, Any]] = []
    stale_passive: list[dict[str, Any]] = []
    by_camp_kept: Counter[str] = Counter()
    by_camp_dropped: Counter[str] = Counter()

    for r in rows:
        if r.get("head") != "combat_action":
            continue
        choice = str(r.get("gold_choice") or "").strip()
        opts = list(r.get("valid_choices") or r.get("options") or [])
        camp = str(r.get("campaign") or "unknown")
        non_end = [o for o in opts if o != "end_turn"]

        # Normalize valid_choices so every eval script can check closed-choice rate cleanly
        clean_row = dict(r)
        if not clean_row.get("valid_choices") and opts:
            clean_row["valid_choices"] = opts

        if choice == "end_turn" and non_end:
            stale_passive.append(clean_row)
            by_camp_dropped[camp] += 1
        else:
            active.append(clean_row)
            by_camp_kept[camp] += 1

    report = {
        "total_combat_rows": len(active) + len(stale_passive),
        "kept_active": len(active),
        "dropped_stale_passive_end_turn": len(stale_passive),
        "kept_by_campaign": dict(by_camp_kept.most_common()),
        "dropped_by_campaign": dict(by_camp_dropped.most_common()),
    }
    return active, stale_passive, report


def main() -> int:
    ap = argparse.ArgumentParser(description="Build clean active-combat eval JSONL")
    ap.add_argument("inputs", nargs="+", type=Path, help="Input Porter eval JSONL files")
    ap.add_argument("--out", type=Path, required=True, help="Output eval_combat_active.jsonl path")
    ap.add_argument("--stale-out", type=Path, default=None, help="Optional path to save separated stale end_turn rows")
    args = ap.parse_args()

    all_rows: list[dict[str, Any]] = []
    seen_ids: set[str] = set()
    for p in args.inputs:
        for ln in p.open(encoding="utf-8"):
            ln = ln.strip()
            if not ln:
                continue
            r = json.loads(ln)
            rid = str(r.get("id") or "")
            if rid and rid in seen_ids:
                continue
            if rid:
                seen_ids.add(rid)
            all_rows.append(r)

    active, stale, report = filter_active_combat_rows(all_rows)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open("w", encoding="utf-8") as f:
        for r in active:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")
    if args.stale_out:
        args.stale_out.parent.mkdir(parents=True, exist_ok=True)
        with args.stale_out.open("w", encoding="utf-8") as f:
            for r in stale:
                f.write(json.dumps(r, ensure_ascii=False) + "\n")

    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
