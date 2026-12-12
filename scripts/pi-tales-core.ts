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
  hazardDamage: boolean;
  lines: string[];
}

export type MoveStopReason =
  | "completed"
  | "refused"
  | "area_transition"
  | "combat_started"
  | "modal_prompt"
  | "hazard_damage"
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
  let hazardDamage = false;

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
    if (
      /\b(takes?\s+\d+\s+(?:hp\s+)?damage|loses?\s+\d+\s+hp|suffers?\s+\d+\s+damage|triggered?\s+a\s+trap|steps?\s+on\s+a\s+trap|falls?\s+into\s+a\s+pit|burned\s+by|scorched\s+by|poisoned\s+by)\b/i.test(
        trimmed,
      )
    ) {
      hazardDamage = true;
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
    hazardDamage,
    lines,
  };
}

export interface MoveStepLoopOptions {
  stopOnHazard?: boolean;
}

export function runMoveStepLoop(
  directions: string[],
  initialArea: string | null,
  initialScreen: string | null,
  executeStep: (direction: string) => { ok: boolean; output: string; error?: string },
  shouldInterrupt?: () => boolean,
  options?: MoveStepLoopOptions,
): MoveSequenceOutcome {
  const stopOnHazard = options?.stopOnHazard !== false;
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

    if (stopOnHazard && parsed.hazardDamage) {
      stoppedReason = "hazard_damage";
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

// ---------------------------------------------------------------------------
// Slice 4 (#11622): Fog-safe client pathing over player-visible terrainMap
// ---------------------------------------------------------------------------

export interface TerrainMapSnapshot {
  width?: number;
  height?: number;
  wrap?: boolean;
  party?: { x: number; y: number; facing?: string };
  rows: string[];
  legend?: Record<string, string>;
}

export interface VisibleActorCoord {
  id?: string;
  name?: string;
  x: number;
  y: number;
}

export interface FogSafePathOptions {
  adjacent?: boolean;
  allowHazards?: boolean;
  maxSteps?: number;
}

export type FogSafePathFailureReason =
  | "no_map"
  | "out_of_bounds"
  | "unrevealed"
  | "blocked"
  | "hazard"
  | "occupied"
  | "unreachable";

export interface FogSafePathResult {
  ok: boolean;
  directions: string[];
  start?: { x: number; y: number };
  targetReached?: { x: number; y: number };
  distance: number;
  fullDistance: number;
  truncated: boolean;
  reason?: FogSafePathFailureReason;
  error?: string;
}

type CellKind = "unrevealed" | "party" | "blocked" | "hazard" | "walkable";

const CARDINAL_DELTAS: ReadonlyArray<{ dir: string; dx: number; dy: number }> = [
  { dir: "north", dx: 0, dy: -1 },
  { dir: "east", dx: 1, dy: 0 },
  { dir: "south", dx: 0, dy: 1 },
  { dir: "west", dx: -1, dy: 0 },
];

const HAZARD_LEGEND_RE = /\b(lava|magma|fire|flame|swamp|bog|poison|acid|trap|pit|spike|hazard|thorns)\b/i;
const BLOCKED_LEGEND_RE = /\(blocked\)|\bimpassable\b|\bunwalkable\b/i;

function classifyTerrainCell(ch: string, legend: Record<string, string>): { kind: CellKind; desc: string } {
  if (ch === " " || ch === "") {
    return { kind: "unrevealed", desc: "unrevealed fog" };
  }
  if (ch === "@") {
    return { kind: "party", desc: legend["@"] || "party" };
  }
  const desc = legend[ch];
  if (ch === "?" && !desc) {
    return { kind: "unrevealed", desc: "unrevealed fog" };
  }
  if (typeof desc === "string") {
    if (BLOCKED_LEGEND_RE.test(desc)) {
      return { kind: "blocked", desc };
    }
    if (HAZARD_LEGEND_RE.test(desc)) {
      return { kind: "hazard", desc };
    }
    return { kind: "walkable", desc };
  }
  // Fallback for '.' (default floor when no tile glyph was recorded) or unknown revealed glyph.
  return { kind: "walkable", desc: ch };
}

function wrapCoord(v: number, size: number): number {
  return ((v % size) + size) % size;
}

/**
 * Computes a shortest cardinal path strictly over already-revealed walkable
 * tiles in the player-visible `terrainMap` (zero fog/module cheating).
 */
export function planFogSafePath(
  terrainMap: TerrainMapSnapshot | null | undefined,
  actors: VisibleActorCoord[] | null | undefined,
  rawTargetX: number,
  rawTargetY: number,
  options?: FogSafePathOptions,
): FogSafePathResult {
  const emptyFail = (reason: FogSafePathFailureReason, error: string): FogSafePathResult => ({
    ok: false,
    directions: [],
    distance: 0,
    fullDistance: 0,
    truncated: false,
    reason,
    error,
  });

  if (!terrainMap || !Array.isArray(terrainMap.rows) || terrainMap.rows.length === 0) {
    return emptyFail(
      "no_map",
      "No revealed 2D terrainMap is available in this area (darkness or first-person grid); use `tales_move_steps` or `tales_play`.",
    );
  }

  const height = typeof terrainMap.height === "number" && terrainMap.height > 0
    ? terrainMap.height
    : terrainMap.rows.length;
  const width = typeof terrainMap.width === "number" && terrainMap.width > 0
    ? terrainMap.width
    : (terrainMap.rows[0]?.length ?? 0);
  if (width <= 0 || height <= 0) {
    return emptyFail("no_map", "terrainMap has empty dimensions.");
  }

  const wrap = Boolean(terrainMap.wrap);
  const legend = terrainMap.legend && typeof terrainMap.legend === "object" ? terrainMap.legend : {};
  const adjacent = Boolean(options?.adjacent);
  const allowHazards = Boolean(options?.allowHazards);
  const maxSteps = Math.max(1, Math.min(200, Math.floor(options?.maxSteps ?? 64)));

  if (!Number.isInteger(rawTargetX) || !Number.isInteger(rawTargetY)) {
    return emptyFail("out_of_bounds", `Target coordinates must be integers (got [${rawTargetX}, ${rawTargetY}]).`);
  }

  let targetX = rawTargetX;
  let targetY = rawTargetY;
  if (wrap) {
    targetX = wrapCoord(targetX, width);
    targetY = wrapCoord(targetY, height);
  } else if (targetX < 0 || targetX >= width || targetY < 0 || targetY >= height) {
    return emptyFail(
      "out_of_bounds",
      `Target [${targetX}, ${targetY}] is outside map bounds (0..${width - 1}, 0..${height - 1}).`,
    );
  }

  // Locate start coordinates from terrainMap.party or '@' glyph.
  let startX = typeof terrainMap.party?.x === "number" ? terrainMap.party.x : -1;
  let startY = typeof terrainMap.party?.y === "number" ? terrainMap.party.y : -1;
  if (startX < 0 || startY < 0 || startX >= width || startY >= height) {
    for (let y = 0; y < terrainMap.rows.length; y++) {
      const idx = terrainMap.rows[y].indexOf("@");
      if (idx >= 0) {
        startX = idx;
        startY = y;
        break;
      }
    }
  }
  if (startX < 0 || startY < 0) {
    return emptyFail("no_map", "Could not locate party '@' position on terrainMap.");
  }

  const cellAt = (x: number, y: number): { kind: CellKind; desc: string } => {
    const row = terrainMap.rows[y] ?? "";
    const ch = x < row.length ? row[x] : " ";
    return classifyTerrainCell(ch, legend);
  };

  // Occupied actor cells (excluding the party's own square).
  const actorAt = new Map<string, VisibleActorCoord>();
  for (const a of actors ?? []) {
    if (!a || !Number.isInteger(a.x) || !Number.isInteger(a.y)) continue;
    const ax = wrap ? wrapCoord(a.x, width) : a.x;
    const ay = wrap ? wrapCoord(a.y, height) : a.y;
    if (ax === startX && ay === startY) continue;
    actorAt.set(`${ax},${ay}`, a);
  }

  const targetCell = cellAt(targetX, targetY);
  if (targetCell.kind === "unrevealed") {
    return emptyFail(
      "unrevealed",
      `Target [${targetX}, ${targetY}] is unrevealed (fog of war). Explore toward it with \`tales_move_steps\` first.`,
    );
  }

  const isTraversable = (x: number, y: number): boolean => {
    if (x === startX && y === startY) return true;
    const cell = cellAt(x, y);
    if (cell.kind === "unrevealed" || cell.kind === "blocked") return false;
    if (cell.kind === "hazard" && !allowHazards) return false;
    if (actorAt.has(`${x},${y}`)) return false;
    return true;
  };

  const goalKeys = new Set<string>();
  if (!adjacent) {
    if (targetCell.kind === "blocked") {
      return emptyFail(
        "blocked",
        `Target [${targetX}, ${targetY}] is blocked (${targetCell.desc}). Pass \`adjacent: true\` to walk to an open adjacent tile instead.`,
      );
    }
    if (targetCell.kind === "hazard" && !allowHazards) {
      return emptyFail(
        "hazard",
        `Target [${targetX}, ${targetY}] is a hazard (${targetCell.desc}). Pass \`allow_hazards: true\` if you intentionally want to step onto it.`,
      );
    }
    const occupant = actorAt.get(`${targetX},${targetY}`);
    if (occupant) {
      return emptyFail(
        "occupied",
        `Target [${targetX}, ${targetY}] is occupied by ${occupant.name || occupant.id || "an actor"}. Pass \`adjacent: true\` to walk beside them.`,
      );
    }
    goalKeys.add(`${targetX},${targetY}`);
  } else {
    // Allow stopping on any revealed open cardinal neighbor of [targetX, targetY] (or on target if already there).
    if (startX === targetX && startY === targetY) {
      return {
        ok: true,
        directions: [],
        start: { x: startX, y: startY },
        targetReached: { x: startX, y: startY },
        distance: 0,
        fullDistance: 0,
        truncated: false,
      };
    }
    for (const { dx, dy } of CARDINAL_DELTAS) {
      let nx = targetX + dx;
      let ny = targetY + dy;
      if (wrap) {
        nx = wrapCoord(nx, width);
        ny = wrapCoord(ny, height);
      } else if (nx < 0 || nx >= width || ny < 0 || ny >= height) {
        continue;
      }
      if (isTraversable(nx, ny)) {
        goalKeys.add(`${nx},${ny}`);
      }
    }
    if (goalKeys.size === 0) {
      return emptyFail(
        "unreachable",
        `No revealed walkable tile is adjacent to [${targetX}, ${targetY}].`,
      );
    }
  }

  const startKey = `${startX},${startY}`;
  if (goalKeys.has(startKey)) {
    return {
      ok: true,
      directions: [],
      start: { x: startX, y: startY },
      targetReached: { x: startX, y: startY },
      distance: 0,
      fullDistance: 0,
      truncated: false,
    };
  }

  // BFS over revealed walkable cells.
  const queue: Array<{ x: number; y: number }> = [{ x: startX, y: startY }];
  const parent = new Map<string, { prevKey: string; dir: string; x: number; y: number }>();
  const visited = new Set<string>([startKey]);
  let foundKey: string | null = null;

  for (let head = 0; head < queue.length; head++) {
    const cur = queue[head];
    const curKey = `${cur.x},${cur.y}`;

    for (const { dir, dx, dy } of CARDINAL_DELTAS) {
      let nx = cur.x + dx;
      let ny = cur.y + dy;
      if (wrap) {
        nx = wrapCoord(nx, width);
        ny = wrapCoord(ny, height);
      } else if (nx < 0 || nx >= width || ny < 0 || ny >= height) {
        continue;
      }

      const nKey = `${nx},${ny}`;
      if (visited.has(nKey)) continue;
      if (!isTraversable(nx, ny)) continue;

      visited.add(nKey);
      parent.set(nKey, { prevKey: curKey, dir, x: nx, y: ny });

      if (goalKeys.has(nKey)) {
        foundKey = nKey;
        break;
      }
      queue.push({ x: nx, y: ny });
    }
    if (foundKey) break;
  }

  if (!foundKey) {
    return emptyFail(
      "unreachable",
      `No revealed walkable path from [${startX}, ${startY}] to [${targetX}, ${targetY}]${adjacent ? " (adjacent)" : ""} — blocked by walls, actors, hazards, or unexplored fog.`,
    );
  }

  const revDirs: string[] = [];
  const revCoords: Array<{ x: number; y: number }> = [];
  let cursor = foundKey;
  while (cursor !== startKey) {
    const step = parent.get(cursor)!;
    revDirs.push(step.dir);
    revCoords.push({ x: step.x, y: step.y });
    cursor = step.prevKey;
  }
  revDirs.reverse();
  revCoords.reverse();

  const fullDistance = revDirs.length;
  const truncated = fullDistance > maxSteps;
  const directions = truncated ? revDirs.slice(0, maxSteps) : revDirs;
  const targetReached = revCoords[directions.length - 1] ?? { x: startX, y: startY };

  return {
    ok: true,
    directions,
    start: { x: startX, y: startY },
    targetReached,
    distance: directions.length,
    fullDistance,
    truncated,
  };
}

// ---------------------------------------------------------------------------
// Slice 4 (#11622): Tiered dual-model delegation guards & report formatting
// ---------------------------------------------------------------------------

export type DelegateStopTrigger =
  | "combat"
  | "npc_dialogue"
  | "menu"
  | "area_transition"
  | "low_hp"
  | "hazard_damage"
  | "ended"
  | "human_interrupt"
  | "refusal_limit"
  | "step_limit";

export const DEFAULT_DELEGATE_STOP_ON: ReadonlyArray<DelegateStopTrigger> = [
  "combat",
  "npc_dialogue",
  "menu",
  "area_transition",
  "low_hp",
  "hazard_damage",
];

export interface PartyHpSnapshot {
  lowestPct: number;
  memberName: string;
  current: number;
  max: number;
}

/**
 * Extracts the lowest party member HP percentage from journal tracks or live combat members.
 */
export function extractLowestPartyHpPct(obs: any, journal?: any): PartyHpSnapshot | null {
  let lowest: PartyHpSnapshot | null = null;
  const consider = (memberName: string, current: number, max: number) => {
    if (!Number.isFinite(current) || !Number.isFinite(max) || max <= 0) return;
    const pct = Math.max(0, Math.min(100, Math.round((current / max) * 100)));
    if (!lowest || pct < lowest.lowestPct) {
      lowest = { lowestPct: pct, memberName, current, max };
    }
  };

  // Prefer live combat values for side 1 when in combat.
  const fightMembers = Array.isArray(obs?.fight?.members) ? obs.fight.members : [];
  if (obs?.screen === "combat" && fightMembers.length > 0) {
    for (const m of fightMembers) {
      if (!m || m.side !== 1) continue;
      if (typeof m.value === "number" && typeof m.max === "number" && m.max > 0) {
        consider(String(m.name || m.id || "Party"), m.value, m.max);
      }
    }
    if (lowest) return lowest;
  }

  const party = Array.isArray(journal?.party)
    ? journal.party
    : Array.isArray(obs?.journal?.party)
      ? obs.journal.party
      : Array.isArray(obs?.party)
        ? obs.party
        : [];
  for (const m of party) {
    if (!m) continue;
    const tracks = Array.isArray(m.tracks) ? m.tracks : [];
    for (const t of tracks) {
      if (typeof t !== "string") continue;
      const match = t.match(/\b(?:HP|Health|Vitality)\s+(-?\d+)\s*\/\s*(\d+)/i);
      if (match) {
        consider(String(m.name || "Party"), Number(match[1]), Number(match[2]));
      }
    }
  }

  return lowest;
}

export interface DelegateGuardInput {
  stepsExecuted: number;
  maxSteps: number;
  consecutiveRefusals: number;
  maxConsecutiveRefusals: number;
  stopOn: ReadonlySet<string>;
  lowHpPct: number;
  obs: any;
  journal?: any;
  initialArea: string | null;
  interrupted: boolean;
  lastHazardDamage: boolean;
}

export interface DelegateGuardOutcome {
  triggered: boolean;
  reason?: DelegateStopTrigger;
  detail?: string;
}

function normalizeAreaName(raw: unknown): string | null {
  if (typeof raw !== "string" || !raw.trim()) return null;
  const trimmed = raw.trim();
  const colon = trimmed.indexOf(":");
  return colon >= 0 ? trimmed.slice(colon + 1) : trimmed;
}

/**
 * Evaluates hard harness-enforced stop/escalation rules for a bounded delegate run.
 */
export function evaluateDelegateGuard(input: DelegateGuardInput): DelegateGuardOutcome {
  if (input.interrupted) {
    return { triggered: true, reason: "human_interrupt", detail: "Human table chat interrupt received." };
  }

  const obs = input.obs ?? null;
  const journal = input.journal ?? obs?.journal ?? null;
  const screen = typeof obs?.screen === "string" ? obs.screen.toLowerCase() : "play";
  const ended = Boolean(obs?.ended ?? journal?.location?.ended);

  if (ended) {
    return { triggered: true, reason: "ended", detail: "Campaign reached formal ending (ended=true)." };
  }

  if (input.stopOn.has("low_hp")) {
    const hp = extractLowestPartyHpPct(obs, journal);
    if (hp && hp.lowestPct <= input.lowHpPct) {
      return {
        triggered: true,
        reason: "low_hp",
        detail: `${hp.memberName} HP dropped to ${hp.current}/${hp.max} (${hp.lowestPct}% <= ${input.lowHpPct}% threshold).`,
      };
    }
  }

  if (input.stopOn.has("combat") && screen === "combat") {
    const enc = obs?.fight?.encounter || "combat encounter";
    return { triggered: true, reason: "combat", detail: `Entered ${enc}.` };
  }

  if (input.stopOn.has("npc_dialogue") && obs?.ask) {
    const speaker = obs.ask.speaker || "NPC";
    const topics = Array.isArray(obs.ask.topics) ? obs.ask.topics.join(", ") : "";
    return {
      triggered: true,
      reason: "npc_dialogue",
      detail: `NPC dialogue opened with ${speaker}${topics ? ` (topics: ${topics})` : ""}.`,
    };
  }

  if (input.stopOn.has("menu") && Array.isArray(obs?.menu) && obs.menu.length > 0) {
    const labels = obs.menu.map((m: any) => `${m.number}.${m.label}`).join(" | ");
    return { triggered: true, reason: "menu", detail: `Decision menu opened: ${labels}` };
  }

  if (input.stopOn.has("area_transition")) {
    const startArea = normalizeAreaName(input.initialArea);
    const curArea = normalizeAreaName(obs?.position?.area ?? journal?.location?.area);
    if (startArea && curArea && curArea !== startArea) {
      return {
        triggered: true,
        reason: "area_transition",
        detail: `Transitioned from ${startArea} to ${curArea}.`,
      };
    }
  }

  if (input.stopOn.has("hazard_damage") && input.lastHazardDamage) {
    return {
      triggered: true,
      reason: "hazard_damage",
      detail: "Party took hazard/trap damage while executing steps.",
    };
  }

  if (input.consecutiveRefusals >= input.maxConsecutiveRefusals) {
    return {
      triggered: true,
      reason: "refusal_limit",
      detail: `Hit ${input.consecutiveRefusals} consecutive refused commands.`,
    };
  }

  if (input.stepsExecuted >= input.maxSteps) {
    return {
      triggered: true,
      reason: "step_limit",
      detail: `Reached step budget (${input.stepsExecuted}/${input.maxSteps}).`,
    };
  }

  return { triggered: false };
}

export interface DelegateResult {
  status: "done" | "escalated" | "error";
  reason: string;
  summary: string;
  stepsExecuted: number;
  maxSteps: number;
  commands: string[];
  finalScreen?: string;
  finalArea?: string | null;
  finalPos?: { x: number; y: number } | null;
  lowestHp?: PartyHpSnapshot | null;
  guardTriggered?: boolean;
}

export function buildDelegateTaskPrompt(
  directive: string,
  maxSteps: number,
  stopOn: string[],
  lowHpPct: number,
): string {
  const stopList = stopOn.length > 0 ? stopOn.join(", ") : "none";
  return `You are a fast tactical sub-agent executing ONE bounded directive for the strategist in a live Rusty Tales game.

Directive:
${directive}

Execution rules:
- Budget: at most ${maxSteps} game steps. Automatic harness escalation triggers: [${stopList}] (low_hp threshold: ${lowHpPct}%).
- Use \`tales_walk_to(x, y, adjacent?)\` for exact navigation across revealed tiles on the \`[LIVE GAME STATE]\` map ruler, \`tales_move_steps\` to explore into fog, \`tales_play\` / \`tales_act\` for interactions or combat actions, and \`tales_journal\` if you need quest/party details.
- Stay focused strictly on the directive. Do NOT start unrelated quests or wander aimlessly.
- As soon as the directive is complete, call \`delegate_finish(status: "done", summary: "<concise factual result>")\` and stop.
- If you hit a puzzle, ambiguous NPC decision, locked door you lack the key for, danger, or anything needing strategic judgment, immediately call \`delegate_finish(status: "escalate", reason: "<short_reason>", summary: "<what you found and why you are escalating>")\` and stop.`;
}

export function formatDelegateReport(report: DelegateResult): string {
  const loc = report.finalArea
    ? `${report.finalArea}${report.finalPos ? ` [${report.finalPos.x}, ${report.finalPos.y}]` : ""}`
    : "unknown";
  const hpStr = report.lowestHp
    ? ` | lowest HP: ${report.lowestHp.memberName} ${report.lowestHp.current}/${report.lowestHp.max} (${report.lowestHp.lowestPct}%)`
    : "";
  const cmds = report.commands.length > 0
    ? report.commands.slice(-12).join(" -> ")
    : "(none)";
  const lines = [
    `Delegate result: status=${report.status} | reason=${report.reason} | steps=${report.stepsExecuted}/${report.maxSteps}${report.guardTriggered ? " (harness guard)" : ""}`,
    `Location: ${loc} (screen=${report.finalScreen || "play"})${hpStr}`,
    `Summary: ${report.summary}`,
    `Recent actions (${report.commands.length} total): ${cmds}`,
  ];
  return lines.join("\n");
}
