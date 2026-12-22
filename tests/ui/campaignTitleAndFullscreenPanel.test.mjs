// UI regression tests for module-owned Campaign Title Screen (campaign.title_screen)
// and fullscreen module panels (panel.placement: "fullscreen").
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

test('CampaignTitle screen renders branding, Continue, New Game setup options + party choice, Load, and Options modal', async () => {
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
    screen: 'campaigntitle',
    campaignName: 'The Crimson Spire',
    hasTitleScreen: true,
    controls: { bindings: {}, hide: [], show: [], extra: [] },
    titleScreen: {
      title: 'The Crimson Spire',
      subtitle: 'Into the Red Halls',
      tagline: 'v1.0',
      credits: 'Made with Rusty Tales.',
      layout: 'left',
      partyMode: 'choice',
      hasStartingParty: true,
      labels: {},
      hide: [],
      saves: [
        { slot: 'spire-1', campaignId: 'spire', campaignName: 'The Crimson Spire', areaName: 'Spire Gate', savedAt: '2026-12-17T13:00:00Z' },
      ],
      newGame: {
        title: 'Begin Expedition',
        allowSeed: true,
        options: [
          { id: 'difficulty', label: 'Difficulty', kind: 'select', default: 'normal', choices: [{ value: 'normal', label: 'Normal' }, { value: 'nightmare', label: 'Nightmare' }] },
          { id: 'ironman', label: 'Ironman', kind: 'toggle', default: false },
        ],
      },
    },
  });

  const screenNode = root.querySelector('.gb-campaign-title');
  assert.ok(screenNode, 'Campaign title screen should mount');
  assert.equal(screenNode.dataset.layout, 'left');
  assert.match(screenNode.allText(), /The Crimson Spire/);

  // Continue loads the latest save for this campaign.
  const continueBtn = root.querySelector('[data-title-action="continue"]');
  assert.ok(continueBtn, 'Continue button should appear when campaign has saves');
  continueBtn.click();
  assert.deepEqual(sent.at(-1), { action: 'load', slot: 'spire-1' });

  // Clicking New Game opens the setup modal, allows toggling options + party choice + seed, and sends campaign-new-game.
  root.querySelector('[data-title-action="new-game"]').click();
  const ironmanInput = root.querySelector('[data-ng-option="ironman"]');
  assert.ok(ironmanInput, 'Toggle option input should render in New Game modal');
  ironmanInput.checked = true;
  ironmanInput.dispatchEvent({ type: 'change', target: ironmanInput });

  const customPartyBtn = root.querySelector('[data-party-choice="custom"]');
  assert.ok(customPartyBtn, 'Custom Party choice button should render for partyMode: choice');
  customPartyBtn.click();

  const seedInput = root.querySelector('[data-ng-seed]');
  seedInput.value = '999';
  seedInput.dispatchEvent({ type: 'input', target: seedInput });

  sent.length = 0;
  root.querySelector('[data-title-action="start-new-game"]').click();
  assert.deepEqual(sent, [
    {
      action: 'campaign-new-game',
      options: { difficulty: 'normal', ironman: true },
      partyMode: 'custom',
      seed: '999',
    },
  ]);

  // Options modal mounts settings cleanly and closes on Escape.
  root.querySelector('[data-title-action="options"]').click();
  assert.ok(root.querySelector('[data-opt-tab="controls"]'), 'Options modal on CampaignTitle must host Controls tab');
  win.dispatchEvent({ type: 'keydown', code: 'Escape', target: root });
  assert.equal(root.querySelector('.gb-ct-modal-backdrop').hidden, true);

  // Switch Campaign sends quit.
  sent.length = 0;
  root.querySelector('[data-title-action="back"]').click();
  assert.deepEqual(sent, [{ action: 'quit' }]);

  mounted.dispose?.();
});

test('Module panel with placement: "fullscreen" covers HUD chrome via data-fullscreen-panel and .gb-overlay-fullscreen', async () => {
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
    status: { area: 'Hall', campaign: 'Custom Forge' },
    skin: { layoutPreset: 'widescreen_bar' },
    slices: {
      scripts: { 'custom-mod': { needs_setup: true, prompt: 'Choose your virtue.' } },
      panels: [
        {
          id: 'custom-mod:setup_screen',
          module: 'custom-mod',
          title: 'Origin Selection',
          source: 'scripts',
          when: 'needs_setup',
          placement: 'fullscreen',
          body: [
            { kind: 'text', text: '{prompt}' },
            { kind: 'actions', actions: [{ label: 'Confirm', command: 'finish_setup' }] },
          ],
        },
      ],
    },
  });

  const frame = root.querySelector('.gb-frame');
  const overlayNode = root.querySelector('.gb-overlay');
  assert.equal(frame.dataset.fullscreenPanel, 'true', 'frame must flag data-fullscreen-panel="true"');
  assert.ok(overlayNode.classList.contains('gb-overlay-fullscreen'), 'overlay must carry .gb-overlay-fullscreen');
  assert.equal(overlayNode.hidden, false);

  // When panel closes (needs_setup -> false), fullscreen flag clears cleanly.
  publish({
    screen: 'play',
    status: { area: 'Hall', campaign: 'Custom Forge' },
    skin: { layoutPreset: 'widescreen_bar' },
    slices: {
      scripts: { 'custom-mod': { needs_setup: false } },
      panels: [
        {
          id: 'custom-mod:setup_screen',
          module: 'custom-mod',
          title: 'Origin Selection',
          source: 'scripts',
          when: 'needs_setup',
          placement: 'fullscreen',
          body: [{ kind: 'text', text: '{prompt}' }],
        },
      ],
    },
  });

  assert.equal(frame.dataset.fullscreenPanel, 'false');
  assert.equal(overlayNode.classList.contains('gb-overlay-fullscreen'), false);

  mounted.dispose?.();
});

test('Scene preparation cover activates with area label and lifts when projection.sceneCover.active clears', async () => {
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
    status: { area: 'Spire Gate', campaign: 'Spire' },
    skin: { layoutPreset: 'classic' },
    sceneCover: { active: true, label: 'Spire Gate' },
  });

  const cover = root.querySelector('.gb-scene-cover');
  assert.ok(cover, 'scene cover element should exist inside viewport');
  assert.equal(cover.dataset.active, 'true');
  assert.match(cover.allText(), /Preparing Spire Gate/);

  publish({
    screen: 'play',
    status: { area: 'Spire Gate', campaign: 'Spire' },
    skin: { layoutPreset: 'classic' },
    sceneCover: { active: false, label: null },
  });

  assert.equal(cover.dataset.active, 'false');
  assert.equal(cover.getAttribute('aria-hidden'), 'true');

  mounted.dispose?.();
});

// #11966: while the console is open, a click on a HUD button hands the keyboard back to it, so typed
// commands don't become hotkeys; a click inside a module panel keeps the panel's keys; and a screen
// change between play and combat (a `load` out of a fight) doesn't blur it.
test('The open console keeps the keyboard after HUD clicks and fights, and module panels keep theirs', async () => {
  const { root, userClick } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js?console-focus');
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });
  const panel = {
    id: 'custom-mod:camp',
    module: 'custom-mod',
    title: 'Camp',
    source: 'scripts',
    when: 'camping',
    body: [{ kind: 'actions', actions: [{ label: 'Rest', command: 'rest', key: 'R' }] }],
  };
  // A HUD panel docks among the movement controls, inside the HUD itself.
  const docked = {
    id: 'custom-mod:orders',
    module: 'custom-mod',
    title: 'Orders',
    source: 'scripts',
    when: 'camping',
    placement: 'hud',
    body: [{ kind: 'actions', actions: [{ label: 'Hold', command: 'hold', key: 'H' }] }],
  };
  const play = (camping, screen = 'play') => publish({
    screen,
    status: { area: 'Hall', campaign: 'Custom Forge' },
    slices: { scripts: { 'custom-mod': { camping } }, panels: [panel, docked] },
  });
  play(false);

  userClick(root.querySelector('.gb-cmd-toggle'));
  const command = root.querySelector('[aria-label="Console command"]');
  assert.equal(document.activeElement, command, 'opening the console focuses its input');

  userClick(root.querySelector('[title="Party status"]'));
  assert.equal(document.activeElement, command, 'a HUD button click hands the keyboard back to the open console');

  // The built-in hotbar is HUD too (the widescreen layout always shows it).
  publish({
    screen: 'play',
    status: { area: 'Hall', campaign: 'Custom Forge' },
    skin: { layoutPreset: 'widescreen_bar' },
    slices: {
      hotbar: { active_member: 1, slot_count: 10, members: [{ member: 1, name: 'Ash', slots: [{ slot: 1, kind: 'item', id: 'torch', label: 'Torch' }] }] },
      scripts: { 'custom-mod': { camping: false } },
      panels: [panel, docked],
    },
  });
  const slot = root.querySelector('[data-hotbar-slot="1"]');
  assert.ok(slot, 'the widescreen layout draws the hotbar');
  userClick(slot);
  assert.equal(document.activeElement, command, 'a hotbar slot click hands the keyboard back to the open console');

  play(false, 'combat');
  play(false, 'play');
  assert.equal(document.activeElement, command, 'play to combat and back keeps the console focused');

  play(true);
  const rest = root.querySelector('[data-panel="custom-mod:camp"]').querySelectorAll('button').find((button) => button.allText().includes('Rest'));
  assert.ok(rest, 'the module panel draws its Rest button');
  userClick(rest);
  assert.equal(document.activeElement, rest, 'a click inside a module panel leaves its keys with the panel');
  const hold = root.querySelector('[data-panel="custom-mod:orders"]').querySelectorAll('button').find((button) => button.allText().includes('Hold'));
  assert.ok(root.querySelector('.gb-controls').contains(hold), 'the HUD panel docks among the movement controls');
  userClick(hold);
  assert.notEqual(document.activeElement, command, 'a click inside a docked HUD panel leaves its keys with the panel, not the console');

  mounted.dispose?.();
});
