// The controls a projection lists, as PlayerControlKeys gives them, for tests of the page.

/** Those the Game's own key map answers on a grid map until their keys change. */
const INTENTS = ['move_forward', 'move_back', 'strafe_left', 'strafe_right', 'turn_around', 'look', 'inventory'];

const STANDARD = [
  { id: 'move_forward', keys: ['KeyW', 'ArrowUp'], ways: 'fps free grid', holdInput: 'forward', gridCommand: 'forward' },
  { id: 'move_back', keys: ['KeyS', 'ArrowDown'], ways: 'fps free grid', holdInput: 'back', gridCommand: 'back' },
  { id: 'strafe_left', keys: ['KeyA'], onGrid: 'ArrowLeft', ways: 'fps free grid', holdInput: 'strafe_left', gridCommand: 'left' },
  { id: 'strafe_right', keys: ['KeyD'], onGrid: 'ArrowRight', ways: 'fps free grid', holdInput: 'strafe_right', gridCommand: 'right' },
  { id: 'turn_left', keys: ['KeyQ', 'ArrowLeft'], ways: 'free', holdInput: 'turn_left' },
  { id: 'turn_right', keys: ['KeyE', 'ArrowRight'], ways: 'free', holdInput: 'turn_right' },
  { id: 'turn_around', keys: ['KeyX'], ways: 'grid', gridCommand: 'around' },
  { id: 'look_up', keys: ['PageUp'], ways: 'free', holdInput: 'look_up' },
  { id: 'look_down', keys: ['PageDown'], ways: 'free', holdInput: 'look_down' },
  { id: 'sprint', keys: ['ShiftLeft', 'ShiftRight'], ways: 'fps', holdInput: 'sprint' },
  { id: 'jump', keys: ['Space'], ways: 'fps free', holdInput: 'jump' },
  { id: 'fly_up', keys: ['KeyR'], ways: 'free', holdInput: 'fly_up' },
  { id: 'fly_down', keys: ['KeyF'], ways: 'free', holdInput: 'fly_down' },
  { id: 'interact', keys: ['KeyE'], ways: 'fps', command: 'use' },
  { id: 'primary_action', keys: ['MousePrimary', 'ControlLeft'], ways: 'fps' },
  { id: 'mouselook', keys: ['KeyM'], ways: 'fps' },
  { id: 'look', keys: ['KeyL'], ways: 'grid', gridCommand: 'look' },
  { id: 'pause_clock', keys: ['Space'], ways: 'clock' },
  { id: 'superhot_toggle', keys: ['KeyP'], ways: 'fps free', command: 'superhot toggle' },
  { id: 'pass_time', keys: ['KeyT'], ways: 'fps', holdInput: 'pass_time' },
  { id: 'cycle_member', keys: ['Tab'], ways: 'free grid' },
  { id: 'lead_1', keys: ['F1'], ways: 'fps free', command: 'lead 1' },
  { id: 'lead_2', keys: ['F2'], ways: 'fps free', command: 'lead 2' },
  { id: 'lead_3', keys: ['F3'], ways: 'fps free', command: 'lead 3' },
  { id: 'lead_4', keys: ['F4'], ways: 'fps free', command: 'lead 4' },
  { id: 'squad_follow', keys: ['KeyZ'], ways: 'fps free', command: 'squad follow' },
  { id: 'squad_hold', keys: ['KeyX'], ways: 'fps free', command: 'squad hold' },
  { id: 'squad_engage', keys: ['KeyC'], ways: 'fps free', command: 'squad engage' },
  { id: 'squad_focus', keys: ['KeyV'], ways: 'fps free', command: 'squad focus' },
  { id: 'inventory', keys: ['KeyI'], ways: 'fps free grid' },
  { id: 'spellbook', keys: ['KeyB'], ways: 'free grid' },
  { id: 'character_sheet', keys: ['KeyC'], ways: 'free grid' },
  { id: 'map', keys: ['KeyM'], ways: 'free grid' },
  { id: 'workbench', keys: ['F9'], ways: 'fps free grid' },
];

const labelOf = (code) => (code ?? '').replace(/^(Key|Digit)/, '');

/**
 * `way` is 'fps', 'free' (a continuous area without mouselook) or 'grid';
 * `changes` gives controls the player's keys, each taken from who had it.
 */
export function keysOfPlay(way, changes = {}, extra = [], look = {}) {
  const taken = Object.values(changes).flat();
  const list = [...STANDARD.filter(({ ways }) => ways.split(' ').includes(way)), ...extra.map((control) => ({ ...control, isExtra: true }))]
    .map(({ ways, onGrid, ...control }) => {
      const own = [...control.keys, ...(onGrid && way === 'grid' ? [onGrid] : [])];
      const keys = changes[control.id] ?? own.filter((key) => !taken.includes(key));
      return {
        isExtra: false,
        ...control,
        keys,
        key: labelOf(keys[0]),
        pageOwns: !INTENTS.includes(control.id) || String(keys) !== String(own),
      };
    });
  return { list, mouseSpeed: 1, mouseInverted: false, ...look };
}
