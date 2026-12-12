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
      return false;
    });
  }

  const root = new MockNode('div');
  const document = {
    activeElement: null,
    createElement: (tag) => new MockNode(tag),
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
