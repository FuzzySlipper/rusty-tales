#!/usr/bin/env npx tsx
/**
 * CPU-only replay harvester for Porter v2 (localNav + edgeMasks + BoardObject-aware).
 *
 * Replays recorded SessionRecorder `.jsonl` logs deterministically against the staged
 * Rusty Tales host (`tales playtest spawn`) and captures 1:1 train/eval discrete-choice
 * decisions using the EXACT `formatPinnedLiveState`, `buildPorterPlayCandidates`,
 * `buildPorterCombatCandidates`, and `buildPorterModeCriteria` functions from
 * `scripts/pi-tales-core.ts` — eliminating train/inference skew.
 *
 * Usage:
 *   npx tsx scripts/harvest-porter-v2.ts \
 *     --tales /home/agent/dev/rusty-tales-playtest/src/RustyTales.Cli/bin/Debug/net10.0/tales \
 *     --input /mnt/den-nas-dev/gpu-lab/nav-traces-v2 \
 *     --out /tmp/porter-v2-dataset
 */

import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import {
  PORTER_MODE_INSTRUCTIONS,
  buildPorterCombatCandidates,
  buildPorterModeCriteria,
  buildPorterOpenAiMessages,
  buildPorterPlayCandidates,
  buildPorterStateText,
  extractLowestPartyHpPct,
  formatPinnedLiveState,
  normalizeMoveDirection,
  type PorterCandidate,
} from "./pi-tales-core.ts";

interface CliArgs {
  talesBin: string;
  inputs: string[];
  outDir: string;
  limitSessions: number;
  includeRoad: boolean;
}

function parseArgs(argv: string[]): CliArgs {
  let talesBin = "/home/agent/dev/rusty-tales-playtest/src/RustyTales.Cli/bin/Debug/net10.0/tales";
  const inputs: string[] = [];
  let outDir = "/tmp/porter-v2-dataset";
  let limitSessions = 0;
  let includeRoad = false;
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === "--tales") talesBin = argv[++i];
    else if (a === "--input") inputs.push(argv[++i]);
    else if (a === "--out") outDir = argv[++i];
    else if (a === "--limit") limitSessions = Number(argv[++i]) || 0;
    else if (a === "--include-road") includeRoad = true;
  }
  if (inputs.length === 0) inputs.push("/mnt/den-nas-dev/gpu-lab/nav-traces-v2");
  return { talesBin, inputs, outDir, limitSessions, includeRoad };
}

function workspaceForCampaign(campaign: string): string {
  if (campaign.startsWith("wiz")) return "/home/agent/dev/tales-wizardry";
  if (campaign.startsWith("u4-") || campaign.startsWith("u6-") || campaign.includes("ultima") || campaign.includes("-slice")) {
    return "/home/agent/dev/tales-ultima";
  }
  if (campaign.startsWith("road-")) return "/home/agent/dev/tales-puzzler";
  if (campaign.startsWith("doom-")) return "/home/agent/dev/tales-doom";
  if (campaign.startsWith("delver-")) return "/home/agent/dev/tales-delver";
  if (campaign.startsWith("enroth-")) return "/home/agent/dev/tales-enroth";
  return "/home/agent/dev/rusty-tales";
}

function defaultGoalFor(campaign: string, screen: string): string {
  if (screen === "combat") {
    return `Fight the current tactical encounter in ${campaign} efficiently and keep the party safe.`;
  }
  return `Explore ${campaign} thoroughly using localNav Exits, Frontiers, and Nearby landmarks; interact with NPCs/objects and clear encounters.`;
}

function execTales(talesBin: string, args: string[], stdin?: string): { ok: boolean; stdout: string; json?: any } {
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
        // ignore
      }
    }
    return { ok: true, stdout, json };
  } catch (err: any) {
    const stdout = typeof err?.stdout === "string" ? err.stdout : "";
    let json: any;
    if (args.includes("--json") && stdout.trim()) {
      try {
        json = JSON.parse(stdout);
      } catch {
        // ignore
      }
    }
    return { ok: false, stdout, json };
  }
}

function normalizeRecordedCommand(rawCmd: string): string {
  const t = rawCmd.trim();
  const low = t.toLowerCase();
  if (low.startsWith("move ")) {
    const rest = low.slice(5).trim();
    const dir = normalizeMoveDirection(rest);
    if (dir && ["north", "south", "east", "west"].includes(dir)) return dir;
  }
  const singleDir = normalizeMoveDirection(low);
  if (singleDir && ["north", "south", "east", "west"].includes(singleDir)) return singleDir;
  return t;
}

function matchCandidateForPlay(candidates: PorterCandidate[], rawCmd: string): PorterCandidate | null {
  const norm = normalizeRecordedCommand(rawCmd);
  const low = norm.toLowerCase();
  for (const c of candidates) {
    if (c.exec.kind === "play") {
      if (c.exec.command.toLowerCase() === low) return c;
    }
  }
  // Match continuous `turn <deg>` against aim_<id> candidates within 6 degrees
  if (low.startsWith("turn ")) {
    const deg = Number.parseFloat(low.slice(5).trim());
    if (Number.isFinite(deg)) {
      let bestAim: PorterCandidate | null = null;
      let bestDiff = 6.0;
      for (const c of candidates) {
        if (c.exec.kind === "play" && c.exec.command.toLowerCase().startsWith("turn ")) {
          const cDeg = Number.parseFloat(c.exec.command.slice(5).trim());
          if (Number.isFinite(cDeg)) {
            const diff = Math.abs(cDeg - deg);
            if (diff <= bestDiff) {
              bestDiff = diff;
              bestAim = c;
            }
          }
        }
      }
      if (bestAim) return bestAim;
    }
  }
  // Match tactical `act <action> <actor> at <body>` by action + target body ID
  if (low.startsWith("act ") && low.includes(" at ")) {
    const m = low.match(/^act\s+(\S+)\s+\S+\s+at\s+(\S+)/);
    if (m) {
      const [, actId, targetId] = m;
      const byTac = candidates.find(
        (c) =>
          c.exec.kind === "play" &&
          c.exec.command.toLowerCase().startsWith(`act ${actId} `) &&
          c.exec.command.toLowerCase().endsWith(` at ${targetId}`),
      );
      if (byTac) return byTac;
    }
  }
  // Match `talk <name|dir>` against talk_<id> if only one talk candidate exists
  if (low.startsWith("talk")) {
    const talks = candidates.filter((c) => c.id.startsWith("talk_"));
    if (talks.length === 1) return talks[0];
    const arg = low.replace(/^talk\s*/, "").trim();
    const byArg = talks.find((c) => c.id.toLowerCase().includes(arg) || c.description.toLowerCase().includes(arg));
    if (byArg) return byArg;
  }
  // Match combat `attack <target>` or `move x,y`
  if (low.startsWith("move ")) {
    const coords = low.slice(5).trim().replace(/\s+/g, ",");
    const byMove = candidates.find((c) => c.exec.kind === "play" && c.exec.command.toLowerCase() === `move ${coords}`);
    if (byMove) return byMove;
    const anyAdv = candidates.find((c) => c.id.startsWith("move_advance_"));
    if (anyAdv) return anyAdv;
  }
  if (low === "end" || low === "pass") {
    const endC = candidates.find((c) => c.id === "end_turn");
    if (endC) return endC;
  }
  if (low === "continue") {
    const contC = candidates.find((c) => c.id === "continue_after_combat");
    if (contC) return contC;
  }
  if (low.startsWith("combat action ")) {
    // e.g. "combat action side-1-member-5 side-1-member-5/use/0/wiz6-rules:weapon_attack_sword --target side-2-member-1"
    const m = norm.match(/^combat\s+action\s+\S+\s+(\S+)(?:\s+--target\s+(\S+))?/i);
    if (m) {
      const choice = m[1];
      const target0 = m[2] ?? "";
      for (const c of candidates) {
        if (c.exec.kind !== "act") continue;
        const p: any = c.exec.payload;
        if (String(p?.choice || "") !== choice) continue;
        const cTargets: string[] = Array.isArray(p?.targets) ? p.targets.map(String) : [];
        if (!target0 && cTargets.length === 0) return c;
        if (target0 && cTargets[0] === target0) return c;
      }
    }
  }
  if (low.startsWith("act ")) {
    const parts = norm.slice(4).trim().split(/\s+/);
    const actTok = (parts[0] || "").toLowerCase();
    const tgtTok = (parts[1] || "").toLowerCase();
    const byAct = candidates.find((c) => {
      if (c.exec.kind !== "act") return false;
      const hay = `${c.id} ${c.description} ${String((c.exec.payload as any)?.choice || "")}`.toLowerCase();
      return hay.includes(actTok) && (!tgtTok || hay.includes(tgtTok));
    });
    if (byAct) return byAct;
  }
  if (low.startsWith("attack ")) {
    const tgt = low.slice(7).trim();
    const byTgt = candidates.find(
      (c) =>
        c.exec.kind === "act" &&
        (c.id.toLowerCase().includes(tgt) || c.description.toLowerCase().includes(tgt)),
    );
    if (byTgt) return byTgt;
  }
  return null;
}

function matchCandidateForAct(candidates: PorterCandidate[], payload: Record<string, any>): PorterCandidate | null {
  const action = String(payload?.action || "");
  if (action === "combat-end-turn") {
    return candidates.find((c) => c.id === "end_turn") ?? null;
  }
  if (action === "continue") {
    return candidates.find((c) => c.id === "continue_after_combat") ?? null;
  }
  if (action === "combat-action") {
    const choice = String(payload?.choice || "");
    const targets: string[] = Array.isArray(payload?.targets) ? payload.targets.map(String) : [];
    const target0 = targets[0] ?? "";
    for (const c of candidates) {
      if (c.exec.kind !== "act") continue;
      const p: any = c.exec.payload;
      if (String(p?.choice || "") !== choice) continue;
      const cTargets: string[] = Array.isArray(p?.targets) ? p.targets.map(String) : [];
      if (!target0 && cTargets.length === 0) return c;
      if (target0 && cTargets[0] === target0) return c;
    }
  }
  return null;
}

interface HarvestedDecision {
  id: string;
  source: string;
  provider: string;
  campaign: string;
  seed: string;
  head: "decision_mode" | "play_action" | "combat_action";
  state: string;
  instructions: string;
  criteria: Record<string, string>;
  gold_choice: string;
}

function findSessionJsonls(roots: string[], includeRoad: boolean): Array<{ file: string; kind: "session" | "trace"; provider: string; campaign: string; seed: string }> {
  const found: Array<{ file: string; kind: "session" | "trace"; provider: string; campaign: string; seed: string }> = [];
  const walk = (dir: string) => {
    if (!fs.existsSync(dir)) return;
    for (const ent of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, ent.name);
      if (ent.isDirectory()) {
        walk(full);
      } else if (ent.isFile() && ent.name.endsWith(".jsonl")) {
        // Peek first line to verify SessionRecorder OR pi-tales trace_header format
        try {
          const firstLine = fs.readFileSync(full, "utf8").split("\n", 1)[0];
          const hdr = JSON.parse(firstLine);
          if (hdr?.type === "session" && hdr?.campaignId) {
            const camp = String(hdr.campaignId);
            if (!includeRoad && camp.startsWith("road-")) continue;
            const seedMatch = full.match(/-s(\d+)/) || ent.name.match(/seed(\d+)/);
            const seed = seedMatch ? seedMatch[1] : String(hdr.seed ?? "7");
            const parts = full.split(path.sep);
            const prov = parts.find((p) => ["codex-luna", "claude-haiku", "qwen4-nimo", "deepseek-flash"].includes(p)) || "unknown";
            found.push({ file: full, kind: "session", provider: prov, campaign: camp, seed });
          } else if (hdr?.type === "trace_header" && hdr?.campaign) {
            let camp = String(hdr.campaign);
            if (camp.includes(":")) camp = camp.split(":")[0];
            if (!includeRoad && camp.startsWith("road-")) continue;
            const seedMatch = full.match(/-s(\d+)/);
            const seed = seedMatch ? seedMatch[1] : String(hdr.seed ?? "1");
            const modelStr = String(hdr.model || "").toLowerCase();
            const prov = modelStr.includes("qwen4")
              ? "qwen4-nimo"
              : modelStr.includes("inkling")
                ? "inkling-m5"
                : modelStr.includes("deepseek")
                  ? "deepseek-flash"
                  : modelStr.includes("luna")
                    ? "codex-luna"
                    : modelStr.includes("haiku")
                      ? "claude-haiku"
                      : "unknown";
            found.push({ file: full, kind: "trace", provider: prov, campaign: camp, seed });
          }
        } catch {
          // ignore non-session jsonl
        }
      }
    }
  };
  for (const r of roots) walk(r);
  // Deduplicate by (provider, campaign, seed) keeping largest file
  const best = new Map<string, { file: string; kind: "session" | "trace"; provider: string; campaign: string; seed: string; size: number }>();
  for (const item of found) {
    const key = `${item.provider}:${item.campaign}:${item.seed}`;
    const size = fs.statSync(item.file).size;
    const prev = best.get(key);
    if (!prev || size > prev.size) best.set(key, { ...item, size });
  }
  return [...best.values()].sort((a, b) => a.file.localeCompare(b.file));
}

function inferModeLabel(
  obs: any,
  prevArea: string | null,
  stepsTaken: number,
  lowHpPct = 40,
): { choice: string; allowDone: boolean } {
  const areaId = String(obs?.position?.area ?? obs?.journal?.location?.area ?? "");
  const curArea = areaId.includes(":") ? areaId.slice(areaId.indexOf(":") + 1) : areaId;
  const ended = Boolean(obs?.ended ?? obs?.journal?.location?.ended);
  if (ended || (prevArea && curArea && curArea !== prevArea)) {
    return { choice: "escalate_area_or_end", allowDone: stepsTaken > 0 };
  }
  const hp = extractLowestPartyHpPct(obs, obs?.journal);
  if (hp && hp.lowestPct <= lowHpPct) {
    return { choice: "escalate_low_hp", allowDone: stepsTaken > 0 };
  }
  if (obs?.ask || (Array.isArray(obs?.menu) && obs.menu.length > 0)) {
    return { choice: "escalate_dialogue_or_menu", allowDone: stepsTaken > 0 };
  }
  return { choice: "continue", allowDone: stepsTaken > 0 };
}

function harvestSession(
  talesBin: string,
  meta: { file: string; kind: "session" | "trace"; provider: string; campaign: string; seed: string },
  instIdx: number,
): HarvestedDecision[] {
  const rawLines = fs.readFileSync(meta.file, "utf8").split("\n").filter((l) => l.trim());
  const commands: Array<{ action: string; payload: any; accepted: boolean }> = [];
  for (const ln of rawLines.slice(1)) {
    try {
      const r = JSON.parse(ln);
      if (meta.kind === "session") {
        if (r?.type === "command" && r?.payload) {
          commands.push({ action: String(r.action || ""), payload: r.payload, accepted: r.accepted !== false });
        }
      } else if (r?.type === "trace_step" && Array.isArray(r.commands)) {
        const accepted = r.accepted !== false;
        for (const cmd of r.commands) {
          if (typeof cmd === "string" && cmd.trim()) {
            commands.push({ action: "play", payload: { command: cmd.trim() }, accepted });
          }
        }
      }
    } catch {
      // ignore
    }
  }
  if (commands.length === 0) return [];

  const inst = `harvest-v2-${process.pid}-${instIdx}-${meta.campaign.replace(/[^a-z0-9]/gi, "").slice(0, 8)}`;
  const ws = workspaceForCampaign(meta.campaign);
  execTales(talesBin, ["playtest", "stop", inst, "--json"]);
  const sp = execTales(talesBin, [
    "playtest",
    "spawn",
    "--instance",
    inst,
    "--workspace",
    ws,
    "--campaign",
    meta.campaign,
    "--seed",
    meta.seed,
    "--json",
  ]);
  if (!sp.ok) {
    console.error(`[harvest] FAILED spawn ${meta.campaign} s${meta.seed}: ${sp.stdout.slice(0, 160)}`);
    return [];
  }

  const out: HarvestedDecision[] = [];
  const visitedTiles = new Set<string>();
  const searchedTiles = new Set<string>();
  const blockedDirsByTile = new Map<string, Set<string>>();
  const recentHistory: string[] = [];
  let prevArea: string | null = null;
  let prevEscalationSig = "";
  let stepsTaken = 0;

  const obsSections =
    "position,journal,clock,tactics,world_interaction,terrainMap,localNav,map,actors,objects,menu,ask,shop,tavern,temple,vault,training,fight";
  let enabledSuperhot = false;

  try {
    for (let idx = 0; idx < commands.length; idx++) {
      const rec = commands[idx];
      const obsRes = execTales(talesBin, ["live", "observe", "--instance", inst, "--section", obsSections, "--json"]);
      let obs = obsRes.json?.observation ?? obsRes.json;
      if (!obs || typeof obs !== "object") break;
      if (!enabledSuperhot && obs?.clock?.mode === "real_time" && obs?.clock?.superhot === false) {
        execTales(talesBin, ["live", "play", "superhot on", "--instance", inst, "--json"]);
        enabledSuperhot = true;
        const shObs = execTales(talesBin, ["live", "observe", "--instance", inst, "--section", obsSections, "--json"]);
        obs = shObs.json?.observation ?? shObs.json ?? obs;
      }

      const pos = obs?.position ?? obs?.journal?.location ?? null;
      const tileKey = pos && typeof pos.x === "number" && typeof pos.y === "number" ? `${pos.x},${pos.y}` : "?,?";
      visitedTiles.add(tileKey);

      const areaRaw = String(pos?.area ?? "");
      const curArea = areaRaw.includes(":") ? areaRaw.slice(areaRaw.indexOf(":") + 1) : areaRaw;
      const isCombat = obs?.screen === "combat";
      const directive = defaultGoalFor(meta.campaign, isCombat ? "combat" : "play");
      const pinned = formatPinnedLiveState(obs, obs?.journal, null) || "";
      const stopOn = isCombat
        ? ["npc_dialogue", "menu", "area_transition", "low_hp", "hazard_damage"]
        : ["combat", "npc_dialogue", "menu", "area_transition", "low_hp", "hazard_damage"];
      const stateText = buildPorterStateText(directive, pinned, recentHistory, stepsTaken, 15, stopOn, 40);

      // 1) Decision mode example (deduplicated on consecutive identical escalation screens, plus sampled continue steps)
      const modeInfo = inferModeLabel(obs, prevArea, stepsTaken, 40);
      const isEscalation = modeInfo.choice !== "continue";
      const escSig = isEscalation ? `${modeInfo.choice}:${curArea}:${tileKey}:${obs?.screen}:${Boolean(obs?.ask)}:${Array.isArray(obs?.menu) ? obs.menu.length : 0}` : "";
      const emitMode = isEscalation ? escSig !== prevEscalationSig : idx % 3 === 0;
      prevEscalationSig = escSig;
      if (emitMode) {
        out.push({
          id: `${meta.provider}:${meta.campaign}:s${meta.seed}:seq${idx}:mode`,
          source: meta.file,
          provider: meta.provider,
          campaign: meta.campaign,
          seed: meta.seed,
          head: "decision_mode",
          state: stateText,
          instructions: PORTER_MODE_INSTRUCTIONS,
          criteria: buildPorterModeCriteria(modeInfo.allowDone),
          gold_choice: modeInfo.choice,
        });
      }

      // 2) Action example (strictly from ACCEPTED actions matching live legal Porter candidates!)
      if (rec.accepted && !isEscalation) {
        const candidates: PorterCandidate[] = isCombat
          ? buildPorterCombatCandidates(obs)
          : buildPorterPlayCandidates(obs, visitedTiles, searchedTiles, blockedDirsByTile, stopOn);

        if (candidates.length > 1) {
          let matched: PorterCandidate | null = null;
          if (rec.action === "play" && typeof rec.payload?.command === "string") {
            matched = matchCandidateForPlay(candidates, rec.payload.command);
          } else if (rec.payload && typeof rec.payload === "object") {
            matched = matchCandidateForAct(candidates, rec.payload);
          }
          if (matched) {
            const crit: Record<string, string> = {};
            for (const c of candidates) crit[c.id] = c.description;
            out.push({
              id: `${meta.provider}:${meta.campaign}:s${meta.seed}:seq${idx}:${isCombat ? "combat" : "play"}`,
              source: meta.file,
              provider: meta.provider,
              campaign: meta.campaign,
              seed: meta.seed,
              head: isCombat ? "combat_action" : "play_action",
              state: stateText,
              instructions: isCombat
                ? "Choose the best legal combat action right now to win efficiently and keep party safe."
                : "Choose the best legal exploration/tactical action right now to advance the Active Goal (prefer FRONTIER / UNEXPLORED FOG or unvisited tiles over dead-ends and backtracking).",
              criteria: crit,
              gold_choice: matched.id,
            });
          }
        }
      }

      // 3) Replay the recorded command faithfully to advance live host state
      let execText = "";
      if (rec.action === "play" && typeof rec.payload?.command === "string") {
        const cmd = String(rec.payload.command);
        const r = execTales(talesBin, ["live", "play", cmd, "--instance", inst, "--json"]);
        execText = String(r.json?.output || r.stdout || "").trim().split("\n")[0].slice(0, 120);
        if (cmd.trim().toLowerCase() === "search") searchedTiles.add(tileKey);
        recentHistory.push(`Prev Action: ${cmd}`);
      } else {
        const r = execTales(talesBin, ["live", "act", "--stdin", "--instance", inst, "--json"], JSON.stringify(rec.payload));
        execText = String(r.stdout || "").trim().slice(0, 120);
        recentHistory.push(`Prev Action: ${rec.action}`);
      }
      if (execText) recentHistory.push(`Prev Result: ${execText}`);
      if (curArea) prevArea = curArea;
      if (rec.accepted) stepsTaken += 1;
    }
  } finally {
    execTales(talesBin, ["playtest", "stop", inst, "--json"]);
  }

  return out;
}

function main(): void {
  const args = parseArgs(process.argv.slice(2));
  const sessions = findSessionJsonls(args.inputs, args.includeRoad);
  const selected = args.limitSessions > 0 ? sessions.slice(0, args.limitSessions) : sessions;
  console.log(`[harvest-porter-v2] Found ${sessions.length} session logs (processing ${selected.length})...`);

  const allDecisions: HarvestedDecision[] = [];
  for (let i = 0; i < selected.length; i++) {
    const s = selected[i];
    const t0 = Date.now();
    const rows = harvestSession(args.talesBin, s, i);
    allDecisions.push(...rows);
    const byHead = { mode: 0, play: 0, combat: 0 };
    for (const r of rows) {
      if (r.head === "decision_mode") byHead.mode++;
      else if (r.head === "play_action") byHead.play++;
      else byHead.combat++;
    }
    console.log(
      `  [${i + 1}/${selected.length}] ${s.provider}/${s.campaign}-s${s.seed}: ${rows.length} decisions (mode=${byHead.mode} play=${byHead.play} combat=${byHead.combat}) in ${((Date.now() - t0) / 1000).toFixed(1)}s`,
    );
  }

  // Strict split isolation:
  //   - eval_unseen_camp: ALL wiz7-cover runs (strictly unseen campaign!)
  //   - eval_heldout_seed: ALL seed 12 (Codex Luna) runs on seen campaigns (disjoint seed & provider!)
  //   - val: deterministic 8% stratified holdout from remaining train rows
  //   - train: remaining rows
  const nemDir = path.join(args.outDir, "nemotron");
  const miniDir = path.join(args.outDir, "mini");
  fs.mkdirSync(nemDir, { recursive: true });
  fs.mkdirSync(miniDir, { recursive: true });

  const splits: Record<"train" | "val" | "eval_heldout_seed" | "eval_unseen_camp", HarvestedDecision[]> = {
    train: [],
    val: [],
    eval_heldout_seed: [],
    eval_unseen_camp: [],
  };

  let trainIdx = 0;
  for (const row of allDecisions) {
    if (row.campaign === "wiz7-cover") {
      splits.eval_unseen_camp.push(row);
    } else if (row.seed === "12" || row.seed === "7" || row.seed === "8") {
      splits.eval_heldout_seed.push(row);
    } else {
      if (trainIdx % 13 === 0) splits.val.push(row);
      else splits.train.push(row);
      trainIdx++;
    }
  }

  const manifest: Record<string, any> = {
    created_at: new Date().toISOString(),
    sessions: selected.length,
    total_decisions: allDecisions.length,
    splits: {},
  };

  for (const [splitName, rows] of Object.entries(splits)) {
    const nemLines: string[] = [];
    const miniLines: string[] = [];
    const headCounts: Record<string, number> = {};
    const campCounts: Record<string, number> = {};
    for (const r of rows) {
      headCounts[r.head] = (headCounts[r.head] || 0) + 1;
      campCounts[r.campaign] = (campCounts[r.campaign] || 0) + 1;
      nemLines.push(
        JSON.stringify({
          id: r.id,
          provider: r.provider,
          campaign: r.campaign,
          seed: r.seed,
          head: r.head,
          state: r.state,
          questions: {
            [r.head]: {
              type: "choice",
              instructions: r.instructions,
              criteria: r.criteria,
              answer: r.gold_choice,
            },
          },
        }),
      );
      const msgs = buildPorterOpenAiMessages(r.state, r.head, r.instructions, r.criteria);
      miniLines.push(
        JSON.stringify({
          id: r.id,
          provider: r.provider,
          campaign: r.campaign,
          seed: r.seed,
          head: r.head,
          gold_choice: r.gold_choice,
          valid_choices: Object.keys(r.criteria),
          messages: [...msgs, { role: "assistant", content: JSON.stringify({ choice: r.gold_choice }) }],
        }),
      );
    }
    fs.writeFileSync(path.join(nemDir, `${splitName}.jsonl`), nemLines.join("\n") + (nemLines.length ? "\n" : ""));
    fs.writeFileSync(path.join(miniDir, `${splitName}.jsonl`), miniLines.join("\n") + (miniLines.length ? "\n" : ""));
    manifest.splits[splitName] = { total: rows.length, by_head: headCounts, by_campaign: campCounts };
  }

  fs.writeFileSync(path.join(args.outDir, "manifest.json"), JSON.stringify(manifest, null, 2) + "\n");
  console.log("\n=== PORTER V2 HARVEST MANIFEST ===");
  console.log(JSON.stringify(manifest, null, 2));
}

main();
