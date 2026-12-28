#!/usr/bin/env node
/**
 * Live 3-Tier Semantic Play Wrapper for Rusty Tales:
 *
 *   Tier 0: Deterministic `tales live play <input>` (0 ms LLM overhead on exact CLI hits)
 *   Tier 1: Model A (`user.tales-parser-v2-1.7b-Q8_0` via Lemonade/OpenAI HTTP) on parser miss
 *           -> `command`: executes translated Tales command(s) live
 *           -> `clarify`: prints concise player-facing clarification
 *           -> `unmapped_intent`: hands off to Tier 2 (Model B)
 *   Tier 2: Model B (`user.tales-model-b-v3-1.7b-Q8_0` via Lemonade/OpenAI HTTP)
 *           -> strictly validated against the active module's [CLOSED VOCABULARY]
 *           -> `matched`: logs proposal (+ blast_radius + crystallized rule) to Coverage DB,
 *                         optionally applies safe local `deliver_stimulus` live via `--apply-safe`
 *           -> `missing_vocabulary`: logs priority-100 gap straight into Coverage DB
 *           -> `invalid`: prints grounded in-world refusal
 *
 * Works interactively (REPL on stdin) OR scripted (`--script <file>` or repeated `--cmd "..."`).
 */

import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import readline from "node:readline";
import { DatabaseSync } from "node:sqlite";
import {
  MODEL_B_SYSTEM_PROMPT,
  type InteractionTuple,
  type ModelBOutput,
  type ModuleVocabulary,
  buildCrystallizedRule,
  computeOsirisStateKey,
  findEntity,
  formatModelBUserPrompt,
  scanModuleVocabulary,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";
import {
  PARSER_SYSTEM_PROMPT,
  type RouterOutput,
  buildParserUserPrompt,
  formatParserRoomContext,
  parseRouterOutput,
} from "./parser-router-core.ts";

const DEFAULT_TALES_BIN =
  process.env.TALES_BIN ||
  "/home/agent/dev/rusty-tales-playtest/src/RustyTales.Cli/bin/Debug/net10.0/tales";
const DEFAULT_BASE_URL = process.env.TALES_ROUTER_URL || process.env.TALES_HELPERS_URL || "http://192.168.1.10:13310/v1";
const DEFAULT_PARSER_MODEL = process.env.TALES_PARSER_MODEL || "sir";
const DEFAULT_MODEL_B = process.env.TALES_MODEL_B || "osiris";
const DEFAULT_DB = ".runtime/interaction-coverage/live-router.sqlite";

const OBSERVE_SECTIONS =
  "screen,status,endedText,position,hud,menu,ask,actors,objects,floorItems,systemic,world_interaction,party,packs,inventory,shop,tavern,temple,vault,training,fight,terrainMap";

type SmartPlayArgs = {
  instance?: string;
  origin?: string;
  spawn: boolean;
  workspace?: string;
  campaign?: string;
  seed: number;
  baseUrl: string;
  parserModel: string;
  modelB: string;
  vocabDirs: string[];
  moduleId: string;
  dbPath: string;
  auditLogPath?: string;
  applySafe: boolean;
  scriptPath?: string;
  cmds: string[];
  talesBin: string;
  jsonOut: boolean;
};

function parseArgs(argv: string[]): SmartPlayArgs {
  const map = new Map<string, string>();
  const cmds: string[] = [];
  let spawn = false;
  let applySafe = false;
  let jsonOut = false;

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--help" || a === "-h") {
      console.log(
        [
          "Usage: node scripts/tales-smart-play.ts [options]",
          "  --instance <id>          Attach to a running playtest instance (or name for --spawn)",
          "  --origin <url>           Attach to a running live-debug URL",
          "  --spawn                  Spawn & auto-stop a playtest host (--workspace + --campaign required)",
          "  --workspace <dir>        Campaign workspace path (with --spawn)",
          "  --campaign <id>          Campaign module ID (with --spawn)",
          "  --seed <n>               Campaign seed (default: 1)",
          "  --base-url <url>         OpenAI/Helper router base URL (default: http://192.168.1.10:13310/v1)",
          "  --parser-model <id>      Sir / Model A ID (default: sir)",
          "  --model-b <id>           Osiris / Model B ID (default: osiris)",
          "  --vocab-dirs <d1,d2>     Module JSON dirs for Model B closed vocabulary",
          "  --module-id <id>         Module ID tag for Coverage DB logging (default: campaign)",
          "  --db <path>              SQLite Coverage DB path (default: .runtime/interaction-coverage/live-router.sqlite)",
          "  --apply-safe             Apply safe local Model B deliver_stimulus ops live via tales.deliver",
          "  --cmd <text>             Execute one input line (repeatable; runs non-interactively)",
          "  --script <file>          Execute newline-delimited inputs from file non-interactively",
          "  --json                   Emit structured JSON trace summary per input",
        ].join("\n"),
      );
      process.exit(0);
    }
    if (a === "--spawn") {
      spawn = true;
      continue;
    }
    if (a === "--apply-safe") {
      applySafe = true;
      continue;
    }
    if (a === "--json") {
      jsonOut = true;
      continue;
    }
    if (a === "--cmd" && i + 1 < argv.length) {
      cmds.push(argv[++i]);
      continue;
    }
    if (a.startsWith("--") && i + 1 < argv.length) {
      map.set(a.slice(2), argv[++i]);
    }
  }

  const campaign = map.get("campaign");
  const workspace = map.get("workspace");
  const vocabRaw = map.get("vocab-dirs") || "";
  let vocabDirs = vocabRaw
    .split(",")
    .map((s) => s.trim())
    .filter(Boolean);

  // Auto-discover `<campaign>-rules` + `<campaign>` dirs when --workspace + --campaign are provided
  if (vocabDirs.length === 0 && workspace && campaign) {
    const mods = path.join(path.resolve(workspace), "modules");
    const cand = [path.join(mods, `${campaign}-rules`), path.join(mods, campaign)].filter((d) => fs.existsSync(d));
    vocabDirs = cand;
  }

  return {
    instance: map.get("instance") || (spawn && campaign ? `smart-${campaign.slice(0, 10)}-${process.pid}` : undefined),
    origin: map.get("origin"),
    spawn,
    workspace,
    campaign,
    seed: Number(map.get("seed") || "1"),
    baseUrl: map.get("base-url") || DEFAULT_BASE_URL,
    parserModel: map.get("parser-model") || DEFAULT_PARSER_MODEL,
    modelB: map.get("model-b") || DEFAULT_MODEL_B,
    vocabDirs,
    moduleId: map.get("module-id") || campaign || "live-session",
    dbPath: map.get("db") || DEFAULT_DB,
    auditLogPath: map.get("audit-log") || process.env.TALES_OSIRIS_AUDIT_LOG || undefined,
    applySafe,
    scriptPath: map.get("script"),
    cmds,
    talesBin: map.get("tales-bin") || DEFAULT_TALES_BIN,
    jsonOut,
  };
}

async function callLocalModel(
  baseUrl: string,
  model: string,
  systemPrompt: string,
  userPrompt: string,
  maxTokens = 160,
): Promise<{ text: string; latencyMs: number }> {
  const url = `${baseUrl.replace(/\/+$/, "")}/chat/completions`;
  const t0 = performance.now();
  const res = await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json", Authorization: "Bearer lemonade" },
    body: JSON.stringify({
      model,
      messages: [
        { role: "system", content: systemPrompt },
        { role: "user", content: userPrompt },
      ],
      temperature: 0,
      max_tokens: maxTokens,
      chat_template_kwargs: { enable_thinking: false },
    }),
  });
  const body = await res.text();
  const latencyMs = Number((performance.now() - t0).toFixed(1));
  if (!res.ok) {
    throw new Error(`Model ${model} HTTP ${res.status}: ${body.slice(0, 240)}`);
  }
  const j = JSON.parse(body);
  const text = String(j?.choices?.[0]?.message?.content || "").trim();
  return { text, latencyMs };
}

class LiveHost {
  private bin: string;
  private targetArgs: string[];
  private instance?: string;

  constructor(bin: string, instance?: string, origin?: string) {
    this.bin = bin;
    this.instance = instance;
    if (origin) this.targetArgs = ["--origin", origin];
    else if (instance) this.targetArgs = ["--instance", instance];
    else this.targetArgs = [];
  }

  private execJson(args: string[]): any {
    const out = execFileSync(this.bin, args, {
      encoding: "utf8",
      timeout: 30_000,
      maxBuffer: 8 * 1024 * 1024,
    });
    return JSON.parse(out);
  }

  spawn(workspace: string, campaign: string, seed: number): any {
    if (!this.instance) throw new Error("--spawn requires --instance");
    return this.execJson([
      "playtest",
      "spawn",
      "--instance",
      this.instance,
      "--workspace",
      workspace,
      "--campaign",
      campaign,
      "--seed",
      String(seed),
      "--json",
    ]);
  }

  stop(): void {
    if (!this.instance) return;
    try {
      spawnSync(this.bin, ["playtest", "stop", this.instance], { encoding: "utf8", timeout: 15_000 });
    } catch {
      // ignore
    }
  }

  observe(): any {
    const res = this.execJson(["live", "observe", "--section", OBSERVE_SECTIONS, ...this.targetArgs, "--json"]);
    if (!res.ok) throw new Error(`observe failed: ${JSON.stringify(res)}`);
    return res.observation;
  }

  historyLast(): { seq: number; accepted: boolean; refusal?: string | null } | null {
    const res = this.execJson(["live", "history", "--tail", "1", ...this.targetArgs, "--json"]);
    const entries = res?.history?.entries;
    if (!Array.isArray(entries) || entries.length === 0) return null;
    const e = entries[entries.length - 1];
    return { seq: Number(e.seq || 0), accepted: Boolean(e.accepted), refusal: e.refusal ?? null };
  }

  play(cmd: string): { accepted: boolean; refusal?: string | null; output: string } {
    const before = this.historyLast()?.seq ?? 0;
    const res = this.execJson(["live", "play", cmd, ...this.targetArgs, "--json"]);
    const output = String(res.output || "");
    if (!res.ok) return { accepted: false, refusal: output, output };
    const after = this.historyLast();
    if (after && after.seq > before) {
      return { accepted: after.accepted, refusal: after.refusal, output };
    }
    const cant = output
      .split("\n")
      .map((l) => l.trim())
      .find((l) => /^Can't:/i.test(l) || /^Unknown command/i.test(l));
    return { accepted: !cant, refusal: cant || null, output };
  }

  debugCmd(cmd: string): { ok: boolean; output: string } {
    const res = this.execJson(["live", "cmd", cmd, ...this.targetArgs, "--json"]);
    return { ok: Boolean(res.ok), output: String(res.output || res.result || "") };
  }
}

function logToCoverageDb(
  dbPath: string,
  vocab: ModuleVocabulary,
  tuple: InteractionTuple,
  out: ModelBOutput,
  modelId: string,
): number | null {
  try {
    fs.mkdirSync(path.dirname(path.resolve(dbPath)), { recursive: true });
    const db = new DatabaseSync(dbPath);
    try {
      db.exec(`
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS modules (
          module_id TEXT PRIMARY KEY, dirs_json TEXT NOT NULL, vocab_json TEXT NOT NULL, updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS tuples (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          tuple_key TEXT NOT NULL UNIQUE,
          module_id TEXT NOT NULL, verb TEXT NOT NULL,
          subject_id TEXT, subject_cond TEXT, target_id TEXT NOT NULL, target_kind TEXT NOT NULL, target_cond TEXT,
          source TEXT NOT NULL, priority INTEGER NOT NULL DEFAULT 100,
          status TEXT NOT NULL DEFAULT 'pending', authored_rule_id TEXT,
          verdict TEXT, blast_radius TEXT DEFAULT 'none',
          label_json TEXT, proposed_rule_json TEXT, provider TEXT,
          audit_status TEXT NOT NULL DEFAULT 'pending', audit_note TEXT, updated_at TEXT NOT NULL
        );
      `);
      const now = new Date().toISOString();
      db.prepare(
        `INSERT INTO modules(module_id, dirs_json, vocab_json, updated_at) VALUES (?, ?, ?, ?)
         ON CONFLICT(module_id) DO UPDATE SET vocab_json=excluded.vocab_json, updated_at=excluded.updated_at`,
      ).run(vocab.moduleId, JSON.stringify(vocab.dirs), JSON.stringify(vocab), now);

      const key = [
        tuple.moduleId,
        tuple.verb.toLowerCase(),
        tuple.subjectId || "-",
        tuple.subjectCond || "-",
        tuple.targetKind,
        tuple.targetId,
        tuple.targetCond || "-",
      ].join("|");
      const blast = out.verdict === "matched" ? out.blast_radius : "none";
      const ruleJson = out.verdict === "matched" ? JSON.stringify(buildCrystallizedRule(tuple, out, vocab)) : null;
      const auditStatus = out.verdict === "invalid" ? "auto" : "pending";

      db.prepare(
        `INSERT INTO tuples (
           tuple_key, module_id, verb, subject_id, subject_cond, target_id, target_kind, target_cond,
           source, priority, status, verdict, blast_radius, label_json, proposed_rule_json, provider, audit_status, updated_at
         ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'live_runtime', 100, ?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(tuple_key) DO UPDATE SET
           status=excluded.status, verdict=excluded.verdict, blast_radius=excluded.blast_radius,
           label_json=excluded.label_json, proposed_rule_json=excluded.proposed_rule_json,
           provider=excluded.provider, updated_at=excluded.updated_at`,
      ).run(
        key,
        tuple.moduleId,
        tuple.verb,
        tuple.subjectId,
        tuple.subjectCond,
        tuple.targetId,
        tuple.targetKind,
        tuple.targetCond,
        out.verdict,
        out.verdict,
        blast,
        JSON.stringify(out),
        ruleJson,
        modelId,
        auditStatus,
        now,
      );
      const row = db.prepare("SELECT id FROM tuples WHERE tuple_key = ?").get(key) as { id: number } | undefined;
      return row?.id ?? null;
    } finally {
      db.close();
    }
  } catch {
    return null;
  }
}

export type SmartTurnReceipt = {
  input: string;
  tier: "deterministic" | "model_a_command" | "model_a_clarify" | "model_b" | "model_b_cache" | "error";
  modelALatencyMs?: number;
  modelBLatencyMs?: number;
  modelAOutput?: RouterOutput;
  modelBOutput?: ModelBOutput;
  stateKey?: string;
  executedCmds?: string[];
  accepted?: boolean;
  appliedLiveOps?: string[];
  coverageRowId?: number | null;
  display: string;
};

const runtimeOsirisCache = new Map<string, ModelBOutput>();

function appendOsirisAudit(
  auditLogPath: string | undefined,
  record: Record<string, unknown>,
): void {
  if (!auditLogPath) return;
  try {
    fs.mkdirSync(path.dirname(path.resolve(auditLogPath)), { recursive: true });
    fs.appendFileSync(auditLogPath, `${JSON.stringify({ ts: new Date().toISOString(), ...record })}\n`, "utf8");
  } catch {
    // ignore audit I/O failures
  }
}

async function handleTurn(
  input: string,
  host: LiveHost,
  args: SmartPlayArgs,
  vocab: ModuleVocabulary | null,
): Promise<SmartTurnReceipt> {
  const trimmed = input.trim();

  // Tier 0: Deterministic Tales CLI pass-through first (0 ms LLM overhead!)
  const t0 = performance.now();
  const direct = host.play(trimmed);
  if (direct.accepted) {
    appendOsirisAudit(args.auditLogPath, {
      module_id: args.moduleId,
      verb: trimmed.split(/\s+/)[0]?.toLowerCase() || "",
      raw_input: trimmed,
      path: "fast_rule",
      verdict: "matched",
      state_key: `fast:${trimmed.toLowerCase()}`,
      latency_ms: Number((performance.now() - t0).toFixed(2)),
    });
    return {
      input: trimmed,
      tier: "deterministic",
      executedCmds: [trimmed],
      accepted: true,
      display: direct.output.trim(),
    };
  }

  // Tier 1: Model A Semantic Input Router (runs ONLY on deterministic miss!)
  const obs = host.observe();
  const roomContext = formatParserRoomContext(obs);
  const userPrompt = buildParserUserPrompt(roomContext, trimmed);
  const resA = await callLocalModel(args.baseUrl, args.parserModel, PARSER_SYSTEM_PROMPT, userPrompt, 128);
  const parsedA = parseRouterOutput(resA.text);

  if (!parsedA.ok) {
    return {
      input: trimmed,
      tier: "error",
      modelALatencyMs: resA.latencyMs,
      display: `[router error (${resA.latencyMs}ms): ${parsedA.error}] Engine said: ${direct.refusal || direct.output}`,
    };
  }

  const outA = parsedA.value;
  if (outA.kind === "command") {
    const outputs: string[] = [];
    let allOk = true;
    for (const cmd of outA.cmds) {
      const r = host.play(cmd);
      outputs.push(`> ${cmd}\n${r.output.trim()}`);
      if (!r.accepted) {
        allOk = false;
        break;
      }
    }
    return {
      input: trimmed,
      tier: "model_a_command",
      modelALatencyMs: resA.latencyMs,
      modelAOutput: outA,
      executedCmds: outA.cmds,
      accepted: allOk,
      display: `[Model A -> ${JSON.stringify(outA.cmds)} (${resA.latencyMs}ms)]\n${outputs.join("\n")}`,
    };
  }

  if (outA.kind === "clarify") {
    return {
      input: trimmed,
      tier: "model_a_clarify",
      modelALatencyMs: resA.latencyMs,
      modelAOutput: outA,
      display: `[Model A clarify (${resA.latencyMs}ms)] ${outA.msg}`,
    };
  }

  // Tier 2: Model A emitted `unmapped_intent` -> hand off to Model B!
  if (!vocab) {
    return {
      input: trimmed,
      tier: "model_b",
      modelALatencyMs: resA.latencyMs,
      modelAOutput: outA,
      display: `[Model A unmapped (${resA.latencyMs}ms)] verb=${outA.verb} item=${outA.item} target=${outA.target} (no --vocab-dirs loaded for Model B)`,
    };
  }

  const subj = findEntity(vocab, outA.item, "item");
  const targ = findEntity(vocab, outA.target);
  if (!targ) {
    return {
      input: trimmed,
      tier: "model_a_clarify",
      modelALatencyMs: resA.latencyMs,
      modelAOutput: outA,
      display: `[Model A unmapped (${resA.latencyMs}ms)] Target '${outA.target}' not found in module vocabulary (${outA.reason}).`,
    };
  }

  // Pick up live conditions, state, sealed, material, and 3D flows context from observe()
  const liveConditions: string[] = [];
  let liveState: Record<string, string> | null = null;
  let liveSealed: boolean | null = targ.sealed ?? null;
  let liveMaterial: string | null = targ.material ?? null;

  const liveObj = (obs.objects || []).find((o: any) => o && o.id === targ.id);
  if (liveObj && Array.isArray(liveObj.conditions)) {
    for (const c of liveObj.conditions) {
      const rawC = String(c?.id || c?.name || c || "");
      if (rawC) liveConditions.push(rawC.includes(":") ? rawC.split(":")[1] : rawC);
    }
  }

  const wiCandidates: any[] = Array.isArray(obs.slices?.world_interaction?.candidates)
    ? obs.slices.world_interaction.candidates
    : [];
  const liveWi = wiCandidates.find((c: any) => c && c.id === targ.id);
  if (liveWi) {
    if (Array.isArray(liveWi.conditions)) {
      for (const c of liveWi.conditions) {
        const rawC = String(c || "");
        if (rawC) liveConditions.push(rawC.includes(":") ? rawC.split(":")[1] : rawC);
      }
    }
    if (liveWi.state && typeof liveWi.state === "object") {
      liveState = {};
      for (const [k, v] of Object.entries(liveWi.state)) {
        liveState[k] = String(v);
      }
    }
    if (typeof liveWi.sealed === "boolean") liveSealed = liveWi.sealed;
    if (typeof liveWi.material === "string" && liveWi.material.trim()) liveMaterial = liveWi.material.trim();
  }

  const dedupConds = [...new Set(liveConditions)];
  const worldExceptions = targ.tags.filter((t) => t === "volatile_spirit" || t.startsWith("world_exception:"));
  const flowsSummary =
    obs.slices?.world_interaction?.flows_summary && typeof obs.slices.world_interaction.flows_summary === "object"
      ? obs.slices.world_interaction.flows_summary
      : null;

  const tuple: InteractionTuple = {
    moduleId: vocab.moduleId,
    verb: outA.verb,
    subjectId: subj ? subj.id : null,
    subjectCond: null,
    targetId: targ.id,
    targetKind: targ.kind,
    targetCond: dedupConds[0] ?? null,
    targetConditions: dedupConds,
    targetMaterial: liveMaterial,
    targetState: liveState,
    targetSealed: liveSealed,
    targetContents: liveSealed === true ? null : (targ.contents ?? null),
    worldExceptions: worldExceptions.length > 0 ? worldExceptions : null,
    flowsSummary,
  };

  const stateKey = computeOsirisStateKey(vocab, tuple);
  const cachedB = runtimeOsirisCache.get(stateKey);
  let outB: ModelBOutput;
  let modelBLatencyMs = 0;
  let fromCache = false;

  if (cachedB) {
    outB = cachedB;
    fromCache = true;
  } else {
    const promptB = formatModelBUserPrompt(vocab, tuple);
    const resB = await callLocalModel(args.baseUrl, args.modelB, MODEL_B_SYSTEM_PROMPT, promptB, 200);
    modelBLatencyMs = resB.latencyMs;
    const validatedB = validateModelBOutput(resB.text, vocab);

    if (!validatedB.ok) {
      appendOsirisAudit(args.auditLogPath, {
        module_id: vocab.moduleId,
        verb: tuple.verb,
        raw_input: trimmed,
        path: "osiris",
        verdict: "none",
        state_key: stateKey,
        latency_ms: modelBLatencyMs,
        error: validatedB.error,
      });
      return {
        input: trimmed,
        tier: "error",
        modelALatencyMs: resA.latencyMs,
        modelBLatencyMs,
        modelAOutput: outA,
        stateKey,
        display: `[Model B vocab reject (${modelBLatencyMs}ms): ${validatedB.error}] raw=${resB.text.slice(0, 160)}`,
      };
    }

    outB = validatedB.value;
    runtimeOsirisCache.set(stateKey, outB);
  }

  appendOsirisAudit(args.auditLogPath, {
    module_id: vocab.moduleId,
    verb: tuple.verb,
    raw_input: trimmed,
    path: fromCache ? "cache" : "osiris",
    verdict: outB.verdict,
    state_key: stateKey,
    latency_ms: modelBLatencyMs,
    blast_radius: outB.verdict === "matched" ? outB.blast_radius : "none",
    ops_count: outB.verdict === "matched" ? outB.operations.length : 0,
    missing_concepts: outB.verdict === "missing_vocabulary" ? outB.missing_concepts : undefined,
    reason: outB.verdict === "invalid" ? outB.reason : outB.verdict === "matched" ? outB.text : outB.suggested_effect,
  });

  const rowId = logToCoverageDb(args.dbPath, vocab, tuple, outB, args.modelB);
  const appliedLiveOps: string[] = [];
  const tierTag = fromCache ? "model_b_cache" : "model_b";
  const pathNote = fromCache ? "cache 0ms" : `${modelBLatencyMs}ms`;

  if (outB.verdict === "matched") {
    if (args.applySafe && (outB.blast_radius === "local" || outB.blast_radius === "adjacent_spread")) {
      const payload = JSON.stringify({
        verb: tuple.verb,
        subject: tuple.subjectId,
        target: targ.id,
        consume_subject: Boolean(outB.consume_subject),
        text: outB.text,
        operations: outB.operations,
      });
      const escaped = payload.replace(/\\/g, "\\\\").replace(/"/g, '\\"');
      const dbg = host.debugCmd(`tales.apply_ops "${escaped}"`);
      if (dbg.ok) {
        appliedLiveOps.push(`tales.apply_ops -> ${dbg.output.trim()}`);
      } else {
        for (const op of outB.operations) {
          if (op.op === "deliver_stimulus" && op.to === "target" && op.stimulus) {
            const cmd = `tales.deliver ${op.stimulus} ${op.amount ?? 1} ${targ.id}`;
            const d2 = host.debugCmd(cmd);
            if (d2.ok) appliedLiveOps.push(`${cmd} -> ${d2.output.trim()}`);
          }
        }
      }
    }
    const opsSummary = outB.operations
      .map((o) => `${o.op}(${o.stimulus || o.condition || o.item || o.key || ""}${o.amount ? `:${o.amount}` : ""} -> ${o.to})`)
      .join(", ");
    const liveNote = appliedLiveOps.length > 0 ? `\n  [applied live] ${appliedLiveOps.join(" ; ")}` : "";
    return {
      input: trimmed,
      tier: tierTag,
      modelALatencyMs: resA.latencyMs,
      modelBLatencyMs,
      modelAOutput: outA,
      modelBOutput: outB,
      stateKey,
      appliedLiveOps,
      coverageRowId: rowId,
      display: `[Model A (${resA.latencyMs}ms) -> Model B matched/${outB.blast_radius} (${pathNote}), logged #${rowId}]\n  ops: ${opsSummary}\n  "${outB.text}"${liveNote}`,
    };
  }

  if (outB.verdict === "missing_vocabulary") {
    return {
      input: trimmed,
      tier: tierTag,
      modelALatencyMs: resA.latencyMs,
      modelBLatencyMs,
      modelAOutput: outA,
      modelBOutput: outB,
      stateKey,
      coverageRowId: rowId,
      display: `[Model A (${resA.latencyMs}ms) -> Model B missing_vocabulary (${pathNote}), logged #${rowId}]\n  needs: [${outB.missing_concepts.join(", ")}] — ${outB.suggested_effect}`,
    };
  }

  return {
    input: trimmed,
    tier: tierTag,
    modelALatencyMs: resA.latencyMs,
    modelBLatencyMs,
    modelAOutput: outA,
    modelBOutput: outB,
    stateKey,
    coverageRowId: rowId,
    display: `[Model A (${resA.latencyMs}ms) -> Model B invalid (${pathNote})] ${outB.reason}`,
  };
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const host = new LiveHost(args.talesBin, args.instance, args.origin);

  const vocab = args.vocabDirs.length > 0 ? scanModuleVocabulary(args.moduleId, args.vocabDirs) : null;
  if (args.spawn) {
    if (!args.workspace || !args.campaign) {
      throw new Error("--spawn requires --workspace <dir> and --campaign <id>");
    }
    const sp = host.spawn(args.workspace, args.campaign, args.seed);
    if (!sp.ok) throw new Error(`spawn failed: ${JSON.stringify(sp)}`);
    if (!args.jsonOut) {
      console.log(`[smart-play] Spawned ${args.campaign} (seed ${args.seed}) on ${sp.url}`);
      if (vocab) {
        console.log(
          `[smart-play] Loaded Model B closed vocab for ${vocab.moduleId}: stimuli=[${vocab.stimuli.map((s) => s.id).join(",")}] conditions=[${vocab.conditions.map((c) => c.id).join(",")}]`,
        );
      }
      console.log(`[smart-play] Model A=${args.parserModel} | Model B=${args.modelB}`);
    }
  }

  try {
    const scriptedInputs: string[] = [...args.cmds];
    if (args.scriptPath) {
      for (const line of fs.readFileSync(args.scriptPath, "utf8").split("\n")) {
        const t = line.trim();
        if (t && !t.startsWith("#")) scriptedInputs.push(t);
      }
    }

    if (scriptedInputs.length > 0) {
      const receipts: SmartTurnReceipt[] = [];
      for (const line of scriptedInputs) {
        const receipt = await handleTurn(line, host, args, vocab);
        receipts.push(receipt);
        if (!args.jsonOut) {
          console.log(`\n=== INPUT: ${JSON.stringify(line)} ===\n${receipt.display}`);
        }
      }
      if (args.jsonOut) {
        console.log(JSON.stringify(receipts, null, 2));
      }
      return;
    }

    // Interactive REPL mode
    const rl = readline.createInterface({ input: process.stdin, output: process.stdout, prompt: "tales> " });
    console.log("Interactive 3-tier Rusty Tales smart console (type 'quit' or Ctrl-D to exit).");
    rl.prompt();
    for await (const line of rl) {
      const t = line.trim();
      if (!t) {
        rl.prompt();
        continue;
      }
      if (t === "quit" || t === "exit") break;
      try {
        const receipt = await handleTurn(t, host, args, vocab);
        console.log(receipt.display);
      } catch (err: any) {
        console.error(`[smart-play error] ${err?.message || err}`);
      }
      rl.prompt();
    }
    rl.close();
  } finally {
    if (args.spawn) host.stop();
  }
}

main().catch((err) => {
  console.error("[smart-play] FATAL:", err);
  process.exit(1);
});
