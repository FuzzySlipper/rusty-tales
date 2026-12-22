// Who the people in a module are: for each area actor, whether it is a resident some `character` definition makes or
// someone of its own, and for each place that names a definition, whether that makes new characters or means the one resident.
// Used by convert-characters.mjs. It reads data only, before or after conversion, and changes nothing.
import { readFileSync, readdirSync, lstatSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";

/** Fields that lead from an event, scene or actor to another event or scene. */
const LEADS = /^(event|scene|next|intro|otherwise|arrive|depart|on_[a-z_]+|[a-z_]+_(event|next))$/;
/** Fields that name a character definition: the first two from before it was one type. */
const NAMES = ["npc", "monster", "character"];

const at = (path, key) => typeof key === "number" ? `${path}[${key}]` : `${path}.${key}`;

/** Every field in a value: its path, its key, what it holds, and the object it is in. */
function* fields(value, path) {
  if (value === null || typeof value !== "object") return;
  for (const [key, held] of Array.isArray(value) ? value.entries() : Object.entries(value)) {
    yield { path: at(path, key), key, held, within: value };
    yield* fields(held, at(path, key));
  }
}

function* jsonFiles(folder) {
  for (const name of readdirSync(folder).sort()) {
    if (name.startsWith(".") || ["node_modules", "obj", "bin", "out", "source"].includes(name)) continue;
    const path = join(folder, name);
    const found = lstatSync(path);
    if (found.isDirectory()) yield* jsonFiles(path);
    else if (found.isFile() && name.endsWith(".json") && name !== "module.json") yield path;
  }
}

/** The folder of the module a file or folder is in, or null. */
export function moduleFolder(path) {
  for (let folder = resolve(path); ; folder = dirname(folder)) {
    try {
      if (lstatSync(join(folder, "module.json")).isFile()) return folder;
    } catch { /* look further up */ }
    if (folder === dirname(folder)) return null;
  }
}

/** Reads the definitions of module folders: [{ module, file, path, json }]. */
export function readDefinitions(folders) {
  const definitions = [];
  for (const folder of folders) {
    const module = JSON.parse(readFileSync(join(folder, "module.json"), "utf8")).id ?? basename(folder);
    for (const file of jsonFiles(folder)) {
      let json;
      try {
        json = JSON.parse(readFileSync(file, "utf8"));
      } catch {
        continue; // The converter reports it.
      }
      for (const [index, definition] of (Array.isArray(json) ? json : [json]).entries()) {
        if (typeof definition?.type === "string" && typeof definition.id === "string") {
          definitions.push({ module, file, path: Array.isArray(json) ? `$[${index}]` : "$", json: definition });
        }
      }
    }
  }
  return definitions;
}

const nameOf = definition => definition.json.name ?? definition.json.character?.name ?? null;

/** Reports on definitions from readDefinitions: { actors, uses }. */
export function people(definitions) {
  const qualified = definition => `${definition.module}:${definition.json.id}`;
  const characters = new Map();
  const events = new Map();
  for (const definition of definitions) {
    if (["character", "npc", "monster"].includes(definition.json.type)) characters.set(qualified(definition), definition);
    if (["event", "scene"].includes(definition.json.type)) events.set(qualified(definition), definition);
  }
  const resolveIn = (known, module, reference) => typeof reference !== "string" ? null
    : known.has(reference) ? reference : known.has(`${module}:${reference}`) ? `${module}:${reference}` : null;

  // Which definitions each place names, and whether that means the resident or makes someone new.
  const uses = [];
  const use = (definition, field, meaning, why) => {
    // One from a module that wasn't given is still a character: only which fields it has is unknown.
    const character = resolveIn(characters, definition.module, field.held) ?? (/^[^:\s]+:[^:\s]+$/.test(field.held) ? field.held : null);
    if (character !== null) uses.push({ module: definition.module, file: definition.file, path: field.path, character, means: meaning, why });
  };
  for (const definition of definitions) {
    const { json, path } = definition;
    for (const field of fields(json, path)) {
      const { key, held, within } = field;
      if (json.type === "event" && ["join", "dismiss"].includes(json.kind) && NAMES.includes(key) && within === json) {
        use(definition, field, "resident", `${json.kind} event`);
      } else if (json.type === "campaign" && ["starting_party", "starting_roster"].includes(key) && Array.isArray(held)) {
        for (const [index, member] of held.entries()) use(definition, { path: at(field.path, index), held: member }, "resident", key);
      } else if (["encounter", "tactics", "area", "spawner"].includes(json.type) && NAMES.includes(key)) {
        use(definition, field, "new", `${json.type} member`);
      } else if (within.op === "summon" && NAMES.includes(key)) {
        use(definition, field, "new", "summon operation");
      } else if (within.op === "create_character" && key === "definition") {
        use(definition, field, "new", "create_character operation");
      }
    }
  }

  /** The people an actor's conversation can have join or leave, each with the events leading there. */
  const reached = (module, starts) => {
    const found = new Map();
    const seen = new Set();
    const open = starts.map(start => [start]);
    while (open.length > 0) {
      const chain = open.shift();
      const id = chain.at(-1);
      if (seen.has(id)) continue;
      seen.add(id);
      const event = events.get(id);
      for (const { key, held, within } of fields(event.json, "$")) {
        if (["join", "dismiss"].includes(event.json.kind) && NAMES.includes(key) && within === event.json) {
          const character = resolveIn(characters, event.module, held);
          if (character !== null && !found.has(character)) found.set(character, chain);
        } else if (typeof key === "string" && LEADS.test(key)) {
          const next = resolveIn(events, event.module, held);
          if (next !== null) open.push([...chain, next]);
        }
      }
    }
    return found;
  };

  const actors = [];
  for (const area of definitions.filter(definition => definition.json.type === "area" && Array.isArray(definition.json.actors))) {
    for (const [index, actor] of area.json.actors.entries()) {
      const starts = [];
      for (const { key, held } of fields(actor, "$")) {
        const start = typeof key === "string" && LEADS.test(key) ? resolveIn(events, area.module, held) : null;
        if (start !== null) starts.push(start);
      }
      actors.push({
        module: area.module, file: area.file, path: `${area.path}.actors[${index}]`, actor: `${qualified(area)}/${actor.id}`,
        name: actor.name ?? null, visits: (actor.schedule ?? []).flatMap(slot => slot.area ? [slot.area.slice(slot.area.indexOf(":") + 1)] : []), links: reached(area.module, starts),
      });
    }
  }

  const reaching = new Map();
  for (const actor of actors) for (const character of actor.links.keys()) reaching.set(character, [...(reaching.get(character) ?? []), actor]);
  // By name, those that stand for one person. An actor may well share its name with a kind of creature.
  const named = new Map();
  const residents = new Set(uses.filter(use => use.means === "resident").map(use => use.character));
  for (const [id, definition] of characters) if (residents.has(id)) named.set(nameOf(definition), [...(named.get(nameOf(definition)) ?? []), id]);

  return {
    uses,
    actors: actors.map(({ links, ...actor }) => {
      const candidates = [...links].map(([character, via]) => ({ character, name: nameOf(characters.get(character)), via }));
      const own = candidates.filter(candidate => candidate.name === actor.name);
      if (candidates.length === 0) {
        const same = actor.name === null ? [] : named.get(actor.name) ?? [];
        return same.length === 0 ? { ...actor, is: "new", why: "Nothing links it to a definition." }
          : { ...actor, is: "ambiguous", why: `It has the name of ${same.join(", ")}, but no event links them.`, suggest: { is: "new" }, candidates: same.map(character => ({ character })) };
      }
      // A name supports a link and never makes one.
      const suggest = own.length === 1 ? { is: "resident", character: own[0].character } : { is: "new" };
      if (own.length !== 1) {
        return { ...actor, is: "ambiguous", why: own.length > 1 ? "Its events have several people of its name join or leave." : "Its events have someone of another name join or leave.", suggest, candidates };
      }
      const others = reaching.get(own[0].character).filter(other => other.name === actor.name && other.actor !== actor.actor).map(other => other.actor);
      if (others.length > 0) {
        return { ...actor, is: "ambiguous", why: `${others.join(", ")} would be the same person, who can only be in one place.`, suggest, candidates };
      }
      return { ...actor, is: "resident", character: own[0].character, via: own[0].via, why: "Its events have this person join or leave, and the names agree." };
    }),
  };
}
