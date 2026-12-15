import { element, button, picture } from '../dom.js';
import { vitalTrack } from './members.js';

/**
 * Classic retro FPS bottom status bar (`"layout": { "preset": "fps_bar" }`):
 * 100% ruleset-agnostic — reads the party leader's declared tracks, live reactive
 * `portrait_states` portrait, `camera.hotbarItems` arms strip, and campaign HUD entries.
 */
export function createFpsBar(ui, send) {
  const leftZone = element('div', { class: 'gb-fpsbar-zone gb-fpsbar-left' });
  const portraitWrap = element('button', {
    type: 'button',
    class: 'gb-fpsbar-portrait',
    title: 'Open Character Sheet',
    onClick: () => ui.toggle({ kind: 'member', index: 0 }),
  });
  const armsStrip = element('div', { class: 'gb-fpsbar-arms', 'aria-label': 'Arms' });
  const centerZone = element('div', { class: 'gb-fpsbar-zone gb-fpsbar-center' }, portraitWrap, armsStrip);
  const statsRight = element('div', { class: 'gb-fpsbar-right-stats' });

  const clockBtn = button('▶ Live', () => send?.({ action: 'pause' }), {
    class: 'gb-clock-btn',
    title: 'Pause or resume the real-time clock (Space)',
    hidden: '',
  });
  const lockBtn = button('◎ Look', () => ui.togglePointerLock?.(), {
    class: 'gb-status-menu gb-mouselook-btn',
    title: 'Toggle FPS mouselook (M or click viewport · Esc to unlock)',
    hidden: '',
  });
  const sheetBtn = button('Sheet', () => ui.toggle({ kind: 'member', index: 0 }), {
    class: 'gb-status-menu',
    title: 'Open Character Sheet',
  });
  const bagBtn = button('Bag', () => send?.({ action: 'inventory', member: 0 }), {
    class: 'gb-status-menu',
    title: 'Open Inventory',
  });
  const menuBtn = button('≡ Menu', () => ui.toggle({ kind: 'menu' }), {
    class: 'gb-status-menu',
    title: 'Save, Workbench, quit, skin and layout',
  });
  const actionsRight = element('div', { class: 'gb-fpsbar-actions' }, clockBtn, lockBtn, sheetBtn, bagBtn, menuBtn);
  const rightZone = element('div', { class: 'gb-fpsbar-zone gb-fpsbar-right' }, statsRight, actionsRight);

  const node = element(
    'footer',
    {
      class: 'gb-panel gb-fps-bar',
      'aria-label': 'Status Bar',
      'data-rusty-ui-interactive': '',
      hidden: true,
    },
    leftZone,
    centerZone,
    rightZone,
  );

  let shownKey = '';

  const formatMetric = (label, value, sub = null, tone = null) => element(
    'div',
    { class: `gb-fpsbar-metric${tone ? ` gb-tone-${tone}` : ''}` },
    element('span', { class: 'gb-fpsbar-value' }, String(value), sub ? element('small', {}, sub) : ''),
    element('span', { class: 'gb-fpsbar-label' }, label),
  );

  const render = (view) => {
    const active = view?.screen === 'play' && view?.skin?.layoutPreset === 'fps_bar';
    node.hidden = !active;
    if (!active) {
      return;
    }

    const leader = view.party?.[0] ?? null;
    const tracks = leader?.tracks ?? [];
    const vital = leader ? vitalTrack(leader) : null;
    const secondaryTracks = tracks.filter((t) => t !== vital);
    const hudEntries = (view.hud ?? []).filter((entry) => entry.slot === 'top' || entry.slot === 'bar' || entry.slot === 'context');
    const hotbarItems = view.camera?.hotbarItems ?? [];
    const fpsMode = view.camera?.controls === 'fps';

    lockBtn.hidden = !fpsMode;
    const realTime = view.clock?.mode === 'real_time' || view.clock?.mode === 'superhot';
    clockBtn.hidden = !realTime;
    if (realTime) {
      const paused = Boolean(view.clock?.paused);
      const superhot = Boolean(view.clock?.superhot);
      const moving = view.clock?.advancing !== undefined ? Boolean(view.clock.advancing) : Boolean(view.clock?.superhotActive);
      if (paused) {
        clockBtn.textContent = '⏸ Paused';
        clockBtn.dataset.state = 'paused';
      } else if (superhot) {
        clockBtn.textContent = moving ? '⚡ Moving' : '⏳ Active';
        clockBtn.dataset.state = moving ? 'live' : 'paused';
      } else {
        clockBtn.textContent = '▶ Live';
        clockBtn.dataset.state = 'live';
      }
    }

    const portraitPic = leader?.portraitPicture ?? leader?.figurePicture ?? null;
    const key = JSON.stringify({
      tracks,
      hudEntries,
      hotbarItems,
      portrait: portraitPic?.url ?? null,
      portraitState: leader?.portraitState ?? 'normal',
      name: leader?.name ?? '',
    });
    if (key === shownKey) {
      return;
    }
    shownKey = key;

    // Left: primary HUD metric (e.g. ammo from slot top/bar or equipped item charges) + primary vital track.
    const leftNodes = [];
    const equippedHotbar = hotbarItems.find((h) => h.equipped);
    if (hudEntries.length > 0) {
      leftNodes.push(formatMetric(hudEntries[0].label, hudEntries[0].value));
    } else if (equippedHotbar && typeof equippedHotbar.charges === 'number') {
      leftNodes.push(formatMetric('AMMO', equippedHotbar.charges));
    }

    if (vital) {
      const cur = Math.round(Number(vital.current ?? 0));
      const max = Math.max(1, Math.round(Number(vital.max ?? 100)));
      const pct = Math.round((cur / max) * 100);
      const tone = pct <= 25 ? 'bad' : pct <= 55 ? 'warn' : 'good';
      leftNodes.push(formatMetric(vital.name || 'HEALTH', max === 100 ? `${cur}%` : `${cur}`, max === 100 ? null : `/${max}`, tone));
    }
    leftZone.replaceChildren(...leftNodes);

    // Center: live reactive leader portrait (`portrait_states`) + ARMS hotbar badges.
    const state = leader?.portraitState ?? 'normal';
    portraitWrap.dataset.portraitState = state;
    portraitWrap.title = leader ? `${leader.name} (${state}) — Click for Character Sheet` : 'Character Sheet';
    const faceNodes = portraitPic?.url ? picture(portraitPic, `${leader.name} (${state})`, 'fill') : [];
    if (faceNodes.length > 0) {
      for (const el of faceNodes) {
        el.classList?.add('gb-fpsbar-face');
      }
      portraitWrap.replaceChildren(...faceNodes);
    } else {
      portraitWrap.replaceChildren(element('span', { class: 'gb-fpsbar-initial' }, (leader?.name ?? '?').slice(0, 1).toUpperCase()));
    }

    if (hotbarItems.length > 0) {
      armsStrip.hidden = false;
      armsStrip.replaceChildren(
        element('span', { class: 'gb-fpsbar-label gb-fpsbar-arms-head' }, 'ARMS'),
        element('div', { class: 'gb-fpsbar-arms-grid' }, ...hotbarItems.map((item) => element(
          'button',
          {
            type: 'button',
            class: `gb-fpsbar-arm${item.equipped ? ' is-equipped' : ''}${item.owned ? ' is-owned' : ''}`,
            disabled: !item.owned,
            title: `${item.slot}: ${item.name}${item.equipped ? ' (equipped)' : item.owned ? '' : ' (not carried)'}`,
            onClick: () => send?.({ action: 'play', command: `hotbar ${item.slot}` }),
          },
          String(item.slot),
        ))),
      );
    } else {
      armsStrip.hidden = true;
      armsStrip.replaceChildren();
    }

    // Right: secondary vital/armor/ammo tracks + remaining HUD entries.
    const rightNodes = [];
    for (const track of secondaryTracks.slice(0, 3)) {
      const cur = Math.round(Number(track.current ?? 0));
      const max = Math.round(Number(track.max ?? 0));
      rightNodes.push(formatMetric(track.name || track.id, max === 100 ? `${cur}%` : String(cur), max > 0 && max !== 100 ? `/${max}` : null));
    }
    for (const entry of hudEntries.slice(1, 4)) {
      rightNodes.push(formatMetric(entry.label, entry.value));
    }
    statsRight.replaceChildren(...rightNodes);
  };

  const setPointerLocked = (locked) => {
    lockBtn.textContent = locked ? '✕ Unlock' : '◎ Look';
    lockBtn.dataset.state = locked ? 'locked' : 'unlocked';
  };

  return { node, render, setPointerLocked };
}
