import { element, button, selectBox } from '../dom.js';
import { leading } from '../table.js';

/** The movement pad and the commands that fit what the party is doing. Keys do the same through the product's key mappings. */
export function createControls(send, ui) {
  const play = (command) => () => send({ action: 'play', command });
  const padFirstPerson = [['↶', 'left', 'Turn left'], ['↑', 'forward', 'Forward'], ['↷', 'right', 'Turn right'],
    ['⟲', 'around', 'Turn around'], ['↓', 'back', 'Back'], ['◎', 'look', 'Look']];
  const padOverhead = [['←', 'west', 'Move west'], ['↑', 'north', 'Move north'], ['→', 'east', 'Move east'],
    ['◎', 'look', 'Look'], ['↓', 'south', 'Move south'], ['↻', 'around', 'Turn around']];
  let padMode = null;
  const pad = element('div', { class: 'gb-pad', role: 'group', 'aria-label': 'Movement' });
  const syncPad = (isOverhead) => {
    const mode = isOverhead ? 'overhead' : 'first_person';
    if (mode === padMode) return;
    padMode = mode;
    const spec = isOverhead ? padOverhead : padFirstPerson;
    pad.replaceChildren(...spec.map(([glyph, command, label]) => button(glyph, play(command), { title: label, 'aria-label': label })));
  };
  syncPad(false);
  const commands = element('div', { class: 'gb-commands' });
  const node = element('nav', { class: 'gb-panel gb-controls', 'aria-label': 'Controls', 'data-rusty-ui-interactive': '' }, pad, commands);
  let selectedAction = null;
  let selectedUnavailable = null;
  // Keep target IDs in click order.  Portion actions use that order to map
  // each authored portion to a target, and may intentionally repeat an ID.
  let selectedTargets = [];
  let selectedMoveKey = null;
  let previewMove = null;
  let selectedDecision = null;
  let lastView = null;
  const selectionListeners = new Set();

  const notifySelection = () => {
    for (const fn of selectionListeners) {
      fn();
    }
  };

  const text = (value, fallback = '') => value === undefined || value === null ? fallback : String(value);
  const cellText = (cell) => cell ? `(${cell.x},${cell.y})` : '';
  const budgetText = (budget) => Object.entries(budget ?? {})
    .map(([name, amount]) => `${name.split(':').at(-1)} ${amount}`)
    .join(' · ');
  // A fight member's value on the fight's track, e.g. "6/8".
  const memberValue = (member) => member?.value === undefined || member?.value === null
    ? ''
    : `${member.value}${member.max === undefined || member.max === null ? '' : `/${member.max}`}`;
  // The roll a post-roll choice would change, e.g. "Melee attack 9 + 2 = 11 vs 15: failure".
  const checkText = (check) => {
    const modifiers = (check.bonus ?? 0) + (check.modifier ?? 0);
    return `${check.name} ${check.roll}${modifiers ? ` ${modifiers < 0 ? '-' : '+'} ${Math.abs(modifiers)}` : ''} = ${check.total} vs ${check.target}: ${check.success ? 'success' : 'failure'}`;
  };

  const submitAction = (actorId, action, targets, path = undefined) => {
    send({ action: 'combat-action', actor: actorId, choice: action.id, targets, ...(path ? { path } : {}) });
  };

  const renderCombat = (view) => {
    const fight = view.fight ?? {};
    const decision = fight.decision ?? null;
    const members = fight.members ?? [];
    const actorId = decision?.actorId ?? fight.activeActorId ?? null;
    const actor = members.find((member) => member.id === actorId) ?? null;
    const turnActor = members.find((member) => member.id === (fight.turnActorId ?? fight.activeActorId)) ?? null;
    const actions = decision?.actions ?? [];
    const unavailableActions = decision?.unavailableActions ?? [];

    // A projection update may replace every button. Keep the presentation
    // selection only while it still belongs to this actor and decision.
    const actionStillValid = selectedAction && actions.some((choice) => choice.id === selectedAction);
    const unavailableStillValid = selectedUnavailable && unavailableActions.some((choice) => choice.id === selectedUnavailable);
    if (selectedDecision !== decision?.id || (!actionStillValid && !unavailableStillValid)) {
      selectedDecision = decision?.id ?? null;
      // Prefer first non-move action if available; otherwise pick the Move action so the tactical grid lights up right away!
      const preferred = actions.find((choice) => !choice.isMove) ?? actions[0] ?? null;
      selectedAction = preferred?.id ?? null;
      selectedUnavailable = null;
      selectedTargets = [];
      selectedMoveKey = null;
      previewMove = null;
    }
    const action = actions.find((choice) => choice.id === selectedAction) ?? null;
    const unavailable = unavailableActions.find((choice) => choice.id === selectedUnavailable) ?? null;
    const isTacticalMove = Boolean(action?.isMove && fight.presentation === 'tactical' && fight.field?.hasGrid);
    if (!isTacticalMove) {
      previewMove = null;
    } else if (previewMove && !(action.freeMoves ?? []).some((mv) => mv.destination.x === previewMove.destination.x && mv.destination.y === previewMove.destination.y)) {
      previewMove = null;
    }
    const targets = isTacticalMove ? [] : (action?.targets ?? []);
    const targetMode = action?.targetMode ?? 'one';
    const targetPhase = Number.isInteger(decision?.maximumTargets);
    // A normal action is one-target by default. Whole-side and authored
    // multi-target actions advertise their selection mode in the projection;
    // Core still commits the random cap and validates the final IDs.
    const maximumTargets = decision?.maximumTargets
      ?? (targetMode === 'all' || targetMode === 'maximum' ? targets.length
        : targetMode === 'portions' && action?.portionCount > 1 ? action.portionCount
          : 1);
    const commitsTargetCount = targetMode === 'maximum' && !targetPhase;
    const requiresAllTargets = targetMode === 'all';
    const isGroupTarget = targetMode === 'group';
    const fixedPortions = targetMode === 'portions' && action?.portionCount > 1;
    const autoSubmitSingle = (maximumTargets <= 1 || isGroupTarget)
      && !commitsTargetCount
      && !requiresAllTargets
      && !fixedPortions
      && !(action?.moves?.length);
    selectedTargets = selectedTargets.filter((target) => targets.some((choice) => choice.id === target));

    const heading = !actor
      ? 'Waiting for combat'
      : decision?.kind === 'interrupt'
        ? `Reaction: ${actor.name}`
        : decision?.kind === 'postroll'
          ? `Decision: ${actor.name}`
          : `${actor.name}'s turn`;
    const summary = element('div', { class: 'gb-combat-summary', 'aria-live': 'polite' },
      element('strong', {}, heading),
      ...(turnActor && turnActor.id !== actorId ? [element('span', { class: 'gb-muted' }, ` · during ${turnActor.name}'s turn`)] : []),
      ...(actor && memberValue(actor) ? [element('span', { class: 'gb-combat-stat' }, memberValue(actor))] : []),
      ...(actor && budgetText(actor.budget) ? [element('span', { class: 'gb-combat-budget' }, budgetText(actor.budget))] : []),
      ...(decision?.check ? [element('div', { class: 'gb-combat-check' }, checkText(decision.check))] : []));

    const control = actor && actor.side === 0 && actor.controller
      ? button(actor.controller === 'manual' ? 'Let AI control' : 'Take control', () => send({
        action: 'combat-control', actor: actor.id, mode: actor.controller === 'manual' ? 'auto' : 'manual',
      }), { 'data-focus-key': `combat:control:${actor.id}` })
      : null;

    // Sort Move actions cleanly first in tactical mode so "Move" feels like a first-class contemporary action.
    const orderedActions = fight.presentation === 'tactical'
      ? [...actions.filter((c) => c.isMove), ...actions.filter((c) => !c.isMove)]
      : actions;
    const actionButtons = orderedActions.map((choice) => button(
      `${choice.isMove ? '🦶 ' : ''}${choice.name}${Object.keys(choice.cost ?? {}).length ? ` · ${budgetText(choice.cost)}` : ''}${choice.spellCosts?.length ? ` · ${choice.spellCosts.map((cost) => `${cost.name} ${cost.cost}`).join(', ')}` : ''}`,
      () => {
        selectedAction = choice.id;
        selectedUnavailable = null;
        selectedTargets = [];
        selectedMoveKey = null;
        previewMove = null;
        render(view);
        notifySelection();
      },
      {
        'aria-pressed': String(choice.id === selectedAction && !selectedUnavailable),
        class: `${choice.isMove ? 'gb-move-action-btn ' : ''}${choice.id === selectedAction && !selectedUnavailable ? 'gb-selected' : ''}`.trim(),
        'data-focus-key': `combat:action:${choice.id}`,
        title: choice.actionId ?? choice.id,
      }));
    const unavailableButtons = unavailableActions.map((choice) => button(
      `${choice.name}${choice.range !== null && choice.range !== undefined ? ` (rng ${choice.range})` : ''} · ${choice.reason}`,
      () => {
        selectedAction = null;
        selectedUnavailable = choice.id;
        selectedTargets = [];
        selectedMoveKey = null;
        previewMove = null;
        render(view);
        notifySelection();
      },
      {
        'aria-pressed': String(choice.id === selectedUnavailable),
        class: `gb-action-unavailable${choice.id === selectedUnavailable ? ' gb-selected' : ''}`,
        'data-focus-key': `combat:unavail:${choice.id}`,
        title: choice.reason,
      }));

    // Tactical grid move guidance + optional button confirmation alongside clicking the square twice
    const tacticalMoveControls = isTacticalMove
      ? [
        element('span', { class: 'gb-combat-label' }, `Tactical Move (${(action.freeMoves ?? []).length} reachable squares)`),
        element('span', { class: 'gb-muted' }, previewMove
          ? `Path to (${previewMove.destination.x}, ${previewMove.destination.y}) · ${previewMove.cost} step${previewMove.cost === 1 ? '' : 's'}. Click that square again or Confirm.`
          : 'Click any highlighted square on the battlefield to preview path; click again to move.'),
        ...(previewMove ? [
          button(`Confirm move to (${previewMove.destination.x}, ${previewMove.destination.y})`, () => {
            submitAction(actorId, action, [], previewMove.path);
            previewMove = null;
            notifySelection();
          }, { class: 'gb-selected', 'data-focus-key': 'combat:move:confirm' }),
          button('Cancel path', () => {
            previewMove = null;
            render(view);
            notifySelection();
          }, { 'data-focus-key': 'combat:move:cancel' }),
        ] : []),
      ]
      : [];

    const distinctGroups = new Set(targets.map((target) => target.group ?? 0)).size;
    const targetButtons = action && targets.length > 0
      ? [element('span', { class: 'gb-combat-label' },
          `${fixedPortions
            ? 'Portion targets'
            : isGroupTarget ? 'Target group' : targetMode === 'all' ? 'All legal targets' : targetMode === 'maximum' && commitsTargetCount ? 'Potential targets' : 'Targets'}${!isGroupTarget && maximumTargets ? ` (${selectedTargets.length}/${maximumTargets}${fixedPortions ? '' : ' max'})` : ''}`),
        ...targets.map((target) => button(
          `${distinctGroups > 1 ? `[G${(target.group ?? 0) + 1}] ` : ''}${target.name}${target.track === null || target.track === undefined ? '' : ` · ${target.track}`}${fixedPortions && selectedTargets.filter((id) => id === target.id).length > 0 ? ` ×${selectedTargets.filter((id) => id === target.id).length}` : ''}`,
          () => {
            selectedMoveKey = null;
            if (isGroupTarget) {
              const groupIds = targets.filter((t) => (t.group ?? 0) === (target.group ?? 0)).map((t) => t.id);
              selectedTargets = groupIds;
              if (autoSubmitSingle && selectedTargets.length > 0) {
                submitAction(actorId, action, [...selectedTargets]);
                return;
              }
              render(view);
              return;
            }
            const selectedIndex = selectedTargets.lastIndexOf(target.id);
            if (fixedPortions && selectedTargets.length < maximumTargets) {
              // Each click assigns one authored portion. Repeated IDs are
              // meaningful here, so a selected target can be clicked again.
              selectedTargets = [...selectedTargets, target.id];
            } else if (selectedIndex >= 0) {
              // Remove one allocation. Clear targets resets the whole
              // allocation when a portion target was chosen too many times.
              selectedTargets = [
                ...selectedTargets.slice(0, selectedIndex),
                ...selectedTargets.slice(selectedIndex + 1),
              ];
            } else if (maximumTargets <= 1) {
              selectedTargets = [target.id];
            } else if (selectedTargets.length < maximumTargets) {
              selectedTargets = [...selectedTargets, target.id];
            }

            if (autoSubmitSingle && selectedTargets.length > 0) {
              submitAction(actorId, action, [...selectedTargets]);
              return;
            }

            render(view);
          },
          {
            'aria-pressed': String(selectedTargets.includes(target.id)),
            class: `${target.defeated ? 'gb-down ' : ''}${selectedTargets.includes(target.id) ? 'gb-selected' : ''}`,
            'data-focus-key': `combat:target:${target.id}`,
            title: target.id,
          })),
        ...(selectedTargets.length > 0 ? [button('Clear targets', () => {
          selectedTargets = [];
          selectedMoveKey = null;
          render(view);
        }, { 'data-focus-key': `combat:clear-targets:${action.id}` })] : [])]
      : [];
    const allTargetsReady = !requiresAllTargets || selectedTargets.length === targets.length;
    const portionsReady = !fixedPortions || selectedTargets.length === maximumTargets;
    const useReady = action
      && !isTacticalMove
      && (commitsTargetCount || targets.length === 0 || (selectedTargets.length > 0 && allTargetsReady && portionsReady));
    const submittedTargets = commitsTargetCount ? [] : [...selectedTargets];
    const moveTargetIds = (move) => Array.isArray(move.targetIds) ? move.targetIds : [];
    const moveKey = (move) => `${moveTargetIds(move).join(',')}:${cellText(move.destination)}:${(move.path ?? []).map((cell) => `${cell.x},${cell.y}`).join(';')}`;
    const selectedMoveTarget = action && !commitsTargetCount && selectedTargets.length > 0
      ? selectedTargets[0]
      : null;
    const availableMoves = action && selectedMoveTarget !== null
      ? (action.moves ?? []).filter((move) => moveTargetIds(move).includes(selectedMoveTarget))
      : [];
    if (selectedMoveKey !== null && !availableMoves.some((move) => moveKey(move) === selectedMoveKey)) {
      selectedMoveKey = null;
    }
    const selectedPath = availableMoves.find((move) => moveKey(move) === selectedMoveKey)?.path;
    const useLabel = commitsTargetCount
      ? `Commit ${action?.name ?? 'action'} (roll target count)`
      : targets.length === 0 ? `Use ${action?.name ?? 'action'}`
        : `Use ${action?.name ?? 'action'} (${selectedTargets.length}${requiresAllTargets || fixedPortions ? `/${fixedPortions ? maximumTargets : targets.length}` : ''})`;
    const use = useReady
      ? [button(useLabel, () => submitAction(actorId, action, submittedTargets, selectedPath), {
        'data-focus-key': `combat:use:${action.id}`,
      })]
      : [];
    const moves = availableMoves.map((move, index) => button(
      `Path ${cellText(move.destination)}${move.cost === undefined ? '' : ` · ${move.cost}`}`,
      () => {
        const key = moveKey(move);
        selectedMoveKey = selectedMoveKey === key ? null : key;
        render(view);
      },
      {
        'aria-pressed': String(selectedMoveKey === moveKey(move)),
        class: selectedMoveKey === moveKey(move) ? 'gb-selected' : '',
        'data-focus-key': `combat:move:${index}:${cellText(move.destination)}`,
      }));
    const options = (decision?.options ?? []).map((option) => button(option.name, () => send({
      action: 'combat-decide', decision: decision.id, option: option.id,
    }), { 'data-focus-key': `combat:option:${option.id}` }));
    const decline = decision?.options?.length && (decision.kind === 'interrupt' || decision.kind === 'postroll')
      ? [button('Decline', () => send({ action: 'combat-decide', decision: decision.id }), { 'data-focus-key': `combat:decline:${decision.id}` })]
      : [];
    const end = decision?.canEndTurn && actorId
      ? [button('End turn', () => send({ action: 'combat-end-turn', actor: actorId }), { 'data-focus-key': `combat:end:${actorId}` })]
      : [];
    const skip = fight.done
      ? button('Continue', () => send({ action: 'continue' }), { 'data-focus-key': 'combat:continue' })
      : element('span', { class: 'gb-muted' }, decision ? 'Choose a combat decision.' : 'Combat is advancing.');

    const body = [summary,
      ...(control ? [control] : []),
      ...(actionButtons.length || unavailableButtons.length
        ? [element('span', { class: 'gb-combat-label' }, 'Actions'), ...actionButtons, ...unavailableButtons]
        : []),
      ...tacticalMoveControls,
      ...targetButtons,
      ...use,
      ...(moves.length && !isTacticalMove ? [element('span', { class: 'gb-combat-label' }, 'Movement'), ...moves] : []),
      ...(options.length ? [element('span', { class: 'gb-combat-label' }, 'Choices'), ...options, ...decline] : []),
      ...end,
      skip];
    const active = document.activeElement;
    const focusKey = commands.contains(active) ? active?.getAttribute('data-focus-key') : null;
    commands.replaceChildren(...body);
    if (focusKey) {
      [...commands.querySelectorAll('[data-focus-key]')]
        .find((candidate) => candidate.getAttribute('data-focus-key') === focusKey)
        ?.focus({ preventScroll: true });
    }
  };

  const pickTarget = (targetId) => {
    if (!lastView || lastView.screen !== 'combat') {
      return;
    }

    const decision = lastView.fight?.decision;
    const actions = decision?.actions ?? [];
    if (!actions.length) {
      return;
    }

    // Prefer the currently selected action if it can target this foe, else pick the first action that can.
    let action = actions.find((choice) => choice.id === selectedAction && (choice.targets ?? []).some((t) => t.id === targetId));
    if (!action) {
      action = actions.find((choice) => (choice.targets ?? []).some((t) => t.id === targetId));
      if (!action) {
        return;
      }
      selectedAction = action.id;
      selectedTargets = [];
      selectedMoveKey = null;
    }

    const targetMode = action.targetMode ?? 'one';
    const targetPhase = Number.isInteger(decision?.maximumTargets);
    const maximumTargets = decision?.maximumTargets
      ?? (targetMode === 'all' || targetMode === 'maximum' ? (action.targets ?? []).length
        : targetMode === 'portions' && action.portionCount > 1 ? action.portionCount
          : 1);
    const commitsTargetCount = targetMode === 'maximum' && !targetPhase;
    const requiresAllTargets = targetMode === 'all';
    const isGroupTarget = targetMode === 'group';
    const fixedPortions = targetMode === 'portions' && action.portionCount > 1;
    const autoSubmitSingle = (maximumTargets <= 1 || isGroupTarget)
      && !commitsTargetCount
      && !requiresAllTargets
      && !fixedPortions
      && !(action.moves?.length);

    if (isGroupTarget) {
      const clicked = (action.targets ?? []).find((t) => t.id === targetId);
      const groupIds = clicked
        ? (action.targets ?? []).filter((t) => (t.group ?? 0) === (clicked.group ?? 0)).map((t) => t.id)
        : [targetId];
      selectedTargets = groupIds;
      if (autoSubmitSingle) {
        submitAction(decision.actorId ?? lastView.fight?.activeActorId, action, [...groupIds]);
        return;
      }
      render(lastView);
      return;
    }

    if (fixedPortions && selectedTargets.length < maximumTargets) {
      selectedTargets = [...selectedTargets, targetId];
    } else if (maximumTargets <= 1) {
      selectedTargets = [targetId];
    } else if (!selectedTargets.includes(targetId) && selectedTargets.length < maximumTargets) {
      selectedTargets = [...selectedTargets, targetId];
    }

    if (autoSubmitSingle) {
      submitAction(decision.actorId ?? lastView.fight?.activeActorId, action, [targetId]);
      return;
    }

    render(lastView);
  };

  const render = (view) => {
    lastView = view;
    const combat = view.screen === 'combat';
    const asking = Boolean(view.ask);
    const busy = Boolean(view.shop || view.temple || view.training || view.tavern || view.vault || asking);
    // A waiting menu, ask, shop, temple or trainer takes a choice first; only Look still works.
    const choosing = (view.menu ?? []).length > 0;
    // At a hosted table only the leader moves the party; anyone may look.
    const follower = !leading(view);
    // Hide the movement pad during combat so actions and targets get the full panel width.
    syncPad(view.position?.view === 'overhead');
    pad.hidden = combat;
    for (const control of pad.children) {
      const looking = control.getAttribute('aria-label') === 'Look';
      control.disabled = combat || Boolean(view.ended) || ((busy || choosing || follower) && !looking);
    }
    pad.title = follower ? 'The leader moves the party' : '';

    if (combat) {
      renderCombat(view);
      return;
    }

    // The leader may pass the lead to anyone here.
    const others = (view.table?.seats ?? []).filter((seat) => seat.connected && seat.member !== view.you);
    const passLead = view.table && leading(view) && others.length
      ? [selectBox({ 'aria-label': 'Pass the lead', 'data-focus-key': 'controls:pass-lead' },
        element('option', { value: '' }, 'Pass lead…'),
        ...others.map((seat) => element('option', { value: String(seat.member) }, seat.name)))]
      : [];
    passLead.forEach((select) => select.addEventListener('change', () => {
      if (select.value) {
        send({ action: 'pass-lead', to: Number(select.value) });
      }
    }));
    const adjacentActors = (!busy && !choosing && !view.ended)
      ? (view.actors ?? []).filter((actor) => actor.adjacent)
      : [];
    const hasRecipes = (view.recipes ?? []).some((recipe) => recipe.available);
    commands.replaceChildren(
      ...passLead,
      button('Status', play('status')),
      ...adjacentActors.map((actor) => button(`Talk: ${actor.name}`, play(`talk ${actor.id}`), { title: `Talk to ${actor.name} (${actor.direction})` })),
      ...(busy || choosing ? [] : [button('Search', play('search'))]),
      ...(!busy && !choosing && !view.ended && hasRecipes ? [button('Craft', () => ui.toggle({ kind: 'craft' }), { title: 'Mix and craft recipes' })] : []),
      ...(!busy && !choosing && view.strandedHere?.length ? [button(`Recover (${view.strandedHere.length})`, play('recover'))] : []),
      ...(view.party?.length ? [button('Party', () => ui.toggle({ kind: 'member', index: 0 }))] : []),
      ...(view.party?.length ? [button('Inventory', () => send({ action: 'inventory', member: typeof view.packs?.open === 'number' ? null : 0 }), { title: 'Gear and pack (I)' })] : []),
      ...(asking ? [button('Bye', play('bye'))] : busy ? [button('Leave', play('leave'))] : []));
  };

  const getSelection = () => {
    const decision = lastView?.fight?.decision ?? null;
    const action = (decision?.actions ?? []).find((choice) => choice.id === selectedAction) ?? null;
    const unavailableAction = (decision?.unavailableActions ?? []).find((choice) => choice.id === selectedUnavailable) ?? null;
    return { action, unavailableAction, selectedTargets: [...selectedTargets], previewMove };
  };

  const setPreviewMove = (move) => {
    previewMove = move ?? null;
    if (lastView) render(lastView);
    notifySelection();
  };

  const confirmMove = (move) => {
    const decision = lastView?.fight?.decision;
    const action = (decision?.actions ?? []).find((choice) => choice.id === selectedAction);
    if (!decision || !action || !move?.path?.length) return;
    previewMove = null;
    submitAction(decision.actorId ?? lastView.fight?.activeActorId, action, [], move.path);
    notifySelection();
  };

  const onSelectionChange = (fn) => {
    selectionListeners.add(fn);
    return () => selectionListeners.delete(fn);
  };

  return { node, render, pickTarget, getSelection, setPreviewMove, confirmMove, onSelectionChange };
}
