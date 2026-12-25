import { element, button, selectBox } from '../dom.js';
import { leading, votersFor } from '../table.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgIcon(paths) {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('fill', 'none');
  svg.setAttribute('stroke', 'currentColor');
  svg.setAttribute('stroke-width', '1.6');
  svg.setAttribute('stroke-linecap', 'round');
  svg.setAttribute('stroke-linejoin', 'round');
  svg.setAttribute('aria-hidden', 'true');
  for (const d of paths) {
    const path = document.createElementNS(SVG_NS, 'path');
    path.setAttribute('d', d);
    svg.append(path);
  }
  return svg;
}

const ICONS = {
  // Scroll / summary lines
  status: () => svgIcon(['M3 3h10v10H3z', 'M5.5 6h5', 'M5.5 8.5h5', 'M5.5 11h3']),
  // Magnifying glass
  search: () => svgIcon(['M7 11.5a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z', 'M10.5 10.5L14 14']),
  // Alchemy flask / beaker
  craft: () => svgIcon(['M6 2.5h4', 'M7 2.5v3.2L3.5 12.2A1.2 1.2 0 0 0 4.6 14h6.8a1.2 1.2 0 0 0 1.1-1.8L9 5.7V2.5', 'M5.2 10.5h5.6']),
  // Open book / codex
  codex: () => svgIcon(['M2.2 3.4h4.3A1.5 1.5 0 0 1 8 4.9v8.4a1.4 1.4 0 0 0-1.4-1.2H2.2z', 'M13.8 3.4H9.5A1.5 1.5 0 0 0 8 4.9v8.4a1.4 1.4 0 0 1 1.4-1.2h4.4z']),
  // Party / shield-person
  party: () => svgIcon(['M8 6.5a2.3 2.3 0 1 0 0-4.6 2.3 2.3 0 0 0 0 4.6z', 'M3.2 13.5c.4-2.6 2.2-4 4.8-4s4.4 1.4 4.8 4']),
  // Spellbook / magic star book
  spellbook: () => svgIcon(['M3 2.5h8.5A1.5 1.5 0 0 1 13 4v9.5H4.5A1.5 1.5 0 0 1 3 12z', 'M8 5.4v4.2', 'M5.9 7.5h4.2']),
  // Backpack / inventory
  inventory: () => svgIcon(['M5.5 5V3.8A1.8 1.8 0 0 1 7.3 2h1.4a1.8 1.8 0 0 1 1.8 1.8V5', 'M3.5 5h9a1.5 1.5 0 0 1 1.5 1.5v6A1.5 1.5 0 0 1 12.5 14h-9A1.5 1.5 0 0 1 2 12.5v-6A1.5 1.5 0 0 1 3.5 5z', 'M5.5 9h5']),
};

function iconButton(iconKey, label, title, onClick) {
  const btn = element('button', {
    type: 'button',
    class: 'gb-tab gb-icon-btn',
    title,
    'aria-label': label,
  }, ICONS[iconKey]());
  btn.addEventListener('click', onClick);
  return btn;
}

/**
 * The log under the view: the story so far as a page of text, the notes the
 * last action left, the waiting menu as numbered choices, and the command line.
 * Standard exploration utilities (Status, Search, Craft, Party, Inventory, and
 * hosted Pass lead) live as compact icon controls on the Journal header row,
 * freeing the bottom-right Context panel for module-driven HUD and actions.
 */
export function createLog(send, ui) {
  let showing = 'log';
  let promptOpen = false;
  let read = 0;
  let lastView = null;
  const play = (command) => () => send({ action: 'play', command });

  const tab = element('button', { type: 'button', class: 'gb-tab' });
  const chatTab = element('button', { type: 'button', class: 'gb-tab', hidden: '' });

  const statusBtn = iconButton('status', 'Status', 'Party status', play('status'));
  const searchBtn = iconButton('search', 'Search', 'Search nearby', play('search'));
  const codexBtn = iconButton('codex', 'Codex', 'Codex & quest notes', () => ui?.toggle({ kind: 'codex' }));
  const craftBtn = iconButton('craft', 'Craft', 'Mix and craft recipes', () => ui?.toggle({ kind: 'craft' }));
  const partyBtn = iconButton('party', 'Party', 'Party and character sheets (C)', () => {
    const idx = Math.max(0, Number(lastView?.slices?.hotbar?.active_member ?? 1) - 1);
    ui?.toggle({ kind: 'member', index: idx });
  });
  const spellbookBtn = iconButton('spellbook', 'Spellbook', 'Spellbook (B)', () => ui?.toggle({ kind: 'spellbook' }));
  const inventoryBtn = iconButton('inventory', 'Inventory', 'Gear and pack (I)', () => {
    const activeIdx = Math.max(0, Number(lastView?.slices?.hotbar?.active_member ?? 1) - 1);
    const openMember = typeof lastView?.packs?.open === 'number' ? null : activeIdx;
    send({ action: 'inventory', member: openMember });
  });
  const passLeadSlot = element('span', { class: 'gb-toolbar-slot', hidden: '' });
  const toolbar = element('div', { class: 'gb-journal-tools', role: 'toolbar', 'aria-label': 'Exploration tools' },
    passLeadSlot, statusBtn, searchBtn, codexBtn, craftBtn, spellbookBtn, partyBtn, inventoryBtn);

  let logCollapsed = false;
  const collapseBtn = element('button', {
    type: 'button',
    class: 'gb-tab gb-log-collapse-btn',
    title: 'Collapse or expand journal height',
    'aria-label': 'Collapse or expand journal',
    'aria-pressed': 'false',
  }, '▾');
  const cmdToggle = element('button', {
    type: 'button',
    class: 'gb-tab gb-cmd-toggle',
    title: 'Toggle command line (/)',
    'aria-label': 'Toggle command line',
    'aria-pressed': 'false',
  }, '>_');
  const tabs = element('div', { class: 'gb-tabs' }, tab, chatTab, element('span', { class: 'gb-spacer' }), toolbar, collapseBtn, cmdToggle);

  const switchTo = (which) => {
    showing = which;
    shown = '';
    if (lastView) {
      render(lastView);
    }
  };
  tab.addEventListener('click', () => switchTo('log'));
  chatTab.addEventListener('click', () => switchTo('chat'));
  const page = element('div', { class: 'gb-page', id: 'rusty-tales-log', 'aria-live': 'polite', 'data-rusty-ui-interactive': '' });
  // The command line lives outside the re-rendered page so typing survives updates.
  // Tucked behind the `>_` toggle (or `/` key) by default so play feels like a game, not a terminal.
  const command = element('input', { 'aria-label': 'Console command', placeholder: 'type a command (e.g. equip party1 A1, search, status, help)', autocomplete: 'off' });
  const history = [];
  let historyCursor = -1;
  const setPromptOpen = (open, focus = false) => {
    promptOpen = open;
    cmdToggle.setAttribute('aria-pressed', String(promptOpen));
    prompt.hidden = !promptOpen || showing === 'chat';
    if (focus && !prompt.hidden) {
      command.focus();
    }
  };
  cmdToggle.addEventListener('click', () => setPromptOpen(!promptOpen, !promptOpen));
  command.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && command.value.trim().length > 0) {
      const text = command.value.trim();
      if (history[history.length - 1] !== text) {
        history.push(text);
        if (history.length > 50) history.shift();
      }
      historyCursor = -1;
      send({ action: 'console', command: text });
      command.value = '';
    } else if (event.key === 'ArrowUp' && history.length > 0) {
      event.preventDefault();
      historyCursor = historyCursor < 0 ? history.length - 1 : Math.max(0, historyCursor - 1);
      command.value = history[historyCursor];
    } else if (event.key === 'ArrowDown' && historyCursor >= 0) {
      event.preventDefault();
      historyCursor = historyCursor + 1 < history.length ? historyCursor + 1 : -1;
      command.value = historyCursor < 0 ? '' : history[historyCursor];
    } else if (event.key === 'Escape') {
      setPromptOpen(false);
      command.blur();
    }
  });
  const onGlobalKey = (event) => {
    if (event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey || ui?.isMenuOpen?.()) {
      return;
    }
    const target = event.target;
    if (target instanceof HTMLElement && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable)) {
      return;
    }
    if (lastView?.screen === 'play' || lastView?.screen === 'combat') {
      if (showing === 'log') {
        event.preventDefault();
        event.stopImmediatePropagation?.();
        setPromptOpen(true, true);
      } else if (showing === 'chat') {
        event.preventDefault();
        event.stopImmediatePropagation?.();
        if (!say.value) {
          say.value = '/';
        }
        say.focus();
      }
    }
  };
  window.addEventListener('keydown', onGlobalKey);
  // While the command line is open it keeps the keyboard. A click on a HUD button (the clock, a
  // journal tool) leaves focus on that button, where typed letters are gameplay hotkeys (#11858),
  // so the next command would be lost and its w/a/d/e move or turn the party (#11966). A click
  // that opened a panel or moved focus itself keeps it, a click inside a panel keeps the panel's
  // keys, and a click on the view gives play the keys.
  const onDocumentClick = (event) => {
    const clicked = event.target instanceof Element ? event.target.closest('button') : null;
    if (!clicked || clicked === cmdToggle || !promptOpen || prompt.hidden || !ui?.isHudControl?.(clicked)) {
      return;
    }
    // At once, after the button's own handler: Chromium runs input ahead of timers, so a deferred
    // refocus lost the first letter typed straight after the click.
    const active = document.activeElement;
    const untouched = active === clicked || active === null || active === document.body;
    if (untouched && !ui?.isOpen?.()) {
      command.focus({ preventScroll: true });
    }
  };
  document.addEventListener('click', onDocumentClick);
  const prompt = element('label', { class: 'gb-prompt', hidden: '' }, element('span', {}, '>_'), command);
  const say = element('input', { 'aria-label': 'Chat or slash command', placeholder: 'chat with the table, or /command (e.g. /equip party1 C5, /combatmode auto, /help)', autocomplete: 'off', maxlength: '1000' });
  const sayHistory = [];
  let sayCursor = -1;
  say.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && say.value.trim().length > 0) {
      const text = say.value.trim();
      if (sayHistory[sayHistory.length - 1] !== text) {
        sayHistory.push(text);
        if (sayHistory.length > 50) sayHistory.shift();
      }
      sayCursor = -1;
      if (text.startsWith('/')) {
        const cmd = text.slice(1).trim();
        if (cmd.length > 0) {
          send({ action: 'console', command: cmd });
        }
      } else {
        send({ action: 'chat', text });
      }
      say.value = '';
    } else if (event.key === 'ArrowUp' && sayHistory.length > 0) {
      event.preventDefault();
      sayCursor = sayCursor < 0 ? sayHistory.length - 1 : Math.max(0, sayCursor - 1);
      say.value = sayHistory[sayCursor];
    } else if (event.key === 'ArrowDown' && sayCursor >= 0) {
      event.preventDefault();
      sayCursor = sayCursor + 1 < sayHistory.length ? sayCursor + 1 : -1;
      say.value = sayCursor < 0 ? '' : sayHistory[sayCursor];
    }
  });
  const sayPrompt = element('label', { class: 'gb-prompt', hidden: '' }, element('span', {}, 'Chat:'), say);
  const node = element('section', { class: 'gb-panel gb-log', 'aria-label': 'Log', 'data-rusty-ui-interactive': '' }, tabs, page, prompt, sayPrompt);
  collapseBtn.addEventListener('click', () => {
    logCollapsed = !logCollapsed;
    node.dataset.logCollapsed = logCollapsed ? 'true' : 'false';
    collapseBtn.textContent = logCollapsed ? '▴' : '▾';
    collapseBtn.setAttribute('aria-pressed', String(logCollapsed));
  });
  let shown = '';
  let shownPassLead = '';
  // The newest line stays in sight when the page changes size, unless the player scrolled back to read.
  let following = true;
  page.addEventListener('scroll', () => {
    following = page.scrollTop + page.clientHeight >= page.scrollHeight - 4;
  });
  const resized = new ResizeObserver(() => {
    if (following) {
      page.scrollTop = page.scrollHeight;
    }
  });
  resized.observe(page);

  const renderToolbar = (view, combat) => {
    const hideTools = combat || showing === 'chat';
    toolbar.hidden = hideTools;
    if (hideTools) {
      return;
    }

    const busy = Boolean(view.busy);
    const hasRecipes = (view.recipes ?? []).some((recipe) => recipe.available);
    const hasCodex = Boolean(view.codex?.length);
    const hasParty = Boolean(view.party?.length);
    const hasSpells = (view.party ?? []).some((m) => (m.spells?.length ?? 0) > 0 || (m.castable?.length ?? 0) > 0);

    searchBtn.hidden = busy;
    codexBtn.hidden = !hasCodex;
    craftBtn.hidden = busy || Boolean(view.ended) || !hasRecipes;
    spellbookBtn.hidden = !hasParty || !hasSpells;
    partyBtn.hidden = !hasParty;
    inventoryBtn.hidden = !hasParty;
    inventoryBtn.setAttribute('aria-pressed', String(typeof view.packs?.open === 'number'));

    const others = (view.table?.seats ?? []).filter((seat) => seat.connected && seat.member !== view.you);
    const canPassLead = Boolean(view.table && leading(view) && others.length);
    const passKey = canPassLead ? JSON.stringify(others.map((s) => [s.member, s.name])) : '';
    if (passKey !== shownPassLead) {
      shownPassLead = passKey;
      if (canPassLead) {
        const select = selectBox({ 'aria-label': 'Pass the lead', 'data-focus-key': 'controls:pass-lead' },
          element('option', { value: '' }, 'Pass lead…'),
          ...others.map((seat) => element('option', { value: String(seat.member) }, seat.name)));
        select.addEventListener('change', () => {
          if (select.value) {
            send({ action: 'pass-lead', to: Number(select.value) });
          }
        });
        passLeadSlot.replaceChildren(select);
      } else {
        passLeadSlot.replaceChildren();
      }
    }
    passLeadSlot.hidden = !canPassLead;
  };

  const render = (view) => {
    lastView = view;
    const combat = view.screen === 'combat';
    const chat = view.hosting?.chat ?? view.tableChat ?? null;
    if (!chat && showing === 'chat') {
      showing = 'log';
    }

    tab.textContent = combat ? `Battle: ${view.fight?.encounter ?? ''}` : 'Journal';
    tab.setAttribute('aria-pressed', String(showing === 'log'));
    chatTab.hidden = !chat;
    if (showing === 'chat') {
      read = chat.length;
    }
    const unread = chat ? Math.max(0, chat.length - read) : 0;
    chatTab.textContent = unread > 0 ? `Chat (${unread})` : 'Chat';
    chatTab.setAttribute('aria-pressed', String(showing === 'chat'));
    renderToolbar(view, combat);
    cmdToggle.hidden = showing === 'chat';
    prompt.hidden = !promptOpen || showing === 'chat';
    command.placeholder = combat
      ? 'combat command (e.g. inspect, attack, move 2,1, end, continue, help)'
      : 'type a command (e.g. equip party1 A1, search, status, help)';
    sayPrompt.hidden = showing !== 'chat';

    if (showing === 'chat') {
      const chatNotes = view.notes ?? [];
      const chatKey = JSON.stringify(['chat', chat, chatNotes]);
      if (chatKey === shown) {
        return;
      }

      shown = chatKey;
      // Chat is shown as text only: textContent through element(), never HTML.
      page.replaceChildren(
        ...chat.map((line) => element('p', { class: line.state === 'failed' ? 'gb-note' : '' },
          element('b', {}, `${line.from}: `), line.text,
          ...(line.state === 'pending' ? [element('span', { class: 'gb-muted' }, ' (sending)')] : line.state === 'failed' ? [element('span', {}, ' (not delivered)')] : []))),
        ...chatNotes.map((note) => element('p', { class: 'gb-note' }, note)));
      page.scrollTop = page.scrollHeight;
      following = true;
      return;
    }

    const lines = combat ? (view.fight?.log ?? []) : (view.log ?? []);
    const notes = view.notes ?? [];
    const menu = combat ? [] : (view.menu ?? []);
    const ask = combat ? null : (view.ask ?? null);
    const typedPrompt = combat ? null : (view.prompt ?? null);
    const outcome = combat && view.fight?.done ? view.fight.outcome : null;
    const ended = !combat && Boolean(view.ended);
    const votes = view.table?.votes ?? null;
    const key = JSON.stringify([lines, notes, menu, ask, typedPrompt, outcome, ended, votes, view.table?.leader]);
    if (key === shown) {
      return;
    }

    shown = key;
    const decide = view.table && leading(view) && menu.length && Object.keys(votes ?? {}).length
      ? [button('Decide now', () => send({ action: 'decide' }), { class: 'gb-choice', 'data-focus-key': 'log:decide' })]
      : [];
    const exportEnded = ended
      ? [button('Export party to character stable', () => send({ action: 'stable-export-party' }), { class: 'gb-choice', 'data-focus-key': 'log:export-stable' })]
      : [];
    const askPanel = [];
    if (ask) {
      const chips = element('div', { class: 'gb-ask-topics', role: 'group', 'aria-label': 'Topics' },
        ...(ask.topics ?? []).map((topic) => {
          const chip = element('button', { type: 'button', class: 'gb-choice gb-ask-chip' }, topic);
          chip.addEventListener('click', () => send({ action: 'play', command: `ask ${topic}` }));
          return chip;
        }),
        button('Bye', () => send({ action: 'play', command: 'bye' }), { class: 'gb-choice gb-ask-bye' }));
      const askInput = element('input', {
        type: 'text',
        class: 'gb-ask-input',
        placeholder: ask.speaker ? `Ask ${ask.speaker} about…` : 'Ask a topic…',
        'aria-label': 'Ask a topic',
        autocomplete: 'off',
      });
      const askForm = element('form', { class: 'gb-ask-form' },
        askInput,
        button('Ask', null, { type: 'submit', class: 'gb-choice' }));
      askForm.addEventListener('submit', (event) => {
        event.preventDefault();
        const topic = askInput.value.trim();
        if (!topic) return;
        askInput.value = '';
        send({ action: 'play', command: `ask ${topic}` });
      });
      askPanel.push(chips, askForm);
    }
    const promptPanel = [];
    if (typedPrompt) {
      const answerInput = element('input', {
        type: 'text',
        class: 'gb-ask-input',
        placeholder: 'Type your answer…',
        'aria-label': 'Answer',
        autocomplete: 'off',
      });
      const answerForm = element('form', { class: 'gb-ask-form' },
        answerInput,
        button('Answer', null, { type: 'submit', class: 'gb-choice' }),
        ...(typedPrompt.allowCancel ? [button('Cancel', () => send({ action: 'play', command: 'cancel' }), { class: 'gb-choice gb-ask-bye' })] : []));
      const isBoundPrompt = typedPrompt.mode === 'number' || typedPrompt.mode === 'text';
      answerForm.addEventListener('submit', (event) => {
        event.preventDefault();
        const raw = answerInput.value;
        const trimmed = raw.trim();
        if (!isBoundPrompt) {
          if (!trimmed) return;
          answerInput.value = '';
          send({ action: 'play', command: `answer ${trimmed}` });
          return;
        }
        answerInput.value = '';
        if (!trimmed) {
          send({ action: 'play', command: 'answer' });
          return;
        }
        const escaped = raw.replace(/\\/g, '\\\\').replace(/"/g, '\\"');
        send({ action: 'play', command: `answer "${escaped}"` });
      });
      promptPanel.push(answerForm);
    }
    page.replaceChildren(
      ...lines.map((line, index) => element('p', { class: index < lines.length - 4 ? 'gb-old' : '' }, line)),
      ...(outcome ? [element('p', { class: 'gb-note' }, outcome)] : []),
      ...notes.map((note) => element('p', { class: 'gb-note' }, note)),
      ...menu.map((option) => {
        // At a hosted table a choice is a vote; who chose what shows beside it.
        const voters = view.table ? votersFor(view, option.number) : [];
        const mine = view.table && votes?.[String(view.you)] === option.number;
        const choice = element('button', { type: 'button', class: `gb-choice${mine ? ' gb-selected' : ''}` },
          element('b', {}, String(option.number)), option.label,
          ...(voters.length ? [element('span', { class: 'gb-muted' }, ` · ${voters.join(', ')}`)] : []));
        choice.addEventListener('click', () => send({ action: 'play', command: `choose ${option.number}` }));
        return choice;
      }),
      ...askPanel,
      ...promptPanel,
      ...decide,
      ...exportEnded);
    page.scrollTop = page.scrollHeight;
    following = true;
  };

  return {
    node,
    render,
    dispose: () => {
      resized.disconnect();
      window.removeEventListener('keydown', onGlobalKey);
      document.removeEventListener('click', onDocumentClick);
    },
  };
}
