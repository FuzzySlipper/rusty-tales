import { element, picture } from '../dom.js';

/**
 * Persistent interactive Spell/Item/Action Hotbar (`HotbarDomain`):
 * renders per-member slots (1–0) for the active party member (plus optional shared
 * party slots), supporting drag-to-bind from Inventory/Sheet/Panels, drag-to-swap,
 * right-click / drag-off to clear, live quantity/charges/SP cost badges, and click/hotkey parity.
 */
export function createHotbar(send, dragDrop) {
  const memberBadge = element('span', { class: 'gb-hotbar-member' });
  const slotsWrap = element('div', { class: 'gb-hotbar-slots', role: 'toolbar', 'aria-label': 'Interactive Hotbar' });
  const node = element('div', { class: 'gb-hotbar', 'data-rusty-ui-interactive': '', hidden: true }, memberBadge, slotsWrap);

  let shownKey = '';

  const hotkeyLabel = (slot) => (slot === 10 ? '0' : String(slot));

  const renderSlot = (slotNum, binding, activeMember, shared, view) => {
    const dropId = shared ? `shared:${slotNum}` : `${activeMember}:${slotNum}`;
    const keyBadge = element('kbd', { class: 'gb-hotbar-key' }, shared ? `S${slotNum}` : hotkeyLabel(slotNum));

    if (!binding) {
      return element('button', {
        type: 'button',
        class: 'gb-hotbar-slot is-empty',
        'data-drop-target': 'hotbar',
        'data-drop-id': dropId,
        'data-drop-member': shared ? '' : String(activeMember),
        'data-drop-accepts': 'item,spell,action,skill,panel_item',
        title: `Slot ${hotkeyLabel(slotNum)} (empty) — Drag a spell, item, or action here`,
      }, keyBadge, element('span', { class: 'gb-hotbar-empty' }, '·'));
    }

    const iconPic = binding.icon ? view?.panelIcons?.[binding.icon] ?? null : null;
    const short = (binding.label ?? binding.id).slice(0, 4);
    const metaText = typeof binding.charges === 'number'
      ? `${binding.charges}ch`
      : typeof binding.count === 'number'
        ? `×${binding.count}`
        : typeof binding.cost === 'number'
          ? `${binding.cost}sp`
          : '';

    const btn = element('button', {
      type: 'button',
      class: `gb-hotbar-slot is-bound${binding.equipped ? ' is-equipped' : ''}${binding.available === false ? ' is-unavailable' : ''}`,
      'data-drop-target': 'hotbar',
      'data-drop-id': dropId,
      'data-drop-member': shared ? '' : String(activeMember),
      'data-drop-accepts': 'item,spell,action,skill,panel_item',
      'data-hotbar-slot': String(slotNum),
      'data-hotbar-kind': binding.kind,
      ...(binding.available === false ? { disabled: '' } : {}),
      title: `${hotkeyLabel(slotNum)}: ${binding.label}${binding.reason ? ` — ${binding.reason}` : ''} (Click or press ${hotkeyLabel(slotNum)} to use · Right-click or drag off to clear)`,
    },
      keyBadge,
      iconPic
        ? element('span', { class: 'gb-hotbar-icon' }, ...picture(iconPic, binding.label, 28))
        : element('span', { class: 'gb-hotbar-abbr' }, short),
      metaText ? element('span', { class: 'gb-hotbar-meta' }, metaText) : '',
    );

    btn.addEventListener('click', () => {
      if (binding.available === false) {
        return;
      }
      const cmd = shared ? `hotbar use shared ${slotNum}` : `hotbar use ${slotNum} ${activeMember}`;
      send({ action: 'play', command: cmd });
    });

    btn.addEventListener('contextmenu', (ev) => {
      ev.preventDefault();
      const cmd = shared ? `hotbar clear shared ${slotNum}` : `hotbar clear ${slotNum} ${activeMember}`;
      send({ action: 'play', command: cmd });
    });

    btn.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) {
        return;
      }
      dragDrop?.begin({
        kind: binding.kind,
        id: binding.id,
        label: binding.label,
        iconPicture: iconPic,
        member: activeMember,
        slot: `hotbar:${slotNum}`,
      }, ev);
    });

    return btn;
  };

  const render = (view) => {
    const hb = view?.slices?.hotbar;
    const preset = view?.skin?.layoutPreset ?? 'classic';
    const show = Boolean(hb) && (preset === 'widescreen_bar' || hb.has_bindings);
    node.hidden = !show;
    if (!show) {
      return false;
    }

    const key = JSON.stringify(hb);
    if (key === shownKey) {
      return true;
    }
    shownKey = key;

    const activeMember = Number(hb.active_member ?? 1);
    const slotCount = Number(hb.slot_count ?? 10);
    const memberInfo = (hb.members ?? []).find((m) => m.member === activeMember) ?? hb.members?.[0] ?? null;
    memberBadge.textContent = memberInfo?.name ?? `P${activeMember}`;
    memberBadge.title = `Active hotbar: ${memberBadge.textContent} (click a party portrait to switch)`;

    const bySlot = new Map();
    for (const s of (memberInfo?.slots ?? [])) {
      bySlot.set(s.slot, s);
    }

    const rendered = [];
    for (let i = 1; i <= slotCount; i++) {
      rendered.push(renderSlot(i, bySlot.get(i) ?? null, activeMember, false, view));
    }
    for (const s of (hb.shared ?? [])) {
      rendered.push(renderSlot(s.slot, s, activeMember, true, view));
    }

    slotsWrap.replaceChildren(...rendered);
    return true;
  };

  return { node, render };
}
