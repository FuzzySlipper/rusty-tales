import { element, button, picture, trackText, currencyName, formatBalances } from '../dom.js';
import {
  createItemFilterBar,
  filterAndSortEntries,
  isFilterOrSortActive,
  renderItemComparison,
  itemKind,
  itemWeight,
  parseNumericValue,
} from './itemControls.js';

/**
 * The inventory: covers the view with one party member's gear. On the left
 * their paperdoll (the Engine draws the dressed figure into the box anchored
 * as "paperdoll") between their equipment slots; in the middle their stats;
 * on the right the pack grid in its own scrolling box (the party's when
 * packs are shared, else the member's own). The Game owns which member is
 * shown (the projection's packs.open); clicking a portrait switches it.
 *
 * Items move by drag and drop, or by clicking an item and then where it goes;
 * double-clicking puts an item on (or uses it) and takes it off again. Every
 * move is one `move <from> <to>` play command, so it means the same here as
 * in `tales play`; with packs of their own, dropping on a portrait passes an
 * item to that member. It owns no game state: only the drag in progress and
 * the item picked up by a click.
 */
export function createInventory(send, viewport, dragDrop = null, root = null) {
  const play = (command) => send({ action: 'play', command });
  const show = (member) => send({ action: 'inventory', member });

  // The figure box is made once and anchored once; the Engine draws the paperdoll inside it.
  const dollBox = element('div', { class: 'gb-doll-box', 'data-drop-role': 'doll' });
  const dollFallback = element('div', { class: 'gb-doll-fallback' });
  dollBox.append(dollFallback);
  const removeAnchor = viewport?.anchor?.('paperdoll', dollBox);

  const heading = element('h2', {});
  const body = element('div', { class: 'gb-inv-body' });
  const node = element('section', { class: 'gb-panel gb-inventory', 'aria-label': 'Inventory', 'data-rusty-ui-interactive': '' }, heading, body);
  node.hidden = true;

  let lastView = null;
  let picked = null; // { from, item }: an item picked up by a click
  let drag = null; // { from, item, x, y, started, ghost }
  let pendingView = null; // a projection that arrived mid-drag, shown after the drop
  let confirm = null; // { from, item }: a discard waiting for its confirmation
  let scrollTop = 0;
  let slotScrollTops = [0, 0];
  let shownMember = null;
  let lastTap = null; // { from, at }: tiles re-render on every click, so a double click is two taps found here
  let inspected = null; // { place, item, isEquipped }: currently focused/selected item for comparison

  const filterBar = createItemFilterBar({
    prefix: 'inventory',
    showMaxWeight: true,
    onChange: () => {
      scrollTop = 0;
      rerender();
    },
  });
  const compareHost = element('div', { class: 'gb-inv-compare-host' });

  const updateCompare = (who) => {
    compareHost.replaceChildren(
      renderItemComparison(inspected?.item ?? null, who, {
        isAlreadyEquipped: Boolean(inspected?.isEquipped),
        contextLabel: inspected?.place ?? null,
      }),
    );
  };

  node.addEventListener('keydown', (event) => {
    if (event.key === '/' && document.activeElement !== filterBar.searchInput && document.activeElement?.tagName !== 'INPUT') {
      event.preventDefault();
      filterBar.searchInput.focus();
    }
  });

  const move = (from, to, item) => {
    picked = null;
    if (to === 'discard') {
      confirm = { from, item };
      rerender();
      return;
    }

    if (from !== to) {
      play(`move ${from} ${to}`);
    }
  };

  const rerender = () => {
    if (lastView) {
      render(lastView);
    }
  };

  // Drag and drop, by pointer: a ghost of the item follows it, and wherever it is let go names the place.
  const targetAt = (x, y) => document.elementFromPoint(x, y)?.closest('[data-drop]') ?? null;
  const onMove = (event) => {
    if (!drag) {
      return;
    }

    if (!drag.started && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) > 5) {
      drag.started = true;
      picked = null;
      const gw = Math.max(1, Number(drag.item.width ?? 1));
      const gh = Math.max(1, Number(drag.item.height ?? 1));
      drag.ghost = element('div', { class: 'gb-drag-ghost', 'aria-hidden': 'true' }, tileFace(drag.item));
      if (gw > 1 || gh > 1) {
        drag.ghost.style.width = `${Math.min(11, 2.7 * gw)}em`;
        drag.ghost.style.height = `${Math.min(11, 2.7 * gh)}em`;
      }
      (root ?? document.body ?? node).append(drag.ghost);
      node.dataset.dragging = drag.item.kind ?? '';
      markTargets(drag.item);
      drag.externalPayload = {
        kind: 'item',
        id: drag.item.id,
        label: drag.item.name,
        iconPicture: drag.item.icon ?? null,
        member: (shownMember ?? 0) + 1,
        slot: drag.from,
      };
      dragDrop?.setExternalDrag(drag.externalPayload);
    }

    if (drag.started) {
      drag.ghost.style.left = `${event.clientX}px`;
      drag.ghost.style.top = `${event.clientY}px`;
      for (const hovered of document.querySelectorAll('.gb-drop-hover')) {
        hovered.classList.remove('gb-drop-hover');
      }
      const internalTarget = targetAt(event.clientX, event.clientY);
      if (internalTarget) {
        internalTarget.classList.add('gb-drop-hover');
      } else if (dragDrop && drag.externalPayload) {
        dragDrop.updateExternalHover(event.clientX, event.clientY, drag.externalPayload);
      }
    }
  };
  const onUp = (event) => {
    if (!drag) {
      return;
    }

    const ended = drag;
    drag = null;
    window.removeEventListener('pointermove', onMove);
    window.removeEventListener('pointerup', onUp);
    window.removeEventListener('pointercancel', onUp);
    ended.ghost?.remove();
    delete node.dataset.dragging;
    dragDrop?.setExternalDrag(null);
    if (ended.started) {
      const target = targetAt(event.clientX, event.clientY);
      if (target) {
        move(ended.from, target.dataset.drop, ended.item);
      } else if (dragDrop) {
        dragDrop.resolveDrop({
          kind: 'item',
          id: ended.item.id,
          label: ended.item.name,
          member: (shownMember ?? 0) + 1,
          slot: ended.from,
        }, event.clientX, event.clientY);
      }
    } else if (lastTap?.from === ended.from && performance.now() - lastTap.at < 400) {
      lastTap = null;
      picked = null;
      ended.quick();
    } else if (picked && picked.from !== ended.from) {
      move(picked.from, ended.from, picked.item);
    } else {
      lastTap = { from: ended.from, at: performance.now() };
      picked = picked?.from === ended.from ? null : { from: ended.from, item: ended.item };
    }

    const next = pendingView ?? lastView;
    pendingView = null;
    if (next) {
      render(next);
    }
  };

  /** Marks the slots an item could go in while it is dragged or picked. */
  const markTargets = (item) => {
    for (const slot of body.querySelectorAll('[data-kinds]')) {
      const kinds = slot.dataset.kinds.split(' ');
      slot.classList.toggle('gb-drop-fits', kinds.includes(item.kind) && !slot.dataset.forbids?.split(' ').includes(item.id));
    }
  };

  const tileFace = (item) => {
    const icon = picture(item.icon, item.name, 'fill');
    if (icon.length) {
      return element('span', { class: 'gb-tile-icon' }, ...icon);
    }

    const words = item.name.split(/\s+/);
    const short = words.length > 1 ? words.slice(0, 2).map((word) => word[0]).join('').toUpperCase() : item.name.slice(0, 2);
    return element('span', { class: 'gb-tile-face' },
      element('b', {}, short),
      element('small', {}, item.name));
  };

  const describe = (item, coord = null) => [
    coord,
    item.name,
    item.identified === false ? 'unidentified' : null,
    item.cursed ? 'cursed' : null,
    item.charges !== null && item.charges !== undefined ? `${item.charges} charges` : null,
    item.kind,
    item.value ? `value ${item.value}` : null,
    `weight ${item.weight}`,
    ...(item.effects ?? []),
    item.description ?? null,
    'Drag to equip/reorder/hotbar/portrait/world · Right-click or double-click to quick-use/equip',
  ].filter(Boolean).join(' · ');

  const cellCoord = (index, columns) => {
    const cols = Math.max(1, columns);
    const row = Math.floor(index / cols) + 1;
    let col = (index % cols) + 1;
    let letters = '';
    while (col > 0) {
      col--;
      letters = String.fromCharCode(65 + (col % 26)) + letters;
      col = Math.floor(col / 26);
    }
    return `${letters}${row}`;
  };

  /** An item at a place, which can be picked up, dragged and double-clicked. */
  const tile = (item, place, quick, enabled, coord = null, { isEquipped = false, who = null } = {}) => {
    const node = element('div', {
      class: `gb-tile${picked?.from === place ? ' gb-picked' : ''}${inspected?.place === place ? ' gb-tile-selected' : ''}`,
      'data-kind': item.kind ?? '',
      'data-place': place,
      'data-focus-key': `inventory:tile:${place}`,
      title: describe(item, coord),
      'aria-label': describe(item, coord),
      role: 'button',
      tabindex: '0',
    }, tileFace(item));
    const selectForCompare = () => {
      inspected = { place, item, isEquipped };
      if (who) {
        updateCompare(who);
      }
    };
    node.addEventListener('focus', selectForCompare);
    if (!enabled) {
      node.setAttribute('aria-disabled', 'true');
      node.addEventListener('click', selectForCompare);
      return node;
    }

    node.addEventListener('pointerdown', (event) => {
      if (event.button !== 0) {
        return;
      }

      event.preventDefault();
      selectForCompare();
      drag = { from: place, item, quick, x: event.clientX, y: event.clientY, started: false, ghost: null };
      window.addEventListener('pointermove', onMove);
      window.addEventListener('pointerup', onUp);
      window.addEventListener('pointercancel', onUp);
    });
    node.addEventListener('click', selectForCompare);
    node.addEventListener('contextmenu', (event) => {
      event.preventDefault();
      picked = null;
      quick();
    });
    node.addEventListener('keydown', (event) => {
      if (event.key === 'Enter') {
        quick();
      }
    });
    return node;
  };

  /** Somewhere an item can be put; clicking it puts the picked item there. */
  const place = (attributes, drop, ...children) => {
    const node = element('div', { ...attributes, 'data-drop': drop }, ...children);
    node.addEventListener('click', (event) => {
      if (picked && event.target === node) {
        move(picked.from, drop, picked.item);
      }
    });
    return node;
  };

  const slotBox = (member, who, slot, position, item, enabled, forbidden) => {
    const at = `${member + 1}/${slot.id}/${position + 1}`;
    const count = slot.items.length;
    return element('div', { class: 'gb-slot' },
      place({ class: 'gb-slot-box', 'data-kinds': (slot.kinds ?? []).join(' '), 'data-forbids': forbidden.join(' ') }, at,
        ...(item ? [tile(item, at, () => play(`move ${at} ${member + 1}/pack`), enabled, null, { isEquipped: true, who })] : [])),
      element('span', { class: 'gb-slot-name' }, count > 1 ? `${slot.name} ${position + 1}` : slot.name));
  };

  const doll = (view, member, who, enabled) => {
    const slots = (who.slots ?? []).flatMap((slot) => slot.items.map((item, position) => slotBox(member, who, slot, position, item, enabled, who.forbidden ?? [])));
    const half = Math.ceil(slots.length / 2);
    const dense = slots.length > 10;
    dollBox.dataset.drop = `${member + 1}/worn`;
    dollBox.title = 'Drop an item on the figure to put it on';
    dollFallback.replaceChildren(...(who.figure ? [] : picture(who.portraitPicture, `${who.name}'s portrait`, 'fill')));
    dollBox.classList.toggle('gb-doll-drawn', Boolean(who.figure));
    const worn = who.worn ?? [];
    const plain = (who.slots ?? []).length === 0;
    const leftColumn = element('div', { class: 'gb-slot-column', 'data-slot-column': '0' }, ...slots.slice(0, half));
    const rightColumn = element('div', { class: 'gb-slot-column', 'data-slot-column': '1' }, ...slots.slice(half));
    leftColumn.addEventListener('scroll', () => { slotScrollTops[0] = leftColumn.scrollTop; });
    rightColumn.addEventListener('scroll', () => { slotScrollTops[1] = rightColumn.scrollTop; });
    return element('div', { class: 'gb-inv-doll' },
      element('div', { class: dense ? 'gb-doll gb-doll-dense' : 'gb-doll' },
        leftColumn,
        dollBox,
        rightColumn),
      ...(plain || worn.length
        ? [element('h3', {}, plain ? 'Worn' : 'Also worn'),
          place({ class: 'gb-worn' }, `${member + 1}/worn`,
            ...worn.map((item, index) => {
              const at = `${member + 1}/worn/${index + 1}`;
              return element('div', { class: 'gb-cell', 'data-drop': at }, tile(item, at, () => play(`move ${at} ${member + 1}/pack`), enabled, null, { isEquipped: true, who }));
            }))]
        : []));
  };

  const titleCaseLabel = (raw) => {
    const text = String(raw ?? '').trim();
    if (!text) return '';
    return text
      .replace(/[_-]+/g, ' ')
      .split(/\s+/)
      .map((word) => {
        if (word.length <= 3 && word === word.toUpperCase()) return word;
        if (word === word.toLowerCase()) return word[0].toUpperCase() + word.slice(1);
        return word;
      })
      .join(' ');
  };

  const statRow = (label, value, extraClass = '') => element('div', { class: `gb-inv-stat${extraClass ? ` ${extraClass}` : ''}` },
    element('span', { class: 'gb-inv-stat-label' }, titleCaseLabel(label)),
    element('b', { class: 'gb-inv-stat-value' }, String(value)));

  const stats = (who) => {
    const kind = [who.race, who.class && `${who.class} ${who.level}`].filter(Boolean).join(' ');
    const trackRows = (who.tracks ?? []).map((track) => {
      const label = track.name || track.id || 'Track';
      const val = track.max !== undefined && track.max !== null ? `${track.current} / ${track.max}` : trackText(track);
      return statRow(label, val, 'gb-inv-stat-track');
    });
    const derived = (who.derived ?? []).map((stat) => statRow(stat.name, stat.value));
    const attrRows = (who.attributes ?? []).map((attribute) => {
      const split = attribute.lastIndexOf(' ');
      if (split <= 0) return statRow(attribute, '');
      return statRow(attribute.slice(0, split), attribute.slice(split + 1));
    });
    const balanceEntries = Object.entries(who.balances ?? {}).filter(([, amt]) => amt !== undefined && amt !== null);
    return element('div', { class: 'gb-inv-stats' },
      element('div', { class: 'gb-inv-who' }, element('b', {}, who.name), element('span', { class: 'gb-muted' }, `${kind} · ${who.experience} xp`)),
      element('h3', {}, 'Condition'),
      element('div', { class: 'gb-inv-stat-list' }, ...trackRows),
      ...(who.conditions?.length ? [element('div', { class: 'gb-inv-conds gb-warn-text' }, who.conditions.map(titleCaseLabel).join(', '))] : []),
      ...(derived.length ? [element('h3', {}, 'Ratings'), element('div', { class: 'gb-inv-grid' }, ...derived)] : []),
      element('h3', {}, 'Attributes'),
      element('div', { class: 'gb-inv-grid' }, ...attrRows),
      element('h3', {}, 'Carrying'),
      element('div', { class: 'gb-inv-stat-list' },
        statRow('Weight', who.weight ?? 0),
        ...(balanceEntries.length
          ? balanceEntries.map(([curr, amt]) => statRow(currencyName(curr), amt))
          : [statRow('Funds', formatBalances(who.balances))])));
  };

  const pack = (view, member, who, enabled) => {
    const packs = view.packs;
    const shared = packs.shared;
    const cells = (shared ? packs.cells : who.pack) ?? [];
    const columns = Math.max(1, packs.columns);
    const showCoords = packs.showCoords !== false;
    const fillPanel = Boolean(packs.fillPanel) || columns >= 8;
    const prefix = shared ? 'pack' : `${member + 1}/pack`;

    // Account for multi-slot item footprints (width x height) so the grid covers every occupied row.
    let neededRows = Math.ceil(Math.max(packs.spaces, cells.length) / columns);
    const covered = new Set();
    let occupiedCells = 0;
    const placedItems = [];
    for (let index = 0; index < cells.length; index++) {
      const item = cells[index];
      if (!item) continue;
      const w = Math.max(1, Math.min(columns, Number(item.width ?? 1)));
      const h = Math.max(1, Number(item.height ?? 1));
      const col = index % columns;
      const row = Math.floor(index / columns);
      neededRows = Math.max(neededRows, row + h);
      occupiedCells += w * h;
      placedItems.push({ index, item, col, row, w, h });
      for (let dy = 0; dy < h; dy++) {
        for (let dx = 0; dx < w; dx++) {
          covered.add((row + dy) * columns + (col + dx));
        }
      }
    }

    filterBar.syncKinds(placedItems.map((entry) => entry.item));
    const filteringOrSorting = isFilterOrSortActive(filterBar.state);
    const visibleItems = filteringOrSorting
      ? filterAndSortEntries(placedItems, filterBar.state, (entry) => entry.item)
      : placedItems;
    filterBar.setSummary(visibleItems.length, placedItems.length);

    if (inspected) {
      const matchInPack = placedItems.find((entry) => `${prefix}/${entry.index + 1}` === inspected.place);
      if (matchInPack && !inspected.isEquipped) {
        inspected = { place: inspected.place, item: matchInPack.item, isEquipped: false };
      } else if (inspected.isEquipped) {
        let matchEquipped = null;
        for (const slot of who.slots ?? []) {
          const slotItems = slot.items ?? [];
          for (let position = 0; position < slotItems.length; position++) {
            const equippedItem = slotItems[position];
            if (equippedItem && `${member + 1}/${slot.id}/${position + 1}` === inspected.place) {
              matchEquipped = equippedItem;
              break;
            }
          }
          if (matchEquipped) break;
        }
        if (!matchEquipped) {
          const worn = who.worn ?? [];
          for (let idx = 0; idx < worn.length; idx++) {
            if (worn[idx] && `${member + 1}/worn/${idx + 1}` === inspected.place) {
              matchEquipped = worn[idx];
              break;
            }
          }
        }
        if (matchEquipped && (!inspected.item?.id || matchEquipped.id === inspected.item.id)) {
          inspected = { place: inspected.place, item: matchEquipped, isEquipped: true };
        } else {
          inspected = null;
        }
      } else {
        inspected = null;
      }
    }
    updateCompare(who);

    let packContent;
    if (filteringOrSorting) {
      body.classList.toggle('gb-inv-wide-pack', fillPanel);
      const list = element('div', { class: 'gb-inv-filtered-list', role: 'list', 'aria-label': 'Filtered pack items' });
      if (visibleItems.length === 0) {
        list.append(element('p', { class: 'gb-muted gb-inv-empty' }, 'No items match the current filter.'));
      } else {
        for (const { index, item } of visibleItems) {
          const coord = cellCoord(index, columns);
          const at = `${prefix}/${index + 1}`;
          const quick = () => item?.usable ? play(`use ${member + 1} ${item.id}`) : play(`move ${at} ${member + 1}/worn`);
          const tileNode = tile(item, at, quick, enabled, coord, { isEquipped: false, who });
          tileNode.dataset.drop = at;
          const valNum = parseNumericValue(item);
          const metaParts = [
            itemKind(item) || null,
            `wt ${itemWeight(item)}`,
            item.value ? item.value : (valNum !== null ? `val ${valNum}` : null),
            showCoords ? coord : null,
          ].filter(Boolean).join(' · ');
          const actionBtn = button(item?.usable ? 'Use' : 'Equip', quick, {
            class: 'gb-btn-sm',
            'data-focus-key': `inventory:act:${at}`,
          });
          actionBtn.disabled = !enabled;
          const rowNode = element('div', {
            class: `gb-inv-filtered-row${inspected?.place === at ? ' is-selected' : ''}`,
            role: 'listitem',
            'data-item-id': item.id ?? '',
            'data-place': at,
          },
          tileNode,
          element('div', { class: 'gb-inv-filtered-info' },
            element('strong', { class: 'gb-inv-filtered-name' }, item.name),
            element('small', { class: 'gb-muted' }, metaParts)),
          actionBtn);
          rowNode.addEventListener('click', () => {
            inspected = { place: at, item, isEquipped: false };
            updateCompare(who);
          });
          list.append(rowNode);
        }
      }
      packContent = list;
    } else {
      const count = Math.max(packs.spaces, neededRows * columns);
      body.classList.toggle('gb-inv-wide-pack', fillPanel);
      const grid = element('div', { class: `gb-pack-grid${fillPanel ? ' gb-pack-fill' : ''}` });
      grid.style.setProperty('--gb-pack-columns', String(columns));
      grid.style.setProperty('--gb-pack-rows', String(neededRows));

      for (let index = 0; index < count; index++) {
        const col = index % columns;
        const row = Math.floor(index / columns);
        const coord = cellCoord(index, columns);
        const at = `${prefix}/${index + 1}`;
        const isCovered = covered.has(index);
        const cellNode = place(
          {
            class: `gb-cell${index >= packs.spaces ? ' gb-cell-over' : ''}${isCovered ? ' gb-cell-occupied' : ''}`,
            'data-coord': coord,
            title: isCovered ? undefined : coord,
          },
          at,
          ...(showCoords ? [element('span', { class: 'gb-cell-coord', 'aria-hidden': 'true' }, coord)] : []));
        cellNode.style.gridColumn = String(col + 1);
        cellNode.style.gridRow = String(row + 1);
        grid.append(cellNode);
      }

      for (const { index, item, col, row, w, h } of placedItems) {
        const coord = cellCoord(index, columns);
        const at = `${prefix}/${index + 1}`;
        const quick = () => item?.usable ? play(`use ${member + 1} ${item.id}`) : play(`move ${at} ${member + 1}/worn`);
        const tileNode = tile(item, at, quick, enabled, coord, { isEquipped: false, who });
        tileNode.classList.add('gb-tile-grid');
        if (w > 1 || h > 1) {
          tileNode.classList.add('gb-tile-multi');
        }
        tileNode.dataset.drop = at;
        tileNode.style.gridColumn = `${col + 1} / span ${w}`;
        tileNode.style.gridRow = `${row + 1} / span ${h}`;
        grid.append(tileNode);
      }

      packContent = grid;
    }

    const scroller = element('div', { class: 'gb-pack-scroll', tabindex: '0', role: 'region', 'aria-label': shared ? 'Party pack' : `${who.name}'s pack` }, packContent);
    scroller.scrollTop = scrollTop;
    scroller.addEventListener('scroll', () => {
      scrollTop = scroller.scrollTop;
    });
    queueMicrotask(() => {
      scroller.scrollTop = scrollTop;
    });
    const bin = place({ class: 'gb-bin', title: 'Drop an item here to discard it' }, 'discard', '🗑 Discard');
    const confirmRow = confirm
      ? [element('div', { class: 'gb-inv-confirm' },
        element('span', {}, `Discard ${confirm.item?.name ?? 'this item'} for good?`),
        button('Discard', () => {
          play(`discard ${confirm.from}`);
          confirm = null;
          rerender();
        }, { 'data-focus-key': 'inventory:discard' }),
        button('Keep', () => {
          confirm = null;
          rerender();
        }))]
      : [];
    return element('div', { class: 'gb-inv-pack' },
      element('h3', {}, shared ? 'Party pack' : `${who.name}'s pack`, element('small', {}, ` ${occupiedCells}/${packs.spaces}`)),
      filterBar.node,
      scroller,
      compareHost,
      ...confirmRow,
      element('div', { class: 'gb-inv-foot' },
        bin,
        element('span', { class: 'gb-muted' }, enabled
          ? (shared ? 'Drag or click to move; double-click to wear or use. Press / to search.' : 'Drag to a portrait to pass an item. Press / to search.')
          : 'Finish what the party is doing to change gear.')));
  };

  const render = (view) => {
    if (drag?.started) {
      pendingView = view;
      return;
    }

    lastView = view;
    const member = view.packs?.open;
    const who = typeof member === 'number' ? view.party?.[member] : null;
    if (view.screen !== 'play' || !who) {
      node.hidden = true;
      picked = null;
      confirm = null;
      shownMember = null;
      inspected = null;
      return;
    }

    const prevFocus = document.activeElement;
    const prevFocusKey = node.contains(prevFocus) ? prevFocus?.getAttribute?.('data-focus-key') : null;
    const prevSelStart = prevFocus === filterBar.searchInput ? filterBar.searchInput.selectionStart : null;
    const prevSelEnd = prevFocus === filterBar.searchInput ? filterBar.searchInput.selectionEnd : null;

    const prevSlotCols = [...body.querySelectorAll('.gb-slot-column')];
    for (let i = 0; i < prevSlotCols.length && i < slotScrollTops.length; i++) {
      slotScrollTops[i] = prevSlotCols[i].scrollTop ?? slotScrollTops[i];
    }

    node.hidden = false;
    if (member !== shownMember) {
      // A pick or a discard waiting for confirmation belongs to the member it was made on.
      shownMember = member;
      picked = null;
      confirm = null;
      inspected = null;
      scrollTop = 0;
      slotScrollTops = [0, 0];
    }

    const party = view.party;
    const enabled = !(view.ended || view.busy);
    const step = (by) => () => show((member + by + party.length) % party.length);
    heading.replaceChildren(
      element('span', {}, `${who.name} · Gear`),
      element('small', {},
        ...(party.length > 1 ? [button('◀', step(-1), { 'aria-label': 'Previous member', 'data-focus-key': 'inventory:previous' }), ' ', button('▶', step(1), { 'aria-label': 'Next member', 'data-focus-key': 'inventory:next' }), ' '] : []),
        button('✕', () => show(null), { class: 'gb-close', 'aria-label': 'Close inventory', 'data-focus-key': 'inventory:close' })));
    body.replaceChildren(doll(view, member, who, enabled), stats(who), pack(view, member, who, enabled));
    const nextSlotCols = [...body.querySelectorAll('.gb-slot-column')];
    for (let i = 0; i < nextSlotCols.length && i < slotScrollTops.length; i++) {
      nextSlotCols[i].scrollTop = slotScrollTops[i];
    }
    if (picked) {
      markTargets(picked.item);
    }

    if (prevFocusKey) {
      const target = [...node.querySelectorAll('[data-focus-key]')]
        .find((candidate) => candidate.getAttribute('data-focus-key') === prevFocusKey);
      target?.focus?.({ preventScroll: true });
      if (target === filterBar.searchInput && typeof prevSelStart === 'number' && typeof target.setSelectionRange === 'function') {
        target.setSelectionRange(prevSelStart, prevSelEnd ?? prevSelStart);
      }
    }
  };

  /** Whether portraits pass items: packs are each member's own and the inventory is open. */
  const passing = (view) => view.screen === 'play' && typeof view.packs?.open === 'number' && view.packs?.shared === false;

  return {
    node,
    render,
    passing,
    dispose: () => removeAnchor?.(),
  };
}
