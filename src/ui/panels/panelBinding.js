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
    const command = template(place.command, placing);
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
