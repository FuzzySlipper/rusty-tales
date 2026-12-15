#!/usr/bin/env node
/**
 * Builds balanced train / val / eval_in_domain / eval_unseen_vocab SFT datasets
 * for Model B (Tiny Closed-Vocabulary Systemic Interaction Fallback Resolver).
 */

import fs from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import {
  type InteractionTuple,
  type ModelBOutput,
  type ModuleVocabulary,
  buildModelBChatMessages,
  classifyBlastRadius,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

function parseArgs(argv: string[]) {
  const map = new Map<string, string>();
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith("--") && i + 1 < argv.length) {
      map.set(argv[i].slice(2), argv[++i]);
    }
  }
  return {
    trainDb: map.get("train-db") || ".runtime/interaction-coverage/coverage.sqlite",
    unseenDb: map.get("unseen-db") || ".runtime/interaction-coverage/alchemy-eval.sqlite",
    outDir: map.get("out-dir") || ".runtime/model-b-v1/dataset",
    maxInvalidRatio: Number(map.get("max-invalid-ratio") || "1.8"),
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

function extractRowsFromDb(dbPath: string, includeModules?: Set<string>) {
  const db = new DatabaseSync(dbPath);
  try {
    const mods = db.prepare("SELECT module_id, vocab_json FROM modules").all() as Array<{
      module_id: string;
      vocab_json: string;
    }>;
    const vocabMap = new Map<string, ModuleVocabulary>();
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
        schema: "tales-model-b-sft-v1",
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

    // Also include up to 4 diverse concrete realizations per hand-authored `interactions.json` rule
    // as gold `matched` anchor rows (strictly validated against Model B's closed-vocab schema!).
    const authoredRows = db
      .prepare(`SELECT * FROM tuples WHERE status = 'authored' AND authored_rule_id IS NOT NULL ORDER BY RANDOM()`)
      .all() as any[];
    const perRuleCount = new Map<string, number>();
    for (const r of authoredRows) {
      const vocab = vocabMap.get(r.module_id);
      if (!vocab) continue;
      const ruleKey = `${r.module_id}:${r.authored_rule_id}`;
      const used = perRuleCount.get(ruleKey) || 0;
      if (used >= 4) continue;
      const rule = vocab.interactions.find((x) => x.id === r.authored_rule_id);
      if (!rule || !rule.operations || rule.operations.length === 0) continue;

      const candidate = {
        verdict: "matched",
        operations: rule.operations,
        consume_subject: Boolean(rule.consume_subject),
        text: rule.text || `${rule.label || rule.id} takes effect.`,
      };
      const validated = validateModelBOutput(JSON.stringify(candidate), vocab);
      if (!validated.ok || validated.value.verdict !== "matched") continue;

      perRuleCount.set(ruleKey, used + 1);
      const tuple: InteractionTuple = {
        moduleId: r.module_id,
        verb: r.verb,
        subjectId: r.subject_id,
        subjectCond: r.subject_cond,
        targetId: r.target_id,
        targetKind: r.target_kind,
        targetCond: r.target_cond,
      };
      out.push({
        schema: "tales-model-b-sft-v1",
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
    return out;
  } finally {
    db.close();
  }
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

  const trainModules = new Set(["fire-house", "ultima-systemic-demo", "ultima-systemic-demo-expanded"]);
  const allInDomain = extractRowsFromDb(args.trainDb, trainModules);
  const unseenRows = fs.existsSync(args.unseenDb)
    ? extractRowsFromDb(args.unseenDb, new Set(["alchemy-cellar-eval"]))
    : [];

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
    const nEval = Math.max(3, Math.round(shuf.length * 0.12));
    const nVal = Math.max(3, Math.round(shuf.length * 0.10));
    evalInDomain.push(...shuf.slice(0, nEval));
    valRows.push(...shuf.slice(nEval, nEval + nVal));
    trainPool.push(...shuf.slice(nEval + nVal));
  }

  // Balance train pool: keep ALL matched, ALL missing_vocabulary, ALL audit_overrides,
  // and cap plain `invalid` rows so non-invalid classes aren't drowned out!
  // Also lightly upsample `missing_vocabulary` (2x if scarce) so the tiny model learns the 3rd class sharply.
  const trainMatched = trainPool.filter((r) => r.verdict === "matched");
  const trainMissing = trainPool.filter((r) => r.verdict === "missing_vocabulary");
  const trainInvalidOverrides = trainPool.filter((r) => r.verdict === "invalid" && r.auditOverride);
  const trainInvalidPlain = deterministicShuffle(
    trainPool.filter((r) => r.verdict === "invalid" && !r.auditOverride),
    777,
  );

  const nonInvalidCount = trainMatched.length + trainMissing.length;
  const maxInvalid = Math.max(80, Math.round(nonInvalidCount * args.maxInvalidRatio));
  const keptInvalid = [...trainInvalidOverrides, ...trainInvalidPlain.slice(0, Math.max(0, maxInvalid - trainInvalidOverrides.length))];

  // Mild 2x upsample on missing_vocabulary if it's < 20% of matched
  const extraMissing = trainMissing.length < trainMatched.length * 0.6 ? trainMissing : [];
  const trainFinal = deterministicShuffle([...trainMatched, ...trainMissing, ...extraMissing, ...keptInvalid], 1337);

  writeJsonl(path.join(args.outDir, "train.jsonl"), trainFinal);
  writeJsonl(path.join(args.outDir, "val.jsonl"), deterministicShuffle(valRows, 101));
  writeJsonl(path.join(args.outDir, "eval_in_domain.jsonl"), deterministicShuffle(evalInDomain, 202));
  writeJsonl(path.join(args.outDir, "eval_unseen_vocab.jsonl"), deterministicShuffle(unseenRows, 303));

  const manifest = {
    createdAt: new Date().toISOString(),
    inDomainTotal: allInDomain.length,
    trainPoolRaw: trainPool.length,
    missingUpsampledBy: extraMissing.length,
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
