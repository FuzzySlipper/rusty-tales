#!/usr/bin/env node
/**
 * Builds balanced train / val / eval_in_domain / eval_unseen_vocab SFT datasets
 * for Model B (Tiny Closed-Vocabulary Systemic Interaction Fallback Resolver).
 *
 * v2 upgrades:
 *   - Supports all 6 diverse training worlds (fire-house, Silent Mill tight + expanded,
 *     clockwork-vault, herbalist-conservatory, goblin-pantry)
 *   - Supports multiple unseen-vocabulary eval DBs (alchemy-cellar-eval + alchemist-attic)
 *   - Substitutes {actor.name}/{subject.name}/{target.name} in authored rule anchors
 *   - Generates counterfactual Vocabulary Ablation pairs on `train` (removes the needed
 *     stimulus/condition from [CLOSED VOCABULARY] -> flips label to `missing_vocabulary`)
 *     so the tiny model learns the exact causal boundary between `matched` and `missing_vocabulary`!
 */

import fs from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import {
  type InteractionTuple,
  type ModelBMatched,
  type ModelBMissingVocab,
  type ModelBOutput,
  type ModuleVocabulary,
  buildModelBChatMessages,
  classifyBlastRadius,
  findEntity,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

const DEFAULT_TRAIN_MODULES = [
  "fire-house",
  "ultima-systemic-demo",
  "ultima-systemic-demo-expanded",
  "clockwork-vault",
  "herbalist-conservatory",
  "goblin-pantry",
];

function parseArgs(argv: string[]) {
  const map = new Map<string, string>();
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith("--") && i + 1 < argv.length) {
      map.set(argv[i].slice(2), argv[++i]);
    }
  }
  const unseenRaw =
    map.get("unseen-dbs") ||
    map.get("unseen-db") ||
    ".runtime/interaction-coverage/alchemy-eval.sqlite,.runtime/interaction-coverage/attic-eval.sqlite";
  return {
    trainDb: map.get("train-db") || ".runtime/interaction-coverage/coverage.sqlite",
    unseenDbs: unseenRaw
      .split(",")
      .map((s) => s.trim())
      .filter(Boolean),
    outDir: map.get("out-dir") || ".runtime/model-b-v2/dataset",
    maxInvalidRatio: Number(map.get("max-invalid-ratio") || "1.35"),
    ablateFrac: Number(map.get("ablate-frac") || "0.65"),
  };
}

function deterministicShuffle<T>(arr: T[], seed = 2026): T[] {
  const copy = arr.slice();
  let s = seed >>> 0;
  for (let i = copy.length - 1; i > 0; i--) {
    s = (Math.imul(1664525, s) + 1013904223) >>> 0;
    const j = s % (i + 1);
    const tmp = copy[i];
    copy[i] = copy[j];
    copy[j] = tmp;
  }
  return copy;
}

function renderTemplateText(text: string, vocab: ModuleVocabulary, tuple: InteractionTuple): string {
  const subj = findEntity(vocab, tuple.subjectId, "item");
  const targ = findEntity(vocab, tuple.targetId, tuple.targetKind);
  return text
    .replace(/\{actor\.name\}/gi, "You")
    .replace(/\{subject\.name\}/gi, subj ? subj.name : tuple.subjectId || "your hand")
    .replace(/\{target\.name\}/gi, targ ? targ.name : tuple.targetId);
}

function extractRowsFromDb(dbPath: string, includeModules?: Set<string>) {
  const db = new DatabaseSync(dbPath);
  const vocabMap = new Map<string, ModuleVocabulary>();
  try {
    const mods = db.prepare("SELECT module_id, vocab_json FROM modules").all() as Array<{
      module_id: string;
      vocab_json: string;
    }>;
    for (const m of mods) {
      if (includeModules && !includeModules.has(m.module_id)) continue;
      vocabMap.set(m.module_id, JSON.parse(m.vocab_json));
    }

    const rawRows = db
      .prepare(
        `SELECT * FROM tuples
         WHERE status IN ('matched', 'invalid', 'missing_vocabulary')
           AND label_json IS NOT NULL`,
      )
      .all() as any[];

    const out: any[] = [];
    for (const r of rawRows) {
      const vocab = vocabMap.get(r.module_id);
      if (!vocab) continue;
      const tuple: InteractionTuple = {
        moduleId: r.module_id,
        verb: r.verb,
        subjectId: r.subject_id,
        subjectCond: r.subject_cond,
        targetId: r.target_id,
        targetKind: r.target_kind,
        targetCond: r.target_cond,
      };
      let label: ModelBOutput = JSON.parse(r.label_json);
      let isAuditOverride = false;
      if (r.audit_status === "rejected_invalid") {
        label = {
          verdict: "invalid",
          reason: r.audit_note || "That produces no meaningful effect here.",
        };
        isAuditOverride = true;
      }
      out.push({
        schema: "tales-model-b-sft-v2",
        tupleId: r.id,
        moduleId: r.module_id,
        verdict: label.verdict,
        blastRadius: r.blast_radius || "none",
        auditStatus: r.audit_status,
        auditOverride: isAuditOverride,
        provider: r.provider,
        tuple,
        label,
        messages: buildModelBChatMessages(vocab, tuple, label),
      });
    }

    // Include up to 3 diverse concrete realizations per authored rule (clean rendered narration!)
    const authoredRows = db
      .prepare(`SELECT * FROM tuples WHERE status = 'authored' AND authored_rule_id IS NOT NULL ORDER BY id`)
      .all() as any[];
    const perRuleCount = new Map<string, number>();
    for (const r of deterministicShuffle(authoredRows, 909)) {
      const vocab = vocabMap.get(r.module_id);
      if (!vocab) continue;
      const ruleKey = `${r.module_id}:${r.authored_rule_id}`;
      const used = perRuleCount.get(ruleKey) || 0;
      if (used >= 3) continue;
      const rule = vocab.interactions.find((x) => x.id === r.authored_rule_id);
      if (!rule || !rule.operations || rule.operations.length === 0) continue;

      const tuple: InteractionTuple = {
        moduleId: r.module_id,
        verb: r.verb,
        subjectId: r.subject_id,
        subjectCond: r.subject_cond,
        targetId: r.target_id,
        targetKind: r.target_kind,
        targetCond: r.target_cond,
      };
      const candidate = {
        verdict: "matched",
        operations: rule.operations,
        consume_subject: Boolean(rule.consume_subject),
        text: renderTemplateText(rule.text || `${rule.label || rule.id} takes effect.`, vocab, tuple),
      };
      const validated = validateModelBOutput(JSON.stringify(candidate), vocab);
      if (!validated.ok || validated.value.verdict !== "matched") continue;

      perRuleCount.set(ruleKey, used + 1);
      out.push({
        schema: "tales-model-b-sft-v2",
        tupleId: r.id,
        moduleId: r.module_id,
        verdict: "matched",
        blastRadius: classifyBlastRadius(validated.value.operations),
        auditStatus: "authored",
        auditOverride: false,
        provider: "authored_rule",
        tuple,
        label: validated.value,
        messages: buildModelBChatMessages(vocab, tuple, validated.value),
      });
    }
    return { rows: out, vocabMap };
  } finally {
    db.close();
  }
}

/**
 * Generates a paired counterfactual `missing_vocabulary` training example from a gold `matched` row
 * by removing the required stimulus or condition from that row's [CLOSED VOCABULARY] block.
 */
function makeVocabularyAblationPair(row: any, vocab: ModuleVocabulary): any | null {
  if (row.verdict !== "matched") return null;
  const lbl = row.label as ModelBMatched;
  const ops = lbl.operations || [];

  const stimsUsed = [...new Set(ops.map((o) => o.stimulus).filter(Boolean) as string[])];
  const condsUsed = [...new Set(ops.map((o) => o.condition).filter(Boolean) as string[])];
  const missing: string[] = [];

  let ablatedVocab: ModuleVocabulary;
  if (stimsUsed.length > 0 && vocab.stimuli.length > 1) {
    const dropSet = new Set(stimsUsed);
    missing.push(...stimsUsed.map((s) => `stimulus:${s}`));
    ablatedVocab = {
      ...vocab,
      stimuli: vocab.stimuli.filter((s) => !dropSet.has(s.id)),
      materials: vocab.materials
        .map((m) => ({ ...m, catches: m.catches.filter((c) => !dropSet.has(c.on)) }))
        .filter((m) => m.catches.length > 0),
    };
  } else if (condsUsed.length > 0 && vocab.conditions.length > 1) {
    const dropSet = new Set(condsUsed);
    // Don't ablate a condition that's actively on the tuple itself!
    if (
      (row.tuple?.targetCond && dropSet.has(row.tuple.targetCond)) ||
      (row.tuple?.subjectCond && dropSet.has(row.tuple.subjectCond))
    ) {
      return null;
    }
    missing.push(...condsUsed.map((c) => `condition:${c}`));
    ablatedVocab = {
      ...vocab,
      conditions: vocab.conditions.filter((c) => !dropSet.has(c.id)),
      materials: vocab.materials
        .map((m) => ({ ...m, catches: m.catches.filter((c) => !c.becomes || !dropSet.has(c.becomes)) }))
        .filter((m) => m.catches.length > 0),
    };
  } else {
    return null;
  }

  const ablatedLabel: ModelBMissingVocab = {
    verdict: "missing_vocabulary",
    suggested_effect: lbl.text,
    missing_concepts: missing,
    reason: `The module closed vocabulary does not declare ${missing.join(", ")} needed to represent this effect.`,
  };

  return {
    schema: "tales-model-b-sft-v2",
    tupleId: -row.tupleId,
    moduleId: row.moduleId,
    verdict: "missing_vocabulary",
    blastRadius: "none",
    auditStatus: "vocab_ablation",
    auditOverride: false,
    provider: "vocab_ablation",
    tuple: row.tuple,
    label: ablatedLabel,
    messages: buildModelBChatMessages(ablatedVocab, row.tuple, ablatedLabel),
  };
}

function summarize(rows: any[]) {
  const byVerdict: Record<string, number> = {};
  const byModule: Record<string, number> = {};
  const byProvider: Record<string, number> = {};
  for (const r of rows) {
    byVerdict[r.verdict] = (byVerdict[r.verdict] || 0) + 1;
    byModule[r.moduleId] = (byModule[r.moduleId] || 0) + 1;
    byProvider[r.provider || "unknown"] = (byProvider[r.provider || "unknown"] || 0) + 1;
  }
  return { count: rows.length, byVerdict, byModule, byProvider };
}

function writeJsonl(p: string, rows: any[]) {
  fs.writeFileSync(p, rows.map((r) => JSON.stringify(r)).join("\n") + (rows.length ? "\n" : ""), "utf8");
}

function main() {
  const args = parseArgs(process.argv.slice(2));
  fs.mkdirSync(args.outDir, { recursive: true });

  const trainModules = new Set(DEFAULT_TRAIN_MODULES);
  const { rows: allInDomain, vocabMap } = extractRowsFromDb(args.trainDb, trainModules);

  const unseenRows: any[] = [];
  for (const udb of args.unseenDbs) {
    if (!fs.existsSync(udb)) continue;
    const { rows } = extractRowsFromDb(udb);
    for (const r of rows) {
      if (!trainModules.has(r.moduleId) && r.provider !== "authored_rule") {
        unseenRows.push(r);
      }
    }
  }

  // Stratified split of in-domain rows by verdict: 12% eval_in_domain, 10% val, 78% train pool
  const byVerdict = new Map<string, any[]>();
  for (const r of allInDomain) {
    const list = byVerdict.get(r.verdict) || [];
    list.push(r);
    byVerdict.set(r.verdict, list);
  }

  const trainPool: any[] = [];
  const valRows: any[] = [];
  const evalInDomain: any[] = [];

  for (const [v, list] of byVerdict.entries()) {
    const shuf = deterministicShuffle(list, v.length * 997 + 42);
    const nEval = Math.max(4, Math.round(shuf.length * 0.12));
    const nVal = Math.max(4, Math.round(shuf.length * 0.10));
    evalInDomain.push(...shuf.slice(0, nEval));
    valRows.push(...shuf.slice(nEval, nEval + nVal));
    trainPool.push(...shuf.slice(nEval + nVal));
  }

  const trainMatched = trainPool.filter((r) => r.verdict === "matched");
  const trainMissing = trainPool.filter((r) => r.verdict === "missing_vocabulary");
  const trainInvalidOverrides = trainPool.filter((r) => r.verdict === "invalid" && r.auditOverride);
  const trainInvalidPlain = deterministicShuffle(
    trainPool.filter((r) => r.verdict === "invalid" && !r.auditOverride),
    777,
  );

  // Generate counterfactual Vocabulary Ablation `missing_vocabulary` pairs strictly from trainMatched!
  const ablatedMissing: any[] = [];
  const ablateCandidates = deterministicShuffle(trainMatched, 404);
  const targetAblateCount = Math.round(trainMatched.length * args.ablateFrac);
  for (const row of ablateCandidates) {
    if (ablatedMissing.length >= targetAblateCount) break;
    const vocab = vocabMap.get(row.moduleId);
    if (!vocab) continue;
    const pair = makeVocabularyAblationPair(row, vocab);
    if (pair) ablatedMissing.push(pair);
  }

  const nonInvalidCount = trainMatched.length + trainMissing.length + ablatedMissing.length;
  const maxInvalid = Math.max(120, Math.round(nonInvalidCount * args.maxInvalidRatio));
  const keptInvalid = [
    ...trainInvalidOverrides,
    ...trainInvalidPlain.slice(0, Math.max(0, maxInvalid - trainInvalidOverrides.length)),
  ];

  // Put real missing_vocabulary 2x alongside ablated contrastive twins so natural wording is also well represented
  const trainFinal = deterministicShuffle(
    [...trainMatched, ...trainMissing, ...trainMissing, ...ablatedMissing, ...keptInvalid],
    1337,
  );

  writeJsonl(path.join(args.outDir, "train.jsonl"), trainFinal);
  writeJsonl(path.join(args.outDir, "val.jsonl"), deterministicShuffle(valRows, 101));
  writeJsonl(path.join(args.outDir, "eval_in_domain.jsonl"), deterministicShuffle(evalInDomain, 202));
  writeJsonl(path.join(args.outDir, "eval_unseen_vocab.jsonl"), deterministicShuffle(unseenRows, 303));

  const manifest = {
    createdAt: new Date().toISOString(),
    inDomainTotal: allInDomain.length,
    trainPoolRaw: trainPool.length,
    vocabAblationAdded: ablatedMissing.length,
    invalidDownsampledFrom: trainInvalidPlain.length + trainInvalidOverrides.length,
    train: summarize(trainFinal),
    val: summarize(valRows),
    eval_in_domain: summarize(evalInDomain),
    eval_unseen_vocab: summarize(unseenRows),
  };
  fs.writeFileSync(path.join(args.outDir, "manifest.json"), JSON.stringify(manifest, null, 2) + "\n", "utf8");
  console.log(JSON.stringify(manifest, null, 2));
}

main();
