// Focused UI tests for #11732 (FPS pointer lock & rAF delta batching),
// #11734 (fps_bar preset & hit-damage flash), #11735 (widescreen_bar CSS fixes),
// and #11736 (generalized drag-and-drop & persistent interactive hotbar).
import test from 'node:test';
import assert from 'node:assert/strict';

function createDomShim() {
  class MockClassList {
    constructor(node) { this.node = node; }
    _list() { return (this.node.getAttribute('class') ?? '').split(/\s+/).filter(Boolean); }
    _save(arr) { this.node.setAttribute('class', arr.join(' ')); }
    add(...names) {
      const cur = this._list();
      for (const n of names) if (n && !cur.includes(n)) cur.push(n);
      this._save(cur);
    }
    remove(...names) {
      this._save(this._list().filter((c) => !names.includes(c)));
    }
    toggle(name, force) {
      const has = this.contains(name);
      const want = force === undefined ? !has : Boolean(force);
      if (want) this.add(name); else this.remove(name);
      return want;
    }
    contains(name) { return this._list().includes(name); }
  }

  class MockNode {
    constructor(tag) {
      this.nodeType = 1;
      this.tagName = tag.toUpperCase();
      this.attributes = new Map();
      this.children = [];
      this.parentNode = null;
      this.listeners = new Map();
      const props = new Map();
      this.style = {
        setProperty: (k, v) => props.set(k, String(v)),
        removeProperty: (k) => props.delete(k),
        getPropertyValue: (k) => props.get(k) ?? '',
      };
      this.dataset = {};
      this.disabled = false;
      this.hidden = false;
      this.value = '';
      this.title = '';
      this.textContent = '';
      this.clientWidth = 1440;
      this.clientHeight = 900;
      this.offsetWidth = 100;
      this.classList = new MockClassList(this);
    }
    setAttribute(name, value) {
      this.attributes.set(name, String(value));
      if (name === 'disabled') this.disabled = true;
      if (name === 'hidden') this.hidden = true;
    }
    removeAttribute(name) {
      this.attributes.delete(name);
      if (name === 'disabled') this.disabled = false;
    }
    getAttribute(name) { return this.attributes.has(name) ? this.attributes.get(name) : null; }
    hasAttribute(name) { return this.attributes.has(name); }
    append(...nodes) {
      for (const c of nodes) {
        if (c === null || c === undefined || c === '') continue;
        if (typeof c === 'string') { this.textContent += c; continue; }
        c.parentNode = this;
        this.children.push(c);
      }
    }
    replaceChildren(...nodes) {
      this.children = [];
      this.textContent = '';
      this.append(...nodes);
    }
    remove() {
      if (this.parentNode) {
        this.parentNode.children = this.parentNode.children.filter((c) => c !== this);
        this.parentNode = null;
      }
    }
    addEventListener(type, fn) {
      if (!this.listeners.has(type)) this.listeners.set(type, []);
      this.listeners.get(type).push(fn);
    }
    removeEventListener(type, fn) {
      if (!this.listeners.has(type)) return;
      this.listeners.set(type, this.listeners.get(type).filter((f) => f !== fn));
    }
    dispatchEvent(ev) {
      ev.target ??= this;
      ev.preventDefault ??= () => {};
      for (const fn of [...(this.listeners.get(ev.type) ?? [])]) fn(ev);
    }
    closest(selector) {
      let cur = this;
      while (cur) {
        if (matches(cur, selector)) return cur;
        cur = cur.parentNode;
      }
      return null;
    }
    querySelectorAll(selector) {
      const out = [];
      const walk = (n) => {
        for (const c of n.children) {
          if (matches(c, selector)) out.push(c);
          walk(c);
        }
      };
      walk(this);
      return out;
    }
    querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
    getElementsByTagName() { return []; }
    contains(other) {
      let cur = other;
      while (cur) {
        if (cur === this) return true;
        cur = cur.parentNode;
      }
      return false;
    }
    getBoundingClientRect() { return { left: 0, top: 0, width: 100, height: 100 }; }
    click() { this.dispatchEvent({ type: 'click', button: 0 }); }
  }

  function matches(node, selector) {
    return selector.split(',').some((part) => {
      const s = part.trim();
      if (s.startsWith('.')) return node.classList.contains(s.slice(1));
      const attrMatch = /^\[([a-zA-Z0-9_-]+)(?:="([^"]*)")?\]$/.exec(s);
      if (attrMatch) {
        if (!node.hasAttribute(attrMatch[1])) return false;
        return attrMatch[2] === undefined || node.getAttribute(attrMatch[1]) === attrMatch[2];
      }
      return node.tagName.toLowerCase() === s.toLowerCase();
    });
  }

  const root = new MockNode('div');
  const docListeners = new Map();
  const winListeners = new Map();
  let nextRafId = 1;
  const rafQueue = new Map();
  let hitElement = null;

  const doc = {
    body: root,
    activeElement: null,
    pointerLockElement: null,
    createElement: (tag) => new MockNode(tag),
    createElementNS: (_ns, tag) => new MockNode(tag),
    createTextNode: (text) => text,
    querySelectorAll: (sel) => root.querySelectorAll(sel),
    querySelector: (sel) => root.querySelector(sel),
    elementFromPoint: () => hitElement,
    exitPointerLock: () => {
      doc.pointerLockElement = null;
      for (const fn of [...(docListeners.get('pointerlockchange') ?? [])]) fn({ type: 'pointerlockchange' });
    },
    addEventListener: (type, fn) => {
      if (!docListeners.has(type)) docListeners.set(type, []);
      docListeners.get(type).push(fn);
    },
    removeEventListener: (type, fn) => {
      if (!docListeners.has(type)) return;
      docListeners.set(type, docListeners.get(type).filter((f) => f !== fn));
    },
    dispatch: (type, ev = {}) => {
      for (const fn of [...(docListeners.get(type) ?? [])]) fn({ type, preventDefault: () => {}, ...ev });
    },
  };

  const win = {
    document: doc,
    navigator: {},
    requestAnimationFrame: (cb) => {
      const id = nextRafId++;
      rafQueue.set(id, cb);
      return id;
    },
    cancelAnimationFrame: (id) => rafQueue.delete(id),
    addEventListener: (type, fn) => {
      if (!winListeners.has(type)) winListeners.set(type, []);
      winListeners.get(type).push(fn);
    },
    removeEventListener: (type, fn) => {
      if (!winListeners.has(type)) return;
      winListeners.set(type, winListeners.get(type).filter((f) => f !== fn));
    },
    dispatch: (type, ev = {}) => {
      for (const fn of [...(winListeners.get(type) ?? [])]) fn({ type, preventDefault: () => {}, ...ev });
    },
    flushRaf: () => {
      const batch = [...rafQueue.entries()];
      rafQueue.clear();
      for (const [, cb] of batch) cb(16);
    },
  };

  globalThis.document = doc;
  globalThis.window = win;
  globalThis.ResizeObserver = class { observe() {} disconnect() {} };
  globalThis.MutationObserver = class { observe() {} disconnect() {} };
  globalThis.performance ??= { now: () => 100 };

  return { root, doc, win, setHit: (el) => { hitElement = el; } };
}

test('#11735 / #11746 widescreen_bar CSS gives full-bleed viewport, compact .gb-inventory, and shrink-wraps .gb-overlay', async () => {
  const { BASE_LOOK, skinLook } = await import('../../src/ui/look.js');
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-view\s*\{[^}]*grid-area:\s*1 \/ 1 \/ -1 \/ -1/);
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-inventory\s*\{[^}]*width:\s*min\(76%,\s*58em\)/);
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-overlay\s*\{[^}]*height:\s*fit-content/);
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\]\[data-minimap-shape="circle"\] \.gb-map\s*\{[^}]*border-radius:\s*50%/);
  assert.match(BASE_LOOK, /\.gb-drag-ghost\s*\{\s*position:\s*fixed;\s*z-index:\s*9999/);
  const skinCss = skinLook({
    hudBackdropOpacity: 0.8,
    hudChrome: { picture: { url: '/img/chrome.png', sampling: 'nearest' }, slice: 6 },
  });
  assert.match(skinCss, /--gb-hud-backdrop-alpha:0\.800/);
  assert.match(skinCss, /border-image:url\("\/img\/chrome\.png"\)/);
});

test('#11732 FPS pointer lock sets data-rusty-ui-interactive and coalesces mousemove per rAF', async () => {
  const { root, doc, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');

  const commands = [];
  const cursorModes = [];
  let publish = null;
  const ui = mountProductUi(root, {
    intents: { claim: (_intent, payload) => commands.push(payload.data) },
    ui: { setCursorMode: (mode) => cursorModes.push(mode), setScale: () => {} },
    projection: {
      subscribe: (fn) => { publish = fn; return () => {}; },
    },
  });

  publish({
    value: {
      screen: 'play',
      skin: { layoutPreset: 'fps_bar' },
      position: { name: 'E1M1 Hangar', x: 1, y: 1, facing: 'north', continuous: true },
      clock: { mode: 'real_time', paused: false },
      camera: {
        controls: 'fps',
        primaryAction: 'shoot_pistol',
        mouseSensitivity: 0.2,
        invertY: false,
        hotbarItems: [
          { slot: 1, id: 'doom:pistol', name: 'Pistol', owned: true, equipped: true, charges: 50 },
          { slot: 2, id: 'doom:shotgun', name: 'Shotgun', owned: false, equipped: false },
        ],
      },
      party: [{
        name: 'Marine',
        portrait: 'doom:marine_normal',
        portraitPicture: { url: '/img/marine_normal.png', width: 64, height: 64 },
        portraitState: 'normal',
        tracks: [
          { id: 'hp', name: 'Health', current: 100, max: 100, vital: true },
          { id: 'armor', name: 'Armor', current: 50, max: 100, vital: false },
        ],
      }],
    },
  });

  const viewSurface = root.querySelector('.gb-view-surface');
  assert.ok(viewSurface, 'viewSurface mounted');
  assert.equal(viewSurface.hasAttribute('data-rusty-ui-interactive'), true, 'viewSurface must be interactive in FPS mode');
  const fpsFace = root.querySelector('.gb-fpsbar-face');
  assert.ok(fpsFace, 'fps_bar must render leader portraitPicture img, not fallback initial');
  assert.equal(fpsFace.getAttribute('src'), '/img/marine_normal.png');
  viewSurface.requestPointerLock = () => {
    doc.pointerLockElement = viewSurface;
    doc.dispatch('pointerlockchange');
  };

  // First click acquires pointer lock and desktop cursor lock without firing yet.
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0 });
  assert.equal(doc.pointerLockElement, viewSurface);
  assert.ok(cursorModes.includes('pointer-lock'));
  assert.ok(!cursorModes.includes('locked'));
  assert.equal(commands.filter((c) => c.command === 'act shoot_pistol').length, 0);

  // Multiple mousemove events in one frame coalesce into ONE turn + ONE pitch command!
  doc.dispatch('mousemove', { movementX: 10, movementY: -5 });
  doc.dispatch('mousemove', { movementX: 15, movementY: 10 });
  assert.equal(commands.filter((c) => c.command?.startsWith('turn ')).length, 0, 'not sent before rAF');
  win.flushRaf();
  assert.deepEqual(
    commands.filter((c) => c.command?.startsWith('turn ') || c.command?.startsWith('pitch ')).map((c) => c.command),
    ['turn 5', 'pitch -1'],
  );

  // Second click while locked triggers primary fire!
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0 });
  assert.ok(commands.some((c) => c.command === 'act shoot_pistol'));

  // #11734: Losing HP triggers the red hit-damage flash pulse on `.gb-damage-flash`!
  const damageFlash = root.querySelector('.gb-damage-flash');
  assert.ok(damageFlash);
  assert.equal(damageFlash.classList.contains('is-hit'), false);
  publish({
    value: {
      screen: 'play',
      skin: { layoutPreset: 'fps_bar' },
      position: { name: 'E1M1 Hangar', x: 1, y: 1, facing: 'north', continuous: true },
      clock: { mode: 'real_time', paused: false },
      camera: { controls: 'fps', primaryAction: 'shoot_pistol', hotbarItems: [] },
      party: [{
        name: 'Marine',
        portraitState: 'hurt',
        tracks: [{ id: 'hp', name: 'Health', current: 82, max: 100, vital: true }],
      }],
    },
  });
  assert.equal(damageFlash.classList.contains('is-hit'), true);

  ui.dispose();
});

test('#11736 Generalized dragDrop + persistent Hotbar dispatches world, portrait, hotbar, and panel drops', async () => {
  const { root, setHit } = createDomShim();
  const { createDragDrop } = await import('../../src/ui/dragDrop.js');
  const { createHotbar } = await import('../../src/ui/panels/hotbar.js');

  const commands = [];
  const viewSurface = document.createElement('div');
  viewSurface.setAttribute('data-drop-target', 'world');
  viewSurface.setAttribute('data-drop-accepts', 'item,spell,action,skill,panel_item');
  root.append(viewSurface);

  const dragDrop = createDragDrop({
    root,
    viewSurface,
    send: (msg) => commands.push(msg.command),
    getView: () => ({ position: { x: 4, y: 7 } }),
  });

  const hotbar = createHotbar((msg) => commands.push(msg.command), dragDrop);
  root.append(hotbar.node);

  hotbar.render({
    skin: { layoutPreset: 'widescreen_bar' },
    hotbar: {
      active_member: 1,
      slot_count: 10,
      has_bindings: true,
      shared: [],
      members: [{
        member: 1,
        name: 'Ada',
        slots: [{ slot: 1, kind: 'spell', id: 'rules:mend', label: 'Mend', cost: 2, available: true, equipped: false }],
      }],
    },
  });

  // 1. Drop spell onto hotbar slot 2 -> ui-drop spell ... hotbar 1:2 (targets displayed active member!)
  const slot2 = root.querySelectorAll('.gb-hotbar-slot')[1];
  setHit(slot2);
  assert.equal(dragDrop.resolveDrop({ kind: 'spell', id: 'rules:fireball', member: 1 }, 50, 50), true);
  assert.equal(commands.at(-1), 'ui-drop spell rules:fireball hotbar 1:2 1 -');

  // 2. Drop item onto world ground -> ui-drop item ... world_ground ground 1 - 4 7
  setHit(viewSurface);
  assert.equal(dragDrop.resolveDrop({ kind: 'item', id: 'rules:bread', member: 1 }, 10, 10), true);
  assert.equal(commands.at(-1), 'ui-drop item rules:bread world_ground ground 1 - 4 7');

  // 3. Drop potion onto portrait 2 -> ui-drop item ... portrait 2
  const portrait2 = document.createElement('button');
  portrait2.setAttribute('data-drop-target', 'portrait');
  portrait2.setAttribute('data-drop-id', '2');
  root.append(portrait2);
  setHit(portrait2);
  assert.equal(dragDrop.resolveDrop({ kind: 'item', id: 'rules:tonic', member: 1 }, 20, 20), true);
  assert.equal(commands.at(-1), 'ui-drop item rules:tonic portrait 2 1 -');

  // 4. Drop reagent onto declarative panel drop_zone with command template -> `brew rules:herb`
  const panelZone = document.createElement('div');
  panelZone.setAttribute('data-drop-target', 'panel');
  panelZone.setAttribute('data-drop-id', 'cauldron');
  panelZone.setAttribute('data-drop-command', 'brew {id}');
  root.append(panelZone);
  setHit(panelZone);
  assert.equal(dragDrop.resolveDrop({ kind: 'item', id: 'rules:herb', member: 1 }, 30, 30), true);
  assert.equal(commands.at(-1), 'brew rules:herb');

  // 5. Dragging bound hotbar slot 1 off the bar onto nothing clears slot 1!
  setHit(null);
  assert.equal(dragDrop.resolveDrop({ kind: 'spell', id: 'rules:mend', member: 1, slot: 'hotbar:1' }, 0, 0), true);
  assert.equal(commands.at(-1), 'hotbar clear 1 1');

  // Verify bound hotbar slot does NOT carry disabled="false" HTML attribute (#11736 fix).
  const slot1 = root.querySelectorAll('.gb-hotbar-slot')[0];
  assert.equal(slot1.hasAttribute('disabled'), false);

  dragDrop.dispose();
});

test('#11745 Isometric orthographic view dispatches pick-viewport, wheel zoom, and renders selection quad', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const payloads = [];
  let publish = null;

  const ui = mountProductUi(root, {
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    intents: { claim: (_intent, payload) => payloads.push(payload.data) },
    viewport: { anchor: () => () => {} },
    ui: { setScale: () => {} },
  });

  publish({
    value: {
      screen: 'play',
      inventory: null,
      position: { name: 'Village', view: 'isometric', x: 3, y: 4, facing: 'north' },
      camera: {
        preset: 'isometric',
        projection: 'orthographic',
        yaw: 45,
        pitch: 30,
        zoom: 1,
        selectedCell: [4, 4],
        selectedCellScreen: [[0.5, 0.45], [0.55, 0.5], [0.5, 0.55], [0.45, 0.5]],
      },
      party: [{ name: 'Avatar', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }] }],
    },
  });

  const viewSurface = root.querySelector('.gb-view-surface');
  assert.equal(viewSurface.hasAttribute('data-rusty-ui-interactive'), true);
  viewSurface.getBoundingClientRect = () => ({ left: 100, top: 50, width: 400, height: 200 });

  // Clicking center-right of viewport dispatches bottom-left normalized pick-viewport (u=0.75, v=0.25).
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0, clientX: 400, clientY: 200 });
  const pick = payloads.find((p) => p.action === 'pick-viewport');
  assert.ok(pick);
  assert.equal(pick.u, 0.75);
  assert.equal(pick.v, 0.25);

  // Mouse wheel zooms via deterministic CLI commands.
  viewSurface.dispatchEvent({ type: 'wheel', deltaY: -120 });
  viewSurface.dispatchEvent({ type: 'wheel', deltaY: 120 });
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'camera zoom in'));
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'camera zoom out'));

  // SVG cell highlight polygon reflects selectedCellScreen corners.
  const poly = root.querySelector('.gb-iso-pick-cell');
  assert.ok(poly);
  assert.equal(poly.getAttribute('points'), '500.0,450.0 550.0,500.0 500.0,550.0 450.0,500.0');

  ui.dispose();
});

test('#11746-#11749 Cutout HUD, dual HP/SP bars, portrait hotbar switching, Spellbook drawer, and unclipped inventory drag', async () => {
  const { root, win, setHit } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const payloads = [];
  let publish = null;

  const ui = mountProductUi(root, {
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    intents: { claim: (_intent, payload) => payloads.push(payload.data) },
    viewport: { anchor: () => () => {} },
    ui: { setScale: () => {} },
  });

  const makeView = (overrides = {}) => ({
    screen: 'play',
    skin: {
      layoutPreset: 'widescreen_bar',
      minimapShape: 'circle',
      hudBackdropOpacity: 0.85,
      spellSchools: [
        { id: 'fire', name: 'Fire Magic', color: '#e06040' },
        { id: 'body', name: 'Body Magic', color: '#60c070' },
      ],
    },
    position: { name: 'Harmondale', x: 2, y: 3, facing: 'north' },
    hotbar: {
      active_member: 1,
      slot_count: 10,
      has_bindings: true,
      shared: [],
      members: [
        { member: 1, name: 'Aldric', slots: [{ slot: 1, kind: 'spell', id: 'enroth:torch_light', label: 'Torch Light', cost: 1, available: true }] },
        { member: 2, name: 'Lyra', slots: [{ slot: 1, kind: 'spell', id: 'enroth:first_aid', label: 'First Aid', cost: 1, available: true }] },
      ],
    },
    party: [
      {
        name: 'Aldric',
        tracks: [
          { id: 'hp', name: 'HP', current: 32, max: 40, vital: true },
          { id: 'sp', name: 'SP', current: 14, max: 20, vital: false, spellResource: true },
        ],
        spells: [
          { id: 'enroth:fireball', name: 'Fireball', school: 'fire', tier: 4, cost: 8, costLabel: '8 SP', description: 'Explodes in flame.', canCast: true, iconPicture: { url: '/img/fireball.png', width: 32, height: 32 } },
          { id: 'enroth:torch_light', name: 'Torch Light', school: 'fire', tier: 1, cost: 1, costLabel: '1 SP', description: 'Illuminates the dark.', canCast: true, iconPicture: { url: '/img/torch.png', width: 32, height: 32 } },
          { id: 'enroth:first_aid', name: 'First Aid', school: 'body', tier: 1, cost: 1, costLabel: '1 SP', target: 'ally', description: 'Heals minor wounds.', canCast: true },
        ],
        slots: [],
        worn: [],
        pack: [],
      },
      {
        name: 'Lyra',
        tracks: [
          { id: 'hp', name: 'HP', current: 26, max: 26, vital: true },
          { id: 'sp', name: 'SP', current: 24, max: 24, vital: false, spellResource: true },
        ],
        spells: [
          { id: 'enroth:first_aid', name: 'First Aid', school: 'body', tier: 1, cost: 1, costLabel: '1 SP', target: 'ally', description: 'Heals minor wounds.', canCast: true },
        ],
        slots: [],
        worn: [],
        pack: [],
      },
    ],
    packs: {
      open: null,
      shared: true,
      columns: 4,
      spaces: 8,
      cells: [
        { id: 'enroth:red_potion', name: 'Red Potion', kind: 'consumable', usable: true, weight: 1, value: '25 gold', icon: { url: '/img/potion.png', width: 32, height: 32 } },
      ],
    },
    ...overrides,
  });

  publish({ value: makeView() });

  // #11746: Circular minimap attribute & dual HP + SP bars on portrait cards + collapsible log toggle.
  const frame = root.querySelector('.gb-frame');
  assert.equal(frame.dataset.minimapShape, 'circle');
  const spBars = root.querySelectorAll('.gb-bar-sp');
  assert.equal(spBars.length, 2, 'each party member with SP renders a secondary SP bar');
  const collapseBtn = root.querySelector('.gb-log-collapse-btn');
  const logSection = root.querySelector('.gb-log');
  collapseBtn.dispatchEvent({ type: 'click' });
  assert.equal(logSection.dataset.logCollapsed, 'true');

  // #11747: Single-clicking portrait 2 selects member 2 hotbar WITHOUT popping open Character Sheet!
  const cards = root.querySelectorAll('.gb-card');
  const overlayEl = root.querySelector('.gb-overlay');
  assert.equal(overlayEl.hidden, true);
  cards[1].dispatchEvent({ type: 'click' });
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'hotbar select 2'));
  assert.equal(overlayEl.hidden, true, 'single-click must not open Character Sheet in hotbar mode');

  // Double-clicking portrait 2 (or clicking sheet icon) opens Character Sheet!
  cards[1].dispatchEvent({ type: 'dblclick', preventDefault() {} });
  assert.equal(overlayEl.hidden, false, 'double-click opens Character Sheet');
  win.dispatch('keydown', { code: 'Escape', preventDefault() {} });
  assert.equal(overlayEl.hidden, true);

  // Keyboard ergonomics: Digit1, Digit0, F2, Tab, C!
  payloads.length = 0;
  win.dispatch('keydown', { code: 'Digit1', preventDefault() {} });
  win.dispatch('keydown', { code: 'Digit0', preventDefault() {} });
  win.dispatch('keydown', { code: 'F2', preventDefault() {} });
  win.dispatch('keydown', { code: 'Tab', shiftKey: false, preventDefault() {} });
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['hotbar use 1 1', 'hotbar use 10 1', 'hotbar select 2', 'hotbar select 2'],
  );

  // #11748: Pressing B opens the school-grouped, tier-ordered Spellbook drawer!
  win.dispatch('keydown', { code: 'KeyB', preventDefault() {} });
  const sb = root.querySelector('.gb-spellbook');
  assert.equal(sb.hidden, false);
  const schoolTabs = sb.querySelectorAll('.gb-sb-school-tab');
  assert.deepEqual(schoolTabs.map((t) => t.getAttribute('data-school-id')), ['fire', 'body']);
  const fireCards = sb.querySelectorAll('.gb-sb-card');
  assert.deepEqual(fireCards.map((c) => c.getAttribute('data-spell-id')), ['enroth:torch_light', 'enroth:fireball'], 'spells sorted by tier ascending');

  // Clicking Torch Light casts it; right-clicking Fireball quick-binds it to first empty slot (2)!
  payloads.length = 0;
  fireCards[0].dispatchEvent({ type: 'click' });
  fireCards[1].dispatchEvent({ type: 'contextmenu', preventDefault() {} });
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'cast 1 enroth:torch_light'));
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'hotbar bind 2 spell enroth:fireball 1'));
  // Switching from Aldric (Fire tab) to Lyra (Fire 0, Body 1) auto-selects Body instead of staying on empty Fire!
  const lyraBtn = sb.querySelector('[data-sb-member="1"]');
  lyraBtn.dispatchEvent({ type: 'click' });
  const lyraCards = sb.querySelectorAll('.gb-sb-card');
  assert.deepEqual(lyraCards.map((c) => c.getAttribute('data-spell-id')), ['enroth:first_aid'], 'member switch jumps to first non-empty school tab');

  // Escape closes Spellbook even when focus is on a <button> inside Spellbook!
  win.dispatch('keydown', { code: 'Escape', target: { tagName: 'BUTTON' }, preventDefault() {} });
  assert.equal(sb.hidden, true);

  // Opening Inventory dismisses an open Spellbook so Spellbook never lingers behind Inventory!
  win.dispatch('keydown', { code: 'KeyB', preventDefault() {} });
  assert.equal(sb.hidden, false);
  publish({ value: makeView({ packs: { ...makeView().packs, open: 0 }, elapsedDays: 0.0014930555555555 }) });
  assert.equal(sb.hidden, true, 'opening Inventory dismisses Spellbook');
  const statusDay = root.querySelector('.gb-status-day');
  assert.equal(statusDay.textContent, 'Day 1', 'fractional elapsedDays rounds to clean integer day');

  // When a formatted DATE HUD pill is present, raw Day prefix hides cleanly.
  publish({ value: makeView({ packs: { ...makeView().packs, open: 0 }, elapsedDays: 0.0014930555555555, hud: [{ id: 'date', label: 'Date', value: 'Mon Jan 1 09:02', slot: 'top' }] }) });
  assert.equal(statusDay.hidden, true, 'redundant raw Day hides when formatted DATE pill is shown');

  // #11749: Open Inventory -> dragging item mounts ghost on root (NOT clipped inside .gb-inventory) and highlights external hotbar/world targets!
  const inv = root.querySelector('.gb-inventory');
  assert.equal(inv.hidden, false);
  const tile = inv.querySelector('.gb-tile');
  assert.ok(tile);

  // Right-click on consumable quick-uses it!
  payloads.length = 0;
  tile.dispatchEvent({ type: 'contextmenu', preventDefault() {} });
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'use 1 enroth:red_potion'));

  // Pointer drag out of inventory mounts ghost directly under `root` and hover-highlights hotbar slot!
  const hotbarSlot2 = root.querySelectorAll('.gb-hotbar-slot')[1];
  setHit(hotbarSlot2);
  tile.dispatchEvent({ type: 'pointerdown', button: 0, clientX: 100, clientY: 100, preventDefault() {} });
  win.dispatch('pointermove', { clientX: 220, clientY: 420 });
  const ghost = root.children.find((el) => el.classList?.contains('gb-drag-ghost'));
  assert.ok(ghost, 'drag ghost must mount on root, outside overflow-hidden .gb-inventory');
  assert.equal(inv.querySelector('.gb-drag-ghost'), null);
  assert.equal(hotbarSlot2.classList.contains('gb-drop-hover'), true, 'external hotbar drop target highlights during inventory drag');

  payloads.length = 0;
  win.dispatch('pointerup', { clientX: 220, clientY: 420 });
  assert.ok(payloads.some((p) => p.action === 'play' && p.command === 'ui-drop item enroth:red_potion hotbar 1:2 1 pack/1'));

  ui.dispose();
});

test('#11752-#11755 right_stack status_bottom, unified center HUD bar with full-height flanks, borderless circle minimap, SVG skin chrome, and per-school spellbook pages', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const { BASE_LOOK, skinLook } = await import('../../src/ui/look.js');
  let publish = null;

  const ui = mountProductUi(root, {
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    intents: { claim: () => {} },
    viewport: { anchor: () => () => {} },
    ui: { setScale: () => {} },
  });

  const sculptedSkin = {
    layoutPreset: 'widescreen_bar',
    rightStack: 'status_bottom',
    rightMapSide: 'right',
    minimapShape: 'circle',
    hudChrome: { picture: { url: '/img/chrome.svg', width: 64, height: 64, sampling: 'linear' }, slice: 8 },
    frame: { picture: { url: '/img/frame.svg', width: 64, height: 64, sampling: 'linear' }, slice: 8 },
    minimapBezel: { url: '/img/bezel.svg', width: 128, height: 128, sampling: 'linear' },
    hudFlankLeft: { url: '/img/flank-l.png', width: 120, height: 180, sampling: 'linear' },
    hudFlankRight: { url: '/img/flank-r.png', width: 120, height: 180, sampling: 'linear' },
    hudCenterCap: { url: '/img/cap.png', width: 240, height: 40 },
    hudDivider: { url: '/img/div.svg', width: 240, height: 10, sampling: 'linear' },
    portraitFrame: { url: '/img/p-frame.svg', width: 64, height: 64, sampling: 'linear' },
    portraitActiveFrame: { picture: { url: '/img/p-active.svg', width: 64, height: 64, sampling: 'linear' }, slice: 8 },
    hotbarSlot: { picture: { url: '/img/slot.svg', width: 64, height: 64, sampling: 'linear' }, slice: 10 },
    hotbarSlotActive: { picture: { url: '/img/slot-act.svg', width: 64, height: 64, sampling: 'linear' }, slice: 10 },
    spellbookBackground: { url: '/img/sb-bg.png', width: 512, height: 384 },
    inventoryBackground: { url: '/img/inv-bg.png', width: 512, height: 384 },
    journalBackground: { url: '/img/log-bg.png', width: 512, height: 256 },
    spellSchools: [
      { id: 'fire', name: 'Fire', color: '#e06040', pagePicture: { url: '/img/page-fire.png', width: 512, height: 384 } },
      { id: 'body', name: 'Body', color: '#60c070' },
    ],
  };

  const playProjection = (skin) => ({
    screen: 'play',
    skin,
    position: { name: 'Emerald Isle', x: 1, y: 1, facing: 'north' },
    hotbar: { active_member: 1, slot_count: 10, has_bindings: true, shared: [], members: [{ member: 1, name: 'Aldric', slots: [] }] },
    party: [{
      name: 'Aldric',
      tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }],
      spells: [
        { id: 'enroth:fireball', name: 'Fireball', school: 'fire', tier: 1, cost: 2, canCast: true },
        { id: 'enroth:heal', name: 'Heal', school: 'body', tier: 1, cost: 2, canCast: true },
      ],
    }],
  });

  publish({ value: playProjection(sculptedSkin) });

  // #11752 + #11755 + #11756: unified center area, right_stack, right_map_side, journal overflow constraint, and flank auto-hide rules
  const frame = root.querySelector('.gb-frame');
  assert.equal(frame.dataset.rightStack, 'status_bottom');
  assert.equal(frame.dataset.rightMapSide, 'right');
  assert.equal(frame.dataset.minimapShape, 'circle');
  assert.equal(frame.dataset.hasMinimapBezel, 'true');
  assert.match(BASE_LOOK, /\[data-right-stack="status_bottom"\]/);
  assert.match(BASE_LOOK, /\[data-right-map-side="right"\]/);
  assert.match(BASE_LOOK, /"log center controls map"/);
  assert.match(BASE_LOOK, /"log center status status"/);
  assert.match(BASE_LOOK, /\.gb-log-row\s*\{[^}]*grid-template-rows:\s*minmax\(0,\s*1fr\)[^}]*overflow:\s*hidden/);
  assert.match(BASE_LOOK, /\.gb-flank-cramped\s*\{\s*display:\s*none;\s*\}/);
  assert.match(BASE_LOOK, /\.gb-hud-flank-left\s*\{[^}]*height:\s*calc\(100%/);
  assert.match(BASE_LOOK, /\.gb-hud-flank-right\s*\{[^}]*height:\s*calc\(100%/);

  // #11755: .gb-center-hud unifies portraits + divider + hotbar + full-height flanks & center cap!
  const centerHud = root.querySelector('.gb-center-hud');
  const portraitsEl = root.querySelector('.gb-portraits');
  const hotbarDock = root.querySelector('.gb-bottom-hotbar-dock');
  const flankL = root.querySelector('.gb-hud-flank-left');
  const flankR = root.querySelector('.gb-hud-flank-right');
  const cap = root.querySelector('.gb-hud-center-cap');
  const div = root.querySelector('.gb-hud-divider');
  assert.equal(centerHud.hidden, false);
  assert.equal(portraitsEl.parentNode, centerHud, 'portraits live inside unified .gb-center-hud in widescreen_bar');
  assert.equal(hotbarDock.parentNode, centerHud, 'hotbar dock lives inside unified .gb-center-hud in widescreen_bar');
  assert.equal(flankL.parentNode, centerHud, 'left flank attaches to unified .gb-center-hud for full height');
  assert.equal(flankR.parentNode, centerHud, 'right flank attaches to unified .gb-center-hud for full height');
  assert.equal(cap.parentNode, centerHud, 'center cap attaches to unified .gb-center-hud');
  assert.equal(div.parentNode, centerHud, 'divider sits flush between portraits and hotbar inside .gb-center-hud');
  assert.equal(flankL.hidden, false);
  assert.equal(flankL.src, '/img/flank-l.png');
  assert.equal(flankR.hidden, false);
  assert.equal(flankR.src, '/img/flank-r.png');
  assert.equal(cap.hidden, false);
  assert.equal(div.hidden, false);
  assert.equal(div.dataset.gbSampling, 'linear');

  // #11752 + #11753 + #11755: skinLook CSS targets unified .gb-center-hud, strips inner borders, and wires SVG chrome with linear rendering!
  const css = skinLook(sculptedSkin);
  assert.match(css, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-center-hud/);
  assert.match(css, /\.gb-center-hud > \.gb-portraits/);
  assert.match(css, /:not\(\[data-minimap-shape="circle"\]\)\s+\.gb-map/);
  assert.match(css, /\[data-minimap-shape="circle"\]\s+\.gb-map\{border-image:none/);
  assert.match(css, /\.gb-map-bezel\{display:block;background-image:url\("\/img\/bezel\.svg"\);image-rendering:auto\}/);
  assert.match(css, /\.gb-card::after\{[^}]*pointer-events:none[^}]*\/img\/p-frame\.svg/);
  assert.match(css, /\.gb-card\.gb-current::after\{[^}]*border-image:url\("\/img\/p-active\.svg"\) 8/);
  assert.match(css, /\.gb-card\.gb-current\{outline:none;box-shadow:none\}/);
  assert.match(css, /\.gb-hotbar-slot\{[^}]*\/img\/slot\.svg[^}]*image-rendering:auto/);
  assert.match(css, /\.gb-hotbar-slot:hover[^}]*\/img\/slot-act\.svg/);
  assert.match(css, /\.gb-spellbook\{[^}]*\/img\/sb-bg\.png/);
  assert.match(css, /\.gb-inventory:not\(:has\(\.gb-doll-drawn\)\)\{[^}]*\/img\/inv-bg\.png/);
  assert.match(css, /\.gb-log\{[^}]*\/img\/log-bg\.png/);

  // Per-school Spellbook page backdrop swaps cleanly between Fire (has page) and Body (no page)!
  win.dispatch('keydown', { code: 'KeyB', preventDefault() {} });
  const sb = root.querySelector('.gb-spellbook');
  assert.equal(sb.hidden, false);
  assert.equal(sb.dataset.hasSchoolPage, 'true');
  assert.equal(sb.style.getPropertyValue('--gb-sb-page-bg'), 'url("/img/page-fire.png")');
  const bodyTab = sb.querySelectorAll('.gb-sb-school-tab')[1];
  bodyTab.dispatchEvent({ type: 'click' });
  assert.equal(sb.dataset.hasSchoolPage, undefined);

  // Switching back to classic preset returns portraits cleanly to .gb-side and hides .gb-center-hud!
  publish({ value: playProjection({ layoutPreset: 'classic' }) });
  const sideEl = root.querySelector('.gb-side');
  assert.equal(centerHud.hidden, true);
  assert.equal(portraitsEl.parentNode, sideEl, 'portraits return to .gb-side in classic layout');

  ui.dispose();
});

test('#11780 Servo viewmodel computes explicit pixel width/height and fps_bar renders Game Over overlay when ended', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const vmPayload = {
    value: {
      screen: 'play',
      skin: { layoutPreset: 'fps_bar' },
      position: { name: 'E1M1 Hangar', x: 1, y: 1, facing: 'north', continuous: true },
      clock: { mode: 'real_time', paused: false },
      camera: { controls: 'fps', primaryAction: 'shoot_pistol', hotbarItems: [] },
      viewmodel: {
        itemId: 'doom:pistol',
        itemName: 'Pistol',
        scale: 1,
        clip: 'idle',
        phase: 'idle',
        sheet: { url: '/img/pistol.png', width: 960, height: 168, frame: [320, 168], sampling: 'nearest' },
      },
      party: [{ name: 'Marine', tracks: [{ id: 'hp', name: 'Health', current: 100, max: 100, vital: true }] }],
    },
  };
  publish(vmPayload);
  const viewSurface = root.querySelector('.gb-view-surface');
  viewSurface.clientHeight = 1000;
  publish(vmPayload);

  const sprite = root.querySelector('.gb-viewmodel-sprite');
  const rig = root.querySelector('.gb-viewmodel-rig');
  assert.equal(sprite.hidden, false);
  assert.equal(sprite.style.height, '440px');
  assert.equal(sprite.style.width, '838px');
  assert.equal(rig.style.width, '838px');
  assert.equal(rig.style.height, '440px');

  const gameOver = root.querySelector('.gb-gameover-overlay');
  assert.equal(gameOver.hidden, true);

  publish({
    value: {
      screen: 'play',
      ended: true,
      skin: { layoutPreset: 'fps_bar' },
      position: { name: 'E1M1 Hangar', x: 1, y: 1, facing: 'north', continuous: true },
      clock: { mode: 'real_time', paused: false },
      camera: { controls: 'fps', primaryAction: 'shoot_pistol', hotbarItems: [] },
      log: ['You were gunned down by a Former Human.'],
      slots: ['quicksave'],
      party: [{ name: 'Marine', tracks: [{ id: 'hp', name: 'Health', current: 0, max: 100, vital: true }] }],
    },
  });

  assert.equal(gameOver.hidden, false);
  assert.equal(gameOver.querySelector('.gb-gameover-title')?.textContent, 'DEFEATED');
  const goButtons = gameOver.querySelectorAll('button').map((b) => b.textContent);
  assert.ok(goButtons.includes('Return to Title'));
  assert.ok(goButtons.includes('Load "quicksave"'));

  ui.dispose();
});

test('#11779 Continuous-3D radar minimap renders party arrow, landmarks, actors, terrain contour, and Map drawer', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    value: {
      screen: 'play',
      skin: { layoutPreset: 'classic' },
      position: { name: 'Emerald Isle', x: 20, y: 20, facing: 'north', continuous: true },
      map: '+--+\n|..|\n+--+',
      continuousMap: {
        area: 'enroth:emerald_isle',
        name: 'Emerald Isle',
        radius: 45,
        party: { x: 20, y: 20, z: 2, yaw: 90 },
        bounds: { minX: 0, minY: 0, maxX: 64, maxY: 64 },
        landmarks: [
          { id: 'tavern_door', name: 'Emerald Inn', kind: 'door', x: 25, y: 18 },
          { id: 'shop_door', name: 'Village Shop', kind: 'door', x: 25.4, y: 18.2 },
          { id: 'dock_exit', name: 'Harbor Pier', kind: 'portal', x: 10, y: 30 },
        ],
        actors: [
          { id: 'guard_1', name: 'Town Guard', x: 22, y: 19, disposition: 'friendly', hostile: false, talkable: true },
          { id: 'dragonfly_1', name: 'Dragonfly', x: 32, y: 24, disposition: 'hostile', hostile: true, talkable: false },
        ],
        terrain: {
          gridSize: 3,
          rows: ['~~~', '~00', '~01'],
          overviewSize: 3,
          overviewRows: ['~~~', '~00', '~01'],
          palette: { '~': '#1c4a70', '0': '#3c8040', '1': '#8c7a50' },
        },
      },
      party: [{ name: 'Roderick', tracks: [{ id: 'hp', name: 'HP', current: 30, max: 30, vital: true }] }],
    },
  });

  const svg = root.querySelector('.gb-map-svg');
  assert.ok(svg.querySelector('.gb-radar-party'), 'renders rotating party arrow even when ascii automap is also present');
  assert.equal(svg.querySelectorAll('.gb-radar-landmark').length, 3, 'renders nearby landmarks');
  assert.ok(svg.querySelector('.gb-radar-actor-friendly'), 'renders friendly actor dot');
  assert.ok(svg.querySelector('.gb-radar-actor-hostile'), 'renders hostile actor dot');
  assert.ok(svg.querySelector('.gb-radar-water'), 'renders terrain water contour cells');
  assert.ok(svg.querySelector('.gb-radar-terrain'), 'renders terrain ground contour cells');

  // Pressing M outside FPS mode opens the expanded continuous-3D Map drawer!
  win.dispatch('keydown', { code: 'KeyM', preventDefault() {} });
  const drawerSvg = root.querySelector('.gb-map-drawer-svg');
  assert.ok(drawerSvg, 'Map drawer opens on M with overview SVG');
  assert.ok(drawerSvg.querySelector('.gb-radar-party'));
  assert.equal(drawerSvg.querySelectorAll('.gb-radar-landmark').length, 3, 'all landmark shapes still render');
  assert.equal(drawerSvg.querySelectorAll('.gb-radar-label').length, 2, 'overlapping landmark label is culled cleanly');

  ui.dispose();
});

test('#11787 & #11788 Widescreen HUD toggles (showControls, showHotbar, showPortraits, map_scale) and center_hud dock', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const baseView = {
    screen: 'play',
    seed: 11,
    campaignName: 'Rifles',
    layout: {
      log_share: 0.25,
      dock_share: 0.35,
      side_width: 0.25,
      text_scale: 1,
      control_scale: 1,
      portrait_scale: 1,
      map_scale: 1.75,
      ultrawide_from: 2.0,
      tall_below: 0.85,
    },
    skin: {
      layoutPreset: 'widescreen_bar',
      showControls: false,
      showHotbar: false,
      showPortraits: false,
      minimapShape: 'circle',
      rightStack: 'status_top',
      rightMapSide: 'right',
    },
    position: { name: 'Darkspire', x: 3, y: 4, facing: 'north' },
    hotbar: { activeMember: 1, slots: [{ slot: 1, kind: 'action', id: 'shoot', label: 'Shoot' }] },
    formation: {
      formation: 'rifles:ring',
      name: 'Ring',
      positions: [
        { at: [0, -1], label: 'front', member: 'Voss', member_index: 1, alive: true, hp: 12, hp_max: 20, hp_fraction: 0.6, portrait_state: 'hurt', portrait: { url: '/img/voss.png', width: 48, height: 48 } },
      ],
    },
    panels: [
      {
        id: 'rifles:company',
        module: 'rifles',
        title: 'Company',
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
            meter: 'hp_fraction',
            tone: '{portrait_state}',
            backdrop: 'rifles:ring_bg',
            backdropPicture: { url: '/img/ring.png', width: 128, height: 128 },
            compact: true,
          },
        ],
      },
      {
        id: 'rifles:orders',
        module: 'rifles',
        title: 'Orders',
        source: 'formation',
        placement: 'hud',
        dock: 'bottom_hotbar',
        body: [{ kind: 'actions', actions: [{ label: 'Volley', command: 'act volley', key: 'V' }] }],
      },
    ],
    party: [{ name: 'Voss', tracks: [{ id: 'hp', name: 'HP', current: 12, max: 20, vital: true }] }],
  };

  publish({ value: baseView });

  const panelRoot = root.querySelector('[data-tales-panel]');
  const frame = root.querySelector('.gb-frame');
  const controlsEl = root.querySelector('.gb-controls');
  const portraitsEl = root.querySelector('.gb-portraits');
  const hotbarEl = root.querySelector('.gb-hotbar');
  const centerHudEl = root.querySelector('.gb-center-hud');
  const centerSlotEl = root.querySelector('.gb-center-hud-panel-slot');
  const bottomHotbarDock = root.querySelector('.gb-bottom-hotbar-dock');

  // #11787: map_scale CSS var, controls hidden, built-in hotbar hidden while bottom_hotbar module panel stays visible.
  assert.equal(panelRoot.style.getPropertyValue('--gb-map-scale'), '1.75');
  assert.equal(frame.dataset.showControls, 'false');
  assert.equal(frame.dataset.showHotbar, 'false');
  assert.equal(controlsEl.hidden, true);
  assert.equal(hotbarEl.hidden, true);
  assert.equal(bottomHotbarDock.hidden, false, 'bottom_hotbar module panel remains visible when built-in hotbar is suppressed');

  // #11788: showPortraits: false hides built-in portraits, keeps centerHud visible with center_hud panel mounted inside centerSlotEl.
  assert.equal(frame.dataset.showPortraits, 'false');
  assert.equal(portraitsEl.hidden, true);
  assert.equal(centerHudEl.hidden, false);
  assert.equal(centerSlotEl.hidden, false);
  assert.ok(centerSlotEl.querySelector('[data-panel="rifles:company"]'));

  // Classic fallback: center_hud panel routes into controls HUD dock when preset is classic.
  publish({
    value: {
      ...baseView,
      skin: { ...baseView.skin, layoutPreset: 'classic' },
    },
  });
  assert.equal(centerHudEl.hidden, true);
  assert.equal(controlsEl.hidden, false);
  assert.ok(controlsEl.querySelector('[data-panel="rifles:company"]'), 'center_hud falls back to controls dock in classic layout');

  ui.dispose();
});

test('#11816 FPS hold-and-release primary action dispatches act on mousedown/Control and release on mouseup/keyup/pointerlock-loss/blur', async () => {
  const { root, doc, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const payloads = [];
  let publish = null;

  const ui = mountProductUi(root, {
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    intents: { claim: (_intent, payload) => payloads.push(payload.data) },
    viewport: { anchor: () => () => {} },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const makeView = (holdWindup) => ({
    screen: 'play',
    skin: { layoutPreset: 'fps_bar' },
    position: { name: 'Delve', x: 1, y: 1, facing: 'north', continuous: true },
    clock: { mode: 'real_time', paused: false },
    camera: {
      controls: 'fps',
      primaryAction: 'draw_bow',
      primaryActionHoldWindup: holdWindup,
      holdingWindup: false,
      actionCharge: 0,
      yaw: 0,
      pitch: 0,
    },
    party: [{ name: 'Delver', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }] }],
  });

  publish({ value: makeView(true) });
  const viewSurface = root.querySelector('.gb-view-surface');

  // Acquire pointer lock first (first click requests lock).
  doc.pointerLockElement = viewSurface;
  doc.dispatch('pointerlockchange');
  payloads.length = 0;

  // 1. LMB mousedown starts draw_bow, mouseup releases it.
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0, clientX: 200, clientY: 150 });
  win.dispatch('mouseup', { button: 0 });
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['act draw_bow', 'release'],
  );

  // 2. ControlLeft keydown starts draw_bow, keyup releases it (auto-repeat ignored).
  payloads.length = 0;
  win.dispatch('keydown', { code: 'ControlLeft', repeat: false });
  win.dispatch('keydown', { code: 'ControlLeft', repeat: true });
  win.dispatch('keyup', { code: 'ControlLeft' });
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['act draw_bow', 'release'],
  );

  // 3. Losing pointer lock while holding LMB releases windup cleanly.
  payloads.length = 0;
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0, clientX: 200, clientY: 150 });
  doc.pointerLockElement = null;
  doc.dispatch('pointerlockchange');
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['act draw_bow', 'release'],
  );

  // 4. Window blur while holding Control releases windup cleanly.
  payloads.length = 0;
  win.dispatch('keydown', { code: 'ControlRight', repeat: false });
  win.dispatch('blur');
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['act draw_bow', 'release'],
  );

  // 5. Non-hold_windup primary action fires on mousedown and does NOT send release on mouseup.
  publish({ value: makeView(false) });
  doc.pointerLockElement = viewSurface;
  doc.dispatch('pointerlockchange');
  payloads.length = 0;
  viewSurface.dispatchEvent({ type: 'mousedown', button: 0, clientX: 200, clientY: 150 });
  win.dispatch('mouseup', { button: 0 });
  assert.deepEqual(
    payloads.filter((p) => p.action === 'play').map((p) => p.command),
    ['act draw_bow'],
  );

  ui.dispose();
});
