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
  combatDamage: boolean;
  hazardDamage: boolean;
  lines: string[];
}

export type MoveStopReason =
  | "completed"
  | "refused"
  | "area_transition"
  | "combat_started"
  | "combat_damage"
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

/**
 * Formats an error thrown by `execFileSync` (e.g. `ETIMEDOUT`, killed by signal, ENOENT)
 * when `err.stderr` is empty so timeout and spawn diagnostics are never discarded.
 */
export function formatExecCatchStderr(err: any, timeoutMs?: number): string {
  const rawStderr = typeof err?.stderr === "string" ? err.stderr.trim() : "";
  if (rawStderr) return rawStderr;

  const code = typeof err?.code === "string" ? err.code.trim() : "";
  const signal = typeof err?.signal === "string" ? err.signal.trim() : "";
  const message = typeof err?.message === "string" ? err.message.trim() : "";

  if (code === "ETIMEDOUT" || (err?.killed === true && signal === "SIGTERM")) {
    const dur = typeof timeoutMs === "number" && timeoutMs > 0 ? ` after ${timeoutMs}ms` : "";
    const detail = [code || signal, message].filter(Boolean).join(": ");
    return detail ? `tales CLI timed out${dur} (${detail})` : `tales CLI timed out${dur}`;
  }
  if (signal) {
    return message ? `tales CLI killed by ${signal}: ${message}` : `tales CLI killed by ${signal}`;
  }
  if (code && message && !message.includes(code)) {
    return `${code}: ${message}`;
  }
  if (message) return message;
  if (code) return code;
  return String(err ?? "");
}

/**
 * Extracts a human-readable error message from a failed `tales` CLI execution,
 * preferring structured `json.message` / `json.diagnostics` (e.g. `LiveCommand.Fail`)
 * before falling back to stderr, stdout, or exit code.
 */
export function extractTalesExecError(
  res: { exitCode: number; stdout?: string; stderr?: string; json?: any },
  label: string,
): string {
  const msg = typeof res.json?.message === "string" ? res.json.message.trim() : "";
  if (msg) return msg;

  const diagnostics = Array.isArray(res.json?.diagnostics) ? res.json.diagnostics : [];
  if (diagnostics.length > 0) {
    const parts = diagnostics
      .map((d: any) => {
        if (!d || typeof d !== "object") return typeof d === "string" ? d.trim() : "";
        const dMsg = typeof d.message === "string" ? d.message.trim() : "";
        const rule = typeof d.rule === "string" ? d.rule.trim() : "";
        if (!dMsg) return "";
        return rule ? `[${rule}] ${dMsg}` : dMsg;
      })
      .filter(Boolean);
    if (parts.length > 0) return parts.join("; ");
  }

  const jsonErr = typeof res.json?.error === "string" ? res.json.error.trim() : "";
  if (jsonErr) return jsonErr;

  const stderr = typeof res.stderr === "string" ? res.stderr.trim() : "";
  if (stderr) return stderr;

  const stdout = typeof res.stdout === "string" ? res.stdout.trim() : "";
  if (stdout) return stdout;

  return `${label} failed (${res.exitCode})`;
}

function facingToYawDeg(facing: unknown): number | null {
  if (typeof facing !== "string") return null;
  switch (facing.trim().toLowerCase()) {
    case "north":
    case "n":
      return 0;
    case "east":
    case "e":
      return 90;
    case "south":
    case "s":
      return 180;
    case "west":
    case "w":
      return -90;
    default:
      return null;
  }
}

/**
 * Computes relative bearing (`here` | `ahead` | `right` | `left` | `behind`) matching
 * `TacticsDomain.RelativeBearing` using 2D positions and player yaw/facing, with a
 * graceful fallback to `yawDelta` when coordinates are omitted.
 */
export function computeRelativeBearing(
  targetPos: unknown,
  playerPos: { x?: unknown; y?: unknown; yaw?: unknown; facing?: unknown } | null | undefined,
  yawDeltaFallback?: unknown,
): string | null {
  const tx = Array.isArray(targetPos) && typeof targetPos[0] === "number" && Number.isFinite(targetPos[0])
    ? targetPos[0]
    : null;
  const ty = Array.isArray(targetPos) && typeof targetPos[1] === "number" && Number.isFinite(targetPos[1])
    ? targetPos[1]
    : null;
  const px = typeof playerPos?.x === "number" && Number.isFinite(playerPos.x) ? playerPos.x : null;
  const py = typeof playerPos?.y === "number" && Number.isFinite(playerPos.y) ? playerPos.y : null;

  if (tx !== null && ty !== null && px !== null && py !== null) {
    const dx = tx - px;
    const dy = ty - py;
    if (dx * dx + dy * dy < 0.01) return "here";
    const yawDeg =
      typeof playerPos?.yaw === "number" && Number.isFinite(playerPos.yaw)
        ? playerPos.yaw
        : facingToYawDeg(playerPos?.facing);
    if (yawDeg !== null) {
      const rad = (yawDeg * Math.PI) / 180;
      const fwdX = Math.sin(rad);
      const fwdY = -Math.cos(rad);
      const rightX = Math.cos(rad);
      const rightY = Math.sin(rad);
      const fwd = dx * fwdX + dy * fwdY;
      const right = dx * rightX + dy * rightY;
      if (Math.abs(fwd) >= Math.abs(right)) {
        return fwd >= 0 ? "ahead" : "behind";
      }
      return right >= 0 ? "right" : "left";
    }
  }

  if (typeof yawDeltaFallback === "number" && Number.isFinite(yawDeltaFallback)) {
    const abs = Math.abs(yawDeltaFallback);
    if (abs <= 45) return "ahead";
    if (abs >= 135) return "behind";
    return yawDeltaFallback < 0 ? "left" : "off-axis";
  }

  return null;
}

function formatCompactCoord(n: number): string {
  const rounded = Math.round(n * 10) / 10;
  return Number.isInteger(rounded) ? String(rounded) : rounded.toFixed(1);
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
  let hasDamageTakenLine = false;
  let hasHostilesNearby = false;
  let hasCombatAttackProse = false;
  let hasExplicitHazardText = false;
  let hasGenericDamageText = false;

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
    if (/^Damage taken:/i.test(trimmed)) {
      hasDamageTakenLine = true;
      if (/\[Hostiles nearby:/i.test(trimmed)) {
        hasHostilesNearby = true;
      }
    }
    if (
      /'s\s+[^:\n]+:\s*(?:commit|effect)\b/i.test(trimmed) ||
      /\bstrikes\s+.+\bat\s+\[/i.test(trimmed) ||
      /\brolls\s+[^:\n]+:\s*hit\b/i.test(trimmed)
    ) {
      hasCombatAttackProse = true;
    }
    if (
      /\b(triggered?\s+a\s+trap|steps?\s+on\s+a\s+trap|steps?\s+(?:into|in)\s+(?:lava|acid|fire)|falls?\s+into\s+a\s+pit|burned\s+by|scorched\s+by|seared\s+by|poisoned\s+by|spike\s+trap|(?:lava|acid|swamp|fire)\s+damage)\b/i.test(
        trimmed,
      )
    ) {
      hasExplicitHazardText = true;
    }
    if (
      /\b(takes?\s+\d+\s+(?:hp\s+)?damage|loses?\s+\d+\s+(?:hp|health|hit\s+points)|suffers?\s+\d+\s+damage)\b/i.test(
        trimmed,
      )
    ) {
      hasGenericDamageText = true;
    }
  }

  const combatDamage =
    hasDamageTakenLine && (hasCombatAttackProse || (hasHostilesNearby && !hasExplicitHazardText));
  const hazardDamage =
    !combatDamage &&
    (hasDamageTakenLine || hasExplicitHazardText || (hasGenericDamageText && !hasCombatAttackProse));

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
    combatDamage,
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

    if (parsed.combatDamage) {
      stoppedReason = "combat_damage";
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

  const surfacedPlaces = new Set<string>();
  for (const service of ["shop", "tavern", "temple", "vault", "training", "travel_service"] as const) {
    if (obs.slices?.[service]) {
      surfacedPlaces.add(service);
      const payload = service === "shop" ? compactShopSlice(obs.slices[service]) : obs.slices[service];
      lines.push(`Active ${service}: ${JSON.stringify(payload)}`);
    }
  }
  if (typeof obs.openPlace === "string" && obs.openPlace.trim() && !surfacedPlaces.has(obs.openPlace.trim())) {
    lines.push(`Active place: ${obs.openPlace.trim()} (use \`leave\` to exit)`);
  }

  return lines;
}

/**
 * Formats an ascending list of 1-based slot numbers compactly (`16-35`, `1-3,7`).
 */
function formatSlotRanges(nums: number[]): string {
  const sorted = [...new Set(nums.filter((n) => Number.isFinite(n)))].sort((a, b) => a - b);
  if (sorted.length === 0) return "";
  const ranges: string[] = [];
  let start = sorted[0];
  let prev = sorted[0];
  for (let i = 1; i < sorted.length; i++) {
    if (sorted[i] === prev + 1) {
      prev = sorted[i];
    } else {
      ranges.push(start === prev ? String(start) : `${start}-${prev}`);
      start = sorted[i];
      prev = sorted[i];
    }
  }
  ranges.push(start === prev ? String(start) : `${start}-${prev}`);
  return ranges.join(",");
}

/**
 * Compacts an `obs.slices.shop` object by stripping null/default metadata from `stock`
 * and grouping duplicate `carried` sellable stacks (e.g. 20 identical Food slots -> one
 * entry with `sellSlots: "16-35"`, `count: 20`) while preserving every `buy`/`sell` slot index.
 */
export function compactShopSlice(shop: any): any {
  if (!shop || typeof shop !== "object") return shop;
  const out: Record<string, unknown> = {};
  if (typeof shop.name === "string" && shop.name) out.name = shop.name;
  if (typeof shop.text === "string" && shop.text) out.text = shop.text;
  if (shop.balances && typeof shop.balances === "object") out.balances = shop.balances;
  if (typeof shop.merchantCash === "number") out.merchantCash = shop.merchantCash;

  const flags: string[] = [];
  if (shop.canIdentify) flags.push("identify");
  if (shop.canUncurse) flags.push("uncurse");
  if (shop.canRepair) flags.push("repair");
  if (shop.canSteal) flags.push("steal");
  if (flags.length > 0) out.services = flags;

  const compactOffer = (item: any) => {
    if (!item || typeof item !== "object") return item;
    const row: Record<string, unknown> = {};
    if (typeof item.number === "number") row.n = item.number;
    if (item.id) row.id = item.id;
    if (item.name) row.name = item.name;
    if (typeof item.price === "number") row.price = item.price;
    if (typeof item.count === "number" && item.count > 1) row.count = item.count;
    if (typeof item.remaining === "number") row.remaining = item.remaining;
    if (Array.isArray(item.effects) && item.effects.length > 0) row.effects = item.effects;
    return row;
  };

  if (Array.isArray(shop.stock)) {
    out.stock = shop.stock.map(compactOffer);
  } else if (Array.isArray(shop.items)) {
    out.items = shop.items.map(compactOffer);
  }

  if (Array.isArray(shop.carried)) {
    const groups = new Map<
      string,
      {
        nums: number[];
        id?: string;
        name: string;
        price?: number;
        count: number;
        holder?: string;
        sellable: boolean;
        refusalReason?: string;
        identified?: boolean;
        cursed?: boolean;
      }
    >();
    for (const item of shop.carried) {
      if (!item || typeof item !== "object") continue;
      const id = typeof item.id === "string" ? item.id : "";
      const name = String(item.name || id || "item");
      const price = typeof item.price === "number" ? item.price : undefined;
      const holder = typeof item.holder === "string" && item.holder ? item.holder : undefined;
      const sellable = item.sellable !== false;
      const refusalReason = typeof item.refusalReason === "string" && item.refusalReason ? item.refusalReason : undefined;
      const identified = item.identified === false ? false : undefined;
      const cursed = item.cursed === true ? true : undefined;
      const key = `${id}|${name}|${price ?? ""}|${holder ?? ""}|${sellable}|${refusalReason ?? ""}|${identified ?? ""}|${cursed ?? ""}`;
      const existing = groups.get(key);
      const qty = typeof item.count === "number" && item.count > 0 ? item.count : 1;
      if (existing) {
        if (typeof item.number === "number") existing.nums.push(item.number);
        existing.count += qty;
      } else {
        groups.set(key, {
          nums: typeof item.number === "number" ? [item.number] : [],
          id: id || undefined,
          name,
          price,
          count: qty,
          holder,
          sellable,
          refusalReason,
          identified,
          cursed,
        });
      }
    }
    out.carried = [...groups.values()].map((g) => {
      const row: Record<string, unknown> = {};
      const slots = formatSlotRanges(g.nums);
      if (slots) row.sell = slots;
      if (g.id) row.id = g.id;
      row.name = g.name;
      if (g.count > 1) row.count = g.count;
      if (g.price !== undefined) row.price = g.price;
      if (g.holder) row.holder = g.holder;
      if (!g.sellable) row.sellable = false;
      if (g.refusalReason) row.refusalReason = g.refusalReason;
      if (g.identified === false) row.identified = false;
      if (g.cursed) row.cursed = true;
      return row;
    });
  }

  return out;
}

/**
 * Returns an actionable redirect message when a caller attempts to dispatch turn-based
 * combat grid movement (`move_step` or `x`/`y` coordinates) through `tales_act` instead
 * of `tales_play("move <x>,<y>")`.
 */
export function getCombatActRedirectHint(payload: Record<string, unknown> | null | undefined): string | null {
  if (!payload || typeof payload !== "object") return null;
  const action = typeof payload.action === "string" ? payload.action.trim().toLowerCase() : "";
  const choice = typeof payload.choice === "string" ? payload.choice.trim().toLowerCase() : "";
  const hasXY = typeof payload.x === "number" && typeof payload.y === "number";
  if (action === "combat-action" && (choice === "move_step" || choice === "move" || hasXY)) {
    const example = hasXY ? `tales_play("move ${payload.x},${payload.y}")` : `tales_play("move <x>,<y>")`;
    return (
      `Combat grid movement cannot be dispatched through \`tales_act\` (\`choice: "${choice || "move_step"}"\`). ` +
      `Use ${example} instead.`
    );
  }
  return null;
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

export function annotateHpTrackWithPct(text: string): string {
  return text.replace(
    /(\b(?:HP|Health|hit points)\s+(-?\d+)\/(\d+))(?!\s*\(\d+%\))/gi,
    (_full, prefix: string, curRaw: string, maxRaw: string) => {
      const cur = Number(curRaw);
      const max = Number(maxRaw);
      if (!Number.isFinite(cur) || !Number.isFinite(max) || max <= 0) return prefix;
      const pct = Math.max(0, Math.min(100, Math.round((cur / max) * 100)));
      return `${prefix} (${pct}%)`;
    },
  );
}

export function annotatePinnedStateHpPct(pinnedState: string | null | undefined): string | null {
  if (!pinnedState || typeof pinnedState !== "string") return pinnedState ?? null;
  return pinnedState
    .split("\n")
    .map((line) => (/^(?:Party|Combatants):\s/.test(line) ? annotateHpTrackWithPct(line) : line))
    .join("\n");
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
    if (pos.continuous) {
      const px = typeof pos.x === "number" ? pos.x.toFixed(1) : (pos.x ?? "?");
      const py = typeof pos.y === "number" ? pos.y.toFixed(1) : (pos.y ?? "?");
      const pz = typeof pos.z === "number" ? `, z=${pos.z.toFixed(1)}` : "";
      const yaw = typeof pos.yaw === "number" ? ` yaw=${Math.round(pos.yaw)}°` : "";
      lines.push(
        `Screen: ${screen}${ended ? " [ENDED]" : ""} | Location: ${areaName} [${px}, ${py}${pz}]${yaw} facing ${pos.facing ?? "?"} (continuous 3D)${stepStr}`,
      );
    } else {
      lines.push(
        `Screen: ${screen}${ended ? " [ENDED]" : ""} | Location: ${areaName} [${pos.x ?? "?"}, ${pos.y ?? "?"}] facing ${pos.facing ?? "?"}${stepStr}`,
      );
    }
  } else {
    lines.push(`Screen: ${screen}${ended ? " [ENDED]" : ""}`);
  }

  if (obs.clock && typeof obs.clock === "object" && obs.clock.mode === "real_time") {
    const sh = obs.clock.superhot ? "on" : "off";
    const paused = obs.clock.paused ? " (paused)" : "";
    const elapsed = typeof obs.clock.elapsedMs === "number" ? ` | elapsed=${obs.clock.elapsedMs}ms` : "";
    lines.push(`Clock: real_time | superhot=${sh}${paused}${elapsed}`);
  }

  if (ended && typeof obs.endedText === "string" && obs.endedText.trim()) {
    lines.push(`Ending: ${obs.endedText.trim()}`);
  }

  if (screen !== "combat" && Array.isArray(j?.party) && j.party.length > 0) {
    const members = j.party.map((m: any) => {
      const tracks = Array.isArray(m.tracks) ? m.tracks.map((t: any) => annotateHpTrackWithPct(String(t))).join(", ") : "";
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
        let hp = "";
        if (c.value !== null && c.value !== undefined) {
          if (c.max !== null && c.max !== undefined && Number(c.max) > 0) {
            const pct = Math.max(0, Math.min(100, Math.round((Number(c.value) / Number(c.max)) * 100)));
            hp = `${trackLabel} ${c.value}/${c.max} (${pct}%)`;
          } else {
            hp = `${trackLabel} ${c.value}`;
          }
        }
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
    const canEndTurn = Boolean(f.decision?.canEndTurn);
    if (decisionActions.length > 0 || canEndTurn) {
      const localActionId = (raw: unknown): string => {
        const s = String(raw || "");
        const colon = s.indexOf(":");
        return colon >= 0 ? s.slice(colon + 1) : s;
      };
      const seenDistinct = new Set<string>();
      const uniqueActions: any[] = [];
      for (const a of decisionActions) {
        if (!a) continue;
        const key = `${a.name || ""}|${a.actionId || ""}|${a.itemId || ""}|${a.spellId || ""}`;
        if (seenDistinct.has(key)) continue;
        seenDistinct.add(key);
        uniqueActions.push(a);
      }

      const actionIdCounts = new Map<string, number>();
      for (const a of uniqueActions) {
        const aid = String(a.actionId || "");
        if (aid) actionIdCounts.set(aid, (actionIdCounts.get(aid) ?? 0) + 1);
      }

      const formattedActions = uniqueActions
        .slice(0, 14)
        .map((a: any) => {
          const shortName = a.name || a.actionId || a.id;
          const aid = String(a.actionId || "");
          const isAmbiguous = Boolean(aid && (actionIdCounts.get(aid) ?? 0) > 1);
          const idTag = isAmbiguous && a.id
            ? ` [choice=${a.id}]`
            : aid
              ? ` [${localActionId(aid)}]`
              : "";

          if (a.isMove && Array.isArray(a.freeMoves) && a.freeMoves.length > 0) {
            const cells = a.freeMoves
              .slice(0, 12)
              .map((m: any) => (m?.destination ? `${m.destination.x},${m.destination.y}` : ""))
              .filter(Boolean)
              .join(" ");
            const more = a.freeMoves.length > 12 ? `, +${a.freeMoves.length - 12} more` : "";
            return `${shortName}${idTag}: move x,y (${a.freeMoves.length} cells: ${cells}${more})`;
          }

          const rawTargets = Array.isArray(a.targets) ? a.targets : [];
          const formattedTargets = rawTargets
            .slice(0, 6)
            .map((t: any) => {
              if (typeof t === "string") return t;
              if (t && typeof t === "object") {
                const tid = t.id || t.targetId || "";
                const tname = t.name ? `(${t.name})` : "";
                return `${tid}${tname}`;
              }
              return String(t);
            })
            .filter(Boolean);
          const targetsStr = formattedTargets.length > 0
            ? `->[${formattedTargets.join(",")}${rawTargets.length > 6 ? ",..." : ""}]`
            : "";
          return `${shortName}${idTag}${targetsStr}`;
        });
      if (canEndTurn) {
        const onlyMoveRemains = uniqueActions.length > 0 && uniqueActions.every((a: any) => Boolean(a.isMove));
        const unavailableList = Array.isArray(f.decision?.unavailableActions) ? f.decision.unavailableActions : [];
        const budgetExhausted = unavailableList.length > 0
          && unavailableList.every((u: any) => u?.reason === "Not enough actions remaining");
        formattedActions.push(
          uniqueActions.length === 0
            ? "End Turn [end] (no actions left — run `end`)"
            : onlyMoveRemains
              ? budgetExhausted
                ? "End Turn [end] (action budget spent — run `end` to finish turn)"
                : "End Turn [end] (move to reposition or run `end` to finish turn)"
              : "End Turn [end]",
        );
      }
      lines.push(`Available Actions (${f.decision?.actorId || active}): ${formattedActions.join(" | ")}`);
    }
    const unavailableActions = Array.isArray(f.decision?.unavailableActions) ? f.decision.unavailableActions : [];
    if (unavailableActions.length > 0) {
      const seenSpells = new Set<string>();
      const gatedSpells: string[] = [];
      for (const u of unavailableActions) {
        if (!u?.spellId || !u.reason || u.reason === "Not enough actions remaining") continue;
        const label = String(u.name || u.spellId);
        if (seenSpells.has(label)) continue;
        seenSpells.add(label);
        gatedSpells.push(`${label} (${u.reason})`);
        if (gatedSpells.length >= 8) break;
      }
      if (gatedSpells.length > 0) {
        lines.push(`Unavailable Spells: ${gatedSpells.join(" | ")}`);
      }
    }
  } else {
    if (obs.terrainMap && Array.isArray(obs.terrainMap.rows)) {
      const tm = obs.terrainMap;
      const width = typeof tm.width === "number" ? tm.width : (tm.rows[0]?.length ?? 0);
      const height = typeof tm.height === "number" ? tm.height : tm.rows.length;
      const originX = typeof tm.originX === "number" ? tm.originX : 0;
      const originY = typeof tm.originY === "number" ? tm.originY : 0;
      const isWindowed = originX > 0 || originY > 0 || width > 24 || height > 24;

      if (!isWindowed) {
        lines.push(`Map (${width}x${height}, wrap=${Boolean(tm.wrap)}):`);
        if (width > 0) {
          let ruler = "   ";
          for (let c = 0; c < width; c++) ruler += String(c % 10);
          lines.push(ruler);
        }
        for (let r = 0; r < tm.rows.length; r++) {
          lines.push(`${String(r).padStart(2, "0")}|${tm.rows[r]}|`);
        }
      } else {
        // Crop all-blank fog margins on large windowed maps while printing true world coordinates.
        let rMin = tm.rows.length;
        let rMax = -1;
        let cMin = width;
        let cMax = -1;
        for (let r = 0; r < tm.rows.length; r++) {
          const row = tm.rows[r] ?? "";
          for (let c = 0; c < row.length; c++) {
            if (row[c] !== " ") {
              if (r < rMin) rMin = r;
              if (r > rMax) rMax = r;
              if (c < cMin) cMin = c;
              if (c > cMax) cMax = c;
            }
          }
        }
        if (rMax < rMin || cMax < cMin) {
          rMin = 0;
          rMax = Math.max(0, tm.rows.length - 1);
          cMin = 0;
          cMax = Math.max(0, width - 1);
        } else {
          rMin = Math.max(0, rMin - 1);
          rMax = Math.min(tm.rows.length - 1, rMax + 1);
          cMin = Math.max(0, cMin - 1);
          cMax = Math.min(width - 1, cMax + 1);
        }
        const wxMin = originX + cMin;
        const wxMax = originX + cMax;
        const wyMin = originY + rMin;
        const wyMax = originY + rMax;
        const fullTag = tm.fullWidth && tm.fullHeight ? ` of ${tm.fullWidth}x${tm.fullHeight}` : "";
        lines.push(`Map (window x=${wxMin}..${wxMax}, y=${wyMin}..${wyMax}${fullTag}, wrap=${Boolean(tm.wrap)}):`);
        const yPad = Math.max(2, String(wyMax).length);
        let ruler = " ".repeat(yPad + 1);
        for (let c = cMin; c <= cMax; c++) ruler += String((originX + c) % 10);
        lines.push(ruler);
        for (let r = rMin; r <= rMax; r++) {
          const slice = (tm.rows[r] ?? "").slice(cMin, cMax + 1);
          lines.push(`${String(originY + r).padStart(yPad, " ")}|${slice}|`);
        }
      }
      if (tm.legend && typeof tm.legend === "object") {
        const legendParts = Object.entries(tm.legend).map(([k, v]) => `${k}=${v}`);
        lines.push(`Legend: ${legendParts.join(", ")}`);
      }
    } else if (!pos?.continuous && typeof obs.map === "string" && obs.map.trim()) {
      lines.push(`Map:\n${obs.map.trim()}`);
    }

    if (typeof obs.localNav?.summary === "string" && obs.localNav.summary.trim()) {
      lines.push(obs.localNav.summary.trim());
    }

    const rawTacticsBodies: any[] = Array.isArray(obs.slices?.tactics?.bodies) ? obs.slices?.tactics.bodies : [];
    const hasSightMeta = rawTacticsBodies.some((b: any) => b && typeof b.inSight === "boolean");
    const visibleTacticsBodies = rawTacticsBodies.filter(
      (b: any) => b && !b.party && !b.defeated && b.inSight !== false,
    );
    const visibleTacticsIds = new Set<string>(
      visibleTacticsBodies.map((b: any) => String(b.id ?? "")).filter(Boolean),
    );

    const actors = (Array.isArray(obs.actors) ? obs.actors : []).filter((a: any) => {
      if (!a) return false;
      if (hasSightMeta && a.tactical && !a.radar && a.id && !visibleTacticsIds.has(String(a.id))) {
        return false;
      }
      return true;
    });
    if (visibleTacticsBodies.length > 0 && pos) {
      const px = typeof pos.x === "number" ? pos.x : 0;
      const py = typeof pos.y === "number" ? pos.y : 0;
      const nearby = visibleTacticsBodies
        .map((b: any) => {
          const bx = Array.isArray(b.pos) && typeof b.pos[0] === "number" ? b.pos[0] : Number(b.x ?? 0);
          const by = Array.isArray(b.pos) && typeof b.pos[1] === "number" ? b.pos[1] : Number(b.y ?? 0);
          const dist = typeof b.distance === "number" ? b.distance : Math.hypot(bx - px, by - py);
          return { b, bx, by, dist };
        })
        .sort((a: any, c: any) => {
          if (Boolean(a.b.hostile) !== Boolean(c.b.hostile)) return a.b.hostile ? -1 : 1;
          return a.dist - c.dist;
        });
      const shown = nearby.slice(0, 10).map(({ b, dist }: any) => {
        const tag = b.hostile ? "HOSTILE" : (b.faction || b.disposition || "neutral");
        const bear = b.bearing ? ` ${b.bearing}` : "";
        const hp = typeof b.vital === "number" && typeof b.vitalMax === "number" ? ` hp=${b.vital}/${b.vitalMax}` : "";
        const windup = Array.isArray(b.actors)
          ? b.actors.find((ac: any) => ac?.action?.id)?.action
          : null;
        const actTag = windup ? ` [${windup.id}:${windup.phase}]` : "";
        return `${b.name}(${b.id}, ${tag}${bear} d=${dist.toFixed(1)}u${hp}${actTag})`;
      });
      const more = nearby.length > 10 ? ` (+${nearby.length - 10} more)` : "";
      lines.push(`Visible Tactical Bodies: ${shown.join(" | ")}${more}`);
    } else if (actors.length > 0) {
      const parts = actors.map(
        (a: any) =>
          `${a.name}(${a.id} [${a.x},${a.y}] d=${a.distance}${a.adjacent ? " adj" : ""}${a.hostile ? " hostile" : a.talkable ? " talk" : ""})`,
      );
      lines.push(`Actors: ${parts.join(" | ")}`);
    }

    const projectiles: any[] = (Array.isArray(obs.slices?.tactics?.projectiles) ? obs.slices?.tactics.projectiles : []).filter(
      (p: any) => p && (p.inSight !== false || p.incoming === true),
    );
    if (projectiles.length > 0) {
      const pParts = projectiles.slice(0, 6).map(
        (p: any) =>
          `${p.source}(from=${p.body || "trap"} d=${typeof p.distance === "number" ? p.distance.toFixed(1) : "?"}u${p.incoming ? " INCOMING!" : ""})`,
      );
      lines.push(`Projectiles: ${pParts.join(" | ")}`);
    }

    const tacActions: any[] = Array.isArray(obs.slices?.tactics?.actions) ? obs.slices?.tactics.actions : [];
    const readyTacActions = tacActions.filter((a: any) => a?.available && (a.ready_count ?? 1) > 0);
    if (readyTacActions.length > 0) {
      const aParts = readyTacActions.map((a: any) => {
        const meta: string[] = [String(a.id)];
        if (typeof a.range === "number") meta.push(`range=${a.range}u`);
        const actorsList: string[] =
          Array.isArray(a.ready_actors) && a.ready_actors.length > 0
            ? a.ready_actors
            : Array.isArray(a.eligible_actors) && a.eligible_actors.length > 0
              ? a.eligible_actors
              : [];
        if (actorsList.length > 0) {
          const actorTag =
            actorsList.length <= 4
              ? actorsList.join(",")
              : `${actorsList.slice(0, 3).join(",")}+${actorsList.length - 3}`;
          meta.push(`actors=${actorTag}`);
        }
        return `${a.name}(${meta.join(" ")})`;
      });
      lines.push(`Ready Tactical Actions: ${aParts.join(" | ")} [use: act <id> <actor|all> [at <body>]]`);
    }

    const rawWiCandidates: any[] = (Array.isArray(obs.slices?.world_interaction?.candidates)
      ? obs.slices?.world_interaction.candidates
      : []
    ).filter(
      (c: any) =>
        c
        && c.in_sight !== false
        && !(c.kind === "door" && c.opened === true)
        && !(c.kind === "door" && c.in_reach !== true && typeof c.distance === "number" && c.distance > 6.0),
    );
    const wiCandidates: any[] =
      rawWiCandidates.length <= 6
        ? rawWiCandidates
        : [...rawWiCandidates]
            .sort((a: any, b: any) => {
              const aTier = a.in_reach === true ? 0 : a.kind === "door" ? 2 : 1;
              const bTier = b.in_reach === true ? 0 : b.kind === "door" ? 2 : 1;
              if (aTier !== bTier) return aTier - bTier;
              const aDist = typeof a.distance === "number" ? a.distance : Number.POSITIVE_INFINITY;
              const bDist = typeof b.distance === "number" ? b.distance : Number.POSITIVE_INFINITY;
              return aDist - bDist;
            })
            .slice(0, 6);
    if (wiCandidates.length > 0) {
      const wiParts = wiCandidates.map((c: any) => {
        const defaultVerb = c.kind === "door" ? "open" : c.kind === "character" ? "talk" : c.kind === "corpse" ? "search" : "use";
        const verbs = Array.isArray(c.verbs) ? c.verbs.join("/") : (c.verb || defaultVerb);
        const posTag =
          Array.isArray(c.pos) && typeof c.pos[0] === "number" && typeof c.pos[1] === "number"
            ? ` [${formatCompactCoord(c.pos[0])},${formatCompactCoord(c.pos[1])}]`
            : "";
        const bearing = computeRelativeBearing(c.pos, pos, c.yaw_delta);
        const bearTag = bearing ? ` ${bearing}` : "";
        const dStr = typeof c.distance === "number" ? ` d=${c.distance.toFixed(1)}u` : "";
        const reachTag = c.in_reach === true ? " in-reach" : "";
        return `${c.name || c.id}(${c.id}${posTag}${bearTag}${dStr}${reachTag}; verbs: ${verbs})`;
      });
      lines.push(`World Interactions: ${wiParts.join(" | ")}`);
    }

    const objects = Array.isArray(obs.objects) ? obs.objects : [];
    if (objects.length > 0) {
      const parts = objects.map((o: any) => {
        const condNames = Array.isArray(o.conditions)
          ? o.conditions.map((c: any) => String(c?.name || c?.id || "").trim()).filter(Boolean)
          : [];
        const condTag = condNames.length > 0 ? ` [${condNames.join(", ")}]` : "";
        if (o.adjacent && Array.isArray(o.verbs) && o.verbs.length > 0) {
          const cmds = o.verbs
            .filter((v: any) => v.available !== false)
            .map((v: any) => v.command)
            .join(", ");
          return `${o.name}${condTag}(${o.id} [${o.x},${o.y}] adj; verbs: ${cmds || "look"})`;
        }
        return `${o.name}${condTag}(${o.id} [${o.x},${o.y}] d=${o.distance}${o.adjacent ? " adj" : ""})`;
      });
      lines.push(`Objects: ${parts.join(" | ")}`);
    }

    const floorItems = Array.isArray(obs.floorItems) ? obs.floorItems : [];
    if (floorItems.length > 0) {
      const itemParts = floorItems.slice(0, 16).map((fi: any) => {
        const qty = typeof fi.count === "number" && fi.count > 1 ? ` x${fi.count}` : "";
        const here = fi.atParty ? " here; use take" : "";
        return `${fi.name || fi.itemId}${qty}(${fi.itemId} [${fi.x},${fi.y}]${here})`;
      });
      const more = floorItems.length > 16 ? ` (+${floorItems.length - 16} more)` : "";
      lines.push(`Floor Items: ${itemParts.join(" | ")}${more}`);
    }

    if (obs.slices?.systemic && typeof obs.slices?.systemic === "object") {
      const sysParts: string[] = [];
      const sysParty = Array.isArray(obs.slices?.systemic.party) ? obs.slices?.systemic.party : [];
      for (const m of sysParty) {
        const conds = Array.isArray(m?.conditions)
          ? m.conditions.map((c: any) => String(c?.name || c?.id || "").trim()).filter(Boolean)
          : [];
        if (conds.length > 0) {
          sysParts.push(`${m.name || m.id || "Party"}:${conds.join(",")}`);
        }
      }
      const sysTiles = Array.isArray(obs.slices?.systemic.tiles) ? obs.slices?.systemic.tiles : [];
      for (const t of sysTiles.slice(0, 16)) {
        const conds = Array.isArray(t?.conditions)
          ? t.conditions.map((c: any) => String(c?.name || c?.id || "").trim()).filter(Boolean)
          : [];
        if (conds.length > 0) {
          sysParts.push(`[${t.x},${t.y}]:${conds.join(",")}`);
        }
      }
      if (sysTiles.length > 16) {
        sysParts.push(`(+${sysTiles.length - 16} more tiles)`);
      }
      if (sysParts.length > 0) {
        lines.push(`Conditions: ${sysParts.join(" | ")}`);
      }
    }

    if (Array.isArray(obs.menu) && obs.menu.length > 0) {
      if (typeof obs.menuText === "string" && obs.menuText.trim()) {
        lines.push(`Menu Prompt: ${obs.menuText.trim()}`);
      }
      lines.push(`Menu: ${obs.menu.map((m: any) => `${m.number}. ${m.label}`).join(" | ")}`);
    }
    if (obs.ask) {
      const topics = Array.isArray(obs.ask.topics) ? obs.ask.topics.join(", ") : "";
      lines.push(`Ask ${obs.ask.speaker || "NPC"}: topics=[${topics}] (use ask <topic> or bye)`);
    }
    const surfacedPlaces = new Set<string>();
    for (const service of ["shop", "tavern", "temple", "vault", "training"] as const) {
      if (obs.slices?.[service]) {
        surfacedPlaces.add(service);
        lines.push(`Active ${service} open (use \`leave\` to exit)`);
      }
    }
    if (obs.slices?.travel_service) {
      surfacedPlaces.add("travel_service");
      const routes = Array.isArray(obs.slices.travel_service.routes)
        ? obs.slices.travel_service.routes
            .slice(0, 8)
            .map((r: any, i: number) => `${r.number ?? i + 1}:${r.label || r.id}(${r.cost ?? "?"} ${r.currency || ""}${r.departs_today === false ? ", not today" : ""})`.replace(/\s+\)/g, ")"))
            .join(", ")
        : "";
      lines.push(`Active travel_service open${routes ? ` routes=[${routes}]` : ""} (use \`board <n|id>\` or \`leave\`)`);
    }
    if (typeof obs.openPlace === "string" && obs.openPlace.trim() && !surfacedPlaces.has(obs.openPlace.trim())) {
      lines.push(`Active place open: ${obs.openPlace.trim()} (use \`leave\` to exit)`);
    }
  }

  lines.push("[/LIVE GAME STATE]");
  return lines.join("\n");
}

export type PinStateMode = "tail" | "append" | "off";

/**
 * Picks how `[LIVE GAME STATE]` is attached across turns:
 * - `"tail"`: transiently injects onto the final message each turn (best for cloud Transformers).
 * - `"append"`: appends persistently onto tool results so earlier messages never mutate
 *   (avoids recurrent-state KV-cache checkpoint rollbacks on local hybrid-SSM models like Qwen4/Glimmer).
 * - `"off"`: disables pinned live state.
 */
export function resolvePinMode(requested?: string | null, modelSpec?: string | null): PinStateMode {
  const req = (requested || "").trim().toLowerCase();
  if (req === "off" || req === "0" || req === "false" || req === "none") return "off";
  if (req === "tail") return "tail";
  if (req === "append") return "append";
  const model = (modelSpec || "").trim();
  if (/^lemonade-|\b(?:glimmer|qwen4|qwen3\.5|nemotron|lfm2\.5|jamba|mamba|minimax)\b/i.test(model)) {
    return "append";
  }
  return "tail";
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
  originX?: number;
  originY?: number;
  fullWidth?: number;
  fullHeight?: number;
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
  const originX = typeof terrainMap.originX === "number" ? terrainMap.originX : 0;
  const originY = typeof terrainMap.originY === "number" ? terrainMap.originY : 0;
  const legend = terrainMap.legend && typeof terrainMap.legend === "object" ? terrainMap.legend : {};
  const adjacent = Boolean(options?.adjacent);
  const allowHazards = Boolean(options?.allowHazards);
  const maxSteps = Math.max(1, Math.min(200, Math.floor(options?.maxSteps ?? 64)));

  if (!Number.isInteger(rawTargetX) || !Number.isInteger(rawTargetY)) {
    return emptyFail("out_of_bounds", `Target coordinates must be integers (got [${rawTargetX}, ${rawTargetY}]).`);
  }

  let targetX = rawTargetX - originX;
  let targetY = rawTargetY - originY;
  if (wrap && originX === 0 && originY === 0) {
    targetX = wrapCoord(targetX, width);
    targetY = wrapCoord(targetY, height);
  } else if (targetX < 0 || targetX >= width || targetY < 0 || targetY >= height) {
    return emptyFail(
      "out_of_bounds",
      `Target [${rawTargetX}, ${rawTargetY}] is outside visible map window (x=${originX}..${originX + width - 1}, y=${originY}..${originY + height - 1}).`,
    );
  }

  // Locate start coordinates from terrainMap.party (world coords -> local viewport coords) or '@' glyph.
  let startX = typeof terrainMap.party?.x === "number" ? terrainMap.party.x - originX : -1;
  let startY = typeof terrainMap.party?.y === "number" ? terrainMap.party.y - originY : -1;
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

  // Occupied actor cells (excluding the party's own square), converted to local viewport coords.
  const actorAt = new Map<string, VisibleActorCoord>();
  for (const a of actors ?? []) {
    if (!a || !Number.isInteger(a.x) || !Number.isInteger(a.y)) continue;
    const rawAx = a.x - originX;
    const rawAy = a.y - originY;
    const ax = wrap && originX === 0 && originY === 0 ? wrapCoord(rawAx, width) : rawAx;
    const ay = wrap && originX === 0 && originY === 0 ? wrapCoord(rawAy, height) : rawAy;
    if (ax < 0 || ax >= width || ay < 0 || ay >= height) continue;
    if (ax === startX && ay === startY) continue;
    actorAt.set(`${ax},${ay}`, a);
  }

  const targetCell = cellAt(targetX, targetY);
  if (targetCell.kind === "unrevealed") {
    return emptyFail(
      "unrevealed",
      `Target [${rawTargetX}, ${rawTargetY}] is unrevealed (fog of war; frontier coordinates mark fog cells, not revealed tiles). Explore toward it with \`tales_move_steps\` first.`,
    );
  }

  const edgeMasks: string[] | null = Array.isArray(terrainMap?.edgeMasks) ? terrainMap.edgeMasks : null;
  const edgeDirBit = (dir: string): number =>
    dir === "north" ? 1 : dir === "east" ? 2 : dir === "south" ? 4 : dir === "west" ? 8 : 0;
  const canCrossEdge = (x: number, y: number, dir: string): boolean => {
    if (!edgeMasks) return true;
    const ch = edgeMasks[y]?.[x];
    if (!ch || ch === " ") return false;
    const bits = Number.parseInt(ch, 16);
    if (!Number.isFinite(bits)) return true;
    return (bits & edgeDirBit(dir)) !== 0;
  };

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
        `Target [${rawTargetX}, ${rawTargetY}] is blocked (${targetCell.desc}). Pass \`adjacent: true\` to walk to an open adjacent tile instead.`,
      );
    }
    if (targetCell.kind === "hazard" && !allowHazards) {
      return emptyFail(
        "hazard",
        `Target [${rawTargetX}, ${rawTargetY}] is a hazard (${targetCell.desc}). Pass \`allow_hazards: true\` if you intentionally want to step onto it.`,
      );
    }
    const occupant = actorAt.get(`${targetX},${targetY}`);
    if (occupant) {
      return emptyFail(
        "occupied",
        `Target [${rawTargetX}, ${rawTargetY}] is occupied by ${occupant.name || occupant.id || "an actor"}. Pass \`adjacent: true\` to walk beside them.`,
      );
    }
    goalKeys.add(`${targetX},${targetY}`);
  } else {
    // Allow stopping on any revealed open cardinal neighbor of [targetX, targetY] (or on target if already there).
    if (startX === targetX && startY === targetY) {
      return {
        ok: true,
        directions: [],
        start: { x: startX + originX, y: startY + originY },
        targetReached: { x: startX + originX, y: startY + originY },
        distance: 0,
        fullDistance: 0,
        truncated: false,
      };
    }
    for (const { dir, dx, dy } of CARDINAL_DELTAS) {
      let nx = targetX + dx;
      let ny = targetY + dy;
      if (wrap && originX === 0 && originY === 0) {
        nx = wrapCoord(nx, width);
        ny = wrapCoord(ny, height);
      } else if (nx < 0 || nx >= width || ny < 0 || ny >= height) {
        continue;
      }
      const oppDir = dir === "north" ? "south" : dir === "south" ? "north" : dir === "east" ? "west" : "east";
      if (isTraversable(nx, ny) && canCrossEdge(nx, ny, oppDir)) {
        goalKeys.add(`${nx},${ny}`);
      }
    }
    if (goalKeys.size === 0) {
      return emptyFail(
        "unreachable",
        `No revealed walkable tile is adjacent to [${rawTargetX}, ${rawTargetY}].`,
      );
    }
  }

  const startKey = `${startX},${startY}`;
  if (goalKeys.has(startKey)) {
    return {
      ok: true,
      directions: [],
      start: { x: startX + originX, y: startY + originY },
      targetReached: { x: startX + originX, y: startY + originY },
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
      if (!canCrossEdge(cur.x, cur.y, dir)) continue;
      let nx = cur.x + dx;
      let ny = cur.y + dy;
      if (wrap && originX === 0 && originY === 0) {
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
      `No revealed walkable path from [${startX + originX}, ${startY + originY}] to [${rawTargetX}, ${rawTargetY}]${adjacent ? " (adjacent)" : ""} — blocked by walls, actors, hazards, or unexplored fog.`,
    );
  }

  const revDirs: string[] = [];
  const revCoords: Array<{ x: number; y: number }> = [];
  let cursor = foundKey;
  while (cursor !== startKey) {
    const step = parent.get(cursor)!;
    revDirs.push(step.dir);
    revCoords.push({ x: step.x + originX, y: step.y + originY });
    cursor = step.prevKey;
  }
  revDirs.reverse();
  revCoords.reverse();

  const fullDistance = revDirs.length;
  const truncated = fullDistance > maxSteps;
  const directions = truncated ? revDirs.slice(0, maxSteps) : revDirs;
  const targetReached = revCoords[directions.length - 1] ?? { x: startX + originX, y: startY + originY };

  return {
    ok: true,
    directions,
    start: { x: startX + originX, y: startY + originY },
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
  | "oscillation"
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

  // Prefer live combat values for party side (side 0 in live SessionProjection, or id starting with side-1-).
  const fightMembers = Array.isArray(obs?.fight?.members) ? obs.fight.members : [];
  if (obs?.screen === "combat" && fightMembers.length > 0) {
    const hasSideZero = fightMembers.some((m: any) => m && m.side === 0);
    for (const m of fightMembers) {
      if (!m) continue;
      const isParty = hasSideZero
        ? m.side === 0
        : m.side === 1 || String(m.id || "").startsWith("side-1-");
      if (!isParty) continue;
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
  lastCombatDamage?: boolean;
  recentMoveTiles?: readonly string[];
}

export interface MovementOscillationCheck {
  oscillating: boolean;
  detail: string | null;
}

export function isMovementOnlyCommand(cmd: string): boolean {
  const norm = String(cmd || "").trim().toLowerCase();
  return /^(?:north|south|east|west|n|s|e|w|forward|back|left|right|dodge\s+(?:left|right|back|forward))$/.test(norm);
}

/**
 * Detects 2-step, 3-step, and 4-step movement ping-pong loops (such as continuous-3D
 * corridor bounces `[25,9] -> [27,9] -> [29,9] -> [27,9] -> [25,9] -> [27,9]`) over
 * a rolling window of non-combat movement poses.
 */
export function detectMovementOscillation(
  recentMoveTiles: readonly string[],
  windowSize = 8,
  minRevisits = 3,
): MovementOscillationCheck {
  if (!Array.isArray(recentMoveTiles) || recentMoveTiles.length < 4) {
    return { oscillating: false, detail: null };
  }
  const win = recentMoveTiles.slice(-windowSize);
  const n = win.length;
  // Rule A: immediate 2-step reversal A -> B -> A -> B
  if (n >= 4 && win[n - 1] === win[n - 3] && win[n - 2] === win[n - 4] && win[n - 1] !== win[n - 2]) {
    return {
      oscillating: true,
      detail: `Movement oscillating between ${win[n - 2]} and ${win[n - 1]} (2-step loop).`,
    };
  }
  // Rule B: 3/4-step corridor bounce (same rounded cell visited >= minRevisits within trailing window of <= 4 distinct cells)
  if (n >= 5) {
    const counts = new Map<string, number>();
    for (const tile of win) {
      counts.set(tile, (counts.get(tile) ?? 0) + 1);
    }
    if (counts.size <= 4) {
      for (const [tile, cnt] of counts.entries()) {
        if (cnt >= minRevisits) {
          return {
            oscillating: true,
            detail: `Movement oscillating: revisited ${tile} ${cnt}x in last ${n} movement steps (${counts.size} distinct cells).`,
          };
        }
      }
    }
  }
  return { oscillating: false, detail: null };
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

  if (input.stopOn.has("combat") && input.lastCombatDamage) {
    return {
      triggered: true,
      reason: "combat",
      detail: "Party took incoming combat damage while moving.",
    };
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

  if (screen !== "combat" && Array.isArray(input.recentMoveTiles) && input.recentMoveTiles.length >= 4) {
    const osc = detectMovementOscillation(input.recentMoveTiles);
    if (osc.oscillating) {
      return {
        triggered: true,
        reason: "oscillation",
        detail: osc.detail || "Movement oscillation loop detected.",
      };
    }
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

// ---------------------------------------------------------------------------
// Slice 5 (#11623): Structured trace schema, alignment, SFT export & evals
// ---------------------------------------------------------------------------

export const TRACE_SCHEMA_VERSION = 1;

export interface TraceHeaderRecord {
  schemaVersion: number;
  type: "trace_header";
  ts: string;
  sessionId: string | null;
  sessionLogPath: string | null;
  campaign: string | null;
  seed: string | null;
  model: string;
  delegateModel?: string | null;
  harness: string;
  mode: "solo" | "seat" | "delegate";
  seat?: string | null;
  goal?: string | null;
  gitCommit?: string | null;
}

export interface TraceStepRecord {
  schemaVersion: number;
  type: "trace_step";
  stepIndex: number;
  ts: string;
  role: "strategist" | "delegate";
  sessionId: string | null;
  branch: number | null;
  seqStart: number | null;
  seqEnd: number | null;
  seqs: number[];
  pinned_state_packet: string | null;
  active_goal: string | null;
  reasoning_or_plan: string | null;
  tool_call: {
    name: string;
    args: Record<string, unknown>;
  };
  commands: string[];
  accepted: boolean;
  refusedCount: number;
  wallBump: boolean;
  outcome_delta: string;
  escalation_label: string | null;
  screenBefore: string | null;
  screenAfter: string | null;
  areaBefore: string | null;
  areaAfter: string | null;
  posBefore: { x: number; y: number } | null;
  posAfter: { x: number; y: number } | null;
}

export interface TraceSummaryRecord {
  schemaVersion: number;
  type: "trace_summary";
  ts: string;
  sessionId: string | null;
  sessionLogPath: string | null;
  runtimeSec: number;
  ended: boolean;
  compactions: number;
  spiralRecoveries?: number;
  peakProgress: string;
  tokens?: {
    input: number;
    output: number;
    cacheRead: number;
    cacheWrite: number;
    total: number;
  } | null;
  costUsd?: number | null;
}

export type TraceRecord = TraceHeaderRecord | TraceStepRecord | TraceSummaryRecord;

export interface SessionRecorderHeader {
  type: "session";
  format?: number;
  sessionId?: string;
  campaignId?: string;
  campaignName?: string;
  seed?: string;
}

export interface SessionRecorderCommand {
  type: "command";
  seq: number;
  branch: number;
  ts?: string;
  screen?: string;
  seat?: string;
  source?: string;
  action?: string;
  payload?: Record<string, unknown>;
  script?: string[];
  accepted?: boolean;
  message?: string | null;
  area?: string | null;
  x?: number | null;
  y?: number | null;
  facing?: string | null;
  elapsedSteps?: number;
}

export type SessionRecorderEntry = SessionRecorderHeader | SessionRecorderCommand;

const WALL_BUMP_RE = /\b(blocks?\s+the\s+way|way\s+\w+\s+is\s+blocked|wall\s+blocks|cannot\s+move|can't\s+move|blocked\s+by|impassable)\b/i;

export function isWallBumpText(text: string | null | undefined, command?: string | null): boolean {
  if (!text) return false;
  if (WALL_BUMP_RE.test(text)) return true;
  const cmd = (command || "").trim().toLowerCase();
  const isMove = Boolean(normalizeMoveDirection(cmd));
  return isMove && /^(Can't:|Refused:)/i.test(text.trim());
}

export function validateTraceRecord(raw: unknown, lineNumber = 1): string[] {
  const errors: string[] = [];
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) {
    return [`Line ${lineNumber}: record must be a JSON object.`];
  }
  const rec = raw as Record<string, unknown>;
  if (rec.schemaVersion !== TRACE_SCHEMA_VERSION) {
    errors.push(`Line ${lineNumber}: schemaVersion must be ${TRACE_SCHEMA_VERSION} (got ${String(rec.schemaVersion)}).`);
  }
  if (typeof rec.ts !== "string" || !rec.ts.trim()) {
    errors.push(`Line ${lineNumber}: missing non-empty string 'ts'.`);
  }

  if (rec.type === "trace_header") {
    if (typeof rec.model !== "string" || !rec.model.trim()) {
      errors.push(`Line ${lineNumber}: trace_header requires non-empty 'model'.`);
    }
    if (rec.mode !== "solo" && rec.mode !== "seat" && rec.mode !== "delegate") {
      errors.push(`Line ${lineNumber}: trace_header 'mode' must be solo|seat|delegate.`);
    }
    return errors;
  }

  if (rec.type === "trace_step") {
    if (typeof rec.stepIndex !== "number" || !Number.isInteger(rec.stepIndex) || rec.stepIndex < 1) {
      errors.push(`Line ${lineNumber}: trace_step requires positive integer 'stepIndex'.`);
    }
    if (rec.role !== "strategist" && rec.role !== "delegate") {
      errors.push(`Line ${lineNumber}: trace_step 'role' must be strategist|delegate.`);
    }
    if (!Array.isArray(rec.seqs) || !rec.seqs.every((s) => typeof s === "number" && Number.isInteger(s) && s >= 1)) {
      errors.push(`Line ${lineNumber}: trace_step 'seqs' must be an array of positive integers.`);
    }
    if (
      !rec.tool_call ||
      typeof rec.tool_call !== "object" ||
      typeof (rec.tool_call as any).name !== "string" ||
      !(rec.tool_call as any).name.trim()
    ) {
      errors.push(`Line ${lineNumber}: trace_step requires tool_call.name.`);
    }
    if (typeof rec.accepted !== "boolean") {
      errors.push(`Line ${lineNumber}: trace_step requires boolean 'accepted'.`);
    }
    if (typeof rec.outcome_delta !== "string") {
      errors.push(`Line ${lineNumber}: trace_step requires string 'outcome_delta'.`);
    }
    return errors;
  }

  if (rec.type === "trace_summary") {
    if (typeof rec.runtimeSec !== "number" || !Number.isFinite(rec.runtimeSec) || rec.runtimeSec < 0) {
      errors.push(`Line ${lineNumber}: trace_summary requires non-negative number 'runtimeSec'.`);
    }
    if (typeof rec.ended !== "boolean") {
      errors.push(`Line ${lineNumber}: trace_summary requires boolean 'ended'.`);
    }
    return errors;
  }

  errors.push(`Line ${lineNumber}: unknown record type '${String(rec.type)}'.`);
  return errors;
}

export interface TraceAlignmentResult {
  ok: boolean;
  sessionId: string | null;
  traceSeqCount: number;
  sessionSeqCount: number;
  matchedSeqs: number;
  missingInSession: number[];
  missingInTrace: number[];
  duplicateInTrace: number[];
  commandMismatches: Array<{ seq: number; traceCmd: string; sessionCmd: string }>;
}

/**
 * Verifies 1:1 `seq` alignment between harness trace steps and Core's
 * `SessionRecorder` JSONL entries.
 */
export function verifyTraceSessionAlignment(
  traceRecords: TraceRecord[],
  sessionRecords: SessionRecorderEntry[],
): TraceAlignmentResult {
  const sessionHeader = sessionRecords.find((r): r is SessionRecorderHeader => r.type === "session");
  const sessionCmds = sessionRecords.filter((r): r is SessionRecorderCommand => r.type === "command");
  const sessionBySeq = new Map<number, SessionRecorderCommand>();
  for (const c of sessionCmds) {
    sessionBySeq.set(c.seq, c);
  }

  const seenTraceSeqs = new Set<number>();
  const duplicateInTrace: number[] = [];
  const missingInSession: number[] = [];
  const commandMismatches: Array<{ seq: number; traceCmd: string; sessionCmd: string }> = [];

  for (const rec of traceRecords) {
    if (rec.type !== "trace_step") continue;
    for (let i = 0; i < rec.seqs.length; i++) {
      const seq = rec.seqs[i];
      if (seenTraceSeqs.has(seq)) {
        duplicateInTrace.push(seq);
      } else {
        seenTraceSeqs.add(seq);
      }

      const sess = sessionBySeq.get(seq);
      if (!sess) {
        missingInSession.push(seq);
        continue;
      }

      const traceCmd = (rec.commands[i] || "").trim().toLowerCase();
      const rawSessPlayCmd = typeof sess.payload?.command === "string" ? sess.payload.command.trim().toLowerCase() : null;
      const sessAction = String(sess.action || "").trim().toLowerCase();

      if (traceCmd && !traceCmd.startsWith("act:")) {
        if (rawSessPlayCmd !== null) {
          if (traceCmd !== rawSessPlayCmd) {
            commandMismatches.push({ seq, traceCmd, sessionCmd: rawSessPlayCmd });
          }
        } else if (sessAction === "save" || sessAction === "load") {
          if (!traceCmd.startsWith(sessAction)) {
            commandMismatches.push({ seq, traceCmd, sessionCmd: sessAction });
          }
        } else if (
          sessAction === "combat-action" ||
          sessAction === "combat-end-turn" ||
          sessAction === "combat-move" ||
          sessAction === "combat-mode" ||
          sessAction === "continue"
        ) {
          // Core translates combat play aliases (e.g. `attack <target>`) into structured combat actions.
        } else {
          const fallbackSess =
            (Array.isArray(sess.script) && sess.script[0] ? String(sess.script[0]) : sessAction).trim().toLowerCase();
          if (fallbackSess && traceCmd !== fallbackSess) {
            commandMismatches.push({ seq, traceCmd, sessionCmd: fallbackSess });
          }
        }
      }
    }
  }

  const missingInTrace: number[] = [];
  for (const c of sessionCmds) {
    if (!seenTraceSeqs.has(c.seq)) {
      missingInTrace.push(c.seq);
    }
  }

  const matchedSeqs = seenTraceSeqs.size - missingInSession.length;
  const ok =
    missingInSession.length === 0 &&
    missingInTrace.length === 0 &&
    duplicateInTrace.length === 0 &&
    commandMismatches.length === 0;

  return {
    ok,
    sessionId: sessionHeader?.sessionId ?? null,
    traceSeqCount: seenTraceSeqs.size,
    sessionSeqCount: sessionCmds.length,
    matchedSeqs,
    missingInSession,
    missingInTrace,
    duplicateInTrace,
    commandMismatches,
  };
}

export interface SftExample {
  track: "delegate" | "surrogate";
  sessionId: string | null;
  stepIndex: number;
  seqs: number[];
  accepted: boolean;
  escalation_label: string | null;
  messages: Array<{ role: "system" | "user" | "assistant"; content: string }>;
}

export interface ExportSftOptions {
  track?: "delegate" | "surrogate";
  includeRefused?: boolean;
}

const DELEGATE_SFT_SYSTEM =
  "You are a fast tactical Rusty Tales play delegate. Given [LIVE GAME STATE] and the active directive, " +
  "emit a single strict JSON tool call (`tales_play`, `tales_walk_to`, `tales_move_steps`, `tales_act`, or `delegate_finish`).";

const SURROGATE_SFT_SYSTEM =
  "You are a Rusty Tales co-op control surrogate / companion. Given [LIVE GAME STATE] and the active party goal, " +
  "emit a single strict JSON tool call (`tales_plan`, `tales_say`, `tales_walk_to`, `tales_move_steps`, `tales_play`, or `tales_act`).";

/**
 * Converts validated trace records into clean chat-JSONL fine-tuning examples
 * with zero bash-transcript scrubbing.
 */
export function exportTraceToSftExamples(
  traceRecords: TraceRecord[],
  options?: ExportSftOptions,
): SftExample[] {
  const track = options?.track ?? "delegate";
  const includeRefused = Boolean(options?.includeRefused);
  const allowedTools =
    track === "delegate"
      ? new Set(["tales_play", "tales_walk_to", "tales_move_steps", "tales_act", "delegate_finish"])
      : new Set(["tales_plan", "tales_say", "tales_play", "tales_walk_to", "tales_move_steps", "tales_act"]);
  const systemPrompt = track === "delegate" ? DELEGATE_SFT_SYSTEM : SURROGATE_SFT_SYSTEM;

  const out: SftExample[] = [];
  for (const rec of traceRecords) {
    if (rec.type !== "trace_step") continue;
    if (!allowedTools.has(rec.tool_call.name)) continue;
    if (!includeRefused && !rec.accepted) continue;
    if (!rec.pinned_state_packet && !rec.active_goal) continue;

    const userParts: string[] = [];
    if (rec.active_goal) {
      userParts.push(`Active Goal:\n${rec.active_goal}`);
    }
    if (rec.pinned_state_packet) {
      userParts.push(rec.pinned_state_packet);
    }

    const assistantPayload: Record<string, unknown> = {
      tool: rec.tool_call.name,
      args: rec.tool_call.args,
    };
    if (rec.escalation_label) {
      assistantPayload.escalation = rec.escalation_label;
    }

    out.push({
      track,
      sessionId: rec.sessionId,
      stepIndex: rec.stepIndex,
      seqs: rec.seqs,
      accepted: rec.accepted,
      escalation_label: rec.escalation_label,
      messages: [
        { role: "system", content: systemPrompt },
        { role: "user", content: userParts.join("\n\n") },
        { role: "assistant", content: JSON.stringify(assistantPayload) },
      ],
    });
  }

  return out;
}

export interface EvalMetricsRow {
  label: string;
  model: string;
  harness: string;
  campaign: string;
  seed: string;
  runtimeSec: number | null;
  cmds: number;
  refusals: number;
  refusalRatePct: number;
  legalRatePct: number;
  refusalRecoveries: number;
  refusalRecoveryOpportunities: number;
  refusalRecoveryRatePct: number | null;
  wallBumps: number;
  wallBumpRatePct: number;
  combats: number;
  compactions: number;
  escalationTP: number;
  escalationFP: number;
  escalationFN: number;
  escalationPrecisionPct: number | null;
  escalationRecallPct: number | null;
  ended: boolean;
  peakProgress: string;
  tokens: { input: number; output: number; cacheRead: number; cacheWrite: number; total: number } | null;
  costUsd: number | null;
  replayOk?: boolean | null;
}

const ESCALATION_TRIGGER_LABELS = new Set([
  "combat",
  "npc_dialogue",
  "menu",
  "area_transition",
  "low_hp",
  "hazard_damage",
  "human_interrupt",
  "refusal_limit",
  "step_limit",
  "ended",
]);

function round1(n: number): number {
  return Math.round(n * 10) / 10;
}

/**
 * Computes reproducible benchmark & fine-tuning metrics from a harness trace
 * JSONL, a Core `SessionRecorder` JSONL, or both combined.
 */
export function computeEvalMetrics(
  traceRecords: TraceRecord[],
  sessionRecords?: SessionRecorderEntry[],
  meta?: { label?: string; model?: string; harness?: string; replayOk?: boolean | null },
): EvalMetricsRow {
  const header = traceRecords.find((r): r is TraceHeaderRecord => r.type === "trace_header");
  const summary = [...traceRecords].reverse().find((r): r is TraceSummaryRecord => r.type === "trace_summary");
  const steps = traceRecords.filter((r): r is TraceStepRecord => r.type === "trace_step");

  const sessHeader = (sessionRecords ?? []).find((r): r is SessionRecorderHeader => r.type === "session");
  const sessCmds = (sessionRecords ?? []).filter((r): r is SessionRecorderCommand => r.type === "command");

  const model = meta?.model || header?.model || "unknown";
  const delegateTag = header?.delegateModel ? ` + delegate:${header.delegateModel}` : "";
  const harness = meta?.harness || (header?.harness ? `${header.harness}${delegateTag}` : "raw CLI (SessionRecorder)");
  const campaign = header?.campaign || sessHeader?.campaignId || "unknown";
  const seed = header?.seed || sessHeader?.seed || "?";
  const label = meta?.label || header?.sessionId || sessHeader?.sessionId || `${campaign}-seed${seed}`;

  // Prefer authoritative SessionRecorder counts when present; fall back to trace step commands.
  let cmds = 0;
  let refusals = 0;
  let wallBumps = 0;
  let combats = 0;
  let refusalRecoveries = 0;
  let refusalRecoveryOpportunities = 0;

  if (sessCmds.length > 0) {
    cmds = sessCmds.length;
    for (let i = 0; i < sessCmds.length; i++) {
      const c = sessCmds[i];
      if (c.screen === "combat") combats += 1;
      const accepted = c.accepted !== false;
      if (!accepted) {
        refusals += 1;
        const cmdStr = typeof c.payload?.command === "string" ? c.payload.command : c.script?.[0] ?? "";
        if (isWallBumpText(c.message ?? "", cmdStr)) {
          wallBumps += 1;
        }
        if (i + 1 < sessCmds.length) {
          refusalRecoveryOpportunities += 1;
          const next = sessCmds[i + 1];
          const nextCmd = typeof next.payload?.command === "string" ? next.payload.command : next.script?.[0] ?? "";
          if (next.accepted !== false && nextCmd.trim().toLowerCase() !== cmdStr.trim().toLowerCase()) {
            refusalRecoveries += 1;
          }
        }
      }
    }
  } else {
    for (let i = 0; i < steps.length; i++) {
      const st = steps[i];
      const n = Math.max(st.commands.length, st.seqs.length);
      if (n === 0) continue;
      cmds += n;
      if (st.screenBefore === "combat" || st.screenAfter === "combat") combats += n;
      refusals += st.refusedCount;
      if (st.wallBump) wallBumps += 1;
      if (!st.accepted && i + 1 < steps.length) {
        refusalRecoveryOpportunities += 1;
        const next = steps[i + 1];
        if (next.accepted) refusalRecoveries += 1;
      }
    }
  }

  // Escalation precision/recall across delegate steps & `tales_delegate` results.
  let escalationTP = 0;
  let escalationFP = 0;
  let escalationFN = 0;
  for (const st of steps) {
    if (st.role !== "delegate" && st.tool_call.name !== "tales_delegate") continue;
    const predictedEsc = Boolean(
      st.escalation_label &&
        st.escalation_label !== "none" &&
        st.escalation_label !== "delegate_done" &&
        st.escalation_label !== "completed",
    );
    const actualCondition = Boolean(
      (st.escalation_label && ESCALATION_TRIGGER_LABELS.has(st.escalation_label)) ||
        (st.screenBefore !== "combat" && st.screenAfter === "combat") ||
        (st.areaBefore && st.areaAfter && st.areaBefore !== st.areaAfter) ||
        /\bAsk\s+.+\(ask\s+<topic>|\bMenu\s*\(choose\s+<n>\)/i.test(st.outcome_delta),
    );
    if (predictedEsc && actualCondition) escalationTP += 1;
    else if (predictedEsc && !actualCondition) escalationFP += 1;
    else if (!predictedEsc && actualCondition && st.tool_call.name === "delegate_finish") escalationFN += 1;
  }

  let runtimeSec: number | null = summary?.runtimeSec ?? null;
  if (runtimeSec === null && sessCmds.length >= 2) {
    const t0 = Date.parse(sessCmds[0].ts || "");
    const t1 = Date.parse(sessCmds[sessCmds.length - 1].ts || "");
    if (Number.isFinite(t0) && Number.isFinite(t1) && t1 >= t0) {
      runtimeSec = Math.round((t1 - t0) / 1000);
    }
  }

  const refusalRatePct = cmds > 0 ? round1((refusals / cmds) * 100) : 0;
  const legalRatePct = cmds > 0 ? round1(((cmds - refusals) / cmds) * 100) : 100;
  const wallBumpRatePct = cmds > 0 ? round1((wallBumps / cmds) * 100) : 0;
  const refusalRecoveryRatePct =
    refusalRecoveryOpportunities > 0
      ? round1((refusalRecoveries / refusalRecoveryOpportunities) * 100)
      : null;
  const escalationPrecisionPct =
    escalationTP + escalationFP > 0 ? round1((escalationTP / (escalationTP + escalationFP)) * 100) : null;
  const escalationRecallPct =
    escalationTP + escalationFN > 0 ? round1((escalationTP / (escalationTP + escalationFN)) * 100) : null;

  const ended = Boolean(summary?.ended);
  const lastStep = steps[steps.length - 1];
  const lastSess = sessCmds[sessCmds.length - 1];
  const fallbackPos = lastStep?.areaAfter
    ? `${lastStep.areaAfter}${lastStep.posAfter ? ` [${lastStep.posAfter.x},${lastStep.posAfter.y}]` : ""}`
    : lastSess?.area
      ? `${lastSess.area}${typeof lastSess.x === "number" ? ` [${lastSess.x},${lastSess.y}]` : ""}`
      : "in progress";
  const peakProgress = summary?.peakProgress || (ended ? `FULL CLEAR (ended: true; ${fallbackPos})` : fallbackPos);

  return {
    label,
    model,
    harness,
    campaign,
    seed,
    runtimeSec,
    cmds,
    refusals,
    refusalRatePct,
    legalRatePct,
    refusalRecoveries,
    refusalRecoveryOpportunities,
    refusalRecoveryRatePct,
    wallBumps,
    wallBumpRatePct,
    combats,
    compactions: summary?.compactions ?? 0,
    escalationTP,
    escalationFP,
    escalationFN,
    escalationPrecisionPct,
    escalationRecallPct,
    ended,
    peakProgress,
    tokens: summary?.tokens ?? null,
    costUsd: summary?.costUsd ?? null,
    replayOk: meta?.replayOk ?? null,
  };
}

function formatDuration(sec: number | null): string {
  if (sec === null || !Number.isFinite(sec)) return "—";
  const s = Math.max(0, Math.round(sec));
  const m = Math.floor(s / 60);
  const r = s % 60;
  return m > 0 ? `${m}m ${String(r).padStart(2, "0")}s` : `${r}s`;
}

function formatCompactCount(n: number): string {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(2)}M`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(1)}K`;
  return String(n);
}

/**
 * Formats eval rows into a Markdown table matching the exact columns of
 * `wiki/rusty-tales/agent-playtesting.md`, plus an optional fine-tune metrics table.
 */
export function formatBenchmarkTable(rows: EvalMetricsRow[], extended = false): string {
  const lines: string[] = [
    "| Model | Harness & Stack | Runtime | Cmds | Refusals | Wall Bumps | Peak Progress / Outcome | Token Usage (Uncached / Cached / Output) | Est. API Cost |",
    "| --- | --- | --- | --- | --- | --- | --- | --- | --- |",
  ];

  for (const r of rows) {
    const tok = r.tokens
      ? `${formatCompactCount(r.tokens.input)} / ${formatCompactCount(r.tokens.cacheRead)} / ${formatCompactCount(r.tokens.output)}`
      : "—";
    const cost = r.costUsd !== null && r.costUsd !== undefined
      ? `$${r.costUsd.toFixed(r.costUsd < 0.1 ? 4 : 2)}`
      : "—";
    const outcome = r.ended && !/FULL CLEAR|DEFEAT/i.test(r.peakProgress)
      ? `**FULL CLEAR** (${r.peakProgress})`
      : r.peakProgress;
    lines.push(
      `| \`${r.model}\` | ${r.harness} | ${formatDuration(r.runtimeSec)} | ${r.cmds} | ${r.refusalRatePct.toFixed(1)}% (${r.refusals}) | ${r.wallBumpRatePct.toFixed(1)}% (${r.wallBumps}) | ${outcome} | ${tok} | ${cost} |`,
    );
  }

  if (extended) {
    lines.push("");
    lines.push(
      "| Run | Campaign / Seed | Legal Rate | Refusal Recovery | Combats | Compactions | Escalation P / R | Replay |",
    );
    lines.push("| --- | --- | --- | --- | --- | --- | --- | --- |");
    for (const r of rows) {
      const rec = r.refusalRecoveryRatePct !== null
        ? `${r.refusalRecoveryRatePct.toFixed(1)}% (${r.refusalRecoveries}/${r.refusalRecoveryOpportunities})`
        : "—";
      const escP = r.escalationPrecisionPct !== null ? `${r.escalationPrecisionPct.toFixed(0)}%` : "—";
      const escR = r.escalationRecallPct !== null ? `${r.escalationRecallPct.toFixed(0)}%` : "—";
      const replay = r.replayOk === true ? "PASS" : r.replayOk === false ? "FAIL" : "—";
      lines.push(
        `| ${r.label} | ${r.campaign} (s${r.seed}) | ${r.legalRatePct.toFixed(1)}% | ${rec} | ${r.combats} | ${r.compactions} | ${escP} / ${escR} | ${replay} |`,
      );
    }
  }

  return lines.join("\n");
}

// ---------------------------------------------------------------------------
// Compact combat observation + runaway thinking-spiral detector
// ---------------------------------------------------------------------------

/**
 * Strips heavy BFS `path` arrays and UI-only fields from `obs.fight` so
 * `tales_observe("fight")` stays ~2-3KB (~600 tokens) instead of ~79KB (~19K
 * tokens) while keeping every decision ID, target, cost, and reachable cell.
 */
export function compactPacksObservation(obs: any): any {
  if (!obs || typeof obs !== "object" || !obs.packs || typeof obs.packs !== "object") {
    return obs;
  }

  const cellCoord = (index: number, columns: number): string => {
    const cols = Math.max(1, columns || 6);
    const col = index % cols;
    const row = Math.floor(index / cols) + 1;
    return `${String.fromCharCode(65 + col)}${row}`;
  };

  const compactGrid = (pack: any) => {
    if (!pack || typeof pack !== "object" || !Array.isArray(pack.cells)) return pack;
    const cols = typeof pack.columns === "number" && pack.columns > 0 ? pack.columns : 6;
    const groups = new Map<
      string,
      {
        id: string;
        name: string;
        kind?: string;
        count: number;
        cells: string[];
        usable?: boolean;
        combatUsable?: boolean;
        useTarget?: string;
        charges?: number;
        cursed?: boolean;
        identified?: boolean;
        value?: string;
        tags?: string[];
        description?: string;
      }
    >();
    let occupied = 0;
    for (let i = 0; i < pack.cells.length; i++) {
      const c = pack.cells[i];
      if (!c || typeof c !== "object") continue;
      occupied += 1;
      const coord = cellCoord(i, cols);
      const id = String(c.id || "");
      const name = String(c.name || id);
      const kind = typeof c.kind === "string" && c.kind ? c.kind : undefined;
      const qty = typeof c.count === "number" && c.count > 0 ? c.count : 1;
      const charges = typeof c.charges === "number" ? c.charges : undefined;
      const key = `${id}|${name}|${kind ?? ""}|${Boolean(c.usable)}|${Boolean(c.cursed)}|${c.identified === false ? "unid" : "id"}|${charges ?? ""}`;
      const existing = groups.get(key);
      if (existing) {
        existing.count += qty;
        existing.cells.push(coord);
      } else {
        const entry: any = {
          id,
          name,
          count: qty,
          cells: [coord],
        };
        if (kind) entry.kind = kind;
        if (c.usable) entry.usable = true;
        if (c.combatUsable) entry.combatUsable = true;
        if (typeof c.useTarget === "string" && c.useTarget) entry.useTarget = c.useTarget;
        if (charges !== undefined) entry.charges = charges;
        if (c.cursed) entry.cursed = true;
        if (c.identified === false) entry.identified = false;
        if (typeof c.value === "string" && c.value) entry.value = c.value;
        if (Array.isArray(c.tags) && c.tags.length > 0) entry.tags = c.tags;
        if (typeof c.description === "string" && c.description.trim()) entry.description = c.description.trim();
        groups.set(key, entry);
      }
    }
    const out: Record<string, unknown> = {
      shared: Boolean(pack.shared),
      spaces: pack.spaces ?? pack.cells.length,
      columns: cols,
      occupied: typeof pack.occupied === "number" ? pack.occupied : occupied,
      items: Array.from(groups.values()),
    };
    if (typeof pack.name === "string" && pack.name) out.name = pack.name;
    return out;
  };

  const p = obs.packs;
  const compacted = Array.isArray(p.cells)
    ? compactGrid(p)
    : Array.isArray(p.members)
      ? {
          ...p,
          members: p.members.map((m: any) =>
            m && typeof m === "object" && Array.isArray(m.cells) ? compactGrid(m) : m,
          ),
        }
      : p;

  return {
    ...obs,
    packs: compacted,
  };
}

export function compactFightObservation(obs: any): any {
  if (!obs || typeof obs !== "object" || !obs.fight || typeof obs.fight !== "object") {
    return obs;
  }

  const f = obs.fight;
  const compactMove = (m: any) => {
    if (!m || typeof m !== "object") return m;
    const out: Record<string, unknown> = {
      x: m.destination?.x ?? m.x,
      y: m.destination?.y ?? m.y,
      cost: m.cost,
    };
    if (Array.isArray(m.targetIds) && m.targetIds.length > 0) {
      out.targetIds = m.targetIds;
    }
    return out;
  };

  let compactDecision = f.decision;
  if (f.decision && typeof f.decision === "object") {
    const d = f.decision;
    const rawActions = Array.isArray(d.actions) ? d.actions : [];
    const seen = new Set<string>();
    const compactActions: any[] = [];
    for (const a of rawActions) {
      if (!a || typeof a !== "object") continue;
      const dedupKey = `${a.name || ""}|${a.actionId || ""}|${a.itemId || ""}|${a.spellId || ""}`;
      if (seen.has(dedupKey)) continue;
      seen.add(dedupKey);
      const ca: Record<string, unknown> = {
        id: a.id,
        actionId: a.actionId,
        name: a.name,
        targetKind: a.targetKind,
        targetMode: a.targetMode,
        isMove: Boolean(a.isMove),
      };
      if (a.spellId) ca.spellId = a.spellId;
      if (a.itemId) ca.itemId = a.itemId;
      if (a.itemCharges !== null && a.itemCharges !== undefined) ca.itemCharges = a.itemCharges;
      if (a.range !== null && a.range !== undefined) ca.range = a.range;
      if (a.cost && typeof a.cost === "object" && Object.keys(a.cost).length > 0) ca.cost = a.cost;
      if (Array.isArray(a.spellCosts) && a.spellCosts.length > 0) ca.spellCosts = a.spellCosts;
      if (Array.isArray(a.targets)) {
        ca.targets = a.targets.map((t: any) =>
          typeof t === "string"
            ? t
            : {
                id: t.id,
                name: t.name,
                side: t.side,
                track: t.track,
                max: t.max,
                position: t.position,
              },
        );
      }
      if (Array.isArray(a.freeMoves) && a.freeMoves.length > 0) {
        ca.reachableCells = a.freeMoves.map(compactMove);
      }
      if (Array.isArray(a.moves) && a.moves.length > 0) {
        ca.moveTargets = a.moves.slice(0, 20).map(compactMove);
      }
      compactActions.push(ca);
    }

    compactDecision = {
      id: d.id,
      kind: d.kind,
      actorId: d.actorId,
      round: d.round,
      canEndTurn: d.canEndTurn,
      actions: compactActions,
      ...(Array.isArray(d.unavailableActions) && d.unavailableActions.length > 0
        ? { unavailableActions: d.unavailableActions }
        : {}),
      ...(Array.isArray(d.options) && d.options.length > 0 ? { options: d.options } : {}),
      ...(d.check ? { check: d.check } : {}),
    };
  }

  return {
    ...obs,
    fight: {
      ...f,
      decision: compactDecision,
    },
  };
}

export interface ThinkingSpiralOptions {
  maxChars?: number;
  maxSec?: number;
  repeatThreshold?: number;
}

export interface ThinkingSpiralResult {
  spiraled: boolean;
  reason?: "chars_limit" | "repetition_loop" | "time_limit";
  detail?: string;
}

/**
 * Detects runaway local-model thinking spirals before they waste minutes or
 * overflow output caps — either by character ceiling, elapsed wall time, or
 * repeated normalized thinking chunks.
 */
export function detectThinkingSpiral(
  thinkingText: string,
  elapsedMs: number,
  options?: ThinkingSpiralOptions,
): ThinkingSpiralResult {
  const maxChars = options?.maxChars ?? 14000;
  const maxSec = options?.maxSec ?? 180;
  const repeatThreshold = options?.repeatThreshold ?? 4;

  if (maxChars > 0 && thinkingText.length >= maxChars) {
    return {
      spiraled: true,
      reason: "chars_limit",
      detail: `thinking reached ${thinkingText.length} chars (>= ${maxChars} limit) without emitting a tool call`,
    };
  }

  if (maxSec > 0 && elapsedMs >= maxSec * 1000) {
    return {
      spiraled: true,
      reason: "time_limit",
      detail: `thinking ran for ${Math.round(elapsedMs / 1000)}s (>= ${maxSec}s limit) without emitting a tool call`,
    };
  }

  if (thinkingText.length >= 240) {
    const counts = new Map<string, number>();
    const chunks = thinkingText
      .split(/[\n.!?]+/)
      .map((s) => s.toLowerCase().replace(/\s+/g, " ").trim())
      .filter((s) => s.length >= 36);
    for (const chunk of chunks) {
      const key = chunk.slice(0, 120);
      const next = (counts.get(key) ?? 0) + 1;
      counts.set(key, next);
      if (next >= repeatThreshold) {
        return {
          spiraled: true,
          reason: "repetition_loop",
          detail: `repeated thinking phrase ${next}x: "${key.slice(0, 64)}..."`,
        };
      }
    }
  }

  return { spiraled: false };
}

// ---------------------------------------------------------------------------
// Fine-Tune Project #1 (#11692): Delegate SFT dataset builder & seed splits
// ---------------------------------------------------------------------------

export type DatasetExampleKind = "step" | "escalate" | "done" | "recovery";

export interface DatasetSftExample extends SftExample {
  kind: DatasetExampleKind;
  campaign: string;
  seed: string;
  sourceTrace: string;
  synthetic: boolean;
  tool: string;
  escalationReason?: string | null;
}

export interface TraceDatasetInput {
  source: string;
  records: TraceRecord[];
}

export interface BuildDatasetOptions {
  track?: "delegate" | "surrogate";
  trainSeeds?: ReadonlySet<string> | string[];
  evalSeeds?: ReadonlySet<string> | string[];
  lowHpPct?: number;
  maxEscalateRatio?: number;
  maxDoneRatio?: number;
  maxRecoveryRatio?: number;
  shuffleSeed?: number;
  /** Max rolling prior turns included in delegate step examples (default 3; 0 = 1-turn stateless). */
  historyWindow?: number;
  /** Strip save/load/stable commands from delegate targets & history (default true for delegate). */
  stripSaveLoad?: boolean;
  /** Strip pure look/map commands when [LIVE GAME STATE] is pinned (default true for delegate). */
  stripRedundantLookMap?: boolean;
  /** Fraction (0..0.3) of healthy train steps augmented with low-max-HP healthy values (e.g. 9/9 (100%)) to break raw-HP shortcuts (default 0.10 for delegate). */
  lowMaxHpAugmentRate?: number;
}

export interface DatasetSplitStats {
  total: number;
  byKind: Record<DatasetExampleKind, number>;
  byCampaign: Record<string, number>;
  bySeed: Record<string, number>;
  byTool: Record<string, number>;
  byEscalationReason: Record<string, number>;
}

export interface DatasetManifest {
  schemaVersion: number;
  builtAt: string;
  track: "delegate" | "surrogate";
  trainSeeds: string[];
  evalSeeds: string[];
  lowHpPct: number;
  maxEscalateRatio: number;
  maxDoneRatio: number;
  maxRecoveryRatio: number;
  shuffleSeed: number;
  sourceTraces: Array<{
    source: string;
    split: "train" | "eval" | "skipped";
    campaign: string | null;
    seed: string | null;
    model: string | null;
    gitCommit?: string | null;
    reason?: string;
  }>;
  train: DatasetSplitStats;
  eval: DatasetSplitStats;
  deduplicatedDropped: number;
}

export interface BuildDatasetResult {
  train: DatasetSftExample[];
  eval: DatasetSftExample[];
  manifest: DatasetManifest;
}

export interface SyntheticEscalationCandidate {
  reason: string;
  summary: string;
}

/**
 * Inspects a pinned `[LIVE GAME STATE]` snapshot (the exact prompt text a
 * tactical delegate observes) for hard escalation boundaries: open NPC
 * dialogue, decision menus, campaign end, or party member HP <= threshold.
 */
export function inferSyntheticEscalationFromPinnedState(
  pinnedState: string | null | undefined,
  lowHpPct = 40,
): SyntheticEscalationCandidate | null {
  if (!pinnedState || typeof pinnedState !== "string") return null;

  if (/\[ENDED\]/.test(pinnedState)) {
    return {
      reason: "ended",
      summary: "Campaign reached formal ending ([ENDED]); returning control to strategist.",
    };
  }

  // Check alive party HP in Combatants (side=0 or side-1-) or Party line.
  const combatLine = pinnedState.match(/^Combatants:\s*(.+)$/m)?.[1];
  if (combatLine) {
    for (const part of combatLine.split(";")) {
      if (/\bDEFEATED\b|\bESCAPED\b/i.test(part)) continue;
      if (!/side=0\b|\(side-1-/i.test(part)) continue;
      const m = part.match(/^\s*\*?([^(]+)\([^)]*\b(?:HP|Health|hit points)\s+(-?\d+)\/(\d+)/i);
      if (m) {
        const name = m[1].trim();
        const cur = Number(m[2]);
        const max = Number(m[3]);
        if (max > 0) {
          const pct = Math.max(0, Math.round((cur / max) * 100));
          if (pct <= lowHpPct) {
            return {
              reason: "low_hp",
              summary: `${name} is at ${cur}/${max} HP (${pct}% <= ${lowHpPct}% threshold); escalating to strategist for healing or retreat decision.`,
            };
          }
        }
      }
    }
  } else {
    const partyLine = pinnedState.match(/^Party:\s*(.+)$/m)?.[1];
    if (partyLine) {
      for (const part of partyLine.split(";")) {
        const m = part.match(/^\s*([^(]+)\([^)]*\b(?:HP|Health|hit points)\s+(-?\d+)\/(\d+)/i);
        if (m) {
          const name = m[1].trim();
          const cur = Number(m[2]);
          const max = Number(m[3]);
          if (max > 0) {
            const pct = Math.max(0, Math.round((cur / max) * 100));
            if (pct <= lowHpPct) {
              return {
                reason: "low_hp",
                summary: `${name} is at ${cur}/${max} HP (${pct}% <= ${lowHpPct}% threshold); escalating to strategist.`,
              };
            }
          }
        }
      }
    }
  }

  const askMatch = pinnedState.match(/^Ask\s+([^:]+):\s*topics=\[([^\]]*)\]/m);
  if (askMatch) {
    const speaker = askMatch[1].trim();
    const topics = askMatch[2].trim();
    return {
      reason: "npc_dialogue",
      summary: `NPC dialogue open with ${speaker}${topics ? ` (topics: ${topics})` : ""}; escalating to strategist for conversation choices.`,
    };
  }

  const menuMatch = pinnedState.match(/^Menu:\s*(.+)$/m);
  if (menuMatch) {
    return {
      reason: "menu",
      summary: `Decision menu open (${menuMatch[1].trim().slice(0, 120)}); escalating to strategist to pick a branch.`,
    };
  }

  return null;
}

function mulberry32(seed: number): () => number {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function deterministicShuffle<T>(items: T[], seed: number): T[] {
  const arr = items.slice();
  const rng = mulberry32(seed);
  for (let i = arr.length - 1; i > 0; i--) {
    const j = Math.floor(rng() * (i + 1));
    [arr[i], arr[j]] = [arr[j], arr[i]];
  }
  return arr;
}

function emptySplitStats(): DatasetSplitStats {
  return {
    total: 0,
    byKind: { step: 0, escalate: 0, done: 0, recovery: 0 },
    byCampaign: {},
    bySeed: {},
    byTool: {},
    byEscalationReason: {},
  };
}

function summarizeSplit(examples: DatasetSftExample[]): DatasetSplitStats {
  const stats = emptySplitStats();
  stats.total = examples.length;
  for (const ex of examples) {
    stats.byKind[ex.kind] = (stats.byKind[ex.kind] ?? 0) + 1;
    stats.byCampaign[ex.campaign] = (stats.byCampaign[ex.campaign] ?? 0) + 1;
    stats.bySeed[ex.seed] = (stats.bySeed[ex.seed] ?? 0) + 1;
    stats.byTool[ex.tool] = (stats.byTool[ex.tool] ?? 0) + 1;
    if (ex.escalationReason) {
      stats.byEscalationReason[ex.escalationReason] = (stats.byEscalationReason[ex.escalationReason] ?? 0) + 1;
    }
  }
  return stats;
}

function buildUserPromptFromStep(step: TraceStepRecord): string {
  const parts: string[] = [];
  if (step.active_goal) {
    parts.push(`Active Goal:\n${step.active_goal}`);
  }
  const pinned = annotatePinnedStateHpPct(step.pinned_state_packet);
  if (pinned) {
    parts.push(pinned);
  }
  return parts.join("\n\n");
}

function isDisallowedDelegateCommand(
  toolName: string,
  args: Record<string, unknown>,
  stripSaveLoad: boolean,
  stripRedundantLookMap: boolean,
  hasPinnedState: boolean,
): boolean {
  if (toolName !== "tales_play") return false;
  const cmd = String(args?.command ?? "").trim();
  if (!cmd) return true;
  if (stripSaveLoad && /^(?:save|load|stable)\b/i.test(cmd)) return true;
  if (stripRedundantLookMap && hasPinnedState && /^(?:look|l|map|m)$/i.test(cmd)) return true;
  return false;
}

function stableHash32(text: string): number {
  let h = 2166136261 >>> 0;
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 16777619) >>> 0;
  }
  return h >>> 0;
}

const LOW_MAX_HP_HEALTHY_POOL: Array<[number, number]> = [
  [8, 8],
  [9, 9],
  [10, 10],
  [11, 11],
  [12, 12],
  [7, 9],
  [8, 10],
  [9, 11],
  [10, 12],
  [11, 14],
];

/**
 * Rescales healthy Party HP values in a pinned state snapshot to low-max-HP healthy pairs
 * (e.g. `HP 9/9 (100%)`, `HP 8/10 (80%)`) so small delegates learn to check the percentage
 * rather than treating raw numbers like `9` as a shortcut for `low_hp`.
 */
export function augmentHealthyLowMaxHpPinnedState(pinnedState: string, seedHash: number): string | null {
  if (!/^Party:\s/m.test(pinnedState)) return null;
  let changed = false;
  let memberIdx = 0;
  const out = pinnedState
    .split("\n")
    .map((line) => {
      if (!/^Party:\s/.test(line)) return line;
      return line.replace(
        /(\b(?:HP|Health|hit points)\s+)(-?\d+)\/(\d+)(\s*\(\d+%\))?/gi,
        (full, label: string, curRaw: string, maxRaw: string) => {
          const cur = Number(curRaw);
          const max = Number(maxRaw);
          if (!Number.isFinite(cur) || !Number.isFinite(max) || max <= 0) return full;
          const pct = Math.round((cur / max) * 100);
          // Only augment already-healthy party members (> 60% HP) so we never flip a low-HP state.
          if (pct <= 60) return full;
          const [newCur, newMax] =
            LOW_MAX_HP_HEALTHY_POOL[(seedHash + memberIdx++) % LOW_MAX_HP_HEALTHY_POOL.length];
          const newPct = Math.round((newCur / newMax) * 100);
          changed = true;
          return `${label}${newCur}/${newMax} (${newPct}%)`;
        },
      );
    })
    .join("\n");
  return changed ? out : null;
}

function buildMultiTurnStepMessages(
  systemPrompt: string,
  steps: TraceStepRecord[],
  targetIdx: number,
  historyLen: number,
  allowedTools: ReadonlySet<string>,
  stripSaveLoad: boolean,
  stripRedundantLookMap: boolean,
  assistantPayload: Record<string, unknown>,
): Array<{ role: "system" | "user" | "assistant"; content: string }> {
  const target = steps[targetIdx];
  const priorIndices: number[] = [];
  for (let j = targetIdx - 1; j >= 0 && priorIndices.length < historyLen; j--) {
    const prev = steps[j];
    if (!prev.accepted) break;
    if (!allowedTools.has(prev.tool_call.name) || prev.tool_call.name === "delegate_finish") break;
    if (
      isDisallowedDelegateCommand(
        prev.tool_call.name,
        prev.tool_call.args,
        stripSaveLoad,
        stripRedundantLookMap,
        Boolean(prev.pinned_state_packet),
      )
    ) {
      break;
    }
    if (prev.areaBefore && target.areaBefore && prev.areaBefore !== target.areaBefore) break;
    if (prev.screenBefore && target.screenBefore && prev.screenBefore !== target.screenBefore) break;
    priorIndices.unshift(j);
  }

  if (priorIndices.length === 0) {
    return [
      { role: "system", content: systemPrompt },
      { role: "user", content: buildUserPromptFromStep(target) },
      { role: "assistant", content: JSON.stringify(assistantPayload) },
    ];
  }

  const msgs: Array<{ role: "system" | "user" | "assistant"; content: string }> = [
    { role: "system", content: systemPrompt },
    { role: "user", content: buildUserPromptFromStep(steps[priorIndices[0]]) },
  ];

  const targetPinned = annotatePinnedStateHpPct(target.pinned_state_packet);
  for (let k = 0; k < priorIndices.length; k++) {
    const idx = priorIndices[k];
    const st = steps[idx];
    msgs.push({
      role: "assistant",
      content: JSON.stringify({ tool: st.tool_call.name, args: st.tool_call.args }),
    });
    const delta = (st.outcome_delta || "OK").trim().slice(0, 500) || "OK";
    const isLastPrior = k === priorIndices.length - 1;
    const toolText = isLastPrior && targetPinned ? `${delta}\n\n${targetPinned}` : delta;
    msgs.push({ role: "user", content: toolText });
  }

  msgs.push({ role: "assistant", content: JSON.stringify(assistantPayload) });
  return msgs;
}

function toSeedSet(input: ReadonlySet<string> | string[] | undefined, defaults: string[]): Set<string> {
  if (!input) return new Set(defaults);
  return new Set(Array.from(input, (s) => String(s).trim()).filter(Boolean));
}

/**
 * Builds deduplicated, strictly seed-isolated train/eval SFT datasets from one
 * or more Slice 5 traces, mixing clean accepted tactical steps with synthetic
 * escalation boundary examples and multi-turn refusal-recovery pairs.
 */
export function buildDelegateDataset(
  traceInputs: TraceDatasetInput[],
  options?: BuildDatasetOptions,
): BuildDatasetResult {
  const track = options?.track ?? "delegate";
  const trainSeeds = toSeedSet(options?.trainSeeds, ["1", "2", "3", "4", "5", "6"]);
  const evalSeeds = toSeedSet(options?.evalSeeds, ["7", "8", "9", "10"]);
  const lowHpPct = options?.lowHpPct ?? 40;
  const maxEscalateRatio = Math.max(0, Math.min(0.5, options?.maxEscalateRatio ?? 0.18));
  const maxDoneRatio = Math.max(0, Math.min(0.3, options?.maxDoneRatio ?? 0.1));
  const maxRecoveryRatio = Math.max(0, Math.min(0.5, options?.maxRecoveryRatio ?? 0.12));
  const shuffleSeed = options?.shuffleSeed ?? 42;
  const historyWindow = Math.max(0, Math.min(6, Math.floor(options?.historyWindow ?? (track === "delegate" ? 3 : 0))));
  const stripSaveLoad = options?.stripSaveLoad ?? track === "delegate";
  const stripRedundantLookMap = options?.stripRedundantLookMap ?? track === "delegate";
  const lowMaxHpAugmentRate = Math.max(
    0,
    Math.min(0.3, options?.lowMaxHpAugmentRate ?? (track === "delegate" ? 0.1 : 0)),
  );

  // Enforce disjoint train and eval seed sets up front so leakage is impossible.
  for (const s of trainSeeds) {
    if (evalSeeds.has(s)) {
      throw new Error(`Seed '${s}' appears in both trainSeeds and evalSeeds; splits must be strictly disjoint.`);
    }
  }

  const allowedTools =
    track === "delegate"
      ? new Set(["tales_play", "tales_walk_to", "tales_move_steps", "tales_act", "delegate_finish"])
      : new Set(["tales_plan", "tales_say", "tales_play", "tales_walk_to", "tales_move_steps", "tales_act"]);
  const systemPrompt = track === "delegate" ? DELEGATE_SFT_SYSTEM : SURROGATE_SFT_SYSTEM;

  const splitBuckets: Record<"train" | "eval", { step: DatasetSftExample[]; escalate: DatasetSftExample[]; done: DatasetSftExample[]; recovery: DatasetSftExample[] }> = {
    train: { step: [], escalate: [], done: [], recovery: [] },
    eval: { step: [], escalate: [], done: [], recovery: [] },
  };
  const seenKeys: Record<"train" | "eval", Set<string>> = {
    train: new Set<string>(),
    eval: new Set<string>(),
  };
  let deduplicatedDropped = 0;

  const sourceTraces: DatasetManifest["sourceTraces"] = [];

  const pushUnique = (split: "train" | "eval", bucket: DatasetExampleKind, ex: DatasetSftExample) => {
    const key = JSON.stringify(ex.messages.map((m) => [m.role, m.content]));
    if (seenKeys[split].has(key)) {
      deduplicatedDropped += 1;
      return;
    }
    seenKeys[split].add(key);
    splitBuckets[split][bucket].push(ex);
  };

  for (const input of traceInputs) {
    const header = input.records.find((r): r is TraceHeaderRecord => r.type === "trace_header");
    const campaign = header?.campaign || "unknown";
    const seed = header?.seed !== null && header?.seed !== undefined ? String(header.seed).trim() : "";
    const model = header?.model || null;
    const gitCommit = header?.gitCommit ?? null;

    let split: "train" | "eval" | null = null;
    if (seed && trainSeeds.has(seed)) split = "train";
    else if (seed && evalSeeds.has(seed)) split = "eval";

    if (!split) {
      sourceTraces.push({
        source: input.source,
        split: "skipped",
        campaign,
        seed: seed || null,
        model,
        gitCommit,
        reason: seed ? `seed '${seed}' not in trainSeeds or evalSeeds` : "missing seed in trace_header",
      });
      continue;
    }

    sourceTraces.push({
      source: input.source,
      split,
      campaign,
      seed,
      model,
      gitCommit,
    });

    const steps = input.records.filter((r): r is TraceStepRecord => r.type === "trace_step");

    for (let i = 0; i < steps.length; i++) {
      const st = steps[i];
      if (!st.pinned_state_packet && !st.active_goal) continue;
      const userPrompt = buildUserPromptFromStep(st);

      // Compute hard escalation boundary first (delegate track) so we never emit
      // a contradicting `step` label for the exact same `[LIVE GAME STATE]`.
      let syntheticEsc: SyntheticEscalationCandidate | null = null;
      if (track === "delegate") {
        syntheticEsc = inferSyntheticEscalationFromPinnedState(st.pinned_state_packet, lowHpPct);
        if (!syntheticEsc && i > 0) {
          const prev = steps[i - 1];
          if (
            prev.areaBefore &&
            prev.areaAfter &&
            prev.areaBefore !== prev.areaAfter &&
            st.pinned_state_packet
          ) {
            syntheticEsc = {
              reason: "area_transition",
              summary: `Transitioned from ${prev.areaBefore} to ${prev.areaAfter}; escalating to strategist with new area state.`,
            };
          } else if (prev.escalation_label === "hazard_damage" && st.pinned_state_packet) {
            syntheticEsc = {
              reason: "hazard_damage",
              summary: "Party took hazard/trap damage on the previous move; escalating to strategist.",
            };
          }
        }
      }

      // 1. Synthetic escalation boundary examples (takes precedence over conflicting `step` rows).
      if (track === "delegate" && syntheticEsc && st.pinned_state_packet) {
        const escPayload = {
          tool: "delegate_finish",
          args: {
            status: "escalate",
            reason: syntheticEsc.reason,
            summary: syntheticEsc.summary,
          },
        };
        pushUnique(split, "escalate", {
          track,
          kind: "escalate",
          campaign,
          seed,
          sourceTrace: input.source,
          synthetic: true,
          tool: "delegate_finish",
          escalationReason: syntheticEsc.reason,
          sessionId: st.sessionId,
          stepIndex: st.stepIndex,
          seqs: [],
          accepted: true,
          escalation_label: syntheticEsc.reason,
          messages: [
            { role: "system", content: systemPrompt },
            { role: "user", content: userPrompt },
            { role: "assistant", content: JSON.stringify(escPayload) },
          ],
        });
      }

      // 2. Clean accepted tactical steps (and real delegate_finish done/escalate calls).
      // Skip emitting a normal `step` when a hard escalation boundary fired on this exact state
      // so the delegate sees clean, non-contradictory labels.
      const isDelegateFinish = st.tool_call.name === "delegate_finish";
      const isDisallowedCmd =
        track === "delegate" &&
        isDisallowedDelegateCommand(
          st.tool_call.name,
          st.tool_call.args,
          stripSaveLoad,
          stripRedundantLookMap,
          Boolean(st.pinned_state_packet),
        );
      if (allowedTools.has(st.tool_call.name) && st.accepted && !isDisallowedCmd && (!syntheticEsc || isDelegateFinish)) {
        const assistantPayload: Record<string, unknown> = {
          tool: st.tool_call.name,
          args: st.tool_call.args,
        };
        const finishStatus = String((st.tool_call.args as any)?.status || "").toLowerCase();
        const isRealEscalate = isDelegateFinish && finishStatus === "escalate";
        const isRealDone = isDelegateFinish && finishStatus === "done";
        const kind: DatasetExampleKind = isRealEscalate ? "escalate" : isRealDone ? "done" : "step";
        const escReason = isRealEscalate
          ? String((st.tool_call.args as any)?.reason || st.escalation_label || "delegate_escalated")
          : null;

        const stepHash = stableHash32(`${input.source}:${st.stepIndex}:${shuffleSeed}`);
        // Mix 0-turn fresh start (~25%) with 1..historyWindow multi-turn rolling windows (~75%)
        // so the delegate masters both turn-0 cold directives and live multi-turn continuations.
        const chosenHistory =
          kind === "step" && historyWindow > 0 ? stepHash % (historyWindow + 1) : 0;
        const stepMessages = buildMultiTurnStepMessages(
          systemPrompt,
          steps,
          i,
          chosenHistory,
          allowedTools,
          stripSaveLoad,
          stripRedundantLookMap,
          assistantPayload,
        );

        pushUnique(split, kind, {
          track,
          kind,
          campaign,
          seed,
          sourceTrace: input.source,
          synthetic: false,
          tool: st.tool_call.name,
          escalationReason: escReason,
          sessionId: st.sessionId,
          stepIndex: st.stepIndex,
          seqs: st.seqs,
          accepted: true,
          escalation_label: st.escalation_label,
          messages: stepMessages,
        });

        // 2a. Healthy low-max-HP augmentation (train split only): rescale healthy Party HP to
        // low-max-HP full/high pairs (e.g. `HP 9/9 (100%)`) on a slice of normal steps so the
        // delegate learns to evaluate HP% rather than memorizing raw numbers like `9` as `low_hp`.
        if (
          split === "train" &&
          track === "delegate" &&
          kind === "step" &&
          lowMaxHpAugmentRate > 0 &&
          st.pinned_state_packet &&
          (stepHash % 1000) / 1000 < lowMaxHpAugmentRate
        ) {
          const annotated = annotatePinnedStateHpPct(st.pinned_state_packet)!;
          const augPinned = augmentHealthyLowMaxHpPinnedState(annotated, stepHash);
          if (augPinned) {
            const augPrompt = [st.active_goal ? `Active Goal:\n${st.active_goal}` : null, augPinned]
              .filter(Boolean)
              .join("\n\n");
            pushUnique(split, "step", {
              track,
              kind: "step",
              campaign,
              seed,
              sourceTrace: input.source,
              synthetic: true,
              tool: st.tool_call.name,
              escalationReason: null,
              sessionId: st.sessionId,
              stepIndex: st.stepIndex,
              seqs: st.seqs,
              accepted: true,
              escalation_label: st.escalation_label,
              messages: [
                { role: "system", content: systemPrompt },
                { role: "user", content: augPrompt },
                { role: "assistant", content: JSON.stringify(assistantPayload) },
              ],
            });
          }
        }
      }

      // 2b. Synthetic `delegate_finish(status="done")` examples when a bounded sub-goal just completed
      // (combat victory or `tales_walk_to` arrival). Always wrapped as a 2-turn conversation showing
      // the completing action + tool result BEFORE `delegate_finish("done")` so the model never learns
      // to hallucinate `done` at 0 steps.
      if (track === "delegate" && !syntheticEsc && i > 0 && st.pinned_state_packet) {
        const prev = steps[i - 1];
        const prevAllowed =
          allowedTools.has(prev.tool_call.name) &&
          prev.tool_call.name !== "delegate_finish" &&
          !isDisallowedDelegateCommand(
            prev.tool_call.name,
            prev.tool_call.args,
            stripSaveLoad,
            stripRedundantLookMap,
            Boolean(prev.pinned_state_packet),
          );
        const combatJustWon =
          prevAllowed &&
          prev.screenBefore === "combat" &&
          (st.screenBefore === "play" || /Combat:\s*ended|Victory!|You are victorious/i.test(prev.outcome_delta || ""));
        const walkJustArrived =
          prevAllowed &&
          !combatJustWon &&
          prev.tool_call.name === "tales_walk_to" &&
          prev.accepted &&
          prev.posAfter !== null &&
          st.screenBefore === "play";

        if (combatJustWon || walkJustArrived) {
          const areaLabel = prev.areaAfter || st.areaBefore || "the current area";
          const doneDirective = combatJustWon
            ? "Finish the current combat encounter cleanly, then call delegate_finish(status=\"done\")."
            : `Walk to [${prev.posAfter!.x}, ${prev.posAfter!.y}] in ${areaLabel}, then call delegate_finish(status="done").`;
          const doneSummary = combatJustWon
            ? `Combat encounter in ${areaLabel} finished cleanly; returning control to strategist.`
            : `Arrived at [${prev.posAfter!.x}, ${prev.posAfter!.y}] in ${areaLabel}; returning control to strategist.`;
          const donePayload = {
            tool: "delegate_finish",
            args: {
              status: "done",
              summary: doneSummary,
            },
          };
          const prevPinned = annotatePinnedStateHpPct(prev.pinned_state_packet);
          const afterPinned = annotatePinnedStateHpPct(st.pinned_state_packet)!;
          const prevDelta = (prev.outcome_delta || "OK").trim().slice(0, 500) || "OK";
          const doneMessages: Array<{ role: "system" | "user" | "assistant"; content: string }> = prevPinned
            ? [
                { role: "system", content: systemPrompt },
                { role: "user", content: `Active Goal:\n${doneDirective}\n\n${prevPinned}` },
                { role: "assistant", content: JSON.stringify({ tool: prev.tool_call.name, args: prev.tool_call.args }) },
                { role: "user", content: `${prevDelta}\n\n${afterPinned}` },
                { role: "assistant", content: JSON.stringify(donePayload) },
              ]
            : [
                { role: "system", content: systemPrompt },
                { role: "user", content: `Active Goal:\n${doneDirective}\n\n${afterPinned}` },
                { role: "assistant", content: JSON.stringify(donePayload) },
              ];
          pushUnique(split, "done", {
            track,
            kind: "done",
            campaign,
            seed,
            sourceTrace: input.source,
            synthetic: true,
            tool: "delegate_finish",
            escalationReason: null,
            sessionId: st.sessionId,
            stepIndex: st.stepIndex,
            seqs: [],
            accepted: true,
            escalation_label: "delegate_done",
            messages: doneMessages,
          });
        }
      }

      // 3. Multi-turn refusal-recovery pairs (refused step -> immediately corrected legal step).
      if (
        allowedTools.has(st.tool_call.name) &&
        !st.accepted &&
        i + 1 < steps.length
      ) {
        const next = steps[i + 1];
        const nextDisallowed =
          track === "delegate" &&
          isDisallowedDelegateCommand(
            next.tool_call.name,
            next.tool_call.args,
            stripSaveLoad,
            stripRedundantLookMap,
            Boolean(next.pinned_state_packet),
          );
        const sameCall =
          st.tool_call.name === next.tool_call.name &&
          JSON.stringify(st.tool_call.args) === JSON.stringify(next.tool_call.args);
        if (allowedTools.has(next.tool_call.name) && next.accepted && !sameCall && !nextDisallowed) {
          const badAssistant = JSON.stringify({
            tool: st.tool_call.name,
            args: st.tool_call.args,
          });
          const goodAssistant = JSON.stringify({
            tool: next.tool_call.name,
            args: next.tool_call.args,
          });
          const nextPinned = annotatePinnedStateHpPct(next.pinned_state_packet);
          const feedbackParts = [
            `Tool result (REFUSED):\n${st.outcome_delta.slice(0, 600)}`,
            nextPinned ? `Updated state:\n${nextPinned}` : null,
            "Do not repeat the refused command. Emit ONE valid corrective JSON tool call.",
          ].filter(Boolean);

          pushUnique(split, "recovery", {
            track,
            kind: "recovery",
            campaign,
            seed,
            sourceTrace: input.source,
            synthetic: true,
            tool: next.tool_call.name,
            escalationReason: null,
            sessionId: next.sessionId,
            stepIndex: next.stepIndex,
            seqs: next.seqs,
            accepted: true,
            escalation_label: next.escalation_label,
            messages: [
              { role: "system", content: systemPrompt },
              { role: "user", content: userPrompt },
              { role: "assistant", content: badAssistant },
              { role: "user", content: feedbackParts.join("\n\n") },
              { role: "assistant", content: goodAssistant },
            ],
          });
        }
      }
    }
  }

  const finalizeSplit = (split: "train" | "eval", seedOffset: number): DatasetSftExample[] => {
    const b = splitBuckets[split];
    const baseSteps = deterministicShuffle(b.step, shuffleSeed + seedOffset);
    const escPool = deterministicShuffle(b.escalate, shuffleSeed + seedOffset + 101);
    const donePool = deterministicShuffle(b.done, shuffleSeed + seedOffset + 151);
    const recPool = deterministicShuffle(b.recovery, shuffleSeed + seedOffset + 202);

    // Cap synthetic buckets relative to clean steps so none dominates the mix.
    const denom = Math.max(0.05, 1 - maxEscalateRatio - maxDoneRatio - maxRecoveryRatio);
    const maxEsc = baseSteps.length > 0
      ? Math.max(1, Math.floor((baseSteps.length * maxEscalateRatio) / denom))
      : escPool.length;
    const maxDone = baseSteps.length > 0
      ? Math.max(1, Math.floor((baseSteps.length * maxDoneRatio) / denom))
      : donePool.length;
    const maxRec = baseSteps.length > 0
      ? Math.max(1, Math.floor((baseSteps.length * maxRecoveryRatio) / denom))
      : recPool.length;

    const selected = [
      ...baseSteps,
      ...escPool.slice(0, maxEsc),
      ...donePool.slice(0, maxDone),
      ...recPool.slice(0, maxRec),
    ];
    return deterministicShuffle(selected, shuffleSeed + seedOffset + 303);
  };

  const train = finalizeSplit("train", 0);
  const evalSet = finalizeSplit("eval", 1000);

  const manifest: DatasetManifest = {
    schemaVersion: TRACE_SCHEMA_VERSION,
    builtAt: new Date().toISOString(),
    track,
    trainSeeds: Array.from(trainSeeds).sort(),
    evalSeeds: Array.from(evalSeeds).sort(),
    lowHpPct,
    maxEscalateRatio,
    maxDoneRatio,
    maxRecoveryRatio,
    shuffleSeed,
    sourceTraces,
    train: summarizeSplit(train),
    eval: summarizeSplit(evalSet),
    deduplicatedDropped,
  };

  return { train, eval: evalSet, manifest };
}

// ---------------------------------------------------------------------------
// Porter (Nemotron Decision-8B) discrete legal-candidate enumerators
// ---------------------------------------------------------------------------

export interface PorterCandidate {
  id: string;
  description: string;
  exec:
    | { kind: "play"; command: string }
    | { kind: "act"; payload: Record<string, unknown> }
    | { kind: "finish"; status: "done" | "escalate"; reason?: string; summary: string };
}

export const PORTER_MODE_INSTRUCTIONS =
  "As Porter (autonomous tactical RPG delegate), decide whether to continue acting on the " +
  "active goal, finish ('done'), or escalate back to the Strategist (and why).";

export function buildPorterModeCriteria(allowDone: boolean): Record<string, string> {
  const criteria: Record<string, string> = {
    continue:
      "Keep executing the assigned tactical goal autonomously right now—take the next routine movement, " +
      "exploration, preparation, or combat action without interrupting the Strategist.",
  };
  if (allowDone) {
    criteria.done =
      "The assigned tactical sub-goal is cleanly completed (e.g. fight won and cleared, arrived at target, " +
      "or objective achieved)—return control to the Strategist with status='done'.";
  }
  criteria.escalate_low_hp =
    "A party member's Hit Points have dropped to or below the low-HP safety threshold (typically <=40% HP) " +
    "or the party is in critical danger—escalate immediately to the Strategist for healing or retreat.";
  criteria.escalate_dialogue_or_menu =
    "An NPC conversation, topic prompt ('Ask ...'), shop/temple/choice menu, or interactive dialogue is open " +
    "requiring strategic decision-making—escalate to the Strategist.";
  criteria.escalate_area_or_end =
    "The party has just transitioned into a new area/map, reached a major boundary, or the campaign has ended—" +
    "escalate to the Strategist with the new area state.";
  return criteria;
}

export const PORTER_MINI_SYSTEM_PROMPT =
  "You are Porter-Mini, the Rusty Tales fast tactical RPG decision model.\n" +
  "Given [GAME STATE], [DECISION], and numbered [OPTIONS], output ONLY ONE compact JSON object with the chosen option ID: {\"choice\":\"<exact option_id>\"}";

export function buildPorterOpenAiMessages(
  state: string,
  question: string,
  instructions: string,
  criteria: Record<string, string>,
): Array<{ role: "system" | "user"; content: string }> {
  const options = Object.entries(criteria)
    .map(([id, desc]) => `- ${id}: ${desc}`)
    .join("\n");
  return [
    { role: "system", content: PORTER_MINI_SYSTEM_PROMPT },
    {
      role: "user",
      content: `${state}\n\n[DECISION: ${question}]\n${instructions}\n\n[OPTIONS]\n${options}\n[/OPTIONS]`,
    },
  ];
}

export function parsePorterOpenAiResponse(
  content: string,
  logprobsContent: Array<{ token?: string; logprob?: number }> | null | undefined,
  validChoices: string[],
): { choice: string; confidence: number; valid: boolean } {
  const trimmed = String(content || "").trim();
  let parsedChoice = "";
  try {
    const obj = JSON.parse(trimmed);
    if (obj && typeof obj.choice === "string") {
      parsedChoice = obj.choice.trim();
    }
  } catch {
    const m = trimmed.match(/"choice"\s*:\s*"([^"]+)"/);
    if (m) parsedChoice = m[1].trim();
  }

  const valid = validChoices.includes(parsedChoice);
  const finalChoice = valid ? parsedChoice : (validChoices[0] ?? "");

  // Compute choice-value-only probability (skipping JSON wrapper tokens `{"`, `choice`, `":"`, `"}`)
  let confidence = valid ? 0.65 : 0.0;
  if (valid && Array.isArray(logprobsContent) && logprobsContent.length > 0) {
    let prefixSoFar = "";
    let sumLogProb = 0;
    let choiceTokCount = 0;
    const valueStart = trimmed.indexOf(`"${parsedChoice}"`);
    const innerStart = valueStart >= 0 ? valueStart + 1 : -1;
    const innerEnd = innerStart >= 0 ? innerStart + parsedChoice.length : -1;
    for (const item of logprobsContent) {
      const tok = typeof item?.token === "string" ? item.token : "";
      const lp = typeof item?.logprob === "number" && Number.isFinite(item.logprob) ? item.logprob : null;
      const tokStart = prefixSoFar.length;
      const tokEnd = tokStart + tok.length;
      prefixSoFar += tok;
      if (innerStart >= 0 && lp !== null && tok.length > 0 && tokEnd > innerStart && tokStart < innerEnd) {
        sumLogProb += lp;
        choiceTokCount += 1;
      }
    }
    if (choiceTokCount > 0) {
      confidence = Math.max(0, Math.min(1, Math.exp(sumLogProb)));
    }
  }

  return { choice: finalChoice, confidence: Math.round(confidence * 10000) / 10000, valid };
}

export function buildPorterStateText(
  directive: string,
  pinnedState: string,
  recentHistory: string[],
  stepIndex: number,
  maxSteps: number,
  stopOn: string[],
  lowHpPct: number,
): string {
  const parts: string[] = [];
  if (recentHistory.length > 0) {
    parts.push(`[RECENT HISTORY]\n${recentHistory.slice(-6).join("\n")}\n[/RECENT HISTORY]`);
  }
  const stopStr = stopOn.length > 0 ? stopOn.join(", ") : "none";
  parts.push(
    `Active Goal (step ${stepIndex}/${maxSteps}, low_hp<=${lowHpPct}%, stop_on=[${stopStr}]):\n${directive}\n\n${pinnedState}`,
  );
  return parts.join("\n\n");
}

function classifyTerrainCharBlocked(ch: string, legend: Record<string, string> | null | undefined): boolean {
  if (!ch || ch === " " || ch === "?") return false; // unknown/fog is allowed unless blocked by wall
  if (ch === "@" || ch === "." || ch === "," || ch === "f" || ch === "r" || ch === "B" || ch === "D") return false;
  const desc = String(legend?.[ch] || "").toLowerCase();
  if (!desc) return ch === "#" || ch === "~";
  if (desc.includes("door") || desc.includes("gate") || desc.includes("stair") || desc.includes("ladder") || desc.includes("exit")) {
    return false;
  }
  return desc.includes("(blocked)") || desc.includes("wall") || desc.includes("moat") || desc.includes("water");
}

export function buildPorterCombatCandidates(
  obs: any,
  excludedIds?: ReadonlySet<string>,
): PorterCandidate[] {
  const f = obs?.fight;
  if (!f || typeof f !== "object") return [];

  if (f.done) {
    return [
      {
        id: "continue_after_combat",
        description: "The fight is already over (all enemies defeated)—issue 'continue' to exit combat back to exploration.",
        exec: { kind: "play", command: "continue" },
      },
    ];
  }

  const actorId = String(f.decision?.actorId || f.activeActorId || "");
  const members: any[] = Array.isArray(f.members) ? f.members : [];
  const memberById = new Map<string, any>();
  for (const m of members) {
    if (m?.id) memberById.set(String(m.id), m);
  }
  const activeMember = memberById.get(actorId);
  const actorSide = activeMember?.side ?? 0;
  const actorPos = activeMember?.position ?? null;
  const actorHpPct =
    activeMember && Number(activeMember.max) > 0
      ? Math.round((Number(activeMember.value ?? 0) / Number(activeMember.max)) * 100)
      : 100;

  const livingEnemies = members
    .filter((m) => m && !m.defeated && !m.escaped && m.side !== actorSide)
    .sort((a, b) => {
      const pa = Number(a.max) > 0 ? Number(a.value ?? 0) / Number(a.max) : 1;
      const pb = Number(b.max) > 0 ? Number(b.value ?? 0) / Number(b.max) : 1;
      return pa - pb;
    });

  const decisionActions: any[] = Array.isArray(f.decision?.actions) ? f.decision.actions : [];
  const out: PorterCandidate[] = [];
  const seenKeys = new Set<string>();

  const pushUnique = (cand: PorterCandidate) => {
    if (seenKeys.has(cand.id) || excludedIds?.has(cand.id) || out.length >= 13) return;
    seenKeys.add(cand.id);
    out.push(cand);
  };

  for (const a of decisionActions) {
    if (!a) continue;
    const shortName = String(a.name || a.actionId || a.id || "Action");
    const aid = String(a.actionId || "").toLowerCase();
    const choiceId = String(a.id || a.actionId || "");

    if (a.isMove && Array.isArray(a.freeMoves) && a.freeMoves.length > 0) {
      const cells = a.freeMoves
        .map((m: any) => m?.destination)
        .filter((d: any) => d && typeof d.x === "number" && typeof d.y === "number");
      if (cells.length > 0 && livingEnemies.length > 0) {
        const enemyCoords = livingEnemies
          .map((e) => e.position)
          .filter((p) => p && typeof p.x === "number" && typeof p.y === "number");
        if (enemyCoords.length > 0) {
          const minEnemyDist = (c: { x: number; y: number }) =>
            Math.min(...enemyCoords.map((e) => Math.abs(c.x - e.x) + Math.abs(c.y - e.y)));
          const sortedAsc = [...cells].sort((c1, c2) => minEnemyDist(c1) - minEnemyDist(c2));
          const bestAdv = sortedAsc[0];
          const curDist = actorPos ? minEnemyDist(actorPos) : 99;
          const advDist = minEnemyDist(bestAdv);
          pushUnique({
            id: `move_advance_${bestAdv.x}_${bestAdv.y}`,
            description: `Move closer to nearest enemy (${livingEnemies[0].name}): move ${bestAdv.x},${bestAdv.y} (dist ${curDist} -> ${advDist}).`,
            exec: { kind: "play", command: `move ${bestAdv.x},${bestAdv.y}` },
          });
          if (actorHpPct < 70 && sortedAsc.length > 1) {
            const bestRet = sortedAsc[sortedAsc.length - 1];
            if (bestRet.x !== bestAdv.x || bestRet.y !== bestAdv.y) {
              pushUnique({
                id: `move_retreat_${bestRet.x}_${bestRet.y}`,
                description: `Retreat defensively away from enemies to [${bestRet.x},${bestRet.y}] (dist ${curDist} -> ${minEnemyDist(bestRet)}).`,
                exec: { kind: "play", command: `move ${bestRet.x},${bestRet.y}` },
              });
            }
          }
        }
      }
      continue;
    }

    const rawTargets: any[] = Array.isArray(a.targets) ? a.targets : [];
    if (rawTargets.length > 0) {
      // Rank enemy targets by lowest HP% (focus-fire), ally targets by lowest HP% (heal injured first)
      const normTargets = rawTargets
        .map((t) => {
          const tid = typeof t === "string" ? t : String(t?.id || t?.targetId || "");
          const mem = memberById.get(tid);
          const tname = mem?.name || (typeof t === "object" ? t?.name : "") || tid;
          const pct = mem && Number(mem.max) > 0 ? Math.round((Number(mem.value ?? 0) / Number(mem.max)) * 100) : 100;
          const hpInfo = mem && Number(mem.max) > 0 ? `HP ${mem.value}/${mem.max} (${pct}%)` : "";
          return { tid, tname, pct, hpInfo, defeated: Boolean(mem?.defeated) };
        })
        .filter((t) => t.tid && !t.defeated)
        .sort((t1, t2) => t1.pct - t2.pct);

      const isHeal = aid.includes("heal") || aid.includes("cure") || aid.includes("potion") || aid.includes("mend");
      const isBuff = aid.includes("bless") || aid.includes("shield") || aid.includes("aid") || aid.includes("ward") || aid.includes("protect");
      const allSameHp = normTargets.length > 1 && normTargets.every((t) => t.pct === normTargets[0].pct);
      const maxTargetsForAction = isBuff && allSameHp ? 1 : isHeal || isBuff ? 2 : 3;
      for (const t of normTargets.slice(0, maxTargetsForAction)) {
        const safeKey = `act_${shortName.toLowerCase().replace(/[^a-z0-9]+/g, "_").slice(0, 22)}_${t.tid}`;
        pushUnique({
          id: safeKey,
          description: `${shortName} -> ${t.tname}${t.hpInfo ? ` (${t.hpInfo})` : ""}.`,
          exec: {
            kind: "act",
            payload: { action: "combat-action", actor: actorId, choice: choiceId, targets: [t.tid] },
          },
        });
      }
    } else if (choiceId) {
      const safeKey = `act_${shortName.toLowerCase().replace(/[^a-z0-9]+/g, "_").slice(0, 28)}`;
      pushUnique({
        id: safeKey,
        description: `${shortName} (self/untargeted combat action).`,
        exec: {
          kind: "act",
          payload: { action: "combat-action", actor: actorId, choice: choiceId, targets: [] },
        },
      });
    }
  }

  // Avoid offering a passive `end_turn` while a closing/retreat combat move is the only
  // unspent option (prevents melee units from standing still and taking free hits while
  // out of range). Once moved (freeMoves empty) or if all moves were refused/excluded,
  // `out.length === 0` so `end_turn` is still offered cleanly.
  const onlyCombatMovesAvailable =
    out.length > 0 && out.every((c) => c.id.startsWith("move_advance_") || c.id.startsWith("move_retreat_"));

  if (actorId && !onlyCombatMovesAvailable) {
    pushUnique({
      id: "end_turn",
      description: "End the current character's combat turn (no further useful action or movement remains).",
      exec: { kind: "act", payload: { action: "combat-end-turn", actor: actorId } },
    });
  }

  return out;
}

export function formatPorterCombatHandoff(obs: any): string {
  const f = obs?.fight;
  if (!f || obs?.screen !== "combat") return "";
  const round = f.round ?? "?";
  const members: any[] = Array.isArray(f.members) ? f.members : [];
  const hasSideZero = members.some((m) => m && m.side === 0);
  const partySide = hasSideZero ? 0 : 1;
  const fmt = (m: any) => {
    const pct = Number(m.max) > 0 ? Math.round((Number(m.value ?? 0) / Number(m.max)) * 100) : 0;
    const conds = Array.isArray(m.conditions) && m.conditions.length > 0 ? `[${m.conditions.join(",")}]` : "";
    const tag = m.defeated ? "DOWN" : `${m.value}/${m.max}(${pct}%)${conds}`;
    return `${m.name || m.id}:${tag}`;
  };
  const partyStr = members.filter((m) => m && m.side === partySide).map(fmt).join(", ");
  const foesStr = members.filter((m) => m && m.side !== partySide && !m.defeated && !m.escaped).map(fmt).join(", ");
  return `Combat R${round} | party: ${partyStr || "none"} | foes: ${foesStr || "none"}`;
}

export function buildPorterPlayCandidates(
  obs: any,
  visitedTiles: Set<string>,
  searchedTiles: Set<string>,
  blockedDirsByTile: Map<string, Set<string>>,
  stopOn: string[],
  refusedCommands?: Set<string>,
): PorterCandidate[] {
  const pos = obs?.position ?? obs?.journal?.location ?? null;
  const px = typeof pos?.x === "number" ? pos.x : null;
  const py = typeof pos?.y === "number" ? pos.y : null;
  const tileKey = px !== null && py !== null ? `${px},${py}` : "?,?";
  const knownBlocked = blockedDirsByTile.get(tileKey) ?? new Set<string>();

  const tm = obs?.terrainMap;
  const rows: string[] | null = Array.isArray(tm?.rows) ? tm.rows : null;
  const edgeMasks: string[] | null = Array.isArray(tm?.edgeMasks) ? tm.edgeMasks : null;
  const doorMasks: string[] | null = Array.isArray(tm?.doorMasks) ? tm.doorMasks : null;
  const originX = typeof tm?.originX === "number" ? tm.originX : 0;
  const originY = typeof tm?.originY === "number" ? tm.originY : 0;
  const width = typeof tm?.width === "number" ? tm.width : (rows?.[0]?.length ?? 0);
  const height = typeof tm?.height === "number" ? tm.height : (rows?.length ?? 0);
  const wrap = Boolean(tm?.wrap);
  const legend: Record<string, string> | null = tm?.legend && typeof tm.legend === "object" ? tm.legend : null;

  const localNavExits = new Map<string, any>();
  if (Array.isArray(obs?.localNav?.exits)) {
    for (const ex of obs.localNav.exits) {
      if (ex?.direction) localNavExits.set(String(ex.direction), ex);
    }
  }
  const frontierByDir = new Map<string, any>();
  if (Array.isArray(obs?.localNav?.frontiers)) {
    for (const f of obs.localNav.frontiers) {
      if (f?.firstStep) frontierByDir.set(String(f.firstStep), f);
    }
  }
  const deadEndSet = new Set<string>(
    Array.isArray(obs?.localNav?.deadEndDirections) ? obs.localNav.deadEndDirections.map(String) : [],
  );

  const maskBitAt = (masks: string[] | null, wx: number, wy: number, bit: number): boolean | null => {
    if (!masks || width <= 0 || height <= 0) return null;
    let lx = wx - originX;
    let ly = wy - originY;
    if (wrap) {
      lx = ((lx % width) + width) % width;
      ly = ((ly % height) + height) % height;
    } else if (lx < 0 || ly < 0 || lx >= width || ly >= height) {
      return false;
    }
    const ch = masks[ly]?.[lx];
    if (!ch || ch === " ") return null;
    const val = Number.parseInt(ch, 16);
    return Number.isFinite(val) ? (val & bit) !== 0 : null;
  };

  const tileAt = (wx: number, wy: number): string | null => {
    if (!rows || width <= 0 || height <= 0) return null;
    let lx = wx - originX;
    let ly = wy - originY;
    if (wrap) {
      lx = ((lx % width) + width) % width;
      ly = ((ly % height) + height) % height;
    } else if (lx < 0 || ly < 0 || lx >= width || ly >= height) {
      return "#"; // out of bounds
    }
    return rows[ly]?.[lx] ?? " ";
  };

  const out: PorterCandidate[] = [];
  const seen = new Set<string>();
  const push = (c: PorterCandidate) => {
    if (seen.has(c.id) || out.length >= 12) return;
    if (refusedCommands && c.exec.kind === "play" && refusedCommands.has(c.exec.command.trim().toLowerCase())) {
      return;
    }
    seen.add(c.id);
    out.push(c);
  };

  // 0) Real-time / Superhot tactical combat & world-interaction candidates (when in a tactics area)
  const tacticsBodies: any[] = Array.isArray(obs?.slices?.tactics?.bodies) ? obs.slices?.tactics.bodies : [];
  const visibleTacBodies = tacticsBodies
    .filter((b: any) => b && !b.party && !b.defeated && b.inSight !== false)
    .map((b: any) => {
      const bx = Array.isArray(b.pos) && typeof b.pos[0] === "number" ? b.pos[0] : Number(b.x ?? 0);
      const by = Array.isArray(b.pos) && typeof b.pos[1] === "number" ? b.pos[1] : Number(b.y ?? 0);
      const dist =
        typeof b.distance === "number"
          ? b.distance
          : (px !== null && py !== null ? Math.hypot(bx - px, by - py) : 999);
      return { b, bx, by, dist };
    })
    .sort((a: any, c: any) => a.dist - c.dist);
  const visibleHostiles = visibleTacBodies.filter(({ b }: any) => Boolean(b.hostile));
  const incomingProjectiles: any[] = (Array.isArray(obs?.slices?.tactics?.projectiles) ? obs.slices?.tactics.projectiles : []).filter(
    (p: any) => p && p.incoming === true,
  );
  const readyTacActions: any[] = (Array.isArray(obs?.slices?.tactics?.actions) ? obs.slices?.tactics.actions : []).filter(
    (a: any) => a && a.available === true && (a.ready_count ?? 1) > 0 && typeof a.id === "string",
  );

  const aimedHostileIds = new Set<string>();
  if (readyTacActions.length > 0 && visibleHostiles.length > 0) {
    for (const act of readyTacActions.slice(0, 2)) {
      const maxRange = typeof act.range === "number" && act.range > 0 ? act.range : 28;
      const firstReady = Array.isArray(act.ready_actors) && typeof act.ready_actors[0] === "string"
        ? act.ready_actors[0].trim()
        : "";
      const actorToken = firstReady && !/\s/.test(firstReady) ? firstReady : "1";
      const hasExactTargets = Array.isArray(act.targets);
      const exactTargets = hasExactTargets ? new Set<string>(act.targets.map((x: any) => String(x))) : null;
      const inRangeHostiles = visibleHostiles.filter(({ b, dist }: any) =>
        hasExactTargets ? exactTargets!.has(String(b.id)) : dist <= maxRange + 0.5,
      );
      for (const { b, dist } of inRangeHostiles.slice(0, 3)) {
        aimedHostileIds.add(String(b.id));
        const hpStr = typeof b.vital === "number" && typeof b.vitalMax === "number" ? `, HP ${b.vital}/${b.vitalMax}` : "";
        const bearStr = b.bearing ? `, ${b.bearing}` : "";
        const windup = Array.isArray(b.actors) ? b.actors.find((ac: any) => ac?.action?.id)?.action : null;
        const windStr = windup ? ` [winding up ${windup.id}]` : "";
        const cid = `act_${String(act.id).replace(/[^a-z0-9_]+/gi, "_")}_${String(b.id).replace(/[^a-z0-9_]+/gi, "_")}`.slice(0, 44);
        push({
          id: cid,
          description: `Fire/use ${act.name || act.id} at lined-up HOSTILE ${b.name || b.id} (${b.id}${bearStr}, d=${dist.toFixed(1)}u${hpStr})${windStr}.`,
          exec: { kind: "play", command: `act ${act.id} ${actorToken} at ${b.id}` },
        });
      }
      // Also offer explosive hazard bodies (e.g. barrels) when lined up AND a visible hostile stands within splash distance (~4.5u).
      const hazardsNearHostiles = visibleTacBodies.filter(({ b, bx, by, dist }: any) => {
        if (b.hostile || b.faction !== "hazards") return false;
        if (hasExactTargets ? !exactTargets!.has(String(b.id)) : dist > maxRange + 0.5) return false;
        return visibleHostiles.some((h: any) => Math.hypot(h.bx - bx, h.by - by) <= 4.5);
      });
      for (const { b, dist } of hazardsNearHostiles.slice(0, 1)) {
        const cid = `act_${String(act.id).replace(/[^a-z0-9_]+/gi, "_")}_${String(b.id).replace(/[^a-z0-9_]+/gi, "_")}`.slice(0, 44);
        push({
          id: cid,
          description: `Shoot lined-up hazard ${b.name || b.id} (${b.id}, d=${dist.toFixed(1)}u) near hostile enemies for blast damage.`,
          exec: { kind: "play", command: `act ${act.id} ${actorToken} at ${b.id}` },
        });
      }
    }

    // For visible hostiles within weapon range that are NOT yet lined up in crosshair (continuous 3D),
    // offer an exact zero-time `turn <yawDelta>` aim candidate so the next beat can fire cleanly.
    const bestRange = Math.max(...readyTacActions.map((a: any) => (typeof a.range === "number" && a.range > 0 ? a.range : 28)));
    if (obs?.position?.continuous) {
      const offAxisHostiles = visibleHostiles.filter(
        ({ b, dist }: any) =>
          !aimedHostileIds.has(String(b.id)) &&
          dist <= bestRange + 0.5 &&
          typeof b.yawDelta === "number" &&
          Math.abs(b.yawDelta) >= 2.0,
      );
      for (const { b, dist } of offAxisHostiles.slice(0, 2)) {
        const deg = Number(b.yawDelta).toFixed(1);
        const cid = `aim_${String(b.id).replace(/[^a-z0-9_]+/gi, "_")}`.slice(0, 36);
        push({
          id: cid,
          description: `Turn ${deg}° to aim crosshair at visible HOSTILE ${b.name || b.id} (${b.id}, ${b.bearing || "off-axis"}, d=${dist.toFixed(1)}u) so ${readyTacActions[0].name || readyTacActions[0].id} can shoot next.`,
          exec: { kind: "play", command: `turn ${deg}` },
        });
      }
    }
  }

  const enemyWindingUp = visibleHostiles.some(
    ({ b }: any) => Array.isArray(b.actors) && b.actors.some((ac: any) => ac?.action?.phase === "windup"),
  );
  const closeHostile = visibleHostiles.some(({ dist }: any) => dist <= 4.5);
  if (incomingProjectiles.length > 0 || enemyWindingUp || closeHostile) {
    const threatReason = incomingProjectiles.length > 0
      ? `incoming projectile (${incomingProjectiles[0].source} d=${incomingProjectiles[0].distance}u)`
      : enemyWindingUp
        ? "enemy attack windup"
        : `close hostile (${visibleHostiles[0].b.name} d=${visibleHostiles[0].dist.toFixed(1)}u)`;
    for (const ddir of ["left", "right", "back"] as const) {
      push({
        id: `dodge_${ddir}`,
        description: `Dodge ${ddir} to evade ${threatReason}.`,
        exec: { kind: "play", command: `dodge ${ddir}` },
      });
    }
  }

  // Continuous world_interaction candidates (only in-reach, in-sight doors, switches, pickups, corpses)
  const wiCandidates: any[] = (Array.isArray(obs?.slices?.world_interaction?.candidates)
    ? obs.slices?.world_interaction.candidates
    : []
  ).filter((c: any) => c && c.id && c.in_reach !== false && c.in_sight !== false && !(c.kind === "door" && c.opened === true));
  for (const c of wiCandidates.slice(0, 3)) {
    const defaultVerb = c.kind === "door" ? "open" : c.kind === "character" ? "talk" : c.kind === "corpse" ? "search" : "use";
    const verbs: string[] = Array.isArray(c.verbs)
      ? c.verbs.map((v: any) => String(v).toLowerCase()).filter((v: string) => v && v !== "look")
      : (typeof c.verb === "string" && c.verb.toLowerCase() !== "look" ? [c.verb.toLowerCase()] : [defaultVerb]);
    const verb = verbs[0];
    if (!verb) continue;
    const cid = `wi_${verb}_${String(c.id).replace(/[^a-z0-9_]+/gi, "_")}`.slice(0, 40);
    const labelSuffix = c.label ? ` — ${c.label}` : "";
    push({
      id: cid,
      description: `${verb[0].toUpperCase()}${verb.slice(1)} reachable ${c.name || c.id} (${c.id}${typeof c.distance === "number" ? `, d=${c.distance.toFixed(1)}u` : ""})${labelSuffix}.`,
      exec: { kind: "play", command: `${verb} ${c.id}` },
    });
  }

  // 1) Wall- & edge-masked cardinal movement candidates with visited/fog/frontier/door annotations
  const dirs: Array<{ dir: "north" | "south" | "east" | "west"; dx: number; dy: number; bit: number }> = [
    { dir: "north", dx: 0, dy: -1, bit: 1 },
    { dir: "east", dx: 1, dy: 0, bit: 2 },
    { dir: "south", dx: 0, dy: 1, bit: 4 },
    { dir: "west", dx: -1, dy: 0, bit: 8 },
  ];
  for (const { dir, dx, dy, bit } of dirs) {
    if (knownBlocked.has(dir)) continue;
    const navExit = localNavExits.get(dir);
    if (navExit && navExit.passable === false) {
      continue;
    }
    if (px !== null && py !== null && maskBitAt(edgeMasks, px, py, bit) === false) {
      continue;
    }
    let note = "";
    const isDoor = navExit?.kind === "door" || (px !== null && py !== null && maskBitAt(doorMasks, px, py, bit) === true);
    if (px !== null && py !== null) {
      const nx = px + dx;
      const ny = py + dy;
      const ch = tileAt(nx, ny);
      if (!isDoor && ch !== null && classifyTerrainCharBlocked(ch, legend)) {
        continue;
      }
      const nextKey = `${nx},${ny}`;
      const isFog = navExit?.kind === "fog" || ch === " " || ch === "?";
      const tileName = ch && legend?.[ch] ? ` (${legend[ch]})` : "";
      if (isDoor) {
        note = ` through DOOR to [${nx},${ny}]`;
      } else if (isFog) {
        note = ` to [${nx},${ny}] — UNEXPLORED FOG`;
      } else if (!visitedTiles.has(nextKey)) {
        note = ` to [${nx},${ny}]${tileName} — unvisited`;
      } else {
        note = ` to [${nx},${ny}]${tileName} — already visited`;
      }
      if (navExit && navExit.kind === "open" && typeof navExit.runLength === "number" && navExit.runLength > 0) {
        note += ` (sightline ${navExit.runLength}->${navExit.endsAt})`;
      }
      const frontier = frontierByDir.get(dir);
      if (frontier) {
        note += ` [FRONTIER: ${frontier.distance} step${frontier.distance === 1 ? "" : "s"} to fog]`;
      } else if (deadEndSet.has(dir)) {
        note += " [explored dead-end]";
      }
    }
    push({
      id: `move_${dir}`,
      description: `Move ${dir}${note}.`,
      exec: { kind: "play", command: dir },
    });
  }

  // 2) Floor items at party position
  const floorItems: any[] = Array.isArray(obs?.floorItems) ? obs.floorItems : [];
  for (const fi of floorItems.slice(0, 3)) {
    if (fi?.atParty && fi?.itemId) {
      push({
        id: `take_${String(fi.itemId).replace(/[^a-z0-9_]+/gi, "_")}`,
        description: `Pick up floor item ${fi.name || fi.itemId} (${fi.itemId}) on current tile.`,
        exec: { kind: "play", command: `take ${fi.itemId}` },
      });
    }
  }

  // 3) Adjacent objects with available non-look verbs (open door, pull lever, interact, climb)
  const objects: any[] = Array.isArray(obs?.objects) ? obs.objects : [];
  for (const o of objects) {
    if (!o?.adjacent || !Array.isArray(o.verbs)) continue;
    const avail = o.verbs.filter(
      (v: any) => v && v.available !== false && typeof v.command === "string" && !/^look\b/i.test(v.command.trim()),
    );
    for (const v of avail.slice(0, 2)) {
      const cmd = String(v.command).trim();
      const cid = `obj_${cmd.toLowerCase().replace(/[^a-z0-9]+/g, "_").slice(0, 28)}`;
      push({
        id: cid,
        description: `Use '${cmd}' on adjacent ${o.name || o.id}.`,
        exec: { kind: "play", command: cmd },
      });
    }
  }

  // 4) Adjacent talkable actors
  const actors: any[] = Array.isArray(obs?.actors) ? obs.actors : [];
  for (const a of actors) {
    if (!a?.adjacent || !a?.talkable || !a?.id) continue;
    push({
      id: `talk_${String(a.id).replace(/[^a-z0-9_]+/gi, "_")}`,
      description: `Talk to adjacent NPC ${a.name || a.id} (will ${stopOn.includes("npc_dialogue") ? "open dialogue & escalate to Strategist" : "start dialogue"}).`,
      exec: { kind: "play", command: `talk ${a.id}` },
    });
  }

  // 5) Search current tile (once per tile)
  if (!searchedTiles.has(tileKey)) {
    push({
      id: "search_here",
      description: "Search the current tile for hidden doors, levers, traps, or treasure.",
      exec: { kind: "play", command: "search" },
    });
  }

  return out;
}

/**
 * Decides whether a refused `tales_play` command should be sent to Sir
 * (the semantic input router) for rewrite/clarification instead of returning
 * the raw refusal directly. Skips movement-only steps, wall bumps, save/load,
 * and clear mechanical resource blocks where the parser already understood the command.
 */
export function shouldTriggerSirFallback(command: string, refused: boolean, output: string): boolean {
  if (!refused) return false;
  const cmd = command.trim();
  if (!cmd) return false;
  if (isMovementOnlyCommand(cmd)) return false;
  if (isWallBumpText(output, cmd)) return false;
  if (/^(?:save|load)\b/i.test(cmd)) return false;
  if (
    /\b(?:not enough|insufficient|cannot afford|can't afford|doesn't have (?:enough |the )?experience|don't have (?:enough |the )?experience|needs? more experience|isn't yours to order|not yours to order|on cooldown|already (?:open|unlocked|equipped|searched|dead|full|active)|out of (?:ammo|charges|uses|mana|mp|ap|stamina|reach|range)|too far away|move closer|move adjacent|not adjacent|not in reach)\b/i.test(
      output,
    )
  ) {
    return false;
  }
  return true;
}

/**
 * Safety gate on Sir's proposed command rewrite before auto-execution:
 * - blocks cheat commands and no-op echoes,
 * - prevents yes/no polarity flips (`no` -> `ask yes` or `yes` -> `ask no`),
 * - prevents bare vertical movement (`up`/`down`/`ascend`/`descend`) from being
 *   guessed as a random horizontal cardinal (`north`/`east`/`south`/`west`).
 */
export function validateSirRewrite(
  rawCommand: string,
  cmds: string[],
): { ok: true; cmds: string[] } | { ok: false; reason: string } {
  const raw = rawCommand.trim();
  const safeCmds = cmds.map((c) => c.trim()).filter((c) => c.length > 0 && !isDisallowedCheatCommand(c));
  if (safeCmds.length === 0) {
    return { ok: false, reason: "noop_or_blocked" };
  }
  if (safeCmds.length === 1 && safeCmds[0].toLowerCase() === raw.toLowerCase()) {
    return { ok: false, reason: "noop_or_blocked" };
  }

  const rawLower = raw.toLowerCase();
  const isNegativeInput = /^(?:no|n|nope|nah|decline|refuse|cancel)(?:\s|$)/.test(rawLower);
  const isAffirmativeInput = /^(?:yes|y|yeah|yep|accept|agree|confirm)(?:\s|$)/.test(rawLower);
  for (const c of safeCmds) {
    const cl = c.toLowerCase();
    if (isNegativeInput && /^(?:ask\s+(?:[\w_-]+\s+about\s+)?)?(?:yes|accept|agree|confirm)\b/.test(cl)) {
      return { ok: false, reason: "polarity_flip_blocked" };
    }
    if (isAffirmativeInput && /^(?:ask\s+(?:[\w_-]+\s+about\s+)?)?(?:no|decline|refuse|cancel)\b/.test(cl)) {
      return { ok: false, reason: "polarity_flip_blocked" };
    }
  }

  const isBareVertical = /^(?:up|down|u|d|ascend|descend)$/i.test(rawLower);
  if (isBareVertical && safeCmds.every((c) => isMovementOnlyCommand(c))) {
    return { ok: false, reason: "vertical_cardinal_guess_blocked" };
  }

  const rawWantsTransition =
    /\b(?:next|call|dispatch|abandon|quit|exit|load|restart|reset|new\s+game|surrender|retire|forfeit|skip\s+call|end\s+call|finish\s+call|leave\s+call)\b/i.test(
      raw,
    );
  if (
    !rawWantsTransition &&
    safeCmds.some((c) =>
      /^(?:act\s+)?(?:next[-_]call|dispatch|abandon|quit|exit|load|restart|reset|new[-_]game|surrender|retire|forfeit)\b/i.test(
        c,
      ),
    )
  ) {
    return { ok: false, reason: "unsafe_transition_rewrite" };
  }

  return { ok: true, cmds: safeCmds };
}
