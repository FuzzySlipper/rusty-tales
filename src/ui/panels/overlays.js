import { element, button, row, fill, selectBox, currencyName, formatBalances, trackText, picture } from '../dom.js';
import { renderSpells, renderMemorised } from './members.js';
import { invitation } from '../table.js';
import { createModulePanels } from './modulePanels.js';

/**
 * What covers the view for a while: the game menu or a member's sheet when the
 * player opens one, else the shop, temple or trainer the party is at. None of
 * them has permanent space.
 */
export function createOverlay(send, ui, dragDrop = null) {
  const node = element('section', { class: 'gb-panel gb-overlay', role: 'dialog', 'aria-modal': 'false' });
  node.hidden = true;
  const play = (command) => () => send({ action: 'play', command });
  const modules = createModulePanels(send, ui, dragDrop);

  // Menu inputs stay put across renders, so typing or dragging isn't interrupted; the projection sets them when idle.
  const slot = element('input', { value: 'slot-1', size: '10', 'aria-label': 'Save slot' });
  const slider = (bus, label) => {
    const input = element('input', { type: 'range', min: '0', max: '1', step: '0.05', 'aria-label': `${label} volume` });
    const shown = element('output', { class: 'gb-slider-value' }, '100%');
    input.addEventListener('input', () => {
      shown.textContent = `${Math.round(Number(input.value) * 100)}%`;
    });
    input.addEventListener('change', () => send({ action: 'volume', bus, volume: Number(input.value) }));
    return { input, shown };
  };
  const musicVolume = slider('music', 'Music');
  const soundVolume = slider('sound', 'Sound');
  const ambientVolume = slider('ambient', 'Ambient');
  const uiVolume = slider('ui', 'UI');
  const skinPick = selectBox({ 'aria-label': 'Skin' });
  skinPick.addEventListener('change', () => send({ action: 'skin', skin: skinPick.value || null }));
  const uiScale = element('input', { type: 'range', min: '0.5', max: '2.5', step: '0.05', value: '1', 'aria-label': 'Interface scale' });
  const uiScaleShown = element('output', { class: 'gb-slider-value' }, '1.00×');
  uiScale.addEventListener('input', () => {
    uiScaleShown.textContent = `${Number(uiScale.value).toFixed(2)}×`;
    ui.scale(Number(uiScale.value));
  });
  uiScale.addEventListener('change', () => send({ action: 'ui-scale', scale: Number(uiScale.value) }));

  // Layout sliders, one per part the projection says may be set, made once the parts arrive.
  // Dragging previews the proportions; letting go sends the whole layout, which the Game checks and keeps.
  const layoutSliders = new Map();
  const layoutRows = element('div', { class: 'gb-slider-grid' });
  const layoutValues = () => Object.fromEntries([...layoutSliders].map(([id, { input }]) => [id, Number(input.value)]));
  const layoutReset = button('Reset to the skin\'s', () => send({ action: 'layout-config', layout: null }));
  const buildLayoutSliders = (parts) => {
    for (const part of parts) {
      const input = element('input', { type: 'range', min: String(part.min), max: String(part.max), step: String((part.max - part.min) / 100), 'aria-label': part.name });
      const shown = element('output', { class: 'gb-slider-value' });
      input.addEventListener('input', () => {
        shown.textContent = Number(input.value).toFixed(2);
        ui.preview({ ...lastLayout, ...layoutValues() });
      });
      input.addEventListener('change', () => send({ action: 'layout-config', layout: layoutValues() }));
      layoutSliders.set(part.id, { input, shown });
      layoutRows.append(element('label', { class: 'gb-slider-field' },
        element('span', { class: 'gb-slider-label' }, part.name),
        input,
        shown));
    }
  };
  let lastLayout = {};

  /** Keeps the menu's inputs in step with the projection; called on every screen, as the title screen shows them too. */
  const syncSettings = (view) => {
    if (layoutSliders.size === 0 && view.layoutParts?.length) {
      buildLayoutSliders(view.layoutParts);
    }

    if (typeof view.uiScale === 'number' && document.activeElement !== uiScale) {
      uiScale.value = String(view.uiScale);
      uiScaleShown.textContent = `${view.uiScale.toFixed(2)}×`;
    }

    lastLayout = view.layout ?? lastLayout;
    layoutReset.disabled = !view.layoutPicked;
    for (const [id, { input, shown }] of layoutSliders) {
      if (document.activeElement !== input && lastLayout[id] !== undefined) {
        input.value = String(lastLayout[id]);
        shown.textContent = Number(lastLayout[id]).toFixed(2);
      }
    }

    if (document.activeElement !== skinPick) {
      fill(skinPick, [{ id: '', name: "(the campaign's own)" }, ...(view.skins ?? [])]);
      skinPick.value = view.skinPicked ?? '';
    }

    for (const [{ input, shown }, value] of [
      [musicVolume, view.volumes?.music],
      [soundVolume, view.volumes?.sound],
      [ambientVolume, view.volumes?.ambient],
      [uiVolume, view.volumes?.ui],
    ]) {
      if (value !== undefined && document.activeElement !== input) {
        input.value = String(value);
        shown.textContent = `${Math.round(Number(value) * 100)}%`;
      }
    }
  };

  // The Engine's video options: a player's choice wins over what the campaign asks for, and
  // "Game default" returns to the campaign's value. It talks to the product host itself.
  let disposed = false;
  let disposeVideoOptions = null;
  let modulePanelShowing = false;
  let modulePanelPauses = false;
  const video = element('div', { class: 'gb-video-options' });
  import('@rusty-engine/video-options')
    .then(({ mountVideoOptions }) => {
      if (disposed) {
        return;
      }
      const mounted = mountVideoOptions(video, {
        title: '',
        hide: ['clusteredLighting', 'gpuCulling', 'occlusionCulling'],
      });
      const teardown = typeof mounted === 'function' ? mounted : mounted?.dispose?.bind(mounted);
      if (disposed) {
        teardown?.();
      } else {
        disposeVideoOptions = teardown ?? null;
      }
    })
    .catch(() => {
      if (!disposed) {
        video.replaceChildren(element('small', {}, 'Video options are unavailable on this host.'));
      }
    });

  // Built once: moving a control between containers would drop a drag or a focus in progress.
  const settings = element('div', { class: 'gb-settings' },
    element('h3', {}, 'Sound and look'),
    element('div', { class: 'gb-slider-grid' },
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Music'), musicVolume.input, musicVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Sound'), soundVolume.input, soundVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Ambient'), ambientVolume.input, ambientVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'UI'), uiVolume.input, uiVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Interface scale'), uiScale, uiScaleShown),
      element('label', { class: 'gb-slider-field gb-slider-select' }, element('span', { class: 'gb-slider-label' }, 'Skin'), skinPick)),
    element('h3', {}, 'Video'),
    video,
    element('h3', {}, 'Layout'),
    layoutRows,
    row(layoutReset));
  // Playing together: the invitation to share and leaving the session, kept in place so the copy button stays clickable.
  const together = element('div', {});
  let togetherShown = '';
  const syncTogether = (view) => {
    const key = JSON.stringify([view.hosting?.invitation ?? null, view.hosting?.role ?? null]);
    if (key === togetherShown) {
      return;
    }

    togetherShown = key;
    together.replaceChildren(...(view.hosting && !view.hosting.ended
      ? [element('h3', {}, 'Playing together'), ...invitation(view.hosting), row(button('Leave the game', () => send({ action: 'leave' })))]
      : []));
  };
  const saving = element('div', {},
    element('h3', {}, 'Save'),
    row(slot, button('Save', () => send({ action: 'save', slot: slot.value }))),
    element('h3', {}, 'Character stable'),
    row(button('Export party to stable', () => send({ action: 'stable-export-party' }))),
    element('h3', {}, 'Tools'),
    row(button('⚙ Workbench', () => {
      ui.close();
      ui.workbench?.();
    }, { title: 'Open in-game Workbench debug surface (F9)' })),
    element('h3', {}, 'Leave'),
    row(button('Quit to title', () => send({ action: 'quit' }))));

  const frame = (heading, detail, ...body) => {
    const close = button('✕', () => ui.close(), { class: 'gb-close', 'aria-label': 'Close', 'data-focus-key': 'overlay:close' });
    return [
      element('h2', {}, element('span', {}, heading), element('small', {}, detail ?? '', ' ', close)),
      element('div', { class: 'gb-body' }, ...body),
    ];
  };

  const menuColumns = element('div', { class: 'gb-columns' });
  const menu = frame('Game', '', menuColumns);

  const member = (view, index) => {
    const who = view.party?.[index];
    if (!who) {
      return null;
    }

    const party = view.party;
    const step = (by) => () => ui.open({ kind: 'member', index: (index + by + party.length) % party.length });
    const kind = [who.race, who.class && `${who.class} ${who.level}`].filter(Boolean).join(' ');
    const former = who.formerClasses === 'waiting'
      ? [button('Call on former class', play(`former ${index + 1} on`), { 'data-focus-key': `member:${index}:former:on` })]
      : who.formerClasses === 'called' ? [button('Set former class aside', play(`former ${index + 1} off`), { 'data-focus-key': `member:${index}:former:off` })] : [];
    const viewButton = who.view ? [button(`View as ${who.name}`, play(`view ${index + 1}`), { 'data-focus-key': `member:${index}:view` })] : [];
    const reorderButtons = view.screen === 'play' && party.length > 1
      ? [
        ...(index > 0 ? [button('↑ Earlier', () => {
          send({ action: 'reorder', from: index, to: index - 1 });
          ui.open({ kind: 'member', index: index - 1 });
        }, { 'data-focus-key': `member:${index}:reorder:up` })] : []),
        ...(index < party.length - 1 ? [button('↓ Later', () => {
          send({ action: 'reorder', from: index, to: index + 1 });
          ui.open({ kind: 'member', index: index + 1 });
        }, { 'data-focus-key': `member:${index}:reorder:down` })] : []),
      ]
      : [];
    return frame(who.name, `${kind} · ${who.experience} xp`,
      row(...(party.length > 1 ? [button('◀ Previous', step(-1), { 'data-focus-key': `member:${index}:previous` }), button('Next ▶', step(1), { 'data-focus-key': `member:${index}:next` })] : []),
        ...reorderButtons,
        ...viewButton,
        // A level that needs choices is taken by typing them: level <n> --feature <id> (the refusal lists what's open).
        ...(who.levelReady ? [button('Level up', play(`level ${index + 1}`), { 'data-focus-key': `member:${index}:level` })] : []),
        button('Export to stable', () => send({ action: 'stable-save', member: index }), { 'data-focus-key': `member:${index}:stable` }),
        ...former),
      element('div', { class: 'gb-columns' },
        element('div', {},
          ...picture(who.portraitPicture, `${who.name}'s portrait`, 96),
          element('h3', {}, 'Tracks'), table((who.tracks ?? []).map((track) => [
            track.iconPicture?.url
              ? element('span', { class: 'gb-sheet-icon-row' }, ...picture(track.iconPicture, '', 16).map((n) => { n.classList.add('gb-inline-icon'); return n; }), trackText(track))
              : trackText(track),
          ])),
          ...(who.conditionIcons?.length
            ? [element('div', { class: 'gb-badge-row' }, ...who.conditionIcons.map((c) => element('span', { class: 'gb-pill gb-sheet-icon-row' }, ...picture(c.iconPicture, '', 16).map((n) => { n.classList.add('gb-inline-icon'); return n; }), c.name)))]
            : who.conditions?.length ? [element('div', {}, who.conditions.join(', '))] : []),
          element('h3', {}, 'Money'), element('div', {}, formatBalances(who.balances))),
        element('div', {},
          element('h3', {}, 'Attributes'), table((who.attributes ?? []).map((attribute) => [attribute])),
          ...(who.derived?.length ? [table(who.derived.map((stat) => [stat.name, stat.value]))] : []),
          ...(who.features?.length ? [element('h3', {}, 'Features'), element('div', {}, who.features.join(', '))] : [])),
        element('div', {},
          element('h3', {}, 'Equipment'),
          element('div', {}, (who.equipment ?? []).map((item) => item.name).join(', ') || 'Nothing worn'),
          row(
            button('Inventory', () => {
              ui.close();
              send({ action: 'inventory', member: index });
            }, { 'data-focus-key': `member:${index}:inventory` }),
            ...((who.spells?.length || who.castable?.length) ? [button('Spellbook (B)', () => {
              ui.open({ kind: 'spellbook', member: index });
            }, { 'data-focus-key': `member:${index}:spellbook` })] : [])),
          ...((who.castable?.length || who.memorisable?.length || who.fieldSpells?.length) ? [element('h3', {}, 'Spells')] : []),
          ...((who.spells?.length > 8 || (who.spells ?? []).some((s) => Boolean(s.school)))
            ? [element('p', { class: 'gb-muted' }, `${who.spells?.length ?? 0} spells known — use Spellbook (B) for school tabs and hotbar drag-and-drop.`),
              ...(who.castable?.length
                ? [element('details', { class: 'gb-sheet-spells-details' },
                  element('summary', {}, `Manage known spells (${who.castable.length})`),
                  ...renderSpells(send, who, index, dragDrop))]
                : [])]
            : [
              ...renderFieldSpells(play, who, index, party, !(view.menu?.length || view.ask || view.prompt || view.shop || view.temple || view.training || view.tavern || view.vault || view.ended)),
              ...renderSpells(send, who, index, dragDrop),
            ]),
          ...renderMemorised(send, who, index))));
  };

  const renderFieldSpells = (playCommand, who, index, party, canAct) => {
    const spells = who.fieldSpells ?? [];
    if (spells.length === 0) {
      return [];
    }

    return spells.map((spell) => {
      const disabled = !canAct || !spell.canCast;
      const title = !canAct ? 'Finish the current interaction before casting.' : (spell.reason ?? '');
      if (spell.target === 'ally') {
        return row(
          element('span', {}, `Cast ${spell.name}:`),
          ...party.map((recipient, targetIndex) => {
            const btn = button(recipient.name, playCommand(`cast ${index + 1} ${spell.id} ${targetIndex + 1}`), {
              'data-focus-key': `member:${index}:cast:${spell.id}:${targetIndex}`,
            });
            btn.disabled = disabled;
            if (title) {
              btn.title = title;
            }
            return btn;
          }));
      }

      const btn = button(`Cast ${spell.name}`, playCommand(`cast ${index + 1} ${spell.id}`), {
        'data-focus-key': `member:${index}:cast:${spell.id}`,
      });
      btn.disabled = disabled;
      if (title) {
        btn.title = title;
      }
      return row(btn);
    });
  };

  const shop = (view) => {
    const offers = (list, verb) => table(list.map((offer) => [
      `${offer.number}. ${offer.name}${offer.holder ? ` (${offer.holder})` : ''}${offer.remaining === null || offer.remaining === undefined ? '' : ` · ${offer.remaining} left`}${verb === 'Sell' && offer.sellable === false && offer.refusalReason ? ` · unavailable: ${offer.refusalReason}` : ''}`,
      { text: `${offer.price} ${currencyName(offer.currency)}`, number: true },
      { node: (() => {
        const actions = [];
        const node = button(verb, play(`${verb.toLowerCase()} ${offer.number}`));
        const rejected = verb === 'Sell' && offer.sellable === false;
        node.disabled = (verb === 'Buy' && offer.remaining === 0) || rejected;
        if (rejected && offer.refusalReason) {
          node.title = offer.refusalReason;
        }
        actions.push(node);
        if (verb === 'Sell' && view.shop.canIdentify && offer.identified === false) {
          actions.push(button('Identify', play(`identify ${offer.number}`)));
        }
        if (verb === 'Sell' && view.shop.canUncurse && offer.cursed === true) {
          actions.push(button('Uncurse', play(`uncurse ${offer.number}`)));
        }
        return actions.length === 1 ? actions[0] : row(...actions);
      })() },
    ]));
    return frame(view.shop.text, `Party: ${formatBalances(view.shop.balances)}`,
      ...(view.shop.buyingMaxValue === null || view.shop.buyingMaxValue === undefined ? [] : [element('p', {}, `Buys goods worth at most ${view.shop.buyingMaxValue} ${currencyName(view.shop.buyingCurrency)} each.`)]),
      element('div', { class: 'gb-columns' },
        element('div', {}, element('h3', {}, 'For sale'), offers(view.shop.stock, 'Buy')),
        element('div', {}, element('h3', {}, 'Carried'), offers(view.shop.carried, 'Sell'))),
      row(button('Leave shop', play('leave'))));
  };

  const temple = (view) => frame('Temple', '',
    element('p', {}, view.temple.text),
    ...view.temple.services.map((service) => element('div', {},
      element('h3', {}, service.label),
      row(...service.prices.map((price, index) => button(`${view.party[index]?.name ?? index + 1}: ${price} ${currencyName(service.currency)}`,
        play(`serve ${service.number} ${index + 1}`), { 'data-focus-key': `temple:${service.number}:${index}` }))))),
    row(button('Leave temple', play('leave'))));

  const training = (view) => frame('Trainer', '',
    element('p', {}, view.training),
    row(...(view.party ?? []).map((who, index) => button(`Train ${who.name}`, play(`train ${index + 1}`), { 'data-focus-key': `training:${index}` }))),
    ...(view.reclassClasses?.length ? [
      element('h3', {}, 'Change class'),
      ...(view.party ?? []).map((who, index) => row(
        element('span', {}, `${who.name}:`),
        ...view.reclassClasses.map((cls) => button(cls.name, play(`reclass ${index + 1} ${cls.id}`), { 'data-focus-key': `reclass:${index}:${cls.id}` })))),
    ] : []),
    row(button('Leave trainer', play('leave'))));

  const tavern = (view) => frame('Tavern', '',
    element('p', {}, view.tavern.text),
    element('div', { class: 'gb-columns' },
      element('div', {},
        element('h3', {}, 'Active party'),
        ...(view.tavern.party?.length
          ? view.tavern.party.map((entry, index) => row(
            element('span', {}, `${index + 1}. ${entry}`),
            button('Remove', play(`remove ${index + 1}`), { 'data-focus-key': `tavern:remove:${index}` })))
          : [element('p', {}, 'Party is empty.')])),
      element('div', {},
        element('h3', {}, 'Waiting roster'),
        ...(view.tavern.roster?.length
          ? view.tavern.roster.map((entry, index) => row(
            element('span', {}, `${index + 1}. ${entry}`),
            button('Add', play(`add ${index + 1}`), { 'data-focus-key': `tavern:add:${index}` })))
          : [element('p', {}, 'No adventurers waiting.')]))),
    ...(view.tavern.stranded?.length
      ? [element('h3', {}, 'Stranded in dungeon'), element('p', {}, view.tavern.stranded.join('; '))]
      : []),
    row(
      button('Pool gold', play('pool'), { 'data-focus-key': 'tavern:pool' }),
      button('Divvy gold', play('divvy'), { 'data-focus-key': 'tavern:divvy' }),
      button('Leave tavern', play('leave'), { 'data-focus-key': 'tavern:leave' })));

  const vault = (view) => {
    const v = view.vault;
    const coinRows = Object.keys({ ...(v.vaultBalances ?? {}), ...(v.partyBalances ?? {}) }).map((id) => {
      const storedAmt = v.vaultBalances?.[id] ?? 0;
      const partyAmt = v.partyBalances?.[id] ?? 0;
      const label = currencyName(id);
      const actions = [];
      if (partyAmt > 0) {
        const chunk = Math.min(partyAmt, 10);
        actions.push(button(`Deposit ${chunk}`, play(`deposit-coin ${chunk} ${id}`), { 'data-focus-key': `vault:dep-coin:${id}` }));
        if (partyAmt > 10) {
          actions.push(button('Deposit all', play(`deposit-coin ${partyAmt} ${id}`), { 'data-focus-key': `vault:dep-all:${id}` }));
        }
      }
      if (storedAmt > 0) {
        const chunk = Math.min(storedAmt, 10);
        actions.push(button(`Withdraw ${chunk}`, play(`withdraw-coin ${chunk} ${id}`), { 'data-focus-key': `vault:wd-coin:${id}` }));
        if (storedAmt > 10) {
          actions.push(button('Withdraw all', play(`withdraw-coin ${storedAmt} ${id}`), { 'data-focus-key': `vault:wd-all:${id}` }));
        }
      }
      return [
        `${label}: ${storedAmt} stored / ${partyAmt} carried`,
        { node: actions.length ? row(...actions) : element('span', {}, '—') },
      ];
    });
    return frame('Vault', `Stored: ${formatBalances(v.vaultBalances)}`,
      element('p', {}, v.text),
      ...(coinRows.length ? [element('h3', {}, 'Coinage'), table(coinRows)] : []),
      element('div', { class: 'gb-columns' },
        element('div', {},
          element('h3', {}, 'Stored items'),
          v.stored?.length
            ? table(v.stored.map((item) => [
              `${item.number}. ${item.name}`,
              { node: button('Withdraw', play(`withdraw ${item.number}`), { 'data-focus-key': `vault:wd:${item.number}` }) },
            ]))
            : element('p', {}, 'The vault is empty.')),
        element('div', {},
          element('h3', {}, 'Carried items'),
          v.carried?.length
            ? table(v.carried.map((item) => [
              `${item.who}: ${item.name}`,
              { node: button('Deposit', play(item.member > 0 ? `deposit ${item.member} ${item.place}` : `deposit ${item.place}`), { 'data-focus-key': `vault:dep:${item.member}:${item.place}` }) },
            ]))
            : element('p', {}, 'Nothing carried in packs.'))),
      row(button('Leave vault', play('leave'), { 'data-focus-key': 'vault:leave' })));
  };

  let craftMemberIndex = 0;
  const craft = (view, open) => {
    const recipes = (view.recipes ?? []).filter((recipe) => recipe.available);
    const party = view.party ?? [];
    if (craftMemberIndex >= party.length) {
      craftMemberIndex = 0;
    }

    const busy = Boolean(view.menu?.length || view.ask || view.prompt || view.shop || view.temple || view.training || view.tavern || view.vault || view.ended);
    const chooser = party.length > 1
      ? [row(
        element('span', {}, 'Crafter:'),
        (() => {
          const select = selectBox({ 'aria-label': 'Crafter', 'data-focus-key': 'craft:member' },
            ...party.map((who, idx) => element('option', { value: String(idx) }, who.name)));
          select.value = String(craftMemberIndex);
          select.addEventListener('change', () => {
            craftMemberIndex = Number(select.value) || 0;
            render(view, open);
          });
          return select;
        })())]
      : [];
    const rows = recipes.map((recipe) => {
      const canCraft = Array.isArray(recipe.canCraftByMember) && craftMemberIndex < recipe.canCraftByMember.length
        ? Boolean(recipe.canCraftByMember[craftMemberIndex])
        : Boolean(recipe.canCraft);
      const btn = button('Craft', () => {
        const who = party.length > 1 ? `${craftMemberIndex + 1} ` : '';
        send({ action: 'play', command: `craft ${who}${recipe.id}` });
      }, { 'data-focus-key': `craft:run:${recipe.id}` });
      btn.disabled = busy || !canCraft;
      if (!canCraft) {
        btn.title = 'Missing required ingredients or resources.';
      }
      const summary = `${recipe.name}${recipe.hasCheck ? ' (check)' : ''}`;
      const details = `${recipe.inputs.join(' + ')} → ${recipe.outputs.join(', ')}`;
      return [
        recipe.description ? `${summary} — ${recipe.description}` : summary,
        details,
        { node: btn },
      ];
    });
    return frame('Craft & Mix', `${recipes.length} recipe${recipes.length === 1 ? '' : 's'}`,
      ...chooser,
      recipes.length > 0 ? table(rows) : element('p', {}, 'No recipes are available right now.'));
  };

  let codexCategory = '';
  const codex = (view, open) => {
    const entries = view.codex ?? [];
    const groups = new Map();
    for (const entry of entries) {
      const cat = entry.category || 'Notes';
      if (!groups.has(cat)) {
        groups.set(cat, []);
      }
      groups.get(cat).push(entry);
    }

    const categories = [...groups.keys()];
    if (codexCategory && !groups.has(codexCategory)) {
      codexCategory = '';
    }

    const filters = categories.length > 1
      ? [element('div', { class: 'gb-codex-filters', role: 'tablist', 'aria-label': 'Codex categories' },
        button(`All (${entries.length})`, () => {
          codexCategory = '';
          render(view, open);
        }, { class: codexCategory === '' ? 'gb-codex-tab gb-selected' : 'gb-codex-tab', 'aria-selected': String(codexCategory === ''), 'data-focus-key': 'codex:cat:all' }),
        ...categories.map((cat) => button(`${cat} (${groups.get(cat).length})`, () => {
          codexCategory = cat;
          render(view, open);
        }, { class: codexCategory === cat ? 'gb-codex-tab gb-selected' : 'gb-codex-tab', 'aria-selected': String(codexCategory === cat), 'data-focus-key': `codex:cat:${cat}` })))]
      : [];

    const renderEntry = (entry) => {
      const statusBadge = entry.status
        ? [element('span', { class: `gb-codex-badge gb-codex-badge-${entry.status}` }, entry.status === 'done' ? 'Done' : 'Active')]
        : [];
      const stepsList = Array.isArray(entry.steps) && entry.steps.length > 0
        ? [element('ul', { class: 'gb-codex-steps' },
          ...entry.steps.map((step) => element('li', { class: step.done ? 'gb-codex-step gb-codex-step-done' : 'gb-codex-step' },
            `${step.done ? '☑' : '☐'} ${step.text}`)))]
        : [];
      return element('article', { class: entry.status === 'done' ? 'gb-codex-entry gb-codex-entry-done' : 'gb-codex-entry' },
        element('div', { class: 'gb-codex-head' },
          element('div', { class: 'gb-codex-title' }, entry.title),
          ...statusBadge),
        element('p', { class: 'gb-codex-text' }, entry.text),
        ...stepsList);
    };

    const visibleCategories = codexCategory ? [codexCategory] : categories;
    const sections = visibleCategories.flatMap((cat) => [
      element('h3', {}, cat),
      element('div', { class: 'gb-codex-list' },
        ...groups.get(cat).map(renderEntry)),
    ]);

    return frame('Codex', `${entries.length} ${entries.length === 1 ? 'entry' : 'entries'}`,
      ...filters,
      ...(sections.length > 0 ? sections : [element('p', {}, 'No discovered codex entries yet.')]));
  };

  const render = (view, open) => {
    const anyPlayerPanel = modules.playerPanel(view);
    syncSettings(view);
    if (open?.kind === 'menu') {
      modulePanelShowing = false;
      modulePanelPauses = false;
      // The menu is the same nodes every time; leave it in place so its controls keep their state.
      // A pending live combat is a save boundary too. Keep the menu usable
      // over the fight so saving never requires resolving a player's choice.
      // Only the host saves a game played together.
      saving.hidden = (view.screen !== 'play' && view.screen !== 'combat') || Boolean(view.table && view.you !== 1);
      syncTogether(view);
      if (node.dataset.showing !== 'menu') {
        node.dataset.showing = 'menu';
        // The title screen borrows the settings; take them back.
        menuColumns.replaceChildren(saving, together, settings);
        node.replaceChildren(...menu);
      }

      node.hidden = false;
      return;
    }

    const playerPanel = view.screen === 'play' && !open ? anyPlayerPanel : null;
    const automaticPanel = view.screen === 'play' && !open ? modules.automaticPanel(view) : null;
    const showing = open?.kind === 'member' && view.screen === 'play'
      ? `member:${open.index}`
      : open?.kind === 'craft' && view.screen === 'play'
        ? 'craft'
        : open?.kind === 'codex' && view.screen === 'play'
          ? 'codex'
          : playerPanel ? `panel:${playerPanel.id}`
          : view.screen === 'play' && view.shop ? 'shop'
            : view.screen === 'play' && view.temple ? 'temple'
              : view.screen === 'play' && view.training ? 'training'
                : view.screen === 'play' && view.tavern ? 'tavern'
                  : view.screen === 'play' && view.vault ? 'vault'
                    : automaticPanel ? `panel:${automaticPanel.id}` : '';
    const modulePanel = playerPanel ?? (showing === `panel:${automaticPanel?.id}` ? automaticPanel : null);
    modulePanelShowing = Boolean(modulePanel);
    modulePanelPauses = Boolean(modulePanel && modulePanel.pause !== false);
    // A module panel redraws only when what it reads or holds changed, so typing and focus survive other updates.
    if (modulePanel && showing === node.dataset.showing && !node.hidden && !modules.changed(view, modulePanel)) {
      return;
    }
    const previousShowing = node.dataset.showing;
    const previousBody = node.querySelector('.gb-body');
    const previousFocus = document.activeElement;
    const previousState = previousShowing === showing && previousBody
      ? {
        scrollTop: previousBody.scrollTop,
        focusKey: node.contains(previousFocus) ? previousFocus?.getAttribute('data-focus-key') : null,
      }
      : null;
    node.dataset.showing = showing;
    let content = null;
    if (open?.kind === 'member' && view.screen === 'play') {
      content = member(view, open.index);
    } else if (open?.kind === 'craft' && view.screen === 'play') {
      content = craft(view, open);
    } else if (open?.kind === 'codex' && view.screen === 'play') {
      content = codex(view, open);
    }

    if (!content && playerPanel) {
      modules.changed(view, playerPanel);
      content = modules.content(view, playerPanel);
    }

    if (!content && view.screen === 'play') {
      content = view.shop ? shop(view) : view.temple ? temple(view) : view.training ? training(view) : view.tavern ? tavern(view) : view.vault ? vault(view) : null;
    }

    if (!content && modulePanel) {
      modules.changed(view, modulePanel);
      content = modules.content(view, modulePanel);
    }

    node.hidden = !content;
    node.replaceChildren(...(content ?? []));
    if (content && previousState) {
      const body = node.querySelector('.gb-body');
      if (body) {
        body.scrollTop = previousState.scrollTop;
      }
      if (previousState.focusKey) {
        const target = [...node.querySelectorAll('[data-focus-key]')]
          .find((candidate) => candidate.getAttribute('data-focus-key') === previousState.focusKey);
        target?.focus({ preventScroll: true });
      }
    }
  };

  return {
    node,
    render,
    renderHud: (view, container) => modules.renderHud(view, container),
    settings,
    hasModulePanel: () => modulePanelShowing,
    pausesPlay: () => modulePanelPauses,
    dispose: () => {
      disposed = true;
      disposeVideoOptions?.();
      disposeVideoOptions = null;
      modules.dispose();
    },
  };
}

/** A small table: each row's cells are text, a DOM node, { text, number } or { node }. */
function table(rows) {
  return element('table', {}, ...rows.map((cells) => element('tr', {}, ...cells.map((cell) => {
    if (cell?.node) {
      return element('td', { class: 'gb-act' }, cell.node);
    }

    if (isDomNode(cell)) {
      return element('td', {}, cell);
    }

    return cell?.number ? element('td', { class: 'gb-num' }, cell.text) : element('td', {}, String(cell));
  }))));
}

function isDomNode(value) {
  return (typeof Node !== 'undefined' && value instanceof Node)
    || (typeof value === 'object' && value !== null && typeof value.nodeType === 'number');
}
