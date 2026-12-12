/**
 * Pure, dependency-free parsing, stop-on-interrupt movement, and compact state
 * formatting helpers shared by `scripts/pi-tales-harness.ts` and future Pi
 * harness slices (#11618). Kept dependency-free so `node --test` runs directly.
 */

export interface ParsedPlayOutput {
  screen: "play" | "combat" | "other";
  area: string | null;
  x: number | null;
  y: number | null;
  facing: string | null;
  ended: boolean;
  refused: boolean;
  areaTransition: boolean;
  hasMenu: boolean;
  hasAsk: boolean;
  combatEnded: boolean;
  lines: string[];
}

export type MoveStopReason =
  | "completed"
  | "refused"
  | "area_transition"
  | "combat_started"
  | "modal_prompt"
  | "human_interrupt"
  | "ended"
  | "error";

export interface MoveStepRecord {
  step: number;
  direction: string;
  parsed: ParsedPlayOutput;
  rawOutput: string;
}

export interface MoveSequenceOutcome {
  attempted: number;
  completed: number;
  requested: number;
  stoppedReason: MoveStopReason;
  lastParsed: ParsedPlayOutput | null;
  steps: MoveStepRecord[];
  errorMessage?: string;
}

export const MAX_MOVE_STEPS = 20;

const DIRECTION_MAP: Record<string, string> = {
  north: "north",
  n: "north",
  south: "south",
  s: "south",
  east: "east",
  e: "east",
  west: "west",
  w: "west",
  forward: "forward",
  f: "forward",
  back: "back",
  b: "back",
  left: "left",
  l: "left",
  right: "right",
  r: "right",
  around: "around",
};

export function normalizeMoveDirection(raw: string): string | null {
  const key = (raw || "").trim().toLowerCase();
  return DIRECTION_MAP[key] ?? null;
}

export function isDisallowedCheatCommand(command: string): boolean {
  const trimmed = (command || "").trim().toLowerCase();
  return trimmed.startsWith("tales.") || trimmed.startsWith("cmd ");
}

export function parsePlayOutput(rawText: string): ParsedPlayOutput {
  const lines = (rawText || "")
    .replace(/\r\n/g, "\n")
    .split("\n")
    .map((l) => l.trimEnd())
    .filter((l) => l.length > 0);

  let screen: "play" | "combat" | "other" = "other";
  let area: string | null = null;
  let x: number | null = null;
  let y: number | null = null;
  let facing: string | null = null;
  let ended = false;
  let combatEnded = false;

  const header = lines[0] || "";
  const playMatch = header.match(/^Play:\s+(\S+)\s+\[(-?\d+),\s*(-?\d+)\]\s+(\S+)(\s+\[ended\])?/i);
  if (playMatch) {
    screen = "play";
    area = playMatch[1];
    x = Number(playMatch[2]);
    y = Number(playMatch[3]);
    facing = playMatch[4];
    ended = Boolean(playMatch[5]);
  } else if (/^Combat:/i.test(header)) {
    screen = "combat";
    combatEnded = /^Combat:\s+ended\b/i.test(header);
  }

  let refused = false;
  let areaTransition = false;
  let hasMenu = false;
  let hasAsk = false;

  for (const line of lines) {
    const trimmed = line.trim();
    if (/^(Can't:|Refused:|Unknown command\b|Ignored\s+a\s+tales\.command)/i.test(trimmed)) {
      refused = true;
    }
    if (/^Area transition:/i.test(trimmed)) {
      areaTransition = true;
    }
    if (/^Menu\s*\(choose\s+<n>\):/i.test(trimmed)) {
      hasMenu = true;
    }
    if (/^Ask\s+.+\(ask\s+<topic>\s*\|\s*bye\):/i.test(trimmed)) {
      hasAsk = true;
    }
    if (/^The adventure ends\./i.test(trimmed)) {
      ended = true;
    }
  }

  return {
    screen,
    area,
    x,
    y,
    facing,
    ended,
    refused,
    areaTransition,
    hasMenu,
    hasAsk,
    combatEnded,
    lines,
  };
}

export function runMoveStepLoop(
  directions: string[],
  initialArea: string | null,
  initialScreen: string | null,
  executeStep: (direction: string) => { ok: boolean; output: string; error?: string },
  shouldInterrupt?: () => boolean,
): MoveSequenceOutcome {
  let prevArea = initialArea;
  let prevScreen = initialScreen;
  const steps: MoveStepRecord[] = [];
  let completed = 0;
  let lastParsed: ParsedPlayOutput | null = null;
  let stoppedReason: MoveStopReason = "completed";
  let errorMessage: string | undefined;

  for (let i = 0; i < directions.length; i++) {
    if (shouldInterrupt?.()) {
      stoppedReason = "human_interrupt";
      break;
    }

    const dir = directions[i];
    const res = executeStep(dir);
    if (!res.ok) {
      stoppedReason = "error";
      errorMessage = res.error || res.output || `Step ${i + 1} (${dir}) failed.`;
      break;
    }

    const parsed = parsePlayOutput(res.output);
    lastParsed = parsed;
    steps.push({ step: i + 1, direction: dir, parsed, rawOutput: res.output });

    if (parsed.refused) {
      stoppedReason = "refused";
      break;
    }

    completed += 1;

    if (parsed.ended) {
      stoppedReason = "ended";
      break;
    }

    if (parsed.screen === "combat") {
      stoppedReason = "combat_started";
      break;
    }

    if (parsed.areaTransition || (prevArea !== null && parsed.area !== null && parsed.area !== prevArea)) {
      stoppedReason = "area_transition";
      break;
    }

    if (parsed.hasMenu || parsed.hasAsk) {
      stoppedReason = "modal_prompt";
      break;
    }

    if (parsed.area !== null) prevArea = parsed.area;
    if (parsed.screen !== "other") prevScreen = parsed.screen;
  }

  return {
    attempted: steps.length,
    completed,
    requested: directions.length,
    stoppedReason,
    lastParsed,
    steps,
    errorMessage,
  };
}

export function formatInReachSummary(obs: any): string[] {
  const lines: string[] = [];
  if (!obs || typeof obs !== "object") return lines;

  const objects = Array.isArray(obs.objects) ? obs.objects : [];
  const nearObjects = objects.filter((o: any) => o && o.adjacent !== false);
  if (nearObjects.length > 0) {
    const parts = nearObjects.map((o: any) => {
      const verbs = Array.isArray(o.verbs)
        ? o.verbs
            .filter((v: any) => v && v.available !== false)
            .map((v: any) => v.command)
        : [];
      const blocked = Array.isArray(o.verbs)
        ? o.verbs
            .filter((v: any) => v && v.available === false)
            .map((v: any) => `${v.command} [${v.hint || "unavailable"}]`)
        : [];
      const verbList = [...verbs, ...blocked].join(", ");
      return `${o.name} (${o.id} at [${o.x},${o.y}]${verbList ? `; verbs: ${verbList}` : ""})`;
    });
    lines.push(`In reach — Objects: ${parts.join(" | ")}`);
  }

  const actors = Array.isArray(obs.actors) ? obs.actors : [];
  const nearActors = actors.filter((a: any) => a && a.adjacent === true);
  if (nearActors.length > 0) {
    const parts = nearActors.map((a: any) => {
      const flags = [a.direction, a.hostile ? "hostile" : a.talkable ? "talkable" : null]
        .filter(Boolean)
        .join(", ");
      return `${a.name} (${a.id} at [${a.x},${a.y}]${flags ? `, ${flags}` : ""})`;
    });
    lines.push(`In reach — Actors: ${parts.join(" | ")}`);
  }

  for (const service of ["shop", "tavern", "temple", "vault", "training"] as const) {
    if (obs[service]) {
      lines.push(`Active ${service}: ${JSON.stringify(obs[service])}`);
    }
  }

  return lines;
}

export function formatAreaTransitionContext(obs: any): string[] {
  const lines: string[] = [];
  if (!obs || typeof obs !== "object") return lines;

  if (obs.terrainMap && Array.isArray(obs.terrainMap.rows)) {
    const tm = obs.terrainMap;
    const width = typeof tm.width === "number" ? tm.width : (tm.rows[0]?.length ?? 0);
    lines.push(`Map (${width}x${tm.height}, wrap=${Boolean(tm.wrap)}):`);
    if (width > 0) {
      let ruler = "   ";
      for (let c = 0; c < width; c++) ruler += String(c % 10);
      lines.push(ruler);
    }
    for (let r = 0; r < tm.rows.length; r++) {
      lines.push(`${String(r).padStart(2, "0")}|${tm.rows[r]}|`);
    }
    if (tm.legend && typeof tm.legend === "object") {
      const legendParts = Object.entries(tm.legend).map(([k, v]) => `${k}=${v}`);
      lines.push(`Legend: ${legendParts.join(", ")}`);
    }
  } else if (typeof obs.map === "string" && obs.map.trim()) {
    lines.push(`Map:\n${obs.map.trim()}`);
  }

  const actors = Array.isArray(obs.actors) ? obs.actors : [];
  if (actors.length > 0) {
    const parts = actors.map(
      (a: any) =>
        `${a.name} (${a.id} [${a.x},${a.y}] dist=${a.distance}${a.adjacent ? " adj" : ""}${a.hostile ? " hostile" : a.talkable ? " talkable" : ""})`,
    );
    lines.push(`Visible Actors: ${parts.join(" | ")}`);
  }

  const objects = Array.isArray(obs.objects) ? obs.objects : [];
  if (objects.length > 0) {
    const parts = objects.map(
      (o: any) => `${o.name} (${o.id} [${o.x},${o.y}] dist=${o.distance}${o.adjacent ? " adj" : ""})`,
    );
    lines.push(`Visible Objects: ${parts.join(" | ")}`);
  }

  return lines;
}

export function formatJournalSummary(journal: any): string {
  if (!journal || typeof journal !== "object") {
    return JSON.stringify(journal ?? null);
  }

  const loc = journal.location || {};
  const endedTag = loc.ended ? " [ENDED]" : "";
  const lines: string[] = [
    `${journal.campaign || "Campaign"} — ${loc.name || loc.area || "?"} [${loc.x ?? "?"}, ${loc.y ?? "?"}] facing ${loc.facing || "?"} (day ${loc.elapsedDays ?? 0}, ${loc.elapsedSteps ?? 0} steps)${endedTag}`,
  ];

  const party = Array.isArray(journal.party) ? journal.party : [];
  if (party.length > 0) {
    lines.push("Party:");
    for (const m of party) {
      const tracks = Array.isArray(m.tracks) && m.tracks.length > 0 ? `, ${m.tracks.join(", ")}` : "";
      const ready = m.levelReady ? ", level ready" : "";
      const conds = Array.isArray(m.conditions) && m.conditions.length > 0 ? `, [${m.conditions.join(", ")}]` : "";
      lines.push(`  - ${m.name} (${m.class || `Lv ${m.level ?? 1}`}${tracks}${ready}${conds})`);
    }
  }

  const currencies = Array.isArray(journal.currencies) ? journal.currencies : [];
  const hud = Array.isArray(journal.hud) ? journal.hud : [];
  const metaParts = [...currencies, ...hud.map((h: any) => `${h.label}: ${h.value}`)];
  if (metaParts.length > 0) {
    lines.push(`HUD: ${metaParts.join(" · ")}`);
  }

  const formatQuest = (q: any, prefix: string) => {
    lines.push(`  ${prefix} ${q.title}${q.text ? ` — ${q.text}` : ""}`);
    if (Array.isArray(q.steps)) {
      for (const s of q.steps) {
        lines.push(`      [${s.done ? "x" : " "}] ${s.text}`);
      }
    }
  };

  const active = Array.isArray(journal.activeQuests) ? journal.activeQuests : [];
  if (active.length > 0) {
    lines.push("Active Quests:");
    for (const q of active) formatQuest(q, "•");
  }

  const completed = Array.isArray(journal.completedQuests) ? journal.completedQuests : [];
  if (completed.length > 0) {
    lines.push("Completed Quests:");
    for (const q of completed) formatQuest(q, "✓");
  }

  const clues = Array.isArray(journal.clues) ? journal.clues : [];
  if (clues.length > 0) {
    lines.push("Clues:");
    for (const c of clues) {
      lines.push(`  - ${c.title}: ${c.text}`);
    }
  }

  return lines.join("\n");
}

export interface StateFingerprint {
  screen: string | null;
  area: string | null;
  completedQuestCount: number;
  doneStepCount: number;
  hudKeyValues: string;
}

export type SemanticBoundaryKind = "combat_victory" | "quest_progress" | "area_transition";

export interface SemanticBoundary {
  kind: SemanticBoundaryKind;
  summary: string;
}

export const PRUNED_OBSERVE_STUB =
  "[Superseded snapshot pruned — see latest observe/journal or live game state block]";

const MIN_PRUNE_CHARS = 350;

export function buildStateFingerprint(obs: any, journal?: any): StateFingerprint {
  const screen = typeof obs?.screen === "string" ? obs.screen.toLowerCase() : null;
  const rawArea = obs?.position?.area ?? journal?.location?.area ?? null;
  let area: string | null = null;
  if (typeof rawArea === "string" && rawArea.length > 0) {
    const colon = rawArea.indexOf(":");
    area = colon >= 0 ? rawArea.slice(colon + 1) : rawArea;
  }

  const j = journal ?? obs?.journal ?? null;
  const active = Array.isArray(j?.activeQuests) ? j.activeQuests : [];
  const completed = Array.isArray(j?.completedQuests) ? j.completedQuests : [];
  let doneStepCount = 0;
  for (const q of [...active, ...completed]) {
    if (Array.isArray(q?.steps)) {
      for (const s of q.steps) {
        if (s?.done === true) doneStepCount += 1;
      }
    }
  }

  // Track milestone HUD items (excluding noisy step/time/food counters) for progress detection.
  const hud = Array.isArray(j?.hud) ? j.hud : Array.isArray(obs?.hud) ? obs.hud : [];
  const milestoneHud = hud
    .filter((h: any) => {
      const id = String(h?.id || "").toLowerCase();
      return id !== "time_of_day" && id !== "food" && id !== "moongate_phase" && id !== "transport_mode";
    })
    .map((h: any) => `${h.id}=${h.value}`)
    .sort()
    .join("|");

  return {
    screen,
    area,
    completedQuestCount: completed.length,
    doneStepCount,
    hudKeyValues: milestoneHud,
  };
}

export function detectSemanticBoundary(
  prev: StateFingerprint | null,
  next: StateFingerprint | null,
): SemanticBoundary | null {
  if (!prev || !next) return null;

  if (prev.screen === "combat" && next.screen === "play") {
    return { kind: "combat_victory", summary: `combat finished (now in ${next.area || "exploration"})` };
  }

  if (
    next.completedQuestCount > prev.completedQuestCount ||
    next.doneStepCount > prev.doneStepCount
  ) {
    return {
      kind: "quest_progress",
      summary: `quest milestone reached (completed=${next.completedQuestCount}, stepsDone=${next.doneStepCount})`,
    };
  }

  if (prev.area && next.area && prev.area !== next.area) {
    return { kind: "area_transition", summary: `area transition ${prev.area} -> ${next.area}` };
  }

  return null;
}

export function formatPinnedLiveState(obs: any, journal?: any, plan?: PlanState | null): string | null {
  if (!obs || typeof obs !== "object") return null;

  const lines: string[] = ["[LIVE GAME STATE — authoritative current snapshot]"];
  const j = journal ?? obs.journal ?? null;
  const pos = obs.position ?? j?.location ?? null;
  const screen = typeof obs.screen === "string" ? obs.screen : "play";
  const ended = Boolean(obs.ended ?? j?.location?.ended);

  const planLine = formatPlanInline(plan ?? null);
  if (planLine) {
    lines.push(planLine);
  }

  if (pos) {
    const areaName = pos.name || pos.area || "?";
    const steps = j?.location?.elapsedSteps;
    const stepStr = typeof steps === "number" ? ` · steps=${steps}` : "";
    lines.push(
      `Screen: ${screen}${ended ? " [ENDED]" : ""} | Location: ${areaName} [${pos.x ?? "?"}, ${pos.y ?? "?"}] facing ${pos.facing ?? "?"}${stepStr}`,
    );
  } else {
    lines.push(`Screen: ${screen}${ended ? " [ENDED]" : ""}`);
  }

  if (Array.isArray(j?.party) && j.party.length > 0) {
    const members = j.party.map((m: any) => {
      const tracks = Array.isArray(m.tracks) ? m.tracks.join(", ") : "";
      const conds = Array.isArray(m.conditions) && m.conditions.length > 0 ? ` [${m.conditions.join(",")}]` : "";
      return `${m.name} (${m.class || "Lv1"}: ${tracks}${conds})`;
    });
    lines.push(`Party: ${members.join(" ; ")}`);
  }

  const currencies = Array.isArray(j?.currencies) ? j.currencies : [];
  const hud = Array.isArray(j?.hud) ? j.hud : Array.isArray(obs.hud) ? obs.hud : [];
  const hudParts = [...currencies, ...hud.map((h: any) => `${h.label}=${h.value}`)];
  if (hudParts.length > 0) {
    lines.push(`HUD: ${hudParts.join(" · ")}`);
  }

  if (Array.isArray(j?.activeQuests) && j.activeQuests.length > 0) {
    const qSummaries = j.activeQuests.map((q: any) => {
      if (Array.isArray(q.steps) && q.steps.length > 0) {
        const pending = q.steps.filter((s: any) => !s.done).map((s: any) => s.text);
        const doneCount = q.steps.length - pending.length;
        return `${q.title} (${doneCount}/${q.steps.length}; next: ${pending[0] || "finish"})`;
      }
      return q.title;
    });
    lines.push(`Active Quests: ${qSummaries.join(" | ")}`);
  }

  if (screen === "combat" && obs.fight) {
    const f = obs.fight;
    const active = f.activeActorId || "none";
    const trackLabel = f.track || "HP";
    const memberList = Array.isArray(f.members) ? f.members : [];
    const combatants = memberList
      .map((c: any) => {
        const hp = c.value !== null && c.value !== undefined
          ? `${trackLabel} ${c.value}${c.max !== null && c.max !== undefined ? `/${c.max}` : ""}`
          : "";
        const posStr = c.position ? `[${c.position.x},${c.position.y}]` : "";
        const state = c.defeated ? "DEFEATED" : c.escaped ? "ESCAPED" : posStr;
        const turnMark = c.acting ? "*" : "";
        const conds = Array.isArray(c.conditions) && c.conditions.length > 0 ? ` [${c.conditions.join(",")}]` : "";
        return `${turnMark}${c.name}(${c.id}, side=${c.side}${state ? `, ${state}` : ""}${hp ? `, ${hp}` : ""}${conds})`;
      })
      .join(" ; ");
    lines.push(
      `Combat (${f.encounter || "Fight"}): round ${f.round ?? "?"} phase=${f.phase ?? "?"} active=${active}${f.done ? " [DONE — run continue]" : ""}`,
    );
    if (combatants) lines.push(`Combatants: ${combatants}`);
    const decisionActions = Array.isArray(f.decision?.actions) ? f.decision.actions : [];
    if (decisionActions.length > 0) {
      const acts = decisionActions
        .slice(0, 10)
        .map((a: any) => {
          const shortName = a.name || a.actionId || a.id;
          const targets = Array.isArray(a.targets) && a.targets.length > 0
            ? `->[${a.targets.slice(0, 4).join(",")}${a.targets.length > 4 ? ",..." : ""}]`
            : "";
          return `${shortName}${targets}`;
        })
        .join(", ");
      lines.push(`Available Actions (${f.decision?.actorId || active}): ${acts}`);
    }
  } else {
    if (obs.terrainMap && Array.isArray(obs.terrainMap.rows)) {
      const tm = obs.terrainMap;
      const width = typeof tm.width === "number" ? tm.width : (tm.rows[0]?.length ?? 0);
      lines.push(`Map (${width}x${tm.height}, wrap=${Boolean(tm.wrap)}):`);
      if (width > 0) {
        let ruler = "   ";
        for (let c = 0; c < width; c++) ruler += String(c % 10);
        lines.push(ruler);
      }
      for (let r = 0; r < tm.rows.length; r++) {
        lines.push(`${String(r).padStart(2, "0")}|${tm.rows[r]}|`);
      }
      if (tm.legend && typeof tm.legend === "object") {
        const legendParts = Object.entries(tm.legend).map(([k, v]) => `${k}=${v}`);
        lines.push(`Legend: ${legendParts.join(", ")}`);
      }
    } else if (typeof obs.map === "string" && obs.map.trim()) {
      lines.push(`Map:\n${obs.map.trim()}`);
    }

    const actors = Array.isArray(obs.actors) ? obs.actors : [];
    if (actors.length > 0) {
      const parts = actors.map(
        (a: any) =>
          `${a.name}(${a.id} [${a.x},${a.y}] d=${a.distance}${a.adjacent ? " adj" : ""}${a.hostile ? " hostile" : a.talkable ? " talk" : ""})`,
      );
      lines.push(`Actors: ${parts.join(" | ")}`);
    }

    const objects = Array.isArray(obs.objects) ? obs.objects : [];
    if (objects.length > 0) {
      const parts = objects.map((o: any) => {
        if (o.adjacent && Array.isArray(o.verbs) && o.verbs.length > 0) {
          const cmds = o.verbs
            .filter((v: any) => v.available !== false)
            .map((v: any) => v.command)
            .join(", ");
          return `${o.name}(${o.id} [${o.x},${o.y}] adj; ${cmds || "look"})`;
        }
        return `${o.name}(${o.id} [${o.x},${o.y}] d=${o.distance}${o.adjacent ? " adj" : ""})`;
      });
      lines.push(`Objects: ${parts.join(" | ")}`);
    }

    if (Array.isArray(obs.menu) && obs.menu.length > 0) {
      lines.push(`Menu: ${obs.menu.map((m: any) => `${m.number}. ${m.label}`).join(" | ")}`);
    }
    if (obs.ask) {
      const topics = Array.isArray(obs.ask.topics) ? obs.ask.topics.join(", ") : "";
      lines.push(`Ask ${obs.ask.speaker || "NPC"}: topics=[${topics}] (use ask <topic> or bye)`);
    }
    for (const service of ["shop", "tavern", "temple", "vault", "training"] as const) {
      if (obs[service]) {
        lines.push(`Active ${service} open (use \`leave\` to exit)`);
      }
    }
  }

  lines.push("[/LIVE GAME STATE]");
  return lines.join("\n");
}

/**
 * Appends a transient live-state block onto the final message of `messages`
 * without mutating earlier prefix messages (preserving 100% KV-cache prefix hits
 * and avoiding extra role transitions that could break strict chat templates).
 */
export function injectPinnedStateIntoMessages(messages: any[], pinnedText: string | null): any[] {
  if (!pinnedText || !Array.isArray(messages) || messages.length === 0) {
    return messages;
  }

  const lastIdx = messages.length - 1;
  const last = messages[lastIdx];
  if (!last || typeof last !== "object") {
    return messages;
  }

  const next = messages.slice();
  if (typeof last.content === "string") {
    next[lastIdx] = { ...last, content: `${last.content}\n\n${pinnedText}` };
  } else if (Array.isArray(last.content)) {
    next[lastIdx] = {
      ...last,
      content: [...last.content, { type: "text", text: `\n\n${pinnedText}` }],
    };
  }
  return next;
}

export interface StalePruneEdit {
  type: "context_edit";
  targetId: string;
  replacement: {
    content: Array<{ type: "text"; text: string }>;
  };
}

function messageTextLength(content: unknown): number {
  if (typeof content === "string") return content.length;
  if (!Array.isArray(content)) return 0;
  let total = 0;
  for (const part of content) {
    if (part && typeof part === "object" && typeof (part as any).text === "string") {
      total += (part as any).text.length;
    }
  }
  return total;
}

function messageAlreadyPruned(content: unknown): boolean {
  if (typeof content === "string") return content.includes(PRUNED_OBSERVE_STUB);
  if (!Array.isArray(content)) return false;
  return content.some(
    (p) => p && typeof p === "object" && typeof (p as any).text === "string" && (p as any).text.includes(PRUNED_OBSERVE_STUB),
  );
}

/**
 * Finds superseded `tales_observe` and `tales_journal` tool results in projected
 * context entries and produces `context_edit` replacements that shrink stale
 * snapshots to a 1-line stub while keeping the latest snapshot per tool intact.
 */
export function planStaleObservePrunes(
  contextEntries: Array<{ sourceEntry?: any; messages?: any[] }>,
  keepLatestPerTool = 1,
): StalePruneEdit[] {
  const byTool = new Map<string, Array<{ entryId: string; length: number; alreadyPruned: boolean }>>();
  const prunableTools = new Set(["tales_observe", "tales_journal"]);

  for (const projected of contextEntries ?? []) {
    const entryId = projected?.sourceEntry?.id;
    if (typeof entryId !== "string" || !entryId) continue;
    const msg = projected?.messages?.[0];
    if (!msg || msg.role !== "toolResult") continue;
    if (msg.isError === true) continue;
    const toolName = msg.toolName;
    if (typeof toolName !== "string" || !prunableTools.has(toolName)) continue;

    const list = byTool.get(toolName) ?? [];
    list.push({
      entryId,
      length: messageTextLength(msg.content),
      alreadyPruned: messageAlreadyPruned(msg.content),
    });
    byTool.set(toolName, list);
  }

  const edits: StalePruneEdit[] = [];
  for (const [toolName, entries] of byTool.entries()) {
    const cutoff = Math.max(0, entries.length - Math.max(0, keepLatestPerTool));
    for (let i = 0; i < cutoff; i++) {
      const candidate = entries[i];
      if (candidate.alreadyPruned || candidate.length < MIN_PRUNE_CHARS) continue;
      edits.push({
        type: "context_edit",
        targetId: candidate.entryId,
        replacement: {
          content: [
            {
              type: "text",
              text: `${PRUNED_OBSERVE_STUB} (${toolName}, pruned ~${candidate.length} chars)`,
            },
          ],
        },
      });
    }
  }

  return edits;
}

export type PlanStepStatus = "pending" | "in_progress" | "done" | "paused" | "skipped";

export interface PlanStep {
  title: string;
  status: PlanStepStatus;
  note?: string;
}

export interface PlanState {
  goal: string;
  steps: PlanStep[];
  updatedAt: string;
}

export interface PlanAction {
  op: "get" | "set" | "add" | "update" | "clear";
  goal?: string;
  steps?: string[];
  index?: number;
  status?: PlanStepStatus;
  note?: string;
}

export function applyPlanAction(
  current: PlanState | null,
  action: PlanAction,
  nowIso: string = new Date().toISOString(),
): { state: PlanState | null; error?: string } {
  if (action.op === "get") {
    return { state: current };
  }

  if (action.op === "clear") {
    return { state: null };
  }

  if (action.op === "set") {
    const goal = (action.goal || "").trim();
    if (!goal) {
      return { state: current, error: "`goal` is required for op='set'." };
    }
    const rawSteps = Array.isArray(action.steps) ? action.steps : [];
    const steps: PlanStep[] = rawSteps
      .map((s) => (s || "").trim())
      .filter((s) => s.length > 0)
      .map((title, idx) => ({
        title,
        status: idx === 0 ? "in_progress" : "pending",
      }));
    return { state: { goal, steps, updatedAt: nowIso } };
  }

  if (action.op === "add") {
    const rawSteps = Array.isArray(action.steps) ? action.steps : [];
    const added: PlanStep[] = rawSteps
      .map((s) => (s || "").trim())
      .filter((s) => s.length > 0)
      .map((title) => ({ title, status: "pending" }));
    if (added.length === 0) {
      return { state: current, error: "Provide at least one non-empty step in `steps` for op='add'." };
    }
    const base: PlanState = current ?? {
      goal: (action.goal || "Active plan").trim() || "Active plan",
      steps: [],
      updatedAt: nowIso,
    };
    return {
      state: {
        goal: (action.goal || base.goal).trim() || base.goal,
        steps: [...base.steps, ...added],
        updatedAt: nowIso,
      },
    };
  }

  if (action.op === "update") {
    if (!current) {
      return { state: current, error: "No active plan to update. Call op='set' first." };
    }
    const idx = typeof action.index === "number" ? Math.floor(action.index) - 1 : -1;
    if (idx < 0 || idx >= current.steps.length) {
      return {
        state: current,
        error: `Step index must be between 1 and ${current.steps.length}.`,
      };
    }
    const nextSteps = current.steps.map((s, i) => {
      if (i !== idx) return s;
      return {
        ...s,
        status: action.status ?? s.status,
        note: action.note !== undefined ? action.note.trim() || undefined : s.note,
      };
    });
    // Auto-advance next pending step to in_progress when current step is marked done/skipped.
    if ((action.status === "done" || action.status === "skipped") && !nextSteps.some((s) => s.status === "in_progress")) {
      const nextPending = nextSteps.findIndex((s) => s.status === "pending");
      if (nextPending >= 0) {
        nextSteps[nextPending] = { ...nextSteps[nextPending], status: "in_progress" };
      }
    }
    return {
      state: {
        goal: (action.goal || current.goal).trim() || current.goal,
        steps: nextSteps,
        updatedAt: nowIso,
      },
    };
  }

  return { state: current, error: `Unknown plan op '${(action as any).op}'.` };
}

function stepMarker(status: PlanStepStatus): string {
  switch (status) {
    case "done":
      return "[x]";
    case "in_progress":
      return "[>]";
    case "paused":
      return "[=]";
    case "skipped":
      return "[-]";
    default:
      return "[ ]";
  }
}

export function formatPlanSummary(plan: PlanState | null): string {
  if (!plan) return "Active plan: none.";
  const lines: string[] = [`Goal: ${plan.goal}`];
  if (plan.steps.length === 0) {
    lines.push("  (no steps listed)");
  } else {
    for (let i = 0; i < plan.steps.length; i++) {
      const s = plan.steps[i];
      const note = s.note ? ` — ${s.note}` : "";
      lines.push(`  ${i + 1}. ${stepMarker(s.status)} ${s.title}${note}`);
    }
  }
  return lines.join("\n");
}

export function formatPlanInline(plan: PlanState | null): string | null {
  if (!plan) return null;
  if (plan.steps.length === 0) {
    return `Active Plan: ${plan.goal}`;
  }
  const compactSteps = plan.steps
    .map((s, i) => `${i + 1}.${stepMarker(s.status)} ${s.title}`)
    .join(" · ");
  return `Active Plan: ${plan.goal} | ${compactSteps}`;
}

export interface WakeEvent {
  turnId?: number;
  instance?: string;
  screen?: string;
  kind?: string;
  seat?: string | null;
  actor?: string | null;
  campaign?: string | null;
  summary?: string;
}

export type WakeDispatchAction = "ignore" | "prompt" | "steer" | "follow_up";

/**
 * Decides how an embedded Pi runner should handle an incoming `tales live watch`
 * NDJSON wake event based on the runner's seat name and busy state.
 */
export function classifyWakeAction(
  wake: WakeEvent | null | undefined,
  seatName: string | null,
  isBusy: boolean,
): WakeDispatchAction {
  if (!wake || typeof wake !== "object") return "ignore";
  const kind = (wake.kind || "").trim().toLowerCase();
  const actor = (wake.actor || "").trim();

  if (kind === "chat") {
    // Ignore our own echo messages.
    if (seatName && actor.toLowerCase() === seatName.trim().toLowerCase()) {
      return "ignore";
    }
    return isBusy ? "steer" : "prompt";
  }

  // When already running a turn, ignore redundant play/combat/menu wakes generated
  // by our own tool calls; once settled, any fresh wake starts the next turn.
  if (isBusy) {
    return "ignore";
  }

  if (kind === "ended") {
    return "ignore";
  }

  return "prompt";
}

export function formatWakePrompt(
  wake: WakeEvent,
  seatName: string | null,
  isInterrupt: boolean,
): string {
  const kind = (wake.kind || "turn").toLowerCase();
  const summary = (wake.summary || "").trim();

  if (kind === "chat") {
    const sender = wake.actor || "Player";
    if (isInterrupt) {
      return (
        `[HUMAN CHAT INTERRUPT from ${sender}]: ${summary}\n` +
        `Pause your current multi-step movement/plan if this changes direction. ` +
        `Update \`tales_plan\` to reflect the new/paused plan and reply concisely to ${sender} via \`tales_say\`.`
      );
    }
    return (
      `[TABLE CHAT from ${sender}]: ${summary}\n` +
      `Respond to ${sender} via \`tales_say\` (you may ask clarifying questions, suggest alternatives, or confirm), ` +
      `record multi-step goals with \`tales_plan\`, and execute any agreed game actions.`
    );
  }

  if (kind === "combat" || wake.screen === "combat") {
    const who = wake.actor ? ` (actor=${wake.actor})` : "";
    return (
      `[TURN WAKE: combat${who}]: ${summary || "Your turn in combat."}\n` +
      `Check \`[LIVE GAME STATE]\` and take your combat turn via \`tales_play\` / \`tales_act\`.`
    );
  }

  if (kind === "menu") {
    return (
      `[TURN WAKE: shared menu]: ${summary || "A menu choice is awaiting input."}\n` +
      `Check \`[LIVE GAME STATE]\` and vote/choose via \`tales_play("choose <n>")\` (or discuss via \`tales_say\`).`
    );
  }

  const seatTag = seatName ? ` seat=${seatName}` : "";
  return (
    `[TURN WAKE: ${kind}${seatTag}]: ${summary || "It is your turn to act."}\n` +
    `Check \`[LIVE GAME STATE]\` and your active \`tales_plan\`, then take the next appropriate step (or wait idle if nothing is requested).`
  );
}
