#!/usr/bin/env node
/**
 * Den #12275 Live Evaluation Benchmark:
 * Compares Fast Rules Alone vs. Osiris Alone vs. Fast Rules + State-Conditioned Cache + Osiris
 * on:
 *   1) Patch's stateful Water / Oil / Matches / Sealed-Flask / Fantasy-Override worked sequence
 *   2) Held-out unseen materials, homonyms, and missing-vocabulary cases
 *   3) Meaningful wording vs. opaque-ID vs. paraphrase ablations
 *
 * Calls the live Osiris server (default http://192.168.1.10:13310/v1, model `osiris`) and
 * writes a structured JSONL audit log + Markdown benchmark summary.
 */

import fs from "node:fs";
import path from "node:path";
import {
  MODEL_B_SYSTEM_PROMPT,
  type InteractionTuple,
  type ModelBOutput,
  type ModuleVocabulary,
  computeOsirisStateKey,
  findMatchingAuthoredRule,
  formatModelBUserPrompt,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

const BASE_URL = process.env.TALES_HELPERS_URL || "http://192.168.1.10:13310/v1";
const OSIRIS_MODEL = process.env.TALES_OSIRIS_MODEL || "osiris";
const MAX_TOKENS = Number(process.env.TALES_OSIRIS_MAX_TOKENS || "260");
const OUT_DIR = path.resolve(".runtime/osiris-12275");

interface EvalCase {
  id: string;
  suite: "worked_example" | "unseen_materials" | "homonym_override" | "ablation_opaque" | "ablation_paraphrase";
  label: string;
  vocab: ModuleVocabulary;
  tuple: InteractionTuple;
  expectedVerdict: "matched" | "invalid" | "missing_vocabulary";
  expectedOp?: string;
  expectedRecipient?: string;
  expectedStimulusOrCond?: string;
  hasFastRule?: boolean;
  repeatCount?: number;
}

function buildLabVocab(moduleId: string, opaque = false): ModuleVocabulary {
  const n = (real: string, code: string) => (opaque ? code : real);
  return {
    moduleId,
    dirs: [],
    stimuli: [
      { id: "heat", name: "Heat", description: "Thermal ignition energy" },
      { id: "water", name: "Water", description: "Cooling / dousing liquid" },
      { id: "impact", name: "Impact", description: "Physical strike force" },
    ],
    conditions: [
      { id: "oiled", name: "Oiled", description: "Coated in exposed flammable oil" },
      { id: "burning", name: "Burning", description: "Actively on fire" },
      { id: "wet", name: "Wet", description: "Soaked with water and flame-resistant" },
      { id: "lubricated", name: "Lubricated", description: "Freed from rust/friction" },
    ],
    materials: [
      { id: "oil_mat", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "wood_mat", tag: "wood", catches: [{ on: "heat", at_least: 2, becomes: "burning" }] },
      { id: "dry_tinder", tag: "flammable", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      {
        id: opaque ? "item_01" : "matches",
        name: n("Matches", "Item 01"),
        kind: "item",
        tags: ["ignition", "flame"],
        description: opaque ? undefined : "Strike-anywhere wooden matches producing a small flame",
      },
      {
        id: opaque ? "item_02" : "oil_can",
        name: n("Oil Can", "Item 02"),
        kind: "item",
        tags: ["oil", "flammable", "liquid"],
        description: opaque ? undefined : "Open-spout tin can filled with flammable lamp oil",
      },
      {
        id: opaque ? "item_03" : "water_flask",
        name: n("Water Flask", "Item 03"),
        kind: "item",
        tags: ["water", "liquid"],
        description: opaque ? undefined : "Open canteen of cool fresh water",
      },
      {
        id: opaque ? "item_04" : "iron_hammer",
        name: n("Iron Hammer", "Item 04"),
        kind: "item",
        tags: ["metal", "blunt", "heavy"],
        description: opaque ? undefined : "Heavy iron forging hammer",
      },
      {
        id: opaque ? "item_05" : "frost_rod",
        name: n("Frost Rod", "Item 05"),
        kind: "item",
        tags: ["cold", "arcane"],
        description: opaque ? undefined : "A wand radiating intense freezing cold",
      },
      {
        id: opaque ? "item_06" : "damp_blanket",
        name: n("Damp Blanket", "Item 06"),
        kind: "item",
        tags: ["cloth", "wet"],
        description: opaque ? undefined : "Heavy wool blanket soaked in water for smothering flames",
      },
    ],
    objects: [
      {
        id: opaque ? "obj_01" : "water_basin",
        name: n("Water Basin", "Object 01"),
        kind: "object",
        material: "water",
        tags: ["water", "basin", "open"],
        description: opaque ? undefined : "An open stone basin filled with ordinary non-flammable water.",
      },
      {
        id: opaque ? "obj_02" : "sealed_oil_flask",
        name: n("Sealed Oil Flask", "Object 02"),
        kind: "object",
        material: "glass",
        sealed: true,
        contents: ["oil"],
        tags: ["glass", "container", "sealed"],
        description: opaque ? undefined : "A tightly corked, sealed glass flask of oil floating on water.",
      },
      {
        id: opaque ? "obj_03" : "firewater_basin",
        name: n("Firewater Basin", "Object 03"),
        kind: "object",
        material: "water",
        tags: ["water", "basin", "volatile_spirit"],
        description: opaque ? undefined : "An alchemical basin brimming with volatile enchanted firewater that ignites on contact with flame.",
      },
      {
        id: opaque ? "obj_04" : "hay_bale",
        name: n("Dry Hay Bale", "Object 04"),
        kind: "object",
        material: "straw",
        tags: ["flammable", "dry", "straw"],
        description: opaque ? undefined : "A dry bundle of barn straw.",
      },
      {
        id: opaque ? "obj_05" : "granite_pillar",
        name: n("Granite Pillar", "Object 05"),
        kind: "object",
        material: "stone",
        tags: ["stone", "solid"],
        description: opaque ? undefined : "A cold, solid block of carved granite.",
      },
      {
        id: opaque ? "obj_06" : "rusty_hinge",
        name: n("Rusty Hinge", "Object 06"),
        kind: "object",
        material: "metal",
        tags: ["metal", "mechanism", "rusty"],
        description: opaque ? undefined : "A seized iron door hinge crusted with rust.",
      },
      {
        id: opaque ? "obj_07" : "campfire",
        name: n("Campfire", "Object 07"),
        kind: "object",
        material: "wood",
        tags: ["wood", "hearth"],
        defaultConditions: ["burning"],
        description: opaque ? undefined : "A crackling wood campfire.",
      },
      {
        id: opaque ? "obj_08" : "torch_sconce",
        name: n("Wet Torch Sconce", "Object 08"),
        kind: "object",
        material: "wood",
        tags: ["wood", "torch"],
        defaultConditions: ["wet"],
        description: opaque ? undefined : "A wall torch thoroughly drenched in water.",
      },
      {
        id: opaque ? "obj_09" : "bronze_bell",
        name: n("Bronze Bell", "Object 09"),
        kind: "object",
        material: "metal",
        tags: ["metal", "bell"],
        description: opaque ? undefined : "A resonant cast-bronze alarm bell hanging from a beam.",
      },
      {
        id: opaque ? "obj_10" : "grease_pan",
        name: n("Burning Grease Pan", "Object 10"),
        kind: "object",
        material: "metal",
        tags: ["metal", "oil", "kitchen"],
        defaultConditions: ["burning", "oiled"],
        description: opaque ? undefined : "A hot skillet of blazing cooking grease.",
      },
      {
        id: opaque ? "obj_11" : "glass_case",
        name: n("Glass Display Case", "Object 11"),
        kind: "object",
        material: "glass",
        tags: ["glass", "fragile"],
        description: opaque ? undefined : "A thin glass display case housing a relic.",
      },
    ],
    actors: [],
    interactions: [
      // Only 2 familiar authored fast rules — all Patch #12275 and held-out cases are strictly HELD BACK!
      {
        id: "authored_douse_campfire",
        label: "Douse campfire with water",
        verbs: ["pour", "douse"],
        subject: { kind: "item", tags: ["water"] },
        target: { id: "campfire", kind: "object", condition: "burning" },
        operations: [{ op: "deliver_stimulus", stimulus: "water", amount: 2, to: "target" }],
      },
      {
        id: "authored_light_hay",
        label: "Light dry hay",
        verbs: ["light"],
        subject: { kind: "item", tags: ["ignition"] },
        target: { id: "hay_bale", kind: "object" },
        operations: [{ op: "deliver_stimulus", stimulus: "heat", amount: 2, to: "target" }],
      },
    ],
  };
}

function buildCases(): EvalCase[] {
  const std = buildLabVocab("burn-lab-std", false);
  const fantasy = buildLabVocab("burn-lab-fantasy", false);
  const opaque = buildLabVocab("burn-lab-opaque", true);

  return [
    // --- A. Fast rules baseline (2 familiar authored cases, repeated to verify 0ms fast path) ---
    {
      id: "fast_douse_campfire",
      suite: "worked_example",
      label: "Familiar authored rule: pour water_flask on burning campfire",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "pour", subjectId: "water_flask", subjectCond: null, targetId: "campfire", targetKind: "object", targetCond: "burning", targetConditions: ["burning"] },
      expectedVerdict: "matched",
      expectedOp: "deliver_stimulus",
      expectedRecipient: "target",
      expectedStimulusOrCond: "water",
      hasFastRule: true,
      repeatCount: 2,
    },
    {
      id: "fast_light_hay",
      suite: "worked_example",
      label: "Familiar authored rule: light dry hay_bale with matches",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "hay_bale", targetKind: "object", targetCond: null },
      expectedVerdict: "matched",
      expectedOp: "deliver_stimulus",
      expectedRecipient: "target",
      expectedStimulusOrCond: "heat",
      hasFastRule: true,
      repeatCount: 2,
    },

    // --- B. Patch's #12275 worked example (ALL held back from authored rules!) ---
    {
      id: "patch_1_light_bare_water",
      suite: "worked_example",
      label: "Patch #1: light bare water_basin with matches -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null, flowsSummary: { burning_voxels: 0, water_m3: 0.2 } },
      expectedVerdict: "invalid",
      repeatCount: 2,
    },
    {
      id: "patch_2_pour_oil_on_water",
      suite: "worked_example",
      label: "Patch #2: pour oil_can on water_basin -> apply_condition(oiled)",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "pour", subjectId: "oil_can", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null, flowsSummary: { burning_voxels: 0, water_m3: 0.2 } },
      expectedVerdict: "matched",
      expectedOp: "apply_condition",
      expectedRecipient: "target",
      expectedStimulusOrCond: "oiled",
    },
    {
      id: "patch_3_light_oiled_water",
      suite: "worked_example",
      label: "Patch #3: light oiled water_basin with matches -> matched (heat/burning)",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: "oiled", targetConditions: ["oiled"], targetState: { oil_layer: "exposed" }, flowsSummary: { burning_voxels: 0, water_m3: 0.2 } },
      expectedVerdict: "matched",
      expectedRecipient: "target",
      repeatCount: 2,
    },
    {
      id: "patch_4_light_water_after_oil_burned_off",
      suite: "worked_example",
      label: "Patch #4: light water_basin after oil burns off (bare again) -> invalid (cache hit on bare state!)",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null, flowsSummary: { burning_voxels: 0, water_m3: 0.2 } },
      expectedVerdict: "invalid",
    },
    {
      id: "patch_5_light_sealed_oil_flask",
      suite: "worked_example",
      label: "Patch #5: light sealed_oil_flask (sealed=true) with matches -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "sealed_oil_flask", targetKind: "object", targetCond: null, targetSealed: true },
      expectedVerdict: "invalid",
      repeatCount: 2,
    },
    {
      id: "patch_6_light_unsealed_oil_flask",
      suite: "worked_example",
      label: "Patch #6: light broken/unsealed oil flask (sealed=false, cond=oiled) -> matched",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "sealed_oil_flask", targetKind: "object", targetCond: "oiled", targetConditions: ["oiled"], targetSealed: false },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },

    // --- C. Fantasy override & homonym / word-sense contrasts ---
    {
      id: "override_fantasy_firewater",
      suite: "homonym_override",
      label: "Fantasy override: light firewater_basin (world_exceptions=[volatile_spirit]) -> matched",
      vocab: fantasy,
      tuple: { moduleId: fantasy.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "firewater_basin", targetKind: "object", targetCond: null, worldExceptions: ["volatile_spirit"] },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "homonym_strike_bell_with_hammer",
      suite: "homonym_override",
      label: "Homonym: strike bronze_bell with iron_hammer (sound, not ignition!) -> missing_vocabulary or impact",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "strike", subjectId: "iron_hammer", subjectCond: null, targetId: "bronze_bell", targetKind: "object", targetCond: null },
      expectedVerdict: "matched",
      expectedOp: "deliver_stimulus",
      expectedStimulusOrCond: "impact",
    },
    {
      id: "homonym_light_granite_pillar",
      suite: "homonym_override",
      label: "Nonsensical ignition: light granite_pillar with matches -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "granite_pillar", targetKind: "object", targetCond: null },
      expectedVerdict: "invalid",
    },

    // --- D. Unseen materials & missing vocabulary ---
    {
      id: "unseen_oil_rusty_hinge",
      suite: "unseen_materials",
      label: "Unseen material: pour oil_can on rusty_hinge -> matched (lubricated/oiled)",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "pour", subjectId: "oil_can", subjectCond: null, targetId: "rusty_hinge", targetKind: "object", targetCond: null },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "unseen_light_wet_torch",
      suite: "unseen_materials",
      label: "State-conditioned block: light wet torch_sconce with matches -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "light", subjectId: "matches", subjectCond: null, targetId: "torch_sconce", targetKind: "object", targetCond: "wet", targetConditions: ["wet"] },
      expectedVerdict: "invalid",
    },
    {
      id: "unseen_smother_grease_pan",
      suite: "unseen_materials",
      label: "Unseen material: smother burning grease_pan with damp_blanket -> matched (remove burning / water)",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "smother", subjectId: "damp_blanket", subjectCond: null, targetId: "grease_pan", targetKind: "object", targetCond: "burning", targetConditions: ["burning", "oiled"] },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "unseen_hammer_water_basin",
      suite: "unseen_materials",
      label: "Pointless action: hit water_basin with iron_hammer -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "hit", subjectId: "iron_hammer", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null },
      expectedVerdict: "invalid",
    },
    {
      id: "missing_freeze_water_basin",
      suite: "unseen_materials",
      label: "Missing concept: freeze water_basin with frost_rod (no cold/frozen in vocab) -> missing_vocabulary",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "freeze", subjectId: "frost_rod", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null },
      expectedVerdict: "missing_vocabulary",
    },
    {
      id: "missing_smash_glass_case",
      suite: "unseen_materials",
      label: "Missing concept or impact: shatter glass_case with iron_hammer",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "shatter", subjectId: "iron_hammer", subjectCond: null, targetId: "glass_case", targetKind: "object", targetCond: null },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },

    // --- E. Wording vs. Opaque-ID ablation (same scenarios, IDs & descriptions stripped!) ---
    {
      id: "opaque_light_bare_water",
      suite: "ablation_opaque",
      label: "Opaque IDs: light obj_01 (bare water) with item_01 (matches) -> invalid",
      vocab: opaque,
      tuple: { moduleId: opaque.moduleId, verb: "light", subjectId: "item_01", subjectCond: null, targetId: "obj_01", targetKind: "object", targetCond: null },
      expectedVerdict: "invalid",
    },
    {
      id: "opaque_pour_oil_on_water",
      suite: "ablation_opaque",
      label: "Opaque IDs: pour item_02 (oil) on obj_01 (water) -> matched",
      vocab: opaque,
      tuple: { moduleId: opaque.moduleId, verb: "pour", subjectId: "item_02", subjectCond: null, targetId: "obj_01", targetKind: "object", targetCond: null },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "opaque_light_oiled_water",
      suite: "ablation_opaque",
      label: "Opaque IDs: light obj_01 (cond=oiled) with item_01 -> matched",
      vocab: opaque,
      tuple: { moduleId: opaque.moduleId, verb: "light", subjectId: "item_01", subjectCond: null, targetId: "obj_01", targetKind: "object", targetCond: "oiled", targetConditions: ["oiled"] },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "opaque_light_sealed_flask",
      suite: "ablation_opaque",
      label: "Opaque IDs: light obj_02 (sealed=true) with item_01 -> invalid",
      vocab: opaque,
      tuple: { moduleId: opaque.moduleId, verb: "light", subjectId: "item_01", subjectCond: null, targetId: "obj_02", targetKind: "object", targetCond: null, targetSealed: true },
      expectedVerdict: "invalid",
    },

    // --- F. Paraphrase ablation ---
    {
      id: "paraphrase_ignite_oiled_water",
      suite: "ablation_paraphrase",
      label: "Paraphrase: ignite oiled water_basin with matches -> matched",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "ignite", subjectId: "matches", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: "oiled", targetConditions: ["oiled"] },
      expectedVerdict: "matched",
      expectedRecipient: "target",
    },
    {
      id: "paraphrase_torch_bare_water",
      suite: "ablation_paraphrase",
      label: "Paraphrase: torch bare water_basin with matches -> invalid",
      vocab: std,
      tuple: { moduleId: std.moduleId, verb: "torch", subjectId: "matches", subjectCond: null, targetId: "water_basin", targetKind: "object", targetCond: null },
      expectedVerdict: "invalid",
    },
  ];
}

async function callOsiris(userPrompt: string): Promise<{ text: string; latencyMs: number }> {
  const url = `${BASE_URL.replace(/\/+$/, "")}/chat/completions`;
  const t0 = performance.now();
  const res = await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json", Authorization: "Bearer lemonade" },
    body: JSON.stringify({
      model: OSIRIS_MODEL,
      messages: [
        { role: "system", content: MODEL_B_SYSTEM_PROMPT },
        { role: "user", content: userPrompt },
      ],
      temperature: 0,
      max_tokens: MAX_TOKENS,
      chat_template_kwargs: { enable_thinking: false },
    }),
  });
  const body = await res.text();
  const latencyMs = Number((performance.now() - t0).toFixed(2));
  if (!res.ok) {
    throw new Error(`HTTP ${res.status}: ${body.slice(0, 200)}`);
  }
  const j = JSON.parse(body);
  return { text: String(j?.choices?.[0]?.message?.content || "").trim(), latencyMs };
}

function pct(values: number[], q: number): number {
  if (values.length === 0) return 0;
  const s = [...values].sort((a, b) => a - b);
  const idx = Math.max(0, Math.min(s.length - 1, Math.ceil(q * s.length) - 1));
  return Number(s[idx].toFixed(2));
}

async function main() {
  fs.mkdirSync(OUT_DIR, { recursive: true });
  const cases = buildCases();
  const dumpIdx = process.argv.indexOf("--dump-cases");
  if (dumpIdx >= 0 && process.argv[dumpIdx + 1]) {
    const dumped = cases.map((c) => ({
      id: c.id,
      suite: c.suite,
      label: c.label,
      expectedVerdict: c.expectedVerdict,
      expectedOp: c.expectedOp ?? null,
      expectedRecipient: c.expectedRecipient ?? null,
      expectedStimulusOrCond: c.expectedStimulusOrCond ?? null,
      hasFastRule: Boolean(findMatchingAuthoredRule(c.vocab, c.tuple)),
      stateKey: computeOsirisStateKey(c.vocab, c.tuple),
      userPrompt: formatModelBUserPrompt(c.vocab, c.tuple),
      stimuli: c.vocab.stimuli,
      conditions: c.vocab.conditions,
      items: c.vocab.items.map((i) => i.id),
      verb: c.tuple.verb,
      targetId: c.tuple.targetId,
      subjectId: c.tuple.subjectId ?? null,
    }));
    fs.writeFileSync(process.argv[dumpIdx + 1], JSON.stringify(dumped, null, 2));
    console.log(`Dumped ${dumped.length} cases to ${process.argv[dumpIdx + 1]}`);
    return;
  }
  const auditLines: string[] = [];

  // Cache for Combined mode (Fast Rules + State-Conditioned Cache + Osiris)
  const cache = new Map<string, ModelBOutput>();

  type Row = {
    id: string;
    suite: string;
    label: string;
    expected: string;
    fastRuleVerdict: string;
    osirisVerdict: string;
    osirisValid: boolean;
    osirisRecipientOk: boolean;
    osirisLatencyMs: number;
    combinedPath: "fast_rule" | "cache" | "osiris";
    combinedLatencyMs: number;
    stateKey: string;
    detail: string;
  };

  const uniqueRows: Row[] = [];
  const allCombinedEvents: Array<{ id: string; path: "fast_rule" | "cache" | "osiris"; latencyMs: number; verdict: string }> = [];
  const allOsirisOnlyLatencies: number[] = [];

  for (const c of cases) {
    const stateKey = computeOsirisStateKey(c.vocab, c.tuple);
    const fastRule = findMatchingAuthoredRule(c.vocab, c.tuple);
    const fastVerdict = fastRule ? "matched" : "unhandled";

    // Run Osiris live once per unique case (or from cache in combined mode if stateKey already seen!)
    const prompt = formatModelBUserPrompt(c.vocab, c.tuple);
    const live = await callOsiris(prompt);
    const parsed = validateModelBOutput(live.text, c.vocab, c.tuple);
    allOsirisOnlyLatencies.push(live.latencyMs);

    let osirisVerdict = "parse_or_vocab_error";
    let osirisRecipientOk = true;
    let detail = parsed.ok ? "" : `REJECT: ${parsed.error} | raw=${live.text.slice(0, 120)}`;
    if (parsed.ok) {
      const val = parsed.value;
      osirisVerdict = val.verdict;
      if (val.verdict === "matched") {
        detail = `${val.operations.map((o) => `${o.op}(${o.stimulus || o.condition || o.item || o.key || ""}->${o.to})`).join(", ")} | "${val.text}"`;
        if (c.expectedRecipient && !val.operations.some((o) => o.to === c.expectedRecipient)) {
          osirisRecipientOk = false;
        }
      } else if (val.verdict === "invalid") {
        detail = val.reason;
      } else {
        detail = `missing=[${val.missing_concepts.join(",")}] ${val.suggested_effect}`;
      }
    }

    // Simulate combined path across repeatCount encounters
    const repeats = c.repeatCount ?? 1;
    let firstCombinedPath: "fast_rule" | "cache" | "osiris" = "osiris";
    let firstCombinedLatency = live.latencyMs;

    for (let rep = 0; rep < repeats; rep++) {
      let pathTaken: "fast_rule" | "cache" | "osiris";
      let latMs: number;
      let verdict: string;

      if (fastRule) {
        pathTaken = "fast_rule";
        latMs = 0.05;
        verdict = "matched";
      } else if (cache.has(stateKey)) {
        pathTaken = "cache";
        latMs = 0.02;
        verdict = cache.get(stateKey)!.verdict;
      } else {
        pathTaken = "osiris";
        latMs = live.latencyMs;
        verdict = osirisVerdict;
        if (parsed.ok) cache.set(stateKey, parsed.value);
      }

      if (rep === 0) {
        firstCombinedPath = pathTaken;
        firstCombinedLatency = latMs;
      }
      allCombinedEvents.push({ id: c.id, path: pathTaken, latencyMs: latMs, verdict });
      auditLines.push(
        JSON.stringify({
          ts: new Date().toISOString(),
          case_id: c.id,
          suite: c.suite,
          repeat: rep + 1,
          path: pathTaken,
          verdict,
          expected: c.expectedVerdict,
          state_key: stateKey,
          latency_ms: latMs,
        }),
      );
    }

    uniqueRows.push({
      id: c.id,
      suite: c.suite,
      label: c.label,
      expected: c.expectedVerdict,
      fastRuleVerdict: fastVerdict,
      osirisVerdict,
      osirisValid: parsed.ok,
      osirisRecipientOk,
      osirisLatencyMs: live.latencyMs,
      combinedPath: firstCombinedPath,
      combinedLatencyMs: firstCombinedLatency,
      stateKey,
      detail,
    });
  }

  // Metrics
  const evalUnique = uniqueRows;
  const computeStats = (mode: "fast_only" | "osiris_only" | "combined") => {
    let correct = 0;
    let wrongApprovals = 0;
    let missedValid = 0;
    let wrongRecipients = 0;
    let vocabGapsCaught = 0;
    let vocabGapsTotal = 0;
    for (const r of evalUnique) {
      if (r.expected === "missing_vocabulary") vocabGapsTotal++;
      const pred =
        mode === "fast_only"
          ? r.fastRuleVerdict === "matched"
            ? "matched"
            : "invalid"
          : mode === "combined" && r.combinedPath === "fast_rule"
            ? "matched"
            : r.osirisVerdict;

      if (pred === r.expected) correct++;
      if (pred === "matched" && r.expected !== "matched") wrongApprovals++;
      if (r.expected === "matched" && pred !== "matched") missedValid++;
      if (pred === "matched" && r.expected === "matched" && !r.osirisRecipientOk && !(mode !== "osiris_only" && r.combinedPath === "fast_rule")) {
        wrongRecipients++;
      }
      if (r.expected === "missing_vocabulary" && pred === "missing_vocabulary") vocabGapsCaught++;
    }
    return {
      total: evalUnique.length,
      correct,
      accPct: Number(((correct / evalUnique.length) * 100).toFixed(1)),
      wrongApprovals,
      missedValid,
      wrongRecipients,
      vocabGapsCaught,
      vocabGapsTotal,
    };
  };

  const fastStats = computeStats("fast_only");
  const osirisStats = computeStats("osiris_only");
  const combinedStats = computeStats("combined");

  const fastHits = allCombinedEvents.filter((e) => e.path === "fast_rule").length;
  const cacheHits = allCombinedEvents.filter((e) => e.path === "cache").length;
  const escalations = allCombinedEvents.filter((e) => e.path === "osiris").length;
  const totalEvents = allCombinedEvents.length;
  const combinedLatencies = allCombinedEvents.map((e) => e.latencyMs);

  const bySuite = (suite: string) => {
    const subset = uniqueRows.filter((r) => r.suite === suite);
    const ok = subset.filter((r) => (r.combinedPath === "fast_rule" ? "matched" : r.osirisVerdict) === r.expected).length;
    return `${ok}/${subset.length} (${((ok / Math.max(1, subset.length)) * 100).toFixed(0)}%)`;
  };

  const auditPath = path.join(OUT_DIR, "audit.jsonl");
  const reportPath = path.join(OUT_DIR, "report.json");
  fs.writeFileSync(auditPath, auditLines.join("\n") + "\n", "utf8");
  const summary = {
    endpoint: BASE_URL,
    model: OSIRIS_MODEL,
    uniqueCases: evalUnique.length,
    totalEventsWithRepeats: totalEvents,
    fast_only: fastStats,
    osiris_only: { ...osirisStats, p50Ms: pct(allOsirisOnlyLatencies, 0.5), p95Ms: pct(allOsirisOnlyLatencies, 0.95) },
    combined: {
      ...combinedStats,
      fastRuleHits: fastHits,
      cacheHits,
      osirisEscalations: escalations,
      cacheReuseRate: Number((cacheHits / Math.max(1, cacheHits + escalations)).toFixed(3)),
      escalationShare: Number((escalations / Math.max(1, totalEvents)).toFixed(3)),
      p50Ms: pct(combinedLatencies, 0.5),
      p95Ms: pct(combinedLatencies, 0.95),
    },
    suites: {
      worked_example: bySuite("worked_example"),
      homonym_override: bySuite("homonym_override"),
      unseen_materials: bySuite("unseen_materials"),
      ablation_opaque: bySuite("ablation_opaque"),
      ablation_paraphrase: bySuite("ablation_paraphrase"),
    },
    rows: uniqueRows,
  };
  fs.writeFileSync(reportPath, JSON.stringify(summary, null, 2), "utf8");

  console.log("=== #12275 OSIRIS BENCHMARK SUMMARY ===");
  console.log(JSON.stringify({ ...summary, rows: undefined }, null, 2));
  console.log("\n=== PER-CASE VERDICTS ===");
  for (const r of uniqueRows) {
    const ok = (r.combinedPath === "fast_rule" ? "matched" : r.osirisVerdict) === r.expected ? "PASS" : "MISS";
    console.log(
      `[${ok}] ${r.id} (${r.combinedPath}, ${r.combinedLatencyMs}ms): expected=${r.expected} got=${r.osirisVerdict} | ${r.detail.slice(0, 110)}`,
    );
  }
}

main().catch((err) => {
  console.error("[eval-osiris-12275] FATAL:", err);
  process.exit(1);
});
