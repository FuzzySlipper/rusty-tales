/**
 * Embedded Pi agent harness extension for Rusty Tales (Slice 1 — #11619).
 *
 * Keeps the `tales` CLI (`tales live`, `tales notes`) as the canonical semantic
 * surface while exposing typed, shell-free Pi tools with automatic post-action
 * deltas and stop-on-interrupt multi-step movement:
 *
 *   - `tales_play(command)`         Run any exploration/shop/inventory/combat command + auto-delta
 *   - `tales_move_steps(directions)` Execute 1-20 movement steps, stopping immediately on
 *                                   refusal, area transition, combat, modal prompt, or ending
 *   - `tales_observe(sections?)`    Read SessionProjection JSON (default `summary`)
 *   - `tales_journal(category?)`    Compact campaign/party/HUD/quest/clue anchor (works in any screen)
 *   - `tales_act(payload)`          Dispatch a structured `tales.command.v1` JSON payload
 *   - `tales_notes(op, ...)`        Per-session Markdown mini-wiki (`list|get|set|tag|search|delete`)
 *   - `playtest_compact(...)`       Instant 0ms zero-LLM handoff compaction + length-recovery
 *
 * Every command flows directly through `tales live` / `tales notes` (zero shell
 * quoting, zero dev/cheat commands) and produces identical `SessionRecorder`
 * replays via `tales replay export`.
 *
 * Usage (no `bash` tool required!):
 *   TALES_NOTES_DIR=/home/agent/dev/rusty-tales/.runtime/notebooks \
 *   TALES_PLAYTEST_NOTES_SESSION=qwen-qfg \
 *   TALES_PLAYTEST_INSTANCE=qwen-qfg \
 *   TALES_PLAYTEST_TALES_BIN=/home/agent/dev/rusty-tales/src/RustyTales.Cli/bin/Debug/net10.0/tales \
 *   pi -p --no-session --no-mcp \
 *     -e /home/agent/dev/rusty-tales/scripts/pi-tales-harness.ts \
 *     --tools tales_play,tales_move_steps,tales_observe,tales_journal,tales_act,tales_notes,playtest_compact,write \
 *     --model lemonade-24/Qwen4-35B-A3B-GGUF-UD-Q8_K_XL \
 *     "$(cat prompt.txt)"
 */

import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";
import { fileURLToPath } from "node:url";
import { type ExtensionAPI } from "@earendil-works/pi-coding-agent";
import { Type } from "typebox";
import {
  PARSER_SYSTEM_PROMPT,
  buildParserUserPrompt,
  formatParserRoomContext,
  parseRouterOutput,
} from "./parser-router-core.ts";
import { registerPlaytestCompact } from "./pi-playtest-compact.ts";
import {
  DEFAULT_DELEGATE_STOP_ON,
  MAX_MOVE_STEPS,
  PORTER_MODE_INSTRUCTIONS,
  TRACE_SCHEMA_VERSION,
  type DelegateResult,
  type ParsedPlayOutput,
  type PlanState,
  type PorterCandidate,
  type SemanticBoundary,
  type StateFingerprint,
  type TraceStepRecord,
  applyPlanAction,
  buildDelegateTaskPrompt,
  buildPorterCombatCandidates,
  buildPorterModeCriteria,
  buildPorterOpenAiMessages,
  buildPorterPlayCandidates,
  buildPorterStateText,
  buildStateFingerprint,
  compactFightObservation,
  compactPacksObservation,
  compactShopSlice,
  detectSemanticBoundary,
  evaluateDelegateGuard,
  extractLowestPartyHpPct,
  extractTalesExecError,
  formatAreaTransitionContext,
  formatDelegateReport,
  formatExecCatchStderr,
  formatInReachSummary,
  formatJournalSummary,
  formatPinnedLiveState,
  formatPlanInline,
  formatPlanSummary,
  formatPorterCombatHandoff,
  getCombatActRedirectHint,
  injectPinnedStateIntoMessages,
  isDisallowedCheatCommand,
  isMovementOnlyCommand,
  isWallBumpText,
  normalizeMoveDirection,
  parsePlayOutput,
  parsePorterOpenAiResponse,
  planFogSafePath,
  planStaleObservePrunes,
  resolvePinMode,
  runMoveStepLoop,
  shouldTriggerSirFallback,
  validateSirRewrite,
} from "./pi-tales-core.ts";

const THIS_HARNESS_PATH = fileURLToPath(import.meta.url);

export interface TalesExecResult {
  ok: boolean;
  exitCode: number;
  stdout: string;
  stderr: string;
  json?: any;
}

function createTalesBridge() {
  const talesBin = (process.env.TALES_PLAYTEST_TALES_BIN || "tales").trim();
  const instance = (process.env.TALES_PLAYTEST_INSTANCE || "").trim();
  const origin = (process.env.TALES_PLAYTEST_ORIGIN || "").trim();
  const seat = (process.env.TALES_PLAYTEST_SEAT || "").trim();
  const notesDir = (process.env.TALES_NOTES_DIR || "").trim();
  const notesSession = (process.env.TALES_PLAYTEST_NOTES_SESSION || process.env.TALES_NOTES_SESSION || "").trim();

  function targetFlags(): string[] {
    if (origin) return ["--origin", origin];
    if (instance) return ["--instance", instance];
    return [];
  }

  const rawCliTimeoutMs = Number(process.env.TALES_CLI_TIMEOUT_MS || "45000");
  const cliTimeoutMs = Number.isFinite(rawCliTimeoutMs) && rawCliTimeoutMs >= 1000 ? rawCliTimeoutMs : 45000;

  function execTales(args: string[], stdin?: string): TalesExecResult {
    try {
      const stdout = execFileSync(talesBin, args, {
        encoding: "utf8",
        input: stdin,
        timeout: cliTimeoutMs,
        maxBuffer: 8 * 1024 * 1024,
        stdio: ["pipe", "pipe", "pipe"],
      });
      let json: any;
      if (args.includes("--json")) {
        try {
          json = JSON.parse(stdout);
        } catch {
          // Leave json undefined if non-JSON stdout.
        }
      }
      return { ok: true, exitCode: 0, stdout, stderr: "", json };
    } catch (err: any) {
      const stdout = typeof err?.stdout === "string" ? err.stdout : "";
      const stderr = formatExecCatchStderr(err, cliTimeoutMs);
      const exitCode = typeof err?.status === "number" ? err.status : 1;
      let json: any;
      if (args.includes("--json") && stdout.trim()) {
        try {
          json = JSON.parse(stdout);
        } catch {
          // ignore
        }
      }
      return { ok: false, exitCode, stdout, stderr, json };
    }
  }

  function play(command: string): { ok: boolean; output: string; error?: string } {
    const args = seat
      ? ["live", "seat", "play", seat, command, ...targetFlags(), "--json"]
      : ["live", "play", command, ...targetFlags(), "--json"];
    const res = execTales(args);
    if (!res.ok) {
      const errText = extractTalesExecError(res, "tales live play");
      return { ok: false, output: errText, error: errText };
    }
    const output = typeof res.json?.output === "string" ? res.json.output : res.stdout.trim();
    return { ok: true, output };
  }

  function observe(sections?: string): { ok: boolean; observation?: any; error?: string } {
    const sectionArgs = sections && sections.trim() ? ["--section", sections.trim()] : [];
    const args = seat
      ? ["live", "seat", "observe", seat, ...sectionArgs, ...targetFlags(), "--json"]
      : ["live", "observe", ...sectionArgs, ...targetFlags(), "--json"];
    const res = execTales(args);
    if (!res.ok) {
      const errText = extractTalesExecError(res, "tales live observe");
      return { ok: false, error: errText };
    }
    const obs = res.json?.observation ?? res.json;
    return { ok: true, observation: obs };
  }

  function act(payload: Record<string, unknown>): { ok: boolean; result?: any; error?: string } {
    const jsonStr = JSON.stringify(payload);
    const args = seat
      ? ["live", "seat", "act", seat, "--stdin", ...targetFlags(), "--json"]
      : ["live", "act", "--stdin", ...targetFlags(), "--json"];
    const res = execTales(args, jsonStr);
    if (!res.ok) {
      const errText = extractTalesExecError(res, "tales live act");
      return { ok: false, error: errText };
    }
    const result = res.json?.result ?? res.json;
    return { ok: true, result };
  }

  function notes(args: string[], stdin?: string): TalesExecResult {
    const full = ["notes", ...args];
    if (notesSession) full.push("--session", notesSession);
    if (notesDir) full.push("--dir", notesDir);
    full.push("--json");
    return execTales(full, stdin);
  }

  function say(message: string): { ok: boolean; output: string; error?: string } {
    const args = seat
      ? ["live", "seat", "say", seat, message, ...targetFlags(), "--json"]
      : ["live", "play", `say ${message}`, ...targetFlags(), "--json"];
    const res = execTales(args);
    if (!res.ok) {
      const errText = extractTalesExecError(res, "tales say");
      return { ok: false, output: errText, error: errText };
    }
    const output = typeof res.json?.output === "string"
      ? res.json.output
      : res.json
        ? JSON.stringify(res.json)
        : res.stdout.trim();
    return { ok: true, output };
  }

  function history(tail = 1): {
    ok: boolean;
    sessionId: string | null;
    logPath: string | null;
    branch: number | null;
    total: number;
    lastSeq: number;
  } {
    const res = execTales(["live", "history", "--tail", String(tail), ...targetFlags(), "--json"]);
    if (!res.ok || !res.json) {
      return { ok: false, sessionId: null, logPath: null, branch: null, total: 0, lastSeq: 0 };
    }
    const hist = res.json.history ?? res.json;
    const entries = Array.isArray(hist.entries) ? hist.entries : [];
    const lastEntry = entries[entries.length - 1];
    const total = typeof hist.total === "number" ? hist.total : 0;
    const lastSeq = typeof lastEntry?.seq === "number" ? lastEntry.seq : total;
    return {
      ok: true,
      sessionId: typeof hist.sessionId === "string" ? hist.sessionId : null,
      logPath: typeof hist.logPath === "string" ? hist.logPath : null,
      branch: typeof hist.branch === "number" ? hist.branch : null,
      total,
      lastSeq,
    };
  }

  function screenshot(outPath: string, width = 1280, height = 720): { ok: boolean; path?: string; bytes?: number; error?: string } {
    const res = execTales([
      "live",
      "screenshot",
      outPath,
      "--width",
      String(width),
      "--height",
      String(height),
      ...targetFlags(),
      "--json",
    ]);
    if (!res.ok) {
      const errText = extractTalesExecError(res, "tales live screenshot");
      return { ok: false, error: errText };
    }
    return { ok: true, path: res.json?.path || outPath, bytes: Number(res.json?.bytes || 0) };
  }

  return { play, observe, act, notes, say, history, screenshot, instance, seat, notesSession };
}

export default function talesHarness(pi: ExtensionAPI): void {
  const bridge = createTalesBridge();
  const pinMode =
    process.env.TALES_HARNESS_PIN_STATE === "0"
      ? "off"
      : resolvePinMode(process.env.TALES_HARNESS_PIN_MODE || "tail");
  const pinStateEnabled = pinMode !== "off";
  let lastAppendedPinnedState: string | null = null;
  function withAppendedLiveState(text: string): string {
    if (pinMode !== "append") return text;
    if (!cachedPinnedState) {
      refreshPinnedLiveState();
    }
    if (!cachedPinnedState || cachedPinnedState === lastAppendedPinnedState) {
      return text;
    }
    lastAppendedPinnedState = cachedPinnedState;
    return text ? `${text}\n\n${cachedPinnedState}` : cachedPinnedState;
  }
  const pruneObserveEnabled = process.env.TALES_HARNESS_PRUNE_OBSERVE !== "0";
  const planFile = (process.env.TALES_HARNESS_PLAN_FILE || "").trim();
  const interruptFile = (process.env.TALES_HARNESS_INTERRUPT_FILE || "").trim();
  const traceFile = (process.env.TALES_HARNESS_TRACE_FILE || "").trim();
  const delegateDirective = (process.env.TALES_DELEGATE_DIRECTIVE || "").trim();
  const runGoal = (process.env.TALES_HARNESS_GOAL || "").trim();
  const delegateModel = (process.env.TALES_DELEGATE_MODEL || "").trim();
  const porterUrl = (process.env.TALES_PORTER_URL || "").trim().replace(/\/+$/, "");
  const porterModel = (process.env.TALES_PORTER_MODEL || "").trim();
  const sirUrl = (process.env.TALES_SIR_URL || "").trim().replace(/\/+$/, "");
  const sirModel = (process.env.TALES_SIR_MODEL || "sir").trim() || "sir";
  const SIR_OBSERVE_SECTIONS =
    "screen,status,endedText,position,hud,menu,ask,actors,objects,floorItems,campaignActions,tactics,commands,systemic,party,packs,inventory,shop,tavern,temple,vault,training,fight,terrainMap";
  const sirLogPath = traceFile ? traceFile.replace(/\.jsonl$/i, ".sir.jsonl") : "";

  function appendSirLog(record: Record<string, unknown>): void {
    if (!sirLogPath) return;
    try {
      fs.mkdirSync(path.dirname(sirLogPath), { recursive: true });
      fs.appendFileSync(sirLogPath, JSON.stringify(record) + "\n", "utf8");
    } catch {
      // non-fatal telemetry write
    }
  }

  async function trySirFallback(
    rawCommand: string,
    refusalOutput: string,
  ): Promise<{
    handled: boolean;
    accepted?: boolean;
    executedCmds?: string[];
    output?: string;
    parsed?: ParsedPlayOutput;
    note?: string;
  }> {
    if (!sirUrl) return { handled: false };
    const startedMs = Date.now();
    const obsRes = bridge.observe(SIR_OBSERVE_SECTIONS);
    if (!obsRes.ok || !obsRes.observation) {
      return { handled: false };
    }
    const roomContext = formatParserRoomContext(obsRes.observation);
    const sirMeta = {
      screen: typeof obsRes.observation?.screen === "string" ? obsRes.observation.screen : null,
      area: typeof obsRes.observation?.position?.area === "string" ? obsRes.observation.position.area : null,
      room_context: roomContext,
    };
    const userPrompt = buildParserUserPrompt(roomContext, rawCommand);
    const endpoint = /\/chat\/completions$/i.test(sirUrl) ? sirUrl : `${sirUrl}/chat/completions`;
    let rawText = "";
    try {
      const resp = await fetch(endpoint, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          model: sirModel,
          temperature: 0,
          max_tokens: 160,
          messages: [
            { role: "system", content: PARSER_SYSTEM_PROMPT },
            { role: "user", content: userPrompt },
          ],
        }),
        signal: AbortSignal.timeout(8000),
      });
      if (!resp.ok) {
        appendSirLog({
          ts: new Date().toISOString(),
          raw_command: rawCommand,
          refusal: refusalOutput.slice(0, 240),
          model: sirModel,
          latency_ms: Date.now() - startedMs,
          ok: false,
          error: `HTTP ${resp.status}`,
          ...sirMeta,
        });
        return { handled: false };
      }
      const data: any = await resp.json();
      rawText = String(data?.choices?.[0]?.message?.content ?? "").trim();
    } catch (err: any) {
      appendSirLog({
        ts: new Date().toISOString(),
        raw_command: rawCommand,
        refusal: refusalOutput.slice(0, 240),
        model: sirModel,
        latency_ms: Date.now() - startedMs,
        ok: false,
        error: err?.message || String(err),
        ...sirMeta,
      });
      return { handled: false };
    }

    const latencyMs = Date.now() - startedMs;
    const parsedOut = parseRouterOutput(rawText);
    if (!parsedOut.ok) {
      appendSirLog({
        ts: new Date().toISOString(),
        raw_command: rawCommand,
        refusal: refusalOutput.slice(0, 240),
        model: sirModel,
        latency_ms: latencyMs,
        ok: false,
        parse_error: parsedOut.error,
        raw_output: rawText.slice(0, 240),
        ...sirMeta,
      });
      return { handled: false };
    }

    const val = parsedOut.value;
    if (val.kind === "command") {
      const checked = validateSirRewrite(rawCommand, val.cmds);
      if (!checked.ok) {
        appendSirLog({
          ts: new Date().toISOString(),
          raw_command: rawCommand,
          refusal: refusalOutput.slice(0, 240),
          model: sirModel,
          latency_ms: latencyMs,
          ok: true,
          kind: "command",
          cmds: val.cmds,
          skipped: checked.reason,
          ...sirMeta,
        });
        return { handled: false };
      }
      const safeCmds = checked.cmds;

      const outputs: string[] = [];
      const executedCmds: string[] = [];
      let lastParsed: ParsedPlayOutput | undefined;
      let anyAccepted = false;
      let finalAccepted = true;
      for (const c of safeCmds) {
        const r = bridge.play(c);
        executedCmds.push(c);
        if (!r.ok) {
          finalAccepted = false;
          outputs.push(`> ${c}\n${r.error || r.output}`);
          break;
        }
        const p = parsePlayOutput(r.output);
        lastParsed = p;
        outputs.push(safeCmds.length > 1 ? `> ${c}\n${r.output}` : r.output);
        if (!p.refused) {
          anyAccepted = true;
        } else {
          finalAccepted = false;
          break;
        }
        if (p.ended) break;
      }

      appendSirLog({
        ts: new Date().toISOString(),
        raw_command: rawCommand,
        refusal: refusalOutput.slice(0, 240),
        model: sirModel,
        latency_ms: latencyMs,
        ok: true,
        kind: "command",
        cmds: safeCmds,
        executed_cmds: executedCmds,
        any_accepted: anyAccepted,
        auto_accepted: finalAccepted && anyAccepted,
        ...sirMeta,
      });

      if (anyAccepted && lastParsed) {
        return {
          handled: true,
          accepted: finalAccepted,
          executedCmds,
          output: `[Sir routed "${rawCommand}" -> ${executedCmds.join(" ; ")}]\n${outputs.join("\n")}`,
          parsed: lastParsed,
        };
      }
      return {
        handled: false,
        note: `[Sir suggested "${safeCmds.join(" ; ")}" but it was also refused]`,
      };
    }

    if (val.kind === "clarify") {
      appendSirLog({
        ts: new Date().toISOString(),
        raw_command: rawCommand,
        refusal: refusalOutput.slice(0, 240),
        model: sirModel,
        latency_ms: latencyMs,
        ok: true,
        kind: "clarify",
        msg: val.msg,
        ...sirMeta,
      });
      return { handled: false, note: `[Sir clarify] ${val.msg}` };
    }

    appendSirLog({
      ts: new Date().toISOString(),
      raw_command: rawCommand,
      refusal: refusalOutput.slice(0, 240),
      model: sirModel,
      latency_ms: latencyMs,
      ok: true,
      kind: "unmapped_intent",
      verb: val.verb,
      item: val.item,
      target: val.target,
      reason: val.reason,
      ...sirMeta,
    });
    return {
      handled: false,
      note: `[Sir unmapped_intent] verb=${val.verb}${val.item ? ` item=${val.item}` : ""}${val.target ? ` target=${val.target}` : ""} (${val.reason})`,
    };
  }
  const porterMinConf = Math.max(
    0,
    Math.min(0.95, Number.isFinite(Number(process.env.TALES_PORTER_MIN_CONF)) ? Number(process.env.TALES_PORTER_MIN_CONF) : 0.38),
  );
  const delegateMode = process.env.TALES_HARNESS_DELEGATE_MODE === "1";
  const delegateResultFile = (process.env.TALES_DELEGATE_RESULT_FILE || "").trim();
  const delegateMaxSteps = Math.max(
    1,
    Math.min(50, Number.isFinite(Number(process.env.TALES_DELEGATE_MAX_STEPS)) ? Math.floor(Number(process.env.TALES_DELEGATE_MAX_STEPS)) : 15),
  );
  const delegateLowHpPct = Math.max(
    0,
    Math.min(95, Number.isFinite(Number(process.env.TALES_DELEGATE_LOW_HP_PCT)) ? Math.floor(Number(process.env.TALES_DELEGATE_LOW_HP_PCT)) : 40),
  );
  const delegateMaxRefusals = Math.max(
    1,
    Number.isFinite(Number(process.env.TALES_DELEGATE_MAX_REFUSALS)) ? Math.floor(Number(process.env.TALES_DELEGATE_MAX_REFUSALS)) : 3,
  );
  const delegateStopOn = new Set<string>(
    process.env.TALES_DELEGATE_STOP_ON !== undefined
      ? process.env.TALES_DELEGATE_STOP_ON.trim().toLowerCase() === "none"
        ? []
        : process.env.TALES_DELEGATE_STOP_ON.split(",")
            .map((s) => s.trim().toLowerCase())
            .filter(Boolean)
      : [...DEFAULT_DELEGATE_STOP_ON],
  );
  let delegateInitialArea: string | null = (process.env.TALES_DELEGATE_INITIAL_AREA || "").trim() || null;
  const delegateStartInterruptStamp = process.env.TALES_DELEGATE_INTERRUPT_STAMP ?? "";
  const keepLatestObserve = Math.max(
    0,
    Number.isFinite(Number(process.env.TALES_HARNESS_KEEP_OBSERVES))
      ? Math.floor(Number(process.env.TALES_HARNESS_KEEP_OBSERVES))
      : 1,
  );

  let lastArea: string | null = null;
  let lastScreen: string | null = null;
  let lastFingerprint: StateFingerprint | null = null;
  let pendingBoundary: SemanticBoundary | null = null;
  let cachedPinnedState: string | null = null;
  let lastObsForPin: any = null;
  let planState: PlanState | null = loadPlanFromDisk(planFile);

  let delegateSteps = 0;
  let delegateConsecutiveRefusals = 0;
  const delegateCommands: string[] = [];
  let delegateFinished = false;
  let latestAssistantReasoning: string | null = null;
  let traceSessionId: string | null = null;
  let traceBranch: number | null = null;

  function countExistingTraceSteps(): number {
    if (!traceFile) return 0;
    try {
      const content = fs.readFileSync(traceFile, "utf8");
      let count = 0;
      for (const line of content.split("\n")) {
        if (line.includes('"type":"trace_step"')) count += 1;
      }
      return count;
    } catch {
      return 0;
    }
  }

  function currentActiveGoal(): string | null {
    if (delegateMode && delegateDirective) return delegateDirective;
    const inlinePlan = formatPlanInline(planState);
    if (inlinePlan) return inlinePlan;
    if (runGoal) return runGoal;
    return null;
  }

  function currentPosSnapshot(): { screen: string | null; area: string | null; pos: { x: number; y: number } | null } {
    const obs = lastObsForPin;
    const p = obs?.position ?? obs?.journal?.location ?? null;
    const rawArea = p?.area ?? lastArea ?? null;
    const area = typeof rawArea === "string" && rawArea.includes(":") ? rawArea.slice(rawArea.indexOf(":") + 1) : rawArea;
    const pos = typeof p?.x === "number" && typeof p?.y === "number" ? { x: p.x, y: p.y } : null;
    return {
      screen: typeof obs?.screen === "string" ? obs.screen : lastScreen,
      area,
      pos,
    };
  }

  interface TraceBeforeSnapshot {
    pinnedState: string | null;
    activeGoal: string | null;
    reasoning: string | null;
    screenBefore: string | null;
    areaBefore: string | null;
    posBefore: { x: number; y: number } | null;
    seqBefore: number | null;
  }

  function captureTraceBefore(mutatesGame: boolean): TraceBeforeSnapshot | null {
    if (!traceFile) return null;
    if (!cachedPinnedState && pinStateEnabled) {
      refreshPinnedLiveState();
    }
    const snap = currentPosSnapshot();
    let seqBefore: number | null = null;
    if (mutatesGame) {
      const h = bridge.history(1);
      if (h.ok) {
        traceSessionId = h.sessionId ?? traceSessionId;
        traceBranch = h.branch ?? traceBranch;
        seqBefore = h.lastSeq;
      }
    }
    return {
      pinnedState: cachedPinnedState,
      activeGoal: currentActiveGoal(),
      reasoning: latestAssistantReasoning,
      screenBefore: snap.screen,
      areaBefore: snap.area,
      posBefore: snap.pos,
      seqBefore,
    };
  }

  function appendTraceStep(
    before: TraceBeforeSnapshot | null,
    input: {
      toolName: string;
      toolArgs: Record<string, unknown>;
      mutatesGame: boolean;
      commands: string[];
      accepted: boolean;
      refusedCount: number;
      wallBump: boolean;
      outcomeDelta: string;
      escalationLabel: string | null;
    },
  ): void {
    if (!traceFile || !before) return;
    const seqs: number[] = [];
    if (input.mutatesGame && before.seqBefore !== null) {
      const h = bridge.history(1);
      if (h.ok) {
        traceSessionId = h.sessionId ?? traceSessionId;
        traceBranch = h.branch ?? traceBranch;
        if (h.lastSeq > before.seqBefore) {
          for (let s = before.seqBefore + 1; s <= h.lastSeq; s++) {
            seqs.push(s);
          }
        }
      }
    }

    const after = currentPosSnapshot();
    const stepIndex = countExistingTraceSteps() + 1;
    const rec: TraceStepRecord = {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex,
      ts: new Date().toISOString(),
      role: delegateMode ? "delegate" : "strategist",
      sessionId: traceSessionId,
      branch: traceBranch,
      seqStart: seqs.length > 0 ? seqs[0] : null,
      seqEnd: seqs.length > 0 ? seqs[seqs.length - 1] : null,
      seqs,
      pinned_state_packet: before.pinnedState,
      active_goal: before.activeGoal,
      reasoning_or_plan: before.reasoning,
      tool_call: {
        name: input.toolName,
        args: input.toolArgs,
      },
      commands: input.commands,
      accepted: input.accepted,
      refusedCount: input.refusedCount,
      wallBump: input.wallBump,
      outcome_delta: input.outcomeDelta.slice(0, 2000),
      escalation_label: input.escalationLabel,
      screenBefore: before.screenBefore,
      screenAfter: after.screen,
      areaBefore: before.areaBefore,
      areaAfter: after.area,
      posBefore: before.posBefore,
      posAfter: after.pos,
    };

    try {
      fs.mkdirSync(path.dirname(traceFile), { recursive: true });
      fs.appendFileSync(traceFile, JSON.stringify(rec) + "\n", "utf8");
    } catch {
      // ignore trace write errors so gameplay never fails
    }
  }

  if (traceFile) {
    pi.on("message_end", (event: any) => {
      const msg = event?.message;
      if (!msg || msg.role !== "assistant") return;
      const content = msg.content;
      if (typeof content === "string") {
        latestAssistantReasoning = content.trim().slice(0, 1000) || null;
        return;
      }
      if (Array.isArray(content)) {
        const parts: string[] = [];
        for (const block of content) {
          if (block?.type === "thinking" && typeof block.thinking === "string" && block.thinking.trim()) {
            parts.push(block.thinking.trim());
          } else if (block?.type === "text" && typeof block.text === "string" && block.text.trim()) {
            parts.push(block.text.trim());
          }
        }
        latestAssistantReasoning = parts.length > 0 ? parts.join("\n").slice(0, 1000) : null;
      }
    });
  }

  function writeDelegateResultFile(result: DelegateResult): void {
    if (!delegateResultFile) return;
    try {
      fs.mkdirSync(path.dirname(delegateResultFile), { recursive: true });
      fs.writeFileSync(delegateResultFile, JSON.stringify(result, null, 2), "utf8");
    } catch {
      // ignore
    }
  }

  function snapshotFinalDelegateMeta(): Pick<DelegateResult, "finalScreen" | "finalArea" | "finalPos" | "lowestHp"> {
    const obs = lastObsForPin;
    const pos = obs?.position ?? obs?.journal?.location ?? null;
    const rawArea = pos?.area ?? lastArea ?? null;
    const area = typeof rawArea === "string" && rawArea.includes(":") ? rawArea.slice(rawArea.indexOf(":") + 1) : rawArea;
    const finalPos = typeof pos?.x === "number" && typeof pos?.y === "number" ? { x: pos.x, y: pos.y } : null;
    return {
      finalScreen: typeof obs?.screen === "string" ? obs.screen : lastScreen ?? "play",
      finalArea: area,
      finalPos,
      lowestHp: extractLowestPartyHpPct(obs, obs?.journal),
    };
  }

  function recordDelegateStep(
    stepsDelta: number,
    accepted: boolean,
    commands: string[],
    lastHazardDamage: boolean,
    lastCombatDamage = false,
  ): { guardNotice: string | null; escalationReason: string | null } {
    if (!delegateMode || delegateFinished) return { guardNotice: null, escalationReason: null };
    delegateSteps += Math.max(0, stepsDelta);
    for (const c of commands) {
      if (c) delegateCommands.push(c);
    }
    delegateConsecutiveRefusals = accepted ? 0 : delegateConsecutiveRefusals + 1;

    if (!lastObsForPin) {
      refreshPinnedLiveState();
    }
    if (!delegateInitialArea && lastArea) {
      delegateInitialArea = lastArea;
    }

    const interrupted = Boolean(
      interruptFile && delegateStartInterruptStamp && readInterruptStamp() !== delegateStartInterruptStamp,
    );
    const guard = evaluateDelegateGuard({
      stepsExecuted: delegateSteps,
      maxSteps: delegateMaxSteps,
      consecutiveRefusals: delegateConsecutiveRefusals,
      maxConsecutiveRefusals: delegateMaxRefusals,
      stopOn: delegateStopOn,
      lowHpPct: delegateLowHpPct,
      obs: lastObsForPin,
      journal: lastObsForPin?.journal,
      initialArea: delegateInitialArea,
      interrupted,
      lastHazardDamage,
      lastCombatDamage,
    });

    if (guard.triggered && guard.reason) {
      delegateFinished = true;
      const result: DelegateResult = {
        status: "escalated",
        reason: guard.reason,
        summary: guard.detail || `Harness guard triggered (${guard.reason}).`,
        stepsExecuted: delegateSteps,
        maxSteps: delegateMaxSteps,
        commands: [...delegateCommands],
        guardTriggered: true,
        ...snapshotFinalDelegateMeta(),
      };
      writeDelegateResultFile(result);
      return {
        guardNotice: `[HARNESS GUARD TRIGGERED: ${guard.reason} — ${guard.detail || "returning control to strategist"}. Stop immediately.]`,
        escalationReason: guard.reason,
      };
    }
    return { guardNotice: null, escalationReason: null };
  }

  function delegateShortCircuitError() {
    return {
      isError: true as const,
      content: [{ type: "text" as const, text: "Delegation already ended; stop issuing tool calls and return." }],
      details: { accepted: false, delegateFinished: true },
    };
  }

  function loadPlanFromDisk(filePath: string): PlanState | null {
    if (!filePath) return null;
    try {
      const parsed = JSON.parse(fs.readFileSync(filePath, "utf8"));
      if (parsed && typeof parsed.goal === "string" && Array.isArray(parsed.steps)) {
        return parsed as PlanState;
      }
    } catch {
      // ignore missing/corrupt plan file
    }
    return null;
  }

  function savePlanToDisk(filePath: string, nextPlan: PlanState | null): void {
    if (!filePath) return;
    try {
      fs.mkdirSync(path.dirname(filePath), { recursive: true });
      if (nextPlan) {
        fs.writeFileSync(filePath, JSON.stringify(nextPlan, null, 2), "utf8");
      } else if (fs.existsSync(filePath)) {
        fs.unlinkSync(filePath);
      }
    } catch {
      // ignore disk errors
    }
  }

  function readInterruptStamp(): string {
    if (!interruptFile) return "";
    try {
      return fs.readFileSync(interruptFile, "utf8").trim();
    } catch {
      return "";
    }
  }

  function recordBoundaryTransition(obs: any, journal?: any) {
    const nextFp = buildStateFingerprint(obs, journal);
    const detected = detectSemanticBoundary(lastFingerprint, nextFp);
    if (detected) {
      // Prefer combat_victory / quest_progress over plain area_transition if multiple occur in one turn.
      if (!pendingBoundary || pendingBoundary.kind === "area_transition") {
        pendingBoundary = detected;
      }
    }
    lastFingerprint = nextFp;
  }

  function updateTrackedState(obs: any, journal?: any) {
    if (!obs || typeof obs !== "object") return;
    if (typeof obs.screen === "string") lastScreen = obs.screen;
    const areaId = obs.position?.area ?? journal?.location?.area;
    if (typeof areaId === "string") {
      // Normalize qualified id `mod:area` -> `area` to match `Play: <area>` header.
      const colon = areaId.indexOf(":");
      lastArea = colon >= 0 ? areaId.slice(colon + 1) : areaId;
    }
    recordBoundaryTransition(obs, journal);
  }

  function refreshPinnedLiveState(): any | null {
    if (!pinStateEnabled) return null;
    const sections =
      lastScreen === "combat"
        ? "position,journal,hud,fight"
        : "position,journal,clock,tactics,world_interaction,terrainMap,localNav,map,actors,objects,openPlace,menu,ask,shop,tavern,temple,vault,training,travel_service,fight";
    let res = bridge.observe(sections);
    if (!res.ok || !res.observation) return null;
    // Keep real-time areas in Superhot active-time mode during solo/agent play (including right after spawn or load).
    if (res.observation?.clock?.mode === "real_time" && res.observation?.clock?.superhot === false) {
      const sh = bridge.play("superhot on");
      if (sh.ok) {
        const reObs = bridge.observe(sections);
        if (reObs.ok && reObs.observation) res = reObs;
      }
    }
    lastObsForPin = res.observation;
    updateTrackedState(res.observation, res.observation.journal);
    cachedPinnedState = formatPinnedLiveState(res.observation, res.observation.journal, planState);
    return res.observation;
  }

  function buildPostActionDelta(parsed: ParsedPlayOutput, prevArea: string | null, prevScreen: string | null): string[] {
    const extra: string[] = [];

    const areaChanged =
      parsed.areaTransition || (prevArea !== null && parsed.area !== null && parsed.area !== prevArea);

    // When live state pinning is enabled, refresh the single transient pinned snapshot
    // (which already carries the ruler-aligned map, visible actors/objects, journal, and fight)
    // and keep stored tool-result history compact.
    if (pinStateEnabled) {
      const obs = refreshPinnedLiveState();
      if (parsed.ended) return extra;
      if (obs && parsed.screen === "play") {
        // Still surface open service details (shop stock/prices, etc.) inline when open.
        for (const service of ["shop", "tavern", "temple", "vault", "training", "travel_service"] as const) {
          if (obs.slices?.[service]) {
            const payload = service === "shop" ? compactShopSlice(obs.slices[service]) : obs.slices[service];
            extra.push(`Active ${service}: ${JSON.stringify(payload)}`);
          }
        }
      }
      return extra;
    }

    if (parsed.ended) return extra;

    if (parsed.screen === "combat") {
      if (prevScreen !== "combat" && !parsed.combatEnded) {
        const fightObs = bridge.observe("fight");
        if (fightObs.ok && fightObs.observation?.fight) {
          extra.push(`Combat snapshot: ${JSON.stringify(fightObs.observation.fight)}`);
        }
      }
      return extra;
    }

    if (areaChanged) {
      const areaObs = bridge.observe("position,clock,tactics,terrainMap,localNav,map,actors,objects,menu,ask");
      if (areaObs.ok && areaObs.observation) {
        updateTrackedState(areaObs.observation);
        extra.push(...formatAreaTransitionContext(areaObs.observation));
        extra.push(...formatInReachSummary(areaObs.observation));
      }
      return extra;
    }

    if (!parsed.refused && parsed.screen === "play") {
      const quickObs = bridge.observe("position,clock,tactics,objects,actors,shop,tavern,temple,vault,training");
      if (quickObs.ok && quickObs.observation) {
        updateTrackedState(quickObs.observation);
        extra.push(...formatInReachSummary(quickObs.observation));
      }
    }

    return extra;
  }

  if (pinMode === "tail") {
    pi.on("context", (event) => {
      if (!cachedPinnedState) {
        refreshPinnedLiveState();
      }
      if (!cachedPinnedState) return;
      return {
        messages: injectPinnedStateIntoMessages(event.messages, cachedPinnedState),
      };
    });
  }

  pi.registerTool({
    name: "tales_play",
    label: "Run Rusty Tales play command",
    description:
      "Execute any player-facing Rusty Tales command (movement like `north`/`east`/`forward`, `look`, `map`, " +
      "`talk [npc|dir]`, `ask <topic>`, `ask <npc> about <topic>`, `bye`, `choose <n>`, adventure object verbs " +
      "like `read board`, `sign logbook`, `throw rock at oak`, `give <item> to <obj>`, `sneak <obj>`, `pick <obj>`, " +
      "`duel <obj>`, `buy <n> [qty]`, `sell <n>`, `leave`, `recipes`, `mix <recipe>`, `equip`, `use`, `cast`, " +
      "`save <slot>`, `load <slot>`, or combat commands `inspect`, `attack <target>`, `act <action> [target]`, " +
      "`move <x,y>`, `end`, `auto`, `continue`). Automatically appends in-reach objects/actors, active shop/service " +
      "details, new area maps on transitions, or combat snapshots when combat starts.",
    parameters: Type.Object({
      command: Type.String({
        description: "Exact player play command to execute (e.g. `read board`, `talk wolfgang`, `save slot-1`).",
      }),
    }),
    async execute(_toolCallId, params) {
      if (delegateMode && delegateFinished) {
        return delegateShortCircuitError();
      }
      const command = (params.command || "").trim();
      if (!command) {
        return {
          isError: true,
          content: [{ type: "text", text: "Provide a non-empty play command." }],
          details: { accepted: false },
        };
      }
      if (isDisallowedCheatCommand(command)) {
        return {
          isError: true,
          content: [{ type: "text", text: "Dev cheat commands (`tales.*`) are blocked in player mode." }],
          details: { accepted: false },
        };
      }

      const prevArea = lastArea;
      const prevScreen = lastScreen;
      const traceBefore = captureTraceBefore(true);
      const res = bridge.play(command);
      if (!res.ok) {
        appendTraceStep(traceBefore, {
          toolName: "tales_play",
          toolArgs: { command },
          mutatesGame: true,
          commands: [command],
          accepted: false,
          refusedCount: 1,
          wallBump: isWallBumpText(res.error, command),
          outcomeDelta: res.error || "tales live play failed.",
          escalationLabel: null,
        });
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live play failed." }],
          details: { accepted: false },
        };
      }

      let effectiveOutput = res.output;
      let effectiveCommands: string[] = [command];
      let parsed = parsePlayOutput(res.output);
      let sirNote: string | undefined;

      if (sirUrl && shouldTriggerSirFallback(command, parsed.refused, res.output)) {
        const sirRes = await trySirFallback(command, res.output);
        if (sirRes.handled && sirRes.parsed && sirRes.output && sirRes.executedCmds) {
          parsed = sirRes.parsed;
          effectiveOutput = sirRes.output;
          effectiveCommands = sirRes.executedCmds;
        } else if (sirRes.note) {
          sirNote = sirRes.note;
        }
      }

      if (parsed.area !== null) lastArea = parsed.area;
      if (parsed.screen !== "other") lastScreen = parsed.screen;

      const delta = buildPostActionDelta(parsed, prevArea, prevScreen);
      if (sirNote) delta.unshift(sirNote);
      const { guardNotice, escalationReason } = recordDelegateStep(
        effectiveCommands.length,
        !parsed.refused,
        effectiveCommands,
        parsed.hazardDamage,
        parsed.combatDamage,
      );
      if (guardNotice) delta.push(guardNotice);
      const text = delta.length > 0 ? `${effectiveOutput}\n\n${delta.join("\n")}` : effectiveOutput;
      appendTraceStep(traceBefore, {
        toolName: "tales_play",
        toolArgs: { command },
        mutatesGame: true,
        commands: effectiveCommands,
        accepted: !parsed.refused,
        refusedCount: parsed.refused ? 1 : 0,
        wallBump: parsed.refused && isWallBumpText(effectiveOutput, command),
        outcomeDelta: text,
        escalationLabel: escalationReason ?? (parsed.ended ? "ended" : null),
      });
      return {
        content: [{ type: "text", text: withAppendedLiveState(text) }],
        details: {
          accepted: !parsed.refused,
          screen: parsed.screen,
          area: parsed.area,
          x: parsed.x,
          y: parsed.y,
          ended: parsed.ended,
          areaTransition: parsed.areaTransition,
        },
      };
    },
  });

  pi.registerTool({
    name: "tales_move_steps",
    label: "Move multiple steps safely",
    description:
      "Execute a short sequence of 1-20 movement steps (`north`, `south`, `east`, `west`, `forward`, `back`, `left`, `right`, `around`) " +
      "one by one, stopping IMMEDIATELY on any refusal/wall, area transition, combat encounter, modal menu/dialogue, or campaign end — " +
      "so you never emit trailing refused commands after crossing a door or hitting an ambush. Automatically appends the new area map " +
      "on transitions, combat snapshot on combat start, or in-reach objects/actors where you stop.",
    parameters: Type.Object({
      directions: Type.Array(Type.String(), {
        minItems: 1,
        maxItems: MAX_MOVE_STEPS,
        description: "Ordered list of movement directions, e.g. [\"east\", \"east\", \"north\"].",
      }),
    }),
    async execute(_toolCallId, params) {
      if (delegateMode && delegateFinished) {
        return delegateShortCircuitError();
      }
      const rawDirs = Array.isArray(params.directions) ? params.directions : [];
      if (rawDirs.length === 0 || rawDirs.length > MAX_MOVE_STEPS) {
        return {
          isError: true,
          content: [{ type: "text", text: `Provide between 1 and ${MAX_MOVE_STEPS} movement directions.` }],
          details: { completed: 0 },
        };
      }

      const normalized: string[] = [];
      for (const raw of rawDirs) {
        const dir = normalizeMoveDirection(raw);
        if (!dir) {
          return {
            isError: true,
            content: [
              {
                type: "text",
                text: `Invalid direction '${raw}'. Use north, south, east, west, forward, back, left, right, or around.`,
              },
            ],
            details: { completed: 0 },
          };
        }
        normalized.push(dir);
      }

      const remainingBudget = delegateMode ? Math.max(1, delegateMaxSteps - delegateSteps) : normalized.length;
      const dirsToRun = normalized.slice(0, remainingBudget);

      const prevArea = lastArea;
      const prevScreen = lastScreen;
      const traceBefore = captureTraceBefore(true);
      const startInterruptStamp = delegateMode && delegateStartInterruptStamp
        ? delegateStartInterruptStamp
        : readInterruptStamp();
      const outcome = runMoveStepLoop(
        dirsToRun,
        prevArea,
        prevScreen,
        (dir) => bridge.play(dir),
        interruptFile ? () => readInterruptStamp() !== startInterruptStamp : undefined,
      );

      if (outcome.lastParsed) {
        if (outcome.lastParsed.area !== null) lastArea = outcome.lastParsed.area;
        if (outcome.lastParsed.screen !== "other") lastScreen = outcome.lastParsed.screen;
      }

      if (outcome.stoppedReason === "error") {
        appendTraceStep(traceBefore, {
          toolName: "tales_move_steps",
          toolArgs: { directions: dirsToRun },
          mutatesGame: true,
          commands: outcome.steps.map((s) => s.direction),
          accepted: false,
          refusedCount: 1,
          wallBump: false,
          outcomeDelta: outcome.errorMessage || "Movement sequence failed.",
          escalationLabel: null,
        });
        return {
          isError: true,
          content: [{ type: "text", text: outcome.errorMessage || "Movement sequence failed." }],
          details: { completed: outcome.completed, stoppedReason: outcome.stoppedReason },
        };
      }

      const lines: string[] = [
        `Move steps: ${outcome.completed}/${outcome.requested} completed (stopped: ${outcome.stoppedReason})`,
      ];

      const lastStep = outcome.steps[outcome.steps.length - 1];
      if (lastStep) {
        lines.push(lastStep.rawOutput);
      }

      if (outcome.lastParsed) {
        const delta = buildPostActionDelta(outcome.lastParsed, prevArea, prevScreen);
        if (delta.length > 0) {
          lines.push("");
          lines.push(...delta);
        }
      }

      const { guardNotice, escalationReason } = recordDelegateStep(
        Math.max(1, outcome.attempted),
        outcome.stoppedReason !== "refused",
        outcome.steps.map((s) => s.direction),
        outcome.stoppedReason === "hazard_damage" || Boolean(outcome.lastParsed?.hazardDamage),
        outcome.stoppedReason === "combat_damage" || Boolean(outcome.lastParsed?.combatDamage),
      );
      if (guardNotice) {
        lines.push("");
        lines.push(guardNotice);
      }

      const outText = lines.join("\n");
      appendTraceStep(traceBefore, {
        toolName: "tales_move_steps",
        toolArgs: { directions: dirsToRun },
        mutatesGame: true,
        commands: outcome.steps.map((s) => s.direction),
        accepted: outcome.stoppedReason !== "refused",
        refusedCount: outcome.stoppedReason === "refused" ? 1 : 0,
        wallBump: outcome.stoppedReason === "refused" && isWallBumpText(lastStep?.rawOutput, lastStep?.direction),
        outcomeDelta: outText,
        escalationLabel:
          escalationReason ??
          (outcome.stoppedReason === "combat_started" || outcome.stoppedReason === "combat_damage"
            ? "combat"
            : outcome.stoppedReason === "area_transition"
              ? "area_transition"
              : outcome.stoppedReason === "hazard_damage"
                ? "hazard_damage"
                : outcome.stoppedReason === "human_interrupt"
                  ? "human_interrupt"
                  : outcome.stoppedReason === "ended"
                    ? "ended"
                    : null),
      });

      return {
        content: [{ type: "text", text: withAppendedLiveState(outText) }],
        details: {
          completed: outcome.completed,
          attempted: outcome.attempted,
          requested: outcome.requested,
          stoppedReason: outcome.stoppedReason,
          area: outcome.lastParsed?.area ?? null,
          x: outcome.lastParsed?.x ?? null,
          y: outcome.lastParsed?.y ?? null,
          screen: outcome.lastParsed?.screen ?? "other",
        },
      };
    },
  });

  pi.registerTool({
    name: "tales_walk_to",
    label: "Walk fog-safely to map coordinate",
    description:
      "Compute a shortest cardinal path strictly over already-revealed walkable tiles in the player-visible 2D `terrainMap` " +
      "(zero fog/module cheating) and execute it step-by-step via `tales live play`. Refuses unrevealed fog tiles, blocked " +
      "tiles, hazards (unless `allow_hazards: true`), or occupied tiles (pass `adjacent: true` to walk beside an NPC, sign, " +
      "door, or object). Stops immediately on ambush/combat, area transition, refusal, modal prompt, hazard damage, or human interrupt.",
    parameters: Type.Object({
      x: Type.Number({ description: "Destination X coordinate (column on the map ruler)." }),
      y: Type.Number({ description: "Destination Y coordinate (row on the map ruler)." }),
      adjacent: Type.Optional(
        Type.Boolean({
          description: "If true, walk to the nearest open cardinal tile adjacent to [x, y] (useful for NPCs, signs, doors, or objects on blocked tiles).",
        }),
      ),
      allow_hazards: Type.Optional(
        Type.Boolean({
          description: "If true, allow routing across hazard tiles like swamp/fire/traps (default: false).",
        }),
      ),
    }),
    async execute(_toolCallId, params) {
      if (delegateMode && delegateFinished) {
        return delegateShortCircuitError();
      }
      const targetX = Math.trunc(Number(params.x));
      const targetY = Math.trunc(Number(params.y));
      const adjacent = Boolean(params.adjacent);
      const allowHazards = Boolean(params.allow_hazards);

      const obsRes = bridge.observe("position,terrainMap,actors,objects");
      if (!obsRes.ok || !obsRes.observation) {
        return {
          isError: true,
          content: [{ type: "text", text: obsRes.error || "Failed to observe current terrainMap." }],
          details: { ok: false },
        };
      }

      const obs = obsRes.observation;
      updateTrackedState(obs);
      if (typeof obs.screen === "string" && obs.screen.toLowerCase() === "combat") {
        return {
          isError: true,
          content: [{ type: "text", text: "Cannot use `tales_walk_to` during combat; use combat `move <x,y>` via `tales_play`." }],
          details: { ok: false, reason: "combat" },
        };
      }

      if (obs.position && obs.position.continuous === true) {
        const stride = typeof obs.position.stepStride === "number" && obs.position.stepStride > 0
          ? `${obs.position.stepStride.toFixed(1)}u`
          : "world-scaled";
        const msg =
          `Cannot use grid-tile \`tales_walk_to\` in continuous 3D area '${obs.position.area ?? "current"}' ` +
          `(each step moves ${stride}, not 1 grid tile). Use \`tales_play("goto ${targetX} ${targetY}")\` to walk directly to world coordinates, ` +
          `or \`tales_play("move <dir> <dist>")\` / \`tales_move_steps\` for short manual steps.`;
        return {
          isError: true,
          content: [{ type: "text", text: msg }],
          details: { ok: false, reason: "continuous_area" },
        };
      }

      const maxPathSteps = delegateMode ? Math.max(1, delegateMaxSteps - delegateSteps) : 64;
      const traceBefore = captureTraceBefore(true);
      const planned = planFogSafePath(obs.terrainMap, obs.actors, targetX, targetY, {
        adjacent,
        allowHazards,
        maxSteps: maxPathSteps,
      });

      if (!planned.ok) {
        const { guardNotice, escalationReason } = recordDelegateStep(0, false, [], false);
        const msg = guardNotice ? `${planned.error}\n\n${guardNotice}` : planned.error || "No fog-safe path found.";
        appendTraceStep(traceBefore, {
          toolName: "tales_walk_to",
          toolArgs: { x: targetX, y: targetY, adjacent, allow_hazards: allowHazards },
          mutatesGame: false,
          commands: [],
          accepted: false,
          refusedCount: 0,
          wallBump: false,
          outcomeDelta: msg,
          escalationLabel: escalationReason,
        });
        return {
          isError: true,
          content: [{ type: "text", text: msg }],
          details: { ok: false, reason: planned.reason },
        };
      }

      if (planned.directions.length === 0) {
        const pos = planned.targetReached ?? { x: targetX, y: targetY };
        const alreadyMsg = `Already ${adjacent ? "adjacent to" : "at"} [${targetX}, ${targetY}] (party at [${pos.x}, ${pos.y}], 0 steps needed).`;
        appendTraceStep(traceBefore, {
          toolName: "tales_walk_to",
          toolArgs: { x: targetX, y: targetY, adjacent, allow_hazards: allowHazards },
          mutatesGame: false,
          commands: [],
          accepted: true,
          refusedCount: 0,
          wallBump: false,
          outcomeDelta: alreadyMsg,
          escalationLabel: null,
        });
        return {
          content: [{ type: "text", text: alreadyMsg }],
          details: { ok: true, completed: 0, planned: 0, stoppedReason: "completed", x: pos.x, y: pos.y },
        };
      }

      const prevArea = lastArea;
      const prevScreen = lastScreen;
      const startInterruptStamp = delegateMode && delegateStartInterruptStamp
        ? delegateStartInterruptStamp
        : readInterruptStamp();
      const outcome = runMoveStepLoop(
        planned.directions,
        prevArea,
        prevScreen,
        (dir) => bridge.play(dir),
        interruptFile ? () => readInterruptStamp() !== startInterruptStamp : undefined,
        { stopOnHazard: !allowHazards },
      );

      if (outcome.lastParsed) {
        if (outcome.lastParsed.area !== null) lastArea = outcome.lastParsed.area;
        if (outcome.lastParsed.screen !== "other") lastScreen = outcome.lastParsed.screen;
      }

      if (outcome.stoppedReason === "error") {
        appendTraceStep(traceBefore, {
          toolName: "tales_walk_to",
          toolArgs: { x: targetX, y: targetY, adjacent, allow_hazards: allowHazards },
          mutatesGame: true,
          commands: outcome.steps.map((s) => s.direction),
          accepted: false,
          refusedCount: 1,
          wallBump: false,
          outcomeDelta: outcome.errorMessage || "Walk sequence failed.",
          escalationLabel: null,
        });
        return {
          isError: true,
          content: [{ type: "text", text: outcome.errorMessage || "Walk sequence failed." }],
          details: { ok: false, completed: outcome.completed, stoppedReason: outcome.stoppedReason },
        };
      }

      const truncTag = planned.truncated
        ? ` (partial leg ${planned.distance}/${planned.fullDistance})`
        : "";
      const lines: string[] = [
        `Walk to [${targetX}, ${targetY}]${adjacent ? " (adjacent)" : ""}${truncTag}: ${outcome.completed}/${outcome.requested} steps completed (stopped: ${outcome.stoppedReason})`,
      ];

      const lastStep = outcome.steps[outcome.steps.length - 1];
      if (lastStep) {
        lines.push(lastStep.rawOutput);
      }

      if (outcome.lastParsed) {
        const delta = buildPostActionDelta(outcome.lastParsed, prevArea, prevScreen);
        if (delta.length > 0) {
          lines.push("");
          lines.push(...delta);
        }
      }

      const { guardNotice, escalationReason } = recordDelegateStep(
        Math.max(1, outcome.attempted),
        outcome.stoppedReason !== "refused",
        outcome.steps.map((s) => s.direction),
        outcome.stoppedReason === "hazard_damage" || Boolean(outcome.lastParsed?.hazardDamage),
        outcome.stoppedReason === "combat_damage" || Boolean(outcome.lastParsed?.combatDamage),
      );
      if (guardNotice) {
        lines.push("");
        lines.push(guardNotice);
      }

      const outText = lines.join("\n");
      appendTraceStep(traceBefore, {
        toolName: "tales_walk_to",
        toolArgs: { x: targetX, y: targetY, adjacent, allow_hazards: allowHazards },
        mutatesGame: true,
        commands: outcome.steps.map((s) => s.direction),
        accepted: outcome.stoppedReason !== "refused",
        refusedCount: outcome.stoppedReason === "refused" ? 1 : 0,
        wallBump: outcome.stoppedReason === "refused" && isWallBumpText(lastStep?.rawOutput, lastStep?.direction),
        outcomeDelta: outText,
        escalationLabel:
          escalationReason ??
          (outcome.stoppedReason === "combat_started" || outcome.stoppedReason === "combat_damage"
            ? "combat"
            : outcome.stoppedReason === "area_transition"
              ? "area_transition"
              : outcome.stoppedReason === "hazard_damage"
                ? "hazard_damage"
                : outcome.stoppedReason === "human_interrupt"
                  ? "human_interrupt"
                  : outcome.stoppedReason === "ended"
                    ? "ended"
                    : null),
      });

      return {
        content: [{ type: "text", text: withAppendedLiveState(outText) }],
        details: {
          ok: true,
          completed: outcome.completed,
          attempted: outcome.attempted,
          planned: planned.directions.length,
          fullDistance: planned.fullDistance,
          truncated: planned.truncated,
          stoppedReason: outcome.stoppedReason,
          area: outcome.lastParsed?.area ?? null,
          x: outcome.lastParsed?.x ?? null,
          y: outcome.lastParsed?.y ?? null,
          screen: outcome.lastParsed?.screen ?? "other",
        },
      };
    },
  });

  pi.registerTool({
    name: "tales_observe",
    label: "Observe Rusty Tales state",
    description:
      "Read live game state from `tales live observe`. Omit `sections` for the default compact `summary`, " +
      "or pass comma-separated sections such as `terrainMap,actors,objects`, `position,objects`, `packs` " +
      "(auto-compacted: groups duplicate stack cells while preserving IDs, counts, and grid coords; use `packs_full` for raw cell JSON), `recipes`, " +
      "`fight` (auto-compacted: strips heavy BFS move path arrays while keeping all action IDs, targets, and reachable cells; " +
      "use `fight_full` only if raw path trees are ever needed), `journal`, or `all`. " +
      "Note: `[LIVE GAME STATE]` already refreshes compact combat actions, targets, and reachable cells every turn.",
    parameters: Type.Object({
      sections: Type.Optional(
        Type.String({
          description:
            "Optional comma-separated section keys (default: `summary`). Examples: `terrainMap,actors,objects`, `packs`, `fight`, `journal`.",
        }),
      ),
    }),
    async execute(_toolCallId, params) {
      const rawSections = (params.sections || "").trim();
      const wantsFullFight = /\bfight_full\b/i.test(rawSections);
      const wantsFullPacks = /\bpacks_full\b/i.test(rawSections);
      const effectiveSections = rawSections
        .replace(/\bfight_full\b/gi, "fight")
        .replace(/\bpacks_full\b/gi, "packs");
      const res = bridge.observe(effectiveSections || undefined);
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live observe failed." }],
          details: { ok: false },
        };
      }
      updateTrackedState(res.observation);
      let payload = wantsFullFight ? res.observation : compactFightObservation(res.observation);
      if (!wantsFullPacks) {
        payload = compactPacksObservation(payload);
      }
      return {
        content: [{ type: "text", text: withAppendedLiveState(JSON.stringify(payload, null, 2)) }],
        details: { ok: true, screen: res.observation?.screen ?? null },
      };
    },
  });

  pi.registerTool({
    name: "tales_journal",
    label: "Read Rusty Tales quest journal",
    description:
      "Fast, compact overview of your campaign, current location, party HP/MP/skills, currencies, HUD status, " +
      "active & completed quests with step checkmarks, and unlocked clues. Works in exploration, menus, combat, and after the ending.",
    parameters: Type.Object({
      category: Type.Optional(
        Type.String({
          description: "Optional codex/journal category filter (omit for the full compact journal overview).",
        }),
      ),
    }),
    async execute(_toolCallId, params) {
      const category = (params.category || "").trim();
      if (category) {
        const res = bridge.play(`journal ${category}`);
        if (!res.ok) {
          return {
            isError: true,
            content: [{ type: "text", text: res.error || "journal category lookup failed." }],
            details: { ok: false },
          };
        }
        return {
          content: [{ type: "text", text: res.output }],
          details: { ok: true },
        };
      }

      const res = bridge.observe("journal");
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live observe --section journal failed." }],
          details: { ok: false },
        };
      }

      const journal = res.observation?.journal;
      if (journal?.location?.area) {
        const areaId: string = journal.location.area;
        const colon = areaId.indexOf(":");
        lastArea = colon >= 0 ? areaId.slice(colon + 1) : areaId;
      }
      if (typeof res.observation?.screen === "string") {
        lastScreen = res.observation.screen;
      }

      return {
        content: [{ type: "text", text: withAppendedLiveState(formatJournalSummary(journal)) }],
        details: { ok: true, ended: Boolean(journal?.location?.ended) },
      };
    },
  });

  pi.registerTool({
    name: "tales_screenshot",
    label: "Capture live screenshot of the running game",
    description:
      "Captures a PNG screenshot of the live rendered game window (3D/2D canvas + full HUD) via `tales live screenshot`. " +
      "Saves the PNG under the session notes screenshots folder for QA review; when running a vision-enabled session (`--vision` / `TALES_PLAYTEST_VISION=1`), " +
      "also returns the image inline so you can visually inspect rendering, layout, or spatial alignment.",
    parameters: Type.Object({
      label: Type.Optional(
        Type.String({
          description: "Short slug describing what you are capturing (e.g. 'beach-hill', 'shop-ui', 'combat-view').",
        }),
      ),
      width: Type.Optional(Type.Number({ description: "Viewport width in pixels (default 1280)." })),
      height: Type.Optional(Type.Number({ description: "Viewport height in pixels (default 720)." })),
    }),
    async execute(_toolCallId, params) {
      const slug = String(params.label || "shot")
        .toLowerCase()
        .replace(/[^a-z0-9_-]+/g, "-")
        .replace(/^-+|-+$/g, "")
        .slice(0, 40) || "shot";
      const shotsBase = (process.env.TALES_NOTES_DIR || "").trim() || path.join(os.tmpdir(), "tales-screenshots");
      const shotsDir = path.join(shotsBase, bridge.notesSession, "screenshots");
      fs.mkdirSync(shotsDir, { recursive: true });
      const stamp = new Date().toISOString().replace(/[:.]/g, "-");
      const outPath = path.join(shotsDir, `${stamp}-${slug}.png`);
      const width = typeof params.width === "number" ? Math.round(params.width) : 1280;
      const height = typeof params.height === "number" ? Math.round(params.height) : 720;

      const res = bridge.screenshot(outPath, width, height);
      if (!res.ok || !res.path) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live screenshot failed." }],
          details: { ok: false },
        };
      }

      const visionEnabled = process.env.TALES_PLAYTEST_VISION === "1";
      const content: Array<any> = [
        {
          type: "text",
          text: `Captured screenshot (${width}x${height}, ${res.bytes ?? 0} bytes) -> ${res.path}${visionEnabled ? "" : " (saved for QA review; pass --vision to inspect pixels inline with a vision-capable model)"}`,
        },
      ];
      if (visionEnabled && fs.existsSync(res.path)) {
        const b64 = fs.readFileSync(res.path).toString("base64");
        content.push({ type: "image", data: b64, mimeType: "image/png" });
      }

      return {
        content,
        details: { ok: true, path: res.path, bytes: res.bytes ?? 0, visionAttached: visionEnabled },
      };
    },
  });

  pi.registerTool({
    name: "tales_act",
    label: "Dispatch structured tales.command.v1 action",
    description:
      "Dispatch a structured `tales.command.v1` JSON payload via `tales live act` (e.g. " +
      "`{\"action\":\"combat-action\",\"actor\":\"side-1-member-1\",\"choice\":\"...\",\"targets\":[\"side-2-member-1\"]}`, " +
      "`{\"action\":\"combat-end-turn\",\"actor\":\"side-1-member-1\"}`, `{\"action\":\"continue\"}`). " +
      "For turn-based combat grid movement, use `tales_play(\"move <x>,<y>\")` instead of `tales_act`.",
    parameters: Type.Object({
      payload: Type.Record(Type.String(), Type.Any(), {
        description: "Structured `tales.command.v1` JSON object containing an `action` field.",
      }),
    }),
    async execute(_toolCallId, params) {
      if (delegateMode && delegateFinished) {
        return delegateShortCircuitError();
      }
      if (!params.payload || typeof params.payload !== "object" || Array.isArray(params.payload)) {
        return {
          isError: true,
          content: [{ type: "text", text: "Provide a JSON object payload with an `action` field." }],
          details: { ok: false },
        };
      }
      const redirectHint = getCombatActRedirectHint(params.payload);
      if (redirectHint) {
        return {
          isError: true,
          content: [{ type: "text", text: redirectHint }],
          details: { ok: false, reason: "use_tales_play_move" },
        };
      }
      const traceBefore = captureTraceBefore(true);
      const res = bridge.act(params.payload);
      if (!res.ok) {
        const { guardNotice, escalationReason } = recordDelegateStep(1, false, [`act:${String(params.payload.action || "?")}`], false);
        const errMsg = guardNotice ? `${res.error || "tales live act failed."}\n\n${guardNotice}` : res.error || "tales live act failed.";
        appendTraceStep(traceBefore, {
          toolName: "tales_act",
          toolArgs: { payload: params.payload },
          mutatesGame: true,
          commands: [`act:${String(params.payload.action || "?")}`],
          accepted: false,
          refusedCount: 1,
          wallBump: false,
          outcomeDelta: errMsg,
          escalationLabel: escalationReason,
        });
        return {
          isError: true,
          content: [{ type: "text", text: errMsg }],
          details: { ok: false },
        };
      }
      if (typeof res.result?.screen === "string") {
        lastScreen = res.result.screen;
      }
      if (pinStateEnabled) {
        refreshPinnedLiveState();
      }
      const accepted = res.result?.accepted !== false;
      const { guardNotice, escalationReason } = recordDelegateStep(1, accepted, [`act:${String(params.payload.action || "?")}`], false);
      const out = JSON.stringify(res.result, null, 2);
      const outText = guardNotice ? `${out}\n\n${guardNotice}` : out;
      appendTraceStep(traceBefore, {
        toolName: "tales_act",
        toolArgs: { payload: params.payload },
        mutatesGame: true,
        commands: [`act:${String(params.payload.action || "?")}`],
        accepted,
        refusedCount: accepted ? 0 : 1,
        wallBump: false,
        outcomeDelta: outText,
        escalationLabel: escalationReason,
      });
      return {
        content: [{ type: "text", text: withAppendedLiveState(outText) }],
        details: { ok: true, screen: res.result?.screen ?? null },
      };
    },
  });

  pi.registerTool({
    name: "tales_notes",
    label: "Manage persistent session notebook",
    description:
      "Read, write, search, tag, or delete persistent Markdown notes for this gaming session (`tales notes`). " +
      "Use this to keep durable map coordinates, NPC clues, quest plans, and combat notes across context compactions.",
    parameters: Type.Object({
      op: Type.Union([
        Type.Literal("list"),
        Type.Literal("get"),
        Type.Literal("set"),
        Type.Literal("tag"),
        Type.Literal("search"),
        Type.Literal("delete"),
      ]),
      name: Type.Optional(Type.String({ description: "Note name/slug (required for get, set, tag, delete)." })),
      content: Type.Optional(Type.String({ description: "Markdown body text (required for set)." })),
      tags: Type.Optional(
        Type.Array(Type.String(), {
          description: "Tags for `set` (e.g. [\"map\", \"clues\"]), filter tag for `list`/`search`, or `+tag`/`-tag` ops for `tag`.",
        }),
      ),
      append: Type.Optional(Type.Boolean({ description: "For `set`: append to existing note instead of replacing." })),
      query: Type.Optional(Type.String({ description: "Search query text (required for `search`)." })),
    }),
    async execute(_toolCallId, params) {
      const op = params.op;
      let res: TalesExecResult;

      if (op === "list") {
        const args = ["list"];
        if (params.tags?.[0]) args.push("--tag", params.tags[0]);
        res = bridge.notes(args);
      } else if (op === "get") {
        if (!params.name?.trim()) {
          return { isError: true, content: [{ type: "text", text: "`name` is required for op='get'." }], details: { ok: false } };
        }
        res = bridge.notes(["get", params.name.trim()]);
      } else if (op === "set") {
        if (!params.name?.trim()) {
          return { isError: true, content: [{ type: "text", text: "`name` is required for op='set'." }], details: { ok: false } };
        }
        const args = ["set", params.name.trim(), "--stdin"];
        if (params.tags && params.tags.length > 0) {
          args.push("--tag", params.tags.join(","));
        }
        if (params.append) {
          args.push("--append");
        }
        res = bridge.notes(args, params.content ?? "");
      } else if (op === "tag") {
        if (!params.name?.trim() || !params.tags || params.tags.length === 0) {
          return {
            isError: true,
            content: [{ type: "text", text: "`name` and `tags` (e.g. [\"+clue\", \"-old\"]) are required for op='tag'." }],
            details: { ok: false },
          };
        }
        res = bridge.notes(["tag", params.name.trim(), ...params.tags]);
      } else if (op === "search") {
        if (!params.query?.trim()) {
          return { isError: true, content: [{ type: "text", text: "`query` is required for op='search'." }], details: { ok: false } };
        }
        const args = ["search", params.query.trim()];
        if (params.tags?.[0]) args.push("--tag", params.tags[0]);
        res = bridge.notes(args);
      } else if (op === "delete") {
        if (!params.name?.trim()) {
          return { isError: true, content: [{ type: "text", text: "`name` is required for op='delete'." }], details: { ok: false } };
        }
        res = bridge.notes(["delete", params.name.trim()]);
      } else {
        return { isError: true, content: [{ type: "text", text: `Unknown notes op '${op}'.` }], details: { ok: false } };
      }

      if (!res.ok) {
        const errText = res.json?.message || res.stderr.trim() || res.stdout.trim() || `tales notes ${op} failed.`;
        return { isError: true, content: [{ type: "text", text: errText }], details: { ok: false } };
      }

      const body = res.json ? JSON.stringify(res.json, null, 2) : res.stdout.trim();
      return { content: [{ type: "text", text: body }], details: { ok: true } };
    },
  });

  pi.registerTool({
    name: "tales_plan",
    label: "Manage harness goal and todo plan",
    description:
      "Maintain a lightweight goal & step checklist owned by the harness (pinned inside `[LIVE GAME STATE]` " +
      "and preserved across compactions). Use `set` for a new multi-step directive (e.g. from human table chat " +
      "or a major quest leg), `update` to mark steps done/paused/skipped (1-based `index`), `add` to append steps, " +
      "`get` to view, or `clear` when finished.",
    parameters: Type.Object({
      op: Type.Union([
        Type.Literal("get"),
        Type.Literal("set"),
        Type.Literal("add"),
        Type.Literal("update"),
        Type.Literal("clear"),
      ]),
      goal: Type.Optional(Type.String({ description: "High-level goal (required for `set`)." })),
      steps: Type.Optional(Type.Array(Type.String(), { description: "Ordered step titles for `set` or `add`." })),
      index: Type.Optional(Type.Number({ description: "1-based step index for `update`." })),
      status: Type.Optional(
        Type.Union([
          Type.Literal("pending"),
          Type.Literal("in_progress"),
          Type.Literal("done"),
          Type.Literal("paused"),
          Type.Literal("skipped"),
        ]),
      ),
      note: Type.Optional(Type.String({ description: "Optional short status note for `update`." })),
    }),
    async execute(_toolCallId, params) {
      const traceBefore = params.op !== "get" ? captureTraceBefore(false) : null;
      const applied = applyPlanAction(planState, params as any);
      if (applied.error) {
        return {
          isError: true,
          content: [{ type: "text", text: applied.error }],
          details: { ok: false },
        };
      }
      planState = applied.state;
      savePlanToDisk(planFile, planState);
      if (pinStateEnabled && lastObsForPin) {
        cachedPinnedState = formatPinnedLiveState(lastObsForPin, lastObsForPin.journal, planState);
      }
      const summaryText = formatPlanSummary(planState);
      if (traceBefore) {
        appendTraceStep(traceBefore, {
          toolName: "tales_plan",
          toolArgs: params as Record<string, unknown>,
          mutatesGame: false,
          commands: [],
          accepted: true,
          refusedCount: 0,
          wallBump: false,
          outcomeDelta: summaryText,
          escalationLabel: null,
        });
      }
      return {
        content: [{ type: "text", text: withAppendedLiveState(summaryText) }],
        details: { ok: true, plan: planState },
      };
    },
  });

  pi.registerTool({
    name: "tales_say",
    label: "Send table chat message",
    description:
      "Send a concise message into the in-game party table chat (`tales live seat say` when seated, or `say` when solo) " +
      "to talk with the human player, ask clarifying questions, report progress, or suggest alternatives.",
    parameters: Type.Object({
      message: Type.String({ description: "Chat message to post to the party table." }),
    }),
    async execute(_toolCallId, params) {
      const msg = (params.message || "").trim();
      if (!msg) {
        return {
          isError: true,
          content: [{ type: "text", text: "Provide a non-empty chat message." }],
          details: { ok: false },
        };
      }
      const traceBefore = captureTraceBefore(true);
      const res = bridge.say(msg);
      if (!res.ok) {
        appendTraceStep(traceBefore, {
          toolName: "tales_say",
          toolArgs: { message: msg },
          mutatesGame: true,
          commands: [`say ${msg}`],
          accepted: false,
          refusedCount: 1,
          wallBump: false,
          outcomeDelta: res.error || "tales_say failed.",
          escalationLabel: null,
        });
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales_say failed." }],
          details: { ok: false },
        };
      }
      appendTraceStep(traceBefore, {
        toolName: "tales_say",
        toolArgs: { message: msg },
        mutatesGame: true,
        commands: [`say ${msg}`],
        accepted: true,
        refusedCount: 0,
        wallBump: false,
        outcomeDelta: `Said: "${msg}"`,
        escalationLabel: null,
      });
      return {
        content: [{ type: "text", text: `Said: "${msg}"` }],
        details: { ok: true, message: msg },
      };
    },
  });

  if (delegateMode) {
    pi.registerTool({
      name: "delegate_finish",
      label: "Finish or escalate delegated slice",
      description:
        "Complete the delegated tactical slice and return control to the strategist. Call with `status: \"done\"` " +
        "as soon as your directive is fulfilled, or `status: \"escalate\"` if you hit a puzzle, decision, danger, " +
        "or blocker that needs strategic judgment.",
      parameters: Type.Object({
        status: Type.Union([Type.Literal("done"), Type.Literal("escalate")]),
        summary: Type.String({ description: "Concise factual summary of what happened and the current situation." }),
        reason: Type.Optional(
          Type.String({ description: "Short snake_case reason when escalating (e.g. `puzzle`, `locked_door`, `ambiguous_npc`, `danger`)." }),
        ),
      }),
      async execute(_toolCallId, params) {
        if (params.status === "done" && delegateSteps === 0) {
          return {
            isError: true,
            content: [
              {
                type: "text",
                text:
                  "Cannot call delegate_finish(status=\"done\") before executing any game action (stepsExecuted=0). " +
                  "Execute at least one action toward the directive first, or call delegate_finish(status=\"escalate\", reason=..., summary=...) if genuinely blocked.",
              },
            ],
            details: { accepted: false, stepsExecuted: 0 },
          };
        }
        const traceBefore = captureTraceBefore(false);
        refreshPinnedLiveState();
        const status = params.status === "done" ? "done" : "escalated";
        const reason = (params.reason || (status === "done" ? "completed" : "delegate_escalated")).trim();
        const summary = (params.summary || "").trim() || `Delegate reported ${status}.`;
        const result: DelegateResult = {
          status,
          reason,
          summary,
          stepsExecuted: delegateSteps,
          maxSteps: delegateMaxSteps,
          commands: [...delegateCommands],
          guardTriggered: false,
          ...snapshotFinalDelegateMeta(),
        };
        delegateFinished = true;
        writeDelegateResultFile(result);
        const outText = `Delegation closed (${status}: ${reason}). Stop issuing tool calls.`;
        appendTraceStep(traceBefore, {
          toolName: "delegate_finish",
          toolArgs: { status: params.status, summary, reason },
          mutatesGame: false,
          commands: [],
          accepted: true,
          refusedCount: 0,
          wallBump: false,
          outcomeDelta: outText,
          escalationLabel: status === "done" ? "delegate_done" : reason,
        });
        return {
          content: [{ type: "text", text: outText }],
          details: result,
        };
      },
    });
  }

  if (!delegateMode && (delegateModel || porterUrl)) {
    const delegateLabel = porterUrl
      ? porterModel
        ? `Porter-Mini (${porterModel} @ ${porterUrl})`
        : `Porter-Nemotron (${porterUrl})`
      : delegateModel;
    pi.registerTool({
      name: "tales_delegate",
      label: "Delegate bounded slice to fast tactical model",
      description:
        `Delegate a bounded tactical sub-goal (exploring a corridor, walking & clearing a routine fight, scanning an area) ` +
        `to the fast local delegate (\`${delegateLabel}\`). The delegate runs with a strict step budget and automatic ` +
        `harness escalation guards (\`combat\`, \`npc_dialogue\`, \`menu\`, \`area_transition\`, \`low_hp\`, \`hazard_damage\`, ` +
        `\`human_interrupt\`) and returns a structured report to you when done or escalated.`,
      parameters: Type.Object({
        directive: Type.String({
          description: "Clear, concrete tactical sub-goal for the delegate (e.g. 'Walk north to explore the town square until you reach an NPC or exit').",
        }),
        max_steps: Type.Optional(
          Type.Number({
            description: "Hard maximum number of game steps the delegate may execute (1-50, default 15).",
          }),
        ),
        stop_on: Type.Optional(
          Type.Array(Type.String(), {
            description:
              "Escalation triggers to enforce automatically (default: [\"combat\", \"npc_dialogue\", \"menu\", \"area_transition\", \"low_hp\", \"hazard_damage\"]). " +
              "Omit \"combat\" if you explicitly want the delegate to fight a routine encounter.",
          }),
        ),
        low_hp_pct: Type.Optional(
          Type.Number({
            description: "Escalate immediately if any party member's HP drops at or below this percentage (default 40).",
          }),
        ),
      }),
      async execute(_toolCallId, params) {
        const directive = (params.directive || "").trim();
        if (!directive) {
          return {
            isError: true,
            content: [{ type: "text", text: "Provide a non-empty `directive` for `tales_delegate`." }],
            details: { status: "error" },
          };
        }

        const maxSteps = Math.max(1, Math.min(50, Math.floor(Number(params.max_steps ?? 15) || 15)));
        const lowHpPct = Math.max(0, Math.min(95, Math.floor(Number(params.low_hp_pct ?? 40))));
        const stopOnList = Array.isArray(params.stop_on)
          ? params.stop_on.map((s) => String(s || "").trim().toLowerCase()).filter(Boolean)
          : [...DEFAULT_DELEGATE_STOP_ON];

        const beforeObs = refreshPinnedLiveState() ?? bridge.observe("position,journal").observation ?? null;
        const traceBefore = captureTraceBefore(false);
        const rawArea = beforeObs?.position?.area ?? beforeObs?.journal?.location?.area ?? lastArea ?? "";
        const initialArea = typeof rawArea === "string" && rawArea.includes(":")
          ? rawArea.slice(rawArea.indexOf(":") + 1)
          : String(rawArea || "");
        const startInterruptStamp = readInterruptStamp();

        // Fast in-process Porter-Nemotron discrete-choice delegate loop (~130ms/step, 0% syntax refusals).
        if (porterUrl) {
          const porterLogPath = traceFile
            ? (traceFile.endsWith(".jsonl")
                ? traceFile.replace(/\.jsonl$/, ".porter.jsonl")
                : `${traceFile}.porter.jsonl`)
            : null;
          const appendPorterLog = (rec: Record<string, any>) => {
            if (!porterLogPath) return;
            try {
              fs.appendFileSync(
                porterLogPath,
                `${JSON.stringify({ ts: new Date().toISOString(), model: porterModel || "porter-nemotron", ...rec })}\n`,
                "utf8",
              );
            } catch {
              // best-effort logging
            }
          };

          const callPorterDecide = async (
            state: string,
            question: string,
            instructions: string,
            criteria: Record<string, string>,
          ): Promise<{ choice: string; confidence: number; probs: Record<string, number>; latency_ms: number }> => {
            if (porterModel) {
              const keys = Object.keys(criteria);
              if (keys.length === 1) {
                return { choice: keys[0], confidence: 1.0, probs: { [keys[0]]: 1.0 }, latency_ms: 0 };
              }
              const t0 = performance.now();
              const endpoint = porterUrl.endsWith("/chat/completions")
                ? porterUrl
                : `${porterUrl}/chat/completions`;
              const resp = await fetch(endpoint, {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                  model: porterModel,
                  temperature: 0,
                  max_tokens: 24,
                  logprobs: true,
                  top_logprobs: 5,
                  chat_template_kwargs: { enable_thinking: false },
                  messages: buildPorterOpenAiMessages(state, question, instructions, criteria),
                }),
                signal: AbortSignal.timeout(30000),
              });
              if (!resp.ok) {
                throw new Error(`Porter OpenAI HTTP ${resp.status}: ${await resp.text()}`);
              }
              const data: any = await resp.json();
              const latency_ms = Math.round((performance.now() - t0) * 10) / 10;
              const ch = data?.choices?.[0];
              const content = String(ch?.message?.content ?? "");
              const logprobsContent = ch?.logprobs?.content;
              const parsed = parsePorterOpenAiResponse(content, logprobsContent, keys);
              return {
                choice: parsed.choice,
                confidence: parsed.confidence,
                probs: { [parsed.choice]: parsed.confidence },
                latency_ms,
              };
            }
            const resp = await fetch(`${porterUrl}/decide`, {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({ state, question, instructions, criteria }),
              signal: AbortSignal.timeout(30000),
            });
            if (!resp.ok) {
              throw new Error(`Porter HTTP ${resp.status}: ${await resp.text()}`);
            }
            const data: any = await resp.json();
            if (!data?.ok || !data?.choice) {
              throw new Error(`Porter invalid response: ${JSON.stringify(data).slice(0, 200)}`);
            }
            return {
              choice: String(data.choice),
              confidence: Number(data.confidence ?? 0),
              probs: (data.probs && typeof data.probs === "object" ? data.probs : {}) as Record<string, number>,
              latency_ms: Number(data.latency_ms ?? 0),
            };
          };

          const visitedTiles = new Set<string>();
          const searchedTiles = new Set<string>();
          const blockedDirsByTile = new Map<string, Set<string>>();
          const usedBuffIds = new Set<string>();
          const refusedCombatTurnIds = new Map<string, Set<string>>();
          const recentHistory: string[] = [];
          const observedActions: string[] = [];
          let stepsTaken = 0;
          let consecutiveRefusals = 0;
          let totalPorterMs = 0;
          let porterDecisions = 0;

          const makePorterResult = (
            status: DelegateResult["status"],
            reason: string,
            summary: string,
            finalObs: any,
            guardTriggered = false,
          ): DelegateResult => {
            const pos = finalObs?.position ?? finalObs?.journal?.location ?? null;
            const area = pos?.name || pos?.area || null;
            const finalPos =
              pos && typeof pos.x === "number" && typeof pos.y === "number" ? { x: pos.x, y: pos.y } : null;
            const avgMs = porterDecisions > 0 ? Math.round(totalPorterMs / porterDecisions) : 0;
            const blockedSummary =
              blockedDirsByTile.size > 0
                ? ` | blocked: ${[...blockedDirsByTile.entries()].map(([k, s]) => `[${k}]:${[...s].join(",")}`).join("; ")}`
                : "";
            const combatHandoff = formatPorterCombatHandoff(finalObs);
            const combatNote = combatHandoff ? ` | ${combatHandoff}` : "";
            const statsNote =
              porterDecisions > 0 ? ` [Porter: ${porterDecisions} decisions, avg ${avgMs}ms${blockedSummary}]` : "";
            return {
              status,
              reason,
              summary: `${summary}${combatNote}${statsNote}`,
              stepsExecuted: stepsTaken,
              maxSteps,
              commands: [...observedActions],
              finalScreen: finalObs?.screen,
              finalArea: area,
              finalPos,
              lowestHp: extractLowestPartyHpPct(finalObs, finalObs?.journal),
              guardTriggered,
            };
          };

          const stopOnSet = new Set<string>(stopOnList);
          const refusedPlayCmdsByPose = new Map<string, Set<string>>();
          const recentMoveTiles: string[] = [];
          let lastActionWasMovement = false;
          let lastMoveArea = "";
          let porterResult: DelegateResult | null = null;
          let curObs: any = beforeObs;
          let lastHazardDamage = false;

          try {
            for (let iter = 0; iter < maxSteps + 6; iter += 1) {
              if (stepsTaken >= maxSteps) {
                porterResult = makePorterResult(
                  "escalated",
                  "step_limit",
                  `Reached delegate step budget (${stepsTaken}/${maxSteps}).`,
                  curObs,
                  true,
                );
                break;
              }

              curObs =
                refreshPinnedLiveState() ??
                bridge.observe(
                  "position,journal,clock,tactics,world_interaction,terrainMap,localNav,map,actors,objects,menu,ask,shop,tavern,temple,vault,training,fight",
                ).observation ??
                curObs;
              if (iter === 0 && curObs?.clock?.mode === "real_time" && curObs?.clock?.superhot === false) {
                const shRes = bridge.play("superhot on");
                if (shRes.ok) {
                  console.error("[porter] auto-enabled Superhot active-time for real_time tactical area");
                  curObs =
                    refreshPinnedLiveState() ??
                    bridge.observe(
                      "position,journal,clock,tactics,world_interaction,terrainMap,localNav,map,actors,objects,menu,ask,shop,tavern,temple,vault,training,fight",
                    ).observation ??
                    curObs;
                }
              }
              const pos = curObs?.position ?? curObs?.journal?.location ?? null;
              const tileKey =
                pos && typeof pos.x === "number" && typeof pos.y === "number" ? `${pos.x},${pos.y}` : "?,?";
              visitedTiles.add(tileKey);

              // Track rolling rounded movement cells for oscillation detection (reset on combat/area change/non-move actions)
              const curAreaTag = String(curObs?.position?.area ?? curObs?.journal?.location?.area ?? lastArea ?? "");
              if (curObs?.screen === "combat" || (lastMoveArea && curAreaTag && curAreaTag !== lastMoveArea)) {
                recentMoveTiles.length = 0;
              }
              lastMoveArea = curAreaTag;
              if (
                curObs?.screen !== "combat" &&
                pos &&
                typeof pos.x === "number" &&
                typeof pos.y === "number" &&
                (iter === 0 || lastActionWasMovement)
              ) {
                const roundedCell = `${curAreaTag}@${Math.round(pos.x)},${Math.round(pos.y)}`;
                if (recentMoveTiles.length === 0 || recentMoveTiles[recentMoveTiles.length - 1] !== roundedCell) {
                  recentMoveTiles.push(roundedCell);
                  if (recentMoveTiles.length > 12) recentMoveTiles.shift();
                }
              }
              lastActionWasMovement = false;

              // 1) Hard deterministic safety / stop_on guards
              const interrupted = Boolean(interruptFile && startInterruptStamp && readInterruptStamp() !== startInterruptStamp);
              const guard = evaluateDelegateGuard({
                obs: curObs,
                journal: curObs?.journal,
                initialArea: initialArea || null,
                stopOn: stopOnSet,
                lowHpPct,
                stepsExecuted: stepsTaken,
                maxSteps,
                consecutiveRefusals,
                maxConsecutiveRefusals: 3,
                interrupted,
                lastHazardDamage,
                recentMoveTiles,
              });
              if (guard.triggered) {
                if (guard.reason === "oscillation") {
                  console.error(`[porter] step=${stepsTaken} OSCILLATION -> escalate (${guard.detail})`);
                  appendPorterLog({
                    head: "guard",
                    source: "guard",
                    reason: "oscillation",
                    screen: curObs?.screen,
                    area: curObs?.position?.area ?? lastArea,
                    recentMoveTiles: [...recentMoveTiles],
                    result: guard.detail || guard.reason,
                  });
                }
                const guardMode =
                  guard.reason === "low_hp"
                    ? "escalate_low_hp"
                    : guard.reason === "npc_dialogue" || guard.reason === "menu"
                      ? "escalate_dialogue_or_menu"
                      : guard.reason === "area_transition" || guard.reason === "ended"
                        ? "escalate_area_or_end"
                        : null;
                if (guardMode) {
                  const gPinned = formatPinnedLiveState(curObs, curObs?.journal, planState) || "";
                  const gState = buildPorterStateText(
                    directive,
                    gPinned,
                    recentHistory,
                    stepsTaken,
                    maxSteps,
                    stopOnList,
                    lowHpPct,
                  );
                  appendPorterLog({
                    head: "decision_mode",
                    source: "guard",
                    screen: curObs?.screen,
                    area: curObs?.position?.area ?? lastArea,
                    state: gState,
                    instructions: PORTER_MODE_INSTRUCTIONS,
                    criteria: buildPorterModeCriteria(stepsTaken > 0),
                    choice: guardMode,
                    confidence: 1.0,
                    probs: { [guardMode]: 1.0 },
                    accepted: true,
                    result: guard.detail || guard.reason,
                  });
                }
                porterResult = makePorterResult(
                  guard.reason === "ended" ? "done" : "escalated",
                  guard.reason || "guard_triggered",
                  guard.detail || `Escalated on ${guard.reason}.`,
                  curObs,
                  true,
                );
                break;
              }

              const pinned = formatPinnedLiveState(curObs, curObs?.journal, planState) || "";
              const stateText = buildPorterStateText(
                directive,
                pinned,
                recentHistory,
                stepsTaken,
                maxSteps,
                stopOnList,
                lowHpPct,
              );

              // 2) After at least 1 step, ask Porter's decision_mode head whether we are done or should escalate
              if (stepsTaken > 0) {
                const modeCriteria = buildPorterModeCriteria(true);
                const modeDec = await callPorterDecide(
                  stateText,
                  "decision_mode",
                  PORTER_MODE_INSTRUCTIONS,
                  modeCriteria,
                );
                totalPorterMs += modeDec.latency_ms;
                porterDecisions += 1;
                appendPorterLog({
                  head: "decision_mode",
                  source: "porter",
                  screen: curObs?.screen,
                  area: curObs?.position?.area ?? lastArea,
                  state: stateText,
                  instructions: PORTER_MODE_INSTRUCTIONS,
                  criteria: modeCriteria,
                  choice: modeDec.choice,
                  confidence: modeDec.confidence,
                  probs: modeDec.probs,
                  accepted: true,
                });

                if (modeDec.choice !== "continue" && modeDec.confidence >= 0.62) {
                  console.error(
                    `[porter] step=${stepsTaken} mode=${modeDec.choice} (p=${modeDec.confidence.toFixed(2)}, ${modeDec.latency_ms}ms)`,
                  );
                  if (modeDec.choice === "done") {
                    porterResult = makePorterResult(
                      "done",
                      "completed",
                      `Porter completed directive (mode=done, p=${modeDec.confidence.toFixed(2)}).`,
                      curObs,
                    );
                  } else {
                    const escReason = modeDec.choice.replace(/^escalate_/, "");
                    porterResult = makePorterResult(
                      "escalated",
                      escReason,
                      `Porter escalated (${modeDec.choice}, p=${modeDec.confidence.toFixed(2)}).`,
                      curObs,
                    );
                  }
                  break;
                }
              }

              // 3) Enumerate strictly legal, wall-masked candidates for current screen
              const isCombat = curObs?.screen === "combat";
              const combatTurnKey = isCombat
                ? `${curObs?.fight?.round ?? "?"}:${curObs?.fight?.decision?.actorId || curObs?.fight?.activeActorId || "?"}`
                : "";
              const excludedCombatIds = isCombat
                ? new Set<string>([...usedBuffIds, ...(refusedCombatTurnIds.get(combatTurnKey) ?? [])])
                : undefined;
              const poseKey = `${tileKey}:${Math.round(Number(pos?.yaw ?? 0))}`;
              const candidates: PorterCandidate[] = isCombat
                ? buildPorterCombatCandidates(curObs, excludedCombatIds)
                : buildPorterPlayCandidates(
                    curObs,
                    visitedTiles,
                    searchedTiles,
                    blockedDirsByTile,
                    stopOnList,
                    refusedPlayCmdsByPose.get(poseKey),
                  );

              if (candidates.length === 0) {
                porterResult = makePorterResult(
                  "escalated",
                  "no_legal_actions",
                  "No legal tactical candidates available in current state; escalating to Strategist.",
                  curObs,
                );
                break;
              }

              let chosen = candidates[0];
              let chosenConf = 1.0;
              let chosenMs = 0;
              let chosenProbs: Record<string, number> = { [chosen.id]: 1.0 };
              let chosenCrit: Record<string, string> = {};
              let chosenInstructions = "";
              for (const c of candidates) chosenCrit[c.id] = c.description;
              if (candidates.length > 1) {
                const crit: Record<string, string> = chosenCrit;
                const hasVisibleTacticalHostile =
                  !isCombat &&
                  Array.isArray(curObs?.slices?.tactics?.bodies) &&
                  curObs.slices?.tactics.bodies.some((b: any) => b && !b.party && !b.defeated && b.hostile && b.inSight !== false);
                chosenInstructions = isCombat
                  ? "Choose the best legal combat action right now to win efficiently and keep party safe."
                  : hasVisibleTacticalHostile
                    ? "Choose the best legal tactical action right now: attack/shoot visible hostiles, dodge incoming projectiles/windups, interact with doors/pickups, or advance toward unexplored frontiers."
                    : "Choose the best legal exploration/tactical action right now to advance the Active Goal (prefer UNEXPLORED FOG or unvisited tiles over backtracking).";
                const actDec = await callPorterDecide(
                  stateText,
                  isCombat ? "combat_action" : "play_action",
                  chosenInstructions,
                  crit,
                );
                totalPorterMs += actDec.latency_ms;
                porterDecisions += 1;
                chosenConf = actDec.confidence;
                chosenMs = actDec.latency_ms;
                chosenProbs = actDec.probs;
                const found = candidates.find((c) => c.id === actDec.choice);
                if (found) chosen = found;

                // Confidence-based uncertainty escalation (scaled by candidate count so multi-target
                // combat lists don't false-escalate when probability splits across equivalent targets).
                const effectiveMinConf = Math.min(porterMinConf, Math.max(0.16, 1.8 / candidates.length));
                if (stepsTaken > 0 && chosenConf < effectiveMinConf) {
                  console.error(
                    `[porter] step=${stepsTaken} LOW_CONF best=${chosen.id} (p=${chosenConf.toFixed(2)} < ${effectiveMinConf.toFixed(2)}, N=${candidates.length}) -> escalate`,
                  );
                  porterResult = makePorterResult(
                    "escalated",
                    "low_confidence",
                    `Porter confidence (${chosenConf.toFixed(2)}) fell below threshold (${effectiveMinConf.toFixed(2)} for ${candidates.length} choices) — escalating before executing '${chosen.id}'.`,
                    curObs,
                  );
                  break;
                }
              }

              // 4) Execute the chosen legal action directly via live bridge
              let accepted = false;
              let resultLine = "";
              lastHazardDamage = false;
              if (chosen.exec.kind === "play") {
                const cmd = chosen.exec.command;
                const res = bridge.play(cmd);
                if (!res.ok) {
                  accepted = false;
                  resultLine = (res.error || res.output || "play failed").trim().split("\n")[0].slice(0, 140);
                } else {
                  const parsed = parsePlayOutput(res.output);
                  accepted = !parsed.refused;
                  lastHazardDamage = Boolean(parsed.hazardDamage);
                  if (parsed.area !== null) lastArea = parsed.area;
                  if (parsed.screen !== "other") lastScreen = parsed.screen;
                  const linesOut = res.output
                    .trim()
                    .split("\n")
                    .map((s: string) => s.trim())
                    .filter(Boolean);
                  const cantLine = linesOut.find((s: string) => /^can'?t[:\s]|^refused[:\s]/i.test(s));
                  resultLine = (cantLine || linesOut[0] || "").slice(0, 160);
                }
                console.error(
                  `[porter] step=${stepsTaken + 1} play("${cmd}") p=${chosenConf.toFixed(2)} ${chosenMs}ms -> ${accepted ? "ok" : "REFUSED"} ${resultLine.slice(0, 100)}`,
                );
                if (cmd === "search") searchedTiles.add(tileKey);
                if (!accepted) {
                  consecutiveRefusals += 1;
                  if (isCombat && combatTurnKey) {
                    let rsetCombat = refusedCombatTurnIds.get(combatTurnKey);
                    if (!rsetCombat) {
                      rsetCombat = new Set<string>();
                      refusedCombatTurnIds.set(combatTurnKey, rsetCombat);
                    }
                    rsetCombat.add(chosen.id);
                  }
                  const bumpSource = res.ok ? res.output : (res.error || res.output);
                  let rset = refusedPlayCmdsByPose.get(poseKey);
                  if (!rset) {
                    rset = new Set<string>();
                    refusedPlayCmdsByPose.set(poseKey, rset);
                  }
                  rset.add(cmd.trim().toLowerCase());
                  if (["north", "south", "east", "west"].includes(cmd) && isWallBumpText(bumpSource, cmd)) {
                    let bset = blockedDirsByTile.get(tileKey);
                    if (!bset) {
                      bset = new Set<string>();
                      blockedDirsByTile.set(tileKey, bset);
                    }
                    bset.add(cmd);
                    // Don't burn a step on a discovered ASCII wall; retry immediately with updated wall mask
                    recentHistory.push(`Prev Action: ${cmd} | Blocked: ${resultLine}`);
                    continue;
                  }
                } else {
                  consecutiveRefusals = 0;
                  stepsTaken += 1;
                  observedActions.push(cmd);
                  if (isMovementOnlyCommand(cmd)) {
                    lastActionWasMovement = true;
                  } else {
                    recentMoveTiles.length = 0;
                    lastActionWasMovement = false;
                  }
                }
                recentHistory.push(`Prev Action: ${cmd}`);
                if (resultLine) recentHistory.push(`Prev Result: ${resultLine}`);
                if (candidates.length > 1) {
                  appendPorterLog({
                    head: isCombat ? "combat_action" : "play_action",
                    source: "porter",
                    screen: curObs?.screen,
                    area: curObs?.position?.area ?? lastArea,
                    state: stateText,
                    instructions: chosenInstructions,
                    criteria: chosenCrit,
                    choice: chosen.id,
                    confidence: chosenConf,
                    probs: chosenProbs,
                    command: cmd,
                    accepted,
                    result: resultLine,
                  });
                }
              } else if (chosen.exec.kind === "act") {
                const res = bridge.act(chosen.exec.payload);
                accepted = res.ok && res.result?.accepted !== false;
                const rawActOut = res.error || (res.result ? JSON.stringify(res.result) : "");
                resultLine = rawActOut.trim().slice(0, 140);
                console.error(
                  `[porter] step=${stepsTaken + 1} act(${chosen.id}) p=${chosenConf.toFixed(2)} ${chosenMs}ms -> ${accepted ? "ok" : "REFUSED"}`,
                );
                if (accepted) {
                  consecutiveRefusals = 0;
                  stepsTaken += 1;
                  observedActions.push(chosen.id);
                  if (/\b(bless|shield|aid|ward|protect)\b/i.test(chosen.id)) {
                    usedBuffIds.add(chosen.id);
                  }
                } else {
                  consecutiveRefusals += 1;
                  if (combatTurnKey && chosen.id !== "end_turn") {
                    let rset = refusedCombatTurnIds.get(combatTurnKey);
                    if (!rset) {
                      rset = new Set<string>();
                      refusedCombatTurnIds.set(combatTurnKey, rset);
                    }
                    rset.add(chosen.id);
                    recentHistory.push(`Prev Action: ${chosen.description} | Refused: ${resultLine}`);
                    continue;
                  }
                }
                recentHistory.push(`Prev Action: ${chosen.description}`);
                if (resultLine) recentHistory.push(`Prev Result: ${resultLine}`);
                if (candidates.length > 1) {
                  appendPorterLog({
                    head: isCombat ? "combat_action" : "play_action",
                    source: "porter",
                    screen: curObs?.screen,
                    area: curObs?.position?.area ?? lastArea,
                    state: stateText,
                    instructions: chosenInstructions,
                    criteria: chosenCrit,
                    choice: chosen.id,
                    confidence: chosenConf,
                    probs: chosenProbs,
                    command: JSON.stringify(chosen.exec.payload),
                    accepted,
                    result: resultLine,
                  });
                }
              }
            }
          } catch (err: any) {
            porterResult = makePorterResult(
              "error",
              "porter_error",
              `Porter execution error: ${err?.message || String(err)}`,
              curObs,
            );
          }

          if (!porterResult) {
            porterResult = makePorterResult(
              "escalated",
              "step_limit",
              `Reached Porter iteration ceiling (${stepsTaken}/${maxSteps}).`,
              curObs,
            );
          }

          refreshPinnedLiveState();
          const reportText = formatDelegateReport(porterResult);
          appendTraceStep(traceBefore, {
            toolName: "tales_delegate",
            toolArgs: { directive, max_steps: maxSteps, stop_on: stopOnList, low_hp_pct: lowHpPct, backend: "porter" },
            mutatesGame: false,
            commands: [],
            accepted: porterResult.status !== "error",
            refusedCount: 0,
            wallBump: false,
            outcomeDelta: reportText,
            escalationLabel: porterResult.status === "done" ? "delegate_done" : porterResult.reason,
          });
          return {
            content: [{ type: "text", text: reportText }],
            details: porterResult,
          };
        }

        const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "tales-delegate-"));
        const resultFile = path.join(tmpDir, "result.json");
        const timeoutMs = Math.max(
          15000,
          Number.isFinite(Number(process.env.TALES_DELEGATE_TIMEOUT_MS))
            ? Math.floor(Number(process.env.TALES_DELEGATE_TIMEOUT_MS))
            : 180000,
        );

        const delegateTools = [
          "tales_play",
          "tales_move_steps",
          "tales_walk_to",
          "tales_act",
          "tales_journal",
          "delegate_finish",
        ];

        const childEnv: Record<string, string> = {
          ...(process.env as Record<string, string>),
          TALES_HARNESS_DELEGATE_MODE: "1",
          TALES_HARNESS_PIN_STATE: "1",
          TALES_HARNESS_PRUNE_OBSERVE: "1",
          TALES_HARNESS_SEMANTIC_COMPACT: "0",
          TALES_DELEGATE_MODEL: "",
          TALES_DELEGATE_MAX_STEPS: String(maxSteps),
          TALES_DELEGATE_LOW_HP_PCT: String(lowHpPct),
          TALES_DELEGATE_STOP_ON: stopOnList.length > 0 ? stopOnList.join(",") : "none",
          TALES_DELEGATE_MAX_REFUSALS: "3",
          TALES_DELEGATE_RESULT_FILE: resultFile,
          TALES_DELEGATE_INITIAL_AREA: initialArea,
          TALES_DELEGATE_INTERRUPT_STAMP: startInterruptStamp,
          TALES_DELEGATE_DIRECTIVE: directive,
          ...(traceFile ? { TALES_HARNESS_TRACE_FILE: traceFile } : {}),
        };

        const lowHpPromptClause =
          stopOnList.includes("low_hp") && lowHpPct > 0 ? `low party HP <= ${lowHpPct}%, ` : "";
        const delegateSystemPrompt =
          "You are a fast tactical play delegate in a live Rusty Tales RPG. " +
          "Given the Active Goal and [LIVE GAME STATE], call ONE tool each turn to advance the directive cleanly. " +
          "Use `tales_walk_to` on revealed tiles, `tales_move_steps` to explore into fog, `tales_play` or `tales_act` " +
          "for interactions and combat actions, and `delegate_finish(status=\"done\")` as soon as the directive is fulfilled. " +
          "Call `delegate_finish(status=\"escalate\", reason=..., summary=...)` immediately on hard boundaries " +
          `(${lowHpPromptClause}open NPC dialogue, decision menus, area transitions, hazard damage, or campaign end).`;

        const childArgs = [
          "--mode",
          "rpc",
          "--no-session",
          "--no-mcp",
          "--no-prompt-templates",
          "--system-prompt",
          delegateSystemPrompt,
          "-e",
          THIS_HARNESS_PATH,
          "--tools",
          delegateTools.join(","),
          "--model",
          delegateModel,
        ];

        const taskPrompt = buildDelegateTaskPrompt(directive, maxSteps, stopOnList, lowHpPct);

        const readResultFile = (): DelegateResult | null => {
          try {
            if (!fs.existsSync(resultFile)) return null;
            return JSON.parse(fs.readFileSync(resultFile, "utf8")) as DelegateResult;
          } catch {
            return null;
          }
        };

        let result: DelegateResult | null = null;
        let lastDelegateText = "";
        const observedToolCalls: string[] = [];

        try {
          result = await new Promise<DelegateResult>((resolve) => {
            const child = spawn("pi", childArgs, {
              cwd: os.tmpdir(),
              env: childEnv,
              stdio: ["pipe", "pipe", "pipe"],
            });

            let settled = false;
            let reqId = 0;
            const sendRpc = (payload: Record<string, unknown>) => {
              if (!child.stdin || child.killed) return;
              try {
                child.stdin.write(JSON.stringify({ id: `d_${++reqId}`, ...payload }) + "\n", "utf8");
              } catch {
                // ignore
              }
            };

            const finish = (res: DelegateResult) => {
              if (settled) return;
              settled = true;
              clearTimeout(timeoutTimer);
              clearInterval(interruptTimer);
              sendRpc({ type: "abort" });
              try {
                child.stdin?.end();
              } catch {
                // ignore
              }
              setTimeout(() => {
                if (!child.killed) {
                  try {
                    child.kill("SIGTERM");
                  } catch {
                    // ignore
                  }
                }
              }, 400);
              resolve(res);
            };

            const buildFallback = (status: "done" | "escalated" | "error", reason: string, summary: string, guardTriggered = false): DelegateResult => {
              const afterObs = refreshPinnedLiveState();
              const pos = afterObs?.position ?? afterObs?.journal?.location ?? null;
              const rawA = pos?.area ?? lastArea ?? null;
              const area = typeof rawA === "string" && rawA.includes(":") ? rawA.slice(rawA.indexOf(":") + 1) : rawA;
              return {
                status,
                reason,
                summary,
                stepsExecuted: observedToolCalls.length,
                maxSteps,
                commands: observedToolCalls,
                finalScreen: typeof afterObs?.screen === "string" ? afterObs.screen : lastScreen ?? "play",
                finalArea: area,
                finalPos: typeof pos?.x === "number" && typeof pos?.y === "number" ? { x: pos.x, y: pos.y } : null,
                lowestHp: extractLowestPartyHpPct(afterObs, afterObs?.journal),
                guardTriggered,
              };
            };

            const timeoutTimer = setTimeout(() => {
              const fromDisk = readResultFile();
              finish(
                fromDisk ??
                  buildFallback(
                    "escalated",
                    "timeout",
                    `Delegate timed out after ${Math.round(timeoutMs / 1000)}s.`,
                    true,
                  ),
              );
            }, timeoutMs);

            const interruptTimer = setInterval(() => {
              if (interruptFile && readInterruptStamp() !== startInterruptStamp) {
                const fromDisk = readResultFile();
                finish(
                  fromDisk ??
                    buildFallback(
                      "escalated",
                      "human_interrupt",
                      "Human table chat interrupt received during delegation.",
                      true,
                    ),
                );
              }
            }, 250);

            child.on("error", (err) => {
              finish(buildFallback("error", "spawn_error", `Failed to spawn delegate pi: ${err.message}`));
            });

            child.on("exit", (code, signal) => {
              const fromDisk = readResultFile();
              if (fromDisk) {
                finish(fromDisk);
              } else {
                finish(
                  buildFallback(
                    "escalated",
                    "delegate_exited",
                    lastDelegateText || `Delegate exited early (code=${code}, signal=${signal}).`,
                  ),
                );
              }
            });

            let promptSent = false;
            const stderrLines: string[] = [];
            const rlErr = readline.createInterface({ input: child.stderr! });
            rlErr.on("line", (line) => {
              const trimmed = line.trim();
              if (trimmed) {
                stderrLines.push(trimmed);
                if (stderrLines.length > 20) stderrLines.shift();
              }
            });

            const rlOut = readline.createInterface({ input: child.stdout! });
            rlOut.on("line", (line) => {
              const trimmed = line.trim();
              if (!trimmed) return;
              let msg: any;
              try {
                msg = JSON.parse(trimmed);
              } catch {
                return;
              }

              if (msg.type === "response" && !promptSent && msg.id === "d_1") {
                if (!msg.success) {
                  finish(buildFallback("error", "rpc_init_failed", msg.error || "Delegate RPC get_state failed."));
                  return;
                }
                promptSent = true;
                sendRpc({ type: "prompt", message: taskPrompt });
                return;
              }

              if (msg.type === "response" && msg.command === "prompt" && !msg.success) {
                finish(buildFallback("error", "rpc_prompt_failed", msg.error || "Delegate prompt failed."));
                return;
              }

              if (msg.type === "tool_execution_start") {
                const name = String(msg.toolName || "?");
                const brief = msg.args ? JSON.stringify(msg.args).slice(0, 100) : "";
                console.error(`[delegate:${delegateModel}] ${name}(${brief})`);
                if (name !== "delegate_finish" && name !== "tales_journal") {
                  observedToolCalls.push(`${name}(${brief})`);
                }
              }

              if (msg.type === "message_end" && msg.message?.role === "assistant") {
                const content = msg.message.content;
                if (typeof content === "string" && content.trim()) {
                  lastDelegateText = content.trim();
                } else if (Array.isArray(content)) {
                  const text = content
                    .filter((p: any) => p?.type === "text" && typeof p.text === "string")
                    .map((p: any) => p.text)
                    .join("\n")
                    .trim();
                  if (text) lastDelegateText = text;
                }
              }

              if (msg.type === "tool_execution_end" || msg.type === "turn_end") {
                const fromDisk = readResultFile();
                if (fromDisk) {
                  finish(fromDisk);
                  return;
                }
              }

              if (msg.type === "agent_settled" || msg.type === "agent_end") {
                const fromDisk = readResultFile();
                if (fromDisk) {
                  finish(fromDisk);
                } else {
                  finish(
                    buildFallback(
                      "escalated",
                      "delegate_stopped",
                      lastDelegateText ||
                        (stderrLines.length > 0
                          ? `Delegate stopped without delegate_finish (stderr: ${stderrLines.slice(-3).join(" | ")})`
                          : "Delegate stopped without calling delegate_finish."),
                    ),
                  );
                }
              }
            });

            // Handshake with get_state so extension tools are guaranteed registered before prompting.
            sendRpc({ type: "get_state" });
          });
        } finally {
          try {
            fs.rmSync(tmpDir, { recursive: true, force: true });
          } catch {
            // ignore
          }
        }

        // Refresh strategist's pinned [LIVE GAME STATE] after the delegate hands control back.
        refreshPinnedLiveState();
        const reportText = formatDelegateReport(result);
        appendTraceStep(traceBefore, {
          toolName: "tales_delegate",
          toolArgs: { directive, max_steps: maxSteps, stop_on: stopOnList, low_hp_pct: lowHpPct },
          mutatesGame: false,
          commands: [],
          accepted: result.status !== "error",
          refusedCount: 0,
          wallBump: false,
          outcomeDelta: reportText,
          escalationLabel: result.status === "done" ? "delegate_done" : result.reason,
        });
        return {
          content: [{ type: "text", text: withAppendedLiveState(reportText) }],
          details: result,
        };
      },
    });
  }

  // Register instant handoff compaction + length-recovery + Slice 2 stale-observe pruning & semantic boundaries.
  if (!delegateMode) {
    registerPlaytestCompact(pi, {
      useHarnessTools: true,
      collectContextEdits: pruneObserveEnabled
        ? (event) => planStaleObservePrunes(event?.context?.contextEntries ?? [], keepLatestObserve)
        : undefined,
      consumeSemanticBoundary: () => {
        const current = pendingBoundary;
        pendingBoundary = null;
        return current;
      },
    });
  }
}
