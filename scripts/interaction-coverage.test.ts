import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import {
  buildCrystallizedRule,
  classifyBlastRadius,
  computeOsirisStateKey,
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

test("#13095/#13096 scanModuleVocabulary reads 3D interactables and computeOsirisStateKey invalidates on state/sealed/world_exception changes", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "tales-osiris-3d-"));
  try {
    fs.writeFileSync(
      path.join(dir, "defs.json"),
      JSON.stringify([
        { type: "stimulus", id: "heat", name: "Heat", description: "Thermal ignition" },
        { type: "condition", id: "oiled", name: "Oiled", description: "Flammable oil slick" },
        { type: "item", id: "matches", name: "Matches", tags: ["ignition"] },
        {
          type: "area",
          id: "burn_lab",
          interactables: [
            { id: "water_basin", name: "Water Basin", material: "water", tags: ["water", "basin"], pos: [2.5, 2.0, 0.5] },
            { id: "sealed_oil_flask", name: "Sealed Oil Flask", material: "glass", sealed: true, contents: ["oil"], tags: ["glass", "sealed"], pos: [3.0, 2.0, 0.5] },
          ],
        },
      ]),
    );

    const vocab = scanModuleVocabulary("osiris-3d", [dir]);
    assert.ok(vocab.objects.some((o) => o.id === "water_basin" && o.material === "water"));
    assert.ok(vocab.objects.some((o) => o.id === "sealed_oil_flask" && o.sealed === true));

    const bareKey = computeOsirisStateKey(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "water_basin",
      targetKind: "object",
      targetCond: null,
    });
    const oiledKey = computeOsirisStateKey(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "water_basin",
      targetKind: "object",
      targetCond: "oiled",
      targetConditions: ["oiled"],
    });
    const fantasyKey = computeOsirisStateKey(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "water_basin",
      targetKind: "object",
      targetCond: null,
      worldExceptions: ["volatile_spirit"],
    });
    assert.notEqual(bareKey, oiledKey);
    assert.notEqual(bareKey, fantasyKey);

    const sealedKey = computeOsirisStateKey(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "sealed_oil_flask",
      targetKind: "object",
      targetCond: null,
      targetSealed: true,
    });
    const brokenKey = computeOsirisStateKey(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "sealed_oil_flask",
      targetKind: "object",
      targetCond: null,
      targetSealed: false,
    });
    assert.notEqual(sealedKey, brokenKey);

    const prompt = formatModelBUserPrompt(vocab, {
      moduleId: "osiris-3d",
      verb: "light",
      subjectId: "matches",
      subjectCond: null,
      targetId: "sealed_oil_flask",
      targetKind: "object",
      targetCond: null,
      targetSealed: true,
      worldExceptions: ["volatile_spirit"],
      flowsSummary: { burning_voxels: 4, burning_kw: 12.5, smoke_grams: 3.2, water_m3: 0.4 },
    });
    assert.match(prompt, /WORLD_EXCEPTIONS: volatile_spirit/);
    assert.match(prompt, /material=glass sealed=true/);
    assert.match(prompt, /LOCAL_FLOWS: burning=4vox \(12\.5kW\) smoke=3\.2g water=0\.4m3/);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
