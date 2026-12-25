# DOM companion

`src/ui/main.js` exports `mountProductUi`. It renders the
`rusty.tales.session` projection and claims the product's `tales.command`
intent with `tales.command.v1` payloads for its buttons and fields. Keys
reach the product through the Engine's key mappings, not through the DOM. The
product project selects this directory and module for SDK staging; the entry
imports the other modules here by relative path.

## Panel layout

Play and combat share one frame of panels, a CSS grid over the whole window
(`.gb-frame`). The Engine draws the world in the **view** panel, which the
frame leaves clear; its shadow paints the gaps between the other panels.
The UI anchors the view's inside (`.gb-view-surface`) under the name `hero`
with `context.viewport.anchor`, and the Game anchors its camera to the same
name, so the Engine draws the world there through every resize and layout
change without the UI or the Game doing anything. The Game reads the
anchored view's shape from the Engine to frame the combat field. Clicks
on the view reach the Engine canvas; every other panel is marked
`data-rusty-ui-interactive` so it takes its own pointer input.

Each panel has a sizing class that says how it takes space as the window
changes shape:

| Class | Panel | Behaviour |
| --- | --- | --- |
| hero | view (`.gb-view`) | Shares the main column with the log by the log share |
| flow | log (`panels/log.js`) | Under the view: the story journal or battle log, the last action's notes, the waiting menu as clickable numbered choices, and a collapsible `>_` console (`/` shortcut, Up/Down history) active in both exploration and combat |
| count-driven | portraits (`panels/portraits.js`) | Cards sized by the visible page and portrait scale; previous/next controls reach every member, and the panel scrolls independently; in play a card opens that member's sheet, in combat it shows the party's side and who acts |
| fill | map (`panels/map.js`) | A vector SVG minimap of the current area (walls, doors and directional player marker) in play; the clickable enemy list in combat (clicking a legal target selects or attacks it) |
| strip | status (`panels/status.js`), controls (`panels/controls.js`) | Fixed thickness: where the party is and the ≡ Menu; the movement pad and the commands that fit what the party is doing |
| overlay | `panels/overlays.js` | Covers the view: a member's sheet when the player opens one, else the shop, temple or trainer the party is at |

`layout.js` picks one of three arrangements from the window's aspect ratio:
**standard** (the view over the log, then a side column of portraits, map and
controls), **ultrawide** (portraits get their own column) and **tall** (one
column, the map riding on the view's corner). It sets the layout's proportions
(log share, side width, text, control and portrait scales) as CSS variables on
the panel root, so one stylesheet serves every shape.

The proportions are the projection's `layout` (part name to number): the
Game's defaults, then the active skin's `layout`, then the player's own from
the options menu (`SkinLayout` in Core owns the names, ranges and defaults).

The title and party screens are one framed sheet over the whole window, with
a button for the options at the foot.

The open overlay, roster page, scroll position and keyboard focus are
presentation state. The roster shows six cards per page, retains each card's
full party index, and restores its scroll and focus when the projection
updates. Six is a page size; the campaign's rules decide party size. Game
state stays in the projection.

During a live fight the controls identify the active combatant and its
remaining budgets. They render Core's legal action and target choices (plus
unavailable actions with reasons), authored movement paths, End turn, per-member
manual/automatic control and any pending optional decision. Target preference
belongs to automatic policy; manual choices use the legal targets in the
projection. `panels/combatOverlay.js` projects an interactive SVG layer over
`.gb-view-surface` matching `CombatScene`'s camera math: in `tactical` mode a
Move action highlights reachable squares and shows a click-to-preview /
click-to-confirm path with terrain tooltips and click-site error messages on
blocked or out-of-range squares; targeting actions show unit reticles across
all three combat modes (`tactical`, `first_person`, `side_view`) with floating
error text on invalid clicks; and combat events spawn floating colored combat
text over enemy sprites (all modes) and over party portraits (plus party sprites
in `tactical` and `side_view`). The menu can save while a turn or optional
decision waits. A finished fight stays on screen with its outcome until Continue.

In exploration, `panels/controls.js` adapts the movement pad to
`position.view`: turn/step controls for `first_person` dungeons and cardinal
north/east/south/west stepping for `overhead` 2D tilemap areas. `panels/workbench.js`
adds an optional `⚙ Workbench` (`F9`) debug drawer when a local `tales workbench`
server is connected, syncing live state and quick-pinning back to Workbench.

Play together on the title screen hosts or joins a game over the Engine
session service. The host gives a name (also the Engine identity, so the same
name rejoins as the same player) and a relay (`n0` for number 0's test relays,
a relay URL, or empty for the same network only), and gets an invitation shown
as a button that copies it. It also appears on the party screen and in the
game menu. A guest pastes it with their name and joins; the host's game then
shows on their screen. At a hosted table:

- the party screen lists who is at the table and which characters each made;
- portraits carry their owner's initial, a dot for whether they are here and
  a crown for the leader;
- the status line says who the party is waiting for;
- the log has a Chat tab beside it (text only, with an unread count and
  sending or undelivered marks);
- an event menu shows who voted for each choice, with Decide now for the
  leader;
- the movement pad works only for the leader, who can pass the lead from the
  controls; only the host saves.

The title screen's Modules section installs published modules. Paste a
GitHub repository (its page URL or `github:owner/repo`) or a
`module-index.json` URL and Preview: it lists each module the source offers
with its licence and what it requires. Install fetches the module and anything
it requires that isn't already here, showing what it is reading or
downloading with a Cancel button that stays put while the byte count changes.
Check for updates lists newer versions of fetched modules, and each installed
module has Remove. A finished install refreshes the campaign list.

Each campaign on the title screen lists the extensions the player may add
(`extensions`: installed extension modules built on its ruleset that it
doesn't require), each with a checkbox; Open sends the checked IDs with the
`open` action. The party screen names the extensions loaded, and a save
records them, so loading it adds them again.

The party screen asks for what a roll needs from the projection's `creation`
(the default creation's method, attributes, grants and boosts), each class's
first-level `grants`, and every feature's kind and boosts: a select for each
feature a grant takes and, under creation by boosts, for each boost that
offers a choice, in the order Core takes them (race, creation features, class,
creation). Core checks the roll; its notes say what to fix.

When `creation.lifepath` is present, the party projection also carries
`lifepath` with its careers and available skill tables. The party controls
send `lifepath`, `careers`, `terms`, `skillTables` and `benefits` in the same
`roll` command; one selected skill or benefit table can repeat for all rolls
that policy produces, while explicit sequences remain available. Core performs the actual throws and returns each member's
`age`, `lifepath` and `careerTerms`, including roll objects, selected tables,
benefit choices, results and `benefitsLost` for a failed term. The DOM displays
that ledger after the character is rolled and owns none of the career state.

Portraits and icons are media objects the projection carries
(`portraitPicture`, the portrait chooser's `picture`, `iconPicture`: an Engine
UI image `url`, the image's `width` and `height`, and a sheet's `frame` size),
all drawn by one `picture` function in `dom.js`: an image as an `<img>`, a
sheet's frame cropped from it, pixel-sharp, playing the `animation` the
projection names (its frames, fps and loop) on one page-wide ticker that keeps
each picture's clock across re-renders. A picture sized `'fill'` takes its
container's width, so portrait cards scale with the panel. A missing picture
draws nothing; a card without a portrait shows the member's initial. Fight
members on the party's side carry the member's `portraitPicture`. The portrait
chooser offers assets tagged `portrait`.

A member's `tracks` are values (`id`, `name`, `current`, `max`, and `vital`
for a track some combat is fought on); a portrait card's bar shows the vital
track, else the first with a maximum.

Each member in the party and play projections carries the spells it knows and
the ones it could (`spells`, `castable`); the panel shows a checkbox per
castable spell on the party screen and in a member's sheet in play, and sends the whole
checked list as a `spells` action, which Core checks. A member whose class prepares spells also shows
what it memorises and has left today (`memorisable`, `memorised`,
`memorisedChosen`, `prepared`), with + and − per spell that send the whole
list as a `memorise` action: prepared at once while making the party, at the
next rest that prepares spells in play. In play a member's sheet shows its experience; a
card marks a level waiting (`levelReady`) and the sheet has a Level up button that sends the play
command `level <n>`, and a level that needs choices is taken by typing them in
the command box (`level 2 --feature weapon_focus`), the refusal listing what
is open. A dual-classed member whose former class waits (`formerClasses`) gets
a sheet button to call on it or set it aside (`former <n> on|off`).

Keep only browser assets in `src/ui/`. The host admits every staged file by its
content type; documentation belongs under `docs/`.

Keep this lane to DOM presentation, accessibility and semantic actions. Game
state lives in C#; input delivery, projection transport, the canvas and
rendering belong to Engine. Intents are declared in the product project; keep
the C# (`RustyTalesProduct`) and DOM callers aligned when an action or field
changes. Dispose event listeners and subscriptions when the host unmounts the
UI.

## The options menu

Escape, the ≡ Menu and the title's Options open the Engine's own options menu
(`@rusty-engine/options-menu`, `docs/player-options.md` in the Engine). The page
gives it one tab, Adventure (`overlays.js`): save, the stable, the Workbench,
playing together and leaving. Escape closes what the page has open first, and
in mouselook it gives the mouse back.

`PlayerChoices` puts the Game's own options on it: the skin, the panels'
proportions, the diagnostic journal, the movement mode, and on a Modules tab
what the open modules declare in `options`. The Engine keeps what the player
chose, the volumes, the interface size and the keys, and the Game takes a
change into the session at the start of the next update. The commands `skin`,
`layout-config`, `module-option`, `movement-mode`, `verbose-journal`, `volume`,
`ui-scale`, `set-keybind` and `reset-keybinds` change the same choices.

`PlayerControlKeys` declares the keys of play: the standard controls the way of
playing now has, less the campaign's `controls.hide`, with its `show` and
`extra`. The projection's `controls.list` has each with the keys the player
gave it, and the page dispatches a key press, a mouse button in mouselook or a
turn of the wheel by that list (`controlsRegistry.js`), so that nothing in the
page names a key. On a grid map the Game's own key intents move the party until
the player changes those keys (`pageOwns`). `controls.mouseSpeed` and
`mouseInverted` are the player's, over the campaign's own `camera` feel.

The menu has the skin's colours and letters: `look.js` sets the
`--rusty-options-*` properties from the theme variables. The interface size
reaches CSS as `--rusty-ui-scale`, which every panel size is multiplied by on
top of the layout's text and control scales.

The look is one stylesheet (`look.js`) of theme variables (`--gb-background`,
`--gb-text`, `--gb-muted`, `--gb-accent`, `--gb-border`, `--gb-inset`,
`--gb-button`, `--gb-button-text`, and for the log page `--gb-page`,
`--gb-page-text`, `--gb-page-accent`, `--gb-page-link`; a skin sets them as
`page`, `page_text`, `page_accent`, `page_link`) on the
`[data-tales-panel]` root. The projection's `skin` (the player's pick, else
the open campaign's) overrides them and adds its panel tile under every panel
but the view, its frame and button faces as nine-slice `border-image`s and its
title art in place of the heading; the stylesheet is rewritten only when the
skin changes. The Skin select lists the projection's `skins` and sends a
`skin` action (an ID, or null for the campaign's own).
