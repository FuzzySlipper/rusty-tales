#!/usr/bin/env node
// Rewrites a module's `monster` and `npc` definitions as `character` definitions, and everything that names one.
// See docs/migrations/one-character-definition.md. Turns the `actors` of areas into their `characters` and what names one
// into the character's ID (docs/migrations/area-characters.md): one who is a resident defined elsewhere gets a position
// there instead. Gives combat definitions their `dead` rule too (docs/migrations/down-and-dead.md).
//
//   node scripts/convert-characters.mjs [--write] [--json] <file or folder>...
//
// Without --write it only reports. It reads .json files, and JSON written in the strings of .cs, .ts, .js and .mjs
// files and in .md code blocks, and keeps each file's own layout. What it can't be sure about it lists for you.
// It also says who the people in the areas of those modules are (character-people.mjs); --json lists every one.
import { readFileSync, writeFileSync, readdirSync, statSync, lstatSync } from "node:fs";
import { basename, extname, join } from "node:path";
import { ACTOR_WORDS, ActorIds, actorFields, renameWords } from "./area-people.mjs";
import { moduleFolder, people, readDefinitions } from "./character-people.mjs";

const VITALS = [
  "tracks", "pools", "conditions", "condition_values", "condition_expiry_days", "condition_expiry_steps", "condition_expiry_ms",
  "condition_expiry_game_ms", "condition_next_emit_ms", "condition_next_turn_ms", "dead",
];
const PROGRESSION = [
  "creation", "lifepath", "career_terms", "levels", "class_experience", "left_classes", "experience", "stat_bonuses", "keyed_modifiers",
  "skill_allocations", "skill_point_options", "skill_points_committed", "skill_marks", "skill_points", "ranked_skills", "promotions",
  "milestone_features", "uses_former_classes", "forfeits_experience",
];
const TOP = [
  "name", "unknown_name", "race", "age", "tags", "traits", "portrait", "look", "modifiers", "maps", "bitsets", "story_flags", "capabilities", "meta",
];

/** Where each field of an old definition goes. */
const place = (fields, block) => fields.map(field => [field, block ? `${block}.${field}` : field]);
const MONSTER = new Map([
  ...place(TOP, null),
  ["tracks", "vitals.tracks"],
  ["stats", "stats"],
  ["class", "combat.acts_as.class"],
  ["level", "combat.acts_as.level"],
  ...place(["actions", "spells", "reactions", "behavior", "location_defense", "partner", "loot_table", "xp"], "combat"),
]);
const NPC = new Map([...place(["tags", "meta"], null), ["behavior", "combat.behavior"], ["control", "combat.control"]]);
const NPC_DATA = new Map([
  ...place(TOP, null),
  ...place(VITALS, "vitals"),
  ["attributes", "stats"],
  ...place(PROGRESSION, "progression"),
  ...place(["equipment", "pack", "balances"], "belongings"),
  ["spells", "spells.known"],
  ["memorised", "spells.memorised"],
  ["prepared", "spells.prepared"],
  ["retained_spells", "spells.retained"],
  ["acts_as", "combat.acts_as"],
  ["combat_control", "combat.control"],
]);
/** Fields only a saved character has; a definition's characters get their own. */
const DROPPED = new Set(["format", "modules", "id", "definition", "perception", "casts_left", "fall_raised", "spoils_paid"]);
const ORDER = ["vitals", "stats", "progression", "belongings", "spells", "combat"];
/** An empty one of these says no more than leaving it out. */
const EMPTY = new Set(["conditions", "equipment", "pack", "balances", "spells", "actions", "reactions", "tags", "xp"]);

/**
 * A lenient JSON reader that remembers where everything is. `esc` is true inside an ordinary string literal, where
 * quotes are written \"; `dollars` is the number of $ before an interpolated one, whose holes stand for any text.
 */
class Reader {
  constructor(text, esc = false, dollars = 0) {
    this.text = text;
    this.quote = esc ? '\\"' : '"';
    this.open = dollars === 1 ? "{{" : "{";
    this.close = dollars === 1 ? "}}" : "}";
    this.hole = dollars === 0 ? null : "{".repeat(dollars);
    this.holeEnd = "}".repeat(dollars);
    this.singleBrace = dollars === 1;
  }

  space(at) {
    while (at < this.text.length && /\s/.test(this.text[at])) at++;
    return at;
  }

  holeAt(at) {
    if (this.hole === null || !this.text.startsWith(this.hole, at)) return -1;
    if (this.singleBrace && this.text.startsWith("{{", at)) return -1;
    let depth = 0;
    for (let i = at; i < this.text.length; i++) {
      if (this.text[i] === "{") depth++;
      else if (this.text[i] === "}" && --depth === 0) return i + 1;
    }
    return -1;
  }

  string(at) {
    if (!this.text.startsWith(this.quote, at)) return null;
    let i = at + this.quote.length;
    while (i < this.text.length) {
      const hole = this.holeAt(i);
      if (hole > 0) { i = hole; continue; }
      if (this.text.startsWith(this.quote, i)) {
        return { kind: "string", start: at, end: i + this.quote.length, value: this.text.slice(at + this.quote.length, i) };
      }
      if (this.text[i] === "\n") return null;
      i += this.text[i] === "\\" ? 2 : 1;
    }
    return null;
  }

  value(at) {
    const hole = this.holeAt(at);
    if (hole > 0) {
      // A hole may be only part of a value, as in {{a}}{{b}} or {{count}}00.
      let end = hole;
      for (;;) {
        const next = this.holeAt(end);
        if (next > 0) end = next;
        else if (/[\w.]/.test(this.text[end] ?? "")) end++;
        else break;
      }
      return { kind: "hole", start: at, end };
    }
    if (this.text.startsWith(this.open, at)) return this.object(at);
    if (this.text[at] === "[") return this.array(at);
    const string = this.string(at);
    if (string) return string;
    const atom = /^-?[\w.+-]+/.exec(this.text.slice(at, at + 64));
    if (!atom || !/^(-?\d|true$|false$|null$)/.test(atom[0])) return null;
    let end = at + atom[0].length;
    for (let next = this.holeAt(end); next > 0; next = this.holeAt(end)) end = next;
    return { kind: "atom", start: at, end, value: atom[0] };
  }

  list(at, close, one) {
    const items = [];
    at = this.space(at);
    while (!this.text.startsWith(close, at)) {
      const item = one(at);
      if (!item) return null;
      items.push(item);
      at = this.space(item.end);
      if (this.text[at] === ",") at = this.space(at + 1);
      else if (item.kind !== "hole" && this.holeAt(at) < 0 && !this.text.startsWith(close, at)) return null;
    }
    return { items, end: at + close.length };
  }

  object(at) {
    const list = this.list(at + this.open.length, this.close, start => {
      const key = this.string(start);
      if (!key) {
        const hole = this.holeAt(start);
        return hole > 0 ? { kind: "hole", start, end: hole } : null;
      }
      const colon = this.space(key.end);
      if (this.text[colon] !== ":") return null;
      const value = this.value(this.space(colon + 1));
      return value && { kind: "member", key: key.value, start, keyEnd: key.end, value, end: value.end };
    });
    return list && { kind: "object", start: at, end: list.end, members: list.items };
  }

  array(at) {
    const list = this.list(at + 1, "]", start => this.value(start));
    return list && { kind: "array", start: at, end: list.end, items: list.items };
  }
}

class Converter {
  constructor(reader, report, module = null) {
    this.reader = reader;
    this.module = module;
    this.area = null;
    this.report = report;
    this.text = reader.text;
    this.changes = 0;
  }

  q(name) {
    return `${this.reader.quote}${name}${this.reader.quote}`;
  }

  /** The converted text of a value. */
  write(node) {
    if (node.kind === "array") return this.splice(node, node.items.map(item => [item.start, item.end, this.write(item)]));
    if (node.kind !== "object") return this.text.slice(node.start, node.end);
    const get = key => node.members.find(member => member.key === key)?.value;
    const type = get("type")?.value;
    if (type === "monster" || type === "npc") return this.definition(node, type);
    if (type === "patch" && ["monster", "npc"].includes(get("target_type")?.value)) return this.patch(node, get("target_type").value);
    if (type === "area") return this.areaOf(node, get("id")?.value);
    if (get("kind")?.value === "move_actor") return this.moveActor(node);
    if (get("op")?.value === "set_actor_state") return this.setActorState(node);
    return this.splice(node, node.members.map(member => [member.start, member.end, this.member(member, node)]));
  }

  /** An area: its people are written as characters, except residents defined elsewhere, who get a position there. */
  areaOf(node, id) {
    this.area = id;
    const text = this.splice(node, node.members.map(member => [member.start, member.end, this.member(member, node)]));
    this.area = null;
    return text;
  }

  /** The one an old actor ID means here, or the ID as it was if that isn't clear. */
  who(value, area = this.area) {
    if (value.kind !== "string" || value.value.startsWith("faction:")) return this.text.slice(value.start, value.end);
    const found = ids.find(value.value, this.module, area);
    if (found === null) this.report.look.push(`${this.where(value)}: which character is '${value.value}'? Write the character's ID there`);
    return this.q(found ?? value.value);
  }

  moveActor(node) {
    this.changes++;
    const area = node.members.find(member => member.key === "area")?.value.value;
    return this.layout(node, node.members.map(member => {
      const own = this.text.slice(member.value.start, member.value.end);
      if (member.key === "kind") return { path: "kind", text: this.q("set_position"), from: member };
      if (member.key === "actor") return { path: "character", text: this.who(member.value, area ?? this.area), from: member };
      return { path: member.key === "area" || member.key === "at" ? `position.${member.key}` : member.key, text: own, from: member };
    }).concat(node.members.some(member => ["area", "at"].includes(member.key)) ? [] : [{ path: "position", text: this.reader.open + this.reader.close, from: null }]), false);
  }

  setActorState(node) {
    this.changes++;
    const tag = member => ["add_tag", "remove_tag"].includes(member.key);
    const rest = node.members.filter(member => !tag(member));
    const write = (op, members) => this.layout(node, members.map(member => member.key === "op" ? { path: "op", text: this.q(op), from: member }
      : member.key === "actor" ? { path: "character", text: this.who(member.value), from: member }
      : { path: member.key, text: this.write(member.value), from: member }), false);
    const parts = [];
    if (rest.some(member => ["state", "sprite", "acts_every_turns"].includes(member.key))) parts.push(write("set_behavior", rest.filter(member => member.key !== "area")));
    if (node.members.some(tag)) parts.push(write("set_character_tag", node.members.filter(member => ["op", "actor"].includes(member.key) || tag(member))));
    return parts.join(", ");
  }

  /** An area's or a generated area's people. */
  people(list) {
    const kept = [];
    for (const item of list.items) {
      if (item.kind !== "object") { kept.push([item, this.write(item)]); continue; }
      const id = item.members.find(member => member.key === "id")?.value.value;
      if (this.area && ids.residents.has(`${this.module}:${this.area}/${id}`)) continue;
      const slots = value => value.kind !== "array" ? this.write(value) : this.splice(value, value.items.map(slot => [slot.start, slot.end,
        slot.kind !== "object" ? this.write(slot) : this.splice(slot, slot.members.map(member => [member.start, member.end,
          member.key === "event" || member.key === "scene" ? `${this.q("talk")}${this.text.slice(member.keyEnd, member.value.end)}` : this.text.slice(member.start, member.end)]))]));
      const fields = actorFields(item, (member, why) => this.report.look.push(`${this.where(member)}: ${why}`), null, name => this.q(name), slots)
        .map(([path, from, text]) => ({ path, text: text ?? (from.kind === "hole" ? this.text.slice(from.start, from.end) : this.write(from.value)), from }));
      kept.push([item, this.layout(item, fields, false)]);
      this.report.people = (this.report.people ?? 0) + 1;
    }
    if (kept.length === list.items.length) return this.splice(list, kept.map(([item, text]) => [item.start, item.end, text]));
    if (kept.length === 0) return "[]";
    const gap = this.text.slice(list.start + 1, list.items[0].start);
    return `[${gap}${kept.map(([, text]) => text).join(`,${gap}`)}${this.text.slice(list.items.at(-1).end, list.end)}`;
  }

  splice(node, parts) {
    let out = "";
    let at = node.start;
    for (const [start, end, text] of parts) {
      out += this.text.slice(at, start) + text;
      at = end;
    }
    return out + this.text.slice(at, node.end);
  }

  /** One member of an object that isn't an old definition: the references to one, and the sides of a fight. */
  member(member, parent) {
    if (member.kind === "hole") return this.text.slice(member.start, member.end);
    const { key, value } = member;
    const between = this.text.slice(member.keyEnd, value.start);
    const renamed = (name, text = this.write(value)) => {
      this.changes++;
      return this.q(name) + between + text;
    };
    const reference = value.kind === "string" || value.kind === "hole";
    const kind = parent.members.find(other => other.key === "kind")?.value.value;
    if (key === "actors" && value.kind === "array" && value.items.every(item => item.kind !== "string")) return renamed("characters", this.people(value));
    if (key === "kind" && value.value === "set_actor_state") return renamed("kind", this.q("set_memory"));
    if (key === "actor" && kind === "set_actor_state") return renamed("who", this.who(value));
    if (key === "actor" && kind === "observe") return renamed("subject", this.who(value));
    if (key === "actor" && parent.members.some(other => other.key === "op" && other.value.value === "move_actor")) return renamed("character", this.who(value));
    if (key === "op" && value.value === "move_actor") return renamed("op", this.q("move_character"));
    if ((key === "target" || key === "stopped_by") && value.value === "actor") return renamed(key, this.q("character"));
    if (key === "kind" && value.value === "actor" && parent.members.some(other => ["reach", "tags", "id"].includes(other.key))) return renamed("kind", this.q("character"));
    const type = parent.members.find(other => other.key === "type")?.value.value;
    if ((key === "monster" || key === "npc") && reference) return renamed("character");
    if (key === "monsters" && (type === "encounter" || value.kind === "array" && value.items.some(item => item.kind === "object"))) return renamed("members");
    if (key === "monsters_start") return renamed("enemies_start");
    if ((key === "side" || key === "surprise") && value.value === "monsters") return renamed(key, this.q("enemies"));
    if (key === "defeated" && type === "combat" && !parent.members.some(other => other.key === "dead")) {
      this.changes++;
      this.report.look.push(`${this.where(member)}: this combat now says "dead": "never"; if its creatures can die for good, say when`);
      const line = /[^\S\n]*$/.exec(this.text.slice(0, member.start))[0];
      const gap = this.text[member.start - line.length - 1] === "\n" ? "\n" + line : " ";
      return `${this.q(key)}${between}${this.write(value)},${gap}${this.q("dead")}: ${this.q("never")}`;
    }
    if (key === "kind" && value.value === "npc") return renamed("kind", this.q("character"));
    return this.q(key) + between + this.write(value);
  }

  patch(node, was) {
    this.changes++;
    return this.splice(node, node.members.map(member => {
      if (member.key === "target_type") return [member.value.start, member.value.end, this.q("character")];
      if (member.key === "set" && member.value.kind === "object") {
        const fields = this.placed(member.value, was === "npc" ? NPC : MONSTER, was, member.value);
        return [member.value.start, member.value.end, this.layout(member.value, fields, false)];
      }
      return [member.start, member.end, this.text.slice(member.start, member.end)];
    }));
  }

  definition(node, was) {
    this.changes++;
    const id = node.members.find(member => member.key === "id")?.value.value;
    const inherits = node.members.some(member => member.key === "extends");
    this.report.converted.push({ was, id });
    const fields = this.placed(node, was === "npc" ? NPC : MONSTER, was, node, inherits);
    if (!inherits && !fields.some(field => field.path.startsWith("vitals."))) fields.push({ path: "vitals", text: this.reader.open + this.reader.close, from: null });
    return this.layout(node, fields, true);
  }

  /** Every field of an old definition with its new path and its text, still as indented where it was. */
  placed(node, table, was, owner, inherits = true, fields = []) {
    for (const member of node.members) {
      if (member.kind === "hole") {
        fields.push({ path: "", text: this.text.slice(member.start, member.end), from: member });
        this.report.look.push(`${this.where(member)}: a field written by code, ${this.text.slice(member.start, member.end)}, is left at the top of the definition`);
        continue;
      }
      if (was !== "npc data" && ["type", "id", "extends"].includes(member.key)) {
        const value = member.key === "type" ? this.q("character") : this.text.slice(member.value.start, member.value.end);
        fields.push({ path: member.key, text: value, from: member });
        continue;
      }
      if (was === "npc" && member.key === "character") {
        if (member.value.kind === "object") this.placed(member.value, NPC_DATA, "npc data", owner, inherits, fields);
        else this.report.look.push(`${this.where(member)}: the character is written by code, so lay it out by hand`);
        continue;
      }
      if (DROPPED.has(member.key) && was === "npc data") {
        this.report.look.push(`${this.where(member)}: dropped "${member.key}", which only a saved character has`);
        continue;
      }
      const path = table.get(member.key);
      if (!path) {
        this.report.look.push(`${this.where(member)}: "${member.key}" isn't a field of the old ${was} definition; left as it was`);
        fields.push({ path: member.key, text: this.write(member.value), from: member });
        continue;
      }
      const empty = member.value.kind === "object" ? member.value.members.length === 0
        : member.value.kind === "array" ? member.value.items.length === 0 : member.value.value === "0";
      if (!inherits && empty && EMPTY.has(member.key)) continue;
      const earlier = fields.find(field => field.path === path);
      if (earlier && earlier.list && member.value.kind === "array") {
        // An NPC could have tags of its own beside its character's.
        earlier.text = `[${[...earlier.list, ...member.value.items].map(item => this.write(item)).join(", ")}]`;
        continue;
      }
      const text = path === "vitals.tracks" || path === "belongings.balances" ? this.bareKeys(member.value) : this.write(member.value);
      fields.push({ path, text, from: member, list: member.value.kind === "array" ? member.value.items : null });
    }
    return fields;
  }

  /** Tracks and currencies are named as expressions name them, without their module. */
  bareKeys(node) {
    if (node.kind !== "object") return this.write(node);
    return this.splice(node, node.members.filter(member => member.kind === "member")
      .map(member => [member.start, member.keyEnd, this.q(member.key.slice(member.key.indexOf(":") + 1))]));
  }

  where(node) {
    return `${this.report.file}:${this.report.lineAt(node.start)}`;
  }

  indentAt(at) {
    const line = this.text.lastIndexOf("\n", at - 1) + 1;
    return /^[ \t]*/.exec(this.text.slice(line))[0].length;
  }

  /** Whether `member` is the first thing on its line. */
  startsLine(member) {
    return /\n[ \t]*$/.test(this.text.slice(Math.max(0, member.start - 200), member.start));
  }

  layout(node, fields, whole) {
    const { open, close } = this.reader;
    const source = this.text.slice(node.start, node.end);
    const lines = source.includes("\n");
    const root = { fields: [], blocks: new Map() };
    for (const field of fields) {
      const names = field.path.split(".");
      let into = root;
      for (const name of names.slice(0, -1)) {
        if (!into.blocks.has(name)) {
          const block = { fields: [], blocks: new Map(), name };
          into.blocks.set(name, block);
          into.fields.push(block);
        }
        into = into.blocks.get(name);
      }
      into.fields.push({ ...field, name: names.at(-1) });
    }
    const rank = field => {
      if (["type", "id", "extends"].includes(field.name)) return -3 + ["type", "id", "extends"].indexOf(field.name);
      const at = ORDER.indexOf(field.name);
      return at < 0 ? 0 : 1 + at;
    };
    if (whole) root.fields = root.fields.map((field, at) => [field, at]).sort((a, b) => rank(a[0]) - rank(b[0]) || a[1] - b[1]).map(([field]) => field);
    const base = this.indentAt(node.start);
    const first = node.members.find(member => this.startsLine(member));
    const step = first ? Math.max(2, this.indentAt(first.start) - base) : 2;
    const inner = lines ? (first ? this.indentAt(first.start) : base + 2) : base + 2;

    const text = (field, indent) => {
      if (!field.fields) {
        if (field.name === "" ) return field.text;
        // Move the lines after the first by as far as the field itself moves.
        const was = field.from ? this.indentAt(field.from.start) : indent;
        const moved = field.text.split("\n").map((line, at) => at === 0 || line.trim() === "" ? line
          : " ".repeat(Math.max(0, /^ */.exec(line)[0].length + indent - was)) + line.trimStart()).join("\n");
        return `${this.q(field.name)}: ${moved}`;
      }
      const inside = field.fields.map(one => text(one, indent + step));
      const line = `${this.q(field.name)}: ${open} ${inside.join(", ")} ${close}`;
      if (!lines || !line.includes("\n") && line.length + indent <= 140) return line;
      const pad = " ".repeat(indent + step);
      return `${this.q(field.name)}: ${open}\n${inside.map(one => pad + one).join(",\n")}\n${" ".repeat(indent)}${close}`;
    };

    const parts = root.fields.map(field => ({ field, text: text(field, inner) }));
    if (!lines) return `${open} ${parts.map(part => part.text).join(", ")} ${close}`;
    const opensLine = first && first === node.members[0];
    let out = opensLine ? `${open}\n${" ".repeat(inner)}` : `${open} `;
    parts.forEach((part, at) => {
      if (at > 0) {
        const own = part.field.from && !parts[at - 1].field.fields && !this.startsLine(part.field.from) && part.field.from.start > node.start;
        out += part.field.name === "" && !this.text.slice(node.start, part.field.from.start).trimEnd().endsWith(",") ? " "
          : own && rank(part.field) <= 0 ? ", " : `,\n${" ".repeat(inner)}`;
      }
      out += part.text;
    });
    const closesLine = /\n[ \t]*$/.test(source.slice(0, -close.length));
    return out + (closesLine ? `\n${" ".repeat(this.indentAt(node.end - close.length))}` : " ") + close;
  }

  /** Converts every JSON object or array found in the text. */
  run() {
    let out = "";
    let at = 0;
    for (let i = 0; i < this.text.length; i++) {
      const starts = this.text.startsWith(this.reader.open, i) || this.text[i] === "[";
      if (!starts) continue;
      const node = this.reader.value(i);
      if (!node || node.kind === "hole" || node.kind === "string") continue;
      out += this.text.slice(at, i) + this.write(node);
      at = node.end;
      i = node.end - 1;
    }
    return out + this.text.slice(at);
  }
}

/** The string literals of a C# file: [start, end, escaped, dollars] of what is between the quotes. */
function* csharpStrings(text) {
  const literal = /\/\/[^\n]*|(\$*)("""+)|(\$?)"(?!"")|'(?:\\.|[^'\\\n])'/g;
  for (let match; (match = literal.exec(text)); ) {
    if (match[2]) {
      const start = match.index + match[0].length;
      const end = text.indexOf(match[2], start);
      if (end < 0) return;
      yield [start, end, false, match[1].length];
      literal.lastIndex = end + match[2].length;
    } else if (match[3] !== undefined && match[0].endsWith('"')) {
      const start = match.index + match[0].length;
      let end = start;
      while (end < text.length && text[end] !== '"' && text[end] !== "\n") end += text[end] === "\\" ? 2 : 1;
      yield [start, end, true, match[3].length];
      literal.lastIndex = end + 1;
    }
  }
}

function* scriptStrings(text) {
  for (const match of text.matchAll(/`((?:\\.|[^`\\])*)`/gs)) yield [match.index + 1, match.index + 1 + match[1].length, false, 0];
}

function* fences(text) {
  for (const match of text.matchAll(/```\w*\n(.*?)```/gs)) {
    const start = match.index + match[0].indexOf("\n") + 1;
    yield [start, start + match[1].length, false, 0];
  }
}

/** Reports each pair of factions whose hostility or alliance is written in one direction only: attitudes go one way now. */
function oneWay(definitions, path, report) {
  for (const [index, definition] of (Array.isArray(definitions) ? definitions : [definitions]).entries()) {
    if (definition?.type !== "tactics" || !definition.factions) continue;
    const at = Array.isArray(definitions) ? `$[${index}]` : "$";
    for (const [faction, rule] of Object.entries(definition.factions)) {
      for (const [field, says] of [["hostile_to", "hostile"], ["allies", "friendly"]]) {
        for (const other of rule[field] ?? []) {
          if (!definition.factions[other]?.[field]?.includes(faction)) {
            report.look.push(`${path}: ${at}.factions.${faction}.${field}: ${faction} is ${says} to ${other}, but ${other} isn't to ${faction}; if it goes both ways, add "${faction}" to factions.${other}.${field}`);
          }
        }
      }
    }
  }
}

function convertFile(path) {
  const text = readFileSync(path, "utf8");
  if (!/monster|npc|\bdefeated\\?"|"hostile_to"|"allies"/.test(text) && !ACTOR_WORDS.test(text)) return null;
  const report = { file: path, converted: [], look: [], changes: 0 };
  const kind = extname(path);
  const module = moduleOf(path) ?? (kind === ".cs" ? /"id\\?"\s*:\s*\\?"([a-z0-9-]+)\\?"\s*,\s*\\?"kind\\?"\s*:\s*\\?"campaign/.exec(text)?.[1] ?? null : null);
  const spans = kind === ".json" ? [[0, text.length, false, 0]]
    : [...(kind === ".cs" ? csharpStrings(text) : kind === ".md" ? fences(text) : scriptStrings(text))];
  let out = "";
  let at = 0;
  for (const [start, end, esc, dollars] of spans) {
    const inside = text.slice(start, end);
    if (!/monster|npc|\bdefeated\\?"/.test(inside) && !ACTOR_WORDS.test(inside)) continue;
    report.lineAt = offset => text.slice(0, start + offset).split("\n").length;
    const converter = new Converter(new Reader(inside, esc, dollars), report, module);
    out += text.slice(at, start) + converter.run();
    at = end;
    report.changes += converter.changes;
  }
  out += text.slice(at);
  delete report.lineAt;
  if (ACTOR_WORDS.test(out)) {
    // An expression in an area means that area's people first.
    const areas = kind === ".json" ? areaSpans(out) : [];
    const words = renameWords(out, ids, module, offset => areas.findLast(area => area.start <= offset && offset < area.end)?.id,
      (offset, why) => report.look.push(`${path}:${out.slice(0, offset).split("\n").length}: ${why}`));
    out = words.text;
    report.changes += words.changes;
  }
  if (kind === ".json") {
    oneWay(JSON.parse(out), path, report);
  }
  const leftover = kind === ".json" || kind === ".md" ? DATA_NAMES : SCRIPT_NAMES;
  if (moduleOf(path) !== null) out.split("\n").forEach((line, index) => {
    if (leftover.test(line)) report.look.push(`${path}:${index + 1}: still says ${line.trim().slice(0, 140)}`);
  });
  return { report, text, out };
}

function areaSpans(text) {
  const found = [];
  const root = new Reader(text).value(new Reader(text).space(0));
  for (const node of root?.kind === "array" ? root.items : root ? [root] : []) {
    const of = key => node.members?.find(member => member.key === key)?.value.value;
    if (of("type") === "area") found.push({ start: node.start, end: node.end, id: of("id") });
  }
  return found;
}

/** What a resident's own definition gains from the actor that stood for it: its look, place, conversation and behavior. */
function additionsOf(resident) {
  const { json, area, module } = resident;
  const own = reference => typeof reference === "string" && !reference.includes(":") ? `${module}:${reference}` : reference;
  const add = { look: { sprite: own(json.sprite) }, position: { area: own(area), ...(json.pos ? { pos: json.pos } : { at: json.at }) } };
  if (json.event ?? json.scene) add.services = { talk: own(json.event ?? json.scene) };
  const behavior = {};
  for (const [key, value] of Object.entries(json)) {
    if (["id", "name", "at", "pos", "sprite", "event", "scene", "owner", "items", "tags"].includes(key)) continue;
    behavior[key] = key === "on_witness" ? own(value)
      : key === "state_sprites" ? Object.fromEntries(Object.entries(value).map(([state, sprite]) => [state, own(sprite)]))
      : key !== "schedule" ? value
      : value.map(({ event, scene, ...slot }) => ({
        ...slot,
        ...(slot.area ? { area: own(slot.area) } : {}),
        ...(slot.sprite ? { sprite: own(slot.sprite) } : {}),
        ...(event ?? scene ? { talk: own(event ?? scene) } : {}),
      }));
  }
  if (Object.keys(behavior).length > 0) add.behavior = behavior;
  if (json.owner?.startsWith("faction:")) add.faction = { id: json.owner.slice("faction:".length) };
  if (json.items) add.belongings = { pack: json.items.map(own) };
  if (json.tags) add.tags = json.tags;
  return add;
}

/** Writes `add` into the character definition `id` of a converted file; what it says already stays. */
function addTo(text, id, add, look) {
  const reader = new Reader(text);
  const root = reader.value(reader.space(0));
  const node = (root.kind === "array" ? root.items : [root]).find(item => item.members?.some(member => member.key === "id" && member.value.value === id)
    && item.members.some(member => member.key === "type" && ["character", "npc", "monster"].includes(member.value.value)));
  if (!node) return null;
  // Drawn one way in fights and another on the map: it keeps the one it had on the map.
  const drawn = node.members.find(member => member.key === "look")?.value.members?.find(member => member.key === "sprite")?.value;
  if (drawn && drawn.value !== add.look.sprite && !add.behavior?.state_sprites && !add.behavior?.schedule?.some(slot => slot.sprite)) {
    const { look: map, ...rest } = add;
    add = { ...rest, behavior: { ...rest.behavior, state_sprites: { [rest.behavior?.initial_state ?? "default"]: map.sprite } } };
  }
  const edits = [];
  const insert = (into, key, value) => {
    const last = into.members.at(-1);
    const line = /\n([ \t]*)$/.exec(text.slice(0, last.start));
    const written = `"${key}": ${compact(value, line ? line[1] : null)}`;
    edits.push([last.end, `,${line ? `\n${line[1]}` : " "}${written}`]);
  };
  for (const [key, value] of Object.entries(add)) {
    const block = node.members.find(member => member.key === key)?.value;
    if (!block) { insert(node, key, value); continue; }
    if (block.kind !== "object" || Array.isArray(value)) { look(`${id} has ${key} of its own; add ${JSON.stringify(value)} to it if it should`); continue; }
    for (const [field, held] of Object.entries(value)) {
      const there = block.members.find(member => member.key === field);
      if (there) {
        if (text.slice(there.value.start, there.value.end) !== JSON.stringify(held)) look(`${id} has ${key}.${field} of its own; the actor had ${JSON.stringify(held)}`);
      } else if (block.members.length > 0) insert(block, field, held);
      else edits.push([block.end - 1, ` "${field}": ${compact(held, null)} `]);
    }
  }
  for (const [at, more] of edits.map((edit, order) => [...edit, order]).sort((a, b) => b[0] - a[0] || b[2] - a[2])) text = text.slice(0, at) + more + text.slice(at);
  return text;
}

/** JSON on one line where it fits, and otherwise indented from `indent`. */
function compact(value, indent) {
  const line = JSON.stringify(value, null, 1).replace(/\n\s*/g, " ");
  if (indent === null || line.length + indent.length < 140 || typeof value !== "object") return line;
  const inside = `${indent}  `;
  const parts = Array.isArray(value) ? value.map(one => compact(one, inside)) : Object.entries(value).map(([key, one]) => `"${key}": ${compact(one, inside)}`);
  const [open, close] = Array.isArray(value) ? "[]" : "{}";
  return `${open}\n${parts.map(part => inside + part).join(",\n")}\n${indent}${close}`;
}

function* files(path) {
  if (!statSync(path).isDirectory()) {
    yield path;
    return;
  }
  for (const name of readdirSync(path).sort()) {
    if (name.startsWith(".") || ["node_modules", "obj", "bin", "out", "source"].includes(name)) continue;
    const inside = join(path, name);
    const found = lstatSync(inside);
    if (found.isDirectory()) yield* files(inside);
    else if (found.isFile() && [".json", ".cs", ".ts", ".js", ".mjs", ".md"].includes(extname(name))) yield inside;
  }
}

/** What a field, a type or a script's name that still means a monster or an npc looks like. */
const DATA_NAMES = /"(type|target_type)"\s*:\s*"(monster|npc)"|"(monster|npc|monsters_start)"\s*:/;
const SCRIPT_NAMES = /["'.](monsters?|npcs?)\b(?!:)|\bdefeated_monsters\b|\b(monsters?|npc)\s*:/;

const args = process.argv.slice(2);
const write = args.includes("--write");
const paths = args.filter(arg => !arg.startsWith("--"));
if (paths.length === 0) {
  console.error("Usage: node scripts/convert-characters.mjs [--write] [--json] <file or folder>...");
  process.exit(2);
}

const found = new Set();
for (const path of paths) {
  const folder = moduleFolder(path);
  if (folder !== null) found.add(folder);
  else for (const file of files(path)) if (basename(file) === "module.json") found.add(moduleFolder(file));
}
const definitions = readDefinitions(found);
const { actors, uses } = people(definitions);
const ids = new ActorIds(actors);
ids.residents = new Map(actors.filter(actor => actor.is === "resident").map(actor => [actor.actor, actor.character]));
const additions = [];
for (const area of definitions.filter(definition => definition.json.type === "area")) {
  for (const json of area.json.actors ?? []) {
    const character = ids.residents.get(`${area.module}:${area.json.id}/${json.id}`);
    if (character) additions.push({ character, add: additionsOf({ json, area: area.json.id, module: area.module }) });
  }
}

const reports = [];
/** Old definitions by the module they are in: the folder with the nearest module.json. */
const known = new Map();
const moduleOf = file => {
  const folder = moduleFolder(file);
  return folder === null ? null : basename(folder);
};
for (const path of paths) {
  for (const file of files(path)) {
    const module = extname(file) === ".json" ? moduleOf(file) : null;
    let done;
    try {
      done = convertFile(file);
    } catch (problem) {
      reports.push({ file, converted: [], look: [`${file}: ${problem.message}`], changes: 0 });
      continue;
    }
    for (const one of module ? additions.filter(one => !one.done && one.character.startsWith(`${module}:`)) : []) {
      const text = done?.out ?? readFileSync(file, "utf8");
      const id = one.character.slice(module.length + 1);
      if (!text.includes(`"${id}"`)) continue;
      done ??= { report: { file, converted: [], look: [], changes: 0 }, text, out: text };
      const added = addTo(text, id, one.add, why => done.report.look.push(`${file}: ${why}`));
      if (added === null) continue;
      one.done = true;
      done.out = added;
      done.report.changes++;
    }
    if (!done || done.report.changes === 0 && done.report.look.length === 0) continue;
    for (const { was, id } of module ? done.report.converted : []) {
      const key = `${module}:${id}`;
      const other = known.get(key);
      if (other && other.was !== was) done.report.look.push(`${file}: ${key} is both a monster (or NPC) here and an ${other.was} in ${other.file}; give one another ID`);
      known.set(key, { was, file });
    }
    if (write && done.out !== done.text) writeFileSync(file, done.out);
    reports.push(done.report);
  }
}
for (const { character, add } of additions.filter(one => !one.done)) {
  reports.push({ file: character, converted: [], look: [`${character}: its definition isn't in the folders given; add ${JSON.stringify(add)} to it`], changes: 0 });
}

if (args.includes("--json")) {
  console.log(JSON.stringify({ written: write, files: reports, actors, uses }, null, 2));
} else {
  for (const report of reports) {
    if (report.changes > 0) console.log(`${report.file}: ${report.changes} changes${report.converted.length ? `, ${report.converted.length} definitions` : ""}`);
    for (const line of report.look) console.log(`  look: ${line}`);
  }
  for (const actor of actors.filter(actor => actor.is === "ambiguous")) {
    console.log(`${actor.file}: ${actor.path}: who is ${actor.name}? ${actor.why} Suggested: ${actor.suggest.character ?? "someone of their own"}`);
  }
  const count = is => actors.filter(actor => actor.is === is).length;
  if (actors.length > 0) console.log(`${actors.length} area actors: ${count("new")} of their own, ${count("resident")} a character defined elsewhere, ${count("ambiguous")} to decide`);
  console.log(`${reports.reduce((sum, report) => sum + report.converted.length, 0)} definitions in ${reports.length} files${write ? " converted" : "; add --write to change them"}`);
}
