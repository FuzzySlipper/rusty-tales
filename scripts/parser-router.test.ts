import assert from "node:assert/strict";
import test from "node:test";
import {
  buildParserChatMessages,
  formatHumanPlayerView,
  formatParserRoomContext,
  parseRouterOutput,
} from "./parser-router-core.ts";

test("formatParserRoomContext renders adjacent verbs, floor items, packs, and exits", () => {
  const obs = {
    screen: "play",
    position: { area: "fire-house:house", name: "The Widow's House", x: 4, y: 7, facing: "north" },
    terrainMap: {
      originX: 0,
      originY: 0,
      rows: [
        "########",
        "#......#",
        "#......#",
        "#......#",
        "#......#",
        "#......#",
        "#......#",
        "#......#",
        "########",
      ],
      legend: { "#": "Wall", ".": "Floor" },
    },
    party: [
      {
        name: "Alden",
        tracks: [{ id: "fire-rules:hp", name: "HP", current: 20, max: 20 }],
        equipment: [{ id: "fire-rules:cloak", name: "Damp Cloak" }],
      },
    ],
    packs: {
      shared: true,
      columns: 6,
      cells: [{ id: "fire-rules:water_flask", name: "Water Flask", usable: true, kind: "consumable" }],
    },
    floorItems: [{ x: 3, y: 7, itemId: "fire-rules:firebreak_axe", name: "Firebreak Axe", count: 1, atParty: false }],
    objects: [
      {
        id: "door_bottom_west",
        name: "Bottom Door (West Side)",
        x: 4,
        y: 6,
        distance: 1,
        adjacent: true,
        direction: "north",
        verbs: [
          { verb: "close", command: "close door_bottom_west", available: true, hint: null },
          {
            verb: "freeze",
            command: "freeze <item> on door_bottom_west",
            available: false,
            hint: "Requires item (frost_wand)",
          },
        ],
      },
      { id: "wardrobe", name: "Bedroom Wardrobe", x: 6, y: 5, distance: 4, adjacent: false, bearing: "north", verbs: [] },
    ],
  };

  const ctx = formatParserRoomContext(obs);
  assert.match(ctx, /SCREEN: play \| AREA: The Widow's House \(house\) \| POS: \[4,7\] facing north/);
  assert.match(ctx, /ADJACENT_TILES: north=floor, south=blocked\(wall\)/);
  assert.match(ctx, /PACK_SHARED: A1:water_flask:"Water Flask"\(usable,consumable\)/);
  assert.match(ctx, /FLOOR_ITEMS: firebreak_axe:"Firebreak Axe"\(1 step west\)/);
  assert.match(ctx, /close\("close door_bottom_west"\)\[ok\]/);
  assert.match(ctx, /freeze\("freeze <item> on door_bottom_west"\)\[UNAVAILABLE: Requires item \(frost_wand\)\]/);
  assert.match(ctx, /OBJECTS_NEARBY: wardrobe:"Bedroom Wardrobe"/);

  const human = formatHumanPlayerView(obs);
  assert.doesNotMatch(human, /door_bottom_west/);
  assert.doesNotMatch(human, /firebreak_axe/);
  assert.match(human, /Bottom Door \(West Side\)/);
  assert.match(human, /Firebreak Axe/);
});

test("parseRouterOutput validates all 3 router schemas and strips think/fences", () => {
  const cmd = parseRouterOutput('<think>hmm</think>\n```json\n{"kind":"command","cmds":["west","take firebreak_axe"]}\n```');
  assert.equal(cmd.ok, true);
  if (cmd.ok) assert.deepEqual(cmd.value, { kind: "command", cmds: ["west", "take firebreak_axe"] });

  const clr = parseRouterOutput('{"kind":"clarify","msg":"You need a frost_wand to freeze that door."}');
  assert.equal(clr.ok, true);
  if (clr.ok) assert.equal(clr.value.kind, "clarify");

  const unm = parseRouterOutput(
    '{"kind":"unmapped_intent","verb":"CHOP","item":"firebreak_axe","target":"wardrobe","reason":"no chop verb"}',
  );
  assert.equal(unm.ok, true);
  if (unm.ok && unm.value.kind === "unmapped_intent") {
    assert.equal(unm.value.verb, "chop");
    assert.equal(unm.value.item, "firebreak_axe");
    assert.equal(unm.value.target, "wardrobe");
  }

  const bad = parseRouterOutput('{"kind":"command","cmds":[]}');
  assert.equal(bad.ok, false);
});

test("buildParserChatMessages creates identical 3-turn SFT messages", () => {
  const msgs = buildParserChatMessages("[ROOM STATE]\nSCREEN: play\n[/ROOM STATE]", "shut the door", {
    kind: "command",
    cmds: ["close door_bottom_west"],
  });
  assert.equal(msgs.length, 3);
  assert.equal(msgs[0].role, "system");
  assert.equal(msgs[1].role, "user");
  assert.equal(msgs[2].role, "assistant");
  assert.equal(msgs[2].content, '{"kind":"command","cmds":["close door_bottom_west"]}');
});

test("formatParserRoomContext groups stacked pack cells so items past slot 14 stay visible to Sir", () => {
  const cells: any[] = [];
  for (let i = 0; i < 16; i++) {
    cells.push({ id: "ultima-base-rules:sulfurous_ash", name: "Sulfurous Ash", kind: "reagent", usable: false });
  }
  cells.push({ id: "ultima-base-rules:flour", name: "Sack of Flour", kind: "trinket", usable: false });
  cells.push({ id: "ultima-base-rules:flint", name: "Flint and Steel", kind: "trinket", usable: false });

  const ctx = formatParserRoomContext({
    screen: "play",
    position: { area: "u4-bench:moonglow", name: "Moonglow", x: 3, y: 3, facing: "south" },
    packs: { shared: true, columns: 8, cells },
  });
  assert.match(ctx, /PACK_SHARED: A1:sulfurous_ash:"Sulfurous Ash"x16\(reagent\), A3:flour:"Sack of Flour"\(trinket\), B3:flint:"Flint and Steel"\(trinket\)/);
});
