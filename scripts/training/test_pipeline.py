#!/usr/bin/env python3
"""Unit tests for the Tales specialist training & eval hygiene pipeline."""
from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import eval_gate
import porter_hygiene
import refresh_combat_eval
import sir_harvester


class PorterHygieneTests(unittest.TestCase):
    def test_rejects_false_escalate_low_hp_above_threshold(self) -> None:
        # Mirrors real poisoned Waves 16 row idx296: low_hp<=25% while Stranger is 8/30 (27%)
        row = {
            "id": "idx296",
            "head": "decision_mode",
            "gold_choice": "escalate_low_hp",
            "valid_choices": ["continue", "escalate_low_hp"],
            "messages": [
                {"role": "system", "content": "sys"},
                {
                    "role": "user",
                    "content": (
                        "Active Goal (step 11/15, low_hp<=25%):\nFight rogue.\n"
                        "Combatants: *Stranger(side-1-member-1, side=0, [5,4], Hit Points 8/30 (27%)) ; "
                        "Rogue(side-2-member-1, side=1, [5,5], Hit Points 15/18 (83%))"
                    ),
                },
                {"role": "assistant", "content": '{"choice":"escalate_low_hp"}'},
            ],
        }
        ok, reason = porter_hygiene.check_row_invariants(row)
        self.assertFalse(ok)
        self.assertIn("false_escalate_low_hp", reason or "")

    def test_accepts_valid_escalate_low_hp_at_or_below_threshold(self) -> None:
        row = {
            "id": "idx277",
            "head": "decision_mode",
            "gold_choice": "escalate_low_hp",
            "valid_choices": ["continue", "escalate_low_hp"],
            "messages": [
                {"role": "system", "content": "sys"},
                {
                    "role": "user",
                    "content": (
                        "Active Goal (step 5/12, low_hp<=40%):\nFight rogue.\n"
                        "Combatants: *Stranger(side-1-member-1, side=0, [4,5], Hit Points 12/30 (40%))"
                    ),
                },
                {"role": "assistant", "content": '{"choice":"escalate_low_hp"}'},
            ],
        }
        ok, reason = porter_hygiene.check_row_invariants(row)
        self.assertTrue(ok, f"Expected valid, got {reason}")

    def test_rejects_passive_end_turn_when_active_options_exist(self) -> None:
        row = {
            "id": "comb1",
            "head": "combat_action",
            "gold_choice": "end_turn",
            "valid_choices": ["act_strike_1", "end_turn"],
            "messages": [{"role": "system", "content": "s"}, {"role": "user", "content": "u"}],
        }
        ok, reason = porter_hygiene.check_row_invariants(row)
        self.assertFalse(ok)
        self.assertEqual(reason, "passive_end_turn_with_active_options")

        # Allowed when end_turn is the ONLY option
        row_only = dict(row, valid_choices=["end_turn"])
        ok2, _ = porter_hygiene.check_row_invariants(row_only)
        self.assertTrue(ok2)

    def test_oscillation_and_progress_filtering(self) -> None:
        raw = [
            {"head": "play_action", "choice": "north", "confidence": 0.9, "state": "Screen: play | Location: Town [5,5] facing north", "question": "q", "criteria": {"north": "go n", "south": "go s"}},
            {"head": "play_action", "choice": "south", "confidence": 0.9, "state": "Screen: play | Location: Town [5,4] facing north", "question": "q", "criteria": {"north": "go n", "south": "go s"}},
            {"head": "play_action", "choice": "east", "confidence": 0.9, "state": "Screen: play | Location: Town [5,5] facing south", "question": "q", "criteria": {"east": "go e", "west": "go w"}},
            {"head": "play_action", "choice": "east", "confidence": 0.9, "state": "Screen: play | Location: Town [6,5] facing east", "question": "q", "criteria": {"east": "go e", "west": "go w"}},
        ]
        ann = porter_hygiene.annotate_trajectory_outcomes(raw, lookahead=2)
        self.assertFalse(ann[0]["_oscillation"])
        self.assertTrue(ann[1]["_oscillation"])   # north -> south bounce!
        self.assertFalse(ann[2]["_oscillation"])
        self.assertTrue(ann[2]["_made_progress"])  # reaches new tile [6,5]

    def test_campaign_cap_trims_dominant_campaign(self) -> None:
        rows = (
            [{"campaign": "dominant", "id": f"d{i}"} for i in range(60)]
            + [{"campaign": f"other{c}", "id": f"o{c}_{i}"} for c in range(5) for i in range(8)]
        )
        capped, trimmed = porter_hygiene.cap_campaigns(rows, max_share=0.25, seed=42)
        self.assertIn("dominant", trimmed)
        dom_n = sum(1 for r in capped if r["campaign"] == "dominant")
        self.assertLessEqual(dom_n / len(capped), 0.26)


class SirHarvesterTests(unittest.TestCase):
    def test_validate_sir_rewrite_guards(self) -> None:
        ok, reason = sir_harvester.validate_sir_rewrite("choose no", ["ask yes"])
        self.assertFalse(ok)
        self.assertEqual(reason, "polarity_flip_no_to_yes")

        ok2, reason2 = sir_harvester.validate_sir_rewrite("down", ["south"])
        self.assertFalse(ok2)
        self.assertEqual(reason2, "vertical_cardinal_guess")

        ok3, reason3 = sir_harvester.validate_sir_rewrite("leave town", ["act leave_town"])
        self.assertTrue(ok3, f"Unexpected reject: {reason3}")

        ok4, reason4 = sir_harvester.validate_sir_rewrite("tick 1", ["next-call"])
        self.assertFalse(ok4)
        self.assertEqual(reason4, "unsafe_transition_rewrite")

        ok5, reason5 = sir_harvester.validate_sir_rewrite("start next call", ["next-call"])
        self.assertTrue(ok5, f"Unexpected reject: {reason5}")

    def test_harvest_live_sir_log(self) -> None:
        room = "[ROOM STATE]\nSCREEN: play | AREA: Britain (britain)\nCAMPAIGN_ACTIONS: act leave_town(\"Leave Town\")\n[/ROOM STATE]"
        records = [
            # Accepted command -> KEEP
            {"ok": True, "raw_command": "leave town", "kind": "command", "cmds": ["act leave_town"], "executed_cmds": ["act leave_town"], "auto_accepted": True, "room_context": room, "area": "britain", "screen": "play"},
            # Duplicate -> DROP
            {"ok": True, "raw_command": "leave town", "kind": "command", "cmds": ["act leave_town"], "executed_cmds": ["act leave_town"], "auto_accepted": True, "room_context": room, "area": "britain", "screen": "play"},
            # Refused command -> DROP
            {"ok": True, "raw_command": "cast heal", "kind": "command", "cmds": ["cast party1 heal"], "executed_cmds": ["cast party1 heal"], "auto_accepted": False, "room_context": room},
            # Missing room_context (legacy log) -> DROP
            {"ok": True, "raw_command": "choose no", "kind": "command", "cmds": ["ask no"], "executed_cmds": ["ask no"], "auto_accepted": True},
            # Polarity flip even if marked auto_accepted -> DROP by invariant
            {"ok": True, "raw_command": "choose no", "kind": "command", "cmds": ["ask yes"], "executed_cmds": ["ask yes"], "auto_accepted": True, "room_context": room},
            # Unaudited clarify -> DROP by default
            {"ok": True, "raw_command": "down", "kind": "clarify", "msg": "No vertical exit here.", "room_context": room},
            # Audited unmapped_intent -> KEEP
            {"ok": True, "raw_command": "kick door", "kind": "unmapped_intent", "verb": "kick", "item": None, "target": "door_1", "reason": "no kick verb", "audited_ok": True, "room_context": room},
        ]
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "test.sir.jsonl"
            p.write_text("\n".join(json.dumps(r) for r in records) + "\n", encoding="utf-8")
            kept, stats = sir_harvester.harvest_sir_logs([p])
            self.assertEqual(len(kept), 2)
            self.assertEqual(stats["kept:command"], 1)
            self.assertEqual(stats["kept:unmapped_intent"], 1)
            self.assertEqual(stats["drop_duplicate"], 1)
            self.assertEqual(stats["drop_command_not_auto_accepted"], 1)
            self.assertEqual(stats["drop_missing_room_context"], 1)
            self.assertEqual(stats["drop_invariant:polarity_flip_no_to_yes"], 1)
            self.assertEqual(stats["drop_unaudited_clarify"], 1)


class CombatEvalAndGateTests(unittest.TestCase):
    def test_refresh_combat_eval_strips_stale_passive_end_turn(self) -> None:
        rows = [
            {"id": "1", "head": "play_action", "gold_choice": "north", "valid_choices": ["north"]},
            {"id": "2", "head": "combat_action", "campaign": "u4", "gold_choice": "end_turn", "valid_choices": ["act_strike", "end_turn"]},
            {"id": "3", "head": "combat_action", "campaign": "u4", "gold_choice": "act_strike", "valid_choices": ["act_strike", "end_turn"]},
            {"id": "4", "head": "combat_action", "campaign": "wiz7", "gold_choice": "end_turn", "valid_choices": ["end_turn"]},
        ]
        active, stale, rep = refresh_combat_eval.filter_active_combat_rows(rows)
        self.assertEqual(len(active), 2)
        self.assertEqual(len(stale), 1)
        self.assertEqual(rep["dropped_stale_passive_end_turn"], 1)

    def test_eval_gate_holds_regressed_and_ships_improved(self) -> None:
        base = {
            "porter_rpg": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.985}, "play_action": {"acc": 0.665, "calib": {"p>=0.80": {"acc": 0.766}}}}},
            "porter_wiz7": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.993}, "play_action": {"acc": 0.661}}},
            "sir_rpg": {"json_pct": 100.0, "class_acc": 0.849, "cmd_exact": 0.874},
            "sir_v3_surface": {"json_pct": 100.0, "class_acc": 0.776, "cmd_exact": 0.439},
        }
        # Regressed candidate (like Omni-v3: -5.9 on sir_rpg, -3.4 on wiz7 mode) -> HOLD
        bad = {
            "porter_rpg": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.994}, "play_action": {"acc": 0.658, "calib": {"p>=0.80": {"acc": 0.789}}}}},
            "porter_wiz7": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.959}, "play_action": {"acc": 0.668}}},
            "sir_rpg": {"json_pct": 100.0, "class_acc": 0.790, "cmd_exact": 0.825},
            "sir_v3_surface": {"json_pct": 100.0, "class_acc": 1.000, "cmd_exact": 1.000},
        }
        # Balanced candidate (like Omni-v3b) -> SHIP
        good = {
            "porter_rpg": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.989}, "play_action": {"acc": 0.677, "calib": {"p>=0.80": {"acc": 0.778}}}}},
            "porter_wiz7": {"json_pct": 100.0, "heads": {"decision_mode": {"acc": 0.986}, "play_action": {"acc": 0.658}}},
            "sir_rpg": {"json_pct": 100.0, "class_acc": 0.823, "cmd_exact": 0.854},
            "sir_v3_surface": {"json_pct": 100.0, "class_acc": 0.931, "cmd_exact": 0.927},
        }
        r_bad = eval_gate.evaluate_gate(base, bad)
        self.assertEqual(r_bad["verdict"], "HOLD")
        self.assertGreaterEqual(r_bad["failures"], 2)

        r_good = eval_gate.evaluate_gate(base, good)
        self.assertEqual(r_good["verdict"], "SHIP")
        self.assertEqual(r_good["failures"], 0)


if __name__ == "__main__":
    unittest.main()
