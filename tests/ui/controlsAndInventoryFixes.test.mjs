import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';
import { element } from '../../src/ui/dom.js';

test('#12985 element() handles boolean attributes cleanly and tactical action buttons are enabled when ready_count > 0', async () => {
  const { root } = createDomShim({ rect: { width: 1440, height: 900 } });

  // Direct dom.js element() contract: false/null/undefined omit attribute; true sets empty boolean attribute.
  const enabledBtn = element('button', { disabled: false, hidden: false, title: undefined, 'data-x': null }, 'Go');
  assert.equal(enabledBtn.hasAttribute('disabled'), false);
  assert.equal(enabledBtn.disabled, false);
  assert.equal(enabledBtn.hasAttribute('hidden'), false);
  assert.equal(enabledBtn.hasAttribute('title'), false);
  assert.equal(enabledBtn.hasAttribute('data-x'), false);

  const disabledBtn = element('button', { disabled: true }, 'Wait');
  assert.equal(disabledBtn.hasAttribute('disabled'), true);
  assert.equal(disabledBtn.getAttribute('disabled'), '');
  assert.equal(disabledBtn.disabled, true);

  // Full UI: stepped tactics area with ready vs unready actions in Controls panel.
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    value: {
      screen: 'play',
      seed: 1,
      campaignName: 'Xeen',
      clock: { mode: 'stepped', paused: false },
      position: { name: 'Vertigo', x: 18, y: 27, facing: 'west' },
      map: '+--+\n|<<|\n+--+',
      slices: {
        tactics: {
          actions: [
            { id: 'shoot', name: 'Shoot', command: 'shoot', ready_count: 1, total_count: 6, ready_actors: ['Arturius'] },
            { id: 'strike', name: 'Strike', command: 'strike', ready_count: 0, total_count: 6, reason: 'No target in reach' },
          ],
        },
      },
      party: [{ name: 'Arturius', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }] }],
    },
  });

  const shootBtn = root.querySelector('button[data-command="shoot"]');
  const strikeBtn = root.querySelector('button[data-command="strike"]');
  assert.ok(shootBtn, 'Shoot tactical action button rendered');
  assert.ok(strikeBtn, 'Strike tactical action button rendered');
  assert.equal(shootBtn.disabled, false, 'ready_count > 0 tactical action must be enabled');
  assert.equal(shootBtn.hasAttribute('disabled'), false, 'enabled button must not carry disabled="false"');
  assert.equal(strikeBtn.disabled, true, 'ready_count === 0 tactical action must be disabled');

  shootBtn.click();
  assert.ok(sent.some((cmd) => cmd.action === 'play' && cmd.command === 'shoot'), 'clicking enabled Shoot dispatches play command');

  const countBefore = sent.length;
  strikeBtn.click();
  assert.equal(sent.length, countBefore, 'clicking disabled Strike dispatches nothing');

  ui.dispose();
});

test('#12986 Inventory paperdoll switches to dense 2-wide slot columns for 10+ slots and map bezel stays outside map heading', async () => {
  const { root } = createDomShim({ rect: { width: 1440, height: 900 } });
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const slotNames = [
    'Weapon', 'Missile', 'Shield', 'Body', 'Head', 'Hands', 'Ring 1',
    'Ring 2', 'Medal 1', 'Medal 2', 'Feet', 'Cloak', 'Amulet', 'Belt',
  ];
  publish({
    value: {
      screen: 'play',
      seed: 2,
      campaignName: 'Xeen',
      position: { name: 'Vertigo', x: 1, y: 1, facing: 'north' },
      map: '+--+\n|^^|\n+--+',
      packs: {
        open: 0,
        columns: 6,
        members: [{
          pack: [],
        }],
      },
      party: [{
        name: 'Arturius',
        class: 'Paladin',
        level: 1,
        experience: 0,
        tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }],
        slots: slotNames.map((name, i) => ({ id: `slot_${i}`, name, kinds: [], items: [null] })),
        worn: [],
      }],
    },
  });

  const doll = root.querySelector('.gb-doll');
  assert.ok(doll, 'paperdoll rendered');
  assert.equal(doll.classList.contains('gb-doll-dense'), true, '14 equipment slots enables gb-doll-dense 2-wide columns');
  assert.equal(root.querySelectorAll('.gb-slot').length, 14, 'all 14 slots rendered without omission');

  // R12986-1: .gb-inv-doll must not set overflow clipping that truncates .gb-doll-box's 100vmax panel shadow;
  // scrolling happens on .gb-slot-column instead.
  const fs = await import('node:fs');
  const lookCss = fs.readFileSync(new URL('../../src/ui/look.js', import.meta.url), 'utf8');
  assert.equal(/\.gb-inv-doll\s*\{[^}]*overflow/.test(lookCss), false, '.gb-inv-doll must not clip .gb-doll-box shadow');
  assert.equal(/\.gb-slot-column\s*\{[^}]*overflow-y:\s*auto/.test(lookCss), true, '.gb-slot-column scrolls tall equipment lists');

  // R12986-2: slot column scroll offset is preserved across same-member re-renders (so first click on a scrolled slot
  // does not reset scrollTop before the second click of double-click unequip) and resets on member change.
  const colsBefore = [...root.querySelectorAll('.gb-slot-column')];
  assert.equal(colsBefore.length, 2);
  colsBefore[1].scrollTop = 140;
  colsBefore[1].dispatchEvent({ type: 'scroll' });

  // Re-publish same member view (simulating projection refresh / first tap re-render)
  publish({
    value: {
      screen: 'play',
      seed: 2,
      campaignName: 'Xeen',
      position: { name: 'Vertigo', x: 1, y: 1, facing: 'north' },
      map: '+--+\n|^^|\n+--+',
      packs: { open: 0, columns: 6, members: [{ pack: [] }] },
      party: [{
        name: 'Arturius',
        class: 'Paladin',
        level: 1,
        experience: 0,
        tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }],
        slots: slotNames.map((name, i) => ({
          id: `slot_${i}`,
          name,
          kinds: ['armour'],
          items: [i === 13 ? { id: 'belt_1', name: 'Leather Belt', kind: 'armour', weight: 1 } : null],
        })),
        worn: [],
      }],
    },
  });

  const colsAfter = [...root.querySelectorAll('.gb-slot-column')];
  assert.equal(colsAfter[1].scrollTop, 140, 'scrolled slot column retains scrollTop across same-member re-renders');

  // Double-click (two taps) on the scrolled bottom item keeps scroll offset after first tap and unequips on second tap.
  const beltTile = root.querySelector('.gb-tile[data-place="1/slot_13/1"]');
  assert.ok(beltTile, 'scrolled bottom slot tile rendered');
  beltTile.dispatchEvent({ type: 'pointerdown', button: 0, clientX: 50, clientY: 50, preventDefault() {} });
  globalThis.window.dispatchEvent({ type: 'pointerup', clientX: 50, clientY: 50 });
  assert.equal([...root.querySelectorAll('.gb-slot-column')][1].scrollTop, 140, 'first tap preserves slot column scrollTop');
  const beltTile2 = root.querySelector('.gb-tile[data-place="1/slot_13/1"]');
  beltTile2.dispatchEvent({ type: 'pointerdown', button: 0, clientX: 50, clientY: 50, preventDefault() {} });
  globalThis.window.dispatchEvent({ type: 'pointerup', clientX: 50, clientY: 50 });
  assert.ok(sent.some((cmd) => cmd.action === 'play' && cmd.command === 'move 1/slot_13/1 1/pack'), 'second tap on scrolled item triggers quick unequip');

  // Map bezel sits inside .gb-map-body (separate from .gb-map-heading) so it never overlaps the area title.
  const mapBody = root.querySelector('.gb-map-body');
  const mapHeading = root.querySelector('.gb-map-heading');
  const mapBezel = root.querySelector('.gb-map-bezel');
  assert.ok(mapBody && mapHeading && mapBezel);
  assert.equal(mapBody.contains(mapBezel), true, 'bezel wraps .gb-map-body');
  assert.equal(mapBody.contains(mapHeading), false, 'heading stays outside bezel wrapper');

  ui.dispose();
});
