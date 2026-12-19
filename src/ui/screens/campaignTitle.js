import { element, row, button, picture, selectBox, fill } from '../dom.js';

/**
 * Module-owned full-viewport campaign title screen (`campaign.title_screen`):
 * full-bleed backdrop art, logo/title/subtitle, Continue / New Game / Load /
 * Options / Credits / Switch Campaign menu, plus an optional New Game setup
 * card for module-declared pre-game options and party-mode selection.
 */
export function createCampaignTitle(send, settingsNode) {
  const node = element('section', {
    class: 'gb-campaign-title',
    'data-rusty-ui-interactive': '',
    'aria-label': 'Campaign Title Screen',
  });
  const backdropWrap = element('div', { class: 'gb-ct-backdrop', 'aria-hidden': 'true' });
  const scrim = element('div', { class: 'gb-ct-scrim', 'aria-hidden': 'true' });
  const notesList = element('ul', { class: 'gb-notes gb-ct-notes', hidden: '' });
  const stage = element('div', { class: 'gb-ct-stage' });
  const modalBackdrop = element('div', { class: 'gb-ct-modal-backdrop', hidden: '' });
  const modalCard = element('div', { class: 'gb-panel gb-ct-modal', role: 'dialog', 'aria-modal': 'true' });
  modalBackdrop.append(modalCard);
  node.append(backdropWrap, scrim, notesList, stage, modalBackdrop);

  let activeModal = null; // null | 'new-game' | 'load' | 'options' | 'credits'
  let lastTriggerAction = null;
  let lastView = null;
  let lastSignature = '';
  let lastBackdropUrl = '';
  const optionDrafts = new Map();
  let seedDraft = '';
  let partyChoiceDraft = 'default';
  const loadSlotInput = element('input', {
    value: 'slot-1',
    size: '14',
    placeholder: 'slot-1',
    'aria-label': 'Save slot name',
    'data-focus-key': 'ct:load-slot',
  });

  const labelOf = (ts, key, fallback) => {
    const custom = ts?.labels?.[key];
    return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim() : fallback;
  };

  const isHidden = (ts, key) => Array.isArray(ts?.hide) && ts.hide.includes(key);

  const needsNewGamePanel = (ts) => {
    const ng = ts?.newGame;
    if (!ng) {
      return false;
    }
    return Boolean((ng.options?.length ?? 0) > 0 || ng.allowSeed || ts.partyMode === 'choice');
  };

  const buildNewGamePayload = (ts, optionOverrides = null, partyModeOverride = null) => {
    const options = {};
    for (const opt of ts?.newGame?.options ?? []) {
      options[opt.id] = optionDrafts.has(opt.id) ? optionDrafts.get(opt.id) : opt.default;
    }
    if (optionOverrides && typeof optionOverrides === 'object') {
      for (const [k, v] of Object.entries(optionOverrides)) {
        options[k] = v;
      }
    }
    const payload = {
      action: 'campaign-new-game',
      ...(Object.keys(options).length > 0 ? { options } : {}),
    };
    if (ts?.partyMode === 'choice') {
      payload.partyMode = partyModeOverride || partyChoiceDraft;
    }
    if (!optionOverrides && ts?.newGame?.allowSeed && seedDraft.trim().length > 0) {
      payload.seed = seedDraft.trim();
    }
    return payload;
  };

  const modalFocusables = () => [...modalCard.querySelectorAll(
    'button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])',
  )].filter((el) => !el.closest('[hidden]'));

  const focusMenuButton = (actionKey = null) => {
    const buttons = [...stage.querySelectorAll('.gb-ct-btn')];
    if (buttons.length === 0) {
      return;
    }
    const preferred = (actionKey ? buttons.find((b) => b.dataset.titleAction === actionKey) : null)
      ?? buttons.find((b) => b.classList.contains('gb-btn-primary'))
      ?? buttons[0];
    preferred?.focus();
  };

  const openModal = (kind, triggerAction = null) => {
    lastTriggerAction = triggerAction ?? document.activeElement?.dataset?.titleAction ?? null;
    activeModal = kind;
    lastSignature = '';
    if (lastView) {
      render(lastView);
    }
    const focusables = modalFocusables();
    const firstNonClose = focusables.find((el) => !el.classList.contains('gb-close')) ?? focusables[0];
    firstNonClose?.focus();
  };

  const closeModal = () => {
    if (activeModal === null) {
      return;
    }
    const restoreAction = lastTriggerAction;
    activeModal = null;
    lastSignature = '';
    if (lastView) {
      render(lastView);
    }
    focusMenuButton(restoreAction);
  };

  modalBackdrop.addEventListener('click', (ev) => {
    if (ev.target === modalBackdrop) {
      closeModal();
    }
  });

  const renderModal = (view, ts) => {
    if (!activeModal) {
      modalBackdrop.hidden = true;
      modalCard.replaceChildren();
      return;
    }

    const closeBtn = button('✕', () => closeModal(), { class: 'gb-close', 'aria-label': 'Close' });
    modalBackdrop.hidden = false;

    if (activeModal === 'new-game') {
      const ng = ts.newGame ?? { title: 'New Game', allowSeed: false, options: [] };
      const fields = [];

      if (ts.partyMode === 'choice') {
        const defaultBtn = button(
          labelOf(ts, 'default_party', 'Default Party'),
          () => {
            partyChoiceDraft = 'default';
            lastSignature = '';
            render(view);
          },
          {
            class: partyChoiceDraft === 'default' ? 'gb-btn-primary' : '',
            'data-party-choice': 'default',
          },
        );
        const customBtn = button(
          labelOf(ts, 'custom_party', 'Create Custom Party'),
          () => {
            partyChoiceDraft = 'custom';
            lastSignature = '';
            render(view);
          },
          {
            class: partyChoiceDraft === 'custom' ? 'gb-btn-primary' : '',
            'data-party-choice': 'custom',
          },
        );
        fields.push(element('div', { class: 'gb-ct-field' },
          element('span', { class: 'gb-field-label' }, 'Party Setup'),
          row(defaultBtn, customBtn)));
      }

      for (const opt of ng.options ?? []) {
        const curVal = optionDrafts.has(opt.id) ? optionDrafts.get(opt.id) : opt.default;
        let control;
        if (opt.kind === 'toggle') {
          const input = element('input', {
            type: 'checkbox',
            'aria-label': opt.label,
            'data-ng-option': opt.id,
          });
          input.checked = Boolean(curVal);
          input.addEventListener('change', () => optionDrafts.set(opt.id, input.checked));
          control = element('label', { class: 'gb-opt-toggle' }, input, element('span', {}, opt.label));
        } else if (opt.kind === 'select') {
          const box = selectBox({ 'aria-label': opt.label, 'data-ng-option': opt.id });
          fill(box, (opt.choices ?? []).map((c) => ({ id: c.value, name: c.label })));
          box.value = String(curVal ?? '');
          box.addEventListener('change', () => optionDrafts.set(opt.id, box.value));
          control = element('div', { class: 'gb-ct-field' },
            element('span', { class: 'gb-field-label' }, opt.label),
            box);
        } else if (opt.kind === 'range') {
          const input = element('input', {
            type: 'range',
            min: String(opt.min ?? 0),
            max: String(opt.max ?? 100),
            step: String(opt.step ?? 1),
            value: String(curVal ?? opt.default ?? 0),
            'aria-label': opt.label,
            'data-ng-option': opt.id,
          });
          const readout = element('output', { class: 'gb-slider-value' }, String(curVal ?? opt.default ?? 0));
          input.addEventListener('input', () => {
            const num = Number(input.value);
            readout.textContent = String(num);
            optionDrafts.set(opt.id, num);
          });
          control = element('div', { class: 'gb-ct-field' },
            element('span', { class: 'gb-field-label' }, opt.label),
            row(input, readout));
        } else {
          const input = element('input', {
            type: 'text',
            value: String(curVal ?? ''),
            'aria-label': opt.label,
            'data-ng-option': opt.id,
          });
          input.addEventListener('input', () => optionDrafts.set(opt.id, input.value));
          control = element('div', { class: 'gb-ct-field' },
            element('span', { class: 'gb-field-label' }, opt.label),
            input);
        }
        fields.push(element('div', { class: 'gb-opt-row' },
          control,
          ...(opt.description ? [element('small', { class: 'gb-opt-desc' }, opt.description)] : [])));
      }

      if (ng.allowSeed) {
        const seedInput = element('input', {
          type: 'text',
          value: seedDraft,
          placeholder: 'Random seed (optional)',
          'aria-label': 'World seed',
          'data-ng-seed': '',
        });
        seedInput.addEventListener('input', () => { seedDraft = seedInput.value; });
        fields.push(element('div', { class: 'gb-ct-field' },
          element('span', { class: 'gb-field-label' }, 'World Seed'),
          seedInput));
      }

      const startLabel = ts.partyMode === 'standard' || (ts.partyMode === 'choice' && partyChoiceDraft === 'custom')
        ? labelOf(ts, 'start_game', 'Continue to Party Setup')
        : labelOf(ts, 'start_game', 'Begin Adventure');
      const startBtn = button(startLabel, () => {
        const payload = buildNewGamePayload(ts);
        activeModal = null;
        send(payload);
      }, { class: 'gb-btn-primary', 'data-title-action': 'start-new-game' });

      modalCard.replaceChildren(
        element('h2', {}, element('span', {}, ng.title || 'New Game'), closeBtn),
        element('div', { class: 'gb-body gb-ct-modal-body' },
          ...fields,
          element('div', { class: 'gb-ct-modal-actions' },
            button('Cancel', () => closeModal()),
            startBtn)),
      );
      return;
    }

    if (activeModal === 'load') {
      const saves = ts.saves ?? [];
      const saveRows = saves.map((entry) => element('div', { class: 'gb-ct-save-row' },
        element('div', { class: 'gb-ct-save-info' },
          element('strong', {}, entry.slot),
          ...(entry.areaName ? [element('span', { class: 'gb-muted' }, ` · ${entry.areaName}`)] : []),
          ...(entry.savedAt ? [element('div', { class: 'gb-muted gb-ct-save-time' }, entry.savedAt.replace('T', ' ').slice(0, 19))] : [])),
        button('Load', () => {
          activeModal = null;
          send({ action: 'load', slot: entry.slot });
        }, { class: 'gb-btn-primary', 'data-load-slot': entry.slot })));

      modalCard.replaceChildren(
        element('h2', {}, element('span', {}, labelOf(ts, 'load_game', 'Load Game')), closeBtn),
        element('div', { class: 'gb-body gb-ct-modal-body' },
          ...(saveRows.length > 0
            ? saveRows
            : [element('p', { class: 'gb-muted' }, 'No recent saves recorded for this campaign yet.')]),
          element('div', { class: 'gb-divider' }),
          element('div', { class: 'gb-ct-field' },
            element('span', { class: 'gb-field-label' }, 'Load by slot name'),
            row(loadSlotInput, button('Load', () => {
              const slot = loadSlotInput.value.trim();
              if (slot) {
                activeModal = null;
                send({ action: 'load', slot });
              }
            }, { class: 'gb-btn-primary' })))),
      );
      return;
    }

    if (activeModal === 'options') {
      modalCard.replaceChildren(
        element('h2', {}, element('span', {}, labelOf(ts, 'options', 'Options')), closeBtn),
        element('div', { class: 'gb-body gb-ct-modal-body gb-ct-options-body' }, settingsNode),
      );
      return;
    }

    if (activeModal === 'credits') {
      modalCard.replaceChildren(
        element('h2', {}, element('span', {}, labelOf(ts, 'credits', 'Credits')), closeBtn),
        element('div', { class: 'gb-body gb-ct-modal-body' },
          element('p', { class: 'gb-ct-credits' }, ts.credits ?? ''),
          element('div', { class: 'gb-ct-modal-actions' }, button('Close', () => closeModal(), { class: 'gb-btn-primary' }))),
      );
    }
  };

  const render = (view) => {
    lastView = view;
    const ts = view.titleScreen ?? {};
    const layout = ts.layout || 'center';
    node.dataset.layout = layout;

    const notes = view.notes ?? [];
    notesList.hidden = notes.length === 0;
    notesList.replaceChildren(...notes.map((n) => element('li', {}, n)));

    const backdropUrl = ts.backdrop?.url ?? '';
    if (backdropUrl !== lastBackdropUrl) {
      lastBackdropUrl = backdropUrl;
      if (backdropUrl) {
        backdropWrap.replaceChildren(...picture(ts.backdrop, '', 1920));
      } else {
        backdropWrap.replaceChildren();
      }
    }

    // Seed defaults for newly opened campaign options without wiping in-progress edits.
    for (const opt of ts.newGame?.options ?? []) {
      if (!optionDrafts.has(opt.id)) {
        optionDrafts.set(opt.id, opt.default);
      }
    }

    const sig = JSON.stringify({
      title: ts.title,
      subtitle: ts.subtitle,
      tagline: ts.tagline,
      logo: ts.logo?.url,
      layout,
      partyMode: ts.partyMode,
      labels: ts.labels,
      hide: ts.hide,
      saves: ts.saves,
      credits: Boolean(ts.credits),
      quickStarts: ts.quickStarts,
      newGame: ts.newGame,
      activeModal,
      partyChoiceDraft,
    });
    if (sig === lastSignature) {
      return;
    }
    const wasEmpty = lastSignature === '';
    lastSignature = sig;

    const heading = element('header', { class: 'gb-ct-header' },
      ...(ts.logo?.url
        ? [element('div', { class: 'gb-ct-logo' }, ...picture(ts.logo, ts.title || view.campaignName || 'Title', 520))]
        : [element('h1', { class: 'gb-ct-title' }, ts.title || view.campaignName || 'Rusty Tales')]),
      ...(ts.subtitle ? [element('p', { class: 'gb-ct-subtitle' }, ts.subtitle)] : []),
      ...(ts.tagline ? [element('p', { class: 'gb-ct-tagline' }, ts.tagline)] : []));

    const saves = ts.saves ?? [];
    const quickStarts = Array.isArray(ts.quickStarts) ? ts.quickStarts : [];
    const hasContinue = !isHidden(ts, 'continue') && saves.length > 0;
    const hasQuickStartPrimary = quickStarts.some((qs) => Boolean(qs.primary));
    const actions = [];

    if (hasContinue) {
      const latest = saves[0];
      actions.push(button(
        labelOf(ts, 'continue', 'Continue'),
        () => send({ action: 'load', slot: latest.slot }),
        {
          class: 'gb-ct-btn gb-btn-primary',
          title: latest.areaName ? `Resume "${latest.slot}" (${latest.areaName})` : `Resume "${latest.slot}"`,
          'data-title-action': 'continue',
        },
      ));
    }

    for (const qs of quickStarts) {
      const isPrimary = Boolean(qs.primary) && !hasContinue;
      actions.push(button(
        qs.label,
        () => send(buildNewGamePayload(ts, qs.options ?? {}, qs.partyMode ?? null)),
        {
          class: isPrimary ? 'gb-ct-btn gb-btn-primary' : 'gb-ct-btn',
          ...(qs.description ? { title: qs.description } : {}),
          'data-title-action': `quick-start:${qs.id}`,
          'data-quick-start-id': qs.id,
        },
      ));
    }

    if (!isHidden(ts, 'new_game')) {
      actions.push(button(
        labelOf(ts, 'new_game', 'New Game'),
        () => {
          if (needsNewGamePanel(ts)) {
            openModal('new-game', 'new-game');
          } else {
            send(buildNewGamePayload(ts));
          }
        },
        {
          class: !hasContinue && !hasQuickStartPrimary ? 'gb-ct-btn gb-btn-primary' : 'gb-ct-btn',
          'data-title-action': 'new-game',
        },
      ));
    }

    if (!isHidden(ts, 'load_game')) {
      actions.push(button(
        labelOf(ts, 'load_game', 'Load Game'),
        () => openModal('load', 'load-game'),
        { class: 'gb-ct-btn', 'data-title-action': 'load-game' },
      ));
    }

    if (!isHidden(ts, 'options')) {
      actions.push(button(
        labelOf(ts, 'options', 'Options'),
        () => openModal('options', 'options'),
        { class: 'gb-ct-btn', 'data-title-action': 'options' },
      ));
    }

    if (!isHidden(ts, 'credits') && ts.credits) {
      actions.push(button(
        labelOf(ts, 'credits', 'Credits'),
        () => openModal('credits', 'credits'),
        { class: 'gb-ct-btn', 'data-title-action': 'credits' },
      ));
    }

    if (!isHidden(ts, 'back')) {
      actions.push(button(
        labelOf(ts, 'back', 'Switch Campaign'),
        () => send({ action: 'quit' }),
        { class: 'gb-ct-btn gb-ct-btn-muted', 'data-title-action': 'back' },
      ));
    }

    const menuNav = element('nav', { class: 'gb-ct-menu', 'aria-label': 'Main Menu' }, ...actions);
    stage.replaceChildren(heading, menuNav);
    renderModal(view, ts);

    if (activeModal === null && (wasEmpty || !node.contains(document.activeElement))) {
      focusMenuButton();
    }
  };

  const reset = () => {
    activeModal = null;
    lastTriggerAction = null;
    lastSignature = '';
    optionDrafts.clear();
    seedDraft = '';
    partyChoiceDraft = 'default';
    modalBackdrop.hidden = true;
    modalCard.replaceChildren();
  };

  const handleKeyDown = (ev) => {
    if (activeModal !== null) {
      if (ev.code === 'Escape') {
        ev.preventDefault();
        closeModal();
        return true;
      }
      const focusables = modalFocusables();
      if (focusables.length === 0) {
        return false;
      }
      if (ev.code === 'Tab') {
        ev.preventDefault();
        const idx = focusables.indexOf(document.activeElement);
        const dir = ev.shiftKey ? -1 : 1;
        const next = idx < 0
          ? (dir > 0 ? 0 : focusables.length - 1)
          : (idx + dir + focusables.length) % focusables.length;
        focusables[next].focus();
        return true;
      }
      const activeTag = document.activeElement?.tagName;
      const activeType = document.activeElement?.type;
      const nativeArrows = activeTag === 'SELECT' || activeTag === 'TEXTAREA' || (activeTag === 'INPUT' && activeType === 'range');
      if (!nativeArrows && (ev.code === 'ArrowDown' || ev.code === 'ArrowUp')) {
        ev.preventDefault();
        const idx = focusables.indexOf(document.activeElement);
        const next = idx < 0
          ? 0
          : (idx + (ev.code === 'ArrowDown' ? 1 : -1) + focusables.length) % focusables.length;
        focusables[next].focus();
        return true;
      }
      return false;
    }

    const buttons = [...stage.querySelectorAll('.gb-ct-btn')];
    if (buttons.length === 0) {
      return false;
    }
    if (ev.code === 'ArrowDown' || ev.code === 'ArrowUp' || ev.code === 'KeyS' || ev.code === 'KeyW') {
      ev.preventDefault();
      const idx = buttons.indexOf(document.activeElement);
      const step = (ev.code === 'ArrowDown' || ev.code === 'KeyS') ? 1 : -1;
      const next = idx < 0
        ? 0
        : (idx + step + buttons.length) % buttons.length;
      buttons[next].focus();
      return true;
    }
    if ((ev.code === 'Enter' || ev.code === 'Space') && !buttons.includes(document.activeElement)) {
      ev.preventDefault();
      const primary = buttons.find((b) => b.classList.contains('gb-btn-primary')) ?? buttons[0];
      primary?.click();
      return true;
    }
    return false;
  };

  return { node, render, reset, handleKeyDown, isModalOpen: () => activeModal !== null };
}
