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

function withFixtureDirs(fn: (dirs: string[]) => void): void {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), "tales-cov-fixture-"));
  const rulesDir = path.join(tmpRoot, "rules");
  const campaignDir = path.join(tmpRoot, "campaign");
  fs.mkdirSync(rulesDir, { recursive: true });
  fs.mkdirSync(campaignDir, { recursive: true });
  try {
    fs.writeFileSync(
      path.join(rulesDir, "systemic.json"),
      JSON.stringify([
        { type: "stimulus", id: "fire", name: "Fire" },
        { type: "stimulus", id: "water", name: "Water" },
        { type: "condition", id: "hot", name: "Hot" },
        { type: "condition", id: "soaked", name: "Soaked" },
        {
          type: "material",
          id: "iron_fuel",
          tag: "hearth",
          catches: [{ on: "fire", at_least: 1, becomes: "hot" }],
        },
        { type: "item", id: "flint", name: "Flint", tags: ["spark"] },
        { type: "item", id: "charcoal", name: "Charcoal", tags: ["fuel", "hearth"] },
        { type: "item", id: "water_flask", name: "Water Flask", tags: ["liquid", "water"] },
        {
          type: "interaction",
          id: "spark_fuel",
          verb: "use",
          subject: { id: "flint" },
          target: { id: "charcoal" },
          operations: [{ op: "deliver_stimulus", stimulus: "fire", amount: 1, to: "target" }],
        },
      ]),
    );
    fs.writeFileSync(
      path.join(campaignDir, "mill.json"),
      JSON.stringify([
        {
          type: "area",
          id: "mill_yard",
          objects: [
            { id: "forge", name: "Forge", tags: ["hearth", "metal"], at: [2, 2] },
            { id: "mill_wheel", name: "Mill Wheel", tags: ["wood"], at: [4, 2] },
          ],
        },
      ]),
    );
    fn([rulesDir, campaignDir]);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
}

test("scanModuleVocabulary loads closed vocabulary and matches authored rules", () => {
  withFixtureDirs((dirs) => {
    const vocab = scanModuleVocabulary("fixture-mill", dirs);
    assert.deepEqual(vocab.stimuli.map((s) => s.id).sort(), ["fire", "water"]);
    assert.deepEqual(vocab.conditions.map((c) => c.id).sort(), ["hot", "soaked"]);
    assert.equal(vocab.items.length, 3);
    assert.equal(vocab.objects.length, 2);
    assert.equal(vocab.interactions.length, 1);

    // Authored: spark flint on charcoal
    const authored = findMatchingAuthoredRule(vocab, {
      moduleId: "fixture-mill",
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
      moduleId: "fixture-mill",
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
      moduleId: "fixture-mill",
      verb: "use",
      subjectId: "flint",
      subjectCond: null,
      targetId: "forge",
      targetKind: "object",
      targetCond: null,
    });
    assert.ok(prompt.includes("TARGET_MATERIAL_REACTIONS:"));
  });
});

test("validateModelBOutput enforces strict closed vocabulary and classifies blast radius", () => {
  withFixtureDirs((dirs) => {
    const vocab = scanModuleVocabulary("fixture-mill", dirs);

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

    // Rejects invented stimulus ("acid") not in closed vocabulary
    const badStim = validateModelBOutput(
      JSON.stringify({
        verdict: "matched",
        operations: [{ op: "deliver_stimulus", stimulus: "acid", amount: 1, to: "target" }],
        text: "Acid melts it.",
      }),
      vocab,
    );
    assert.equal(badStim.ok, false);

    // Rejects invented condition ("broken") not in closed vocabulary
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
});

test("buildCrystallizedRule produces valid Tales interaction schema and SQLite CLI round-trips", () => {
  withFixtureDirs((dirs) => {
    const vocab = scanModuleVocabulary("fixture-mill", dirs);
    const tuple = {
      moduleId: "fixture-mill",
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
          "fixture-mill",
          "--dirs",
          dirs.join(","),
        ],
        { encoding: "utf8" },
      );
      const parsed = JSON.parse(out);
      assert.ok(parsed.tuplesScanned > 0);
      assert.ok(parsed.authoredMatched >= 1);
    } finally {
      for (const suffix of ["", "-wal", "-shm"]) {
        if (fs.existsSync(tmpDb + suffix)) fs.unlinkSync(tmpDb + suffix);
      }
    }
  });
});
