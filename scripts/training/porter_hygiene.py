#!/usr/bin/env python3
"""Invariant-checked, forward-progress-gated Porter dataset harvester & auditor.

Catches the concrete data-hygiene failure modes discovered across Waves 1-16:
  1. HP-threshold violations: rejects `escalate_low_hp` rows whose actual party
     min HP% is strictly ABOVE the active goal's `low_hp<=X%` threshold (e.g. idx296).
  2. Lazy passive `end_turn`: rejects combat `end_turn` rows when any active
     attack/spell/move option is present.
  3. Corridor oscillation & stuck loops: detects 2-step A<->B bounces, 4-step
     A-B-A-B cycles, and 3+ repeated refused commands in sequential `.porter.jsonl` logs.
  4. Forward outcome / progress gating: scores sequential `.porter.jsonl` play/combat
     steps by whether the party makes measurable progress over the next K steps
     (new [x,y] tile visited, area transition, dialogue/menu entered, combat HP
     reduced, or combat won). Optionally drops stall/dead-end steps.
  5. Campaign cap & class-prior guardrails: caps any single campaign share and
     verifies `decision_mode` / head proportions stay within tolerance of a baseline.
"""
from __future__ import annotations

import argparse
import json
import random
import re
from collections import Counter
from pathlib import Path
from typing import Any

PORTER_MINI_SYSTEM = (
    "You are Porter, the autonomous Rusty Tales tactical play delegate.\n"
    "Given the live state, active goal, and closed [OPTIONS] list, output ONLY one compact JSON object:\n"
    '{"choice":"<exact option key from [OPTIONS]>"}'
)

OPPOSITE_DIR = {
    "north": "south",
    "south": "north",
    "east": "west",
    "west": "east",
    "n": "s",
    "s": "n",
    "e": "w",
    "w": "e",
}

RE_LOW_HP_THR = re.compile(r"low_hp<=(\d+)%", re.IGNORECASE)
RE_SIDE0_HP = re.compile(r"side=0[^;\n]*?(?:Hit Points|HP)\s+\d+/\d+\s*\((\d+)%\)", re.IGNORECASE)
RE_ENEMY_HP = re.compile(r"side=1[^;\n]*?(?:Hit Points|HP)\s+(\d+)/(\d+)", re.IGNORECASE)
RE_PARTY_LINE = re.compile(r"^Party:\s*(.+)$", re.MULTILINE | re.IGNORECASE)
RE_PCT = re.compile(r"\((\d+)%\)")
RE_LOCATION = re.compile(r"Location:\s*([^|\[\n]+?)\s*\[(\-?\d+)\s*,\s*(\-?\d+)\]", re.IGNORECASE)
RE_SCREEN = re.compile(r"Screen:\s*([a-zA-Z0-9_-]+)", re.IGNORECASE)


def extract_goal_low_hp_threshold(text: str) -> int | None:
    m = RE_LOW_HP_THR.search(text)
    return int(m.group(1)) if m else None


def extract_party_min_hp_pct(text: str) -> int | None:
    pcts: list[int] = [int(x) for x in RE_SIDE0_HP.findall(text)]
    for m in RE_PARTY_LINE.finditer(text):
        pcts.extend(int(x) for x in RE_PCT.findall(m.group(1)))
    return min(pcts) if pcts else None


def extract_location(text: str) -> tuple[str | None, tuple[int, int] | None]:
    m = RE_LOCATION.search(text)
    if not m:
        return None, None
    return m.group(1).strip().lower(), (int(m.group(2)), int(m.group(3)))


def extract_screen(text: str) -> str | None:
    m = RE_SCREEN.search(text)
    return m.group(1).strip().lower() if m else None


def extract_enemy_hp_sum(text: str) -> int | None:
    matches = RE_ENEMY_HP.findall(text)
    if not matches:
        return None
    return sum(int(cur) for cur, _ in matches)


def check_row_invariants(row: dict[str, Any]) -> tuple[bool, str | None]:
    """Validate a single Porter mini-format or raw `.porter.jsonl` row.

    Returns `(ok, reject_reason)`.
    """
    head = str(row.get("head") or "")
    choice = str(row.get("gold_choice") or row.get("choice") or "").strip()
    options = row.get("valid_choices") or row.get("options") or list((row.get("criteria") or {}).keys())
    if not head or not choice:
        return False, "missing_head_or_choice"
    if options and choice not in options:
        return False, "choice_not_in_options"

    # Extract state/prompt text
    msgs = row.get("messages")
    if isinstance(msgs, list) and len(msgs) >= 2:
        text = str(msgs[1].get("content") or "")
    else:
        text = str(row.get("state") or "")

    # Invariant 1: escalate_low_hp must not fire when actual min_hp% > goal low_hp threshold
    if head == "decision_mode" and choice == "escalate_low_hp":
        thr = extract_goal_low_hp_threshold(text)
        min_hp = extract_party_min_hp_pct(text)
        if thr is not None and min_hp is not None and min_hp > thr:
            return False, f"false_escalate_low_hp(hp={min_hp}%>thr={thr}%)"

    # Invariant 2: no lazy passive end_turn when active combat options exist
    if head == "combat_action" and choice == "end_turn":
        non_end = [o for o in options if o != "end_turn"]
        if non_end:
            return False, "passive_end_turn_with_active_options"

    return True, None


def _norm_dir(choice: str) -> str | None:
    c = choice.strip().lower()
    if c in OPPOSITE_DIR:
        return c
    if c.startswith("move_"):
        d = c[5:]
        if d in OPPOSITE_DIR:
            return d
    return None


def annotate_trajectory_outcomes(
    raw_rows: list[dict[str, Any]],
    lookahead: int = 3,
) -> list[dict[str, Any]]:
    """Annotate sequential `.porter.jsonl` rows with oscillation & forward-progress flags.

    Adds `_oscillation: bool`, `_stalled_repeat: bool`, `_made_progress: bool`, `_progress_reason: str`.
    """
    visited_tiles: set[tuple[str | None, tuple[int, int]]] = set()
    parsed: list[dict[str, Any]] = []
    for r in raw_rows:
        st = str(r.get("state") or "")
        area, xy = extract_location(st)
        screen = extract_screen(st)
        enemy_hp = extract_enemy_hp_sum(st)
        parsed.append({"area": area, "xy": xy, "screen": screen, "enemy_hp": enemy_hp})

    out: list[dict[str, Any]] = []
    play_dir_history: list[str | None] = []
    refused_streak = 0

    for i, r in enumerate(raw_rows):
        rec = dict(r)
        head = str(r.get("head") or "")
        choice = str(r.get("choice") or r.get("gold_choice") or "").strip()
        refused = bool(r.get("refused"))
        cur = parsed[i]

        if cur["xy"] is not None:
            visited_tiles.add((cur["area"], cur["xy"]))

        # Track refused streak
        if refused:
            refused_streak += 1
        else:
            refused_streak = 0
        rec["_stalled_repeat"] = refused_streak >= 2

        # Detect 2-step A<->B and 4-step A-B-A-B directional oscillation on play_action
        osc = False
        if head == "play_action":
            d = _norm_dir(choice)
            if d is not None and play_dir_history:
                prev = play_dir_history[-1]
                if prev is not None and OPPOSITE_DIR.get(prev) == d:
                    osc = True
                elif (
                    len(play_dir_history) >= 3
                    and play_dir_history[-2] == d
                    and play_dir_history[-1] is not None
                    and OPPOSITE_DIR.get(play_dir_history[-1]) == d
                ):
                    osc = True
            play_dir_history.append(d)
        rec["_oscillation"] = osc

        # Forward progress over next `lookahead` rows (for play_action / combat_action)
        if head == "decision_mode":
            rec["_made_progress"] = True
            rec["_progress_reason"] = "decision_mode"
        elif refused:
            rec["_made_progress"] = False
            rec["_progress_reason"] = "refused"
        else:
            prog = False
            reason = "no_forward_change"
            window = parsed[i + 1 : min(len(parsed), i + 1 + lookahead)]
            if not window:
                # End of log: benefit of doubt if not refused and not oscillating
                prog = not osc
                reason = "tail_step" if prog else "tail_oscillation"
            else:
                for nxt in window:
                    if cur["area"] and nxt["area"] and nxt["area"] != cur["area"]:
                        prog, reason = True, "area_transition"
                        break
                    if cur["screen"] == "combat" and nxt["screen"] != "combat":
                        prog, reason = True, "combat_resolved"
                        break
                    if (
                        cur["enemy_hp"] is not None
                        and nxt["enemy_hp"] is not None
                        and nxt["enemy_hp"] < cur["enemy_hp"]
                    ):
                        prog, reason = True, "enemy_damaged"
                        break
                    if nxt["xy"] is not None and (nxt["area"], nxt["xy"]) not in visited_tiles:
                        prog, reason = True, "new_tile"
                        break
                    if cur["xy"] is not None and nxt["xy"] is not None and nxt["xy"] != cur["xy"] and not osc:
                        prog, reason = True, "moved"
                        break
                if not prog and head == "play_action" and _norm_dir(choice) is None:
                    # Non-movement interaction (talk, take, open, look, act, etc.) that wasn't refused
                    prog, reason = True, "non_move_action"
                if not prog and head == "combat_action" and choice != "end_turn":
                    # Active combat attempt (attack roll may miss, still valid tactical decision)
                    prog, reason = True, "active_combat_attempt"
            rec["_made_progress"] = prog
            rec["_progress_reason"] = reason

        out.append(rec)
    return out


def raw_porter_to_mini(
    rec: dict[str, Any],
    run_id: str,
    idx: int,
    campaign: str,
    seed: int,
    domain: str,
    provider: str,
) -> dict[str, Any] | None:
    """Convert one raw `.porter.jsonl` record into Porter mini-chat JSONL format."""
    head = str(rec.get("head") or "")
    choice = str(rec.get("choice") or "").strip()
    criteria = rec.get("criteria")
    state = str(rec.get("state") or "").strip()
    question = str(rec.get("question") or "").strip()
    if not head or not choice or not isinstance(criteria, dict) or choice not in criteria or not state:
        return None

    opt_lines = "\n".join(f"- {k}: {v}" for k, v in criteria.items())
    user_content = f"{state}\n\n[DECISION: {head}]\n{question}\n\n[OPTIONS]\n{opt_lines}\n[/OPTIONS]"
    asst_content = json.dumps({"choice": choice}, separators=(",", ":"), ensure_ascii=False)
    return {
        "id": f"{run_id}:idx{idx}:{head}",
        "provider": provider,
        "campaign": campaign,
        "seed": seed,
        "head": head,
        "domain": domain,
        "gold_choice": choice,
        "valid_choices": list(criteria.keys()),
        "made_progress": bool(rec.get("_made_progress", True)),
        "progress_reason": str(rec.get("_progress_reason", "")),
        "messages": [
            {"role": "system", "content": PORTER_MINI_SYSTEM},
            {"role": "user", "content": user_content},
            {"role": "assistant", "content": asst_content},
        ],
    }


def harvest_porter_log(
    log_path: Path,
    campaign: str,
    seed: int = 0,
    domain: str = "rpg",
    provider: str = "porter-nemotron",
    min_conf: float = 0.50,
    require_progress: bool = True,
    lookahead: int = 3,
) -> tuple[list[dict[str, Any]], dict[str, int]]:
    """Harvest invariant-checked, progress-filtered mini examples from a `.porter.jsonl` log."""
    raw_rows = [json.loads(ln) for ln in log_path.open(encoding="utf-8") if ln.strip()]
    annotated = annotate_trajectory_outcomes(raw_rows, lookahead=lookahead)
    stats: Counter[str] = Counter()
    kept: list[dict[str, Any]] = []
    run_id = log_path.stem.replace(".trace.porter", "").replace(".porter", "")

    for idx, rec in enumerate(annotated):
        stats["total_raw"] += 1
        conf = float(rec.get("confidence") or 0.0)
        if conf < min_conf:
            stats["drop_low_conf"] += 1
            continue
        if rec.get("refused"):
            stats["drop_refused"] += 1
            continue
        if rec.get("_oscillation"):
            stats["drop_oscillation"] += 1
            continue
        if rec.get("_stalled_repeat"):
            stats["drop_stalled_repeat"] += 1
            continue
        if require_progress and not rec.get("_made_progress", True):
            stats["drop_no_progress"] += 1
            continue

        mini = raw_porter_to_mini(rec, run_id, idx, campaign, seed, domain, provider)
        if mini is None:
            stats["drop_malformed"] += 1
            continue

        ok, reason = check_row_invariants(mini)
        if not ok:
            stats[f"drop_invariant:{(reason or 'unknown').split('(')[0]}"] += 1
            continue

        kept.append(mini)
        stats["kept"] += 1

    return kept, dict(stats)


def cap_campaigns(
    rows: list[dict[str, Any]],
    max_share: float = 0.22,
    seed: int = 42,
) -> tuple[list[dict[str, Any]], dict[str, int]]:
    """Downsample any single campaign exceeding `max_share` of total rows (iteratively)."""
    if not rows or max_share <= 0 or max_share >= 1.0:
        return list(rows), {}
    by_camp: dict[str, list[dict[str, Any]]] = {}
    for r in rows:
        by_camp.setdefault(str(r.get("campaign") or "unknown"), []).append(r)

    if len(by_camp) <= 1 or (1.0 / len(by_camp)) >= max_share:
        return list(rows), {}

    rng = random.Random(seed)
    trimmed: dict[str, int] = {}
    for _ in range(6):
        total = sum(len(v) for v in by_camp.values())
        cap = max(1, int(total * max_share))
        changed = False
        for c, items in by_camp.items():
            if len(items) > cap:
                rng.shuffle(items)
                trimmed[c] = trimmed.get(c, 0) + (len(items) - cap)
                by_camp[c] = items[:cap]
                changed = True
        if not changed:
            break

    out = [r for items in by_camp.values() for r in items]
    rng.shuffle(out)
    return out, trimmed


def audit_dataset(
    rows: list[dict[str, Any]],
    baseline_rows: list[dict[str, Any]] | None = None,
    max_mode_drift_pct: float = 2.0,
    max_campaign_share: float = 0.25,
) -> dict[str, Any]:
    """Audit a Porter dataset for invariants, campaign dominance, and decision_mode drift."""
    violations: Counter[str] = Counter()
    bad_ids: list[tuple[str, str]] = []
    for r in rows:
        ok, reason = check_row_invariants(r)
        if not ok:
            tag = (reason or "unknown").split("(")[0]
            violations[tag] += 1
            if len(bad_ids) < 25:
                bad_ids.append((str(r.get("id") or "?"), reason or "unknown"))

    heads = Counter(str(r.get("head") or "") for r in rows)
    camps = Counter(str(r.get("campaign") or "unknown") for r in rows)
    dm_rows = [r for r in rows if r.get("head") == "decision_mode"]
    dm_counts = Counter(str(r.get("gold_choice") or "") for r in dm_rows)
    dm_pcts = {k: round(100.0 * v / len(dm_rows), 2) for k, v in dm_counts.items()} if dm_rows else {}

    camp_warnings = [
        f"{c}={100.0 * n / len(rows):.1f}%>{max_campaign_share * 100:.0f}%"
        for c, n in camps.most_common()
        if rows and (n / len(rows)) > max_campaign_share
    ]

    drift_warnings: list[str] = []
    if baseline_rows:
        b_dm = [r for r in baseline_rows if r.get("head") == "decision_mode"]
        b_counts = Counter(str(r.get("gold_choice") or "") for r in b_dm)
        b_pcts = {k: 100.0 * v / len(b_dm) for k, v in b_counts.items()} if b_dm else {}
        for k in sorted(set(dm_pcts) | set(b_pcts)):
            delta = dm_pcts.get(k, 0.0) - b_pcts.get(k, 0.0)
            if abs(delta) > max_mode_drift_pct:
                drift_warnings.append(f"{k}: {b_pcts.get(k, 0.0):.2f}% -> {dm_pcts.get(k, 0.0):.2f}% ({delta:+.2f} pts)")

    passed = (len(violations) == 0) and (len(drift_warnings) == 0)
    return {
        "n": len(rows),
        "passed": passed,
        "violations": dict(violations),
        "sample_bad_ids": bad_ids,
        "heads": dict(heads),
        "campaigns": dict(camps.most_common()),
        "campaign_warnings": camp_warnings,
        "decision_mode_pcts": dm_pcts,
        "drift_warnings": drift_warnings,
    }


def clean_dataset(rows: list[dict[str, Any]]) -> tuple[list[dict[str, Any]], dict[str, int]]:
    """Strip any rows violating Porter invariants (false escalate_low_hp, passive end_turn, etc.)."""
    kept: list[dict[str, Any]] = []
    stats: Counter[str] = Counter()
    for r in rows:
        stats["total"] += 1
        ok, reason = check_row_invariants(r)
        if not ok:
            stats[f"drop:{(reason or 'unknown').split('(')[0]}"] += 1
            continue
        kept.append(r)
        stats["kept"] += 1
    return kept, dict(stats)


def main() -> int:
    ap = argparse.ArgumentParser(description="Invariant-checked Porter harvester & dataset auditor")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_aud = sub.add_parser("audit", help="Audit an existing Porter JSONL dataset")
    p_aud.add_argument("dataset", type=Path)
    p_aud.add_argument("--baseline", type=Path, default=None)
    p_aud.add_argument("--max-mode-drift", type=float, default=2.0)
    p_aud.add_argument("--max-campaign-share", type=float, default=0.25)

    p_cln = sub.add_parser("clean", help="Filter invariant violations out of an existing Porter JSONL dataset")
    p_cln.add_argument("dataset", type=Path)
    p_cln.add_argument("--out", type=Path, required=True)
    p_cln.add_argument("--max-campaign-share", type=float, default=0.0, help="Optional cap (e.g. 0.22) per campaign")

    p_har = sub.add_parser("harvest", help="Harvest clean mini rows from a .porter.jsonl log")
    p_har.add_argument("log", type=Path)
    p_har.add_argument("--campaign", required=True)
    p_har.add_argument("--seed", type=int, default=0)
    p_har.add_argument("--domain", default="rpg")
    p_har.add_argument("--provider", default="porter-nemotron")
    p_har.add_argument("--min-conf", type=float, default=0.50)
    p_har.add_argument("--no-progress-filter", action="store_true")
    p_har.add_argument("--out", type=Path, required=True)

    args = ap.parse_args()
    if args.cmd == "audit":
        with args.dataset.open(encoding="utf-8") as fh:
            rows = [json.loads(l) for l in fh if l.strip()]
        base = None
        if args.baseline:
            with args.baseline.open(encoding="utf-8") as fh:
                base = [json.loads(l) for l in fh if l.strip()]
        rep = audit_dataset(rows, base, max_mode_drift_pct=args.max_mode_drift, max_campaign_share=args.max_campaign_share)
        print(json.dumps(rep, indent=2))
        return 0 if rep["passed"] else 1

    if args.cmd == "clean":
        with args.dataset.open(encoding="utf-8") as fh:
            rows = [json.loads(l) for l in fh if l.strip()]
        kept, stats = clean_dataset(rows)
        trimmed: dict[str, int] = {}
        if args.max_campaign_share > 0:
            kept, trimmed = cap_campaigns(kept, max_share=args.max_campaign_share)
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("w", encoding="utf-8") as f:
            for r in kept:
                f.write(json.dumps(r, ensure_ascii=False) + "\n")
        print(json.dumps({"out": str(args.out), "stats": stats, "campaign_trimmed": trimmed}, indent=2))
        return 0

    kept, stats = harvest_porter_log(
        args.log,
        campaign=args.campaign,
        seed=args.seed,
        domain=args.domain,
        provider=args.provider,
        min_conf=args.min_conf,
        require_progress=not args.no_progress_filter,
    )
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open("w", encoding="utf-8") as f:
        for r in kept:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")
    print(json.dumps({"out": str(args.out), "stats": stats}, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
