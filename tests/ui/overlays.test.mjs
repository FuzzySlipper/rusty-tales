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
      this.style = {};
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
