// The one mock DOM the UI tests share: just enough of a browser for src/ui to build,
// query and click its own nodes under `node --test`. Add what a module newly needs here,
// not in a test.

const SELECTOR = /^([a-zA-Z][\w-]*)?((?:\.[\w-]+|\[[^\]]+\])*)(:not\(\[disabled\]\))?$/;

function matchesPart(node, part) {
  const m = SELECTOR.exec(part);
  if (!m) return false;
  const [, tag, rest, enabledOnly] = m;
  if (tag && node.tagName !== tag.toUpperCase()) return false;
  if (enabledOnly && node.disabled) return false;
  for (const token of rest.match(/\.[\w-]+|\[[^\]]+\]/g) ?? []) {
    if (token.startsWith('.')) {
      if (!node.classList.contains(token.slice(1))) return false;
      continue;
    }
    const attr = /^\[([^=\]]+)(?:="([^"]*)")?\]$/.exec(token);
    if (!attr || !node.hasAttribute(attr[1])) return false;
    if (attr[2] !== undefined && node.getAttribute(attr[1]) !== attr[2]) return false;
  }
  return true;
}

function matches(node, selector) {
  return selector.split(',').some((part) => matchesPart(node, part.trim()));
}

/** A style object that takes plain properties and the CSSOM calls, over one set of values. */
function createStyle() {
  const style = {};
  const define = (name, value) => Object.defineProperty(style, name, { value, enumerable: false });
  define('setProperty', (k, v) => { style[k] = String(v); });
  define('removeProperty', (k) => { delete style[k]; });
  define('getPropertyValue', (k) => style[k] ?? '');
  return style;
}

/** Listeners by event type, delivered in order until one stops the event. */
class Listeners {
  constructor() { this.byType = new Map(); }
  add(type, fn) {
    if (!this.byType.has(type)) this.byType.set(type, []);
    this.byType.get(type).push(fn);
  }
  remove(type, fn) {
    this.byType.set(type, (this.byType.get(type) ?? []).filter((f) => f !== fn));
  }
  deliver(ev) {
    for (const fn of [...(this.byType.get(ev.type) ?? [])]) {
      if (ev._stopped) return;
      fn(ev);
    }
  }
}

function asEvent(ev, target) {
  ev.target ??= target;
  ev.preventDefault ??= () => { ev.defaultPrevented = true; };
  ev.stopPropagation ??= () => {};
  ev.stopImmediatePropagation ??= () => { ev._stopped = true; };
  return ev;
}

class ClassList {
  constructor(node) { this.node = node; }
  _list() { return (this.node.getAttribute('class') ?? '').split(/\s+/).filter(Boolean); }
  _save(names) { this.node.setAttribute('class', names.join(' ')); }
  add(...names) {
    const cur = this._list();
    for (const n of names) if (n && !cur.includes(n)) cur.push(n);
    this._save(cur);
  }
  remove(...names) { this._save(this._list().filter((c) => !names.includes(c))); }
  toggle(name, force) {
    const want = force === undefined ? !this.contains(name) : Boolean(force);
    if (want) this.add(name); else this.remove(name);
    return want;
  }
  contains(name) { return this._list().includes(name); }
}

/**
 * Installs a fresh mock `window` and `document` as globals.
 * `rect` is the size every node reports. `requestAnimationFrame` queues its callbacks
 * until `win.flushRaf()`.
 */
export function createDomShim({ rect = { width: 1440, height: 900 } } = {}) {
  let activeElement = null;
  let pointerLockElement = null;
  let hitElement = null;
  const docListeners = new Listeners();
  const winCapture = new Listeners();
  const winBubble = new Listeners();
  let nextRafId = 1;
  const rafQueue = new Map();

  const setPointerLock = (node) => {
    if (pointerLockElement === node) return;
    pointerLockElement = node;
    docListeners.deliver(asEvent({ type: 'pointerlockchange' }, doc));
  };

  class MockNode {
    constructor(tag) {
      this.nodeType = 1;
      this.tagName = tag.toUpperCase();
      this.attributes = new Map();
      this.children = [];
      this.parentNode = null;
      this.listeners = new Listeners();
      this.style = createStyle();
      this.dataset = {};
      this.disabled = false;
      this.hidden = false;
      this.checked = false;
      this.value = '';
      this.title = '';
      this.textContent = '';
      this.clientWidth = rect.width;
      this.clientHeight = rect.height;
      this.offsetWidth = 100;
      this.classList = new ClassList(this);
    }
    get firstChild() { return this.children[0] ?? null; }
    setAttribute(name, value) {
      this.attributes.set(name, String(value));
      if (name === 'disabled') this.disabled = true;
      if (name === 'hidden') this.hidden = true;
      if (name === 'value') this.value = String(value);
      if (name === 'title') this.title = String(value);
      if (name === 'tabindex') this.tabIndex = Number(value);
      if (name.startsWith('data-')) {
        const key = name.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
        this.dataset[key] = String(value);
      }
    }
    removeAttribute(name) {
      this.attributes.delete(name);
      if (name === 'disabled') this.disabled = false;
      if (name === 'hidden') this.hidden = false;
      if (name.startsWith('data-')) {
        const key = name.slice(5).replace(/-([a-z])/g, (_, ch) => ch.toUpperCase());
        delete this.dataset[key];
      }
    }
    getAttribute(name) { return this.attributes.has(name) ? this.attributes.get(name) : null; }
    hasAttribute(name) { return this.attributes.has(name); }
    focus() { activeElement = this; }
    blur() { if (activeElement === this) activeElement = null; }
    requestPointerLock() { setPointerLock(this); return Promise.resolve(); }
    append(...nodes) {
      for (const c of nodes) {
        if (c === null || c === undefined || c === '') continue;
        if (typeof c === 'string' || typeof c === 'number') { this.textContent += String(c); continue; }
        c.parentNode = this;
        this.children.push(c);
      }
    }
    appendChild(node) { this.append(node); return node; }
    replaceChildren(...nodes) {
      // A browser blurs a focused element that is taken out of the document, even if it goes straight back.
      if (activeElement !== this && this.contains(activeElement)) activeElement = null;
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
    addEventListener(type, fn) { this.listeners.add(type, fn); }
    removeEventListener(type, fn) { this.listeners.remove(type, fn); }
    dispatchEvent(ev) { this.listeners.deliver(asEvent(ev, this)); }
    dispatch(type, extra = {}) { this.dispatchEvent({ type, ...extra }); }
    click(extra = {}) {
      if (this.disabled) return;
      this.focus();
      this.dispatch('click', { button: 0, shiftKey: false, ...extra });
    }
    closest(selector) {
      for (let cur = this; cur; cur = cur.parentNode) {
        if (matches(cur, selector)) return cur;
      }
      return null;
    }
    findAll(predicate) {
      const out = [];
      const visit = (node) => {
        if (predicate(node)) out.push(node);
        node.children.forEach(visit);
      };
      visit(this);
      return out;
    }
    querySelectorAll(selector) { return this.findAll((node) => node !== this && matches(node, selector)); }
    querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
    getElementsByTagName(tag) { return this.querySelectorAll(tag); }
    contains(other) {
      for (let cur = other; cur; cur = cur.parentNode) {
        if (cur === this) return true;
      }
      return false;
    }
    getBoundingClientRect() {
      return { left: 0, top: 0, right: rect.width, bottom: rect.height, ...rect };
    }
    /** All text under this node, one space between nodes. */
    allText() {
      return [this.textContent ?? '', ...this.children.map((c) => c.allText())].filter(Boolean).join(' ').trim();
    }
  }

  const root = new MockNode('div');

  const doc = {
    body: root,
    get activeElement() { return activeElement; },
    set activeElement(node) { activeElement = node; },
    get pointerLockElement() { return pointerLockElement; },
    set pointerLockElement(node) { pointerLockElement = node; },
    exitPointerLock() { setPointerLock(null); },
    createElement: (tag) => new MockNode(tag),
    createElementNS: (_ns, tag) => new MockNode(tag),
    createDocumentFragment: () => new MockNode('#fragment'),
    createTextNode: (text) => String(text),
    querySelectorAll: (selector) => root.querySelectorAll(selector),
    querySelector: (selector) => root.querySelector(selector),
    elementFromPoint: () => hitElement,
    addEventListener: (type, fn) => docListeners.add(type, fn),
    removeEventListener: (type, fn) => docListeners.remove(type, fn),
    dispatchEvent: (ev) => docListeners.deliver(asEvent(ev, doc)),
    dispatch: (type, extra = {}) => doc.dispatchEvent({ type, ...extra }),
  };

  const win = {
    document: doc,
    innerWidth: 1440,
    innerHeight: 900,
    navigator: {},
    requestAnimationFrame: (cb) => {
      const id = nextRafId++;
      rafQueue.set(id, cb);
      return id;
    },
    cancelAnimationFrame: (id) => rafQueue.delete(id),
    flushRaf: (at = 16) => {
      const batch = [...rafQueue.values()];
      rafQueue.clear();
      for (const cb of batch) cb(at);
    },
    addEventListener: (type, fn, capture = false) => (capture ? winCapture : winBubble).add(type, fn),
    removeEventListener: (type, fn, capture = false) => (capture ? winCapture : winBubble).remove(type, fn),
    dispatchEvent: (ev) => {
      asEvent(ev, root);
      winCapture.deliver(ev);
      winBubble.deliver(ev);
    },
    dispatch: (type, extra = {}) => win.dispatchEvent({ type, ...extra }),
    /** Presses a key with nothing focused; says whether the page took it. */
    dispatchKey: (key, extra = {}) => {
      const ev = {
        type: 'keydown',
        key,
        repeat: false,
        ctrlKey: false,
        metaKey: false,
        altKey: false,
        shiftKey: false,
        target: { tagName: 'BODY', isContentEditable: false },
        ...extra,
      };
      win.dispatchEvent(ev);
      return Boolean(ev.defaultPrevented);
    },
  };

  globalThis.window = win;
  globalThis.document = doc;
  globalThis.Node = MockNode;
  globalThis.Element = MockNode;
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  globalThis.MutationObserver = class { observe() {} disconnect() {} };
  globalThis.getComputedStyle = () => ({ getPropertyValue: () => '', fontSize: '16px' });

  // A click as a browser delivers it: focus, then the event bubbles through the node's ancestors to the document.
  const userClick = (node) => {
    node.focus();
    const ev = asEvent({ type: 'click' }, node);
    for (let cur = node; cur && !ev._stopped; cur = cur.parentNode) {
      cur.dispatchEvent(ev);
    }
    docListeners.deliver(ev);
  };

  return { root, doc, win, userClick, setHit: (node) => { hitElement = node; } };
}
