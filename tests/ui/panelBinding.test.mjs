// What pressing a module panel board's cell does (src/ui/panels/panelBinding.js),
// run by `node --test` from PanelTests. No DOM: the renderer acts on these answers.
import test from 'node:test';
import assert from 'node:assert/strict';
import { child, commandTemplate, pressCell, rememberBucket, resolveTabs, scope, svgShapes, template } from '../../src/ui/panels/panelBinding.js';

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

test('commandTemplate quotes multi-word values without double-wrapping already quoted templates', () => {
  const from = scope({ member: 'Sir Roland', spell: 'fireball', item: 'O\'Brien\'s "Best" Blade' }, {});
  assert.deepEqual(commandTemplate('cast {member} {spell}', from), { text: 'cast "Sir Roland" fireball', missing: false });
  assert.deepEqual(commandTemplate('cast "{member}" {spell}', from), { text: 'cast "Sir Roland" fireball', missing: false });
  assert.deepEqual(commandTemplate('equip {member} {item}', from), { text: 'equip "Sir Roland" "O\'Brien\'s \\"Best\\" Blade"', missing: false });
  assert.equal(commandTemplate('cast {missing} {spell}', from).missing, true);
});

test('resolveTabs drives dynamic tabs from a projection list and preserves remembered key', () => {
  const schools = [
    { id: 'fire', name: 'Fire Magic', spells: [{ id: 'torch', name: 'Torch Light' }] },
    { id: 'water', name: 'Water Magic', spells: [{ id: 'awaken', name: 'Awaken' }] },
  ];
  const control = { kind: 'tabs', items: 'schools', id: 'id', title: '{name}', body: [{ kind: 'list', items: 'spells', label: '{name}' }] };
  const root = scope({ schools }, {});

  const initial = resolveTabs(control, root, undefined);
  assert.equal(initial.chosenIndex, 0);
  assert.equal(initial.activeKey, 'fire');
  assert.equal(initial.pages.length, 2);
  assert.equal(initial.pages[1].title, 'Water Magic');

  const remembered = resolveTabs(control, root, 'water');
  assert.equal(remembered.chosenIndex, 1);
  assert.equal(remembered.activeItem.id, 'water');
});

test('svgShapes normalizes coordinate shapes and skips unsafe tags', () => {
  const shapes = [
    { kind: 'rect', x: 0, y: 0, width: 100, height: 100, fill: '#112233' },
    { kind: 'circle', cx: 50, cy: 50, r: 4, fill: '#ffaa00', stroke_width: 1.5 },
    { kind: 'polygon', points: '50,40 54,50 46,50', fill: '#ffffff' },
    { kind: 'text', x: 10, y: 12, text: 'N', fill: '#eeeeee', font_size: 10 },
    { kind: 'script', text: 'nope' },
  ];
  const out = svgShapes({ kind: 'svg', view_box: '0 0 100 100', shapes: 'minimap' }, scope({ minimap: shapes }, {}));
  assert.equal(out.length, 4);
  assert.equal(out[0].tag, 'rect');
  assert.equal(out[0].attrs.fill, '#112233');
  assert.equal(out[1].attrs['stroke-width'], '1.5');
  assert.equal(out[3].tag, 'text');
  assert.equal(out[3].text, 'N');
});

test('rememberBucket keys panel memory by the configured projection path', () => {
  assert.equal(rememberBucket({ remember_by: 'selected_member' }, scope({ selected_member: 'Sir Roland' }, {})), 'Sir Roland');
  assert.equal(rememberBucket({}, scope({ selected_member: 'Sir Roland' }, {})), '');
});
