import { element, sampleAnimationFrame, sampleTimedAnimationFrame } from '../dom.js';
import { vitalTrack } from './members.js';

function clamp(v, lo, hi) {
  return Math.min(hi, Math.max(lo, v));
}

function easeOutCubic(t) {
  const k = 1 - clamp(t, 0, 1);
  return 1 - k * k * k;
}

function easeInOutQuad(t) {
  const x = clamp(t, 0, 1);
  return x < 0.5 ? 2 * x * x : 1 - Math.pow(-2 * x + 2, 2) / 2;
}

function shortestAngleDelta(fromDeg, toDeg) {
  let d = ((toDeg - fromDeg + 180) % 360 + 360) % 360 - 180;
  if (d < -180) d += 360;
  return d;
}

/**
 * Computes non-linear procedural viewmodel motion (translate/rotate/scale/skew)
 * for a named `motion_profile`, phase, normalized phase fraction `0..1`, and live
 * `charge` (`0..1`) + high-charge pixel tremble (#11882).
 * Pure function exported for unit testing.
 */
export function computeProceduralMotion(profile, phase, frac, charge, holding, nowMs) {
  const f = clamp(Number(frac) || 0, 0, 1);
  const c = clamp(Number(charge) || 0, 0, 1);
  const amp = 1 + c * 0.45;
  let tx = 0;
  let ty = 0;
  let rot = 0;
  let sx = 1;
  let sy = 1;
  let skew = 0;

  // Live charge pullback & high-charge tactile pixel tremble during hold_windup (even on profile="none").
  if ((holding || phase === 'windup') && c > 0.001) {
    const pull = easeOutCubic(c);
    if (profile === 'bow_draw') {
      tx += pull * 10;
      ty += pull * 16;
      rot += pull * 5;
      sx = 1 + pull * 0.05;
      sy = 1 - pull * 0.04;
    } else if (profile === 'overhead_slam') {
      ty -= pull * 22;
      rot -= pull * 12;
    } else {
      tx += pull * 12;
      ty += pull * 10;
      rot += pull * 11;
    }

    if (c >= 0.75) {
      const intensity = ((c - 0.75) / 0.25);
      const tSec = (Number(nowMs) || 0) * 0.055;
      const mag = (1.2 + intensity * 1.4);
      tx += Math.round(Math.sin(tSec * 2.3) * mag);
      ty += Math.round(Math.cos(tSec * 3.1) * mag);
    }
  }

  if (!profile || profile === 'none' || !phase || phase === 'idle') {
    return { tx, ty, rot, sx, sy, skew };
  }

  if (profile === 'slash_arc') {
    if (phase === 'windup') {
      const k = easeOutCubic(f);
      tx += k * 24 * amp;
      ty -= k * 14 * amp;
      rot += k * 20 * amp;
      skew -= k * 4;
    } else if (phase === 'commit' || phase === 'effect') {
      // Explosive snap across center with overshoot + horizontal stretch/skew.
      const snap = easeOutCubic(Math.min(1, f * 2.4));
      const over = f > 0.45 ? Math.sin(((f - 0.45) / 0.55) * Math.PI) * 0.25 : 0;
      tx += (24 - snap * 76 - over * 14) * amp;
      ty += (-14 + snap * 34 + over * 8) * amp;
      rot += (20 - snap * 64 - over * 10) * amp;
      const smear = Math.sin(clamp(f, 0, 1) * Math.PI);
      sx *= 1 + smear * 0.14;
      sy *= 1 - smear * 0.08;
      skew += smear * 12 * amp;
    } else if (phase === 'recovery') {
      // Damped spring settle back from left-low overshoot to rest.
      const settle = 1 - easeOutCubic(f);
      const bounce = Math.sin(f * Math.PI * 1.5) * Math.exp(-f * 3.2) * 0.22;
      tx += (-46 * settle + bounce * 18) * amp;
      ty += (18 * settle - bounce * 10) * amp;
      rot += (-38 * settle + bounce * 12) * amp;
    }
  } else if (profile === 'thrust') {
    if (phase === 'windup') {
      const k = easeOutCubic(f);
      tx += k * 8 * amp;
      ty += k * 18 * amp;
      rot += k * 6 * amp;
      sx *= 1 - k * 0.06;
      sy *= 1 - k * 0.06;
    } else if (phase === 'commit' || phase === 'effect') {
      const snap = easeOutCubic(Math.min(1, f * 2.6));
      tx += (8 - snap * 24) * amp;
      ty += (18 - snap * 48) * amp;
      rot += (6 - snap * 14) * amp;
      sx *= 1 + snap * 0.16 * amp;
      sy *= 1 + snap * 0.22 * amp;
    } else if (phase === 'recovery') {
      const settle = 1 - easeOutCubic(f);
      tx += -14 * settle * amp;
      ty += -24 * settle * amp;
      rot += -7 * settle * amp;
      sx *= 1 + 0.12 * settle;
      sy *= 1 + 0.16 * settle;
    }
  } else if (profile === 'overhead_slam') {
    if (phase === 'windup') {
      const k = easeOutCubic(f);
      ty -= k * 34 * amp;
      rot -= k * 16 * amp;
      sy *= 1 + k * 0.08;
    } else if (phase === 'commit' || phase === 'effect') {
      const snap = easeOutCubic(Math.min(1, f * 2.8));
      ty += (-34 + snap * 76) * amp;
      rot += (-16 + snap * 36) * amp;
      const impact = f > 0.55 ? Math.sin(((f - 0.55) / 0.45) * Math.PI) : 0;
      sx *= 1 + impact * 0.18;
      sy *= 1 - impact * 0.14 + (1 - snap) * 0.12;
    } else if (phase === 'recovery') {
      const settle = 1 - easeOutCubic(f);
      const bounce = Math.sin(f * Math.PI * 1.5) * Math.exp(-f * 3.0) * 0.2;
      ty += (36 * settle - bounce * 14) * amp;
      rot += (18 * settle - bounce * 8) * amp;
    }
  } else if (profile === 'bow_draw') {
    if (phase === 'windup') {
      const k = easeOutCubic(f);
      tx += k * 8;
      ty += k * 12;
      rot += k * 4;
      sx *= 1 + k * 0.04;
    } else if (phase === 'commit' || phase === 'effect') {
      const snap = easeOutCubic(Math.min(1, f * 3.0));
      tx += (8 - snap * 18) * amp;
      ty += (12 - snap * 22) * amp;
      rot -= snap * 8 * amp;
      sx *= 1 - snap * 0.06;
      sy *= 1 + snap * 0.08;
    } else if (phase === 'recovery') {
      const settle = 1 - easeInOutQuad(f);
      tx += -8 * settle;
      ty += -8 * settle;
      rot += -6 * settle;
    }
  } else if (profile === 'wand_recoil') {
    if (phase === 'windup') {
      const k = easeOutCubic(f);
      ty -= k * 10 * amp;
      rot -= k * 6 * amp;
    } else if (phase === 'commit' || phase === 'effect') {
      const kick = easeOutCubic(Math.min(1, f * 2.8));
      tx += kick * 10 * amp;
      ty += (-10 + kick * 26) * amp;
      rot += (-6 + kick * 22) * amp;
      sx *= 1 - kick * 0.06;
      sy *= 1 + kick * 0.1;
    } else if (phase === 'recovery') {
      const settle = 1 - easeOutCubic(f);
      tx += 9 * settle * amp;
      ty += 15 * settle * amp;
      rot += 14 * settle * amp;
    }
  }

  return { tx, ty, rot, sx, sy, skew };
}

/** How far apart a running clock's views come, in seconds (UiSecondsApart in RustyTalesProduct.cs). */
const VIEW_SECONDS_APART = 0.1;

/**
 * First-person weapon viewmodel, FPS reticle + hit-confirm marker, and hit-damage vignette flash
 * mounted inside `.gb-view-surface`. Non-interactive (`pointer-events: none`);
 * reads `projection.viewmodel`, `projection.camera`, `projection.combatFeedback`, and `projection.party[0]`.
 */
export function createViewmodel(viewSurface) {
  const sprite = element('div', { class: 'gb-viewmodel-sprite', hidden: true });
  const flash = element('div', { class: 'gb-viewmodel-flash', hidden: true });
  const motionWrap = element('div', { class: 'gb-viewmodel-motion' }, flash, sprite);
  const rig = element('div', { class: 'gb-viewmodel-rig' }, motionWrap);
  const hitMarker = element('div', { class: 'gb-hit-marker', 'aria-hidden': 'true' });
  const reticle = element('div', { class: 'gb-fps-reticle', 'aria-hidden': 'true', hidden: true }, hitMarker);
  const damageFlash = element('div', { class: 'gb-damage-flash', 'aria-hidden': 'true' });
  const layer = element('div', { class: 'gb-viewmodel-layer', 'aria-hidden': 'true' }, damageFlash, reticle, rig);
  viewSurface.append(layer);

  let lastItemId = null;
  let lastClip = null;
  let lastLeaderHp = null;
  let lastLeaderName = null;
  let lastHitSeq = 0;
  let hitMarkerUntil = 0;
  let hitStopUntil = 0;
  let hitStopFrozenFrame = null;
  let hitStopFrozenTransform = null;
  let lastLookYaw = null;
  let lastLookPitch = null;
  let swayX = 0;
  let swayY = 0;
  let lastTickNow = performance.now();
  let clipStartedAt = performance.now();
  let currentVm = null;
  // While the clock runs a view comes a few times a second, so the weapon's phase goes on by itself between two.
  let vmAt = 0;
  let vmRuns = false;
  // Sway still to come from the last turn a view told of, spread over the time to the next.
  let swayDueX = 0;
  let swayDueY = 0;
  let rafId = 0;

  const surfaceHeightPx = () => {
    const h = viewSurface.clientHeight || layer.clientHeight || viewSurface.getBoundingClientRect?.().height || 0;
    return Number.isFinite(h) && h > 0 ? h : 0;
  };

  const paintSheet = (el, pic, frameIndex, explicitHeightPx = 0) => {
    if (!pic || !pic.url) {
      el.hidden = true;
      return null;
    }

    el.hidden = false;
    el.style.imageRendering = pic.sampling === 'linear' ? 'auto' : 'pixelated';
    const frameW = Math.max(1, pic.frame?.[0] ?? pic.width ?? 1);
    const frameH = Math.max(1, pic.frame?.[1] ?? pic.height ?? 1);
    const cols = Math.max(1, Math.floor((pic.width || frameW) / frameW));
    const rows = Math.max(1, Math.floor((pic.height || frameH) / frameH));
    const idx = Math.max(0, frameIndex | 0);
    const col = idx % cols;
    const row = Math.floor(idx / cols) % rows;
    el.style.aspectRatio = `${frameW} / ${frameH}`;
    if (explicitHeightPx > 0) {
      // Explicit pixel dimensions prevent Servo's flex layout from collapsing
      // empty `width: auto; height: 100%; aspect-ratio` elements to 0px width.
      const h = Math.max(1, Math.round(explicitHeightPx));
      const w = Math.max(1, Math.round(explicitHeightPx * (frameW / frameH)));
      el.style.width = `${w}px`;
      el.style.height = `${h}px`;
    } else {
      el.style.width = '';
      el.style.height = '';
    }
    el.style.backgroundImage = `url("${pic.url}")`;
    el.style.backgroundSize = `${cols * 100}% ${rows * 100}%`;
    const posX = cols > 1 ? (col / (cols - 1)) * 100 : 0;
    const posY = rows > 1 ? (row / (rows - 1)) * 100 : 0;
    el.style.backgroundPosition = `${posX}% ${posY}%`;
    return explicitHeightPx > 0
      ? { w: Math.max(1, Math.round(explicitHeightPx * (frameW / frameH))), h: Math.max(1, Math.round(explicitHeightPx)) }
      : null;
  };

  const phaseElapsedAt = (vm, now) =>
    Math.min(vm.phaseDurationMs ?? 0, (vm.phaseElapsedMs ?? 0) + (vmRuns ? Math.max(0, now - vmAt) : 0));

  const frameFor = (vm, now) => {
    const anims = vm.sheet?.animations;
    const clip = (anims && vm.clip && anims[vm.clip]) ? anims[vm.clip] : vm.sheet?.animation;
    const frames = clip?.frames;
    if (!Array.isArray(frames) || frames.length === 0) {
      return 0;
    }
    if (frames.length === 1) {
      return frames[0];
    }

    if (vm.phase && vm.phase !== 'idle' && vm.phaseDurationMs > 0) {
      return sampleTimedAnimationFrame(clip, phaseElapsedAt(vm, now), vm.phaseDurationMs);
    }

    const elapsedMs = Math.max(0, now - clipStartedAt);
    return sampleAnimationFrame(clip, elapsedMs);
  };

  const paintCurrent = (vm, now) => {
    const dt = Math.min(0.05, Math.max(0, (now - lastTickNow) / 1000));
    lastTickNow = now;

    if (hitMarkerUntil > 0 && now >= hitMarkerUntil) {
      hitMarkerUntil = 0;
      hitMarker.classList.remove('is-active');
    }

    if (swayDueX !== 0 || swayDueY !== 0) {
      const share = Math.min(1, Math.max(dt, 1 / 60) / VIEW_SECONDS_APART);
      const stepX = Math.abs(swayDueX) < 0.05 ? swayDueX : swayDueX * share;
      const stepY = Math.abs(swayDueY) < 0.05 ? swayDueY : swayDueY * share;
      swayX += stepX;
      swayY += stepY;
      swayDueX -= stepX;
      swayDueY -= stepY;
    }

    // Spring-settle look-inertia sway back to rest.
    if (dt > 0 && (Math.abs(swayX) > 0.05 || Math.abs(swayY) > 0.05)) {
      const decay = Math.exp(-dt * 14);
      swayX *= decay;
      swayY *= decay;
      if (Math.abs(swayX) <= 0.05) swayX = 0;
      if (Math.abs(swayY) <= 0.05) swayY = 0;
    }

    const scale = Number(vm.scale ?? 1);
    const surfH = surfaceHeightPx();
    const rigH = surfH > 0 ? surfH * 0.44 * scale : 0;

    const frozen = now < hitStopUntil;
    const chosenFrame = frozen && hitStopFrozenFrame !== null ? hitStopFrozenFrame : frameFor(vm, now);
    if (!frozen) {
      hitStopFrozenFrame = chosenFrame;
    }

    const spriteSize = paintSheet(sprite, vm.sheet, chosenFrame, rigH);
    if (spriteSize) {
      rig.style.width = `${spriteSize.w}px`;
      rig.style.height = `${spriteSize.h}px`;
    } else {
      rig.style.width = '';
      rig.style.height = '';
    }

    const frac = vm.phaseDurationMs > 0 ? clamp(phaseElapsedAt(vm, now) / vm.phaseDurationMs, 0, 1) : 0;
    const motion = computeProceduralMotion(
      vm.motionProfile ?? 'none',
      vm.phase ?? 'idle',
      frac,
      vm.charge ?? 0,
      Boolean(vm.holding),
      now,
    );
    const tx = motion.tx + swayX;
    const ty = motion.ty + swayY;
    const hasTransform = Math.abs(tx) > 0.05
      || Math.abs(ty) > 0.05
      || Math.abs(motion.rot) > 0.05
      || Math.abs(motion.sx - 1) > 0.002
      || Math.abs(motion.sy - 1) > 0.002
      || Math.abs(motion.skew) > 0.05;

    const nextTransform = hasTransform
      ? `translate(${tx.toFixed(1)}px, ${ty.toFixed(1)}px) rotate(${motion.rot.toFixed(2)}deg) scale(${motion.sx.toFixed(3)}, ${motion.sy.toFixed(3)}) skewX(${motion.skew.toFixed(2)}deg)`
      : '';
    if (frozen && hitStopFrozenTransform !== null) {
      motionWrap.style.transform = hitStopFrozenTransform;
    } else {
      motionWrap.style.transform = nextTransform;
      hitStopFrozenTransform = nextTransform;
    }

    const showFlash = Boolean(vm.muzzleFlash) && (vm.phase === 'effect' || vm.clip === 'fire');
    if (showFlash) {
      paintSheet(flash, vm.muzzleFlash, 0, rigH > 0 ? rigH * 0.55 : 0);
    } else {
      flash.hidden = true;
    }
  };

  const resizeObserver = typeof ResizeObserver === 'function'
    ? new ResizeObserver(() => {
      if (currentVm) {
        paintCurrent(currentVm, performance.now());
      }
    })
    : null;
  resizeObserver?.observe(viewSurface);

  const tick = (now) => {
    if (currentVm) {
      paintCurrent(currentVm, now);
      rafId = window.requestAnimationFrame(tick);
    } else {
      if (hitMarkerUntil > 0 && now >= hitMarkerUntil) {
        hitMarkerUntil = 0;
        hitMarker.classList.remove('is-active');
      }
      rafId = 0;
    }
  };

  const render = (view) => {
    const now = performance.now();
    const playing = view?.screen === 'play';
    const isFps = playing && view?.camera?.controls === 'fps';
    reticle.hidden = !isFps;

    // Trigger reticle hit-confirm marker and optional viewmodel hit-stop freeze on confirmed player hits (#11882).
    const fb = playing ? view?.combatFeedback ?? null : null;
    if (fb && typeof fb.hitSeq === 'number' && fb.hitSeq > lastHitSeq) {
      lastHitSeq = fb.hitSeq;
      if (fb.hitMarker !== false && isFps) {
        hitMarker.classList.remove('is-active');
        void hitMarker.offsetWidth;
        hitMarker.classList.add('is-active');
        hitMarkerUntil = now + 140;
      }
      if (typeof fb.hitStopMs === 'number' && fb.hitStopMs > 0) {
        hitStopUntil = now + clamp(fb.hitStopMs, 0, 150);
      }
    } else if (!playing) {
      lastHitSeq = 0;
      hitMarkerUntil = 0;
      hitStopUntil = 0;
      hitMarker.classList.remove('is-active');
    }

    // Trigger a brief red edge vignette flash when the party leader loses primary vital HP in play.
    const leader = playing ? view?.party?.[0] ?? null : null;
    const vital = leader ? vitalTrack(leader) : null;
    const hp = vital && typeof vital.current === 'number' ? vital.current : null;
    if (playing && leader && hp !== null) {
      if (lastLeaderName === leader.name && lastLeaderHp !== null && hp < lastLeaderHp) {
        damageFlash.classList.remove('is-hit');
        void damageFlash.offsetWidth;
        damageFlash.classList.add('is-hit');
      }
      lastLeaderName = leader.name;
      lastLeaderHp = hp;
    } else if (!playing) {
      lastLeaderName = null;
      lastLeaderHp = null;
      damageFlash.classList.remove('is-hit');
    }

    const vm = playing ? view?.viewmodel ?? null : null;
    if (!vm || !vm.sheet?.url) {
      currentVm = null;
      sprite.hidden = true;
      flash.hidden = true;
      motionWrap.style.transform = '';
      rig.classList.remove('is-moving', 'is-raising');
      if (rafId) {
        window.cancelAnimationFrame(rafId);
        rafId = 0;
      }
      lastItemId = null;
      lastClip = null;
      lastLookYaw = null;
      lastLookPitch = null;
      swayX = 0;
      swayY = 0;
      swayDueX = 0;
      swayDueY = 0;
      return;
    }

    // Feed look-inertia sway from camera yaw/pitch delta (#11882).
    const swayAmp = clamp(Number(vm.swayAmplitude ?? 1), 0, 3);
    const yaw = typeof vm.lookYaw === 'number' ? vm.lookYaw : (typeof view?.camera?.yaw === 'number' ? view.camera.yaw : null);
    const pitch = typeof vm.lookPitch === 'number' ? vm.lookPitch : (typeof view?.camera?.pitch === 'number' ? view.camera.pitch : null);
    if (swayAmp > 0 && yaw !== null && pitch !== null) {
      if (lastLookYaw !== null && lastLookPitch !== null) {
        const dYaw = shortestAngleDelta(lastLookYaw, yaw);
        const dPitch = pitch - lastLookPitch;
        if (Math.abs(dYaw) > 0.01 && Math.abs(dYaw) < 90) {
          swayDueX = clamp(swayX + swayDueX - dYaw * 0.55 * swayAmp, -18 * swayAmp, 18 * swayAmp) - swayX;
        }
        if (Math.abs(dPitch) > 0.01 && Math.abs(dPitch) < 60) {
          swayDueY = clamp(swayY + swayDueY + dPitch * 0.45 * swayAmp, -14 * swayAmp, 14 * swayAmp) - swayY;
        }
      }
      lastLookYaw = yaw;
      lastLookPitch = pitch;
    } else if (swayAmp <= 0) {
      swayX = 0;
      swayY = 0;
      swayDueX = 0;
      swayDueY = 0;
    }

    const itemChanged = vm.itemId !== lastItemId;
    const clipChanged = vm.clip !== lastClip;
    if (itemChanged || clipChanged) {
      clipStartedAt = now;
    }
    if (itemChanged) {
      rig.classList.remove('is-raising');
      void rig.offsetWidth;
      rig.classList.add('is-raising');
    }
    lastItemId = vm.itemId;
    lastClip = vm.clip;
    currentVm = vm;
    vmAt = now;
    vmRuns = view?.clock?.advancing === true;

    const scale = Number(vm.scale ?? 1);
    const bob = Number(vm.bobAmplitude ?? 1);
    const offsetX = Number(vm.offsetX ?? 0);
    const offsetY = Number(vm.offsetY ?? 0);
    rig.style.setProperty('--gb-vm-scale', String(scale));
    rig.style.setProperty('--gb-vm-bob', String(bob));
    rig.style.setProperty('--gb-vm-offset-x', `${offsetX}%`);
    rig.style.setProperty('--gb-vm-offset-y', `${offsetY}%`);
    rig.classList.toggle('is-moving', Boolean(vm.moving) && bob > 0);

    paintCurrent(vm, now);

    if (!rafId) {
      rafId = window.requestAnimationFrame(tick);
    }
  };

  const dispose = () => {
    resizeObserver?.disconnect();
    if (rafId) {
      window.cancelAnimationFrame(rafId);
      rafId = 0;
    }
    layer.remove();
  };

  return { render, dispose };
}
