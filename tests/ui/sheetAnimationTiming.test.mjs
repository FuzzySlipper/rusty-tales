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
