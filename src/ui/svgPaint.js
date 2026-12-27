/**
 * Inline SVG paint the desktop window can draw.
 *
 * In the Engine's desktop window (Servo 0.7) an inline <svg> is drawn as a
 * picture of its own markup: presentation attributes and style attributes
 * apply, but rules from the page's stylesheets, colours inherited from the
 * page and :hover do not (rusty-engine docs/desktop-shell.md, "Inline SVG in
 * the window"). The game's SVG takes its look from the theme stylesheet, so
 * this writes each shape's computed paint onto it as presentation attributes
 * with plain colour values (var() and color-mix() mean nothing in the
 * markup), and writes it again whenever the SVG, the classes around it or
 * the theme change. A browser draws the same as before: its stylesheet rules
 * still win over presentation attributes.
 *
 * Performance: Servo's getComputedStyle() is expensive (~0.9 ms/element), so
 * this caches computed paint by (SVG context, parent paint, tag, class,
 * authored paint attributes) per theme revision, ignores geometry and no-op
 * mutations, paints only added/dirty subtrees, and coalesces passes onto
 * animation frames.
 */

/** The properties copied, by whether a child inherits them from its parent. */
const INHERITED = [
  'fill', 'fill-opacity', 'fill-rule',
  'stroke', 'stroke-width', 'stroke-opacity', 'stroke-linecap', 'stroke-linejoin',
  'stroke-dasharray', 'stroke-dashoffset', 'stroke-miterlimit',
  'font-family', 'font-size', 'font-weight', 'font-style', 'text-anchor', 'letter-spacing',
  'visibility', 'color',
];
// Not display: Servo reports none for shapes under a hidden ancestor, which isn't theirs to keep.
const OWN = ['opacity', 'stop-color', 'stop-opacity'];
const PROPERTIES = [...INHERITED, ...OWN];
const INHERITS = new Set(INHERITED);
const OUR_PROPERTIES = new Set(PROPERTIES);

/** What each property is when nothing sets it, so an unset one needs no attribute. */
const INITIAL = {
  fill: 'rgb(0, 0, 0)',
  'fill-opacity': '1',
  'fill-rule': 'nonzero',
  stroke: 'none',
  'stroke-width': '1px',
  'stroke-opacity': '1',
  'stroke-linecap': 'butt',
  'stroke-linejoin': 'miter',
  'stroke-dasharray': 'none',
  'stroke-dashoffset': '0px',
  'stroke-miterlimit': '4',
  'font-style': 'normal',
  'font-weight': '400',
  'text-anchor': 'start',
  'letter-spacing': 'normal',
  visibility: 'visible',
  opacity: '1',
  'stop-color': 'rgb(0, 0, 0)',
  'stop-opacity': '1',
};

const SKIPPED = new Set(['title', 'desc', 'metadata', 'script', 'style']);

/** SVG attributes that move or size geometry without changing CSS paint rules. */
const SVG_NON_PAINT_ATTRS = new Set([
  'x', 'y', 'x1', 'y1', 'x2', 'y2', 'cx', 'cy', 'r', 'rx', 'ry',
  'width', 'height', 'd', 'points', 'transform', 'viewBox', 'preserveAspectRatio',
  'href', 'xlink:href', 'clip-path', 'title', 'role', 'aria-label', 'aria-hidden',
  'tabindex', 'data-cell-x', 'data-cell-y',
]);

/** Attributes on non-SVG ancestors that can change descendant CSS selectors or variables. */
function affectsDescendantPaint(name) {
  return name === 'class'
    || name === 'style'
    || name === 'disabled'
    || name === 'hidden'
    || name === 'id'
    || name === 'aria-pressed'
    || name === 'aria-selected'
    || name === 'aria-expanded'
    || name === 'aria-current'
    || name.startsWith('data-');
}

/** A colour the markup can hold: color(srgb r g b / a), as color-mix() computes, becomes rgba(). */
function plainColour(value) {
  return value.replace(/color\(srgb\s+([-\d.e]+)\s+([-\d.e]+)\s+([-\d.e]+)(?:\s*\/\s*([-\d.e]+%?))?\s*\)/g, (_, r, g, b, a) => {
    const channel = (v) => Math.round(Math.min(1, Math.max(0, Number(v))) * 255);
    const alpha = a === undefined ? 1 : a.endsWith('%') ? Number(a.slice(0, -1)) / 100 : Number(a);
    return alpha >= 1 ? `rgb(${channel(r)}, ${channel(g)}, ${channel(b)})` : `rgba(${channel(r)}, ${channel(g)}, ${channel(b)}, ${Number(alpha.toFixed(4))})`;
  });
}

function isElement(node) {
  return Boolean(node && node.nodeType === 1);
}

function localNameOf(el) {
  return el.localName ?? el.tagName?.toLowerCase() ?? '';
}

function isSvgElement(el) {
  return el.namespaceURI === 'http://www.w3.org/2000/svg' || localNameOf(el) === 'svg';
}

/** The outermost <svg> holding <paramref name="node"/>, or null outside one. */
function outermostSvg(node) {
  let svg = null;
  for (let at = isElement(node) ? node : node?.parentElement ?? node?.parentNode; at && isElement(at); at = at.parentElement ?? at.parentNode) {
    if (localNameOf(at) === 'svg' && isSvgElement(at)) {
      svg = at;
    }
  }
  return svg;
}

function inheritedKeyOf(values) {
  let key = '';
  for (let i = 0; i < INHERITED.length; i++) {
    if (i > 0) key += '\x1f';
    key += values[INHERITED[i]] ?? '';
  }
  return key;
}

function readComputedValues(el) {
  const style = getComputedStyle(el);
  const values = {};
  for (let i = 0; i < PROPERTIES.length; i++) {
    const p = PROPERTIES[i];
    values[p] = plainColour(style.getPropertyValue(p).trim());
  }
  return values;
}

/**
 * Keeps every inline SVG under <paramref name="root"/> painted with attributes.
 * Returns { paint, dispose }: paint() repaints everything now.
 */
export function paintInlineSvg(root) {
  // What this wrote on each element: property -> { authored, wrote }, so a later pass
  // can put back what the panel authored before reading the stylesheet's answer again.
  const written = new WeakMap();
  // Last computed { version, values, inheritedKey } per element, used as parent context
  // when painting incremental subtrees inside an already-painted SVG.
  const computedState = new WeakMap();
  // Style cache keyed by (svgContext, parentContext, localName, className, authoredKey),
  // cleared whenever the theme stylesheet or root CSS variables change.
  const styleCache = new Map();
  let themeVersion = 1;

  // Elements currently hovered or focused, so full repaints never read or poison
  // the shared static styleCache with transient :hover / :focus styles.
  const activeInteractive = new WeakSet();

  // Dirty subtrees to paint on the next pass: element -> bypassCache boolean.
  const dirtySubtrees = new Map();
  let all = false;
  let scheduled = false;
  let rafId = null;
  let disposed = false;

  const isElementInteractive = (el, svg) => {
    for (let at = el; at && isElement(at) && at !== svg; at = at.parentElement ?? at.parentNode) {
      if (activeInteractive.has(at)) {
        return true;
      }
      if (typeof at.matches === 'function') {
        try {
          if (at.matches(':hover, :focus, :focus-visible')) {
            return true;
          }
        } catch {
          // Ignore unsupported pseudo-class selectors in minimal runtimes.
        }
      }
    }
    return false;
  };

  const invalidateCache = () => {
    themeVersion++;
    styleCache.clear();
  };

  /** Returns the authored value for each property on `el` (reconciling panel overwrites) plus a cache key. */
  const readAuthored = (el) => {
    const mine = written.get(el);
    const authored = {};
    let authoredKey = '';
    for (let i = 0; i < PROPERTIES.length; i++) {
      const prop = PROPERTIES[i];
      const current = el.getAttribute(prop);
      let orig = current;
      if (mine && mine.has(prop)) {
        const rec = mine.get(prop);
        if (current === rec.wrote) {
          orig = rec.authored;
        } else {
          // The panel set it since: that is what it authored now.
          mine.delete(prop);
        }
      }
      authored[prop] = orig;
      if (orig !== null) {
        authoredKey += `${prop}=${orig};`;
      }
    }
    return { mine, authored, authoredKey };
  };

  /** Restores previously written attributes on `el` so getComputedStyle sees authored state. */
  const restoreAuthored = (el, mine) => {
    if (!mine || mine.size === 0) {
      return;
    }
    for (const [property, record] of mine) {
      if (el.getAttribute(property) !== record.wrote) {
        mine.delete(property);
        continue;
      }
      if (record.authored === null) {
        el.removeAttribute(property);
      } else {
        el.setAttribute(property, record.authored);
      }
    }
  };

  /** Ensures `el` has up-to-date computed values in `computedState` (walking ancestors up to `svg` if needed). */
  const ensureAncestorState = (el, svg) => {
    const existing = computedState.get(el);
    if (existing && existing.version === themeVersion) {
      return existing;
    }
    const mine = written.get(el);
    restoreAuthored(el, mine);
    const values = readComputedValues(el);
    const state = { version: themeVersion, values, inheritedKey: inheritedKeyOf(values) };
    computedState.set(el, state);
    // Re-apply what we had written so restoring an ancestor doesn't leave it stripped.
    if (mine && mine.size > 0) {
      for (const [property, record] of mine) {
        el.setAttribute(property, record.wrote);
      }
    }
    return state;
  };

  /**
   * Paints one or more elements (and their descendants) inside a single `<svg>`.
   * Pass 1 resolves styles (hitting `styleCache` where safe, or restoring+reading on miss).
   * Pass 2 writes only the attributes that differ from what is currently set.
   */
  const paintBatch = (svg, subtrees) => {
    if (!svg.isConnected && svg !== root && !root.contains?.(svg)) {
      return;
    }

    const svgClass = svg.getAttribute('class') ?? '';
    const svgParentClass = (svg.parentElement ?? svg.parentNode)?.getAttribute?.('class') ?? '';
    const svgContext = `${svgClass}\x1e${svgParentClass}`;

    // Collect elements in tree order without duplicates, tracking per-element bypassCache.
    const elementBypass = new Map();
    const elements = [];
    const visit = (node, bypass) => {
      if (!isElement(node)) {
        return;
      }
      const name = localNameOf(node);
      if (SKIPPED.has(name)) {
        return;
      }
      const prev = elementBypass.get(node);
      if (prev === undefined) {
        elementBypass.set(node, bypass);
        elements.push(node);
      } else {
        if (bypass && !prev) {
          elementBypass.set(node, true);
        }
        return;
      }
      const children = node.children;
      if (children) {
        for (let i = 0; i < children.length; i++) {
          visit(children[i], bypass);
        }
      }
    };

    for (const [subRoot, bypass] of subtrees) {
      visit(subRoot, bypass);
    }
    if (elements.length === 0) {
      return;
    }

    // Pass 1: resolve computed paint values without writing new attributes mid-pass.
    const resolved = [];
    for (let i = 0; i < elements.length; i++) {
      const el = elements[i];
      const bypass = elementBypass.get(el);
      const { mine, authored, authoredKey } = readAuthored(el);
      const isRoot = el === svg;

      let parentState = null;
      if (!isRoot) {
        const parentEl = el.parentElement ?? el.parentNode;
        if (parentEl && isElement(parentEl)) {
          parentState = ensureAncestorState(parentEl, svg);
        }
      }

      const inlineStyle = el.getAttribute('style');
      const elId = el.getAttribute('id');
      const interactive = bypass || (!isRoot && isElementInteractive(el, svg));
      const cacheable = !interactive && !isRoot && !elId && !inlineStyle;
      let cacheKey = null;
      let values = null;

      if (cacheable) {
        const parentEl = el.parentElement ?? el.parentNode;
        const parentClass = parentEl?.getAttribute?.('class') ?? '';
        const cls = el.getAttribute('class') ?? '';
        cacheKey = `${svgContext}\0${parentClass}\0${parentState?.inheritedKey ?? ''}\0${localNameOf(el)}\0${cls}\0${authoredKey}`;
        values = styleCache.get(cacheKey) ?? null;
      }

      if (values === null) {
        restoreAuthored(el, mine);
        values = readComputedValues(el);
        if (cacheable && cacheKey !== null) {
          styleCache.set(cacheKey, values);
        }
      }

      const state = { version: themeVersion, values, inheritedKey: inheritedKeyOf(values) };
      computedState.set(el, state);
      resolved.push({ el, isRoot, values, parentValues: parentState?.values ?? null, authored, mine });
    }

    // Pass 2: apply minimal presentation attribute diffs.
    for (let i = 0; i < resolved.length; i++) {
      const { el, isRoot, values, parentValues, authored } = resolved[i];
      let mine = resolved[i].mine;

      for (let j = 0; j < PROPERTIES.length; j++) {
        const property = PROPERTIES[j];
        const value = values[property];
        if (!value) {
          continue;
        }
        const orig = authored[property];
        let wanted;
        if (orig !== null) {
          wanted = value;
        } else if (parentValues && INHERITS.has(property)) {
          wanted = parentValues[property] === value ? null : value;
        } else {
          wanted = INITIAL[property] === value ? null : value;
        }
        // The root carries the page's text colour for currentColor, and its font for text.
        if (isRoot && (property === 'color' || property === 'font-family' || property === 'font-size')) {
          wanted = value;
        }

        const current = el.getAttribute(property);
        if (wanted === null || wanted === orig) {
          if (mine && mine.has(property)) {
            if (orig === null) {
              if (current !== null) {
                el.removeAttribute(property);
              }
            } else if (current !== orig) {
              el.setAttribute(property, orig);
            }
            mine.delete(property);
          }
          continue;
        }

        if (!mine) {
          mine = new Map();
          written.set(el, mine);
        }
        if (!mine.has(property)) {
          mine.set(property, { authored: orig, wrote: wanted });
        } else {
          mine.get(property).wrote = wanted;
        }
        if (current !== wanted) {
          el.setAttribute(property, wanted);
        }
      }
    }
  };

  const run = () => {
    scheduled = false;
    rafId = null;
    if (disposed) {
      return;
    }

    if (all) {
      all = false;
      dirtySubtrees.clear();
      const svgs = [...root.getElementsByTagName('svg')].filter((svg) => outermostSvg(svg) === svg);
      for (const svg of svgs) {
        paintBatch(svg, [[svg, false]]);
      }
      return;
    }

    if (dirtySubtrees.size === 0) {
      return;
    }

    // Group dirty subtrees by their outermost <svg> and prune entries contained in another dirty subtree.
    const bySvg = new Map();
    for (const [node, bypass] of dirtySubtrees) {
      if (!node.isConnected && !root.contains?.(node)) {
        continue;
      }
      const svg = outermostSvg(node);
      if (!svg) {
        continue;
      }
      let map = bySvg.get(svg);
      if (!map) {
        map = new Map();
        bySvg.set(svg, map);
      }
      map.set(node, Boolean(map.get(node) || bypass));
    }
    dirtySubtrees.clear();

    for (const [svg, subtrees] of bySvg) {
      if (subtrees.has(svg)) {
        paintBatch(svg, [[svg, subtrees.get(svg)]]);
      } else {
        paintBatch(svg, [...subtrees.entries()]);
      }
    }
  };

  const schedule = () => {
    if (scheduled || disposed) {
      return;
    }
    scheduled = true;
    if (typeof requestAnimationFrame === 'function') {
      rafId = requestAnimationFrame(run);
    } else {
      queueMicrotask(run);
    }
  };

  const markSubtree = (node, bypass = false) => {
    if (!isElement(node)) {
      return;
    }
    const prev = dirtySubtrees.get(node);
    dirtySubtrees.set(node, Boolean(prev || bypass));
    schedule();
  };

  const markDescendants = (container, bypass = false) => {
    if (!isElement(container)) {
      return;
    }
    const svgs = container.getElementsByTagName('svg');
    if (svgs.length === 0) {
      return;
    }
    for (let i = 0; i < svgs.length; i++) {
      const svg = outermostSvg(svgs[i]);
      if (svg) {
        markSubtree(svg, bypass);
      }
    }
  };

  const markAddedNode = (node) => {
    if (!isElement(node)) {
      return;
    }
    const name = localNameOf(node);
    if (name === 'style') {
      invalidateCache();
      all = true;
      schedule();
      return;
    }
    const inside = outermostSvg(node);
    if (inside) {
      markSubtree(node, false);
      return;
    }
    if (node.getElementsByTagName('style').length > 0) {
      invalidateCache();
      all = true;
      schedule();
      return;
    }
    markDescendants(node, false);
  };

  const observer = typeof MutationObserver === 'function'
    ? new MutationObserver((mutations) => {
      for (let i = 0; i < mutations.length; i++) {
        const mutation = mutations[i];
        const target = mutation.target;
        if (mutation.type === 'attributes') {
          const name = mutation.attributeName ?? '';
          if (OUR_PROPERTIES.has(name) || name.startsWith('data-rusty-')) {
            continue;
          }
          if (!isElement(target)) {
            continue;
          }
          // Skip no-op attribute writes (e.g. el.dataset.x = sameValue).
          const currentVal = target.getAttribute(name);
          if (mutation.oldValue !== undefined && mutation.oldValue === currentVal) {
            continue;
          }
          const inside = outermostSvg(target);
          if (inside) {
            if (!SVG_NON_PAINT_ATTRS.has(name)) {
              markSubtree(target, false);
            }
            continue;
          }
          if (localNameOf(target) === 'style') {
            invalidateCache();
            all = true;
            schedule();
            continue;
          }
          if (!affectsDescendantPaint(name)) {
            continue;
          }
          if (target === root || target === document.documentElement || target === document.body) {
            invalidateCache();
            all = true;
            schedule();
          } else if (name === 'style') {
            // Inline CSS custom properties on an ancestor (e.g. layout/skin panel) can shift colours.
            if (target.getElementsByTagName('svg').length > 0) {
              invalidateCache();
              markDescendants(target, false);
            }
          } else {
            // Ancestor class/disabled/hidden/data-* change: repaint only SVGs inside this ancestor.
            markDescendants(target, true);
          }
        } else if (mutation.type === 'characterData') {
          const parent = target.parentElement ?? target.parentNode;
          if (isElement(parent) && localNameOf(parent) === 'style') {
            invalidateCache();
            all = true;
            schedule();
          }
        } else if (mutation.type === 'childList') {
          if (isElement(target) && localNameOf(target) === 'style') {
            invalidateCache();
            all = true;
            schedule();
            continue;
          }
          const added = mutation.addedNodes;
          for (let j = 0; j < added.length; j++) {
            markAddedNode(added[j]);
          }
          const removed = mutation.removedNodes;
          for (let j = 0; j < removed.length; j++) {
            const rem = removed[j];
            if (isElement(rem) && (localNameOf(rem) === 'style' || rem.getElementsByTagName('style').length > 0)) {
              invalidateCache();
              all = true;
              schedule();
              break;
            }
          }
        }
      }
    })
    : null;

  observer?.observe(root, {
    subtree: true,
    childList: true,
    attributes: true,
    attributeOldValue: true,
    characterData: true,
  });

  // :hover and :focus restyle without a DOM mutation; transitions end after one.
  // Restrict to elements inside an SVG (repainting only that element's subtree, or
  // the enclosing icon SVG when inside an interactive HTML control like a button)
  // so moving the pointer over page containers never triggers a map-wide repaint.
  const onInteractive = (event) => {
    const target = event.target;
    if (!isElement(target)) {
      return;
    }
    const entering = event.type === 'pointerover' || event.type === 'focusin';
    const leaving = event.type === 'pointerout' || event.type === 'focusout';
    if (entering) {
      activeInteractive.add(target);
    } else if (leaving) {
      activeInteractive.delete(target);
    }

    const inside = outermostSvg(target);
    if (inside) {
      const control = inside.closest?.('button, a, [role="button"]');
      if (control) {
        markSubtree(inside, true);
      } else {
        markSubtree(target, true);
      }
      return;
    }
    const control = target.closest?.('button, a, [role="button"]');
    if (control) {
      markDescendants(control, true);
    }
  };
  const events = ['pointerover', 'pointerout', 'focusin', 'focusout', 'transitionend'];
  for (const name of events) {
    root.addEventListener(name, onInteractive, true);
  }

  all = true;
  schedule();

  return {
    paint() {
      invalidateCache();
      all = true;
      run();
    },
    dispose() {
      disposed = true;
      if (rafId !== null && typeof cancelAnimationFrame === 'function') {
        cancelAnimationFrame(rafId);
        rafId = null;
      }
      observer?.disconnect();
      for (const name of events) {
        root.removeEventListener(name, onInteractive, true);
      }
    },
  };
}
