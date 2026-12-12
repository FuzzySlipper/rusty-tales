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
import { registerPlaytestCompact } from "./pi-playtest-compact.ts";
import {
  DEFAULT_DELEGATE_STOP_ON,
  MAX_MOVE_STEPS,
  type DelegateResult,
  type ParsedPlayOutput,
  type PlanState,
  type SemanticBoundary,
  type StateFingerprint,
  applyPlanAction,
  buildDelegateTaskPrompt,
  buildStateFingerprint,
  detectSemanticBoundary,
  evaluateDelegateGuard,
  extractLowestPartyHpPct,
  formatAreaTransitionContext,
  formatDelegateReport,
  formatInReachSummary,
  formatJournalSummary,
  formatPinnedLiveState,
  formatPlanSummary,
  injectPinnedStateIntoMessages,
  isDisallowedCheatCommand,
  normalizeMoveDirection,
  parsePlayOutput,
  planFogSafePath,
  planStaleObservePrunes,
  runMoveStepLoop,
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

  function execTales(args: string[], stdin?: string): TalesExecResult {
    try {
      const stdout = execFileSync(talesBin, args, {
        encoding: "utf8",
        input: stdin,
        timeout: 30000,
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
      const stderr = typeof err?.stderr === "string" ? err.stderr : String(err?.message || err);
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
      const errText = res.json?.message || res.stderr.trim() || res.stdout.trim() || `tales live play failed (${res.exitCode})`;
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
      const errText = res.json?.message || res.stderr.trim() || res.stdout.trim() || `tales live observe failed (${res.exitCode})`;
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
      const errText = res.json?.message || res.stderr.trim() || res.stdout.trim() || `tales live act failed (${res.exitCode})`;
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
      const errText = res.json?.message || res.stderr.trim() || res.stdout.trim() || `tales say failed (${res.exitCode})`;
      return { ok: false, output: errText, error: errText };
    }
    const output = typeof res.json?.output === "string"
      ? res.json.output
      : res.json
        ? JSON.stringify(res.json)
        : res.stdout.trim();
    return { ok: true, output };
  }

  return { play, observe, act, notes, say, instance, seat, notesSession };
}

export default function talesHarness(pi: ExtensionAPI): void {
  const bridge = createTalesBridge();
  const pinStateEnabled = process.env.TALES_HARNESS_PIN_STATE !== "0";
  const pruneObserveEnabled = process.env.TALES_HARNESS_PRUNE_OBSERVE !== "0";
  const planFile = (process.env.TALES_HARNESS_PLAN_FILE || "").trim();
  const interruptFile = (process.env.TALES_HARNESS_INTERRUPT_FILE || "").trim();
  const delegateModel = (process.env.TALES_DELEGATE_MODEL || "").trim();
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
  ): string | null {
    if (!delegateMode || delegateFinished) return null;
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
      return `[HARNESS GUARD TRIGGERED: ${guard.reason} — ${guard.detail || "returning control to strategist"}. Stop immediately.]`;
    }
    return null;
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
        : "position,journal,terrainMap,map,actors,objects,menu,ask,shop,tavern,temple,vault,training,fight";
    const res = bridge.observe(sections);
    if (!res.ok || !res.observation) return null;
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
        for (const service of ["shop", "tavern", "temple", "vault", "training"] as const) {
          if (obs[service]) {
            extra.push(`Active ${service}: ${JSON.stringify(obs[service])}`);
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
      const areaObs = bridge.observe("position,terrainMap,map,actors,objects,menu,ask");
      if (areaObs.ok && areaObs.observation) {
        updateTrackedState(areaObs.observation);
        extra.push(...formatAreaTransitionContext(areaObs.observation));
        extra.push(...formatInReachSummary(areaObs.observation));
      }
      return extra;
    }

    if (!parsed.refused && parsed.screen === "play") {
      const quickObs = bridge.observe("position,objects,actors,shop,tavern,temple,vault,training");
      if (quickObs.ok && quickObs.observation) {
        updateTrackedState(quickObs.observation);
        extra.push(...formatInReachSummary(quickObs.observation));
      }
    }

    return extra;
  }

  if (pinStateEnabled) {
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
      const res = bridge.play(command);
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live play failed." }],
          details: { accepted: false },
        };
      }

      const parsed = parsePlayOutput(res.output);
      if (parsed.area !== null) lastArea = parsed.area;
      if (parsed.screen !== "other") lastScreen = parsed.screen;

      const delta = buildPostActionDelta(parsed, prevArea, prevScreen);
      const guardNotice = recordDelegateStep(1, !parsed.refused, [command], parsed.hazardDamage);
      if (guardNotice) delta.push(guardNotice);
      const text = delta.length > 0 ? `${res.output}\n\n${delta.join("\n")}` : res.output;
      return {
        content: [{ type: "text", text }],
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

      const guardNotice = recordDelegateStep(
        Math.max(1, outcome.attempted),
        outcome.stoppedReason !== "refused",
        outcome.steps.map((s) => s.direction),
        outcome.stoppedReason === "hazard_damage" || Boolean(outcome.lastParsed?.hazardDamage),
      );
      if (guardNotice) {
        lines.push("");
        lines.push(guardNotice);
      }

      return {
        content: [{ type: "text", text: lines.join("\n") }],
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

      const maxPathSteps = delegateMode ? Math.max(1, delegateMaxSteps - delegateSteps) : 64;
      const planned = planFogSafePath(obs.terrainMap, obs.actors, targetX, targetY, {
        adjacent,
        allowHazards,
        maxSteps: maxPathSteps,
      });

      if (!planned.ok) {
        const guardNotice = recordDelegateStep(0, false, [], false);
        const msg = guardNotice ? `${planned.error}\n\n${guardNotice}` : planned.error || "No fog-safe path found.";
        return {
          isError: true,
          content: [{ type: "text", text: msg }],
          details: { ok: false, reason: planned.reason },
        };
      }

      if (planned.directions.length === 0) {
        const pos = planned.targetReached ?? { x: targetX, y: targetY };
        return {
          content: [
            {
              type: "text",
              text: `Already ${adjacent ? "adjacent to" : "at"} [${targetX}, ${targetY}] (party at [${pos.x}, ${pos.y}], 0 steps needed).`,
            },
          ],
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

      const guardNotice = recordDelegateStep(
        Math.max(1, outcome.attempted),
        outcome.stoppedReason !== "refused",
        outcome.steps.map((s) => s.direction),
        outcome.stoppedReason === "hazard_damage" || Boolean(outcome.lastParsed?.hazardDamage),
      );
      if (guardNotice) {
        lines.push("");
        lines.push(guardNotice);
      }

      return {
        content: [{ type: "text", text: lines.join("\n") }],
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
      "Read live game state from `tales live observe`. Omit `sections` for the default compact `summary` " +
      "(screen, position, terrainMap, actors, objects, hud, party, menu/ask/shop, recent log, compact fight), " +
      "or pass comma-separated sections such as `terrainMap,actors,objects`, `position,objects`, `packs`, `recipes`, `fight`, `journal`, or `all`.",
    parameters: Type.Object({
      sections: Type.Optional(
        Type.String({
          description:
            "Optional comma-separated section keys (default: `summary`). Examples: `terrainMap,actors,objects`, `packs`, `fight`, `journal`.",
        }),
      ),
    }),
    async execute(_toolCallId, params) {
      const res = bridge.observe(params.sections);
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live observe failed." }],
          details: { ok: false },
        };
      }
      updateTrackedState(res.observation);
      return {
        content: [{ type: "text", text: JSON.stringify(res.observation, null, 2) }],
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
        content: [{ type: "text", text: formatJournalSummary(journal) }],
        details: { ok: true, ended: Boolean(journal?.location?.ended) },
      };
    },
  });

  pi.registerTool({
    name: "tales_act",
    label: "Dispatch structured tales.command.v1 action",
    description:
      "Dispatch a structured `tales.command.v1` JSON payload via `tales live act` (e.g. " +
      "`{\"action\":\"combat-action\",\"actor\":\"side-1-member-1\",\"choice\":\"...\",\"targets\":[\"side-2-member-1\"]}`, " +
      "`{\"action\":\"combat-end-turn\",\"actor\":\"side-1-member-1\"}`, `{\"action\":\"continue\"}`).",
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
      const res = bridge.act(params.payload);
      if (!res.ok) {
        const guardNotice = recordDelegateStep(1, false, [`act:${String(params.payload.action || "?")}`], false);
        const errMsg = guardNotice ? `${res.error || "tales live act failed."}\n\n${guardNotice}` : res.error || "tales live act failed.";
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
      const guardNotice = recordDelegateStep(1, accepted, [`act:${String(params.payload.action || "?")}`], false);
      const out = JSON.stringify(res.result, null, 2);
      return {
        content: [{ type: "text", text: guardNotice ? `${out}\n\n${guardNotice}` : out }],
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
      return {
        content: [{ type: "text", text: formatPlanSummary(planState) }],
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
      const res = bridge.say(msg);
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales_say failed." }],
          details: { ok: false },
        };
      }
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
        return {
          content: [{ type: "text", text: `Delegation closed (${status}: ${reason}). Stop issuing tool calls.` }],
          details: result,
        };
      },
    });
  }

  if (!delegateMode && delegateModel) {
    pi.registerTool({
      name: "tales_delegate",
      label: "Delegate bounded slice to fast tactical model",
      description:
        `Delegate a bounded tactical sub-goal (exploring a corridor, walking & clearing a routine fight, scanning an area) ` +
        `to the fast local delegate model (\`${delegateModel}\`). The delegate runs with a strict step budget and automatic ` +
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
        const rawArea = beforeObs?.position?.area ?? beforeObs?.journal?.location?.area ?? lastArea ?? "";
        const initialArea = typeof rawArea === "string" && rawArea.includes(":")
          ? rawArea.slice(rawArea.indexOf(":") + 1)
          : String(rawArea || "");
        const startInterruptStamp = readInterruptStamp();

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
        };

        const childArgs = [
          "--mode",
          "rpc",
          "--no-session",
          "--no-mcp",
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
        return {
          content: [{ type: "text", text: reportText }],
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
