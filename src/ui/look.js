/**
 * The Game's look: one stylesheet of theme variables (a skin overrides the
 * colours and adds its tile, frame and button faces) and the panel layout.
 * Layout ratios arrive as CSS variables set by layout.js (--gb-main-rows,
 * --gb-side-width, --gb-text-scale, --gb-control-scale, --gb-portrait-scale);
 * the arrangement and screen arrive as data attributes on the frame.
 */

export const BASE_LOOK = `
[data-tales-panel] {
  --gb-background: #15131c;
  --gb-inset: #0b0a10;
  --gb-text: #ebe3cc;
  --gb-muted: #948c78;
  --gb-accent: #e6b450;
  --gb-border: #7a6440;
  --gb-button: #262131;
  --gb-button-text: #ebe3cc;
  --gb-page: #e9e1cb;
  --gb-page-text: #1b1712;
  --gb-page-accent: #8a4b0f;
  --gb-page-link: #1f3f86;
  --gb-good: #7fc46a;
  --gb-warn: #e6b450;
  --gb-bad: #e0604f;
  --gb-foe: #d58ce0;
  --gb-font: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
  --gb-heading-font: var(--gb-font);
  --gb-prose-font: Georgia, "Iowan Old Style", "Liberation Serif", serif;
  --gb-mono-font: ui-monospace, "DejaVu Sans Mono", "Cascadia Mono", Consolas, monospace;
  position: absolute; inset: 0; container-type: size; overflow: hidden;
  color: var(--gb-text); font-family: var(--gb-font);
}
[data-tales-panel] *, [data-tales-panel] *::before, [data-tales-panel] *::after { box-sizing: border-box; }
[data-tales-panel] [hidden] { display: none !important; }
.gb-frame {
  --gb-gap: clamp(3px, .7cqmin, 8px);
  position: absolute; inset: 0; display: grid; gap: var(--gb-gap); padding: var(--gb-gap);
  font-size: calc(clamp(11px, 1.9cqmin, 22px) * var(--gb-text-scale) * var(--rusty-ui-scale, 1)); line-height: 1.2;
}
.gb-frame button, .gb-frame input, .gb-frame select { font: inherit; }

/* Play and combat. Standard: art-first view expands to the top edge; status sits over the side column. */
.gb-frame[data-arrangement="standard"] {
  grid-template-columns: minmax(0, 1fr) calc(var(--gb-side-width) * 1cqw);
  grid-template-rows: auto var(--gb-main-rows);
  grid-template-areas: "view status" "view side" "log side";
}
/* Ultrawide: portraits take the left column; view expands to the top edge; status sits over map/context. */
.gb-frame[data-arrangement="ultrawide"] {
  grid-template-columns: calc(var(--gb-side-width) * .55cqw) minmax(0, 1fr) calc(var(--gb-side-width) * .75cqw);
  grid-template-rows: auto var(--gb-main-rows);
  grid-template-areas: "portraits view status" "portraits view map" "portraits log controls";
}
/* The desktop window's Servo has no container units: there the frame fills the window, so size columns, type scale and gaps by it. */
@supports not (width: 1cqw) {
  .gb-frame {
    --gb-gap: clamp(3px, .7vmin, 8px);
    font-size: calc(clamp(11px, 1.9vmin, 22px) * var(--gb-text-scale) * var(--rusty-ui-scale, 1));
  }
  .gb-frame[data-arrangement="standard"] { grid-template-columns: minmax(0, 1fr) calc(var(--gb-side-width) * 1vw); }
  .gb-frame[data-arrangement="ultrawide"] { grid-template-columns: calc(var(--gb-side-width) * .55vw) minmax(0, 1fr) calc(var(--gb-side-width) * .75vw); }
}
/* Tall: one column; the map rides on the view, portraits become a strip. */
.gb-frame[data-arrangement="tall"] {
  grid-template-columns: minmax(0, 1fr);
  grid-template-rows: auto var(--gb-main-rows) auto auto;
  grid-template-areas: "status" "view" "log" "controls" "portraits";
}
/* Full-viewport FPS HUD preset: full-screen 3D viewport with compact bottom status strip; modals stay full-stage. */
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] {
  padding: 0;
  gap: 0;
  grid-template-columns: minmax(0, 1fr);
  grid-template-rows: minmax(0, 1fr) auto;
  grid-template-areas: "view" "status";
}
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-view {
  border: 0;
  border-radius: 0;
  box-shadow: none;
}
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-log-row,
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-side,
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-bottom-hotbar-dock,
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-fps-bar {
  display: none;
}
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-status {
  grid-area: status;
  border-radius: 0;
  border-left: 0;
  border-right: 0;
  border-bottom: 0;
  padding: .35em .8em;
}
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-overlay,
.gb-frame[data-screen="play"][data-layout-preset="full_viewport"] .gb-inventory {
  grid-area: 1 / 1 / 3 / 2;
  margin: .8em auto;
  width: min(94%, 70em);
}
/* Classic FPS bottom status bar preset (Doom-style): full-width 3D viewport over a compact ~80px bottom bar
   with reactive leader portrait, big vital/track counters, arms strip, and quick menu/mouselook controls. */
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] {
  padding: 0;
  gap: 0;
  grid-template-columns: minmax(0, 1fr);
  grid-template-rows: minmax(0, 1fr) auto;
  grid-template-areas: "view" "fpsbar";
}
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-view {
  border: 0;
  border-radius: 0;
  box-shadow: none;
}
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-status,
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-log-row,
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-side,
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-bottom-hotbar-dock {
  display: none;
}
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-fps-bar {
  grid-area: fpsbar;
  display: grid;
  grid-template-columns: auto minmax(0, 1fr) auto;
  align-items: center;
  gap: .55em;
  min-height: 74px;
  max-height: 84px;
  padding: .28em .65em;
  border-radius: 0;
  border-left: 0;
  border-right: 0;
  border-bottom: 0;
}
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-overlay {
  grid-area: 1 / 1 / 2 / 2;
  margin: .7em auto;
  width: min(92%, 64em);
  align-self: center;
  height: fit-content;
  max-height: calc(100% - 1.4em);
}
.gb-frame[data-screen="play"][data-layout-preset="fps_bar"] .gb-inventory {
  grid-area: 1 / 1 / 2 / 2;
  margin: .7em auto;
  width: min(92%, 68em);
  height: calc(100% - 1.4em);
}
.gb-fpsbar-zone { display: flex; align-items: center; gap: .55em; min-width: 0; }
.gb-fpsbar-left { justify-content: flex-start; flex: none; }
.gb-fpsbar-center { justify-content: center; gap: .5em; }
.gb-fpsbar-right { justify-content: flex-end; gap: .5em; flex: none; }
.gb-fpsbar-right-stats { display: flex; align-items: center; gap: .45em; flex-wrap: nowrap; }
.gb-fpsbar-actions { display: flex; flex-wrap: nowrap; flex: none; align-items: center; justify-content: flex-end; gap: .25em; }
.gb-fpsbar-icon-btn {
  width: 32px; height: 32px; padding: 0; flex: none;
  display: inline-grid; place-items: center;
  font-size: 1.05em; line-height: 1;
}
.gb-fpsbar-icon-btn[hidden] { display: none; }
.gb-fps-bar[data-squad="true"] .gb-fpsbar-metric { min-width: 3.6em; padding: .16em .42em; }
.gb-fps-bar[data-squad="true"] .gb-fpsbar-value { font-size: 1.28em; }
.gb-fps-bar[data-squad="true"] .gb-fpsbar-right-stats { gap: .32em; }
.gb-fpsbar-metric {
  display: flex; flex-direction: column; align-items: center; justify-content: center;
  padding: .18em .55em; min-width: 4.4em;
  background: color-mix(in srgb, var(--gb-inset) 92%, #000);
  border: 1px solid color-mix(in srgb, var(--gb-border) 75%, transparent);
  border-radius: 3px;
}
.gb-fpsbar-value {
  font-family: var(--gb-mono-font); font-size: 1.45em; font-weight: 800; line-height: 1.05;
  color: var(--gb-accent); font-variant-numeric: tabular-nums; white-space: nowrap;
}
.gb-fpsbar-value small { font-size: .56em; font-weight: 600; color: var(--gb-muted); margin-left: 1px; }
.gb-fpsbar-metric.gb-tone-good .gb-fpsbar-value { color: var(--gb-good); }
.gb-fpsbar-metric.gb-tone-warn .gb-fpsbar-value { color: var(--gb-accent); }
.gb-fpsbar-metric.gb-tone-bad .gb-fpsbar-value { color: var(--gb-bad); }
.gb-fpsbar-label {
  font-family: var(--gb-mono-font); font-size: .64em; font-weight: 700; letter-spacing: .09em;
  text-transform: uppercase; color: var(--gb-muted); margin-top: .12em;
}
.gb-fpsbar-portrait {
  position: relative; width: 64px; height: 64px; padding: 2px; flex: none;
  display: grid; place-items: center; overflow: hidden;
  border: 2px solid var(--gb-border); border-radius: 3px; background: var(--gb-inset);
}
.gb-fpsbar-portrait[data-portrait-state="hurt"] { border-color: #c24b3a; }
.gb-fpsbar-portrait[data-portrait-state="critical"] { border-color: #ef3b2d; box-shadow: inset 0 0 10px rgba(239, 59, 45, 0.45); }
.gb-fpsbar-portrait[data-portrait-state="dead"] { filter: grayscale(1) brightness(.6); }
.gb-fpsbar-face { width: 100%; height: 100%; object-fit: contain; image-rendering: pixelated; }
.gb-fpsbar-initial { font-size: 1.6em; font-weight: 800; color: var(--gb-accent); }
.gb-fpsbar-arms {
  display: flex; flex-direction: column; align-items: center; gap: .18em;
  padding: .18em .4em; border: 1px solid color-mix(in srgb, var(--gb-border) 65%, transparent);
  border-radius: 3px; background: color-mix(in srgb, var(--gb-inset) 88%, #000);
}
.gb-fpsbar-arms-head { margin-top: 0; font-size: .58em; }
.gb-fpsbar-arms-grid { display: grid; grid-template-columns: repeat(3, 1.55em); gap: .18em; }
.gb-fpsbar-arm {
  padding: .08em 0; font-family: var(--gb-mono-font); font-size: .78em; font-weight: 800;
  text-align: center; line-height: 1.15; opacity: .38;
}
.gb-fpsbar-squad {
  display: flex; align-items: center; gap: .4em;
  padding: .16em .38em;
  border: 1px solid color-mix(in srgb, var(--gb-border) 68%, transparent);
  border-radius: 3px;
  background: color-mix(in srgb, var(--gb-inset) 90%, #000);
}
.gb-fpsbar-squad[hidden] { display: none; }
.gb-fpsbar-squad-tiles { display: flex; align-items: center; gap: .25em; }
.gb-fpsbar-squad-tile {
  position: relative; width: 42px; padding: 2px;
  display: flex; flex-direction: column; align-items: center; gap: 2px;
  border: 1px solid color-mix(in srgb, var(--gb-border) 70%, transparent);
  border-radius: 3px; background: var(--gb-inset);
}
.gb-fpsbar-squad-tile.is-leader {
  border-color: var(--gb-accent);
  box-shadow: 0 0 0 1px color-mix(in srgb, var(--gb-accent) 65%, transparent);
}
.gb-fpsbar-squad-tile.is-down { filter: grayscale(1) brightness(.6); opacity: .75; }
.gb-fpsbar-squad-key {
  position: absolute; top: 1px; left: 2px; z-index: 1;
  font-family: var(--gb-mono-font); font-size: .56em; font-weight: 800;
  color: var(--gb-ink); text-shadow: 0 1px 2px #000;
}
.gb-fpsbar-squad-avatar {
  width: 34px; height: 34px; display: grid; place-items: center; overflow: hidden;
}
.gb-fpsbar-squad-face { width: 100%; height: 100%; object-fit: contain; image-rendering: pixelated; }
.gb-fpsbar-squad-initial { font-size: 1em; font-weight: 800; color: var(--gb-accent); }
.gb-fpsbar-squad-bars { width: 100%; display: flex; flex-direction: column; gap: 1px; }
.gb-fpsbar-microbar {
  display: block; width: 100%; height: 3px; border-radius: 1px; overflow: hidden;
  background: rgba(0, 0, 0, .65);
}
.gb-fpsbar-microbar-fill { display: block; height: 100%; }
.gb-fpsbar-microbar-hp .gb-fpsbar-microbar-fill { background: var(--gb-good, #52c96d); }
.gb-fpsbar-microbar-sec .gb-fpsbar-microbar-fill { background: #5da6e8; }
.gb-fpsbar-stances {
  display: grid; grid-template-columns: repeat(2, auto); gap: 2px;
}
.gb-fpsbar-stance {
  padding: .12em .3em; font-family: var(--gb-mono-font); font-size: .62em; font-weight: 800;
  letter-spacing: .04em; opacity: .65;
  border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent);
  border-radius: 2px; background: var(--gb-inset); color: var(--gb-muted);
}
.gb-fpsbar-stance.is-active {
  opacity: 1; color: var(--gb-accent); border-color: var(--gb-accent);
  background: color-mix(in srgb, var(--gb-accent) 18%, var(--gb-inset));
}
.gb-fpsbar-arm.is-owned { opacity: .88; color: var(--gb-text); }
.gb-fpsbar-arm.is-equipped { opacity: 1; color: var(--gb-accent); border-color: var(--gb-accent); box-shadow: inset 0 0 6px color-mix(in srgb, var(--gb-accent) 35%, transparent); }
/* Widescreen bottom-bar preset (MMX-style full-bleed cutout HUD, #11746):
   full-bleed 100% 3D/2D viewport behind compact bottom-anchored cutout clusters
   (bottom-left collapsible log/console, bottom-center shrink-wrapped portraits + hotbar,
   bottom-right tight minimap/clock/controls) with transparent cutouts and zero dead gutters. */
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"] {
  gap: .24em;
  padding: .28em;
  background: transparent;
  grid-template-columns: minmax(15.5em, 25%) minmax(0, 1fr) auto auto;
  grid-template-rows: minmax(0, 1fr) auto auto auto;
  grid-template-areas:
    "view view view view"
    "log center status status"
    "log center map controls"
    "log center map controls";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-right-map-side="right"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-right-map-side="right"] {
  grid-template-areas:
    "view view view view"
    "log center status status"
    "log center controls map"
    "log center controls map";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-right-stack="status_bottom"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-right-stack="status_bottom"] {
  grid-template-areas:
    "view view view view"
    "log center map controls"
    "log center map controls"
    "log center status status";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-right-stack="status_bottom"][data-right-map-side="right"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-right-stack="status_bottom"][data-right-map-side="right"] {
  grid-template-areas:
    "view view view view"
    "log center controls map"
    "log center controls map"
    "log center status status";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-right-stack="map_bottom_right"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-right-stack="map_bottom_right"] {
  grid-template-areas:
    "view view view view"
    "log center controls map"
    "log center controls map"
    "log center status map";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-show-controls="false"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-show-controls="false"] {
  grid-template-columns: minmax(15.5em, 25%) minmax(0, 1fr) auto;
  grid-template-areas:
    "view view view"
    "log center status"
    "log center map"
    "log center map";
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"][data-show-controls="false"][data-right-stack="status_bottom"],
.gb-frame[data-screen="combat"][data-layout-preset="widescreen_bar"][data-show-controls="false"][data-right-stack="status_bottom"] {
  grid-template-areas:
    "view view view"
    "log center map"
    "log center map"
    "log center status";
}
.gb-frame[data-layout-preset="widescreen_bar"][data-show-controls="false"] .gb-controls { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-portraits[hidden],
.gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud-panel-slot[hidden] { display: none; }
.gb-center-hud-panel-slot {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: .24em .42em;
}
.gb-hud-center-panel {
  border: 0;
  padding: 0;
  background: transparent;
}
.gb-hud-center-panel > .gb-hud-module-title {
  margin: 0 0 .18em;
  font-size: .7em;
  text-transform: uppercase;
  letter-spacing: .08em;
  text-align: center;
  color: var(--gb-muted);
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-view {
  grid-area: 1 / 1 / -1 / -1;
  box-shadow: none;
  border-color: transparent;
  z-index: 0;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-fps-bar { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-side { display: contents; }
.gb-center-hud[hidden] { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log-row,
.gb-frame[data-layout-preset="widescreen_bar"] .gb-status,
.gb-frame[data-layout-preset="widescreen_bar"] .gb-map,
.gb-frame[data-layout-preset="widescreen_bar"] .gb-controls {
  position: relative;
  z-index: 6;
  background: color-mix(in srgb, var(--gb-background) calc(var(--gb-hud-backdrop-alpha, 0.88) * 100%), transparent);
  backdrop-filter: blur(4px);
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud {
  grid-area: center;
  align-self: end;
  justify-self: center;
  position: relative;
  z-index: 5;
  display: flex;
  flex-direction: column;
  align-items: stretch;
  gap: 0;
  width: fit-content;
  max-width: 100%;
  overflow: visible;
  background: color-mix(in srgb, var(--gb-background) calc(var(--gb-hud-backdrop-alpha, 0.88) * 100%), transparent);
  backdrop-filter: blur(4px);
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-status {
  grid-area: status;
  align-self: end;
  justify-self: end;
  width: fit-content;
  max-width: 100%;
  padding: .18em .45em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log-row {
  grid-area: log;
  align-self: end;
  justify-self: start;
  width: 100%;
  height: min(24cqh, 15.5em);
  max-height: 24cqh;
  min-height: 8.5em;
  grid-template-rows: minmax(0, 1fr);
  overflow: hidden;
  background: transparent;
  backdrop-filter: none;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log {
  height: 100%;
  max-height: 100%;
  overflow: hidden;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-page {
  font-size: calc(.84em * var(--gb-log-text-scale, 1));
  line-height: 1.28;
  padding: .3em .55em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log-row:has(.gb-log[data-log-collapsed="true"]) {
  height: auto;
  min-height: 0;
  max-height: 4.8em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log[data-log-collapsed="true"] .gb-page {
  max-height: 2.3em;
  padding: .22em .45em;
  overflow: hidden;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-tabs {
  flex-wrap: nowrap;
  gap: .12em;
  padding-inline: .18em;
  overflow: hidden;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-tab {
  margin: .18em 0 0;
  padding: .12em .42em;
  font-size: .78em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-journal-tools {
  gap: .12em;
  min-width: 0;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-icon-btn {
  min-width: 1.5em;
  padding: .14em .2em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-log-collapse-btn,
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-cmd-toggle {
  margin: .18em 0 0;
  padding: .12em .32em;
  font-size: .74em;
}
.gb-frame:not([data-layout-preset="widescreen_bar"]) .gb-log-collapse-btn { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-portraits {
  position: relative;
  width: 100%;
  max-width: 100%;
  max-height: 18cqh;
  min-height: 0;
  overflow: visible;
  border: 0;
  border-image: none;
  box-shadow: none;
  background: transparent;
  backdrop-filter: none;
}
.gb-frame[data-layout-preset="widescreen_bar"][data-has-hotbar="false"] .gb-portraits { max-height: 24cqh; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-portraits > h2 { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-portraits ol {
  grid-template-columns: none;
  grid-auto-flow: column;
  grid-auto-columns: minmax(calc(4.4em * var(--gb-portrait-scale)), 1fr);
  width: 100%;
  justify-content: stretch;
  padding: .22em .32em .18em;
  gap: .3em;
}
.gb-frame[data-layout-preset="widescreen_bar"][data-has-hotbar="false"] .gb-portraits ol {
  grid-auto-columns: minmax(calc(4.4em * var(--gb-portrait-scale)), 6.1em);
  justify-content: center;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-card .gb-face {
  max-height: 7.4cqh;
  aspect-ratio: 1;
  margin: 0 auto;
  width: auto;
  max-width: 100%;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-card .gb-name { font-size: .76em; padding: .04em .14em; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-card .gb-amount { font-size: .7em; line-height: 1.08; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-bottom-hotbar-dock {
  position: relative;
  width: 100%;
  max-width: 100%;
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  padding: .18em .32em .22em;
  overflow: visible;
  max-height: 9.5cqh;
  border: 0;
  border-top: 1px solid color-mix(in srgb, var(--gb-border) 65%, transparent);
  border-image: none;
  box-shadow: none;
  background: transparent;
  backdrop-filter: none;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-bottom-hotbar-dock[hidden] { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-hud-divider:not([hidden]) + .gb-bottom-hotbar-dock { border-top: 0; }
.gb-hotbar-scroll {
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: .24em;
  max-width: 100%;
  overflow-x: auto;
  overflow-y: hidden;
}
.gb-hud-ornament {
  position: absolute;
  pointer-events: none;
  user-select: none;
  display: block;
  image-rendering: pixelated;
}
.gb-hud-ornament[data-gb-sampling="linear"] { image-rendering: auto; }
.gb-hud-ornament[hidden],
.gb-hud-ornament.gb-flank-cramped { display: none; }
.gb-frame:not([data-layout-preset="widescreen_bar"]) .gb-hud-ornament { display: none; }
.gb-hud-flank-left {
  bottom: calc(var(--gb-hud-chrome-bw, 1px) * -1);
  right: calc(100% + var(--gb-hud-chrome-bw, 1px) - 2px);
  height: calc(100% + var(--gb-hud-chrome-bw, 1px) * 2);
  width: auto;
  max-width: min(var(--gb-flank-max-w, 10.5em), clamp(3.5em, 9.5cqw, 10.5em));
  object-fit: contain;
  object-position: right bottom;
  z-index: 4;
}
.gb-hud-flank-right {
  bottom: calc(var(--gb-hud-chrome-bw, 1px) * -1);
  left: calc(100% + var(--gb-hud-chrome-bw, 1px) - 2px);
  height: calc(100% + var(--gb-hud-chrome-bw, 1px) * 2);
  width: auto;
  max-width: min(var(--gb-flank-max-w, 10.5em), clamp(3.5em, 9.5cqw, 10.5em));
  object-fit: contain;
  object-position: left bottom;
  z-index: 4;
}
.gb-hud-divider {
  position: relative;
  flex-shrink: 0;
  width: 100%;
  height: 10px;
  object-fit: fill;
  z-index: 7;
}
.gb-hud-center-cap {
  bottom: calc(100% + var(--gb-hud-chrome-bw, 1px) - 3px);
  left: 50%;
  transform: translateX(-50%);
  max-width: 90%;
  max-height: 3.4em;
  width: auto;
  height: auto;
  object-fit: contain;
  z-index: 7;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-hotbar-slot {
  width: 2.45em;
  height: 2.45em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-map {
  grid-area: map;
  align-self: end;
  justify-self: end;
  width: clamp(calc(6.6em * var(--gb-map-scale, 1)), calc(10.5cqw * var(--gb-map-scale, 1)), calc(9.6em * var(--gb-map-scale, 1)));
  min-height: 6em;
  max-height: calc(16.5cqh * var(--gb-map-scale, 1));
  overflow: visible;
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"] .gb-map {
  aspect-ratio: 1;
  min-height: 0;
  padding: 0;
}
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"] .gb-map > h2 { display: none; }
.gb-frame[data-screen="play"][data-layout-preset="widescreen_bar"] .gb-map-wrap {
  padding: 0;
  width: 100%;
  height: 100%;
}
.gb-frame[data-layout-preset="widescreen_bar"][data-minimap-shape="circle"] .gb-map {
  border-radius: 50%;
  aspect-ratio: 1;
  width: clamp(calc(6.6em * var(--gb-map-scale, 1)), calc(10.5cqw * var(--gb-map-scale, 1)), calc(9.4em * var(--gb-map-scale, 1)));
  min-height: 0;
  padding: 0;
  border-image: none;
  border: 2px solid color-mix(in srgb, var(--gb-accent) 72%, var(--gb-border));
  box-shadow: inset 0 0 12px rgba(0, 0, 0, .65), 0 4px 14px rgba(0, 0, 0, .55);
}
.gb-frame[data-layout-preset="widescreen_bar"][data-minimap-shape="circle"] .gb-map-wrap {
  border-radius: 50%;
  overflow: hidden;
}
.gb-frame[data-layout-preset="widescreen_bar"][data-has-minimap-bezel="true"] .gb-map {
  border-color: transparent;
  border-image: none;
  box-shadow: none;
}
.gb-map-bezel {
  display: none;
  position: absolute;
  inset: -2px;
  pointer-events: none;
  user-select: none;
  z-index: 4;
  background-position: center;
  background-size: 100% 100%;
  background-repeat: no-repeat;
}
.gb-spellbook[data-has-school-page="true"] .gb-sb-body {
  background: linear-gradient(rgba(10, 12, 16, .68), rgba(10, 12, 16, .74)), var(--gb-sb-page-bg) center / cover no-repeat;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-controls {
  grid-area: controls;
  align-self: end;
  justify-self: end;
  width: clamp(7.4em, 12cqw, 11em);
  max-height: 24cqh;
  overflow-y: auto;
  padding: .24em .32em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-controls button {
  padding: .16em .28em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-overlay {
  grid-area: 1 / 1 / 2 / 5;
  margin: .6em auto;
  width: min(88%, 62em);
  max-width: min(88%, 62em);
  align-self: center;
  height: fit-content;
  max-height: calc(100% - 1.2em);
  z-index: 15;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-inventory {
  grid-area: 1 / 1 / 2 / 5;
  margin: .55em auto;
  width: min(76%, 58em);
  max-width: min(76%, 58em);
  align-self: start;
  height: min(92%, 34em);
  max-height: calc(100% - 1.1em);
  z-index: 14;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-spellbook {
  grid-area: 1 / 1 / 2 / 5;
  margin: .55em auto;
  width: min(74%, 56em);
  max-width: min(74%, 56em);
  align-self: start;
  max-height: calc(100% - 1.1em);
  z-index: 14;
}
@supports not (width: 1cqw) {
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-log-row { max-height: 24vh; }
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-tabs {
  flex-wrap: nowrap;
  gap: .12em;
  padding-inline: .18em;
  overflow: hidden;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-tab {
  margin: .18em 0 0;
  padding: .12em .42em;
  font-size: .78em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-journal-tools {
  gap: .12em;
  min-width: 0;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-icon-btn {
  min-width: 1.5em;
  padding: .14em .2em;
}
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-log-collapse-btn,
.gb-frame[data-layout-preset="widescreen_bar"] .gb-log .gb-cmd-toggle {
  margin: .18em 0 0;
  padding: .12em .32em;
  font-size: .74em;
}
.gb-frame:not([data-layout-preset="widescreen_bar"]) .gb-log-collapse-btn { display: none; }
.gb-frame[data-layout-preset="widescreen_bar"] .gb-portraits { max-height: 18vh; }
  .gb-frame[data-layout-preset="widescreen_bar"][data-has-hotbar="false"] .gb-portraits { max-height: 24vh; }
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-card .gb-face { max-height: 7.8vh; }
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-bottom-hotbar-dock { max-height: 9.5vh; }
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-map { max-height: calc(16.5vh * var(--gb-map-scale, 1)); }
  .gb-frame[data-layout-preset="widescreen_bar"] .gb-controls { max-height: 16.5vh; }
}
/* First-person weapon viewmodel, FPS reticle, mouselook hint & damage flash inside the 3D viewport surface. */
.gb-view-surface:focus { outline: none; }
.gb-view-surface[data-fps-cursor="unlocked"] { cursor: crosshair; }
.gb-view-surface[data-fps-cursor="locked"] { cursor: none; }
.gb-reticle-prompt {
  position: absolute;
  left: 50%;
  top: 56%;
  transform: translate(-50%, 0);
  z-index: 4;
  pointer-events: none;
  display: inline-flex;
  align-items: center;
  gap: .45em;
  padding: .28em .72em;
  border-radius: 999px;
  font-family: var(--gb-body-font);
  font-size: .82em;
  font-weight: 600;
  letter-spacing: .02em;
  color: rgba(250, 246, 236, 0.96);
  background: rgba(12, 11, 16, 0.78);
  border: 1px solid color-mix(in srgb, var(--gb-accent) 60%, rgba(255, 255, 255, 0.25));
  box-shadow: 0 3px 12px rgba(0, 0, 0, 0.55);
  white-space: nowrap;
}
.gb-reticle-prompt[hidden] { display: none; }
.gb-reticle-prompt kbd {
  display: inline-block;
  min-width: 1.5em;
  text-align: center;
  padding: .08em .38em;
  border-radius: 3px;
  font-family: var(--gb-mono-font);
  font-size: .86em;
  font-weight: 700;
  color: #141216;
  background: var(--gb-accent);
  box-shadow: inset 0 -1px 0 rgba(0, 0, 0, 0.3);
}
.gb-reticle-prompt.gb-reticle-prompt-far {
  opacity: .72;
  border-color: rgba(255, 255, 255, 0.2);
}
.gb-reticle-prompt-sub {
  font-size: .85em;
  color: rgba(220, 214, 200, 0.78);
  font-weight: 400;
}
.gb-fps-lock-hint {
  position: absolute;
  left: 50%;
  bottom: .9em;
  transform: translateX(-50%);
  z-index: 4;
  pointer-events: none;
  padding: .24em .75em;
  border-radius: 999px;
  font-family: var(--gb-mono-font);
  font-size: .74em;
  letter-spacing: .03em;
  color: rgba(245, 240, 228, 0.92);
  background: rgba(12, 11, 16, 0.74);
  border: 1px solid rgba(255, 255, 255, 0.22);
  box-shadow: 0 2px 10px rgba(0, 0, 0, 0.5);
  white-space: nowrap;
}
.gb-damage-flash {
  position: absolute;
  inset: 0;
  pointer-events: none;
  opacity: 0;
  background: radial-gradient(ellipse at center, rgba(180, 16, 16, 0.06) 45%, rgba(220, 24, 20, 0.56) 100%);
}
.gb-damage-flash.is-hit {
  animation: gb-hit-flash 240ms ease-out forwards;
}
@keyframes gb-hit-flash {
  0% { opacity: 1; }
  100% { opacity: 0; }
}
.gb-viewmodel-layer {
  position: absolute;
  inset: 0;
  pointer-events: none;
  overflow: hidden;
  z-index: 3;
}
.gb-fps-reticle {
  position: absolute;
  left: 50%;
  top: 50%;
  width: 14px;
  height: 14px;
  transform: translate(-50%, -50%);
}
.gb-fps-reticle::before,
.gb-fps-reticle::after {
  content: "";
  position: absolute;
  background: rgba(255, 255, 255, 0.85);
  box-shadow: 0 0 2px rgba(0, 0, 0, 0.9);
}
.gb-fps-reticle::before { left: 6px; top: 0; width: 2px; height: 14px; }
.gb-fps-reticle::after { left: 0; top: 6px; width: 14px; height: 2px; }
.gb-hit-marker {
  position: absolute;
  left: 50%;
  top: 50%;
  width: 22px;
  height: 22px;
  transform: translate(-50%, -50%) scale(0.75);
  opacity: 0;
  pointer-events: none;
}
.gb-hit-marker::before,
.gb-hit-marker::after {
  content: "";
  position: absolute;
  left: 10px;
  top: 0;
  width: 2px;
  height: 22px;
  background: linear-gradient(
    to bottom,
    rgba(255, 238, 170, 0.96) 0%,
    rgba(255, 238, 170, 0.96) 32%,
    transparent 32%,
    transparent 68%,
    rgba(255, 238, 170, 0.96) 68%,
    rgba(255, 238, 170, 0.96) 100%
  );
  filter: drop-shadow(0 0 2px rgba(0, 0, 0, 0.95));
}
.gb-hit-marker::before { transform: rotate(45deg); }
.gb-hit-marker::after { transform: rotate(-45deg); }
.gb-hit-marker.is-active {
  animation: gb-hit-marker-pop 140ms ease-out 1 forwards;
}
@keyframes gb-hit-marker-pop {
  0% { opacity: 1; transform: translate(-50%, -50%) scale(1.18); }
  100% { opacity: 0; transform: translate(-50%, -50%) scale(0.92); }
}
.gb-viewmodel-rig {
  --gb-vm-scale: 1;
  --gb-vm-bob: 1;
  --gb-vm-offset-x: 0%;
  --gb-vm-offset-y: 0%;
  position: absolute;
  left: calc(50% + var(--gb-vm-offset-x));
  bottom: var(--gb-vm-offset-y);
  height: calc(44% * var(--gb-vm-scale));
  transform: translateX(-50%);
  display: flex;
  align-items: flex-end;
  justify-content: center;
}
.gb-viewmodel-motion {
  position: relative;
  display: flex;
  align-items: flex-end;
  justify-content: center;
  height: 100%;
  transform-origin: 50% 85%;
}
.gb-viewmodel-rig.is-moving {
  animation: gb-vm-bob 0.65s ease-in-out infinite;
}
.gb-viewmodel-rig.is-raising {
  animation: gb-vm-raise 0.22s ease-out 1;
}
.gb-viewmodel-sprite {
  height: 100%;
  background-repeat: no-repeat;
}
.gb-viewmodel-flash {
  position: absolute;
  bottom: 42%;
  height: 55%;
  background-repeat: no-repeat;
  filter: brightness(1.35) drop-shadow(0 0 12px rgba(255, 210, 90, 0.85));
}
.gb-scene-cover {
  position: absolute;
  inset: 0;
  z-index: 5;
  display: flex;
  align-items: center;
  justify-content: center;
  background: var(--gb-inset, #08090e);
  opacity: 0;
  pointer-events: none;
  transition: opacity 180ms ease-out;
}
.gb-scene-cover[data-active="true"] {
  opacity: 1;
  transition: none;
}
.gb-scene-cover-label {
  font-size: 0.92em;
  letter-spacing: 0.14em;
  text-transform: uppercase;
  color: var(--gb-dim, #a8a29e);
  opacity: 0;
}
.gb-scene-cover[data-active="true"] .gb-scene-cover-label {
  animation: gb-scene-cover-caption 220ms ease-out 250ms forwards;
}
@keyframes gb-scene-cover-caption {
  from { opacity: 0; }
  to { opacity: 0.85; }
}
.gb-board-tooltip {
  position: absolute;
  z-index: 4;
  pointer-events: none;
  padding: 0.22em 0.55em;
  border-radius: 3px;
  border: 1px solid var(--gb-border, rgba(212, 180, 110, 0.45));
  background: rgba(12, 13, 18, 0.88);
  color: var(--gb-ink, #f2ead8);
  font-size: 0.78em;
  line-height: 1.25;
  white-space: nowrap;
  box-shadow: 0 2px 8px rgba(0, 0, 0, 0.45);
}
.gb-board-tooltip[hidden] { display: none; }
.gb-gameover-overlay {
  position: absolute;
  inset: 0;
  z-index: 6;
  display: flex;
  align-items: center;
  justify-content: center;
  background: rgba(14, 4, 6, 0.72);
  padding: 1.5em;
}
.gb-gameover-overlay[hidden] {
  display: none;
}
.gb-gameover-card {
  max-width: 28em;
  width: 100%;
  padding: 1.25em 1.5em;
  border: 2px solid color-mix(in srgb, var(--gb-bad, #d84b4b) 70%, var(--gb-border));
  background: color-mix(in srgb, var(--gb-inset) 92%, #1a0608);
  box-shadow: 0 10px 32px rgba(0, 0, 0, 0.75);
  text-align: center;
  display: flex;
  flex-direction: column;
  gap: 0.75em;
}
.gb-gameover-title {
  margin: 0;
  font-size: 1.65em;
  letter-spacing: 0.14em;
  color: var(--gb-bad, #f05a5a);
}
.gb-gameover-detail {
  margin: 0;
  color: var(--gb-ink);
  opacity: 0.9;
  font-size: 0.95em;
  line-height: 1.4;
}
.gb-gameover-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 0.55em;
  margin-top: 0.35em;
}
@keyframes gb-vm-bob {
  0%, 100% { transform: translate(-50%, 0); }
  25% { transform: translate(calc(-50% + 10px * var(--gb-vm-bob)), calc(6px * var(--gb-vm-bob))); }
  50% { transform: translate(-50%, calc(10px * var(--gb-vm-bob))); }
  75% { transform: translate(calc(-50% - 10px * var(--gb-vm-bob)), calc(6px * var(--gb-vm-bob))); }
}
@keyframes gb-vm-raise {
  0% { transform: translate(-50%, 45%); }
  100% { transform: translate(-50%, 0); }
}
/* Title and party screens: one framed sheet over the whole stage (after the arrangements, which it overrides). */
.gb-frame[data-screen="title"], .gb-frame[data-screen="party"] { background: var(--gb-inset); grid-template: minmax(0, 1fr) / minmax(0, 1fr); grid-template-areas: none; }
.gb-frame[data-screen="fx-preview"] { background: transparent; grid-template: minmax(0, 1fr) / minmax(0, 1fr); grid-template-areas: none; padding: 0; gap: 0; }
.gb-fx-preview { position: relative; width: 100%; height: 100%; min-width: 0; min-height: 0; background: transparent; }
.gb-fx-preview .gb-view-surface { position: absolute; inset: 0; width: 100%; height: 100%; }
.gb-fx-preview-badge { position: absolute; left: 10px; top: 10px; z-index: 4; padding: 4px 10px; border-radius: 999px; font: 600 11px/1.3 ui-monospace, SFMono-Regular, Menlo, monospace; letter-spacing: .04em; color: #f0e6cf; background: rgba(10, 12, 20, 0.72); border: 1px solid rgba(212, 168, 83, 0.45); pointer-events: none; }
.gb-sheet { overflow: auto; padding: .9em 1.25em 1.2em; width: min(100%, 76em); justify-self: center; gap: .75em; }
.gb-sheet-body { display: flex; flex-direction: column; gap: .85em; }
.gb-notes { flex: none; color: var(--gb-accent); max-height: 7.5em; overflow: auto; margin: 0; padding: .45em .85em .45em 1.75em; border: 1px solid color-mix(in srgb, var(--gb-accent) 65%, transparent); border-left: 3px solid var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 10%, var(--gb-inset)); border-radius: 3px; overflow-wrap: anywhere; font-size: .92em; line-height: 1.35; }
.gb-notes[hidden] { display: none; }
.gb-sheet h1 { margin: 0; font-size: 1.55em; letter-spacing: .02em; color: var(--gb-accent); line-height: 1.15; font-family: var(--gb-heading-font); }
.gb-sheet h2 { margin: 0; font-size: 1.02em; letter-spacing: .06em; text-transform: uppercase; color: var(--gb-accent); font-family: var(--gb-heading-font); }
.gb-panel > h2, .gb-status strong, .gb-combat-summary strong, .gb-log-tab { font-family: var(--gb-heading-font); }
.gb-action-btn { display: inline-flex; align-items: center; gap: .45em; text-align: left; }
.gb-inline-icon { width: 1.3em; height: 1.3em; flex: none; object-fit: contain; border-radius: 2px; vertical-align: middle; }
.gb-card-cond-strip { position: absolute; top: 2px; right: 2px; display: flex; flex-direction: column; gap: 2px; pointer-events: none; z-index: 2; }
.gb-cond-icon { width: 18px; height: 18px; object-fit: contain; border-radius: 2px; background: rgba(12, 10, 18, 0.82); border: 1px solid rgba(255, 255, 255, 0.35); padding: 1px; }
.gb-sheet-icon-row { display: inline-flex; align-items: center; gap: .35em; }
.gb-sheet h3 { margin: .4em 0 .25em; font-size: .82em; letter-spacing: .08em; text-transform: uppercase; color: var(--gb-muted); }

/* Shared sheet structure: header, cards, badges, drawers, forms and steppers */
.gb-sheet-header { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: .6em 1em; padding-bottom: .65em; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); }
.gb-sheet-title { display: flex; flex-direction: column; gap: .25em; min-width: 0; }
.gb-sheet-sub { color: var(--gb-muted); font-size: .9em; }
.gb-header-actions { display: flex; flex-wrap: wrap; gap: .45em; align-items: center; }
.gb-section-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: .4em .75em; }
.gb-card-box { display: flex; flex-direction: column; gap: .6em; padding: .75em .85em; background: color-mix(in srgb, var(--gb-inset) 60%, var(--gb-background)); border: 1px solid color-mix(in srgb, var(--gb-border) 70%, transparent); border-radius: 4px; }
.gb-card-heading { margin: 0; font-size: .92em; letter-spacing: .08em; text-transform: uppercase; color: var(--gb-accent); }
.gb-subbox { display: flex; flex-direction: column; gap: .45em; padding: .55em .65em; background: color-mix(in srgb, var(--gb-inset) 75%, transparent); border: 1px solid color-mix(in srgb, var(--gb-border) 42%, transparent); border-radius: 3px; }
.gb-hint-bar { padding: .4em .6em; border-radius: 3px; background: color-mix(in srgb, var(--gb-accent) 9%, var(--gb-inset)); border: 1px solid color-mix(in srgb, var(--gb-accent) 30%, transparent); color: var(--gb-text); font-size: .88em; }
.gb-inline-warn { padding: .35em .55em; border-radius: 3px; background: color-mix(in srgb, var(--gb-bad) 14%, var(--gb-inset)); border: 1px solid color-mix(in srgb, var(--gb-bad) 60%, transparent); color: var(--gb-bad); font-size: .88em; }
.gb-divider { height: 1px; background: color-mix(in srgb, var(--gb-border) 40%, transparent); margin: .15em 0; }
.gb-badge-row { display: flex; flex-wrap: wrap; align-items: center; gap: .3em; }
.gb-pill { display: inline-flex; align-items: center; padding: .12em .48em; border-radius: 999px; font-size: .78em; line-height: 1.25; background: color-mix(in srgb, var(--gb-border) 28%, var(--gb-inset)); border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); color: var(--gb-text); white-space: nowrap; }
.gb-pill-accent { background: color-mix(in srgb, var(--gb-accent) 18%, var(--gb-inset)); border-color: color-mix(in srgb, var(--gb-accent) 65%, transparent); color: var(--gb-accent); }
.gb-pill-good { background: color-mix(in srgb, var(--gb-good) 16%, var(--gb-inset)); border-color: color-mix(in srgb, var(--gb-good) 58%, transparent); color: var(--gb-good); }
.gb-pill-bad { background: color-mix(in srgb, var(--gb-bad) 18%, var(--gb-inset)); border-color: color-mix(in srgb, var(--gb-bad) 62%, transparent); color: var(--gb-bad); }
.gb-check-pill { display: inline-flex; align-items: center; gap: .3em; padding: .18em .5em; border-radius: 3px; font-size: .85em; background: color-mix(in srgb, var(--gb-inset) 75%, transparent); border: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); cursor: pointer; }
.gb-compact-list { margin: 0; padding-left: 1.2em; display: flex; flex-direction: column; gap: .3em; font-size: .92em; }

/* Primary and utility buttons */
[data-tales-panel] .gb-sheet button.gb-btn-primary { background: color-mix(in srgb, var(--gb-accent) 24%, var(--gb-button)); border-color: var(--gb-accent); color: var(--gb-accent); font-weight: 700; padding: .3em .95em; outline: 1px solid color-mix(in srgb, var(--gb-accent) 75%, transparent); outline-offset: -1px; }
[data-tales-panel] .gb-sheet button.gb-btn-primary:hover:not(:disabled) { background: color-mix(in srgb, var(--gb-accent) 36%, var(--gb-button)); }
[data-tales-panel] .gb-sheet button.gb-btn-subtle { font-size: .84em; padding: .14em .5em; opacity: .82; }
[data-tales-panel] .gb-sheet button.gb-btn-xs { font-size: .78em; padding: .1em .45em; }
[data-tales-panel] .gb-sheet button.gb-icon-btn { padding: .14em .45em; line-height: 1.1; }
[data-tales-panel] .gb-sheet button.gb-tag-btn { font-size: .8em; padding: .1em .45em; border-radius: 999px; border-image: none; background: color-mix(in srgb, var(--gb-border) 28%, var(--gb-inset)); border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); }

/* Collapsible utility drawers (Title co-op, modules, and display/audio settings) */
.gb-drawer { border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); border-radius: 4px; background: color-mix(in srgb, var(--gb-inset) 55%, var(--gb-background)); }
.gb-drawer > summary { cursor: pointer; padding: .5em .75em; font-size: .86em; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; color: var(--gb-accent); list-style: none; display: flex; align-items: center; justify-content: space-between; user-select: none; }
.gb-drawer > summary::after { content: "▸"; color: var(--gb-muted); font-size: 1em; transition: transform .15s ease; }
.gb-drawer[open] > summary::after { content: "▾"; color: var(--gb-accent); }
.gb-drawer[open] > summary { border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 40%, transparent); }
.gb-drawer-body { display: flex; flex-direction: column; gap: .55em; padding: .65em .75em; }
.gb-settings-drawer { margin-top: .15em; }

/* Settings slider grid & tabbed options (works in both sheet drawer and in-game menu overlay) */
.gb-menu-layout { display: grid; grid-template-columns: minmax(13.5em, 17em) minmax(0, 1fr); gap: 1em; align-items: start; }
@media (max-width: 780px) { .gb-menu-layout { grid-template-columns: 1fr; } }
.gb-menu-rail { display: flex; flex-direction: column; gap: .6em; padding-right: .75em; border-right: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); }
@media (max-width: 780px) { .gb-menu-rail { padding-right: 0; padding-bottom: .6em; border-right: 0; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); } }
.gb-settings { display: flex; flex-direction: column; gap: .6em; min-width: 0; }
.gb-opt-tabs { display: flex; flex-wrap: wrap; gap: .25em; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); padding-bottom: .35em; }
[data-tales-panel] .gb-opt-tab { padding: .3em .72em; font-size: .82em; font-weight: 700; letter-spacing: .04em; text-transform: uppercase; background: color-mix(in srgb, var(--gb-inset) 65%, transparent); color: var(--gb-muted); border: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); border-radius: 3px; cursor: pointer; }
[data-tales-panel] .gb-opt-tab:hover { color: var(--gb-text); border-color: var(--gb-accent); }
[data-tales-panel] .gb-opt-tab.gb-opt-tab-active { background: color-mix(in srgb, var(--gb-accent) 18%, var(--gb-inset)); color: var(--gb-accent); border-color: var(--gb-accent); }
.gb-opt-badge { opacity: .85; font-size: .92em; }
.gb-opt-panel { display: flex; flex-direction: column; gap: .55em; padding-top: .15em; }
.gb-opt-panel[hidden] { display: none; }
.gb-opt-heading { margin: .25em 0 .05em; font-size: .78em; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; color: var(--gb-accent); }
.gb-opt-row { display: flex; flex-direction: column; gap: .2em; }
.gb-opt-toggle { display: inline-flex; align-items: center; gap: .5em; cursor: pointer; font-size: .9em; color: var(--gb-text); }
.gb-opt-toggle input[type="checkbox"] { accent-color: var(--gb-accent); width: 1.05em; height: 1.05em; margin: 0; }
.gb-opt-desc { color: var(--gb-muted); font-size: .78em; line-height: 1.35; }
.gb-opt-empty { margin: .3em 0; font-size: .88em; }
.gb-controls-grid { display: grid; grid-template-columns: auto 1fr; gap: .28em .9em; font-size: .84em; align-items: baseline; padding: .45em .6em; border: 1px solid color-mix(in srgb, var(--gb-border) 40%, transparent); border-radius: 3px; background: color-mix(in srgb, var(--gb-inset) 60%, transparent); }
.gb-ctrl-key { font-family: var(--gb-mono-font); font-size: .9em; color: var(--gb-accent); white-space: nowrap; }
.gb-keybind-list { display: flex; flex-direction: column; gap: .55em; }
.gb-keybind-group { display: flex; flex-direction: column; gap: .26em; padding: .45em .6em; border: 1px solid color-mix(in srgb, var(--gb-border) 40%, transparent); border-radius: 4px; background: color-mix(in srgb, var(--gb-inset) 55%, transparent); }
.gb-keybind-row { display: grid; grid-template-columns: minmax(0, 1fr) auto auto; align-items: center; gap: .45em; padding: .16em 0; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 18%, transparent); }
.gb-keybind-row:last-child { border-bottom: 0; }
.gb-keybind-meta { display: flex; flex-direction: column; min-width: 0; }
.gb-keybind-label { font-size: .86em; color: var(--gb-text); }
.gb-keybind-desc { font-size: .74em; color: var(--gb-muted); line-height: 1.3; }
[data-tales-panel] .gb-keybind-btn { min-width: 6.4em; padding: .24em .62em; font-family: var(--gb-mono-font); font-size: .8em; font-weight: 700; text-align: center; background: color-mix(in srgb, var(--gb-inset) 85%, transparent); color: var(--gb-accent); border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); border-radius: 3px; cursor: pointer; }
[data-tales-panel] .gb-keybind-btn:hover { border-color: var(--gb-accent); }
[data-tales-panel] .gb-keybind-btn.gb-keybind-unbound { color: var(--gb-muted); font-style: italic; font-weight: 400; }
[data-tales-panel] .gb-keybind-btn.gb-keybind-capturing { background: color-mix(in srgb, var(--gb-accent) 24%, var(--gb-inset)); border-color: var(--gb-accent); color: var(--gb-text); box-shadow: 0 0 0 2px color-mix(in srgb, var(--gb-accent) 35%, transparent); }
[data-tales-panel] .gb-keybind-reset { padding: .2em .45em; font-size: .78em; color: var(--gb-muted); background: transparent; border: 1px solid color-mix(in srgb, var(--gb-border) 40%, transparent); border-radius: 3px; cursor: pointer; }
[data-tales-panel] .gb-keybind-reset:hover { color: var(--gb-accent); border-color: var(--gb-accent); }
.gb-keybind-status { font-size: .78em; color: var(--gb-accent); min-height: 1.2em; }
.gb-keybind-footer { display: flex; align-items: center; justify-content: space-between; gap: .6em; flex-wrap: wrap; }
.gb-mod-options { display: flex; flex-direction: column; gap: .7em; }
.gb-mod-opt-group { display: flex; flex-direction: column; gap: .45em; padding: .5em .65em; border: 1px solid color-mix(in srgb, var(--gb-border) 40%, transparent); border-radius: 4px; background: color-mix(in srgb, var(--gb-inset) 50%, transparent); }
.gb-slider-grid { display: grid; gap: .45em .9em; grid-template-columns: repeat(auto-fit, minmax(min(100%, 15em), 1fr)); }
.gb-slider-field { display: grid; grid-template-columns: minmax(6.5em, auto) minmax(5em, 1fr) 3.4em; align-items: center; gap: .45em; font-size: .9em; }
.gb-slider-field.gb-slider-select { grid-template-columns: minmax(6.5em, auto) minmax(8em, 1fr); }
.gb-slider-label { color: var(--gb-text); white-space: nowrap; }
.gb-slider-field input[type="range"] { width: 100%; min-width: 0; accent-color: var(--gb-accent); margin: 0; padding: 0; border: 0; background: transparent; }
.gb-video-options .rusty-video-options { --rusty-video-options-background: var(--gb-inset); --rusty-video-options-foreground: var(--gb-text); --rusty-video-options-muted: var(--gb-muted); --rusty-video-options-accent: var(--gb-accent); --rusty-video-options-border: var(--gb-border); font-size: .9em; }
.gb-slider-value { text-align: right; color: var(--gb-muted); font-family: var(--gb-mono-font); font-size: .88em; font-variant-numeric: tabular-nums; }

/* Form fields */
.gb-field-grid { display: grid; gap: .55em .75em; grid-template-columns: repeat(auto-fit, minmax(min(100%, 13.5em), 1fr)); align-items: start; }
.gb-field { display: flex; flex-direction: column; gap: .25em; min-width: 0; }
.gb-field-label { font-size: .76em; font-weight: 700; letter-spacing: .07em; text-transform: uppercase; color: var(--gb-muted); }
.gb-field input, .gb-field select, .gb-field .gb-select, .gb-field textarea { width: 100%; min-width: 0; }
[data-tales-panel] textarea { background: var(--gb-inset); color: var(--gb-text); border: 1px solid var(--gb-border); padding: .35em .45em; font-family: var(--gb-mono-font); font-size: .82em; resize: vertical; }

/* Custom theme-matched DOM dropdown (replaces offset/unstyled native CEF <select> popups) */
.gb-select { position: relative; display: inline-flex; min-width: 0; max-width: 100%; }
.gb-select.gb-select-open { z-index: 65; }
[data-tales-panel] .gb-select > button.gb-select-trigger {
  width: 100%; min-width: 0; display: flex; align-items: center; justify-content: space-between; gap: .5em;
  background: var(--gb-inset); color: var(--gb-text); border: 1px solid var(--gb-border); border-image: none;
  box-shadow: none; border-radius: 3px; padding: .24em .5em; text-align: left; font: inherit; line-height: 1.3;
  cursor: pointer; image-rendering: auto;
}
[data-tales-panel] .gb-select > button.gb-select-trigger:hover:not(:disabled),
[data-tales-panel] .gb-select.gb-select-open > button.gb-select-trigger {
  border-color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 10%, var(--gb-inset));
}
[data-tales-panel] .gb-select > button.gb-select-trigger:disabled { opacity: .5; cursor: default; }
.gb-select-label { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.gb-select-caret { flex: none; color: var(--gb-muted); font-size: .85em; }
.gb-select.gb-select-open .gb-select-caret { color: var(--gb-accent); }
.gb-select-menu {
  position: absolute; left: 0; top: calc(100% + 3px); min-width: 100%; max-width: min(28em, 90vw);
  max-height: 15.5em; overflow-y: auto; z-index: 70;
  background: color-mix(in srgb, var(--gb-inset) 94%, #000);
  border: 1px solid var(--gb-accent); border-radius: 4px; padding: 3px;
  box-shadow: 0 10px 28px rgba(0, 0, 0, .72);
  display: flex; flex-direction: column; gap: 2px;
}
.gb-select-menu[hidden] { display: none; }
.gb-select.gb-select-up .gb-select-menu { top: auto; bottom: calc(100% + 3px); }
[data-tales-panel] .gb-select-menu > button.gb-select-option {
  width: 100%; display: block; text-align: left; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  background: transparent; color: var(--gb-text); border: 1px solid transparent; border-image: none;
  box-shadow: none; border-radius: 3px; padding: .26em .55em; font: inherit; line-height: 1.3;
  cursor: pointer; image-rendering: auto;
}
[data-tales-panel] .gb-select-menu > button.gb-select-option:hover:not(:disabled),
[data-tales-panel] .gb-select-menu > button.gb-select-option.gb-active:not(:disabled) {
  background: color-mix(in srgb, var(--gb-accent) 22%, var(--gb-inset)); border-color: color-mix(in srgb, var(--gb-accent) 55%, transparent); color: var(--gb-text);
}
[data-tales-panel] .gb-select-menu > button.gb-select-option.gb-selected {
  background: color-mix(in srgb, var(--gb-accent) 28%, var(--gb-inset)); color: var(--gb-accent); font-weight: 700;
}
[data-tales-panel] .gb-select-menu > button.gb-select-option.gb-disabled,
[data-tales-panel] .gb-select-menu > button.gb-select-option:disabled {
  opacity: .48; cursor: not-allowed; color: var(--gb-muted);
}
.gb-portrait-head .gb-select { width: auto; min-width: 9em; max-width: 13em; font-size: .86em; }
.gb-stat-chip.gb-stat-fail { border-color: var(--gb-bad); background: color-mix(in srgb, var(--gb-bad) 14%, var(--gb-inset)); }
.gb-stat-chip.gb-stat-fail strong { color: var(--gb-bad); }
.gb-stat-chip.gb-stat-ok { border-color: color-mix(in srgb, var(--gb-good) 58%, transparent); }
.gb-stat-card-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(5.4em, 1fr)); gap: .38em; }
.gb-stat-card {
  display: flex; flex-direction: column; align-items: center; gap: .12em; padding: .35em .3em;
  border-radius: 4px; background: var(--gb-inset); border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent);
  font-family: var(--gb-mono-font); font-variant-numeric: tabular-nums;
}
.gb-stat-card small { font-size: .72em; color: var(--gb-muted); letter-spacing: .06em; }
.gb-stat-card strong { font-size: 1.24em; line-height: 1.1; color: var(--gb-text); }
.gb-stat-card .gb-stat-sub { font-size: .7em; color: var(--gb-muted); }
.gb-stat-card.gb-stat-prime { border-color: color-mix(in srgb, var(--gb-accent) 72%, transparent); }
.gb-stat-card.gb-stat-prime strong { color: var(--gb-accent); }
.gb-stat-card.gb-stat-fail { border-color: var(--gb-bad); background: color-mix(in srgb, var(--gb-bad) 15%, var(--gb-inset)); }
.gb-stat-card.gb-stat-fail strong, .gb-stat-card.gb-stat-fail .gb-stat-sub { color: var(--gb-bad); }
.gb-stat-card.gb-stat-ok { border-color: color-mix(in srgb, var(--gb-good) 55%, transparent); }
.gb-inline-input { display: flex; gap: .3em; align-items: center; }
.gb-inline-input input { flex: 1; min-width: 0; }

/* Title screen dashboard */
.gb-title-grid { display: grid; gap: .9em; grid-template-columns: minmax(0, 1.55fr) minmax(17em, 1fr); align-items: start; }
@media (max-width: 860px) { .gb-title-grid { grid-template-columns: minmax(0, 1fr); } }
.gb-title-main, .gb-title-side { display: flex; flex-direction: column; gap: .65em; min-width: 0; }
.gb-campaign-grid { display: grid; gap: .65em; grid-template-columns: repeat(auto-fit, minmax(min(100%, 19em), 1fr)); }
.gb-campaign-card { justify-content: space-between; min-height: 8.5em; transition: border-color .12s ease; }
.gb-campaign-card:hover { border-color: var(--gb-accent); }
.gb-campaign-head { display: flex; flex-direction: column; gap: .3em; }
.gb-sheet .gb-campaign-title { margin: 0; font-size: 1.08em; letter-spacing: .01em; text-transform: none; color: var(--gb-text); }
.gb-campaign-desc { margin: 0; font-size: .86em; line-height: 1.38; color: var(--gb-muted); }
.gb-portrait-head select { width: auto; max-width: 12em; font-size: .86em; }
.gb-campaign-ext { display: flex; flex-direction: column; gap: .25em; padding-top: .25em; border-top: 1px dashed color-mix(in srgb, var(--gb-border) 45%, transparent); }
.gb-campaign-foot { display: flex; justify-content: flex-end; align-items: center; padding-top: .2em; }

/* Party & character creation workbench */
.gb-party-grid { display: grid; gap: .9em; grid-template-columns: minmax(0, 1.25fr) minmax(0, 1fr); align-items: start; }
@media (max-width: 900px) { .gb-party-grid { grid-template-columns: minmax(0, 1fr); } }
.gb-forge-sections { display: flex; flex-direction: column; gap: .6em; }
.gb-forge-foot { display: flex; flex-direction: column; gap: .4em; padding-top: .25em; border-top: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); }
.gb-roll-btn { width: 100%; padding: .42em 1em !important; font-size: 1.02em; }

/* Portrait picker strip */
.gb-portrait-strip { display: flex; flex-wrap: wrap; gap: .35em; align-items: center; }
[data-tales-panel] .gb-portrait-strip button.gb-portrait-tile { display: inline-grid; place-items: center; padding: 2px; min-width: 54px; min-height: 54px; background: var(--gb-inset); border: 2px solid color-mix(in srgb, var(--gb-border) 65%, transparent); border-image: none; border-radius: 3px; box-shadow: none; }
[data-tales-panel] .gb-portrait-strip button.gb-portrait-tile.gb-selected { border-color: var(--gb-accent); box-shadow: 0 0 0 1px var(--gb-accent); }
[data-tales-panel] .gb-portrait-strip button.gb-portrait-none { font-size: .78em; color: var(--gb-muted); padding: 0 .5em; }

/* Stat builders, steppers, boosts, and skills */
.gb-stat-rows { display: flex; flex-direction: column; gap: .35em; }
.gb-stat-row { display: grid; grid-template-columns: minmax(0, 1fr) auto auto; align-items: center; gap: .45em; padding: .22em .35em; border-radius: 3px; background: color-mix(in srgb, var(--gb-background) 65%, transparent); }
.gb-stat-row.gb-priority-row { grid-template-columns: auto minmax(0, 1fr) auto; }
.gb-stat-row-label { display: flex; flex-wrap: wrap; align-items: center; gap: .25em; min-width: 0; font-size: .92em; }
.gb-priority-badge { min-width: 4.2em; justify-content: center; font-family: var(--gb-mono-font); }
.gb-cost-note { font-family: var(--gb-mono-font); font-size: .82em; min-width: 5.5em; text-align: right; font-variant-numeric: tabular-nums; }
.gb-stepper { display: inline-flex; align-items: center; gap: .2em; }
.gb-stepper input[type="number"] { width: 3.6em; text-align: center; font-family: var(--gb-mono-font); font-variant-numeric: tabular-nums; }
[data-tales-panel] button.gb-step-btn { min-width: 1.85em; padding: .1em .35em; text-align: center; font-family: var(--gb-mono-font); }

.gb-stat-strip { display: flex; flex-wrap: wrap; gap: .3em; }
.gb-stat-chip { display: inline-flex; align-items: baseline; gap: .3em; padding: .16em .48em; border-radius: 3px; background: var(--gb-inset); border: 1px solid color-mix(in srgb, var(--gb-border) 50%, transparent); font-family: var(--gb-mono-font); font-variant-numeric: tabular-nums; font-size: .88em; }
.gb-stat-chip small { color: var(--gb-muted); font-size: .82em; }
.gb-stat-chip strong { color: var(--gb-text); }
.gb-stat-chip.gb-stat-prime { border-color: color-mix(in srgb, var(--gb-accent) 70%, transparent); }
.gb-stat-chip.gb-stat-prime strong { color: var(--gb-accent); }

.gb-boost-group { display: flex; flex-direction: column; gap: .25em; padding-top: .3em; border-top: 1px dashed color-mix(in srgb, var(--gb-border) 35%, transparent); }
.gb-boost-head { display: flex; flex-wrap: wrap; align-items: center; gap: .35em; font-size: .88em; }
.gb-boost-row { display: flex; flex-wrap: wrap; gap: .35em; }
.gb-boost-slot { display: inline-flex; align-items: center; gap: .25em; padding: .12em .25em; border-radius: 3px; border: 1px solid transparent; }
.gb-boost-slot.gb-conflict { border-color: var(--gb-bad); background: color-mix(in srgb, var(--gb-bad) 15%, transparent); }

.gb-skill-row { display: grid; grid-template-columns: minmax(0, 1fr) auto auto; align-items: center; gap: .4em; padding: .2em .3em; border-radius: 3px; background: color-mix(in srgb, var(--gb-background) 60%, transparent); font-size: .88em; }
.gb-skill-cell { display: inline-flex; align-items: center; gap: .25em; }

/* Party roster cards */
.gb-roster-col { display: flex; flex-direction: column; gap: .65em; min-width: 0; }
.gb-slot-pips { display: inline-flex; gap: .25em; }
.gb-slot-pip { width: .85em; height: .45em; border-radius: 2px; background: color-mix(in srgb, var(--gb-border) 35%, var(--gb-inset)); border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); }
.gb-slot-pip.gb-required { border-color: var(--gb-accent); }
.gb-slot-pip.gb-filled { background: var(--gb-good); border-color: var(--gb-good); }
.gb-empty-roster { align-items: center; text-align: center; padding: 1.5em 1em; }
.gb-member-card { gap: .5em; }
.gb-member-head { display: flex; align-items: flex-start; gap: .6em; }
.gb-member-portrait { width: 56px; height: 56px; flex: none; display: grid; place-items: center; overflow: hidden; background: var(--gb-inset); border: 2px solid var(--gb-border); border-radius: 3px; }
.gb-portrait-fallback { font-size: 1.4em; font-weight: 700; color: var(--gb-accent); }
.gb-member-ident { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: .25em; }
.gb-member-name-row { display: flex; flex-wrap: wrap; align-items: baseline; gap: .35em; }
.gb-member-name { font-size: 1.04em; color: var(--gb-text); }
.gb-member-gear { display: flex; flex-direction: column; gap: .3em; padding-top: .3em; border-top: 1px dashed color-mix(in srgb, var(--gb-border) 35%, transparent); }

/* Character stable & workbench mode tabs */
.gb-tab-bar { display: flex; flex-wrap: wrap; gap: .35em; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); padding-bottom: .45em; }
[data-tales-panel] .gb-tab-bar button.gb-tab-btn { font-size: .86em; padding: .24em .75em; border-radius: 3px; border-image: none; background: color-mix(in srgb, var(--gb-inset) 70%, transparent); border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); color: var(--gb-muted); }
[data-tales-panel] .gb-tab-bar button.gb-tab-btn.gb-selected { background: color-mix(in srgb, var(--gb-accent) 20%, var(--gb-inset)); border-color: var(--gb-accent); color: var(--gb-accent); font-weight: 700; }
.gb-stable-list { display: flex; flex-direction: column; gap: .45em; }
.gb-stable-row { display: flex; align-items: center; justify-content: space-between; gap: .55em; padding: .4em .5em; border-radius: 3px; background: color-mix(in srgb, var(--gb-background) 70%, transparent); border: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); }
.gb-stable-portrait { width: 42px; height: 42px; flex: none; display: grid; place-items: center; overflow: hidden; background: var(--gb-inset); border: 1px solid var(--gb-border); border-radius: 3px; }
.gb-stable-info { flex: 1; min-width: 0; font-size: .9em; }
.gb-stable-origin { font-size: .82em; }

.gb-side { grid-area: side; display: flex; flex-direction: column; gap: var(--gb-gap); min-width: 0; min-height: 0; }
.gb-frame[data-arrangement="ultrawide"] .gb-side, .gb-frame[data-arrangement="tall"] .gb-side { display: contents; }
.gb-frame[data-arrangement="ultrawide"] .gb-portraits { grid-area: portraits; }
.gb-frame[data-arrangement="ultrawide"] .gb-map { grid-area: map; }
.gb-frame[data-arrangement="ultrawide"] .gb-controls { grid-area: controls; }
.gb-frame[data-arrangement="tall"] .gb-portraits { grid-area: portraits; }
.gb-frame[data-arrangement="tall"] .gb-controls { grid-area: controls; }
.gb-frame[data-arrangement="tall"] .gb-map { grid-area: view; justify-self: end; align-self: start; width: clamp(80px, 32%, 260px); max-height: 60%; margin: .4em; z-index: 2; }
.gb-overlay { grid-area: view; }
.gb-frame[data-arrangement="tall"] .gb-overlay { grid-area: 2 / 1 / 4 / 2; }

/* Panels */
.gb-panel {
  position: relative; min-width: 0; min-height: 0; display: flex; flex-direction: column;
  background: var(--gb-background); border: 2px solid var(--gb-border);
  box-shadow: inset 0 0 0 1px var(--gb-inset);
}
.gb-panel > h2 {
  margin: 0; padding: .2em .6em; font-size: .78em; font-weight: 700; letter-spacing: .1em; text-transform: uppercase;
  color: var(--gb-accent); border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent);
  display: flex; justify-content: space-between; gap: 1em; flex: none;
}
.gb-panel > h2 small { color: var(--gb-muted); letter-spacing: .03em; text-transform: none; font-weight: 400; }
.gb-row { display: flex; flex-wrap: wrap; gap: .3em; align-items: center; margin: .25em 0; }
.gb-muted { color: var(--gb-muted); }
.gb-picture { image-rendering: pixelated; display: block; }
.gb-picture[data-gb-sampling="linear"] { image-rendering: auto; }
.gb-picture-sheet-image { display: block; position: absolute; max-width: none; image-rendering: pixelated; }
.gb-picture[data-gb-sampling="linear"] > .gb-picture-sheet-image { image-rendering: auto; }
img.gb-picture { object-fit: contain; }
.gb-fill { width: 100%; height: auto; }

[data-tales-panel] button {
  font: inherit; cursor: pointer; border: 1px solid var(--gb-border); background: var(--gb-button); color: var(--gb-button-text);
  padding: .15em .55em; box-shadow: inset 0 -2px 0 color-mix(in srgb, #000 40%, transparent);
}
[data-tales-panel] button:hover:not(:disabled) { border-color: var(--gb-accent); }
[data-tales-panel] button:disabled { opacity: .35; cursor: default; }
[data-tales-panel] :focus-visible { outline: 2px solid var(--gb-accent); outline-offset: 1px; }
[data-tales-panel] input, [data-tales-panel] select { background: var(--gb-inset); color: var(--gb-text); border: 1px solid var(--gb-border); padding: .1em .3em; }

/* Status strip (narrowed to the side column in standard/ultrawide) */
.gb-status { grid-area: status; z-index: 1; flex-direction: column; align-items: stretch; gap: .25em; padding: .28em .5em; overflow: hidden; }
.gb-status-row { display: flex; align-items: center; gap: .45em; min-width: 0; white-space: nowrap; }
.gb-status .gb-where { flex: 1; color: var(--gb-accent); overflow: hidden; text-overflow: ellipsis; min-width: 0; font-size: .92em; font-weight: 600; }
.gb-status-menu { flex: none; padding: .12em .48em; font-size: .88em; }
.gb-status-sub { display: flex; flex-wrap: wrap; align-items: center; gap: .25em .5em; font-size: .78em; line-height: 1.2; padding-top: .15em; border-top: 1px solid color-mix(in srgb, var(--gb-border) 35%, transparent); }
.gb-status-day { white-space: nowrap; }
.gb-status-hud { display: flex; flex-wrap: wrap; gap: .22em .35em; align-items: center; }
.gb-status-pill { display: inline-flex; align-items: baseline; gap: .22em; padding: .04em .38em; border-radius: 3px; background: color-mix(in srgb, var(--gb-inset) 82%, transparent); border: 1px solid color-mix(in srgb, var(--gb-border) 48%, transparent); color: var(--gb-text); white-space: nowrap; }
.gb-status-pill b { font-weight: 600; color: var(--gb-muted); font-size: .9em; text-transform: uppercase; letter-spacing: .04em; }
.gb-compass { display: inline-grid; place-items: center; width: 1.45em; height: 1.45em; border: 1px solid var(--gb-border); border-radius: 50%; color: var(--gb-accent); font-size: .78em; flex: none; }

/* The inventory covers the view. Its paperdoll box is clear, where the Engine draws the figure; the box's
   shadow paints the rest of the panel, under everything else in it. */
.gb-inventory { grid-area: view; z-index: 10; background: transparent; overflow: hidden; isolation: isolate; container-type: size; }
.gb-frame[data-arrangement="tall"] .gb-inventory { grid-area: 2 / 1 / 4 / 2; }
.gb-inventory > h2 { position: relative; z-index: 2; background: var(--gb-background); }
.gb-inventory > h2 small { display: flex; gap: .2em; align-items: center; }
.gb-inv-body { position: relative; z-index: 1; flex: 1; min-height: 0; display: grid; gap: .7em; padding: .55em .7em;
  grid-template-columns: minmax(0, 1.2fr) minmax(9.5em, .78fr) minmax(0, 1.35fr); }
.gb-inv-body.gb-inv-wide-pack { grid-template-columns: minmax(0, 1.05fr) minmax(9em, .72fr) minmax(0, 1.65fr); }
@container (max-width: 640px) { .gb-inv-body, .gb-inv-body.gb-inv-wide-pack { grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); overflow: auto; } .gb-inv-stats { grid-column: 1 / -1; order: 3; } }
.gb-inv-body h3 { margin: .42em 0 .18em; font-size: .74em; letter-spacing: .08em; text-transform: uppercase; color: var(--gb-accent); border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 35%, transparent); padding-bottom: .12em; }
.gb-inv-body h3 small { letter-spacing: 0; text-transform: none; color: var(--gb-muted); }
.gb-inv-doll, .gb-inv-stats, .gb-inv-pack { min-width: 0; min-height: 0; display: flex; flex-direction: column; }
.gb-doll { flex: 1; min-height: 9em; display: grid; grid-template-columns: auto minmax(4em, 1fr) auto; gap: .5em; align-items: stretch; }
.gb-slot-column { display: flex; flex-direction: column; justify-content: center; gap: .55em; }
.gb-slot { display: flex; flex-direction: column; align-items: center; gap: .15em; }
.gb-slot-name { font-size: .72em; color: var(--gb-muted); letter-spacing: .04em; text-transform: uppercase; }
.gb-slot-box { width: 3.6em; height: 3.6em; display: grid; place-items: stretch; border: 1px solid var(--gb-border); border-radius: 3px;
  background: color-mix(in srgb, var(--gb-inset) 85%, transparent); box-shadow: inset 0 0 0 1px var(--gb-inset), inset 0 0 .8em color-mix(in srgb, #000 55%, transparent); }
.gb-doll-box { position: relative; z-index: -1; min-height: 8em; border: 1px solid color-mix(in srgb, var(--gb-border) 70%, transparent); border-radius: 4px;
  background: transparent; box-shadow: 0 0 0 100vmax var(--gb-background); }
.gb-doll-box::after { content: ''; position: absolute; left: 12%; right: 12%; bottom: 4%; height: 5%; border-radius: 50%; background: radial-gradient(color-mix(in srgb, #000 55%, transparent), transparent 70%); pointer-events: none; }
.gb-doll-box.gb-doll-drawn::after { display: none; }
.gb-doll-fallback { position: absolute; inset: 0; display: grid; place-items: center; padding: 10%; background: var(--gb-inset); }
.gb-doll-drawn .gb-doll-fallback { display: none; }
.gb-worn { display: flex; flex-wrap: wrap; gap: .3em; min-height: 3.2em; padding: .25em; border: 1px dashed color-mix(in srgb, var(--gb-border) 60%, transparent); border-radius: 3px; }
.gb-worn > .gb-cell { width: 3em; }
.gb-inv-stats { overflow: auto; font-size: .78em; line-height: 1.3; padding-inline-end: .35em; gap: .12em; }
.gb-inv-who { display: flex; flex-direction: column; gap: .08em; margin-bottom: .15em; }
.gb-inv-who b { color: var(--gb-accent); font-size: 1.12em; }
.gb-inv-who .gb-muted { font-size: .92em; }
.gb-inv-stat-list { display: flex; flex-direction: column; gap: .18em; }
.gb-inv-conds { padding: .16em .42em; font-size: .94em; border-radius: 2px; background: color-mix(in srgb, var(--gb-warn) 10%, var(--gb-inset)); }
.gb-inv-line { padding: .08em .42em; }
.gb-warn-text { color: var(--gb-warn); }
.gb-inv-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(7.2em, 1fr)); gap: .18em .28em; }
.gb-inv-stat { display: flex; justify-content: space-between; align-items: baseline; gap: .4em; padding: .16em .42em; border-radius: 2px; background: color-mix(in srgb, var(--gb-inset) 72%, transparent); }
.gb-inv-stat-label { color: var(--gb-muted); font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.gb-inv-stat-value { color: var(--gb-text); font-weight: 700; font-variant-numeric: tabular-nums; text-align: right; white-space: nowrap; }
.gb-inv-stat-track .gb-inv-stat-value { color: var(--gb-accent); }
.gb-pack-scroll { flex: 1; min-height: 4em; overflow: auto; padding: .3em; border: 1px solid var(--gb-border); border-radius: 3px; background: var(--gb-inset); }
.gb-pack-grid { display: grid; grid-template-columns: repeat(var(--gb-pack-columns), minmax(2.2em, 1fr)); gap: .22em; align-content: start; }
.gb-pack-grid.gb-pack-fill { grid-template-columns: repeat(var(--gb-pack-columns), minmax(0, 1fr)); gap: .18em; }
.gb-cell { position: relative; aspect-ratio: 1; display: grid; place-items: stretch; border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); border-radius: 2px;
  background: color-mix(in srgb, var(--gb-background) 55%, var(--gb-inset)); box-shadow: inset 0 0 .5em color-mix(in srgb, #000 50%, transparent); }
.gb-cell-occupied { border-color: color-mix(in srgb, var(--gb-border) 30%, transparent); }
.gb-cell-coord { position: absolute; top: 1px; left: 2px; font-size: .56em; line-height: 1; color: var(--gb-muted); opacity: .72; pointer-events: none; z-index: 1; text-shadow: 0 1px 2px #000; }
.gb-cell-over { border-style: dashed; border-color: var(--gb-bad); }
.gb-tile { position: relative; display: grid; place-items: center; margin: 2px; border-radius: 2px; cursor: grab; user-select: none; touch-action: none; overflow: hidden;
  border: 1px solid color-mix(in srgb, var(--gb-accent) 45%, var(--gb-border)); background: linear-gradient(160deg, color-mix(in srgb, var(--gb-button) 80%, #fff 8%), var(--gb-button)); }
.gb-tile.gb-tile-grid { z-index: 2; margin: 2px; min-width: 0; min-height: 0; }
.gb-tile.gb-tile-multi .gb-tile-icon { padding: 4%; }
.gb-tile[aria-disabled="true"] { cursor: default; opacity: .75; }
.gb-tile[data-kind="weapon"] { border-color: color-mix(in srgb, var(--gb-bad) 60%, var(--gb-border)); }
.gb-tile[data-kind="armour"] { border-color: color-mix(in srgb, #8ab4e8 60%, var(--gb-border)); }
.gb-tile[data-kind="consumable"] { border-color: color-mix(in srgb, var(--gb-good) 60%, var(--gb-border)); }
.gb-tile[data-kind="key"] { border-color: var(--gb-accent); }
.gb-tile-face { display: flex; flex-direction: column; align-items: center; gap: .05em; min-width: 0; max-width: 100%; text-align: center; line-height: 1; }
.gb-tile-face b { font-size: 1.05em; color: var(--gb-accent); letter-spacing: .04em; }
.gb-tile-face small { font-size: .56em; color: var(--gb-text); max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; padding: 0 .15em; }
.gb-tile-icon { position: absolute; inset: 0; display: grid; place-items: center; }
.gb-tile-icon > .gb-picture { width: 100%; height: 100%; object-fit: contain; }
.gb-drag-ghost > .gb-tile-icon { inset: 2px; }
.gb-tile.gb-picked { outline: 2px solid var(--gb-accent); outline-offset: -2px; }
.gb-drag-ghost { position: fixed; z-index: 9999; width: 3.4em; height: 3.4em; transform: translate(-50%, -50%); pointer-events: none; display: grid; place-items: center; opacity: .94;
  border: 1.5px solid var(--gb-accent); border-radius: 4px; background: color-mix(in srgb, var(--gb-button) 94%, #000); box-shadow: 0 .4em 1.2em rgba(0, 0, 0, .75); }
.gb-inventory[data-dragging] .gb-drop-fits, .gb-inventory .gb-slot-box.gb-drop-fits { border-color: var(--gb-good); box-shadow: inset 0 0 .7em color-mix(in srgb, var(--gb-good) 45%, transparent); }
.gb-drop-hover { outline: 2px solid var(--gb-accent); outline-offset: -1px; }
.gb-view-surface.gb-drop-hover { outline: 3px dashed var(--gb-accent); outline-offset: -6px; box-shadow: inset 0 0 28px color-mix(in srgb, var(--gb-accent) 26%, transparent); }
.gb-card.gb-drop-hover { outline-offset: -3px; }
.gb-card.gb-current { outline: 2px solid var(--gb-accent); outline-offset: -2px; box-shadow: 0 0 0 1px var(--gb-accent), inset 0 0 10px color-mix(in srgb, var(--gb-accent) 32%, transparent); }
.gb-card-bars { display: flex; flex-direction: column; gap: 2px; width: 100%; }
.gb-bar-sp { height: 4px; background: color-mix(in srgb, #142238 80%, var(--gb-inset)); }
.gb-card-sheet-btn {
  position: absolute; top: 2px; right: 2px; z-index: 3;
  width: 1.25em; height: 1.25em; display: grid; place-items: center;
  border-radius: 50%; border: 1px solid color-mix(in srgb, var(--gb-accent) 65%, var(--gb-border));
  background: rgba(12, 12, 18, 0.82); color: var(--gb-accent);
  font-family: var(--gb-mono-font); font-size: .64em; font-weight: 800; line-height: 1;
  cursor: pointer; opacity: .78; transition: opacity .12s ease, transform .12s ease;
}
.gb-card-sheet-btn:hover { opacity: 1; transform: scale(1.1); background: var(--gb-accent); color: #121016; }
.gb-log-collapse-btn { font-family: var(--gb-mono-font); font-size: .78em; padding: .12em .42em; margin-inline-start: .2em; background: var(--gb-button); color: var(--gb-muted); border-color: var(--gb-border); }
.gb-log-collapse-btn[aria-pressed="true"] { background: var(--gb-page); color: var(--gb-page-accent); }
.gb-inv-foot { display: flex; align-items: center; gap: .6em; margin-top: .4em; font-size: .82em; }
.gb-bin { flex: none; padding: .3em .6em; border: 1px dashed var(--gb-bad); border-radius: 3px; color: var(--gb-bad); }
.gb-inv-confirm { display: flex; flex-wrap: wrap; align-items: center; gap: .4em; margin-top: .4em; padding: .3em .5em; border: 1px solid var(--gb-bad); border-radius: 3px; background: color-mix(in srgb, var(--gb-bad) 12%, var(--gb-inset)); font-size: .88em; }

/* The view: the Engine draws here, so the panel is clear; its shadow paints the gaps around the other panels. */
.gb-view { grid-area: view; background: transparent; box-shadow: 0 0 0 100vmax var(--gb-inset); }
.gb-view-surface { position: absolute; inset: 0; }
.gb-iso-pick-overlay { position: absolute; inset: 0; width: 100%; height: 100%; pointer-events: none; z-index: 3; }
.gb-iso-pick-cell { fill: rgba(242, 200, 96, 0.18); stroke: rgba(255, 224, 130, 0.9); stroke-width: 2.5; vector-effect: non-scaling-stroke; }

/* The log: a journal page under the view, optionally sharing its row with a beside_log HUD dock */
.gb-log-row { grid-area: log; display: grid; grid-template-columns: minmax(0, 1fr); gap: var(--gb-gap); min-width: 0; min-height: 0; }
.gb-log-row[data-has-dock="true"] { grid-template-columns: minmax(0, 1fr) minmax(0, var(--gb-dock-share, 38%)); }
.gb-frame[data-arrangement="tall"] .gb-log-row[data-has-dock="true"] { grid-template-columns: minmax(0, 1fr); grid-auto-rows: minmax(0, 1fr) auto; }
.gb-beside-log-dock { padding: .38em .48em; gap: .32em; overflow-y: auto; font-size: calc(1em * var(--gb-control-scale)); }
.gb-log { min-width: 0; min-height: 0; }
.gb-log .gb-tab { flex: none; align-self: flex-start; margin: .22em .25em 0; padding: .15em .8em; border: 2px solid var(--gb-border); border-bottom: 0; background: var(--gb-page); color: var(--gb-page-text); font-size: .85em; font-weight: 600; letter-spacing: .04em; }
.gb-log .gb-journal-tools { display: flex; align-items: flex-end; gap: .18em; flex: none; }
.gb-log .gb-toolbar-slot { display: inline-flex; align-items: center; margin-bottom: .12em; font-size: .82em; }
.gb-log .gb-icon-btn { display: inline-grid; place-items: center; margin: .22em 0 0; padding: .22em .42em; min-width: 2em; background: var(--gb-button); color: var(--gb-text); border-color: var(--gb-border); }
.gb-log .gb-icon-btn:hover { color: var(--gb-accent); border-color: var(--gb-accent); }
.gb-log .gb-icon-btn[aria-pressed="true"] { background: var(--gb-page); color: var(--gb-page-accent); }
.gb-log .gb-icon-btn svg { width: 1.05em; height: 1.05em; display: block; }
.gb-log .gb-cmd-toggle { font-family: var(--gb-mono-font); background: var(--gb-button); color: var(--gb-muted); border-color: var(--gb-border); padding: .15em .52em; margin-inline-start: .22em; margin-inline-end: .3em; }
.gb-log .gb-cmd-toggle[aria-pressed="true"] { background: var(--gb-page); color: var(--gb-page-accent); }
.gb-log .gb-tabs .gb-spacer { flex: 1; }
.gb-log .gb-page { flex: 1; min-height: 0; overflow: auto; background: var(--gb-page); color: var(--gb-page-text); border-top: 2px solid var(--gb-border); padding: .45em .85em; font-family: var(--gb-prose-font); font-size: calc(1.08em * var(--gb-log-text-scale, 1)); line-height: 1.42; }
.gb-log .gb-page p { margin: 0 0 .35em; white-space: pre-wrap; }
.gb-log .gb-page p.gb-old { color: color-mix(in srgb, var(--gb-page-text) 56%, var(--gb-page)); }
.gb-log .gb-page p.gb-note { color: var(--gb-page-accent); font-family: var(--gb-font); font-size: .92em; font-weight: 600; }
.gb-log .gb-tabs { flex: none; display: flex; gap: .2em; align-items: flex-end; }
.gb-log .gb-tabs .gb-tab[aria-pressed="false"] { opacity: .72; }
.gb-log .gb-page .gb-choice.gb-selected { font-weight: 700; border-color: var(--gb-page-accent); }
.gb-owner { font-size: .75em; color: var(--gb-accent); }
.gb-invitation { display: block; max-width: 100%; overflow-wrap: anywhere; user-select: all; text-align: left; font: .8em var(--gb-mono-font); }
.gb-owner.gb-away { color: var(--gb-muted); }
.gb-log .gb-page .gb-choice { display: flex; align-items: baseline; gap: .55em; width: 100%; text-align: left; font-family: var(--gb-font); font-size: .94em; background: color-mix(in srgb, var(--gb-page-text) 6%, var(--gb-page)); border: 1px solid color-mix(in srgb, var(--gb-page-text) 20%, transparent); border-radius: 3px; box-shadow: none; padding: .28em .55em; margin: .25em 0; color: var(--gb-page-link); }
.gb-log .gb-page .gb-choice:hover { background: color-mix(in srgb, var(--gb-page-accent) 12%, var(--gb-page)); border-color: var(--gb-page-accent); }
.gb-log .gb-page .gb-choice b { display: inline-grid; place-items: center; min-width: 1.45em; padding: 0 .25em; border-radius: 2px; background: var(--gb-page-accent); color: var(--gb-page); font-family: var(--gb-mono-font); font-size: .85em; }
.gb-log .gb-page .gb-ask-topics { display: flex; flex-wrap: wrap; gap: .35em; margin: .35em 0; }
.gb-log .gb-page .gb-ask-topics .gb-choice { width: auto; margin: 0; padding: .22em .6em; }
.gb-log .gb-page .gb-ask-form { display: flex; gap: .35em; margin: .3em 0; align-items: center; }
.gb-log .gb-page .gb-ask-form .gb-ask-input { flex: 1; min-width: 0; font-family: var(--gb-font); font-size: .92em; padding: .25em .45em; background: var(--gb-page); color: var(--gb-page-text); border: 1px solid color-mix(in srgb, var(--gb-page-text) 28%, transparent); border-radius: 3px; }
.gb-log .gb-page .gb-ask-form .gb-choice { width: auto; margin: 0; }
.gb-log .gb-prompt { flex: none; display: flex; gap: .45em; align-items: center; padding: .22em .7em; border-top: 2px solid var(--gb-border); background: var(--gb-inset); color: var(--gb-accent); font-family: var(--gb-mono-font); font-size: .9em; }
.gb-log .gb-prompt input { flex: 1; min-width: 0; background: none; border: 0; color: var(--gb-text); padding: 0; font-family: var(--gb-mono-font); }

/* Portraits. The roster viewport owns scrolling; its page controls keep a
   larger party reachable without shrinking cards into unreadable tiles. */
.gb-portraits { min-height: 0; }
.gb-roster-nav { flex: none; display: flex; align-items: center; justify-content: space-between; gap: .4em; padding: .15em .3em 0; }
.gb-roster-nav button { min-width: 2em; padding: 0 .3em; line-height: 1.1; }
.gb-roster-page { flex: 1; color: var(--gb-muted); text-align: center; font-size: .8em; font-variant-numeric: tabular-nums; }
.gb-roster-scroll { flex: 1 1 auto; min-height: 0; overflow: auto; overscroll-behavior: contain; scrollbar-gutter: stable; }
.gb-portraits ol { list-style: none; margin: 0; padding: .3em; display: grid; gap: .3em; min-height: min-content;
  grid-template-columns: repeat(auto-fill, minmax(calc(4.6em * var(--gb-portrait-scale)), 1fr)); align-content: start; }
.gb-frame[data-arrangement="tall"] .gb-portraits ol { grid-template-columns: repeat(auto-fill, minmax(calc(3.8em * var(--gb-portrait-scale)), 1fr)); }
.gb-card { display: flex; flex-direction: column; width: 100%; min-width: 0; border: 2px solid var(--gb-border); background: var(--gb-inset); padding: 0; text-align: center; box-shadow: none; }
.gb-card.gb-acting { outline: 2px solid var(--gb-accent); outline-offset: 1px; }
.gb-card.gb-down { filter: grayscale(1) brightness(.6); }
.gb-card[data-portrait-state="hurt"] { border-color: #c24b3a; }
.gb-card[data-portrait-state="critical"] { border-color: #ef3b2d; box-shadow: inset 0 0 10px rgba(239, 59, 45, 0.35); }
.gb-card[data-portrait-state="guarding"], .gb-card[data-portrait-state="parrying"] { border-color: #62aef2; box-shadow: inset 0 0 8px rgba(98, 174, 242, 0.32); }
.gb-card[data-portrait-state="poisoned"] { border-color: #54cf6e; box-shadow: inset 0 0 8px rgba(84, 207, 110, 0.3); }
.gb-card[data-portrait-state="speaking"] { border-color: #f0be59; }
.gb-card-state-badge {
  position: absolute; bottom: 2px; left: 2px; font-size: 8px; font-weight: 800; line-height: 1;
  padding: 2px 4px; border-radius: 2px; font-family: var(--gb-mono-font); letter-spacing: .04em;
  background: rgba(20, 14, 24, 0.86); color: #f2e8d5; border: 1px solid rgba(255, 255, 255, 0.35);
  pointer-events: none; text-transform: uppercase;
}
.gb-card-state-badge.gb-state-hurt { background: rgba(112, 24, 18, 0.9); color: #ffcac2; border-color: rgba(224, 92, 74, 0.85); }
.gb-card-state-badge.gb-state-critical { background: rgba(162, 18, 14, 0.94); color: #ffe0dc; border-color: #ff5b4d; }
.gb-card-state-badge.gb-state-dead { background: rgba(22, 24, 32, 0.92); color: #b8c2d4; border-color: rgba(155, 168, 190, 0.65); }
.gb-card-state-badge.gb-state-guarding, .gb-card-state-badge.gb-state-parrying { background: rgba(18, 52, 92, 0.92); color: #cbe6ff; border-color: rgba(112, 188, 255, 0.88); }
.gb-card-state-badge.gb-state-poisoned { background: rgba(16, 68, 28, 0.92); color: #c4ffd0; border-color: rgba(94, 224, 120, 0.85); }
.gb-card-state-badge.gb-state-speaking { background: rgba(82, 56, 12, 0.9); color: #ffe7a8; border-color: rgba(240, 190, 89, 0.85); }
.gb-card .gb-face { position: relative; aspect-ratio: 1; display: grid; place-items: center; overflow: hidden; font-size: 1.6em; color: var(--gb-muted); padding: 2px; }
.gb-card-row-badge {
  position: absolute; top: 2px; left: 2px; font-size: 9px; font-weight: 800; line-height: 1;
  padding: 2px 4px; border-radius: 2px; font-family: var(--gb-mono-font);
  border: 1px solid rgba(255, 255, 255, 0.25); pointer-events: none;
}
.gb-card-row-front { background: rgba(230, 180, 80, 0.28); color: #ffe49e; border-color: rgba(230, 180, 80, 0.72); }
.gb-card-row-back { background: rgba(94, 180, 242, 0.24); color: #b9e3ff; border-color: rgba(94, 180, 242, 0.65); }
.gb-clock-btn {
  flex: none; padding: .14em .5em; font-size: .78em; font-weight: 700; border-radius: 3px;
  font-family: var(--gb-mono-font); letter-spacing: .02em;
}
.gb-clock-btn[data-state="live"] { color: #63e6be; border-color: rgba(71, 207, 168, 0.65); background: rgba(15, 49, 43, 0.82); }
.gb-clock-btn[data-state="paused"] { color: #ffd166; border-color: rgba(230, 180, 80, 0.75); background: rgba(45, 34, 12, 0.88); }
.gb-card .gb-face > * { max-width: 100%; max-height: 100%; }
.gb-card .gb-face > img.gb-fill { width: 100%; height: 100%; object-fit: contain; }
.gb-card .gb-name { padding: .05em .2em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; background: color-mix(in srgb, var(--gb-border) 55%, #000); color: var(--gb-text); }
.gb-card .gb-flag { color: var(--gb-accent); }
.gb-card .gb-amount { font-size: .85em; color: var(--gb-muted); font-variant-numeric: tabular-nums; }
.gb-bar { height: .3em; background: var(--gb-inset); flex: none; }
.gb-bar i { display: block; height: 100%; }

/* Map, or foes in combat */
.gb-map { flex: 1; min-height: 4em; }
.gb-frame[data-screen="combat"][data-arrangement="standard"] .gb-map { min-height: 10em; }
.gb-map-wrap { flex: 1; min-height: 0; padding: .45em; display: grid; place-items: center; overflow: hidden; }
.gb-map-svg { width: 100%; height: 100%; max-width: 100%; max-height: 100%; display: block; }
.gb-map-cell { fill: color-mix(in srgb, var(--gb-text) 12%, var(--gb-inset)); stroke: color-mix(in srgb, var(--gb-border) 32%, transparent); stroke-width: .75; }
.gb-map-cell.gb-map-explored { fill: color-mix(in srgb, var(--gb-text) 3.5%, var(--gb-inset)); stroke: color-mix(in srgb, var(--gb-border) 14%, transparent); }
.gb-map-cell.gb-map-occupied { fill: color-mix(in srgb, var(--gb-text) 16%, var(--gb-inset)); }
.gb-map-here { fill: color-mix(in srgb, var(--gb-accent) 26%, var(--gb-inset)); stroke: color-mix(in srgb, var(--gb-accent) 65%, transparent); }
.gb-map-wall { stroke: color-mix(in srgb, var(--gb-text) 88%, var(--gb-border)); stroke-width: 3; stroke-linecap: round; }
.gb-map-wall.gb-map-explored { stroke: color-mix(in srgb, var(--gb-text) 32%, var(--gb-inset)); stroke-width: 2.4; }
.gb-map-door { stroke: var(--gb-accent); stroke-width: 3.5; stroke-linecap: butt; }
.gb-map-door.gb-map-explored { stroke: color-mix(in srgb, var(--gb-accent) 40%, var(--gb-inset)); stroke-width: 2.8; }
.gb-map-player { fill: var(--gb-accent); stroke: var(--gb-inset); stroke-width: 1; }
.gb-map-pit { fill: #07070c; stroke: #6b6b84; stroke-width: 1.2; }
.gb-map-pit-x { stroke: #4e4e66; stroke-width: 1; }
.gb-map-heading { display: flex; align-items: center; justify-content: space-between; gap: 0.4em; }
.gb-map-expand-btn { background: transparent; border: 1px solid var(--gb-border); color: var(--gb-ink); font-size: 0.78em; line-height: 1; padding: 2px 5px; border-radius: 3px; cursor: pointer; }
.gb-map-expand-btn:hover { border-color: var(--gb-accent); color: var(--gb-accent); }
.gb-radar-bg { fill: #0c1218; stroke: var(--gb-border); stroke-width: 1.5; }
.gb-radar-ring { fill: none; stroke: rgba(210, 224, 238, 0.16); stroke-width: 1; stroke-dasharray: 2 3; }
.gb-radar-axis { stroke: rgba(210, 224, 238, 0.12); stroke-width: 1; }
.gb-radar-explored { fill: rgba(164, 184, 198, 0.24); }
.gb-radar-cardinal { fill: rgba(215, 225, 235, 0.75); font-size: 9px; font-weight: 700; font-family: var(--gb-font-mono, monospace); }
.gb-radar-north { fill: var(--gb-accent, #f0c050); }
.gb-radar-landmark { fill: #f0c96a; stroke: #1a1204; stroke-width: 1; }
.gb-radar-landmark-portal, .gb-radar-landmark-exit { fill: #6ad7ff; }
.gb-radar-landmark-door { fill: #d89b48; }
.gb-radar-actor { stroke: #070b10; stroke-width: 1.1; }
.gb-radar-actor-friendly { fill: #4ce08a; }
.gb-radar-actor-neutral { fill: #f0c850; }
.gb-radar-actor-hostile { fill: #f24e4e; }
.gb-radar-party { fill: #ffffff; stroke: #0a1420; stroke-width: 1.1; }
.gb-radar-label { fill: rgba(235, 240, 245, 0.88); font-size: 8.5px; font-family: var(--gb-font-sans, sans-serif); pointer-events: none; }
.gb-map-drawer-wrap { display: flex; justify-content: center; padding: 0.4em 0; }
.gb-map-drawer-svg { width: min(100%, 420px); height: auto; max-height: 55vh; }
.gb-map-plate { fill: none; stroke: #a8a496; stroke-width: 1.1; stroke-dasharray: 2 1.5; }
.gb-map-plate-pressed { fill: rgba(235, 178, 66, 0.35); stroke: #f2be54; stroke-dasharray: none; }
.gb-map-floor-item { fill: #f7c948; stroke: #3a2604; stroke-width: .8; }
.gb-map-actor-bg.gb-map-actor-friendly { fill: #0f312b; stroke: #47cfa8; stroke-width: 1.05; }
.gb-map-actor-bg.gb-map-actor-neutral { fill: #2d2410; stroke: var(--gb-accent); stroke-width: 1.05; }
.gb-map-actor-img { image-rendering: pixelated; }
.gb-map-actor-glyph.gb-map-actor-friendly { fill: #63e6be; }
.gb-map-actor-glyph.gb-map-actor-neutral { fill: var(--gb-accent); }
.gb-map-pack-bg { fill: #16090c; stroke: #ff8c7a; stroke-width: .7; }
.gb-map-pack-text { fill: #ffe6cf; font-size: 5px; font-weight: 800; font-family: var(--gb-mono-font); }
.gb-map-overflow-bg { fill: #221b2c; stroke: var(--gb-accent); stroke-width: 1.05; }
.gb-map-overflow-text { fill: #ffe49e; font-size: 5.6px; font-weight: 800; font-family: var(--gb-mono-font); }
.gb-map-cell-hit { fill: transparent; stroke: transparent; stroke-width: 1.4; cursor: pointer; outline: none; }
.gb-map-cell-hit:hover, .gb-map-cell-hit:focus-visible { fill: rgba(230, 180, 80, 0.14); stroke: var(--gb-accent); }
.gb-map-tooltip {
  position: fixed; z-index: 30; pointer-events: none;
  min-width: 13.5em; max-width: 20em;
  background: color-mix(in srgb, var(--gb-inset) 94%, var(--gb-background));
  border: 1.5px solid var(--gb-accent);
  border-radius: 5px;
  box-shadow: 0 10px 28px rgba(0, 0, 0, .82), 0 0 0 2px rgba(11, 10, 16, .9);
  padding: .45em .55em;
  display: flex; flex-direction: column; gap: .38em;
  color: var(--gb-text);
  font-size: .88em;
}
.gb-map-tip-head {
  display: flex; align-items: baseline; justify-content: space-between; gap: .6em;
  padding-bottom: .3em;
  border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent);
}
.gb-map-tip-title { font-weight: 700; color: var(--gb-accent); letter-spacing: .03em; font-family: var(--gb-mono-font); font-size: .92em; }
.gb-map-tip-meta { color: var(--gb-muted); font-size: .82em; white-space: nowrap; }
.gb-map-tip-list { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: .34em; }
.gb-map-tip-item { display: flex; align-items: center; gap: .45em; }
.gb-map-tip-thumb {
  width: 24px; height: 24px; flex: none; display: grid; place-items: center; border-radius: 3px;
  border: 1px solid var(--gb-border); background: var(--gb-inset); overflow: hidden;
}
.gb-map-tip-thumb.gb-map-actor-friendly { border-color: #47cfa8; background: #0f312b; }
.gb-map-tip-thumb.gb-map-actor-neutral { border-color: var(--gb-accent); background: #2d2410; }
.gb-map-tip-dot { width: 12px; height: 12px; border-radius: 999px; flex: none; margin: 0 6px; }
.gb-map-tip-dot.gb-map-actor-friendly { background: #47cfa8; }
.gb-map-tip-dot.gb-map-actor-neutral { background: var(--gb-accent); }
.gb-map-tip-body { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: .12em; }
.gb-map-tip-row1 { display: flex; align-items: center; gap: .35em; }
.gb-map-tip-name { font-weight: 700; color: var(--gb-text); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.gb-map-tip-pack {
  font-family: var(--gb-mono-font); font-size: .78em; font-weight: 800;
  padding: 0 .32em; border-radius: 3px;
  background: rgba(235, 93, 93, .22); border: 1px solid rgba(235, 93, 93, .65); color: #ffb4a6;
}
.gb-map-tip-row2 { display: flex; align-items: center; justify-content: space-between; gap: .45em; font-size: .82em; }
.gb-map-tip-disp { font-weight: 700; text-transform: uppercase; letter-spacing: .05em; font-size: .88em; }
.gb-map-tip-disp-friendly { color: #5ce0b8; }
.gb-map-tip-disp-neutral { color: var(--gb-accent); }
.gb-map-tip-hp { font-family: var(--gb-mono-font); font-variant-numeric: tabular-nums; color: var(--gb-text); }
.gb-map-tip-hint { color: var(--gb-muted); }
.gb-foes { list-style: none; margin: 0; padding: .35em .45em; overflow: auto; display: grid; gap: .3em; align-content: start; }
.gb-foes li.gb-down { opacity: .45; text-decoration: line-through; }
.gb-foes li.gb-acting .gb-who { color: var(--gb-accent); }
.gb-foe-row { display: grid; grid-template-columns: auto minmax(0, 1fr) auto; gap: .15em .45em; align-items: center; width: 100%; text-align: left; padding: .22em .35em; border-radius: 2px; border: 1px solid transparent; background: transparent; box-shadow: none; }
.gb-foes button.gb-foe-targetable { background: color-mix(in srgb, var(--gb-button) 65%, transparent); border-color: color-mix(in srgb, var(--gb-border) 60%, transparent); }
.gb-foes button.gb-foe-targetable:hover { border-color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 14%, var(--gb-button)); }
.gb-foes .gb-who { color: var(--gb-foe); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-weight: 600; }
.gb-foes .gb-num { font-family: var(--gb-mono-font); font-variant-numeric: tabular-nums; font-size: .88em; }
.gb-foes .gb-bar { grid-column: 1 / -1; }

/* Controls / bottom-right Context panel */
.gb-controls { flex: 0 1 auto; min-height: 0; max-height: min(44cqh, 28em); flex-direction: row; gap: .45em; padding: .45em; align-items: start; font-size: calc(1em * var(--gb-control-scale)); overflow: hidden; }
@supports not (width: 1cqw) {
  .gb-controls { max-height: min(44vh, 28em); }
}
.gb-controls[data-mode="pad"] { justify-content: center; align-items: center; }
.gb-controls[data-mode="context"] { flex-direction: column; align-items: stretch; gap: .38em; overflow-y: auto; }
.gb-controls[data-mode="tactics"] { flex-direction: column; align-items: stretch; gap: .26em; overflow-y: auto; }
.gb-controls[data-mode="tactics"] .gb-pad { align-self: center; grid-template-columns: repeat(3, 1.8em); grid-auto-rows: 1.8em; }
.gb-controls[data-mode="tactics"] .gb-commands { flex: 0 0 auto; overflow: visible; gap: .22em; }
.gb-controls[data-mode="tactics"] .gb-context-actions { gap: .2em; }
.gb-controls[data-mode="tactics"] .gb-context-btn { flex: 1 1 6.5em; padding: .18em .35em; font-size: .88em; }
.gb-hud-panels { display: flex; flex-direction: column; gap: .28em; width: 100%; flex: 0 0 auto; }
.gb-hud-panels[hidden] { display: none; }
.gb-hud-module-panel { border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); border-radius: 3px; padding: .3em .42em; background: color-mix(in srgb, var(--gb-inset) 78%, transparent); }
.gb-hud-module-title { margin: 0 0 .22em 0; font-size: .78em; letter-spacing: .07em; text-transform: uppercase; color: var(--gb-accent); }
.gb-hud-hotbar-panel { border: 0; padding: 0; background: transparent; flex: 1 1 auto; min-width: 0; }
.gb-mp-hotbar { display: flex; flex-direction: row; flex-wrap: wrap; align-items: center; gap: .28em; }
.gb-mp-hotbar .gb-mp-actions { display: flex; flex-direction: row; flex-wrap: wrap; gap: .28em; }
.gb-mp-action-tile {
  position: relative;
  display: inline-flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: .12em;
  min-width: 3.1em;
  min-height: 3.1em;
  padding: .22em .28em;
  border: 1.5px solid var(--gb-border);
  border-radius: 4px;
  background: color-mix(in srgb, var(--gb-button) 88%, var(--gb-inset));
  color: var(--gb-text);
  line-height: 1.05;
}
.gb-mp-action-tile:hover:not(:disabled) { border-color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 16%, var(--gb-button)); }
.gb-mp-tile-icon { display: grid; place-items: center; width: 32px; height: 32px; overflow: hidden; pointer-events: none; }
.gb-mp-tile-icon img { max-width: 100%; max-height: 100%; object-fit: contain; }
.gb-mp-tile-key {
  position: absolute; top: 1px; right: 2px;
  padding: 0 3px; border-radius: 2px;
  font-family: var(--gb-mono-font); font-size: .65em; font-weight: 800; line-height: 1.25;
  background: rgba(12, 10, 18, 0.86); color: var(--gb-accent);
  border: 1px solid color-mix(in srgb, var(--gb-accent) 55%, transparent);
  pointer-events: none;
}
.gb-mp-tile-label {
  max-width: 4.6em; font-size: .66em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  color: var(--gb-muted); pointer-events: none;
}
/* Persistent interactive Hotbar & Generalized Drag-and-Drop (#11736) */
.gb-hotbar {
  display: flex; align-items: center; gap: .32em; flex: 0 1 auto; min-width: 0;
}
.gb-hotbar-member {
  flex: none; padding: .1em .38em; border-radius: 3px;
  font-family: var(--gb-mono-font); font-size: .7em; font-weight: 700;
  color: var(--gb-accent); background: color-mix(in srgb, var(--gb-inset) 85%, #000);
  border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent);
  white-space: nowrap;
}
.gb-hotbar-slots { display: flex; align-items: center; gap: .22em; overflow-x: auto; }
.gb-hotbar-slot {
  position: relative; width: 2.8em; height: 2.8em; padding: .12em; flex: none;
  display: grid; place-items: center; border-radius: 3px;
  border: 1.5px solid var(--gb-border);
  background: color-mix(in srgb, var(--gb-inset) 86%, #000);
  color: var(--gb-text); user-select: none; touch-action: none;
}
.gb-hotbar-slot.is-empty { opacity: .62; border-style: dashed; }
.gb-hotbar-slot.is-bound { cursor: grab; background: color-mix(in srgb, var(--gb-button) 85%, var(--gb-inset)); }
.gb-hotbar-slot.is-equipped { border-color: var(--gb-accent); box-shadow: inset 0 0 6px color-mix(in srgb, var(--gb-accent) 35%, transparent); }
.gb-hotbar-slot.is-unavailable { opacity: .4; filter: grayscale(.6); cursor: not-allowed; }
.gb-hotbar-key {
  position: absolute; top: 1px; left: 2px;
  font-family: var(--gb-mono-font); font-size: .58em; font-weight: 800; line-height: 1;
  color: var(--gb-accent); pointer-events: none;
}
.gb-hotbar-abbr { font-size: .7em; font-weight: 700; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 100%; pointer-events: none; }
.gb-hotbar-empty { color: var(--gb-muted); font-size: .85em; pointer-events: none; }
.gb-hotbar-icon { display: grid; place-items: center; width: 24px; height: 24px; pointer-events: none; }
.gb-hotbar-icon img { max-width: 100%; max-height: 100%; object-fit: contain; }
.gb-hotbar-meta {
  position: absolute; bottom: 1px; right: 2px;
  font-family: var(--gb-mono-font); font-size: .56em; font-weight: 700; line-height: 1;
  color: var(--gb-text); text-shadow: 0 1px 2px #000; pointer-events: none;
}
.gb-hotbar-panel-slot { display: flex; align-items: center; gap: .28em; flex: 1 1 auto; min-width: 0; }
.gb-hotbar-panel-slot[hidden] { display: none; }
.gb-dd-ghost {
  position: fixed; z-index: 9999; transform: translate(-50%, -50%); pointer-events: none;
  display: inline-flex; align-items: center; gap: .4em;
  padding: .24em .58em; border-radius: 4px;
  background: color-mix(in srgb, var(--gb-button) 94%, #000);
  border: 1.5px solid var(--gb-accent); color: var(--gb-text);
  box-shadow: 0 6px 20px rgba(0, 0, 0, .72); font-size: .82em; white-space: nowrap;
}
.gb-dd-ghost-icon { display: grid; place-items: center; width: 28px; height: 28px; flex: none; }
.gb-dd-ghost-icon img { max-width: 100%; max-height: 100%; object-fit: contain; }
.gb-dd-ghost-text { display: flex; flex-direction: column; line-height: 1.15; }
.gb-dd-ghost-kind {
  font-family: var(--gb-mono-font); font-size: .72em; text-transform: uppercase;
  color: var(--gb-accent); letter-spacing: .05em;
}
/* Dedicated school-grouped Spellbook drawer (#11748) */
.gb-spellbook {
  grid-area: view; z-index: 12; align-self: start; justify-self: center;
  width: min(92%, 56em); max-height: calc(100% - 1.2em); margin: .6em auto;
  display: flex; flex-direction: column; min-height: 0; overflow: hidden;
  box-shadow: 0 12px 32px rgba(0, 0, 0, .68);
}
.gb-spellbook[hidden] { display: none; }
.gb-sb-head {
  display: flex; align-items: center; gap: .55em; flex-wrap: wrap;
  margin: 0; padding: .42em .65em;
  border-bottom: 1px solid var(--gb-border);
  background: color-mix(in srgb, var(--gb-inset) 86%, var(--gb-background));
}
.gb-sb-title { font-size: .95em; font-weight: 700; color: var(--gb-accent); letter-spacing: .04em; text-transform: uppercase; }
.gb-sb-title small { font-weight: 400; color: var(--gb-muted); text-transform: none; letter-spacing: 0; }
.gb-sb-quick-pill { display: inline-flex; align-items: center; gap: .15em; padding: .08em .28em; border: 1px solid color-mix(in srgb, var(--gb-accent) 65%, var(--gb-border)); border-radius: 3px; background: color-mix(in srgb, var(--gb-accent) 14%, var(--gb-inset)); font-size: .78em; }
.gb-sb-quick-cast { padding: .06em .32em; border: 0; background: transparent; color: var(--gb-accent); font-weight: 700; font-size: 1em; cursor: pointer; }
.gb-sb-quick-cast:hover { text-decoration: underline; }
.gb-sb-quick-clear { padding: .02em .26em; border: 0; background: transparent; color: var(--gb-muted); font-size: 1.05em; line-height: 1; cursor: pointer; }
.gb-sb-quick-clear:hover { color: var(--gb-bad); }
.gb-sb-members { display: flex; flex-wrap: wrap; gap: .24em; margin-inline-start: auto; }
.gb-sb-member-btn { padding: .16em .5em; font-size: .78em; border-radius: 3px; }
.gb-sb-member-btn.is-active { border-color: var(--gb-accent); color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 16%, var(--gb-button)); }
.gb-sb-close { padding: .1em .48em; font-size: .95em; line-height: 1; }
.gb-sb-schools {
  display: flex; flex-wrap: wrap; gap: .22em; padding: .35em .6em;
  border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 65%, transparent);
  background: color-mix(in srgb, var(--gb-inset) 70%, transparent);
}
.gb-sb-schools[hidden] { display: none; }
.gb-sb-school-tab {
  display: inline-flex; align-items: center; gap: .3em;
  padding: .22em .55em; font-size: .8em; border-radius: 3px;
  border: 1px solid color-mix(in srgb, var(--gb-school-color, var(--gb-border)) 65%, var(--gb-border));
}
.gb-sb-school-tab.is-active {
  border-color: var(--gb-school-color, var(--gb-accent));
  background: color-mix(in srgb, var(--gb-school-color, var(--gb-accent)) 22%, var(--gb-button));
  color: var(--gb-text); font-weight: 700;
}
.gb-sb-school-tab.is-empty { opacity: .45; }
.gb-sb-school-icon { width: 16px; height: 16px; object-fit: contain; }
.gb-sb-school-count { font-family: var(--gb-mono-font); font-size: .85em; color: var(--gb-muted); }
.gb-sb-body { flex: 1; min-height: 0; overflow-y: auto; padding: .55em .65em; }
.gb-sb-empty { margin: 1em 0; text-align: center; color: var(--gb-muted); font-style: italic; }
.gb-sb-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(14.5em, 1fr)); gap: .42em; }
.gb-sb-entry { display: flex; flex-direction: column; gap: .25em; }
.gb-sb-card {
  display: flex; align-items: flex-start; gap: .48em;
  padding: .38em .5em; border-radius: 4px; cursor: grab; user-select: none; touch-action: none;
  border: 1px solid color-mix(in srgb, var(--gb-border) 80%, transparent);
  background: color-mix(in srgb, var(--gb-button) 78%, var(--gb-inset));
  transition: border-color .1s ease, background .1s ease;
}
.gb-sb-card:hover { border-color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 12%, var(--gb-button)); }
.gb-sb-card.is-unavailable { opacity: .52; cursor: not-allowed; }
.gb-sb-card.is-targeting { border-color: var(--gb-accent); box-shadow: 0 0 0 1px var(--gb-accent); }
.gb-sb-card.is-quick { border-color: var(--gb-accent); background: color-mix(in srgb, var(--gb-accent) 11%, var(--gb-button)); }
.gb-sb-quick-btn { flex: none; padding: .02em .28em; margin-inline-start: .2em; font-size: .92em; line-height: 1; border: 1px solid transparent; border-radius: 3px; background: transparent; color: var(--gb-muted); cursor: pointer; }
.gb-sb-quick-btn:hover { color: var(--gb-accent); border-color: color-mix(in srgb, var(--gb-accent) 55%, transparent); background: color-mix(in srgb, var(--gb-accent) 12%, transparent); }
.gb-sb-quick-btn.is-active { color: var(--gb-accent); border-color: color-mix(in srgb, var(--gb-accent) 60%, transparent); background: color-mix(in srgb, var(--gb-accent) 18%, transparent); }
.gb-sb-icon {
  width: 32px; height: 32px; flex: none; display: grid; place-items: center;
  border-radius: 3px; border: 1px solid color-mix(in srgb, var(--gb-border) 70%, transparent);
  background: var(--gb-inset); overflow: hidden;
}
.gb-sb-icon img { max-width: 100%; max-height: 100%; object-fit: contain; }
.gb-sb-icon-abbr { font-family: var(--gb-mono-font); font-size: .78em; font-weight: 800; color: var(--gb-accent); }
.gb-sb-info { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: .12em; }
.gb-sb-name-row { display: flex; align-items: baseline; gap: .3em; min-width: 0; }
.gb-sb-tier {
  flex: none; padding: 0 .28em; border-radius: 2px;
  font-family: var(--gb-mono-font); font-size: .68em; font-weight: 700;
  color: var(--gb-accent); background: color-mix(in srgb, var(--gb-inset) 90%, #000);
  border: 1px solid color-mix(in srgb, var(--gb-accent) 45%, transparent);
}
.gb-sb-name { font-size: .86em; color: var(--gb-text); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.gb-sb-cost {
  margin-inline-start: auto; flex: none; font-family: var(--gb-mono-font); font-size: .74em;
  color: var(--gb-mana, #6fb0ff); font-weight: 700; white-space: nowrap;
}
.gb-sb-desc { font-size: .74em; color: var(--gb-muted); line-height: 1.25; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
.gb-sb-reason { font-size: .72em; color: var(--gb-warn); }
.gb-sb-ally-row { display: flex; flex-wrap: wrap; align-items: center; gap: .25em; padding: .28em .4em; border-radius: 3px; background: color-mix(in srgb, var(--gb-inset) 90%, #000); border: 1px solid var(--gb-accent); font-size: .78em; }
.gb-sb-ally-btn { padding: .14em .48em; font-size: .92em; }
.gb-sheet-spells-details { margin-top: .35em; font-size: .88em; }
.gb-sheet-spells-details summary { cursor: pointer; color: var(--gb-accent); }
.gb-dd-accepts { border-color: var(--gb-good) !important; box-shadow: inset 0 0 8px color-mix(in srgb, var(--gb-good) 35%, transparent); }
.gb-mp-draggable, .gb-draggable-spell { cursor: grab; user-select: none; }
.gb-mp-drop-zone {
  display: grid; place-items: center; min-height: 2.6em; padding: .4em .7em;
  border: 1.5px dashed color-mix(in srgb, var(--gb-border) 80%, transparent);
  border-radius: 4px; background: color-mix(in srgb, var(--gb-inset) 70%, transparent);
  color: var(--gb-muted); font-size: .86em; text-align: center;
}
.gb-mp-hud { gap: .26em; font-size: .92em; }
.gb-tactics-action-btn { border-color: color-mix(in srgb, var(--gb-accent) 65%, var(--gb-border)); }
.gb-tactics-meta-btn { border-color: color-mix(in srgb, var(--gb-muted) 65%, var(--gb-border)); }
.gb-pad { display: grid; grid-template-columns: repeat(3, 2.1em); grid-auto-rows: 2.1em; gap: .2em; flex: none; }
.gb-pad button { padding: 0; }
.gb-commands { flex: 1; display: flex; flex-direction: column; gap: .32em; min-width: 0; min-height: 0; width: 100%; overflow: auto; }
.gb-commands button { text-align: left; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.gb-hud-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: .26em; }
.gb-hud-chip { display: flex; flex-direction: column; gap: .05em; padding: .24em .42em; border: 1px solid color-mix(in srgb, var(--gb-border) 55%, transparent); border-radius: 3px; background: color-mix(in srgb, var(--gb-inset) 82%, transparent); min-width: 0; }
.gb-hud-label { font-size: .68em; font-weight: 700; letter-spacing: .07em; text-transform: uppercase; color: var(--gb-muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.gb-hud-value { font-size: .92em; font-weight: 600; color: var(--gb-accent); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-variant-numeric: tabular-nums; }
.gb-context-actions { display: flex; flex-wrap: wrap; gap: .26em; }
.gb-context-btn { flex: 1 1 8.5em; text-align: center !important; padding: .28em .5em; }
.gb-campaign-action-btn { border-color: color-mix(in srgb, var(--gb-accent) 60%, var(--gb-border)); }
.gb-combat-summary { display: flex; flex-wrap: wrap; align-items: baseline; gap: .2em .45em; line-height: 1.3; padding-bottom: .2em; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); }
.gb-combat-stat { font-family: var(--gb-mono-font); font-size: .88em; color: var(--gb-good); }
.gb-combat-budget { font-family: var(--gb-mono-font); font-size: .82em; color: var(--gb-accent); padding: .05em .4em; border: 1px solid color-mix(in srgb, var(--gb-accent) 45%, transparent); border-radius: 2px; }
.gb-combat-check { width: 100%; font-family: var(--gb-mono-font); font-size: .85em; color: var(--gb-text); }
.gb-combat-label { color: var(--gb-muted); font-size: .74em; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; margin-top: .2em; }
.gb-commands .gb-selected { border-color: var(--gb-accent); color: var(--gb-accent); }
.gb-commands .gb-down { opacity: .45; text-decoration: line-through; }
.gb-commands .gb-action-unavailable { opacity: .62; font-style: italic; }
.gb-commands .gb-move-action-btn { border-color: color-mix(in srgb, #3dc4ab 55%, var(--gb-border)); }

/* Interactive combat viewport overlay (tactical pathfinding grid, unit reticles, floating combat text) */
.gb-view-surface { overflow: hidden; }
.gb-combat-overlay { position: absolute; inset: 0; z-index: 4; pointer-events: none; user-select: none; }
.gb-combat-overlay[hidden] { display: none; }
.gb-combat-svg { position: absolute; inset: 0; width: 100%; height: 100%; display: block; pointer-events: auto; }
.gb-combat-banner {
  position: absolute; top: 8px; left: 50%; transform: translateX(-50%); z-index: 6; pointer-events: none;
  padding: 4px 12px; border-radius: 999px; font-size: .78em; font-weight: 700; letter-spacing: .03em;
  background: rgba(12, 16, 24, 0.86); border: 1px solid rgba(228, 169, 76, 0.7); color: #f2d398;
  box-shadow: 0 4px 16px rgba(0, 0, 0, .55); white-space: nowrap; max-width: 94%; overflow: hidden; text-overflow: ellipsis;
}
.gb-combat-banner[data-mode="move"] { border-color: rgba(61, 196, 171, 0.82); color: #8af0db; }
.gb-combat-banner[data-mode="warn"] { border-color: rgba(235, 93, 93, 0.75); color: #ffaba8; }
.gb-grid-cell { fill: transparent; stroke: rgba(255, 255, 255, 0.06); stroke-width: 1; transition: fill .08s ease; cursor: default; }
.gb-grid-cell.gb-grid-actor { fill: rgba(228, 169, 76, 0.14); stroke: rgba(228, 169, 76, 0.65); stroke-width: 1.8; }
.gb-grid-cell.gb-grid-reach { fill: rgba(61, 196, 171, 0.15); stroke: rgba(61, 196, 171, 0.55); stroke-width: 1.2; cursor: pointer; }
.gb-grid-cell.gb-grid-hover { fill: rgba(61, 196, 171, 0.34); stroke: #5ef2d6; stroke-width: 2; cursor: pointer; }
.gb-grid-cell.gb-grid-dest { fill: rgba(228, 169, 76, 0.34); stroke: #f5c35e; stroke-width: 2.4; cursor: pointer; }
.gb-grid-cell.gb-grid-blocked { fill: rgba(235, 93, 93, 0.12); stroke: rgba(235, 93, 93, 0.32); stroke-width: 1; cursor: not-allowed; }
.gb-grid-cell.gb-grid-dim { fill: rgba(0, 0, 0, 0.18); stroke: rgba(255, 255, 255, 0.05); cursor: not-allowed; }
.gb-move-path { fill: none; stroke: rgba(94, 242, 214, 0.82); stroke-width: 3; stroke-dasharray: 6 5; stroke-linecap: round; stroke-linejoin: round; }
.gb-move-path-locked { stroke: #f5c35e; stroke-width: 3.6; stroke-dasharray: none; filter: drop-shadow(0 0 6px rgba(245, 195, 94, 0.75)); }
.gb-move-dot { fill: #5ef2d6; stroke: #0d1419; stroke-width: 1.2; }
.gb-move-end { fill: #f5c35e; stroke: #0d1419; stroke-width: 1.8; }
.gb-move-pill-bg { fill: rgba(12, 16, 24, 0.9); stroke: #f5c35e; stroke-width: 1.2; }
.gb-move-pill-text { fill: #f7e1a8; font-size: 11px; font-weight: 700; font-family: var(--gb-mono-font); }
.gb-unit-hit { cursor: pointer; }
.gb-unit-hit.gb-unit-legal:hover .gb-unit-box { fill: rgba(255, 255, 255, 0.07); stroke: rgba(245, 195, 94, 0.85); stroke-width: 2; }
.gb-ring-active { fill: rgba(228, 169, 76, 0.14); stroke: #e4a94c; stroke-width: 2.2; }
.gb-ring-enemy { fill: rgba(235, 93, 93, 0.16); stroke: #ff6b6b; stroke-width: 2.4; stroke-dasharray: 5 3; }
.gb-ring-ally { fill: rgba(61, 196, 171, 0.16); stroke: #4ae3c5; stroke-width: 2.4; stroke-dasharray: 5 3; }
.gb-ring-selected { fill: rgba(245, 195, 94, 0.28); stroke: #ffd86b; stroke-width: 3; }

/* Floating combat text (viewport + party portraits) */
.gb-float-layer { position: absolute; inset: 0; pointer-events: none; overflow: hidden; z-index: 8; }
.gb-card { position: relative; }
.gb-portrait-float-layer { position: absolute; inset: 0; pointer-events: none; overflow: visible; z-index: 9; }
@keyframes gbFloatRise {
  0% { opacity: 0; transform: translate(-50%, 6px) scale(0.86); }
  14% { opacity: 1; transform: translate(-50%, -6px) scale(1.06); }
  75% { opacity: 1; transform: translate(-50%, -28px) scale(1); }
  100% { opacity: 0; transform: translate(-50%, -44px) scale(0.95); }
}
.gb-float-text {
  position: absolute; transform: translate(-50%, 0); pointer-events: none; white-space: nowrap;
  font-family: system-ui, -apple-system, sans-serif; font-weight: 800; font-size: 15px; letter-spacing: .02em;
  padding: 2px 7px; border-radius: 4px;
  text-shadow: 0 2px 4px rgba(0, 0, 0, .95), 0 0 2px rgba(0, 0, 0, .95);
  animation: gbFloatRise 1.35s cubic-bezier(.22, .85, .36, 1) forwards;
}
.gb-float-damage { color: #ff5c5c; font-size: 18px; }
.gb-float-crit { color: #ffd64a; font-size: 21px; text-shadow: 0 0 10px rgba(255, 136, 0, .85), 0 2px 5px #000; }
.gb-float-heal { color: #4ff09a; font-size: 18px; }
.gb-float-miss { color: #b8c4d9; font-size: 14px; font-weight: 700; }
.gb-float-condition { color: #c99bff; font-size: 13.5px; }
.gb-float-defeated { color: #ff7a45; font-size: 17px; }
.gb-float-flee { color: #8ad6ff; font-size: 14px; }
.gb-float-error {
  color: #ffb8b8; font-size: 12.5px; font-weight: 700;
  background: rgba(34, 10, 12, 0.9); border: 1px solid rgba(235, 93, 93, 0.78);
  box-shadow: 0 4px 12px rgba(0, 0, 0, .65);
}
.gb-frame[data-arrangement="tall"] .gb-commands { flex-direction: row; flex-wrap: wrap; }
.gb-frame[data-arrangement="tall"] .gb-combat-summary { width: 100%; }

/* Overlays: shop, temple, trainer, a character, the game menu */
.gb-overlay { z-index: 12; margin: clamp(4px, 3%, 32px); overflow: hidden; box-shadow: 0 0 0 4px var(--gb-inset), 0 12px 40px #000c; }
.gb-overlay .gb-body { flex: 1; min-height: 0; overflow: auto; padding: .4em .7em; }
.gb-overlay .gb-columns { display: grid; gap: .5em 1em; grid-template-columns: repeat(auto-fit, minmax(min(100%, 14em), 1fr)); align-content: start; }
.gb-overlay h3 { margin: .3em 0 .2em; font-size: .8em; letter-spacing: .1em; text-transform: uppercase; color: var(--gb-muted); }
.gb-overlay table { width: 100%; border-collapse: collapse; font-variant-numeric: tabular-nums; }
.gb-overlay td { padding: .1em .2em; border-bottom: 1px dotted color-mix(in srgb, var(--gb-border) 40%, transparent); vertical-align: middle; }
.gb-overlay td.gb-num { text-align: right; color: var(--gb-muted); white-space: nowrap; }
.gb-overlay td.gb-act { text-align: right; width: 1%; white-space: nowrap; }
.gb-overlay .gb-close { box-shadow: none; border: 0; background: none; color: var(--gb-muted); padding: 0 .3em; font-size: 1.6em; line-height: .8; }
.gb-overlay label { display: inline-flex; gap: .3em; align-items: center; margin-inline-end: .8em; }
.gb-mp { display: flex; flex-direction: column; gap: .45em; }
.gb-mp p { margin: 0; }
.gb-mp-title { font-family: var(--gb-heading-font); color: var(--gb-accent); }
.gb-mp-note, .gb-mp small { color: var(--gb-muted); font-size: .86em; }
.gb-mp-mono { font-family: var(--gb-mono-font); white-space: pre; line-height: 1.05; margin: 0; }
.gb-mp-section.gb-mp-row { display: flex; flex-wrap: wrap; gap: .6em; align-items: flex-start; }
.gb-mp-section > h3 { margin-top: 0; }
.gb-mp-center-hud .gb-mp-section.gb-mp-row { flex-wrap: nowrap; align-items: center; gap: .5em; }
.gb-mp-center-hud .gb-mp-section.gb-mp-row > .gb-mp-section { flex: 0 1 auto; min-width: 0; display: flex; flex-direction: column; gap: .18em; }
.gb-mp-center-hud .gb-mp-section.gb-mp-row > .gb-mp-board { flex: 0 0 auto; }
.gb-mp-center-hud .gb-mp-section > h3 { margin: 0 0 .1em; font-size: .78em; letter-spacing: .06em; text-transform: uppercase; color: var(--gb-accent); }
.gb-mp-center-hud .gb-mp-actions { display: flex; flex-wrap: wrap; gap: .22em; }
.gb-mp-center-hud .gb-mp-actions button { padding: .16em .38em; font-size: .8em; }
.gb-mp-center-hud .gb-mp-note { font-size: .78em; line-height: 1.25; }
.gb-mp-list { display: flex; flex-direction: column; }
.gb-mp-list-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(7.5em, 1fr)); gap: .4em; }
.gb-mp-list > .gb-mp-row { display: flex; gap: .5em; align-items: center; padding: .2em 0; border-bottom: 1px dotted color-mix(in srgb, var(--gb-border) 40%, transparent); }
.gb-mp-list-grid > .gb-mp-tile { flex-direction: column; align-items: stretch; border: 1px solid var(--gb-border); background: var(--gb-inset); padding: .35em .45em; border-bottom-style: solid; }
.gb-mp-row-body { flex-basis: 100%; display: flex; flex-direction: column; gap: .22em; }
.gb-mp-svg-wrap { margin: 0; display: inline-flex; flex-direction: column; align-items: center; gap: .2em; }
.gb-mp-svg { display: block; max-width: 100%; background: var(--gb-inset); border: 1px solid var(--gb-border); }
.gb-mp-main { flex: 1; min-width: 0; display: flex; flex-wrap: wrap; gap: .2em .45em; align-items: baseline; }
.gb-mp-main > small { flex-basis: 100%; }
.gb-mp-row-actions { display: flex; gap: .3em; }
.gb-mp-pick { text-align: left; }
.gb-mp-picked > .gb-mp-main > .gb-mp-pick, .gb-mp-cell.gb-mp-picked { outline: 2px solid var(--gb-accent); outline-offset: 1px; }
.gb-mp-badge { font-size: .72em; padding: .05em .45em; border-radius: .7em; border: 1px solid color-mix(in srgb, var(--gb-accent) 55%, transparent); color: var(--gb-accent); }
.gb-mp-badge.gb-mp-good { color: var(--gb-good); border-color: color-mix(in srgb, var(--gb-good) 55%, transparent); }
.gb-mp-badge.gb-mp-bad { color: var(--gb-bad); border-color: color-mix(in srgb, var(--gb-bad) 60%, transparent); }
.gb-mp-cell.gb-mp-target { border-color: color-mix(in srgb, var(--gb-accent) 70%, var(--gb-border)); }
div.gb-mp-cell { border: 1px solid var(--gb-border); background: var(--gb-inset); padding: .2em; }
.gb-mp-meter-row { display: flex; gap: .5em; align-items: center; }
.gb-mp-meter-label { min-width: 5em; color: var(--gb-muted); }
.gb-mp-meter { position: relative; flex: 1; height: 1.15em; background: var(--gb-inset); border: 1px solid var(--gb-border); }
.gb-mp-meter-fill { position: absolute; inset: 0 auto 0 0; background: color-mix(in srgb, var(--gb-good) 70%, var(--gb-inset)); }
.gb-mp-meter > span { position: relative; display: block; text-align: center; font-size: .8em; line-height: 1.4; }
.gb-mp-board { display: flex; flex-direction: column; gap: .3em; }
.gb-mp-board-compact { gap: .16em; }
.gb-mp-grid { display: grid; gap: .3em; align-items: stretch; }
.gb-mp-grid-has-backdrop { background-size: cover; background-position: center; background-repeat: no-repeat; padding: .35em; border-radius: 4px; }
.gb-mp-grid-compact { gap: .22em; }
.gb-mp-axis { color: var(--gb-muted); font-size: .8em; align-self: center; text-align: center; }
.gb-mp-cell { position: relative; min-height: 3.2em; display: flex; flex-direction: column; justify-content: center; align-items: center; gap: .1em; transition: border-color 120ms ease, box-shadow 120ms ease, transform 120ms ease, opacity 120ms ease; }
.gb-mp-grid-compact .gb-mp-cell { min-height: 0; width: 3.25em; min-width: 3.1em; padding: .14em; gap: .08em; border-radius: 5px; overflow: hidden; }
.gb-mp-cell-thumb { display: flex; align-items: center; justify-content: center; width: 2.5em; height: 2.5em; overflow: hidden; border-radius: 3px; flex: none; }
.gb-mp-cell-thumb img, .gb-mp-cell-thumb .gb-pic { max-width: 100%; max-height: 100%; object-fit: cover; display: block; }
.gb-mp-grid-compact .gb-mp-cell-label { font-size: .68em; line-height: 1.05; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.gb-mp-cell-meter { display: block; width: 100%; height: 4px; background: rgba(0, 0, 0, .68); border-radius: 2px; overflow: hidden; margin-top: auto; }
.gb-mp-cell-meter-fill { display: block; height: 100%; background: var(--gb-good); transition: width 120ms ease-out; }
.gb-mp-cell[data-tone="hurt"], .gb-mp-cell[data-tone="warn"] { border-color: color-mix(in srgb, var(--gb-accent) 85%, #d99b38); }
.gb-mp-cell[data-tone="hurt"] .gb-mp-cell-meter-fill, .gb-mp-cell[data-tone="warn"] .gb-mp-cell-meter-fill { background: #e3a841; }
.gb-mp-cell[data-tone="critical"], .gb-mp-cell[data-tone="bad"], .gb-mp-cell[data-tone="danger"] { border-color: var(--gb-bad); box-shadow: inset 0 0 8px color-mix(in srgb, var(--gb-bad) 36%, transparent); }
.gb-mp-cell[data-tone="critical"] .gb-mp-cell-meter-fill, .gb-mp-cell[data-tone="bad"] .gb-mp-cell-meter-fill, .gb-mp-cell[data-tone="danger"] .gb-mp-cell-meter-fill { background: var(--gb-bad); }
.gb-mp-cell[data-tone="dead"], .gb-mp-cell[data-alive="false"] { filter: grayscale(1); opacity: .52; }
.gb-mp-cell[data-phase="windup"] { border-color: var(--gb-accent); animation: gb-mp-windup-pulse 650ms ease-in-out infinite alternate; }
.gb-mp-cell[data-phase="commit"], .gb-mp-cell[data-phase="effect"] { border-color: var(--gb-accent); box-shadow: 0 0 8px color-mix(in srgb, var(--gb-accent) 65%, transparent); transform: translateY(-1px); }
.gb-mp-cell[data-phase="recovery"] { opacity: .82; }
.gb-mp-cell[data-hit-recent="true"] { border-color: var(--gb-bad); animation: gb-mp-hit-flash 320ms ease-out; }
.gb-mp-cell[data-moving="true"] { border-style: dashed; border-color: var(--gb-accent); animation: gb-mp-moving-pulse 750ms ease-in-out infinite alternate; }
@keyframes gb-mp-windup-pulse { from { box-shadow: 0 0 0 rgba(230, 180, 80, 0); } to { box-shadow: 0 0 8px color-mix(in srgb, var(--gb-accent) 60%, transparent); } }
@keyframes gb-mp-hit-flash { 0% { transform: translateX(-2px); box-shadow: inset 0 0 12px rgba(235, 68, 68, .75); } 45% { transform: translateX(2px); } 100% { transform: translateX(0); box-shadow: inset 0 0 0 rgba(235, 68, 68, 0); } }
@keyframes gb-mp-moving-pulse { from { opacity: .72; } to { opacity: 1; } }
.gb-mp-cell.gb-mp-empty { opacity: .6; border-style: dashed; }
.gb-mp-cell:focus-visible { outline: 2px solid var(--gb-text); outline-offset: 1px; }
.gb-mp-tabs { display: flex; gap: .3em; flex-wrap: wrap; border-bottom: 1px solid var(--gb-border); padding-bottom: .3em; }
.gb-mp-tabs > [aria-selected="true"] { color: var(--gb-accent); border-color: var(--gb-accent); }
.gb-mp-field select, .gb-mp-field input { min-width: 6em; }
.gb-mp-image { margin: 0; display: inline-flex; flex-direction: column; align-items: center; gap: .2em; }
.gb-codex-filters { display: flex; flex-wrap: wrap; gap: .3em; margin: 0 0 .55em; }
.gb-codex-tab { font-size: .82em; padding: .22em .6em; }
.gb-codex-tab.gb-selected { color: var(--gb-accent); border-color: var(--gb-accent); font-weight: 700; box-shadow: inset 0 0 0 1px var(--gb-accent); }
.gb-codex-list { display: grid; gap: .4em; margin: 0 0 .65em; }
.gb-codex-entry { padding: .42em .6em; border: 1px solid color-mix(in srgb, var(--gb-border) 60%, transparent); background: color-mix(in srgb, var(--gb-inset) 70%, transparent); }
.gb-codex-entry-done { opacity: .82; }
.gb-codex-head { display: flex; align-items: baseline; justify-content: space-between; gap: .5em; margin-bottom: .15em; }
.gb-codex-title { font-weight: 700; color: var(--gb-accent); }
.gb-codex-badge { font-size: .74em; font-weight: 700; text-transform: uppercase; letter-spacing: .04em; padding: .08em .42em; border: 1px solid var(--gb-accent); color: var(--gb-accent); }
.gb-codex-badge-done { border-color: var(--gb-muted); color: var(--gb-muted); }
.gb-codex-text { margin: 0; color: var(--gb-text); line-height: 1.4; }
.gb-codex-steps { list-style: none; margin: .35em 0 0; padding: 0; display: grid; gap: .16em; font-size: .92em; }
.gb-codex-step { color: var(--gb-text); }
.gb-codex-step-done { color: var(--gb-muted); text-decoration: line-through; }

/* In-game Workbench Debug Surface overlay */
.gb-workbench-backdrop { position: fixed; inset: 0; z-index: 40; background: rgba(7, 9, 13, 0.78); display: flex; align-items: center; justify-content: center; padding: 14px; font-family: system-ui, -apple-system, sans-serif; }
.gb-workbench-backdrop[hidden] { display: none; }
.gb-wb-shell { width: min(96vw, 1380px); height: min(92vh, 860px); background: #0f1217; color: #ece6d9; border: 1px solid #3c465c; border-radius: 10px; display: flex; flex-direction: column; overflow: hidden; box-shadow: 0 24px 64px rgba(0, 0, 0, 0.75); }
.gb-wb-header { display: flex; align-items: center; gap: 10px; padding: 8px 12px; background: #171b23; border-bottom: 1px solid #2c3444; flex-wrap: wrap; }
.gb-wb-title { font-size: 13px; color: #e4a94c; letter-spacing: 0.02em; }
.gb-wb-live { font-family: ui-monospace, Menlo, monospace; font-size: 11px; color: #3dc4ab; background: rgba(61, 196, 171, 0.14); border: 1px solid rgba(61, 196, 171, 0.4); border-radius: 999px; padding: 2px 9px; }
.gb-wb-status { font-family: ui-monospace, Menlo, monospace; font-size: 11px; padding: 2px 8px; border-radius: 999px; background: #222836; color: #9aa4b6; }
.gb-wb-status[data-state="online"] { background: rgba(61, 196, 171, 0.16); color: #3dc4ab; }
.gb-wb-status[data-state="offline"] { background: rgba(235, 93, 93, 0.16); color: #eb5d5d; }
.gb-wb-input, .gb-wb-select, .gb-wb-note { background: #0d1016; color: #ece6d9; border: 1px solid #343d50; border-radius: 5px; padding: 4px 8px; font-size: 12px; }
.gb-wb-input { width: 195px; font-family: ui-monospace, Menlo, monospace; font-size: 11px; }
.gb-wb-pinbar { display: flex; align-items: center; gap: 8px; padding: 7px 12px; background: #141820; border-bottom: 1px solid #2c3444; flex-wrap: wrap; }
.gb-wb-pinlabel { font-size: 11px; font-weight: 700; text-transform: uppercase; letter-spacing: 0.05em; color: #9aa4b6; }
.gb-wb-select { max-width: 240px; font-family: ui-monospace, Menlo, monospace; font-size: 11px; }
.gb-wb-note { flex: 1; min-width: 180px; }
.gb-wb-feedback { font-family: ui-monospace, Menlo, monospace; font-size: 11px; color: #e4a94c; }
[data-tales-panel] .gb-workbench-backdrop .gb-wb-shell button { border: 1px solid #3f4b63; border-image: none; box-shadow: none; background: #1f2530; color: #ece6d9; padding: 4px 10px; border-radius: 5px; font-size: 11.5px; font-weight: 600; cursor: pointer; image-rendering: auto; }
[data-tales-panel] .gb-workbench-backdrop .gb-wb-shell button:hover { background: #2a3242; }
[data-tales-panel] .gb-workbench-backdrop .gb-wb-shell .gb-wb-btn-fix { border-color: #eb5d5d; color: #eb5d5d; background: rgba(235, 93, 93, 0.14); }
[data-tales-panel] .gb-workbench-backdrop .gb-wb-shell .gb-wb-btn-q { border-color: #64a5f6; color: #64a5f6; background: rgba(100, 165, 246, 0.14); }
[data-tales-panel] .gb-workbench-backdrop .gb-wb-shell .gb-wb-btn-ok { border-color: #3dc4ab; color: #3dc4ab; background: rgba(61, 196, 171, 0.14); }
.gb-wb-body { flex: 1; min-height: 0; position: relative; display: flex; }
.gb-wb-iframe { width: 100%; height: 100%; border: 0; background: #0f1217; }
.gb-wb-offline { margin: auto; max-width: 480px; padding: 24px; background: #171b23; border: 1px solid #2c3444; border-radius: 10px; text-align: center; }
.gb-wb-offline h3 { margin: 0 0 8px 0; color: #e4a94c; }
.gb-wb-offline p { margin: 0 0 10px 0; color: #9aa4b6; font-size: 12.5px; }
.gb-wb-code { margin: 0 0 14px 0; padding: 8px 12px; background: #0c0f14; border: 1px solid #2c3444; border-radius: 6px; color: #ece6d9; font-family: ui-monospace, Menlo, monospace; font-size: 12px; }
.gb-video-skip { position: fixed; right: 18px; bottom: 18px; z-index: 40; padding: 8px 14px; font-size: 13px; background: rgba(12, 15, 20, 0.82); color: #ece6d9; border: 1px solid rgba(228, 169, 76, 0.7); border-radius: 4px; cursor: pointer; }
.gb-video-skip[hidden] { display: none; }
.gb-vignette-bar { position: absolute; left: 16px; right: 16px; bottom: 16px; z-index: 25; display: flex; flex-direction: column; gap: 6px; padding: 12px 16px; background: rgba(10, 12, 18, 0.86); color: #f0eadc; border: 1px solid rgba(228, 169, 76, 0.6); border-radius: 6px; pointer-events: auto; }
.gb-vignette-bar[hidden] { display: none; }
.gb-vignette-speaker { font-size: 12px; font-weight: 700; letter-spacing: 0.06em; text-transform: uppercase; color: #e4a94c; }
.gb-vignette-text { font-size: 14px; line-height: 1.45; }
.gb-vignette-actions { display: flex; align-items: center; justify-content: flex-end; gap: 8px; margin-top: 2px; }
.gb-vignette-progress { margin-right: auto; font-size: 12px; opacity: 0.75; }

/* Fullscreen module panels (placement: "fullscreen") cover all HUD chrome cleanly */
.gb-frame[data-fullscreen-panel="true"] > .gb-status,
.gb-frame[data-fullscreen-panel="true"] > .gb-log-row,
.gb-frame[data-fullscreen-panel="true"] > .gb-side,
.gb-frame[data-fullscreen-panel="true"] > .gb-center-hud,
.gb-frame[data-fullscreen-panel="true"] > .gb-fps-bar { opacity: 0; pointer-events: none; }
.gb-overlay.gb-overlay-fullscreen {
  position: fixed; inset: 0; z-index: 35; width: 100vw; height: 100vh; max-width: none; max-height: none;
  margin: 0; border-radius: 0; display: flex; flex-direction: column;
  background: radial-gradient(ellipse at center, color-mix(in srgb, var(--gb-background) 96%, transparent), #080a0e 100%);
  padding: 28px 36px; box-sizing: border-box;
}
.gb-overlay.gb-overlay-fullscreen > .gb-body { flex: 1; min-height: 0; overflow: auto; max-width: 980px; width: 100%; margin: 0 auto; }
.gb-overlay.gb-overlay-fullscreen > h2 { max-width: 980px; width: 100%; margin: 0 auto 14px auto; }

/* Module-owned full-viewport campaign title screen (campaign.title_screen) */
.gb-campaign-title {
  position: relative; width: 100%; height: 100%; min-height: 100vh;
  display: flex; align-items: center; justify-content: center;
  overflow: hidden; background: #090b10; color: var(--gb-text);
  font-family: var(--gb-body-font);
}
.gb-campaign-title[data-layout="left"] { justify-content: flex-start; padding-left: clamp(28px, 7vw, 96px); }
.gb-campaign-title[data-layout="bottom"] { align-items: flex-end; padding-bottom: clamp(28px, 6vh, 72px); }
.gb-ct-backdrop { position: absolute; inset: 0; z-index: 0; overflow: hidden; }
.gb-ct-backdrop img { width: 100%; height: 100%; object-fit: cover; display: block; }
.gb-ct-scrim {
  position: absolute; inset: 0; z-index: 1; pointer-events: none;
  background: radial-gradient(circle at center, rgba(8, 10, 15, 0.32) 0%, rgba(6, 8, 12, 0.78) 100%);
}
.gb-campaign-title[data-layout="left"] .gb-ct-scrim {
  background: linear-gradient(90deg, rgba(6, 8, 12, 0.88) 0%, rgba(6, 8, 12, 0.56) 46%, rgba(6, 8, 12, 0.22) 100%);
}
.gb-campaign-title[data-layout="bottom"] .gb-ct-scrim {
  background: linear-gradient(0deg, rgba(6, 8, 12, 0.90) 0%, rgba(6, 8, 12, 0.45) 48%, rgba(6, 8, 12, 0.18) 100%);
}
.gb-ct-notes { position: absolute; top: 18px; left: 50%; transform: translateX(-50%); z-index: 5; max-width: 560px; }
.gb-ct-stage {
  position: relative; z-index: 2; display: flex; flex-direction: column; gap: 22px;
  align-items: center; text-align: center; padding: 28px 34px; max-width: 560px;
}
.gb-campaign-title[data-layout="left"] .gb-ct-stage { align-items: flex-start; text-align: left; }
.gb-campaign-title[data-layout="bottom"] .gb-ct-stage { max-width: 780px; }
.gb-ct-header { display: flex; flex-direction: column; gap: 8px; }
.gb-ct-title {
  margin: 0; font-family: var(--gb-heading-font); font-size: clamp(32px, 4.8vw, 58px);
  letter-spacing: 0.04em; color: var(--gb-accent); text-shadow: 0 3px 18px rgba(0, 0, 0, 0.85);
}
.gb-ct-logo img { max-width: min(520px, 82vw); max-height: 180px; width: auto; height: auto; filter: drop-shadow(0 4px 16px rgba(0, 0, 0, 0.8)); }
.gb-ct-subtitle { margin: 0; font-size: 16px; color: var(--gb-text); text-shadow: 0 2px 10px rgba(0, 0, 0, 0.85); }
.gb-ct-tagline { margin: 0; font-size: 12.5px; letter-spacing: 0.08em; text-transform: uppercase; color: var(--gb-muted); }
.gb-ct-menu { display: flex; flex-direction: column; gap: 10px; min-width: 240px; width: min(300px, 80vw); }
.gb-campaign-title[data-layout="bottom"] .gb-ct-menu { flex-direction: row; flex-wrap: wrap; justify-content: center; width: auto; }
.gb-ct-btn {
  padding: 11px 22px; font-size: 15px; font-family: var(--gb-heading-font);
  letter-spacing: 0.04em; text-align: center;
  background: color-mix(in srgb, var(--gb-background) 84%, transparent);
  backdrop-filter: blur(4px);
}
.gb-ct-btn-muted { opacity: 0.82; font-size: 13px; }
.gb-ct-modal-backdrop {
  position: fixed; inset: 0; z-index: 20; display: flex; align-items: center; justify-content: center;
  background: rgba(5, 7, 11, 0.72); backdrop-filter: blur(4px); padding: 20px;
}
.gb-ct-modal-backdrop[hidden] { display: none; }
.gb-ct-modal { width: min(640px, 94vw); max-height: 86vh; display: flex; flex-direction: column; }
.gb-ct-modal > h2 { display: flex; align-items: center; justify-content: space-between; margin: 0 0 12px 0; }
.gb-ct-modal-body { display: flex; flex-direction: column; gap: 12px; overflow: auto; max-height: 70vh; padding-right: 4px; }
.gb-ct-options-body { max-width: none; }
.gb-ct-field { display: flex; flex-direction: column; gap: 6px; }
.gb-ct-modal-actions { display: flex; justify-content: flex-end; gap: 10px; margin-top: 8px; }
.gb-ct-save-row { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 8px 10px; border: 1px solid var(--gb-border); border-radius: 5px; background: color-mix(in srgb, var(--gb-inset) 65%, transparent); }
.gb-ct-save-info { display: flex; flex-direction: column; gap: 2px; }
.gb-ct-save-time { font-size: 11px; }
.gb-ct-credits { white-space: pre-wrap; line-height: 1.55; margin: 0; }
.gb-filter-bar { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; margin: 4px 0 8px; }
.gb-filter-input { flex: 1 1 130px; min-width: 110px; padding: 4px 8px; font-size: 12px; color: var(--gb-text); background: var(--gb-inset); border: 1px solid var(--gb-border); border-radius: 4px; }
.gb-filter-num { width: 78px; padding: 4px 6px; font-size: 12px; color: var(--gb-text); background: var(--gb-inset); border: 1px solid var(--gb-border); border-radius: 4px; }
.gb-filter-select { font-size: 12px; }
.gb-filter-reset { padding: 3px 8px; font-size: 11px; }
.gb-filter-summary { font-size: 11px; white-space: nowrap; }
.gb-shop-toolbar { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 6px; margin-bottom: 6px; }
.gb-shop-item-btn { display: flex; flex-direction: column; align-items: flex-start; text-align: left; width: 100%; background: transparent; border: 0; padding: 2px 4px; color: var(--gb-text); cursor: pointer; }
.gb-shop-item-btn:hover, .gb-shop-item-btn:focus-visible { color: var(--gb-accent); outline: 1px solid var(--gb-accent); border-radius: 3px; }
.gb-shop-row-selected { background: color-mix(in srgb, var(--gb-accent) 16%, transparent); }
.gb-shop-item-meta { font-size: 11px; }
.gb-item-compare { margin: 6px 0 8px; padding: 8px 10px; border: 1px solid var(--gb-border); border-radius: 5px; background: color-mix(in srgb, var(--gb-inset) 78%, transparent); font-size: 12px; }
.gb-item-compare-empty { padding: 6px 10px; }
.gb-compare-head { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: baseline; gap: 6px; margin-bottom: 6px; }
.gb-compare-title { color: var(--gb-text); }
.gb-compare-kind { font-weight: 400; color: var(--gb-muted); font-size: 11px; }
.gb-compare-sub { font-size: 11px; }
.gb-compare-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 4px 12px; }
.gb-compare-row { display: flex; justify-content: space-between; gap: 8px; border-bottom: 1px solid color-mix(in srgb, var(--gb-border) 45%, transparent); padding: 2px 0; }
.gb-compare-label { color: var(--gb-muted); text-transform: capitalize; }
.gb-compare-val { font-variant-numeric: tabular-nums; }
.gb-compare-delta-good { color: #6ee7b7; font-weight: 600; }
.gb-compare-delta-bad { color: #fca5a5; font-weight: 600; }
.gb-compare-badges { display: flex; flex-wrap: wrap; align-items: center; gap: 4px; margin-top: 6px; }
.gb-compare-desc { margin: 6px 0 0; font-size: 11px; }
.gb-inv-filtered-list { display: flex; flex-direction: column; gap: 4px; padding: 4px; }
.gb-inv-filtered-row { display: grid; grid-template-columns: 40px 1fr auto; align-items: center; gap: 8px; padding: 4px 6px; border: 1px solid var(--gb-border); border-radius: 4px; background: color-mix(in srgb, var(--gb-inset) 65%, transparent); }
.gb-inv-filtered-row.is-selected { border-color: var(--gb-accent); }
.gb-inv-filtered-row .gb-tile { width: 36px; height: 36px; }
.gb-inv-filtered-info { display: flex; flex-direction: column; min-width: 0; }
.gb-inv-filtered-name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.gb-tile-selected { outline: 2px solid var(--gb-accent); outline-offset: -1px; }
`;

/** A skin's stylesheet: its colours, custom Engine-loaded @font-face fonts, panel tile, frame and button faces cut into nine. */
export function skinLook(skin) {
  if (!skin) {
    return '';
  }

  const imageRendering = (picture) => picture?.sampling === 'linear' ? 'auto' : 'pixelated';
  const colors = Object.entries(skin.colors ?? {}).map(([name, value]) => `--gb-${name.replace('_', '-')}:${value};`).join('');
  let fontFaces = '';
  let fontVars = '';
  const fonts = skin.fonts ?? {};
  const addFontFace = (slot, cssVar, fallback) => {
    if (!slot?.url || !slot?.family) {
      return;
    }
    const fmt = slot.format ? ` format("${slot.format}")` : '';
    fontFaces += `@font-face{font-family:"${slot.family}";src:url("${slot.url}")${fmt};font-display:swap;}`;
    fontVars += `${cssVar}:"${slot.family}",${fallback};`;
  };
  addFontFace(fonts.body, '--gb-font', 'system-ui,-apple-system,"Segoe UI",Roboto,sans-serif');
  if (fonts.body?.url && fonts.body?.family) {
    fontVars += `--gb-prose-font:"${fonts.body.family}",Georgia,"Liberation Serif",serif;`;
  }
  addFontFace(fonts.heading, '--gb-heading-font', 'var(--gb-font)');
  addFontFace(fonts.mono, '--gb-mono-font', 'ui-monospace,"DejaVu Sans Mono",Consolas,monospace');

  let css = `${fontFaces}[data-tales-panel]{${colors}${fontVars}}`;
  if (skin.panel?.url) {
    css += '[data-tales-panel] .gb-panel:not(.gb-view):not(.gb-inventory){background:linear-gradient(var(--gb-background),var(--gb-background)),'
      + `url("${skin.panel.url}") 0 0 / ${skin.panel.width * 2}px ${skin.panel.height * 2}px repeat;image-rendering:${imageRendering(skin.panel)}}`
      + '[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud > .gb-portraits,[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud > .gb-bottom-hotbar-dock{background:transparent}';
  }

  if (skin.frame?.picture?.url) {
    const width = Math.min(12, Math.max(2, skin.frame.slice * 2));
    css += `[data-tales-panel]{--gb-hud-chrome-bw:${width}px}`
      + `[data-tales-panel] .gb-panel{border:${width}px solid transparent;box-shadow:none;`
      + `border-image:url("${skin.frame.picture.url}") ${skin.frame.slice} / ${width}px stretch}`
      + `[data-tales-panel] .gb-panel{image-rendering:${imageRendering(skin.frame.picture)}}`
      + '[data-tales-panel] .gb-view{box-shadow:0 0 0 100vmax var(--gb-inset)}'
      + '[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"] .gb-view,[data-tales-panel] .gb-frame[data-layout-preset="full_viewport"] .gb-view,[data-tales-panel] .gb-frame[data-layout-preset="fps_bar"] .gb-view{border:0;border-image:none;box-shadow:none}'
      + '[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud > .gb-portraits,[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud > .gb-bottom-hotbar-dock{border:0;border-image:none;box-shadow:none}'
      + '[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"][data-minimap-shape="circle"] .gb-map{border-image:none;border:2px solid color-mix(in srgb,var(--gb-accent) 72%,var(--gb-border));box-shadow:inset 0 0 12px rgba(0,0,0,.65),0 4px 14px rgba(0,0,0,.55)}';
  }

  if (typeof skin.hudBackdropOpacity === 'number' && Number.isFinite(skin.hudBackdropOpacity)) {
    const clamped = Math.max(0, Math.min(1, skin.hudBackdropOpacity));
    css += `[data-tales-panel]{--gb-hud-backdrop-alpha:${clamped.toFixed(3)};}`;
  }

  if (skin.hudChrome?.picture?.url) {
    const width = Math.min(12, Math.max(2, skin.hudChrome.slice * 2));
    const targets = [
      '.gb-frame[data-layout-preset="widescreen_bar"] .gb-log',
      '.gb-frame[data-layout-preset="widescreen_bar"] .gb-center-hud',
      '.gb-frame[data-layout-preset="widescreen_bar"]:not([data-minimap-shape="circle"]) .gb-map',
      '.gb-frame[data-layout-preset="widescreen_bar"] .gb-controls',
      '.gb-frame[data-layout-preset="widescreen_bar"] .gb-status',
    ].map((sel) => `[data-tales-panel] ${sel}`).join(',');
    css += `[data-tales-panel]{--gb-hud-chrome-bw:${width}px}`
      + `${targets}{border:${width}px solid transparent;border-image:url("${skin.hudChrome.picture.url}") ${skin.hudChrome.slice} / ${width}px stretch;image-rendering:${imageRendering(skin.hudChrome.picture)}}`;
  }

  if (skin.minimapBezel?.url) {
    css += `[data-tales-panel] .gb-map-bezel{display:block;background-image:url("${skin.minimapBezel.url}");image-rendering:${imageRendering(skin.minimapBezel)}}`
      + '[data-tales-panel] .gb-frame[data-layout-preset="widescreen_bar"][data-has-minimap-bezel="true"] .gb-map{border-color:transparent;border-image:none;box-shadow:none}';
  }

  const emitPortraitFrame = (selector, frameObj) => {
    if (frameObj?.picture?.url) {
      const width = Math.min(12, Math.max(2, frameObj.slice ?? 4));
      css += `[data-tales-panel] ${selector}::after{content:"";position:absolute;inset:-2px;pointer-events:none;z-index:2;box-sizing:border-box;border:${width}px solid transparent;border-image:url("${frameObj.picture.url}") ${frameObj.slice} / ${width}px stretch;background:none;image-rendering:${imageRendering(frameObj.picture)}}`;
      return true;
    }
    if (frameObj?.url) {
      css += `[data-tales-panel] ${selector}::after{content:"";position:absolute;inset:-2px;pointer-events:none;z-index:2;background:url("${frameObj.url}") center / 100% 100% no-repeat;image-rendering:${imageRendering(frameObj)}}`;
      return true;
    }
    return false;
  };
  emitPortraitFrame('.gb-card', skin.portraitFrame);
  if (emitPortraitFrame('.gb-card.gb-current', skin.portraitActiveFrame)) {
    css += '[data-tales-panel] .gb-card.gb-current{outline:none;box-shadow:none}';
  }

  if (skin.hotbarSlot?.picture?.url) {
    const width = Math.min(8, Math.max(2, skin.hotbarSlot.slice));
    css += `[data-tales-panel] .gb-hotbar-slot{border:${width}px solid transparent;border-image:url("${skin.hotbarSlot.picture.url}") ${skin.hotbarSlot.slice} fill / ${width}px stretch;box-shadow:none;image-rendering:${imageRendering(skin.hotbarSlot.picture)}}`;
  }

  if (skin.hotbarSlotActive?.picture?.url) {
    const width = Math.min(8, Math.max(2, skin.hotbarSlotActive.slice));
    css += `[data-tales-panel] .gb-hotbar-slot:hover,[data-tales-panel] .gb-hotbar-slot.is-active{border:${width}px solid transparent;border-image:url("${skin.hotbarSlotActive.picture.url}") ${skin.hotbarSlotActive.slice} fill / ${width}px stretch;box-shadow:none;image-rendering:${imageRendering(skin.hotbarSlotActive.picture)}}`;
  }

  if (skin.spellbookBackground?.url) {
    css += `[data-tales-panel] .gb-spellbook{background:linear-gradient(var(--gb-background),var(--gb-background)),url("${skin.spellbookBackground.url}") center / cover no-repeat;image-rendering:${imageRendering(skin.spellbookBackground)}}`;
  }

  if (skin.inventoryBackground?.url) {
    css += `[data-tales-panel] .gb-inventory:not(:has(.gb-doll-drawn)){background:linear-gradient(var(--gb-background),var(--gb-background)),url("${skin.inventoryBackground.url}") center / cover no-repeat;image-rendering:${imageRendering(skin.inventoryBackground)}}`
      + `[data-tales-panel] .gb-inventory:not(:has(.gb-doll-drawn)) .gb-doll-box{box-shadow:none}`
      + `[data-tales-panel] .gb-inventory > h2{background:linear-gradient(var(--gb-background),var(--gb-background)),url("${skin.inventoryBackground.url}") center / cover no-repeat}`;
  }

  if (skin.journalBackground?.url) {
    css += `[data-tales-panel] .gb-log{background:linear-gradient(var(--gb-background),var(--gb-background)),url("${skin.journalBackground.url}") center / cover no-repeat;image-rendering:${imageRendering(skin.journalBackground)}}`;
  }

  if (skin.button?.picture?.url) {
    const width = skin.button.slice;
    css += `[data-tales-panel] button{border:${width}px solid transparent;box-shadow:none;`
      + `border-image:url("${skin.button.picture.url}") ${skin.button.slice} fill / ${width}px stretch;image-rendering:${imageRendering(skin.button.picture)}}`;
  }

  return css;
}
