import { element, button, picture } from '../dom.js';

/**
 * Dedicated school-grouped, tier-ordered Spellbook drawer (#11748).
 * Positioned in the upper viewport so the bottom portraits and hotbar remain
 * 100% visible and droppable while open.
 *
 * Interactions (all CLI-backed):
 * - Click spell: casts immediately (or shows inline ally target picker when target === 'ally')
 * - Drag onto hotbar slot: binds/replaces that slot on the active member's hotbar
 * - Drag onto party portrait: casts spell on that party member (`ui-drop spell <id> portrait <member>`)
 * - Right-click spell: quick-binds to first open hotbar slot (or slot 1) via `hotbar bind`
 */
export function createSpellbook(send, ui, dragDrop = null) {
  const heading = element('h2', { class: 'gb-sb-head' });
  const schoolTabs = element('div', { class: 'gb-sb-schools', role: 'tablist', 'aria-label': 'Spell schools' });
  const body = element('div', { class: 'gb-sb-body' });
  const node = element('section', {
    class: 'gb-panel gb-spellbook',
    role: 'dialog',
    'aria-label': 'Spellbook',
    'aria-modal': 'false',
    'data-rusty-ui-interactive': '',
  }, heading, schoolTabs, body);
  node.hidden = true;

  let selectedSchool = null;
  let memberIndex = 0;
  let lastMemberIndex = -1;
  let targetingSpellId = null;
  const selectedPowerBySpell = new Map();
  let lastView = null;
  let isOpen = false;
  let shownKey = '';

  const play = (command) => send({ action: 'play', command });

  const formatSchoolName = (id) => {
    if (!id) {
      return 'Spells';
    }
    return id.replace(/[_-]+/g, ' ').replace(/\b\w/g, (ch) => ch.toUpperCase());
  };

  const nextBindSlot = (view, memberNum) => {
    const hb = view?.hotbar;
    const slotCount = Number(hb?.slot_count ?? 10);
    const memberEntry = (hb?.members ?? []).find((m) => m.member === memberNum);
    const used = new Set((memberEntry?.slots ?? []).map((s) => Number(s.slot)));
    for (let i = 1; i <= slotCount; i++) {
      if (!used.has(i)) {
        return i;
      }
    }
    return 1;
  };

  const resolveSchools = (view, spells) => {
    const skinSchools = Array.isArray(view?.skin?.spellSchools) ? view.skin.spellSchools : [];
    const byId = new Map();
    const ordered = [];

    for (const entry of skinSchools) {
      if (!entry?.id || byId.has(entry.id)) {
        continue;
      }
      const bucket = {
        id: entry.id,
        name: entry.name ?? formatSchoolName(entry.id),
        color: entry.color ?? null,
        iconPicture: entry.iconPicture ?? null,
        pagePicture: entry.pagePicture ?? null,
        spells: [],
      };
      byId.set(entry.id, bucket);
      ordered.push(bucket);
    }

    const hasAnySchool = spells.some((s) => Boolean(s.school));
    if (!hasAnySchool && ordered.length === 0) {
      return [{ id: '__all__', name: 'All Spells', color: null, iconPicture: null, spells: [...spells] }];
    }

    const extras = new Map();
    for (const spell of spells) {
      const sid = spell.school || '__general__';
      if (byId.has(sid)) {
        byId.get(sid).spells.push(spell);
      } else {
        if (!extras.has(sid)) {
          extras.set(sid, {
            id: sid,
            name: sid === '__general__' ? 'General' : formatSchoolName(sid),
            color: null,
            iconPicture: null,
            spells: [],
          });
        }
        extras.get(sid).spells.push(spell);
      }
    }

    const extraList = [...extras.values()].sort((a, b) => a.name.localeCompare(b.name));
    const all = [...ordered, ...extraList];
    for (const bucket of all) {
      bucket.spells.sort((a, b) => {
        const ta = typeof a.tier === 'number' ? a.tier : 999;
        const tb = typeof b.tier === 'number' ? b.tier : 999;
        if (ta !== tb) return ta - tb;
        const ca = typeof a.cost === 'number' ? a.cost : 999;
        const cb = typeof b.cost === 'number' ? b.cost : 999;
        if (ca !== cb) return ca - cb;
        return String(a.name ?? a.id).localeCompare(String(b.name ?? b.id));
      });
    }
    return all;
  };

  const selectMember = (idx) => {
    memberIndex = Math.max(0, idx);
    targetingSpellId = null;
    shownKey = '';
    if (isOpen && lastView) {
      if (ui?.open) {
        ui.open({ kind: 'spellbook', member: memberIndex });
      } else {
        render(lastView, { kind: 'spellbook', member: memberIndex });
      }
    }
  };

  const render = (view, openState) => {
    lastView = view;
    isOpen = Boolean(openState && openState.kind === 'spellbook' && (view?.screen === 'play' || view?.screen === 'combat'));
    node.hidden = !isOpen;
    if (!isOpen) {
      targetingSpellId = null;
      return;
    }

    const party = view.party ?? [];
    if (party.length === 0) {
      node.hidden = true;
      return;
    }

    if (typeof openState.member === 'number') {
      memberIndex = openState.member;
    } else if (typeof view.hotbar?.active_member === 'number') {
      memberIndex = view.hotbar.active_member - 1;
    }
    memberIndex = Math.max(0, Math.min(party.length - 1, memberIndex));
    const who = party[memberIndex];
    const memberNum = memberIndex + 1;
    const spells = who.spells ?? [];
    const schools = resolveSchools(view, spells);

    const switchedMember = memberIndex !== lastMemberIndex;
    lastMemberIndex = memberIndex;

    const currentBucket = schools.find((s) => s.id === selectedSchool);
    const activeBucket = (currentBucket && (!switchedMember || currentBucket.spells.length > 0))
      ? currentBucket
      : (schools.find((s) => s.spells.length > 0) ?? schools[0]);
    selectedSchool = activeBucket?.id ?? null;

    if (activeBucket?.pagePicture?.url) {
      node.style.setProperty('--gb-sb-page-bg', `url("${activeBucket.pagePicture.url}")`);
      node.dataset.hasSchoolPage = 'true';
    } else {
      node.style.removeProperty('--gb-sb-page-bg');
      delete node.dataset.hasSchoolPage;
    }

    const busy = Boolean(view.menu?.length || view.ask || view.prompt || view.shop || view.temple || view.training || view.tavern || view.vault || view.ended);
    const memberHotbar = (view.hotbar?.members ?? []).find((m) => m.member === memberNum);
    const quickSpellId = who.quickSpellId ?? memberHotbar?.quick_spell?.id ?? null;
    const quickSpellName = who.quickSpellName ?? memberHotbar?.quick_spell?.name ?? (quickSpellId ? (spells.find((s) => s.id === quickSpellId)?.name ?? quickSpellId) : null);
    const key = JSON.stringify([memberIndex, selectedSchool, targetingSpellId, busy, quickSpellId, spells, view.skin?.spellSchools, view.hotbar?.active_member]);
    if (key === shownKey) {
      return;
    }
    shownKey = key;

    const memberSwitcher = element('div', { class: 'gb-sb-members', role: 'group', 'aria-label': 'Caster' },
      ...party.map((m, idx) => {
        const btn = element('button', {
          type: 'button',
          class: `gb-sb-member-btn${idx === memberIndex ? ' is-active' : ''}`,
          'data-sb-member': String(idx),
        }, `${idx + 1}. ${m.name}`);
        btn.addEventListener('click', () => {
          memberIndex = idx;
          targetingSpellId = null;
          if (openState && typeof openState === 'object') {
            openState.member = idx;
          }
          if (view.hotbar && view.hotbar.active_member !== idx + 1) {
            play(`hotbar select ${idx + 1}`);
          }
          shownKey = '';
          if (ui?.open) {
            ui.open({ kind: 'spellbook', member: idx });
          } else {
            render(view, { kind: 'spellbook', member: idx });
          }
        });
        return btn;
      }));

    const quickPill = quickSpellId
      ? [element('span', { class: 'gb-sb-quick-pill', 'data-quick-spell-id': quickSpellId },
        button(`★ Quick: ${quickSpellName}`, () => play(`quickspell cast ${memberNum}`), {
          class: 'gb-sb-quick-cast',
          title: `Cast ${who.name}'s Quick Spell (${quickSpellName})`,
        }),
        button('×', () => play(`quickspell clear ${memberNum}`), {
          class: 'gb-sb-quick-clear',
          'aria-label': `Clear ${who.name}'s Quick Spell`,
          title: 'Clear Quick Spell',
        }))]
      : [];

    heading.replaceChildren(
      element('span', { class: 'gb-sb-title' }, 'Spellbook', element('small', {}, ` ${spells.length} known`)),
      ...quickPill,
      memberSwitcher,
      button('×', () => ui.close(), { class: 'gb-sb-close', 'aria-label': 'Close Spellbook (Esc)', title: 'Close Spellbook (Esc)' }),
    );

    schoolTabs.hidden = schools.length <= 1;
    schoolTabs.replaceChildren(...schools.map((school) => {
      const isSelected = school.id === selectedSchool;
      const isEmpty = school.spells.length === 0;
      const tab = element('button', {
        type: 'button',
        role: 'tab',
        'aria-selected': String(isSelected),
        class: `gb-sb-school-tab${isSelected ? ' is-active' : ''}${isEmpty ? ' is-empty' : ''}`,
        'data-school-id': school.id,
        style: school.color ? `--gb-school-color:${school.color}` : '',
        title: `${school.name} (${school.spells.length} known)`,
      },
        ...(school.iconPicture?.url ? picture(school.iconPicture, '', 16).map((n) => { n.classList.add('gb-sb-school-icon'); return n; }) : []),
        element('span', {}, school.name),
        element('small', { class: 'gb-sb-school-count' }, String(school.spells.length)));
      tab.addEventListener('click', () => {
        selectedSchool = school.id;
        targetingSpellId = null;
        shownKey = '';
        render(view, openState);
      });
      return tab;
    }));

    const shownSpells = activeBucket?.spells ?? [];
    if (shownSpells.length === 0) {
      body.replaceChildren(element('p', { class: 'gb-sb-empty' }, `${who.name} knows no spells in ${activeBucket?.name ?? 'this school'} yet.`));
      return;
    }

    const grid = element('div', { class: 'gb-sb-grid' }, ...shownSpells.map((spell) => {
      const canCast = !busy && spell.canCast !== false;
      const isQuick = Boolean(quickSpellId && (quickSpellId === spell.id || quickSpellId.endsWith(`:${spell.id}`) || spell.id.endsWith(`:${quickSpellId}`)));
      const costText = spell.costLabel ?? (typeof spell.cost === 'number' ? `${spell.cost} SP` : '');
      const tierText = typeof spell.tier === 'number' ? `T${spell.tier}` : '';
      const tipParts = [
        spell.name,
        isQuick ? 'Quick Spell' : null,
        spell.school ? formatSchoolName(spell.school) : null,
        tierText ? `Tier ${spell.tier}` : null,
        costText || null,
        spell.description || null,
        spell.reason || null,
        'Click to cast · ★ set Quick Spell · Drag to hotbar or portrait · Right-click to quick-bind',
      ].filter(Boolean);

      const iconNode = spell.iconPicture?.url
        ? element('span', { class: 'gb-sb-icon' }, ...picture(spell.iconPicture, spell.name, 32))
        : element('span', { class: 'gb-sb-icon gb-sb-icon-abbr' }, (spell.name ?? spell.id).slice(0, 2).toUpperCase());

      const quickBtn = element('button', {
        type: 'button',
        class: `gb-sb-quick-btn${isQuick ? ' is-active' : ''}`,
        'data-quick-toggle': spell.id,
        'aria-pressed': String(isQuick),
        'aria-label': isQuick ? `Clear ${spell.name} as Quick Spell` : `Set ${spell.name} as Quick Spell`,
        title: isQuick ? 'Clear Quick Spell' : 'Set as Quick Spell',
      }, isQuick ? '★' : '☆');
      quickBtn.addEventListener('pointerdown', (ev) => {
        ev.stopPropagation();
      });
      quickBtn.addEventListener('click', (ev) => {
        ev.stopPropagation();
        play(isQuick ? `quickspell clear ${memberNum}` : `quickspell set ${memberNum} ${spell.id}`);
      });

      const card = element('div', {
        class: `gb-sb-card${canCast ? '' : ' is-unavailable'}${targetingSpellId === spell.id ? ' is-targeting' : ''}${isQuick ? ' is-quick' : ''}`,
        role: 'button',
        tabindex: '0',
        'data-spell-id': spell.id,
        'data-spell-school': spell.school ?? '',
        'data-spell-tier': typeof spell.tier === 'number' ? String(spell.tier) : '',
        title: tipParts.join(' · '),
        'aria-label': `${spell.name}${costText ? `, ${costText}` : ''}`,
      },
        iconNode,
        element('div', { class: 'gb-sb-info' },
          element('div', { class: 'gb-sb-name-row' },
            ...(tierText ? [element('span', { class: 'gb-sb-tier' }, tierText)] : []),
            element('strong', { class: 'gb-sb-name' }, spell.name),
            ...(costText ? [element('span', { class: 'gb-sb-cost' }, costText)] : []),
            quickBtn),
          ...(spell.description ? [element('div', { class: 'gb-sb-desc' }, spell.description)] : []),
          ...(spell.reason ? [element('div', { class: 'gb-sb-reason' }, spell.reason)] : [])));

      const hasVariablePower = Number.isInteger(spell.powerMin) && Number.isInteger(spell.powerMax) && spell.powerMax > spell.powerMin;
      const chosenPower = hasVariablePower
        ? Math.max(spell.powerMin, Math.min(spell.powerMax, selectedPowerBySpell.get(spell.id) ?? spell.powerDefault ?? spell.powerMin))
        : null;
      const powerSuffix = hasVariablePower ? ` --power ${chosenPower}` : '';

      const triggerCast = () => {
        if (!canCast) {
          return;
        }
        if (spell.target === 'ally' && party.length > 1) {
          targetingSpellId = targetingSpellId === spell.id ? null : spell.id;
          shownKey = '';
          render(view, openState);
          return;
        }
        play(`cast ${memberNum} ${spell.id}${powerSuffix}`);
      };

      const powerRow = hasVariablePower
        ? element('div', { class: 'gb-sb-power-row' },
          element('span', { class: 'gb-sb-power-label' }, `Power ${chosenPower}/${spell.powerMax}`),
          ...Array.from({ length: spell.powerMax - spell.powerMin + 1 }, (_, offset) => {
            const level = spell.powerMin + offset;
            const pBtn = button(String(level), (ev) => {
              ev.stopPropagation();
              selectedPowerBySpell.set(spell.id, level);
              shownKey = '';
              render(view, openState);
            }, {
              class: `gb-sb-power-btn${chosenPower === level ? ' gb-selected' : ''}`,
              'aria-pressed': String(chosenPower === level),
            });
            return pBtn;
          }))
        : null;

      card.addEventListener('click', triggerCast);
      card.addEventListener('keydown', (ev) => {
        if (ev.key === 'Enter' || ev.key === ' ') {
          ev.preventDefault();
          triggerCast();
        }
      });
      card.addEventListener('contextmenu', (ev) => {
        ev.preventDefault();
        const slot = nextBindSlot(view, memberNum);
        play(`hotbar bind ${slot} spell ${spell.id} ${memberNum}`);
      });
      card.addEventListener('pointerdown', (ev) => {
        if (ev.button !== 0 || !dragDrop) {
          return;
        }
        dragDrop.begin({
          kind: 'spell',
          id: spell.id,
          label: spell.name,
          iconPicture: spell.iconPicture ?? null,
          member: memberNum,
        }, ev);
      });

      if (targetingSpellId === spell.id && spell.target === 'ally') {
        const allyRow = element('div', { class: 'gb-sb-ally-row' },
          element('span', {}, 'Cast on:'),
          ...party.map((recipient, targetIdx) => {
            const targetBtn = button(recipient.name, () => {
              targetingSpellId = null;
              play(`cast ${memberNum} ${spell.id} ${targetIdx + 1}${powerSuffix}`);
            }, { class: 'gb-sb-ally-btn' });
            return targetBtn;
          }));
        return element('div', { class: 'gb-sb-entry' }, card, ...(powerRow ? [powerRow] : []), allyRow);
      }

      return powerRow ? element('div', { class: 'gb-sb-entry' }, card, powerRow) : card;
    }));

    body.replaceChildren(grid);
  };

  return { node, render, selectMember };
}
