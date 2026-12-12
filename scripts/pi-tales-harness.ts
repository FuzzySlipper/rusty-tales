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

import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { type ExtensionAPI } from "@earendil-works/pi-coding-agent";
import { Type } from "typebox";
import { registerPlaytestCompact } from "./pi-playtest-compact.ts";
import {
  MAX_MOVE_STEPS,
  type ParsedPlayOutput,
  type PlanState,
  type SemanticBoundary,
  type StateFingerprint,
  applyPlanAction,
  buildStateFingerprint,
  detectSemanticBoundary,
  formatAreaTransitionContext,
  formatInReachSummary,
  formatJournalSummary,
  formatPinnedLiveState,
  formatPlanSummary,
  injectPinnedStateIntoMessages,
  isDisallowedCheatCommand,
  normalizeMoveDirection,
  parsePlayOutput,
  planStaleObservePrunes,
  runMoveStepLoop,
} from "./pi-tales-core.ts";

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

      const prevArea = lastArea;
      const prevScreen = lastScreen;
      const startInterruptStamp = readInterruptStamp();
      const outcome = runMoveStepLoop(
        normalized,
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
      if (!params.payload || typeof params.payload !== "object" || Array.isArray(params.payload)) {
        return {
          isError: true,
          content: [{ type: "text", text: "Provide a JSON object payload with an `action` field." }],
          details: { ok: false },
        };
      }
      const res = bridge.act(params.payload);
      if (!res.ok) {
        return {
          isError: true,
          content: [{ type: "text", text: res.error || "tales live act failed." }],
          details: { ok: false },
        };
      }
      if (typeof res.result?.screen === "string") {
        lastScreen = res.result.screen;
      }
      if (pinStateEnabled) {
        refreshPinnedLiveState();
      }
      return {
        content: [{ type: "text", text: JSON.stringify(res.result, null, 2) }],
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

  // Register instant handoff compaction + length-recovery + Slice 2 stale-observe pruning & semantic boundaries.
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
