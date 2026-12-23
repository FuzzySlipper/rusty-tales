// Focused UI tests for #12135 (Inventory and shop list filtering, sorting, and item comparison),
// run by `node --test` over the shared minimal DOM shim.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

createDomShim();
globalThis.requestAnimationFrame = (fn) => { fn(); return 0; };
globalThis.cancelAnimationFrame = () => {};

const { createOverlay } = await import('../../src/ui/panels/overlays.js');
const { createInventory } = await import('../../src/ui/panels/inventory.js');

function buildMerchantStock20() {
  return [
    { number: 1, id: 'rules:dagger', name: 'Iron Dagger', kind: 'weapon', weight: 1, price: 15, currency: 'rules:gold', remaining: 5, identified: true, effects: ['attack +0', 'damage 1d4'] },
    { number: 2, id: 'rules:broad_sword', name: 'Broad Sword', kind: 'weapon', weight: 4, price: 90, currency: 'rules:gold', remaining: 2, identified: true, effects: ['attack +1', 'damage 1d8'] },
    { number: 3, id: 'rules:leather', name: 'Leather Armor', kind: 'armour', weight: 12, price: 30, currency: 'rules:gold', remaining: 4, identified: true, effects: ['armor_class +2'] },
    { number: 4, id: 'rules:short_sword', name: 'Short Sword', kind: 'weapon', weight: 2.5, price: 45, currency: 'rules:gold', remaining: 3, identified: true, effects: ['attack +0', 'damage 1d6'] },
    { number: 5, id: 'rules:shield', name: 'Oak Shield', kind: 'shield', weight: 6, price: 25, currency: 'rules:gold', remaining: 4, identified: true, effects: ['armor_class +1'] },
    { number: 6, id: 'rules:flame_sword', name: 'Flame Sword +2', kind: 'weapon', weight: 3.5, price: 450, currency: 'rules:gold', remaining: 1, identified: true, tags: ['magical'], effects: ['attack +2', 'damage 1d8+2'] },
    { number: 7, id: 'rules:ration', name: 'Iron Rations', kind: 'consumable', weight: 1, price: 5, currency: 'rules:gold', remaining: 20, identified: true, effects: [] },
    { number: 8, id: 'rules:torch', name: 'Torch', kind: 'tool', weight: 1, price: 2, currency: 'rules:gold', remaining: 15, identified: true, effects: [] },
    { number: 9, id: 'rules:chain_mail', name: 'Chain Mail', kind: 'armour', weight: 24, price: 120, currency: 'rules:gold', remaining: 2, identified: true, effects: ['armor_class +5'] },
    { number: 10, id: 'rules:long_sword', name: 'Long Sword', kind: 'weapon', weight: 3.5, price: 75, currency: 'rules:gold', remaining: 3, identified: true, effects: ['attack +1', 'damage 1d8'] },
    { number: 11, id: 'rules:potion_heal', name: 'Healing Potion', kind: 'consumable', weight: 0.5, price: 50, currency: 'rules:gold', remaining: 8, identified: true, effects: [] },
    { number: 12, id: 'rules:mace', name: 'Heavy Mace', kind: 'weapon', weight: 8, price: 60, currency: 'rules:gold', remaining: 2, identified: true, effects: ['attack +0', 'damage 1d6+1'] },
    { number: 13, id: 'rules:great_sword', name: 'Greatsword', kind: 'weapon', weight: 7, price: 180, currency: 'rules:gold', remaining: 1, identified: true, effects: ['attack +1', 'damage 2d6'] },
    { number: 14, id: 'rules:cloak', name: 'Travel Cloak', kind: 'clothing', weight: 2, price: 12, currency: 'rules:gold', remaining: 6, identified: true, effects: [] },
    { number: 15, id: 'rules:plate_mail', name: 'Plate Armor +1', kind: 'armour', weight: 38, price: 520, currency: 'rules:gold', remaining: 1, identified: true, tags: ['magical'], effects: ['armor_class +8'] },
    { number: 16, id: 'rules:helm', name: 'Steel Helm', kind: 'helm', weight: 4, price: 40, currency: 'rules:gold', remaining: 3, identified: true, effects: ['armor_class +1'] },
    { number: 17, id: 'rules:bow', name: 'Longbow', kind: 'weapon', weight: 3, price: 85, currency: 'rules:gold', remaining: 2, identified: true, effects: ['attack +1', 'damage 1d6'] },
    { number: 18, id: 'rules:arrows', name: 'Quiver of Arrows', kind: 'ammo', weight: 1.5, price: 10, currency: 'rules:gold', remaining: 12, identified: true, effects: [] },
    { number: 19, id: 'rules:ring_prot', name: 'Ring of Protection', kind: 'trinket', weight: 0.1, price: 300, currency: 'rules:gold', remaining: 1, identified: true, tags: ['magical'], effects: ['armor_class +1'] },
    { number: 20, id: 'rules:rope', name: 'Hempen Rope', kind: 'tool', weight: 5, price: 4, currency: 'rules:gold', remaining: 9, identified: true, effects: [] },
  ];
}

function buildHeroWithGear() {
  return {
    name: 'Valen',
    race: 'Human',
    class: 'Fighter',
    level: 3,
    experience: 3500,
    tracks: [{ id: 'hp', name: 'HP', current: 28, max: 28 }],
    derived: [{ name: 'AC', value: 14 }],
    attributes: ['STR 16', 'DEX 12'],
    weight: 30,
    balances: { 'rules:gold': 600 },
    slots: [
      {
        id: 'main_hand',
        name: 'Weapon',
        kinds: ['weapon'],
        items: [
          {
            id: 'rules:rusty_blade',
            name: 'Rusty Blade',
            kind: 'weapon',
            weight: 4,
            value: '20 gold',
            valueNumber: 20,
            identified: true,
            effects: ['attack +0', 'damage 1d6'],
          },
        ],
      },
      {
        id: 'body',
        name: 'Armor',
        kinds: ['armour'],
        items: [
          {
            id: 'rules:scale_mail',
            name: 'Scale Mail',
            kind: 'armour',
            weight: 28,
            value: '80 gold',
            valueNumber: 80,
            identified: true,
            effects: ['armor_class +4'],
          },
        ],
      },
    ],
    worn: [],
  };
}

test('#12135 shop with 20 items filters to "sword", sorts by price, preserves CLI offer numbers, and compares against equipped weapon', () => {
  const sent = [];
  const overlay = createOverlay((payload) => sent.push(payload), {
    open: () => {},
    close: () => {},
    scale: () => {},
    toggle: () => {},
    textScale: () => {},
  });

  const view = {
    screen: 'play',
    openPlace: 'shop',
    party: [buildHeroWithGear()],
    slices: {
      shop: {
        text: 'Armory & Outfitters',
        balances: { 'rules:gold': 600 },
        stock: buildMerchantStock20(),
        carried: [
          { number: 1, id: 'rules:old_sword', name: 'Chipped Sword', kind: 'weapon', weight: 3, price: 10, currency: 'rules:gold', sellable: true, identified: true, effects: ['attack -1'] },
        ],
        canIdentify: false,
        canUncurse: false,
      },
    },
  };

  overlay.render(view, null);
  assert.equal(overlay.node.hidden, false);

  const initialStockRows = overlay.node.findAll((n) => n.tagName === 'TR' && n.getAttribute('data-shop-key')?.startsWith('stock:'));
  assert.equal(initialStockRows.length, 20);

  // Filter to "sword"
  const searchInput = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:search')[0];
  assert.ok(searchInput, 'expected shop search input');
  assert.equal(searchInput.getAttribute('aria-label'), 'Filter items by name, type, or tag');
  searchInput.value = 'sword';
  searchInput.dispatch('input');

  let swordRows = overlay.node.findAll((n) => n.tagName === 'TR' && n.getAttribute('data-shop-key')?.startsWith('stock:'));
  assert.equal(swordRows.length, 5, 'expected 5 swords out of 20 items');

  // Sort by price ascending (value-asc)
  const sortSelect = overlay.node.findAll((n) => n.getAttribute('data-filter-control') === 'shop:sort')[0];
  assert.ok(sortSelect, 'expected shop sort selector');
  sortSelect.value = 'value-asc';
  sortSelect.dispatch('change');

  swordRows = overlay.node.findAll((n) => n.tagName === 'TR' && n.getAttribute('data-shop-key')?.startsWith('stock:'));
  const orderedNames = swordRows.map((tr) => tr.findAll((n) => n.classList.contains('gb-shop-item-name'))[0].allText());
  assert.deepEqual(orderedNames, [
    '4. Short Sword',
    '10. Long Sword',
    '2. Broad Sword',
    '13. Greatsword',
    '6. Flame Sword +2',
  ]);

  // Clicking Buy on the last sorted item (Flame Sword +2) MUST send its original CLI offer number `buy 6`.
  const buyFlame = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:buy:stock:rules:flame_sword:6')[0];
  assert.ok(buyFlame, 'expected buy button for offer 6');
  buyFlame.dispatch('click');
  assert.deepEqual(sent, [{ action: 'play', command: 'buy 6' }]);

  // Focusing Flame Sword +2 updates the item comparison panel against Valen's equipped Rusty Blade!
  const inspectFlame = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:item:stock:rules:flame_sword:6')[0];
  inspectFlame.dispatch('focus');
  const compareRegion = overlay.node.findAll((n) => n.classList.contains('gb-item-compare'))[0];
  assert.ok(compareRegion, 'expected item comparison panel');
  const compareText = compareRegion.allText();
  assert.match(compareText, /Flame Sword \+2/);
  assert.match(compareText, /Rusty Blade/);
  assert.match(compareText, /\+2/); // attack delta +2
  assert.match(compareText, /-0\.5/); // weight delta (3.5 - 4 = -0.5)
  assert.match(compareText, /Magical/);

  // Re-rendering with a projection update preserves scrollTop and focused control key!
  const body = overlay.node.findAll((n) => n.classList.contains('gb-body'))[0];
  body.scrollTop = 140;
  inspectFlame.focus();
  overlay.render({ ...view }, null);
  const bodyAfter = overlay.node.findAll((n) => n.classList.contains('gb-body'))[0];
  assert.equal(bodyAfter.scrollTop, 140);
  assert.equal(document.activeElement?.getAttribute('data-focus-key'), 'shop:item:stock:rules:flame_sword:6');

  overlay.dispose();
});

test('#12135 inventory sorts by weight, filters by type/max weight, compares armour against equipped armour, and keeps scroll/focus stable', () => {
  const sent = [];
  const inv = createInventory((payload) => sent.push(payload), null);

  const view = {
    screen: 'play',
    packs: {
      open: 0,
      shared: true,
      spaces: 20,
      columns: 5,
      showCoords: true,
      fillPanel: false,
      cells: [
        { id: 'rules:plate', name: 'Plate Armor +1', kind: 'armour', weight: 35, value: '500 gold', valueNumber: 500, identified: true, tags: ['magical'], effects: ['armor_class +8'] },
        { id: 'rules:potion', name: 'Healing Draught', kind: 'consumable', weight: 0.5, value: '25 gold', valueNumber: 25, usable: true, identified: true, effects: [] },
        { id: 'rules:buckler', name: 'Iron Buckler', kind: 'shield', weight: 4, value: '30 gold', valueNumber: 30, identified: true, effects: ['armor_class +1'] },
        { id: 'rules:greataxe', name: 'Greataxe', kind: 'weapon', weight: 12, value: '110 gold', valueNumber: 110, identified: true, effects: ['attack +1', 'damage 1d12'] },
      ],
    },
    party: [buildHeroWithGear()],
  };

  inv.render(view);
  assert.equal(inv.node.hidden, false);

  // Default state keeps the pack grid intact.
  assert.equal(inv.node.findAll((n) => n.classList.contains('gb-pack-grid')).length, 1);

  // Sort inventory by weight ascending -> switches to sorted list preserving real pack slots!
  const sortSelect = inv.node.findAll((n) => n.getAttribute('data-filter-control') === 'inventory:sort')[0];
  assert.ok(sortSelect, 'expected inventory sort selector');
  sortSelect.value = 'weight-asc';
  sortSelect.dispatch('change');

  const rows = inv.node.findAll((n) => n.classList.contains('gb-inv-filtered-row'));
  assert.equal(rows.length, 4);
  assert.deepEqual(
    rows.map((r) => r.findAll((n) => n.classList.contains('gb-inv-filtered-name'))[0].allText()),
    ['Healing Draught', 'Iron Buckler', 'Greataxe', 'Plate Armor +1'],
  );

  // Clicking Equip on Plate Armor +1 sends the exact CLI `move pack/1 1/worn` command (cell index 0 -> pack/1).
  const equipPlate = inv.node.findAll((n) => n.getAttribute('data-focus-key') === 'inventory:act:pack/1')[0];
  assert.ok(equipPlate, 'expected equip button for pack/1');
  equipPlate.dispatch('click');
  assert.deepEqual(sent, [{ action: 'play', command: 'move pack/1 1/worn' }]);

  // Focusing the Plate Armor +1 tile compares against Valen's equipped Scale Mail!
  const plateTile = inv.node.findAll((n) => n.getAttribute('data-focus-key') === 'inventory:tile:pack/1')[0];
  plateTile.focus();
  plateTile.dispatch('focus');
  const compareRegion = inv.node.findAll((n) => n.classList.contains('gb-item-compare'))[0];
  const compareText = compareRegion.allText();
  assert.match(compareText, /Plate Armor \+1/);
  assert.match(compareText, /Scale Mail/);
  assert.match(compareText, /\+4/); // armor_class delta (8 - 4 = +4)
  assert.match(compareText, /\+7/); // weight delta (35 - 28 = +7)
  assert.match(compareText, /Magical/);

  // Scroll & focus survive a subsequent projection render!
  const scroller = inv.node.findAll((n) => n.classList.contains('gb-pack-scroll'))[0];
  scroller.scrollTop = 95;
  scroller.dispatch('scroll');
  inv.render({ ...view });
  const scrollerAfter = inv.node.findAll((n) => n.classList.contains('gb-pack-scroll'))[0];
  assert.equal(scrollerAfter.scrollTop, 95);
  assert.equal(document.activeElement?.getAttribute('data-focus-key'), 'inventory:tile:pack/1');

  // Filter by max weight = 5 leaves only Healing Draught (0.5) and Iron Buckler (4).
  const maxWt = inv.node.findAll((n) => n.getAttribute('data-focus-key') === 'inventory:max-weight')[0];
  maxWt.value = '5';
  maxWt.dispatch('input');
  const lightRows = inv.node.findAll((n) => n.classList.contains('gb-inv-filtered-row'));
  assert.deepEqual(
    lightRows.map((r) => r.findAll((n) => n.classList.contains('gb-inv-filtered-name'))[0].allText()),
    ['Healing Draught', 'Iron Buckler'],
  );

  inv.dispose();
});

test('#12135 R12135-3 shop selection and action focus track stable holding place across sales and do not transfer to another item', () => {
  const sent = [];
  const overlay = createOverlay((payload) => sent.push(payload), {
    open: () => {},
    close: () => {},
    scale: () => {},
    toggle: () => {},
    textScale: () => {},
  });

  const makeView = (carried) => ({
    screen: 'play',
    openPlace: 'shop',
    party: [buildHeroWithGear()],
    slices: {
      shop: {
        text: 'Trading Post',
        balances: { 'rules:gold': 600 },
        stock: [],
        carried,
        canIdentify: false,
        canUncurse: false,
      },
    },
  });

  const item1 = { number: 1, place: 'pack:valen:0', id: 'rules:dagger', name: 'Iron Dagger', kind: 'weapon', weight: 1, price: 8, currency: 'rules:gold', sellable: true, identified: true, effects: [] };
  const item2 = { number: 2, place: 'pack:valen:1', id: 'rules:mace', name: 'Heavy Mace', kind: 'weapon', weight: 8, price: 30, currency: 'rules:gold', sellable: true, identified: true, effects: ['attack +1'] };
  const item3 = { number: 3, place: 'pack:valen:2', id: 'rules:rope', name: 'Hempen Rope', kind: 'tool', weight: 5, price: 2, currency: 'rules:gold', sellable: true, identified: true, effects: [] };

  overlay.render(makeView([item1, item2, item3]), null);

  // Inspect carried item 2 (Heavy Mace at pack:valen:1)
  const inspectMace = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:item:carried:pack:valen:1:rules:mace')[0];
  assert.ok(inspectMace);
  inspectMace.focus();
  inspectMace.dispatch('focus');
  assert.match(overlay.node.findAll((n) => n.classList.contains('gb-item-compare'))[0].allText(), /Heavy Mace/);

  // Now sell carried item 1 (Iron Dagger): server renumbers Mace -> 1 and Rope -> 2!
  const sellDagger = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:sell:carried:pack:valen:0:rules:dagger')[0];
  assert.ok(sellDagger);
  sellDagger.focus();
  sellDagger.dispatch('click');
  assert.deepEqual(sent, [{ action: 'play', command: 'sell 1' }]);

  overlay.render(makeView([
    { ...item2, number: 1 },
    { ...item3, number: 2 },
  ]), null);

  // Comparison MUST still show Heavy Mace (NOT Hempen Rope which took number 2)!
  assert.match(overlay.node.findAll((n) => n.classList.contains('gb-item-compare'))[0].allText(), /Heavy Mace/);
  // Focus MUST NOT have transferred to Heavy Mace's Sell button after Dagger disappeared!
  assert.notEqual(document.activeElement?.getAttribute('data-focus-key'), 'shop:sell:carried:pack:valen:1:rules:mace');

  // Clicking Sell on Heavy Mace now dispatches its updated server number `sell 1`!
  const sellMace = overlay.node.findAll((n) => n.getAttribute('data-focus-key') === 'shop:sell:carried:pack:valen:1:rules:mace')[0];
  sellMace.dispatch('click');
  assert.deepEqual(sent, [
    { action: 'play', command: 'sell 1' },
    { action: 'play', command: 'sell 1' },
  ]);

  overlay.dispose();
});

test('#12135 R12135-4 unequipping an inspected worn item clears Currently equipped on the next projection', () => {
  const sent = [];
  const inv = createInventory((payload) => sent.push(payload), null);

  const heroEquipped = buildHeroWithGear();
  const baseView = {
    screen: 'play',
    packs: {
      open: 0,
      shared: true,
      spaces: 20,
      columns: 5,
      showCoords: true,
      fillPanel: false,
      cells: [],
    },
    party: [heroEquipped],
  };

  inv.render(baseView);
  const wornBlade = inv.node.findAll((n) => n.getAttribute('data-focus-key') === 'inventory:tile:1/main_hand/1')[0];
  assert.ok(wornBlade, 'expected worn Rusty Blade tile');
  wornBlade.focus();
  wornBlade.dispatch('focus');
  assert.match(inv.node.findAll((n) => n.classList.contains('gb-item-compare'))[0].allText(), /Currently equipped/);

  // Press Enter to move it to pack
  wornBlade.dispatch('keydown', { key: 'Enter' });
  assert.deepEqual(sent, [{ action: 'play', command: 'move 1/main_hand/1 1/pack' }]);

  // Next projection has Rusty Blade moved into pack[0] and main_hand slot empty
  const heroUnequipped = buildHeroWithGear();
  const movedBlade = heroUnequipped.slots[0].items[0];
  heroUnequipped.slots[0].items[0] = null;
  inv.render({
    ...baseView,
    packs: { ...baseView.packs, cells: [movedBlade] },
    party: [heroUnequipped],
  });

  const compareTextAfter = inv.node.findAll((n) => n.classList.contains('gb-item-compare'))[0].allText();
  assert.doesNotMatch(compareTextAfter, /Currently equipped/);
  inv.dispose();
});

test('#12135 R12135-1 Tab and Shift+Tab navigate inventory and shop controls without cycling party members in widescreen_bar hotbar play', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let rawPublish = null;
  const publish = (value) => rawPublish({ value });
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const hero1 = buildHeroWithGear();
  const hero2 = { ...buildHeroWithGear(), name: 'Lyra' };

  // 1) Inventory open in widescreen_bar with 2 party members + hotbar slice
  publish({
    screen: 'play',
    skin: { layoutPreset: 'widescreen_bar' },
    party: [hero1, hero2],
    packs: { open: 0, shared: true, spaces: 20, columns: 5, cells: [] },
    slices: { hotbar: { active_member: 1, has_bindings: true, slots: [] } },
    controls: { bindings: {}, hide: [], show: [], extra: [] },
  });

  const invKindBtn = root.findAll((n) => n.getAttribute('data-focus-key') === 'inventory:kind')[0];
  assert.ok(invKindBtn, 'expected inventory kind dropdown trigger');
  sent.length = 0;
  let prevented = false;
  win.dispatchEvent({ type: 'keydown', code: 'Tab', key: 'Tab', target: invKindBtn, preventDefault: () => { prevented = true; } });
  win.dispatchEvent({ type: 'keydown', code: 'Tab', key: 'Tab', shiftKey: true, target: invKindBtn, preventDefault: () => { prevented = true; } });
  assert.equal(prevented, false, 'Tab/Shift+Tab inside inventory must not be prevented by cycle_member');
  assert.deepEqual(sent, [], 'Tab inside inventory must not send hotbar select or inventory switch');

  // 2) Shop open in widescreen_bar with 2 party members + hotbar slice
  publish({
    screen: 'play',
    openPlace: 'shop',
    skin: { layoutPreset: 'widescreen_bar' },
    party: [hero1, hero2],
    packs: { open: null, shared: true, spaces: 20, columns: 5, cells: [] },
    slices: {
      hotbar: { active_member: 1, has_bindings: true, slots: [] },
      shop: { text: 'Armory', balances: { 'rules:gold': 600 }, stock: buildMerchantStock20(), carried: [], canIdentify: false, canUncurse: false },
    },
    controls: { bindings: {}, hide: [], show: [], extra: [] },
  });

  const shopKindBtn = root.findAll((n) => n.getAttribute('data-focus-key') === 'shop:kind')[0];
  assert.ok(shopKindBtn, 'expected shop kind dropdown trigger');
  sent.length = 0;
  prevented = false;
  win.dispatchEvent({ type: 'keydown', code: 'Tab', key: 'Tab', target: shopKindBtn, preventDefault: () => { prevented = true; } });
  assert.equal(prevented, false, 'Tab inside shop must not be prevented by cycle_member');
  assert.deepEqual(sent, [], 'Tab inside shop must not cycle party members');

  mounted.dispose?.();
});
