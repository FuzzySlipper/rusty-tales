import { element, button } from '../dom.js';

/**
 * Compact status strip above the right side panel: compass facing, current
 * area/coordinates, Game menu button (which now houses Workbench), and a slim
 * sub-row for day/turn status plus any `slot: "top"` campaign HUD readouts.
 */
export function createStatus(ui, send) {
  const compass = element('span', { class: 'gb-compass', 'aria-hidden': 'true' });
  const where = element('output', { class: 'gb-where', id: 'rusty-tales-status', 'aria-live': 'polite' });
  const clockBtn = button('▶ Live', () => send?.({ action: 'pause' }), {
    id: 'rusty-tales-clock-toggle',
    class: 'gb-clock-btn',
    title: 'Pause or resume the real-time clock (Space)',
    hidden: '',
  });
  const lockBtn = button('◎ Mouselook', () => ui.togglePointerLock?.(), {
    class: 'gb-status-menu gb-mouselook-btn',
    title: 'Lock or unlock FPS mouselook (M or click viewport · Esc to unlock)',
    hidden: '',
  });
  const sheetBtn = button('Sheet', () => ui.toggle({ kind: 'member', index: 0 }), {
    class: 'gb-status-menu',
    title: 'Open Character Sheet',
    hidden: '',
  });
  const bagBtn = button('Bag', () => send?.({ action: 'inventory', member: 0 }), {
    class: 'gb-status-menu',
    title: 'Open Inventory',
    hidden: '',
  });
  const menu = button('≡ Menu', () => ui.toggle({ kind: 'menu' }), {
    class: 'gb-status-menu',
    title: 'Save, Workbench, quit, skin and layout',
  });
  const topRow = element('div', { class: 'gb-status-row' }, compass, where, clockBtn, lockBtn, sheetBtn, bagBtn, menu);

  const meta = element('span', { class: 'gb-muted gb-status-day' });
  const topHud = element('div', { class: 'gb-status-hud', hidden: '' });
  const subRow = element('div', { class: 'gb-status-sub' }, meta, topHud);

  const node = element('header', { class: 'gb-panel gb-status', 'data-rusty-ui-interactive': '' }, topRow, subRow);
  let shownTopHud = '';

  const formatCoord = (value) => {
    if (typeof value !== 'number' || !Number.isFinite(value)) {
      return value ?? '';
    }
    return Number.isInteger(value) ? String(value) : value.toFixed(1);
  };

  const render = (view) => {
    const pos = view.position;
    const compactWhere = view.screen === 'play' && pos?.name
      ? `${pos.name} [${formatCoord(pos.x)}, ${formatCoord(pos.y)}]`
      : (view.status ?? '');
    where.textContent = compactWhere;
    where.title = view.status ?? compactWhere;

    const facing = pos?.facing;
    compass.hidden = !facing;
    compass.textContent = facing ? facing[0].toUpperCase() : '';
    compass.title = facing ? `Facing ${facing}` : '';

    const realTime = view.screen === 'play' && (view.clock?.mode === 'real_time' || view.clock?.mode === 'superhot');
    clockBtn.hidden = !realTime;
    if (realTime) {
      const paused = Boolean(view.clock?.paused);
      const superhot = Boolean(view.clock?.superhot);
      const active = view.clock?.advancing !== undefined ? Boolean(view.clock.advancing) : Boolean(view.clock?.superhotActive);
      if (paused) {
        clockBtn.textContent = '⏸ Paused';
        clockBtn.dataset.state = 'paused';
        clockBtn.title = 'Resume the clock (Space)';
      } else if (superhot) {
        clockBtn.textContent = active ? '⚡ Time Moving' : '⏳ Active-Time';
        clockBtn.dataset.state = active ? 'live' : 'paused';
        clockBtn.title = 'Superhot active-time mode: time moves only while moving, acting, or holding T (P to toggle)';
      } else {
        clockBtn.textContent = '▶ Live';
        clockBtn.dataset.state = 'live';
        clockBtn.title = 'Pause the real-time clock (Space)';
      }
    }

    const fpsMode = view.screen === 'play' && view.camera?.controls === 'fps';
    lockBtn.hidden = !fpsMode;
    const fullViewport = view.screen === 'play' && (view.skin?.layoutPreset === 'full_viewport' || view.skin?.layoutPreset === 'fps_bar');
    sheetBtn.hidden = !fullViewport || !(view.party?.length > 0);
    bagBtn.hidden = !fullViewport || !(view.party?.length > 0);

    const hudItems = view.screen === 'play'
      ? (view.hud ?? []).filter((entry) => entry.slot === 'top' || (fullViewport && entry.slot === 'context'))
      : [];
    const hasFormattedDate = hudItems.some((entry) => /date|time/i.test(String(entry.id ?? entry.label ?? '')));
    // At a hosted table, who the party is waiting for comes first.
    const wholeDay = Math.floor((view.elapsedDays ?? 0) + 1 + 1e-9);
    const day = view.screen === 'play' ? (hasFormattedDate ? '' : `Day ${wholeDay}`) : view.fight?.done ? 'Fight over' : '';
    const metaText = [view.waiting, day].filter(Boolean).join(' · ');
    meta.textContent = metaText;
    meta.hidden = !metaText;

    const hudKey = JSON.stringify(hudItems);
    if (hudKey !== shownTopHud) {
      shownTopHud = hudKey;
      topHud.replaceChildren(...hudItems.map((entry) => element('span', {
        class: 'gb-status-pill',
        title: `${entry.label}: ${entry.value}`,
      }, element('b', {}, entry.label), ' ', entry.value)));
    }
    topHud.hidden = hudItems.length === 0;
    subRow.hidden = meta.hidden && topHud.hidden;
  };

  const setPointerLocked = (locked) => {
    lockBtn.textContent = locked ? '✕ Unlock (Esc)' : '◎ Mouselook';
    lockBtn.dataset.state = locked ? 'locked' : 'unlocked';
  };

  return { node, render, setPointerLocked };
}
