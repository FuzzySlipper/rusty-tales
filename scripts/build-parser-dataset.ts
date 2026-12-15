#!/usr/bin/env node
/**
 * Builds deduplicated train/val/eval_unseen SFT chat datasets for Model A
 * (Tiny Semantic Input Router / Parser) from raw collector JSONL files.
 *
 * Usage:
 *   node scripts/build-parser-dataset.ts \
 *     --train-glob .runtime/parser-v1/train \
 *     --eval-glob  .runtime/parser-v1/eval \
 *     --out-dir    .runtime/parser-v1/dataset
 */

import fs from "node:fs";
import path from "node:path";
import { buildParserChatMessages, parseRouterOutput } from "./parser-router-core.ts";

function parseArgs(argv: string[]) {
  const map = new Map<string, string>();
  for (let i = 0; i < argv.length; i++) {
    if (argv[i].startsWith("--") && i + 1 < argv.length) {
      map.set(argv[i].slice(2), argv[++i]);
    }
  }
  const trainDir = map.get("train-dir");
  const evalDir = map.get("eval-dir");
  const outDir = map.get("out-dir");
  const valFrac = Number(map.get("val-frac") || "0.08");
  if (!trainDir || !outDir) {
    console.error("Usage: node scripts/build-parser-dataset.ts --train-dir <dir> [--eval-dir <dir>] --out-dir <dir>");
    process.exit(1);
  }
  return { trainDir, evalDir, outDir, valFrac };
}

function readJsonlDirs(dirsCsv: string): any[] {
  const rows: any[] = [];
  for (const rawDir of dirsCsv.split(",").map((s) => s.trim()).filter(Boolean)) {
    if (!fs.existsSync(rawDir)) continue;
    const files = fs
      .readdirSync(rawDir)
      .filter((f) => f.endsWith(".jsonl"))
      .sort();
    for (const f of files) {
      const full = path.join(rawDir, f);
      for (const line of fs.readFileSync(full, "utf8").split("\n")) {
        const trimmed = line.trim();
        if (!trimmed) continue;
        try {
          rows.push(JSON.parse(trimmed));
        } catch {
          // skip partial line
        }
      }
    }
  }
  return rows;
}

function normalizeUtteranceKey(campaign: string, area: string, utterance: string): string {
  return `${campaign}|${area}|${utterance.toLowerCase().replace(/\s+/g, " ").trim()}`;
}

function dedupeAndFormat(rawRows: any[], seenKeys: Set<string>) {
  const out: any[] = [];
  let droppedInvalid = 0;
  let droppedDup = 0;

  for (const r of rawRows) {
    if (!r || typeof r.utterance !== "string" || typeof r.roomContext !== "string" || !r.label) {
      droppedInvalid++;
      continue;
    }
    const parsed = parseRouterOutput(JSON.stringify(r.label));
    if (!parsed.ok) {
      droppedInvalid++;
      continue;
    }
    if (parsed.value.kind === "clarify" && /adventure has ended/i.test(parsed.value.msg)) {
      droppedInvalid++;
      continue;
    }
    const key = normalizeUtteranceKey(String(r.campaign || ""), String(r.area || ""), r.utterance);
    if (seenKeys.has(key)) {
      droppedDup++;
      continue;
    }
    seenKeys.add(key);

    out.push({
      schema: "tales-parser-sft-v1",
      split: r.split || "train",
      campaign: r.campaign,
      seed: r.seed,
      screen: r.screen,
      area: r.area,
      persona: r.persona,
      playerProvider: r.playerProvider,
      interpreterProvider: r.interpreterProvider,
      kind: parsed.value.kind,
      execVerified: Boolean(r.execVerified),
      selfCorrected: Boolean(r.selfCorrected),
      utterance: r.utterance,
      label: parsed.value,
      messages: buildParserChatMessages(r.roomContext, r.utterance, parsed.value),
    });
  }
  return { out, droppedInvalid, droppedDup };
}

function deterministicShuffle<T>(arr: T[], seed = 42): T[] {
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

function summarize(rows: any[]) {
  const byKind: Record<string, number> = {};
  const byCampaign: Record<string, number> = {};
  const byPlayer: Record<string, number> = {};
  const byInterp: Record<string, number> = {};
  let execVerified = 0;
  let selfCorrected = 0;

  for (const r of rows) {
    byKind[r.kind] = (byKind[r.kind] || 0) + 1;
    byCampaign[r.campaign] = (byCampaign[r.campaign] || 0) + 1;
    byPlayer[r.playerProvider] = (byPlayer[r.playerProvider] || 0) + 1;
    byInterp[r.interpreterProvider] = (byInterp[r.interpreterProvider] || 0) + 1;
    if (r.execVerified) execVerified++;
    if (r.selfCorrected) selfCorrected++;
  }
  return {
    count: rows.length,
    execVerified,
    selfCorrected,
    byKind,
    byCampaign,
    byPlayer,
    byInterp,
  };
}

function writeJsonl(filePath: string, rows: any[]) {
  fs.writeFileSync(filePath, rows.map((r) => JSON.stringify(r)).join("\n") + (rows.length ? "\n" : ""), "utf8");
}

function main() {
  const args = parseArgs(process.argv.slice(2));
  fs.mkdirSync(args.outDir, { recursive: true });

  const seenTrain = new Set<string>();
  const rawTrain = readJsonlDirs(args.trainDir);
  const { out: allTrain, droppedInvalid: trBad, droppedDup: trDup } = dedupeAndFormat(rawTrain, seenTrain);

  const shuffled = deterministicShuffle(allTrain, 1337);
  const valCount = Math.max(20, Math.round(shuffled.length * args.valFrac));
  const valRows = shuffled.slice(0, valCount);
  const trainRows = shuffled.slice(valCount);

  const seenEval = new Set<string>();
  const rawEval = args.evalDir ? readJsonlDirs(args.evalDir) : [];
  const { out: evalUnseen, droppedInvalid: evBad, droppedDup: evDup } = dedupeAndFormat(rawEval, seenEval);

  // Guard: verify zero campaign overlap between train and eval_unseen
  const trainCampaigns = new Set(trainRows.map((r) => r.campaign));
  const overlap = [...new Set(evalUnseen.map((r) => r.campaign))].filter((c) => trainCampaigns.has(c));
  if (overlap.length > 0) {
    console.warn(`WARNING: Campaign overlap between train and eval_unseen: ${overlap.join(", ")}`);
  }

  writeJsonl(path.join(args.outDir, "train.jsonl"), trainRows);
  writeJsonl(path.join(args.outDir, "val.jsonl"), valRows);
  writeJsonl(path.join(args.outDir, "eval_unseen.jsonl"), evalUnseen);

  const manifest = {
    createdAt: new Date().toISOString(),
    trainRaw: rawTrain.length,
    trainDroppedInvalid: trBad,
    trainDroppedDup: trDup,
    evalRaw: rawEval.length,
    evalDroppedInvalid: evBad,
    evalDroppedDup: evDup,
    campaignOverlap: overlap,
    train: summarize(trainRows),
    val: summarize(valRows),
    eval_unseen: summarize(evalUnseen),
  };
  fs.writeFileSync(path.join(args.outDir, "manifest.json"), JSON.stringify(manifest, null, 2) + "\n", "utf8");
  console.log(JSON.stringify(manifest, null, 2));
}

main();
