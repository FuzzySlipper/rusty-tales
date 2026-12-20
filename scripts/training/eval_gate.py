#!/usr/bin/env python3
"""Automated Ship / No-Ship Regression Gate for Tales specialist & Omni eval JSONs.

Compares a candidate model against a deployed baseline across every shared split
(Porter, Sir, Osiris), flags any hard floor violation or regression exceeding tolerance,
prints a Markdown summary table, and exits 0 (SHIP) or 1 (HOLD).
"""
from __future__ import annotations

import argparse
import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any


@dataclass(frozen=True)
class MetricCheck:
    split: str
    metric: str
    base_val: float
    cand_val: float
    delta_pts: float
    max_drop_pts: float
    status: str  # "PASS" | "FAIL"


# Default max allowed regression (in percentage points) per (split, metric).
# Tighter on core invariants / unseen generalization, slightly wider on tiny splits (<40 rows).
DEFAULT_MAX_DROP_PTS: dict[tuple[str, str], float] = {
    ("porter_rpg", "decision_mode"): 1.5,
    ("porter_rpg", "play_action"): 2.0,
    ("porter_rpg", "play_at_80"): 3.0,
    ("porter_combat_active", "combat_action"): 2.5,
    ("porter_wiz7", "decision_mode"): 2.0,
    ("porter_wiz7", "play_action"): 2.0,
    ("porter_superhot", "decision_mode"): 4.0,
    ("porter_superhot", "play_action"): 3.5,
    ("porter_wave47", "decision_mode"): 3.5,
    ("porter_waves816", "decision_mode"): 2.5,
    ("porter_waves816", "play_action"): 2.5,
    ("sir_rpg", "class_acc"): 3.0,
    ("sir_rpg", "cmd_exact"): 3.0,
    ("sir_attic", "class_acc"): 3.0,
    ("sir_v3_surface", "class_acc"): 2.0,
    ("sir_v3_surface", "cmd_exact"): 2.0,
    ("osiris_indomain", "verdict_acc"): 2.0,
    ("osiris_unseen", "verdict_acc"): 2.0,
}


def _extract_metrics(entry: dict[str, Any]) -> dict[tuple[str, str], float]:
    out: dict[tuple[str, str], float] = {}
    for split, res in entry.items():
        if not isinstance(res, dict):
            continue
        if "json_pct" in res:
            out[(split, "json_pct")] = float(res["json_pct"])
        if "heads" in res and isinstance(res["heads"], dict):
            heads = res["heads"]
            for h in ("decision_mode", "play_action", "combat_action"):
                if h in heads and heads[h].get("acc") is not None:
                    out[(split, h)] = round(float(heads[h]["acc"]) * 100.0, 2)
            pa = heads.get("play_action") or {}
            p80 = ((pa.get("calib") or {}).get("p>=0.80") or {}).get("acc")
            if p80 is not None:
                out[(split, "play_at_80")] = round(float(p80) * 100.0, 2)
        if "class_acc" in res and res["class_acc"] is not None:
            out[(split, "class_acc")] = round(float(res["class_acc"]) * 100.0, 2)
        if "cmd_exact" in res and res["cmd_exact"] is not None:
            out[(split, "cmd_exact")] = round(float(res["cmd_exact"]) * 100.0, 2)
        if "verdict_acc" in res and res["verdict_acc"] is not None:
            out[(split, "verdict_acc")] = round(float(res["verdict_acc"]) * 100.0, 2)
    return out


def evaluate_gate(
    baseline_entry: dict[str, Any],
    candidate_entry: dict[str, Any],
    min_json_pct: float = 99.5,
    max_drops: dict[tuple[str, str], float] | None = None,
    require_net_gain: bool = True,
) -> dict[str, Any]:
    """Compare candidate vs baseline and return structured SHIP/HOLD verdict."""
    drops = dict(DEFAULT_MAX_DROP_PTS)
    if max_drops:
        drops.update(max_drops)

    b_map = _extract_metrics(baseline_entry)
    c_map = _extract_metrics(candidate_entry)

    checks: list[MetricCheck] = []
    json_failures: list[str] = []

    for (split, metric), c_val in sorted(c_map.items()):
        if metric == "json_pct":
            if c_val < min_json_pct:
                json_failures.append(f"{split} json_pct={c_val:.2f}% < {min_json_pct:.2f}%")
            continue
        if (split, metric) not in b_map:
            continue
        if (split, metric) not in drops:
            # Informational metric (e.g. legacy porter_rpg combat_action with stale end_turn gold)
            continue
        b_val = b_map[(split, metric)]
        delta = round(c_val - b_val, 2)
        limit = drops[(split, metric)]
        status = "PASS" if delta >= -limit else "FAIL"
        checks.append(
            MetricCheck(
                split=split,
                metric=metric,
                base_val=b_val,
                cand_val=c_val,
                delta_pts=delta,
                max_drop_pts=limit,
                status=status,
            )
        )

    failures = [c for c in checks if c.status == "FAIL"]
    wins = [c for c in checks if c.delta_pts >= 0.5]
    mean_delta = round(sum(c.delta_pts for c in checks) / len(checks), 2) if checks else 0.0

    net_ok = (not require_net_gain) or (mean_delta > 0.0) or (len(wins) > 0)
    verdict = "SHIP" if (not failures and not json_failures and net_ok) else "HOLD"
    return {
        "verdict": verdict,
        "checks_total": len(checks),
        "failures": len(failures),
        "wins": len(wins),
        "mean_delta_pts": mean_delta,
        "json_failures": json_failures,
        "details": [c.__dict__ for c in checks],
    }


def format_markdown(base_name: str, cand_name: str, result: dict[str, Any]) -> str:
    lines = [
        f"### Eval Gate: **{result['verdict']}** (`{cand_name}` vs `{base_name}`)",
        f"- Checks: `{result['checks_total']}` | Wins (`>=+0.5 pts`): `{result['wins']}` | Failures: `{result['failures']}` | Mean delta: `{result['mean_delta_pts']:+.2f} pts`",
    ]
    if result["json_failures"]:
        lines.append(f"- JSON floor failures: {', '.join(result['json_failures'])}")
    lines.extend([
        "",
        "| Split | Metric | Baseline | Candidate | Delta | Max Drop | Status |",
        "| --- | --- | ---: | ---: | ---: | ---: | :---: |",
    ])
    for d in result["details"]:
        mark = "PASS" if d["status"] == "PASS" else "**FAIL**"
        lines.append(
            f"| `{d['split']}` | `{d['metric']}` | {d['base_val']:.1f}% | {d['cand_val']:.1f}% | "
            f"{d['delta_pts']:+.1f} | -{d['max_drop_pts']:.1f} | {mark} |"
        )
    return "\n".join(lines)


def main() -> int:
    ap = argparse.ArgumentParser(description="Automated Ship/Hold regression gate for Tales eval JSONs")
    ap.add_argument("eval_json", type=Path, help="Eval report JSON (e.g. v5_suite_eval.json or omni_v3b_eval.json)")
    ap.add_argument("--baseline", required=True, help="Baseline model key in eval_json")
    ap.add_argument("--candidate", required=True, help="Candidate model key in eval_json")
    ap.add_argument("--baseline-json", type=Path, default=None, help="Optional separate JSON holding baseline key")
    ap.add_argument("--markdown", action="store_true", help="Print Markdown table instead of JSON")
    args = ap.parse_args()

    cand_doc = json.loads(args.eval_json.read_text(encoding="utf-8"))
    base_doc = json.loads(args.baseline_json.read_text(encoding="utf-8")) if args.baseline_json else cand_doc

    if args.baseline not in base_doc:
        raise SystemExit(f"Baseline key {args.baseline!r} not found (available: {list(base_doc.keys())})")
    if args.candidate not in cand_doc:
        raise SystemExit(f"Candidate key {args.candidate!r} not found (available: {list(cand_doc.keys())})")

    res = evaluate_gate(base_doc[args.baseline], cand_doc[args.candidate])
    if args.markdown:
        print(format_markdown(args.baseline, args.candidate, res))
    else:
        print(json.dumps(res, indent=2))
    return 0 if res["verdict"] == "SHIP" else 1


if __name__ == "__main__":
    raise SystemExit(main())
