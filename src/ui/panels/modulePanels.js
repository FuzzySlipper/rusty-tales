import { element, button, selectBox, fill, picture } from '../dom.js';
import { child, commandTemplate, display, holds, keyMatches, pressCell, read, rememberBucket, resolveTabs, scope, shown, svgShapes, template, walk } from './panelBinding.js';

/** The places (`openPlace` in the projection) the game draws its own window for; a module's panel draws any other. */
export const builtinPlaces = ['shop', 'temple', 'training', 'tavern', 'vault'];

/**
 * Module panels: the `panel` definitions modules declare (`tales schema panel`),
 * drawn from their declarations over the projection. A panel holds no game
 * state. What it shows is its source, a domain's slice in the projection; every button sends a
 * command line, the same line the console and `tales play` take. The only
 * state kept here is presentation: which panel the player opened with its
 * key, which tab shows, the picked row or cell, a choice or a typed value
 * not yet sent.
 */
export function createModulePanels(send, ui, dragDrop = null) {
  const opened = new Set();
  const held = new Map(); // panel id -> { names: picks, choices and inputs by name; tabs: the page each tab strip shows }
  let lastView = null;
  let lastKey = null;
  let sessionKey = null;

  const reset = () => {
    opened.clear();
    held.clear();
    lastKey = null;
    sessionKey = null;
  };

  const syncSession = (view) => {
    if (view?.screen !== 'play' && view?.screen !== 'combat') {
      if (opened.size > 0 || held.size > 0 || lastKey !== null || sessionKey !== null) {
        reset();
      }
      return;
    }
    if (view.screen === 'play') {
      const nextKey = `${view.seed ?? ''}|${view.campaignName ?? ''}`;
      if (sessionKey !== null && sessionKey !== nextKey) {
        reset();
      }
      sessionKey = nextKey;
    }
  };

  const heldOf = (panel) => {
    if (!held.has(panel.id)) {
      held.set(panel.id, { names: {}, memory: {}, tabs: {} });
    }
    return held.get(panel.id);
  };

  /** Syncs remembered per-key picks/choices into state.names before rendering a panel. */
  const syncRemembered = (panel, state, source) => {
    const root = scope(source, state.names);
    const visit = (list, from, path) => {
      for (let i = 0; i < (list?.length ?? 0); i++) {
        const c = list[i];
        if (!c || !shown(c, from)) {
          continue;
        }
        const subPath = `${path}.${i}`;
        const heldName = c.pick ?? (c.kind === 'choice' ? c.name : null);
        if (heldName && c.remember_by) {
          const bucket = rememberBucket(c, from);
          const memKey = `${heldName}::${bucket}`;
          if (Object.prototype.hasOwnProperty.call(state.memory, memKey)) {
            state.names[heldName] = state.memory[memKey];
          } else {
            delete state.names[heldName];
          }
        }
        if (c.kind === 'section') {
          visit(c.body, from, subPath);
        } else if (c.kind === 'tabs') {
          const tabKey = tabMemoryKey(subPath, c, from);
          const resolved = resolveTabs(c, from, state.tabs[tabKey]);
          if (c.pick && resolved.activeItem !== undefined) {
            state.names[c.pick] = resolved.activeItem;
          }
          if (resolved.chosenIndex >= 0) {
            const page = resolved.pages[resolved.chosenIndex];
            visit(page.body, page.scope, `${subPath}.p${resolved.chosenIndex}`);
          }
        }
      }
    };
    visit(panel.body, root, 'b');
  };

  const sourceOf = (view, panel) => {
    if (typeof panel.source === 'string' && panel.source.startsWith('view:')) {
      const ref = panel.source.slice(5);
      const key = ref.includes(':') ? ref : `${panel.module}:${ref}`;
      const projected = view?.slices?.views?.[key];
      return projected && typeof projected === 'object' && !Array.isArray(projected) && view?.slices?.scripts
        ? { ...projected, $scripts: view.slices.scripts }
        : projected;
    }
    const source = view?.slices?.[panel.source];
    if (panel.source === 'scripts') {
      const own = source?.[panel.module];
      return own && typeof own === 'object' ? { ...own, $scripts: source } : own;
    }
    if (source && typeof source === 'object' && !Array.isArray(source) && view?.slices?.scripts) {
      return { ...source, $scripts: view.slices.scripts };
    }
    return source;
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
    syncSession(view);
    lastView = view;
    return openedPanel(view);
  };
  const isHud = (panel) => panel?.placement === 'hud';
  const openedPanel = (view) => (view?.slices?.panels ?? []).find((panel) => !isHud(panel) && panel.key && opened.has(panel.id) && shows(view, panel)) ?? null;

  /** The first overlay panel without a key whose source and when hold, as a shop shows while the party is at one. */
  const automaticPanel = (view) => (view?.slices?.panels ?? []).find((panel) => !isHud(panel) && !panel.key && shows(view, panel)) ?? null;

  /** Non-blocking HUD panels docked beside play without pausing real-time play. */
  const hudPanels = (view) => {
    syncSession(view);
    lastView = view;
    if (view?.screen !== 'play') {
      return [];
    }
    return (view?.slices?.panels ?? []).filter((panel) => isHud(panel) && (!panel.key || opened.has(panel.id)) && shows(view, panel));
  };

  const lastHudKeys = new Map();
  const renderDockList = (view, slot, active, container) => {
    if (!container) {
      return false;
    }
    if (active.length === 0) {
      if (lastHudKeys.get(slot) !== '') {
        lastHudKeys.set(slot, '');
        container.hidden = true;
        container.replaceChildren();
      }
      return false;
    }
    const key = JSON.stringify(active.map((panel) => keyOf(view, panel)));
    if (key === lastHudKeys.get(slot) && !container.hidden) {
      return true;
    }
    lastHudKeys.set(slot, key);
    container.hidden = false;
    container.replaceChildren(...active.map((panel) => {
      const state = heldOf(panel);
      const source = sourceOf(view, panel);
      syncRemembered(panel, state, source);
      const root = scope(source, state.names);
      const draw = { panel, state, play, refresh, onInput: [], view, dragDrop };
      const titleText = template(panel.title, root).text;
      const slotPanelClass = slot === 'bottom_hotbar'
        ? ' gb-hud-hotbar-panel'
        : slot === 'center_hud'
          ? ' gb-hud-center-panel'
          : '';
      const slotBodyClass = slot === 'bottom_hotbar'
        ? ' gb-mp-hotbar'
        : slot === 'center_hud'
          ? ' gb-mp-center-hud'
          : '';
      return element('section', { class: `gb-hud-module-panel${slotPanelClass}`, 'data-panel': panel.id },
        titleText && slot !== 'bottom_hotbar' ? element('h3', { class: 'gb-hud-module-title' }, titleText) : '',
        element('div', { class: `gb-mp gb-mp-hud${slotBodyClass}` }, ...controls(panel.body, root, draw, `hud:${panel.id}`)));
    }));
    return true;
  };

  const renderHud = (view, containers) => {
    const active = hudPanels(view);
    if (containers && !('controls' in containers) && !('beside_log' in containers) && !('bottom_hotbar' in containers) && !('center_hud' in containers)) {
      return renderDockList(view, 'controls', active, containers);
    }
    const targets = containers ?? {};
    const besidePanels = active.filter((panel) => panel.dock === 'beside_log');
    const hotbarPanels = targets.bottom_hotbar ? active.filter((panel) => panel.dock === 'bottom_hotbar') : [];
    const centerPanels = targets.center_hud ? active.filter((panel) => panel.dock === 'center_hud') : [];
    const controlsPanels = active.filter((panel) =>
      panel.dock !== 'beside_log'
      && (!targets.bottom_hotbar || panel.dock !== 'bottom_hotbar')
      && (!targets.center_hud || panel.dock !== 'center_hud'));
    const result = {
      controls: renderDockList(view, 'controls', controlsPanels, targets.controls),
      beside_log: renderDockList(view, 'beside_log', besidePanels, targets.beside_log),
    };
    if ('bottom_hotbar' in targets) {
      result.bottom_hotbar = renderDockList(view, 'bottom_hotbar', hotbarPanels, targets.bottom_hotbar);
    }
    if ('center_hud' in targets) {
      result.center_hud = renderDockList(view, 'center_hud', centerPanels, targets.center_hud);
    }
    return result;
  };

  const play = (command) => send({ action: 'play', command });

  const refresh = () => {
    lastKey = null;
    ui.refresh?.();
  };

  /** The overlay content of a panel: its heading and body. */
  const content = (view, panel) => {
    const state = heldOf(panel);
    const source = sourceOf(view, panel);
    syncRemembered(panel, state, source);
    const root = scope(source, state.names);
    const close = panel.key
      ? button('✕', () => {
        opened.delete(panel.id);
        refresh();
      }, { class: 'gb-close', 'aria-label': 'Close', 'data-focus-key': 'overlay:close' })
      : '';
    const draw = { panel, state, play, refresh, onInput: [], view, dragDrop };
    return [
      element('h2', {}, element('span', {}, template(panel.title, root).text), element('small', {}, panel.key ? `${panel.key} ` : '', close)),
      element('div', { class: 'gb-body gb-mp', 'data-panel': panel.id }, ...controls(panel.body, root, draw, 'b')),
    ];
  };

  /** A key that tells whether a panel would draw differently, so a projection that changes nothing it reads doesn't redraw it. */
  const keyOf = (view, panel) => JSON.stringify([panel.id, sourceOf(view, panel), held.get(panel.id) ?? null, view?.panelIcons ?? null]);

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
    const inventoryOpen = view?.packs?.open !== null && view?.packs?.open !== undefined;
    if (view?.screen !== 'play' || view?.video?.active || view?.fxPreview?.active || inventoryOpen || ui.isOpen?.()) {
      return;
    }
    const showing = openedPanel(view) ?? automaticPanel(view);
    const builtinModal = builtinPlaces.includes(view.openPlace);
    if (!openedPanel(view) && builtinModal) {
      return;
    }
    if (showing) {
      const body = panelBody(showing.id);
      const pressed = [...(body?.querySelectorAll('[data-key]') ?? [])]
        .find((node) => keyMatches(node.getAttribute('data-key'), event));
      if (pressed) {
        event.preventDefault();
        event.stopImmediatePropagation?.();
        if (!pressed.disabled) {
          pressed.click();
        }
        return;
      }
      if (event.key === 'Escape' && showing.key && opened.has(showing.id)) {
        event.preventDefault();
        event.stopImmediatePropagation?.();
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
          event.stopImmediatePropagation?.();
          buttons[(at + (event.key === 'ArrowLeft' ? -1 : 1) + buttons.length) % buttons.length].click();
          return;
        }
      }
    } else if (!builtinModal) {
      for (const hudPanel of hudPanels(view)) {
        const body = panelBody(hudPanel.id);
        const pressed = [...(body?.querySelectorAll('[data-key]') ?? [])]
          .find((node) => keyMatches(node.getAttribute('data-key'), event));
        if (pressed) {
          event.preventDefault();
          event.stopImmediatePropagation?.();
          if (!pressed.disabled) {
            pressed.click();
          }
          return;
        }
      }
    }
    const toggled = (view.slices?.panels ?? []).find((panel) => panel.key && keyMatches(panel.key, event) && (opened.has(panel.id) || shows(view, panel)));
    if (toggled) {
      event.preventDefault();
      event.stopImmediatePropagation?.();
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
    hudPanels,
    renderHud,
    content,
    changed,
    reset: () => {
      reset();
      lastHudKeys.clear();
    },
    dispose: () => window.removeEventListener('keydown', onKeyDown),
  };
}

function panelBody(id) {
  return [...document.querySelectorAll('[data-panel]')].find((node) => node.getAttribute('data-panel') === id) ?? null;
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
    case 'drop_zone':
      return [dropZone(control, from)];
    case 'section': {
      const title = control.title ? element('h3', {}, template(control.title, from).text) : '';
      return [element('section', { class: `gb-mp-section gb-mp-${control.layout ?? 'column'}` }, title, ...controls(control.body, from, draw, path))];
    }
    case 'tabs':
      return [tabs(control, from, draw, path)];
    case 'svg':
      return [svgCanvas(control, from)];
    default:
      return [];
  }
}

function dropZone(control, from) {
  const label = template(control.label ?? 'Drop here', from).text;
  const accepts = Array.isArray(control.accepts) && control.accepts.length > 0 ? control.accepts.join(',') : '';
  const attrs = {
    class: 'gb-mp-drop-zone',
    'data-drop-target': 'panel',
    'data-drop-id': control.id ?? 'panel',
  };
  if (accepts) {
    attrs['data-drop-accepts'] = accepts;
  }
  if (control.command) {
    attrs['data-drop-command'] = control.command;
  }
  return element('div', attrs, element('span', {}, label));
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

function resolveActionIcon(action, from, view) {
  if (action.iconPicture && typeof action.iconPicture === 'object' && action.iconPicture.url) {
    return action.iconPicture;
  }
  if (typeof action.icon !== 'string' || !action.icon.trim()) {
    return null;
  }
  const trimmed = action.icon.trim();
  const singleBinding = /^\{([^{}]+)\}$/.exec(trimmed);
  if (singleBinding) {
    const val = read(singleBinding[1], from);
    if (val && typeof val === 'object' && val.url) {
      return val;
    }
    if (typeof val === 'string') {
      return view?.panelIcons?.[val] ?? null;
    }
    return null;
  }
  const resolved = template(trimmed, from).text;
  return resolved ? (view?.panelIcons?.[resolved] ?? null) : null;
}

function actionButton(action, from, draw, focusKey) {
  const label = template(action.label, from).text;
  const keyText = action.key ? template(action.key, from).text : '';
  const tipText = action.tip ? template(action.tip, from).text : '';
  const iconPic = resolveActionIcon(action, from, draw.view);
  const evaluate = () => {
    const command = commandTemplate(action.command, from);
    const enabled = !command.missing && (!action.enabled || holds(action.enabled, from));
    return { command, enabled };
  };
  let current = evaluate();
  const buildTitle = () => {
    if (current.command.missing) {
      return `${action.command} (needs a value)`;
    }
    if (tipText) {
      return tipText;
    }
    return iconPic
      ? `${label}${keyText ? ` (${keyText})` : ''} — ${current.command.text}`
      : current.command.text;
  };
  const attributes = { 'data-focus-key': focusKey, title: buildTitle() };
  if (keyText) {
    attributes['data-key'] = keyText;
    attributes['aria-keyshortcuts'] = keyText;
  }
  if (iconPic) {
    attributes.class = 'gb-mp-action-tile';
    attributes['aria-label'] = label || current.command.text;
  }
  if (!current.enabled) {
    attributes.disabled = '';
  }
  // A button that asks first shows its question on the first press and sends on the second.
  const asking = action.confirm && draw.state.confirming === focusKey;
  const text = asking ? `${template(action.confirm, from).text} Press again to confirm.` : keyText ? `${label} (${keyText})` : label;
  const node = button(iconPic && !asking ? '' : text, () => {
    current = evaluate();
    if (!current.enabled) {
      return;
    }
    if (action.confirm && !asking) {
      draw.state.confirming = focusKey;
      draw.refresh();
      return;
    }
    delete draw.state.confirming;
    draw.play(current.command.text);
    if (draw.panel?.placement === 'hud') {
      node.blur?.();
    }
  }, attributes);
  if (iconPic && !asking) {
    node.append(
      element('span', { class: 'gb-mp-tile-icon' }, ...picture(iconPic, label, 36)),
      keyText ? element('kbd', { class: 'gb-mp-tile-key' }, keyText) : '',
      label ? element('span', { class: 'gb-mp-tile-label' }, label) : '',
    );
  }
  draw.onInput?.push(() => {
    current = evaluate();
    node.disabled = !current.enabled;
    node.title = buildTitle();
  });
  return node;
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

function writeHeld(draw, control, from, name, value) {
  if (value === undefined) {
    delete draw.state.names[name];
    if (control.remember_by) {
      delete draw.state.memory[`${name}::${rememberBucket(control, from)}`];
    }
  } else {
    draw.state.names[name] = value;
    if (control.remember_by) {
      draw.state.memory[`${name}::${rememberBucket(control, from)}`] = value;
    }
  }
}

function readHeld(draw, control, from, name) {
  if (control.remember_by) {
    const memKey = `${name}::${rememberBucket(control, from)}`;
    if (Object.prototype.hasOwnProperty.call(draw.state.memory, memKey)) {
      draw.state.names[name] = draw.state.memory[memKey];
      return draw.state.memory[memKey];
    }
    delete draw.state.names[name];
    return undefined;
  }
  return draw.state.names[name];
}

function tabMemoryKey(path, control, from) {
  return control.remember_by ? `${path}::${rememberBucket(control, from)}` : path;
}

function list(control, from, draw, path) {
  const items = read(control.items, from);
  const rows = Array.isArray(items) ? items : [];
  const isGrid = control.layout === 'grid' || control.layout === 'tiles';
  const columns = isGrid && control.columns ? integer(control.columns, from) : 0;
  const node = element('div', { class: isGrid ? 'gb-mp-list gb-mp-list-grid' : 'gb-mp-list', role: 'list' });
  if (isGrid && columns > 0) {
    node.style.gridTemplateColumns = `repeat(${columns}, minmax(0, 1fr))`;
  }
  if (rows.length === 0) {
    node.append(element('p', { class: 'gb-mp-note' }, control.empty ?? ''));
    return node;
  }
  const picked = control.pick ? readHeld(draw, control, from, control.pick) : undefined;
  rows.forEach((item, index) => {
    const row = child(from, item);
    const hasLabel = Boolean(control.label);
    const label = hasLabel ? template(control.label, row).text : '';
    const detail = control.detail ? template(control.detail, row).text : '';
    const isPicked = picked !== undefined && JSON.stringify(picked) === JSON.stringify(item);
    const togglePick = () => {
      writeHeld(draw, control, from, control.pick, isPicked ? undefined : item);
      draw.refresh();
    };
    const head = control.pick
      ? button(label || `#${index + 1}`, togglePick, { class: 'gb-mp-pick', 'aria-pressed': String(isPicked), 'data-focus-key': `${path}.r${index}`, 'data-row': '' })
      : (hasLabel ? element('span', { class: 'gb-mp-label', tabindex: '-1', 'data-row': '' }, label) : '');
    const nestedBody = control.body?.length
      ? element('div', { class: 'gb-mp-row-body' }, ...controls(control.body, row, draw, `${path}.r${index}.b`))
      : '';
    const rowActions = (control.actions ?? []).filter((action) => shown(action, row));
    const rowEl = element('div', { class: `gb-mp-row${isGrid ? ' gb-mp-tile' : ''}${isPicked ? ' gb-mp-picked' : ''}${control.draggable ? ' gb-mp-draggable' : ''}`, role: 'listitem', title: control.tip ? template(control.tip, row).text : '' },
      ...(control.picture ? picture(read(control.picture, row), label, 32) : []),
      element('div', { class: 'gb-mp-main' }, head, ...badges(control, row), detail ? element('small', {}, detail) : '', nestedBody),
      rowActions.length > 0
        ? element('div', { class: 'gb-mp-row-actions' }, ...rowActions.map((action, actionIndex) => actionButton(action, row, draw, `${path}.r${index}.a${actionIndex}`)))
        : '');
    if (control.draggable && draw.dragDrop) {
      const dragId = template(control.draggable.id, row).text;
      const dragLabel = control.draggable.label ? template(control.draggable.label, row).text : (label || dragId);
      const dragMemberRaw = control.draggable.member ? template(control.draggable.member, row).text : '';
      const dragMember = Number.parseInt(dragMemberRaw, 10);
      if (dragId) {
        rowEl.setAttribute('data-drag-kind', control.draggable.kind);
        rowEl.setAttribute('data-drag-id', dragId);
        rowEl.addEventListener('pointerdown', (ev) => {
          if (ev.button !== 0 || ev.target?.closest?.('button, input, select')) {
            return;
          }
          draw.dragDrop.begin({
            kind: control.draggable.kind,
            id: dragId,
            label: dragLabel,
            member: Number.isInteger(dragMember) && dragMember >= 1 ? dragMember : undefined,
          }, ev);
        });
      }
    }
    node.append(rowEl);
  });
  roving(node, '[data-row]', isGrid && columns > 0 ? columns : 1);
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

function resolveCellPicture(spec, here, view) {
  if (!spec) {
    return null;
  }
  const raw = read(spec, here);
  if (raw && typeof raw === 'object' && raw.url) {
    return raw;
  }
  if (typeof raw === 'string' && raw.trim()) {
    return view?.panelIcons?.[raw.trim()] ?? null;
  }
  return null;
}

function resolveCellMeter(spec, here) {
  if (!spec) {
    return null;
  }
  if (typeof spec === 'string') {
    const raw = read(spec, here);
    if (raw === undefined || raw === null) {
      return null;
    }
    return Math.max(0, Math.min(1, number(raw)));
  }
  if (typeof spec === 'object') {
    const valRaw = spec.value ? read(spec.value, here) : undefined;
    if (valRaw === undefined || valRaw === null) {
      return null;
    }
    const value = number(valRaw);
    const max = spec.max ? number(read(spec.max, here)) : 1;
    return max > 0 ? Math.max(0, Math.min(1, value / max)) : 0;
  }
  return null;
}

function resolveCellTone(spec, here) {
  if (typeof spec !== 'string' || !spec.trim()) {
    return '';
  }
  if (spec.includes('{')) {
    return template(spec, here).text.trim();
  }
  const raw = read(spec, here);
  if (raw !== undefined && raw !== null && raw !== '') {
    return String(raw).trim();
  }
  return '';
}

function grid(control, from, draw, path) {
  const cells = read(control.cells, from);
  const placed = (Array.isArray(cells) ? cells : [])
    .map((cell) => ({ cell, row: whole(walk(cell, control.row.split('.'))), col: whole(walk(cell, control.col.split('.'))) }))
    .filter((entry) => entry.row !== null && entry.col !== null);
  const at = new Map(placed.map((entry) => [`${entry.row},${entry.col}`, entry.cell]));
  const span = extent(control, placed, from);
  const cols = span.cols[1] - span.cols[0] + 1;
  const picked = control.pick ? readHeld(draw, control, from, control.pick) : undefined;
  const compact = Boolean(control.compact);
  const backdropPic = control.backdropPicture && control.backdropPicture.url
    ? control.backdropPicture
    : (typeof control.backdrop === 'string' && control.backdrop ? (draw.view?.panelIcons?.[control.backdrop] ?? null) : null);
  const board = element('div', {
    class: `gb-mp-grid${compact ? ' gb-mp-grid-compact' : ''}${backdropPic ? ' gb-mp-grid-has-backdrop' : ''}`,
    role: 'grid',
    'aria-label': control.pick ?? control.cells,
  });
  board.style.gridTemplateColumns = `${control.rows_label ? 'auto ' : ''}repeat(${Math.max(cols, 0)}, ${compact ? 'minmax(3em, auto)' : 'minmax(4.5em, 1fr)'})`;
  if (backdropPic?.url) {
    board.style.backgroundImage = `url("${backdropPic.url}")`;
    board.dataset.gbSampling = backdropPic.sampling === 'linear' ? 'linear' : 'nearest';
  }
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
      const cellPic = data && control.picture ? resolveCellPicture(control.picture, here, draw.view) : null;
      const cellMeter = data && control.meter ? resolveCellMeter(control.meter, here) : null;
      const cellTone = data && control.tone ? resolveCellTone(control.tone, here) : '';
      const isPicked = picked !== undefined && picked.row === r && picked.col === c;
      const filled = Boolean(data && (label || cellPic));
      const confirmKey = `${path}.c${r}.${c}`;
      const press = pressCell(control, here, { picked, cell, filled, confirming: draw.state.confirming, key: confirmKey });
      const placing = press.kind === 'send' || press.kind === 'ask';
      const asking = press.kind === 'send' && press.asked;
      const tip = asking
        ? `${press.question} Press again to confirm.`
        : placing ? `${press.label}: ${press.command}` : control.tip && data ? template(control.tip, here).text : '';
      let meterNode = '';
      if (cellMeter !== null) {
        const fillNode = element('span', { class: 'gb-mp-cell-meter-fill' });
        fillNode.style.width = `${Math.round(cellMeter * 1000) / 10}%`;
        meterNode = element('span', {
          class: 'gb-mp-cell-meter',
          role: 'meter',
          'aria-valuemin': '0',
          'aria-valuemax': '1',
          'aria-valuenow': String(Math.round(cellMeter * 100) / 100),
        }, fillNode);
      }
      const labelText = label || (data ? '' : template(control.empty ?? '·', here).text);
      const content = [
        cellPic ? element('span', { class: 'gb-mp-cell-thumb' }, ...picture(cellPic, label || '', compact ? 40 : 48)) : '',
        labelText || !cellPic ? element('span', { class: 'gb-mp-cell-label' }, labelText) : '',
        asking ? element('small', { class: 'gb-mp-ask' }, `${press.question} Press again to confirm.`) : '',
        ...(data ? badges(control, here) : []),
        detail ? element('small', {}, detail) : '',
        meterNode,
      ];
      const classes = `gb-mp-cell${data ? '' : ' gb-mp-empty'}${isPicked ? ' gb-mp-picked' : ''}${placing ? ' gb-mp-target' : ''}${cellPic ? ' gb-mp-has-picture' : ''}`;
      const cellAttrs = { class: classes, role: 'gridcell', title: tip };
      if (cellTone) {
        cellAttrs['data-tone'] = cellTone;
      }
      if (data?.action?.phase) {
        cellAttrs['data-phase'] = String(data.action.phase);
      }
      if (data?.hit_recent) {
        cellAttrs['data-hit-recent'] = 'true';
      }
      if (data?.moving) {
        cellAttrs['data-moving'] = 'true';
      }
      if (data && data.alive === false) {
        cellAttrs['data-alive'] = 'false';
      }
      if (!control.pick) {
        board.append(element('div', cellAttrs, ...content));
        continue;
      }
      const node = button('', () => {
        delete draw.state.confirming;
        if (press.kind === 'unpick') {
          writeHeld(draw, control, from, control.pick, undefined);
        } else if (press.kind === 'ask') {
          draw.state.confirming = confirmKey;
        } else if (press.kind === 'send') {
          writeHeld(draw, control, from, control.pick, undefined);
          draw.play(press.command);
        } else if (press.kind === 'pick') {
          writeHeld(draw, control, from, control.pick, cell);
        }
        draw.refresh();
      }, {
        ...cellAttrs,
        'aria-selected': String(isPicked),
        'data-focus-key': confirmKey,
        'data-cell': '',
      });
      node.append(...content);
      board.append(node);
    }
  }
  if (!control.pick) {
    return board;
  }
  roving(board, '[data-cell]', cols);
  if (compact) {
    return element('div', { class: 'gb-mp-board gb-mp-board-compact' }, board);
  }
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
  const current = readHeld(draw, control, from, control.name);
  const at = choices.findIndex((entry) => JSON.stringify(entry.option) === JSON.stringify(current));
  select.value = at >= 0 ? String(at) : '';
  if (at < 0 && current !== undefined) {
    writeHeld(draw, control, from, control.name, undefined);
  }
  select.addEventListener('change', () => {
    const picked = choices[Number(select.value)];
    if (select.value === '' || !picked) {
      writeHeld(draw, control, from, control.name, undefined);
    } else {
      writeHeld(draw, control, from, control.name, picked.option);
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
    // One word for text/number; line preserves multi-word phrases (quoted by commandTemplate).
    draw.state.names[control.name] = control.input === 'line'
      ? box.value.trim()
      : (box.value.trim().split(/\s+/)[0] ?? '');
    for (const sync of draw.onInput ?? []) {
      sync();
    }
  });
  box.addEventListener('change', () => draw.refresh());
  return element('label', { class: 'gb-mp-field' }, control.label ? template(control.label, from).text : '', box);
}

function tabs(control, from, draw, path) {
  const key = tabMemoryKey(path, control, from);
  const resolved = resolveTabs(control, from, draw.state.tabs[key]);
  if (resolved.pages.length === 0) {
    return element('div', {});
  }
  const active = resolved.pages[resolved.chosenIndex];
  if (control.pick && resolved.activeItem !== undefined) {
    writeHeld(draw, control, from, control.pick, resolved.activeItem);
  }
  const strip = element('div', { class: 'gb-mp-tabs', role: 'tablist' }, ...resolved.pages.map((page, index) => button(page.title, () => {
    draw.state.tabs[key] = control.items ? page.key : index;
    if (control.pick && page.item !== undefined) {
      writeHeld(draw, control, from, control.pick, page.item);
    }
    draw.refresh();
  }, { role: 'tab', 'aria-selected': String(index === resolved.chosenIndex), 'data-focus-key': `${path}.t${index}` })));
  return element('div', { class: 'gb-mp-tabbed' }, strip, element('div', { role: 'tabpanel' }, ...controls(active.body, active.scope, draw, `${path}.p${resolved.chosenIndex}`)));
}

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgNode(tag, attrs = {}) {
  const node = typeof document.createElementNS === 'function'
    ? document.createElementNS(SVG_NS, tag)
    : document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v !== undefined && v !== null && v !== '') {
      node.setAttribute(k, String(v));
    }
  }
  return node;
}

function svgCanvas(control, from) {
  const viewBox = template(control.view_box, from).text || '0 0 100 100';
  const label = control.label ? template(control.label, from).text : '';
  const svg = svgNode('svg', {
    class: 'gb-mp-svg',
    viewBox,
    role: 'img',
    'aria-label': label || 'Figure',
  });
  if (control.width) {
    svg.style.width = template(control.width, from).text;
  }
  if (control.height) {
    svg.style.height = template(control.height, from).text;
  }
  for (const shape of svgShapes(control, from)) {
    const childNode = svgNode(shape.tag, shape.attrs);
    if (shape.text) {
      childNode.textContent = shape.text;
    }
    svg.append(childNode);
  }
  return element('figure', { class: 'gb-mp-svg-wrap' }, svg, label ? element('figcaption', {}, label) : '');
}
