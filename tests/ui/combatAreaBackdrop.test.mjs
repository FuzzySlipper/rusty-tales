// Focused tests for live-area first-person combat overlay projection & wall-clamped hitboxes (#13300).
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

createDomShim();
const { projectWorld, createCombatOverlay } = await import('../../src/ui/panels/combatOverlay.js');

test('#13300 projectWorld projects live area-backdrop combat spots accurately across cardinal yaws', () => {
  const aspect = 16 / 9;

  for (const [label, yaw, forward, right] of [
    ['north', 0, [0, 0, -1], [1, 0, 0]],
    ['east', 90, [1, 0, 0], [0, 0, 1]],
    ['south', 180, [0, 0, 1], [-1, 0, 0]],
    ['west', 270, [-1, 0, 0], [0, 0, -1]],
  ]) {
    const cam = [5.5, 1.5, 7.5];
    const fight = {
      presentation: 'first_person',
      firstPersonBackdrop: 'area',
      field: { width: 6, depth: 4 },
      camera: {
        orthographic: false,
        position: cam,
        yaw,
        pitch: 0,
        fov: 70,
        figureScale: 1,
      },
    };

    // Directly ahead on the camera centerline -> (0.5, 0.5).
    const center = projectWorld(
      cam[0] + forward[0] * 2,
      cam[1] + forward[1] * 2,
      cam[2] + forward[2] * 2,
      fight,
      aspect,
    );
    assert.ok(center, `${label}: expected center projection`);
    assert.ok(Math.abs(center.u - 0.5) < 1e-6, `${label}: expected u=0.5, got ${center.u}`);
    assert.ok(Math.abs(center.v - 0.5) < 1e-6, `${label}: expected v=0.5, got ${center.v}`);

    // Offset to camera's right -> u > 0.5.
    const toRight = projectWorld(
      cam[0] + forward[0] * 2 + right[0] * 0.5,
      cam[1],
      cam[2] + forward[2] * 2 + right[2] * 0.5,
      fight,
      aspect,
    );
    assert.ok(toRight && toRight.u > 0.5, `${label}: expected right offset u > 0.5, got ${toRight?.u}`);

    // Behind camera -> null.
    const behind = projectWorld(
      cam[0] - forward[0] * 2,
      cam[1],
      cam[2] - forward[2] * 2,
      fight,
      aspect,
    );
    assert.equal(behind, null, `${label}: expected behind-camera point to return null`);
  }
});

test('#13300 R13300-2 wall-clamped enemies scale hitboxes, rings, and floating text offsets without overlapping neighbors', () => {
  const host = document.createElement('div');
  host.clientWidth = 1280;
  host.clientHeight = 720;
  document.body.append(host);

  const picked = [];
  const strikeAction = {
    id: 'strike',
    name: 'Strike',
    isMove: false,
    targets: [{ id: 'foe_a' }, { id: 'foe_b' }],
  };
  const overlay = createCombatOverlay(host, {
    pickTarget: (id) => picked.push(id),
    setPreviewMove: () => {},
    confirmMove: () => {},
    getSelection: () => ({ action: strikeAction, unavailableAction: null, selectedTargets: [] }),
  });

  // Match the exact wall-clamped voxel case: 2 foes, wall 0.5 cells ahead, 70° FOV, frontDist=0.36, scale=0.263.
  const scale = 0.263;
  const frontDist = 0.36;
  const camY = 0.5;
  const groundY = camY - 0.5 * scale;
  const halfSpacing = (1.05 * scale) / 2;

  const view = {
    screen: 'combat',
    fight: {
      encounter: 'Slime Pack',
      presentation: 'first_person',
      firstPersonBackdrop: 'area',
      done: false,
      round: 1,
      field: { width: 6, depth: 4, hasGrid: false, terrain: [] },
      camera: {
        orthographic: false,
        position: [1.5, camY, 2.5],
        yaw: 180,
        pitch: 0,
        fov: 70,
        figureScale: scale,
      },
      decision: {
        actorId: 'hero',
        actions: [
          {
            id: 'strike',
            name: 'Strike',
            targets: [{ id: 'foe_a' }, { id: 'foe_b' }],
          },
        ],
      },
      members: [
        { id: 'hero', name: 'Hero', side: 0, defeated: false, escaped: false },
        {
          id: 'foe_a',
          name: 'Slime A',
          side: 1,
          defeated: false,
          escaped: false,
          value: 10,
          max: 10,
          worldPos: { x: 1.5 + halfSpacing, y: groundY, z: 2.5 + frontDist },
        },
        {
          id: 'foe_b',
          name: 'Slime B',
          side: 1,
          defeated: false,
          escaped: false,
          value: 10,
          max: 10,
          worldPos: { x: 1.5 - halfSpacing, y: groundY, z: 2.5 + frontDist },
        },
      ],
      events: [],
    },
  };

  overlay.render(view);

  const unitGroups = host.findAll((n) => n.getAttribute?.('data-unit-id'));
  assert.equal(unitGroups.length, 2, 'expected two enemy unit hitbox groups');

  const boxes = new Map();
  for (const g of unitGroups) {
    const id = g.getAttribute('data-unit-id');
    const rect = g.findAll((n) => n.tagName?.toLowerCase() === 'rect')[0];
    const ring = g.findAll((n) => n.tagName?.toLowerCase() === 'ellipse')[0];
    assert.ok(rect, `expected hitbox rect for ${id}`);
    assert.ok(ring, `expected ground ring ellipse for ${id}`);
    const x = Number(rect.getAttribute('x'));
    const y = Number(rect.getAttribute('y'));
    const w = Number(rect.getAttribute('width'));
    const h = Number(rect.getAttribute('height'));
    const cx = x + w / 2;
    const cy = y + h / 2;
    const rx = Number(ring.getAttribute('rx'));
    // Center Y must sit near the viewport vertical midline (~353px of 720px, NOT negative off-screen!).
    assert.ok(cy > 200 && cy < 520, `${id}: expected center Y inside viewport middle, got ${cy}`);
    assert.ok(w < 350, `${id}: expected scaled hitbox width (< 350px), got ${w}`);
    assert.ok(rx < 160, `${id}: expected scaled ground ring rx (< 160px), got ${rx}`);
    boxes.set(id, { x, y, w, h, cx, cy, rx, group: g });
  }

  const a = boxes.get('foe_a');
  const b = boxes.get('foe_b');
  // Neither hitbox may cover the other foe's center!
  assert.ok(b.x > a.cx || b.x + b.w < a.cx, `foe_b hitbox [${b.x}, ${b.x + b.w}] must not cover foe_a center ${a.cx}`);
  assert.ok(a.x > b.cx || a.x + a.w < b.cx, `foe_a hitbox [${a.x}, ${a.x + a.w}] must not cover foe_b center ${b.cx}`);
  // Clicking each unit group picks that exact foe.
  a.group.dispatch('click', { clientX: a.cx, clientY: a.cy, stopPropagation() {} });
  b.group.dispatch('click', { clientX: b.cx, clientY: b.cy, stopPropagation() {} });
  assert.deepEqual(picked, ['foe_a', 'foe_b']);

  // Floating text anchored above foe_a's head uses scaled headY and stays well below top clamp (not pinned to y=26).
  assert.equal(overlay.spawnOnMember('foe_a', '-4', 'damage'), true);
  const floats = host.findAll((n) => n.classList?.contains?.('gb-float-text'));
  assert.equal(floats.length, 1);
  const floatTop = Number.parseFloat(floats[0].style.top);
  assert.ok(floatTop > 120 && floatTop < 350, `expected scaled floating text top in (120, 350), got ${floatTop}`);

  overlay.dispose();
});

test('#13300 R13300-3 default first_person stage retains original multi-row hitbox and ring dimensions', () => {
  const host = document.createElement('div');
  host.clientWidth = 1280;
  host.clientHeight = 720;
  document.body.append(host);

  const foeIds = ['front_1', 'front_2', 'front_3', 'front_4', 'rear_1', 'rear_2'];
  const strikeAction = {
    id: 'strike',
    name: 'Strike',
    isMove: false,
    targets: foeIds.map((id) => ({ id })),
  };
  const overlay = createCombatOverlay(host, {
    pickTarget: () => {},
    setPreviewMove: () => {},
    confirmMove: () => {},
    getSelection: () => ({ action: strikeAction, unavailableAction: null, selectedTargets: [] }),
  });

  // Exact CombatScene.WorldSpotsFor default first_person 6x4 layout: 4 in front (z=2.65), 2 in rear (z=1.95).
  const members = [
    { id: 'hero', name: 'Hero', side: 0, defeated: false, escaped: false },
    { id: 'front_1', name: 'Goblin 1', side: 1, defeated: false, escaped: false, worldPos: { x: 1.68, y: 0, z: 2.65 } },
    { id: 'front_2', name: 'Goblin 2', side: 1, defeated: false, escaped: false, worldPos: { x: 2.56, y: 0, z: 2.65 } },
    { id: 'front_3', name: 'Goblin 3', side: 1, defeated: false, escaped: false, worldPos: { x: 3.44, y: 0, z: 2.65 } },
    { id: 'front_4', name: 'Goblin 4', side: 1, defeated: false, escaped: false, worldPos: { x: 4.32, y: 0, z: 2.65 } },
    { id: 'rear_1', name: 'Archer 1', side: 1, defeated: false, escaped: false, worldPos: { x: 2.675, y: 0, z: 1.95 } },
    { id: 'rear_2', name: 'Archer 2', side: 1, defeated: false, escaped: false, worldPos: { x: 3.725, y: 0, z: 1.95 } },
  ];

  overlay.render({
    screen: 'combat',
    fight: {
      encounter: 'Six Foes Stage',
      presentation: 'first_person',
      firstPersonBackdrop: 'stage',
      done: false,
      round: 1,
      field: { width: 6, depth: 4, hasGrid: false, terrain: [] },
      camera: { orthographic: false },
      decision: {
        actorId: 'hero',
        actions: [{ id: 'strike', name: 'Strike', targets: strikeAction.targets }],
      },
      members,
      events: [],
    },
  });

  const group3 = host.findAll((n) => n.getAttribute?.('data-unit-id') === 'front_3')[0];
  assert.ok(group3, 'expected front_3 unit group');
  const rect3 = group3.findAll((n) => n.tagName?.toLowerCase() === 'rect')[0];
  const ring3 = group3.findAll((n) => n.tagName?.toLowerCase() === 'ellipse')[0];
  const x3 = Number(rect3.getAttribute('x'));
  const y3 = Number(rect3.getAttribute('y'));
  const w3 = Number(rect3.getAttribute('width'));
  const h3 = Number(rect3.getAttribute('height'));
  const rx3 = Number(ring3.getAttribute('rx'));

  // Original unclamped dimensions: hitW ≈ 275 px, ring rx ≈ 115 px (must NOT shrink to 51 / 22 px).
  assert.ok(w3 > 250 && w3 < 300, `expected unclamped default-stage front_3 hitW (~275px), got ${w3}`);
  assert.ok(rx3 > 105 && rx3 < 130, `expected unclamped default-stage front_3 ring rx (~115px), got ${rx3}`);
  // Click at (765, 360) on front_3's visible sprite must lie strictly inside its hitbox.
  assert.ok(765 >= x3 && 765 <= x3 + w3, `expected x=765 inside front_3 hitbox [${x3}, ${x3 + w3}]`);
  assert.ok(360 >= y3 && 360 <= y3 + h3, `expected y=360 inside front_3 hitbox [${y3}, ${y3 + h3}]`);

  overlay.dispose();
});

test('#13300 R13300-3 live area camera clamps same-row corridor neighbors without shrinking front foes against rear foes', () => {
  const host = document.createElement('div');
  host.clientWidth = 1280;
  host.clientHeight = 720;
  document.body.append(host);

  const foeIds = ['front_1', 'front_2', 'front_3', 'front_4', 'rear_1', 'rear_2'];
  const strikeAction = {
    id: 'strike',
    name: 'Strike',
    isMove: false,
    targets: foeIds.map((id) => ({ id })),
  };
  const overlay = createCombatOverlay(host, {
    pickTarget: () => {},
    setPreviewMove: () => {},
    confirmMove: () => {},
    getSelection: () => ({ action: strikeAction, unavailableAction: null, selectedTargets: [] }),
  });

  // Live area camera facing north (yaw=0): 4 front foes at frontDist=1.5, 2 rear foes at backDist=2.05.
  const cam = [5.5, 0.5, 7.5];
  const frontZ = cam[2] - 1.5;
  const backZ = cam[2] - 2.05;
  const members = [
    { id: 'hero', name: 'Hero', side: 0, defeated: false, escaped: false },
    { id: 'front_1', name: 'Goblin 1', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 - 1.32, y: 0, z: frontZ } },
    { id: 'front_2', name: 'Goblin 2', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 - 0.44, y: 0, z: frontZ } },
    { id: 'front_3', name: 'Goblin 3', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 + 0.44, y: 0, z: frontZ } },
    { id: 'front_4', name: 'Goblin 4', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 + 1.32, y: 0, z: frontZ } },
    { id: 'rear_1', name: 'Archer 1', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 - 0.325, y: 0, z: backZ } },
    { id: 'rear_2', name: 'Archer 2', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 + 0.725, y: 0, z: backZ } },
  ];

  overlay.render({
    screen: 'combat',
    fight: {
      encounter: 'Six Foes Area',
      presentation: 'first_person',
      firstPersonBackdrop: 'area',
      done: false,
      round: 1,
      field: { width: 6, depth: 4, hasGrid: false, terrain: [] },
      camera: {
        orthographic: false,
        position: cam,
        yaw: 0,
        pitch: 0,
        fov: 70,
        figureScale: 1,
      },
      decision: {
        actorId: 'hero',
        actions: [{ id: 'strike', name: 'Strike', targets: strikeAction.targets }],
      },
      members,
      events: [],
    },
  });

  const groups = host.findAll((n) => n.getAttribute?.('data-unit-id'));
  const order = groups.map((g) => g.getAttribute('data-unit-id'));
  // Rear row must render before front row in SVG so front sprites stay clickable on top.
  assert.ok(
    order.indexOf('rear_2') < order.indexOf('front_3'),
    `expected rear row rendered before front row, got order ${order.join(', ')}`,
  );

  const group3 = groups.find((g) => g.getAttribute('data-unit-id') === 'front_3');
  const rect3 = group3.findAll((n) => n.tagName?.toLowerCase() === 'rect')[0];
  const ring3 = group3.findAll((n) => n.tagName?.toLowerCase() === 'ellipse')[0];
  const w3 = Number(rect3.getAttribute('width'));
  const rx3 = Number(ring3.getAttribute('rx'));
  // Front foe 3 must not be shrunk by rear_2 standing behind it (same-row neighbor dx ≈ 301px -> unclamped hitW ≈ 251px).
  assert.ok(w3 > 220, `expected front_3 hitW unaffected by rear_2 (> 220px), got ${w3}`);
  assert.ok(rx3 > 90, `expected front_3 ring rx unaffected by rear_2 (> 90px), got ${rx3}`);

  // Tight corridor: 4 same-row foes squeezed within halfWidth=0.38 still clamp cleanly to avoid overlapping centers.
  const tightMembers = [
    { id: 'hero', name: 'Hero', side: 0, defeated: false, escaped: false },
    { id: 't1', name: 'Rat 1', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 - 0.38, y: 0, z: frontZ } },
    { id: 't2', name: 'Rat 2', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 - 0.127, y: 0, z: frontZ } },
    { id: 't3', name: 'Rat 3', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 + 0.127, y: 0, z: frontZ } },
    { id: 't4', name: 'Rat 4', side: 1, defeated: false, escaped: false, worldPos: { x: 5.5 + 0.38, y: 0, z: frontZ } },
  ];
  overlay.render({
    screen: 'combat',
    fight: {
      encounter: 'Tight Corridor',
      presentation: 'first_person',
      firstPersonBackdrop: 'area',
      done: false,
      round: 1,
      field: { width: 6, depth: 4, hasGrid: false, terrain: [] },
      camera: {
        orthographic: false,
        position: cam,
        yaw: 0,
        pitch: 0,
        fov: 70,
        figureScale: 1,
      },
      decision: {
        actorId: 'hero',
        actions: [{ id: 'strike', name: 'Strike', targets: tightMembers.slice(1).map((m) => ({ id: m.id })) }],
      },
      members: tightMembers,
      events: [],
    },
  });

  const tightRects = host.findAll((n) => n.getAttribute?.('data-unit-id')).map((g) => {
    const r = g.findAll((n) => n.tagName?.toLowerCase() === 'rect')[0];
    const x = Number(r.getAttribute('x'));
    const w = Number(r.getAttribute('width'));
    return { id: g.getAttribute('data-unit-id'), x, w, cx: x + w / 2 };
  });
  for (const a of tightRects) {
    for (const b of tightRects) {
      if (a === b) continue;
      assert.ok(b.x > a.cx || b.x + b.w < a.cx, `${b.id} hitbox [${b.x}, ${b.x + b.w}] must not cover ${a.id} center ${a.cx}`);
    }
  }

  overlay.dispose();
});
