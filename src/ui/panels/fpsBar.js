import { element, button, picture } from '../dom.js';
import { vitalTrack } from './members.js';

/**
 * Classic retro FPS bottom status bar (`"layout": { "preset": "fps_bar" }`):
 * 100% ruleset-agnostic — reads the party leader's declared tracks, live reactive
 * `portrait_states` portrait, `camera.hotbarItems` arms strip, and campaign HUD entries.
 */
export function createFpsBar(ui, send) {
  let activeLeaderIdx = 0;

  const leftZone = element('div', { class: 'gb-fpsbar-zone gb-fpsbar-left' });
  const portraitWrap = element('button', {
    type: 'button',
    class: 'gb-fpsbar-portrait',
    title: 'Open Character Sheet',
  });
  portraitWrap.addEventListener('click', () => ui.toggle({ kind: 'member', index: activeLeaderIdx }));
  const armsStrip = element('div', { class: 'gb-fpsbar-arms', 'aria-label': 'Arms' });
  const squadStrip = element('div', { class: 'gb-fpsbar-squad', 'aria-label': 'Squad', hidden: '' });
  const centerZone = element('div', { class: 'gb-fpsbar-zone gb-fpsbar-center' }, portraitWrap, armsStrip, squadStrip);
  const statsRight = element('div', { class: 'gb-fpsbar-right-stats' });

  const svgIcon = (paths, label) => {
    const ns = 'http://www.w3.org/2000/svg';
    const svg = document.createElementNS(ns, 'svg');
    svg.setAttribute('viewBox', '0 0 16 16');
    svg.setAttribute('width', '15');
    svg.setAttribute('height', '15');
    svg.setAttribute('fill', 'none');
    svg.setAttribute('stroke', 'currentColor');
    svg.setAttribute('stroke-width', '1.6');
    svg.setAttribute('stroke-linecap', 'round');
    svg.setAttribute('stroke-linejoin', 'round');
    svg.setAttribute('aria-hidden', 'true');
    for (const d of paths) {
      const p = document.createElementNS(ns, 'path');
      p.setAttribute('d', d);
      svg.appendChild(p);
    }
    return svg;
  };

  const iconButton = (icon, onClick, attrs) => {
    const btn = element('button', { type: 'button', ...attrs }, icon);
    btn.addEventListener('click', onClick);
    return btn;
  };

  const clockBtn = button('▶', () => send?.({ action: 'pause' }), {
    class: 'gb-clock-btn gb-fpsbar-icon-btn',
    title: 'Pause or resume the real-time clock (Space)',
    'aria-label': 'Pause or resume the real-time clock',
    hidden: '',
  });
  const lockBtn = button('◎', () => ui.togglePointerLock?.(), {
    class: 'gb-status-menu gb-mouselook-btn gb-fpsbar-icon-btn',
    title: 'Toggle FPS mouselook (M or click viewport · Esc to unlock)',
    'aria-label': 'Toggle FPS mouselook',
    hidden: '',
  });
  const sheetBtn = iconButton(
    svgIcon(['M8 3a2.4 2.4 0 1 0 0 4.8A2.4 2.4 0 0 0 8 3Z', 'M3.5 13.5c.6-2.3 2.3-3.5 4.5-3.5s3.9 1.2 4.5 3.5']),
    () => ui.toggle({ kind: 'member', index: activeLeaderIdx }),
    {
      class: 'gb-status-menu gb-fpsbar-icon-btn',
      title: 'Open Character Sheet',
      'aria-label': 'Open Character Sheet',
    },
  );
  const bagBtn = iconButton(
    svgIcon(['M4 6h8l-.8 7.2a1 1 0 0 1-1 .8H5.8a1 1 0 0 1-1-.8L4 6Z', 'M6 6V4.5a2 2 0 1 1 4 0V6']),
    () => send?.({ action: 'inventory', member: activeLeaderIdx }),
    {
      class: 'gb-status-menu gb-fpsbar-icon-btn',
      title: 'Open Inventory',
      'aria-label': 'Open Inventory',
    },
  );
  const menuBtn = button('≡', () => ui.toggle({ kind: 'menu' }), {
    class: 'gb-status-menu gb-fpsbar-icon-btn',
    title: 'Save, Workbench, quit, skin and layout',
    'aria-label': 'Open Menu',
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

  const STANCES = [
    { id: 'follow', label: 'FLW', title: 'Squad Follow formation (Z)' },
    { id: 'hold', label: 'HLD', title: 'Squad Hold position (X)' },
    { id: 'engage', label: 'ENG', title: 'Squad Engage hostiles (C)' },
    { id: 'focus', label: 'FOC', title: 'Squad Focus crosshair target (V)' },
  ];

  const render = (view) => {
    const active = view?.screen === 'play' && view?.skin?.layoutPreset === 'fps_bar';
    node.hidden = !active;
    if (!active) {
      return;
    }

    const party = Array.isArray(view.party) ? view.party : [];
    const leaderIdx = party.length > 0
      ? Math.max(0, Math.min(party.length - 1, Number(view.squad?.activeLeader ?? 0)))
      : 0;
    activeLeaderIdx = leaderIdx;
    const leader = party[leaderIdx] ?? null;
    const tracks = leader?.tracks ?? [];
    const vital = leader ? vitalTrack(leader) : null;
    const secondaryTracks = tracks.filter((t) => t !== vital);
    const hudEntries = (view.hud ?? []).filter((entry) => entry.slot === 'top' || entry.slot === 'bar' || entry.slot === 'context');
    const hotbarItems = view.camera?.hotbarItems ?? [];
    const fpsMode = view.camera?.controls === 'fps';
    const squadStance = String(view.squad?.stance ?? 'follow');
    const multiParty = party.length > 1;
    node.dataset.squad = multiParty ? 'true' : 'false';

    lockBtn.hidden = !fpsMode;
    const realTime = view.clock?.mode === 'real_time' || view.clock?.mode === 'superhot';
    clockBtn.hidden = !realTime;
    if (realTime) {
      const paused = Boolean(view.clock?.paused);
      const superhot = Boolean(view.clock?.superhot);
      const moving = view.clock?.advancing !== undefined ? Boolean(view.clock.advancing) : Boolean(view.clock?.superhotActive);
      if (paused) {
        clockBtn.textContent = '⏸';
        clockBtn.dataset.state = 'paused';
        clockBtn.title = 'Paused — click or press Space to resume';
        clockBtn.setAttribute('aria-label', 'Clock paused (resume)');
      } else if (superhot) {
        clockBtn.textContent = moving ? '⚡' : '⏳';
        clockBtn.dataset.state = moving ? 'live' : 'paused';
        clockBtn.title = moving ? 'Superhot moving — time advancing' : 'Superhot waiting — move or act to advance time';
        clockBtn.setAttribute('aria-label', moving ? 'Superhot clock advancing' : 'Superhot clock waiting');
      } else {
        clockBtn.textContent = '▶';
        clockBtn.dataset.state = 'live';
        clockBtn.title = 'Live — click or press Space to pause';
        clockBtn.setAttribute('aria-label', 'Clock live (pause)');
      }
    }

    const portraitPic = leader?.portraitPicture ?? leader?.figurePicture ?? null;
    const squadDigest = multiParty
      ? party.map((m, idx) => {
          const mv = vitalTrack(m);
          const msec = (m.tracks ?? []).find((t) => t !== mv);
          const pic = m.portraitPicture ?? m.figurePicture ?? null;
          return [
            idx,
            m.name,
            m.portraitState ?? 'normal',
            pic?.url ?? null,
            mv ? `${mv.current}/${mv.max}` : '',
            msec ? `${msec.current}/${msec.max}` : '',
            Boolean(m.down),
          ];
        })
      : null;

    const key = JSON.stringify({
      leaderIdx,
      tracks,
      hudEntries,
      hotbarItems,
      portrait: portraitPic?.url ?? null,
      portraitState: leader?.portraitState ?? 'normal',
      name: leader?.name ?? '',
      squadStance,
      squadDigest,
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

    // Center: live reactive leader portrait (`portrait_states`) + ARMS hotbar badges + optional compact squad strip.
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
        element('div', { class: 'gb-fpsbar-arms-grid' }, ...hotbarItems.map((item) => {
          const btn = element(
            'button',
            {
              type: 'button',
              class: `gb-fpsbar-arm${item.equipped ? ' is-equipped' : ''}${item.owned ? ' is-owned' : ''}`,
              ...(item.owned ? {} : { disabled: '' }),
              title: `${item.slot}: ${item.name}${item.equipped ? ' (equipped)' : item.owned ? '' : ' (not carried)'}`,
            },
            String(item.slot),
          );
          btn.addEventListener('click', () => send?.({ action: 'play', command: `hotbar ${item.slot}` }));
          return btn;
        })),
      );
    } else {
      armsStrip.hidden = true;
      armsStrip.replaceChildren();
    }

    if (multiParty) {
      squadStrip.hidden = false;
      const tiles = party.map((member, idx) => {
        const isLeader = idx === leaderIdx;
        const mVital = vitalTrack(member);
        const mSec = (member.tracks ?? []).find((t) => t !== mVital) ?? null;
        const curHp = Number(mVital?.current ?? 0);
        const maxHp = Math.max(1, Number(mVital?.max ?? 1));
        const hpPct = Math.max(0, Math.min(100, Math.round((curHp / maxHp) * 100)));
        const isDown = Boolean(member.down) || curHp <= 0 || member.portraitState === 'dead';
        const secPct = mSec && Number(mSec.max ?? 0) > 0
          ? Math.max(0, Math.min(100, Math.round((Number(mSec.current ?? 0) / Number(mSec.max)) * 100)))
          : null;
        const pic = member.portraitPicture ?? member.figurePicture ?? null;
        const face = pic?.url ? picture(pic, member.name, 'fill') : [];
        for (const el of face) {
          el.classList?.add('gb-fpsbar-squad-face');
        }
        const hpBar = element('span', { class: 'gb-fpsbar-microbar gb-fpsbar-microbar-hp' },
          element('span', { class: 'gb-fpsbar-microbar-fill', style: `width:${hpPct}%` }));
        const secBar = secPct !== null
          ? element('span', { class: 'gb-fpsbar-microbar gb-fpsbar-microbar-sec' },
              element('span', { class: 'gb-fpsbar-microbar-fill', style: `width:${secPct}%` }))
          : null;

        const tile = element(
          'button',
          {
            type: 'button',
            class: `gb-fpsbar-squad-tile${isLeader ? ' is-leader' : ''}${isDown ? ' is-down' : ''}`,
            'data-member-index': String(idx),
            'data-portrait-state': member.portraitState ?? 'normal',
            title: `${member.name} (F${idx + 1}: take point · Shift+Click: sheet)`,
          },
          element('span', { class: 'gb-fpsbar-squad-key' }, `F${idx + 1}`),
          element('span', { class: 'gb-fpsbar-squad-avatar' },
            ...(face.length > 0 ? face : [element('span', { class: 'gb-fpsbar-squad-initial' }, (member.name ?? '?').slice(0, 1).toUpperCase())])),
          element('span', { class: 'gb-fpsbar-squad-bars' }, hpBar, ...(secBar ? [secBar] : [])),
        );
        tile.addEventListener('click', (ev) => {
          if (ev?.shiftKey) {
            ui.toggle({ kind: 'member', index: idx });
          } else {
            send?.({ action: 'play', command: `lead ${idx + 1}` });
          }
        });
        return tile;
      });

      const stanceRow = element(
        'div',
        { class: 'gb-fpsbar-stances', role: 'group', 'aria-label': 'Squad Stance' },
        ...STANCES.map((st) => {
          const btn = element(
            'button',
            {
              type: 'button',
              class: `gb-fpsbar-stance${squadStance === st.id ? ' is-active' : ''}`,
              'data-stance': st.id,
              title: st.title,
            },
            st.label,
          );
          btn.addEventListener('click', () => send?.({ action: 'play', command: `squad ${st.id}` }));
          return btn;
        }),
      );

      squadStrip.replaceChildren(
        element('div', { class: 'gb-fpsbar-squad-tiles' }, ...tiles),
        stanceRow,
      );
    } else {
      squadStrip.hidden = true;
      squadStrip.replaceChildren();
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
    lockBtn.textContent = locked ? '✕' : '◎';
    lockBtn.dataset.state = locked ? 'locked' : 'unlocked';
    lockBtn.title = locked ? 'Release mouse look (Esc)' : 'Toggle mouse look (L)';
    lockBtn.setAttribute('aria-label', locked ? 'Release mouse look' : 'Toggle mouse look');
  };

  return { node, render, setPointerLocked };
}
