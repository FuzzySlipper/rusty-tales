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
): MoveSequenceOutcome {
  let prevArea = initialArea;
  let prevScreen = initialScreen;
  const steps: MoveStepRecord[] = [];
  let completed = 0;
  let lastParsed: ParsedPlayOutput | null = null;
  let stoppedReason: MoveStopReason = "completed";
  let errorMessage: string | undefined;

  for (let i = 0; i < directions.length; i++) {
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
