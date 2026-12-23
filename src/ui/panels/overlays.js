import { element, button, row, fill, selectBox, currencyName, formatBalances, trackText, picture } from '../dom.js';
import { renderSpells, renderMemorised } from './members.js';
import { invitation } from '../table.js';
import { createModulePanels } from './modulePanels.js';
import { renderContinuousRadarSvg } from './map.js';
import { resolveControls, formatKeyCode } from '../controlsRegistry.js';
import {
  createItemFilterBar,
  filterAndSortEntries,
  renderItemComparison,
  itemKind,
  itemWeight,
} from './itemControls.js';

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
  const verboseJournal = element('input', { type: 'checkbox', 'aria-label': 'Show diagnostic log in Journal' });
  verboseJournal.addEventListener('change', () => send({ action: 'verbose-journal', verbose: verboseJournal.checked }));
  const movementPick = selectBox({ 'aria-label': 'Continuous movement mode' });
  fill(movementPick, [
    { id: '', name: '(campaign default)' },
    { id: 'free', name: 'Free Movement (smooth)' },
    { id: 'step', name: 'Step-Based Movement (discrete stride)' },
  ]);
  movementPick.addEventListener('change', () => send({ action: 'movement-mode', mode: movementPick.value || null }));
  const movementHint = element('small', { class: 'gb-opt-desc' }, '');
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
  const moduleOptionsBody = element('div', { class: 'gb-mod-options' });
  const moduleOptionControls = new Map();
  let moduleOptionsSignature = '';

  const rebuildModuleOptions = (items) => {
    moduleOptionControls.clear();
    if (!items.length) {
      moduleOptionsBody.replaceChildren(
        element('p', { class: 'gb-muted gb-opt-empty' }, 'No module-specific options are declared by the active modules.'),
      );
      return;
    }

    const groups = new Map();
    for (const item of items) {
      const groupKey = item.moduleId || 'module';
      if (!groups.has(groupKey)) {
        groups.set(groupKey, { title: item.moduleTitle || groupKey, items: [] });
      }
      groups.get(groupKey).items.push(item);
    }

    const sections = [];
    for (const group of groups.values()) {
      const rows = [];
      for (const item of group.items) {
        const key = item.qualifiedId;
        if (item.kind === 'toggle') {
          const input = element('input', { type: 'checkbox', 'aria-label': item.label });
          input.checked = Boolean(item.value);
          input.addEventListener('change', () => send({ action: 'module-option', id: key, value: input.checked }));
          moduleOptionControls.set(key, { kind: 'toggle', input });
          rows.push(element('div', { class: 'gb-opt-row' },
            element('label', { class: 'gb-opt-toggle' }, input, element('span', {}, item.label)),
            ...(item.description ? [element('small', { class: 'gb-opt-desc' }, item.description)] : [])));
        } else if (item.kind === 'select') {
          const box = selectBox({ 'aria-label': item.label });
          fill(box, (item.choices ?? []).map((c) => ({ id: c.value, name: c.label })));
          box.value = String(item.value ?? item.default ?? '');
          box.addEventListener('change', () => send({ action: 'module-option', id: key, value: box.value }));
          moduleOptionControls.set(key, { kind: 'select', input: box });
          rows.push(element('div', { class: 'gb-opt-row' },
            element('label', { class: 'gb-slider-field gb-slider-select' },
              element('span', { class: 'gb-slider-label' }, item.label),
              box),
            ...(item.description ? [element('small', { class: 'gb-opt-desc' }, item.description)] : [])));
        } else if (item.kind === 'range') {
          const min = item.min ?? 0;
          const max = item.max ?? 100;
          const step = item.step ?? ((max - min) >= 10 ? 1 : 0.1);
          const input = element('input', {
            type: 'range',
            min: String(min),
            max: String(max),
            step: String(step),
            value: String(item.value ?? item.default ?? min),
            'aria-label': item.label,
          });
          const shown = element('output', { class: 'gb-slider-value' }, String(item.value ?? item.default ?? min));
          input.addEventListener('input', () => {
            shown.textContent = String(Number(input.value));
          });
          input.addEventListener('change', () => send({ action: 'module-option', id: key, value: Number(input.value) }));
          moduleOptionControls.set(key, { kind: 'range', input, shown });
          rows.push(element('div', { class: 'gb-opt-row' },
            element('label', { class: 'gb-slider-field' },
              element('span', { class: 'gb-slider-label' }, item.label),
              input,
              shown),
            ...(item.description ? [element('small', { class: 'gb-opt-desc' }, item.description)] : [])));
        }
      }

      sections.push(element('div', { class: 'gb-mod-opt-group' },
        element('h4', { class: 'gb-opt-heading' }, group.title),
        ...rows));
    }

    moduleOptionsBody.replaceChildren(...sections);
  };

  /** Keeps the menu's inputs in step with the projection; called on every screen, as the title screen shows them too. */
  const syncSettings = (view) => {
    if (layoutSliders.size === 0 && view.layoutParts?.length) {
      buildLayoutSliders(view.layoutParts);
    }

    if (document.activeElement !== verboseJournal) {
      verboseJournal.checked = Boolean(view.verboseJournal);
    }

    if (document.activeElement !== movementPick) {
      movementPick.value = view.movementModePicked ?? '';
    }

    const activeMode = view.movementMode === 'step' ? 'Step-Based' : 'Free';
    const stride = typeof view.stepStride === 'number' ? view.stepStride : 2;
    const turnDeg = typeof view.turnStepDegrees === 'number' ? view.turnStepDegrees : 22.5;
    movementHint.textContent = `Active: ${activeMode} (Step stride ${stride}m · Turn snap ${turnDeg}° in continuous 3D areas). Console: movement free|step|toggle`;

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

    const modOpts = Array.isArray(view.moduleOptions) ? view.moduleOptions : [];
    const sig = JSON.stringify(modOpts.map((o) => [o.qualifiedId, o.kind, o.label, o.description ?? '', o.min ?? null, o.max ?? null, o.step ?? null, o.choices ?? null]));
    if (sig !== moduleOptionsSignature) {
      moduleOptionsSignature = sig;
      rebuildModuleOptions(modOpts);
    } else {
      for (const item of modOpts) {
        const ctrl = moduleOptionControls.get(item.qualifiedId);
        if (!ctrl || document.activeElement === ctrl.input) {
          continue;
        }
        if (ctrl.kind === 'toggle') {
          ctrl.input.checked = Boolean(item.value);
        } else if (ctrl.kind === 'select') {
          ctrl.input.value = String(item.value ?? item.default ?? '');
        } else if (ctrl.kind === 'range') {
          ctrl.input.value = String(item.value ?? item.default ?? 0);
          ctrl.shown.textContent = String(Number(ctrl.input.value));
        }
      }
    }

    if (modulesTabBadge) {
      modulesTabBadge.textContent = modOpts.length > 0 ? ` (${modOpts.length})` : '';
    }

    syncControlsUi(view);
  };

  // Interactive Controls binding menu: shows mode-appropriate standard controls plus
  // module `controls.extra` (minus `controls.hide`), with click-to-rebind and conflict handling.
  const keybindList = element('div', { class: 'gb-keybind-list' });
  const keybindStatus = element('div', { class: 'gb-keybind-status', 'aria-live': 'polite' }, '');
  const keybindResetAll = button('Reset All Defaults', () => {
    stopKeyCapture();
    keybindStatus.textContent = 'Restored default controls.';
    send({ action: 'reset-keybinds' });
  }, { class: 'gb-btn-sm' });
  const keybindFootnote = element('small', { class: 'gb-opt-desc' }, '');
  let latestControlsView = null;
  let controlsSignature = '';
  let capturingControlId = null;

  const stopKeyCapture = () => {
    if (capturingControlId === null) {
      return;
    }
    capturingControlId = null;
    window.removeEventListener('keydown', onCaptureKeyDown, true);
    if (latestControlsView) {
      controlsSignature = '';
      syncControlsUi(latestControlsView);
    }
  };

  const onCaptureKeyDown = (ev) => {
    if (capturingControlId === null) {
      return;
    }
    ev.preventDefault();
    ev.stopImmediatePropagation();
    const targetId = capturingControlId;
    if (ev.code === 'Escape') {
      keybindStatus.textContent = 'Rebind cancelled.';
      stopKeyCapture();
      return;
    }
    if (ev.code === 'Backspace' || ev.code === 'Delete') {
      keybindStatus.textContent = 'Control unbound.';
      stopKeyCapture();
      send({ action: 'set-keybind', id: targetId, code: '' });
      return;
    }
    const newCode = ev.code;
    if (!newCode) {
      return;
    }
    const visible = latestControlsView ? resolveControls(latestControlsView) : [];
    const target = visible.find((item) => item.id === targetId);
    const conflict = visible.find((item) => item.id !== targetId && item.code === newCode);
    stopKeyCapture();
    if (conflict) {
      send({ action: 'set-keybind', id: conflict.id, code: '' });
      keybindStatus.textContent = `Bound ${target?.label ?? targetId} to ${formatKeyCode(newCode)} (unbound ${conflict.label}).`;
    } else {
      keybindStatus.textContent = `Bound ${target?.label ?? targetId} to ${formatKeyCode(newCode)}.`;
    }
    send({ action: 'set-keybind', id: targetId, code: newCode });
  };

  const startKeyCapture = (controlId, label) => {
    if (capturingControlId === controlId) {
      stopKeyCapture();
      return;
    }
    stopKeyCapture();
    capturingControlId = controlId;
    keybindStatus.textContent = `Press a key for "${label}" (Esc cancels, Backspace unbinds)…`;
    window.addEventListener('keydown', onCaptureKeyDown, true);
    if (latestControlsView) {
      controlsSignature = '';
      syncControlsUi(latestControlsView);
    }
  };

  const syncControlsUi = (view) => {
    latestControlsView = view;
    const items = resolveControls(view);
    const isFps = Boolean(view?.position?.continuous && view?.camera?.controls === 'fps');
    const sig = JSON.stringify([
      isFps,
      capturingControlId,
      items.map((item) => [item.id, item.category, item.label, item.code, item.isCustom, item.description ?? '']),
    ]);
    if (sig === controlsSignature) {
      return;
    }
    controlsSignature = sig;

    const groups = new Map();
    for (const item of items) {
      const cat = item.category || 'Controls';
      if (!groups.has(cat)) {
        groups.set(cat, []);
      }
      groups.get(cat).push(item);
    }

    const sections = [];
    for (const [category, list] of groups.entries()) {
      const rows = list.map((item) => {
        const capturing = capturingControlId === item.id;
        const badgeText = capturing
          ? 'Press key…'
          : item.code
            ? (item.altKey && !item.isCustom ? `${formatKeyCode(item.code)} / ${formatKeyCode(item.altKey)}` : formatKeyCode(item.code))
            : 'Unbound';
        const bindBtn = button(badgeText, () => startKeyCapture(item.id, item.label), {
          class: `gb-keybind-btn${capturing ? ' gb-keybind-capturing' : ''}${!capturing && !item.code ? ' gb-keybind-unbound' : ''}`,
          'data-control-id': item.id,
          'data-focus-key': `controls:bind:${item.id}`,
          'aria-label': `Rebind ${item.label} (current: ${formatKeyCode(item.code)})`,
        });
        const resetBtn = item.isCustom
          ? button('↺', () => {
            stopKeyCapture();
            keybindStatus.textContent = `Reset ${item.label} to default.`;
            send({ action: 'reset-keybinds', id: item.id });
          }, {
            class: 'gb-keybind-reset',
            title: `Reset to ${formatKeyCode(item.defaultKey)}`,
            'aria-label': `Reset ${item.label} to default`,
          })
          : element('span', {});
        const meta = element('div', { class: 'gb-keybind-meta' },
          element('span', { class: 'gb-keybind-label' }, item.label),
          ...(item.description ? [element('span', { class: 'gb-keybind-desc' }, item.description)] : []));
        return element('div', { class: 'gb-keybind-row', 'data-control-row': item.id }, meta, bindBtn, resetBtn);
      });
      sections.push(
        element('div', { class: 'gb-keybind-group' },
          element('h4', { class: 'gb-opt-heading' }, category),
          ...rows),
      );
    }

    if (sections.length === 0) {
      keybindList.replaceChildren(element('p', { class: 'gb-opt-desc gb-opt-empty' }, 'No rebindable controls are configured for this campaign.'));
    } else {
      keybindList.replaceChildren(...sections);
    }

    const hasCustom = Object.keys(view?.controls?.bindings ?? {}).length > 0;
    keybindResetAll.disabled = !hasCustom;
    keybindFootnote.textContent = isFps
      ? 'Also: Left Click primary action · 1–9 weapon hotbar · Esc unlock mouselook / close menu.'
      : 'Also: 1–9 choices & hotbar · F1–F6 select party member · Esc close menu.';
  };

  // The Engine's video options: a player's choice wins over what the campaign asks for, and
  // "Game default" returns to the campaign's value. It talks to the product host itself.
  let disposed = false;
  let disposeVideoOptions = null;
  let modulePanelShowing = false;
  let modulePanelPauses = false;
  let modulePanelFullscreen = false;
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
  // Reorganized into clean top tabs (Game, Video, Audio, Controls, Modules) for compact navigation.
  const modulesTabBadge = element('span', { class: 'gb-opt-badge' }, '');
  const gameTabPanel = element('div', { class: 'gb-opt-panel', role: 'tabpanel', 'data-opt-tab': 'game' },
    element('h4', { class: 'gb-opt-heading' }, 'Journal'),
    element('div', { class: 'gb-opt-row' },
      element('label', { class: 'gb-opt-toggle' }, verboseJournal, element('span', {}, 'Show diagnostic log in Journal')),
      element('small', { class: 'gb-opt-desc' }, 'Includes continuous movement poses, periodic calendar ticks, and internal state mutations.')),
    element('h4', { class: 'gb-opt-heading' }, 'Appearance & Layout'),
    element('div', { class: 'gb-slider-grid' },
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Interface scale'), uiScale, uiScaleShown),
      element('label', { class: 'gb-slider-field gb-slider-select' }, element('span', { class: 'gb-slider-label' }, 'Skin'), skinPick)),
    layoutRows,
    row(layoutReset));

  const videoTabPanel = element('div', { class: 'gb-opt-panel', role: 'tabpanel', 'data-opt-tab': 'video', hidden: true },
    video);

  const audioTabPanel = element('div', { class: 'gb-opt-panel', role: 'tabpanel', 'data-opt-tab': 'audio', hidden: true },
    element('div', { class: 'gb-slider-grid' },
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Music'), musicVolume.input, musicVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Sound'), soundVolume.input, soundVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'Ambient'), ambientVolume.input, ambientVolume.shown),
      element('label', { class: 'gb-slider-field' }, element('span', { class: 'gb-slider-label' }, 'UI'), uiVolume.input, uiVolume.shown)));

  const controlsTabPanel = element('div', { class: 'gb-opt-panel', role: 'tabpanel', 'data-opt-tab': 'controls', hidden: true },
    element('h4', { class: 'gb-opt-heading' }, 'Continuous 3D Movement'),
    element('div', { class: 'gb-opt-row' },
      element('label', { class: 'gb-slider-field gb-slider-select' }, element('span', { class: 'gb-slider-label' }, 'Movement mode'), movementPick),
      movementHint),
    element('div', { class: 'gb-keybind-footer' },
      keybindStatus,
      keybindResetAll),
    keybindList,
    keybindFootnote);

  const modulesTabPanel = element('div', { class: 'gb-opt-panel', role: 'tabpanel', 'data-opt-tab': 'modules', hidden: true },
    moduleOptionsBody);

  const optTabs = [
    { id: 'game', label: 'Game', panel: gameTabPanel },
    { id: 'video', label: 'Video', panel: videoTabPanel },
    { id: 'audio', label: 'Audio', panel: audioTabPanel },
    { id: 'controls', label: 'Controls', panel: controlsTabPanel },
    { id: 'modules', label: 'Modules', badge: modulesTabBadge, panel: modulesTabPanel },
  ];
  let activeOptTab = 'game';
  const optTabButtons = [];
  const selectOptTab = (id) => {
    if (id !== 'controls') {
      stopKeyCapture();
    }
    activeOptTab = id;
    for (const tab of optTabs) {
      const selected = tab.id === id;
      tab.panel.hidden = !selected;
    }
    for (const btn of optTabButtons) {
      const selected = btn.dataset.optTab === id;
      btn.setAttribute('aria-selected', selected ? 'true' : 'false');
      btn.tabIndex = selected ? 0 : -1;
      btn.classList.toggle('gb-opt-tab-active', selected);
    }
  };
  const optTabBar = element('div', { class: 'gb-opt-tabs', role: 'tablist', 'aria-label': 'Options categories' });
  optTabs.forEach((tab, index) => {
    const btn = element('button', {
      type: 'button',
      role: 'tab',
      class: `gb-opt-tab${tab.id === activeOptTab ? ' gb-opt-tab-active' : ''}`,
      'aria-selected': tab.id === activeOptTab ? 'true' : 'false',
      tabindex: tab.id === activeOptTab ? '0' : '-1',
      'data-opt-tab': tab.id,
      'data-focus-key': `options:tab:${tab.id}`,
    }, tab.label, ...(tab.badge ? [tab.badge] : []));
    btn.addEventListener('click', () => selectOptTab(tab.id));
    btn.addEventListener('keydown', (ev) => {
      let nextIdx = -1;
      if (ev.key === 'ArrowRight') nextIdx = (index + 1) % optTabs.length;
      else if (ev.key === 'ArrowLeft') nextIdx = (index - 1 + optTabs.length) % optTabs.length;
      else if (ev.key === 'Home') nextIdx = 0;
      else if (ev.key === 'End') nextIdx = optTabs.length - 1;
      if (nextIdx >= 0) {
        ev.preventDefault();
        selectOptTab(optTabs[nextIdx].id);
        optTabButtons[nextIdx].focus();
      }
    });
    optTabButtons.push(btn);
    optTabBar.append(btn);
  });

  const settings = element('div', { class: 'gb-settings' },
    optTabBar,
    gameTabPanel,
    videoTabPanel,
    audioTabPanel,
    controlsTabPanel,
    modulesTabPanel);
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
  const leaveRow = element('div', { class: 'gb-row' });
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
    leaveRow);
  let lastHasTitleScreen = null;
  const syncLeaveButtons = (view) => {
    const hasTs = Boolean(view?.hasTitleScreen);
    if (hasTs === lastHasTitleScreen) {
      return;
    }
    lastHasTitleScreen = hasTs;
    leaveRow.replaceChildren(
      ...(hasTs ? [button('Campaign title', () => send({ action: 'campaign-title' }))] : []),
      button(hasTs ? 'All campaigns' : 'Quit to title', () => send({ action: 'quit' })),
    );
  };

  const frame = (heading, detail, ...body) => {
    const close = button('✕', () => ui.close(), { class: 'gb-close', 'aria-label': 'Close', 'data-focus-key': 'overlay:close' });
    return [
      element('h2', {}, element('span', {}, heading), element('small', {}, detail ?? '', ' ', close)),
      element('div', { class: 'gb-body' }, ...body),
    ];
  };

  const menuRail = element('div', { class: 'gb-menu-rail' }, saving, together);
  const menuColumns = element('div', { class: 'gb-menu-layout' });
  const menu = frame('Game & Options', '', menuColumns);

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
              ...renderFieldSpells(play, who, index, party, !(view.busy || view.ended)),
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

  let lastShopView = null;
  let lastShopOpen = null;
  let shopSelectedKey = null; // 'stock:<number>' | 'carried:<number>'
  let shopCompareMember = 0;
  const shopCompareHost = element('div', { class: 'gb-shop-compare-host' });
  const shopMemberSelect = selectBox({
    class: 'gb-filter-select',
    'aria-label': 'Compare against party member',
    'data-focus-key': 'shop:compare-member',
  });
  shopMemberSelect.addEventListener('change', () => {
    shopCompareMember = Number(shopMemberSelect.value) || 0;
    if (lastShopView) {
      render(lastShopView, lastShopOpen);
    }
  });
  const shopFilterBar = createItemFilterBar({
    prefix: 'shop',
    showMaxWeight: true,
    showMaxPrice: true,
    onChange: () => {
      if (lastShopView) {
        render(lastShopView, lastShopOpen);
      }
    },
  });

  node.addEventListener('keydown', (event) => {
    if (node.dataset.showing === 'shop'
      && event.key === '/'
      && document.activeElement !== shopFilterBar.searchInput
      && document.activeElement?.tagName !== 'INPUT') {
      event.preventDefault();
      shopFilterBar.searchInput.focus();
    }
  });

  const shop = (view) => {
    lastShopView = view;
    const shopSlice = view.slices.shop;
    const allStock = Array.isArray(shopSlice.stock) ? shopSlice.stock : [];
    const allCarried = Array.isArray(shopSlice.carried) ? shopSlice.carried : [];
    const party = Array.isArray(view.party) ? view.party : [];
    if (shopCompareMember >= party.length) {
      shopCompareMember = 0;
    }
    if (party.length > 1) {
      fill(shopMemberSelect, party.map((who, idx) => ({ id: String(idx), name: `Compare: ${who.name}` })));
      shopMemberSelect.value = String(shopCompareMember);
    }
    const compareMember = party[shopCompareMember] ?? null;

    shopFilterBar.syncKinds([...allStock, ...allCarried]);
    const filteredStock = filterAndSortEntries(allStock, shopFilterBar.state);
    const filteredCarried = filterAndSortEntries(allCarried, shopFilterBar.state);
    shopFilterBar.setSummary(filteredStock.length + filteredCarried.length, allStock.length + allCarried.length);

    const offerKey = (offer, bucket) => {
      const itemIdentity = offer.id ?? offer.item ?? offer.name ?? '';
      if (bucket === 'carried') {
        if (offer.place) {
          return `carried:${offer.place}:${itemIdentity}`;
        }
        return `carried:${offer.holder ?? ''}:${itemIdentity}:${offer.number}`;
      }
      if (offer.offer) {
        return `stock:${offer.offer}:${itemIdentity}`;
      }
      return `stock:${itemIdentity}:${offer.number}`;
    };

    let selectedOffer = null;
    let selectedContext = null;
    if (shopSelectedKey) {
      const stockMatch = allStock.find((o) => offerKey(o, 'stock') === shopSelectedKey) ?? null;
      const carriedMatch = stockMatch ? null : (allCarried.find((o) => offerKey(o, 'carried') === shopSelectedKey) ?? null);
      if (stockMatch) {
        selectedOffer = stockMatch;
        selectedContext = 'For sale';
      } else if (carriedMatch) {
        selectedOffer = carriedMatch;
        selectedContext = 'Carried';
      } else {
        shopSelectedKey = null;
      }
    }

    const updateShopCompare = () => {
      shopCompareHost.replaceChildren(
        renderItemComparison(selectedOffer, compareMember, {
          contextLabel: selectedContext,
        }),
      );
    };
    updateShopCompare();

    const offers = (list, verb, bucket) => {
      if (list.length === 0) {
        return element('p', { class: 'gb-muted' }, bucket === 'stock' ? 'No matching items for sale.' : 'No matching carried items.');
      }
      const rows = list.map((offer) => {
        const key = offerKey(offer, bucket);
        const selectThis = () => {
          shopSelectedKey = key;
          selectedOffer = offer;
          selectedContext = bucket === 'carried' ? 'Carried' : 'For sale';
          updateShopCompare();
          for (const tr of node.querySelectorAll('tr.gb-shop-row-selected')) {
            tr.classList.remove('gb-shop-row-selected');
          }
          const activeRow = [...node.querySelectorAll('tr[data-shop-key]')]
            .find((tr) => tr.getAttribute('data-shop-key') === key);
          activeRow?.classList.add('gb-shop-row-selected');
        };
        const meta = [
          itemKind(offer) || null,
          itemWeight(offer) > 0 ? `${itemWeight(offer)} wt` : null,
          offer.holder ? offer.holder : null,
          offer.remaining === null || offer.remaining === undefined ? null : `${offer.remaining} left`,
          verb === 'Sell' && offer.sellable === false && offer.refusalReason ? `unavailable: ${offer.refusalReason}` : null,
        ].filter(Boolean).join(' · ');
        const labelBtn = element('button', {
          type: 'button',
          class: 'gb-shop-item-btn',
          'data-focus-key': `shop:item:${key}`,
          'data-offer-number': String(offer.number),
          'aria-label': `Inspect ${offer.name} (${offer.price} ${currencyName(offer.currency)})`,
        },
        element('span', { class: 'gb-shop-item-name' }, `${offer.number}. ${offer.name}`),
        ...(meta ? [element('small', { class: 'gb-muted gb-shop-item-meta' }, ` ${meta}`)] : []));
        labelBtn.addEventListener('click', selectThis);
        labelBtn.addEventListener('focus', selectThis);

        const actions = [];
        const actBtn = button(verb, play(`${verb.toLowerCase()} ${offer.number}`), {
          'data-focus-key': `shop:${verb.toLowerCase()}:${key}`,
        });
        const rejected = verb === 'Sell' && offer.sellable === false;
        actBtn.disabled = (verb === 'Buy' && offer.remaining === 0) || rejected;
        if (rejected && offer.refusalReason) {
          actBtn.title = offer.refusalReason;
        }
        actions.push(actBtn);
        if (verb === 'Sell' && shopSlice.canIdentify && offer.identified === false) {
          actions.push(button('Identify', play(`identify ${offer.number}`), { 'data-focus-key': `shop:identify:${key}` }));
        }
        if (verb === 'Sell' && shopSlice.canUncurse && offer.cursed === true) {
          actions.push(button('Uncurse', play(`uncurse ${offer.number}`), { 'data-focus-key': `shop:uncurse:${key}` }));
        }
        return {
          key,
          selected: shopSelectedKey === key,
          cells: [
            labelBtn,
            { text: `${offer.price} ${currencyName(offer.currency)}`, number: true },
            { node: actions.length === 1 ? actions[0] : row(...actions) },
          ],
        };
      });
      return element('table', { class: 'gb-shop-table', 'data-shop-list': bucket }, ...rows.map((entry) => {
        const tr = element('tr', {
          class: entry.selected ? 'gb-shop-row-selected' : '',
          'data-shop-key': entry.key,
        }, ...entry.cells.map((cell) => {
          if (cell?.node) return element('td', { class: 'gb-act' }, cell.node);
          if (isDomNode(cell)) return element('td', {}, cell);
          return cell?.number ? element('td', { class: 'gb-num' }, cell.text) : element('td', {}, String(cell));
        }));
        return tr;
      }));
    };

    return frame(shopSlice.text, `Party: ${formatBalances(shopSlice.balances)}`,
      ...(shopSlice.buyingMaxValue === null || shopSlice.buyingMaxValue === undefined ? [] : [element('p', {}, `Buys goods worth at most ${shopSlice.buyingMaxValue} ${currencyName(shopSlice.buyingCurrency)} each.`)]),
      element('div', { class: 'gb-shop-toolbar' },
        shopFilterBar.node,
        ...(party.length > 1 ? [shopMemberSelect] : [])),
      shopCompareHost,
      element('div', { class: 'gb-columns' },
        element('div', {}, element('h3', {}, `For sale (${filteredStock.length})`), offers(filteredStock, 'Buy', 'stock')),
        element('div', {}, element('h3', {}, `Carried (${filteredCarried.length})`), offers(filteredCarried, 'Sell', 'carried'))),
      row(button('Leave shop', play('leave'), { 'data-focus-key': 'shop:leave' })));
  };

  const temple = (view) => frame('Temple', '',
    element('p', {}, view.slices.temple.text),
    ...view.slices.temple.services.map((service) => element('div', {},
      element('h3', {}, service.label),
      row(...service.prices.map((price, index) => button(`${view.party[index]?.name ?? index + 1}: ${price} ${currencyName(service.currency)}`,
        play(`serve ${service.number} ${index + 1}`), { 'data-focus-key': `temple:${service.number}:${index}` }))))),
    row(button('Leave temple', play('leave'))));

  const training = (view) => frame('Trainer', '',
    element('p', {}, view.slices.training),
    row(...(view.party ?? []).map((who, index) => button(`Train ${who.name}`, play(`train ${index + 1}`), { 'data-focus-key': `training:${index}` }))),
    ...(view.slices.reclassClasses?.length ? [
      element('h3', {}, 'Change class'),
      ...(view.party ?? []).map((who, index) => row(
        element('span', {}, `${who.name}:`),
        ...view.slices.reclassClasses.map((cls) => button(cls.name, play(`reclass ${index + 1} ${cls.id}`), { 'data-focus-key': `reclass:${index}:${cls.id}` })))),
    ] : []),
    row(button('Leave trainer', play('leave'))));

  const tavern = (view) => frame('Tavern', '',
    element('p', {}, view.slices.tavern.text),
    element('div', { class: 'gb-columns' },
      element('div', {},
        element('h3', {}, 'Active party'),
        ...(view.slices.tavern.party?.length
          ? view.slices.tavern.party.map((entry, index) => row(
            element('span', {}, `${index + 1}. ${entry}`),
            button('Remove', play(`remove ${index + 1}`), { 'data-focus-key': `tavern:remove:${index}` })))
          : [element('p', {}, 'Party is empty.')])),
      element('div', {},
        element('h3', {}, 'Waiting roster'),
        ...(view.slices.tavern.roster?.length
          ? view.slices.tavern.roster.map((entry, index) => row(
            element('span', {}, `${index + 1}. ${entry}`),
            button('Add', play(`add ${index + 1}`), { 'data-focus-key': `tavern:add:${index}` })))
          : [element('p', {}, 'No adventurers waiting.')]))),
    ...(view.slices.tavern.stranded?.length
      ? [element('h3', {}, 'Stranded in dungeon'), element('p', {}, view.slices.tavern.stranded.join('; '))]
      : []),
    row(
      button('Pool gold', play('pool'), { 'data-focus-key': 'tavern:pool' }),
      button('Divvy gold', play('divvy'), { 'data-focus-key': 'tavern:divvy' }),
      button('Leave tavern', play('leave'), { 'data-focus-key': 'tavern:leave' })));

  const vault = (view) => {
    const v = view.slices.vault;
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

  // One window for each of modulePanels.js's builtinPlaces.
  const places = { shop, temple, training, tavern, vault };

  const mapDrawer = (view) => {
    const cm = view.continuousMap;
    const title = cm?.name ?? view.position?.name ?? 'Map';
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'gb-map-svg gb-map-drawer-svg');
    svg.setAttribute('role', 'img');
    svg.setAttribute('aria-label', `${title} Map`);
    svg.setAttribute('preserveAspectRatio', 'xMidYMid meet');
    if (cm) {
      renderContinuousRadarSvg(svg, cm, view.slices?.automap ?? null, null, null, { mode: 'overview' });
    }
    const party = cm?.party;
    const coordText = party
      ? `Position (${Math.round(party.x)}, ${Math.round(party.y)}) · Heading ${Math.round(party.yaw)}°`
      : '';
    const landmarks = Array.isArray(cm?.landmarks) ? cm.landmarks : [];
    const actors = Array.isArray(cm?.actors) ? cm.actors : [];
    return frame(
      `${title} — Map`,
      coordText,
      element('div', { class: 'gb-map-drawer-wrap' }, svg),
      ...(landmarks.length > 0
        ? [
          element('h3', {}, 'Landmarks & Exits'),
          table(landmarks.map((lm) => [lm.name ?? lm.id, lm.kind ?? 'landmark', `[${Math.round(lm.x)}, ${Math.round(lm.y)}]`])),
        ]
        : []),
      ...(actors.length > 0
        ? [
          element('h3', {}, 'Nearby Actors'),
          table(actors.map((a) => [a.name ?? a.id, a.disposition ?? 'neutral', `[${Math.round(a.x)}, ${Math.round(a.y)}]`])),
        ]
        : []),
    );
  };

  let craftMemberIndex = 0;
  const craft = (view, open) => {
    const recipes = (view.recipes ?? []).filter((recipe) => recipe.available);
    const party = view.party ?? [];
    if (craftMemberIndex >= party.length) {
      craftMemberIndex = 0;
    }

    const busy = Boolean(view.busy || view.ended);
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
    if (open?.kind !== 'menu') {
      stopKeyCapture();
    }
    const anyPlayerPanel = modules.playerPanel(view);
    syncSettings(view);
    syncLeaveButtons(view);
    if (open?.kind === 'menu') {
      modulePanelShowing = false;
      modulePanelPauses = false;
      modulePanelFullscreen = false;
      node.classList.remove('gb-overlay-fullscreen');
      // The menu is the same nodes every time; leave it in place so its controls keep their state.
      // A pending live combat is a save boundary too. Keep the menu usable
      // over the fight so saving never requires resolving a player's choice.
      // Only the host saves a game played together.
      saving.hidden = (view.screen !== 'play' && view.screen !== 'combat') || Boolean(view.table && view.you !== 1);
      syncTogether(view);
      if (node.dataset.showing !== 'menu') {
        node.dataset.showing = 'menu';
        // The title screen borrows the settings; take them back.
        menuColumns.replaceChildren(menuRail, settings);
        node.replaceChildren(...menu);
      }

      node.hidden = false;
      return;
    }

    const playerPanel = view.screen === 'play' && !open ? anyPlayerPanel : null;
    const automaticPanel = view.screen === 'play' && !open ? modules.automaticPanel(view) : null;
    const place = view.screen === 'play' ? places[view.openPlace] : null;
    const showing = open?.kind === 'member' && view.screen === 'play'
      ? `member:${open.index}`
      : open?.kind === 'craft' && view.screen === 'play'
        ? 'craft'
        : open?.kind === 'codex' && view.screen === 'play'
          ? 'codex'
          : playerPanel ? `panel:${playerPanel.id}`
          : place ? view.openPlace
            : automaticPanel ? `panel:${automaticPanel.id}` : '';
    const modulePanel = playerPanel ?? (showing === `panel:${automaticPanel?.id}` ? automaticPanel : null);
    modulePanelShowing = Boolean(modulePanel);
    modulePanelPauses = Boolean(modulePanel && modulePanel.pause !== false);
    modulePanelFullscreen = Boolean(modulePanel && modulePanel.placement === 'fullscreen');
    node.classList.toggle('gb-overlay-fullscreen', modulePanelFullscreen);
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
    } else if (open?.kind === 'map' && view.screen === 'play') {
      content = mapDrawer(view);
    }

    if (!content && playerPanel) {
      modules.changed(view, playerPanel);
      content = modules.content(view, playerPanel);
    }

    lastShopOpen = open;
    if (previousShowing === 'shop' && showing !== 'shop') {
      shopSelectedKey = null;
      shopFilterBar.reset();
    }
    if (!content && place) {
      content = place(view);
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
    hasFullscreenPanel: () => modulePanelFullscreen,
    pausesPlay: () => modulePanelPauses,
    isCapturingKeybind: () => capturingControlId !== null,
    dispose: () => {
      stopKeyCapture();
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
