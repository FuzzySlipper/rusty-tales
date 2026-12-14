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
      this.style = { setProperty: () => {} };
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

test('#11735 widescreen_bar CSS gives .gb-inventory explicit width and shrink-wraps .gb-overlay', async () => {
  const { BASE_LOOK } = await import('../../src/ui/look.js');
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-inventory\s*\{[^}]*width:\s*min\(92%,\s*68em\)/);
  assert.match(BASE_LOOK, /\.gb-frame\[data-layout-preset="widescreen_bar"\] \.gb-overlay\s*\{[^}]*height:\s*fit-content/);
  assert.match(BASE_LOOK, /\.gb-frame\[data-screen="play"\]\[data-layout-preset="fps_bar"\]/);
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
  assert.ok(cursorModes.includes('locked'));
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

  // 1. Drop spell onto hotbar slot 2 -> ui-drop spell ... hotbar 2
  const slot2 = root.querySelectorAll('.gb-hotbar-slot')[1];
  setHit(slot2);
  assert.equal(dragDrop.resolveDrop({ kind: 'spell', id: 'rules:fireball', member: 1 }, 50, 50), true);
  assert.equal(commands.at(-1), 'ui-drop spell rules:fireball hotbar 2 1 -');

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
