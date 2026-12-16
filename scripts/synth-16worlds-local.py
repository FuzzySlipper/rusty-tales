#!/usr/bin/env python3
"""
Local batched synthetic dataset generator for Osiris (Model B) & Sir (Model A)
across 16 diverse systemic micro-worlds (strictly disjoint from held-out eval
worlds `alchemy-cellar-eval` and `alchemist-attic`), using a strong local
Lemonade teacher (e.g. Qwen4-35B-A3B-GGUF-UD-Q8_K_XL on den-nimo).

Reuses SYNTH_WORLDS, prompt formatters, and strict closed-vocabulary validators
directly from scripts/colab/osiris_sir_synth_datagen.ipynb so SFT formatting
stays byte-identical to `interaction-coverage-core.ts` and `parser-router-core.ts`.
"""

from __future__ import annotations

import argparse
import json
import random
import re
import sys
import time
import urllib.error
import urllib.request
from collections import Counter
from pathlib import Path
from typing import Any


REPO_ROOT = Path(__file__).resolve().parent.parent
NOTEBOOK_PATH = REPO_ROOT / "scripts" / "colab" / "osiris_sir_synth_datagen.ipynb"


def load_notebook_helpers() -> dict[str, Any]:
    nb = json.loads(NOTEBOOK_PATH.read_text(encoding="utf-8"))
    ns: dict[str, Any] = {}
    # Cell 3: SYNTH_WORLDS; Cell 4: prompts, formatters, validators, enumerator
    exec("".join(nb["cells"][3]["source"]), ns)
    exec("".join(nb["cells"][4]["source"]), ns)
    # Extract build_room_state_for_world + validate_sir_pair from Cell 7 up to `if RUN_SIR:`
    c7 = "".join(nb["cells"][7]["source"])
    prefix = c7.split("if RUN_SIR:")[0]
    # Remove top-level OUT_DIR references in Cell 7 header
    filtered_lines = [
        ln for ln in prefix.splitlines()
        if not ln.startswith(("sir_out_path", "sir_ckpt_path", "completed_sir"))
    ]
    exec("\n".join(filtered_lines), ns)
    return ns


STRICT_OSIRIS_TEACHER_ADDENDUM = """

ADDITIONAL TEACHER QUALITY RULES (FOLLOW STRICTLY):
- CHECK THE VERB LITERALLY. Players try random verbs on arbitrary objects.
  * If the verb does NOT physically apply to this subject + target (for example: `ring` a hammer on a lens, `heat` a lodestone on a latch, `cut` a glass jar on a lens, `pour` a solid basket/rope/metal item, `strike` a soft waterskin/cloth on thick ice, `open` a drying rack/brazier), you MUST emit `{"verdict":"invalid","reason":"..."}`.
  * NEVER invent an action from a different verb or a different object not in `[INTERACTION]`.
- VERIFY THE RECIPIENT (`"to"`): if a fragile subject (e.g. chalk, glass) would break against a hard target (e.g. anvil, stone hearth), do NOT apply `shattered` to the hard target! Either apply it to `"subject"` if meaningful, or emit `"invalid"`.
- BE HONEST ABOUT `missing_vocabulary`: if the verb + subject + target genuinely causes a clear physical change (e.g., pouring oil onto a cold brazier to fuel it without igniting it yet, lubricating a rusty hinge with grease, tying a rope to a hook, neutralizing acid with lime when no `neutralized` state exists), emit `{"verdict":"missing_vocabulary", ...}` instead of faking a wrong stimulus/condition!
- CALIBRATION: in an open grid of arbitrary `(verb, subject, target)` combos, MOST (~70-80%) are `"invalid"`. Be skeptical—when in doubt between `matched` and `invalid`, choose `"invalid"`.
- Output ONLY the single JSON object with exact schema keys (`verdict`, and for `matched`: `operations` with `op` & `to`, `consume_subject`, `text`)."""


FIXED_SIR_GEN_SYSTEM = """You generate realistic, messy RPG player chat/parser inputs and exact Rusty Tales Semantic Input Router JSON labels.

Given a [ROOM STATE] and a requested [TARGET_KIND] (`command`, `clarify`, or `unmapped_intent`), output ONLY ONE compact JSON object with NO markdown fences and NO extra commentary:
{"input": "<messy natural-language human input with casual phrasing, shorthand, slang, or light typos>", "output": <exact RouterOutput JSON>}

EXACT ALLOWED `output` SCHEMAS (MUST MATCH ONE OF THESE 3 VERBATIM):
1) When TARGET_KIND is `command`:
   {"kind":"command","cmds":["<exact tales command>", ...]}
   - Every command in `cmds` MUST use exact commands, directions, item IDs, or object IDs present in [ROOM STATE] (1 to 2 commands; e.g. `look`, `map`, `north`, `south`, `east`, `west`, `take <floor_item_id>`, `examine <obj_id>`, `interact <obj_id>`, `use <inv_item_id> on <obj_id>`).
   - If the target object is NOT adjacent (`d=2` or `d=3`), ONLY emit `examine <obj_id>` OR a single step toward it + action if unambiguous—never emit `interact`/`use` on a non-adjacent object unless preceded by a legal step.
2) When TARGET_KIND is `clarify`:
   {"kind":"clarify","msg":"<concise 1-sentence reason or question>"}
   - Use when the player's messy input is ambiguous, names an item/object NOT in [ROOM STATE], tries to walk into a blocked direction, or lacks a required item.
3) When TARGET_KIND is `unmapped_intent`:
   {"kind":"unmapped_intent","verb":"<lowercase single verb>","item":"<exact inv item_id or null>","target":"<exact object_id or null>","reason":"<short phrase>"}
   - Use when the player attempts a plausible physical interaction with REAL items/objects present in [ROOM STATE] (e.g. smash, freeze, melt, pour, ring, pry, douse, cut, ignite, kick, throw), where NO matching verb exists in [ROOM STATE].

Be creative, varied, and human-like in `input` (casual phrasing, abbreviations, typos, indirect requests, RPG idioms)."""


def call_lemonade(
    url: str,
    model: str,
    system: str,
    user: str,
    temperature: float,
    max_tokens: int,
    top_p: float = 0.9,
    retries: int = 3,
) -> str:
    payload = {
        "model": model,
        "messages": [
            {"role": "system", "content": system},
            {"role": "user", "content": user},
        ],
        "temperature": temperature,
        "top_p": top_p,
        "max_tokens": max_tokens,
        "chat_template_kwargs": {"enable_thinking": False},
    }
    data = json.dumps(payload).encode("utf-8")
    last_err: Exception | None = None
    for attempt in range(retries):
        try:
            req = urllib.request.Request(
                url,
                data=data,
                headers={"Content-Type": "application/json"},
            )
            with urllib.request.urlopen(req, timeout=180) as resp:
                body = json.loads(resp.read().decode("utf-8"))
            return (body["choices"][0]["message"].get("content") or "").strip()
        except Exception as exc:
            last_err = exc
            time.sleep(2.0 * (attempt + 1))
    raise RuntimeError(f"Lemonade request failed after {retries} attempts: {last_err}")


def validate_sir_grounded(
    raw: str,
    target_kind: str,
    w: dict[str, Any],
    legal_cmds: list[str],
    inv_ids: set[str],
    obj_ids: set[str],
    floor_id: str,
    base_validator,
) -> tuple[str, dict[str, Any]] | None:
    parsed = base_validator(raw)
    if not parsed:
        return None
    inp, out = parsed
    kind = out["kind"]
    if kind != target_kind:
        # Allow clarify/unmapped_intent flexibility only if well-formed? No, enforce requested kind for clean balance!
        return None
    if kind == "command":
        legal_set = set(legal_cmds)
        allowed_dirs = {"north", "south", "east", "west", "n", "s", "e", "w"}
        for cmd in out["cmds"]:
            c_low = cmd.strip().lower()
            if c_low in legal_set or c_low in allowed_dirs or c_low in {"look", "map", f"take {floor_id}"}:
                continue
            # Also allow examine <obj_id>, interact <obj_id>, use <inv_id> on <obj_id> if entities exist
            m_ex = re.fullmatch(r"(examine|interact)\s+([a-z0-9_]+)", c_low)
            if m_ex and m_ex.group(2) in obj_ids:
                continue
            m_use = re.fullmatch(r"use\s+([a-z0-9_]+)\s+on\s+([a-z0-9_]+)", c_low)
            if m_use and m_use.group(1) in inv_ids and m_use.group(2) in obj_ids:
                continue
            return None
    elif kind == "unmapped_intent":
        it = out.get("item")
        tg = out.get("target")
        if it is not None and it not in inv_ids and it != floor_id:
            return None
        if tg is not None and tg not in obj_ids and tg not in inv_ids:
            return None
        if it is None and tg is None:
            return None
    return inp, out


def build_room_state_detailed(w: dict[str, Any], rng: random.Random):
    px, py = rng.choice([(2, 2), (2, 3), (3, 2), (3, 3)])
    facing = rng.choice(["north", "south", "east", "west"])
    inv_items = rng.sample(w["items"], min(4, len(w["items"])))
    inv_ids = {x["id"] for x in inv_items}
    has_floor = rng.random() < 0.70
    floor_item = rng.choice([x for x in w["items"] if x["id"] not in inv_ids] or w["items"]) if has_floor else None
    floor_id = floor_item["id"] if floor_item else ""

    # Randomize 1-2 blocked directions so movement & clarify examples stay varied
    dirs = ["north", "south", "east", "west"]
    blocked_dirs = set(rng.sample(dirs, rng.choice([1, 1, 2])))
    adj_tiles_str = ", ".join(f"{d}={'blocked(wall)' if d in blocked_dirs else 'floor'}" for d in dirs)
    open_dirs = [d for d in dirs if d not in blocked_dirs]

    obj_ids = {ob["id"] for ob in w["objects"]}
    legal_cmds = ["look", "map", *open_dirs]
    if floor_item:
        legal_cmds.append(f"take {floor_id}")

    objs_shuffled = list(w["objects"])
    rng.shuffle(objs_shuffled)
    obj_lines = []
    adj_objs = []
    far_objs = []
    for ob in objs_shuffled:
        d = abs(ob["at"][0] - px) + abs(ob["at"][1] - py)
        adj = "adj" if d <= 1 else f"d={d}"
        if d <= 1:
            adj_objs.append(ob["id"])
        else:
            far_objs.append(ob["id"])
        conds = f" [{','.join(ob['conds'])}]" if ob.get("conds") else ""
        verbs = [f"examine {ob['id']}"]
        if d <= 1:
            verbs.append(f"interact {ob['id']}")
            for it in inv_items[:2]:
                verbs.append(f"use {it['id']} on {ob['id']}")
        legal_cmds.extend(verbs)
        obj_lines.append(
            f'  - {ob["id"]} "{ob["name"]}"{conds} at [{ob["at"][0]},{ob["at"][1]}] ({adj}) | verbs: {", ".join(verbs[:4])}'
        )

    inv_str = ", ".join(f'{it["id"]} "{it["name"]}"' for it in inv_items)
    floor_line = (
        f'FLOOR_ITEMS: {floor_item["id"]} "{floor_item["name"]}" at [{px},{py}] (here; use: take {floor_item["id"]})'
        if floor_item
        else "FLOOR_ITEMS: none"
    )
    room = "\n".join([
        "[ROOM STATE]",
        f"SCREEN: play | AREA: {w['areaName']} ({w['moduleId']}) | POS: [{px},{py}] facing {facing}",
        f"ADJACENT_TILES: {adj_tiles_str}",
        f"INVENTORY: {inv_str}",
        floor_line,
        "OBJECTS:",
        *obj_lines,
        "[/ROOM STATE]",
    ])
    meta = {
        "open_dirs": open_dirs,
        "blocked_dirs": sorted(blocked_dirs),
        "adj_objs": adj_objs,
        "far_objs": far_objs,
        "has_floor": has_floor,
    }
    return room, legal_cmds, inv_ids, obj_ids, floor_id, meta


def pick_sir_hint(target_kind: str, meta: dict[str, Any], rng: random.Random) -> str:
    if target_kind == "command":
        patterns = [
            "Write a casual single-action human input mapping to ONE `examine <obj_id>` command (pick an interesting object from [ROOM STATE]).",
            f"Write a casual human movement or inspection input mapping to ONE of: `look`, `map`, or moving toward an open direction ({', '.join(meta['open_dirs'])}).",
        ]
        if meta["adj_objs"]:
            patterns.append(
                f"Write a messy human input mapping to ONE `interact <obj_id>` command on an adjacent object ({', '.join(meta['adj_objs'])})."
            )
            patterns.append(
                f"Write a messy human input mapping to ONE `use <inv_item_id> on <obj_id>` command using an inventory item on an adjacent object ({', '.join(meta['adj_objs'])})."
            )
        if meta["has_floor"]:
            patterns.append(
                "Write a casual human input mapping to ONE `take <floor_item_id>` command (just grabbing the floor item, no second command)."
            )
            patterns.append(
                "Write a casual two-part human input mapping to 2 commands (e.g. `take <floor_item_id>` then `examine` or `use`)."
            )
        return rng.choice(patterns)
    if target_kind == "clarify":
        patterns = [
            f"Write a human input trying to walk into a BLOCKED direction ({', '.join(meta['blocked_dirs'])}) so the router returns `clarify` explaining the wall blocks that way.",
            "Write a human input referencing an item or object that is NOT in [ROOM STATE] (e.g. a sword, potion, barrel, door, or NPC that isn't here) so the router returns `clarify`.",
            "Write a vague/ambiguous human input (e.g. 'use the thing on it' or 'grab the stuff' when multiple items/objects exist) so the router returns `clarify` asking which one.",
            "Write a human input trying to use an item the player does NOT have in INVENTORY (e.g. an item on the floor or absent) so the router returns `clarify`.",
        ]
        return rng.choice(patterns)
    patterns = [
        "Write a plausible physical world interaction using a REAL inventory item and a REAL object from [ROOM STATE] with a physical verb NOT listed in [ROOM STATE] (e.g. smash, melt, freeze, pour, ring, cut, pry, ignite, douse, scrub) so the router returns `unmapped_intent`.",
        "Write a plausible unary physical action on a REAL object from [ROOM STATE] without an item (e.g. kick, push, pull, shake, listen to, climb, break) where no matching verb exists in [ROOM STATE], returning `unmapped_intent` with item=null.",
        "Write a plausible two-item physical combination using two REAL inventory items from [ROOM STATE] (e.g. combine, wrap, soak, light, grind) returning `unmapped_intent`.",
    ]
    return rng.choice(patterns)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="http://192.168.1.23:13305/v1/chat/completions")
    ap.add_argument("--model", default="Qwen4-35B-A3B-GGUF-UD-Q8_K_XL")
    ap.add_argument("--out-dir", default="/mnt/den-nas-dev/gpu-lab/synth-16worlds-qwen4")
    ap.add_argument("--osiris-per-world", type=int, default=120)
    ap.add_argument("--sir-per-world", type=int, default=100)
    ap.add_argument("--skip-osiris", action="store_true")
    ap.add_argument("--skip-sir", action="store_true")
    ap.add_argument("--smoke", action="store_true", help="Run 10 Osiris + 10 Sir samples and print them")
    ap.add_argument("--seed", type=int, default=2026)
    args = ap.parse_args()

    ns = load_notebook_helpers()
    worlds = ns["SYNTH_WORLDS"]
    model_b_student_sys = ns["MODEL_B_SYSTEM_PROMPT"]
    parser_student_sys = ns["PARSER_SYSTEM_PROMPT"]
    format_model_b_user_prompt = ns["format_model_b_user_prompt"]
    validate_model_b_json = ns["validate_model_b"]
    enumerate_world_tuples = ns["enumerate_world_tuples"]
    validate_sir_pair = ns["validate_sir_pair"]

    osiris_teacher_sys = model_b_student_sys + STRICT_OSIRIS_TEACHER_ADDENDUM

    if args.smoke:
        print(f"=== SMOKE TEST ({args.model}) ===", flush=True)
        w0 = worlds[0]
        tuples = enumerate_world_tuples(w0, 10, seed=args.seed)
        ok_o, bad_o = 0, 0
        vc = Counter()
        t0 = time.perf_counter()
        for tup in tuples:
            u = format_model_b_user_prompt(w0, tup)
            raw = call_lemonade(args.url, args.model, osiris_teacher_sys, u, temperature=0.1, max_tokens=420)
            parsed, err = validate_model_b_json(raw, w0)
            if parsed:
                ok_o += 1
                vc[parsed["verdict"]] += 1
                print(f"  [OK {parsed['verdict']:18s}] {tup['verb']} {tup['subjectId']} -> {tup['targetId']} | {json.dumps(parsed)[:150]}", flush=True)
            else:
                bad_o += 1
                print(f"  [ERR {err}] {tup['verb']} {tup['subjectId']} -> {tup['targetId']} | raw={raw[:140]}", flush=True)
        print(f"Osiris smoke: {ok_o}/10 valid, verdicts={dict(vc)}, {time.perf_counter()-t0:.1f}s\n", flush=True)

        rng = random.Random("sir-smoke-2026")
        ok_s, bad_s = 0, 0
        kc = Counter()
        t1 = time.perf_counter()
        plan = ["command"] * 6 + ["clarify"] * 2 + ["unmapped_intent"] * 2
        for tk in plan:
            room_txt, legal_cmds, inv_ids, obj_ids, floor_id, meta = build_room_state_detailed(w0, rng)
            hint = pick_sir_hint(tk, meta, rng)
            u = f'{room_txt}\n\n[TARGET_KIND: {tk}]\n{hint}\nEmit ONLY the JSON {{"input": ..., "output": ...}}.'
            raw = call_lemonade(args.url, args.model, FIXED_SIR_GEN_SYSTEM, u, temperature=0.75, max_tokens=260)
            res = validate_sir_grounded(raw, tk, w0, legal_cmds, inv_ids, obj_ids, floor_id, validate_sir_pair)
            if res:
                ok_s += 1
                kc[res[1]["kind"]] += 1
                print(f"  [OK {res[1]['kind']:15s}] in={res[0]!r} => {json.dumps(res[1])}", flush=True)
            else:
                bad_s += 1
                print(f"  [ERR want={tk}] raw={raw[:180]}", flush=True)
        print(f"Sir smoke: {ok_s}/10 valid, kinds={dict(kc)}, {time.perf_counter()-t1:.1f}s", flush=True)
        return

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    osiris_out = out_dir / "osiris-synth-16worlds-qwen4.jsonl"
    osiris_ckpt = out_dir / "osiris-completed-worlds.json"
    sir_out = out_dir / "sir-synth-16worlds-qwen4.jsonl"
    sir_ckpt = out_dir / "sir-completed-worlds.json"
    manifest_path = out_dir / "synth-manifest.json"

    completed_o = set(json.loads(osiris_ckpt.read_text())) if osiris_ckpt.exists() else set()
    completed_s = set(json.loads(sir_ckpt.read_text())) if sir_ckpt.exists() else set()

    if not args.skip_osiris:
        print(f"=== STAGE 1: OSIRIS ({len(worlds)} worlds x {args.osiris_per_world} tuples) ===", flush=True)
        for w_idx, w in enumerate(worlds, 1):
            wid = w["moduleId"]
            if wid in completed_o:
                print(f"[Osiris {w_idx}/{len(worlds)}] Skipping completed: {wid}", flush=True)
                continue
            tw = time.perf_counter()
            tuples = enumerate_world_tuples(w, args.osiris_per_world, seed=args.seed)
            written = []
            vc = Counter()
            errs = Counter()
            for idx, tup in enumerate(tuples):
                u = format_model_b_user_prompt(w, tup)
                raw = call_lemonade(args.url, args.model, osiris_teacher_sys, u, temperature=0.1, max_tokens=420)
                parsed, err = validate_model_b_json(raw, w)
                if not parsed:
                    errs[err or "unknown"] += 1
                    continue
                vc[parsed["verdict"]] += 1
                blast = "none"
                if parsed["verdict"] == "matched":
                    tos = {op["to"] for op in parsed["operations"]}
                    if "adjacent" in tos:
                        blast = "adjacent"
                    elif "cell" in tos:
                        blast = "cell"
                row = {
                    "schema": "tales-model-b-sft-v2",
                    "tupleId": f"{wid}-{idx}",
                    "moduleId": wid,
                    "verdict": parsed["verdict"],
                    "blastRadius": blast,
                    "auditStatus": "auto",
                    "auditOverride": False,
                    "provider": f"lemonade:{args.model}",
                    "tuple": tup,
                    "label": parsed,
                    "messages": [
                        {"role": "system", "content": model_b_student_sys},
                        {"role": "user", "content": u},
                        {"role": "assistant", "content": json.dumps(parsed, ensure_ascii=False, separators=(",", ":"))},
                    ],
                }
                written.append(json.dumps(row, ensure_ascii=False))
            with osiris_out.open("a", encoding="utf-8") as fh:
                for ln in written:
                    fh.write(ln + "\n")
            completed_o.add(wid)
            osiris_ckpt.write_text(json.dumps(sorted(completed_o), indent=2))
            dt = time.perf_counter() - tw
            print(
                f"[Osiris {w_idx}/{len(worlds)}] {wid}: valid={len(written)}/{len(tuples)} "
                f"verdicts={dict(vc)} errs={dict(errs)} ({dt:.1f}s, {dt/max(1,len(tuples)):.2f}s/row)",
                flush=True,
            )

    if not args.skip_sir:
        print(f"\n=== STAGE 2: SIR ({len(worlds)} worlds x {args.sir_per_world} pairs) ===", flush=True)
        for w_idx, w in enumerate(worlds, 1):
            wid = w["moduleId"]
            if wid in completed_s:
                print(f"[Sir {w_idx}/{len(worlds)}] Skipping completed: {wid}", flush=True)
                continue
            tw = time.perf_counter()
            rng = random.Random(f"sir-qwen4:{wid}:{args.seed}")
            n_cmd = int(args.sir_per_world * 0.40)
            n_clr = int(args.sir_per_world * 0.35)
            n_unm = args.sir_per_world - n_cmd - n_clr
            plan = ["command"] * n_cmd + ["clarify"] * n_clr + ["unmapped_intent"] * n_unm
            rng.shuffle(plan)

            written = []
            kc = Counter()
            rejected = 0
            for tk in plan:
                room_txt, legal_cmds, inv_ids, obj_ids, floor_id, meta = build_room_state_detailed(w, rng)
                hint = pick_sir_hint(tk, meta, rng)
                u = f'{room_txt}\n\n[TARGET_KIND: {tk}]\n{hint}\nEmit ONLY the JSON {{"input": ..., "output": ...}}.'
                raw = call_lemonade(args.url, args.model, FIXED_SIR_GEN_SYSTEM, u, temperature=0.75, max_tokens=260)
                res = validate_sir_grounded(raw, tk, w, legal_cmds, inv_ids, obj_ids, floor_id, validate_sir_pair)
                if not res:
                    rejected += 1
                    continue
                player_inp, router_out = res
                kc[router_out["kind"]] += 1
                row = {
                    "schema": "tales-parser-sft-v2",
                    "moduleId": wid,
                    "kind": router_out["kind"],
                    "provider": f"lemonade:{args.model}",
                    "messages": [
                        {"role": "system", "content": parser_student_sys},
                        {"role": "user", "content": f"{room_txt}\n\n[INPUT]\n{player_inp}\n[/INPUT]"},
                        {"role": "assistant", "content": json.dumps(router_out, ensure_ascii=False, separators=(",", ":"))},
                    ],
                }
                written.append(json.dumps(row, ensure_ascii=False))
            with sir_out.open("a", encoding="utf-8") as fh:
                for ln in written:
                    fh.write(ln + "\n")
            completed_s.add(wid)
            sir_ckpt.write_text(json.dumps(sorted(completed_s), indent=2))
            dt = time.perf_counter() - tw
            print(
                f"[Sir {w_idx}/{len(worlds)}] {wid}: valid={len(written)}/{len(plan)} "
                f"kinds={dict(kc)} rejected={rejected} ({dt:.1f}s, {dt/max(1,len(plan)):.2f}s/row)",
                flush=True,
            )

    # Write final manifest
    o_rows = [json.loads(ln) for ln in osiris_out.open(encoding="utf-8")] if osiris_out.exists() else []
    s_rows = [json.loads(ln) for ln in sir_out.open(encoding="utf-8")] if sir_out.exists() else []
    manifest = {
        "teacherModel": args.model,
        "url": args.url,
        "worlds": [w["moduleId"] for w in worlds],
        "osiris": {
            "file": str(osiris_out),
            "total": len(o_rows),
            "byVerdict": dict(Counter(r["verdict"] for r in o_rows)),
            "byModule": dict(Counter(r["moduleId"] for r in o_rows)),
        },
        "sir": {
            "file": str(sir_out),
            "total": len(s_rows),
            "byKind": dict(Counter(r["kind"] for r in s_rows)),
            "byModule": dict(Counter(r["moduleId"] for r in s_rows)),
        },
    }
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print("\n=== SYNTH MANIFEST ===")
    print(json.dumps(manifest, indent=2), flush=True)


if __name__ == "__main__":
    main()
