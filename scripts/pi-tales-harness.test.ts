import assert from "node:assert/strict";
import test from "node:test";
import {
  DEFAULT_DELEGATE_STOP_ON,
  PRUNED_OBSERVE_STUB,
  applyPlanAction,
  buildDelegateTaskPrompt,
  buildStateFingerprint,
  classifyWakeAction,
  detectSemanticBoundary,
  evaluateDelegateGuard,
  extractLowestPartyHpPct,
  formatAreaTransitionContext,
  formatDelegateReport,
  formatInReachSummary,
  formatJournalSummary,
  formatPinnedLiveState,
  formatPlanInline,
  formatPlanSummary,
  formatWakePrompt,
  injectPinnedStateIntoMessages,
  isDisallowedCheatCommand,
  normalizeMoveDirection,
  parsePlayOutput,
  planFogSafePath,
  planStaleObservePrunes,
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

test("planStaleObservePrunes shrinks older large observe/journal results while keeping latest and errors", () => {
  const big = "x".repeat(600);
  const tiny = "small";
  const entries = [
    { sourceEntry: { id: "e1" }, messages: [{ role: "toolResult", toolName: "tales_observe", content: [{ type: "text", text: big }] }] },
    { sourceEntry: { id: "e2" }, messages: [{ role: "toolResult", toolName: "tales_observe", isError: true, content: [{ type: "text", text: big }] }] },
    { sourceEntry: { id: "e3" }, messages: [{ role: "toolResult", toolName: "tales_observe", content: [{ type: "text", text: tiny }] }] },
    { sourceEntry: { id: "e4" }, messages: [{ role: "toolResult", toolName: "tales_observe", content: [{ type: "text", text: big }] }] },
    { sourceEntry: { id: "e5" }, messages: [{ role: "toolResult", toolName: "tales_journal", content: [{ type: "text", text: big }] }] },
    { sourceEntry: { id: "e6" }, messages: [{ role: "toolResult", toolName: "tales_journal", content: [{ type: "text", text: big }] }] },
    { sourceEntry: { id: "e7" }, messages: [{ role: "toolResult", toolName: "tales_play", content: [{ type: "text", text: big }] }] },
  ];

  const edits = planStaleObservePrunes(entries, 1);
  assert.deepEqual(
    edits.map((e) => e.targetId),
    ["e1", "e5"],
  );
  assert.ok(edits[0].replacement.content[0].text.includes(PRUNED_OBSERVE_STUB));

  // Already-pruned entries are not emitted again.
  const entriesAfter = [
    { sourceEntry: { id: "e1" }, messages: [{ role: "toolResult", toolName: "tales_observe", content: edits[0].replacement.content }] },
    entries[3],
  ];
  assert.equal(planStaleObservePrunes(entriesAfter, 1).length, 0);
});

test("injectPinnedStateIntoMessages leaves prefix untouched and appends transient state to last message", () => {
  const original = [
    { role: "user", content: "Start game" },
    { role: "assistant", content: [{ type: "text", text: "Checking state" }] },
    { role: "toolResult", toolName: "tales_play", content: [{ type: "text", text: "Play: britain [5, 2] north" }] },
  ];
  const pinned = "[LIVE GAME STATE — authoritative current snapshot]\nScreen: play\n[/LIVE GAME STATE]";
  const out = injectPinnedStateIntoMessages(original, pinned);

  assert.equal(out.length, 3);
  assert.strictEqual(out[0], original[0]);
  assert.strictEqual(out[1], original[1]);
  assert.notStrictEqual(out[2], original[2]);
  assert.equal((original[2].content as any[]).length, 1);
  assert.equal((out[2].content as any[]).length, 2);
  assert.match((out[2].content as any[])[1].text, /LIVE GAME STATE/);
});

test("detectSemanticBoundary catches combat victory, quest progress, and area transitions", () => {
  const inCombat = buildStateFingerprint({ screen: "combat", position: { area: "britannia-cover:britannia_overworld" } });
  const afterCombat = buildStateFingerprint({ screen: "play", position: { area: "britannia-cover:britannia_overworld" } });
  assert.equal(detectSemanticBoundary(inCombat, afterCombat)?.kind, "combat_victory");

  const beforeQuest = buildStateFingerprint(
    { screen: "play", position: { area: "britannia-cover:yew" } },
    { activeQuests: [{ steps: [{ done: true }, { done: false }] }], completedQuests: [] },
  );
  const afterQuest = buildStateFingerprint(
    { screen: "play", position: { area: "britannia-cover:yew" } },
    { activeQuests: [{ steps: [{ done: true }, { done: true }] }], completedQuests: [] },
  );
  assert.equal(detectSemanticBoundary(beforeQuest, afterQuest)?.kind, "quest_progress");

  const inTown = buildStateFingerprint({ screen: "play", position: { area: "britannia-cover:yew" } });
  const inWorld = buildStateFingerprint({ screen: "play", position: { area: "britannia-cover:britannia_overworld" } });
  assert.equal(detectSemanticBoundary(inTown, inWorld)?.kind, "area_transition");
  assert.equal(detectSemanticBoundary(inWorld, inWorld), null);
});

test("formatPinnedLiveState formats both exploration maps and live combat members/actions", () => {
  const playPinned = formatPinnedLiveState(
    {
      screen: "play",
      position: { name: "Guild Hall", x: 4, y: 4, facing: "north" },
      terrainMap: { width: 3, height: 2, wrap: false, rows: ["###", "#@#"], legend: { "@": "Party" } },
      objects: [{ id: "board", name: "Notice Board", x: 2, y: 1, distance: 5, adjacent: false, verbs: [] }],
    },
    {
      location: { elapsedSteps: 4, ended: false },
      party: [{ name: "Roland", class: "Fighter 1", tracks: ["health 60/60"] }],
      currencies: ["Silver 25"],
      hud: [{ label: "Hero Points", value: "10" }],
      activeQuests: [{ title: "Deed 1", steps: [{ text: "Read board", done: false }] }],
    },
  );
  assert.ok(playPinned);
  assert.match(playPinned!, /LIVE GAME STATE/);
  assert.match(playPinned!, /   012/);
  assert.match(playPinned!, /Notice Board/);
  assert.match(playPinned!, /next: Read board/);

  const combatPinned = formatPinnedLiveState({
    screen: "combat",
    fight: {
      encounter: "Orc Band",
      round: 2,
      phase: "active",
      activeActorId: "side-1-member-1",
      track: "HP",
      members: [
        { id: "side-1-member-1", name: "Stranger", side: 1, acting: true, value: 40, max: 42, position: { x: 1, y: 2 } },
        { id: "side-2-member-1", name: "Orc 1", side: 2, acting: false, value: 12, max: 14, position: { x: 2, y: 2 } },
      ],
      decision: {
        actorId: "side-1-member-1",
        actions: [{ name: "Weapon Attack", targets: ["side-2-member-1"] }],
      },
    },
  });
  assert.ok(combatPinned);
  assert.match(combatPinned!, /Combat \(Orc Band\): round 2/);
  assert.match(combatPinned!, /\*Stranger\(side-1-member-1/);
  assert.match(combatPinned!, /Orc 1\(side-2-member-1/);
  assert.match(combatPinned!, /Weapon Attack->\[side-2-member-1\]/);
});

test("applyPlanAction manages goal/steps, auto-advances on done, and pins into live state", () => {
  const s1 = applyPlanAction(null, {
    op: "set",
    goal: "Buy everyone staffs in Britain",
    steps: ["Walk to Britain", "Visit weapon shop", "Equip staffs"],
  });
  assert.equal(s1.error, undefined);
  assert.equal(s1.state?.steps[0].status, "in_progress");
  assert.equal(s1.state?.steps[1].status, "pending");

  const s2 = applyPlanAction(s1.state, { op: "update", index: 1, status: "done", note: "Arrived at gate" });
  assert.equal(s2.state?.steps[0].status, "done");
  assert.equal(s2.state?.steps[1].status, "in_progress");

  const s3 = applyPlanAction(s2.state, { op: "add", steps: ["Sell old daggers"] });
  assert.equal(s3.state?.steps.length, 4);
  assert.match(formatPlanSummary(s3.state), /1\. \[x\] Walk to Britain — Arrived at gate/);
  assert.match(formatPlanInline(s3.state)!, /Active Plan: Buy everyone staffs in Britain/);

  const pinned = formatPinnedLiveState({ screen: "play", position: { name: "Britain", x: 5, y: 5, facing: "north" } }, null, s3.state);
  assert.match(pinned!, /Active Plan: Buy everyone staffs in Britain/);

  const cleared = applyPlanAction(s3.state, { op: "clear" });
  assert.equal(cleared.state, null);
});

test("runMoveStepLoop aborts cleanly on human_interrupt before next step", () => {
  const executed: string[] = [];
  let interrupted = false;
  const outcome = runMoveStepLoop(
    ["east", "east", "east", "east"],
    "town_square",
    "play",
    (dir) => {
      executed.push(dir);
      if (executed.length === 2) interrupted = true;
      return { ok: true, output: `Play: town_square [${executed.length}, 4] east` };
    },
    () => interrupted,
  );
  assert.deepEqual(executed, ["east", "east"]);
  assert.equal(outcome.completed, 2);
  assert.equal(outcome.stoppedReason, "human_interrupt");
});

test("classifyWakeAction and formatWakePrompt route chat interrupts vs idle wakes cleanly", () => {
  // Own chat echo is ignored.
  assert.equal(classifyWakeAction({ kind: "chat", actor: "sherpa", summary: "sherpa: On it!" }, "sherpa", false), "ignore");
  // Human chat while idle starts a prompt; while busy steers mid-run.
  assert.equal(classifyWakeAction({ kind: "chat", actor: "Host", summary: "Host: Go to Yew" }, "sherpa", false), "prompt");
  assert.equal(classifyWakeAction({ kind: "chat", actor: "Host", summary: "Host: Wait stop!" }, "sherpa", true), "steer");
  // Non-chat turns while busy are ignored; while idle start a prompt.
  assert.equal(classifyWakeAction({ kind: "combat", seat: "sherpa", actor: "side-1-member-2" }, "sherpa", true), "ignore");
  assert.equal(classifyWakeAction({ kind: "combat", seat: "sherpa", actor: "side-1-member-2" }, "sherpa", false), "prompt");
  assert.equal(classifyWakeAction({ kind: "ended" }, "sherpa", false), "ignore");

  const interruptMsg = formatWakePrompt({ kind: "chat", actor: "Host", summary: "Host: Hold on!" }, "sherpa", true);
  assert.match(interruptMsg, /HUMAN CHAT INTERRUPT/);
  assert.match(interruptMsg, /tales_plan/);
  assert.match(interruptMsg, /tales_say/);
});

test("planFogSafePath routes around walls and actors while refusing unrevealed fog, blocked, and hazard tiles", () => {
  const map = {
    width: 7,
    height: 5,
    wrap: false,
    party: { x: 1, y: 1, facing: "east" },
    rows: [
      "#######",
      "#@.#.  ",
      "#..#~.#",
      "#.....#",
      "#######",
    ],
    legend: {
      "@": "Party at [1, 1] facing east",
      "#": "Stone Wall (blocked)",
      ".": "Floor",
      "~": "Poison Swamp",
    },
  };

  // Shortest path around wall at [3,1] and swamp at [4,2] -> goes south around [3,3],[4,3],[5,3],[5,2] to [4,1]
  // Wait: [4,1] is '.', [5,1] is ' ' (unrevealed!). Let's check reachability to [5,2]:
  // [1,1] -> [1,2] -> [1,3] -> [2,3] -> [3,3] -> [4,3] -> [5,3] -> [5,2] (7 steps)
  // vs [1,1] -> [2,1] -> [2,2] -> [2,3] -> [3,3] -> [4,3] -> [5,3] -> [5,2] (7 steps)
  const okPath = planFogSafePath(map, [], 5, 2);
  assert.equal(okPath.ok, true);
  assert.equal(okPath.distance, 7);
  assert.deepEqual(okPath.targetReached, { x: 5, y: 2 });

  // Unrevealed fog tile at [5, 1] MUST be refused (zero cheating!).
  const fogFail = planFogSafePath(map, [], 5, 1);
  assert.equal(fogFail.ok, false);
  assert.equal(fogFail.reason, "unrevealed");

  // Unrevealed fog tile at [5, 1] MUST ALSO be refused even with adjacent: true.
  const fogAdjFail = planFogSafePath(map, [], 5, 1, { adjacent: true });
  assert.equal(fogAdjFail.ok, false);
  assert.equal(fogAdjFail.reason, "unrevealed");

  // Blocked wall tile at [3, 1] refused unless adjacent: true.
  const wallFail = planFogSafePath(map, [], 3, 1);
  assert.equal(wallFail.ok, false);
  assert.equal(wallFail.reason, "blocked");

  const wallAdj = planFogSafePath(map, [], 3, 1, { adjacent: true });
  assert.equal(wallAdj.ok, true);
  assert.deepEqual(wallAdj.directions, ["east"]);
  assert.deepEqual(wallAdj.targetReached, { x: 2, y: 1 });

  // Hazard swamp tile at [4, 2] refused by default, allowed with allowHazards: true.
  const hazardFail = planFogSafePath(map, [], 4, 2);
  assert.equal(hazardFail.ok, false);
  assert.equal(hazardFail.reason, "hazard");

  const hazardOk = planFogSafePath(map, [], 4, 2, { allowHazards: true });
  assert.equal(hazardOk.ok, true);
  assert.deepEqual(hazardOk.targetReached, { x: 4, y: 2 });

  // Actor at [3, 3] blocks the corridor unless routing through swamp (allowed) or stopping adjacent to actor.
  const actors = [{ id: "guard", name: "Town Guard", x: 3, y: 3 }];
  const blockedByActor = planFogSafePath(map, actors, 5, 2);
  assert.equal(blockedByActor.ok, false);
  assert.equal(blockedByActor.reason, "unreachable");

  const occupiedFail = planFogSafePath(map, actors, 3, 3);
  assert.equal(occupiedFail.ok, false);
  assert.equal(occupiedFail.reason, "occupied");

  const walkBesideActor = planFogSafePath(map, actors, 3, 3, { adjacent: true });
  assert.equal(walkBesideActor.ok, true);
  assert.equal(walkBesideActor.distance, 3);
  assert.deepEqual(walkBesideActor.targetReached, { x: 2, y: 3 });

  // Out-of-bounds target on non-wrapping map is refused.
  const oob = planFogSafePath(map, [], 99, 1);
  assert.equal(oob.ok, false);
  assert.equal(oob.reason, "out_of_bounds");
});

test("planFogSafePath supports wrap-around toroidal grids", () => {
  const wrapMap = {
    width: 5,
    height: 3,
    wrap: true,
    party: { x: 0, y: 1 },
    rows: [
      ".....",
      "@###.",
      ".....",
    ],
    legend: { "@": "Party", "#": "Mountain (blocked)", ".": "Plains" },
  };
  // Shortest path from [0, 1] to [4, 1] wraps west in 1 step!
  const res = planFogSafePath(wrapMap, [], 4, 1);
  assert.equal(res.ok, true);
  assert.deepEqual(res.directions, ["west"]);
  assert.deepEqual(res.targetReached, { x: 4, y: 1 });
});

test("runMoveStepLoop stops immediately on hazard_damage when stopOnHazard is enabled", () => {
  const executed: string[] = [];
  const outcome = runMoveStepLoop(
    ["east", "east", "east"],
    "dungeon",
    "play",
    (dir) => {
      executed.push(dir);
      if (executed.length === 1) {
        return { ok: true, output: "Play: dungeon [2, 1] east\nStranger takes 6 damage from a floor spike trap!" };
      }
      return { ok: true, output: "SHOULD NOT RUN" };
    },
    undefined,
    { stopOnHazard: true },
  );
  assert.deepEqual(executed, ["east"]);
  assert.equal(outcome.stoppedReason, "hazard_damage");
  assert.equal(outcome.lastParsed?.hazardDamage, true);
});

test("extractLowestPartyHpPct and evaluateDelegateGuard enforce hard escalation thresholds", () => {
  const obsLowHp = {
    screen: "play",
    position: { area: "britannia-cover:britain", x: 5, y: 5 },
    journal: {
      party: [
        { name: "Stranger", tracks: ["HP 40/40", "MP 10/10"] },
        { name: "Iolo", tracks: ["HP 10/30"] },
      ],
    },
  };
  const hp = extractLowestPartyHpPct(obsLowHp);
  assert.equal(hp?.memberName, "Iolo");
  assert.equal(hp?.lowestPct, 33);

  const stopSet = new Set<string>(DEFAULT_DELEGATE_STOP_ON);
  const base = {
    stepsExecuted: 3,
    maxSteps: 15,
    consecutiveRefusals: 0,
    maxConsecutiveRefusals: 3,
    stopOn: stopSet,
    lowHpPct: 40,
    obs: obsLowHp,
    initialArea: "britain",
    interrupted: false,
    lastHazardDamage: false,
  };

  // Low HP triggers escalation.
  const lowHpGuard = evaluateDelegateGuard(base);
  assert.equal(lowHpGuard.triggered, true);
  assert.equal(lowHpGuard.reason, "low_hp");

  // Healthy party in NPC dialogue triggers npc_dialogue.
  const healthyObs = {
    screen: "play",
    position: { area: "britannia-cover:britain", x: 5, y: 5 },
    ask: { speaker: "Lord British", topics: ["name", "job", "health"] },
    journal: { party: [{ name: "Stranger", tracks: ["HP 40/40"] }] },
  };
  const dlgGuard = evaluateDelegateGuard({ ...base, obs: healthyObs });
  assert.equal(dlgGuard.triggered, true);
  assert.equal(dlgGuard.reason, "npc_dialogue");

  // Area transition triggers area_transition.
  const movedAreaObs = {
    screen: "play",
    position: { area: "britannia-cover:britannia_overworld", x: 10, y: 10 },
    journal: { party: [{ name: "Stranger", tracks: ["HP 40/40"] }] },
  };
  const areaGuard = evaluateDelegateGuard({ ...base, obs: movedAreaObs });
  assert.equal(areaGuard.triggered, true);
  assert.equal(areaGuard.reason, "area_transition");

  // Combat triggers combat unless omitted from stopOn.
  const combatObs = {
    screen: "combat",
    fight: {
      encounter: "Orc Band",
      members: [{ id: "side-1-member-1", name: "Stranger", side: 1, value: 38, max: 40 }],
    },
  };
  assert.equal(evaluateDelegateGuard({ ...base, obs: combatObs }).reason, "combat");
  const combatAllowed = new Set([...DEFAULT_DELEGATE_STOP_ON].filter((s) => s !== "combat"));
  assert.equal(evaluateDelegateGuard({ ...base, stopOn: combatAllowed, obs: combatObs }).triggered, false);

  // Step limit & human interrupt always enforce.
  assert.equal(evaluateDelegateGuard({ ...base, obs: { screen: "play", position: { area: "britain" } }, stepsExecuted: 15 }).reason, "step_limit");
  assert.equal(evaluateDelegateGuard({ ...base, obs: { screen: "play", position: { area: "britain" } }, interrupted: true }).reason, "human_interrupt");

  // Prompt & report formatters stay concise and readable.
  const prompt = buildDelegateTaskPrompt("Explore north corridor", 12, ["combat", "npc_dialogue"], 40);
  assert.match(prompt, /Explore north corridor/);
  assert.match(prompt, /delegate_finish/);

  const report = formatDelegateReport({
    status: "escalated",
    reason: "npc_dialogue",
    summary: "Met Lord British at throne.",
    stepsExecuted: 4,
    maxSteps: 12,
    commands: ["north", "north", "talk british"],
    finalScreen: "play",
    finalArea: "britain",
    finalPos: { x: 8, y: 3 },
    lowestHp: { memberName: "Stranger", current: 40, max: 40, lowestPct: 100 },
    guardTriggered: true,
  });
  assert.match(report, /status=escalated \| reason=npc_dialogue \| steps=4\/12 \(harness guard\)/);
  assert.match(report, /britain \[8, 3\]/);
});
