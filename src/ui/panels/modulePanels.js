import { element, button, selectBox, fill, picture } from '../dom.js';

/**
 * Module panels: the `panel` definitions modules declare (`tales schema panel`),
 * drawn from their declarations over the projection. A panel holds no game
 * state. What it shows is its source in the projection; every button sends a
 * command line, the same line the console and `tales play` take. The only
 * state kept here is presentation: which panel the player opened with its
 * key, which tab shows, the picked row or cell, a choice or a typed value
 * not yet sent.
 */
export function createModulePanels(send, ui) {
  const opened = new Set();
  const held = new Map(); // panel id -> { names: picks, choices and inputs by name; tabs: the page each tab strip shows }
  let lastView = null;
  let lastKey = null;

  const heldOf = (panel) => {
    if (!held.has(panel.id)) {
      held.set(panel.id, { names: {}, tabs: {} });
    }
    return held.get(panel.id);
  };

  const sourceOf = (view, panel) => {
    const source = view?.[panel.source];
    return panel.source === 'scripts' ? source?.[panel.module] : source;
  };

  const shows = (view, panel) => {
    const source = sourceOf(view, panel);
    if (source === undefined || source === null) {
      return false;
    }
    return !panel.when || holds(panel.when, scope(source, heldOf(panel).names));
  };

  /** The panel the player opened with its key, if it can show; the overlay asks on every projection, so the keys read the latest. */
  const playerPanel = (view) => {
    lastView = view;
    return openedPanel(view);
  };
  const openedPanel = (view) => (view?.panels ?? []).find((panel) => panel.key && opened.has(panel.id) && shows(view, panel)) ?? null;

  /** The first panel without a key whose source and when hold, as a shop shows while the party is at one. */
  const automaticPanel = (view) => (view?.panels ?? []).find((panel) => !panel.key && shows(view, panel)) ?? null;

  const play = (command) => send({ action: 'play', command });

  const refresh = () => {
    lastKey = null;
    ui.refresh?.();
  };

  /** The overlay content of a panel: its heading and body. */
  const content = (view, panel) => {
    const state = heldOf(panel);
    const root = scope(sourceOf(view, panel), state.names);
    const close = panel.key
      ? button('✕', () => {
        opened.delete(panel.id);
        refresh();
      }, { class: 'gb-close', 'aria-label': 'Close', 'data-focus-key': 'overlay:close' })
      : '';
    const draw = { panel, state, play, refresh };
    return [
      element('h2', {}, element('span', {}, template(panel.title, root).text), element('small', {}, panel.key ? `${panel.key} ` : '', close)),
      element('div', { class: 'gb-body gb-mp', 'data-panel': panel.id }, ...controls(panel.body, root, draw, 'b')),
    ];
  };

  /** A key that tells whether a panel would draw differently, so a projection that changes nothing it reads doesn't redraw it. */
  const keyOf = (view, panel) => JSON.stringify([panel.id, sourceOf(view, panel), held.get(panel.id) ?? null]);

  const changed = (view, panel) => {
    const key = keyOf(view, panel);
    const differs = key !== lastKey;
    lastKey = key;
    return differs;
  };

  const onKeyDown = (event) => {
    const tag = event.target?.tagName;
    if (event.repeat || event.ctrlKey || event.metaKey || event.altKey || tag === 'INPUT' || tag === 'TEXTAREA' || event.target?.isContentEditable) {
      return;
    }
    const view = lastView;
    if (view?.screen !== 'play') {
      return;
    }
    const showing = openedPanel(view) ?? automaticPanel(view);
    if (showing) {
      const body = panelBody(showing.id);
      const pressed = [...(body?.querySelectorAll('[data-key]') ?? [])]
        .find((node) => keyMatches(node.getAttribute('data-key'), event));
      if (pressed) {
        event.preventDefault();
        if (!pressed.disabled) {
          pressed.click();
        }
        return;
      }
      if (event.key === 'Escape' && showing.key && opened.has(showing.id)) {
        event.preventDefault();
        opened.delete(showing.id);
        refresh();
        return;
      }
      if (event.shiftKey && (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
        const tabs = body?.querySelector('[role="tablist"]');
        const buttons = tabs ? [...tabs.querySelectorAll('button')] : [];
        const at = buttons.findIndex((node) => node.getAttribute('aria-selected') === 'true');
        if (buttons.length > 1) {
          event.preventDefault();
          buttons[(at + (event.key === 'ArrowLeft' ? -1 : 1) + buttons.length) % buttons.length].click();
          return;
        }
      }
    }
    const toggled = (view.panels ?? []).find((panel) => panel.key && keyMatches(panel.key, event));
    if (toggled) {
      event.preventDefault();
      if (opened.has(toggled.id)) {
        opened.delete(toggled.id);
        refresh();
        return;
      }
      opened.clear();
      opened.add(toggled.id);
      refresh();
      // Keys go to the panel, not to play, while one of its controls has focus.
      panelBody(toggled.id)?.querySelector('button:not([disabled]), select, input')?.focus({ preventScroll: true });
    }
  };
  window.addEventListener('keydown', onKeyDown);

  return {
    playerPanel,
    automaticPanel,
    content,
    changed,
    dispose: () => window.removeEventListener('keydown', onKeyDown),
  };
}

function panelBody(id) {
  return [...document.querySelectorAll('[data-panel]')].find((node) => node.getAttribute('data-panel') === id) ?? null;
}

/* ---------- binding ---------- */

/** A place to read paths from: the row or cell being drawn, its parents, the panel's source and the held names. */
function scope(root, names) {
  return { item: undefined, parent: null, root, names };
}

function child(parent, item) {
  return { item, parent, root: parent.root, names: parent.names };
}

function walk(value, segments) {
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
function read(path, from) {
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

function present(value) {
  return !(value === undefined || value === null || value === false || value === 0 || value === '' || (Array.isArray(value) && value.length === 0));
}

function holds(condition, from) {
  const text = condition.trim();
  return text.startsWith('!') ? !present(read(text.slice(1), from)) : present(read(text, from));
}

function shown(control, from) {
  return !control.when || holds(control.when, from);
}

function display(value) {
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
function template(text, from) {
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

function keyMatches(spec, event) {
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

/* ---------- controls ---------- */

function controls(list, from, draw, path) {
  return (list ?? []).flatMap((control, index) => (shown(control, from) ? control_(control, from, draw, `${path}.${index}`) : []));
}

function control_(control, from, draw, path) {
  switch (control.kind) {
    case 'text': {
      const style = control.style ?? 'plain';
      return [element(style === 'mono' ? 'pre' : 'p', { class: `gb-mp-text gb-mp-${style}` }, template(control.text, from).text)];
    }
    case 'meter':
      return [meter(control, from)];
    case 'image': {
      const label = template(control.label ?? '', from).text;
      return [element('figure', { class: 'gb-mp-image' }, ...picture(read(control.picture, from), label, 96), label ? element('figcaption', {}, label) : '')];
    }
    case 'list':
      return [list(control, from, draw, path)];
    case 'grid':
      return [grid(control, from, draw, path)];
    case 'actions':
      return [element('div', { class: 'gb-row gb-mp-actions' }, ...(control.actions ?? []).filter((action) => shown(action, from)).map((action, index) => actionButton(action, from, draw, `${path}.a${index}`)))];
    case 'choice':
      return [choice(control, from, draw, path)];
    case 'input':
      return [input(control, from, draw, path)];
    case 'section': {
      const title = control.title ? element('h3', {}, template(control.title, from).text) : '';
      return [element('section', { class: `gb-mp-section gb-mp-${control.layout ?? 'column'}` }, title, ...controls(control.body, from, draw, path))];
    }
    case 'tabs':
      return [tabs(control, from, draw, path)];
    default:
      return [];
  }
}

function number(value) {
  const result = Array.isArray(value) ? value.length : Number(value ?? 0);
  return Number.isFinite(result) ? result : 0;
}

function meter(control, from) {
  const value = number(read(control.value, from));
  const max = control.max ? number(read(control.max, from)) : 1;
  const fraction = max > 0 ? Math.max(0, Math.min(1, value / max)) : 0;
  const label = control.label ? template(control.label, from).text : '';
  const text = control.text ? template(control.text, from).text : control.max ? `${display(value)}/${display(max)}` : `${Math.round(fraction * 100)}%`;
  const bar = element('div', { class: 'gb-mp-meter', role: 'meter', 'aria-valuemin': '0', 'aria-valuemax': String(max), 'aria-valuenow': String(value), 'aria-label': label || text },
    element('div', { class: 'gb-mp-meter-fill' }),
    element('span', {}, text));
  bar.firstChild.style.width = `${Math.round(fraction * 1000) / 10}%`;
  return element('div', { class: 'gb-mp-meter-row' }, label ? element('span', { class: 'gb-mp-meter-label' }, label) : '', bar);
}

function badges(control, from) {
  return (control.badges ?? []).filter((badge) => shown(badge, from)).map((badge) => element('span', { class: `gb-mp-badge gb-mp-${badge.tone ?? 'plain'}` }, template(badge.text, from).text));
}

function actionButton(action, from, draw, focusKey) {
  const label = template(action.label, from).text;
  const command = template(action.command, from);
  const enabled = !command.missing && (!action.enabled || holds(action.enabled, from));
  const attributes = { 'data-focus-key': focusKey, title: command.missing ? `${action.command} (needs a value)` : command.text };
  if (action.key) {
    attributes['data-key'] = action.key;
    attributes['aria-keyshortcuts'] = action.key;
  }
  if (!enabled) {
    attributes.disabled = '';
  }
  // A button that asks first shows its question on the first press and sends on the second.
  const asking = action.confirm && draw.state.confirming === focusKey;
  const text = asking ? `${template(action.confirm, from).text} Press again to confirm.` : action.key ? `${label} (${action.key})` : label;
  return button(text, () => {
    if (action.confirm && !asking) {
      draw.state.confirming = focusKey;
      draw.refresh();
      return;
    }
    delete draw.state.confirming;
    draw.play(command.text);
  }, attributes);
}

/** Arrow keys move focus between a container's items: up/down in a list, all four on a board. */
function roving(container, selector, columns) {
  container.addEventListener('keydown', (event) => {
    const items = [...container.querySelectorAll(selector)];
    const at = items.indexOf(document.activeElement);
    if (at < 0 || event.shiftKey) {
      return;
    }
    const step = { ArrowUp: -columns, ArrowDown: columns, ArrowLeft: columns > 1 ? -1 : 0, ArrowRight: columns > 1 ? 1 : 0 }[event.key];
    if (!step) {
      return;
    }
    const next = items[at + step];
    if (next) {
      event.preventDefault();
      next.focus();
    }
  });
}

function list(control, from, draw, path) {
  const items = read(control.items, from);
  const rows = Array.isArray(items) ? items : [];
  const node = element('div', { class: 'gb-mp-list', role: 'list' });
  if (rows.length === 0) {
    node.append(element('p', { class: 'gb-mp-note' }, control.empty ?? ''));
    return node;
  }
  const picked = control.pick ? draw.state.names[control.pick] : undefined;
  rows.forEach((item, index) => {
    const row = child(from, item);
    const label = template(control.label, row).text;
    const detail = control.detail ? template(control.detail, row).text : '';
    const isPicked = picked !== undefined && JSON.stringify(picked) === JSON.stringify(item);
    const head = control.pick
      ? button(label, () => {
        if (isPicked) {
          delete draw.state.names[control.pick];
        } else {
          draw.state.names[control.pick] = item;
        }
        draw.refresh();
      }, { class: 'gb-mp-pick', 'aria-pressed': String(isPicked), 'data-focus-key': `${path}.r${index}`, 'data-row': '' })
      : element('span', { class: 'gb-mp-label', tabindex: '-1', 'data-row': '' }, label);
    node.append(element('div', { class: `gb-mp-row${isPicked ? ' gb-mp-picked' : ''}`, role: 'listitem', title: control.tip ? template(control.tip, row).text : '' },
      ...(control.picture ? picture(read(control.picture, row), label, 32) : []),
      element('div', { class: 'gb-mp-main' }, head, ...badges(control, row), detail ? element('small', {}, detail) : ''),
      element('div', { class: 'gb-mp-row-actions' }, ...(control.actions ?? []).filter((action) => shown(action, row)).map((action, actionIndex) => actionButton(action, row, draw, `${path}.r${index}.a${actionIndex}`)))));
  });
  roving(node, '[data-row]', 1);
  return node;
}

function integer(text, from) {
  const value = Number.parseInt(template(String(text), from).text, 10);
  return Number.isFinite(value) && value > 0 ? value : 0;
}

function whole(value) {
  const number = Number(value);
  return Number.isInteger(number) ? number : null;
}

/** The rows and columns a board spans: 0 to rows and cols less one, or else the cells' own extent. */
function extent(control, placed, from) {
  if (control.rows !== undefined || control.cols !== undefined) {
    return { rows: [0, integer(control.rows ?? 0, from) - 1], cols: [0, integer(control.cols ?? 0, from) - 1] };
  }
  const rows = placed.map((entry) => entry.row);
  const cols = placed.map((entry) => entry.col);
  return rows.length === 0
    ? { rows: [0, -1], cols: [0, -1] }
    : { rows: [Math.min(...rows), Math.max(...rows)], cols: [Math.min(...cols), Math.max(...cols)] };
}

function grid(control, from, draw, path) {
  const cells = read(control.cells, from);
  const placed = (Array.isArray(cells) ? cells : [])
    .map((cell) => ({ cell, row: whole(walk(cell, control.row.split('.'))), col: whole(walk(cell, control.col.split('.'))) }))
    .filter((entry) => entry.row !== null && entry.col !== null);
  const at = new Map(placed.map((entry) => [`${entry.row},${entry.col}`, entry.cell]));
  const span = extent(control, placed, from);
  const cols = span.cols[1] - span.cols[0] + 1;
  const picked = control.pick ? draw.state.names[control.pick] : undefined;
  const board = element('div', { class: 'gb-mp-grid', role: 'grid', 'aria-label': control.pick ?? control.cells });
  board.style.gridTemplateColumns = `${control.rows_label ? 'auto ' : ''}repeat(${Math.max(cols, 0)}, minmax(4.5em, 1fr))`;
  if (control.cols_label) {
    if (control.rows_label) {
      board.append(element('span', {}));
    }
    for (let c = span.cols[0]; c <= span.cols[1]; c++) {
      board.append(element('span', { class: 'gb-mp-axis' }, template(control.cols_label, child(from, { col: c })).text));
    }
  }
  for (let r = span.rows[0]; r <= span.rows[1]; r++) {
    if (control.rows_label) {
      board.append(element('span', { class: 'gb-mp-axis' }, template(control.rows_label, child(from, { row: r })).text));
    }
    for (let c = span.cols[0]; c <= span.cols[1]; c++) {
      const data = at.get(`${r},${c}`);
      const cell = { ...(data ?? {}), row: r, col: c };
      const here = child(from, cell);
      const label = data ? template(control.label, here).text : '';
      const detail = data && control.detail ? template(control.detail, here).text : '';
      const isPicked = picked !== undefined && picked.row === r && picked.col === c;
      const filled = Boolean(data && label);
      const placing = { ...here, names: { ...here.names, from: picked, to: cell } };
      const place = control.place && picked && !isPicked && (!control.place.enabled || holds(control.place.enabled, placing))
        ? template(control.place.command, placing)
        : null;
      const tip = place && !place.missing
        ? `${template(control.place.label ?? 'Place', placing).text}: ${place.text}`
        : control.tip && data ? template(control.tip, here).text : '';
      const content = [
        element('span', {}, label || (data ? '' : template(control.empty ?? '·', here).text)),
        ...(data ? badges(control, here) : []),
        detail ? element('small', {}, detail) : '',
      ];
      const classes = `gb-mp-cell${data ? '' : ' gb-mp-empty'}${isPicked ? ' gb-mp-picked' : ''}${place && !place.missing ? ' gb-mp-target' : ''}`;
      if (!control.pick) {
        board.append(element('div', { class: classes, role: 'gridcell', title: tip }, ...content));
        continue;
      }
      const node = button('', () => {
        if (isPicked) {
          delete draw.state.names[control.pick];
          draw.refresh();
        } else if (place && !place.missing) {
          delete draw.state.names[control.pick];
          draw.play(place.text);
          draw.refresh();
        } else if (filled) {
          draw.state.names[control.pick] = cell;
          draw.refresh();
        }
      }, {
        class: classes,
        role: 'gridcell',
        'aria-selected': String(isPicked),
        'data-focus-key': `${path}.c${r}.${c}`,
        'data-cell': '',
        title: tip,
      });
      node.append(...content);
      board.append(node);
    }
  }
  if (!control.pick) {
    return board;
  }
  roving(board, '[data-cell]', cols);
  const hint = picked
    ? `Picked ${template(control.label, child(from, picked)).text}: choose where it goes, or pick it again to let go.`
    : 'Pick a cell (Enter or click), then the cell it goes to.';
  return element('div', { class: 'gb-mp-board' }, board, element('p', { class: 'gb-mp-note' }, hint));
}

function choice(control, from, draw, path) {
  const options = read(control.options, from);
  const choices = (Array.isArray(options) ? options : []).map((option, index) => ({ id: String(index), name: template(control.text, child(from, option)).text, option }));
  const select = selectBox({ 'aria-label': control.label ? template(control.label, from).text : control.name, 'data-focus-key': path });
  fill(select, [{ id: '', name: '—' }, ...choices]);
  const current = draw.state.names[control.name];
  const at = choices.findIndex((entry) => JSON.stringify(entry.option) === JSON.stringify(current));
  select.value = at >= 0 ? String(at) : '';
  if (at < 0 && current !== undefined) {
    delete draw.state.names[control.name];
  }
  select.addEventListener('change', () => {
    const picked = choices[Number(select.value)];
    if (select.value === '' || !picked) {
      delete draw.state.names[control.name];
    } else {
      draw.state.names[control.name] = picked.option;
    }
    draw.refresh();
  });
  return element('label', { class: 'gb-mp-field' }, control.label ? template(control.label, from).text : '', select);
}

function input(control, from, draw, path) {
  if (!(control.name in draw.state.names) && control.start) {
    draw.state.names[control.name] = template(control.start, from).text;
  }
  const box = element('input', {
    type: control.input === 'number' ? 'number' : 'text',
    value: draw.state.names[control.name] ?? '',
    'aria-label': control.label ? template(control.label, from).text : control.name,
    'data-focus-key': path,
  });
  box.addEventListener('input', () => {
    // One word: a command line splits on spaces.
    draw.state.names[control.name] = box.value.trim().split(/\s+/)[0] ?? '';
  });
  box.addEventListener('change', () => draw.refresh());
  return element('label', { class: 'gb-mp-field' }, control.label ? template(control.label, from).text : '', box);
}

function tabs(control, from, draw, path) {
  const pages = (control.tabs ?? []).filter((tab) => shown(tab, from));
  if (pages.length === 0) {
    return element('div', {});
  }
  const chosen = Math.min(draw.state.tabs[path] ?? 0, pages.length - 1);
  const strip = element('div', { class: 'gb-mp-tabs', role: 'tablist' }, ...pages.map((tab, index) => button(template(tab.title, from).text, () => {
    draw.state.tabs[path] = index;
    draw.refresh();
  }, { role: 'tab', 'aria-selected': String(index === chosen), 'data-focus-key': `${path}.t${index}` })));
  return element('div', { class: 'gb-mp-tabbed' }, strip, element('div', { role: 'tabpanel' }, ...controls(pages[chosen].body, from, draw, `${path}.p${chosen}`)));
}
