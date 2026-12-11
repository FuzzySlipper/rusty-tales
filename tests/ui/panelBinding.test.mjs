// What pressing a module panel board's cell does (src/ui/panels/panelBinding.js),
// run by `node --test` from PanelTests. No DOM: the renderer acts on these answers.
import test from 'node:test';
import assert from 'node:assert/strict';
import { child, pressCell, scope, template } from '../../src/ui/panels/panelBinding.js';

const source = { positions: [{ at: [0, -1], member: 'Hale', label: 'front' }, { at: [0, 0], member: null, label: 'commander', roles: ['commander'] }], locked: false };
const picked = { ...source.positions[0], row: -1, col: 0 };
const commander = { ...source.positions[1], row: 0, col: 0 };
const gap = { row: 1, col: 0 };

function press(place, cell, { confirming, names = {} } = {}) {
  const control = { kind: 'grid', cells: 'positions', row: 'at.1', col: 'at.0', label: '{member}', pick: 'mover', place };
  const here = child(scope(source, { mover: picked, ...names }), cell);
  return pressCell(control, here, { picked, cell, filled: Boolean(cell.member), confirming, key: `c${cell.row}.${cell.col}` });
}

const place = { label: 'Move {from.member} here', command: 'formation place {from.member} {to.at.0},{to.at.1}' };

test('placing on another cell sends the command with from and to read', () => {
  assert.deepEqual(press(place, commander), { kind: 'send', command: 'formation place Hale 0,0', label: 'Move Hale here', asked: false, question: undefined });
});

test('pressing the picked cell lets go and sends nothing', () => {
  assert.equal(press(place, picked).kind, 'unpick');
});

test('a place that asks first sends nothing until the second press on the same cell', () => {
  const asking = { ...place, confirm: 'Make {from.member} the {to.label}?' };
  const first = press(asking, commander);
  assert.equal(first.kind, 'ask');
  assert.equal(first.question, 'Make Hale the commander?');
  assert.equal(first.command, 'formation place Hale 0,0');
  assert.equal(press(asking, commander, { confirming: 'c-5.5' }).kind, 'ask', 'a question asked on another cell confirms nothing here');
  const second = press(asking, commander, { confirming: 'c0.0' });
  assert.equal(second.kind, 'send');
  assert.equal(second.command, 'formation place Hale 0,0');
  assert.equal(second.asked, true);
});

test('a place whose when or enabled does not hold sends nothing', () => {
  assert.equal(press({ ...place, when: '$.locked' }, commander).kind, 'none');
  assert.equal(press({ ...place, when: 'to.roles' }, commander).kind, 'send');
  assert.equal(press({ ...place, when: '!to.roles' }, commander).kind, 'none');
  assert.equal(press({ ...place, enabled: 'to.at' }, gap).kind, 'none', 'a gap is no position');
  assert.equal(press({ ...place, enabled: 'to.at', confirm: 'Sure?' }, gap, { confirming: 'c1.0' }).kind, 'none', 'confirming does not get past enabled');
});

test('a place whose command reads nothing sends nothing', () => {
  assert.equal(press({ ...place, command: 'formation place {from.member} {to.nowhere}' }, commander).kind, 'none');
});

test('without a pick, a cell with something in it is picked', () => {
  const control = { kind: 'grid', label: '{member}', pick: 'mover', place };
  const here = child(scope(source, {}), picked);
  assert.equal(pressCell(control, here, { picked: undefined, cell: picked, filled: true }).kind, 'pick');
  assert.equal(pressCell(control, here, { picked: undefined, cell: gap, filled: false }).kind, 'none');
});

test('text reads held names before rows and the source', () => {
  const from = child(scope(source, { mover: picked }), commander);
  assert.deepEqual(template('{mover.member} to {label} ({$.positions.0.label})', from), { text: 'Hale to commander (front)', missing: false });
  assert.equal(template('{member}', from).missing, true);
});
