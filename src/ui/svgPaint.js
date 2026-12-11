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

/** A colour the markup can hold: color(srgb r g b / a), as color-mix() computes, becomes rgba(). */
function plainColour(value) {
  return value.replace(/color\(srgb\s+([-\d.e]+)\s+([-\d.e]+)\s+([-\d.e]+)(?:\s*\/\s*([-\d.e]+%?))?\s*\)/g, (_, r, g, b, a) => {
    const channel = (v) => Math.round(Math.min(1, Math.max(0, Number(v))) * 255);
    const alpha = a === undefined ? 1 : a.endsWith('%') ? Number(a.slice(0, -1)) / 100 : Number(a);
    return alpha >= 1 ? `rgb(${channel(r)}, ${channel(g)}, ${channel(b)})` : `rgba(${channel(r)}, ${channel(g)}, ${channel(b)}, ${Number(alpha.toFixed(4))})`;
  });
}

/** The outermost <svg> holding <paramref name="node"/>, or null outside one. */
function outermostSvg(node) {
  let svg = null;
  for (let at = node instanceof Element ? node : node?.parentElement; at; at = at.parentElement) {
    if (at.namespaceURI === 'http://www.w3.org/2000/svg' && at.localName === 'svg') {
      svg = at;
    }
  }
  return svg;
}

/**
 * Keeps every inline SVG under <paramref name="root"/> painted with attributes.
 * Returns { paint, dispose }: paint() repaints everything now.
 */
export function paintInlineSvg(root) {
  // What this wrote on each element: property -> { authored, wrote }, so a later pass
  // can put back what the panel authored before reading the stylesheet's answer again.
  const written = new WeakMap();
  const dirty = new Set();
  let all = false;
  let scheduled = false;

  const paintSvg = (svg) => {
    const elements = [svg, ...svg.querySelectorAll('*')].filter((el) => !SKIPPED.has(el.localName));

    // Put back what was authored, so the computed style is the stylesheet's, not last pass's.
    for (const el of elements) {
      const mine = written.get(el);
      if (!mine) {
        continue;
      }
      for (const [property, record] of mine) {
        if (el.getAttribute(property) !== record.wrote) {
          // The panel set it since: that is what it authored now.
          mine.delete(property);
          continue;
        }
        if (record.authored === null) {
          el.removeAttribute(property);
        } else {
          el.setAttribute(property, record.authored);
        }
      }
    }

    // Read every element's computed paint in one go, then write.
    const computed = new Map(elements.map((el) => {
      const style = getComputedStyle(el);
      return [el, Object.fromEntries(PROPERTIES.map((p) => [p, plainColour(style.getPropertyValue(p).trim())]))];
    }));
    for (const el of elements) {
      const values = computed.get(el);
      const parent = el === svg ? null : computed.get(el.parentElement);
      for (const property of PROPERTIES) {
        const value = values[property];
        if (!value) {
          continue;
        }
        const authored = el.getAttribute(property);
        let wanted;
        if (authored !== null) {
          wanted = value;
        } else if (parent && INHERITS.has(property)) {
          wanted = parent[property] === value ? null : value;
        } else {
          wanted = INITIAL[property] === value ? null : value;
        }
        // The root carries the page's text colour for currentColor, and its font for text.
        if (el === svg && (property === 'color' || property === 'font-family' || property === 'font-size')) {
          wanted = value;
        }
        if (wanted === null || wanted === authored) {
          continue;
        }
        let mine = written.get(el);
        if (!mine) {
          mine = new Map();
          written.set(el, mine);
        }
        if (!mine.has(property)) {
          mine.set(property, { authored, wrote: wanted });
        } else {
          mine.get(property).wrote = wanted;
        }
        el.setAttribute(property, wanted);
      }
    }
  };

  const run = () => {
    scheduled = false;
    const targets = all ? [...root.getElementsByTagName('svg')].filter((svg) => outermostSvg(svg) === svg) : [...dirty];
    all = false;
    dirty.clear();
    for (const svg of targets) {
      if (svg.isConnected) {
        paintSvg(svg);
      }
    }
  };

  const schedule = (later = false) => {
    if (!scheduled) {
      scheduled = true;
      if (later) {
        requestAnimationFrame(run);
      } else {
        queueMicrotask(run);
      }
    }
  };

  // Marks the SVG a node is in, or the SVGs a node holds, for the next pass.
  const mark = (node, later = false) => {
    if (!(node instanceof Element)) {
      return;
    }
    const inside = outermostSvg(node);
    if (inside) {
      dirty.add(inside);
    } else if (node.localName === 'style' || node === root || node === document.documentElement || node === document.body) {
      all = true;
    } else {
      for (const svg of node.getElementsByTagName('svg')) {
        dirty.add(outermostSvg(svg));
      }
    }
    if (dirty.size > 0 || all) {
      schedule(later);
    }
  };

  const ours = new Set(PROPERTIES);
  const observer = new MutationObserver((mutations) => {
    for (const mutation of mutations) {
      if (mutation.type === 'attributes') {
        // This pass's own writes are paint attributes, and the window marks an SVG it must draw
        // again with data-rusty-*; any other change of class, style or state may change paint.
        const name = mutation.attributeName ?? '';
        if (!ours.has(name) && !name.startsWith('data-rusty-')) {
          mark(mutation.target);
        }
      } else if (mutation.type === 'characterData') {
        mark(mutation.target.parentElement);
      } else {
        mark(mutation.target);
        for (const added of mutation.addedNodes) {
          mark(added);
        }
      }
    }
  });
  observer.observe(root, { subtree: true, childList: true, attributes: true, characterData: true });

  // :hover and focus restyle without a mutation; transitions end after one.
  const onPointer = (event) => mark(event.target, true);
  const events = ['pointerover', 'pointerout', 'focusin', 'focusout', 'transitionend'];
  for (const name of events) {
    root.addEventListener(name, onPointer, true);
  }

  all = true;
  schedule();

  return {
    paint() {
      all = true;
      run();
    },
    dispose() {
      observer.disconnect();
      for (const name of events) {
        root.removeEventListener(name, onPointer, true);
      }
    },
  };
}
