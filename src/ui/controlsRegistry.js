/**
 * Standard gameplay controls catalog, mode-aware visibility, module customization
 * (`campaign.controls.hide` / `show` / `extra`), and runtime key lookup shared by
 * `main.js` and Options → Controls (`panels/overlays.js`).
 */

export const STANDARD_CONTROLS = [
  // Movement
  {
    id: 'move_forward',
    category: 'Movement',
    label: 'Move forward',
    defaultKey: 'KeyW',
    altKey: 'ArrowUp',
    modes: ['all'],
    holdInput: 'forward',
    gridCommand: 'forward',
  },
  {
    id: 'move_back',
    category: 'Movement',
    label: 'Move backward',
    defaultKey: 'KeyS',
    altKey: 'ArrowDown',
    modes: ['all'],
    holdInput: 'back',
    gridCommand: 'back',
  },
  {
    id: 'strafe_left',
    category: 'Movement',
    label: 'Strafe / Move left',
    defaultKey: 'KeyA',
    altKey: 'ArrowLeft',
    altInContinuous: false,
    modes: ['all'],
    holdInput: 'strafe_left',
    gridCommand: 'left',
  },
  {
    id: 'strafe_right',
    category: 'Movement',
    label: 'Strafe / Move right',
    defaultKey: 'KeyD',
    altKey: 'ArrowRight',
    altInContinuous: false,
    modes: ['all'],
    holdInput: 'strafe_right',
    gridCommand: 'right',
  },
  {
    id: 'turn_left',
    category: 'Movement',
    label: 'Turn left',
    defaultKey: 'KeyQ',
    altKey: 'ArrowLeft',
    modes: ['continuous_standard'],
    holdInput: 'turn_left',
  },
  {
    id: 'turn_right',
    category: 'Movement',
    label: 'Turn right',
    defaultKey: 'KeyE',
    altKey: 'ArrowRight',
    modes: ['continuous_standard'],
    holdInput: 'turn_right',
  },
  {
    id: 'turn_around',
    category: 'Movement',
    label: 'Turn around',
    defaultKey: 'KeyX',
    modes: ['grid'],
    gridCommand: 'around',
  },
  {
    id: 'look_up',
    category: 'Movement',
    label: 'Look up',
    defaultKey: 'PageUp',
    modes: ['continuous_standard'],
    holdInput: 'look_up',
  },
  {
    id: 'look_down',
    category: 'Movement',
    label: 'Look down',
    defaultKey: 'PageDown',
    modes: ['continuous_standard'],
    holdInput: 'look_down',
  },
  {
    id: 'sprint',
    category: 'Movement',
    label: 'Sprint (hold)',
    defaultKey: 'ShiftLeft',
    altKey: 'ShiftRight',
    modes: ['fps'],
    holdInput: 'sprint',
  },
  {
    id: 'jump',
    category: 'Movement',
    label: 'Jump',
    defaultKey: 'Space',
    modes: ['fps', 'continuous_standard'],
    holdInput: 'jump',
  },
  {
    id: 'fly_up',
    category: 'Movement',
    label: 'Fly up',
    defaultKey: 'KeyR',
    modes: ['continuous_standard'],
    holdInput: 'fly_up',
  },
  {
    id: 'fly_down',
    category: 'Movement',
    label: 'Fly down',
    defaultKey: 'KeyF',
    modes: ['continuous_standard'],
    holdInput: 'fly_down',
  },

  // Actions & Combat
  {
    id: 'interact',
    category: 'Actions',
    label: 'Interact / Use',
    defaultKey: 'KeyE',
    modes: ['fps'],
    command: 'use',
  },
  {
    id: 'primary_action',
    category: 'Actions',
    label: 'Primary fire / attack',
    defaultKey: 'ControlLeft',
    altKey: 'ControlRight',
    modes: ['fps'],
    description: 'Also triggered by Left Click while mouselook is locked.',
  },
  {
    id: 'mouselook',
    category: 'Actions',
    label: 'Toggle mouselook',
    defaultKey: 'KeyM',
    modes: ['fps'],
    description: 'Lock or unlock the mouse cursor (Esc also unlocks).',
  },
  {
    id: 'look',
    category: 'Actions',
    label: 'Look / Examine',
    defaultKey: 'KeyL',
    modes: ['grid'],
    gridCommand: 'look',
  },
  {
    id: 'pause_clock',
    category: 'Actions',
    label: 'Pause / Resume clock',
    defaultKey: 'Space',
    modes: ['realtime_non_continuous'],
  },
  {
    id: 'superhot_toggle',
    category: 'Actions',
    label: 'Toggle Superhot mode',
    defaultKey: 'KeyP',
    modes: ['fps', 'realtime'],
    command: 'superhot toggle',
    description: 'Time advances only while acting or holding Pass Time.',
  },
  {
    id: 'pass_time',
    category: 'Actions',
    label: 'Pass time (hold)',
    defaultKey: 'KeyT',
    modes: ['fps'],
    holdInput: 'pass_time',
  },
  {
    id: 'cycle_member',
    category: 'Actions',
    label: 'Next party member',
    defaultKey: 'Tab',
    modes: ['party_multi'],
  },

  // Squad & Fireteam (multi-member FPS / companion continuous-3D)
  {
    id: 'lead_1',
    category: 'Squad',
    label: 'Take point: Member 1',
    defaultKey: 'F1',
    modes: ['fps_party_multi'],
    command: 'lead 1',
  },
  {
    id: 'lead_2',
    category: 'Squad',
    label: 'Take point: Member 2',
    defaultKey: 'F2',
    modes: ['fps_party_multi'],
    command: 'lead 2',
  },
  {
    id: 'lead_3',
    category: 'Squad',
    label: 'Take point: Member 3',
    defaultKey: 'F3',
    modes: ['fps_party_multi'],
    command: 'lead 3',
  },
  {
    id: 'lead_4',
    category: 'Squad',
    label: 'Take point: Member 4',
    defaultKey: 'F4',
    modes: ['fps_party_multi'],
    command: 'lead 4',
  },
  {
    id: 'squad_follow',
    category: 'Squad',
    label: 'Squad: Follow formation',
    defaultKey: 'KeyZ',
    modes: ['fps_party_multi'],
    command: 'squad follow',
  },
  {
    id: 'squad_hold',
    category: 'Squad',
    label: 'Squad: Hold position',
    defaultKey: 'KeyX',
    modes: ['fps_party_multi'],
    command: 'squad hold',
  },
  {
    id: 'squad_engage',
    category: 'Squad',
    label: 'Squad: Engage hostiles',
    defaultKey: 'KeyC',
    modes: ['fps_party_multi'],
    command: 'squad engage',
  },
  {
    id: 'squad_focus',
    category: 'Squad',
    label: 'Squad: Focus crosshair target',
    defaultKey: 'KeyV',
    modes: ['fps_party_multi'],
    command: 'squad focus',
  },

  // Interface & Panels
  {
    id: 'inventory',
    category: 'Interface',
    label: 'Inventory / Pack',
    defaultKey: 'KeyI',
    modes: ['all'],
  },
  {
    id: 'spellbook',
    category: 'Interface',
    label: 'Spellbook',
    defaultKey: 'KeyB',
    modes: ['non_fps'],
  },
  {
    id: 'character_sheet',
    category: 'Interface',
    label: 'Character sheet',
    defaultKey: 'KeyC',
    modes: ['non_fps'],
  },
  {
    id: 'map',
    category: 'Interface',
    label: 'Automap',
    defaultKey: 'KeyM',
    modes: ['non_fps'],
  },
  {
    id: 'workbench',
    category: 'Interface',
    label: 'Authoring Workbench',
    defaultKey: 'F9',
    modes: ['all'],
  },
];

const SPECIAL_KEY_LABELS = {
  Space: 'Space',
  Tab: 'Tab',
  Enter: 'Enter',
  Escape: 'Esc',
  Backspace: 'Backspace',
  Delete: 'Del',
  ArrowUp: '↑',
  ArrowDown: '↓',
  ArrowLeft: '←',
  ArrowRight: '→',
  PageUp: 'PgUp',
  PageDown: 'PgDn',
  Home: 'Home',
  End: 'End',
  Insert: 'Ins',
  ShiftLeft: 'Left Shift',
  ShiftRight: 'Right Shift',
  ControlLeft: 'Left Ctrl',
  ControlRight: 'Right Ctrl',
  AltLeft: 'Left Alt',
  AltRight: 'Right Alt',
  Minus: '-',
  Equal: '=',
  BracketLeft: '[',
  BracketRight: ']',
  Backslash: '\\',
  Semicolon: ';',
  Quote: "'",
  Backquote: '`',
  Comma: ',',
  Period: '.',
  Slash: '/',
};

/** Formats a KeyboardEvent.code into a concise human-readable key badge. */
export function formatKeyCode(code) {
  if (!code) {
    return 'Unbound';
  }
  if (SPECIAL_KEY_LABELS[code]) {
    return SPECIAL_KEY_LABELS[code];
  }
  if (code.startsWith('Key') && code.length === 4) {
    return code.slice(3);
  }
  if (code.startsWith('Digit') && code.length === 6) {
    return code.slice(5);
  }
  if (code.startsWith('Numpad')) {
    return `Num ${code.slice(6)}`;
  }
  return code;
}

/** Computes active control context flags from the current projection. */
export function controlContextOf(view) {
  const inPlay = view?.screen === 'play' || view?.screen === 'combat';
  const continuous = Boolean(view?.position?.continuous);
  const fps = continuous && view?.camera?.controls === 'fps';
  const realtime = view?.clock?.mode === 'real_time' || view?.clock?.mode === 'superhot';
  const partyCount = Array.isArray(view?.party) ? view.party.length : 0;
  const companionsEnabled = Boolean(view?.squad?.companionsEnabled);
  return { inPlay, continuous, fps, realtime, partyCount, companionsEnabled };
}

function defaultVisibleInContext(ctrl, ctx) {
  if (!ctx.inPlay) {
    // On Title / Party screen, show standard core controls cleanly without FPS-only duplicates.
    return ctrl.modes.includes('all')
      || ctrl.modes.includes('grid')
      || ctrl.modes.includes('non_fps')
      || ctrl.modes.includes('realtime');
  }

  for (const mode of ctrl.modes) {
    if (mode === 'all') return true;
    if (mode === 'fps' && ctx.fps) return true;
    if (mode === 'non_fps' && !ctx.fps) return true;
    if (mode === 'continuous_standard' && ctx.continuous && !ctx.fps) return true;
    if (mode === 'grid' && !ctx.continuous) return true;
    if (mode === 'realtime' && ctx.realtime) return true;
    if (mode === 'realtime_non_continuous' && ctx.realtime && !ctx.continuous) return true;
    if (mode === 'party_multi' && !ctx.fps && ctx.partyCount > 1) return true;
    if (mode === 'fps_party_multi' && ctx.partyCount > 1 && (ctx.fps || ctx.companionsEnabled)) return true;
  }

  return false;
}

/**
 * Resolves the ordered list of visible, rebindable controls for the current view,
 * combining standard mode-aware defaults with `campaign.controls.hide`, `.show`,
 * `.extra`, and the player's persisted keybind overrides (`view.controls.bindings`).
 */
export function resolveControls(view) {
  const ctx = controlContextOf(view);
  const cfg = view?.controls ?? {};
  const bindings = (cfg.bindings && typeof cfg.bindings === 'object') ? cfg.bindings : {};
  const hideList = Array.isArray(cfg.hide) ? cfg.hide : [];
  const showList = Array.isArray(cfg.show) ? cfg.show : [];
  const hideAll = hideList.includes('*');
  const hideSet = new Set(hideList);
  const showSet = new Set(showList);

  const items = [];
  for (const ctrl of STANDARD_CONTROLS) {
    const forcedShow = showSet.has(ctrl.id);
    const forcedHide = !forcedShow && (hideSet.has(ctrl.id) || hideAll);
    const visible = forcedShow || (!forcedHide && defaultVisibleInContext(ctrl, ctx));
    if (!visible) {
      continue;
    }

    const hasOverride = Object.prototype.hasOwnProperty.call(bindings, ctrl.id);
    const code = hasOverride ? String(bindings[ctrl.id] ?? '') : ctrl.defaultKey;
    const isCustom = hasOverride && code !== ctrl.defaultKey;
    items.push({
      ...ctrl,
      isExtra: false,
      code,
      isCustom,
    });
  }

  const extra = Array.isArray(cfg.extra) ? cfg.extra : [];
  for (const ext of extra) {
    if (!ext?.id) {
      continue;
    }
    const defaultKey = String(ext.defaultKey ?? '');
    const hasOverride = Object.prototype.hasOwnProperty.call(bindings, ext.id);
    const code = hasOverride ? String(bindings[ext.id] ?? '') : defaultKey;
    const isCustom = hasOverride && code !== defaultKey;
    items.push({
      id: ext.id,
      category: ext.category || 'Module',
      label: ext.label || ext.id,
      description: ext.description || '',
      defaultKey,
      altKey: null,
      command: ext.command || null,
      holdInput: ext.holdInput || null,
      isExtra: true,
      code,
      isCustom,
    });
  }

  return items;
}

/**
 * Resolves the effective bound `KeyboardEvent.code` for a control ID in the current view
 * (respecting player overrides and falling back to its catalog default).
 */
export function activeKeyCode(view, id) {
  const bindings = view?.controls?.bindings;
  if (bindings && typeof bindings === 'object' && Object.prototype.hasOwnProperty.call(bindings, id)) {
    return String(bindings[id] ?? '');
  }
  const std = STANDARD_CONTROLS.find((c) => c.id === id);
  if (std) {
    return std.defaultKey;
  }
  const ext = Array.isArray(view?.controls?.extra) ? view.controls.extra.find((c) => c.id === id) : null;
  return ext ? String(ext.defaultKey ?? '') : '';
}

/**
 * Whether the page, not the Game's own key map, answers a standard control's
 * keys: the player rebound the control, or bound another to one of its default
 * keys. The Game yields by the same rule (GameCommands.IsKeyIntentOverridden),
 * so exactly one of the two acts on a press.
 */
export function pageOwnsControl(view, id) {
  const bindings = view?.controls?.bindings ?? {};
  if (Object.prototype.hasOwnProperty.call(bindings, id)) {
    return true;
  }
  const control = STANDARD_CONTROLS.find((c) => c.id === id);
  const defaults = [control?.defaultKey, control?.altKey].filter(Boolean).map((code) => code.toLowerCase());
  return Object.values(bindings).some((code) => defaults.includes(String(code).toLowerCase()));
}

/** Formatted display label for a control's active binding (for example `"E"` or `"F"`). */
export function activeKeyLabel(view, id) {
  return formatKeyCode(activeKeyCode(view, id));
}

/**
 * Builds a lookup map from `KeyboardEvent.code` to the resolved control entry for the
 * current view, honoring custom overrides first and adding untouched `altKey`s only when
 * no other active control claims that code.
 */
export function buildActiveKeyMap(view) {
  const ctx = controlContextOf(view);
  const resolved = resolveControls(view);
  const byCode = new Map();

  for (const ctrl of resolved) {
    if (ctrl.code && !byCode.has(ctrl.code)) {
      byCode.set(ctrl.code, ctrl);
    }
  }

  for (const ctrl of resolved) {
    if (!ctrl.isCustom && ctrl.altKey && !byCode.has(ctrl.altKey)) {
      if (ctx.continuous && ctrl.altInContinuous === false) {
        continue;
      }
      byCode.set(ctrl.altKey, ctrl);
    }
  }

  return byCode;
}
