import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';
import { picture, sampleAnimationFrame, sampleTimedAnimationFrame } from '../../src/ui/dom.js';
import { createViewmodel } from '../../src/ui/panels/viewmodel.js';

test('sampleAnimationFrame honors per-frame frameDelaysMs and loopFrom (#12131)', () => {
  const anim = {
    frames: [0, 1, 2, 3],
    frameDelaysMs: [100, 50, 100, 200],
    loop: true,
    loopFrom: 1,
  };

  // First pass: 0 (0..99), 1 (100..149), 2 (150..249), 3 (250..449)
  assert.equal(sampleAnimationFrame(anim, 0), 0);
  assert.equal(sampleAnimationFrame(anim, 99), 0);
  assert.equal(sampleAnimationFrame(anim, 100), 1);
  assert.equal(sampleAnimationFrame(anim, 149), 1);
  assert.equal(sampleAnimationFrame(anim, 150), 2);
  assert.equal(sampleAnimationFrame(anim, 249), 2);
  assert.equal(sampleAnimationFrame(anim, 250), 3);
  assert.equal(sampleAnimationFrame(anim, 449), 3);

  // Subsequent passes loop from frame index 1 (duration 50 + 100 + 200 = 350ms), never returning to frame 0
  assert.equal(sampleAnimationFrame(anim, 450), 1);
  assert.equal(sampleAnimationFrame(anim, 499), 1);
  assert.equal(sampleAnimationFrame(anim, 500), 2);
  assert.equal(sampleAnimationFrame(anim, 600), 3);
  assert.equal(sampleAnimationFrame(anim, 799), 3);
  assert.equal(sampleAnimationFrame(anim, 800), 1);
});

test('sampleAnimationFrame precedence, one-shot loop=false, and fps-only fallback (#12131)', () => {
  // frameDelaysMs overrides fps when both are present
  const both = {
    frames: [4, 5, 6],
    fps: 100,
    frameDelaysMs: [100, 200, 300],
    loop: true,
    loopFrom: 0,
  };
  assert.equal(sampleAnimationFrame(both, 50), 4);
  assert.equal(sampleAnimationFrame(both, 150), 5);
  assert.equal(sampleAnimationFrame(both, 350), 6);

  // One-shot holds last frame and ignores loopFrom
  const oneShot = {
    frames: [0, 1, 2, 3],
    frameDelaysMs: [100, 50, 100, 200],
    loop: false,
    loopFrom: 1,
  };
  assert.equal(sampleAnimationFrame(oneShot, 0), 0);
  assert.equal(sampleAnimationFrame(oneShot, 120), 1);
  assert.equal(sampleAnimationFrame(oneShot, 450), 3);
  assert.equal(sampleAnimationFrame(oneShot, 5000), 3);

  // Existing fps-only animations remain unchanged
  const uniform = {
    frames: [0, 1, 2, 3],
    fps: 4, // 250ms per frame
    loop: true,
  };
  assert.equal(sampleAnimationFrame(uniform, 0), 0);
  assert.equal(sampleAnimationFrame(uniform, 250), 1);
  assert.equal(sampleAnimationFrame(uniform, 500), 2);
  assert.equal(sampleAnimationFrame(uniform, 750), 3);
  assert.equal(sampleAnimationFrame(uniform, 1000), 0);
});

test('DOM picture() steps sheet frames with frameDelaysMs and loopFrom (#12131)', () => {
  const { root, win } = createDomShim();
  const origRaf = globalThis.requestAnimationFrame;
  const origPerf = globalThis.performance;
  let fakeNow = 1000;
  let queuedCb = null;
  globalThis.performance = { now: () => fakeNow };
  globalThis.requestAnimationFrame = (cb) => {
    queuedCb = cb;
    return 1;
  };

  try {
    const media = {
      url: 'mem://por-anim.png',
      width: 128,
      height: 32,
      frame: [32, 32],
      sampling: 'nearest',
      animation: {
        frames: [0, 1, 2, 3],
        frameDelaysMs: [100, 50, 100, 200],
        loop: true,
        loopFrom: 1,
      },
    };

    const [node] = picture(media, 'Title Tour', 32);
    // MockNode needs isConnected and firstElementChild for dom.js ticker
    Object.defineProperty(node, 'isConnected', { get: () => node.parentNode !== null });
    Object.defineProperty(node, 'firstElementChild', { get: () => node.children[0] ?? null });
    root.append(node);

    const img = node.children[0];
    const tickAt = (elapsedMs) => {
      fakeNow = 1000 + elapsedMs;
      const cb = queuedCb;
      queuedCb = null;
      if (cb) cb(fakeNow);
    };

    tickAt(0);
    assert.equal(img.style.left, '0px'); // frame 0 at t=0

    tickAt(100);
    assert.equal(img.style.left, '-32px'); // frame 1
    tickAt(150);
    assert.equal(img.style.left, '-64px'); // frame 2
    tickAt(250);
    assert.equal(img.style.left, '-96px'); // frame 3
    tickAt(450);
    assert.equal(img.style.left, '-32px'); // loops back to frame 1, not frame 0!

    node.remove();
    tickAt(500);
  } finally {
    globalThis.requestAnimationFrame = origRaf;
    globalThis.performance = origPerf;
  }
});

test('sampleTimedAnimationFrame and viewmodel timed action phases honor frameDelaysMs (#12131)', () => {
  const weighted = {
    frames: [0, 1, 2, 3],
    frameDelaysMs: [100, 50, 100, 200],
    loop: true,
    loopFrom: 1,
  };

  // 450 ms phase: 160 ms must show frame 2 (not equal-division frame 1).
  assert.equal(sampleTimedAnimationFrame(weighted, 0, 450), 0);
  assert.equal(sampleTimedAnimationFrame(weighted, 120, 450), 1);
  assert.equal(sampleTimedAnimationFrame(weighted, 160, 450), 2);
  assert.equal(sampleTimedAnimationFrame(weighted, 255, 450), 3);
  assert.equal(sampleTimedAnimationFrame(weighted, 450, 450), 3);
  assert.equal(sampleTimedAnimationFrame(weighted, 900, 450), 3); // one-shot holds last frame

  // Stretched 900 ms phase scales weights proportionally: 320 ms -> frame 2, 510 ms -> frame 3.
  assert.equal(sampleTimedAnimationFrame(weighted, 320, 900), 2);
  assert.equal(sampleTimedAnimationFrame(weighted, 510, 900), 3);

  // Verify live DOM viewmodel panel selects weighted frame 2 at 160/450 ms and frame 3 at 255/450 ms.
  const { root } = createDomShim();
  const surface = document.createElement('div');
  surface.getBoundingClientRect = () => ({ width: 640, height: 360 });
  root.append(surface);
  const vmPanel = createViewmodel(surface);

  const makeView = (phaseElapsedMs, phaseDurationMs = 450) => ({
    screen: 'play',
    camera: { controls: 'fps', yaw: 0, pitch: 0 },
    viewmodel: {
      sheet: {
        url: '/img/blade.png',
        width: 256,
        height: 64,
        frame: [64, 64],
        animations: {
          strike: weighted,
        },
      },
      phase: 'effect',
      clip: 'strike',
      phaseElapsedMs,
      phaseDurationMs,
      moving: false,
      holding: false,
      charge: 0,
      scale: 1,
      motionProfile: 'none',
    },
  });

  // 4-column strip: frame 0 -> 0%, frame 1 -> 33.333...%, frame 2 -> 66.666...%, frame 3 -> 100%
  vmPanel.render(makeView(160, 450));
  const sprite = surface.querySelector('.gb-viewmodel-sprite');
  assert.equal(sprite.style.backgroundPosition, `${(2 / 3) * 100}% 0%`);

  vmPanel.render(makeView(255, 450));
  assert.equal(sprite.style.backgroundPosition, '100% 0%');

  vmPanel.render(makeView(600, 450));
  assert.equal(sprite.style.backgroundPosition, '100% 0%');

  vmPanel.render(makeView(320, 900));
  assert.equal(sprite.style.backgroundPosition, `${(2 / 3) * 100}% 0%`);

  vmPanel.dispose();
});

test('#12317 the weapon goes on through its phase, and sways, between two views', async (t) => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const { root, win } = createDomShim();
  const frame = () => win.flushRaf(now);
  const surface = document.createElement('div');
  surface.getBoundingClientRect = () => ({ width: 640, height: 360 });
  root.append(surface);
  const vmPanel = createViewmodel(surface);
  const view = (advancing, yaw = 0, phaseElapsedMs = 0) => ({
    screen: 'play',
    clock: { advancing },
    camera: { controls: 'fps', yaw, pitch: 0 },
    viewmodel: {
      itemId: 'gun',
      sheet: {
        url: '/img/gun.png', width: 256, height: 64, frame: [64, 64],
        animations: { fire: { frames: [0, 1, 2, 3], fps: 10, loop: false } },
      },
      phase: 'effect', clip: 'fire', phaseElapsedMs, phaseDurationMs: 400,
      scale: 1, swayAmplitude: 1, motionProfile: 'none', lookYaw: yaw, lookPitch: 0,
    },
  });
  const sprite = surface.querySelector('.gb-viewmodel-sprite');
  const shown = () => Math.round(parseFloat(sprite.style.backgroundPosition) / (100 / 3));

  vmPanel.render(view(true));
  assert.equal(shown(), 0);
  now += 150;
  frame();
  assert.equal(shown(), 1, 'the next frame of the shot shows without another view');
  now += 1000;
  frame();
  assert.equal(shown(), 3, 'it stops at the end of the phase');

  vmPanel.render(view(false));
  now += 150;
  frame();
  assert.equal(shown(), 0, 'a held clock holds the weapon');

  // One view tells of a turn that took a tenth of a second: the sway comes over that time, not in one jump.
  const swayed = () => Number(/translate\((-?[\d.]+)px/.exec(surface.querySelector('.gb-viewmodel-motion').style.transform)?.[1] ?? 0);
  now += 16;
  vmPanel.render(view(true, 18));
  const first = swayed();
  now += 16;
  frame();
  assert.ok(first < 0 && swayed() < first, `the sway grows from ${first} to ${swayed()}`);

  vmPanel.dispose();
});

test('vignette caption bar tracks live beat text/speaker and dispatches vignette-next/skip honoring skippable (#12159)', async () => {
  const { root, win } = createDomShim();
  const { mountProductUi } = await import('../../src/ui/main.js');
  const sent = [];
  let publish = null;
  const mounted = mountProductUi(root, {
    intents: { claim: (_intent, payload) => sent.push(payload.data) },
    projection: { subscribe: (cb) => { publish = cb; return () => {}; } },
    ui: { setCursorMode: () => {}, setScale: () => {} },
    viewport: { observe: () => () => {} },
  });

  try {
    // Beat 0: skippable=false -> Skip button hidden, Escape ignored, Space advances.
    publish({
      value: {
        screen: 'play',
        position: { name: 'Hall', x: 0, y: 0, facing: 'north' },
        commands: [],
        log: [],
        party: [],
        vignette: {
          id: 'vig:chronicle',
          name: 'Chronicle',
          beatIndex: 0,
          beatCount: 3,
          speaker: 'Chronicler',
          text: 'First beat cannot be skipped.',
          skippable: false,
          finished: false,
        },
      },
    });

    const bar = root.querySelector('.gb-vignette-bar');
    const speaker = root.querySelector('.gb-vignette-speaker');
    const text = root.querySelector('.gb-vignette-text');
    const nextBtn = root.querySelector('.gb-vignette-next');
    const skipBtn = root.querySelector('.gb-vignette-skip');
    assert.equal(bar.hidden, false);
    assert.equal(speaker.textContent, 'Chronicler');
    assert.equal(text.textContent, 'First beat cannot be skipped.');
    assert.equal(nextBtn.hidden, false);
    assert.equal(skipBtn.hidden, true);

    win.dispatchEvent({ type: 'keydown', code: 'Escape', key: 'Escape', target: root, preventDefault() {} });
    assert.deepEqual(sent, []);

    win.dispatchEvent({ type: 'keydown', code: 'Space', key: ' ', target: root, preventDefault() {} });
    assert.deepEqual(sent, [{ action: 'vignette-next' }]);

    // Beat 1: skippable=true -> caption updates live, Skip button visible, Escape dispatches vignette-skip.
    sent.length = 0;
    publish({
      value: {
        screen: 'play',
        position: { name: 'Hall', x: 0, y: 0, facing: 'north' },
        commands: [],
        log: [],
        party: [],
        vignette: {
          id: 'vig:chronicle',
          name: 'Chronicle',
          beatIndex: 1,
          beatCount: 3,
          speaker: 'Oracle',
          text: 'Second beat switches music and voice.',
          skippable: true,
          finished: false,
        },
      },
    });

    assert.equal(speaker.textContent, 'Oracle');
    assert.equal(text.textContent, 'Second beat switches music and voice.');
    assert.equal(skipBtn.hidden, false);

    win.dispatchEvent({ type: 'keydown', code: 'Escape', key: 'Escape', target: root, preventDefault() {} });
    assert.deepEqual(sent, [{ action: 'vignette-skip' }]);
  } finally {
    mounted.dispose?.();
  }
});
