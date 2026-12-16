import { element } from '../dom.js';
import { vitalTrack } from './members.js';

/**
 * First-person weapon viewmodel, FPS reticle, and hit-damage vignette flash
 * mounted inside `.gb-view-surface`. Non-interactive (`pointer-events: none`);
 * reads `projection.viewmodel`, `projection.camera`, and `projection.party[0]`.
 */
export function createViewmodel(viewSurface) {
  const sprite = element('div', { class: 'gb-viewmodel-sprite', hidden: true });
  const flash = element('div', { class: 'gb-viewmodel-flash', hidden: true });
  const rig = element('div', { class: 'gb-viewmodel-rig' }, flash, sprite);
  const reticle = element('div', { class: 'gb-fps-reticle', 'aria-hidden': 'true', hidden: true });
  const damageFlash = element('div', { class: 'gb-damage-flash', 'aria-hidden': 'true' });
  const layer = element('div', { class: 'gb-viewmodel-layer', 'aria-hidden': 'true' }, damageFlash, reticle, rig);
  viewSurface.append(layer);

  let lastItemId = null;
  let lastClip = null;
  let lastLeaderHp = null;
  let lastLeaderName = null;
  let clipStartedAt = performance.now();
  let currentVm = null;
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

  const paintCurrent = (vm, now) => {
    const scale = Number(vm.scale ?? 1);
    const surfH = surfaceHeightPx();
    const rigH = surfH > 0 ? surfH * 0.44 * scale : 0;
    const spriteSize = paintSheet(sprite, vm.sheet, frameFor(vm, now), rigH);
    if (spriteSize) {
      rig.style.width = `${spriteSize.w}px`;
      rig.style.height = `${spriteSize.h}px`;
    } else {
      rig.style.width = '';
      rig.style.height = '';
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
      const frac = Math.min(0.9999, Math.max(0, (vm.phaseElapsedMs ?? 0) / vm.phaseDurationMs));
      return frames[Math.floor(frac * frames.length)];
    }

    const fps = Number(clip.fps) > 0 ? Number(clip.fps) : 6;
    const elapsedSec = Math.max(0, (now - clipStartedAt) / 1000);
    const step = Math.floor(elapsedSec * fps);
    return clip.loop !== false
      ? frames[step % frames.length]
      : frames[Math.min(step, frames.length - 1)];
  };

  const tick = (now) => {
    if (currentVm) {
      paintCurrent(currentVm, now);
      rafId = window.requestAnimationFrame(tick);
    } else {
      rafId = 0;
    }
  };

  const render = (view) => {
    const playing = view?.screen === 'play';
    const isFps = playing && view?.camera?.controls === 'fps';
    reticle.hidden = !isFps;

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
      rig.classList.remove('is-moving', 'is-raising');
      if (rafId) {
        window.cancelAnimationFrame(rafId);
        rafId = 0;
      }
      lastItemId = null;
      lastClip = null;
      return;
    }

    const itemChanged = vm.itemId !== lastItemId;
    const clipChanged = vm.clip !== lastClip;
    if (itemChanged || clipChanged) {
      clipStartedAt = performance.now();
    }
    if (itemChanged) {
      rig.classList.remove('is-raising');
      void rig.offsetWidth;
      rig.classList.add('is-raising');
    }
    lastItemId = vm.itemId;
    lastClip = vm.clip;
    currentVm = vm;

    const scale = Number(vm.scale ?? 1);
    const bob = Number(vm.bobAmplitude ?? 1);
    const offsetY = Number(vm.offsetY ?? 0);
    rig.style.setProperty('--gb-vm-scale', String(scale));
    rig.style.setProperty('--gb-vm-bob', String(bob));
    rig.style.setProperty('--gb-vm-offset-y', `${offsetY}%`);
    rig.classList.toggle('is-moving', Boolean(vm.moving) && bob > 0);

    paintCurrent(vm, performance.now());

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
