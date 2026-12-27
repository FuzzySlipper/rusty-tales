#!/usr/bin/env node
/**
 * Embedded Pi agent runner for Rusty Tales (Slice 3 — #11621).
 *
 * Drives a persistent `pi --mode rpc` session loaded with `scripts/pi-tales-harness.ts`
 * (typed CLI-backed `tales_*` tools, pinned `[LIVE GAME STATE]`, stale-observe pruning,
 * semantic-boundary compaction, `tales_plan` todo tracker, and `tales_say` table chat)
 * over `tales live watch` push wakes.
 *
 * Two modes:
 *   1. Co-op / Sherpa companion (`--seat <name> [--chars 2] [--lead]`):
 *      Joins a live `PartyTable` seat, idles at 0 LLM tokens between `tales live watch`
 *      push wakes, wakes on human table chat / combat turns / menu votes, interrupts
 *      mid-plan walks + steers Pi when the human chats mid-task, and cleanly runs
 *      `tales live seat leave <name>` on Ctrl-C so the game never softlocks.
 *   2. Solo blind playtest (`--solo`):
 *      One-command autonomous run using the typed `tales_*` toolset (no `bash`) with
 *      live progress output, optional `--interview <path>`, and final token/cost stats.
 *
 * Usage:
 *   node scripts/tales-pi-agent.ts --seat sherpa --chars 2 --lead --instance coop --model deepseek/deepseek-flash
 *   node scripts/tales-pi-agent.ts --solo --instance solo --model deepseek/deepseek-flash \
 *     --goal "Play So You Want to Be a Hero (in a Minor Key) to full completion"
 */

import { type ChildProcess, execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";
import { fileURLToPath } from "node:url";
import {
  type PinStateMode,
  TRACE_SCHEMA_VERSION,
  type TraceHeaderRecord,
  type TraceSummaryRecord,
  type WakeEvent,
  classifyWakeAction,
  detectThinkingSpiral,
  formatWakePrompt,
  resolvePinMode,
} from "./pi-tales-core.ts";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(SCRIPT_DIR, "..");
const HARNESS_EXT_PATH = path.join(SCRIPT_DIR, "pi-tales-harness.ts");

interface RunnerOptions {
  mode: "solo" | "seat";
  seat: string;
  chars: string;
  lead: boolean;
  instance: string;
  origin: string;
  model: string;
  thinking: string;
  delegateModel: string;
  porterUrl: string;
  porterModel: string;
  porterMinConf: string;
  sirUrl: string;
  sirModel: string;
  maxThinkingChars: number;
  maxThinkingSec: number;
  maxSpiralRecoveries: number;
  talesBin: string;
  notesDir: string;
  notesSession: string;
  goal: string;
  promptFile: string;
  interviewPath: string;
  sessionFile: string;
  traceOut: string;
  compactTokens: number;
  hardCompactTokens: number;
  pinState: boolean;
  pinMode: PinStateMode;
  pruneObserve: boolean;
  semanticCompact: boolean;
  vision: boolean;
  quiet: boolean;
}

function defaultTalesBin(): string {
  if (process.env.TALES_PLAYTEST_TALES_BIN) {
    return process.env.TALES_PLAYTEST_TALES_BIN;
  }
  const built = path.join(REPO_ROOT, "src", "RustyTales.Cli", "bin", "Debug", "net10.0", "tales");
  return fs.existsSync(built) ? built : "tales";
}

function printUsage(): void {
  console.error(`Usage:
  node scripts/tales-pi-agent.ts --solo --instance <id> --model <provider/id> [options]
  node scripts/tales-pi-agent.ts --seat <name> [--chars <list>] [--lead] --instance <id> --model <provider/id> [options]

Options:
  --solo                        Run an autonomous solo playthrough (exits when done)
  --seat <name>                 Join PartyTable as a companion/sherpa seat and listen on tales live watch
  --chars <list>                Party member indices to claim (e.g. 2 or 2,3 or none; default: none)
  --lead                        Request party leadership on seat join (Sherpa mode)
  --instance <id>               Target rusty dev --instance name
  --origin <url>                Target live-debug origin URL (alternative to --instance)
  --model <provider/id>         Pi model spec (e.g. deepseek/deepseek-flash, lemonade-24/Qwen4-35B-A3B-GGUF-UD-Q8_K_XL)
  --thinking <level>            Reasoning/thinking effort passed to pi (off, minimal, low, medium, high, xhigh, max)
  --delegate-model <prov/id>    Optional fast local tactical delegate model for \`tales_delegate\` (tiered dual-model routing)
  --porter <speedy|accurate>    Shorthand: enable routed Porter via TALES_HELPERS_URL (default http://192.168.1.10:13310/v1)
  --porter-url <http://...>     Optional Porter decision server URL (or OpenAI/Lemonade base URL when paired with --porter-model)
  --porter-model <model-id>     Optional OpenAI/Helper model ID (e.g. porter-speedy, porter-accurate) for direct GGUF Porter mode
  --porter-min-conf <0..1>      Minimum Porter top-1 confidence before escalating to Strategist (default: 0.38)
  --sir                         Shorthand: enable Sir semantic input fallback on tales_play refusals via TALES_HELPERS_URL
  --sir-url <http://...>        Custom Sir OpenAI/Helper base URL (default: http://192.168.1.10:13310/v1)
  --sir-model <model-id>        Sir model ID (default: sir)
  --max-thinking-chars <n>      Cut runaway thinking turns exceeding <n> chars (default: 14000; 0 disables)
  --max-thinking-sec <n>        Cut runaway thinking turns exceeding <n> seconds (default: 180; 0 disables)
  --max-spiral-recoveries <n>   Max runaway thinking-spiral recoveries per run (default: 12)
  --tales <path>                Path to tales CLI binary (default: built Debug binary or PATH)
  --notes-dir <dir>             Notebook root directory (default: .runtime/notebooks)
  --notes-session <id>          Notebook session slug (default: <instance>[-<seat>])
  --goal <text>                 Campaign goal (solo) or extra companion guidance (seat)
  --prompt-file <path>          Read full initial prompt from a file (solo mode)
  --interview <path>            Required exit interview Markdown path (solo mode)
  --session <path>              Persist Pi session JSONL to this path (default: --no-session)
  --trace-out <path.jsonl>      Write structured Slice 5 training/eval trace JSONL aligned 1:1 with SessionRecorder seqs
  --compact-tokens <n>          Soft compaction threshold (default: 36000)
  --hard-compact-tokens <n>     Hard LLM compaction safety valve (default: 60000)
  --pin-mode <auto|tail|append|off>
                                How to attach [LIVE GAME STATE] (default: auto — uses append for local/hybrid-SSM models to preserve KV cache, tail for cloud)
  --no-pin                      Disable Slice 2 pinned [LIVE GAME STATE] (same as --pin-mode off)
  --no-prune                    Disable Slice 2 stale observe/journal pruning
  --no-semantic                 Disable Slice 2 semantic-boundary compaction nudges
  --vision                      Attach inline PNG bytes on \`tales_screenshot\` calls (for vision-capable models)
  --quiet                       Reduce stderr progress logs
  -h, --help                    Show this help`);
}

function parseCliArgs(argv: string[]): RunnerOptions | null {
  let solo = false;
  let seat = "";
  let chars = "none";
  let lead = false;
  let instance = process.env.TALES_PLAYTEST_INSTANCE || "";
  let origin = process.env.TALES_PLAYTEST_ORIGIN || "";
  let model = process.env.TALES_PI_MODEL || "";
  let thinking = process.env.TALES_PI_THINKING || "";
  let delegateModel = process.env.TALES_DELEGATE_MODEL || "";
  let porterUrl = process.env.TALES_PORTER_URL || "";
  let porterModel = process.env.TALES_PORTER_MODEL || "";
  let porterMinConf = process.env.TALES_PORTER_MIN_CONF || "";
  let sirUrl = process.env.TALES_SIR_URL || "";
  let sirModel = process.env.TALES_SIR_MODEL || "";
  let maxThinkingChars = Number(process.env.TALES_MAX_THINKING_CHARS ?? 14000);
  let maxThinkingSec = Number(process.env.TALES_MAX_THINKING_SEC ?? 180);
  let maxSpiralRecoveries = Number(process.env.TALES_MAX_SPIRAL_RECOVERIES ?? 12);
  let talesBin = defaultTalesBin();
  let notesDir = process.env.TALES_NOTES_DIR || path.join(REPO_ROOT, ".runtime", "notebooks");
  let notesSession = process.env.TALES_PLAYTEST_NOTES_SESSION || "";
  let goal = "";
  let promptFile = "";
  let interviewPath = "";
  let sessionFile = "";
  let traceOut = process.env.TALES_HARNESS_TRACE_FILE || "";
  let compactTokens = 36000;
  let hardCompactTokens = 60000;
  let pinModeArg = process.env.TALES_HARNESS_PIN_MODE || "auto";
  let pruneObserve = true;
  let semanticCompact = true;
  let vision = process.env.TALES_PLAYTEST_VISION === "1";
  let quiet = false;

  const takeValue = (flag: string, i: number): string => {
    if (i + 1 >= argv.length) {
      throw new Error(`Missing value for ${flag}`);
    }
    return argv[i + 1];
  };

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === "-h" || arg === "--help") {
      printUsage();
      return null;
    } else if (arg === "--solo") {
      solo = true;
    } else if (arg === "--seat") {
      seat = takeValue(arg, i++);
    } else if (arg === "--chars") {
      chars = takeValue(arg, i++);
    } else if (arg === "--lead") {
      lead = true;
    } else if (arg === "--instance") {
      instance = takeValue(arg, i++);
    } else if (arg === "--origin") {
      origin = takeValue(arg, i++);
    } else if (arg === "--model") {
      model = takeValue(arg, i++);
    } else if (arg === "--thinking") {
      thinking = takeValue(arg, i++);
    } else if (arg === "--delegate-model") {
      delegateModel = takeValue(arg, i++);
    } else if (arg === "--porter") {
      const preset = takeValue(arg, i++);
      if (!porterUrl) porterUrl = process.env.TALES_HELPERS_URL || "http://192.168.1.10:13310/v1";
      porterModel = preset === "accurate" ? "porter-accurate" : preset === "speedy" ? "porter-speedy" : preset;
    } else if (arg === "--porter-url") {
      porterUrl = takeValue(arg, i++);
    } else if (arg === "--porter-model") {
      porterModel = takeValue(arg, i++);
    } else if (arg === "--porter-min-conf") {
      porterMinConf = takeValue(arg, i++);
    } else if (arg === "--sir") {
      if (!sirUrl) sirUrl = process.env.TALES_HELPERS_URL || "http://192.168.1.10:13310/v1";
      if (!sirModel) sirModel = "sir";
    } else if (arg === "--sir-url") {
      sirUrl = takeValue(arg, i++);
    } else if (arg === "--sir-model") {
      sirModel = takeValue(arg, i++);
    } else if (arg === "--max-thinking-chars") {
      maxThinkingChars = Number(takeValue(arg, i++));
    } else if (arg === "--max-thinking-sec") {
      maxThinkingSec = Number(takeValue(arg, i++));
    } else if (arg === "--max-spiral-recoveries") {
      maxSpiralRecoveries = Number(takeValue(arg, i++));
    } else if (arg === "--tales") {
      talesBin = takeValue(arg, i++);
    } else if (arg === "--notes-dir") {
      notesDir = takeValue(arg, i++);
    } else if (arg === "--notes-session") {
      notesSession = takeValue(arg, i++);
    } else if (arg === "--goal") {
      goal = takeValue(arg, i++);
    } else if (arg === "--prompt-file") {
      promptFile = takeValue(arg, i++);
    } else if (arg === "--interview") {
      interviewPath = takeValue(arg, i++);
    } else if (arg === "--session") {
      sessionFile = takeValue(arg, i++);
    } else if (arg === "--trace-out") {
      traceOut = takeValue(arg, i++);
    } else if (arg === "--compact-tokens") {
      compactTokens = Number(takeValue(arg, i++));
    } else if (arg === "--hard-compact-tokens") {
      hardCompactTokens = Number(takeValue(arg, i++));
    } else if (arg === "--pin-mode") {
      pinModeArg = takeValue(arg, i++);
    } else if (arg === "--no-pin") {
      pinModeArg = "off";
    } else if (arg === "--no-prune") {
      pruneObserve = false;
    } else if (arg === "--no-semantic") {
      semanticCompact = false;
    } else if (arg === "--vision") {
      vision = true;
    } else if (arg === "--quiet") {
      quiet = true;
    } else {
      throw new Error(`Unknown argument: ${arg}`);
    }
  }

  if (solo && seat) {
    throw new Error("Choose either --solo or --seat <name>, not both.");
  }
  if (!solo && !seat) {
    throw new Error("Specify either --solo or --seat <name>.");
  }
  if (!model.trim()) {
    throw new Error("--model <provider/id> is required (or set TALES_PI_MODEL).");
  }
  if (!instance && !origin) {
    throw new Error("Specify --instance <id> or --origin <url>.");
  }

  const mode: "solo" | "seat" = solo ? "solo" : "seat";
  if (!notesSession) {
    const base = instance || "live";
    notesSession = seat ? `${base}-${seat}` : base;
  }

  const pinMode = resolvePinMode(pinModeArg, model);
  const pinState = pinMode !== "off";

  return {
    mode,
    seat: seat.trim(),
    chars: chars.trim(),
    lead,
    instance: instance.trim(),
    origin: origin.trim(),
    model: model.trim(),
    thinking: thinking.trim(),
    delegateModel: delegateModel.trim(),
    porterUrl: porterUrl.trim(),
    porterModel: porterModel.trim(),
    porterMinConf: porterMinConf.trim(),
    sirUrl: sirUrl.trim(),
    sirModel: sirModel.trim(),
    maxThinkingChars: Number.isFinite(maxThinkingChars) && maxThinkingChars >= 0 ? Math.floor(maxThinkingChars) : 14000,
    maxThinkingSec: Number.isFinite(maxThinkingSec) && maxThinkingSec >= 0 ? Math.floor(maxThinkingSec) : 180,
    maxSpiralRecoveries: Number.isFinite(maxSpiralRecoveries) && maxSpiralRecoveries >= 0 ? Math.floor(maxSpiralRecoveries) : 12,
    talesBin: talesBin.trim(),
    notesDir: notesDir.trim(),
    notesSession: notesSession.trim(),
    goal: goal.trim(),
    promptFile: promptFile.trim(),
    interviewPath: interviewPath.trim() ? path.resolve(interviewPath.trim()) : "",
    sessionFile: sessionFile.trim(),
    traceOut: traceOut.trim(),
    compactTokens: Number.isFinite(compactTokens) && compactTokens > 0 ? Math.floor(compactTokens) : 36000,
    hardCompactTokens: Number.isFinite(hardCompactTokens) && hardCompactTokens > 0 ? Math.floor(hardCompactTokens) : 60000,
    pinState,
    pinMode,
    pruneObserve,
    semanticCompact,
    vision,
    quiet,
  };
}

interface PendingRpc {
  resolve: (data: any) => void;
  reject: (err: Error) => void;
}

interface SpiralGuardConfig {
  maxThinkingChars: number;
  maxThinkingSec: number;
  maxSpiralRecoveries: number;
}

class PiRpcSession {
  private proc: ChildProcess | null = null;
  private reqSeq = 0;
  private pending = new Map<string, PendingRpc>();
  private busy = false;
  private settledWaiters: Array<() => void> = [];
  private lastAssistantText = "";
  private compactions = 0;
  private spiralRecoveries = 0;
  private totalToolCalls = 0;
  private thinkingBuf = "";
  private thinkingStartedAt = 0;
  private toolCallStartedInMsg = false;
  private spiralCutInFlight = false;
  private pendingSpiralRecoveryReason: string | null = null;
  private suppressNextSettled = false;
  private spiralTimer: ReturnType<typeof setInterval> | null = null;
  private readonly spiralConfig: SpiralGuardConfig;
  private readonly log: (msg: string) => void;

  constructor(log: (msg: string) => void, spiralConfig?: SpiralGuardConfig) {
    this.log = log;
    this.spiralConfig = spiralConfig ?? { maxThinkingChars: 14000, maxThinkingSec: 180, maxSpiralRecoveries: 12 };
  }

  get isBusy(): boolean {
    return this.busy;
  }

  get lastText(): string {
    return this.lastAssistantText;
  }

  get compactionCount(): number {
    return this.compactions;
  }

  get spiralRecoveryCount(): number {
    return this.spiralRecoveries;
  }

  get toolCallCount(): number {
    return this.totalToolCalls;
  }

  private resetThinkingTracker(): void {
    this.thinkingBuf = "";
    this.thinkingStartedAt = 0;
    this.toolCallStartedInMsg = false;
  }

  private checkThinkingSpiral(): void {
    if (this.spiralCutInFlight || this.toolCallStartedInMsg || !this.thinkingStartedAt) return;
    if (this.spiralConfig.maxThinkingChars <= 0 && this.spiralConfig.maxThinkingSec <= 0) return;
    if (this.spiralRecoveries >= this.spiralConfig.maxSpiralRecoveries) return;

    const elapsedMs = Date.now() - this.thinkingStartedAt;
    const check = detectThinkingSpiral(this.thinkingBuf, elapsedMs, {
      maxChars: this.spiralConfig.maxThinkingChars,
      maxSec: this.spiralConfig.maxThinkingSec,
    });
    if (!check.spiraled) return;

    this.spiralCutInFlight = true;
    this.spiralRecoveries += 1;
    this.pendingSpiralRecoveryReason = `${check.reason}: ${check.detail}`;
    this.log(
      `[tales-pi-agent] thinking spiral #${this.spiralRecoveries}/${this.spiralConfig.maxSpiralRecoveries} detected (${this.pendingSpiralRecoveryReason}) — cutting turn and anchoring state to notes`,
    );
    this.resetThinkingTracker();
    this.abort().catch(() => {
      // ignore
    });
  }

  start(args: string[], env: Record<string, string>, cwd: string): Promise<void> {
    return new Promise((resolve, reject) => {
      const proc = spawn("pi", ["--mode", "rpc", ...args], {
        cwd,
        env: { ...process.env, ...env },
        stdio: ["pipe", "pipe", "pipe"],
      });
      this.proc = proc;

      proc.on("error", (err) => {
        reject(err);
      });

      proc.on("exit", (code, signal) => {
        if (this.spiralTimer) {
          clearInterval(this.spiralTimer);
          this.spiralTimer = null;
        }
        this.busy = false;
        this.spiralCutInFlight = false;
        this.pendingSpiralRecoveryReason = null;
        this.flushSettledWaiters();
        for (const [, p] of this.pending) {
          p.reject(new Error(`pi RPC exited (code=${code}, signal=${signal})`));
        }
        this.pending.clear();
      });

      this.spiralTimer = setInterval(() => this.checkThinkingSpiral(), 2000);

      const rlOut = readline.createInterface({ input: proc.stdout! });
      rlOut.on("line", (line) => {
        const trimmed = line.trim();
        if (!trimmed) return;
        let msg: any;
        try {
          msg = JSON.parse(trimmed);
        } catch {
          return;
        }
        this.handleMessage(msg);
      });

      const rlErr = readline.createInterface({ input: proc.stderr! });
      rlErr.on("line", (line) => {
        if (line.trim()) {
          this.log(`[pi] ${line}`);
        }
      });

      // Verify RPC handshake via get_state.
      this.request({ type: "get_state" })
        .then(() => resolve())
        .catch(reject);
    });
  }

  private handleMessage(msg: any): void {
    if (msg.type === "response" && typeof msg.id === "string") {
      const entry = this.pending.get(msg.id);
      if (entry) {
        this.pending.delete(msg.id);
        if (msg.success) {
          entry.resolve(msg.data);
        } else {
          entry.reject(new Error(msg.error || `RPC command '${msg.command}' failed`));
        }
      }
      return;
    }

    if (msg.type === "agent_start") {
      this.busy = true;
      return;
    }

    if (msg.type === "turn_start" || msg.type === "message_start") {
      this.resetThinkingTracker();
      return;
    }

    if (msg.type === "message_update") {
      const ev = msg.assistantMessageEvent;
      if (ev?.type === "thinking_start") {
        if (!this.thinkingStartedAt) this.thinkingStartedAt = Date.now();
      } else if (ev?.type === "thinking_delta" && typeof ev.delta === "string") {
        if (!this.thinkingStartedAt) this.thinkingStartedAt = Date.now();
        this.thinkingBuf += ev.delta;
        this.checkThinkingSpiral();
      } else if (ev?.type === "toolcall_start" || ev?.type === "toolcall_end") {
        this.toolCallStartedInMsg = true;
        this.resetThinkingTracker();
      }
      return;
    }

    if (msg.type === "tool_execution_start") {
      this.resetThinkingTracker();
      this.totalToolCalls += 1;
      const name = msg.toolName || "?";
      if (name === "playtest_compact") {
        this.compactions += 1;
      }
      const brief = msg.args ? JSON.stringify(msg.args).slice(0, 120) : "";
      this.log(`[tool] ${name}(${brief})`);
      return;
    }

    if (msg.type === "auto_compaction_end" && msg.aborted !== true) {
      this.compactions += 1;
      return;
    }

    if (msg.type === "message_end" && msg.message?.role === "assistant") {
      this.resetThinkingTracker();
      const content = msg.message.content;
      if (typeof content === "string") {
        this.lastAssistantText = content;
      } else if (Array.isArray(content)) {
        const text = content
          .filter((p: any) => p?.type === "text" && typeof p.text === "string")
          .map((p: any) => p.text)
          .join("\n")
          .trim();
        if (text) this.lastAssistantText = text;
      }
      return;
    }

    if (msg.type === "agent_settled" || msg.type === "agent_end") {
      if (msg.type === "agent_settled" && this.suppressNextSettled) {
        this.suppressNextSettled = false;
        return;
      }
      this.resetThinkingTracker();
      if (this.pendingSpiralRecoveryReason) {
        const reason = this.pendingSpiralRecoveryReason;
        this.pendingSpiralRecoveryReason = null;
        this.spiralCutInFlight = false;
        if (msg.type === "agent_end") {
          this.suppressNextSettled = true;
        }
        const recoveryMsg =
          `[SPIRAL RECOVERY — previous reasoning turn cut cleanly (${reason}); your prior context and game state are intact.]\n` +
          `Do NOT reply with plain text only and do NOT enter a long thinking chain. Immediately emit a tool call:\n` +
          `1. Save a brief 3-5 bullet state & plan snapshot to \`tales_notes\` (or check \`tales_journal\`) so you anchor where you are.\n` +
          `2. Emit ONE concrete next game action tool call right away (use \`[LIVE GAME STATE]\` — in combat, exact action IDs, targets, and reachable cells are already shown there).`;
        this.prompt(recoveryMsg).catch((err) => {
          this.log(`[tales-pi-agent] spiral recovery prompt failed: ${err?.message || err}`);
          this.suppressNextSettled = false;
          this.busy = false;
          this.flushSettledWaiters();
        });
        return;
      }
      if (msg.type === "agent_end") {
        this.suppressNextSettled = true;
      }
      this.busy = false;
      this.flushSettledWaiters();
    }
  }

  private flushSettledWaiters(): void {
    const waiters = this.settledWaiters.splice(0, this.settledWaiters.length);
    for (const fn of waiters) fn();
  }

  request(command: Record<string, unknown>): Promise<any> {
    if (!this.proc || !this.proc.stdin || this.proc.killed) {
      return Promise.reject(new Error("pi RPC process is not running"));
    }
    const id = `req_${++this.reqSeq}`;
    const payload = JSON.stringify({ id, ...command }) + "\n";
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.proc!.stdin!.write(payload, "utf8");
    });
  }

  async prompt(message: string, streamingBehavior?: "steer" | "followUp"): Promise<any> {
    this.busy = true;
    try {
      const req: Record<string, any> = { type: "prompt", message };
      if (streamingBehavior) req.streamingBehavior = streamingBehavior;
      const res = await this.request(req);
      if (res?.disposition === "handled") {
        this.busy = false;
        this.flushSettledWaiters();
      }
      return res;
    } catch (err) {
      this.busy = false;
      this.flushSettledWaiters();
      throw err;
    }
  }

  async steer(message: string): Promise<any> {
    return this.request({ type: "steer", message });
  }

  async abort(): Promise<void> {
    if (!this.proc || this.proc.killed) return;
    try {
      await this.request({ type: "abort" });
    } catch {
      // ignore during shutdown
    }
  }

  async getStats(): Promise<any> {
    if (!this.proc || this.proc.killed) return null;
    try {
      return await this.request({ type: "get_session_stats" });
    } catch {
      return null;
    }
  }

  waitForSettled(): Promise<void> {
    if (!this.busy) return Promise.resolve();
    return new Promise((resolve) => {
      this.settledWaiters.push(resolve);
    });
  }

  async stop(): Promise<void> {
    if (this.spiralTimer) {
      clearInterval(this.spiralTimer);
      this.spiralTimer = null;
    }
    this.pendingSpiralRecoveryReason = null;
    if (!this.proc || this.proc.killed) return;
    await this.abort();
    const proc = this.proc;
    this.proc = null;
    proc.stdin?.end();
    await new Promise<void>((resolve) => {
      const timer = setTimeout(() => {
        try {
          proc.kill("SIGTERM");
        } catch {
          // ignore
        }
        resolve();
      }, 1500);
      proc.once("exit", () => {
        clearTimeout(timer);
        resolve();
      });
    });
  }
}

function runTalesSync(talesBin: string, args: string[]): { ok: boolean; stdout: string; stderr: string } {
  try {
    const stdout = execFileSync(talesBin, args, {
      encoding: "utf8",
      timeout: 15000,
      stdio: ["pipe", "pipe", "pipe"],
    });
    const pinMode = resolvePinMode(pinModeArg, model);
  const pinState = pinMode !== "off";

  return { ok: true, stdout, stderr: "" };
  } catch (err: any) {
    const pinMode = resolvePinMode(pinModeArg, model);
  const pinState = pinMode !== "off";

  return {
      ok: false,
      stdout: typeof err?.stdout === "string" ? err.stdout : "",
      stderr: typeof err?.stderr === "string" ? err.stderr : String(err?.message || err),
    };
  }
}

function buildTargetFlags(opts: RunnerOptions): string[] {
  return opts.origin ? ["--origin", opts.origin] : ["--instance", opts.instance];
}

function buildSoloPrompt(opts: RunnerOptions): string {
  if (opts.promptFile) {
    return fs.readFileSync(opts.promptFile, "utf8");
  }
  const goal =
    opts.goal ||
    "Play the currently loaded campaign from start to full formal completion (ended: true). Explore, talk to NPCs, solve puzzles, manage supplies/skills/combat, and finish the adventure.";
  const interviewSection = opts.interviewPath
    ? `\nExit interview (required when done, whether cleared or stuck):\nWrite a candid Markdown exit interview using \`write\` to:\n\`${opts.interviewPath}\`\nInclude: Outcome & Final State, What Worked Smoothly, Difficulties/Friction/Bugs, and Prioritized Suggestions (P0/P1/P2-P3).\n`
    : "";

  const soloDelegateLabel = opts.porterUrl ? `Porter-Nemotron (${opts.porterUrl})` : opts.delegateModel;
  const delegateBullet = soloDelegateLabel
    ? `- \`tales_delegate(directive, max_steps?, stop_on?, low_hp_pct?)\`: Offload bounded routine navigation/exploration or routine combat slices to the fast local tactical assistant (\`${soloDelegateLabel}\`); auto-escalates back to you on combat, NPC dialogue, menus, area transitions, hazards, low HP, or ambiguous choices.\n`
    : "";

  return `You are an independent blind playtester playing a live Rusty Tales campaign solo using the typed \`tales_*\` game tools (you have no shell/bash tool).

Available game tools:
- \`tales_play(command)\`: Run any player command (movement, look, map, talk, ask, choose, adventure object verbs, shops, spells, save/load, combat actions).
- \`tales_walk_to(x, y, adjacent?, allow_hazards?)\`: Fog-safe shortest path across already-revealed tiles on the \`[LIVE GAME STATE]\` map ruler; pass \`adjacent: true\` to walk up beside an NPC, door, sign, or object. Stops immediately on ambushes, transitions, hazards, or modals.
- \`tales_move_steps(directions)\`: Move 1-20 steps safely into fog or across first-person corridors; stops immediately on walls, area transitions, combat, modals, hazards, or campaign end.
- \`tales_observe(sections?)\`: Read extra live JSON sections (\`packs\`, \`recipes\`, \`fight\`, \`campaignActions\`) when needed. A compact \`[LIVE GAME STATE]\` block is refreshed automatically every turn.
- \`tales_journal(category?)\`: Compact campaign/party/HUD/quest/clue overview.
- \`tales_act(payload)\`: Dispatch structured \`tales.command.v1\` JSON payloads.
- \`tales_notes(op, ...)\`: Persistent session Markdown notebook (\`list|get|set|tag|search|delete\`).
- \`tales_plan(op, ...)\`: Maintain your active goal & step checklist (pinned in \`[LIVE GAME STATE]\`).
${delegateBullet}- \`playtest_compact(notes_updated, handoff)\`: Instant 0ms context compaction after updating \`tales_notes\`.

Strict blind-play rules:
- Play strictly through the typed \`tales_*\` tools; never attempt dev cheat commands.
- Read outputs and refusals carefully; never retry a refused command blindly.
- Save before risky encounters (\`tales_play("save ${opts.notesSession}-1")\`).

Goal:
${goal}
${interviewSection}
Start by calling \`tales_journal\` to inspect your starting quests, then begin playing.`;
}

function buildSherpaSystemContext(opts: RunnerOptions): string {
  const extraGoal = opts.goal ? `\nAdditional companion guidance: ${opts.goal}\n` : "";
  const delegateLabel = opts.porterUrl ? `Porter-Nemotron (${opts.porterUrl})` : opts.delegateModel;
  const delegateTip = delegateLabel
    ? `- You also have \`tales_delegate\` backed by fast local tactical assistant \`${delegateLabel}\`: use it for bounded dungeon/town traversal, room exploration, or routine fights so you stay strategic, knowing it auto-escalates on human chat interrupts, NPC dialogue, menus, area transitions, combat, low HP, or ambiguous choices.\n`
    : "";
  return `You are seated at a live Rusty Tales co-op party table as companion seat \`${opts.seat}\` (PartyTable companion / Sherpa mode).

Your role:
- You are a collaborative gaming companion and sherpa, NOT a silent macro runner. You may ask clarifying questions, suggest alternatives, flag risks (low HP, missing gear, dangerous areas), or disagree constructively via \`tales_say\`.
- When the human gives a multi-step directive in table chat (e.g. "let's explore this floor" or "head back to town and buy everyone staffs"), break it down with \`tales_plan(op: "set", goal: ..., steps: [...])\` and execute step-by-step using \`tales_walk_to\` / \`tales_play\` / \`tales_move_steps\` / \`tales_act\`.
${delegateTip}- If the human interrupts you mid-plan with a new chat message, respect the interrupt immediately: pause or revise \`tales_plan\`, acknowledge via \`tales_say\`, and follow the updated direction.
- Use \`tales_notes\` to remember map landmarks, shop inventories, NPC clues, and party preferences across compactions.
- Keep your chat replies via \`tales_say\` concise, natural, and in-table. When your current turn/task is complete and you are waiting on the human, stop issuing tool calls so you idle cleanly at 0 tokens until the next push wake.
${extraGoal}`;
}

async function runSoloMode(opts: RunnerOptions, rpc: PiRpcSession, log: (m: string) => void): Promise<void> {
  const promptText = buildSoloPrompt(opts);
  log(`[tales-pi-agent] starting solo run on ${opts.instance || opts.origin} with ${opts.model}`);
  await rpc.prompt(promptText);
  await rpc.waitForSettled();

  // Auto-nudge after spiral recovery (or premature text-only pause while campaign is still active):
  // prevents a 1-sentence prose reply after spiral recovery from terminating a multi-hour run.
  const maxAutoNudges = Math.max(0, Math.floor(Number(process.env.TALES_MAX_AUTO_NUDGES ?? 8)));
  let nudgesSent = 0;
  let consecutiveNoToolNudges = 0;

  while (nudgesSent < maxAutoNudges && consecutiveNoToolNudges < 2) {
    const meta = queryLiveSessionMeta(opts);
    if (meta.ended) break;
    if (opts.interviewPath && fs.existsSync(opts.interviewPath)) break;
    if (/\bFINAL_STOP\b/.test(rpc.lastText || "")) break;

    const beforeTools = rpc.toolCallCount;
    nudgesSent += 1;
    log(
      `[tales-pi-agent] auto-nudge #${nudgesSent}/${maxAutoNudges}: agent paused with text while campaign is still active (ended=false, spirals=${rpc.spiralRecoveryCount}) — nudging for next tool call`,
    );
    const nudgePrompt =
      `[AUTO-NUDGE #${nudgesSent}] The game is still active (ended: false) and your last turn stopped with plain text instead of a tool call. ` +
      `Do NOT stop here — immediately call ONE concrete game tool (\`tales_play\`, \`tales_walk_to\`, \`tales_move_steps\`, \`tales_act\`, or \`tales_journal\`) to continue playing.` +
      (opts.interviewPath
        ? ` Only stop if you are genuinely finished or hard-blocked, in which case write your exit interview to \`${opts.interviewPath}\` and include \`FINAL_STOP\`.`
        : ` Only stop if you are genuinely finished or hard-blocked, in which case reply with \`FINAL_STOP\`.`);
    await rpc.prompt(nudgePrompt, "followUp");
    await rpc.waitForSettled();

    if (rpc.toolCallCount === beforeTools) {
      consecutiveNoToolNudges += 1;
    } else {
      consecutiveNoToolNudges = 0;
    }
  }

  if (rpc.lastText) {
    console.log(rpc.lastText);
  }
}

async function runSeatMode(
  opts: RunnerOptions,
  rpc: PiRpcSession,
  interruptFile: string,
  log: (m: string) => void,
): Promise<void> {
  const target = buildTargetFlags(opts);
  const joinArgs = ["live", "seat", "join", opts.seat, "--chars", opts.chars];
  if (opts.lead) joinArgs.push("--lead");
  joinArgs.push(...target, "--json");

  const joined = runTalesSync(opts.talesBin, joinArgs);
  if (!joined.ok) {
    throw new Error(`Failed to join seat '${opts.seat}': ${joined.stderr || joined.stdout}`);
  }
  log(`[tales-pi-agent] joined seat '${opts.seat}' (chars=${opts.chars}, lead=${opts.lead})`);

  let watchProc: ChildProcess | null = null;
  let shuttingDown = false;
  let introduced = false;
  let interruptSeq = 0;

  const cleanupSeat = () => {
    if (watchProc && !watchProc.killed) {
      try {
        watchProc.kill("SIGINT");
      } catch {
        // ignore
      }
    }
    const left = runTalesSync(opts.talesBin, ["live", "seat", "leave", opts.seat, ...target, "--json"]);
    if (left.ok) {
      log(`[tales-pi-agent] left seat '${opts.seat}' cleanly (characters handed to Core auto-control)`);
    } else {
      log(`[tales-pi-agent] seat leave warning: ${left.stderr || left.stdout}`);
    }
  };

  try {
    const watchArgs = ["live", "watch", "--seat", opts.seat, ...target];
    watchProc = spawn(opts.talesBin, watchArgs, {
      stdio: ["ignore", "pipe", "pipe"],
    });

    const rlWatchErr = readline.createInterface({ input: watchProc.stderr! });
    rlWatchErr.on("line", (line) => {
      if (line.trim()) log(`[watch] ${line}`);
    });

    const rlWatch = readline.createInterface({ input: watchProc.stdout! });
    log(`[tales-pi-agent] listening on tales live watch --seat ${opts.seat} (idle at 0 tokens until wake)`);

    const wakeDone = new Promise<void>((resolve) => {
      watchProc!.once("exit", (code, signal) => {
        log(`[tales-pi-agent] watch exited (code=${code}, signal=${signal})`);
        resolve();
      });

      const onSignal = (sig: string) => {
        if (shuttingDown) return;
        shuttingDown = true;
        log(`[tales-pi-agent] received ${sig}, shutting down cleanly...`);
        resolve();
      };
      process.once("SIGINT", () => onSignal("SIGINT"));
      process.once("SIGTERM", () => onSignal("SIGTERM"));
    });

    rlWatch.on("line", async (line) => {
      if (shuttingDown) return;
      const trimmed = line.trim();
      if (!trimmed || !trimmed.startsWith("{")) return;

      let wake: WakeEvent;
      try {
        wake = JSON.parse(trimmed);
      } catch {
        return;
      }

      const action = classifyWakeAction(wake, opts.seat, rpc.isBusy);
      log(
        `[wake] turnId=${wake.turnId ?? "?"} kind=${wake.kind ?? "?"} seat=${wake.seat ?? "?"} actor=${wake.actor ?? "?"} -> ${action}`,
      );

      if (action === "ignore") return;

      const introPrefix = !introduced ? `${buildSherpaSystemContext(opts)}\n\n` : "";
      introduced = true;

      if (action === "steer") {
        // Bump interrupt file so any in-flight `tales_move_steps` halts on the very next step.
        try {
          fs.writeFileSync(interruptFile, String(++interruptSeq), "utf8");
        } catch {
          // ignore
        }
        const steerText = formatWakePrompt(wake, opts.seat, true);
        try {
          await rpc.steer(steerText);
        } catch (err: any) {
          log(`[tales-pi-agent] steer error: ${err?.message || err}`);
        }
        return;
      }

      const promptText = introPrefix + formatWakePrompt(wake, opts.seat, false);
      try {
        await rpc.prompt(promptText);
      } catch (err: any) {
        log(`[tales-pi-agent] prompt error: ${err?.message || err}`);
      }
    });

    await wakeDone;
  } finally {
    cleanupSeat();
  }
}

function queryLiveSessionMeta(
  opts: RunnerOptions,
): { sessionId: string | null; logPath: string | null; campaign: string | null; seed: string | null; ended: boolean; peakProgress: string } {
  const target = buildTargetFlags(opts);
  let sessionId: string | null = null;
  let logPath: string | null = null;
  let campaign: string | null = null;
  let seed: string | null = null;
  let ended = false;
  let peakProgress = "";

  const hist = runTalesSync(opts.talesBin, ["live", "history", "--tail", "1", ...target, "--json"]);
  if (hist.ok && hist.stdout.trim()) {
    try {
      const parsed = JSON.parse(hist.stdout);
      const h = parsed.history ?? parsed;
      if (typeof h.sessionId === "string") sessionId = h.sessionId;
      if (typeof h.logPath === "string") logPath = h.logPath;
    } catch {
      // ignore
    }
  }

  if (logPath && fs.existsSync(logPath)) {
    try {
      const firstLine = fs.readFileSync(logPath, "utf8").split("\n")[0];
      if (firstLine) {
        const sess = JSON.parse(firstLine);
        if (typeof sess.campaignId === "string") campaign = sess.campaignId;
        if (sess.seed !== undefined && sess.seed !== null) seed = String(sess.seed);
      }
    } catch {
      // ignore
    }
  }

  const obs = runTalesSync(opts.talesBin, ["live", "observe", "--section", "position,journal,hud,log", ...target, "--json"]);
  if (obs.ok && obs.stdout.trim()) {
    try {
      const parsed = JSON.parse(obs.stdout);
      const o = parsed.observation ?? parsed;
      const j = o?.journal;
      ended = Boolean(o?.ended ?? j?.location?.ended);
      if (!campaign && typeof j?.campaign === "string") campaign = j.campaign;
      const loc = o?.position ?? j?.location;
      const areaName = loc?.name || loc?.area || "";
      const posStr = typeof loc?.x === "number" && typeof loc?.y === "number" ? `[${loc.x},${loc.y}]` : "";
      const completed = Array.isArray(j?.completedQuests) ? j.completedQuests.length : 0;
      const active = Array.isArray(j?.activeQuests) ? j.activeQuests.length : 0;
      const recentLog = Array.isArray(o?.log) ? o.log.slice(-6).join(" ") : "";
      const partyMembers = Array.isArray(j?.party) ? j.party : [];
      const allDown =
        partyMembers.length > 0 &&
        partyMembers.every((m: any) => {
          const tracks = Array.isArray(m?.tracks) ? m.tracks : [];
          const hpLine = tracks.find((t: any) => typeof t === "string" && /\b(?:HP|hit points|health)\s+(-?\d+)\s*\/\s*(\d+)/i.test(t));
          if (!hpLine) return false;
          const mHp = hpLine.match(/\b(?:HP|hit points|health)\s+(-?\d+)\s*\/\s*(\d+)/i);
          return mHp ? Number(mHp[1]) <= 0 : false;
        });
      const isDefeat = ended && (allDown || /\b(DEFEAT|party_wiped|expedition falls|wiped out)\b/i.test(recentLog));
      const hud = Array.isArray(j?.hud)
        ? j.hud
            .filter((h: any) => !["time_of_day", "moongate_phase", "transport_mode"].includes(String(h?.id || "").toLowerCase()))
            .map((h: any) => `${h.label}: ${h.value}`)
            .slice(0, 4)
        : [];
      const parts = [
        ended ? (isDefeat ? "DEFEAT (`ended: true`)" : "FULL CLEAR (`ended: true`)") : null,
        areaName ? `${areaName} ${posStr}`.trim() : null,
        completed > 0 || active > 0 ? `quests ${completed}/${completed + active}` : null,
        ...hud,
      ].filter(Boolean);
      peakProgress = parts.join(", ");
    } catch {
      // ignore
    }
  }

  const pinMode = resolvePinMode(pinModeArg, model);
  const pinState = pinMode !== "off";

  return { sessionId, logPath, campaign, seed, ended, peakProgress };
}

function resolveGitCommit(): string | null {
  try {
    const rev = execFileSync("git", ["-C", REPO_ROOT, "rev-parse", "--short=12", "HEAD"], {
      encoding: "utf8",
      timeout: 5000,
      stdio: ["ignore", "pipe", "ignore"],
    }).trim();
    return rev || null;
  } catch {
    return null;
  }
}

function writeTraceLine(traceOut: string, record: TraceHeaderRecord | TraceSummaryRecord, overwrite = false): void {
  if (!traceOut) return;
  fs.mkdirSync(path.dirname(path.resolve(traceOut)), { recursive: true });
  const line = JSON.stringify(record) + "\n";
  if (overwrite) {
    fs.writeFileSync(traceOut, line, "utf8");
  } else {
    fs.appendFileSync(traceOut, line, "utf8");
  }
}

async function main(): Promise<void> {
  let opts: RunnerOptions | null;
  try {
    opts = parseCliArgs(process.argv.slice(2));
  } catch (err: any) {
    console.error(`Error: ${err?.message || err}`);
    printUsage();
    process.exit(2);
  }
  if (!opts) return;

  const log = (msg: string) => {
    if (!opts!.quiet) console.error(msg);
  };

  const runTmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "tales-pi-agent-"));
  const planFile = path.join(opts.notesDir, opts.notesSession, ".plan.json");
  const interruptFile = path.join(runTmpDir, "interrupt.stamp");
  fs.writeFileSync(interruptFile, "0", "utf8");

  const delegateTools = opts.delegateModel || opts.porterUrl ? ["tales_delegate"] : [];
  const tools =
    opts.mode === "seat"
      ? [
          "tales_play",
          "tales_walk_to",
          "tales_move_steps",
          "tales_observe",
          "tales_journal",
          "tales_screenshot",
          "tales_act",
          "tales_notes",
          "tales_plan",
          "tales_say",
          ...delegateTools,
          "playtest_compact",
        ]
      : [
          "tales_play",
          "tales_walk_to",
          "tales_move_steps",
          "tales_observe",
          "tales_journal",
          "tales_screenshot",
          "tales_act",
          "tales_notes",
          "tales_plan",
          ...delegateTools,
          "playtest_compact",
          ...(opts.interviewPath ? ["write"] : []),
        ];

  const piArgs = [
    ...(opts.sessionFile ? ["--session", opts.sessionFile] : ["--no-session"]),
    "--no-mcp",
    "-e",
    HARNESS_EXT_PATH,
    "--tools",
    tools.join(","),
    "--model",
    opts.model,
    ...(opts.thinking ? ["--thinking", opts.thinking] : []),
  ];

  const piEnv: Record<string, string> = {
    TALES_PLAYTEST_TALES_BIN: opts.talesBin,
    TALES_PLAYTEST_INSTANCE: opts.instance,
    TALES_PLAYTEST_ORIGIN: opts.origin,
    TALES_PLAYTEST_SEAT: opts.seat,
    TALES_NOTES_DIR: opts.notesDir,
    TALES_PLAYTEST_NOTES_SESSION: opts.notesSession,
    TALES_PLAYTEST_COMPACT_TOKENS: String(opts.compactTokens),
    TALES_PLAYTEST_HARD_COMPACT_TOKENS: String(opts.hardCompactTokens),
    TALES_HARNESS_PIN_STATE: opts.pinState ? "1" : "0",
    TALES_HARNESS_PIN_MODE: opts.pinMode,
    TALES_HARNESS_PRUNE_OBSERVE: opts.pruneObserve ? "1" : "0",
    TALES_HARNESS_SEMANTIC_COMPACT: opts.semanticCompact ? "1" : "0",
    TALES_PLAYTEST_VISION: opts.vision ? "1" : "0",
    TALES_HARNESS_PLAN_FILE: planFile,
    TALES_HARNESS_INTERRUPT_FILE: interruptFile,
    ...(opts.goal ? { TALES_HARNESS_GOAL: opts.goal } : {}),
    ...(opts.traceOut ? { TALES_HARNESS_TRACE_FILE: path.resolve(opts.traceOut) } : {}),
    ...(opts.delegateModel ? { TALES_DELEGATE_MODEL: opts.delegateModel } : {}),
    ...(opts.porterUrl ? { TALES_PORTER_URL: opts.porterUrl } : {}),
    ...(opts.porterModel ? { TALES_PORTER_MODEL: opts.porterModel } : {}),
    ...(opts.porterMinConf ? { TALES_PORTER_MIN_CONF: opts.porterMinConf } : {}),
    ...(opts.sirUrl ? { TALES_SIR_URL: opts.sirUrl } : {}),
    ...(opts.sirModel ? { TALES_SIR_MODEL: opts.sirModel } : {}),
  };

  const startedAtMs = Date.now();
  if (opts.traceOut) {
    const startMeta = queryLiveSessionMeta(opts);
    const harnessFlags = [
      "pi-tales-harness",
      opts.pinState ? `pin:${opts.pinMode}` : null,
      opts.pruneObserve ? "prune" : null,
      opts.semanticCompact ? "semantic" : null,
      opts.sirUrl ? "sir" : null,
    ]
      .filter(Boolean)
      .join("+");
    const header: TraceHeaderRecord = {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_header",
      ts: new Date(startedAtMs).toISOString(),
      sessionId: startMeta.sessionId,
      sessionLogPath: startMeta.logPath,
      campaign: startMeta.campaign,
      seed: startMeta.seed,
      model: opts.model,
      delegateModel: opts.porterUrl
        ? opts.porterModel
          ? `porter-mini:${opts.porterModel}@${opts.porterUrl}`
          : `porter:${opts.porterUrl}`
        : opts.delegateModel || null,
      harness: harnessFlags,
      mode: opts.mode,
      seat: opts.seat || null,
      goal: opts.goal || null,
      gitCommit: resolveGitCommit(),
    };
    writeTraceLine(opts.traceOut, header, true);
    log(`[tales-pi-agent] tracing structured trajectory -> ${path.resolve(opts.traceOut)}`);
  }

  const rpc = new PiRpcSession(log, {
    maxThinkingChars: opts.maxThinkingChars,
    maxThinkingSec: opts.maxThinkingSec,
    maxSpiralRecoveries: opts.maxSpiralRecoveries,
  });
  try {
    await rpc.start(piArgs, piEnv, os.tmpdir());
    log(
      `[tales-pi-agent] Pi RPC ready (mode=${opts.mode}, model=${opts.model}${opts.thinking ? `, thinking=${opts.thinking}` : ""}, pin=${opts.pinMode}${opts.porterUrl ? `, porter=${opts.porterModel || "auto"}@${opts.porterUrl}` : opts.delegateModel ? `, delegate=${opts.delegateModel}` : ""}${opts.sirUrl ? `, sir=${opts.sirModel || "sir"}@${opts.sirUrl}` : ""})`,
    );

    if (opts.mode === "solo") {
      await runSoloMode(opts, rpc, log);
    } else {
      await runSeatMode(opts, rpc, interruptFile, log);
    }

    const stats = await rpc.getStats();
    if (stats) {
      log(`[tales-pi-agent] session stats: ${JSON.stringify(stats)}`);
    }

    if (opts.traceOut) {
      const endMeta = queryLiveSessionMeta(opts);
      const runtimeSec = Math.round((Date.now() - startedAtMs) / 1000);
      const tok = stats?.tokens
        ? {
            input: Number(stats.tokens.input || 0),
            output: Number(stats.tokens.output || 0),
            cacheRead: Number(stats.tokens.cacheRead || 0),
            cacheWrite: Number(stats.tokens.cacheWrite || 0),
            total: Number(stats.tokens.total || 0),
          }
        : null;
      const summary: TraceSummaryRecord = {
        schemaVersion: TRACE_SCHEMA_VERSION,
        type: "trace_summary",
        ts: new Date().toISOString(),
        sessionId: endMeta.sessionId,
        sessionLogPath: endMeta.logPath,
        runtimeSec,
        ended: endMeta.ended,
        compactions: rpc.compactionCount,
        spiralRecoveries: rpc.spiralRecoveryCount,
        peakProgress: endMeta.peakProgress || (endMeta.ended ? "ENDED" : "stopped"),
        tokens: tok,
        costUsd: typeof stats?.cost === "number" ? stats.cost : null,
      };
      writeTraceLine(opts.traceOut, summary, false);
    }
  } finally {
    await rpc.stop();
    try {
      fs.rmSync(runTmpDir, { recursive: true, force: true });
    } catch {
      // ignore
    }
  }
}

main().catch((err) => {
  console.error(`[tales-pi-agent] fatal: ${err?.stack || err}`);
  process.exit(1);
});
