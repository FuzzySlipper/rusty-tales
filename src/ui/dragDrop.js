import { element, picture } from './dom.js';

/**
 * Generalized UI drag-and-drop substrate shared across Inventory, Portraits,
 * Spellbook/Sheet, Hotbar slots, Module Panel drop zones, and the 3D/2D world viewport.
 *
 * Standard drag payload:
 *   { kind: "item" | "spell" | "action" | "skill" | "panel_item", id, label?, member?, slot?, container?, from?, meta? }
 *
 * Every resolved drop dispatches a deterministic `play` command (`ui-drop ...`, `hotbar ...`,
 * or a declarative panel drop_zone command template) so CLI/`tales play` parity is 100% preserved.
 */
export function createDragDrop({ root, viewSurface, send, getView, syncInteractive }) {
  let active = null; // { payload, startX, startY, started, ghost }
  let externalDragging = false;

  const setViewDragInteractive = (dragging) => {
    if (!viewSurface) {
      return;
    }
    if (dragging) {
      viewSurface.setAttribute('data-rusty-ui-interactive', '');
      viewSurface.dataset.dropActive = 'true';
    } else {
      delete viewSurface.dataset.dropActive;
      syncInteractive?.();
    }
  };

  const acceptsPayload = (el, payload) => {
    if (!el) {
      return false;
    }
    const accepts = el.getAttribute('data-drop-accepts');
    if (!accepts) {
      return true;
    }
    const list = accepts.split(',').map((s) => s.trim()).filter(Boolean);
    return list.length === 0 || list.includes(payload.kind);
  };

  const highlightTargets = (payload) => {
    for (const el of document.querySelectorAll('[data-drop-target]')) {
      el.classList.toggle('gb-dd-accepts', Boolean(payload) && acceptsPayload(el, payload));
      if (!payload) {
        el.classList.remove('gb-drop-hover');
      }
    }
  };

  const findDropTarget = (x, y, payload) => {
    const hit = document.elementFromPoint?.(x, y);
    if (!hit) {
      return null;
    }
    const target = hit.closest?.('[data-drop-target]') ?? null;
    if (!target || !acceptsPayload(target, payload)) {
      return null;
    }
    return { target, hit };
  };

  const formatDropCommand = (payload, targetKind, targetId, coords = null) => {
    const member = Number.isInteger(payload.member) && payload.member >= 1 ? payload.member : 0;
    const slot = payload.slot ? String(payload.slot).replace(/\s+/g, '_') : '-';
    const id = String(payload.id).includes(' ') ? `"${String(payload.id).replace(/"/g, '\\"')}"` : String(payload.id);
    const tid = String(targetId).includes(' ') ? `"${String(targetId).replace(/"/g, '\\"')}"` : String(targetId);
    const base = `ui-drop ${payload.kind} ${id} ${targetKind} ${tid} ${member} ${slot}`;
    return coords ? `${base} ${coords.x} ${coords.y}` : base;
  };

  /**
   * Resolves a drop of `payload` at viewport coordinates `(x, y)`.
   * Returns `true` when a drop target handled it, or `false` if dropped onto nothing.
   */
  const resolveDrop = (payload, x, y) => {
    if (!payload || !payload.kind || !payload.id) {
      return false;
    }
    const found = findDropTarget(x, y, payload);
    if (!found) {
      // Dragging a bound hotbar slot off the bar clears that slot.
      if (typeof payload.slot === 'string' && payload.slot.startsWith('hotbar:')) {
        const slotNum = payload.slot.slice('hotbar:'.length);
        const memberSuffix = Number.isInteger(payload.member) && payload.member >= 1 ? ` ${payload.member}` : '';
        send({ action: 'play', command: `hotbar clear ${slotNum}${memberSuffix}` });
        return true;
      }
      return false;
    }

    const { target, hit } = found;
    const kind = target.getAttribute('data-drop-target');
    const id = target.getAttribute('data-drop-id') ?? '';

    if (kind === 'hotbar') {
      send({ action: 'play', command: formatDropCommand(payload, 'hotbar', id) });
      return true;
    }

    if (kind === 'portrait') {
      send({ action: 'play', command: formatDropCommand(payload, 'portrait', id) });
      return true;
    }

    if (kind === 'panel') {
      const cmdTemplate = target.getAttribute('data-drop-command');
      if (cmdTemplate) {
        const memberStr = Number.isInteger(payload.member) && payload.member >= 1 ? String(payload.member) : '1';
        const line = cmdTemplate
          .replace(/\{id\}/g, String(payload.id))
          .replace(/\{kind\}/g, String(payload.kind))
          .replace(/\{member\}/g, memberStr);
        send({ action: 'play', command: line });
        return true;
      }
      send({ action: 'play', command: formatDropCommand(payload, 'panel', id || 'panel') });
      return true;
    }

    if (kind === 'world') {
      // Check whether the drop landed on a projected combat/world object hitbox inside the viewport.
      const objectHit = hit.closest?.('[data-world-object], [data-combat-id]');
      const objectId = objectHit?.getAttribute('data-world-object') || objectHit?.getAttribute('data-combat-id');
      if (objectId) {
        send({ action: 'play', command: formatDropCommand(payload, 'world_object', objectId) });
        return true;
      }
      const view = getView?.();
      const px = Math.floor(Number(view?.position?.x ?? 0));
      const py = Math.floor(Number(view?.position?.y ?? 0));
      send({ action: 'play', command: formatDropCommand(payload, 'world_ground', 'ground', { x: px, y: py }) });
      return true;
    }

    return false;
  };

  const onMove = (event) => {
    if (!active) {
      return;
    }
    if (!active.started && Math.hypot(event.clientX - active.startX, event.clientY - active.startY) > 5) {
      active.started = true;
      const iconNodes = active.payload.iconPicture?.url
        ? picture(active.payload.iconPicture, active.payload.label ?? active.payload.id, 28)
        : [];
      active.ghost = element('div', { class: `gb-dd-ghost${iconNodes.length ? ' has-icon' : ''}`, 'aria-hidden': 'true' },
        ...(iconNodes.length ? [element('span', { class: 'gb-dd-ghost-icon' }, ...iconNodes)] : []),
        element('span', { class: 'gb-dd-ghost-text' },
          element('span', { class: 'gb-dd-ghost-kind' }, active.payload.kind),
          element('strong', {}, active.payload.label ?? active.payload.id)));
      root.append(active.ghost);
      setViewDragInteractive(true);
      highlightTargets(active.payload);
    }

    if (active.started) {
      active.ghost.style.left = `${event.clientX}px`;
      active.ghost.style.top = `${event.clientY}px`;
      for (const el of document.querySelectorAll('.gb-drop-hover')) {
        el.classList.remove('gb-drop-hover');
      }
      const found = findDropTarget(event.clientX, event.clientY, active.payload);
      found?.target?.classList.add('gb-drop-hover');
    }
  };

  const cleanup = () => {
    window.removeEventListener('pointermove', onMove);
    window.removeEventListener('pointerup', onUp);
    window.removeEventListener('pointercancel', onCancel);
    active?.ghost?.remove();
    active = null;
    highlightTargets(null);
    if (!externalDragging) {
      setViewDragInteractive(false);
    }
  };

  const onUp = (event) => {
    if (!active) {
      return;
    }
    const ended = active;
    cleanup();
    if (ended.started) {
      resolveDrop(ended.payload, event.clientX, event.clientY);
    }
  };

  const onCancel = () => {
    cleanup();
  };

  /** Begins a pointer-based drag session carrying `payload`. */
  const begin = (payload, event) => {
    if (!payload || !payload.kind || !payload.id) {
      return;
    }
    if (event && typeof event.button === 'number' && event.button !== 0) {
      return;
    }
    cleanup();
    active = {
      payload,
      startX: event?.clientX ?? 0,
      startY: event?.clientY ?? 0,
      started: false,
      ghost: null,
    };
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
    window.addEventListener('pointercancel', onCancel);
  };

  /** Allows Inventory's internal drag controller to surface world/hotbar/portrait drop zones while dragging. */
  const setExternalDrag = (payloadOrNull) => {
    externalDragging = Boolean(payloadOrNull);
    setViewDragInteractive(externalDragging);
    highlightTargets(payloadOrNull);
  };

  /** Updates `.gb-drop-hover` on external `[data-drop-target]` elements during an Inventory drag. */
  const updateExternalHover = (x, y, payload) => {
    const found = findDropTarget(x, y, payload);
    if (found?.target) {
      found.target.classList.add('gb-drop-hover');
      return found.target;
    }
    return null;
  };

  const isDragging = () => Boolean(active?.started) || externalDragging;

  const dispose = () => {
    cleanup();
    externalDragging = false;
  };

  return { begin, resolveDrop, setExternalDrag, updateExternalHover, isDragging, dispose };
}
