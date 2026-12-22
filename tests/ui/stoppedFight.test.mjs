// A fight that stopped partway through a turn's time offers one button, which takes it on (#12105).
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

const drawn = async (stopped) => {
  createDomShim();
  const { createControls } = await import('../../src/ui/panels/controls.js');
  const sent = [];
  const controls = createControls((payload) => sent.push(payload), {});
  controls.render({ screen: 'combat', party: [], fight: { done: false, stopped, members: [], decision: null, events: [], log: [] } });
  return { sent, text: controls.node.querySelector('.gb-muted')?.textContent ?? '', button: controls.node.querySelector('[data-focus-key="combat:go-on"]') };
};

test('a stopped fight can be taken on from its button', async () => {
  const { sent, button } = await drawn(true);
  assert.ok(button);
  button.click();
  assert.deepEqual(sent, [{ action: 'combat-continue' }]);
});

test('a fight that is only advancing says so and has no such button', async () => {
  const { button, text } = await drawn(false);
  assert.equal(button, null);
  assert.match(text, /Combat is advancing/);
});
