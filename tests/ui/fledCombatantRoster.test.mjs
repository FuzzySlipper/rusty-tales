// UI regression tests for #13384: fled combatants render as FLED (not DOWN/DEFEATED)
// in party portraits and combat foe roster lists.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

test('#13384 fled combatants render FLED badge and class rather than DOWN/defeated in portraits and foes', async () => {
  const { root } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');

  let rawPublish = null;
  const publish = (value) => rawPublish({ value });

  const mounted = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (cb) => { rawPublish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    screen: 'combat',
    status: { area: 'Hall', campaign: 'Flee UI Test' },
    party: [
      { name: 'Hero', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20 }] },
      { name: 'Scout', tracks: [{ id: 'hp', name: 'HP', current: 18, max: 20 }] },
      { name: 'Mage', tracks: [{ id: 'hp', name: 'HP', current: 0, max: 14 }] },
    ],
    fight: {
      encounter: 'Bandits',
      track: 'HP',
      members: [
        { id: 'hero', name: 'Hero', side: 0, partyIndex: 0, defeated: false, escaped: false, status: 'standing', value: 20, max: 20, portraitState: 'normal', controller: 'manual' },
        { id: 'scout', name: 'Scout', side: 0, partyIndex: 1, defeated: false, escaped: true, status: 'fled', value: 18, max: 20, portraitState: 'fled', controller: 'manual' },
        { id: 'mage', name: 'Mage', side: 0, partyIndex: 2, defeated: true, escaped: false, status: 'defeated', value: 0, max: 14, portraitState: 'dead', controller: 'manual' },
        { id: 'bandit_1', name: 'Bandit A', side: 1, defeated: false, escaped: false, status: 'standing', value: 12, max: 12 },
        { id: 'bandit_2', name: 'Bandit B', side: 1, defeated: false, escaped: true, status: 'fled', value: 5, max: 12 },
        { id: 'bandit_3', name: 'Bandit C', side: 1, defeated: true, escaped: false, status: 'defeated', value: 0, max: 12 },
      ],
      decision: {
        id: 'd1',
        kind: 'action',
        actorId: 'hero',
        round: 1,
        actions: [
          {
            id: 'strike',
            name: 'Strike',
            targets: [{ id: 'bandit_1', name: 'Bandit A', side: 1, defeated: false, escaped: false, status: 'standing' }],
          },
        ],
      },
      log: [],
    },
  });

  const scoutCard = root.querySelector('[data-combat-id="scout"]');
  const mageCard = root.querySelector('[data-combat-id="mage"]');
  assert.ok(scoutCard, 'Scout combat portrait card should render');
  assert.ok(mageCard, 'Mage combat portrait card should render');

  assert.equal(scoutCard.classList.contains('gb-fled'), true, 'Fled party member must carry .gb-fled');
  assert.equal(scoutCard.classList.contains('gb-down'), false, 'Fled party member must NOT carry .gb-down');
  assert.equal(scoutCard.getAttribute('data-portrait-state'), 'fled');
  assert.equal(scoutCard.querySelector('.gb-card-state-badge')?.textContent, 'FLED');
  assert.match(scoutCard.getAttribute('aria-label') ?? '', /\bfled\b/i);

  assert.equal(mageCard.classList.contains('gb-down'), true, 'Defeated party member must carry .gb-down');
  assert.equal(mageCard.classList.contains('gb-fled'), false);
  assert.equal(mageCard.querySelector('.gb-card-state-badge')?.textContent, 'DOWN');

  const foeList = root.querySelector('.gb-foes');
  assert.ok(foeList, 'Foe roster list should render');
  const foeItems = foeList.querySelectorAll('li');
  assert.equal(foeItems.length, 3);
  assert.equal(foeItems[1].classList.contains('gb-fled'), true, 'Fled foe row must carry .gb-fled');
  assert.equal(foeItems[1].classList.contains('gb-down'), false, 'Fled foe row must NOT carry .gb-down');
  assert.match(foeItems[1].querySelector('.gb-who')?.textContent ?? '', /Bandit B \(FLED\)/);
  assert.equal(foeItems[2].classList.contains('gb-down'), true, 'Defeated foe row must carry .gb-down');

  const foeSmall = root.querySelector('.gb-map')?.querySelector('small')?.textContent ?? '';
  assert.match(foeSmall, /1 standing/, 'Fled foes must not be counted as standing');

  mounted.dispose?.();
});
