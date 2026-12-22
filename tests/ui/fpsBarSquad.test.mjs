// UI regression tests for #11868: compact squad roster strip in fps_bar and
// ruleset-agnostic lead / squad stance controls in controlsRegistry.js + main.js.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

test('#11868 fps_bar stays solo for 1 member, renders compact squad strip + stances for 4 members, and binds F1-F4 / Z-V', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const { resolveControls } = await import('../../src/ui/controlsRegistry.js');

  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });

  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  // 1. Solo campaign (party.length === 1): squad strip hidden, squad controls hidden.
  const soloView = {
    screen: 'play',
    status: { area: 'Hangar', campaign: 'Solo FPS' },
    skin: { layoutPreset: 'fps_bar' },
    position: { continuous: true },
    camera: { controls: 'fps', hotbarItems: [] },
    clock: { mode: 'real_time' },
    squad: { activeLeader: 0, stance: 'follow', companionsEnabled: false },
    party: [
      { name: 'Solo Marine', tracks: [{ id: 'hp', name: 'HEALTH', current: 100, max: 100 }] },
    ],
  };
  publish(soloView);

  const fpsBar = root.querySelector('.gb-fps-bar');
  const squadStrip = root.querySelector('.gb-fpsbar-squad');
  assert.equal(fpsBar.dataset.squad, 'false');
  assert.equal(squadStrip.hidden, true);
  const soloCtrlIds = resolveControls(soloView).map((c) => c.id);
  assert.ok(!soloCtrlIds.includes('lead_1'), 'Solo FPS must not expose lead_1');
  assert.ok(!soloCtrlIds.includes('squad_hold'), 'Solo FPS must not expose squad_hold');

  // 2. 4-member fireteam in fps_bar: compact squad strip + stances + active pointman highlight!
  const squadView = {
    screen: 'play',
    status: { area: 'Hangar', campaign: 'Fireteam' },
    skin: { layoutPreset: 'fps_bar' },
    position: { continuous: true },
    camera: { controls: 'fps', hotbarItems: [] },
    clock: { mode: 'real_time' },
    squad: { activeLeader: 1, stance: 'hold', companionsEnabled: true },
    party: [
      { name: 'Alpha', portraitState: 'normal', tracks: [{ id: 'hp', name: 'HP', current: 90, max: 100 }, { id: 'armor', name: 'ARMOR', current: 50, max: 100 }] },
      { name: 'Bravo', portraitState: 'hurt', tracks: [{ id: 'hp', name: 'HP', current: 65, max: 100 }, { id: 'armor', name: 'ARMOR', current: 25, max: 100 }] },
      { name: 'Charlie', portraitState: 'normal', tracks: [{ id: 'hp', name: 'HP', current: 100, max: 100 }] },
      { name: 'Delta', portraitState: 'dead', down: true, tracks: [{ id: 'hp', name: 'HP', current: 0, max: 100 }] },
    ],
  };
  publish(squadView);

  assert.equal(fpsBar.dataset.squad, 'true');
  assert.equal(squadStrip.hidden, false);
  const tiles = root.querySelectorAll('.gb-fpsbar-squad-tile');
  assert.equal(tiles.length, 4);
  assert.equal(tiles[1].classList.contains('is-leader'), true, 'Active pointman tile (index 1) must have .is-leader');
  assert.equal(tiles[0].classList.contains('is-leader'), false);
  assert.equal(tiles[3].classList.contains('is-down'), true, 'Downed squadmate tile must have .is-down');

  const holdBtn = root.querySelector('[data-stance="hold"]');
  assert.ok(holdBtn?.classList.contains('is-active'), 'Active squad stance button must carry .is-active');

  // Clicking tile 0 dispatches `lead 1`.
  sent.length = 0;
  tiles[0].click();
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'lead 1' });

  // Clicking Focus stance button dispatches `squad focus`.
  const focusBtn = root.querySelector('[data-stance="focus"]');
  focusBtn.click();
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'squad focus' });

  // Keyboard bindings in multi-member FPS: F3 -> `lead 3`, KeyZ -> `squad follow`, KeyV -> `squad focus`.
  const squadCtrlIds = resolveControls(squadView).map((c) => c.id);
  assert.ok(squadCtrlIds.includes('lead_1') && squadCtrlIds.includes('lead_4'));
  assert.ok(squadCtrlIds.includes('squad_follow') && squadCtrlIds.includes('squad_focus'));

  sent.length = 0;
  win.dispatchEvent({ type: 'keydown', code: 'F3', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'lead 3' });

  win.dispatchEvent({ type: 'keydown', code: 'KeyZ', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'squad follow' });

  win.dispatchEvent({ type: 'keydown', code: 'KeyV', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'squad focus' });

  mounted.dispose?.();
});
