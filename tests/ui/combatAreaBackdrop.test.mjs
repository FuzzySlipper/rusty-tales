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
