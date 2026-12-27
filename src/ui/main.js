/**
 * The Game's DOM panels. Engine owns the canvas, input delivery and projection
 * transport. This module shows the product's rusty.tales.session projection
 * and claims tales.command intents with tales.command.v1 payloads; it owns
 * no game state. Arrow keys / WASD move, digits choose menu options, through
 * the product's key mappings.
 *
 * Play and combat use one panel frame whose arrangement follows the window's
 * shape (layout.js); each panel module renders its own part of the projection.
 * The Engine draws the world in the view panel, which the frame leaves clear.
 */
import { element, button } from './dom.js';
import { BASE_LOOK, skinLook } from './look.js';
import { paintInlineSvg } from './svgPaint.js';
import { applyLayout, arrangementFor } from './layout.js';
import { createStatus } from './panels/status.js';
import { createFpsBar } from './panels/fpsBar.js';
import { createHotbar } from './panels/hotbar.js';
import { createDragDrop } from './dragDrop.js';
import { createLog } from './panels/log.js';
import { createPortraits } from './panels/portraits.js';
import { createMap } from './panels/map.js';
import { createControls } from './panels/controls.js';
import { createCombatOverlay } from './panels/combatOverlay.js';
import { createViewmodel } from './panels/viewmodel.js';
import { createOverlay } from './panels/overlays.js';
import { createSpellbook } from './panels/spellbook.js';
import { createInventory } from './panels/inventory.js';
import { createWorkbench } from './panels/workbench.js';
import { createTitle } from './screens/title.js';
import { createCampaignTitle } from './screens/campaignTitle.js';
import { createParty } from './screens/party.js';
import { asKeyPress, buildActiveKeyMap, activeKeyLabel, isKeyOf, pageOwnsControl } from './controlsRegistry.js';
import { installPageWorkspace } from './pageWorkspace.js';

const COMMAND_INTENT = 'tales.command';
const COMMAND_CONTRACT = 'tales.command.v1';

export function mountProductUi(root, context) {
  installPageWorkspace();
  const send = (data) => {
    context?.intents?.claim(COMMAND_INTENT, { kind: 'product-payload', contract: COMMAND_CONTRACT, data });
  };
  const playUiCue = (cue) => {
    if (lastView?.skin?.hasSounds) {
      send({ action: 'ui-sound', cue });
    }
  };
  root.addEventListener('click', (event) => {
    const target = event.target?.closest?.('button');
    if (target && !target.disabled) {
      playUiCue('click');
    }
  });

  // The overlay the player opened (the game menu or a member's sheet), if any: presentation only.
  let open = null;
  let reportedOverlayOpen = false;
  let lastView = null;
  let overlay = null;
  // The Engine's options menu, once it is loaded; it holds play as an overlay does.
  let menu = null;
  const menuOpen = () => Boolean(menu?.isOpen());
  const syncOverlayPause = () => {
    const isOpen = open !== null || menuOpen() || Boolean(overlay?.pausesPlay?.());
    if (isOpen !== reportedOverlayOpen) {
      reportedOverlayOpen = isOpen;
      send({ action: 'overlay', open: isOpen });
    }
  };
  const rerender = () => {
    if (lastView) {
      render(lastView);
    }
  };
  const workbench = createWorkbench(send, (code) => !menuOpen() && isKeyOf(lastView, 'workbench', code));
  const ui = {
    open: (what) => {
      const switched = open !== null && JSON.stringify(open) !== JSON.stringify(what);
      open = what;
      if (what?.kind === 'spellbook' && typeof lastView?.packs?.open === 'number') {
        send({ action: 'inventory', member: null });
      }
      if (switched) {
        playUiCue('page_turn');
      }
      syncOverlayPause();
      rerender();
    },
    toggle: (what) => {
      const closing = (what?.kind === 'spellbook' && open?.kind === 'spellbook')
        || JSON.stringify(open) === JSON.stringify(what);
      const switched = !closing && open !== null;
      open = closing ? null : what;
      if (!closing && what?.kind === 'spellbook' && typeof lastView?.packs?.open === 'number') {
        send({ action: 'inventory', member: null });
      }
      if (switched) {
        playUiCue('page_turn');
      }
      if (closing) {
        clearButtonFocus();
      }
      syncOverlayPause();
      rerender();
    },
    onSelectMember: (memberIdx) => {
      if (open?.kind === 'spellbook') {
        open = { kind: 'spellbook', member: memberIdx };
        spellbook?.selectMember?.(memberIdx);
      }
    },
    close: () => {
      open = null;
      clearButtonFocus();
      syncOverlayPause();
      rerender();
    },
    // Something is over play that has the keys: an overlay of the game, or the options menu.
    isOpen: () => open !== null || menuOpen(),
    isMenuOpen: menuOpen,
    // Whether a control belongs to the play HUD itself (journal tools, the clock, status, movement, portraits,
    // map, hotbar), not to a module panel (which may dock among them) or an overlay that keeps its own keys.
    isHudControl: (control) => !control.closest('[data-panel]')
      && [status, fpsBar, log, controls, portraits, map, hotbar].some((part) => part?.node?.contains(control)),
    // Draws again from the last projection, after a panel changed what it shows itself (a tab, a pick).
    refresh: () => rerender(),
    workbench: () => workbench.toggle(),
    // The Engine's options menu, at the game's own tab in play.
    openMenu: () => menu?.open(overlay.hasAdventure() ? 'adventure' : 'game'),
    closeMenu: () => menu?.close(),
    isPointerLocked: () => isPointerLocked(),
    togglePointerLock: () => {
      if (isPointerLocked()) {
        releasePointerLock();
      } else {
        acquirePointerLock();
      }
    },
  };

  // The look lives in a stylesheet of theme variables, so a skin restyles every panel at once.
  const skinStyle = element('style', {}, BASE_LOOK);
  let appliedSkin = null;
  const applySkin = (skin) => {
    const key = JSON.stringify(skin ?? null);
    if (key !== appliedSkin) {
      appliedSkin = key;
      skinStyle.textContent = BASE_LOOK + skinLook(skin);
    }
  };

  const status = createStatus(ui, send);
  const fpsBar = createFpsBar(ui, send);
  const log = createLog(send, ui);
  const viewSurface = element('div', { class: 'gb-view-surface', tabindex: '-1', 'data-drop-target': 'world', 'data-drop-accepts': 'item,spell,action,skill,panel_item' });
  const dragDrop = createDragDrop({
    root,
    viewSurface,
    send,
    getView: () => lastView,
    syncInteractive: () => syncPointerLockUi(),
  });
  const hotbar = createHotbar(send, dragDrop);
  const portraits = createPortraits(send, ui);
  const controls = createControls(send, ui);
  const map = createMap((targetId) => controls.pickTarget(targetId), () => ui.toggle({ kind: 'map' }));
  overlay = createOverlay(send, ui, dragDrop);
  const spellbook = createSpellbook(send, ui, dragDrop);
  const inventory = createInventory(send, context?.viewport, dragDrop, root);
  // The view panel is left clear: the Engine draws the world inside it.
  // In combat, combatOverlay projects an interactive tactical grid, unit hitboxes, and floating text over it.
  const fpsLockHint = element('div', { class: 'gb-fps-lock-hint', hidden: true }, 'Click viewport for mouselook · Esc to unlock');
  const reticlePrompt = element('div', { class: 'gb-reticle-prompt', hidden: true, 'aria-live': 'polite' });
  let reticlePromptKey = '';
  const isInventoryOpen = (view) => typeof view?.packs?.open === 'number';

  const syncReticlePrompt = (projection) => {
    const wi = projection?.slices?.world_interaction;
    const focused = wi?.focused ?? null;
    const show = projection?.screen === 'play'
      && projection?.position?.continuous === true
      && !projection?.ended
      && open === null
      && !overlay?.hasModulePanel?.()
      && !isInventoryOpen(projection)
      && focused !== null;
    if (!show) {
      if (!reticlePrompt.hidden) {
        reticlePrompt.hidden = true;
        reticlePromptKey = '';
      }
      return;
    }
    const keyBadge = activeKeyLabel(projection, 'interact');
    const title = String(focused.label || focused.name || focused.id || 'Interact');
    const inReach = focused.in_reach !== false;
    const locked = Boolean(focused.locked);
    const nextKey = `${keyBadge}|${title}|${inReach}|${locked}`;
    if (nextKey !== reticlePromptKey) {
      reticlePromptKey = nextKey;
      reticlePrompt.classList.toggle('gb-reticle-prompt-far', !inReach);
      const parts = [];
      if (inReach && keyBadge && keyBadge !== 'Unbound') {
        parts.push(element('kbd', {}, keyBadge));
      }
      parts.push(element('span', { class: 'gb-reticle-label' }, title));
      if (locked) {
        parts.push(element('span', { class: 'gb-reticle-prompt-sub' }, '(Locked)'));
      } else if (!inReach) {
        parts.push(element('span', { class: 'gb-reticle-prompt-sub' }, '(move closer)'));
      }
      reticlePrompt.replaceChildren(...parts);
    }
    reticlePrompt.hidden = false;
  };
  const combatOverlay = createCombatOverlay(
    viewSurface,
    controls,
    (memberId, text, kind, stagger) => portraits.spawnFloat(memberId, text, kind, stagger),
    () => portraits.clearFloats(),
  );
  const viewmodel = createViewmodel(viewSurface);
  const isoPickOverlay = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  isoPickOverlay.setAttribute('class', 'gb-iso-pick-overlay');
  isoPickOverlay.setAttribute('viewBox', '0 0 1000 1000');
  isoPickOverlay.setAttribute('preserveAspectRatio', 'none');
  isoPickOverlay.setAttribute('aria-hidden', 'true');
  const isoPickPoly = document.createElementNS('http://www.w3.org/2000/svg', 'polygon');
  isoPickPoly.setAttribute('class', 'gb-iso-pick-cell');
  isoPickOverlay.append(isoPickPoly);
  isoPickOverlay.style.display = 'none';
  viewSurface.append(isoPickOverlay);
  viewSurface.append(reticlePrompt);
  viewSurface.append(fpsLockHint);
  const unsubSelection = controls.onSelectionChange(() => combatOverlay.refresh());
  const gameOverOverlay = element('div', {
    class: 'gb-gameover-overlay',
    role: 'dialog',
    'aria-label': 'Campaign Ended',
    'data-rusty-ui-interactive': '',
    hidden: true,
  });
  let gameOverKey = '';
  const renderGameOverOverlay = (projection, screen, preset) => {
    const show = screen === 'play' && Boolean(projection.ended) && (preset === 'fps_bar' || preset === 'full_viewport');
    gameOverOverlay.hidden = !show;
    if (!show) {
      gameOverKey = '';
      return;
    }
    const leader = projection.party?.[0] ?? null;
    const tracks = leader?.tracks ?? [];
    const hpTrack = tracks.find((t) => t.id === 'hp' || t.id === 'health' || t.id === 'hit_points') ?? tracks[0] ?? null;
    const defeated = hpTrack ? Number(hpTrack.current ?? 0) <= 0 : false;
    const titleText = defeated ? 'DEFEATED' : 'CAMPAIGN ENDED';
    const lines = projection.log ?? [];
    const detail = projection.endedText
      || ([...lines].reverse().find((line) => typeof line === 'string' && line.trim().length > 0) ?? '');
    const firstSlot = projection.saves?.[0]?.slot ?? null;
    const nextKey = JSON.stringify([titleText, detail, firstSlot]);
    if (nextKey === gameOverKey) {
      return;
    }
    gameOverKey = nextKey;
    const actions = [
      ...(projection.hasTitleScreen
        ? [button('Title Screen', () => send({ action: 'campaign-title' }), { class: 'gb-btn-primary' })]
        : [button('Return to Title', () => send({ action: 'quit' }), { class: 'gb-btn-primary' })]),
      ...(firstSlot ? [button(`Load "${firstSlot}"`, () => send({ action: 'load', slot: firstSlot }))] : []),
      button('Menu / Save & Load', () => ui.openMenu()),
    ];
    gameOverOverlay.replaceChildren(
      element(
        'div',
        { class: 'gb-gameover-card' },
        element('h2', { class: 'gb-gameover-title' }, titleText),
        ...(detail ? [element('p', { class: 'gb-gameover-detail' }, detail)] : []),
        element('div', { class: 'gb-gameover-actions' }, ...actions),
      ),
    );
  };
  const sceneCoverCaption = element('div', { class: 'gb-scene-cover-label' });
  const sceneCover = element('div', {
    class: 'gb-scene-cover',
    'data-active': 'false',
    'aria-hidden': 'true',
  }, sceneCoverCaption);
  const setData = (el, key, value) => {
    if (el.dataset[key] !== value) {
      el.dataset[key] = value;
    }
  };
  const setHidden = (el, hidden) => {
    const next = Boolean(hidden);
    if (el.hidden !== next) {
      el.hidden = next;
    }
  };
  const renderSceneCover = (projection, screen) => {
    const cover = projection.sceneCover;
    const active = (screen === 'play' || screen === 'combat') && Boolean(cover?.active);
    setData(sceneCover, 'active', active ? 'true' : 'false');
    const ariaHidden = active ? 'false' : 'true';
    if (sceneCover.getAttribute('aria-hidden') !== ariaHidden) {
      sceneCover.setAttribute('aria-hidden', ariaHidden);
    }
    if (active) {
      const label = typeof cover?.label === 'string' && cover.label.trim().length > 0
        ? `Preparing ${cover.label.trim()}…`
        : 'Preparing scene…';
      if (sceneCoverCaption.textContent !== label) {
        sceneCoverCaption.textContent = label;
      }
    }
  };
  const boardTooltip = element('div', { class: 'gb-board-tooltip', hidden: true, role: 'tooltip' });
  const vignetteSpeaker = element('div', { class: 'gb-vignette-speaker' });
  const vignetteText = element('div', { class: 'gb-vignette-text' });
  const vignetteProgress = element('span', { class: 'gb-vignette-progress' });
  const vignetteNextBtn = button('Continue', () => send({ action: 'vignette-next' }), { class: 'gb-vignette-next' });
  const vignetteSkipBtn = button('Skip', () => send({ action: 'vignette-skip' }), { class: 'gb-vignette-skip' });
  const vignetteActions = element('div', { class: 'gb-vignette-actions' }, vignetteProgress, vignetteNextBtn, vignetteSkipBtn);
  const vignetteBar = element(
    'div',
    {
      class: 'gb-vignette-bar',
      role: 'region',
      'aria-label': 'Vignette caption',
      'data-rusty-ui-interactive': '',
      hidden: true,
    },
    vignetteSpeaker,
    vignetteText,
    vignetteActions,
  );
  const renderVignetteBar = (projection) => {
    const vig = projection?.screen === 'play' ? projection.vignette : null;
    const hasCaption = Boolean(vig?.text || vig?.speaker);
    const multiBeat = (vig?.beatCount ?? 0) > 1;
    const show = Boolean(vig && (hasCaption || (multiBeat && !vig.finished)));
    vignetteBar.hidden = !show;
    if (!show) {
      return;
    }

    vignetteSpeaker.textContent = vig.speaker ?? '';
    vignetteSpeaker.hidden = !vig.speaker;
    vignetteText.textContent = vig.text ?? '';
    vignetteText.hidden = !vig.text;
    const beatNum = Math.min(vig.beatCount ?? 1, (vig.beatIndex ?? 0) + 1);
    vignetteProgress.textContent = multiBeat ? `${beatNum} / ${vig.beatCount}` : '';
    vignetteProgress.hidden = !multiBeat;
    vignetteNextBtn.hidden = !multiBeat || Boolean(vig.finished);
    vignetteSkipBtn.hidden = !vig.skippable || Boolean(vig.finished);
    vignetteActions.hidden = vignetteProgress.hidden && vignetteNextBtn.hidden && vignetteSkipBtn.hidden;
  };
  const view = element('section', { class: 'gb-panel gb-view', 'aria-label': 'View' }, viewSurface, boardTooltip, sceneCover, vignetteBar, gameOverOverlay);
  const fxPreviewBadge = element('div', { class: 'gb-fx-preview-badge' });
  const fxPreviewFrame = element('section', { class: 'gb-fx-preview', 'aria-label': 'FX Preview Stage' }, fxPreviewBadge);
  const besideLogDock = element('aside', {
    class: 'gb-panel gb-beside-log-dock',
    'aria-label': 'HUD',
    'data-rusty-ui-interactive': '',
    hidden: true,
  });
  const hudFlankLeft = element('img', { class: 'gb-hud-ornament gb-hud-flank-left', alt: '', 'aria-hidden': 'true', hidden: '' });
  const hudFlankRight = element('img', { class: 'gb-hud-ornament gb-hud-flank-right', alt: '', 'aria-hidden': 'true', hidden: '' });
  const hudDivider = element('img', { class: 'gb-hud-ornament gb-hud-divider', alt: '', 'aria-hidden': 'true', hidden: '' });
  const hudCenterCap = element('img', { class: 'gb-hud-ornament gb-hud-center-cap', alt: '', 'aria-hidden': 'true', hidden: '' });
  const centerHudPanelSlot = element('div', {
    class: 'gb-center-hud-panel-slot',
    'data-rusty-ui-interactive': '',
    hidden: true,
  });
  const hotbarPanelSlot = element('div', { class: 'gb-hotbar-panel-slot' });
  const hotbarScroll = element('div', { class: 'gb-hotbar-scroll' }, hotbar.node, hotbarPanelSlot);
  const bottomHotbarDock = element('aside', {
    class: 'gb-panel gb-bottom-hotbar-dock',
    'aria-label': 'Hotbar',
    'data-rusty-ui-interactive': '',
    hidden: true,
  }, hotbarScroll);
  const centerHud = element('div', {
    class: 'gb-panel gb-center-hud',
    hidden: true,
  }, hudFlankLeft, hudFlankRight, hudCenterCap, centerHudPanelSlot, hudDivider, bottomHotbarDock);
  let mountedCenterHud = null;
  const syncCenterHudPlacement = (preset) => {
    const isWidescreen = preset === 'widescreen_bar';
    if (mountedCenterHud === isWidescreen) {
      return;
    }
    mountedCenterHud = isWidescreen;
    if (isWidescreen) {
      centerHud.replaceChildren(hudFlankLeft, hudFlankRight, hudCenterCap, portraits.node, centerHudPanelSlot, hudDivider, bottomHotbarDock);
      side.replaceChildren(map.node, controls.node);
      centerHud.hidden = false;
    } else {
      side.replaceChildren(portraits.node, map.node, controls.node);
      centerHud.replaceChildren(hudFlankLeft, hudFlankRight, hudCenterCap, centerHudPanelSlot, hudDivider, bottomHotbarDock);
      centerHud.hidden = true;
    }
  };
  const syncFlankClearance = () => {
    if (frame.dataset.layoutPreset !== 'widescreen_bar' || centerHud.hidden) {
      hudFlankLeft.classList.remove('gb-flank-cramped');
      hudFlankRight.classList.remove('gb-flank-cramped');
      return;
    }
    if (typeof centerHud.getBoundingClientRect !== 'function' || typeof logRow.getBoundingClientRect !== 'function') {
      return;
    }
    const cRect = centerHud.getBoundingClientRect();
    if (!cRect || cRect.width <= 0 || cRect.height <= 0) {
      return;
    }
    const lRect = logRow.getBoundingClientRect();
    let rightDockLeft = panel.clientWidth || Infinity;
    for (const candidate of [status.node, map.node, controls.node]) {
      if (candidate.hidden || typeof candidate.getBoundingClientRect !== 'function') {
        continue;
      }
      const r = candidate.getBoundingClientRect();
      if (r.width > 0 && r.height > 0 && r.bottom > cRect.top && r.top < cRect.bottom) {
        rightDockLeft = Math.min(rightDockLeft, r.left);
      }
    }
    const maxFlankPx = Math.max(48, (panel.clientWidth || 1280) * 0.095);
    const measureFlankWidth = (img) => {
      if (img.hidden) {
        return 0;
      }
      const nw = Number(img.naturalWidth || 0);
      const nh = Number(img.naturalHeight || 0);
      if (nw > 0 && nh > 0) {
        return Math.min(cRect.height * (nw / nh), maxFlankPx);
      }
      const r = typeof img.getBoundingClientRect === 'function' ? img.getBoundingClientRect() : null;
      return r && r.width > 0 ? r.width : 0;
    };
    const leftClear = cRect.left - (lRect?.right ?? 0);
    const rightClear = rightDockLeft - cRect.right;
    const leftW = measureFlankWidth(hudFlankLeft);
    const rightW = measureFlankWidth(hudFlankRight);
    const leftMin = Math.max(44, leftW * 0.65);
    const rightMin = Math.max(44, rightW * 0.65);
    const leftCramped = leftW > 0 && leftClear < leftMin;
    const rightCramped = rightW > 0 && rightClear < rightMin;
    hudFlankLeft.classList.toggle('gb-flank-cramped', leftCramped);
    hudFlankRight.classList.toggle('gb-flank-cramped', rightCramped);
    if (!leftCramped && leftClear > 0) {
      hudFlankLeft.style.setProperty('--gb-flank-max-w', `${Math.max(0, Math.floor(leftClear))}px`);
    } else {
      hudFlankLeft.style.removeProperty('--gb-flank-max-w');
    }
    if (!rightCramped && rightClear > 0) {
      hudFlankRight.style.setProperty('--gb-flank-max-w', `${Math.max(0, Math.floor(rightClear))}px`);
    } else {
      hudFlankRight.style.removeProperty('--gb-flank-max-w');
    }
  };
  hudFlankLeft.addEventListener?.('load', syncFlankClearance);
  hudFlankRight.addEventListener?.('load', syncFlankClearance);
  let flankClearanceRaf = 0;
  const scheduleFlankClearance = () => {
    if (typeof window?.requestAnimationFrame !== 'function') {
      syncFlankClearance();
      return;
    }
    if (flankClearanceRaf) {
      return;
    }
    flankClearanceRaf = window.requestAnimationFrame(() => {
      flankClearanceRaf = 0;
      syncFlankClearance();
    });
  };
  const applyHudOrnaments = (skin, showDivider) => {
    let changed = false;
    const syncImg = (img, pic, visible = true) => {
      const url = visible ? (pic?.url ?? '') : '';
      if (!url) {
        if (!img.hidden) {
          img.hidden = true;
          changed = true;
        }
        if (img.hasAttribute('src')) {
          img.removeAttribute('src');
          changed = true;
        }
        return;
      }
      if (img.getAttribute('src') !== url) {
        img.src = url;
        changed = true;
      }
      const sampling = pic.sampling === 'linear' ? 'linear' : 'nearest';
      if (img.dataset.gbSampling !== sampling) {
        img.dataset.gbSampling = sampling;
        changed = true;
      }
      if (img.hidden) {
        img.hidden = false;
        changed = true;
      }
    };
    syncImg(hudFlankLeft, skin?.hudFlankLeft);
    syncImg(hudFlankRight, skin?.hudFlankRight);
    syncImg(hudDivider, skin?.hudDivider, showDivider);
    syncImg(hudCenterCap, skin?.hudCenterCap);
    if (changed) {
      scheduleFlankClearance();
    }
  };
  const logRow = element('div', { class: 'gb-log-row', 'data-has-dock': 'false' }, log.node, besideLogDock);
  const side = element('div', { class: 'gb-side' }, portraits.node, map.node, controls.node);
  const playPanels = [status.node, view, logRow, side, centerHud, fpsBar.node, overlay.node, spellbook.node, inventory.node];

  // Title and party screens: one sheet and its notes (made once, never moved).
  // Notes (a campaign's load errors can run to dozens) scroll inside their own box, so the sheet below stays put.
  const sheetNotes = element('ul', { id: 'rusty-tales-notes', class: 'gb-notes', role: 'status' });
  let shownNotes = '';
  const sheetBody = element('div', { class: 'gb-sheet-body' });
  const sheet = element('section', { class: 'gb-panel gb-sheet', 'data-rusty-ui-interactive': '' }, sheetNotes, sheetBody);
  const renderTitle = createTitle(send, () => ui.openMenu());
  const campaignTitle = createCampaignTitle(send, () => ui.openMenu());
  const renderParty = createParty(send, rerender, () => ui.openMenu());

  const videoSkip = element(
    'button',
    {
      type: 'button',
      class: 'gb-video-skip',
      'data-rusty-ui-interactive': '',
      hidden: true,
      onClick: () => send({ action: 'skip-video' }),
    },
    'Skip video (Esc)',
  );

  const frame = element('div', { class: 'gb-frame' });
  const panel = element('div', { 'aria-label': 'Rusty Tales', 'data-tales-panel': '' }, frame, videoSkip, workbench.node);
  root.append(skinStyle, panel);
  // The desktop window draws inline SVG from its markup alone, so its paint is written onto it.
  const svgPaint = paintInlineSvg(root);

  // The arrangement follows the window's shape, at the projection's layout proportions.
  let layout = null;
  let shownLayout = '';
  const arrange = () => {
    frame.dataset.arrangement = arrangementFor(panel.clientWidth, panel.clientHeight, layout);
    scheduleFlankClearance();
  };
  const showLayout = (next) => {
    const key = JSON.stringify(next ?? null);
    if (!next || key === shownLayout) {
      return;
    }

    shownLayout = key;
    layout = next;
    applyLayout(panel, layout);
    arrange();
  };

  // The Engine's camera draws over the view panel's inside, following it on
  // every resize and layout change (SceneView anchors the camera to "hero").
  const removeAnchor = context?.viewport?.anchor?.('hero', viewSurface);
  const resized = new ResizeObserver(arrange);

  resized.observe(panel);
  arrange();

  let shownScreen = null;
  let cursorMode = 'unlocked';
  const applyCursorMode = (mode) => {
    if (mode === cursorMode) {
      return;
    }
    cursorMode = mode;
    try {
      context?.ui?.setCursorMode?.(cursorMode);
    } catch {
      // Ignore host cursor-mode mismatches so clicks and rendering never break.
    }
  };
  const render = (projection) => {
    lastView = projection;
    // A campaign may keep the cursor inside the window; the title and an unset campaign leave it free.
    // Don't clobber an active FPS pointer lock. Engine expects 'pointer-lock', 'unlocked', or 'confined'.
    const wantedCursor = fpsMouseLocked ? 'pointer-lock' : (projection.cursorMode ?? 'unlocked');
    applyCursorMode(wantedCursor);

    setHidden(videoSkip, !projection.video?.active);
    renderVignetteBar(projection);
    workbench.render(projection);
    applySkin(projection.skin);
    setData(frame, 'layoutPreset', projection.skin?.layoutPreset ?? 'classic');
    showLayout(projection.layout);
    const fxActive = Boolean(projection.fxPreview?.active);
    const screen = fxActive ? 'fx-preview' : projection.screen;
    const playing = !fxActive && (screen === 'play' || screen === 'combat');
    if (screen !== shownScreen) {
      shownScreen = screen;
      frame.dataset.screen = screen;
      // What is open closes with its screen; the options menu may stay open over a fight.
      open = null;
      syncOverlayPause();

      overlay.node.replaceChildren();
      overlay.node.dataset.showing = '';
      if (fxActive) {
        fxPreviewFrame.replaceChildren(viewSurface, fxPreviewBadge);
        frame.replaceChildren(fxPreviewFrame);
      } else {
        if (viewSurface.parentNode !== view) {
          view.replaceChildren(viewSurface, boardTooltip, sceneCover, vignetteBar, gameOverOverlay);
        }
        if (screen === 'campaigntitle') {
          campaignTitle.reset();
          frame.replaceChildren(campaignTitle.node);
        } else {
          // Between play and combat the panels are already in place: putting them back would blur the
          // console's input, so the next command typed after a `load` out of a fight would reach play (#11966).
          const placed = playing && frame.children.length === playPanels.length && playPanels.every((panel, index) => frame.children[index] === panel);
          if (!placed) {
            frame.replaceChildren(...(playing ? playPanels : [sheet]));
          }
        }
      }
    }

    if (fxActive) {
      const fx = projection.fxPreview;
      const scaleText = typeof fx.timeScale === 'number' ? `${fx.timeScale}×` : '1×';
      fxPreviewBadge.textContent = `ENGINE FX STAGE · ${fx.fxName || fx.fxId || 'fx'} · ${fx.stage || 'dungeon_cell'} · ${scaleText} · bloom ${fx.bloomIntensity ?? 0}`;
      return;
    }

    if (playing) {
      if (!isOrthographicPick()) {
        hideBoardTooltip();
      }
      if (shownScreen !== 'play' && screen === 'play') {
        clearButtonFocus();
      }
      status.render(projection);
      fpsBar.render(projection);
      log.render(projection);
      portraits.render(projection);
      map.render(projection);
      const preset = projection.skin?.layoutPreset ?? 'classic';
      const showControls = projection.skin?.showControls !== false;
      const showHotbar = projection.skin?.showHotbar !== false;
      const showPortraits = projection.skin?.showPortraits !== false;
      syncCenterHudPlacement(preset);
      const hudState = overlay.renderHud(projection, {
        controls: controls.hudDock,
        beside_log: besideLogDock,
        bottom_hotbar: preset === 'widescreen_bar' ? hotbarPanelSlot : null,
        center_hud: preset === 'widescreen_bar' ? centerHudPanelSlot : null,
      });
      const hasInteractiveHotbar = showHotbar ? hotbar.render(projection) : false;
      if (!showHotbar) {
        hotbar.node.hidden = true;
      }
      const isWidescreen = preset === 'widescreen_bar';
      setHidden(portraits.node, isWidescreen && !showPortraits);
      setHidden(controls.node, isWidescreen && !showControls);
      const hasCenterTop = showPortraits || Boolean(hudState?.center_hud);
      const showBottomHotbar = isWidescreen && (hasInteractiveHotbar || Boolean(hudState?.bottom_hotbar));
      setHidden(bottomHotbarDock, !showBottomHotbar);
      setHidden(centerHud, !isWidescreen || (!hasCenterTop && !showBottomHotbar));
      setData(frame, 'hasHotbar', showBottomHotbar ? 'true' : 'false');
      setData(frame, 'showControls', showControls ? 'true' : 'false');
      setData(frame, 'showHotbar', showHotbar ? 'true' : 'false');
      setData(frame, 'showPortraits', showPortraits ? 'true' : 'false');
      setData(frame, 'minimapShape', projection.skin?.minimapShape ?? 'square');
      setData(frame, 'rightStack', projection.skin?.rightStack ?? 'status_top');
      setData(frame, 'rightMapSide', projection.skin?.rightMapSide ?? 'left');
      setData(frame, 'hasMinimapBezel', projection.skin?.minimapBezel?.url ? 'true' : 'false');
      applyHudOrnaments(projection.skin, hasCenterTop && showBottomHotbar);
      setData(logRow, 'hasDock', hudState?.beside_log ? 'true' : 'false');
      controls.render(projection);
      combatOverlay.render(projection);
      viewmodel.render(projection);
      renderSceneCover(projection, screen);
      renderGameOverOverlay(projection, screen, preset);
      if (typeof projection.packs?.open === 'number' && open?.kind === 'spellbook') {
        open = null;
      }
      overlay.render(projection, open?.kind === 'spellbook' ? null : open);
      setData(frame, 'fullscreenPanel', overlay.hasFullscreenPanel() ? 'true' : 'false');
      spellbook.render(projection, open);
      syncOverlayPause();
      if (open !== null || overlay.hasModulePanel() || isInventoryOpen(projection) || projection.ended) {
        releasePointerLock();
      }
      syncPointerLockUi();
      syncReticlePrompt(projection);
      const corners = screen === 'play' ? projection.camera?.selectedCellScreen : null;
      if (screen === 'play' && projection.camera?.projection === 'orthographic' && Array.isArray(corners) && corners.length === 4) {
        const pts = corners.map((pt) => `${(Number(pt[0]) * 1000).toFixed(1)},${(Number(pt[1]) * 1000).toFixed(1)}`).join(' ');
        if (isoPickPoly.getAttribute('points') !== pts) {
          isoPickPoly.setAttribute('points', pts);
        }
        if (isoPickOverlay.style.display !== '') {
          isoPickOverlay.style.display = '';
        }
      } else if (isoPickOverlay.style.display !== 'none') {
        isoPickOverlay.style.display = 'none';
      }
      inventory.render(projection);
      return;
    }

    setData(frame, 'fullscreenPanel', 'false');
    if (isoPickOverlay.style.display !== 'none') {
      isoPickOverlay.style.display = 'none';
    }
    reticlePrompt.hidden = true;
    reticlePromptKey = '';
    gameOverOverlay.hidden = true;
    gameOverKey = '';
    if (screen === 'campaigntitle') {
      overlay.render(projection, null);
      syncOverlayPause();
      campaignTitle.render(projection);
      return;
    }
    const sheetState = shownScreen === screen
      ? {
        scrollTop: sheet.scrollTop,
        focusKey: sheet.contains(document.activeElement) ? document.activeElement?.getAttribute('data-focus-key') : null,
      }
      : null;
    const notes = projection.notes ?? [];
    const notesKey = JSON.stringify(notes);
    if (notesKey !== shownNotes) {
      shownNotes = notesKey;
      sheetNotes.replaceChildren(...notes.map((note) => element('li', {}, note)));
      sheetNotes.hidden = notes.length === 0;
    }
    overlay.render(projection, null);
    syncOverlayPause();
    const body = screen === 'title' ? renderTitle(projection) : screen === 'party' ? renderParty(projection) : '';
    if (body !== null) {
      sheetBody.replaceChildren(body);
    }
    if (sheetState) {
      sheet.scrollTop = sheetState.scrollTop;
      if (sheetState.focusKey) {
        const target = [...sheet.querySelectorAll('[data-focus-key]')]
          .find((candidate) => candidate.getAttribute('data-focus-key') === sheetState.focusKey);
        target?.focus({ preventScroll: true });
      }
    }
  };

  const heldContinuousKeys = new Map();

  const clearButtonFocus = () => {
    const active = document.activeElement;
    if (active && active !== viewSurface && (active.tagName === 'BUTTON' || active.closest?.('button'))) {
      active.blur?.();
    }
    if (lastView?.screen === 'play' && open === null && !overlay?.hasModulePanel?.()) {
      viewSurface.focus?.({ preventScroll: true });
    }
  };

  const isRealTimeClock = () =>
    lastView?.clock?.mode === 'real_time' || lastView?.clock?.mode === 'superhot';

  const isContinuousRealTime = () =>
    open === null
    && !overlay.hasModulePanel()
    && !isInventoryOpen(lastView)
    && lastView?.screen === 'play'
    && lastView?.position?.continuous === true
    && isRealTimeClock();

  const isFpsControls = () =>
    isContinuousRealTime() && lastView?.camera?.controls === 'fps';

  const isOrthographicPick = () =>
    lastView?.screen === 'play'
    && lastView?.camera?.projection === 'orthographic'
    && !lastView?.ended
    && !isInventoryOpen(lastView)
    && open === null
    && !overlay.hasModulePanel();

  let fpsMouseLocked = false;
  let pendingMouseDx = 0;
  let pendingMouseDy = 0;
  let mouseLookRaf = 0;

  const isPointerLocked = () =>
    fpsMouseLocked || document.pointerLockElement === viewSurface;

  const syncPointerLockUi = () => {
    const fps = isFpsControls();
    const locked = fps && isPointerLocked();
    if (fps || dragDrop.isDragging() || isOrthographicPick()) {
      if (!viewSurface.hasAttribute('data-rusty-ui-interactive')) {
        viewSurface.setAttribute('data-rusty-ui-interactive', '');
      }
      if (fps) {
        setData(viewSurface, 'fpsCursor', locked ? 'locked' : 'unlocked');
      } else if ('fpsCursor' in viewSurface.dataset) {
        delete viewSurface.dataset.fpsCursor;
      }
    } else {
      if (viewSurface.hasAttribute('data-rusty-ui-interactive')) {
        viewSurface.removeAttribute('data-rusty-ui-interactive');
      }
      if ('fpsCursor' in viewSurface.dataset) {
        delete viewSurface.dataset.fpsCursor;
      }
    }
    setHidden(fpsLockHint, !fps || locked);
    status.setPointerLocked?.(locked);
    fpsBar.setPointerLocked?.(locked);
  };

  const flushMouseLook = () => {
    mouseLookRaf = 0;
    const dx = pendingMouseDx;
    const dy = pendingMouseDy;
    pendingMouseDx = 0;
    pendingMouseDy = 0;
    if (!isFpsControls() || !isPointerLocked()) {
      return;
    }
    // The campaign's own feel, times what the player chose.
    const look = lastView?.controls;
    const sens = Number(lastView?.camera?.mouseSensitivity ?? 0.18) * Number(look?.mouseSpeed ?? 1);
    const invert = Boolean(lastView?.camera?.invertY) !== Boolean(look?.mouseInverted) ? -1 : 1;
    if (dx !== 0) {
      const yawDelta = +(dx * sens).toFixed(3);
      if (yawDelta !== 0) {
        send({ action: 'play', command: `turn ${yawDelta}` });
      }
    }
    if (dy !== 0) {
      const pitchDelta = +(-dy * sens * invert).toFixed(3);
      if (pitchDelta !== 0) {
        send({ action: 'play', command: `pitch ${pitchDelta}` });
      }
    }
  };

  const acquirePointerLock = () => {
    if (!isFpsControls()) {
      return;
    }
    clearButtonFocus();
    fpsMouseLocked = true;
    applyCursorMode('pointer-lock');
    if (document.pointerLockElement !== viewSurface && typeof viewSurface.requestPointerLock === 'function') {
      try {
        const res = viewSurface.requestPointerLock();
        if (res && typeof res.catch === 'function') {
          res.catch(() => {
            fpsMouseLocked = document.pointerLockElement === viewSurface;
            syncPointerLockUi();
          });
        }
      } catch {
        // Ignore browser rejection when not triggered by user gesture.
      }
    }
    syncPointerLockUi();
  };

  const releasePointerLock = () => {
    pendingMouseDx = 0;
    pendingMouseDy = 0;
    if (mouseLookRaf) {
      window.cancelAnimationFrame(mouseLookRaf);
      mouseLookRaf = 0;
    }
    const wasLocked = fpsMouseLocked || document.pointerLockElement === viewSurface;
    fpsMouseLocked = false;
    if (document.pointerLockElement && typeof document.exitPointerLock === 'function') {
      try {
        document.exitPointerLock();
      } catch {
        // Ignore if already unlocked.
      }
    }
    if (wasLocked) {
      applyCursorMode(lastView?.cursorMode ?? 'unlocked');
    }
    syncPointerLockUi();
  };

  let primaryFireHeld = false;
  let primaryFireSource = null;

  const beginPrimaryFire = (source) => {
    const primary = lastView?.camera?.primaryAction;
    if (!primary) {
      return;
    }
    send({ action: 'play', command: `act ${primary}` });
    if (lastView?.camera?.primaryActionHoldWindup) {
      primaryFireHeld = true;
      primaryFireSource = source;
    }
  };

  const endPrimaryFire = (source) => {
    if (!primaryFireHeld) {
      return;
    }
    if (source && primaryFireSource && source !== primaryFireSource) {
      return;
    }
    primaryFireHeld = false;
    primaryFireSource = null;
    send({ action: 'play', command: 'release' });
  };

  const onPointerLockChange = () => {
    const locked = document.pointerLockElement === viewSurface;
    fpsMouseLocked = locked;
    if (locked) {
      clearButtonFocus();
    } else {
      endPrimaryFire(null);
    }
    applyCursorMode(locked ? 'pointer-lock' : (lastView?.cursorMode ?? 'unlocked'));
    syncPointerLockUi();
  };

  let primaryFireKeyCode = null;

  const onKeyDown = (ev) => {
    if (menuOpen()) {
      return;
    }
    if (lastView?.screen === 'campaigntitle' && campaignTitle.handleKeyDown(ev)) {
      return;
    }
    if (ev.repeat || ev.metaKey || ev.altKey) {
      return;
    }
    if (ev.code === 'Escape' && isPointerLocked()) {
      ev.preventDefault();
      releasePointerLock();
      return;
    }
    if (lastView?.video?.active && (ev.code === 'Escape' || ev.code === 'Space' || ev.code === 'Enter')) {
      ev.preventDefault();
      send({ action: 'skip-video' });
      return;
    }
    const tag = ev.target?.tagName;
    const isTextEntry = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || ev.target?.isContentEditable;
    if (lastView?.screen === 'play' && lastView?.vignette && !lastView.vignette.finished && !isTextEntry && open === null) {
      if (ev.code === 'Escape' && lastView.vignette.skippable) {
        ev.preventDefault();
        send({ action: 'vignette-skip' });
        return;
      }
      if ((ev.code === 'Space' || ev.code === 'Enter') && (lastView.vignette.beatCount ?? 0) > 1) {
        ev.preventDefault();
        send({ action: 'vignette-next' });
        return;
      }
    }
    if (ev.code === 'Escape' && !isTextEntry) {
      if (open !== null) {
        ev.preventDefault();
        ui.close();
        return;
      }
      if (typeof lastView?.packs?.open === 'number') {
        ev.preventDefault();
        send({ action: 'inventory', member: null });
        return;
      }
    }
    if (isTextEntry) {
      // Escape leaves the field, and the options menu stays shut.
      if (ev.code === 'Escape') {
        ev.preventDefault();
        ev.target.blur?.();
      }
      return;
    }
    // In non-modal play (both FPS and turn-based exploration), a previously clicked HUD <button>
    // must NEVER swallow gameplay hotkeys such as Space, movement keys, or campaign.controls.extra (#11858, #11865).
    // When inventory or shop overlays are open, keep normal focus/keyboard navigation inside those overlays (#12135).
    const hasItemOverlay = typeof lastView?.packs?.open === 'number' || Boolean(lastView?.slices?.shop);
    const activePlayNoModal = isPointerLocked()
      || (lastView?.screen === 'play' && open === null && !overlay.hasModulePanel() && !hasItemOverlay);
    if (tag === 'BUTTON' && !activePlayNoModal) {
      return;
    }

    const activeKeyMap = buildActiveKeyMap(lastView);
    const bound = activeKeyMap.get(ev.code) ?? null;

    if (isFpsControls()) {
      if (bound?.id === 'interact') {
        ev.preventDefault();
        send({ action: 'play', command: 'use' });
        return;
      }
      if (bound?.id === 'superhot_toggle') {
        ev.preventDefault();
        send({ action: 'play', command: 'superhot toggle' });
        return;
      }
      if (!ev.ctrlKey && bound?.command && (bound.id.startsWith('lead_') || bound.id.startsWith('squad_'))) {
        const partyLen = lastView?.party?.length ?? 0;
        if (bound.id.startsWith('lead_')) {
          const idx = Number(bound.id.slice(5));
          if (idx >= 1 && idx <= partyLen) {
            ev.preventDefault();
            send({ action: 'play', command: bound.command });
          }
          return;
        }
        ev.preventDefault();
        send({ action: 'play', command: bound.command });
        return;
      }
      if (bound?.id === 'mouselook') {
        ev.preventDefault();
        if (isPointerLocked()) {
          releasePointerLock();
        } else {
          acquirePointerLock();
        }
        return;
      }
      if (bound?.id === 'primary_action') {
        ev.preventDefault();
        primaryFireKeyCode = ev.code;
        beginPrimaryFire('key');
        return;
      }
      if (/^Digit[1-9]$/.test(ev.code) && !bound) {
        ev.preventDefault();
        send({ action: 'play', command: `hotbar ${ev.code.slice(5)}` });
        return;
      }
      if (!ev.ctrlKey && bound?.holdInput) {
        ev.preventDefault();
        if (!heldContinuousKeys.has(ev.code)) {
          heldContinuousKeys.set(ev.code, bound.holdInput);
          send({ action: 'play', command: `hold ${bound.holdInput}` });
        }
        return;
      }
      // Keep ArrowLeft/ArrowRight turning in FPS when not overridden by another control.
      if (!ev.ctrlKey && !bound && (ev.code === 'ArrowLeft' || ev.code === 'ArrowRight')) {
        const input = ev.code === 'ArrowLeft' ? 'turn_left' : 'turn_right';
        ev.preventDefault();
        if (!heldContinuousKeys.has(ev.code)) {
          heldContinuousKeys.set(ev.code, input);
          send({ action: 'play', command: `hold ${input}` });
        }
        return;
      }
    }

    if (ev.code === 'Escape' && open !== null) {
      ev.preventDefault();
      ui.close();
      return;
    }

    const isHotbarMode = () => Boolean(lastView?.slices?.hotbar)
      && (lastView?.skin?.layoutPreset === 'widescreen_bar' || Boolean(lastView?.slices?.hotbar?.has_bindings));
    const playingScreen = lastView?.screen === 'play' || lastView?.screen === 'combat';
    const busyInteraction = Boolean(lastView?.busy);

    // Module-defined extra controls (campaign.controls.extra) work in any play mode when no overlay/modal is open.
    if (!ev.ctrlKey && lastView?.screen === 'play' && open === null && !overlay.hasModulePanel() && !busyInteraction && bound?.isExtra) {
      ev.preventDefault();
      if (bound.holdInput) {
        if (!heldContinuousKeys.has(ev.code)) {
          heldContinuousKeys.set(ev.code, bound.holdInput);
          send({ action: 'play', command: `hold ${bound.holdInput}` });
        }
      } else if (bound.command) {
        send({ action: 'play', command: bound.command });
      }
      return;
    }

    // Rebound inventory key (when customized, GameCommands yields the static party.inventory digital intent).
    if (!ev.ctrlKey && lastView?.screen === 'play' && open === null && !overlay.hasModulePanel() && bound?.id === 'inventory') {
      if (pageOwnsControl(lastView, 'inventory') || isFpsControls()) {
        ev.preventDefault();
        const activeLeader = Math.max(0, Number(lastView?.squad?.activeLeader ?? 0));
        send({ action: 'inventory', member: typeof lastView?.packs?.open === 'number' ? null : activeLeader });
        return;
      }
    }

    // Companion-enabled non-FPS continuous areas also honor squad/lead controls.
    if (!ev.ctrlKey && lastView?.screen === 'play' && open === null && !overlay.hasModulePanel() && !busyInteraction && !isFpsControls()
      && bound?.command && (bound.id.startsWith('lead_') || bound.id.startsWith('squad_'))) {
      const partyLen = lastView?.party?.length ?? 0;
      if (bound.id.startsWith('lead_')) {
        const idx = Number(bound.id.slice(5));
        if (idx >= 1 && idx <= partyLen) {
          ev.preventDefault();
          send({ action: 'play', command: bound.command });
        }
        return;
      }
      ev.preventDefault();
      send({ action: 'play', command: bound.command });
      return;
    }

    if (!ev.ctrlKey && playingScreen && !busyInteraction && !isFpsControls()) {
      if (bound?.id === 'superhot_toggle' && isRealTimeClock() && open === null && !overlay.hasModulePanel() && typeof lastView?.packs?.open !== 'number') {
        ev.preventDefault();
        send({ action: 'play', command: 'superhot toggle' });
        return;
      }
      if (bound?.id === 'spellbook' && !overlay.hasModulePanel()) {
        ev.preventDefault();
        const activeIdx = Math.max(0, Number(lastView?.slices?.hotbar?.active_member ?? 1) - 1);
        ui.toggle({ kind: 'spellbook', member: activeIdx });
        return;
      }
      if (bound?.id === 'character_sheet' && !overlay.hasModulePanel() && (lastView?.party?.length ?? 0) > 0) {
        ev.preventDefault();
        const activeIdx = Math.max(0, Number(lastView?.slices?.hotbar?.active_member ?? 1) - 1);
        ui.toggle({ kind: 'member', index: activeIdx });
        return;
      }
      const fMatch = /^F([1-6])$/.exec(ev.code);
      if (fMatch && isHotbarMode() && !bound) {
        const targetMember = Number(fMatch[1]);
        const partyLen = lastView?.party?.length ?? 0;
        if (targetMember >= 1 && targetMember <= partyLen) {
          ev.preventDefault();
          send({ action: 'play', command: `hotbar select ${targetMember}` });
          if (typeof lastView?.packs?.open === 'number') {
            send({ action: 'inventory', member: targetMember - 1 });
          }
          ui.onSelectMember(targetMember - 1);
          return;
        }
      }
      if (bound?.id === 'cycle_member' && isHotbarMode() && open === null && !overlay.hasModulePanel() && !hasItemOverlay) {
        const partyLen = lastView?.party?.length ?? 0;
        if (partyLen > 1) {
          ev.preventDefault();
          const cur = Math.max(1, Math.min(partyLen, Number(lastView?.slices?.hotbar?.active_member ?? 1)));
          const next = ev.shiftKey ? ((cur - 2 + partyLen) % partyLen) + 1 : (cur % partyLen) + 1;
          send({ action: 'play', command: `hotbar select ${next}` });
          ui.onSelectMember(next - 1);
          return;
        }
      }
      if (/^Digit[0-9]$/.test(ev.code) && isHotbarMode() && open === null && !overlay.hasModulePanel() && typeof lastView?.packs?.open !== 'number' && !bound) {
        ev.preventDefault();
        const digit = Number(ev.code.slice(5));
        const slot = digit === 0 ? 10 : digit;
        const activeMember = Math.max(1, Number(lastView?.slices?.hotbar?.active_member ?? 1));
        send({ action: 'play', command: `hotbar use ${slot} ${activeMember}` });
        return;
      }
    }
    if (ev.ctrlKey) {
      return;
    }
    if (bound?.id === 'map' && lastView?.screen === 'play' && !isFpsControls() && (lastView?.continuousMap || (typeof lastView?.map === 'string' && lastView.map.trim().length > 0))) {
      ev.preventDefault();
      ui.toggle({ kind: 'map' });
      return;
    }
    if (isContinuousRealTime() && !isFpsControls() && bound?.holdInput) {
      ev.preventDefault();
      const input = bound.holdInput;
      if (lastView?.movementMode === 'step') {
        if (input === 'forward' || input === 'back' || input === 'strafe_left' || input === 'strafe_right') {
          send({ action: 'play', command: `step ${input}` });
          return;
        }
        if (input === 'turn_left' || input === 'turn_right') {
          const turnDeg = typeof lastView?.turnStepDegrees === 'number' ? lastView.turnStepDegrees : 22.5;
          send({ action: 'play', command: `turn ${input === 'turn_left' ? -turnDeg : turnDeg}` });
          return;
        }
      }
      if (!heldContinuousKeys.has(ev.code)) {
        heldContinuousKeys.set(ev.code, input);
        send({ action: 'play', command: `hold ${input}` });
      }
      return;
    }
    // Non-continuous grid / overhead custom-rebound movement & look keys.
    if (!isContinuousRealTime() && lastView?.screen === 'play' && open === null && !overlay.hasModulePanel() && typeof lastView?.packs?.open !== 'number' && bound?.gridCommand
      && pageOwnsControl(lastView, bound.id)) {
      ev.preventDefault();
      send({ action: 'play', command: bound.gridCommand });
      return;
    }
    if (bound?.id === 'interact' && !isFpsControls() && lastView?.screen === 'play' && open === null && !overlay.hasModulePanel()) {
      ev.preventDefault();
      send({ action: 'play', command: 'use' });
      return;
    }
    if (bound?.id !== 'pause_clock') {
      return;
    }
    if (open !== null || overlay.hasModulePanel() || lastView?.screen !== 'play' || !isRealTimeClock()) {
      return;
    }
    ev.preventDefault();
    send({ action: 'pause' });
  };
  const onKeyUp = (ev) => {
    if (primaryFireKeyCode !== null && ev.code === primaryFireKeyCode) {
      primaryFireKeyCode = null;
      endPrimaryFire('key');
    }
    const input = heldContinuousKeys.get(ev.code);
    if (!input) {
      return;
    }
    heldContinuousKeys.delete(ev.code);
    send({ action: 'play', command: `release ${input}` });
  };
  const onBlur = () => {
    primaryFireKeyCode = null;
    endPrimaryFire(null);
    releasePointerLock();
    if (heldContinuousKeys.size > 0) {
      for (const input of heldContinuousKeys.values()) {
        send({ action: 'play', command: `release ${input}` });
      }
      heldContinuousKeys.clear();
    }
  };
  const onViewportMouseUp = (ev) => {
    onKeyUp(asKeyPress(ev));
  };
  const onViewportMouseDown = (ev) => {
    // While the mouse looks round, or with any but its first button, it presses keys.
    if (isPointerLocked() || ev.button !== 0) {
      onKeyDown(asKeyPress(ev));
      return;
    }
    clearButtonFocus();
    if (isFpsControls()) {
      ev.preventDefault();
      acquirePointerLock();
      return;
    }
    if (isOrthographicPick() && !dragDrop.isDragging()) {
      const rect = viewSurface.getBoundingClientRect?.();
      if (rect && rect.width > 0 && rect.height > 0) {
        const u = Math.max(0, Math.min(1, (ev.clientX - rect.left) / rect.width));
        const v = Math.max(0, Math.min(1, 1 - ((ev.clientY - rect.top) / rect.height)));
        send({ action: 'pick-viewport', u, v });
      }
    }
  };
  const hideBoardTooltip = () => {
    if (!boardTooltip.hidden) {
      boardTooltip.hidden = true;
    }
  };
  const lookupBoardHoverLabel = (projection, cellX, cellY) => {
    const objects = Array.isArray(projection?.objects) ? projection.objects : [];
    for (const obj of objects) {
      const ox = Number(obj?.x);
      const oy = Number(obj?.y);
      const ow = Math.max(1, Number(obj?.width ?? 1));
      const oh = Math.max(1, Number(obj?.height ?? 1));
      if (cellX >= ox && cellX < ox + ow && cellY >= oy && cellY < oy + oh) {
        const label = obj.name || obj.id;
        return obj.attached ? `${label} [${cellX}, ${cellY}] · held` : `${label} [${cellX}, ${cellY}]`;
      }
    }
    const actors = Array.isArray(projection?.actors) ? projection.actors : [];
    for (const actor of actors) {
      if (Number(actor?.x) === cellX && Number(actor?.y) === cellY) {
        return `${actor.name || actor.id} [${cellX}, ${cellY}]`;
      }
    }
    return null;
  };
  const onViewportHoverMove = (ev) => {
    if (!isOrthographicPick() || dragDrop.isDragging()) {
      hideBoardTooltip();
      return;
    }
    const grid = lastView?.camera?.orthoGrid;
    if (!grid) {
      hideBoardTooltip();
      return;
    }
    const rect = viewSurface.getBoundingClientRect?.();
    if (!rect || rect.width <= 0 || rect.height <= 0) {
      hideBoardTooltip();
      return;
    }
    const u = (ev.clientX - rect.left) / rect.width;
    const v = 1 - ((ev.clientY - rect.top) / rect.height);
    const det = (grid.duDx * grid.dvDy) - (grid.duDy * grid.dvDx);
    if (!Number.isFinite(det) || Math.abs(det) < 1e-8) {
      hideBoardTooltip();
      return;
    }
    const du = u - grid.u0;
    const dv = v - grid.v0;
    const cellX = Math.floor(((du * grid.dvDy) - (grid.duDy * dv)) / det);
    const cellY = Math.floor(((grid.duDx * dv) - (du * grid.dvDx)) / det);
    if (cellX < 0 || cellY < 0 || cellX >= grid.width || cellY >= grid.height) {
      hideBoardTooltip();
      return;
    }
    const label = lookupBoardHoverLabel(lastView, cellX, cellY);
    if (!label) {
      hideBoardTooltip();
      return;
    }
    boardTooltip.textContent = label;
    boardTooltip.hidden = false;
    const leftPx = Math.max(8, Math.min(rect.width - 140, (ev.clientX - rect.left) + 12));
    const topPx = Math.max(8, Math.min(rect.height - 32, (ev.clientY - rect.top) - 24));
    boardTooltip.style.left = `${Math.round(leftPx)}px`;
    boardTooltip.style.top = `${Math.round(topPx)}px`;
  };
  const onViewportWheel = (ev) => {
    if (ev.deltaY === 0) {
      return;
    }
    if (!isOrthographicPick()) {
      const turn = asKeyPress(ev);
      onKeyDown(turn);
      onKeyUp(turn);
      return;
    }
    ev.preventDefault();
    send({ action: 'play', command: ev.deltaY < 0 ? 'camera zoom in' : 'camera zoom out' });
  };
  const onPointerMove = (ev) => {
    if (!isFpsControls() || !isPointerLocked()) {
      return;
    }
    const dx = ev.movementX || 0;
    const dy = ev.movementY || 0;
    if (dx === 0 && dy === 0) {
      return;
    }
    pendingMouseDx += dx;
    pendingMouseDy += dy;
    if (!mouseLookRaf) {
      mouseLookRaf = window.requestAnimationFrame(flushMouseLook);
    }
  };
  const gamepadHeld = new Set();
  let gamepadFirePrev = false;
  let gamepadUsePrev = false;
  let gamepadRaf = 0;
  const pollGamepad = () => {
    if (isFpsControls() && navigator.getGamepads) {
      const pads = navigator.getGamepads();
      const pad = pads && Array.from(pads).find((p) => p && p.connected);
      if (pad) {
        const dead = 0.25;
        const lx = pad.axes[0] || 0;
        const ly = pad.axes[1] || 0;
        const rx = pad.axes[2] || 0;
        const ry = pad.axes[3] || 0;
        const want = new Set();
        if (ly < -dead) want.add('forward');
        if (ly > dead) want.add('back');
        if (lx < -dead) want.add('strafe_left');
        if (lx > dead) want.add('strafe_right');
        if (pad.buttons[0]?.pressed) want.add('jump');
        if (pad.buttons[6]?.pressed) want.add('pass_time');
        if (pad.buttons[10]?.pressed) want.add('sprint');
        for (const name of want) {
          if (!gamepadHeld.has(name)) {
            gamepadHeld.add(name);
            send({ action: 'play', command: `hold ${name}` });
          }
        }
        for (const name of Array.from(gamepadHeld)) {
          if (!want.has(name)) {
            gamepadHeld.delete(name);
            send({ action: 'play', command: `release ${name}` });
          }
        }
        if (Math.abs(rx) > dead) {
          send({ action: 'play', command: `turn ${+(rx * 3.0).toFixed(2)}` });
        }
        if (Math.abs(ry) > dead) {
          const invert = lastView?.camera?.invertY ? -1 : 1;
          send({ action: 'play', command: `pitch ${+(-ry * 2.5 * invert).toFixed(2)}` });
        }
        const fireDown = Boolean(pad.buttons[7]?.pressed);
        if (fireDown && !gamepadFirePrev) beginPrimaryFire('gamepad');
        if (!fireDown && gamepadFirePrev) endPrimaryFire('gamepad');
        gamepadFirePrev = fireDown;
        const useDown = Boolean(pad.buttons[2]?.pressed);
        if (useDown && !gamepadUsePrev) send({ action: 'play', command: 'use' });
        gamepadUsePrev = useDown;
      }
    } else if (gamepadHeld.size > 0) {
      for (const name of Array.from(gamepadHeld)) {
        send({ action: 'play', command: `release ${name}` });
      }
      gamepadHeld.clear();
    }
    gamepadRaf = window.requestAnimationFrame(pollGamepad);
  };
  gamepadRaf = window.requestAnimationFrame(pollGamepad);
  window.addEventListener('keydown', onKeyDown);
  window.addEventListener('keyup', onKeyUp);
  window.addEventListener('mouseup', onViewportMouseUp);
  window.addEventListener('blur', onBlur);
  viewSurface.addEventListener('mousedown', onViewportMouseDown);
  viewSurface.addEventListener('mousemove', onViewportHoverMove);
  viewSurface.addEventListener('mouseleave', hideBoardTooltip);
  viewSurface.addEventListener('wheel', onViewportWheel, { passive: false });
  document.addEventListener('mousemove', onPointerMove);
  document.addEventListener('pointerlockchange', onPointerLockChange);

  // After the page's own listeners, so that Escape closes what the page has open before it opens the menu.
  // The Game holds its own world while the menu is open, since saving needs it to run.
  let disposed = false;
  import('@rusty-engine/options-menu').then(({ addOptionsMenu }) => {
    if (disposed) {
      return;
    }
    menu = addOptionsMenu(root, {
      context,
      pauses: false,
      onOpen: () => {
        onBlur();
        syncOverlayPause();
      },
      onClose: syncOverlayPause,
      tabs: [
        { id: 'adventure', label: 'Adventure', when: overlay.hasAdventure, mount: (host) => host.append(overlay.adventure) },
        'game', 'video', 'sound', 'controls', 'modules',
      ],
      labels: { modules: 'Modules' },
      hide: ['clusteredLighting', 'gpuCulling', 'occlusionCulling'],
    });
  }).catch((error) => console.error('The options menu did not load.', error));

  let unsubscribe;
  const projection = context?.projection;
  if (projection?.subscribe !== undefined) {
    unsubscribe = projection.subscribe((envelope) => {
      if (envelope?.value !== undefined && envelope?.value !== null) {
        render(envelope.value);
      }
    });
  }

  return Object.freeze({
    dispose: () => {
      disposed = true;
      menu?.dispose();
      window.removeEventListener('keydown', onKeyDown);
      window.removeEventListener('keyup', onKeyUp);
      window.removeEventListener('mouseup', onViewportMouseUp);
      window.removeEventListener('blur', onBlur);
      viewSurface.removeEventListener('mousedown', onViewportMouseDown);
      viewSurface.removeEventListener('mousemove', onViewportHoverMove);
      viewSurface.removeEventListener('mouseleave', hideBoardTooltip);
      viewSurface.removeEventListener('wheel', onViewportWheel);
      document.removeEventListener('mousemove', onPointerMove);
      document.removeEventListener('pointerlockchange', onPointerLockChange);
      if (mouseLookRaf) {
        window.cancelAnimationFrame(mouseLookRaf);
        mouseLookRaf = 0;
      }
      if (gamepadRaf) {
        window.cancelAnimationFrame(gamepadRaf);
      }
      releasePointerLock();
      unsubscribe?.();
      resized.disconnect();
      removeAnchor?.();
      log.dispose();
      map.dispose();
      unsubSelection();
      combatOverlay.dispose();
      viewmodel.dispose();
      dragDrop.dispose();
      overlay.dispose();
      inventory.dispose();
      workbench.dispose();
      svgPaint.dispose();
      if (cursorMode !== 'unlocked') {
        cursorMode = 'unlocked';
        context?.ui?.setCursorMode?.('unlocked');
      }
      panel.remove();
      skinStyle.remove();
    },
  });
}
