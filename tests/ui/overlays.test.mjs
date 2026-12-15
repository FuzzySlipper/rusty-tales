// Focused overlay rendering checks (src/ui/panels/overlays.js),
// run by `node --test` from PanelTests over a minimal DOM shim.
import test from 'node:test';
import assert from 'node:assert/strict';

function createDomShim() {
  class MockClassList {
    constructor(node) {
      this.node = node;
    }
    add(...names) {
      const current = (this.node.getAttribute('class') ?? '').split(/\s+/).filter(Boolean);
      for (const name of names) {
        if (name && !current.includes(name)) {
          current.push(name);
        }
      }
      this.node.setAttribute('class', current.join(' '));
    }
    remove(...names) {
      const current = (this.node.getAttribute('class') ?? '').split(/\s+/).filter((c) => c && !names.includes(c));
      this.node.setAttribute('class', current.join(' '));
    }
    toggle(name, force) {
      const has = this.contains(name);
      const want = force === undefined ? !has : Boolean(force);
      if (want) this.add(name);
      else this.remove(name);
      return want;
    }
    contains(name) {
      return (this.node.getAttribute('class') ?? '').split(/\s+/).includes(name);
    }
  }

  class MockNode {
    constructor(tag) {
      this.nodeType = 1;
      this.tagName = tag.toUpperCase();
      this.attributes = new Map();
      this.children = [];
      this.parentNode = null;
      this.listeners = new Map();
      this.style = { setProperty(k, v) { this[k] = String(v); }, removeProperty(k) { delete this[k]; } };
      this.dataset = {};
      this.disabled = false;
      this.hidden = false;
      this.value = '';
      this.title = '';
      this.textContent = '';
      this.classList = new MockClassList(this);
    }
    setAttribute(name, value) {
      this.attributes.set(name, String(value));
      if (name === 'disabled') {
        this.disabled = true;
      }
      if (name === 'title') {
        this.title = String(value);
      }
      if (name === 'value') {
        this.value = String(value);
      }
    }
    getAttribute(name) {
      return this.attributes.has(name) ? this.attributes.get(name) : null;
    }
    append(...nodes) {
      for (const child of nodes) {
        if (child === null || child === undefined || child === '') {
          continue;
        }
        if (typeof child === 'string' || typeof child === 'number') {
          this.textContent += String(child);
        } else {
          child.parentNode = this;
          this.children.push(child);
        }
      }
    }
    replaceChildren(...nodes) {
      this.children = [];
      this.textContent = '';
      this.append(...nodes);
    }
    addEventListener(type, fn) {
      if (!this.listeners.has(type)) {
        this.listeners.set(type, []);
      }
      this.listeners.get(type).push(fn);
    }
    removeEventListener(type, fn) {
      const list = this.listeners.get(type);
      if (!list) {
        return;
      }
      const index = list.indexOf(fn);
      if (index >= 0) {
        list.splice(index, 1);
      }
    }
    contains(other) {
      let cur = other;
      while (cur) {
        if (cur === this) {
          return true;
        }
        cur = cur.parentNode;
      }
      return false;
    }
    get firstChild() {
      return this.children[0] ?? null;
    }
    get allText() {
      return this.textContent + this.children.map((child) => child.allText).join('');
    }
    findAll(predicate) {
      const matches = [];
      const visit = (node) => {
        if (predicate(node)) {
          matches.push(node);
        }
        for (const child of node.children) {
          visit(child);
        }
      };
      visit(this);
      return matches;
    }
    querySelectorAll() {
      return [];
    }
    querySelector() {
      return null;
    }
  }

  globalThis.Node = MockNode;
  globalThis.document = {
    activeElement: null,
    createElement: (tag) => new MockNode(tag),
    createDocumentFragment: () => new MockNode('#fragment'),
    addEventListener: () => {},
    removeEventListener: () => {},
  };
  globalThis.window = {
    addEventListener: () => {},
    removeEventListener: () => {},
  };
  globalThis.requestAnimationFrame = (fn) => {
    fn();
    return 0;
  };
  globalThis.cancelAnimationFrame = () => {};
}

createDomShim();
const { createOverlay } = await import('../../src/ui/panels/overlays.js');

test('character sheet Tracks table renders track figure icons inline instead of stringifying DOM spans', () => {
  const overlay = createOverlay(() => {}, {
    open: () => {},
    close: () => {},
    scale: () => {},
    toggle: () => {},
    textScale: () => {},
  });

  overlay.render({
    screen: 'play',
    party: [
      {
        name: 'Alden',
        kind: 'Rifleman',
        level: 3,
        experience: 450,
        tracks: [
          {
            id: 'hp',
            name: 'Health',
            current: 18,
            max: 18,
            iconPicture: { url: '/art/icons/hp.png', width: 16, height: 16 },
          },
          {
            id: 'spirit',
            name: 'Spirit',
            current: 10,
            max: 10,
            iconPicture: { url: '/art/icons/spirit.png', width: 16, height: 16 },
          },
          {
            id: 'stamina',
            name: 'Stamina',
            current: 6,
            max: 6,
          },
        ],
        attributes: ['STR 14'],
        balances: {},
        equipment: [],
      },
    ],
  }, { kind: 'member', index: 0 });

  assert.equal(overlay.node.hidden, false);
  const fullText = overlay.node.allText;
  assert.doesNotMatch(fullText, /\[object /);

  const tables = overlay.node.findAll((node) => node.tagName === 'TABLE');
  assert.ok(tables.length >= 1, 'expected Tracks table');
  const tracksTable = tables[0];
  const cells = tracksTable.findAll((node) => node.tagName === 'TD');
  assert.equal(cells.length, 3);

  // First two tracks have icon spans rendered directly in normal <td> cells (not td.gb-act).
  for (const [index, expectedUrl, expectedLabel] of [
    [0, '/art/icons/hp.png', 'Health 18/18'],
    [1, '/art/icons/spirit.png', 'Spirit 10/10'],
  ]) {
    const td = cells[index];
    assert.equal(td.getAttribute('class'), null);
    const span = td.children[0];
    assert.equal(span?.tagName, 'SPAN');
    assert.ok(span.classList.contains('gb-sheet-icon-row'));
    const img = span.children[0];
    assert.equal(img?.tagName, 'IMG');
    assert.equal(img.getAttribute('src'), expectedUrl);
    assert.equal(img.getAttribute('width'), '16');
    assert.equal(img.getAttribute('height'), '16');
    assert.ok(img.classList.contains('gb-inline-icon'));
    assert.equal(span.textContent, expectedLabel);
  }

  // Track without icon still renders as plain text.
  assert.equal(cells[2].textContent, 'Stamina 6/6');

  overlay.dispose();
});

const { createInventory } = await import('../../src/ui/panels/inventory.js');

test('#11769 / #11765 / #11766 tabbed Options menu renders 5 tabs and declarative module options', () => {
  const sent = [];
  const overlay = createOverlay((payload) => sent.push(payload), {
    open: () => {},
    close: () => {},
    scale: () => {},
    toggle: () => {},
    textScale: () => {},
  });

  overlay.render({
    screen: 'play',
    verboseJournal: false,
    movementMode: 'step',
    movementModePicked: 'step',
    stepStride: 2,
    turnStepDegrees: 22.5,
    volumes: { music: 0.8, sound: 0.9, ambient: 0.7, ui: 1.0 },
    moduleOptions: [
      {
        id: 'hardcore',
        qualifiedId: 'enroth:hardcore',
        moduleId: 'enroth',
        moduleTitle: 'Enroth Rules',
        label: 'Hardcore Mode',
        description: 'Stronger foes.',
        kind: 'toggle',
        value: true,
        default: false,
      },
      {
        id: 'rate',
        qualifiedId: 'enroth:rate',
        moduleId: 'enroth',
        moduleTitle: 'Enroth Rules',
        label: 'Encounter Rate',
        kind: 'range',
        min: 0.5,
        max: 2.0,
        step: 0.25,
        value: 1.25,
        default: 1.0,
      },
    ],
  }, { kind: 'menu' });

  const tabs = overlay.node.findAll((n) => n.getAttribute('role') === 'tab');
  assert.equal(tabs.length, 5);
  assert.deepEqual(tabs.map((t) => t.getAttribute('data-opt-tab')), ['game', 'video', 'audio', 'controls', 'modules']);

  const modPanels = overlay.node.findAll((n) => n.getAttribute('data-opt-tab') === 'modules' && n.getAttribute('role') === 'tabpanel');
  assert.equal(modPanels.length, 1);
  assert.match(modPanels[0].allText, /Enroth Rules/);
  assert.match(modPanels[0].allText, /Hardcore Mode/);
  assert.match(modPanels[0].allText, /Encounter Rate/);

  overlay.dispose();
});

test('#11768 / #11767 Inventory polishes stats labels and renders multi-slot Tetris grid without coords when showCoords is false', () => {
  const inv = createInventory(() => {}, null);
  inv.render({
    screen: 'play',
    packs: {
      open: 0,
      shared: true,
      spaces: 60,
      columns: 10,
      showCoords: false,
      fillPanel: true,
      cells: [
        { id: 'plate', name: 'Plate Armor', kind: 'armour', weight: 20, width: 2, height: 3 },
        null,
        { id: 'ring', name: 'Gold Ring', kind: 'trinket', weight: 0.1, width: 1, height: 1 },
      ],
    },
    party: [
      {
        name: 'Roderick',
        race: 'Human',
        class: 'Knight',
        level: 2,
        experience: 1200,
        tracks: [{ id: 'hit_points', name: 'hit_points', current: 42, max: 42 }],
        derived: [{ name: 'armor_class', value: 18 }],
        attributes: ['might 16', 'intellect 11'],
        weight: 20.1,
        balances: { 'enroth-rules:gold': 250, 'enroth-rules:food': 12 },
        slots: [],
        worn: [],
      },
    ],
  });

  assert.equal(inv.node.hidden, false);
  const statLabels = inv.node.findAll((n) => n.classList.contains('gb-inv-stat-label')).map((n) => n.allText);
  assert.ok(statLabels.includes('Hit Points'), `Expected Title-Case 'Hit Points', got ${statLabels}`);
  assert.ok(statLabels.includes('Armor Class'), `Expected Title-Case 'Armor Class', got ${statLabels}`);
  assert.ok(statLabels.includes('Might'), `Expected Title-Case 'Might', got ${statLabels}`);
  assert.ok(statLabels.includes('Weight'), `Expected Title-Case 'Weight', got ${statLabels}`);
  assert.ok(statLabels.includes('Gold'), `Expected stripped Title-Case 'Gold', got ${statLabels}`);
  assert.ok(statLabels.includes('Food'), `Expected stripped Title-Case 'Food', got ${statLabels}`);

  const coords = inv.node.findAll((n) => n.classList.contains('gb-cell-coord'));
  assert.equal(coords.length, 0, 'showCoords: false should omit .gb-cell-coord labels');

  const multiTiles = inv.node.findAll((n) => n.classList.contains('gb-tile-multi'));
  assert.equal(multiTiles.length, 1);
  assert.equal(multiTiles[0].style.gridColumn, '1 / span 2');
  assert.equal(multiTiles[0].style.gridRow, '1 / span 3');
});

const { createSpellbook } = await import('../../src/ui/panels/spellbook.js');

test('#11772 Spellbook drawer assigns, highlights, casts, and clears per-character Quick Spells without casting on star click', () => {
  const sent = [];
  const sb = createSpellbook((payload) => sent.push(payload), { close: () => {} });
  const baseView = {
    screen: 'play',
    party: [
      {
        name: 'Serena',
        quickSpellId: null,
        quickSpellName: null,
        spells: [
          { id: 'rules:fire_bolt', name: 'Fire Bolt', school: 'fire', tier: 1, cost: 2, target: 'none', canCast: true },
          { id: 'rules:mend', name: 'Mend', school: 'fire', tier: 1, cost: 3, target: 'self', canCast: true },
        ],
      },
    ],
  };

  sb.render(baseView, { kind: 'spellbook', member: 0 });
  const starBtns = sb.node.findAll((n) => n.classList.contains('gb-sb-quick-btn'));
  assert.equal(starBtns.length, 2);
  assert.equal(starBtns[0].textContent, '☆');

  // Click star toggle on Fire Bolt -> sends quickspell set without casting.
  let stopped = false;
  for (const fn of starBtns[0].listeners.get('click') ?? []) {
    fn({ stopPropagation() { stopped = true; } });
  }
  assert.equal(stopped, true);
  assert.deepEqual(sent, [{ action: 'play', command: 'quickspell set 1 rules:fire_bolt' }]);

  // Re-render with Fire Bolt assigned as Quick Spell -> highlights card & shows header pill.
  sent.length = 0;
  sb.render({
    ...baseView,
    party: [{ ...baseView.party[0], quickSpellId: 'rules:fire_bolt', quickSpellName: 'Fire Bolt' }],
  }, { kind: 'spellbook', member: 0 });

  const quickCards = sb.node.findAll((n) => n.classList.contains('is-quick'));
  assert.equal(quickCards.length, 1);
  assert.equal(quickCards[0].getAttribute('data-spell-id'), 'rules:fire_bolt');

  const pills = sb.node.findAll((n) => n.classList.contains('gb-sb-quick-pill'));
  assert.equal(pills.length, 1);
  assert.match(pills[0].allText, /Quick: Fire Bolt/);

  const clearBtn = sb.node.findAll((n) => n.classList.contains('gb-sb-quick-clear'))[0];
  for (const fn of clearBtn.listeners.get('click') ?? []) {
    fn({ stopPropagation() {} });
  }
  assert.deepEqual(sent, [{ action: 'play', command: 'quickspell clear 1' }]);

  // Clicking another caster in the Spellbook header updates openState + ui.open so a subsequent hotbar projection refresh stays on that caster.
  let openedState = { kind: 'spellbook', member: 0 };
  const sentSwitch = [];
  const multiSb = createSpellbook((payload) => sentSwitch.push(payload), {
    close: () => {},
    open: (next) => {
      openedState = next;
      multiSb.render(twoCasterView, openedState);
    },
  });
  const twoCasterView = {
    screen: 'play',
    hotbar: { active_member: 1, members: [] },
    party: [
      { name: 'Roderick', spells: [] },
      { name: 'Zoltan', spells: [{ id: 'rules:spark', name: 'Spark', school: 'air', tier: 1, cost: 2, target: 'none', canCast: true }] },
    ],
  };
  multiSb.render(twoCasterView, openedState);
  const zoltanBtn = multiSb.node.findAll((n) => n.getAttribute('data-sb-member') === '1')[0];
  for (const fn of zoltanBtn.listeners.get('click') ?? []) {
    fn();
  }
  assert.equal(openedState.member, 1);
  assert.deepEqual(sentSwitch, [{ action: 'play', command: 'hotbar select 2' }]);
  // Simulate server projection refresh arriving after hotbar select 2.
  multiSb.render({ ...twoCasterView, hotbar: { active_member: 2, members: [] } }, openedState);
  assert.ok(multiSb.node.findAll((n) => n.getAttribute('data-sb-member') === '1')[0].classList.contains('is-active'));
});
