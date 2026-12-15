#!/usr/bin/env node
/**
 * Multi-provider two-agent data collector for Model A (Tiny Semantic Input Router / Parser).
 *
 * Runs a live isolated `tales playtest` host and loops:
 *   1. Observe live room state & snapshot via `save probe`
 *   2. Role 1 (Messy Roleplaying Player) generates a batch of varied human utterances
 *      seeing ONLY human-readable display names (no internal IDs or CLI syntax)
 *   3. Role 2 (Teacher Interpreter) translates each utterance into Model A strict JSON
 *   4. Execution Verifier replays every `kind: "command"` against the live Tales host
 *      (rolling back via `load probe` between probes!) and checks `tales live history`
 *      for authoritative `accepted === true`. Failed commands get 1 self-correction pass
 *      with the exact engine refusal; anything still failing is dropped.
 *   5. Advances the live game state to visit new rooms, objects, NPCs, dialogues, menus, and fights.
 *
 * Supported provider specs for `--player` and `--interpreter`:
 *   - agy:<model>         e.g. agy:claude-sonnet-5-5-low, agy:gemini-4-hydrogen-low
 *   - claude:<model>      e.g. claude:haiku, claude:sonnet
 *   - codex:<model>       e.g. codex:gpt-6-luna
 *   - deepseek:<model>    e.g. deepseek:deepseek-flash
 *   - m5:<model>          e.g. m5:Qwen4-35B-A3B-GGUF-UD-Q8_K_XL
 *   - nimo:<model>        e.g. nimo:Inkling-2-Mini-UD-Q8_K_XL
 *   - openai:<url>|<mod>  generic OpenAI-compatible chat completions endpoint
 */

import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import {
  PARSER_SYSTEM_PROMPT,
  type RouterOutput,
  formatHumanPlayerView,
  formatParserRoomContext,
  parseRouterOutput,
  stripModulePrefix,
} from "./parser-router-core.ts";

const DEFAULT_TALES_BIN =
  process.env.TALES_BIN ||
  "/home/agent/dev/rusty-tales-playtest/src/RustyTales.Cli/bin/Debug/net10.0/tales";

const OBSERVE_SECTIONS =
  "screen,status,endedText,position,hud,menu,ask,actors,objects,floorItems,systemic,party,packs,inventory,shop,tavern,temple,vault,training,fight,terrainMap";

const PERSONAS = [
  {
    id: "impatient_shorthand",
    desc: "Impatient veteran gamer typing fast shorthand, dropping articles, using casual slang ('grab axe', 'shut door', 'check pack', 'head north').",
  },
  {
    id: "roleplay_verbose",
    desc: "Immersive tabletop RPG roleplayer writing full natural sentences ('I reach out and pull the heavy door shut', 'Let us speak with the guildmaster about local troubles').",
  },
  {
    id: "typo_slang",
    desc: "Casual player with occasional minor typos, contractions, and informal phrasing ('pick up the firebrek ax', 'chug a healin potion', 'whats in my bag', 'whack the gobbo').",
  },
  {
    id: "creative_experimenter",
    desc: "Curious immersive-sim player testing physical world interactions, creative item combos, and off-script ideas ('chop the crate open with my axe', 'soak my cloak', 'climb out the window').",
  },
  {
    id: "newbie_confused",
    desc: "First-time player unfamiliar with the game's rules who sometimes asks for vague, ambiguous, or missing things ('open it', 'freeze the door', 'buy a sword', 'pet the dog').",
  },
  {
    id: "multi_step_commander",
    desc: "Decisive player issuing natural compound requests ('walk over and grab the axe', 'go talk to Wolfgang about the notice board', 'step west and inspect the area').",
  },
] as const;

type CliArgs = {
  campaign: string;
  workspace: string;
  seed: number;
  turns: number;
  batchSize: number;
  player: string;
  interpreter: string;
  out: string;
  split: "train" | "eval";
  instance: string;
  talesBin: string;
  superhot: boolean;
};

function parseArgs(argv: string[]): CliArgs {
  const map = new Map<string, string>();
  let superhot = false;
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--help" || a === "-h") {
      console.log(
        [
          "Usage: node scripts/collect-parser-data.ts [options]",
          "  --campaign <id>        Campaign module id (required, e.g. fire-house, qfg-cover)",
          "  --workspace <path>     Workspace path (default: /home/agent/dev/classic-tales)",
          "  --seed <n>             Campaign seed (default: 1)",
          "  --turns <n>            Live game states to visit (default: 20)",
          "  --batch <n>            Utterances per state (default: 6)",
          "  --player <spec>        Player provider (default: agy:claude-sonnet-5-5-low)",
          "  --interpreter <spec>   Interpreter provider (default: deepseek:deepseek-flash)",
          "  --out <path>           Output JSONL file (required)",
          "  --split <train|eval>   Dataset split tag (default: train)",
          "  --instance <id>        Playtest instance name (default: auto)",
          "  --tales-bin <path>     Path to tales CLI binary",
          "  --superhot             Enable superhot mode right after spawn",
        ].join("\n"),
      );
      process.exit(0);
    }
    if (a === "--superhot") {
      superhot = true;
      continue;
    }
    if (a.startsWith("--") && i + 1 < argv.length) {
      map.set(a.slice(2), argv[++i]);
    }
  }
  const campaign = map.get("campaign");
  const out = map.get("out");
  if (!campaign || !out) {
    throw new Error("Both --campaign and --out are required (use --help for usage).");
  }
  const seed = Number(map.get("seed") || "1");
  const instance =
    map.get("instance") ||
    `parser-${campaign.replace(/[^a-z0-9]/gi, "").slice(0, 10)}-s${seed}-${process.pid}`;
  return {
    campaign,
    workspace: map.get("workspace") || "/home/agent/dev/classic-tales",
    seed,
    turns: Number(map.get("turns") || "20"),
    batchSize: Number(map.get("batch") || "6"),
    player: map.get("player") || "agy:claude-sonnet-5-5-low",
    interpreter: map.get("interpreter") || "deepseek:deepseek-flash",
    out,
    split: map.get("split") === "eval" ? "eval" : "train",
    instance,
    talesBin: map.get("tales-bin") || DEFAULT_TALES_BIN,
    superhot: superhot || campaign === "fire-house",
  };
}

let cachedDeepSeekKey: string | null = null;
function getDeepSeekKey(): string {
  if (cachedDeepSeekKey) return cachedDeepSeekKey;
  if (process.env.DEEPSEEK_API_KEY) {
    cachedDeepSeekKey = process.env.DEEPSEEK_API_KEY;
    return cachedDeepSeekKey;
  }
  const authPath = path.join(os.homedir(), ".pi/agent/auth.json");
  const auth = JSON.parse(fs.readFileSync(authPath, "utf8"));
  const key = auth?.deepseek?.key;
  if (!key) throw new Error("Missing deepseek API key in ~/.pi/agent/auth.json or DEEPSEEK_API_KEY");
  cachedDeepSeekKey = String(key);
  return cachedDeepSeekKey;
}

async function callOpenAICompat(
  baseUrl: string,
  model: string,
  apiKey: string | null,
  systemPrompt: string,
  userPrompt: string,
  temperature: number,
  extraBody?: Record<string, unknown>,
): Promise<string> {
  const url = `${baseUrl.replace(/\/+$/, "")}/chat/completions`;
  const headers: Record<string, string> = { "Content-Type": "application/json" };
  if (apiKey) headers.Authorization = `Bearer ${apiKey}`;

  const body: Record<string, unknown> = {
    model,
    messages: [
      { role: "system", content: systemPrompt },
      { role: "user", content: userPrompt },
    ],
    temperature,
    max_tokens: 2400,
    ...(extraBody || {}),
  };

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 120_000);
  try {
    const res = await fetch(url, {
      method: "POST",
      headers,
      body: JSON.stringify(body),
      signal: controller.signal,
    });
    const text = await res.text();
    if (!res.ok) {
      throw new Error(`HTTP ${res.status} from ${url}: ${text.slice(0, 300)}`);
    }
    const json = JSON.parse(text);
    const content = json?.choices?.[0]?.message?.content;
    if (typeof content !== "string" || !content.trim()) {
      throw new Error(`Empty response from ${model}: ${text.slice(0, 300)}`);
    }
    return content;
  } finally {
    clearTimeout(timer);
  }
}

async function callProviderOnce(
  spec: string,
  systemPrompt: string,
  userPrompt: string,
  temperature: number,
): Promise<string> {
  const colonIdx = spec.indexOf(":");
  if (colonIdx < 0) {
    throw new Error(`Invalid provider spec '${spec}'. Expected <provider>:<model>.`);
  }
  const kind = spec.slice(0, colonIdx).toLowerCase();
  const rest = spec.slice(colonIdx + 1);

  if (kind === "deepseek") {
    return callOpenAICompat(
      "https://api.deepseek.com/v1",
      rest,
      getDeepSeekKey(),
      systemPrompt,
      userPrompt,
      temperature,
    );
  }

  if (kind === "m5") {
    return callOpenAICompat(
      "http://192.168.1.24:13305/api/v1",
      rest,
      "lemonade",
      systemPrompt,
      userPrompt,
      temperature,
      { chat_template_kwargs: { enable_thinking: false } },
    );
  }

  if (kind === "nimo") {
    return callOpenAICompat(
      "http://192.168.1.23:13305/api/v1",
      rest,
      "lemonade",
      systemPrompt,
      userPrompt,
      temperature,
      { chat_template_kwargs: { enable_thinking: false } },
    );
  }

  if (kind === "openai") {
    const pipeIdx = rest.indexOf("|");
    if (pipeIdx < 0) throw new Error(`openai spec must be openai:<baseUrl>|<model>`);
    const baseUrl = rest.slice(0, pipeIdx);
    const model = rest.slice(pipeIdx + 1);
    return callOpenAICompat(baseUrl, model, process.env.OPENAI_API_KEY || "none", systemPrompt, userPrompt, temperature);
  }

  if (kind === "agy") {
    const combined = `${systemPrompt}\n\n---\n\n${userPrompt}`;
    const res = spawnSync(
      "agy",
      ["--model", rest, "--disable-slash-commands", "--output-format", "text", `-p=${combined}`],
      { encoding: "utf8", timeout: 120_000, maxBuffer: 4 * 1024 * 1024 },
    );
    if (res.status !== 0) {
      throw new Error(`agy (${rest}) failed (${res.status}): ${(res.stderr || res.stdout || "").slice(0, 400)}`);
    }
    return String(res.stdout || "").trim();
  }

  if (kind === "claude") {
    const res = spawnSync(
      "claude",
      [
        "-p",
        "--model",
        rest,
        "--tools",
        "",
        "--no-session-persistence",
        "--output-format",
        "text",
        "--system-prompt",
        systemPrompt,
      ],
      { input: userPrompt, encoding: "utf8", timeout: 120_000, maxBuffer: 4 * 1024 * 1024 },
    );
    if (res.status !== 0) {
      throw new Error(`claude (${rest}) failed (${res.status}): ${(res.stderr || res.stdout || "").slice(0, 400)}`);
    }
    return String(res.stdout || "").trim();
  }

  if (kind === "codex") {
    const tmpOut = path.join(os.tmpdir(), `codex-parser-${process.pid}-${Date.now()}-${Math.random().toString(36).slice(2)}.txt`);
    const combined = `${systemPrompt}\n\n---\n\n${userPrompt}`;
    try {
      const res = spawnSync(
        "codex",
        [
          "exec",
          "--ephemeral",
          "--skip-git-repo-check",
          "-s",
          "read-only",
          "-m",
          rest,
          "-c",
          "model_reasoning_effort=low",
          "-o",
          tmpOut,
          "-",
        ],
        { input: combined, encoding: "utf8", timeout: 150_000, maxBuffer: 4 * 1024 * 1024 },
      );
      if (res.status !== 0) {
        throw new Error(`codex (${rest}) failed (${res.status}): ${(res.stderr || res.stdout || "").slice(0, 400)}`);
      }
      if (fs.existsSync(tmpOut)) {
        return fs.readFileSync(tmpOut, "utf8").trim();
      }
      return String(res.stdout || "").trim();
    } finally {
      try {
        if (fs.existsSync(tmpOut)) fs.unlinkSync(tmpOut);
      } catch {
        // ignore
      }
    }
  }

  throw new Error(`Unknown provider prefix '${kind}' in '${spec}'`);
}

async function callProvider(
  spec: string,
  systemPrompt: string,
  userPrompt: string,
  temperature: number,
): Promise<string> {
  let lastErr: unknown;
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      return await callProviderOnce(spec, systemPrompt, userPrompt, temperature);
    } catch (err) {
      lastErr = err;
      await new Promise((r) => setTimeout(r, 1500));
    }
  }
  throw lastErr;
}

function extractJsonArray(raw: string): any[] {
  const cleaned = raw
    .replace(/<think>[\s\S]*?<\/think>/gi, "")
    .replace(/```(?:json)?/gi, "")
    .trim();
  const start = cleaned.indexOf("[");
  const end = cleaned.lastIndexOf("]");
  if (start < 0 || end <= start) {
    throw new Error(`No JSON array found in response: ${cleaned.slice(0, 220)}`);
  }
  const parsed = JSON.parse(cleaned.slice(start, end + 1));
  if (!Array.isArray(parsed)) throw new Error("Parsed JSON is not an array");
  return parsed;
}

class TalesLiveClient {
  private bin: string;
  private instance: string;

  constructor(bin: string, instance: string) {
    this.bin = bin;
    this.instance = instance;
  }

  private runJson(args: string[]): any {
    const out = execFileSync(this.bin, args, {
      encoding: "utf8",
      timeout: 30_000,
      maxBuffer: 8 * 1024 * 1024,
    });
    return JSON.parse(out);
  }

  spawn(workspace: string, campaign: string, seed: number): any {
    return this.runJson([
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
    try {
      spawnSync(this.bin, ["playtest", "stop", this.instance], { encoding: "utf8", timeout: 15_000 });
    } catch {
      // ignore
    }
  }

  observe(): any {
    const res = this.runJson([
      "live",
      "observe",
      "--section",
      OBSERVE_SECTIONS,
      "--instance",
      this.instance,
      "--json",
    ]);
    if (!res.ok) throw new Error(`observe failed: ${JSON.stringify(res).slice(0, 300)}`);
    return res.observation;
  }

  play(cmd: string): { ok: boolean; output: string } {
    const res = this.runJson(["live", "play", cmd, "--instance", this.instance, "--json"]);
    return { ok: Boolean(res.ok), output: String(res.output || "") };
  }

  historyTail(n: number): Array<{ accepted: boolean; refusal?: string | null; script?: string[]; seq?: number }> {
    const res = this.runJson(["live", "history", "--tail", String(n), "--instance", this.instance, "--json"]);
    return Array.isArray(res?.history?.entries) ? res.history.entries : [];
  }

  /**
   * Executes a sequence of commands and verifies EVERY step against authoritative
   * `tales live history` `accepted` flags (also guarding against `Can't:` output).
   */
  playAndVerify(cmds: string[]): {
    accepted: boolean;
    failedCmd?: string;
    refusal?: string;
    lastOutput: string;
  } {
    let lastOutput = "";
    const before = this.historyTail(1);
    const beforeSeq = before.length > 0 ? Number(before[before.length - 1].seq || 0) : 0;

    for (const cmd of cmds) {
      const res = this.play(cmd);
      lastOutput = res.output;
      if (!res.ok) {
        return { accepted: false, failedCmd: cmd, refusal: res.output || "command rejected", lastOutput };
      }
      const tail = this.historyTail(1);
      const last = tail[tail.length - 1];
      if (last && Number(last.seq || 0) > beforeSeq) {
        if (last.accepted === false) {
          return {
            accepted: false,
            failedCmd: cmd,
            refusal: String(last.refusal || extractCantLine(res.output) || "refused"),
            lastOutput,
          };
        }
      }
      const cant = extractCantLine(res.output);
      if (cant) {
        return { accepted: false, failedCmd: cmd, refusal: cant, lastOutput };
      }
    }
    return { accepted: true, lastOutput };
  }
}

function extractCantLine(output: string): string | null {
  for (const line of output.split("\n")) {
    const t = line.trim();
    if (/^Can't:/i.test(t) || /^Unknown command/i.test(t) || /^Refused:/i.test(t)) {
      return t;
    }
  }
  return null;
}

const PLAYER_SYSTEM_PROMPT = [
  "You are roleplaying a HUMAN player typing natural-language commands into a classic RPG text/console box.",
  "You do NOT know internal engine IDs (never write underscores like 'door_bottom_west' or 'firebreak_axe') and you do NOT type raw CLI syntax (never write 'choose 1', 'equip party1 A1', 'use X on Y', 'ask <topic>').",
  "Instead, talk naturally like a real human player looking at the room description, adopting the requested persona style.",
  "Return ONLY a JSON array of objects, with no markdown fences and no extra commentary.",
].join("\n");

function buildPlayerPrompt(
  humanView: string,
  persona: (typeof PERSONAS)[number],
  batchSize: number,
  recentUtterances: string[],
): string {
  const recentStr =
    recentUtterances.length > 0
      ? `\nAvoid repeating these recent utterances: ${recentUtterances.slice(-8).map((u) => JSON.stringify(u)).join(", ")}`
      : "";
  return [
    `Persona: ${persona.id} — ${persona.desc}`,
    "",
    "Current scene as you see it:",
    humanView,
    recentStr,
    "",
    `Generate exactly ${batchSize} distinct messy human utterances for THIS exact moment as a JSON array:`,
    '- Include 4 utterances that try to DO something immediately playable right now (moving in an open direction, picking up an item at your feet or 1 step away, equipping/unequipping/using something in your bag, interacting with an object right next to you, talking to someone right next to you, asking a visible topic, choosing a menu option, buying/selling, checking map/bag/journal, or fighting). Mark ONE of those 4 with "advance": true to meaningfully progress exploration or dialogue.',
    '- Include 1 utterance that should trigger a clarification (ambiguous target, trying to use an item you do not have, referencing something not here, or doing something invalid on this screen).',
    '- Include 1 utterance that attempts a creative, plausible physical or RPG world interaction with real visible objects/items/people that might not have an explicit game verb (e.g. smashing, climbing, bribing, soaking, barricading, lighting, kicking, prying).',
    "",
    'Schema: [{"utterance":"...","intent_hint":"playable|clarify|creative","advance":true|false}, ...]',
  ].join("\n");
}

function buildBatchInterpreterPrompt(roomContext: string, utterances: string[]): string {
  const numbered = utterances.map((u, i) => `${i}: ${JSON.stringify(u)}`).join("\n");
  return [
    roomContext,
    "",
    "Translate EACH numbered player utterance below into Model A strict JSON.",
    "Return ONLY a JSON array of objects with `index` plus the exact Model A fields:",
    '- {"index":0,"kind":"command","cmds":["..."]}',
    '- {"index":1,"kind":"clarify","msg":"..."}',
    '- {"index":2,"kind":"unmapped_intent","verb":"...","item":"<id or null>","target":"<id or null>","reason":"..."}',
    "",
    "Rules:",
    "- ONLY emit `command` if the exact command syntax, IDs, slots, topics, menu numbers, or available [ok] verbs exist in [ROOM STATE] and will succeed right now.",
    "- If an object verb is marked [UNAVAILABLE: ...] because of a missing item/requirement, emit `clarify` explaining the missing requirement (NOT `command`).",
    "- If an object is NOT adjacent (listed under OBJECTS_NEARBY with dist >= 2) and the player asks to interact with it, emit `command` ONLY if a simple 1-2 step walk reaches it, otherwise emit `clarify` (e.g. you need to move closer first).",
    "- If an item is on the floor 1 step away (e.g. '1 step west'), `cmds` can be [\"west\", \"take <item_id>\"]. If at feet ('HERE'), just [\"take <item_id>\"].",
    "- For `equip`, `unequip`, `use`, `cast`, check PARTY and PACK_SHARED/INVENTORY carefully (e.g. `use party1 healing_potion` or `equip party1 A1`).",
    "- Never invent commands, verbs, object IDs, or item IDs that aren't in [ROOM STATE].",
    "- Use `unmapped_intent` when the player tries a plausible physical/RPG action on REAL visible entities/items in [ROOM STATE] that has NO matching verb/command.",
    "",
    "Utterances:",
    numbered,
  ].join("\n");
}

function buildCorrectionPrompt(
  roomContext: string,
  failures: Array<{ index: number; utterance: string; failedCmds: string[]; refusal: string }>,
): string {
  return [
    roomContext,
    "",
    "The Tales engine REFUSED the following candidate commands during live verification:",
    JSON.stringify(failures, null, 2),
    "",
    "For EACH failed item, either:",
    "1) Fix `cmds` so it will actually succeed on this exact [ROOM STATE], OR",
    "2) Reclassify it as `clarify` (missing prerequisite / ambiguous / impossible right now), OR",
    "3) Reclassify it as `unmapped_intent` (plausible world action with no authored verb).",
    "",
    "Return ONLY a JSON array of `{index, kind, ...}` objects matching the exact Model A schema.",
  ].join("\n");
}

function isSafeMetaCommand(cmd: string, utterance: string): boolean {
  const lower = cmd.trim().toLowerCase();
  if (/^(save|load|superhot|pause|resume)\b/.test(lower)) {
    return /\b(save|load|pause|resume)\b/i.test(utterance);
  }
  return true;
}

function hasDirectAvailableVerb(obs: any, verb: string, target: string | null): boolean {
  if (!target) return false;
  const vLow = verb.toLowerCase();
  const tLow = target.toLowerCase();
  const objects = Array.isArray(obs?.objects) ? obs.objects : [];
  for (const o of objects) {
    if (!o || !o.adjacent) continue;
    const oid = String(o.id || "").toLowerCase();
    if (oid !== tLow && !oid.includes(tLow)) continue;
    for (const v of o.verbs || []) {
      if (v && v.available !== false && String(v.verb || "").toLowerCase() === vLow) {
        return true;
      }
    }
  }
  return false;
}

function isStructurallyValidWithoutRollback(obs: any, cmds: string[]): boolean {
  if (cmds.length !== 1) return false;
  const cmd = cmds[0].trim();
  const lower = cmd.toLowerCase();
  if (/^(look|map|journal|codex|inv|status|help)$/.test(lower)) return true;

  if (Array.isArray(obs?.menu) && obs.menu.length > 0) {
    const m = lower.match(/^choose\s+(\d+)$/);
    if (m) {
      const n = Number(m[1]);
      return obs.menu.some((entry: any) => Number(entry.number) === n);
    }
  }
  if (obs?.ask) {
    if (lower === "bye") return true;
    const m = lower.match(/^ask\s+(.+)$/);
    if (m && Array.isArray(obs.ask.topics)) {
      const topic = m[1].trim();
      return obs.ask.topics.some((t: any) => String(t).toLowerCase() === topic);
    }
  }
  if (obs?.screen === "combat" && obs?.fight) {
    if (obs.fight.done && lower === "continue") return true;
    if (/^(end|auto|attack\s+\S+|act\s+\S+|move\s+\d+,\d+)$/.test(lower)) return true;
  }
  return false;
}

function pickExplorerFallback(
  obs: any,
  visitedPos: Set<string>,
  turnIdx: number,
): string {
  const screen = typeof obs?.screen === "string" ? obs.screen : "play";
  if (screen === "combat" && obs?.fight) {
    if (obs.fight.done) return "continue";
    return "auto";
  }
  if (Array.isArray(obs?.menu) && obs.menu.length > 0) {
    const pick = obs.menu[turnIdx % obs.menu.length];
    return `choose ${pick.number}`;
  }
  if (obs?.ask) {
    const topics: string[] = Array.isArray(obs.ask.topics) ? obs.ask.topics : [];
    if (topics.length > 0 && turnIdx % 3 !== 2) {
      return `ask ${topics[turnIdx % topics.length]}`;
    }
    return "bye";
  }
  for (const svc of ["shop", "tavern", "temple", "vault", "training"] as const) {
    if (obs?.[svc]) return "leave";
  }

  // Pick up floor item if standing on it
  const floorHere = (obs?.floorItems || []).find((fi: any) => fi?.atParty);
  if (floorHere) {
    return `take ${stripModulePrefix(floorHere.itemId)}`;
  }

  // Talk to an adjacent talkable NPC occasionally
  if (turnIdx % 4 === 1) {
    const adjTalk = (obs?.actors || []).find((a: any) => a?.adjacent && a?.talkable);
    if (adjTalk) return `talk ${adjTalk.id}`;
  }

  // Walk toward an unvisited cardinal neighbor
  const pos = obs?.position;
  const tm = obs?.terrainMap;
  if (pos && tm && Array.isArray(tm.rows)) {
    const ox = typeof tm.originX === "number" ? tm.originX : 0;
    const oy = typeof tm.originY === "number" ? tm.originY : 0;
    const px = pos.x - ox;
    const py = pos.y - oy;
    const legend: Record<string, string> = tm.legend || {};
    const dirs: Array<[string, number, number]> = [
      ["north", 0, -1],
      ["east", 1, 0],
      ["south", 0, 1],
      ["west", -1, 0],
    ];
    const openDirs: Array<{ dir: string; unvisited: boolean }> = [];
    for (const [dir, dx, dy] of dirs) {
      const row = tm.rows[py + dy];
      if (typeof row !== "string") continue;
      const ch = row[px + dx];
      if (!ch || ch === "#" || ch === " ") continue;
      const label = legend[ch] ? String(legend[ch]).toLowerCase() : "";
      if (/\bwall\b|\bvoid\b|\bwater\b|\bcliff\b/.test(label)) continue;
      const key = `${pos.area}:${pos.x + dx},${pos.y + dy}`;
      openDirs.push({ dir, unvisited: !visitedPos.has(key) });
    }
    const unvisited = openDirs.filter((d) => d.unvisited);
    if (unvisited.length > 0) return unvisited[turnIdx % unvisited.length].dir;
    if (openDirs.length > 0) return openDirs[turnIdx % openDirs.length].dir;
  }

  const dirs = ["north", "east", "south", "west"];
  return dirs[turnIdx % dirs.length];
}

function stateSignature(obs: any): string {
  const pos = obs?.position;
  return `${obs?.screen}|${pos?.area}|${pos?.x},${pos?.y}|menu=${(obs?.menu || []).length}|ask=${obs?.ask?.speaker || ""}|fight=${obs?.fight?.round || ""}`;
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  fs.mkdirSync(path.dirname(path.resolve(args.out)), { recursive: true });

  const client = new TalesLiveClient(args.talesBin, args.instance);
  console.log(
    `[collect] campaign=${args.campaign} seed=${args.seed} turns=${args.turns} player=${args.player} interp=${args.interpreter} split=${args.split} out=${args.out}`,
  );

  const spawnRes = client.spawn(args.workspace, args.campaign, args.seed);
  if (!spawnRes.ok) {
    throw new Error(`playtest spawn failed: ${JSON.stringify(spawnRes)}`);
  }

  let totalSaved = 0;
  const counts: Record<string, number> = { command: 0, clarify: 0, unmapped_intent: 0 };
  let totalDropped = 0;
  let totalCorrected = 0;
  const visitedPos = new Set<string>();
  const recentUtterances: string[] = [];
  let lastOutput = String(spawnRes.startOutput || "");

  try {
    if (args.superhot) {
      client.play("superhot on");
    }

    for (let turn = 1; turn <= args.turns; turn++) {
      const obs = client.observe();
      if (obs.ended || obs.status?.ended || (typeof obs.endedText === "string" && obs.endedText.trim().length > 0)) {
        console.log(`[collect] Campaign ended at turn ${turn}; stopping early.`);
        break;
      }

      const pos = obs.position;
      if (pos) {
        visitedPos.add(`${pos.area}:${pos.x},${pos.y}`);
      }

      const roomContext = formatParserRoomContext(obs);
      const humanView = formatHumanPlayerView(obs, lastOutput);
      const persona = PERSONAS[(turn - 1) % PERSONAS.length];

      // Attempt atomic probe save on normal play screen
      let canRollback = false;
      const isPlainPlay =
        obs.screen === "play" &&
        !obs.ask &&
        (!Array.isArray(obs.menu) || obs.menu.length === 0) &&
        !obs.shop &&
        !obs.tavern &&
        !obs.temple &&
        !obs.vault &&
        !obs.training;

      if (isPlainPlay) {
        const sv = client.playAndVerify(["save probe"]);
        canRollback = sv.accepted;
      }

      // Role 1: Messy Roleplaying Player generates batch of utterances
      let playerItems: Array<{ utterance: string; intent_hint?: string; advance?: boolean }> = [];
      try {
        const rawPlayer = await callProvider(
          args.player,
          PLAYER_SYSTEM_PROMPT,
          buildPlayerPrompt(humanView, persona, args.batchSize, recentUtterances),
          0.85,
        );
        const arr = extractJsonArray(rawPlayer);
        playerItems = arr
          .filter((x) => x && typeof x.utterance === "string" && x.utterance.trim().length >= 2)
          .slice(0, args.batchSize)
          .map((x) => ({
            utterance: String(x.utterance).trim(),
            intent_hint: typeof x.intent_hint === "string" ? x.intent_hint : undefined,
            advance: Boolean(x.advance),
          }));
      } catch (err: any) {
        console.error(`[collect] turn ${turn} player error: ${err?.message || err}`);
        const fb = pickExplorerFallback(obs, visitedPos, turn);
        lastOutput = client.play(fb).output;
        continue;
      }

      if (playerItems.length === 0) {
        const fb = pickExplorerFallback(obs, visitedPos, turn);
        lastOutput = client.play(fb).output;
        continue;
      }

      const utterances = playerItems.map((p) => p.utterance);
      for (const u of utterances) recentUtterances.push(u);

      // Role 2: Teacher Interpreter translates batch
      let interpMap = new Map<number, RouterOutput>();
      try {
        const rawInterp = await callProvider(
          args.interpreter,
          PARSER_SYSTEM_PROMPT,
          buildBatchInterpreterPrompt(roomContext, utterances),
          0.1,
        );
        const arr = extractJsonArray(rawInterp);
        for (let i = 0; i < arr.length; i++) {
          const item = arr[i];
          const idx = typeof item?.index === "number" ? item.index : i;
          const parsed = parseRouterOutput(JSON.stringify(item));
          if (parsed.ok && idx >= 0 && idx < utterances.length) {
            interpMap.set(idx, parsed.value);
          }
        }
      } catch (err: any) {
        console.error(`[collect] turn ${turn} interpreter error: ${err?.message || err}`);
        const fb = pickExplorerFallback(obs, visitedPos, turn);
        lastOutput = client.play(fb).output;
        continue;
      }

      // Live execution verification for all `command` items
      const verified = new Map<number, { label: RouterOutput; corrected: boolean; execVerified: boolean }>();
      const failures: Array<{ index: number; utterance: string; failedCmds: string[]; refusal: string }> = [];

      for (let i = 0; i < utterances.length; i++) {
        const label = interpMap.get(i);
        if (!label) {
          totalDropped++;
          continue;
        }
        if (label.kind === "command") {
          if (!label.cmds.every((c) => isSafeMetaCommand(c, utterances[i]))) {
            totalDropped++;
            continue;
          }
          if (canRollback) {
            client.play("load probe");
            if (args.superhot) client.play("superhot on");
            const check = client.playAndVerify(label.cmds);
            if (check.accepted) {
              verified.set(i, { label, corrected: false, execVerified: true });
            } else {
              failures.push({
                index: i,
                utterance: utterances[i],
                failedCmds: label.cmds,
                refusal: check.refusal || "refused",
              });
            }
          } else if (isStructurallyValidWithoutRollback(obs, label.cmds)) {
            verified.set(i, { label, corrected: false, execVerified: false });
          } else {
            totalDropped++;
          }
        } else if (label.kind === "unmapped_intent") {
          // Guard against false unmapped_intent when an exact adjacent verb is available
          if (hasDirectAvailableVerb(obs, label.verb, label.target)) {
            totalDropped++;
          } else {
            verified.set(i, { label, corrected: false, execVerified: false });
          }
        } else {
          verified.set(i, { label, corrected: false, execVerified: false });
        }
      }

      // 1 self-correction pass for any refused commands
      if (failures.length > 0) {
        try {
          const rawFix = await callProvider(
            args.interpreter,
            PARSER_SYSTEM_PROMPT,
            buildCorrectionPrompt(roomContext, failures),
            0.1,
          );
          const fixArr = extractJsonArray(rawFix);
          for (const item of fixArr) {
            const idx = typeof item?.index === "number" ? item.index : -1;
            if (idx < 0 || idx >= utterances.length) continue;
            const parsed = parseRouterOutput(JSON.stringify(item));
            if (!parsed.ok) {
              totalDropped++;
              continue;
            }
            const fixed = parsed.value;
            if (fixed.kind === "command") {
              if (!fixed.cmds.every((c) => isSafeMetaCommand(c, utterances[idx]))) {
                totalDropped++;
                continue;
              }
              if (canRollback) {
                client.play("load probe");
                if (args.superhot) client.play("superhot on");
                const recheck = client.playAndVerify(fixed.cmds);
                if (recheck.accepted) {
                  verified.set(idx, { label: fixed, corrected: true, execVerified: true });
                  totalCorrected++;
                } else {
                  totalDropped++;
                }
              } else {
                totalDropped++;
              }
            } else if (fixed.kind === "unmapped_intent") {
              if (!hasDirectAvailableVerb(obs, fixed.verb, fixed.target)) {
                verified.set(idx, { label: fixed, corrected: true, execVerified: false });
                totalCorrected++;
              } else {
                totalDropped++;
              }
            } else {
              verified.set(idx, { label: fixed, corrected: true, execVerified: false });
              totalCorrected++;
            }
          }
        } catch (err: any) {
          console.error(`[collect] turn ${turn} self-correction error: ${err?.message || err}`);
          totalDropped += failures.length;
        }
      }

      // Write all verified examples immediately to JSONL
      let turnSaved = 0;
      const linesToAppend: string[] = [];
      for (let i = 0; i < utterances.length; i++) {
        const entry = verified.get(i);
        if (!entry) continue;
        const row = {
          schema: "tales-parser-v1",
          split: args.split,
          campaign: args.campaign,
          seed: args.seed,
          turn,
          screen: obs.screen || "play",
          area: pos?.area ? stripModulePrefix(pos.area) : null,
          persona: persona.id,
          playerProvider: args.player,
          interpreterProvider: args.interpreter,
          utterance: utterances[i],
          roomContext,
          label: entry.label,
          execVerified: entry.execVerified,
          selfCorrected: entry.corrected,
        };
        linesToAppend.push(JSON.stringify(row));
        counts[entry.label.kind] = (counts[entry.label.kind] || 0) + 1;
        totalSaved++;
        turnSaved++;
      }
      if (linesToAppend.length > 0) {
        fs.appendFileSync(args.out, `${linesToAppend.join("\n")}\n`, "utf8");
      }

      // Advance the live game state so the next turn visits a fresh state
      if (canRollback) {
        client.play("load probe");
        if (args.superhot) client.play("superhot on");
      }
      const beforeSig = stateSignature(obs);
      let advanced = false;

      // Prefer a verified advance command first, then any verified non-look command
      const advanceCandidates: string[][] = [];
      for (let i = 0; i < playerItems.length; i++) {
        const v = verified.get(i);
        if (v && v.label.kind === "command") {
          const isReadOnly = v.label.cmds.every((c) => /^(look|map|journal|codex|inv|status|help)\b/i.test(c));
          if (playerItems[i].advance && !isReadOnly) {
            advanceCandidates.unshift(v.label.cmds);
          } else if (!isReadOnly) {
            advanceCandidates.push(v.label.cmds);
          }
        }
      }

      for (const cand of advanceCandidates.slice(0, 2)) {
        const res = client.playAndVerify(cand);
        lastOutput = res.lastOutput;
        if (res.accepted) {
          const afterObs = client.observe();
          if (stateSignature(afterObs) !== beforeSig) {
            advanced = true;
            break;
          }
        }
      }

      if (!advanced) {
        const fb = pickExplorerFallback(obs, visitedPos, turn);
        const fbRes = client.play(fb);
        lastOutput = fbRes.output;
        // Take a second explorer step if still on same tile to cover more rooms
        const afterObs = client.observe();
        if (stateSignature(afterObs) === beforeSig) {
          const fb2 = pickExplorerFallback(afterObs, visitedPos, turn + 1);
          lastOutput = client.play(fb2).output;
        }
      }

      console.log(
        `[collect] ${args.campaign} t=${turn}/${args.turns} persona=${persona.id} saved=+${turnSaved} (total=${totalSaved}: cmd=${counts.command} clr=${counts.clarify} unm=${counts.unmapped_intent} fix=${totalCorrected} drop=${totalDropped})`,
      );
    }
  } finally {
    client.stop();
  }

  console.log(
    `[collect] DONE ${args.campaign}: saved=${totalSaved} (cmd=${counts.command}, clarify=${counts.clarify}, unmapped=${counts.unmapped_intent}, corrected=${totalCorrected}, dropped=${totalDropped}) -> ${args.out}`,
  );
}

main().catch((err) => {
  console.error("[collect] FATAL:", err);
  process.exit(1);
});
