import assert from "node:assert/strict";
import test from "node:test";
import {
  formatAreaTransitionContext,
  formatInReachSummary,
  formatJournalSummary,
  isDisallowedCheatCommand,
  normalizeMoveDirection,
  parsePlayOutput,
  runMoveStepLoop,
} from "./pi-tales-core.ts";

test("normalizeMoveDirection handles full names and shorthand", () => {
  assert.equal(normalizeMoveDirection("north"), "north");
  assert.equal(normalizeMoveDirection("N"), "north");
  assert.equal(normalizeMoveDirection("  east "), "east");
  assert.equal(normalizeMoveDirection("around"), "around");
  assert.equal(normalizeMoveDirection("northeast"), null);
  assert.equal(normalizeMoveDirection("attack"), null);
});

test("isDisallowedCheatCommand blocks tales.* debug commands", () => {
  assert.equal(isDisallowedCheatCommand("tales.goto britain 5 2"), true);
  assert.equal(isDisallowedCheatCommand("TALES.HEAL"), true);
  assert.equal(isDisallowedCheatCommand("cmd tales.tp 1 1"), true);
  assert.equal(isDisallowedCheatCommand("read board"), false);
  assert.equal(isDisallowedCheatCommand("give baron_signet to wolfgang"), false);
});

test("runMoveStepLoop stops immediately on combat without trailing refused steps", () => {
  const executed: string[] = [];
  const responses = [
    { ok: true, output: "Play: britannia_overworld [7, 6] north\nThe party moves to [7, 6], facing north." },
    { ok: true, output: "Combat: round 1 actor=side-1-member-1\nAn Orc Band ambushes the party!" },
    { ok: true, output: "SHOULD NEVER RUN" },
  ];

  const outcome = runMoveStepLoop(["north", "west", "west", "north"], "britannia_overworld", "play", (dir) => {
    executed.push(dir);
    return responses[executed.length - 1];
  });

  assert.deepEqual(executed, ["north", "west"]);
  assert.equal(outcome.attempted, 2);
  assert.equal(outcome.completed, 2);
  assert.equal(outcome.stoppedReason, "combat_started");
  assert.equal(outcome.lastParsed?.screen, "combat");
});

test("runMoveStepLoop stops immediately on area transition", () => {
  const executed: string[] = [];
  const responses = [
    { ok: true, output: "Play: guild_hall [4, 5] south\nThe party moves to [4, 5], facing south." },
    {
      ok: true,
      output:
        "Play: town_square [5, 0] south\nArea transition: left Adventurers' Guild Hall and entered Aldervale Town Square at [5, 0].",
    },
    { ok: true, output: "SHOULD NEVER RUN" },
  ];

  const outcome = runMoveStepLoop(["south", "south", "south"], "guild_hall", "play", (dir) => {
    executed.push(dir);
    return responses[executed.length - 1];
  });

  assert.deepEqual(executed, ["south", "south"]);
  assert.equal(outcome.completed, 2);
  assert.equal(outcome.stoppedReason, "area_transition");
  assert.equal(outcome.lastParsed?.area, "town_square");
});

test("runMoveStepLoop stops immediately on refusal/wall without counting refused step as completed", () => {
  const executed: string[] = [];
  const responses = [
    { ok: true, output: "Play: town_square [6, 4] east\nThe party moves to [6, 4], facing east." },
    { ok: true, output: "Play: town_square [6, 4] south\nCan't: the way south is blocked." },
  ];

  const outcome = runMoveStepLoop(["east", "south", "south"], "town_square", "play", (dir) => {
    executed.push(dir);
    return responses[executed.length - 1];
  });

  assert.deepEqual(executed, ["east", "south"]);
  assert.equal(outcome.attempted, 2);
  assert.equal(outcome.completed, 1);
  assert.equal(outcome.stoppedReason, "refused");
});

test("runMoveStepLoop stops immediately on modal menu prompt", () => {
  const executed: string[] = [];
  const responses = [
    {
      ok: true,
      output: "Play: britannia_overworld [15, 6] north\nMenu (choose <n>): 1. Meditate | 2. Leave",
    },
  ];

  const outcome = runMoveStepLoop(["north", "north"], "britannia_overworld", "play", (dir) => {
    executed.push(dir);
    return responses[0];
  });

  assert.deepEqual(executed, ["north"]);
  assert.equal(outcome.stoppedReason, "modal_prompt");
  assert.equal(outcome.lastParsed?.hasMenu, true);
});

test("parsePlayOutput detects ended flag and formatting helpers produce concise deltas", () => {
  const parsed = parsePlayOutput("Play: guild_hall [4, 2] north [ended]\nThe adventure ends.");
  assert.equal(parsed.ended, true);
  assert.equal(parsed.area, "guild_hall");

  const inReach = formatInReachSummary({
    objects: [
      {
        id: "notice_board",
        name: "Adventurers' Notice Board",
        x: 2,
        y: 1,
        adjacent: true,
        verbs: [
          { command: "read notice_board", available: true },
          { command: "pick lock", available: false, hint: "Requires Lockpick" },
        ],
      },
      { id: "hero_logbook", name: "Hero's Logbook", x: 6, y: 1, adjacent: false, verbs: [] },
    ],
    actors: [{ id: "wolfgang", name: "Guildmaster Wolfgang", x: 4, y: 1, adjacent: true, direction: "north", talkable: true }],
  });
  assert.equal(inReach.length, 2);
  assert.match(inReach[0], /read notice_board/);
  assert.doesNotMatch(inReach[0], /hero_logbook/);
  assert.match(inReach[1], /Guildmaster Wolfgang/);

  const transition = formatAreaTransitionContext({
    terrainMap: { width: 3, height: 2, wrap: false, rows: ["###", "#@#"], legend: { "@": "Party" } },
    actors: [{ id: "otto", name: "Sheriff Otto", x: 5, y: 5, distance: 4, adjacent: false, talkable: true }],
    objects: [{ id: "town_well", name: "Aldervale Well", x: 5, y: 4, distance: 3, adjacent: false }],
  });
  assert.ok(transition.some((l) => l.includes("   012")));
  assert.ok(transition.some((l) => l.includes("01|#@#|")));
  assert.ok(transition.some((l) => l.includes("Sheriff Otto")));
  assert.ok(transition.some((l) => l.includes("Aldervale Well")));

  const journal = formatJournalSummary({
    campaign: "So You Want to Be a Hero",
    location: { name: "Guild Hall", x: 4, y: 2, facing: "north", elapsedDays: 0, elapsedSteps: 10, ended: true },
    party: [{ name: "Roland", class: "Fighter 1", tracks: ["health 60/60"] }],
    currencies: ["Silver 25"],
    hud: [{ label: "Hero Points", value: "200" }],
    activeQuests: [],
    completedQuests: [{ title: "Deed 1", steps: [{ text: "Step A", done: true }] }],
    clues: [],
  });
  assert.match(journal, /\[ENDED\]/);
  assert.match(journal, /Hero Points: 200/);
  assert.match(journal, /\[x\] Step A/);
});
