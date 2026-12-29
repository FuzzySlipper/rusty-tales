/**
 * Core closed-vocabulary scanner, strict validator, blast-radius classifier,
 * JIT rule crystallizer, and Model B prompt formatter for the Rusty Tales
 * Interaction Fallback Resolver & Combinatorial Coverage DB.
 */

import fs from "node:fs";
import path from "node:path";
import { stripModulePrefix } from "./parser-router-core.ts";

export type VocabEntity = {
  id: string;
  name: string;
  kind: "item" | "object" | "actor";
  tags: string[];
  material?: string;
  sealed?: boolean;
  contents?: string[];
  description?: string;
  at?: [number, number];
  defaultConditions?: string[];
  areaId?: string;
};

export type VocabStimulus = {
  id: string;
  name: string;
  description?: string;
};

export type VocabCondition = {
  id: string;
  name: string;
  description?: string;
};

export type VocabMaterial = {
  id: string;
  tag: string;
  catches: Array<{
    on: string;
    at_least: number;
    becomes?: string;
    transform_to?: string;
  }>;
};

export type AuthoredInteraction = {
  id: string;
  label?: string;
  verbs: string[];
  subject?: {
    id?: string;
    kind?: string;
    tags?: string[];
    condition?: string;
    not_condition?: string;
  };
  target: {
    id?: string;
    kind?: string;
    tags?: string[];
    condition?: string;
    not_condition?: string;
    reach?: number;
  };
  consume_subject?: boolean;
  text?: string;
  operations: Array<Record<string, unknown>>;
};

export type ModuleVocabulary = {
  moduleId: string;
  dirs: string[];
  stimuli: VocabStimulus[];
  conditions: VocabCondition[];
  materials: VocabMaterial[];
  items: VocabEntity[];
  objects: VocabEntity[];
  actors: VocabEntity[];
  interactions: AuthoredInteraction[];
};

export type FlowsSummaryContext = {
  burning_voxels?: number;
  burning_kw?: number;
  smoke_grams?: number;
  water_m3?: number;
  local_note?: string;
};

export type InteractionTuple = {
  moduleId: string;
  verb: string;
  subjectId: string | null;
  subjectCond: string | null;
  subjectState?: Record<string, string> | null;
  subjectSealed?: boolean | null;
  targetId: string;
  targetKind: "item" | "object" | "actor";
  targetCond: string | null;
  targetConditions?: string[] | null;
  targetMaterial?: string | null;
  targetState?: Record<string, string> | null;
  targetSealed?: boolean | null;
  targetContents?: string[] | null;
  worldExceptions?: string[] | null;
  flowsSummary?: FlowsSummaryContext | null;
};

export type ClosedInteractionOp = {
  op:
    | "deliver_stimulus"
    | "apply_condition"
    | "remove_condition"
    | "transform_item"
    | "spend_charge"
    | "give_item"
    | "take_item"
    | "set_state"
    | "set_item_state"
    | "remove_object"
    | "text";
  to?: "target" | "subject" | "actor" | "self" | "contents" | "cell" | "adjacent";
  stimulus?: string;
  amount?: number;
  condition?: string;
  item?: string;
  count?: number;
  key?: string;
  value?: string | number | boolean;
  text?: string;
};

export type BlastRadius = "none" | "local" | "adjacent_spread" | "destructive";

export type ModelBMatched = {
  verdict: "matched";
  operations: ClosedInteractionOp[];
  consume_subject?: boolean;
  text: string;
  blast_radius: BlastRadius;
  generalize?: {
    subject_tags?: string[];
    target_tags?: string[];
  };
};

export type ModelBInvalid = {
  verdict: "invalid";
  reason: string;
};

export type ModelBMissingVocab = {
  verdict: "missing_vocabulary";
  suggested_effect: string;
  missing_concepts: string[];
  reason: string;
};

export type ModelBOutput = ModelBMatched | ModelBInvalid | ModelBMissingVocab;

const ALLOWED_OPS = new Set([
  "deliver_stimulus",
  "apply_condition",
  "remove_condition",
  "transform_item",
  "spend_charge",
  "give_item",
  "take_item",
  "set_state",
  "set_item_state",
  "remove_object",
  "text",
]);

const ALLOWED_TARGETS = new Set([
  "target",
  "subject",
  "actor",
  "self",
  "contents",
  "cell",
  "adjacent",
]);

export const MODEL_B_SYSTEM_PROMPT = [
  "You are the Rusty Tales Systemic Interaction Resolver (Model B).",
  "Given a module's [CLOSED VOCABULARY], the entities involved (with tags, materials, conditions, and nearby objects), and an unauthored [INTERACTION], emit ONLY one compact JSON object with no markdown fences.",
  "",
  "CRITICAL DISCIPLINE:",
  "- NEVER invent stimuli, conditions, items, or operations outside [CLOSED VOCABULARY].",
  "- Respect physical exposure: a `sealed=true` container protects its contents from external ignition/pouring until opened or broken, whereas an exposed surface condition (e.g. `cond=oiled` on water) or `sealed=false` container IS directly reachable and ignitable even if the underlying base material is water or glass.",
  "- Pouring or coating a substance onto a surface (e.g. pouring oil onto water or a rusty hinge) IS a valid `matched` state change when a matching surface condition (such as `oiled` or `lubricated`) exists in [CLOSED VOCABULARY] — emit `apply_condition` rather than refusing.",
  "- Respect explicit `WORLD_EXCEPTIONS` when a fantasy or module rule overrides everyday physics (for example `volatile_spirit` making a liquid flammable).",
  "- Be grounded and restrained: do NOT escalate mundane mistakes into cartoonish explosions or spreading fire unless heat/fuel/flammable physics genuinely justify it.",
  "- Use `to: \"adjacent\"` or `to: \"cell\"` ONLY when a physical effect genuinely radiates or spills onto neighboring objects/tiles (e.g. splashing water, fanning flames, venting smoke, intense furnace spill).",
  "",
  "Allowed output shapes:",
  '1) {"verdict":"matched","operations":[{"op":"...","to":"target|subject|cell|adjacent",...}],"consume_subject":false,"text":"<concise 1-sentence narration>"}',
  "   Use ONLY when the interaction makes genuine physical/in-world sense AND can be faithfully expressed using ONLY declared stimuli, conditions, and items from [CLOSED VOCABULARY].",
  "   Allowed ops: deliver_stimulus (requires stimulus, amount, to), apply_condition (requires condition, to), remove_condition (requires condition, to), transform_item (requires item, to), spend_charge (to, amount), give_item (item, count), take_item (item, count), set_state (key, value, to), set_item_state (key, value, to), remove_object (to), text (text).",
  '2) {"verdict":"invalid","reason":"<concise 1-sentence in-world reason why nothing happens>"}',
  "   Use when the combination is nonsensical, inert, or physically pointless (e.g. filling a sword at a well, hammering a notice board with flour, using an empty flask to light a fire).",
  '3) {"verdict":"missing_vocabulary","suggested_effect":"<what should happen in-world>","missing_concepts":["<tag/condition/stimulus/item concept>"],"reason":"<why current vocabulary cannot represent it>"}',
  "   Use when the interaction SHOULD have a real in-world consequence, but [CLOSED VOCABULARY] lacks the condition, stimulus, item, or state transition needed to represent it honestly (never fake it by misusing an unrelated condition!).",
].join("\n");

export function scanModuleVocabulary(moduleId: string, dirs: string[]): ModuleVocabulary {
  const stimuliMap = new Map<string, VocabStimulus>();
  const condMap = new Map<string, VocabCondition>();
  const matMap = new Map<string, VocabMaterial>();
  const itemMap = new Map<string, VocabEntity>();
  const objMap = new Map<string, VocabEntity>();
  const actorMap = new Map<string, VocabEntity>();
  const interactions: AuthoredInteraction[] = [];

  for (const dir of dirs) {
    if (!fs.existsSync(dir)) continue;
    const files = fs
      .readdirSync(dir)
      .filter((f) => f.endsWith(".json") && f !== "module.json")
      .sort();

    for (const f of files) {
      const full = path.join(dir, f);
      let raw: any;
      try {
        raw = JSON.parse(fs.readFileSync(full, "utf8"));
      } catch {
        continue;
      }
      const defs = Array.isArray(raw) ? raw : [raw];
      for (const d of defs) {
        if (!d || typeof d !== "object") continue;
        const t = d.type;
        if (t === "stimulus" && d.id) {
          const id = stripModulePrefix(d.id);
          stimuliMap.set(id, { id, name: d.name || id, description: d.description });
        } else if (t === "condition" && d.id) {
          const id = stripModulePrefix(d.id);
          condMap.set(id, { id, name: d.name || id, description: d.description });
        } else if (t === "material" && d.id) {
          const id = stripModulePrefix(d.id);
          const catches = Array.isArray(d.catches)
            ? d.catches.map((c: any) => ({
                on: stripModulePrefix(c.on),
                at_least: Number(c.at_least ?? 1),
                becomes: c.becomes ? stripModulePrefix(c.becomes) : undefined,
                transform_to: c.transform_to ? stripModulePrefix(c.transform_to) : undefined,
              }))
            : [];
          matMap.set(id, { id, tag: String(d.tag || id), catches });
        } else if (t === "item" && d.id) {
          const id = stripModulePrefix(d.id);
          itemMap.set(id, {
            id,
            name: d.name || id,
            kind: "item",
            tags: Array.isArray(d.tags) ? d.tags.map(String) : [],
            description: d.description,
          });
        } else if (t === "interaction" && d.id) {
          const verbs: string[] = [];
          if (typeof d.verb === "string") verbs.push(d.verb.toLowerCase());
          if (Array.isArray(d.verbs)) {
            for (const v of d.verbs) verbs.push(String(v).toLowerCase());
          }
          if (Array.isArray(d.aliases)) {
            for (const v of d.aliases) verbs.push(String(v).toLowerCase());
          }
          interactions.push({
            id: stripModulePrefix(d.id),
            label: d.label,
            verbs: [...new Set(verbs)],
            subject: d.subject
              ? {
                  id: d.subject.id ? stripModulePrefix(d.subject.id) : undefined,
                  kind: d.subject.kind,
                  tags: Array.isArray(d.subject.tags) ? d.subject.tags.map(String) : undefined,
                  condition: d.subject.condition ? stripModulePrefix(d.subject.condition) : undefined,
                  not_condition: d.subject.not_condition ? stripModulePrefix(d.subject.not_condition) : undefined,
                }
              : undefined,
            target: {
              id: d.target?.id ? stripModulePrefix(d.target.id) : undefined,
              kind: d.target?.kind,
              tags: Array.isArray(d.target?.tags) ? d.target.tags.map(String) : undefined,
              condition: d.target?.condition ? stripModulePrefix(d.target.condition) : undefined,
              not_condition: d.target?.not_condition ? stripModulePrefix(d.target.not_condition) : undefined,
              reach: typeof d.target?.reach === "number" ? d.target.reach : undefined,
            },
            consume_subject: Boolean(d.consume_subject),
            text: d.text,
            operations: Array.isArray(d.operations) ? d.operations : [],
          });
        } else if (t === "area") {
          const areaId = stripModulePrefix(d.id || "area");
          for (const o of d.objects || []) {
            if (!o || !o.id) continue;
            const id = stripModulePrefix(o.id);
            const tags = Array.isArray(o.tags) ? o.tags.map(String) : [];
            if (typeof o.material === "string" && o.material.trim() && !tags.includes(o.material.trim())) {
              tags.push(o.material.trim());
            }
            objMap.set(id, {
              id,
              name: o.name || id,
              kind: "object",
              tags,
              material: typeof o.material === "string" ? o.material.trim() : undefined,
              sealed: typeof o.sealed === "boolean" ? o.sealed : undefined,
              contents: Array.isArray(o.contents) ? o.contents.map((c: any) => stripModulePrefix(String(c))) : undefined,
              description: o.description,
              at: Array.isArray(o.at) && o.at.length >= 2 ? [Number(o.at[0]), Number(o.at[1])] : undefined,
              defaultConditions: Array.isArray(o.conditions)
                ? o.conditions.map((c: any) => stripModulePrefix(c))
                : undefined,
              areaId,
            });
          }
          for (const inter of d.interactables || []) {
            if (!inter || !inter.id) continue;
            const id = stripModulePrefix(inter.id);
            const tags = Array.isArray(inter.tags) ? inter.tags.map(String) : [];
            if (typeof inter.material === "string" && inter.material.trim() && !tags.includes(inter.material.trim())) {
              tags.push(inter.material.trim());
            }
            objMap.set(id, {
              id,
              name: inter.name || id,
              kind: "object",
              tags,
              material: typeof inter.material === "string" ? inter.material.trim() : undefined,
              sealed: typeof inter.sealed === "boolean" ? inter.sealed : undefined,
              contents: Array.isArray(inter.contents)
                ? inter.contents.map((c: any) => stripModulePrefix(String(c)))
                : undefined,
              description: inter.description || inter.text,
              at: Array.isArray(inter.pos) && inter.pos.length >= 2 ? [Number(inter.pos[0]), Number(inter.pos[1])] : undefined,
              defaultConditions: Array.isArray(inter.conditions)
                ? inter.conditions.map((c: any) => stripModulePrefix(c))
                : undefined,
              areaId,
            });
          }
          for (const a of d.actors || []) {
            if (!a?.id) continue;
            const id = stripModulePrefix(a.id);
            actorMap.set(id, {
              id,
              name: a.name || id,
              kind: "actor",
              tags: Array.isArray(a.tags) ? a.tags.map(String) : [],
              description: a.description,
              at: Array.isArray(a.at) && a.at.length >= 2 ? [Number(a.at[0]), Number(a.at[1])] : undefined,
              areaId,
            });
          }
        }
      }
    }
  }

  return {
    moduleId,
    dirs,
    stimuli: [...stimuliMap.values()],
    conditions: [...condMap.values()],
    materials: [...matMap.values()],
    items: [...itemMap.values()],
    objects: [...objMap.values()],
    actors: [...actorMap.values()],
    interactions,
  };
}

function entityMatchesSpec(
  entity: VocabEntity | null,
  activeCond: string | null,
  spec: AuthoredInteraction["subject"] | AuthoredInteraction["target"] | undefined,
): boolean {
  if (!spec) return entity === null;
  if (!entity) return false;
  if (spec.kind && spec.kind !== entity.kind) return false;
  if (spec.id && spec.id !== entity.id) return false;
  if (spec.tags && spec.tags.length > 0) {
    const tagSet = new Set(entity.tags);
    for (const req of spec.tags) {
      if (!tagSet.has(req)) return false;
    }
  }
  const effectiveConds = new Set<string>(entity.defaultConditions || []);
  if (activeCond) effectiveConds.add(activeCond);
  if (spec.condition && !effectiveConds.has(spec.condition)) return false;
  if (spec.not_condition && effectiveConds.has(spec.not_condition)) return false;
  return true;
}

export function findEntity(
  vocab: ModuleVocabulary,
  id: string | null,
  kind?: "item" | "object" | "actor",
): VocabEntity | null {
  if (!id) return null;
  const clean = stripModulePrefix(id);
  if (!kind || kind === "item") {
    const found = vocab.items.find((x) => x.id === clean);
    if (found) return found;
  }
  if (!kind || kind === "object") {
    const found = vocab.objects.find((x) => x.id === clean);
    if (found) return found;
  }
  if (!kind || kind === "actor") {
    const found = vocab.actors.find((x) => x.id === clean);
    if (found) return found;
  }
  return null;
}

/**
 * Checks whether an interaction tuple is already covered by an authored rule in `interactions.json`.
 */
export function findMatchingAuthoredRule(
  vocab: ModuleVocabulary,
  tuple: InteractionTuple,
): AuthoredInteraction | null {
  const subj = findEntity(vocab, tuple.subjectId, "item");
  const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);
  if (!targ) return null;

  const v = tuple.verb.toLowerCase();
  for (const rule of vocab.interactions) {
    if (!rule.verbs.includes(v)) continue;
    if (rule.subject && !subj) continue;
    if (!rule.subject && subj) continue;
    if (rule.subject && !entityMatchesSpec(subj, tuple.subjectCond, rule.subject)) continue;
    if (!entityMatchesSpec(targ, tuple.targetCond, rule.target)) continue;
    return rule;
  }
  return null;
}

/**
 * Finds spatially nearby objects/actors (Manhattan distance <= 2) in the same area
 * so Model B knows what could plausibly be affected by `to: "adjacent"` / `"cell"`.
 */
export function findNearbyEntities(vocab: ModuleVocabulary, target: VocabEntity, maxDist = 2): VocabEntity[] {
  if (!target.at) return [];
  const [tx, ty] = target.at;
  const pool = [...vocab.objects, ...vocab.actors];
  const out: Array<{ e: VocabEntity; d: number }> = [];
  for (const other of pool) {
    if (other.id === target.id || !other.at) continue;
    if (target.areaId && other.areaId && target.areaId !== other.areaId) continue;
    const d = Math.abs(other.at[0] - tx) + Math.abs(other.at[1] - ty);
    if (d <= maxDist) out.push({ e: other, d });
  }
  out.sort((a, b) => a.d - b.d);
  return out.slice(0, 6).map((x) => x.e);
}

export function classifyBlastRadius(ops: ClosedInteractionOp[]): BlastRadius {
  if (!ops || ops.length === 0) return "none";
  for (const op of ops) {
    if (op.op === "remove_object") return "destructive";
  }
  for (const op of ops) {
    if (
      (op.to === "adjacent" || op.to === "cell") &&
      (op.op === "deliver_stimulus" || op.op === "apply_condition")
    ) {
      return "adjacent_spread";
    }
  }
  return "local";
}

/**
 * Strictly parses and validates Model B JSON output against the module's closed vocabulary.
 * Rejects ANY hallucinated stimulus, condition, item, op, or scope target.
 */
export function validateModelBOutput(
  rawText: string,
  vocab: ModuleVocabulary,
  tuple?: InteractionTuple,
): { ok: true; value: ModelBOutput } | { ok: false; error: string } {
  const cleaned = rawText
    .replace(/<think>[\s\S]*?<\/think>/gi, "")
    .replace(/^```(?:json)?\s*/i, "")
    .replace(/\s*```\s*$/i, "")
    .trim();
  const s = cleaned.indexOf("{");
  const e = cleaned.lastIndexOf("}");
  if (s < 0 || e <= s) return { ok: false, error: "no JSON object found" };

  let parsed: any;
  try {
    parsed = JSON.parse(cleaned.slice(s, e + 1));
  } catch (err: any) {
    return { ok: false, error: `invalid JSON: ${err?.message || err}` };
  }

  const verdict = parsed?.verdict;
  if (verdict === "invalid") {
    if (typeof parsed.reason !== "string" || !parsed.reason.trim()) {
      return { ok: false, error: "invalid.reason must be non-empty string" };
    }
    return { ok: true, value: { verdict: "invalid", reason: parsed.reason.trim().slice(0, 220) } };
  }

  if (verdict === "missing_vocabulary") {
    if (typeof parsed.suggested_effect !== "string" || !parsed.suggested_effect.trim()) {
      return { ok: false, error: "missing_vocabulary.suggested_effect required" };
    }
    if (!Array.isArray(parsed.missing_concepts) || parsed.missing_concepts.length === 0) {
      return { ok: false, error: "missing_vocabulary.missing_concepts must be non-empty array" };
    }
    const concepts = parsed.missing_concepts
      .map((c: any) => String(c || "").trim().toLowerCase())
      .filter(Boolean)
      .slice(0, 6);
    if (concepts.length === 0) return { ok: false, error: "missing_concepts empty after trim" };
    const reason =
      typeof parsed.reason === "string" && parsed.reason.trim()
        ? parsed.reason.trim().slice(0, 220)
        : "module lacks declared vocabulary for this effect";
    return {
      ok: true,
      value: {
        verdict: "missing_vocabulary",
        suggested_effect: parsed.suggested_effect.trim().slice(0, 220),
        missing_concepts: concepts,
        reason,
      },
    };
  }

  if (verdict === "matched") {
    if (!Array.isArray(parsed.operations) || parsed.operations.length === 0 || parsed.operations.length > 5) {
      return { ok: false, error: "matched.operations must have 1..5 ops" };
    }
    if (typeof parsed.text !== "string" || !parsed.text.trim()) {
      return { ok: false, error: "matched.text required" };
    }

    const validStimuli = new Set(vocab.stimuli.map((x) => x.id));
    const validConds = new Set(vocab.conditions.map((x) => x.id));
    const validItems = new Set(vocab.items.map((x) => x.id));

    const ops: ClosedInteractionOp[] = [];
    for (const rawOp of parsed.operations) {
      if (!rawOp || typeof rawOp !== "object") return { ok: false, error: "op must be object" };
      const opName = String(rawOp.op || "").trim();
      if (!ALLOWED_OPS.has(opName)) return { ok: false, error: `unsupported op '${opName}'` };

      let to = rawOp.to ? String(rawOp.to).trim().toLowerCase() : "target";
      if (!ALLOWED_TARGETS.has(to) && tuple) {
        const stripped = to.replace(/^(?:object|item|actor|fixture|container)[\s:]+/i, "").trim();
        const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);
        const subj = tuple.subjectId ? findEntity(vocab, tuple.subjectId, "item") : null;
        if (
          stripped === tuple.targetId.toLowerCase() ||
          (targ && stripped === targ.name.toLowerCase())
        ) {
          to = "target";
        } else if (
          (tuple.subjectId && stripped === tuple.subjectId.toLowerCase()) ||
          (subj && stripped === subj.name.toLowerCase())
        ) {
          to = "subject";
        }
      }
      if (!ALLOWED_TARGETS.has(to)) return { ok: false, error: `unsupported op.to '${to}'` };

      const cleanOp: ClosedInteractionOp = { op: opName as ClosedInteractionOp["op"], to: to as ClosedInteractionOp["to"] };

      if (opName === "deliver_stimulus") {
        const stim = stripModulePrefix(rawOp.stimulus);
        if (!validStimuli.has(stim)) {
          return { ok: false, error: `unknown stimulus '${stim}' (allowed: ${[...validStimuli].join(",")})` };
        }
        const amt = Number(rawOp.amount ?? 1);
        if (!Number.isFinite(amt) || amt <= 0 || amt > 10) {
          return { ok: false, error: `invalid stimulus amount '${rawOp.amount}'` };
        }
        cleanOp.stimulus = stim;
        cleanOp.amount = amt;
      } else if (opName === "apply_condition" || opName === "remove_condition") {
        const cond = stripModulePrefix(rawOp.condition);
        if (!validConds.has(cond)) {
          return { ok: false, error: `unknown condition '${cond}' (allowed: ${[...validConds].join(",")})` };
        }
        cleanOp.condition = cond;
      } else if (opName === "transform_item" || opName === "give_item" || opName === "take_item") {
        const it = stripModulePrefix(rawOp.item);
        if (!validItems.has(it)) {
          return { ok: false, error: `unknown item '${it}' (not in module items)` };
        }
        cleanOp.item = it;
        if (opName !== "transform_item") {
          cleanOp.count = Math.max(1, Math.min(10, Number(rawOp.count ?? 1)));
        }
      } else if (opName === "spend_charge") {
        cleanOp.amount = Math.max(1, Math.min(5, Number(rawOp.amount ?? 1)));
      } else if (opName === "set_state" || opName === "set_item_state") {
        if (typeof rawOp.key !== "string" || !rawOp.key.trim()) {
          return { ok: false, error: `${opName} requires non-empty key` };
        }
        cleanOp.key = rawOp.key.trim();
        cleanOp.value = rawOp.value ?? true;
      } else if (opName === "text") {
        if (typeof rawOp.text !== "string" || !rawOp.text.trim()) {
          return { ok: false, error: "text op requires text" };
        }
        cleanOp.text = rawOp.text.trim().slice(0, 200);
      }

      ops.push(cleanOp);
    }

    const blast = classifyBlastRadius(ops);
    return {
      ok: true,
      value: {
        verdict: "matched",
        operations: ops,
        consume_subject: Boolean(parsed.consume_subject),
        text: parsed.text.trim().slice(0, 220),
        blast_radius: blast,
        generalize:
          parsed.generalize && typeof parsed.generalize === "object"
            ? {
                subject_tags: Array.isArray(parsed.generalize.subject_tags)
                  ? parsed.generalize.subject_tags.map(String).slice(0, 4)
                  : undefined,
                target_tags: Array.isArray(parsed.generalize.target_tags)
                  ? parsed.generalize.target_tags.map(String).slice(0, 4)
                  : undefined,
              }
            : undefined,
      },
    };
  }

  return { ok: false, error: `unknown verdict '${String(verdict)}'` };
}

/**
 * Compiles a matched Model B proposal into a concrete Tales `interaction` JSON definition
 * ready for human audit and crystallization into `interactions.json`.
 */
export function buildCrystallizedRule(
  tuple: InteractionTuple,
  proposal: ModelBMatched,
  vocab: ModuleVocabulary,
): Record<string, unknown> {
  const subj = findEntity(vocab, tuple.subjectId, "item");
  const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);

  const idParts = [
    "jit",
    tuple.verb,
    tuple.subjectId || "bare",
    tuple.subjectCond || "",
    tuple.targetId,
    tuple.targetCond || "",
  ].filter(Boolean);
  const id = idParts.join("_").replace(/[^a-z0-9_]/gi, "_").toLowerCase();

  const rule: Record<string, unknown> = {
    type: "interaction",
    id,
    label: `${tuple.verb} ${subj ? subj.name + " on " : ""}${targ ? targ.name : tuple.targetId}`,
    verb: tuple.verb.toLowerCase(),
  };

  if (subj) {
    const subjMatcher: Record<string, unknown> = { kind: "item" };
    if (proposal.generalize?.subject_tags?.length) {
      subjMatcher.tags = proposal.generalize.subject_tags;
    } else if (subj.tags.length > 0) {
      subjMatcher.tags = subj.tags;
    } else {
      subjMatcher.id = subj.id;
    }
    if (tuple.subjectCond) subjMatcher.condition = tuple.subjectCond;
    rule.subject = subjMatcher;
  }

  const targMatcher: Record<string, unknown> = { kind: tuple.targetKind };
  if (proposal.generalize?.target_tags?.length) {
    targMatcher.tags = proposal.generalize.target_tags;
  } else if (targ && targ.tags.length > 0) {
    targMatcher.tags = targ.tags;
  } else {
    targMatcher.id = tuple.targetId;
  }
  if (tuple.targetCond) targMatcher.condition = tuple.targetCond;
  // Inherit the module's typical object reach (e.g. 2 in Silent Mill, 1 in fire-house)
  let defaultObjReach = 1;
  if (tuple.targetKind !== "item") {
    const reaches = vocab.interactions
      .map((r) => (r.target as any)?.reach)
      .filter((x): x is number => typeof x === "number" && x > 0);
    if (reaches.length > 0) {
      reaches.sort((a, b) => a - b);
      defaultObjReach = reaches[Math.floor(reaches.length / 2)];
    }
  }
  targMatcher.reach = tuple.targetKind === "item" ? 0 : defaultObjReach;
  rule.target = targMatcher;

  // Auto-emit Catala `overrides` when this crystallized rule specializes an existing authored rule
  const verbLower = tuple.verb.toLowerCase();
  const overrides: string[] = [];
  for (const existing of vocab.interactions) {
    if (!existing.verbs.includes(verbLower)) continue;
    if (Boolean(existing.subject) !== Boolean(subj)) continue;
    if (existing.target.kind && existing.target.kind !== tuple.targetKind) continue;
    const exSubjTags = existing.subject?.tags || [];
    const exTargTags = existing.target.tags || [];
    const subjOverlap =
      !subj || exSubjTags.length === 0 || exSubjTags.every((t) => subj.tags.includes(t));
    const targOverlap =
      !targ || exTargTags.length === 0 || exTargTags.every((t) => targ.tags.includes(t));
    if (subjOverlap && targOverlap) {
      overrides.push(existing.id);
    }
  }
  if (overrides.length > 0) rule.overrides = overrides;

  if (proposal.consume_subject) rule.consume_subject = true;
  rule.text = proposal.text;
  rule.operations = proposal.operations;
  return rule;
}

export function formatClosedVocabularyBlock(vocab: ModuleVocabulary): string {
  const lines: string[] = [`[CLOSED VOCABULARY: ${vocab.moduleId}]`];
  lines.push(
    `STIMULI: ${vocab.stimuli.map((s) => `${s.id}${s.description ? `(${s.description})` : ""}`).join(" | ") || "none"}`,
  );
  lines.push(
    `CONDITIONS: ${vocab.conditions.map((c) => `${c.id}${c.description ? `(${c.description})` : ""}`).join(" | ") || "none"}`,
  );
  if (vocab.materials.length > 0) {
    const matStr = vocab.materials
      .map((m) => {
        const cs = m.catches
          .map((c) => `${c.on}>=${c.at_least}->${c.becomes || c.transform_to || "effect"}`)
          .join(",");
        return `${m.tag}[${cs}]`;
      })
      .join(" | ");
    lines.push(`MATERIALS: ${matStr}`);
  }
  lines.push(`ITEMS: ${vocab.items.map((i) => i.id).join(", ")}`);
  lines.push("[/CLOSED VOCABULARY]");
  return lines.join("\n");
}

export function formatEntityMaterialReactions(
  vocab: ModuleVocabulary,
  entity: VocabEntity | null,
  extraConditions?: string[],
  materialOverride?: string,
): string | null {
  if (!entity || !vocab.materials.length) return null;
  const tagSet = new Set(entity.tags);
  if (materialOverride || entity.material) tagSet.add(materialOverride || entity.material!);
  for (const c of extraConditions ?? []) {
    if (c) tagSet.add(stripModulePrefix(c));
  }
  if (tagSet.size === 0) return null;
  const matched = vocab.materials.filter((m) => tagSet.has(m.tag) && m.catches.length > 0);
  if (matched.length === 0) return null;
  return matched
    .map((m) => {
      const cs = m.catches
        .map((c) => `${c.on}>=${c.at_least}->${c.becomes || c.transform_to || "effect"}`)
        .join(",");
      return `${m.tag}[${cs}]`;
    })
    .join(" | ");
}

/**
 * Canonical state-conditioned cache key mirroring `OsirisRulingCache.ComputeStateKey` in C# (#13096).
 * Changes in target conditions, sealed/exposure, state, contents, or world exceptions automatically miss.
 */
export function computeOsirisStateKey(vocab: ModuleVocabulary, tuple: InteractionTuple): string {
  const norm = (s: string | null | undefined) => (s ?? "").trim().toLowerCase();
  const joinSorted = (xs: Array<string | null | undefined>) => {
    const clean = [...new Set(xs.map((x) => norm(x)).filter(Boolean))].sort();
    return clean.length > 0 ? clean.join(",") : "-";
  };
  const stateStr = (st: Record<string, string> | null | undefined) => {
    if (!st) return "";
    const entries = Object.entries(st).sort(([a], [b]) => a.localeCompare(b));
    return entries.length > 0 ? `;st=${entries.map(([k, v]) => `${norm(k)}=${norm(v)}`).join(",")}` : "";
  };

  const subj = findEntity(vocab, tuple.subjectId, "item");
  const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);
  const targConds = [
    ...(tuple.targetConditions ?? []),
    ...(tuple.targetCond ? [tuple.targetCond] : []),
  ].map((c) => stripModulePrefix(c));
  const targMat = tuple.targetMaterial ?? targ?.material ?? null;
  const targSealed = tuple.targetSealed ?? targ?.sealed ?? (targ?.tags.includes("sealed") ? true : null);
  const targContents = targSealed === true ? [] : (tuple.targetContents ?? targ?.contents ?? []);

  const subjKey = subj
    ? `item:${norm(subj.id)};tags=${joinSorted(subj.tags)};cond=${joinSorted([tuple.subjectCond])};sealed=${tuple.subjectSealed === true ? "1" : tuple.subjectSealed === false ? "0" : "-"}${stateStr(tuple.subjectState)}`
    : "none";
  const targKey = [
    `${norm(tuple.targetKind)}:${norm(tuple.targetId)}`,
    targMat ? `;mat=${norm(targMat)}` : "",
    `;tags=${joinSorted(targ?.tags ?? [])}`,
    `;cond=${joinSorted(targConds)}`,
    `;sealed=${targSealed === true ? "1" : targSealed === false ? "0" : "-"}`,
    stateStr(tuple.targetState),
    targContents.length > 0 ? `;in=${joinSorted(targContents)}` : "",
  ].join("");
  const wexc = tuple.worldExceptions && tuple.worldExceptions.length > 0
    ? `|wexc=${joinSorted(tuple.worldExceptions)}`
    : "";
  return `mod=${norm(tuple.moduleId)}|verb=${norm(tuple.verb)}|subj=${subjKey}|targ=${targKey}${wexc}`;
}

export function formatModelBUserPrompt(vocab: ModuleVocabulary, tuple: InteractionTuple): string {
  const subj = findEntity(vocab, tuple.subjectId, "item");
  const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);
  const nearby = targ ? findNearbyEntities(vocab, targ, 2) : [];

  const lines: string[] = [formatClosedVocabularyBlock(vocab)];
  if (tuple.worldExceptions && tuple.worldExceptions.length > 0) {
    lines.push(`WORLD_EXCEPTIONS: ${tuple.worldExceptions.join(", ")}`);
  }
  lines.push("", "[INTERACTION]");
  lines.push(`VERB: ${tuple.verb}`);
  if (subj) {
    const sSealed = tuple.subjectSealed ?? subj.sealed;
    const sSealedTag = typeof sSealed === "boolean" ? ` sealed=${sSealed}` : "";
    lines.push(
      `SUBJECT: item ${subj.id} "${subj.name}" tags=[${subj.tags.join(",")}] cond=${tuple.subjectCond || "none"}${sSealedTag}${subj.description ? ` desc="${subj.description}"` : ""}`,
    );
    const subjMat = formatEntityMaterialReactions(vocab, subj);
    if (subjMat) lines.push(`SUBJECT_MATERIAL_REACTIONS: ${subjMat}`);
  } else {
    lines.push("SUBJECT: none (bare-handed / unary)");
  }

  const allTargetConds = [
    ...new Set([
      ...(tuple.targetConditions ?? []),
      ...(tuple.targetCond ? [tuple.targetCond] : []),
    ].map((c) => stripModulePrefix(c)).filter(Boolean)),
  ];
  const condStr = allTargetConds.length > 0 ? allTargetConds.join(",") : "none";
  const tMat = tuple.targetMaterial ?? targ?.material;
  const tSealed = tuple.targetSealed ?? targ?.sealed ?? (targ?.tags.includes("sealed") ? true : undefined);
  const tContents = tSealed === true ? undefined : (tuple.targetContents ?? targ?.contents);
  const tStateEntries = tuple.targetState ? Object.entries(tuple.targetState) : [];
  const tMeta = [
    tMat ? `material=${tMat}` : "",
    typeof tSealed === "boolean" ? `sealed=${tSealed}` : "",
    tStateEntries.length > 0 ? `state={${tStateEntries.map(([k, v]) => `${k}=${v}`).join(",")}}` : "",
    tContents && tContents.length > 0 ? `contents=[${tContents.join(",")}]` : "",
  ]
    .filter(Boolean)
    .join(" ");

  if (targ) {
    const effectiveTargTags = tSealed === false ? targ.tags.filter((t) => t.toLowerCase() !== "sealed") : targ.tags;
    lines.push(
      `TARGET: ${targ.kind} ${targ.id} "${targ.name}" tags=[${effectiveTargTags.join(",")}] cond=${condStr}${tMeta ? ` ${tMeta}` : ""}${targ.description ? ` desc="${targ.description}"` : ""}`,
    );
    const targMat = formatEntityMaterialReactions(vocab, targ, allTargetConds, tMat);
    if (targMat) lines.push(`TARGET_MATERIAL_REACTIONS: ${targMat}`);
  } else {
    lines.push(`TARGET: ${tuple.targetKind} ${tuple.targetId} cond=${condStr}${tMeta ? ` ${tMeta}` : ""}`);
  }
  if (nearby.length > 0) {
    lines.push(
      `NEARBY_ENTITIES (within 2 tiles of target): ${nearby
        .map((n) => `${n.kind}:${n.id}"${n.name}"[${n.tags.join(",")}]`)
        .join(" | ")}`,
    );
  }
  if (tuple.flowsSummary) {
    const f = tuple.flowsSummary;
    const fParts = [
      typeof f.burning_voxels === "number" ? `burning=${f.burning_voxels}vox` : "",
      typeof f.burning_kw === "number" ? `(${f.burning_kw}kW)` : "",
      typeof f.smoke_grams === "number" ? `smoke=${f.smoke_grams}g` : "",
      typeof f.water_m3 === "number" ? `water=${f.water_m3}m3` : "",
      f.local_note || "",
    ].filter(Boolean);
    if (fParts.length > 0) {
      lines.push(`LOCAL_FLOWS: ${fParts.join(" ")}`);
    }
  }
  lines.push("[/INTERACTION]");
  return lines.join("\n");
}

export function buildModelBChatMessages(
  vocab: ModuleVocabulary,
  tuple: InteractionTuple,
  label?: ModelBOutput,
): Array<{ role: "system" | "user" | "assistant"; content: string }> {
  const msgs: Array<{ role: "system" | "user" | "assistant"; content: string }> = [
    { role: "system", content: MODEL_B_SYSTEM_PROMPT },
    { role: "user", content: formatModelBUserPrompt(vocab, tuple) },
  ];
  if (label) {
    msgs.push({ role: "assistant", content: JSON.stringify(label) });
  }
  return msgs;
}
