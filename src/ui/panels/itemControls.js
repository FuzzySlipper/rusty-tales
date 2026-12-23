import { element, button, selectBox, fill, currencyName } from '../dom.js';

/**
 * Shared generic filtering, sorting, and equipment comparison primitives for
 * built-in Inventory and Shop overlays (#12135).
 * Owns only presentation-local filter/sort state; every gameplay action still
 * dispatches the exact same CLI-equivalent `play` command.
 */

export const SORT_OPTIONS = [
  { id: 'default', name: 'Sort: Default' },
  { id: 'name-asc', name: 'Name (A–Z)' },
  { id: 'name-desc', name: 'Name (Z–A)' },
  { id: 'kind-asc', name: 'Type' },
  { id: 'weight-asc', name: 'Weight (Light → Heavy)' },
  { id: 'weight-desc', name: 'Weight (Heavy → Light)' },
  { id: 'value-asc', name: 'Value / Price (Low → High)' },
  { id: 'value-desc', name: 'Value / Price (High → Low)' },
  { id: 'quantity-desc', name: 'Quantity (High → Low)' },
];

export function parseNumericValue(item) {
  if (!item) return null;
  if (typeof item.price === 'number' && Number.isFinite(item.price)) {
    return item.price;
  }
  if (typeof item.valueNumber === 'number' && Number.isFinite(item.valueNumber)) {
    return item.valueNumber;
  }
  if (typeof item.value === 'number' && Number.isFinite(item.value)) {
    return item.value;
  }
  if (typeof item.value === 'string') {
    const match = /-?\d+(?:\.\d+)?/.exec(item.value);
    if (match) {
      return Number(match[0]);
    }
  }
  return null;
}

export function itemQuantity(item) {
  if (!item) return 1;
  if (typeof item.remaining === 'number' && Number.isFinite(item.remaining)) {
    return item.remaining;
  }
  if (typeof item.count === 'number' && Number.isFinite(item.count)) {
    return item.count;
  }
  return 1;
}

export function itemWeight(item) {
  if (!item || typeof item.weight !== 'number' || !Number.isFinite(item.weight)) {
    return 0;
  }
  return item.weight;
}

export function itemKind(item) {
  return String(item?.kind ?? '').trim();
}

export function itemSearchHaystack(item) {
  return [
    item?.name ?? '',
    item?.kind ?? '',
    item?.holder ?? '',
    item?.description ?? '',
    ...(Array.isArray(item?.tags) ? item.tags : []),
    ...(Array.isArray(item?.effects) ? item.effects : []),
  ].join(' ').toLowerCase();
}

export function isFilterOrSortActive(state) {
  return Boolean(
    (state.query && state.query.trim().length > 0)
    || (state.kind && state.kind !== '')
    || (state.maxWeight !== '' && state.maxWeight !== null && state.maxWeight !== undefined)
    || (state.maxPrice !== '' && state.maxPrice !== null && state.maxPrice !== undefined)
    || (state.sort && state.sort !== 'default'),
  );
}

/**
 * Filters and stably sorts an array of wrapper entries using `getItem(entry)`.
 * Preserves original order when sort === 'default' or on ties.
 */
export function filterAndSortEntries(entries, state, getItem = (e) => e) {
  const query = String(state.query ?? '').trim().toLowerCase();
  const kind = String(state.kind ?? '').trim().toLowerCase();
  const maxWeight = state.maxWeight !== '' && state.maxWeight !== null && state.maxWeight !== undefined
    ? Number(state.maxWeight)
    : null;
  const maxPrice = state.maxPrice !== '' && state.maxPrice !== null && state.maxPrice !== undefined
    ? Number(state.maxPrice)
    : null;

  const filtered = entries.filter((entry) => {
    const item = getItem(entry);
    if (!item) return false;
    if (query && !itemSearchHaystack(item).includes(query)) {
      return false;
    }
    if (kind && itemKind(item).toLowerCase() !== kind) {
      return false;
    }
    if (maxWeight !== null && Number.isFinite(maxWeight) && itemWeight(item) > maxWeight) {
      return false;
    }
    if (maxPrice !== null && Number.isFinite(maxPrice)) {
      const val = parseNumericValue(item);
      if (val !== null && val > maxPrice) {
        return false;
      }
    }
    return true;
  });

  const sort = state.sort || 'default';
  if (sort === 'default') {
    return filtered;
  }

  const decorated = filtered.map((entry, idx) => ({ entry, item: getItem(entry), idx }));
  const cmpStr = (a, b) => String(a ?? '').localeCompare(String(b ?? ''), undefined, { sensitivity: 'base' });
  const cmpNum = (a, b) => {
    const na = a === null || a === undefined || Number.isNaN(a) ? Number.POSITIVE_INFINITY : a;
    const nb = b === null || b === undefined || Number.isNaN(b) ? Number.POSITIVE_INFINITY : b;
    return na - nb;
  };

  decorated.sort((a, b) => {
    let diff = 0;
    switch (sort) {
      case 'name-asc':
        diff = cmpStr(a.item.name, b.item.name);
        break;
      case 'name-desc':
        diff = cmpStr(b.item.name, a.item.name);
        break;
      case 'kind-asc':
        diff = cmpStr(itemKind(a.item), itemKind(b.item)) || cmpStr(a.item.name, b.item.name);
        break;
      case 'weight-asc':
        diff = cmpNum(itemWeight(a.item), itemWeight(b.item));
        break;
      case 'weight-desc':
        diff = cmpNum(itemWeight(b.item), itemWeight(a.item));
        break;
      case 'value-asc':
        diff = cmpNum(parseNumericValue(a.item), parseNumericValue(b.item));
        break;
      case 'value-desc':
        diff = cmpNum(parseNumericValue(b.item), parseNumericValue(a.item));
        break;
      case 'quantity-desc':
        diff = cmpNum(itemQuantity(b.item), itemQuantity(a.item));
        break;
      default:
        diff = 0;
        break;
    }
    return diff !== 0 ? diff : a.idx - b.idx;
  });

  return decorated.map((d) => d.entry);
}

/** Parses human-readable effect lines like "attack +2", "armor_class +4", "damage 1d8" into a stat map. */
export function parseEffectsMap(effects) {
  const map = new Map();
  for (const line of Array.isArray(effects) ? effects : []) {
    const text = String(line ?? '').trim();
    if (!text) continue;
    const match = /^([a-zA-Z0-9_ -]+?)\s+([+-]?\d+(?:\.\d+)?|×\d+(?:\.\d+)?|\d+d\d+(?:[+-]\d+)?|\S+)$/.exec(text);
    if (match) {
      const stat = match[1].trim();
      const raw = match[2].trim();
      const numeric = /^[+-]?\d+(?:\.\d+)?$/.test(raw) ? Number(raw) : null;
      map.set(stat, { raw, numeric });
    } else {
      map.set(text, { raw: text, numeric: null });
    }
  }
  return map;
}

/** Finds the equipped item on `member` in the matching slot or matching item kind for comparison. */
export function findEquippedComparison(candidate, member) {
  if (!candidate || !member) {
    return { slotName: null, equipped: null };
  }

  const candKind = itemKind(candidate).toLowerCase();
  const slots = Array.isArray(member.slots) ? member.slots : [];

  // 1. Prefer a slot whose declared kinds include this item's kind and currently holds an item.
  let matchingEmptySlot = null;
  for (const slot of slots) {
    const kinds = (slot.kinds ?? []).map((k) => String(k).toLowerCase());
    if (candKind && kinds.includes(candKind)) {
      const held = (slot.items ?? []).find((it) => Boolean(it));
      if (held) {
        return { slotName: slot.name ?? slot.id ?? 'Equipped', equipped: held };
      }
      matchingEmptySlot ??= slot.name ?? slot.id ?? null;
    }
  }

  // 2. Fallback: match by item kind across slots, worn, or equipment lists.
  if (candKind) {
    for (const slot of slots) {
      const held = (slot.items ?? []).find((it) => it && itemKind(it).toLowerCase() === candKind);
      if (held) {
        return { slotName: slot.name ?? slot.id ?? 'Equipped', equipped: held };
      }
    }
    const wornMatch = (member.worn ?? []).find((it) => it && itemKind(it).toLowerCase() === candKind);
    if (wornMatch) {
      return { slotName: 'Worn', equipped: wornMatch };
    }
    const equipMatch = (member.equipment ?? []).find((it) => it && itemKind(it).toLowerCase() === candKind);
    if (equipMatch) {
      return { slotName: 'Equipped', equipped: equipMatch };
    }
  }

  return { slotName: matchingEmptySlot, equipped: null };
}

function formatSigned(delta) {
  const rounded = Math.round(delta * 100) / 100;
  if (rounded > 0) return `+${rounded}`;
  return String(rounded);
}

function formatPriceText(item) {
  if (typeof item?.price === 'number') {
    return item.currency ? `${item.price} ${currencyName(item.currency)}` : String(item.price);
  }
  if (item?.value !== null && item?.value !== undefined && item?.value !== '') {
    return String(item.value);
  }
  const num = parseNumericValue(item);
  return num !== null ? String(num) : '—';
}

function collectPropertyBadges(item) {
  const badges = [];
  if (!item) return badges;
  if (item.identified === false) badges.push('Unidentified');
  if (item.cursed) badges.push('Cursed');
  if (item.charges !== null && item.charges !== undefined) badges.push(`${item.charges} charges`);
  const tags = Array.isArray(item.tags) ? item.tags : [];
  if (tags.some((t) => /^(magic|magical|enchanted|artifact|blessed|holy)$/i.test(t))) {
    badges.push('Magical');
  }
  for (const tag of tags) {
    if (!badges.some((b) => b.toLowerCase() === String(tag).toLowerCase())) {
      badges.push(String(tag));
    }
  }
  return badges;
}

/**
 * Renders a compact, skin-aware comparison panel comparing `candidate` against
 * `member`'s currently equipped item in the matching slot.
 */
export function renderItemComparison(candidate, member, { isAlreadyEquipped = false, contextLabel = null } = {}) {
  if (!candidate) {
    return element('section', {
      class: 'gb-item-compare gb-item-compare-empty',
      role: 'region',
      'aria-label': 'Item comparison',
    }, element('span', { class: 'gb-muted' }, 'Focus or select an item to inspect and compare against equipped gear.'));
  }

  const { slotName, equipped } = isAlreadyEquipped
    ? { slotName: 'Equipped', equipped: null }
    : findEquippedComparison(candidate, member);

  const candWeight = itemWeight(candidate);
  const eqWeight = equipped ? itemWeight(equipped) : null;
  const weightDelta = eqWeight !== null ? candWeight - eqWeight : null;

  const candValue = parseNumericValue(candidate);
  const eqValue = equipped ? parseNumericValue(equipped) : null;
  const valueDelta = candValue !== null && eqValue !== null ? candValue - eqValue : null;

  const candEffects = parseEffectsMap(candidate.effects);
  const eqEffects = parseEffectsMap(equipped?.effects);
  const statKeys = [...new Set([...candEffects.keys(), ...eqEffects.keys()])];

  const rows = [];

  // Weight comparison row
  const weightDeltaNode = weightDelta !== null && Math.abs(weightDelta) > 0.0001
    ? [element('span', {
      class: `gb-compare-delta ${weightDelta < 0 ? 'gb-compare-delta-good' : 'gb-compare-delta-bad'}`,
    }, ` (${formatSigned(weightDelta)})`)]
    : [];
  rows.push(element('div', { class: 'gb-compare-row' },
    element('span', { class: 'gb-compare-label' }, 'Weight'),
    element('span', { class: 'gb-compare-val' },
      `${candWeight}`,
      ...(equipped ? [element('span', { class: 'gb-muted' }, ` vs ${eqWeight}`)] : []),
      ...weightDeltaNode)));

  // Value / Price comparison row
  const valueDeltaNode = valueDelta !== null && Math.abs(valueDelta) > 0.0001
    ? [element('span', { class: 'gb-compare-delta' }, ` (${formatSigned(valueDelta)})`)]
    : [];
  rows.push(element('div', { class: 'gb-compare-row' },
    element('span', { class: 'gb-compare-label' }, typeof candidate.price === 'number' ? 'Price' : 'Value'),
    element('span', { class: 'gb-compare-val' },
      formatPriceText(candidate),
      ...(equipped ? [element('span', { class: 'gb-muted' }, ` vs ${formatPriceText(equipped)}`)] : []),
      ...valueDeltaNode)));

  // Modifier / stat comparison rows
  for (const stat of statKeys) {
    const c = candEffects.get(stat);
    const e = eqEffects.get(stat);
    const delta = c?.numeric !== null && c?.numeric !== undefined && e?.numeric !== null && e?.numeric !== undefined
      ? c.numeric - e.numeric
      : null;
    const deltaSpan = delta !== null && Math.abs(delta) > 0.0001
      ? [element('span', {
        class: `gb-compare-delta ${delta > 0 ? 'gb-compare-delta-good' : 'gb-compare-delta-bad'}`,
      }, ` (${formatSigned(delta)})`)]
      : [];
    rows.push(element('div', { class: 'gb-compare-row' },
      element('span', { class: 'gb-compare-label' }, stat),
      element('span', { class: 'gb-compare-val' },
        c ? c.raw : '—',
        ...(equipped ? [element('span', { class: 'gb-muted' }, ` vs ${e ? e.raw : '—'}`)] : []),
        ...deltaSpan)));
  }

  const candBadges = collectPropertyBadges(candidate);
  const eqBadges = equipped ? collectPropertyBadges(equipped) : [];

  const headerSub = isAlreadyEquipped
    ? 'Currently equipped'
    : equipped
      ? `Comparing vs ${member?.name ? `${member.name}'s ` : ''}equipped ${equipped.name}${slotName ? ` (${slotName})` : ''}`
      : slotName
        ? `No item equipped in ${slotName}${member?.name ? ` (${member.name})` : ''}`
        : (member?.name ? `No matching equipped item on ${member.name}` : 'No matching equipped item');

  return element('section', {
    class: 'gb-item-compare',
    role: 'region',
    'aria-label': 'Item comparison',
    'data-compare-item': candidate.id ?? candidate.name ?? '',
  },
  element('div', { class: 'gb-compare-head' },
    element('strong', { class: 'gb-compare-title' },
      candidate.name,
      ...(itemKind(candidate) ? [element('span', { class: 'gb-compare-kind' }, ` · ${itemKind(candidate)}`)] : []),
      ...(contextLabel ? [element('span', { class: 'gb-compare-kind' }, ` · ${contextLabel}`)] : [])),
    element('span', { class: 'gb-compare-sub gb-muted' }, headerSub)),
  element('div', { class: 'gb-compare-grid' }, ...rows),
  ...(candBadges.length || eqBadges.length
    ? [element('div', { class: 'gb-compare-badges' },
      ...candBadges.map((badge) => element('span', {
        class: `gb-pill${badge === 'Cursed' ? ' gb-warn-text' : ''}`,
      }, badge)),
      ...(eqBadges.length
        ? [element('span', { class: 'gb-muted gb-compare-eq-badges' }, `Equipped: ${eqBadges.join(', ')}`)]
        : []))]
    : []),
  ...(candidate.description
    ? [element('p', { class: 'gb-compare-desc gb-muted' }, candidate.description)]
    : []));
}

/**
 * Builds persistent keyboard-first filter & sort controls for Inventory or Shop.
 * Keeping these inputs mounted across renders guarantees stable typing and focus.
 */
export function createItemFilterBar({
  prefix,
  showMaxWeight = false,
  showMaxPrice = false,
  onChange,
}) {
  const state = {
    query: '',
    kind: '',
    maxWeight: '',
    maxPrice: '',
    sort: 'default',
  };

  const searchInput = element('input', {
    type: 'search',
    class: 'gb-filter-input',
    placeholder: 'Search items…',
    'aria-label': 'Filter items by name, type, or tag',
    'data-focus-key': `${prefix}:search`,
  });
  searchInput.addEventListener('input', () => {
    state.query = searchInput.value;
    onChange();
  });
  searchInput.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && searchInput.value) {
      event.preventDefault();
      event.stopPropagation();
      searchInput.value = '';
      state.query = '';
      onChange();
    }
  });

  const kindSelect = selectBox({
    class: 'gb-filter-select',
    'aria-label': 'Filter items by type',
    'data-focus-key': `${prefix}:kind`,
    'data-filter-control': `${prefix}:kind`,
  });
  fill(kindSelect, [{ id: '', name: 'All types' }]);
  kindSelect.addEventListener('change', () => {
    state.kind = kindSelect.value;
    onChange();
  });

  const maxWeightInput = showMaxWeight
    ? element('input', {
      type: 'number',
      class: 'gb-filter-num',
      min: '0',
      step: 'any',
      placeholder: 'Max wt',
      'aria-label': 'Filter by maximum weight',
      'data-focus-key': `${prefix}:max-weight`,
    })
    : null;
  if (maxWeightInput) {
    maxWeightInput.addEventListener('input', () => {
      state.maxWeight = maxWeightInput.value;
      onChange();
    });
  }

  const maxPriceInput = showMaxPrice
    ? element('input', {
      type: 'number',
      class: 'gb-filter-num',
      min: '0',
      step: 'any',
      placeholder: 'Max price',
      'aria-label': 'Filter by maximum price',
      'data-focus-key': `${prefix}:max-price`,
    })
    : null;
  if (maxPriceInput) {
    maxPriceInput.addEventListener('input', () => {
      state.maxPrice = maxPriceInput.value;
      onChange();
    });
  }

  const sortSelect = selectBox({
    class: 'gb-filter-select',
    'aria-label': 'Sort items',
    'data-focus-key': `${prefix}:sort`,
    'data-filter-control': `${prefix}:sort`,
  });
  fill(sortSelect, SORT_OPTIONS);
  sortSelect.value = 'default';
  sortSelect.addEventListener('change', () => {
    state.sort = sortSelect.value || 'default';
    onChange();
  });

  const resetBtn = button('Reset', () => {
    state.query = '';
    state.kind = '';
    state.maxWeight = '';
    state.maxPrice = '';
    state.sort = 'default';
    searchInput.value = '';
    kindSelect.value = '';
    if (maxWeightInput) maxWeightInput.value = '';
    if (maxPriceInput) maxPriceInput.value = '';
    sortSelect.value = 'default';
    onChange();
  }, {
    class: 'gb-filter-reset',
    'aria-label': 'Reset item filters and sort',
    'data-focus-key': `${prefix}:reset`,
  });

  const summary = element('span', { class: 'gb-filter-summary gb-muted', 'aria-live': 'polite' }, '');

  const bar = element('div', {
    class: 'gb-filter-bar',
    role: 'search',
    'aria-label': 'Filter and sort items',
  },
  searchInput,
  kindSelect,
  ...(maxWeightInput ? [maxWeightInput] : []),
  ...(maxPriceInput ? [maxPriceInput] : []),
  sortSelect,
  resetBtn,
  summary);

  let lastKindsSig = '';
  const syncKinds = (items) => {
    const kinds = [...new Set(items.map((it) => itemKind(it)).filter(Boolean))]
      .sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' }));
    const sig = kinds.join('\0');
    if (sig !== lastKindsSig) {
      lastKindsSig = sig;
      fill(kindSelect, [{ id: '', name: 'All types' }, ...kinds.map((k) => ({ id: k, name: k }))]);
      if (state.kind && !kinds.includes(state.kind)) {
        state.kind = '';
      }
      kindSelect.value = state.kind;
    }
  };

  const setSummary = (shown, total) => {
    const active = isFilterOrSortActive(state);
    resetBtn.hidden = !active;
    summary.textContent = active ? `${shown} / ${total}` : '';
  };

  const reset = () => {
    state.query = '';
    state.kind = '';
    state.maxWeight = '';
    state.maxPrice = '';
    state.sort = 'default';
    searchInput.value = '';
    kindSelect.value = '';
    if (maxWeightInput) maxWeightInput.value = '';
    if (maxPriceInput) maxPriceInput.value = '';
    sortSelect.value = 'default';
  };

  return {
    node: bar,
    state,
    searchInput,
    kindSelect,
    maxWeightInput,
    maxPriceInput,
    sortSelect,
    resetBtn,
    syncKinds,
    setSummary,
    reset,
  };
}
