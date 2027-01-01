import { element, button, picture } from '../dom.js';
import { bar, vitalTrack, secondaryTrack, secondaryBar } from './members.js';
import { ownerMark, plays } from '../table.js';

/**
 * The party as portrait cards, sized by party size and the portrait scale.
 * In play a card opens that member's sheet; in combat the cards show the
 * party's side of the fight and who is acting.
 */
export function createPortraits(send, ui) {
  // This is a presentation page size, not a party limit. A second page keeps
  // the cards readable on a narrow panel while still making every roster
  // member reachable through ordinary controls.
  const pageSize = 6;
  const title = element('h2', {});
  const pageLabel = element('span', { class: 'gb-roster-page', 'aria-live': 'polite' });
  const previous = button('‹', () => setPage(page - 1), { 'aria-label': 'Previous party members', title: 'Previous party members', 'data-focus-key': 'roster:previous' });
  const next = button('›', () => setPage(page + 1), { 'aria-label': 'Next party members', title: 'Next party members', 'data-focus-key': 'roster:next' });
  const pager = element('nav', { class: 'gb-roster-nav', 'aria-label': 'Party member pages' }, previous, pageLabel, next);
  const viewport = element('div', { class: 'gb-roster-scroll', tabindex: '0', role: 'region', 'aria-label': 'Party members' });
  const list = element('ol', { id: 'rusty-tales-roster' });
  viewport.append(list);
  const floatLayer = element('div', { class: 'gb-portrait-float-layer', 'aria-hidden': 'true' });
  const node = element('section', { class: 'gb-panel gb-portraits', 'aria-label': 'Party', 'data-rusty-ui-interactive': '' }, title, pager, viewport, floatLayer);
  let page = 0;
  let mode = null;

  /** Spawns colored floating combat text anchored over a party member's portrait card. */
  const spawnFloat = (combatId, text, kind = 'damage', staggerIndex = 0) => {
    if (!combatId || !text) {
      return false;
    }

    const cards = list.querySelectorAll('[data-combat-id]');
    let match = null;
    for (const candidate of cards) {
      if (candidate.getAttribute('data-combat-id') === combatId) {
        match = candidate;
        break;
      }
    }
    if (!match) {
      return false;
    }

    const panelRect = node.getBoundingClientRect();
    const cardRect = match.getBoundingClientRect();
    if (panelRect.width < 10 || panelRect.height < 10 || cardRect.width < 4) {
      return false;
    }

    const x = Math.max(24, Math.min(panelRect.width - 24, (cardRect.left - panelRect.left) + (cardRect.width / 2)));
    const y = Math.max(18, Math.min(panelRect.height - 16, (cardRect.top - panelRect.top) + Math.min(cardRect.height * 0.48, 40) - staggerIndex * 26));
    const delayMs = staggerIndex * 180;
    const tag = element('div', {
      class: `gb-float-text gb-float-${kind}`,
      'data-float-target': combatId,
      'data-float-kind': kind,
    }, text);
    tag.style.left = `${Math.round(x)}px`;
    tag.style.top = `${Math.round(y)}px`;
    if (delayMs > 0) {
      tag.style.animationDelay = `${delayMs}ms`;
    }
    floatLayer.append(tag);
    setTimeout(() => tag.remove(), 1450 + delayMs);
    return true;
  };

  const clearFloats = () => {
    floatLayer.replaceChildren();
  };

  function setPage(nextPage) {
    if (lastView === null) {
      return;
    }

    page = Math.max(0, nextPage);
    render(lastView);
  }

  let lastView = null;

  const card = (name, face, current, max, flags, onClick, index, id = null) => {
    const amount = flags.track && current !== undefined && current !== null ? `${flags.track} ${current}${max === null || max === undefined ? '' : `/${max}`}` : '';
    const spAmount = flags.secondary && flags.secondary.current !== undefined && flags.secondary.current !== null
      ? `${flags.secondary.name} ${flags.secondary.current}/${flags.secondary.max}`
      : '';
    const label = [name, amount, spAmount, flags.fled ? 'fled' : flags.down ? 'defeated' : '', flags.ready ? 'level ready' : ''].filter(Boolean).join(', ');
    const controllerBadge = flags.controller === 'manual'
      ? 'Manual'
      : flags.controller === 'automatic' ? 'Auto' : '';
    const controllerText = flags.controller === 'manual'
      ? 'Manual · Let AI control'
      : flags.controller === 'automatic' ? 'Auto · Take control' : '';
    const fullLabel = [label, controllerText].filter(Boolean).join(', ');
    // Play cards select member (or open sheet in classic mode). Combat party cards are controller toggles;
    // enemy cards are never rendered in this party roster.
    const rowBadge = flags.row === 'front' ? 'F' : flags.row === 'back' ? 'B' : '';
    const portraitState = typeof flags.portraitState === 'string' && flags.portraitState !== 'normal'
      ? flags.portraitState
      : null;
    const stateLabel = portraitState === 'critical' ? 'CRIT'
      : portraitState === 'hurt' ? 'HURT'
      : portraitState === 'fled' ? 'FLED'
      : portraitState === 'dead' ? 'DOWN'
      : portraitState === 'guarding' || portraitState === 'parrying' ? 'GUARD'
      : portraitState === 'poisoned' ? 'POISON'
      : portraitState === 'speaking' ? 'TALK'
      : portraitState ? portraitState.toUpperCase().slice(0, 6) : '';
    const condIcons = (flags.conditionIcons ?? []).filter((c) => c?.iconPicture?.url);
    const condStrip = condIcons.length
      ? [element('span', { class: 'gb-card-cond-strip', 'aria-hidden': 'true' },
        ...condIcons.slice(0, 3).flatMap((cond) => {
          const imgs = picture(cond.iconPicture, cond.name ?? '', 18);
          for (const img of imgs) {
            img.classList.add('gb-cond-icon');
            img.title = cond.name ?? '';
          }
          return imgs;
        }))]
      : [];
    const sheetBtn = flags.onOpenSheet
      ? element('span', {
        class: 'gb-card-sheet-btn',
        role: 'button',
        tabindex: '0',
        title: `Open ${name}'s Character Sheet (double-click or C)`,
        'aria-label': `Open ${name}'s Character Sheet`,
        'data-sheet-trigger': String(index),
      }, 'i')
      : null;
    if (sheetBtn && flags.onOpenSheet) {
      sheetBtn.addEventListener('click', (ev) => {
        ev.stopPropagation();
        flags.onOpenSheet();
      });
      sheetBtn.addEventListener('keydown', (ev) => {
        if (ev.key === 'Enter' || ev.key === ' ') {
          ev.preventDefault();
          ev.stopPropagation();
          flags.onOpenSheet();
        }
      });
    }
    const spBar = flags.secondary ? secondaryBar(flags.secondary.current, flags.secondary.max, flags.secondary.name) : null;
    const barsWrap = element('span', { class: 'gb-card-bars' },
      bar(current, max),
      ...(spBar ? [spBar] : []));
    const item = element(onClick ? 'button' : 'div', {
      ...(onClick ? { type: 'button' } : {}),
      ...(flags.drop ? { 'data-drop': flags.drop } : {}),
      ...(flags.portraitDropId ? {
        'data-drop-target': 'portrait',
        'data-drop-id': flags.portraitDropId,
        'data-drop-accepts': 'item,spell,panel_item',
      } : {}),
      ...(portraitState ? { 'data-portrait-state': portraitState } : {}),
      class: `gb-card${flags.acting ? ' gb-acting' : ''}${flags.down ? ' gb-down' : ''}${flags.fled ? ' gb-fled' : ''}${flags.current ? ' gb-current' : ''}`,
      'data-roster-index': index,
      ...(id ? { 'data-combat-id': id } : {}),
      title: fullLabel,
      'aria-label': fullLabel,
    },
      element('span', { class: 'gb-face' },
        ...(face.length ? face : [name[0] ?? '?']),
        ...(rowBadge ? [element('span', { class: `gb-card-row-badge gb-card-row-${flags.row}`, title: flags.row === 'front' ? 'Front row (melee & ranged)' : 'Back row (ranged & spells)' }, rowBadge)] : []),
        ...(sheetBtn ? [sheetBtn] : []),
        ...condStrip,
        ...(stateLabel ? [element('span', { class: `gb-card-state-badge gb-state-${portraitState}`, title: `State: ${portraitState}` }, stateLabel)] : [])),
      element('span', { class: 'gb-name' }, name, ...(flags.ready ? [element('span', { class: 'gb-flag' }, ' ▲')] : [])),
      ...(flags.mark ?? []),
      ...(controllerBadge ? [element('span', { class: 'gb-amount' }, controllerBadge)] : []),
      ...(flags.showAmount && amount ? [element('span', { class: 'gb-amount' }, `${current}${max === null || max === undefined ? '' : `/${max}`}`)] : []),
      barsWrap);
    if (onClick) {
      item.addEventListener('click', onClick);
    }
    if (flags.onDoubleClick) {
      item.addEventListener('dblclick', (ev) => {
        ev.preventDefault();
        flags.onDoubleClick();
      });
    }

    return element('li', {}, item);
  };

  const render = (view) => {
    lastView = view;
    const currentMode = view.screen === 'combat' ? 'combat' : 'play';
    if (mode !== currentMode) {
      mode = currentMode;
      page = 0;
      if (currentMode !== 'combat') {
        floatLayer.replaceChildren();
      }
    }

    // Projection updates replace card nodes. Remember the scroll/focus that
    // belongs to the roster so a health tick or a note does not strand the
    // player's keyboard position at the document root.
    const scrollTop = viewport.scrollTop;
    const active = document.activeElement;
    const focusedCard = node.contains(active) ? active?.closest('[data-roster-index]') : null;
    const focused = focusedCard?.getAttribute('data-combat-id')
      ? `combat:${focusedCard.getAttribute('data-combat-id')}`
      : focusedCard?.getAttribute('data-roster-index') ?? active?.getAttribute('data-focus-key') ?? null;

    if (view.screen === 'combat') {
      const members = (view.fight?.members ?? []).filter((member) => member.side === 0);
      showPage(members.length);
      title.replaceChildren('Party ', element('small', {}, String(members.length)));
      list.replaceChildren(...members.slice(page * pageSize, (page + 1) * pageSize).map((member, index) => {
        const partyMember = typeof member.partyIndex === 'number' ? view.party?.[member.partyIndex] : null;
        const sp = partyMember ? secondaryTrack(partyMember) : null;
        return card(
          member.name,
          picture(member.portraitPicture ?? member.iconPicture ?? member.figurePicture, `${member.name}'s portrait`, 'fill'),
          member.value,
          member.max,
          {
            acting: member.acting,
            controller: member.controller,
            down: Boolean(member.defeated && !member.escaped),
            fled: Boolean(member.escaped),
            portraitState: member.escaped ? 'fled' : member.portraitState,
            conditionIcons: member.conditionIcons,
            track: view.fight?.track,
            secondary: sp,
            showAmount: true,
            current: typeof member.partyIndex === 'number' && view.slices?.hotbar?.active_member === member.partyIndex + 1 && (view.skin?.layoutPreset === 'widescreen_bar' || Boolean(view.slices?.hotbar?.has_bindings)),
            mark: member.partyIndex === null || member.partyIndex === undefined ? [] : ownerMark(view, member.partyIndex),
          },
          // At a hosted table a player switches only their own fighters.
          member.id && member.controller && plays(view, member.partyIndex)
            ? () => send({
              action: 'combat-control',
              actor: member.id,
              mode: member.controller === 'manual' ? 'auto' : 'manual',
            })
            : null,
          page * pageSize + index,
          member.id ?? null);
      }));
      restoreRoster(scrollTop, focused);
      return;
    }

    const party = view.party ?? [];
    // With the inventory open a card switches whose gear it shows, and, when each member has a pack, takes items dropped on it.
    const shown = view.packs?.open;
    const inventory = typeof shown === 'number';
    const hotbarSwitchMode = Boolean(view.slices?.hotbar) && (view.skin?.layoutPreset === 'widescreen_bar' || Boolean(view.slices?.hotbar?.has_bindings));
    showPage(party.length);
    title.replaceChildren('Party ', element('small', {}, String(party.length)));
    list.replaceChildren(...party.slice(page * pageSize, (page + 1) * pageSize).map((member, index) => {
      const rosterIndex = page * pageSize + index;
      const vital = vitalTrack(member);
      const sp = secondaryTrack(member);
      const openSheet = () => ui.toggle({ kind: 'member', index: rosterIndex });
      return card(
        member.name,
        picture(member.portraitPicture ?? member.figurePicture, `${member.name}'s portrait`, 'fill'),
        vital?.current,
        vital?.max,
        {
          ready: member.levelReady,
          down: vital ? (vital.current ?? 0) <= 0 && vital.max > 0 : false,
          portraitState: member.portraitState,
          conditionIcons: member.conditionIcons,
          track: vital?.name,
          secondary: sp,
          mark: ownerMark(view, rosterIndex),
          current: (inventory && shown === rosterIndex) || (hotbarSwitchMode && view.slices?.hotbar?.active_member === rosterIndex + 1),
          row: member.row ?? null,
          drop: inventory && view.packs.shared === false ? `${rosterIndex + 1}/pack` : null,
          portraitDropId: String(rosterIndex + 1),
          onOpenSheet: !inventory && hotbarSwitchMode ? openSheet : null,
          onDoubleClick: !inventory && hotbarSwitchMode ? () => ui.open({ kind: 'member', index: rosterIndex }) : null,
        },
        inventory
          ? () => {
            if (hotbarSwitchMode && view.slices?.hotbar?.active_member !== rosterIndex + 1) {
              send({ action: 'play', command: `hotbar select ${rosterIndex + 1}` });
            }
            send({ action: 'inventory', member: rosterIndex });
          }
          : hotbarSwitchMode
            ? () => {
              if (view.slices?.hotbar?.active_member !== rosterIndex + 1) {
                send({ action: 'play', command: `hotbar select ${rosterIndex + 1}` });
              }
              ui.onSelectMember?.(rosterIndex);
            }
            : () => ui.toggle({ kind: 'member', index: rosterIndex }),
        rosterIndex);
    }));
    restoreRoster(scrollTop, focused);
  };

  const showPage = (count) => {
    const pages = Math.max(1, Math.ceil(count / pageSize));
    page = Math.min(page, pages - 1);
    const first = count === 0 ? 0 : page * pageSize + 1;
    const last = count === 0 ? 0 : Math.min(count, (page + 1) * pageSize);
    pageLabel.textContent = pages > 1 ? `${first}–${last} of ${count}` : count > 0 ? `${count} member${count === 1 ? '' : 's'}` : 'No members';
    pager.hidden = pages === 1;
    previous.disabled = page === 0;
    next.disabled = page >= pages - 1;
  };

  const restoreRoster = (scrollTop, focused) => {
    viewport.scrollTop = scrollTop;
    if (focused === null) {
      return;
    }

    const nextFocus = [...node.querySelectorAll('[data-roster-index], [data-focus-key]')]
      .find((candidate) => focused?.startsWith('combat:')
        ? candidate.getAttribute('data-combat-id') === focused.slice('combat:'.length)
        : candidate.getAttribute('data-roster-index') === focused || candidate.getAttribute('data-focus-key') === focused);
    nextFocus?.focus({ preventScroll: true });
  };

  return { node, render, spawnFloat, clearFloats };
}
