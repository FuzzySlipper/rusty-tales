import assert from "node:assert/strict";
import test from "node:test";
import { formatParserRoomContext } from "./parser-router-core.ts";
import {
  DEFAULT_DELEGATE_STOP_ON,
  PRUNED_OBSERVE_STUB,
  TRACE_SCHEMA_VERSION,
  type SessionRecorderEntry,
  type TraceRecord,
  annotatePinnedStateHpPct,
  applyPlanAction,
  augmentHealthyLowMaxHpPinnedState,
  buildDelegateDataset,
  buildDelegateTaskPrompt,
  buildPorterCombatCandidates,
  buildPorterModeCriteria,
  buildPorterOpenAiMessages,
  buildPorterPlayCandidates,
  parsePorterOpenAiResponse,
  buildStateFingerprint,
  classifyWakeAction,
  compactFightObservation,
  compactPacksObservation,
  compactShopSlice,
  computeEvalMetrics,
  computeRelativeBearing,
  detectMovementOscillation,
  detectSemanticBoundary,
  detectThinkingSpiral,
  evaluateDelegateGuard,
  exportTraceToSftExamples,
  extractLowestPartyHpPct,
  extractTalesExecError,
  formatAreaTransitionContext,
  formatBenchmarkTable,
  formatDelegateReport,
  formatExecCatchStderr,
  formatInReachSummary,
  formatJournalSummary,
  formatPinnedLiveState,
  formatPlanInline,
  formatPorterCombatHandoff,
  formatPlanSummary,
  formatWakePrompt,
  getCombatActRedirectHint,
  inferSyntheticEscalationFromPinnedState,
  injectPinnedStateIntoMessages,
  isDisallowedCheatCommand,
  isMovementOnlyCommand,
  isWallBumpText,
  normalizeMoveDirection,
  parsePlayOutput,
  planFogSafePath,
  planStaleObservePrunes,
  resolvePinMode,
  runMoveStepLoop,
  shouldTriggerSirFallback,
  validateSirRewrite,
  validateTraceRecord,
  verifyTraceSessionAlignment,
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

test("validateTraceRecord and verifyTraceSessionAlignment check schema and 1:1 seq alignment", () => {
  const trace: TraceRecord[] = [
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_header",
      ts: "2026-12-12T15:00:00Z",
      sessionId: "sess-1",
      sessionLogPath: "/tmp/sess-1.jsonl",
      campaign: "qfg-cover",
      seed: "7",
      model: "deepseek/deepseek-flash",
      delegateModel: "lemonade-23/Inkling-2-Mini-UD-Q8_K_XL",
      harness: "pi-tales-harness+pin+prune+semantic",
      mode: "solo",
      seat: null,
      goal: "Clear qfg-cover",
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 1,
      ts: "2026-12-12T15:00:01Z",
      role: "delegate",
      sessionId: "sess-1",
      branch: 0,
      seqStart: 1,
      seqEnd: 2,
      seqs: [1, 2],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play\n[/LIVE GAME STATE]",
      active_goal: "Walk north to Wolfgang",
      reasoning_or_plan: "Walking 2 tiles north to stand beside Wolfgang.",
      tool_call: { name: "tales_walk_to", args: { x: 4, y: 1, adjacent: true } },
      commands: ["north", "north"],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Walk to [4, 1] (adjacent): 2/2 steps completed",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "guild_hall",
      areaAfter: "guild_hall",
      posBefore: { x: 4, y: 4 },
      posAfter: { x: 4, y: 2 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 2,
      ts: "2026-12-12T15:00:02Z",
      role: "delegate",
      sessionId: "sess-1",
      branch: 0,
      seqStart: 3,
      seqEnd: 3,
      seqs: [3],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play\n[/LIVE GAME STATE]",
      active_goal: "Walk north to Wolfgang",
      reasoning_or_plan: "Talking to Wolfgang now.",
      tool_call: { name: "tales_play", args: { command: "talk wolfgang" } },
      commands: ["talk wolfgang"],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Ask Guildmaster Wolfgang (ask <topic> | bye): [job, quests]",
      escalation_label: "npc_dialogue",
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "guild_hall",
      areaAfter: "guild_hall",
      posBefore: { x: 4, y: 2 },
      posAfter: { x: 4, y: 2 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_summary",
      ts: "2026-12-12T15:01:00Z",
      sessionId: "sess-1",
      sessionLogPath: "/tmp/sess-1.jsonl",
      runtimeSec: 60,
      ended: true,
      compactions: 1,
      peakProgress: "FULL CLEAR (200 HP)",
      tokens: { input: 5000, output: 1200, cacheRead: 40000, cacheWrite: 0, total: 46200 },
      costUsd: 0.025,
    },
  ];

  for (let i = 0; i < trace.length; i++) {
    assert.deepEqual(validateTraceRecord(trace[i], i + 1), []);
  }
  assert.ok(validateTraceRecord({ schemaVersion: 99, type: "bogus" }, 1).length > 0);

  const session: SessionRecorderEntry[] = [
    { type: "session", format: 1, sessionId: "sess-1", campaignId: "qfg-cover", seed: "7" },
    { type: "command", seq: 1, branch: 0, screen: "play", payload: { command: "north" }, accepted: true },
    { type: "command", seq: 2, branch: 0, screen: "play", payload: { command: "north" }, accepted: true },
    { type: "command", seq: 3, branch: 0, screen: "play", payload: { command: "talk wolfgang" }, accepted: true },
  ];

  const aligned = verifyTraceSessionAlignment(trace, session);
  assert.equal(aligned.ok, true);
  assert.equal(aligned.matchedSeqs, 3);
  assert.equal(aligned.missingInTrace.length, 0);
  assert.equal(aligned.missingInSession.length, 0);

  // Detect missing seq when SessionRecorder has an extra unlogged command.
  const extraSession: SessionRecorderEntry[] = [
    ...session,
    { type: "command", seq: 4, branch: 0, screen: "play", payload: { command: "bye" }, accepted: true },
  ];
  const misaligned = verifyTraceSessionAlignment(trace, extraSession);
  assert.equal(misaligned.ok, false);
  assert.deepEqual(misaligned.missingInTrace, [4]);
});

test("exportTraceToSftExamples, computeEvalMetrics, and formatBenchmarkTable produce training & wiki outputs", () => {
  const trace: TraceRecord[] = [
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_header",
      ts: "2026-12-12T15:00:00Z",
      sessionId: "sess-2",
      sessionLogPath: null,
      campaign: "britannia-cover",
      seed: "7",
      model: "deepseek/deepseek-flash",
      harness: "pi-tales-harness+pin+prune+semantic",
      mode: "solo",
      gitCommit: "71ed805eabcd",
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 1,
      ts: "2026-12-12T15:00:01Z",
      role: "strategist",
      sessionId: "sess-2",
      branch: 0,
      seqStart: 1,
      seqEnd: 1,
      seqs: [1],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play\n[/LIVE GAME STATE]",
      active_goal: "Head east into Britain",
      reasoning_or_plan: "Trying east.",
      tool_call: { name: "tales_play", args: { command: "west" } },
      commands: ["west"],
      accepted: false,
      refusedCount: 1,
      wallBump: true,
      outcome_delta: "Can't: a wall blocks the way west.",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "britain",
      areaAfter: "britain",
      posBefore: { x: 5, y: 5 },
      posAfter: { x: 5, y: 5 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 2,
      ts: "2026-12-12T15:00:02Z",
      role: "strategist",
      sessionId: "sess-2",
      branch: 0,
      seqStart: 2,
      seqEnd: 2,
      seqs: [2],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play\n[/LIVE GAME STATE]",
      active_goal: "Head east into Britain",
      reasoning_or_plan: "Wall west; go east instead.",
      tool_call: { name: "tales_play", args: { command: "east" } },
      commands: ["east"],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Play: britain [6, 5] east",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "britain",
      areaAfter: "britain",
      posBefore: { x: 5, y: 5 },
      posAfter: { x: 6, y: 5 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 3,
      ts: "2026-12-12T15:00:03Z",
      role: "strategist",
      sessionId: "sess-2",
      branch: 0,
      seqStart: null,
      seqEnd: null,
      seqs: [],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play\n[/LIVE GAME STATE]",
      active_goal: "Head east into Britain",
      reasoning_or_plan: "Updating plan.",
      tool_call: { name: "tales_plan", args: { op: "set", goal: "Buy staffs", steps: ["Visit shop"] } },
      commands: [],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Goal: Buy staffs",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "britain",
      areaAfter: "britain",
      posBefore: { x: 6, y: 5 },
      posAfter: { x: 6, y: 5 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_summary",
      ts: "2026-12-12T15:02:05Z",
      sessionId: "sess-2",
      sessionLogPath: null,
      runtimeSec: 125,
      ended: true,
      compactions: 0,
      peakProgress: "FULL CLEAR (`ended: true`)",
      tokens: { input: 12000, output: 3400, cacheRead: 250000, cacheWrite: 0, total: 265400 },
      costUsd: 0.042,
    },
  ];

  assert.equal(isWallBumpText("Can't: a wall blocks the way west.", "west"), true);
  assert.equal(isWallBumpText("Can't: you don't have enough gold.", "buy 1"), false);

  // Delegate track filters out refused by default and skips `tales_plan`.
  const delSft = exportTraceToSftExamples(trace, { track: "delegate" });
  assert.equal(delSft.length, 1);
  assert.equal(delSft[0].stepIndex, 2);

  // Surrogate track includes `tales_plan` as well.
  const surSft = exportTraceToSftExamples(trace, { track: "surrogate" });
  assert.equal(surSft.length, 2);

  const row = computeEvalMetrics(trace, undefined, { replayOk: true });
  assert.equal(row.cmds, 2);
  assert.equal(row.refusals, 1);
  assert.equal(row.wallBumps, 1);
  assert.equal(row.legalRatePct, 50);
  assert.equal(row.refusalRecoveryRatePct, 100);

  const md = formatBenchmarkTable([row], true);
  assert.match(md, /\| Model \| Harness & Stack \| Runtime \| Cmds \| Refusals \| Wall Bumps \| Peak Progress \/ Outcome \| Token Usage \(Uncached \/ Cached \/ Output\) \| Est\. API Cost \|/);
  assert.match(md, /2m 05s/);
  assert.match(md, /100\.0% \(1\/1\)/);
  assert.match(md, /\| PASS \|/);

  // Defeat endings must NEVER be labeled FULL CLEAR.
  const defeatRow = computeEvalMetrics(
    [
      {
        schemaVersion: TRACE_SCHEMA_VERSION,
        type: "trace_summary",
        ts: "2026-12-13T00:00:00Z",
        sessionId: "dp-1",
        sessionLogPath: null,
        runtimeSec: 120,
        ended: true,
        compactions: 2,
        peakProgress: "DEFEAT (`ended: true`), Citadel [5,2]",
      },
    ],
    undefined,
  );
  const defeatMd = formatBenchmarkTable([defeatRow]);
  assert.match(defeatMd, /DEFEAT/);
  assert.doesNotMatch(defeatMd, /FULL CLEAR/);
});

test("formatPinnedLiveState and compactFightObservation handle object targets, ambiguous weapons, and move cells without bloat", () => {
  const fightObs = {
    screen: "combat",
    fight: {
      encounter: "Throne of Sovereign Malakor",
      round: 5,
      phase: "awaitingaction",
      activeActorId: "side-1-member-1",
      track: "HP",
      members: [
        { id: "side-1-member-1", name: "Kaelen", side: 0, acting: true, value: 38, max: 46, position: { x: 8, y: 3 } },
        { id: "side-2-member-4", name: "Sovereign Malakor", side: 1, acting: false, value: 60, max: 92, position: { x: 9, y: 3 } },
      ],
      decision: {
        id: "d1",
        kind: "action",
        actorId: "side-1-member-1",
        round: 5,
        canEndTurn: true,
        actions: [
          {
            id: "side-1-member-1/use/1/darkpools-rules:melee_strike",
            actionId: "darkpools-rules:melee_strike",
            name: "Strike (Steel Longsword)",
            targetKind: "enemy",
            targetMode: "single",
            isMove: false,
            targets: [{ id: "side-2-member-4", name: "Sovereign Malakor", side: 1, track: 60, max: 92, position: { x: 9, y: 3 } }],
            moves: [],
          },
          {
            id: "side-1-member-1/use/2/darkpools-rules:melee_strike",
            actionId: "darkpools-rules:melee_strike",
            name: "Strike (Sunblade of Dawn)",
            targetKind: "enemy",
            targetMode: "single",
            isMove: false,
            targets: [{ id: "side-2-member-4", name: "Sovereign Malakor", side: 1, track: 60, max: 92, position: { x: 9, y: 3 } }],
            moves: [],
          },
          {
            id: "side-1-member-1/use/3/darkpools-rules:item_heal_potion",
            actionId: "darkpools-rules:item_heal_potion",
            name: "Potion of Greater Healing",
            itemId: "darkpools-rules:heal_potion",
            targetKind: "ally",
            isMove: false,
            targets: [{ id: "side-1-member-1", name: "Kaelen", side: 0 }],
            moves: [],
          },
          {
            id: "side-1-member-1/use/4/darkpools-rules:item_heal_potion",
            actionId: "darkpools-rules:item_heal_potion",
            name: "Potion of Greater Healing",
            itemId: "darkpools-rules:heal_potion",
            targetKind: "ally",
            isMove: false,
            targets: [{ id: "side-1-member-1", name: "Kaelen", side: 0 }],
            moves: [],
          },
          {
            id: "side-1-member-1/use/0/darkpools-rules:move_advance",
            actionId: "darkpools-rules:move_advance",
            name: "Move",
            isMove: true,
            targets: [],
            moves: [],
            freeMoves: [
              { destination: { x: 7, y: 3 }, cost: 1, path: [{ x: 8, y: 3 }, { x: 7, y: 3 }] },
              { destination: { x: 8, y: 2 }, cost: 1, path: [{ x: 8, y: 3 }, { x: 8, y: 2 }] },
            ],
          },
        ],
      },
    },
  };

  const staleJournal = { party: [{ name: "Kaelen", class: "Fighter 1", tracks: ["hit points 46/46"] }] };
  const pinned = formatPinnedLiveState(fightObs, staleJournal)!;
  assert.doesNotMatch(pinned, /\[object Object\]/);
  // Stale journal Party HP (46/46) is omitted during combat so live Combatants HP (38/46) is authoritative.
  assert.doesNotMatch(pinned, /Party: Kaelen/);
  // Ambiguous melee_strike actions surface their exact choice IDs.
  assert.match(pinned, /choice=side-1-member-1\/use\/1\/darkpools-rules:melee_strike/);
  assert.match(pinned, /choice=side-1-member-1\/use\/2\/darkpools-rules:melee_strike/);
  assert.match(pinned, /side-2-member-4\(Sovereign Malakor\)/);
  assert.match(pinned, /move x,y \(2 cells: 7,3 8,2\)/);

  // Compact fight observation strips BFS path arrays and deduplicates identical potions.
  const compacted = compactFightObservation(fightObs);
  const compactJson = JSON.stringify(compacted);
  assert.doesNotMatch(compactJson, /"path"/);
  assert.equal(compacted.fight.decision.actions.length, 4);
  assert.equal(compacted.fight.decision.actions[3].reachableCells.length, 2);

  // Live 0-indexed party side HP extraction works properly.
  const hp = extractLowestPartyHpPct(fightObs);
  assert.equal(hp?.memberName, "Kaelen");
  assert.equal(hp?.current, 38);
  assert.equal(hp?.lowestPct, 83);
});

test("detectThinkingSpiral catches char ceilings, time limits, and repetitive thinking loops", () => {
  assert.equal(detectThinkingSpiral("Short crisp plan: move to [3,2] and cast Bless.", 5000).spiraled, false);

  const byChars = detectThinkingSpiral("a".repeat(14500), 10000, { maxChars: 14000 });
  assert.equal(byChars.spiraled, true);
  assert.equal(byChars.reason, "chars_limit");

  const byTime = detectThinkingSpiral("Still thinking slowly...", 190000, { maxSec: 180 });
  assert.equal(byTime.spiraled, true);
  assert.equal(byTime.reason, "time_limit");

  const loopPhrase = "Wait should Kaelen attack Blackguard Sentinel 1 or move to tile 4,3 first?";
  const byLoop = detectThinkingSpiral([loopPhrase, loopPhrase, loopPhrase, loopPhrase].join("\n"), 5000);
  assert.equal(byLoop.spiraled, true);
  assert.equal(byLoop.reason, "repetition_loop");
});

test("inferSyntheticEscalationFromPinnedState and buildDelegateDataset enforce strict seed splits and synthesize escalation & recovery pairs", () => {
  // Synthetic escalation checks from live pinned state text.
  const npcEsc = inferSyntheticEscalationFromPinnedState(
    "[LIVE GAME STATE]\nScreen: play | Location: Britain [5, 2] north\nAsk Lord British: topics=[name, job, virtue] (use ask <topic> or bye)\n[/LIVE GAME STATE]",
  );
  assert.equal(npcEsc?.reason, "npc_dialogue");

  const menuEsc = inferSyntheticEscalationFromPinnedState(
    "[LIVE GAME STATE]\nScreen: play | Location: Shrine [10, 4]\nMenu: 1. Meditate | 2. Leave\n[/LIVE GAME STATE]",
  );
  assert.equal(menuEsc?.reason, "menu");

  const hpEsc = inferSyntheticEscalationFromPinnedState(
    "[LIVE GAME STATE]\nScreen: combat\nCombatants: *Kaelen(side-1-member-1, side=0, [4,2], HP 12/46) ; Orc(side-2-member-1, side=1, [5,2], HP 20/20)\n[/LIVE GAME STATE]",
    40,
  );
  assert.equal(hpEsc?.reason, "low_hp");

  const healthy = inferSyntheticEscalationFromPinnedState(
    "[LIVE GAME STATE]\nScreen: combat\nCombatants: *Kaelen(side-1-member-1, side=0, [4,2], HP 40/46) ; Orc(side-2-member-1, side=1, [5,2], HP 20/20)\n[/LIVE GAME STATE]",
    40,
  );
  assert.equal(healthy, null);

  const makeTrace = (seed: string, campaign: string): TraceRecord[] => [
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_header",
      ts: "2026-12-14T00:00:00Z",
      sessionId: `${campaign}-s${seed}`,
      sessionLogPath: null,
      campaign,
      seed,
      model: "deepseek/deepseek-flash",
      harness: "pi-tales-harness+pin+prune+semantic",
      mode: "solo",
      gitCommit: "71ed805eabcd",
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 1,
      ts: "2026-12-14T00:00:01Z",
      role: "strategist",
      sessionId: `${campaign}-s${seed}`,
      branch: 0,
      seqStart: 1,
      seqEnd: 1,
      seqs: [1],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play | Location: Guild [4, 4]\nParty: Roland (Fighter 1: HP 60/60)\n[/LIVE GAME STATE]",
      active_goal: "Walk north to Wolfgang",
      reasoning_or_plan: null,
      tool_call: { name: "tales_play", args: { command: "west" } },
      commands: ["west"],
      accepted: false,
      refusedCount: 1,
      wallBump: true,
      outcome_delta: "Can't: a wall blocks the way west.",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "guild",
      areaAfter: "guild",
      posBefore: { x: 4, y: 4 },
      posAfter: { x: 4, y: 4 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 2,
      ts: "2026-12-14T00:00:02Z",
      role: "strategist",
      sessionId: `${campaign}-s${seed}`,
      branch: 0,
      seqStart: 2,
      seqEnd: 2,
      seqs: [2],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play | Location: Guild [4, 4]\nParty: Roland (Fighter 1: HP 60/60)\n[/LIVE GAME STATE]",
      active_goal: "Walk north to Wolfgang",
      reasoning_or_plan: null,
      tool_call: { name: "tales_play", args: { command: "north" } },
      commands: ["north"],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Play: guild [4, 3] north",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "guild",
      areaAfter: "town",
      posBefore: { x: 4, y: 4 },
      posAfter: { x: 4, y: 3 },
    },
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_step",
      stepIndex: 3,
      ts: "2026-12-14T00:00:03Z",
      role: "strategist",
      sessionId: `${campaign}-s${seed}`,
      branch: 0,
      seqStart: 3,
      seqEnd: 3,
      seqs: [3],
      pinned_state_packet: "[LIVE GAME STATE]\nScreen: play | Location: Town [5, 0]\nAsk Sheriff Otto: topics=[job, brigands] (use ask <topic> or bye)\n[/LIVE GAME STATE]",
      active_goal: "Explore town",
      reasoning_or_plan: null,
      tool_call: { name: "tales_play", args: { command: "ask brigands" } },
      commands: ["ask brigands"],
      accepted: true,
      refusedCount: 0,
      wallBump: false,
      outcome_delta: "Sheriff Otto speaks about the brigands.",
      escalation_label: null,
      screenBefore: "play",
      screenAfter: "play",
      areaBefore: "town",
      areaAfter: "town",
      posBefore: { x: 5, y: 0 },
      posAfter: { x: 5, y: 0 },
    },
  ];

  // Disjoint seed guard throws if train & eval overlap.
  assert.throws(() =>
    buildDelegateDataset([], { trainSeeds: ["1", "7"], evalSeeds: ["7", "8"] }),
  );

  const built = buildDelegateDataset(
    [
      { source: "qfg-s1.trace.jsonl", records: makeTrace("1", "qfg-cover") },
      { source: "qfg-s7.trace.jsonl", records: makeTrace("7", "qfg-cover") },
      { source: "qfg-s99.trace.jsonl", records: makeTrace("99", "qfg-cover") },
    ],
    { trainSeeds: ["1", "2"], evalSeeds: ["7", "8"], maxEscalateRatio: 0.4, maxRecoveryRatio: 0.4 },
  );

  // Strict seed isolation: train has only seed 1, eval has only seed 7, seed 99 skipped.
  assert.ok(built.train.length >= 3);
  assert.ok(built.train.every((e) => e.seed === "1"));
  assert.ok(built.eval.every((e) => e.seed === "7"));
  assert.equal(built.manifest.sourceTraces.find((s) => s.seed === "99")?.split, "skipped");
  assert.equal(built.manifest.sourceTraces.find((s) => s.seed === "1")?.gitCommit, "71ed805eabcd");

  // Train split contains non-contradictory escalate (npc_dialogue drops conflicting step!) and recovery (5-msg).
  assert.equal(built.manifest.train.byKind.step, 1);
  assert.equal(built.manifest.train.byKind.escalate, 1);
  assert.equal(built.manifest.train.byKind.recovery, 1);

  // Verify zero label contradiction: no `step` shares the exact same user prompt as an `escalate` example.
  const escPrompts = new Set(built.train.filter((e) => e.kind === "escalate").map((e) => e.messages[1].content));
  const conflictingSteps = built.train.filter((e) => e.kind === "step" && escPrompts.has(e.messages[1].content));
  assert.equal(conflictingSteps.length, 0);

  const recEx = built.train.find((e) => e.kind === "recovery")!;
  assert.equal(recEx.messages.length, 5);
  assert.match(recEx.messages[3].content, /REFUSED/);
  assert.match(recEx.messages[4].content, /"north"/);

  const escEx = built.train.find((e) => e.kind === "escalate")!;
  assert.equal(escEx.tool, "delegate_finish");
  assert.equal(escEx.escalationReason, "npc_dialogue");
});

test("formatPinnedLiveState and planFogSafePath support large windowed terrainMaps with originX/originY", () => {
  const tm = {
    width: 7,
    height: 7,
    originX: 300,
    originY: 350,
    fullWidth: 1024,
    fullHeight: 1024,
    wrap: false,
    party: { x: 303, y: 353, facing: "north" },
    rows: [
      "       ",
      "       ",
      "  ###  ",
      "  .@.  ",
      "  ...  ",
      "       ",
      "       ",
    ],
    legend: { "@": "Party", "#": "wall (blocked)", ".": "floor" },
  };
  const pinned = formatPinnedLiveState({ screen: "play", position: { name: "Britannia", x: 303, y: 353, facing: "north" }, terrainMap: tm })!;
  assert.match(pinned, /window x=301\.\.305, y=351\.\.355 of 1024x1024/);
  assert.match(pinned, /353\|\s*\.@\.\s*\|/);

  const res = planFogSafePath(tm, [{ id: "lb", name: "Lord British", x: 304, y: 353 }], 304, 354);
  assert.equal(res.ok, true);
  assert.deepEqual(res.start, { x: 303, y: 353 });
  assert.deepEqual(res.targetReached, { x: 304, y: 354 });
  assert.deepEqual(res.directions, ["south", "east"]);
});

test("formatPinnedLiveState surfaces #11750 floorItems, object/tile/party systemic conditions, and endedText", () => {
  const pinned = formatPinnedLiveState({
    screen: "play",
    ended: true,
    endedText: "House saved! All fires extinguished.",
    position: { name: "The Widow's House", x: 4, y: 2, facing: "north" },
    objects: [
      {
        id: "curtain",
        name: "Heavy Curtain",
        x: 4,
        y: 1,
        distance: 1,
        adjacent: true,
        conditions: [{ id: "fire-rules:burning", name: "Burning" }],
        verbs: [{ command: "pour water_flask on curtain", available: true }],
      },
    ],
    floorItems: [
      { x: 4, y: 2, itemId: "water_flask", name: "Water Flask", count: 1, atParty: true },
      { x: 1, y: 5, itemId: "water_bucket", name: "Full Water Bucket", count: 1, atParty: false },
    ],
    slices: { systemic: {
      tiles: [{ x: 4, y: 1, conditions: [{ id: "fire-rules:burning", name: "Burning" }] }],
      party: [{ name: "Warden", conditions: [{ id: "fire-rules:choking", name: "Choking" }] }],
    } },
  })!;
  assert.match(pinned, /Ending: House saved! All fires extinguished\./);
  assert.match(pinned, /Heavy Curtain \[Burning\]\(curtain \[4,1\] adj; verbs: pour water_flask on curtain\)/);
  assert.match(pinned, /Floor Items: Water Flask\(water_flask \[4,2\] here; use take\) \| Full Water Bucket\(water_bucket \[1,5\]\)/);
  assert.match(pinned, /Conditions: Warden:Choking \| \[4,1\]:Burning/);
});

test("runMoveStepLoop stops immediately on inline on-map combat Damage taken as combat_damage even if stopOnHazard is false", () => {
  const outputs = [
    "Play: enroth [10, 10] east",
    "Play: enroth [11, 10] east\nDamage taken: Roderick -6 HP (24/30). [Hostiles nearby: Goblin (3u)]",
    "Play: enroth [12, 10] east",
  ];
  let idx = 0;
  const outcome = runMoveStepLoop(
    ["east", "east", "east"],
    "enroth",
    "play",
    () => ({ ok: true, output: outputs[idx++] }),
    undefined,
    { stopOnHazard: false },
  );
  assert.equal(outcome.completed, 2);
  assert.equal(outcome.stoppedReason, "combat_damage");
  assert.equal(outcome.lastParsed?.combatDamage, true);
  assert.equal(outcome.lastParsed?.hazardDamage, false);

  // Real-time enemy gunfire near explosive drums must report combat_damage (not hazard_damage).
  const gunfire = parsePlayOutput(
    [
      "Play: hangar [48, 38] west",
      "Former Breacher's Scattergun Blast: commit (41780-41780 ms).",
      "Former Breacher's Scattergun Blast: effect (41780-41840 ms).",
      "Former Breacher strikes Marine of UAC Marine at [48, 38] at 41780 ms.",
      "Former Breacher rolls Hostile Fire Check (member 0): 15 + 5 + 0 = 20, needs 11: hit.",
      "Marine loses 9 health (ballistic, 91 left).",
      "Damage taken: Marine -9 HP (91/100). [Hostiles nearby: Hazard Drum #3 (3u), Former Breacher (12u)]",
    ].join("\n"),
  );
  assert.equal(gunfire.combatDamage, true);
  assert.equal(gunfire.hazardDamage, false);

  // Player shooting an enemy without taking damage must trigger neither combatDamage nor hazardDamage.
  const outgoing = parsePlayOutput(
    [
      "Play: hangar [48, 38] west",
      "Marine's Pistol Shot: effect (42000-42060 ms).",
      "Marine strikes Former Breacher at [36, 38] at 42000 ms.",
      "Former Breacher loses 12 health (ballistic, 18 left).",
    ].join("\n"),
  );
  assert.equal(outgoing.combatDamage, false);
  assert.equal(outgoing.hazardDamage, false);

  // Environmental Damage taken without hostiles/attack prose remains hazard_damage.
  const fireTick = parsePlayOutput("Play: burn_lab [5, 4] north\nDamage taken: Firefighter -5 HP (95/100).");
  assert.equal(fireTick.combatDamage, false);
  assert.equal(fireTick.hazardDamage, true);

  // Enemy names containing 'Acid' or 'Lava' (e.g. 'Acid Skitter', 'Volatile Acid Pod') must NOT trigger hazardDamage.
  const acidSkitter = parsePlayOutput(
    "Play: phobos_sector_1 [31, 21] north\nAcid Skitter waits for [53, 39] at 82350 ms: Volatile Acid Pod holds [53, 39].",
  );
  assert.equal(acidSkitter.combatDamage, false);
  assert.equal(acidSkitter.hazardDamage, false);
});

test("Delegate v3 upgrades: explicit HP%, save/look stripping, multi-turn history, 2-turn done, and low-max-HP augmentation", () => {
  // 1. Explicit HP% in Party & Combatants and low-max-HP healthy check
  const partyPinned = formatPinnedLiveState(
    { screen: "play", position: { name: "Vault", x: 4, y: 2, facing: "south" } },
    { party: [{ name: "Meriel", class: "Mage 1", tracks: ["HP 9/9", "SP 13/13"] }] },
  )!;
  assert.match(partyPinned, /Meriel \(Mage 1: HP 9\/9 \(100%\), SP 13\/13\)/);
  assert.equal(inferSyntheticEscalationFromPinnedState(partyPinned, 40), null);

  const hurtPinned = annotatePinnedStateHpPct(
    "[LIVE GAME STATE]\nScreen: play\nParty: Meriel (Mage 1: HP 3/9)\n[/LIVE GAME STATE]",
  )!;
  assert.match(hurtPinned, /HP 3\/9 \(33%\)/);
  assert.equal(inferSyntheticEscalationFromPinnedState(hurtPinned, 40)?.reason, "low_hp");

  // 2. Low-max-HP augmentation preserves healthy >60% and never triggers low_hp
  const aug = augmentHealthyLowMaxHpPinnedState(
    "[LIVE GAME STATE]\nParty: Aldric (Fighter 1: HP 42/42 (100%))\n[/LIVE GAME STATE]",
    1,
  )!;
  assert.match(aug, /HP \d+\/\d+ \((?:7\d|8\d|9\d|100)%\)/);
  assert.equal(inferSyntheticEscalationFromPinnedState(aug, 40), null);

  // 3. buildDelegateDataset v3 hygiene: strip save/look, build rolling history, 2-turn done
  const mkStep = (
    stepIndex: number,
    toolName: string,
    args: Record<string, unknown>,
    x: number,
    y: number,
    delta = "Play: vault",
  ): TraceRecord => ({
    schemaVersion: TRACE_SCHEMA_VERSION,
    type: "trace_step",
    stepIndex,
    ts: `2026-12-15T00:00:0${stepIndex}Z`,
    role: "strategist",
    sessionId: "test-v3",
    branch: 0,
    seqStart: stepIndex,
    seqEnd: stepIndex,
    seqs: [stepIndex],
    pinned_state_packet: `[LIVE GAME STATE]\nScreen: play | Location: Vault [${x}, ${y}] facing north\nParty: Aldric (Fighter 1: HP 42/42)\n[/LIVE GAME STATE]`,
    active_goal: "Explore the vault",
    reasoning_or_plan: null,
    tool_call: { name: toolName, args },
    commands: [toolName === "tales_play" ? String(args.command ?? "") : toolName],
    accepted: true,
    refusedCount: 0,
    wallBump: false,
    outcome_delta: delta,
    escalation_label: null,
    screenBefore: "play",
    screenAfter: "play",
    areaBefore: "vault",
    areaAfter: "vault",
    posBefore: { x, y },
    posAfter: { x, y: y - 1 },
  });

  const trace: TraceRecord[] = [
    {
      schemaVersion: TRACE_SCHEMA_VERSION,
      type: "trace_header",
      ts: "2026-12-15T00:00:00Z",
      sessionId: "test-v3",
      sessionLogPath: null,
      campaign: "test-campaign",
      seed: "1",
      model: "deepseek/deepseek-flash",
      harness: "pi-tales-harness",
      mode: "solo",
      gitCommit: "abc",
    },
    mkStep(1, "tales_play", { command: "save britain-prep" }, 4, 8),
    mkStep(2, "tales_play", { command: "look" }, 4, 8),
    mkStep(3, "tales_move_steps", { directions: ["north"] }, 4, 8, "Play: vault [4, 7] north"),
    mkStep(4, "tales_move_steps", { directions: ["north"] }, 4, 7, "Play: vault [4, 6] north"),
    mkStep(5, "tales_walk_to", { x: 4, y: 4 }, 4, 6, "Play: vault [4, 4] north"),
    mkStep(6, "tales_play", { command: "search" }, 4, 4, "Found nothing."),
  ];

  const built = buildDelegateDataset([{ source: "mem", records: trace }], {
    trainSeeds: ["1"],
    evalSeeds: ["7"],
    historyWindow: 3,
    lowMaxHpAugmentRate: 0.3,
  });

  const targets = built.train.map((ex) => JSON.parse(ex.messages[ex.messages.length - 1].content));
  // No save or pure look targets remain
  for (const t of targets) {
    if (t.tool === "tales_play") {
      assert.doesNotMatch(String(t.args.command), /^(?:save|look|map)\b/i);
    }
  }
  // At least one multi-turn step (messages.length >= 5) and synthetic done is 2-turn (messages.length === 5)
  assert.ok(built.train.some((ex) => ex.kind === "step" && ex.messages.length >= 5));
  const doneEx = built.train.find((ex) => ex.kind === "done");
  assert.ok(doneEx, "expected synthetic done example after tales_walk_to");
  assert.equal(doneEx!.messages.length, 5, "synthetic done must include preceding completing action");
  // Every user/tool message with Party HP is annotated with (NN%)
  assert.ok(built.train.every((ex) => !/HP 42\/42(?! \()/.test(ex.messages.map((m) => m.content).join("\n"))));
});

test("Porter discrete candidate enumerators mask walls, rank focus-fire targets, and respect visited/searched state", () => {
  const modeNoDone = buildPorterModeCriteria(false);
  assert.equal("done" in modeNoDone, false);
  assert.equal("continue" in modeNoDone, true);
  const modeWithDone = buildPorterModeCriteria(true);
  assert.equal("done" in modeWithDone, true);

  // Play candidate masking: north=# wall, west=known blocked, east=unexplored fog, south=visited floor
  const playObs = {
    screen: "play",
    position: { x: 1, y: 1, facing: "east" },
    terrainMap: {
      width: 3,
      height: 3,
      originX: 0,
      originY: 0,
      wrap: false,
      rows: ["###", ".@ ", "..."],
      legend: { "#": "Stone Wall (blocked)", ".": "Floor", "@": "Party" },
    },
    floorItems: [{ itemId: "gold_coin", name: "Gold Coin", x: 1, y: 1, atParty: true }],
    objects: [{ id: "oak_door", name: "Oak Door", x: 2, y: 1, adjacent: true, verbs: [{ command: "open oak_door", available: true }, { command: "look oak_door", available: true }] }],
    actors: [{ id: "guard", name: "Guard", x: 1, y: 2, adjacent: true, talkable: true }],
  };
  const visited = new Set(["1,1", "1,2"]);
  const searched = new Set<string>();
  const blocked = new Map([["1,1", new Set(["west"])]]);
  const playCands = buildPorterPlayCandidates(playObs, visited, searched, blocked, ["npc_dialogue"]);
  const playIds = playCands.map((c) => c.id);
  assert.equal(playIds.includes("move_north"), false, "north wall should be masked");
  assert.equal(playIds.includes("move_west"), false, "known blocked west should be masked");
  assert.equal(playIds.includes("move_east"), true, "east fog should be allowed");
  assert.match(playCands.find((c) => c.id === "move_east")!.description, /UNEXPLORED FOG/);
  assert.match(playCands.find((c) => c.id === "move_south")!.description, /already visited/);
  assert.equal(playIds.includes("take_gold_coin"), true);
  assert.equal(playIds.includes("obj_open_oak_door"), true);
  assert.equal(playIds.includes("talk_guard"), true);
  assert.equal(playIds.includes("search_here"), true);

  // Combat candidate builder: focus-fire sorts lowest HP% enemy first & includes move_advance + end_turn
  const combatObs = {
    screen: "combat",
    fight: {
      done: false,
      activeActorId: "side-1-member-1",
      members: [
        { id: "side-1-member-1", name: "Wren", side: 0, value: 22, max: 22, position: { x: 1, y: 1 } },
        { id: "side-2-member-1", name: "Goblin A", side: 1, value: 12, max: 12, position: { x: 5, y: 1 } },
        { id: "side-2-member-2", name: "Goblin B", side: 1, value: 3, max: 12, position: { x: 4, y: 1 } },
      ],
      decision: {
        actorId: "side-1-member-1",
        actions: [
          {
            id: "side-1-member-1/use/0/attack",
            name: "Cutlass",
            actionId: "weapon_attack",
            targets: [
              { id: "side-2-member-1", name: "Goblin A" },
              { id: "side-2-member-2", name: "Goblin B" },
            ],
          },
          {
            id: "side-1-member-1/move",
            name: "Move",
            actionId: "move_advance",
            isMove: true,
            freeMoves: [{ destination: { x: 2, y: 1 } }, { destination: { x: 0, y: 1 } }],
          },
        ],
      },
    },
  };
  const combatCands = buildPorterCombatCandidates(combatObs);
  assert.equal(combatCands[0].id, "act_cutlass_side-2-member-2", "wounded Goblin B should rank first");
  assert.ok(combatCands.some((c) => c.id === "move_advance_2_1"), "should synthesize move toward enemy");
  assert.ok(combatCands.some((c) => c.id === "end_turn"));

  // Excluded IDs filter already-cast buffs / refused combat actions cleanly
  const filteredCands = buildPorterCombatCandidates(combatObs, new Set(["act_cutlass_side-2-member-2"]));
  assert.equal(filteredCands.some((c) => c.id === "act_cutlass_side-2-member-2"), false);

  // Combat handoff snapshot summarizes round, party, and living foes for Strategist
  const handoff = formatPorterCombatHandoff(combatObs);
  assert.match(handoff, /Wren:22\/22\(100%\)/);
  assert.match(handoff, /Goblin B:3\/12\(25%\)/);

  // Finished combat emits only continue_after_combat
  const doneCands = buildPorterCombatCandidates({ screen: "combat", fight: { done: true } });
  assert.equal(doneCands.length, 1);
  assert.equal(doneCands[0].id, "continue_after_combat");

  // OpenAI/GGUF Porter-Mini prompt builder & choice-token-only logprob calibration
  const msgs = buildPorterOpenAiMessages("Active Goal: Explore", "play_action", "Pick move.", {
    move_east: "Move east.",
    search_here: "Search tile.",
  });
  assert.equal(msgs.length, 2);
  assert.match(msgs[0].content, /Porter-Mini/);
  assert.match(msgs[1].content, /\[DECISION: play_action\]/);
  assert.match(msgs[1].content, /- move_east: Move east\./);

  const parsedOk = parsePorterOpenAiResponse(
    '{"choice":"move_east"}',
    [
      { token: '{"', logprob: 0 },
      { token: "choice", logprob: 0 },
      { token: '":"', logprob: 0 },
      { token: "move", logprob: Math.log(0.8) },
      { token: "_east", logprob: Math.log(0.9) },
      { token: '"}', logprob: 0 },
    ],
    ["move_east", "search_here"],
  );
  assert.equal(parsedOk.valid, true);
  assert.equal(parsedOk.choice, "move_east");
  assert.ok(Math.abs(parsedOk.confidence - 0.72) < 0.01, `expected ~0.72 choice-only conf, got ${parsedOk.confidence}`);

  const parsedBad = parsePorterOpenAiResponse('{"choice":"bogus"}', [], ["move_east", "search_here"]);
  assert.equal(parsedBad.valid, false);
  assert.equal(parsedBad.choice, "move_east");
  assert.equal(parsedBad.confidence, 0);

  // Wall-edge edgeMasks + localNav masking & frontier annotations (classic grid dungeons)
  const edgeObs = {
    screen: "play",
    position: { x: 1, y: 1, facing: "east" },
    terrainMap: {
      width: 3,
      height: 3,
      originX: 0,
      originY: 0,
      wrap: false,
      rows: ["...", ".@.", "..."],
      // [1,1] has only east (2) and west (8) passable (0xa), north & south are thin wall edges!
      edgeMasks: ["6ce", "2a8", "399"],
      doorMasks: ["000", "020", "000"],
      legend: { ".": "Floor", "@": "Party" },
    },
    localNav: {
      summary: "Exits: N=wall | E=door | S=wall | W=open 1->wall [dead-end]\nFrontiers (revealed): east (2 steps to [2,1])",
      exits: [
        { direction: "north", kind: "wall", passable: false, runLength: 0, endsAt: "wall" },
        { direction: "east", kind: "door", passable: true, runLength: 1, endsAt: "door" },
        { direction: "south", kind: "wall", passable: false, runLength: 0, endsAt: "wall" },
        { direction: "west", kind: "open", passable: true, runLength: 1, endsAt: "wall" },
      ],
      frontiers: [{ firstStep: "east", distance: 2, x: 2, y: 1, count: 1 }],
      deadEndDirections: ["west"],
      landmarks: [],
    },
  };
  const edgeCands = buildPorterPlayCandidates(edgeObs, new Set(["1,1"]), new Set(), new Map(), []);
  const edgeIds = edgeCands.map((c) => c.id);
  assert.equal(edgeIds.includes("move_north"), false, "thin north wall edge should be masked");
  assert.equal(edgeIds.includes("move_south"), false, "thin south wall edge should be masked");
  assert.equal(edgeIds.includes("move_east"), true);
  assert.match(edgeCands.find((c) => c.id === "move_east")!.description, /DOOR/);
  assert.match(edgeCands.find((c) => c.id === "move_east")!.description, /FRONTIER: 2 steps to fog/);
  assert.match(edgeCands.find((c) => c.id === "move_west")!.description, /explored dead-end/);

  // planFogSafePath respects edgeMasks (must route around thin wall edge instead of stepping south directly)
  const edgePath = planFogSafePath(edgeObs.terrainMap, [], 1, 2);
  assert.equal(edgePath.ok, false, "unreachable when thin walls isolate [1,2] from [1,1]");

  // formatPinnedLiveState includes localNav.summary directly
  const pinnedWithNav = formatPinnedLiveState(edgeObs, null, null);
  assert.match(pinnedWithNav, /Exits: N=wall \| E=door/);
  assert.match(pinnedWithNav, /Frontiers \(revealed\): east/);
});

test("buildPorterPlayCandidates and formatPinnedLiveState support real-time Superhot tactics with LOS filtering", () => {
  const doomObs = {
    screen: "play",
    position: { area: "doom-e1m1:hangar", name: "E1M1: Hangar", x: 57, y: 49, facing: "north", continuous: true },
    clock: { mode: "real_time", superhot: true, paused: false },
    localNav: {
      summary: "Exits: N=open 5->fog | E=open 5->fog | S=wall | W=wall\nFrontiers (revealed): north (6 steps to [57,43])",
      exits: [
        { direction: "north", kind: "open", passable: true, runLength: 5, endsAt: "fog" },
        { direction: "east", kind: "open", passable: true, runLength: 5, endsAt: "fog" },
        { direction: "south", kind: "wall", passable: false, runLength: 0, endsAt: "wall" },
        { direction: "west", kind: "wall", passable: false, runLength: 0, endsAt: "wall" },
      ],
      frontiers: [{ firstStep: "north", distance: 6, x: 57, y: 43, count: 1 }],
      deadEndDirections: [],
      landmarks: [],
    },
    slices: { tactics: {
      area: "doom-e1m1:hangar",
      bodies: [
        { id: "party", name: "Marine", party: true, x: 57, y: 49, pos: [57, 49, 4], yaw: 0 },
        {
          id: "imp_1",
          name: "Imp #1",
          party: false,
          hostile: true,
          faction: "demons",
          inSight: true,
          distance: 8.5,
          bearing: "ahead",
          vital: 60,
          vitalMax: 60,
          pos: [57, 40.5, 4],
          actors: [{ id: "imp_1", action: { id: "imp_fireball", phase: "windup" } }],
        },
        {
          id: "barrel_1",
          name: "Hazard Drum #1",
          party: false,
          hostile: false,
          faction: "hazards",
          inSight: true,
          distance: 9.0,
          bearing: "ahead",
          pos: [59, 40.5, 4],
        },
        {
          id: "off_axis_breacher",
          name: "Former Breacher #4",
          party: false,
          hostile: true,
          faction: "demons",
          inSight: true,
          distance: 18.0,
          bearing: "left",
          yawDelta: -82.4,
          pos: [39, 49, 4],
        },
        {
          id: "hidden_breacher",
          name: "Hidden Breacher",
          party: false,
          hostile: true,
          faction: "demons",
          inSight: false,
          distance: 35.0,
          bearing: "west",
          pos: [22, 49, 4],
        },
      ],
      actions: [
        {
          id: "fire_pistol",
          name: "Fire Pistol",
          available: true,
          ready_actors: ["Marine"],
          ready_count: 1,
          range: 24,
          targets: ["imp_1", "barrel_1"],
        },
      ],
      projectiles: [
        { id: 1, body: "imp_1", source: "imp_fireball", hostile: true, incoming: true, inSight: true, distance: 5.2 },
      ],
    },
    world_interaction: {
      focused: { id: "door_north", name: "Blast Door", kind: "door", distance: 2.1, in_reach: true, in_sight: true, opened: false, label: "Open Door" },
      candidates: [
        { id: "door_north", name: "Blast Door", kind: "door", distance: 2.1, in_reach: true, in_sight: true, opened: false, label: "Open Door" },
        { id: "far_exit", name: "Sector Exit", kind: "lever", distance: 10.5, in_reach: false, in_sight: true, label: "Descend" },
        { id: "open_door", name: "Open Door", kind: "door", distance: 1.5, in_reach: true, in_sight: true, opened: true },
      ],
    } },
    actors: [
      { id: "imp_1", name: "Imp #1", tactical: true, hostile: true, distance: 8 },
      { id: "hidden_breacher", name: "Hidden Breacher", tactical: true, hostile: true, distance: 35 },
    ],
  };

  const cands = buildPorterPlayCandidates(doomObs, new Set(["57,49"]), new Set(), new Map(), []);
  const ids = cands.map((c) => c.id);
  assert.equal(ids.includes("act_fire_pistol_imp_1"), true, "visible hostile should produce targeted fire candidate");
  assert.deepEqual(cands.find((c) => c.id === "act_fire_pistol_imp_1")!.exec, {
    kind: "play",
    command: "act fire_pistol Marine at imp_1",
  });
  assert.equal(ids.includes("act_fire_pistol_barrel_1"), true, "hazard barrel near visible hostile should be offered");
  assert.equal(ids.includes("act_fire_pistol_off_axis_breacher"), false, "off-axis enemy not in action.targets must not produce illegal act");
  assert.equal(ids.includes("aim_off_axis_breacher"), true, "off-axis visible hostile should produce turn aim candidate");
  assert.deepEqual(cands.find((c) => c.id === "aim_off_axis_breacher")!.exec, {
    kind: "play",
    command: "turn -82.4",
  });
  assert.equal(ids.includes("act_fire_pistol_hidden_breacher"), false, "out-of-sight body must never be targetable");
  const maskedCands = buildPorterPlayCandidates(
    doomObs,
    new Set(["57,49"]),
    new Set(),
    new Map(),
    [],
    new Set(["act fire_pistol marine at imp_1"]),
  );
  assert.equal(maskedCands.some((c) => c.id === "act_fire_pistol_imp_1"), false, "refused command should be masked at current pose");
  assert.equal(ids.includes("dodge_left"), true, "incoming projectile should offer dodge");
  assert.equal(ids.includes("wi_open_door_north"), true, "reachable world_interaction door should be offered");
  assert.equal(ids.includes("wi_use_far_exit"), false, "out-of-reach world_interaction candidate must not be offered");
  assert.equal(ids.includes("wi_open_open_door"), false, "already-opened door must not be offered");

  const pinned = formatPinnedLiveState(doomObs, null, null)!;
  assert.match(pinned, /Clock: real_time \| superhot=on/);
  assert.match(pinned, /Visible Tactical Bodies:.*Imp #1\(imp_1, HOSTILE ahead d=8\.5u hp=60\/60 \[imp_fireball:windup\]\)/);
  assert.doesNotMatch(pinned, /Hidden Breacher/);
  assert.match(pinned, /Projectiles: imp_fireball\(from=imp_1 d=5\.2u INCOMING!\)/);
  assert.match(pinned, /Ready Tactical Actions: Fire Pistol\(fire_pistol range=24u actors=Marine\) \[use: act <id> <actor\|all> \[at <body>\]\]/);
  const pinnedWithActors = formatPinnedLiveState(
    {
      ...doomObs,
      slices: {
        ...doomObs.slices,
        tactics: {
          ...doomObs.slices.tactics,
          actions: [
            { id: "xeen_sword_slash", name: "Sword Slash", available: true, ready_count: 2, ready_actors: ["Arturius", "Bram"], range: 1.5 },
          ],
        },
      },
    },
    null,
    null,
  )!;
  assert.match(pinnedWithActors, /Ready Tactical Actions: Sword Slash\(xeen_sword_slash range=1\.5u actors=Arturius,Bram\) \[use: act <id> <actor\|all> \[at <body>\]\]/);
  assert.match(pinned, /World Interactions: Blast Door\(door_north d=2\.1u in-reach; verbs: open\)/);
});

test("detectMovementOscillation and evaluateDelegateGuard catch 2-step and 4-step corridor bounce loops", () => {
  assert.equal(isMovementOnlyCommand("east"), true);
  assert.equal(isMovementOnlyCommand("dodge left"), true);
  assert.equal(isMovementOnlyCommand("act fire_shotgun"), false);
  assert.equal(isMovementOnlyCommand("open door_1"), false);

  // Straight corridor exploration must not trigger.
  const straight = ["s1@21,9", "s1@23,9", "s1@25,9", "s1@27,9", "s1@29,9", "s1@31,9"];
  assert.equal(detectMovementOscillation(straight).oscillating, false);

  // Immediate 2-step ping-pong A -> B -> A -> B triggers in 4 entries.
  const pingPong2 = ["s1@10,5", "s1@11,5", "s1@10,5", "s1@11,5"];
  assert.equal(detectMovementOscillation(pingPong2).oscillating, true);

  // Continuous-3D 4-step corridor bounce (doom-inkling-s303 pattern: 25 -> 27 -> 29 -> 27 -> 25 -> 27).
  const bounce4 = ["s1@25,9", "s1@27,9", "s1@29,9", "s1@27,9", "s1@25,9", "s1@27,9"];
  const bounceRes = detectMovementOscillation(bounce4);
  assert.equal(bounceRes.oscillating, true);
  assert.match(bounceRes.detail || "", /revisited s1@27,9 3x/i);

  // evaluateDelegateGuard escalates on play screen, but does not false-trigger in turn-based combat.
  const playGuard = evaluateDelegateGuard({
    stepsExecuted: 6,
    maxSteps: 30,
    consecutiveRefusals: 0,
    maxConsecutiveRefusals: 3,
    stopOn: new Set(DEFAULT_DELEGATE_STOP_ON),
    lowHpPct: 35,
    obs: { screen: "play", position: { area: "s1", x: 27, y: 9 } },
    initialArea: "s1",
    interrupted: false,
    lastHazardDamage: false,
    recentMoveTiles: bounce4,
  });
  assert.equal(playGuard.triggered, true);
  assert.equal(playGuard.reason, "oscillation");

  const combatGuard = evaluateDelegateGuard({
    stepsExecuted: 6,
    maxSteps: 30,
    consecutiveRefusals: 0,
    maxConsecutiveRefusals: 3,
    stopOn: new Set(["low_hp"]),
    lowHpPct: 35,
    obs: { screen: "combat", fight: { round: 2 } },
    initialArea: "s1",
    interrupted: false,
    lastHazardDamage: false,
    recentMoveTiles: bounce4,
  });
  assert.equal(combatGuard.triggered, false);
});

test("shouldTriggerSirFallback fires on parser/syntax/target misses but skips movement, walls, and resource blocks", () => {
  assert.equal(shouldTriggerSirFallback("ask nostro rune", true, "Can't: unknown command 'ask nostro rune'."), true);
  assert.equal(shouldTriggerSirFallback("buy food from innkeeper", true, "Can't: no such command."), true);
  assert.equal(shouldTriggerSirFallback("ask nostro about rune", false, "Nostro says: look by the shrine."), false);
  assert.equal(shouldTriggerSirFallback("north", true, "Can't: the way north is blocked."), false);
  assert.equal(shouldTriggerSirFallback("east", true, "Blocked by wall."), false);
  assert.equal(shouldTriggerSirFallback("save slot-1", true, "Can't: save slot failed."), false);
  assert.equal(shouldTriggerSirFallback("buy 1", true, "Can't: not enough gold (need 50, have 12)."), false);
  assert.equal(shouldTriggerSirFallback("open chest", true, "Can't: already open."), false);
});

test("validateSirRewrite blocks polarity flips and bare vertical-to-cardinal guesses while allowing valid rewrites", () => {
  assert.deepEqual(validateSirRewrite("no", ["ask yes"]), { ok: false, reason: "polarity_flip_blocked" });
  assert.deepEqual(validateSirRewrite("yes", ["ask no"]), { ok: false, reason: "polarity_flip_blocked" });
  assert.deepEqual(validateSirRewrite("up", ["east"]), { ok: false, reason: "vertical_cardinal_guess_blocked" });
  assert.deepEqual(validateSirRewrite("down", ["south"]), { ok: false, reason: "vertical_cardinal_guess_blocked" });
  assert.deepEqual(validateSirRewrite("bye", ["bye"]), { ok: false, reason: "noop_or_blocked" });
  assert.deepEqual(validateSirRewrite("tick 1", ["next-call"]), { ok: false, reason: "unsafe_transition_rewrite" });
  assert.deepEqual(validateSirRewrite("wait", ["dispatch"]), { ok: false, reason: "unsafe_transition_rewrite" });
  assert.deepEqual(validateSirRewrite("look", ["quit"]), { ok: false, reason: "unsafe_transition_rewrite" });
  assert.deepEqual(validateSirRewrite("status", ["load slot-1"]), { ok: false, reason: "unsafe_transition_rewrite" });

  assert.deepEqual(validateSirRewrite("no", ["ask no"]), { ok: true, cmds: ["ask no"] });
  assert.deepEqual(validateSirRewrite("yes", ["ask yes"]), { ok: true, cmds: ["ask yes"] });
  assert.deepEqual(validateSirRewrite("up", ["act climb_to_lord_british"]), { ok: true, cmds: ["act climb_to_lord_british"] });
  assert.deepEqual(validateSirRewrite("up", ["climb lcb_1_ladder_3_3"]), { ok: true, cmds: ["climb lcb_1_ladder_3_3"] });
  assert.deepEqual(validateSirRewrite("leave town", ["act leave_town"]), { ok: true, cmds: ["act leave_town"] });
  assert.deepEqual(validateSirRewrite("start next call", ["next-call"]), { ok: true, cmds: ["next-call"] });
  assert.deepEqual(validateSirRewrite("dispatch to fire", ["dispatch"]), { ok: true, cmds: ["dispatch"] });
});

test("formatParserRoomContext surfaces campaignActions with act <id> syntax", () => {
  const ctx = formatParserRoomContext({
    screen: "play",
    position: { area: "u4-bench:lcb_1", name: "Castle Britannia", x: 3, y: 3, facing: "north" },
    campaignActions: [
      { id: "u4-bench:climb_to_lord_british", label: "Climb to Lord British" },
      { id: "leave_town", label: "Leave Town" },
    ],
  });
  assert.match(ctx, /CAMPAIGN_ACTIONS: act climb_to_lord_british\("Climb to Lord British"\) \| act leave_town\("Leave Town"\)/);
  assert.match(ctx, /SYNTAX:.*act <action_id>/);
});

test("buildPorterCombatCandidates omits end_turn when closing move is only option, but restores it if move is excluded", () => {
  const fightObs = {
    screen: "combat",
    fight: {
      round: 1,
      activeActorId: "side-1-member-1",
      members: [
        { id: "side-1-member-1", name: "Stranger", side: 0, value: 20, max: 20, position: { x: 0, y: 5 } },
        { id: "side-2-member-1", name: "Python", side: 1, value: 10, max: 10, position: { x: 7, y: 5 } },
      ],
      decision: {
        actorId: "side-1-member-1",
        actions: [
          {
            id: "move_step",
            actionId: "move_step",
            name: "Move",
            isMove: true,
            freeMoves: [{ destination: { x: 3, y: 5 } }, { destination: { x: 1, y: 5 } }],
          },
        ],
      },
    },
  };

  const cands = buildPorterCombatCandidates(fightObs);
  assert.deepEqual(
    cands.map((c) => c.id),
    ["move_advance_3_5"],
    "melee character out of range must advance rather than pass turn",
  );

  // If the advance move was refused/excluded, end_turn becomes the fallback.
  const fallback = buildPorterCombatCandidates(fightObs, new Set(["move_advance_3_5"]));
  assert.deepEqual(
    fallback.map((c) => c.id),
    ["end_turn"],
  );
});

test("formatParserRoomContext surfaces tactics bodies/actions and custom module commands for Sir", () => {
  const ctx = formatParserRoomContext({
    screen: "play",
    position: { area: "rifles-garrison:drill_hall", name: "Drill Hall", x: 1, y: 1, facing: "east" },
    slices: { tactics: {
      bodies: [
        { id: "party", name: "Rifle Company", party: true, hostile: false, x: 1, y: 1 },
        { id: "raider_patrol", name: "Garrison Raider", party: false, hostile: true, x: 2, y: 1, distance: 1, bearing: "ahead", inSight: true },
      ],
      actions: [
        { id: "musket_fire", name: "Fire Musket", command: "act musket_fire all", available: true, ready_actors: ["Edda", "Fenn"], range: 5 },
        { id: "cast_reveal", name: "Reveal", command: "act cast_reveal all", available: true, ready_actors: ["Alden"] },
      ],
    } },
    commands: "look, status, help [command], ability, charge, descend, fire, march, reload",
  });
  assert.match(ctx, /TACTICAL_BODIES: raider_patrol:"Garrison Raider"\(d=1 ahead \[2,1\] in_sight hostile\)/);
  assert.match(ctx, /TACTICAL_ACTIONS: musket_fire\("act musket_fire all" actors=Edda,Fenn r=5\)\[ready\]/);
  assert.match(ctx, /MODULE_COMMANDS: ability, charge, descend, fire, march, reload/);

  const ctxAll = formatParserRoomContext({
    screen: "play",
    position: { area: "underworlds-lost-gate:ford", name: "The Ford", x: 2, y: 2, facing: "east" },
    commands: "look, status, help [command|all], go, note, notebook",
  });
  assert.match(ctxAll, /MODULE_COMMANDS: go, note, notebook/);
});

test("an open place under slices reaches the pinned state, the in-reach summary and the parser", () => {
  const obs = {
    screen: "play",
    position: { area: "crypt:market", name: "Market", x: 1, y: 1, facing: "north" },
    openPlace: "shop",
    slices: { shop: { name: "Smithy", items: [{ name: "Torch", price: 2 }] }, tavern: null, temple: null, vault: null, training: null },
  };
  assert.match(formatPinnedLiveState(obs)!, /Active shop open/);
  assert.doesNotMatch(formatPinnedLiveState(obs)!, /Active place open:/);
  assert.match(formatInReachSummary(obs).join("\n"), /Active shop: .*Smithy/);
  assert.match(formatParserRoomContext(obs), /SERVICE_SHOP: open items=\[1:Torch\(2\)\]/);
  assert.doesNotMatch(formatParserRoomContext(obs), /OPEN_PLACE:/);

  const travelObs = {
    screen: "play",
    position: { area: "harbor:docks", name: "Harbor Docks", x: 3, y: 4, facing: "east" },
    openPlace: "travel_service",
    slices: {
      travel_service: {
        text: "Ships sail on the tide.",
        routes: [
          { number: 1, id: "mist", label: "Mist Isle", cost: 250, currency: "gold", departs_today: true },
        ],
      },
    },
  };
  assert.match(formatPinnedLiveState(travelObs)!, /Active travel_service open routes=\[1:Mist Isle\(250 gold\)\]/);
  assert.match(formatInReachSummary(travelObs).join("\n"), /Active travel_service: .*Mist Isle/);
  assert.match(formatParserRoomContext(travelObs), /SERVICE_TRAVEL_SERVICE: open routes=\[1:Mist Isle\(250 gold\)\] \(use board <n\|id>, leave\)/);

  const customPlaceObs = {
    screen: "play",
    position: { area: "guild:hall", name: "Guild Hall", x: 1, y: 1, facing: "north" },
    openPlace: "guild_ledger",
    slices: {},
  };
  assert.match(formatPinnedLiveState(customPlaceObs)!, /Active place open: guild_ledger/);
  assert.match(formatInReachSummary(customPlaceObs).join("\n"), /Active place: guild_ledger/);
  assert.match(formatParserRoomContext(customPlaceObs), /OPEN_PLACE: guild_ledger \(use leave\)/);
});

test("shouldTriggerSirFallback skips reach/distance refusals and compactPacksObservation shrinks verbose grid packs", () => {
  assert.equal(
    shouldTriggerSirFallback("look at chest", true, "Can't: Town Chest is too far away; move closer first."),
    false,
  );
  assert.equal(
    shouldTriggerSirFallback("talk mariah", true, "Can't: Mariah is too far away; move adjacent to talk."),
    false,
  );
  assert.equal(
    shouldTriggerSirFallback("open chest", true, "Can't: That target is out of reach."),
    false,
  );
  assert.equal(
    shouldTriggerSirFallback("train Arturius", true, "Can't: Arturius doesn't have the experience for another level."),
    false,
  );
  assert.equal(
    shouldTriggerSirFallback(
      "act fire_pistol breacher_5",
      true,
      "Can't: Former Breacher isn't yours to order. Try: act fire_pistol <actor|all> at breacher_5",
    ),
    false,
  );

  const rawCells: any[] = [];
  for (let i = 0; i < 15; i++) {
    rawCells.push({
      id: "ultima-base-rules:sulfurous_ash",
      name: "Sulfurous Ash",
      kind: "reagent",
      weight: 0.1,
      width: 1,
      height: 1,
      value: "5 Gold",
      valueNumber: 5,
      count: 1,
      tags: ["reagent"],
      props: null,
      description: null,
      usable: false,
      useTarget: null,
      combatUsable: false,
      identified: true,
      cursed: false,
      charges: null,
      effects: [],
      icon: null,
    });
  }
  rawCells.push({
    id: "ultima-base-rules:flour",
    name: "Sack of Flour",
    kind: "trinket",
    count: 1,
    usable: false,
    identified: true,
    cursed: false,
    charges: null,
    effects: [],
  });
  const rawObs = { screen: "play", packs: { shared: true, spaces: 48, columns: 8, occupied: 16, cells: rawCells } };
  const compacted = compactPacksObservation(rawObs);
  assert.equal(compacted.packs.items.length, 2);
  assert.equal(compacted.packs.items[0].count, 15);
  assert.equal(compacted.packs.items[0].cells[0], "A1");
  assert.equal(compacted.packs.items[1].id, "ultima-base-rules:flour");
  assert.deepEqual(compacted.packs.items[1].cells, ["H2"]);
  assert.ok(JSON.stringify(compacted).length < JSON.stringify(rawObs).length * 0.25);
});

test("resolvePinMode picks append for local/hybrid-SSM models and tail for cloud models", () => {
  assert.equal(resolvePinMode("auto", "lemonade-23/Muse-Glimmer-1.5-30B-Q8_0"), "append");
  assert.equal(resolvePinMode("auto", "lemonade-24/Qwen4-35B-A3B-GGUF-UD-Q8_K_XL"), "append");
  assert.equal(resolvePinMode("auto", "deepseek/deepseek-flash"), "tail");
  assert.equal(resolvePinMode("auto", "anthropic/claude-haiku-4-5"), "tail");
  assert.equal(resolvePinMode("tail", "lemonade-23/Muse-Glimmer-1.5-30B-Q8_0"), "tail");
  assert.equal(resolvePinMode("append", "deepseek/deepseek-flash"), "append");
  assert.equal(resolvePinMode("off", "lemonade-23/Muse-Glimmer-1.5-30B-Q8_0"), "off");
});

test("#13052 formatExecCatchStderr and extractTalesExecError surface timeouts and structured diagnostics", () => {
  // Empty string stderr on ETIMEDOUT must NOT discard err.code / err.message.
  const timeoutStderr = formatExecCatchStderr(
    { stderr: "", code: "ETIMEDOUT", signal: "SIGTERM", killed: true, message: "spawnSync tales ETIMEDOUT" },
    45000,
  );
  assert.match(timeoutStderr, /timed out after 45000ms/i);
  assert.match(timeoutStderr, /ETIMEDOUT/);

  // Non-empty stderr is preserved as-is.
  assert.equal(
    formatExecCatchStderr({ stderr: "  connection refused\n", code: "ECONNREFUSED", message: "fail" }, 45000),
    "connection refused",
  );

  // Structured LiveCommand.Fail diagnostics are extracted cleanly.
  assert.equal(
    extractTalesExecError(
      {
        exitCode: 2,
        stdout: '{"ok":false,"diagnostics":[{"rule":"live-debug","message":"host did not respond in 15s"}]}',
        stderr: "",
        json: { ok: false, diagnostics: [{ rule: "live-debug", message: "host did not respond in 15s" }] },
      },
      "tales live play",
    ),
    "[live-debug] host did not respond in 15s",
  );

  // Falls back cleanly to stderr (timeout message) when json is absent.
  assert.match(
    extractTalesExecError({ exitCode: 1, stdout: "", stderr: timeoutStderr }, "tales live play"),
    /timed out after 45000ms/i,
  );
});

test("#13052 World Interactions include bearing and [x,y] coordinates, Sir sees WORLD_INTERACTIONS, and Clock is not duplicated", () => {
  const player = { x: 10, y: 20, yaw: 0, facing: "north" };
  assert.equal(computeRelativeBearing([10, 15, 0], player), "ahead");
  assert.equal(computeRelativeBearing([15, 20, 0], player), "right");
  assert.equal(computeRelativeBearing([5, 20, 0], player), "left");
  assert.equal(computeRelativeBearing([10, 26, 0], player), "behind");
  assert.equal(computeRelativeBearing([10, 20, 0], player), "here");
  // Fallback from yaw_delta when pos is absent.
  assert.equal(computeRelativeBearing(undefined, player, 12), "ahead");
  assert.equal(computeRelativeBearing(undefined, player, 165), "behind");

  const obs = {
    screen: "play",
    clock: { mode: "real_time", superhot: true, elapsedMs: 1200 },
    position: { area: "rust-sector:s1", name: "Sector 1", x: 10, y: 20, yaw: 0, facing: "north", continuous: true },
    slices: {
      world_interaction: {
        candidates: [
          { id: "airlock_east", name: "Airlock Switch", kind: "switch", pos: [21, 20, 1], distance: 11.0, yaw_delta: 90, in_sight: true, in_reach: false },
          { id: "door_ahead", name: "Bulkhead Door", kind: "door", pos: [10, 18.2, 1], distance: 1.8, yaw_delta: 0, in_sight: true, in_reach: true, opened: false },
          { id: "far_valve", name: "Steam Valve", kind: "fixture", distance: 6.5, yaw_delta: 170, in_sight: true, in_reach: false },
        ],
      },
    },
  };
  const pinned = formatPinnedLiveState(obs, null, null)!;
  assert.equal(pinned.match(/^Clock:/gm)?.length, 1, "Clock line must appear only once");
  assert.match(pinned, /Clock: real_time \| superhot=on \| elapsed=1200ms/);
  assert.match(
    pinned,
    /World Interactions: Airlock Switch\(airlock_east \[21,20\] right d=11\.0u; verbs: use\) \| Bulkhead Door\(door_ahead \[10,18\.2\] ahead d=1\.8u in-reach; verbs: open\) \| Steam Valve\(far_valve behind d=6\.5u; verbs: use\)/,
  );

  const sirCtx = formatParserRoomContext(obs);
  assert.match(
    sirCtx,
    /WORLD_INTERACTIONS: airlock_east:"Airlock Switch"\(d=11\.0u verbs:use\) \| door_ahead:"Bulkhead Door"\(d=1\.8u in-reach verbs:open\)/,
  );
});

test("#13067 World Interactions trim far out-of-reach doors (>6u) and prioritize in-reach/non-door interactables when crowded", () => {
  const obs = {
    screen: "play",
    clock: { mode: "real_time", superhot: true, elapsedMs: 500 },
    position: { area: "rust-sector:s1", name: "Sector 1", x: 10, y: 20, yaw: 0, facing: "north", continuous: true },
    slices: {
      world_interaction: {
        candidates: [
          { id: "far_door_1", name: "Far Door 1", kind: "door", pos: [10, 8, 1], distance: 12.0, in_sight: true, in_reach: false, opened: false },
          { id: "far_door_2", name: "Far Door 2", kind: "door", pos: [18, 20, 1], distance: 8.5, in_sight: true, in_reach: false, opened: false },
          { id: "mid_door_1", name: "Mid Door 1", kind: "door", pos: [10, 15, 1], distance: 5.0, in_sight: true, in_reach: false, opened: false },
          { id: "mid_door_2", name: "Mid Door 2", kind: "door", pos: [15, 20, 1], distance: 5.2, in_sight: true, in_reach: false, opened: false },
          { id: "mid_door_3", name: "Mid Door 3", kind: "door", pos: [5, 20, 1], distance: 5.4, in_sight: true, in_reach: false, opened: false },
          { id: "mid_door_4", name: "Mid Door 4", kind: "door", pos: [10, 25, 1], distance: 5.6, in_sight: true, in_reach: false, opened: false },
          { id: "mid_door_5", name: "Mid Door 5", kind: "door", pos: [14, 24, 1], distance: 5.8, in_sight: true, in_reach: false, opened: false },
          { id: "console_1", name: "Power Console", kind: "switch", pos: [12, 20, 1], distance: 2.0, in_sight: true, in_reach: true },
          { id: "crate_1", name: "Supply Crate", kind: "container", pos: [10, 16.5, 1], distance: 3.5, in_sight: true, in_reach: false },
        ],
      },
    },
  };
  const pinned = formatPinnedLiveState(obs, null, null)!;
  assert.doesNotMatch(pinned, /far_door_1/);
  assert.doesNotMatch(pinned, /far_door_2/);
  assert.match(pinned, /World Interactions: Power Console\(console_1.*in-reach.*\| Supply Crate\(crate_1/);

  const sirCtx = formatParserRoomContext(obs);
  assert.doesNotMatch(sirCtx, /far_door_1/);
  assert.doesNotMatch(sirCtx, /far_door_2/);
  assert.match(sirCtx, /WORLD_INTERACTIONS:.*console_1:"Power Console"/);
  assert.match(sirCtx, /WORLD_INTERACTIONS:.*crate_1:"Supply Crate"/);
});

test("compactShopSlice groups duplicate carried stacks and getCombatActRedirectHint redirects combat move_step", () => {
  const carried: any[] = [];
  for (let i = 1; i <= 3; i++) {
    carried.push({
      number: i,
      id: "ultima-base-rules:sulfurous_ash",
      name: "Sulfurous Ash",
      price: 2.5,
      sellable: true,
      count: 1,
      description: null,
      tags: ["reagent"],
      effects: [],
      state: {},
    });
  }
  for (let i = 16; i <= 35; i++) {
    carried.push({
      number: i,
      id: "ultima-base-rules:food",
      name: "Food",
      price: 0.5,
      sellable: true,
      count: 1,
      description: null,
      tags: [],
      effects: [],
      state: {},
    });
  }
  const rawShop = {
    text: "Windsor Weaponry displays wares for sale.",
    balances: { "ultima-base-rules:gold": 200 },
    stock: [{ number: 1, id: "ultima-base-rules:staff", name: "Staff", price: 20, effects: ["damage 1d6"], description: null, tags: [] }],
    carried,
    canIdentify: false,
    canSteal: true,
  };
  const compact = compactShopSlice(rawShop);
  assert.equal(compact.carried.length, 2);
  assert.deepEqual(compact.carried[0], { sell: "1-3", id: "ultima-base-rules:sulfurous_ash", name: "Sulfurous Ash", count: 3, price: 2.5 });
  assert.deepEqual(compact.carried[1], { sell: "16-35", id: "ultima-base-rules:food", name: "Food", count: 20, price: 0.5 });
  assert.deepEqual(compact.services, ["steal"]);
  assert.ok(JSON.stringify(compact).length < JSON.stringify(rawShop).length * 0.2);

  assert.match(
    getCombatActRedirectHint({ action: "combat-action", actor: "u4-bench.avatar_ranger", choice: "move_step", x: 2, y: 5 })!,
    /tales_play\("move 2,5"\)/,
  );
  assert.match(
    getCombatActRedirectHint({ action: "combat-action", actor: "side-1-member-1", choice: "move_step" })!,
    /tales_play\("move <x>,<y>"\)/,
  );
  assert.equal(
    getCombatActRedirectHint({ action: "combat-action", actor: "side-1-member-1", choice: "attack", targets: ["side-2-member-1"] }),
    null,
  );
});
