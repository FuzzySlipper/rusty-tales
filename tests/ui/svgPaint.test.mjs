import test from 'node:test';
import assert from 'node:assert/strict';
import { paintInlineSvg } from '../../src/ui/svgPaint.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

/** Minimal DOM + MutationObserver + getComputedStyle harness to verify svgPaint's caching, invalidation and hover rules. */
function createSvgEnv() {
  const observers = [];
  const rafQueue = [];
  let nextRaf = 1;

  class Node {
    constructor(tag, ns = null) {
      this.nodeType = 1;
      this.localName = tag.toLowerCase();
      this.tagName = ns === SVG_NS ? this.localName : tag.toUpperCase();
      this.namespaceURI = ns;
      this.attributes = new Map();
      this.children = [];
      this.parentElement = null;
      this.parentNode = null;
      this.isConnected = false;
      this.listeners = new Map();
      this.hovered = false;
    }

    _connect(flag) {
      this.isConnected = flag;
      for (const c of this.children) c._connect(flag);
    }

    getAttribute(name) {
      return this.attributes.has(name) ? this.attributes.get(name) : null;
    }

    hasAttribute(name) {
      return this.attributes.has(name);
    }

    setAttribute(name, value) {
      const oldValue = this.attributes.has(name) ? this.attributes.get(name) : null;
      const next = String(value);
      this.attributes.set(name, next);
      notify({ type: 'attributes', target: this, attributeName: name, oldValue });
    }

    removeAttribute(name) {
      if (!this.attributes.has(name)) return;
      const oldValue = this.attributes.get(name);
      this.attributes.delete(name);
      notify({ type: 'attributes', target: this, attributeName: name, oldValue });
    }

    append(...nodes) {
      const addedNodes = [];
      for (const n of nodes) {
        n.parentElement = this;
        n.parentNode = this;
        n._connect(this.isConnected);
        this.children.push(n);
        addedNodes.push(n);
      }
      if (addedNodes.length > 0) {
        notify({ type: 'childList', target: this, addedNodes, removedNodes: [] });
      }
    }

    replaceChildren(...nodes) {
      const removedNodes = [...this.children];
      for (const r of removedNodes) {
        r.parentElement = null;
        r.parentNode = null;
        r._connect(false);
      }
      this.children = [];
      const addedNodes = [];
      for (const n of nodes) {
        n.parentElement = this;
        n.parentNode = this;
        n._connect(this.isConnected);
        this.children.push(n);
        addedNodes.push(n);
      }
      notify({ type: 'childList', target: this, addedNodes, removedNodes });
    }

    getElementsByTagName(tag) {
      const want = tag.toLowerCase();
      const out = [];
      const walk = (n) => {
        for (const c of n.children) {
          if (c.localName === want) out.push(c);
          walk(c);
        }
      };
      walk(this);
      return out;
    }

    contains(other) {
      for (let cur = other; cur; cur = cur.parentElement) {
        if (cur === this) return true;
      }
      return false;
    }

    closest(selector) {
      const want = selector.split(',').map((s) => s.trim());
      for (let cur = this; cur; cur = cur.parentElement) {
        for (const part of want) {
          if (part === cur.localName) return cur;
          if (part === '[role="button"]' && cur.getAttribute('role') === 'button') return cur;
        }
      }
      return null;
    }

    addEventListener(type, fn) {
      if (!this.listeners.has(type)) this.listeners.set(type, []);
      this.listeners.get(type).push(fn);
    }

    removeEventListener(type, fn) {
      this.listeners.set(type, (this.listeners.get(type) ?? []).filter((f) => f !== fn));
    }

    dispatch(type, target) {
      for (const fn of [...(this.listeners.get(type) ?? [])]) {
        fn({ type, target });
      }
    }
  }

  function notify(record) {
    for (const obs of observers) {
      if (obs.root && obs.root.contains(record.target)) {
        obs.records.push(record);
      }
    }
  }

  class MockMutationObserver {
    constructor(cb) {
      this.cb = cb;
      this.root = null;
      this.records = [];
      observers.push(this);
    }
    observe(target) { this.root = target; }
    disconnect() { this.root = null; this.records = []; }
    flush() {
      if (this.records.length === 0) return;
      const batch = this.records.splice(0);
      this.cb(batch);
    }
  }

  const root = new Node('div');
  root.isConnected = true;

  let theme = {
    text: 'rgb(220, 210, 190)',
    accent: 'rgb(240, 192, 80)',
    cellFill: 'color(srgb 0.2 0.25 0.3 / 1)',
    wallStroke: 'color(srgb 0.8 0.75 0.7 / 1)',
    doorStroke: 'rgb(240, 192, 80)',
  };

  let styleReads = 0;

  function mockGetComputedStyle(el) {
    styleReads++;
    const cls = (el.getAttribute('class') ?? '').split(/\s+/).filter(Boolean);
    const parentPressed = el.parentElement?.getAttribute('aria-pressed') === 'true';
    const parentColor = (el.parentElement?.hovered || parentPressed) ? theme.accent : theme.text;
    const base = {
      fill: el.getAttribute('fill') ?? 'rgb(0, 0, 0)',
      'fill-opacity': '1',
      'fill-rule': 'nonzero',
      stroke: el.getAttribute('stroke') === 'currentColor' ? parentColor : (el.getAttribute('stroke') ?? 'none'),
      'stroke-width': el.getAttribute('stroke-width') ?? '1px',
      'stroke-opacity': '1',
      'stroke-linecap': 'butt',
      'stroke-linejoin': 'miter',
      'stroke-dasharray': 'none',
      'stroke-dashoffset': '0px',
      'stroke-miterlimit': '4',
      'font-family': 'serif',
      'font-size': '14px',
      'font-weight': '400',
      'font-style': 'normal',
      'text-anchor': 'start',
      'letter-spacing': 'normal',
      visibility: 'visible',
      color: el.hovered ? theme.accent : parentColor,
      opacity: el.getAttribute('opacity') ?? '1',
      'stop-color': 'rgb(0, 0, 0)',
      'stop-opacity': '1',
    };
    if (cls.includes('gb-map-cell')) {
      base.fill = theme.cellFill;
      base.stroke = 'rgba(120, 110, 90, 0.32)';
      base['stroke-width'] = '0.75px';
    } else if (cls.includes('gb-map-wall')) {
      base.stroke = theme.wallStroke;
      base['stroke-width'] = '3px';
    } else if (cls.includes('gb-map-door')) {
      base.stroke = theme.doorStroke;
      base['stroke-width'] = '3.5px';
    } else if (cls.includes('gb-map-player')) {
      base.fill = theme.accent;
    } else if (cls.includes('gb-map-cell-hit')) {
      base.fill = el.hovered ? 'rgba(230, 180, 80, 0.14)' : 'rgba(0, 0, 0, 0)';
      base.stroke = el.hovered ? theme.accent : 'rgba(0, 0, 0, 0)';
    }
    return { getPropertyValue: (p) => base[p] ?? '' };
  }

  const prev = {
    document: globalThis.document,
    Element: globalThis.Element,
    MutationObserver: globalThis.MutationObserver,
    getComputedStyle: globalThis.getComputedStyle,
    requestAnimationFrame: globalThis.requestAnimationFrame,
    cancelAnimationFrame: globalThis.cancelAnimationFrame,
  };

  globalThis.document = { documentElement: root, body: root };
  globalThis.Element = Node;
  globalThis.MutationObserver = MockMutationObserver;
  globalThis.getComputedStyle = mockGetComputedStyle;
  globalThis.requestAnimationFrame = (cb) => {
    const id = nextRaf++;
    rafQueue.push({ id, cb });
    return id;
  };
  globalThis.cancelAnimationFrame = (id) => {
    const idx = rafQueue.findIndex((e) => e.id === id);
    if (idx >= 0) rafQueue.splice(idx, 1);
  };

  const flush = () => {
    for (const obs of observers) obs.flush();
    while (rafQueue.length > 0) {
      const batch = rafQueue.splice(0);
      for (const entry of batch) entry.cb();
      for (const obs of observers) obs.flush();
    }
  };

  const restore = () => {
    Object.assign(globalThis, prev);
  };

  return {
    root,
    el: (tag, attrs = {}) => {
      const n = new Node(tag);
      for (const [k, v] of Object.entries(attrs)) n.attributes.set(k, String(v));
      return n;
    },
    svgEl: (tag, attrs = {}) => {
      const n = new Node(tag, SVG_NS);
      for (const [k, v] of Object.entries(attrs)) n.attributes.set(k, String(v));
      return n;
    },
    flush,
    restore,
    getStyleReads: () => styleReads,
    resetStyleReads: () => { styleReads = 0; },
    setTheme: (next) => { theme = { ...theme, ...next }; },
    notify,
  };
}

test('svgPaint caches repeated map shapes, ignores geometry/no-op mutations, and preserves hover & theme updates', () => {
  const env = createSvgEnv();
  try {
    const styleNode = env.el('style');
    const frame = env.el('div', { class: 'gb-frame', 'data-layout-preset': 'fps_bar' });
    const log = env.el('div', { class: 'gb-log' });
    const iconBtn = env.el('button', { class: 'gb-icon-btn' });
    const iconSvg = env.svgEl('svg', { viewBox: '0 0 16 16', fill: 'none', stroke: 'currentColor' });
    const iconPath = env.svgEl('path', { d: 'M3 3h10v10H3z' });
    iconSvg.append(iconPath);
    iconBtn.append(iconSvg);
    log.append(iconBtn);

    const mapSvg = env.svgEl('svg', { class: 'gb-map-svg', viewBox: '0 0 200 200' });
    const buildMapChildren = () => {
      const nodes = [];
      for (let i = 0; i < 100; i++) {
        nodes.push(env.svgEl('rect', { class: 'gb-map-cell', x: i * 2, y: 0, width: 2, height: 2 }));
      }
      for (let i = 0; i < 100; i++) {
        nodes.push(env.svgEl('line', { class: 'gb-map-wall', x1: i, y1: 0, x2: i, y2: 2 }));
      }
      for (let i = 0; i < 10; i++) {
        nodes.push(env.svgEl('line', { class: 'gb-map-door', x1: i, y1: 2, x2: i, y2: 4 }));
      }
      nodes.push(env.svgEl('polygon', { class: 'gb-map-player', points: '10,10 14,18 6,18' }));
      for (let i = 0; i < 20; i++) {
        nodes.push(env.svgEl('rect', { class: 'gb-map-cell-hit', x: i * 10, y: 0, width: 10, height: 10 }));
      }
      return nodes;
    };
    mapSvg.append(...buildMapChildren());
    frame.append(log, mapSvg);
    env.root.append(styleNode, frame);

    const painter = paintInlineSvg(env.root);
    env.flush();

    // 231 children inside mapSvg + mapSvg root + iconSvg root + iconPath = 234 elements,
    // yet only 8 unique style reads should happen (2 SVG roots + 1 path + 5 unique map classes).
    assert.ok(env.getStyleReads() <= 10, `expected <= 10 initial getComputedStyle reads for 234 SVG elements, got ${env.getStyleReads()}`);
    assert.equal(mapSvg.children[0].getAttribute('fill'), 'rgb(51, 64, 77)', 'color(srgb ...) resolved to plain rgb()');
    assert.equal(mapSvg.children[100].getAttribute('stroke'), 'rgb(204, 191, 179)');
    assert.equal(mapSvg.children[200].getAttribute('stroke'), 'rgb(240, 192, 80)');
    assert.equal(iconSvg.getAttribute('stroke'), 'rgb(220, 210, 190)');

    // 1. No-op attribute writes on frame (like main.js writing unchanged dataset.*) trigger 0 reads.
    env.resetStyleReads();
    frame.setAttribute('data-layout-preset', 'fps_bar');
    env.flush();
    assert.equal(env.getStyleReads(), 0, 'no-op ancestor attribute write must do zero work');

    // 2. Adding/updating non-SVG HUD/log nodes outside SVGs triggers 0 reads.
    log.append(env.el('p'));
    env.flush();
    assert.equal(env.getStyleReads(), 0, 'appending non-SVG sibling must not repaint existing SVGs');

    // 3. Moving the player marker geometry inside mapSvg triggers 0 reads.
    const player = mapSvg.children[210];
    player.setAttribute('points', '20,20 24,28 16,28');
    player.setAttribute('transform', 'translate(4 6)');
    env.flush();
    assert.equal(env.getStyleReads(), 0, 'geometry attribute changes must not repaint SVG');

    // 4. Rebuilding all 231 map elements (e.g. a bot moved on the minimap) hits the style cache: 0 getComputedStyle reads!
    mapSvg.replaceChildren(...buildMapChildren());
    env.flush();
    assert.equal(env.getStyleReads(), 0, 'rebuilding 231 map elements under same theme should hit cache with 0 style reads');
    assert.equal(mapSvg.children[0].getAttribute('fill'), 'rgb(51, 64, 77)', 'rebuilt map elements still get painted attributes');
    assert.equal(mapSvg.children[100].getAttribute('stroke'), 'rgb(204, 191, 179)');

    // 5. Hovering a single map cell repaints ONLY that cell (1 read), not all 231 elements,
    //    and a full paint()/theme repaint while hovered does not leak its highlight to sibling cells (R12948-1).
    const hitCell = mapSvg.children[211];
    const siblingHitCell = mapSvg.children[212];
    hitCell.hovered = true;
    env.root.dispatch('pointerover', hitCell);
    env.flush();
    assert.equal(env.getStyleReads(), 1, 'hovering one map cell should read only that 1 element');
    assert.equal(hitCell.getAttribute('stroke'), 'rgb(240, 192, 80)');
    assert.equal(siblingHitCell.getAttribute('stroke'), 'rgba(0, 0, 0, 0)');

    painter.paint();
    assert.equal(hitCell.getAttribute('stroke'), 'rgb(240, 192, 80)', 'hovered cell keeps highlight across full repaint');
    assert.equal(siblingHitCell.getAttribute('stroke'), 'rgba(0, 0, 0, 0)', 'sibling cell must not inherit hovered cell style from cache');

    env.resetStyleReads();
    hitCell.hovered = false;
    env.root.dispatch('pointerout', hitCell);
    env.flush();
    assert.equal(env.getStyleReads(), 1, 'leaving one map cell should read only that 1 element');
    assert.equal(hitCell.getAttribute('stroke'), 'rgba(0, 0, 0, 0)');

    // 6. Hovering an icon button — even when the pointer hits the inner <path> — refreshes the icon SVG root,
    //    and aria-pressed toggles on the button also refresh the icon SVG (R12948-2).
    env.resetStyleReads();
    iconBtn.hovered = true;
    env.root.dispatch('pointerover', iconPath);
    env.flush();
    assert.equal(env.getStyleReads(), 2, 'hovering inner icon path should refresh enclosing iconSvg + path (2 reads)');
    assert.equal(iconSvg.getAttribute('stroke'), 'rgb(240, 192, 80)');

    env.resetStyleReads();
    iconBtn.hovered = false;
    env.root.dispatch('pointerout', iconPath);
    env.flush();
    assert.equal(iconSvg.getAttribute('stroke'), 'rgb(220, 210, 190)');

    env.resetStyleReads();
    iconBtn.setAttribute('aria-pressed', 'true');
    env.flush();
    assert.equal(iconSvg.getAttribute('stroke'), 'rgb(240, 192, 80)', 'aria-pressed change refreshes button icon stroke');
    iconBtn.setAttribute('aria-pressed', 'false');
    env.flush();
    assert.equal(iconSvg.getAttribute('stroke'), 'rgb(220, 210, 190)');

    // 7. Pointer moving over frame/log containers triggers 0 reads.
    env.resetStyleReads();
    env.root.dispatch('pointerover', frame);
    env.root.dispatch('pointerover', log);
    env.flush();
    assert.equal(env.getStyleReads(), 0, 'hovering non-control containers must trigger 0 reads');

    // 8. Theme stylesheet update invalidates cache and repaints all SVGs with new colours.
    env.resetStyleReads();
    env.setTheme({ cellFill: 'color(srgb 0.1 0.5 0.2 / 1)', accent: 'rgb(100, 220, 255)' });
    env.notify({ type: 'childList', target: styleNode, addedNodes: [], removedNodes: [] });
    env.flush();
    assert.ok(env.getStyleReads() <= 10, `theme change should re-read only unique styles (<= 10), got ${env.getStyleReads()}`);
    assert.equal(mapSvg.children[0].getAttribute('fill'), 'rgb(26, 128, 51)', 'theme change updates map cell fill');
    assert.equal(mapSvg.children[210].getAttribute('fill'), 'rgb(100, 220, 255)', 'theme change updates player fill');

    painter.dispose();
  } finally {
    env.restore();
  }
});
