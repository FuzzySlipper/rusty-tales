/**
 * Core prompt, live room-context formatter, and strict JSON output parser
 * for Model A (Tiny Semantic Input Router / Parser).
 *
 * Shared identically by:
 *   - scripts/collect-parser-data.ts (multi-provider data collection)
 *   - scripts/train-parser-lora.py   (via exported chat JSONL)
 *   - scripts/eval-parser.ts         (zero-shot unseen-campaign eval)
 */

export type RouterCommandResult = {
  kind: "command";
  cmds: string[];
};

export type RouterClarifyResult = {
  kind: "clarify";
  msg: string;
};

export type RouterUnmappedIntentResult = {
  kind: "unmapped_intent";
  verb: string;
  item: string | null;
  target: string | null;
  reason: string;
};

export type RouterOutput =
  | RouterCommandResult
  | RouterClarifyResult
  | RouterUnmappedIntentResult;

export const PARSER_SYSTEM_PROMPT = [
  "You are the Rusty Tales Semantic Input Router.",
  "Given [ROOM STATE] and a player's natural-language [INPUT], output ONLY one compact JSON object with no markdown fences and no extra prose.",
  "",
  "Allowed output shapes:",
  '1) {"kind":"command","cmds":["<exact tales command>", ...]}',
  "   Use when the player's intent can be executed using exact commands, IDs, slots, topics, menu numbers, or verbs present in [ROOM STATE].",
  "   Keep cmds minimal (usually 1 command; up to 3 when a single adjacent step + action is unambiguously needed, e.g. moving 1 tile onto a floor item and taking it, or talking to an adjacent NPC and asking a topic).",
  '2) {"kind":"clarify","msg":"<concise 1-sentence reason or question>"}',
  "   Use when the request is ambiguous (multiple matching targets), references something not present, lacks a required item/prerequisite shown in [ROOM STATE], or is invalid for the current screen.",
  '3) {"kind":"unmapped_intent","verb":"<lowercase verb>","item":"<item_id or null>","target":"<entity_id or null>","reason":"<short phrase>"}',
  "   Use when the player attempts a plausible physical or world interaction with real entities/items present in [ROOM STATE], but no matching verb or command exists in [ROOM STATE].",
].join("\n");

export function stripModulePrefix(id: unknown): string {
  const s = String(id ?? "").trim();
  const idx = s.indexOf(":");
  return idx >= 0 ? s.slice(idx + 1) : s;
}

function cellCoord(index: number, columns: number): string {
  const cols = Math.max(1, columns);
  const col = index % cols;
  const row = Math.floor(index / cols) + 1;
  const letter = String.fromCharCode(65 + (col % 26));
  return `${letter}${row}`;
}

function formatCompactPackCells(cells: any[], columns: number, maxDistinct: number, includeKind: boolean): string[] {
  const grouped = new Map<string, { firstCoord: string; shortId: string; name: string; flagStr: string; count: number }>();
  for (let i = 0; i < cells.length; i++) {
    const c = cells[i];
    if (!c) continue;
    const shortId = stripModulePrefix(c.id);
    const name = String(c.name || shortId);
    const flags: string[] = [];
    if (c.usable) flags.push(includeKind ? "usable" : "use");
    if (includeKind && c.kind && c.kind !== "gear") flags.push(String(c.kind));
    const flagStr = flags.length > 0 ? `(${flags.join(",")})` : "";
    const qty = typeof c.count === "number" && c.count > 0 ? c.count : 1;
    const key = `${shortId}|${name}|${flagStr}`;
    const existing = grouped.get(key);
    if (existing) {
      existing.count += qty;
    } else if (grouped.size < maxDistinct) {
      grouped.set(key, { firstCoord: cellCoord(i, columns), shortId, name, flagStr, count: qty });
    }
  }
  return Array.from(grouped.values()).map(
    (g) => `${g.firstCoord}:${g.shortId}:"${g.name}"${g.count > 1 ? `x${g.count}` : ""}${g.flagStr}`,
  );
}

function deriveCardinals(obs: any): string | null {
  const tm = obs?.terrainMap;
  const pos = obs?.position;
  if (!tm || !Array.isArray(tm.rows) || !pos || typeof pos.x !== "number" || typeof pos.y !== "number") {
    return null;
  }
  const ox = typeof tm.originX === "number" ? tm.originX : 0;
  const oy = typeof tm.originY === "number" ? tm.originY : 0;
  const px = pos.x - ox;
  const py = pos.y - oy;
  const legend: Record<string, string> = tm.legend && typeof tm.legend === "object" ? tm.legend : {};

  const dirs: Array<[string, number, number]> = [
    ["north", 0, -1],
    ["south", 0, 1],
    ["east", 1, 0],
    ["west", -1, 0],
  ];
  const parts: string[] = [];
  for (const [name, dx, dy] of dirs) {
    const row = tm.rows[py + dy];
    if (typeof row !== "string") {
      parts.push(`${name}=edge`);
      continue;
    }
    const ch = row[px + dx];
    if (!ch || ch === " ") {
      parts.push(`${name}=fog`);
      continue;
    }
    const label = legend[ch] ? String(legend[ch]).toLowerCase() : ch;
    const blocked = ch === "#" || /\bwall\b|\bvoid\b|\bwater\b|\bcliff\b/.test(label);
    parts.push(`${name}=${blocked ? `blocked(${label})` : label}`);
  }
  return parts.join(", ");
}

/**
 * Formats a compact (~200-400 token), campaign-agnostic live room state snapshot
 * for Model A inference & training.
 */
export function formatParserRoomContext(obs: any): string {
  if (!obs || typeof obs !== "object") {
    return "[ROOM STATE]\nSCREEN: unknown\n[/ROOM STATE]";
  }

  const lines: string[] = ["[ROOM STATE]"];
  const screen = typeof obs.screen === "string" ? obs.screen : "play";
  const pos = obs.position ?? null;
  if (pos) {
    const areaName = pos.name || pos.area || "?";
    const areaId = pos.area ? ` (${stripModulePrefix(pos.area)})` : "";
    lines.push(
      `SCREEN: ${screen} | AREA: ${areaName}${areaId} | POS: [${pos.x ?? "?"},${pos.y ?? "?"}] facing ${pos.facing ?? "?"}`,
    );
  } else {
    lines.push(`SCREEN: ${screen}`);
  }

  if (screen !== "combat") {
    const exits = deriveCardinals(obs);
    if (exits) lines.push(`ADJACENT_TILES: ${exits}`);
  }

  if (Array.isArray(obs.hud) && obs.hud.length > 0) {
    const hudStr = obs.hud
      .slice(0, 8)
      .map((h: any) => `${h.label}=${h.value}`)
      .join(" | ");
    if (hudStr) lines.push(`HUD: ${hudStr}`);
  }

  // Party summary (compact: slot index, name, vital HP, worn gear, spells)
  const party = Array.isArray(obs.party) ? obs.party : [];
  if (party.length > 0) {
    const memberLines: string[] = [];
    for (let i = 0; i < party.length; i++) {
      const m = party[i];
      if (!m) continue;
      const tracks = Array.isArray(m.tracks)
        ? m.tracks
            .slice(0, 2)
            .map((t: any) => `${t.name || stripModulePrefix(t.id)} ${t.current}/${t.max}`)
            .join(", ")
        : "";
      const worn = Array.isArray(m.equipment) && m.equipment.length > 0
        ? ` worn=[${m.equipment.map((e: any) => `${stripModulePrefix(e.id)}:"${e.name}"`).join(", ")}]`
        : "";
      const spellsRaw = Array.isArray(m.castable) && m.castable.length > 0
        ? m.castable
        : Array.isArray(m.fieldSpells) && m.fieldSpells.length > 0
          ? m.fieldSpells
          : Array.isArray(m.spells)
            ? m.spells
            : [];
      const spells = spellsRaw.length > 0
        ? ` spells=[${spellsRaw
            .slice(0, 8)
            .map((s: any) => (typeof s === "string" ? stripModulePrefix(s) : `${stripModulePrefix(s.id || s.name)}`))
            .join(", ")}]`
        : "";
      const conds = Array.isArray(m.conditions) && m.conditions.length > 0
        ? ` cond=[${m.conditions.map((c: any) => (typeof c === "string" ? c : c.name || stripModulePrefix(c.id))).join(",")}]`
        : "";
      const packItems = m.pack && Array.isArray(m.pack.cells)
        ? formatCompactPackCells(m.pack.cells, typeof m.pack.columns === "number" ? m.pack.columns : 6, 24, false)
        : [];
      const packStr = packItems.length > 0 ? ` pack=[${packItems.join(", ")}]` : "";
      memberLines.push(`party${i + 1}:${m.name}(${tracks}${worn}${spells}${conds}${packStr})`);
    }
    if (memberLines.length > 0) {
      lines.push(`PARTY: ${memberLines.join(" ; ")}`);
    }
  }

  // Shared pack / inventory
  if (obs.packs && Array.isArray(obs.packs.cells)) {
    const cols = typeof obs.packs.columns === "number" ? obs.packs.columns : 6;
    const cellEntries = formatCompactPackCells(obs.packs.cells, cols, 32, true);
    lines.push(`PACK_SHARED: ${cellEntries.length > 0 ? cellEntries.join(", ") : "empty"}`);
  } else if (Array.isArray(obs.inventory) && obs.inventory.length > 0) {
    const invEntries = obs.inventory.slice(0, 32).map((it: any) => {
      const qty = typeof it.count === "number" && it.count > 1 ? ` x${it.count}` : "";
      return `${stripModulePrefix(it.id)}:"${it.name}"${qty}${it.usable ? "(usable)" : ""}`;
    });
    lines.push(`INVENTORY: ${invEntries.join(", ")}`);
  }

  if (screen === "combat" && obs.fight) {
    const f = obs.fight;
    const active = f.activeActorId || "none";
    const trackLabel = f.track || "HP";
    lines.push(
      `COMBAT: encounter="${f.encounter || "Fight"}" round=${f.round ?? "?"} active=${active}${f.done ? " DONE(use: continue)" : ""}`,
    );
    const members = Array.isArray(f.members) ? f.members : [];
    if (members.length > 0) {
      const cParts = members.map((c: any) => {
        const hp = c.value != null ? `${trackLabel} ${c.value}${c.max != null ? `/${c.max}` : ""}` : "";
        const xy = c.position ? `[${c.position.x},${c.position.y}]` : "";
        const st = c.defeated ? "DEFEATED" : c.escaped ? "ESCAPED" : xy;
        return `${c.acting ? "*" : ""}${c.name}(${c.id}, side=${c.side}${st ? `, ${st}` : ""}${hp ? `, ${hp}` : ""})`;
      });
      lines.push(`COMBATANTS: ${cParts.join(" ; ")}`);
    }
    const actions = Array.isArray(f.decision?.actions) ? f.decision.actions : [];
    if (actions.length > 0) {
      const seen = new Set<string>();
      const aParts: string[] = [];
      for (const a of actions) {
        if (!a) continue;
        const key = `${a.name || ""}|${a.actionId || ""}|${a.itemId || ""}|${a.spellId || ""}`;
        if (seen.has(key)) continue;
        seen.add(key);
        const aid = stripModulePrefix(a.actionId || a.id || a.name);
        if (a.isMove && Array.isArray(a.freeMoves) && a.freeMoves.length > 0) {
          const cells = a.freeMoves
            .slice(0, 8)
            .map((m: any) => (m?.destination ? `${m.destination.x},${m.destination.y}` : ""))
            .filter(Boolean)
            .join(" ");
          aParts.push(`move x,y (sample: ${cells})`);
        } else {
          const targets = Array.isArray(a.targets)
            ? a.targets
                .slice(0, 6)
                .map((t: any) => (typeof t === "string" ? t : t?.name || t?.id || ""))
                .filter(Boolean)
            : [];
          aParts.push(`${a.name || aid}[${aid}]${targets.length ? `->[${targets.join(",")}]` : ""}`);
        }
        if (aParts.length >= 12) break;
      }
      lines.push(`COMBAT_ACTIONS: ${aParts.join(" | ")}`);
    }
    lines.push("SYNTAX: attack <target>, act <action> <target>, move <x,y>, end, auto, continue, look");
  } else {
    // Floor items
    const floorItems = Array.isArray(obs.floorItems) ? obs.floorItems : [];
    if (floorItems.length > 0) {
      const fiParts = floorItems.slice(0, 12).map((fi: any) => {
        const qty = typeof fi.count === "number" && fi.count > 1 ? ` x${fi.count}` : "";
        const dx = pos && typeof pos.x === "number" ? fi.x - pos.x : null;
        const dy = pos && typeof pos.y === "number" ? fi.y - pos.y : null;
        const rel = fi.atParty
          ? "HERE"
          : dx !== null && dy !== null && Math.abs(dx) + Math.abs(dy) === 1
            ? `1 step ${dx === 1 ? "east" : dx === -1 ? "west" : dy === 1 ? "south" : "north"}`
            : `[${fi.x},${fi.y}]`;
        return `${stripModulePrefix(fi.itemId)}:"${fi.name || fi.itemId}"${qty}(${rel})`;
      });
      lines.push(`FLOOR_ITEMS: ${fiParts.join(" | ")}`);
    }

    // Actors
    const actors = Array.isArray(obs.actors) ? obs.actors : [];
    if (actors.length > 0) {
      const aParts = actors.slice(0, 12).map((a: any) => {
        const loc = a.adjacent
          ? `adjacent ${a.direction || a.bearing || ""}`.trim()
          : `dist=${a.distance} ${a.bearing || ""} [${a.x},${a.y}]`.trim();
        const role = a.hostile ? "hostile" : a.talkable ? "talkable" : "npc";
        return `${a.id}:"${a.name}"(${loc}, ${role})`;
      });
      lines.push(`ACTORS: ${aParts.join(" | ")}`);
    }

    // Objects (adjacent with full verb list including unavailable hints; nearby without verbs)
    const objects = Array.isArray(obs.objects) ? obs.objects : [];
    const adjObjs = objects.filter((o: any) => o && o.adjacent);
    const nearObjs = objects.filter((o: any) => o && !o.adjacent).slice(0, 10);
    if (adjObjs.length > 0) {
      lines.push("OBJECTS_ADJACENT:");
      for (const o of adjObjs.slice(0, 8)) {
        const conds = Array.isArray(o.conditions)
          ? o.conditions.map((c: any) => String(c?.name || stripModulePrefix(c?.id) || "")).filter(Boolean)
          : [];
        const condTag = conds.length > 0 ? ` cond=[${conds.join(",")}]` : "";
        const verbs = Array.isArray(o.verbs)
          ? o.verbs.slice(0, 10).map((v: any) => {
              if (v.available === false) {
                return `${v.verb}("${v.command}")[UNAVAILABLE: ${v.hint || "missing requirement"}]`;
              }
              return `${v.verb}("${v.command}")[ok]`;
            })
          : [];
        lines.push(
          `  - ${o.id}:"${o.name}" [${o.direction || o.bearing || "adj"}]${condTag} verbs=[${verbs.join("; ") || "look at " + o.id}]`,
        );
      }
    }
    if (nearObjs.length > 0) {
      const nParts = nearObjs.map((o: any) => {
        const conds = Array.isArray(o.conditions)
          ? o.conditions.map((c: any) => String(c?.name || stripModulePrefix(c?.id) || "")).filter(Boolean)
          : [];
        const condTag = conds.length > 0 ? `[${conds.join(",")}]` : "";
        return `${o.id}:"${o.name}"${condTag}(dist=${o.distance} ${o.bearing || ""} [${o.x},${o.y}])`;
      });
      lines.push(`OBJECTS_NEARBY: ${nParts.join(" | ")}`);
    }

    // Systemic conditions nearby
    if (obs.slices?.systemic && typeof obs.slices?.systemic === "object") {
      const sParts: string[] = [];
      const sysTiles = Array.isArray(obs.slices?.systemic.tiles) ? obs.slices?.systemic.tiles : [];
      for (const t of sysTiles.slice(0, 10)) {
        const conds = Array.isArray(t?.conditions)
          ? t.conditions.map((c: any) => String(c?.name || stripModulePrefix(c?.id) || "")).filter(Boolean)
          : [];
        if (conds.length > 0) {
          const dist = pos && typeof pos.x === "number" ? Math.abs(t.x - pos.x) + Math.abs(t.y - pos.y) : null;
          sParts.push(`[${t.x},${t.y}]${dist != null ? `(d=${dist})` : ""}:${conds.join(",")}`);
        }
      }
      if (sParts.length > 0) lines.push(`SYSTEMIC_TILES: ${sParts.join(" | ")}`);
    }

    // Menu / Ask / Services
    if (Array.isArray(obs.menu) && obs.menu.length > 0) {
      lines.push(`MENU: ${obs.menu.map((m: any) => `${m.number}:"${m.label}"`).join(" | ")}`);
    }
    if (obs.ask) {
      const topics = Array.isArray(obs.ask.topics) ? obs.ask.topics.join(", ") : "";
      lines.push(`ASK_DIALOGUE: npc="${obs.ask.speaker || "NPC"}" topics=[${topics}]`);
    }
    const surfacedPlaces = new Set<string>();
    for (const svc of ["shop", "tavern", "temple", "vault", "training"] as const) {
      if (obs.slices?.[svc]) {
        surfacedPlaces.add(svc);
        const items = Array.isArray(obs.slices?.[svc].items)
          ? obs.slices?.[svc].items.slice(0, 10).map((it: any, i: number) => `${i + 1}:${it.name || it.id}(${it.price ?? "?"})`).join(", ")
          : "";
        lines.push(`SERVICE_${svc.toUpperCase()}: open${items ? ` items=[${items}]` : ""} (use buy <n>, sell <n>, leave)`);
      }
    }
    if (obs.slices?.travel_service) {
      surfacedPlaces.add("travel_service");
      const routes = Array.isArray(obs.slices.travel_service.routes)
        ? obs.slices.travel_service.routes
            .slice(0, 10)
            .map((r: any, i: number) => `${r.number ?? i + 1}:${r.label || r.id}(${r.cost ?? "?"}${r.currency ? ` ${r.currency}` : ""}${r.departs_today === false ? ", not today" : ""})`)
            .join(", ")
        : "";
      lines.push(`SERVICE_TRAVEL_SERVICE: open${routes ? ` routes=[${routes}]` : ""} (use board <n|id>, leave)`);
    }
    if (typeof obs.openPlace === "string" && obs.openPlace.trim() && !surfacedPlaces.has(obs.openPlace.trim())) {
      lines.push(`OPEN_PLACE: ${obs.openPlace.trim()} (use leave)`);
    }

    // Campaign actions (e.g. `act leave_town`, `act climb_to_lord_british`)
    if (Array.isArray(obs.campaignActions) && obs.campaignActions.length > 0) {
      const caParts = obs.campaignActions
        .filter((a: any) => a && typeof a.id === "string" && a.id.trim())
        .slice(0, 12)
        .map((a: any) => {
          const aid = stripModulePrefix(a.id);
          const lbl = typeof a.label === "string" && a.label.trim() ? `("${a.label.trim()}")` : "";
          return `act ${aid}${lbl}`;
        });
      if (caParts.length > 0) {
        lines.push(`CAMPAIGN_ACTIONS: ${caParts.join(" | ")}`);
      }
    }

    // Real-time / stepped on-map tactical bodies and actions (e.g. tales-rifles, tales-doom, tales-delver)
    if (obs.slices?.tactics && typeof obs.slices?.tactics === "object") {
      const tBodies = Array.isArray(obs.slices?.tactics.bodies)
        ? obs.slices?.tactics.bodies.filter((b: any) => b && !b.party && !b.defeated)
        : [];
      if (tBodies.length > 0) {
        const bParts = tBodies.slice(0, 10).map((b: any) => {
          const dist = typeof b.distance === "number" ? `d=${b.distance}` : "";
          const bear = b.bearing || "";
          const vis = b.inSight === false ? "out_of_sight" : "in_sight";
          const role = b.hostile ? "hostile" : b.disposition || "body";
          const xy = typeof b.x === "number" && typeof b.y === "number" ? `[${b.x},${b.y}]` : "";
          return `${b.id}:"${b.name || b.id}"(${[dist, bear, xy, vis, role].filter(Boolean).join(" ")})`;
        });
        lines.push(`TACTICAL_BODIES: ${bParts.join(" | ")}`);
      }
      const tActions = Array.isArray(obs.slices?.tactics.actions) ? obs.slices?.tactics.actions : [];
      if (tActions.length > 0) {
        const ready = tActions.filter((a: any) => a && (a.available || (Array.isArray(a.ready_actors) && a.ready_actors.length > 0)));
        const shown = (ready.length > 0 ? ready : tActions).slice(0, 14);
        const aParts = shown.map((a: any) => {
          const aid = stripModulePrefix(a.id || a.qualified_id || "");
          const cmd = typeof a.command === "string" && a.command.trim() ? a.command.trim() : `act ${aid} all`;
          const actors = Array.isArray(a.ready_actors) && a.ready_actors.length > 0
            ? a.ready_actors.slice(0, 4).join(",")
            : Array.isArray(a.eligible_actors) && a.eligible_actors.length > 0
              ? a.eligible_actors.slice(0, 4).join(",")
              : "";
          const rng = typeof a.range === "number" && a.range > 0 ? ` r=${a.range}` : "";
          const avail = a.available === false ? `[unavailable: ${a.reason || "not ready"}]` : "[ready]";
          return `${aid}("${cmd}"${actors ? ` actors=${actors}` : ""}${rng})${avail}`;
        });
        if (aParts.length > 0) {
          lines.push(`TACTICAL_ACTIONS: ${aParts.join(" | ")}`);
        }
      }
    }

    // Continuous 3D world_interaction candidates (doors, switches, pickups, characters);
    // trim far out-of-reach doors (> 6u) and prioritize in-reach / non-door interactables when crowded (#13067).
    const rawWiCandidates = Array.isArray(obs.slices?.world_interaction?.candidates)
      ? obs.slices.world_interaction.candidates.filter(
          (c: any) =>
            c
            && c.in_sight !== false
            && !(c.kind === "door" && c.opened === true)
            && !(c.kind === "door" && c.in_reach !== true && typeof c.distance === "number" && c.distance > 6.0),
        )
      : [];
    const wiCandidates =
      rawWiCandidates.length <= 8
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
            .slice(0, 8);
    if (wiCandidates.length > 0) {
      const wiParts = wiCandidates.map((c: any) => {
        const defaultVerb =
          c.kind === "door" ? "open" : c.kind === "character" ? "talk" : c.kind === "corpse" ? "search" : "use";
        const verbs = Array.isArray(c.verbs) ? c.verbs.join("/") : (c.verb || defaultVerb);
        const dist = typeof c.distance === "number" ? `d=${c.distance.toFixed(1)}u` : "";
        const reach = c.in_reach === true ? "in-reach" : "";
        const meta = [dist, reach, `verbs:${verbs}`].filter(Boolean).join(" ");
        return `${c.id}:"${c.name || c.id}"(${meta})`;
      });
      lines.push(`WORLD_INTERACTIONS: ${wiParts.join(" | ")}`);
    }

    // Custom module script commands (registered after built-in `help [command]` / `help [command|all]`)
    if (typeof obs.commands === "string" && obs.commands.trim()) {
      const match = /help\s*\[[^\]]+\]\s*,/.exec(obs.commands);
      if (match) {
        const customCmds = obs.commands
          .slice(match.index + match[0].length)
          .split(",")
          .map((s: string) => s.trim())
          .filter(Boolean)
          .slice(0, 20);
        if (customCmds.length > 0) {
          lines.push(`MODULE_COMMANDS: ${customCmds.join(", ")}`);
        }
      }
    }

    lines.push(
      "SYNTAX: north, south, east, west, look, map, search, journal, codex, inv, act <action_id>, act <action> <actor|all> [at <body>], take <item>, drop <item>, equip <member> <slot|item>, unequip <member> <item|slot>, use <member> <item>, cast <member> <spell>, talk <id|dir>, ask <topic>, ask <npc> about <topic>, bye, choose <n>, buy <n>, sell <n>, leave, look at <obj>, <verb> <obj>, use <item> on <obj>, throw <item> at <obj>, give <item> to <obj>, save <slot>, load <slot>, wait <sec>",
    );
  }

  lines.push("[/ROOM STATE]");
  return lines.join("\n");
}

/**
 * Formats a human-friendly room description WITHOUT internal IDs or CLI command syntax,
 * so the Roleplaying Player agent writes genuinely natural messy human utterances.
 */
export function formatHumanPlayerView(obs: any, recentOutput?: string): string {
  if (!obs || typeof obs !== "object") return "You are in an unfamiliar place.";
  const lines: string[] = [];
  const screen = typeof obs.screen === "string" ? obs.screen : "play";
  const pos = obs.position;
  if (pos) {
    lines.push(`Location: ${pos.name || "Unknown area"} (facing ${pos.facing || "north"}, position [${pos.x},${pos.y}])`);
  }
  const exits = deriveCardinals(obs);
  if (exits && screen !== "combat") {
    lines.push(`Surroundings right next to you: ${exits}`);
  }
  if (Array.isArray(obs.party) && obs.party.length > 0) {
    const names = obs.party.map((m: any) => {
      const hp = Array.isArray(m.tracks) && m.tracks[0] ? `${m.tracks[0].current}/${m.tracks[0].max} ${m.tracks[0].name}` : "";
      const worn = Array.isArray(m.equipment) && m.equipment.length > 0
        ? `, wearing ${m.equipment.map((e: any) => e.name).join(", ")}`
        : "";
      return `${m.name} (${m.class || "adventurer"}${hp ? `, ${hp}` : ""}${worn})`;
    });
    lines.push(`Your party: ${names.join("; ")}`);
  }
  if (Array.isArray(obs.inventory) && obs.inventory.length > 0) {
    const inv = obs.inventory.slice(0, 12).map((it: any) => (it.count > 1 ? `${it.name} (x${it.count})` : it.name));
    lines.push(`In your bag: ${inv.join(", ")}`);
  } else if (obs.packs && Array.isArray(obs.packs.cells)) {
    const names = obs.packs.cells.filter(Boolean).slice(0, 12).map((c: any) => c.name);
    lines.push(`In your bag: ${names.length > 0 ? names.join(", ") : "nothing"}`);
  }

  if (screen === "combat" && obs.fight) {
    lines.push(`YOU ARE IN COMBAT: ${obs.fight.encounter || "a battle"} (round ${obs.fight.round ?? "?"})`);
    const members = Array.isArray(obs.fight.members) ? obs.fight.members : [];
    const foes = members.filter((m: any) => m.side !== 0 && !m.defeated && !m.escaped);
    if (foes.length > 0) {
      lines.push(`Enemies still standing: ${foes.map((f: any) => f.name).join(", ")}`);
    }
  } else {
    const floor = Array.isArray(obs.floorItems) ? obs.floorItems : [];
    if (floor.length > 0) {
      const desc = floor.slice(0, 10).map((fi: any) => {
        if (fi.atParty) return `${fi.name || fi.itemId} (right at your feet)`;
        const dx = pos && typeof pos.x === "number" ? fi.x - pos.x : null;
        const dy = pos && typeof pos.y === "number" ? fi.y - pos.y : null;
        if (dx !== null && dy !== null && Math.abs(dx) + Math.abs(dy) === 1) {
          const d = dx === 1 ? "east" : dx === -1 ? "west" : dy === 1 ? "south" : "north";
          return `${fi.name || fi.itemId} (1 step ${d})`;
        }
        return `${fi.name || fi.itemId} (across the room)`;
      });
      lines.push(`Items on the floor: ${desc.join(", ")}`);
    }
    const actors = Array.isArray(obs.actors) ? obs.actors : [];
    if (actors.length > 0) {
      lines.push(
        `People/creatures nearby: ${actors
          .slice(0, 8)
          .map((a: any) =>
            `${a.name} (${a.adjacent ? "right next to you" : a.distance <= 2 ? `just ${a.distance} steps ${a.bearing || "away"}` : `across the room to the ${a.bearing || "side"}`})`,
          )
          .join(", ")}`,
      );
    }
    const objects = Array.isArray(obs.objects) ? obs.objects : [];
    if (objects.length > 0) {
      lines.push(
        `Notable objects: ${objects
          .slice(0, 10)
          .map((o: any) =>
            `${o.name} (${o.adjacent ? `right next to you to the ${o.direction || o.bearing || "front"}` : o.distance <= 2 ? `2 steps ${o.bearing || "away"}` : `across the room to the ${o.bearing || "side"}`})`,
          )
          .join(", ")}`,
      );
    }
    if (obs.slices?.systemic?.tiles && Array.isArray(obs.slices?.systemic.tiles) && obs.slices?.systemic.tiles.length > 0) {
      const condSet = new Set<string>();
      for (const t of obs.slices?.systemic.tiles.slice(0, 15)) {
        for (const c of t?.conditions || []) {
          condSet.add(String(c?.name || stripModulePrefix(c?.id)));
        }
      }
      if (condSet.size > 0) lines.push(`Environmental hazards/effects visible: ${[...condSet].join(", ")}`);
    }
    if (Array.isArray(obs.menu) && obs.menu.length > 0) {
      lines.push(`Choices on screen: ${obs.menu.map((m: any) => `${m.number}) ${m.label}`).join(" | ")}`);
    }
    if (obs.ask) {
      lines.push(
        `Talking with ${obs.ask.speaker || "someone"}; topics you could bring up: ${(obs.ask.topics || []).join(", ")}`,
      );
    }
  }

  if (recentOutput && recentOutput.trim()) {
    const snippet = recentOutput.trim().split("\n").slice(-4).join(" | ").slice(0, 260);
    lines.push(`What just happened: ${snippet}`);
  }
  return lines.join("\n");
}

/**
 * Extracts and validates the strict RouterOutput JSON object from raw LLM text.
 */
export function parseRouterOutput(rawText: string): { ok: true; value: RouterOutput } | { ok: false; error: string } {
  const cleaned = rawText
    .replace(/<think>[\s\S]*?<\/think>/gi, "")
    .replace(/^```(?:json)?\s*/i, "")
    .replace(/\s*```\s*$/i, "")
    .trim();

  const start = cleaned.indexOf("{");
  const end = cleaned.lastIndexOf("}");
  if (start < 0 || end <= start) {
    return { ok: false, error: "no JSON object found" };
  }

  let parsed: any;
  try {
    parsed = JSON.parse(cleaned.slice(start, end + 1));
  } catch (err: any) {
    return { ok: false, error: `invalid JSON: ${err?.message || String(err)}` };
  }

  if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
    return { ok: false, error: "parsed value is not an object" };
  }

  const kind = parsed.kind;
  if (kind === "command") {
    if (!Array.isArray(parsed.cmds) || parsed.cmds.length === 0 || parsed.cmds.length > 4) {
      return { ok: false, error: "command.cmds must be an array of 1..4 strings" };
    }
    const cmds: string[] = [];
    for (const c of parsed.cmds) {
      if (typeof c !== "string" || !c.trim()) {
        return { ok: false, error: "command.cmds contains non-string or empty entry" };
      }
      cmds.push(c.trim().replace(/\s+/g, " "));
    }
    return { ok: true, value: { kind: "command", cmds } };
  }

  if (kind === "clarify") {
    if (typeof parsed.msg !== "string" || !parsed.msg.trim()) {
      return { ok: false, error: "clarify.msg must be a non-empty string" };
    }
    return { ok: true, value: { kind: "clarify", msg: parsed.msg.trim().slice(0, 240) } };
  }

  if (kind === "unmapped_intent") {
    if (typeof parsed.verb !== "string" || !parsed.verb.trim()) {
      return { ok: false, error: "unmapped_intent.verb must be a non-empty string" };
    }
    if (typeof parsed.reason !== "string" || !parsed.reason.trim()) {
      return { ok: false, error: "unmapped_intent.reason must be a non-empty string" };
    }
    const item = typeof parsed.item === "string" && parsed.item.trim() ? parsed.item.trim() : null;
    const target = typeof parsed.target === "string" && parsed.target.trim() ? parsed.target.trim() : null;
    return {
      ok: true,
      value: {
        kind: "unmapped_intent",
        verb: parsed.verb.trim().toLowerCase(),
        item,
        target,
        reason: parsed.reason.trim().slice(0, 200),
      },
    };
  }

  return { ok: false, error: `unknown kind: ${String(kind)}` };
}

export function buildParserUserPrompt(roomContext: string, utterance: string): string {
  return `${roomContext}\n\n[INPUT]\n${utterance.trim()}\n[/INPUT]`;
}

export function buildParserChatMessages(
  roomContext: string,
  utterance: string,
  label?: RouterOutput,
): Array<{ role: "system" | "user" | "assistant"; content: string }> {
  const msgs: Array<{ role: "system" | "user" | "assistant"; content: string }> = [
    { role: "system", content: PARSER_SYSTEM_PROMPT },
    { role: "user", content: buildParserUserPrompt(roomContext, utterance) },
  ];
  if (label) {
    msgs.push({ role: "assistant", content: JSON.stringify(label) });
  }
  return msgs;
}
