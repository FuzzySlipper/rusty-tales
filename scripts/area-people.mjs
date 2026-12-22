// Turns an area's `actors` into its `characters`, and everything that names one into the character's own ID.
// Used by convert-characters.mjs. See docs/migrations/area-characters.md.

/** Old expression functions and what they are called now. */
const FUNCTIONS = {
  actor_present: "character_present", actor_area: "character_area", actor_position: "character_position", actor_x: "character_x", actor_y: "character_y",
  actor_state: "memory", actor_flag: "memory_flag", actor_note: "memory_note", actor_behavior_state: "behavior_state", actor_has_tag: "character_has_tag",
};
const MOVES = ["movement", "radius", "waypoints", "chase_range", "chase_sight", "on_contact", "acts_every_turns", "initial_state", "state_sprites", "when"];
/** What says a file has something of area actors in it. */
export const ACTOR_WORDS = /\bactors\\?"|\bactor_[a-z]|\bactor:|\bactoritem:|\b(set_actor_state|move_actor)\b|\bactor\.turn\b|\\?"actor\\?"/;

/** Every area actor of the definitions read, by its own ID, with the ID of the character it is from now on. */
export class ActorIds {
  constructor(actors) {
    this.byId = new Map();
    for (const actor of actors) {
      const [, module, area, id] = /^([^:]+):(.+)\/([^/]+)$/.exec(actor.actor);
      const character = (actor.is === "resident" ? actor.character : `${module}:${area}.${id}`).replace(":", ".");
      this.byId.set(id, [...(this.byId.get(id) ?? []), { module, area, character, visits: actor.visits ?? [] }]);
    }
  }

  /** The character `id` names in `module`, in `area` if it is known; or null when that isn't one person. */
  find(id, module, area) {
    let found = this.byId.get(id) ?? [];
    if (module && found.some(one => one.module === module)) found = found.filter(one => one.module === module);
    const here = area?.slice(area.indexOf(":") + 1);
    const near = found.filter(one => one.area === here);
    const visiting = found.filter(one => one.visits.includes(here));
    if (near.length === 1) found = near;
    else if (near.length === 0 && visiting.length === 1) found = visiting;
    return new Set(found.map(one => one.character)).size === 1 ? found[0].character : null;
  }
}

/** Renames in any text, data or script: expressions, owners, places, event points and script operations. */
export function renameWords(text, ids, module, areaAt, look) {
  let changes = 0;
  const who = (id, at, area) => {
    if (id.startsWith("faction:")) return id;
    const found = ids.find(id, module, area ?? areaAt(at));
    if (found === null) look(at, `which character is '${id}'? Write the character's ID there`);
    return found ?? id;
  };
  const swap = (pattern, by) => {
    text = text.replace(pattern, (...match) => {
      const at = match.findLast(part => typeof part === "number");
      const next = by(match, at);
      if (next !== match[0]) changes++;
      return next;
    });
  };
  swap(/\b(actor_(?:present|area|position|x|y|state|flag|note|behavior_state|has_tag))\((\s*)(['"])([\w:.-]+)\3((?:\s*,\s*(['"])[^'"]*\6)*)/g, ([, name, gap, quote, id, rest], at) => {
    const others = [...rest.matchAll(/(['"])([^'"]*)\1/g)].map(match => match[2]);
    const area = name === "actor_present" ? others[0] : name === "actor_has_tag" ? others[1] : undefined;
    return `${FUNCTIONS[name]}(${gap}${quote}${who(id, at, area)}${quote}${name === "actor_has_tag" ? `, ${quote}${others[0]}${quote}` : rest}`;
  });
  swap(/\bactor_(?:present|area|position|x|y|state|flag|note|behavior_state|has_tag)(?=\()/g, ([name]) => FUNCTIONS[name]);
  swap(/(?<=["'`])actor:([\w-]+)(?=\\?["'`])/g, ([, id], at) => `character:${who(id, at)}`);
  swap(/(?<=["'`])actor\.turn(?=\\?["'`])/g, () => "character.turn");
  swap(/\bop:(\s*)"move_actor",(\s*)actor:(\s*)"([\w-]+)"/g, ([, a, b, c, id], at) => `op:${a}"move_character",${b}character:${c}"${who(id, at)}"`);
  swap(/\bop:(\s*)"set_actor_state",(\s*)actor:(\s*)"([\w-]+)"([^{}]*)/g, ([whole, a, b, c, id, rest], at) => {
    const tags = /\b(add_tag|remove_tag)\b/.test(rest);
    if (tags && /\b(state|sprite|acts_every_turns)\s*:/.test(rest)) {
      look(at, "set_actor_state changed tags and more here; write set_behavior for its state and set_character_tag for its tags");
      return whole;
    }
    const named = `character:${c}"${who(id, at)}"${rest}`;
    return tags ? `op:${a}"apply", do: { op: "set_character_tag",${b}${named}}` : `op:${a}"set_behavior",${b}${named}`;
  });
  return { text, changes };
}

/** One actor's fields as a character's: [path, member] pairs in order. `one(member)` writes what a member holds. */
export function actorFields(actor, has, one, quoted, slot) {
  const fields = [];
  const place = [];
  for (const member of actor.members) {
    if (member.kind === "hole") { fields.push(["", member]); continue; }
    const { key } = member;
    if (key === "sprite") fields.push(["look.sprite", member]);
    else if (key === "at" || key === "pos") place.push([`position.${key}`, member]);
    else if (key === "event" || key === "scene") fields.push(["services.talk", member]);
    else if (key === "items") fields.push(["belongings.pack", member]);
    else if (key === "awareness_radius" || key === "on_witness" || MOVES.includes(key)) fields.push([`behavior.${key}`, member]);
    else if (key === "schedule") fields.push(["behavior.schedule", member, slot(member.value)]);
    else if (key === "owner") {
      const owner = member.value.value ?? "";
      if (owner.startsWith("faction:")) fields.push(["faction.id", member, quoted(owner.slice("faction:".length))]);
      else has(member, `the owner "${owner}" is dropped: what a character carries is its own`);
    } else fields.push([key, member]);
  }
  // Where it stands goes after its name.
  const after = 1 + fields.findIndex(([path]) => path === "name");
  fields.splice(after, 0, ...place);
  return fields;
}
