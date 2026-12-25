/**
 * The keys of play, as the projection lists them (`view.controls.list`): the
 * controls there are now and the keys the player has for each, which the
 * Engine's options menu lets them change. Keys go by `KeyboardEvent.code`; a
 * mouse button or the wheel has a name of the same kind (`MousePrimary`,
 * `WheelUp`).
 */

const MOUSE_BUTTONS = ['MousePrimary', 'MouseMiddle', 'MouseSecondary', 'MouseBack', 'MouseForward'];

const listOf = (view) => view?.controls?.list ?? [];
const controlOf = (view, id) => listOf(view).find((control) => control.id === id);

/** Whether a key is for a control. */
export function isKeyOf(view, id, code) {
  return controlOf(view, id)?.keys.includes(code) ?? false;
}

/** The name of a control's key for a prompt; empty where it has none. */
export function activeKeyLabel(view, id) {
  const control = controlOf(view, id);
  return control?.keys.length ? control.key : '';
}

/**
 * Whether the page, not the Game's own key map, answers a control's keys. The
 * Game yields by the same rule (PlayerControlKeys.PageOwns), so exactly one of
 * the two acts on a press.
 */
export function pageOwnsControl(view, id) {
  return controlOf(view, id)?.pageOwns ?? false;
}

/** The control each key is for. */
export function buildActiveKeyMap(view) {
  const byCode = new Map();
  for (const control of listOf(view)) {
    for (const code of control.keys) {
      if (!byCode.has(code)) {
        byCode.set(code, control);
      }
    }
  }
  return byCode;
}

/** A mouse button or a turn of the wheel as the key press it counts as. */
export function asKeyPress(ev) {
  return {
    code: ev.type === 'wheel' ? (ev.deltaY < 0 ? 'WheelUp' : 'WheelDown') : MOUSE_BUTTONS[ev.button],
    target: ev.target,
    repeat: false,
    ctrlKey: ev.ctrlKey,
    shiftKey: ev.shiftKey,
    altKey: ev.altKey,
    metaKey: ev.metaKey,
    preventDefault: () => ev.preventDefault(),
  };
}
