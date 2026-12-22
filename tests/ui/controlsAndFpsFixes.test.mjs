// Focused UI regression tests for #11858 (FPS pointer-lock <button> focus trap,
// [E] reticle interaction prompt, FPS keybinds in Options -> Controls) and the
// standard rebindable Controls menu with module hide/show/extra customization.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

function makeFpsProjection(overrides = {}) {
  return {
    screen: 'play',
    status: { area: 'E1M1 Hangar', campaign: 'Doom Cover' },
    skin: { layoutPreset: 'fps_bar' },
    position: { continuous: true, x: 10, y: 12, z: 0, yaw: 0 },
    clock: { mode: 'real_time', paused: false },
    camera: {
      controls: 'fps',
      primaryAction: 'shoot_pistol',
      mouseSensitivity: 0.18,
    },
    party: [{ name: 'Marine', tracks: [{ id: 'hp', name: 'HP', current: 100, max: 100 }] }],
    slices: { world_interaction: null },
    controls: {
      bindings: {},
      hide: [],
      show: [],
      extra: [],
    },
    ...overrides,
  };
}

test('#11858 FPS pointer-lock clears <button> focus trap so WASD and E work immediately after clicking Look button', async () => {
  const { root, win, doc } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish(makeFpsProjection());
  const viewSurface = root.querySelector('.gb-view-surface');
  assert.equal(viewSurface.getAttribute('tabindex'), '-1', 'viewSurface should be focusable with tabindex=-1');

  // Simulate clicking the HUD mouselook button (which leaves focus on a <button> before acquirePointerLock runs).
  const mouselookBtn = root.querySelector('.gb-mouselook-btn');
  assert.ok(mouselookBtn, 'Expected mouselook button in fps_bar');
  mouselookBtn.click();

  // Even if the browser kept document.activeElement on the button, acquirePointerLock blurred it / focused viewSurface.
  assert.notEqual(doc.activeElement, mouselookBtn, 'acquirePointerLock must clear focus off <button>');

  // Also test worst-case: a keydown event whose ev.target is STILL a <button> while pointer-locked must NOT be dropped!
  sent.length = 0;
  win.dispatchEvent({ type: 'keydown', code: 'KeyW', target: mouselookBtn });
  win.dispatchEvent({ type: 'keydown', code: 'KeyE', target: mouselookBtn });
  win.dispatchEvent({ type: 'keyup', code: 'KeyW', target: mouselookBtn });

  assert.deepEqual(
    sent.filter((cmd) => cmd.action === 'play').map((cmd) => cmd.command),
    ['hold forward', 'use', 'release forward'],
    'WASD and E must fire even if ev.target is a HUD <button> during FPS/pointer-lock play',
  );

  mounted.dispose?.();
});

test('#11858 Reticle interaction prompt renders world_interaction.focused and updates dynamically with rebound interact key', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish(makeFpsProjection({
    slices: {
      world_interaction: {
        focused: { id: 'airlock_door', name: 'Airlock Door', label: 'Open Airlock', kind: 'door', in_reach: true, locked: false },
      },
    },
  }));

  const prompt = root.querySelector('.gb-reticle-prompt');
  assert.ok(prompt, 'Reticle prompt element should exist inside viewport');
  assert.equal(prompt.hidden, false, 'Reticle prompt must be visible when focused target exists');
  assert.match(prompt.allText(), /E.*Open Airlock/);

  // Rebind interact to KeyF -> prompt badge updates to F!
  publish(makeFpsProjection({
    controls: { bindings: { interact: 'KeyF' }, hide: [], show: [], extra: [] },
    slices: {
      world_interaction: {
        focused: { id: 'airlock_door', name: 'Airlock Door', label: 'Open Airlock', kind: 'door', in_reach: true, locked: true },
      },
    },
  }));
  assert.match(prompt.allText(), /F.*Open Airlock.*\(Locked\)/);

  // Clear focus -> prompt hides cleanly.
  publish(makeFpsProjection({ slices: { world_interaction: { focused: null } } }));
  assert.equal(prompt.hidden, true);

  mounted.dispose?.();
});

test('Standard Controls menu adapts to FPS vs standard mode, honors module hide/show/extra, and supports live rebinding + conflict clearing', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const { resolveControls, formatKeyCode } = await import('../../src/ui/controlsRegistry.js');

  assert.equal(formatKeyCode('KeyW'), 'W');
  assert.equal(formatKeyCode('ShiftLeft'), 'Left Shift');
  assert.equal(formatKeyCode(''), 'Unbound');

  // 1. FPS mode auto-hides turn_left/turn_right and shows interact/primary_action/mouselook.
  const fpsList = resolveControls(makeFpsProjection());
  assert.ok(fpsList.some((c) => c.id === 'interact' && c.code === 'KeyE'));
  assert.ok(fpsList.some((c) => c.id === 'primary_action'));
  assert.ok(fpsList.some((c) => c.id === 'mouselook'));
  assert.ok(!fpsList.some((c) => c.id === 'turn_left'), 'FPS mode should auto-hide turn_left');
  assert.ok(!fpsList.some((c) => c.id === 'turn_right'), 'FPS mode should auto-hide turn_right');

  // 2. Module hide/show/extra customization works cleanly.
  const customView = makeFpsProjection({
    controls: {
      bindings: {},
      hide: ['inventory', 'workbench'],
      show: ['map'],
      extra: [
        { id: 'quick_medkit', label: 'Use Medkit', category: 'Doom', defaultKey: 'KeyH', command: 'use medkit', description: 'Heal immediately' },
      ],
    },
  });
  const customList = resolveControls(customView);
  assert.ok(!customList.some((c) => c.id === 'inventory'), 'Module hide must omit inventory');
  assert.ok(!customList.some((c) => c.id === 'workbench'), 'Module hide must omit workbench');
  assert.ok(customList.some((c) => c.id === 'map'), 'Module show must include map');
  assert.ok(customList.some((c) => c.id === 'quick_medkit' && c.code === 'KeyH' && c.category === 'Doom'));

  // 3. Mount full UI, press module extra control KeyH -> dispatches its command!
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });
  publish(customView);

  win.dispatchEvent({ type: 'keydown', code: 'KeyH', target: root });
  assert.ok(sent.some((c) => c.action === 'play' && c.command === 'use medkit'), 'Module extra control must dispatch its command');

  // 4. Open Menu -> Options -> Controls, click Interact bind button, rebind to KeyW (conflict with move_forward!)
  const menuBtn = root.querySelector('[data-focus-key="status:menu"]') ?? root.querySelectorAll('button').find((b) => /Menu/i.test(b.textContent));
  assert.ok(menuBtn, 'Menu button should exist');
  menuBtn.click();

  const controlsTab = root.querySelector('[data-opt-tab="controls"]');
  assert.ok(controlsTab, 'Controls tab should exist');
  const interactBtn = root.querySelector('[data-control-id="interact"]');
  assert.ok(interactBtn, 'Interact bind button should render in Controls tab');

  sent.length = 0;
  interactBtn.click();
  // Capture KeyW -> should unbind move_forward (conflict) and bind interact to KeyW!
  win.dispatchEvent({ type: 'keydown', code: 'KeyW', target: interactBtn });
  assert.deepEqual(
    sent.filter((c) => c.action === 'set-keybind'),
    [
      { action: 'set-keybind', id: 'move_forward', code: '' },
      { action: 'set-keybind', id: 'interact', code: 'KeyW' },
    ],
  );

  // 5. Capture + Escape cancels without closing the menu or sending set-keybind!
  sent.length = 0;
  interactBtn.click();
  win.dispatchEvent({ type: 'keydown', code: 'Escape', target: interactBtn });
  assert.equal(sent.filter((c) => c.action === 'set-keybind').length, 0);

  mounted.dispose?.();
});

test('#11859 Single KeyE / KeyP press with a matching HUD panel hotkey dispatches command exactly once (no double-toggle)', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish(makeFpsProjection({
    slices: {
      party: [{ name: 'Marine' }],
      panels: [
        {
          id: 'e1m1_hud',
          title: 'UAC Status Bar',
          source: 'party',
          placement: 'hud',
          dock: 'bottom_hotbar',
          body: [
            {
              kind: 'actions',
              actions: [
                { label: 'Use', command: 'use', key: 'E' },
                { label: 'Superhot', command: 'superhot toggle', key: 'P' },
                { label: 'Fist', command: 'hotbar 1', key: '1' },
              ],
            },
          ],
        },
      ],
    },
  }));

  sent.length = 0;
  win.dispatchEvent({ type: 'keydown', code: 'KeyE', key: 'e', target: root });
  win.dispatchEvent({ type: 'keydown', code: 'KeyP', key: 'p', target: root });
  win.dispatchEvent({ type: 'keydown', code: 'Digit1', key: '1', target: root });

  assert.deepEqual(
    sent.filter((c) => c.action === 'play').map((c) => c.command),
    ['use', 'superhot toggle', 'hotbar 1'],
    'HUD panel [data-key] hotkeys must stopImmediatePropagation so main.js does not dispatch the same command a second time',
  );

  mounted.dispose?.();
});

test('#11865 Clicking a non-modal HUD panel button blurs it and Space triggers module extra hotkey instead of re-clicking the button', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    screen: 'play',
    status: { area: 'Puzzle Board', x: 3, y: 2, facing: 'north' },
    movementMode: 'grid',
    camera: { preset: 'overhead', projection: 'orthographic' },
    skin: { layoutPreset: 'widescreen_bar', showControls: false, showPortraits: false, showHotbar: false },
    controls: {
      extra: [
        { id: 'grab_drop', label: 'Grab / Drop', command: 'grab', defaultKey: 'Space', category: 'Actions' },
      ],
    },
    keybinds: {},
    slices: {
      party: [{ name: 'Marine' }],
      panels: [
        {
          id: 'puzzle_hud',
          title: 'Board HUD',
          source: 'party',
          placement: 'hud',
          dock: 'center_hud',
          body: [
            {
              kind: 'actions',
              actions: [
                { label: 'Restart', command: 'restart_room' },
              ],
            },
          ],
        },
      ],
    },
    party: [{ name: 'Scout', tracks: [{ id: 'hp', name: 'HP', current: 10, max: 10 }] }],
    log: [],
    slots: [],
  });

  const restartBtn = root.querySelectorAll('button').find((b) => /Restart/i.test(b.textContent));
  assert.ok(restartBtn, 'HUD Restart action button should render');

  sent.length = 0;
  restartBtn.click();
  assert.deepEqual(
    sent.filter((c) => c.action === 'play').map((c) => c.command),
    ['restart_room'],
    'Clicking HUD button should dispatch its command',
  );
  assert.notEqual(document.activeElement, restartBtn, 'Clicking a placement="hud" button must blur it so focus is not trapped');

  // Even if focus somehow lands on a non-modal HUD button again, pressing Space in turn-based play
  // must fire the campaign.controls.extra Space binding instead of re-clicking the button.
  restartBtn.focus();
  sent.length = 0;
  let prevented = false;
  win.dispatchEvent({
    type: 'keydown',
    code: 'Space',
    key: ' ',
    target: restartBtn,
    preventDefault: () => { prevented = true; },
  });
  assert.equal(prevented, true, 'Space during non-modal turn-based play must prevent native button re-click');
  assert.deepEqual(
    sent.filter((c) => c.action === 'play').map((c) => c.command),
    ['grab'],
    'Space must trigger the extra Space binding (grab) rather than re-triggering Restart',
  );

  mounted.dispose?.();
});

test('#11864 Overhead board hover tooltip shows occupant name, coordinates, and held marker', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    screen: 'play',
    status: { area: 'Puzzle Board', x: 3, y: 2, facing: 'north' },
    movementMode: 'grid',
    camera: {
      preset: 'overhead',
      projection: 'orthographic',
      orthoGrid: { u0: 0, v0: 1, duDx: 0.1, dvDx: 0, duDy: 0, dvDy: -0.1, width: 10, height: 10 },
    },
    objects: [
      { id: 'crate_1', name: 'Oak Crate', x: 2, y: 3, width: 1, height: 1, attached: true },
    ],
    actors: [
      { id: 'golem', name: 'Stone Golem', x: 5, y: 4 },
    ],
    party: [{ name: 'Scout', tracks: [{ id: 'hp', name: 'HP', current: 10, max: 10 }] }],
    log: [],
    slots: [],
  });

  const viewSurface = root.querySelector('.gb-view-surface');
  const tooltip = root.querySelector('.gb-board-tooltip');
  assert.ok(viewSurface && tooltip, 'Viewport surface and board tooltip should exist');
  viewSurface.getBoundingClientRect = () => ({ left: 0, top: 0, width: 1000, height: 1000 });

  // Hover cell (2, 3): u = 0.25 -> clientX = 250, v = 0.65 -> clientY = 350.
  viewSurface.dispatchEvent({ type: 'mousemove', clientX: 250, clientY: 350 });
  assert.equal(tooltip.hidden, false);
  assert.equal(tooltip.textContent, 'Oak Crate [2, 3] · held');

  // Hover cell (5, 4): u = 0.55 -> clientX = 550, v = 0.55 -> clientY = 450.
  viewSurface.dispatchEvent({ type: 'mousemove', clientX: 550, clientY: 450 });
  assert.equal(tooltip.hidden, false);
  assert.equal(tooltip.textContent, 'Stone Golem [5, 4]');

  // Hover empty cell (0, 0) hides tooltip.
  viewSurface.dispatchEvent({ type: 'mousemove', clientX: 50, clientY: 50 });
  assert.equal(tooltip.hidden, true);

  mounted.dispose?.();
});

test('#11872 Opening Inventory (packs.open) immediately unlocks FPS pointer lock and closing restores click-to-lock', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  // 1. Start in FPS play and acquire pointer lock via viewport click.
  publish(makeFpsProjection({ packs: { open: null, spaces: 12, members: [] } }));
  const viewSurface = root.querySelector('.gb-view-surface');
  assert.ok(viewSurface, 'viewSurface should exist');
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0 });
  assert.equal(document.pointerLockElement, viewSurface, 'Clicking viewport in FPS mode should acquire pointer lock');

  // 2. Open Inventory via projection.packs.open = 0 (without legacy projection.inventory.open).
  publish(makeFpsProjection({ packs: { open: 0, spaces: 12, members: [] } }));
  assert.equal(document.pointerLockElement, null, 'Opening Inventory (packs.open = 0) must release FPS pointer lock');

  // While Inventory is open, clicking viewSurface must NOT re-acquire pointer lock or fire primary weapon.
  sent.length = 0;
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0 });
  assert.equal(document.pointerLockElement, null, 'Viewport clicks must not re-lock pointer while Inventory is open');
  assert.equal(sent.filter((c) => c.action === 'play').length, 0, 'Viewport clicks must not fire weapon while Inventory is open');

  // 3. Close Inventory (packs.open = null) -> clicking viewport cleanly re-acquires pointer lock.
  publish(makeFpsProjection({ packs: { open: null, spaces: 12, members: [] } }));
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0 });
  assert.equal(document.pointerLockElement, viewSurface, 'Closing Inventory must restore click-to-lock FPS play');

  mounted.dispose?.();
});

test('#11882 Procedural viewmodel motion profiles, charge tremble, look sway, offset_x, hitstop, and reticle hit-marker', async () => {
  const { root } = createDomShim();
  const { computeProceduralMotion, createViewmodel } = await import('../../src/ui/panels/viewmodel.js');

  // 1. Pure non-linear motion profiles produce distinct anticipation -> snap -> recovery poses.
  const wind = computeProceduralMotion('slash_arc', 'windup', 0.8, 0.5, true, 100);
  const snap = computeProceduralMotion('slash_arc', 'effect', 0.5, 0.5, false, 150);
  const rec = computeProceduralMotion('slash_arc', 'recovery', 0.2, 0.0, false, 200);
  assert.ok(wind.tx > 15 && wind.rot > 10, `slash_arc windup should coil right/up, got ${JSON.stringify(wind)}`);
  assert.ok(snap.tx < -20 && snap.rot < -20 && snap.skew > 0, `slash_arc effect should snap left with skew, got ${JSON.stringify(snap)}`);
  assert.ok(rec.tx < 0 && Math.abs(rec.tx) < Math.abs(snap.tx), `slash_arc recovery should settle back toward 0, got ${JSON.stringify(rec)}`);

  // High charge (>= 0.75) adds live pullback + high-frequency pixel tremble even with profile="none".
  const hiA = computeProceduralMotion('none', 'windup', 0.9, 0.95, true, 100);
  const hiB = computeProceduralMotion('none', 'windup', 0.9, 0.95, true, 125);
  assert.ok(hiA.tx > 5 && hiA.rot > 5, 'High charge should pull weapon back');
  assert.ok(hiA.tx !== hiB.tx || hiA.ty !== hiB.ty, 'High charge (>= 0.75) should produce pixel tremble across time');

  // Other profiles (thrust, overhead_slam, bow_draw, wand_recoil) all produce non-trivial motion.
  for (const prof of ['thrust', 'overhead_slam', 'bow_draw', 'wand_recoil']) {
    const p = computeProceduralMotion(prof, 'effect', 0.4, 0.3, false, 200);
    assert.ok(Math.abs(p.tx) + Math.abs(p.ty) + Math.abs(p.rot) > 5, `profile ${prof} should animate during effect`);
  }

  // 2. Mounted viewmodel applies offsetX, look-inertia sway, reticle hit-marker, and hitstop freeze.
  const surface = document.createElement('div');
  surface.clientHeight = 600;
  root.append(surface);
  const vmPanel = createViewmodel(surface);

  const baseView = (overrides = {}) => ({
    screen: 'play',
    camera: { controls: 'fps', yaw: 90, pitch: 0 },
    party: [{ name: 'Delver', tracks: [{ id: 'hp', name: 'HP', current: 30, max: 30 }] }],
    combatFeedback: { hitSeq: 0, hitStopMs: 0, hitMarker: true },
    viewmodel: {
      itemId: 'rules:sword',
      itemName: 'Iron Sword',
      sheet: {
        url: '/img/sword.png',
        width: 256,
        height: 64,
        frame: [64, 64],
        animations: {
          idle: { frames: [0], fps: 6, loop: true },
          effect: { frames: [1, 2, 3], fps: 12, loop: false },
        },
      },
      phase: 'idle',
      clip: 'idle',
      phaseElapsedMs: 0,
      phaseDurationMs: 0,
      moving: false,
      holding: false,
      charge: 0,
      scale: 1,
      bobAmplitude: 1,
      offsetX: 14,
      offsetY: -4,
      swayAmplitude: 1.2,
      motionProfile: 'slash_arc',
      lookYaw: 90,
      lookPitch: 0,
    },
    ...overrides,
  });

  vmPanel.render(baseView());
  const rig = surface.querySelector('.gb-viewmodel-rig');
  const motionWrap = surface.querySelector('.gb-viewmodel-motion');
  const hitMarker = surface.querySelector('.gb-hit-marker');
  assert.equal(rig.style.getPropertyValue('--gb-vm-offset-x'), '14%');
  assert.equal(rig.style.getPropertyValue('--gb-vm-offset-y'), '-4%');

  // Turn camera right by 18 degrees -> viewmodel lags left via look-inertia sway.
  vmPanel.render(baseView({
    camera: { controls: 'fps', yaw: 108, pitch: 6 },
    viewmodel: { ...baseView().viewmodel, lookYaw: 108, lookPitch: 6 },
  }));
  assert.match(motionWrap.style.transform, /translate\(-/, 'Turning right should create negative-X look-inertia sway');

  // Confirmed hit triggers reticle hit-marker and hit-stop freeze on the viewmodel transform.
  const hitView = baseView({
    combatFeedback: { hitSeq: 1, hitStopMs: 80, hitMarker: true },
    viewmodel: { ...baseView().viewmodel, phase: 'effect', clip: 'effect', phaseElapsedMs: 100, phaseDurationMs: 200 },
  });
  vmPanel.render(hitView);
  assert.ok(hitMarker.classList.contains('is-active'), 'Confirmed hit should activate .gb-hit-marker');
  const frozenTransform = motionWrap.style.transform;
  assert.ok(frozenTransform.length > 0, 'Active slash_arc effect should set procedural transform');

  // Immediately updating phaseElapsedMs during hitstop keeps transform frozen.
  vmPanel.render({
    ...hitView,
    viewmodel: { ...hitView.viewmodel, phaseElapsedMs: 195 },
  });
  assert.equal(motionWrap.style.transform, frozenTransform, 'Viewmodel transform should stay frozen during hitStopMs');

  vmPanel.dispose();
});

test('#12067 On a grid map the page sends a move only when the Game yields that key', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let publish = null;
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { publish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });
  const press = (bindings, code) => {
    publish({
      value: {
        screen: 'play',
        position: { name: 'Crypt', x: 1, y: 1, facing: 'north' },
        clock: { mode: 'turn_based', paused: false },
        controls: { bindings },
        party: [{ name: 'Ann', tracks: [] }],
        log: [],
      },
    });
    sent.length = 0;
    win.dispatchEvent({ type: 'keydown', code, target: root });
    return sent.filter((c) => c.action === 'play').map((c) => c.command);
  };

  // The Game's own key map still moves the party here, so the page must not.
  assert.deepEqual(press({ look: 'KeyP' }, 'KeyW'), []);
  assert.deepEqual(press({ look: 'KeyP' }, 'ArrowUp'), []);
  // These the Game yields: the control itself is rebound, or another took one of its keys.
  assert.deepEqual(press({ look: 'KeyP' }, 'KeyP'), ['look']);
  assert.deepEqual(press({ move_forward: 'KeyI' }, 'KeyI'), ['forward']);
  assert.deepEqual(press({ look: 'ArrowUp' }, 'KeyW'), ['forward']);

  mounted.dispose?.();
});

test('#12083 any open place stops the party walking on and offers Leave, whichever domain opened it', async () => {
  const { root } = createDomShim();
  const { createControls } = await import('../../src/ui/panels/controls.js');
  const sent = [];
  const controls = createControls((msg) => sent.push(msg), {});
  root.replaceChildren(controls.node);
  const labelled = (label) => root.querySelectorAll('button').find((node) => node.getAttribute('aria-label') === label);
  const leave = () => root.querySelectorAll('button').find((node) => node.allText() === 'Leave');
  const view = { screen: 'play', position: { x: 0, y: 0, facing: 'north' }, party: [], slices: {} };

  controls.render({ ...view, busy: false, openPlace: null });
  assert.equal(labelled('Forward').disabled, false);
  assert.equal(leave(), undefined);

  controls.render({ ...view, busy: true, openPlace: 'travel_service', slices: { travel_service: { text: 'Docks' } } });
  assert.equal(labelled('Forward').disabled, true);
  leave().dispatch('click');
  assert.equal(sent.at(-1).command, 'leave');
});
