// Presentation-only state and hotkey gating of module panels (src/ui/panels/modulePanels.js),
// run by `node --test` from PanelTests over a minimal DOM shim.
import test from 'node:test';
import assert from 'node:assert/strict';

function createDomShim() {
  const listeners = new Map();
  class MockNode {
    constructor(tag) {
      this.tagName = tag.toUpperCase();
      this.attributes = new Map();
      this.children = [];
      this.parentNode = null;
      this.listeners = new Map();
      this.style = {};
      this.dataset = {};
      this.disabled = false;
      this.hidden = false;
      this.value = '';
      this.title = '';
      this.textContent = '';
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
    dispatch(type, event = {}) {
      for (const fn of this.listeners.get(type) ?? []) {
        fn(event);
      }
    }
    click() {
      if (!this.disabled) {
        this.dispatch('click', { target: this });
      }
    }
    focus() {
      globalThis.document.activeElement = this;
    }
    get firstChild() {
      return this.children[0] ?? null;
    }
    querySelectorAll(selector) {
      const matches = [];
      const visit = (node) => {
        for (const child of node.children) {
          if (matchesSelector(child, selector)) {
            matches.push(child);
          }
          visit(child);
        }
      };
      visit(this);
      return matches;
    }
    querySelector(selector) {
      return this.querySelectorAll(selector)[0] ?? null;
    }
  }

  function matchesSelector(node, selector) {
    return selector.split(',').some((part) => {
      const s = part.trim();
      if (s === '[data-panel]') return node.attributes.has('data-panel');
      if (s === '[data-key]') return node.attributes.has('data-key');
      if (s === '[role="tablist"]') return node.getAttribute('role') === 'tablist';
      if (s === 'button') return node.tagName === 'BUTTON';
      if (s === 'button:not([disabled])') return node.tagName === 'BUTTON' && !node.disabled;
      if (s === 'select') return node.tagName === 'SELECT';
      if (s === 'input') return node.tagName === 'INPUT';
      if (s === 'svg') return node.tagName === 'SVG';
      if (s === '[role="meter"]') return node.getAttribute('role') === 'meter';
      if (s === '[role="tab"]') return node.getAttribute('role') === 'tab';
      if (s === '[role="listitem"]') return node.getAttribute('role') === 'listitem';
      if (s === '[role="grid"]') return node.getAttribute('role') === 'grid';
      if (s === '[role="gridcell"]') return node.getAttribute('role') === 'gridcell';
      if (s === 'div') return node.tagName === 'DIV';
      if (s === 'span') return node.tagName === 'SPAN';
      if (s === 'img') return node.tagName === 'IMG';
      return false;
    });
  }

  const root = new MockNode('div');
  const document = {
    activeElement: null,
    createElement: (tag) => new MockNode(tag),
    createElementNS: (_ns, tag) => new MockNode(tag),
    createTextNode: (text) => String(text),
    querySelectorAll: (selector) => root.querySelectorAll(selector),
    querySelector: (selector) => root.querySelector(selector),
  };
  const window = {
    addEventListener: (type, fn) => {
      if (!listeners.has(type)) listeners.set(type, []);
      listeners.get(type).push(fn);
    },
    removeEventListener: (type, fn) => {
      const list = listeners.get(type);
      if (list) {
        const index = list.indexOf(fn);
        if (index >= 0) list.splice(index, 1);
      }
    },
    dispatchKey: (key, extra = {}) => {
      let prevented = false;
      const ev = {
        key,
        repeat: false,
        ctrlKey: false,
        metaKey: false,
        altKey: false,
        shiftKey: false,
        target: { tagName: 'BODY', isContentEditable: false },
        preventDefault: () => { prevented = true; },
        ...extra,
      };
      for (const fn of [...(listeners.get('keydown') ?? [])]) {
        fn(ev);
      }
      return prevented;
    },
  };
  globalThis.document = document;
  globalThis.window = window;
  return { root, document, window };
}

const shim = createDomShim();
const { createModulePanels } = await import('../../src/ui/panels/modulePanels.js');
const { createStatus } = await import('../../src/ui/panels/status.js');

function panelDef(overrides = {}) {
  return {
    id: 'camp:planner',
    module: 'camp',
    title: 'Planner',
    source: 'formation',
    key: 'f',
    body: [
      { kind: 'input', name: 'who', label: 'Who' },
      { kind: 'actions', actions: [{ label: 'Send', command: 'say {who}' }] },
    ],
    ...overrides,
  };
}

function playView(overrides = {}) {
  return {
    screen: 'play',
    seed: '42',
    campaignName: 'Drill',
    packs: { open: null },
    video: { active: false },
    fxPreview: { active: false },
    formation: { ready: true },
    panels: [panelDef()],
    ...overrides,
  };
}

test('panel hotkeys do not fire behind built-in overlays, inventory, video, or shops', () => {
  let overlayOpen = false;
  let refreshes = 0;
  const panels = createModulePanels(() => {}, {
    isOpen: () => overlayOpen,
    refresh: () => { refreshes += 1; },
  });

  // Built-in overlay open blocks hotkey.
  overlayOpen = true;
  panels.playerPanel(playView());
  assert.equal(shim.window.dispatchKey('f'), false);
  assert.equal(panels.playerPanel(playView()), null);

  // Open inventory blocks hotkey.
  overlayOpen = false;
  const invView = playView({ packs: { open: 0 } });
  panels.playerPanel(invView);
  assert.equal(shim.window.dispatchKey('f'), false);
  assert.equal(panels.playerPanel(invView), null);

  // Active video blocks hotkey.
  const vidView = playView({ video: { active: true } });
  panels.playerPanel(vidView);
  assert.equal(shim.window.dispatchKey('f'), false);
  assert.equal(panels.playerPanel(vidView), null);

  // Built-in shop modal blocks hotkey.
  const shopView = playView({ shop: { text: 'Shop' } });
  panels.playerPanel(shopView);
  assert.equal(shim.window.dispatchKey('f'), false);
  assert.equal(panels.playerPanel(shopView), null);

  // Normal play opens it cleanly.
  const normal = playView();
  panels.playerPanel(normal);
  assert.equal(shim.window.dispatchKey('f'), true);
  assert.equal(panels.playerPanel(normal)?.id, 'camp:planner');
  assert.equal(refreshes, 1);

  panels.dispose();
});

test('pressing hotkey for a hidden panel does not arm it to pop open later', () => {
  const panels = createModulePanels(() => {}, { isOpen: () => false, refresh: () => {} });
  const hiddenView = playView({ formation: null });
  panels.playerPanel(hiddenView);

  // Panel cannot show now (source is null): hotkey must not be consumed or arm opened.
  assert.equal(shim.window.dispatchKey('f'), false);
  assert.equal(panels.playerPanel(hiddenView), null);

  // Later, when formation becomes available, panel must still stay closed.
  assert.equal(panels.playerPanel(playView()), null);
  panels.dispose();
});

test('opened panel and held input state reset on quit to title and on new campaign seed', () => {
  const sent = [];
  const panels = createModulePanels((msg) => sent.push(msg), { isOpen: () => false, refresh: () => {} });

  const v1 = playView({ seed: '1' });
  panels.playerPanel(v1);
  assert.equal(shim.window.dispatchKey('f'), true);
  const nodes = panels.content(v1, v1.panels[0]);
  shim.root.replaceChildren(...nodes);
  const input = shim.root.querySelector('input');
  input.value = 'Ada';
  input.dispatch('input');

  // Return to title screen clears opened and held state.
  panels.playerPanel({ screen: 'title' });
  assert.equal(panels.playerPanel(v1), null);
  assert.equal(shim.window.dispatchKey('f'), true);
  const afterTitle = panels.content(v1, v1.panels[0]);
  shim.root.replaceChildren(...afterTitle);
  assert.equal(shim.root.querySelector('input').value, '');

  // Type again, then jump directly to a new campaign seed: resets opened and held state too.
  const input2 = shim.root.querySelector('input');
  input2.value = 'Brom';
  input2.dispatch('input');
  const v2 = playView({ seed: '2' });
  assert.equal(panels.playerPanel(v2), null);
  assert.equal(shim.window.dispatchKey('f'), true);
  const afterSeed = panels.content(v2, v2.panels[0]);
  shim.root.replaceChildren(...afterSeed);
  assert.equal(shim.root.querySelector('input').value, '');

  panels.dispose();
});

test('typing into an input updates sibling button enabled state live before blur/change', () => {
  const sent = [];
  const panels = createModulePanels((msg) => sent.push(msg), { isOpen: () => false, refresh: () => {} });
  const v = playView();
  panels.playerPanel(v);
  const nodes = panels.content(v, v.panels[0]);
  shim.root.replaceChildren(...nodes);

  const input = shim.root.querySelector('input');
  const buttons = shim.root.querySelectorAll('button');
  const sendBtn = buttons.find((btn) => btn.textContent.includes('Send'));
  assert.ok(sendBtn, 'expected Send button');
  assert.equal(sendBtn.disabled, true);

  // Typing fires 'input' (not 'change'): button must enable immediately and first click sends the command.
  input.value = 'Hale';
  input.dispatch('input');
  assert.equal(sendBtn.disabled, false);
  assert.equal(sendBtn.title, 'say Hale');

  sendBtn.click();
  assert.deepEqual(sent, [{ action: 'play', command: 'say Hale' }]);

  // Clearing input disables the button live again.
  input.value = '';
  input.dispatch('input');
  assert.equal(sendBtn.disabled, true);

  panels.dispose();
});

test('hud panels route independently between controls and beside_log docks', () => {
  const sent = [];
  const panels = createModulePanels((msg) => sent.push(msg), { isOpen: () => false, refresh: () => {} });
  const controlsDock = shim.document.createElement('div');
  const besideDock = shim.document.createElement('aside');
  const v = playView({
    panels: [
      {
        id: 'camp:side_hud',
        module: 'camp',
        title: 'Side HUD',
        source: 'formation',
        placement: 'hud',
        body: [{ kind: 'text', text: 'In controls' }],
      },
      {
        id: 'camp:telemetry',
        module: 'camp',
        title: 'Telemetry',
        source: 'formation',
        placement: 'hud',
        dock: 'beside_log',
        body: [{ kind: 'actions', actions: [{ label: 'Ping', command: 'ping', key: 'P' }] }],
      },
    ],
  });

  const shown = panels.renderHud(v, { controls: controlsDock, beside_log: besideDock });
  assert.deepEqual(shown, { controls: true, beside_log: true });
  assert.equal(controlsDock.hidden, false);
  assert.equal(besideDock.hidden, false);
  assert.equal(controlsDock.children.length, 1);
  assert.equal(besideDock.children.length, 1);
  assert.equal(controlsDock.children[0].getAttribute('data-panel'), 'camp:side_hud');
  assert.equal(besideDock.children[0].getAttribute('data-panel'), 'camp:telemetry');

  // Removing beside_log panels hides only that dock without disturbing controls dock.
  const vOnlyControls = { ...v, panels: [v.panels[0]] };
  const shown2 = panels.renderHud(vOnlyControls, { controls: controlsDock, beside_log: besideDock });
  assert.deepEqual(shown2, { controls: true, beside_log: false });
  assert.equal(controlsDock.hidden, false);
  assert.equal(besideDock.hidden, true);

  panels.dispose();
});

test('bottom_hotbar dock renders icon tiles with hotkey badges and dynamic panelIcons', () => {
  const sent = [];
  const panels = createModulePanels((msg) => sent.push(msg), { isOpen: () => false, refresh: () => {} });
  const controlsDock = shim.document.createElement('div');
  const besideDock = shim.document.createElement('aside');
  const hotbarDock = shim.document.createElement('aside');
  const v = playView({
    scripts: {
      enroth: {
        slot2_icon: 'enroth-art:sb_heal',
        slot2_key: '2',
      },
    },
    panelIcons: {
      'enroth-art:sb_heal': { url: '/assets/sb_heal.png', width: 32, height: 32 },
    },
    panels: [
      {
        id: 'enroth:hotbar',
        module: 'enroth',
        title: 'Spell Hotbar',
        source: 'scripts',
        placement: 'hud',
        dock: 'bottom_hotbar',
        body: [
          {
            kind: 'actions',
            actions: [
              {
                label: 'Fire Bolt',
                command: 'cast 4 fire_bolt',
                key: '1',
                tip: 'Cast Fire Bolt (3 SP)',
                icon: 'enroth-art:sb_fire',
                iconPicture: { url: '/assets/sb_fire.png', width: 32, height: 32 },
              },
              {
                label: 'Heal',
                command: 'cast 3 heal',
                key: '{slot2_key}',
                icon: '{slot2_icon}',
              },
            ],
          },
        ],
      },
    ],
  });

  const shown = panels.renderHud(v, { controls: controlsDock, beside_log: besideDock, bottom_hotbar: hotbarDock });
  assert.deepEqual(shown, { controls: false, beside_log: false, bottom_hotbar: true });
  assert.equal(hotbarDock.hidden, false);

  const tiles = hotbarDock.querySelectorAll('button').filter((b) => b.getAttribute('class') === 'gb-mp-action-tile');
  assert.equal(tiles.length, 2);
  assert.equal(tiles[0].getAttribute('data-key'), '1');
  assert.equal(tiles[0].getAttribute('title'), 'Cast Fire Bolt (3 SP)');
  assert.equal(tiles[0].children[0].children[0].getAttribute('src'), '/assets/sb_fire.png');
  assert.equal(tiles[1].getAttribute('data-key'), '2');
  assert.equal(tiles[1].children[0].children[0].getAttribute('src'), '/assets/sb_heal.png');
  tiles[0].click();
  tiles[1].click();
  assert.deepEqual(sent, [
    { action: 'play', command: 'cast 4 fire_bolt' },
    { action: 'play', command: 'cast 3 heal' },
  ]);

  // Without a bottom_hotbar container (e.g. classic preset), bottom_hotbar panels fall back cleanly to controls.
  const fallback = panels.renderHud(v, { controls: controlsDock, beside_log: besideDock, bottom_hotbar: null });
  assert.deepEqual(fallback, { controls: true, beside_log: false, bottom_hotbar: false });

  panels.dispose();
});

test('nested list controls, tiles layout, dynamic tabs with remember_by, svg minimap, and quoted commands work with zero custom DOM JS', () => {
  const sent = [];
  let refreshes = 0;
  const panels = createModulePanels((msg) => sent.push(msg), {
    isOpen: () => false,
    refresh: () => { refreshes += 1; },
  });

  const hudPanel = {
    id: 'enroth:party_hud',
    module: 'enroth',
    title: 'Party',
    source: 'scripts',
    placement: 'hud',
    body: [
      {
        kind: 'list',
        items: 'members',
        layout: 'tiles',
        columns: '4',
        body: [
          { kind: 'text', text: '{name}', style: 'title' },
          { kind: 'meter', label: 'HP', value: 'hp', max: 'max_hp' },
          { kind: 'meter', label: 'SP', value: 'sp', max: 'max_sp' },
          { kind: 'actions', actions: [{ label: 'Inspect', command: 'inspect {name}' }] },
        ],
      },
      {
        kind: 'svg',
        view_box: '0 0 100 100',
        shapes: 'minimap',
        width: '120px',
        height: '120px',
        label: 'Minimap',
      },
    ],
  };

  const spellbookPanel = {
    id: 'enroth:spellbook',
    module: 'enroth',
    title: 'Spellbook ({selected_member})',
    source: 'scripts',
    key: 'b',
    pause: false,
    body: [
      {
        kind: 'tabs',
        items: 'schools',
        id: 'id',
        title: '{name}',
        remember_by: 'selected_member',
        body: [
          {
            kind: 'list',
            items: 'spells',
            label: '{name}',
            pick: 'chosen_spell',
            remember_by: '$.selected_member',
          },
        ],
      },
      {
        kind: 'actions',
        actions: [{ label: 'Cast {chosen_spell.name}', command: 'cast {selected_member} {chosen_spell.id}' }],
      },
    ],
  };

  const makeView = (selectedMember) => playView({
    scripts: {
      enroth: {
        selected_member: selectedMember,
        members: [
          { name: 'Sir Roland', hp: 42, max_hp: 50, sp: 10, max_sp: 20 },
          { name: 'Lyra Vance', hp: 30, max_hp: 30, sp: 45, max_sp: 50 },
        ],
        minimap: [
          { kind: 'rect', x: 0, y: 0, width: 100, height: 100, fill: '#102030' },
          { kind: 'circle', cx: 50, cy: 50, r: 4, fill: '#ffcc00' },
        ],
        schools: [
          { id: 'fire', name: 'Fire', spells: [{ id: 'fireball', name: 'Fireball' }, { id: 'torch', name: 'Torch Light' }] },
          { id: 'water', name: 'Water', spells: [{ id: 'awaken', name: 'Awaken' }, { id: 'ice_bolt', name: 'Ice Bolt' }] },
        ],
      },
    },
    panels: [hudPanel, spellbookPanel],
  });

  // 1. HUD renders 2 party tiles with 4 meters (2 per member), quoted inspect command, and SVG minimap.
  const hudDock = shim.document.createElement('div');
  const vRoland = makeView('Sir Roland');
  panels.renderHud(vRoland, hudDock);
  assert.equal(hudDock.querySelectorAll('[role="listitem"]').length, 2);
  assert.equal(hudDock.querySelectorAll('[role="meter"]').length, 4);
  const svg = hudDock.querySelector('svg');
  assert.ok(svg, 'expected inline SVG minimap');
  assert.equal(svg.getAttribute('viewBox'), '0 0 100 100');
  assert.equal(svg.children.length, 2);

  const inspectBtn = hudDock.querySelectorAll('button').find((b) => b.textContent === 'Inspect');
  assert.ok(inspectBtn);
  inspectBtn.click();
  assert.deepEqual(sent, [{ action: 'play', command: 'inspect "Sir Roland"' }]);

  // 2. Open spellbook overlay (pause: false), pick Fireball for Sir Roland, then switch to Lyra -> Water -> Ice Bolt.
  assert.equal(spellbookPanel.pause, false);
  panels.playerPanel(vRoland);
  assert.equal(shim.window.dispatchKey('b'), true);
  let bookNodes = panels.content(vRoland, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);

  // Pick Fireball for Sir Roland (on Fire tab).
  const fireballBtn = shim.root.querySelectorAll('button').find((b) => b.textContent === 'Fireball');
  assert.ok(fireballBtn);
  fireballBtn.click();
  bookNodes = panels.content(vRoland, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);
  let castBtn = shim.root.querySelectorAll('button').find((b) => b.textContent.includes('Cast Fireball'));
  assert.ok(castBtn);
  assert.equal(castBtn.disabled, false);
  castBtn.click();
  assert.equal(sent.at(-1).command, 'cast "Sir Roland" fireball');

  // Switch active member to Lyra Vance: select Water tab and pick Ice Bolt.
  const vLyra = makeView('Lyra Vance');
  bookNodes = panels.content(vLyra, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);
  const waterTab = shim.root.querySelectorAll('[role="tab"]').find((b) => b.textContent === 'Water');
  assert.ok(waterTab);
  waterTab.click();
  bookNodes = panels.content(vLyra, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);
  const iceBtn = shim.root.querySelectorAll('button').find((b) => b.textContent === 'Ice Bolt');
  assert.ok(iceBtn);
  iceBtn.click();
  bookNodes = panels.content(vLyra, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);
  castBtn = shim.root.querySelectorAll('button').find((b) => b.textContent.includes('Cast Ice Bolt'));
  assert.ok(castBtn);
  castBtn.click();
  assert.equal(sent.at(-1).command, 'cast "Lyra Vance" ice_bolt');

  // Switch back to Sir Roland: Fire tab + Fireball pick are remembered!
  bookNodes = panels.content(vRoland, spellbookPanel);
  shim.root.replaceChildren(...bookNodes);
  const activeTab = shim.root.querySelectorAll('[role="tab"]').find((b) => b.getAttribute('aria-selected') === 'true');
  assert.equal(activeTab?.textContent, 'Fire');
  castBtn = shim.root.querySelectorAll('button').find((b) => b.textContent.includes('Cast Fireball'));
  assert.ok(castBtn, 'expected Sir Roland\'s remembered Fireball pick to be restored');
  assert.ok(refreshes >= 3);

  panels.dispose();
});

test('scripts panel can bind fields from both its own module and other modules via $scripts.<module>', () => {
  const shim = createDomShim();
  const panels = createModulePanels(() => {}, { refresh: () => {} });
  const huntPanel = {
    id: 'enroth-world:hunt',
    module: 'enroth-world',
    title: 'Hunt & Standing',
    source: 'scripts',
    placement: 'hud',
    body: [
      { kind: 'text', text: 'Trophies: {trophies} | Standing: {$scripts.enroth-rules.standing_band}' },
      { kind: 'text', text: 'Follower: {$scripts.enroth-rules.follower_1}', when: '$scripts.enroth-rules.follower_1' },
    ],
  };
  const view = {
    screen: 'play',
    seed: 7,
    campaignName: 'Enroth',
    panels: [huntPanel],
    scripts: {
      'enroth-world': { trophies: 3 },
      'enroth-rules': { standing_band: 'Saintly', follower_1: 'Banker' },
    },
  };

  assert.equal(panels.hudPanels(view).length, 1);
  const [, body] = panels.content(view, huntPanel);
  const texts = body.children.map((n) => n.textContent);
  assert.deepEqual(texts, ['Trophies: 3 | Standing: Saintly', 'Follower: Banker']);

  panels.dispose();
});

test('status bar rounds continuous float coordinates to 1 decimal while keeping grid integers exact', () => {
  const status = createStatus({ toggle: () => {} }, () => {});
  status.render({
    screen: 'play',
    position: { name: 'E1M1: Hangar', x: 52.00559339630223, y: 43.14297866821289, facing: 'east' },
    status: 'E1M1: Hangar',
  });
  const where = status.node.children[0].children[1];
  assert.equal(where.textContent, 'E1M1: Hangar [52.0, 43.1]');

  status.render({
    screen: 'play',
    position: { name: 'Crypt', x: 4, y: 7, facing: 'north' },
    status: 'Crypt',
  });
  assert.equal(where.textContent, 'Crypt [4, 7]');
});

test('#11789 compact media grid renders cell picture, meter, tone, combat micro-FX attrs, and backdrop', () => {
  const panels = createModulePanels(() => {}, { isOpen: () => false, refresh: () => {} });
  const centerDock = shim.document.createElement('div');
  const controlsDock = shim.document.createElement('div');
  const besideDock = shim.document.createElement('aside');
  const v = playView({
    formation: {
      formation: 'rifles:ring',
      name: 'Ring',
      positions: [
        {
          at: [0, -1],
          label: 'front',
          member: 'Voss',
          alive: true,
          hp: 6,
          hp_max: 20,
          hp_fraction: 0.3,
          portrait_state: 'hurt',
          portrait: { url: '/img/voss.png', width: 48, height: 48 },
          action: { id: 'rifles:aim', name: 'Aim', phase: 'windup', progress: 0.5 },
          hit_recent: true,
          moving: true,
        },
        {
          at: [1, 0],
          label: 'right',
          member: 'Kael',
          alive: false,
          hp: 0,
          hp_max: 20,
          hp_fraction: 0,
          portrait_state: 'dead',
          portrait: { url: '/img/kael.png', width: 48, height: 48 },
          action: null,
          hit_recent: false,
          moving: false,
        },
      ],
    },
    panels: [
      {
        id: 'rifles:ring_panel',
        module: 'rifles',
        title: 'Formation',
        source: 'formation',
        placement: 'hud',
        dock: 'center_hud',
        body: [
          {
            kind: 'grid',
            cells: 'positions',
            row: 'at.1',
            col: 'at.0',
            label: '{member}',
            picture: 'portrait',
            meter: { value: 'hp', max: 'hp_max' },
            tone: '{portrait_state}',
            backdrop: 'rifles:ring_bg',
            backdropPicture: { url: '/img/ring_bg.png', width: 128, height: 128 },
            compact: true,
          },
        ],
      },
    ],
  });

  const shown = panels.renderHud(v, { controls: controlsDock, beside_log: besideDock, center_hud: centerDock });
  assert.deepEqual(shown, { controls: false, beside_log: false, center_hud: true });

  const gridEl = centerDock.querySelectorAll('div').find((d) => (d.getAttribute('class') ?? '').includes('gb-mp-grid'));
  assert.ok(gridEl, 'expected grid element');
  assert.ok(gridEl.getAttribute('class').includes('gb-mp-grid-compact'));
  assert.ok(gridEl.getAttribute('class').includes('gb-mp-grid-has-backdrop'));
  assert.equal(gridEl.style.backgroundImage, 'url("/img/ring_bg.png")');

  const cells = centerDock.querySelectorAll('div').filter((d) => d.getAttribute('role') === 'gridcell');
  const vossCell = cells.find((c) => c.getAttribute('data-tone') === 'hurt');
  assert.ok(vossCell, 'expected Voss cell with data-tone="hurt"');
  assert.equal(vossCell.getAttribute('data-phase'), 'windup');
  assert.equal(vossCell.getAttribute('data-hit-recent'), 'true');
  assert.equal(vossCell.getAttribute('data-moving'), 'true');
  const thumbImg = vossCell.querySelectorAll('img')[0];
  assert.ok(thumbImg && thumbImg.getAttribute('src') === '/img/voss.png');
  const meterFill = vossCell.querySelectorAll('span').find((s) => s.getAttribute('class') === 'gb-mp-cell-meter-fill');
  assert.ok(meterFill && meterFill.style.width === '30%');

  const kaelCell = cells.find((c) => c.getAttribute('data-tone') === 'dead');
  assert.ok(kaelCell, 'expected Kael cell with data-tone="dead"');
  assert.equal(kaelCell.getAttribute('data-alive'), 'false');

  panels.dispose();
});

test('#11926 view:<name> and view:<module>:<name> panels bind live projection.views rows and actions', () => {
  const sent = [];
  const panels = createModulePanels((command) => sent.push(command), { isOpen: () => false, refresh: () => {} });

  const campPanel = {
    id: 'delver-campaign:camp_panel',
    module: 'delver-campaign',
    title: '{title}',
    source: 'view:camp_shop',
    placement: 'overlay',
    when: 'open',
    body: [
      { kind: 'text', text: 'Purse: {gold}g · {discount_label}' },
      {
        kind: 'list',
        items: 'offers',
        label: '[{slot}] {label}',
        detail: '{price_text}',
        badges: [{ text: 'SOLD', tone: 'plain', when: 'sold' }],
        actions: [{ label: 'Buy ({price}g)', command: 'camp-buy {slot}', enabled: 'can_buy' }],
      },
    ],
  };

  const crossPanel = {
    id: 'delver-campaign:rep_hud',
    module: 'delver-campaign',
    title: 'Standing',
    source: 'view:delver-rules:standing',
    placement: 'hud',
    body: [{ kind: 'text', text: 'Reputation {reputation} (-{percent}%)' }],
  };

  const makeView = (price, percent, sold) => ({
    screen: 'play',
    seed: 42,
    campaignName: 'Delver',
    panels: [campPanel, crossPanel],
    scripts: { 'delver-campaign': { run_id: 1 } },
    views: {
      'delver-campaign:camp_shop': {
        open: true,
        title: "Delver's Camp — Run #1",
        gold: 50,
        discount_label: percent > 0 ? `Standing -${percent}%` : 'Standard',
        offers: [
          { slot: 1, label: 'Short Sword', price, price_text: sold ? 'SOLD' : `${price}g`, sold, can_buy: !sold },
        ],
      },
      'delver-rules:standing': { reputation: percent / 5, percent },
    },
  });

  // Initial render before ruleset discount change.
  const v0 = makeView(25, 0, false);
  const [title0, body0] = panels.content(v0, campPanel);
  assert.equal(title0.children[0].textContent, "Delver's Camp — Run #1");
  const buy0 = body0.querySelectorAll('button').find((b) => b.textContent === 'Buy (25g)');
  assert.ok(buy0);
  assert.equal(buy0.disabled, false);

  // Immediately after ruleset-only discount update: Buy button updates to 20g and cross-module view updates too.
  const v1 = makeView(20, 20, false);
  const [, body1] = panels.content(v1, campPanel);
  const buy1 = body1.querySelectorAll('button').find((b) => b.textContent === 'Buy (20g)');
  assert.ok(buy1);
  buy1.click();
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'camp-buy 1' });

  const [, crossBody] = panels.content(v1, crossPanel);
  assert.equal(crossBody.children[0].textContent, 'Reputation 4 (-20%)');

  // After purchase: SOLD badge appears and Buy button disables.
  const v2 = makeView(20, 20, true);
  const [, body2] = panels.content(v2, campPanel);
  const buy2 = body2.querySelectorAll('button').find((b) => b.textContent === 'Buy (20g)');
  assert.ok(buy2);
  assert.equal(buy2.disabled, true);
  assert.ok(body2.querySelectorAll('span').some((s) => s.textContent === 'SOLD'));

  panels.dispose();
});
