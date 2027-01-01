// Focused tests for Ultima VI-style in-place combat overlay projection & world-grid quads (#13375).
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

createDomShim();
const { projectWorld, createCombatOverlay } = await import('../../src/ui/panels/combatOverlay.js');

test('#13375 projectWorld projects live in-place orthographic/isometric camera frames accurately', () => {
  const aspect = 16 / 9;

  for (const [label, yaw, pitch, rightDir] of [
    ['north-down', 0, 60, [1, 0, 0]],
    ['isometric-45', 45, 55, [Math.SQRT1_2, 0, Math.SQRT1_2]],
    ['east-down', 90, 60, [0, 0, 1]],
  ]) {
    const target = [10.5, 0.25, 8.5];
    const fight = {
      presentation: 'in_place',
      inPlace: true,
      worldOrigin: { x: 5, y: 3 },
      cellSize: 1.0,
      field: { width: 11, depth: 11, hasGrid: true },
      camera: {
        inPlace: true,
        orthographic: true,
        target,
        yaw,
        pitch,
        orthoHeight: 8,
      },
    };

    // Camera target projects exactly to viewport center (0.5, 0.5).
    const center = projectWorld(target[0], target[1], target[2], fight, aspect);
    assert.ok(center, `${label}: expected center projection`);
    assert.ok(Math.abs(center.u - 0.5) < 1e-6, `${label}: expected u=0.5, got ${center.u}`);
    assert.ok(Math.abs(center.v - 0.5) < 1e-6, `${label}: expected v=0.5, got ${center.v}`);

    // Moving +1 world unit along camera right shifts u rightward by 1 / (orthoH * aspect).
    const rightPt = projectWorld(
      target[0] + rightDir[0],
      target[1],
      target[2] + rightDir[2],
      fight,
      aspect,
    );
    const expectedDu = 1 / (8 * aspect);
    assert.ok(Math.abs((rightPt.u - 0.5) - expectedDu) < 1e-6, `${label}: expected du=${expectedDu}, got ${rightPt.u - 0.5}`);

    // Raising world Y moves point upward on screen (v < 0.5).
    const higherPt = projectWorld(target[0], target[1] + 1.0, target[2], fight, aspect);
    assert.ok(higherPt.v < 0.5, `${label}: expected higher elevation to project above center (v < 0.5), got ${higherPt.v}`);
  }
});

test('#13375 createCombatOverlay renders live in-place grid cells & movement highlights using worldOrigin and groundHeights', () => {
  const host = document.createElement('div');
  host.clientWidth = 1280;
  host.clientHeight = 720;
  document.body.append(host);

  const moveAction = {
    id: 'move',
    name: 'Move',
    isMove: true,
    freeMoves: [
      { destination: { x: 2, y: 1 }, cost: 1, path: [{ x: 2, y: 1 }] },
    ],
    targets: [],
  };
  const overlay = createCombatOverlay(host, {
    pickTarget: () => {},
    setPreviewMove: () => {},
    confirmMove: () => {},
    getSelection: () => ({ action: moveAction, unavailableAction: null, selectedTargets: [], previewMove: null }),
  });

  const view = {
    screen: 'combat',
    fight: {
      encounter: 'Cottage Ambush',
      presentation: 'in_place',
      inPlace: true,
      canDisengage: true,
      worldOrigin: { x: 8, y: 6 },
      cellSize: 1.0,
      done: false,
      round: 1,
      field: {
        width: 5,
        depth: 5,
        hasGrid: true,
        terrain: [{ x: 0, y: 0, key: '~', name: 'water', passable: false, blocksSight: false, cost: 1 }],
        groundHeights: new Array(25).fill(0.2),
      },
      camera: {
        inPlace: true,
        orthographic: true,
        target: [10.5, 0.2, 8.5],
        yaw: 45,
        pitch: 55,
        orthoHeight: 8,
      },
      decision: {
        actorId: 'avatar',
        actions: [moveAction],
      },
      activeActorId: 'avatar',
      members: [
        {
          id: 'avatar',
          name: 'Avatar',
          side: 0,
          position: { x: 2, y: 2 },
          worldPos: { x: 10.5, y: 0.24, z: 8.5 },
          defeated: false,
          escaped: false,
        },
        {
          id: 'bandit',
          name: 'Bandit',
          side: 1,
          position: { x: 3, y: 1 },
          worldPos: { x: 11.5, y: 0.24, z: 7.5 },
          defeated: false,
          escaped: false,
        },
      ],
      events: [],
    },
  };

  overlay.render(view);

  const reachCells = host.querySelectorAll('.gb-grid-reach');
  assert.equal(reachCells.length, 1, 'Expected reachable movement cell highlight on live in-place grid');
  assert.equal(reachCells[0].getAttribute('data-grid-x'), '2');
  assert.equal(reachCells[0].getAttribute('data-grid-y'), '1');

  const blockedCells = host.querySelectorAll('.gb-grid-blocked');
  assert.equal(blockedCells.length, 1, 'Expected impassable water cell highlight on live in-place grid');

  const unitHits = host.querySelectorAll('.gb-unit-hit');
  assert.equal(unitHits.length, 2, 'Expected both party and enemy unit hitboxes in in-place combat');
});

test('#13375 R13375-13 createCombatOverlay preserves floor indices and heights for multi-story moves and ladder descent', () => {
  const host = document.createElement('div');
  host.clientWidth = 1280;
  host.clientHeight = 720;
  document.body.append(host);

  const upperMove = {
    destination: { x: 2, y: 1, floor: 1 },
    cost: 1,
    path: [{ x: 2, y: 1, floor: 1 }],
  };
  const ladderMove = {
    destination: { x: 2, y: 1, floor: 0 },
    cost: 2,
    path: [{ x: 2, y: 1, floor: 1 }, { x: 2, y: 1, floor: 0 }],
  };
  const moveAction = {
    id: 'move',
    name: 'Move',
    isMove: true,
    freeMoves: [upperMove, ladderMove],
    targets: [],
  };

  let previewed = null;
  let confirmed = null;
  const overlay = createCombatOverlay(host, {
    pickTarget: () => {},
    setPreviewMove: (mv) => { previewed = mv; },
    confirmMove: (mv) => { confirmed = mv; },
    getSelection: () => ({ action: moveAction, unavailableAction: null, selectedTargets: [], previewMove: previewed }),
  });

  const view = {
    screen: 'combat',
    fight: {
      encounter: 'Tower Skirmish',
      presentation: 'in_place',
      inPlace: true,
      canDisengage: true,
      worldOrigin: { x: 8, y: 8 },
      cellSize: 1.0,
      done: false,
      round: 1,
      field: {
        width: 5,
        depth: 5,
        hasGrid: true,
        terrain: [],
        groundHeights: new Array(25).fill(0.0),
        floorLevels: [
          { x: 2, y: 2, floor: 0, height: 0.0 },
          { x: 2, y: 2, floor: 1, height: 3.0 },
          { x: 2, y: 1, floor: 0, height: 0.0 },
          { x: 2, y: 1, floor: 1, height: 3.0 },
        ],
      },
      camera: {
        inPlace: true,
        orthographic: true,
        target: [10.5, 1.5, 10.5],
        yaw: 45,
        pitch: 55,
        orthoHeight: 10,
      },
      decision: {
        actorId: 'avatar',
        actions: [moveAction],
      },
      activeActorId: 'avatar',
      members: [
        {
          id: 'avatar',
          name: 'Avatar',
          side: 0,
          position: { x: 2, y: 2, floor: 1 },
          worldPos: { x: 10.5, y: 3.04, z: 10.5 },
          defeated: false,
          escaped: false,
        },
      ],
      events: [],
    },
  };

  overlay.render(view);

  const reachCells = [...host.querySelectorAll('.gb-grid-reach')];
  assert.equal(reachCells.length, 2, 'Expected both upper-deck (floor 1) and ladder-bottom (floor 0) reachable quads at same XY');
  const floor1Poly = reachCells.find((el) => el.getAttribute('data-grid-floor') === '1');
  const floor0Poly = reachCells.find((el) => !el.getAttribute('data-grid-floor'));
  assert.ok(floor1Poly, 'Expected floor-1 reachable quad with data-grid-floor="1"');
  assert.ok(floor0Poly, 'Expected floor-0 ladder-bottom reachable quad');

  // Floor 1 (height 3.0) must project higher on screen (smaller Y px) than Floor 0 (height 0.0)!
  const firstY = (poly) => Number(poly.getAttribute('points').split(' ')[0].split(',')[1]);
  assert.ok(firstY(floor1Poly) < firstY(floor0Poly), 'Expected floor-1 quad to project higher on screen than floor-0 quad');

  // Clicking floor-1 quad previews & confirms the exact floor-1 move (preserving floor: 1 in path)!
  floor1Poly.dispatchEvent({ type: 'click', clientX: 640, clientY: 360, stopPropagation() {} });
  assert.deepEqual(previewed, upperMove);
  overlay.render(view);
  const lockedFloor1 = [...host.querySelectorAll('.gb-grid-dest')].find((el) => el.getAttribute('data-grid-floor') === '1');
  assert.ok(lockedFloor1);
  lockedFloor1.dispatchEvent({ type: 'click', clientX: 640, clientY: 360, stopPropagation() {} });
  assert.deepEqual(confirmed, upperMove);
});
