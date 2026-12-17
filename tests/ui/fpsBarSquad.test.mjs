// UI regression tests for #11868: compact squad roster strip in fps_bar and
// ruleset-agnostic lead / squad stance controls in controlsRegistry.js + main.js.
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
    remove(...names) { this._save(this._list().filter((c) => !names.includes(c))); }
    toggle(name, force) {
      const has = this.contains(name);
      const want = force === undefined ? !has : Boolean(force);
      if (want) this.add(name); else this.remove(name);
      return want;
    }
    contains(name) { return this._list().includes(name); }
  }

  let activeElement = null;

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
      this.checked = false;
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
      if (name === 'value') this.value = String(value);
    }
    removeAttribute(name) {
      this.attributes.delete(name);
      if (name === 'disabled') this.disabled = false;
      if (name === 'hidden') this.hidden = false;
    }
    getAttribute(name) { return this.attributes.has(name) ? this.attributes.get(name) : null; }
    hasAttribute(name) { return this.attributes.has(name); }
    focus() { activeElement = this; }
    blur() { if (activeElement === this) activeElement = null; }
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
      ev.preventDefault ??= () => { ev.defaultPrevented = true; };
      ev.stopImmediatePropagation ??= () => { ev._stopped = true; };
      for (const fn of [...(this.listeners.get(ev.type) ?? [])]) {
        if (ev._stopped) break;
        fn(ev);
      }
    }
    click(opts = {}) {
      this.focus();
      this.dispatchEvent({ type: 'click', target: this, shiftKey: Boolean(opts.shiftKey) });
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
    getBoundingClientRect() { return { left: 0, top: 0, width: 1440, height: 900, right: 1440, bottom: 900 }; }
    allText() {
      let out = this.textContent ?? '';
      for (const c of this.children) out += (out && c.allText() ? ' ' : '') + c.allText();
      return out.trim();
    }
  }

  function matches(node, selector) {
    if (selector.startsWith('.')) return node.classList.contains(selector.slice(1));
    if (selector.startsWith('[')) {
      const m = /^\[([^=\]]+)(?:="([^"]*)")?\]$/.exec(selector);
      if (!m) return false;
      return m[2] === undefined ? node.hasAttribute(m[1]) : node.getAttribute(m[1]) === m[2];
    }
    return node.tagName === selector.toUpperCase();
  }

  const winListeners = new Map();
  const docListeners = new Map();
  const rootNode = new MockNode('div');
  const windowShim = {
    innerWidth: 1440,
    innerHeight: 900,
    navigator: {},
    addEventListener(type, fn) {
      if (!winListeners.has(type)) winListeners.set(type, []);
      winListeners.get(type).push(fn);
    },
    removeEventListener(type, fn) {
      if (!winListeners.has(type)) return;
      winListeners.set(type, winListeners.get(type).filter((f) => f !== fn));
    },
    dispatchEvent(ev) {
      ev.preventDefault ??= () => { ev.defaultPrevented = true; };
      ev.stopImmediatePropagation ??= () => { ev._stopped = true; };
      for (const fn of [...(winListeners.get(ev.type) ?? [])]) {
        if (ev._stopped) break;
        fn(ev);
      }
    },
    requestAnimationFrame: () => 1,
    cancelAnimationFrame: () => {},
  };

  const documentShim = {
    body: rootNode,
    get activeElement() { return activeElement; },
    set activeElement(v) { activeElement = v; },
    pointerLockElement: null,
    exitPointerLock() {},
    createElement: (tag) => new MockNode(tag),
    createElementNS: (_ns, tag) => new MockNode(tag),
    createTextNode: (text) => text,
    querySelectorAll: (sel) => rootNode.querySelectorAll(sel),
    querySelector: (sel) => rootNode.querySelector(sel),
    addEventListener(type, fn) {
      if (!docListeners.has(type)) docListeners.set(type, []);
      docListeners.get(type).push(fn);
    },
    removeEventListener(type, fn) {
      if (!docListeners.has(type)) return;
      docListeners.set(type, docListeners.get(type).filter((f) => f !== fn));
    },
  };

  globalThis.window = windowShim;
  globalThis.document = documentShim;
  globalThis.Node = MockNode;
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  globalThis.MutationObserver = class { observe() {} disconnect() {} };
  return { root: rootNode, windowShim };
}

test('#11868 fps_bar stays solo for 1 member, renders compact squad strip + stances for 4 members, and binds F1-F4 / Z-V', async () => {
  const { root, windowShim } = createDomShim();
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
  windowShim.dispatchEvent({ type: 'keydown', code: 'F3', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'lead 3' });

  windowShim.dispatchEvent({ type: 'keydown', code: 'KeyZ', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'squad follow' });

  windowShim.dispatchEvent({ type: 'keydown', code: 'KeyV', target: root });
  assert.deepEqual(sent.at(-1), { action: 'play', command: 'squad focus' });

  mounted.dispose?.();
});
