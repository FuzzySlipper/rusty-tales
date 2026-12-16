#!/usr/bin/env node
/**
 * Deterministic benchmark, trace validator, and SFT exporter for Rusty Tales
 * embedded Pi agent runs (Slice 5 — #11623).
 *
 * Subcommands:
 *   node scripts/tales-eval.ts validate <trace.jsonl> [--session <session.jsonl>] [--verify-replay] [--json]
 *   node scripts/tales-eval.ts summary <file1.jsonl> [file2.jsonl ...] [--format markdown|json] [--extended]
 *   node scripts/tales-eval.ts export-sft <trace.jsonl> --out <sft.jsonl> [--track delegate|surrogate] [--include-refused] [--json]
 *   node scripts/tales-eval.ts run (--suite <suite.json> | --campaign <id> --seed <n> --model <m>) [options]
 */

import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  type EvalMetricsRow,
  type SessionRecorderEntry,
  type TraceDatasetInput,
  type TraceHeaderRecord,
  type TraceRecord,
  type TraceSummaryRecord,
  buildDelegateDataset,
  computeEvalMetrics,
  exportTraceToSftExamples,
  formatBenchmarkTable,
  validateTraceRecord,
  verifyTraceSessionAlignment,
} from "./pi-tales-core.ts";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(SCRIPT_DIR, "..");
const AGENT_SCRIPT = path.join(SCRIPT_DIR, "tales-pi-agent.ts");

function defaultTalesBin(): string {
  if (process.env.TALES_PLAYTEST_TALES_BIN) {
    return process.env.TALES_PLAYTEST_TALES_BIN;
  }
  const built = path.join(REPO_ROOT, "src", "RustyTales.Cli", "bin", "Debug", "net10.0", "tales");
  return fs.existsSync(built) ? built : "tales";
}

function readJsonl<T = any>(filePath: string): Array<{ line: number; data: T }> {
  const raw = fs.readFileSync(filePath, "utf8");
  const rows: Array<{ line: number; data: T }> = [];
  const lines = raw.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const trimmed = lines[i].trim();
    if (!trimmed) continue;
    rows.push({ line: i + 1, data: JSON.parse(trimmed) as T });
  }
  return rows;
}

function resolveSessionPath(
  traceRecords: TraceRecord[],
  explicitSessionPath?: string,
  sessionsDir = path.join(REPO_ROOT, ".runtime", "sessions"),
): string | null {
  if (explicitSessionPath && fs.existsSync(explicitSessionPath)) {
    return explicitSessionPath;
  }
  const header = traceRecords.find((r): r is TraceHeaderRecord => r.type === "trace_header");
  const summary = [...traceRecords].reverse().find((r): r is TraceSummaryRecord => r.type === "trace_summary");
  const candidates = [
    summary?.sessionLogPath,
    header?.sessionLogPath,
    summary?.sessionId ? path.join(sessionsDir, `${summary.sessionId}.jsonl`) : null,
    header?.sessionId ? path.join(sessionsDir, `${header.sessionId}.jsonl`) : null,
  ].filter((p): p is string => Boolean(p));

  for (const p of candidates) {
    if (fs.existsSync(p)) return p;
  }
  return null;
}

function verifyReplayDeterministic(
  talesBin: string,
  sessionPath: string,
): { ok: boolean; lineCount: number; error?: string } {
  const tmpScript = path.join(os.tmpdir(), `tales-eval-replay-${Date.now()}-${Math.random().toString(36).slice(2)}.script`);
  try {
    const expOut = execFileSync(talesBin, ["replay", "export", sessionPath, "--out", tmpScript, "--json"], {
      encoding: "utf8",
      timeout: 30000,
      stdio: ["pipe", "pipe", "pipe"],
    });
    const exp = JSON.parse(expOut);
    if (!exp.ok || !exp.campaignPath) {
      return { ok: false, lineCount: 0, error: exp.message || "tales replay export failed" };
    }
    const playArgs = [
      "play",
      "--campaign",
      String(exp.campaignPath),
      "--seed",
      String(exp.seed ?? "1"),
      "--combat-control",
      "manual",
      "--script",
      tmpScript,
      "--fail-on-refusal",
      "--json",
    ];
    if (Array.isArray(exp.partyFiles) && exp.partyFiles.length > 0) {
      playArgs.push("--party", exp.partyFiles.join(","));
    }
    execFileSync(talesBin, playArgs, {
      encoding: "utf8",
      timeout: 60000,
      maxBuffer: 32 * 1024 * 1024,
      stdio: ["pipe", "pipe", "pipe"],
    });
    return { ok: true, lineCount: Number(exp.lineCount || 0) };
  } catch (err: any) {
    const msg =
      (typeof err?.stderr === "string" && err.stderr.trim()) ||
      (typeof err?.stdout === "string" && err.stdout.trim().slice(-400)) ||
      String(err?.message || err);
    return { ok: false, lineCount: 0, error: msg };
  } finally {
    try {
      if (fs.existsSync(tmpScript)) fs.unlinkSync(tmpScript);
    } catch {
      // ignore
    }
  }
}

function printUsage(): void {
  console.error(`Usage:
  node scripts/tales-eval.ts validate <trace.jsonl> [--session <session.jsonl>] [--verify-replay] [--tales <bin>] [--json]
  node scripts/tales-eval.ts summary <file1.jsonl> [file2.jsonl ...] [--format markdown|json] [--extended] [--verify-replay]
  node scripts/tales-eval.ts export-sft <trace.jsonl> --out <sft.jsonl> [--track delegate|surrogate] [--include-refused] [--json]
  node scripts/tales-eval.ts build-dataset <traceOrDir...> --out-dir <dir> [--train-seeds 1,2,3,4,5,6] [--eval-seeds 7,8,9,10] [--track delegate|surrogate] [--low-hp-pct 40] [--max-escalate-ratio 0.18] [--max-recovery-ratio 0.12] [--shuffle-seed 42] [--json]
  node scripts/tales-eval.ts run (--suite <suite.json> | --campaign <id> --seed <n> --model <provider/id>) [options]

Run options:
  --suite <path.json>           JSON file with { "runs": [{ "label", "campaign", "seed", "model", "delegateModel?", "goal?" }] }
  --campaign <id>               Single-run campaign id (e.g. britannia-cover, qfg-cover, sample-crypt)
  --seed <n>                    Single-run deterministic seed (default: 7)
  --model <provider/id>         Strategist / solo Pi model spec
  --thinking <level>            Optional reasoning effort passed to pi (off, minimal, low, medium, high)
  --delegate-model <prov/id>    Optional local tactical delegate model
  --goal <text>                 Optional goal override for single-run mode
  --instance <id>               Reuse an already-running rusty dev instance (otherwise starts & stops a dedicated one)
  --out-dir <dir>               Directory for trace JSONL files (default: .runtime/evals/<timestamp>)
  --verify-replay               Run tales replay export + tales play --fail-on-refusal for each completed run
  --extended                    Include fine-tuning metrics table (legal rate, refusal recovery, escalation P/R, replay)
  --tales <path>                Path to tales CLI binary`);
}

function cmdValidate(argv: string[]): void {
  let tracePath = "";
  let sessionPath = "";
  let verifyReplay = false;
  let talesBin = defaultTalesBin();
  let jsonOut = false;

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--session") sessionPath = argv[++i] || "";
    else if (a === "--verify-replay") verifyReplay = true;
    else if (a === "--tales") talesBin = argv[++i] || talesBin;
    else if (a === "--json") jsonOut = true;
    else if (!a.startsWith("-") && !tracePath) tracePath = a;
    else throw new Error(`Unknown validate argument: ${a}`);
  }
  if (!tracePath) throw new Error("validate requires <trace.jsonl>.");

  const rawRows = readJsonl<TraceRecord>(tracePath);
  const schemaErrors: string[] = [];
  for (const row of rawRows) {
    schemaErrors.push(...validateTraceRecord(row.data, row.line));
  }
  const traceRecords = rawRows.map((r) => r.data);
  const resolvedSession = resolveSessionPath(traceRecords, sessionPath || undefined);
  let alignment = null;
  let replay = null;

  if (resolvedSession) {
    const sessRecords = readJsonl<SessionRecorderEntry>(resolvedSession).map((r) => r.data);
    alignment = verifyTraceSessionAlignment(traceRecords, sessRecords);
    if (verifyReplay) {
      replay = verifyReplayDeterministic(talesBin, resolvedSession);
    }
  }

  const ok =
    schemaErrors.length === 0 &&
    (alignment ? alignment.ok : true) &&
    (replay ? replay.ok : true);

  const report = {
    ok,
    tracePath: path.resolve(tracePath),
    recordCount: traceRecords.length,
    schemaErrors,
    sessionPath: resolvedSession,
    alignment,
    replay,
  };

  if (jsonOut) {
    console.log(JSON.stringify(report, null, 2));
  } else {
    console.log(`Trace validation: ${ok ? "PASS" : "FAIL"} (${traceRecords.length} records)`);
    if (schemaErrors.length > 0) {
      for (const e of schemaErrors.slice(0, 20)) console.log(`  [schema] ${e}`);
    }
    if (alignment) {
      console.log(
        `SessionRecorder 1:1 seq alignment: ${alignment.ok ? "PASS" : "FAIL"} ` +
          `(${alignment.matchedSeqs}/${alignment.sessionSeqCount} seqs matched; ` +
          `missingInTrace=${alignment.missingInTrace.length}, missingInSession=${alignment.missingInSession.length}, ` +
          `mismatches=${alignment.commandMismatches.length})`,
      );
    } else {
      console.log("SessionRecorder 1:1 seq alignment: SKIPPED (no linked session file found)");
    }
    if (replay) {
      console.log(`Deterministic replay: ${replay.ok ? `PASS (${replay.lineCount} lines)` : `FAIL (${replay.error})`}`);
    }
  }

  if (!ok) process.exit(1);
}

function cmdSummary(argv: string[]): void {
  const files: string[] = [];
  let format: "markdown" | "json" = "markdown";
  let extended = false;
  let verifyReplay = false;
  let talesBin = defaultTalesBin();

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--format") format = (argv[++i] || "markdown") as "markdown" | "json";
    else if (a === "--extended") extended = true;
    else if (a === "--verify-replay") verifyReplay = true;
    else if (a === "--tales") talesBin = argv[++i] || talesBin;
    else if (!a.startsWith("-")) files.push(a);
    else throw new Error(`Unknown summary argument: ${a}`);
  }
  if (files.length === 0) throw new Error("summary requires at least one trace or SessionRecorder .jsonl file.");

  const rows: EvalMetricsRow[] = [];
  for (const file of files) {
    const parsed = readJsonl<any>(file).map((r) => r.data);
    const first = parsed[0];
    const isSessionOnly = first?.type === "session" || first?.type === "command";

    let traceRecords: TraceRecord[] = [];
    let sessionRecords: SessionRecorderEntry[] = [];
    let sessionPath: string | null = null;

    if (isSessionOnly) {
      sessionRecords = parsed as SessionRecorderEntry[];
      sessionPath = path.resolve(file);
    } else {
      traceRecords = parsed as TraceRecord[];
      sessionPath = resolveSessionPath(traceRecords);
      if (sessionPath) {
        sessionRecords = readJsonl<SessionRecorderEntry>(sessionPath).map((r) => r.data);
      }
    }

    let replayOk: boolean | null = null;
    if (verifyReplay && sessionPath) {
      replayOk = verifyReplayDeterministic(talesBin, sessionPath).ok;
    }

    rows.push(
      computeEvalMetrics(traceRecords, sessionRecords, {
        label: path.basename(file, ".jsonl"),
        replayOk,
      }),
    );
  }

  if (format === "json") {
    console.log(JSON.stringify(rows, null, 2));
  } else {
    console.log(formatBenchmarkTable(rows, extended));
  }
}

function cmdExportSft(argv: string[]): void {
  let tracePath = "";
  let outPath = "";
  let track: "delegate" | "surrogate" = "delegate";
  let includeRefused = false;
  let jsonOut = false;

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--out") outPath = argv[++i] || "";
    else if (a === "--track") track = (argv[++i] || "delegate") as "delegate" | "surrogate";
    else if (a === "--include-refused") includeRefused = true;
    else if (a === "--json") jsonOut = true;
    else if (!a.startsWith("-") && !tracePath) tracePath = a;
    else throw new Error(`Unknown export-sft argument: ${a}`);
  }
  if (!tracePath) throw new Error("export-sft requires <trace.jsonl>.");
  if (!outPath) throw new Error("export-sft requires --out <sft.jsonl>.");
  if (track !== "delegate" && track !== "surrogate") {
    throw new Error(`--track must be 'delegate' or 'surrogate', got '${track}'.`);
  }

  const rawRows = readJsonl<TraceRecord>(tracePath);
  const schemaErrors = rawRows.flatMap((r) => validateTraceRecord(r.data, r.line));
  if (schemaErrors.length > 0) {
    throw new Error(`Invalid trace file (${schemaErrors.length} schema errors):\n${schemaErrors.slice(0, 5).join("\n")}`);
  }

  const examples = exportTraceToSftExamples(
    rawRows.map((r) => r.data),
    { track, includeRefused },
  );
  fs.mkdirSync(path.dirname(path.resolve(outPath)), { recursive: true });
  fs.writeFileSync(outPath, examples.map((e) => JSON.stringify(e)).join("\n") + (examples.length > 0 ? "\n" : ""), "utf8");

  const summary = {
    ok: true,
    track,
    sourceTrace: path.resolve(tracePath),
    outPath: path.resolve(outPath),
    exportedExamples: examples.length,
    includeRefused,
  };
  if (jsonOut) {
    console.log(JSON.stringify(summary, null, 2));
  } else {
    console.log(`Exported ${examples.length} ${track} SFT examples -> ${path.resolve(outPath)}`);
  }
}

function collectTraceFiles(inputs: string[]): string[] {
  const found: string[] = [];
  const walk = (target: string) => {
    const resolved = path.resolve(target);
    if (!fs.existsSync(resolved)) {
      throw new Error(`Input path does not exist: ${target}`);
    }
    const stat = fs.statSync(resolved);
    if (stat.isFile()) {
      found.push(resolved);
      return;
    }
    if (stat.isDirectory()) {
      const entries = fs.readdirSync(resolved, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name));
      for (const e of entries) {
        const full = path.join(resolved, e.name);
        if (e.isDirectory()) walk(full);
        else if (e.isFile() && e.name.endsWith(".trace.jsonl")) found.push(full);
      }
    }
  };
  for (const inp of inputs) walk(inp);
  return Array.from(new Set(found));
}

function cmdBuildDataset(argv: string[]): void {
  const inputs: string[] = [];
  let outDir = "";
  let trainSeedsRaw = "1,2,3,4,5,6";
  let evalSeedsRaw = "7,8,9,10";
  let track: "delegate" | "surrogate" = "delegate";
  let lowHpPct = 40;
  let maxEscalateRatio = 0.18;
  let maxRecoveryRatio = 0.12;
  let shuffleSeed = 42;
  let historyWindow = 3;
  let lowMaxHpAugmentRate = 0.1;
  let stripSaveLoad = true;
  let stripRedundantLookMap = true;
  let jsonOut = false;

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--out-dir") outDir = argv[++i] || "";
    else if (a === "--train-seeds") trainSeedsRaw = argv[++i] || "";
    else if (a === "--eval-seeds") evalSeedsRaw = argv[++i] || "";
    else if (a === "--track") track = (argv[++i] || "delegate") as "delegate" | "surrogate";
    else if (a === "--low-hp-pct") lowHpPct = Number(argv[++i]);
    else if (a === "--max-escalate-ratio") maxEscalateRatio = Number(argv[++i]);
    else if (a === "--max-recovery-ratio") maxRecoveryRatio = Number(argv[++i]);
    else if (a === "--shuffle-seed") shuffleSeed = Number(argv[++i]);
    else if (a === "--history-window") historyWindow = Number(argv[++i]);
    else if (a === "--low-max-hp-augment-rate") lowMaxHpAugmentRate = Number(argv[++i]);
    else if (a === "--keep-save-load") stripSaveLoad = false;
    else if (a === "--keep-look-map") stripRedundantLookMap = false;
    else if (a === "--json") jsonOut = true;
    else if (!a.startsWith("-")) inputs.push(a);
    else throw new Error(`Unknown build-dataset argument: ${a}`);
  }

  if (inputs.length === 0) throw new Error("build-dataset requires at least one .trace.jsonl file or directory.");
  if (!outDir) throw new Error("build-dataset requires --out-dir <dir>.");
  if (track !== "delegate" && track !== "surrogate") {
    throw new Error(`--track must be 'delegate' or 'surrogate', got '${track}'.`);
  }

  const tracePaths = collectTraceFiles(inputs);
  if (tracePaths.length === 0) {
    throw new Error("No *.trace.jsonl files found under the provided inputs.");
  }

  const traceInputs: TraceDatasetInput[] = [];
  for (const tp of tracePaths) {
    const rawRows = readJsonl<TraceRecord>(tp);
    const schemaErrors = rawRows.flatMap((r) => validateTraceRecord(r.data, r.line));
    if (schemaErrors.length > 0) {
      throw new Error(`Trace '${tp}' failed schema validation (${schemaErrors.length} errors):\n${schemaErrors.slice(0, 5).join("\n")}`);
    }
    traceInputs.push({ source: tp, records: rawRows.map((r) => r.data) });
  }

  const parseSeedList = (raw: string) =>
    raw
      .split(",")
      .map((s) => s.trim())
      .filter(Boolean);

  const built = buildDelegateDataset(traceInputs, {
    track,
    trainSeeds: parseSeedList(trainSeedsRaw),
    evalSeeds: parseSeedList(evalSeedsRaw),
    lowHpPct: Number.isFinite(lowHpPct) ? lowHpPct : 40,
    maxEscalateRatio: Number.isFinite(maxEscalateRatio) ? maxEscalateRatio : 0.18,
    maxRecoveryRatio: Number.isFinite(maxRecoveryRatio) ? maxRecoveryRatio : 0.12,
    shuffleSeed: Number.isFinite(shuffleSeed) ? shuffleSeed : 42,
    historyWindow: Number.isFinite(historyWindow) ? historyWindow : 3,
    lowMaxHpAugmentRate: Number.isFinite(lowMaxHpAugmentRate) ? lowMaxHpAugmentRate : 0.1,
    stripSaveLoad,
    stripRedundantLookMap,
  });

  const resolvedOut = path.resolve(outDir);
  fs.mkdirSync(resolvedOut, { recursive: true });
  const trainPath = path.join(resolvedOut, "train.jsonl");
  const evalPath = path.join(resolvedOut, "eval.jsonl");
  const manifestPath = path.join(resolvedOut, "dataset-manifest.json");

  fs.writeFileSync(
    trainPath,
    built.train.map((e) => JSON.stringify(e)).join("\n") + (built.train.length > 0 ? "\n" : ""),
    "utf8",
  );
  fs.writeFileSync(
    evalPath,
    built.eval.map((e) => JSON.stringify(e)).join("\n") + (built.eval.length > 0 ? "\n" : ""),
    "utf8",
  );
  fs.writeFileSync(manifestPath, JSON.stringify(built.manifest, null, 2) + "\n", "utf8");

  if (jsonOut) {
    console.log(JSON.stringify({ ok: true, trainPath, evalPath, manifestPath, manifest: built.manifest }, null, 2));
  } else {
    const m = built.manifest;
    console.log(`Built ${m.track} SFT dataset in ${resolvedOut}`);
    console.log(`  Train (${m.train.total} examples): steps=${m.train.byKind.step}, escalate=${m.train.byKind.escalate}, done=${m.train.byKind.done}, recovery=${m.train.byKind.recovery}`);
    console.log(`    Campaigns: ${JSON.stringify(m.train.byCampaign)} | Seeds: ${JSON.stringify(m.train.bySeed)}`);
    console.log(`  Eval  (${m.eval.total} examples): steps=${m.eval.byKind.step}, escalate=${m.eval.byKind.escalate}, done=${m.eval.byKind.done}, recovery=${m.eval.byKind.recovery}`);
    console.log(`    Campaigns: ${JSON.stringify(m.eval.byCampaign)} | Seeds: ${JSON.stringify(m.eval.bySeed)}`);
    console.log(`  Traces scanned: ${m.sourceTraces.length} (dedup dropped: ${m.deduplicatedDropped})`);
    const skipped = m.sourceTraces.filter((s) => s.split === "skipped");
    if (skipped.length > 0) {
      console.log(`  Skipped traces (${skipped.length}): ${skipped.map((s) => `${path.basename(s.source)} (${s.reason})`).join(", ")}`);
    }
  }
}

interface EvalSuiteRunSpec {
  label?: string;
  campaign: string;
  seed: string | number;
  model: string;
  thinking?: string;
  delegateModel?: string;
  goal?: string;
  autoParty?: boolean;
}

function cmdRun(argv: string[]): void {
  let suitePath = "";
  let campaign = "";
  let seed = "7";
  let model = "";
  let thinking = "";
  let delegateModel = "";
  let goal = "";
  let instance = "";
  let outDir = path.join(REPO_ROOT, ".runtime", "evals", new Date().toISOString().replace(/[:.]/g, "-"));
  let verifyReplay = false;
  let extended = true;
  let talesBin = defaultTalesBin();

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--suite") suitePath = argv[++i] || "";
    else if (a === "--campaign") campaign = argv[++i] || "";
    else if (a === "--seed") seed = argv[++i] || "7";
    else if (a === "--model") model = argv[++i] || "";
    else if (a === "--thinking") thinking = argv[++i] || "";
    else if (a === "--delegate-model") delegateModel = argv[++i] || "";
    else if (a === "--goal") goal = argv[++i] || "";
    else if (a === "--instance") instance = argv[++i] || "";
    else if (a === "--out-dir") outDir = argv[++i] || outDir;
    else if (a === "--verify-replay") verifyReplay = true;
    else if (a === "--no-extended") extended = false;
    else if (a === "--tales") talesBin = argv[++i] || talesBin;
    else throw new Error(`Unknown run argument: ${a}`);
  }

  let specs: EvalSuiteRunSpec[] = [];
  if (suitePath) {
    const parsed = JSON.parse(fs.readFileSync(suitePath, "utf8"));
    specs = Array.isArray(parsed?.runs) ? parsed.runs : Array.isArray(parsed) ? parsed : [];
  } else {
    if (!campaign || !model) {
      throw new Error("run requires either --suite <suite.json> or --campaign <id> --model <provider/id>.");
    }
    specs = [{ campaign, seed, model, thinking: thinking || undefined, delegateModel: delegateModel || undefined, goal: goal || undefined }];
  }

  if (specs.length === 0) throw new Error("Suite has 0 runs.");
  fs.mkdirSync(outDir, { recursive: true });

  const startedOwnInstance = !instance;
  const targetInstance = instance || `eval-${Date.now().toString(36)}`;

  try {
    if (startedOwnInstance) {
      console.error(`[tales-eval] starting dedicated rusty dev instance '${targetInstance}'...`);
      execFileSync(
        "rusty",
        [
          "dev",
          "start",
          "--project",
          path.join(REPO_ROOT, "src", "RustyTales.Game", "RustyTales.Game.csproj"),
          "--output",
          "stream",
          "--live-debug",
          "--instance",
          targetInstance,
          "--port",
          "0",
        ],
        { cwd: REPO_ROOT, stdio: "inherit", timeout: 180000 },
      );
    }

    const rows: EvalMetricsRow[] = [];
    for (let i = 0; i < specs.length; i++) {
      const spec = specs[i];
      const runLabel =
        spec.label ||
        `${spec.campaign}-s${spec.seed}-${spec.model.replace(/[^a-zA-Z0-9._-]+/g, "_")}`;
      const traceFile = path.join(outDir, `${String(i + 1).padStart(2, "0")}-${runLabel}.trace.jsonl`);

      console.error(
        `[tales-eval] (${i + 1}/${specs.length}) opening ${spec.campaign} seed=${spec.seed} on ${targetInstance}...`,
      );
      if (spec.autoParty) {
        execFileSync(
          talesBin,
          ["live", "cmd", "--instance", targetInstance, "tales.start", spec.campaign, String(spec.seed)],
          { encoding: "utf8", timeout: 30000, stdio: ["pipe", "pipe", "pipe"] },
        );
      } else {
        execFileSync(
          talesBin,
          [
            "live",
            "act",
            JSON.stringify({ action: "open", campaign: spec.campaign, seed: String(spec.seed) }),
            "--instance",
            targetInstance,
            "--json",
          ],
          { encoding: "utf8", timeout: 30000, stdio: ["pipe", "pipe", "pipe"] },
        );
      }

      const agentArgs = [
        AGENT_SCRIPT,
        "--solo",
        "--instance",
        targetInstance,
        "--model",
        spec.model,
        "--tales",
        talesBin,
        "--notes-session",
        `${targetInstance}-${i + 1}`,
        "--trace-out",
        traceFile,
      ];
      if (spec.thinking) {
        agentArgs.push("--thinking", spec.thinking);
      }
      if (spec.delegateModel) {
        agentArgs.push("--delegate-model", spec.delegateModel);
      }
      if (spec.goal) {
        agentArgs.push("--goal", spec.goal);
      }

      console.error(`[tales-eval] running ${runLabel} -> ${traceFile}`);
      execFileSync("node", agentArgs, { cwd: REPO_ROOT, stdio: "inherit" });

      const traceRecords = readJsonl<TraceRecord>(traceFile).map((r) => r.data);
      const sessPath = resolveSessionPath(traceRecords);
      const sessRecords = sessPath ? readJsonl<SessionRecorderEntry>(sessPath).map((r) => r.data) : [];
      const alignment = sessPath ? verifyTraceSessionAlignment(traceRecords, sessRecords) : null;
      if (alignment && !alignment.ok) {
        console.error(
          `[tales-eval] WARNING: trace seq alignment mismatch for ${runLabel}: ` +
            `missingInTrace=${alignment.missingInTrace.length}, missingInSession=${alignment.missingInSession.length}`,
        );
      }

      let replayOk: boolean | null = null;
      if (verifyReplay && sessPath) {
        const rep = verifyReplayDeterministic(talesBin, sessPath);
        replayOk = rep.ok;
        console.error(`[tales-eval] replay for ${runLabel}: ${rep.ok ? `PASS (${rep.lineCount} lines)` : `FAIL (${rep.error})`}`);
      }

      rows.push(
        computeEvalMetrics(traceRecords, sessRecords, {
          label: runLabel,
          replayOk,
        }),
      );
    }

    console.log("");
    console.log(formatBenchmarkTable(rows, extended));
  } finally {
    if (startedOwnInstance) {
      try {
        execFileSync("rusty", ["dev", "stop", "--instance", targetInstance], {
          cwd: REPO_ROOT,
          stdio: "ignore",
          timeout: 15000,
        });
      } catch {
        // ignore
      }
    }
  }
}

function main(): void {
  const argv = process.argv.slice(2);
  if (argv.length === 0 || argv[0] === "-h" || argv[0] === "--help") {
    printUsage();
    return;
  }

  const sub = argv[0];
  const rest = argv.slice(1);
  if (sub === "validate") cmdValidate(rest);
  else if (sub === "summary") cmdSummary(rest);
  else if (sub === "export-sft") cmdExportSft(rest);
  else if (sub === "build-dataset") cmdBuildDataset(rest);
  else if (sub === "run") cmdRun(rest);
  else {
    throw new Error(`Unknown subcommand '${sub}'.`);
  }
}

try {
  main();
} catch (err: any) {
  console.error(`[tales-eval] error: ${err?.message || err}`);
  process.exit(2);
}
