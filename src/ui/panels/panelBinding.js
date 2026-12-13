/**
 * How a module panel reads its source: paths, conditions and text with braces,
 * and what pressing a board's cell does. No DOM here, so it is checked on its
 * own (tests/ui/panelBinding.test.mjs).
 */


/** A place to read paths from: the row or cell being drawn, its parents, the panel's source and the held names. */
export function scope(root, names) {
  return { item: undefined, parent: null, root, names };
}

export function child(parent, item) {
  return { item, parent, root: parent.root, names: parent.names };
}

export function walk(value, segments) {
  let at = value;
  for (const segment of segments) {
    if (at === undefined || at === null || typeof at !== 'object') {
      return undefined;
    }
    at = at[segment];
  }
  return at;
}

/** The value at a path: $.x from the source; name.x from a held pick, choice or input; else the innermost row or cell that has it, then the source. */
export function read(path, from) {
  const trimmed = path.trim();
  if (trimmed === '$') {
    return from.root;
  }
  if (trimmed.startsWith('$.')) {
    return walk(from.root, trimmed.slice(2).split('.'));
  }
  const segments = trimmed.split('.');
  if (Object.prototype.hasOwnProperty.call(from.names, segments[0])) {
    return walk(from.names[segments[0]], segments.slice(1));
  }
  for (let at = from; at; at = at.parent) {
    if (at.item !== undefined && at.item !== null && typeof at.item === 'object' && segments[0] in at.item) {
      return walk(at.item, segments);
    }
  }
  return walk(from.root, segments);
}

export function present(value) {
  return !(value === undefined || value === null || value === false || value === 0 || value === '' || (Array.isArray(value) && value.length === 0));
}

export function holds(condition, from) {
  const text = condition.trim();
  return text.startsWith('!') ? !present(read(text.slice(1), from)) : present(read(text, from));
}

export function shown(control, from) {
  return !control.when || holds(control.when, from);
}

export function display(value) {
  if (value === undefined || value === null) {
    return '';
  }
  if (typeof value === 'number') {
    return Number.isInteger(value) ? String(value) : String(Math.round(value * 100) / 100);
  }
  if (typeof value === 'object') {
    return Array.isArray(value) ? String(value.length) : '';
  }
  return String(value);
}

/** Text with its braces read; missing says a binding read nothing. */
export function template(text, from) {
  let missing = false;
  const result = (text ?? '').replace(/\{([^{}]*)\}/g, (_, path) => {
    const shownValue = display(read(path, from));
    if (shownValue === '') {
      missing = true;
    }
    return shownValue;
  });
  return { text: result, missing };
}

/**
 * Command-line template: reads braces like template(), and quotes any
 * multi-word or quote-containing value so the game's command tokenizer keeps
 * it as a single argument (for example character names like "Sir Roland").
 * If the placeholder is already immediately wrapped in matching quotes in the
 * template (such as `cast "{member.name}" {spell}`), inner quotes are escaped
 * without double-wrapping.
 */
export function commandTemplate(text, from) {
  let missing = false;
  const source = text ?? '';
  const result = source.replace(/\{([^{}]*)\}/g, (match, path, offset) => {
    const shownValue = display(read(path, from));
    if (shownValue === '') {
      missing = true;
      return '';
    }
    const before = offset > 0 ? source[offset - 1] : '';
    const after = offset + match.length < source.length ? source[offset + match.length] : '';
    if ((before === '"' && after === '"') || (before === '\'' && after === '\'')) {
      return shownValue.replace(/\\/g, '\\\\').replace(new RegExp(before, 'g'), `\\${before}`);
    }
    if (/\s|["']/.test(shownValue)) {
      return `"${shownValue.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"`;
    }
    return shownValue;
  });
  return { text: result, missing };
}

/** Per-key memory bucket (for example per party member via `remember_by: "selected_member"`). */
export function rememberBucket(control, from) {
  if (!control?.remember_by) {
    return '';
  }
  const value = read(control.remember_by, from);
  return display(value);
}

/**
 * Resolves static (`control.tabs`) or dynamic (`control.items` + `title` + `body`) tabs
 * against the current scope and any remembered key/index.
 */
export function resolveTabs(control, from, remembered) {
  if (control.items) {
    const raw = read(control.items, from);
    const items = Array.isArray(raw) ? raw : [];
    const pages = items.map((item, index) => {
      const itemScope = child(from, item);
      const key = control.id ? display(read(control.id, itemScope)) || String(index) : String(index);
      return {
        key,
        title: template(control.title ?? '', itemScope).text,
        body: control.body ?? [],
        scope: itemScope,
        item,
      };
    });
    if (pages.length === 0) {
      return { pages: [], chosenIndex: -1, activeKey: null, activeItem: undefined };
    }
    let chosenIndex = 0;
    if (typeof remembered === 'string' && remembered !== '') {
      const byKey = pages.findIndex((p) => p.key === remembered);
      if (byKey >= 0) {
        chosenIndex = byKey;
      }
    } else if (typeof remembered === 'number' && remembered >= 0 && remembered < pages.length) {
      chosenIndex = remembered;
    }
    return {
      pages,
      chosenIndex,
      activeKey: pages[chosenIndex].key,
      activeItem: pages[chosenIndex].item,
    };
  }

  const staticPages = (control.tabs ?? []).filter((tab) => shown(tab, from)).map((tab, index) => ({
    key: String(index),
    title: template(tab.title, from).text,
    body: tab.body ?? [],
    scope: from,
    item: undefined,
  }));
  if (staticPages.length === 0) {
    return { pages: [], chosenIndex: -1, activeKey: null, activeItem: undefined };
  }
  const numeric = typeof remembered === 'number' ? remembered : Number.parseInt(String(remembered ?? 0), 10);
  const chosenIndex = Number.isFinite(numeric) && numeric >= 0 ? Math.min(numeric, staticPages.length - 1) : 0;
  return {
    pages: staticPages,
    chosenIndex,
    activeKey: staticPages[chosenIndex].key,
    activeItem: undefined,
  };
}

const SVG_TAGS = new Set(['rect', 'circle', 'line', 'polygon', 'polyline', 'path', 'text']);
const SVG_ATTR_MAP = [
  ['x', 'x'],
  ['y', 'y'],
  ['width', 'width'],
  ['height', 'height'],
  ['rx', 'rx'],
  ['ry', 'ry'],
  ['cx', 'cx'],
  ['cy', 'cy'],
  ['r', 'r'],
  ['x1', 'x1'],
  ['y1', 'y1'],
  ['x2', 'x2'],
  ['y2', 'y2'],
  ['points', 'points'],
  ['d', 'd'],
  ['fill', 'fill'],
  ['stroke', 'stroke'],
  ['stroke_width', 'stroke-width'],
  ['strokeWidth', 'stroke-width'],
  ['stroke_dasharray', 'stroke-dasharray'],
  ['opacity', 'opacity'],
  ['font_size', 'font-size'],
  ['text_anchor', 'text-anchor'],
  ['class', 'class'],
];

/** Normalizes published coordinate shapes for an `svg` control into safe SVG tag + attribute descriptors. */
export function svgShapes(control, from) {
  const raw = read(control.shapes, from);
  const list = Array.isArray(raw) ? raw : [];
  const out = [];
  for (const shape of list) {
    if (!shape || typeof shape !== 'object') {
      continue;
    }
    const tag = String(shape.kind ?? '').toLowerCase();
    if (!SVG_TAGS.has(tag)) {
      continue;
    }
    const attrs = {};
    for (const [src, dest] of SVG_ATTR_MAP) {
      if (shape[src] !== undefined && shape[src] !== null && shape[src] !== '') {
        attrs[dest] = Array.isArray(shape[src]) ? shape[src].join(' ') : String(shape[src]);
      }
    }
    out.push({ tag, attrs, text: tag === 'text' ? display(shape.text) : '' });
  }
  return out;
}

export function keyMatches(spec, event) {
  if (!spec) {
    return false;
  }
  const parts = spec.split('+');
  const name = parts.pop();
  const shift = parts.some((part) => part.toLowerCase() === 'shift');
  if (shift !== event.shiftKey && name.length === 1) {
    return false;
  }
  if (shift && !event.shiftKey) {
    return false;
  }
  return name.length === 1 ? event.key.toLowerCase() === name.toLowerCase() : event.key === name;
}

/**
 * What pressing a board's cell does, as one of:
 * - { kind: 'unpick' }: it is the picked cell, so it lets go;
 * - { kind: 'ask', question }: place asks first (its confirm) and hasn't yet;
 * - { kind: 'send', command, label, asked }: place sends its command (asked when it asked first);
 * - { kind: 'pick' }: nothing is placed and the cell has something to pick;
 * - { kind: 'none' }.
 * Place reads the picked cell as from and this one as to, in its when,
 * enabled, label, confirm and command; it sends nothing while its when or
 * enabled doesn't hold or its command reads nothing.
 */
export function pressCell(control, here, { picked, cell, filled, confirming, key }) {
  const isPicked = picked !== undefined && picked !== null && picked.row === cell.row && picked.col === cell.col;
  if (isPicked) {
    return { kind: 'unpick' };
  }
  const place = control.place;
  if (place && picked !== undefined && picked !== null) {
    const placing = { ...here, names: { ...here.names, from: picked, to: cell } };
    const command = commandTemplate(place.command, placing);
    if (shown(place, placing) && (!place.enabled || holds(place.enabled, placing)) && !command.missing) {
      const label = template(place.label ?? 'Place', placing).text;
      if (place.confirm && confirming !== key) {
        return { kind: 'ask', question: template(place.confirm, placing).text, label, command: command.text };
      }
      return { kind: 'send', command: command.text, label, asked: Boolean(place.confirm), question: place.confirm ? template(place.confirm, placing).text : undefined };
    }
  }
  return filled ? { kind: 'pick' } : { kind: 'none' };
}
