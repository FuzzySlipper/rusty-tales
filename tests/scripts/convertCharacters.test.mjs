import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const converter = resolve(dirname(fileURLToPath(import.meta.url)), "../../scripts/convert-characters.mjs");

/** Writes a module to a temporary folder, runs the converter there, and gives its --json report. */
function convert(context, files, ...options) {
  const folder = mkdtempSync(join(tmpdir(), "tales-convert-"));
  context.after(() => rmSync(folder, { recursive: true, force: true }));
  mkdirSync(join(folder, "town"));
  writeFileSync(join(folder, "town/module.json"), JSON.stringify({ format: 1, id: "town", kind: "campaign", version: "0.1.0" }));
  for (const [name, json] of Object.entries(files)) writeFileSync(join(folder, "town", name), JSON.stringify(json, null, 2));
  const report = JSON.parse(execFileSync("node", [converter, "--json", ...options, join(folder, "town")], { encoding: "utf8" }));
  return { report, read: name => JSON.parse(readFileSync(join(folder, "town", name), "utf8")) };
}

const actor = (id, name, scene) => ({ id, name, at: [0, 0], sprite: "art:someone", ...(scene ? { scene } : {}) });

const TOWN = {
  "npcs.json": [
    { type: "npc", id: "iolo", character: { name: "Iolo" } },
    { type: "npc", id: "sentri", character: { name: "Sentri" } },
    { type: "npc", id: "julia", character: { name: "Julia" } },
    { type: "npc", id: "smith", character: { name: "Zorn" } },
    { type: "monster", id: "thug", name: "Thug" },
  ],
  "events.json": [
    { type: "scene", id: "talk_iolo", start: "a", nodes: { a: { ask: { keywords: { join: { event: "join_iolo" }, dismiss: { event: "dismiss_iolo" } } } } } },
    { type: "event", id: "join_iolo", kind: "join", npc: "town:iolo", next: "joined" },
    { type: "event", id: "dismiss_iolo", kind: "dismiss", npc: "town:iolo" },
    { type: "event", id: "joined", kind: "text", text: "town:julia", next: "talk_iolo" },
    { type: "event", id: "join_sentri", kind: "join", npc: "sentri" },
    { type: "event", id: "hire", kind: "join", npc: "julia" },
    { type: "event", id: "halt", kind: "text", text: "Halt." },
  ],
  "areas.json": [
    {
      type: "area", id: "square", name: "Square",
      actors: [
        actor("bard", "Iolo", "talk_iolo"), actor("guard_1", "Guard", "halt"), actor("guard_2", "Guard", "halt"),
        actor("sentri_1", "Sentri", "join_sentri"), actor("sentri_2", "Sentri", "join_sentri"),
        actor("broker", "Broker", "hire"), actor("zorn", "Zorn", "halt"), actor("thug", "Thug", "halt"),
      ],
    },
  ],
  "fights.json": [{ type: "encounter", id: "brawl", members: [{ monster: "rules:orc", count: 2 }, { monster: "town:thug", count: 1 }] }],
  "town.json": [{ type: "campaign", id: "town", name: "Town", starting_party: ["town:smith"] }],
};

test("an actor whose conversation has a character join is that resident, before and after converting", context => {
  for (const options of [[], ["--write"]]) {
    const { report, read } = convert(context, TOWN, ...options);
    const bard = report.actors.find(found => found.actor === "town:square/bard");
    assert.equal(bard.is, "resident");
    assert.equal(bard.character, "town:iolo");
    assert.equal(bard.path, "$[0].actors[0]");
    assert.match(bard.file, /areas\.json$/);
    assert.deepEqual(bard.via, ["town:talk_iolo", "town:join_iolo"]);
    assert.equal(read("npcs.json")[0].type, options.length > 0 ? "character" : "npc");
  }
});

test("two guards of one name are two people", context => {
  const { report } = convert(context, TOWN);
  const guards = report.actors.filter(found => found.name === "Guard");
  assert.deepEqual(guards.map(guard => [guard.actor, guard.is]), [["town:square/guard_1", "new"], ["town:square/guard_2", "new"]]);
});

test("what it can't be sure of it leaves to decide, with a suggestion", context => {
  const { report } = convert(context, TOWN);
  const of = id => report.actors.find(found => found.actor === `town:square/${id}`);
  // One person in two places.
  assert.deepEqual([of("sentri_1").is, of("sentri_1").suggest], ["ambiguous", { is: "resident", character: "town:sentri" }]);
  assert.match(of("sentri_1").why, /town:square\/sentri_2/);
  // Someone who has another person join.
  assert.deepEqual([of("broker").is, of("broker").suggest], ["ambiguous", { is: "new" }]);
  assert.equal(of("broker").candidates[0].character, "town:julia");
  // The same name and nothing else.
  assert.deepEqual([of("zorn").is, of("zorn").suggest], ["ambiguous", { is: "new" }]);
  assert.deepEqual(of("zorn").candidates, [{ character: "town:smith" }]);
  // The name of a kind of creature, which stands for nobody in particular.
  assert.equal(of("thug").is, "new");
});

test("a place that makes new characters is told from one that means the resident", context => {
  const { report } = convert(context, TOWN);
  const uses = report.uses.map(use => [use.path, use.character, use.means]);
  assert.deepEqual(uses, [
    ["$[1].npc", "town:iolo", "resident"],
    ["$[2].npc", "town:iolo", "resident"],
    ["$[4].npc", "town:sentri", "resident"],
    ["$[5].npc", "town:julia", "resident"],
    ["$[0].members[0].monster", "rules:orc", "new"],
    ["$[0].members[1].monster", "town:thug", "new"],
    ["$[0].starting_party[0]", "town:smith", "resident"],
  ]);
});

test("factions that are hostile in one direction only are listed", context => {
  const { report } = convert(context, {
    "tactics.json": [{ type: "tactics", id: "yard", factions: { goblins: { hostile_to: ["party", "wolves"] }, wolves: { hostile_to: ["goblins"] } } }],
  });
  const look = report.files.flatMap(file => file.look);
  assert.equal(look.length, 1);
  assert.match(look[0], /\$\[0\]\.factions\.goblins\.hostile_to: goblins is hostile to party/);
});

const MARKET = {
  "people.json": [{ type: "npc", id: "iolo", character: { name: "Iolo" } }],
  "events.json": [
    { type: "scene", id: "talk_iolo", start: "a", nodes: { a: { ask: { keywords: { join: { event: "join_iolo" } } } } } },
    { type: "event", id: "join_iolo", kind: "join", npc: "iolo" },
    { type: "event", id: "halt", kind: "text", text: "Halt.", when: "actor_present('guard') and actor_state('guard', 'mood') == 'calm'" },
    { type: "event", id: "send", kind: "move_actor", actor: "guard", area: "market", at: [3, 1] },
    { type: "event", id: "park", kind: "move_actor", actor: "guard" },
    { type: "event", id: "calm", kind: "set_actor_state", actor: "guard", key: "mood", value: "'calm'" },
    { type: "event", id: "theft", kind: "observe", fault: "theft", owner: "actor:guard", actor: "guard" },
    { type: "event", id: "wake", kind: "operations", operations: [{ op: "set_actor_state", actor: "guard", state: "awake", add_tag: "alert" }] },
  ],
  "market.json": [{
    type: "area", id: "market", name: "Market",
    actors: [
      { id: "guard", name: "Guard", at: [1, 1], sprite: "art:guard", event: "halt", movement: "patrol", waypoints: [[1, 1], [2, 1]], owner: "faction:watch", schedule: [{ when: "true", scene: "talk_iolo" }] },
      { id: "bard", name: "Iolo", at: [2, 2], sprite: "art:bard", scene: "talk_iolo", movement: "wander", radius: 1 },
    ],
  }],
};

test("an area's actors become its characters, and a resident gets the place and manner of the actor that stood for it", context => {
  const { read } = convert(context, MARKET, "--write");
  assert.deepEqual(read("market.json")[0].characters, [{
    id: "guard", name: "Guard", position: { at: [1, 1] }, look: { sprite: "art:guard" }, services: { talk: "halt" },
    behavior: { movement: "patrol", waypoints: [[1, 1], [2, 1]], schedule: [{ when: "true", talk: "talk_iolo" }] }, faction: { id: "watch" },
  }]);
  assert.equal(read("market.json")[0].actors, undefined);
  const iolo = read("people.json")[0];
  assert.equal(iolo.type, "character");
  assert.deepEqual(iolo.position, { area: "town:market", at: [2, 2] });
  assert.deepEqual([iolo.look, iolo.services, iolo.behavior], [{ sprite: "art:bard" }, { talk: "town:talk_iolo" }, { movement: "wander", radius: 1 }]);
});

test("what named an actor names the character", context => {
  const events = Object.fromEntries(convert(context, MARKET, "--write").read("events.json").map(event => [event.id, event]));
  const guard = "town.market.guard";
  assert.equal(events.halt.when, `character_present('${guard}') and memory('${guard}', 'mood') == 'calm'`);
  assert.deepEqual(events.send, { type: "event", id: "send", kind: "set_position", character: guard, position: { area: "market", at: [3, 1] } });
  assert.deepEqual(events.park, { type: "event", id: "park", kind: "set_position", character: guard, position: {} });
  assert.deepEqual(events.calm, { type: "event", id: "calm", kind: "set_memory", who: guard, key: "mood", value: "'calm'" });
  assert.deepEqual([events.theft.owner, events.theft.subject, events.theft.actor], [`character:${guard}`, guard, undefined]);
  assert.deepEqual(events.wake.operations, [
    { op: "set_behavior", character: guard, state: "awake" },
    { op: "set_character_tag", character: guard, add_tag: "alert" },
  ]);
});
