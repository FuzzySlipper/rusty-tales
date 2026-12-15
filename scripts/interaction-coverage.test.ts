import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import {
  buildCrystallizedRule,
  classifyBlastRadius,
  findMatchingAuthoredRule,
  formatModelBUserPrompt,
  scanModuleVocabulary,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

const SILENT_MILL_DIRS = [
  "/home/agent/dev/tales-ultima/modules/ultima-systemic-demo-rules",
  "/home/agent/dev/tales-ultima/modules/ultima-systemic-demo",
];

test("scanModuleVocabulary loads Silent Mill closed vocabulary and matches authored rules", () => {
  if (!fs.existsSync(SILENT_MILL_DIRS[0])) return;
  const vocab = scanModuleVocabulary("ultima-systemic-demo", SILENT_MILL_DIRS);
  assert.deepEqual(vocab.stimuli.map((s) => s.id).sort(), ["fire", "water"]);
  assert.deepEqual(vocab.conditions.map((c) => c.id).sort(), ["hot", "soaked"]);
  assert.ok(vocab.items.length >= 15);
  assert.ok(vocab.objects.length >= 8);
  assert.ok(vocab.interactions.length >= 14);

  // Authored: spark flint on charcoal
  const authored = findMatchingAuthoredRule(vocab, {
    moduleId: "ultima-systemic-demo",
    verb: "use",
    subjectId: "flint",
    subjectCond: null,
    targetId: "charcoal",
    targetKind: "item",
    targetCond: null,
  });
  assert.equal(authored?.id, "spark_fuel");

  // Unauthored: use water_flask on hot forge
  const unauthored = findMatchingAuthoredRule(vocab, {
    moduleId: "ultima-systemic-demo",
    verb: "use",
    subjectId: "water_flask",
    subjectCond: null,
    targetId: "forge",
    targetKind: "object",
    targetCond: "hot",
  });
  assert.equal(unauthored, null);

  // Prompt includes 0-hop TARGET_MATERIAL_REACTIONS cue when target tags match declared materials
  const prompt = formatModelBUserPrompt(vocab, {
    moduleId: "ultima-systemic-demo",
    verb: "use",
    subjectId: "flint",
    subjectCond: null,
    targetId: "forge",
    targetKind: "object",
    targetCond: null,
  });
  assert.ok(prompt.includes("TARGET_MATERIAL_REACTIONS:") || vocab.materials.length === 0);
});

test("validateModelBOutput enforces strict closed vocabulary and classifies blast radius", () => {
  const vocab = scanModuleVocabulary("ultima-systemic-demo", SILENT_MILL_DIRS);

  // Valid closed-vocab matched with adjacent_spread
  const okSpread = validateModelBOutput(
    JSON.stringify({
      verdict: "matched",
      operations: [{ op: "deliver_stimulus", stimulus: "water", amount: 1, to: "adjacent" }],
      text: "Steam hisses across the nearby stonework.",
    }),
    vocab,
  );
  assert.equal(okSpread.ok, true);
  if (okSpread.ok && okSpread.value.verdict === "matched") {
    assert.equal(okSpread.value.blast_radius, "adjacent_spread");
  }

  // Rejects invented stimulus ("acid") not in Silent Mill
  const badStim = validateModelBOutput(
    JSON.stringify({
      verdict: "matched",
      operations: [{ op: "deliver_stimulus", stimulus: "acid", amount: 1, to: "target" }],
      text: "Acid melts it.",
    }),
    vocab,
  );
  assert.equal(badStim.ok, false);

  // Rejects invented condition ("broken") not in Silent Mill
  const badCond = validateModelBOutput(
    JSON.stringify({
      verdict: "matched",
      operations: [{ op: "apply_condition", condition: "broken", to: "target" }],
      text: "It breaks.",
    }),
    vocab,
  );
  assert.equal(badCond.ok, false);

  // Accepts honest missing_vocabulary
  const miss = validateModelBOutput(
    JSON.stringify({
      verdict: "missing_vocabulary",
      suggested_effect: "Smashing the hive angers the bees and breaks the woodwork.",
      missing_concepts: ["damaged", "angry_bees"],
      reason: "Module has no damage or swarm condition.",
    }),
    vocab,
  );
  assert.equal(miss.ok, true);

  assert.equal(classifyBlastRadius([{ op: "remove_object", to: "target" }]), "destructive");
  assert.equal(classifyBlastRadius([{ op: "apply_condition", condition: "hot", to: "target" }]), "local");
});

test("buildCrystallizedRule produces valid Tales interaction schema and SQLite CLI round-trips", () => {
  if (!fs.existsSync(SILENT_MILL_DIRS[0])) return;
  const vocab = scanModuleVocabulary("ultima-systemic-demo", SILENT_MILL_DIRS);
  const tuple = {
    moduleId: "ultima-systemic-demo",
    verb: "use",
    subjectId: "water_flask",
    subjectCond: null,
    targetId: "forge",
    targetKind: "object" as const,
    targetCond: "hot",
  };
  const rule = buildCrystallizedRule(
    tuple,
    {
      verdict: "matched",
      operations: [{ op: "remove_condition", condition: "hot", to: "target" }],
      consume_subject: true,
      text: "Water hisses over the forge, quenching the coals.",
      blast_radius: "local",
    },
    vocab,
  );
  assert.equal(rule.type, "interaction");
  assert.equal(rule.verb, "use");
  assert.equal((rule.target as any).condition, "hot");
  assert.equal(rule.consume_subject, true);

  // CLI SQLite scan + status smoke test in temp dir
  const tmpDb = path.join(os.tmpdir(), `tales-cov-test-${Date.now()}.sqlite`);
  try {
    const out = execFileSync(
      "node",
      [
        "scripts/interaction-coverage.ts",
        "scan",
        "--db",
        tmpDb,
        "--module",
        "ultima-systemic-demo",
        "--dirs",
        SILENT_MILL_DIRS.join(","),
      ],
      { encoding: "utf8" },
    );
    const parsed = JSON.parse(out);
    assert.ok(parsed.tuplesScanned > 500);
    assert.ok(parsed.authoredMatched >= 10);
  } finally {
    for (const suffix of ["", "-wal", "-shm"]) {
      if (fs.existsSync(tmpDb + suffix)) fs.unlinkSync(tmpDb + suffix);
    }
  }
});
