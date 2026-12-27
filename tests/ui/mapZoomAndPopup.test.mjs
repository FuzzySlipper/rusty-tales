import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';
import { keysOfPlay } from './keysOfPlay.mjs';

const GRID_MAP = [
  '+--+--+--+',
  '|..|^^|..|',
  '+--+DD+--+',
  '|........|',
  '+--+--+--+',
].join('\n');

test('Minimap click opens popup panel for grid maps, scroll wheel zooms in/out, and M key toggles popup', async () => {
  const { win, root } = createDomShim({ rect: { width: 1440, height: 900 } });
  const { mountProductUi } = await import('../../src/ui/main.js');
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  const view = {
    screen: 'play',
    controls: keysOfPlay('free'),
    seed: 7,
    campaignName: 'Crypt',
    position: { name: 'Catacomb Level 1', x: 1, y: 0, facing: 'north' },
    map: GRID_MAP,
    actors: [{ id: 'guard_1', name: 'Watchman', x: 0, y: 1, disposition: 'friendly', talkable: true }],
    party: [{ name: 'Alden', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }] }],
  };
  publish({ value: view });

  const mapWrap = root.querySelector('.gb-map-wrap');
  const miniSvg = root.querySelector('.gb-map-svg');
  assert.ok(mapWrap, 'minimap wrapper mounted');
  assert.ok(miniSvg, 'minimap svg mounted');
  assert.equal(mapWrap.dataset.expandable, 'true', 'grid minimap is marked clickable to expand');
  assert.equal(miniSvg.getAttribute('viewBox'), '0 0 88 64', 'initial grid minimap fits full map');

  // Hover + scroll wheel up zooms IN (smaller viewBox centered around player).
  let prevented = false;
  mapWrap.dispatch('wheel', { deltaY: -120, preventDefault() { prevented = true; } });
  assert.equal(prevented, true, 'wheel over minimap prevents page scroll');
  const zoomedInVb = miniSvg.getAttribute('viewBox').split(' ').map(Number);
  assert.ok(zoomedInVb[2] < 88 && zoomedInVb[3] < 64, `scroll up zooms viewBox in, got ${miniSvg.getAttribute('viewBox')}`);
  assert.ok(Number(miniSvg.getAttribute('data-zoom')) > 1, 'zoom factor increased above 1');

  // Scroll wheel down twice zooms OUT past 1.0 (larger viewBox).
  mapWrap.dispatch('wheel', { deltaY: 120, preventDefault() {} });
  mapWrap.dispatch('wheel', { deltaY: 120, preventDefault() {} });
  const zoomedOutVb = miniSvg.getAttribute('viewBox').split(' ').map(Number);
  assert.ok(zoomedOutVb[2] > 88 && zoomedOutVb[3] > 64, `scroll down zooms viewBox out, got ${miniSvg.getAttribute('viewBox')}`);
  assert.ok(Number(miniSvg.getAttribute('data-zoom')) < 1, 'zoom factor decreased below 1');

  // Clicking the minimap opens the larger popup map panel for grid maps!
  mapWrap.click();
  const drawerSvg = root.querySelector('.gb-map-drawer-svg');
  assert.ok(drawerSvg, 'clicking grid minimap opens popup map panel');
  assert.ok(drawerSvg.querySelector('.gb-map-player'), 'popup renders grid map player marker');
  assert.ok(drawerSvg.querySelector('.gb-map-wall'), 'popup renders grid map walls');
  assert.equal(root.querySelector('.gb-overlay').dataset.showing, 'map');

  // Scrolling wheel over the popup map zooms it independently.
  const drawerWrap = root.querySelector('.gb-map-drawer-wrap');
  drawerWrap.dispatch('wheel', { deltaY: -120, preventDefault() {} });
  const zoomedDrawerSvg = root.querySelector('.gb-map-drawer-svg');
  assert.ok(Number(zoomedDrawerSvg.getAttribute('data-zoom')) > 1, 'scroll wheel zooms popup map');

  // Pressing M closes and reopens the grid map popup.
  win.dispatch('keydown', { code: 'KeyM', preventDefault() {} });
  assert.equal(root.querySelector('.gb-overlay').hidden, true, 'M toggles grid map popup closed');
  win.dispatch('keydown', { code: 'KeyM', preventDefault() {} });
  assert.equal(root.querySelector('.gb-overlay').hidden, false, 'M toggles grid map popup open for grid maps');

  ui.dispose();
});

test('Continuous radar zoom adjusts effective radius and renders labels & compass text above map shapes', async () => {
  const { root } = createDomShim({ rect: { width: 1440, height: 900 } });
  const { mountProductUi } = await import('../../src/ui/main.js');
  let publish;
  const ui = mountProductUi(root, {
    intents: { claim: () => {} },
    projection: { subscribe: (fn) => { publish = fn; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
  });

  publish({
    value: {
      screen: 'play',
      controls: keysOfPlay('free'),
      seed: 3,
      campaignName: 'Overworld',
      position: { name: 'Emerald Isle', x: 20, y: 20, continuous: true },
      continuousMap: {
        area: 'test:isle',
        name: 'Emerald Isle',
        radius: 40,
        party: { x: 20, y: 20, z: 0, yaw: 0 },
        bounds: { minX: 0, minY: 0, maxX: 64, maxY: 64 },
        landmarks: [
          { id: 'inn', name: 'Emerald Inn', kind: 'door', x: 30, y: 20 },
          { id: 'far', name: 'Far Tower', kind: 'portal', x: 55, y: 20 },
        ],
        actors: [{ id: 'guard', name: 'Guard', x: 24, y: 20, disposition: 'friendly' }],
      },
      party: [{ name: 'Hero', tracks: [{ id: 'hp', name: 'HP', current: 20, max: 20, vital: true }] }],
    },
  });

  const mapWrap = root.querySelector('.gb-map-wrap');
  const miniSvg = root.querySelector('.gb-map-svg');
  // At 1x (radius 40), Far Tower (dist 35) is inside the radar; at 2x+ (radius < 20), it is outside.
  assert.equal(miniSvg.querySelectorAll('.gb-radar-landmark').length, 2);
  mapWrap.dispatch('wheel', { deltaY: -120, preventDefault() {} });
  mapWrap.dispatch('wheel', { deltaY: -120, preventDefault() {} });
  mapWrap.dispatch('wheel', { deltaY: -120, preventDefault() {} });
  mapWrap.dispatch('wheel', { deltaY: -120, preventDefault() {} });
  assert.equal(miniSvg.querySelectorAll('.gb-radar-landmark').length, 1, 'zooming radar in narrows world radius around party');

  // Open popup overview map and check text layering: landmark labels & compass cardinals come AFTER markers/actors/party.
  mapWrap.click();
  const drawerSvg = root.querySelector('.gb-map-drawer-svg');
  assert.ok(drawerSvg, 'clicking radar minimap opens popup overview map');
  const children = drawerSvg.children;
  const partyIdx = children.findIndex((c) => (c.getAttribute('class') ?? '').includes('gb-radar-party'));
  const labelIdx = children.findIndex((c) => (c.getAttribute('class') ?? '').includes('gb-radar-label'));
  const cardinalIdx = children.findIndex((c) => (c.getAttribute('class') ?? '').includes('gb-radar-cardinal'));
  assert.ok(partyIdx >= 0 && labelIdx > partyIdx, 'landmark labels render on top of party/actors/landmarks');
  assert.ok(cardinalIdx > labelIdx, 'compass cardinals render on top of map shapes and labels');

  ui.dispose();
});
