# Provenance: fate-condensed ruleset

## Licence and attribution

This module's definition files (every `.json` file except `module.json`) adapt
the rules of Fate Condensed and are released under the Creative Commons
Attribution 3.0 Unported license; the licence's full text is in
`LICENSE-CC-BY-3.0.txt` (also at http://creativecommons.org/licenses/by/3.0/).
The attribution the source requires:

> This work is based on Fate Condensed (found at http://www.faterpg.com/), a
> product of Evil Hat Productions, LLC, developed, authored, and edited by PK
> Sullivan, Lara Turner, Leonard Balsera, Fred Hicks, Richard Bellingham,
> Robert Hanz, Ryan Macklin, and Sophie Lagacé, and licensed for our use under
> the Creative Commons Attribution 3.0 Unported license
> (http://creativecommons.org/licenses/by/3.0/).

Fate™ is a trademark of Evil Hat Productions, LLC. This module uses no Evil Hat
logo, artwork or setting, and is not endorsed by Evil Hat Productions.

The source is the CC BY SRD of Fate Condensed, from the official SRD download
at https://fate-srd.com/official-licensing-fate ("CC-BY SRDs"). Its rules were
adapted into data; no text was copied beyond skill names and short game terms.

## Sources

| Definitions | Source (Fate Condensed) |
| --- | --- |
| `attributes/` (the 19 skills, rated 0 to +8 on the ladder) | Skills, Skill List, The Adjective Ladder |
| `creation/pyramid` (one Great, two Good, three Fair, four Average, the rest Mediocre; three stunts) | Skills, Stunts |
| `advancement/milestones`, `checks/` skill fields | Advancement: a milestone can switch skill ranks or add a stunt; a breakthrough also raises a skill by one step |
| `tracks/` (three stress boxes, one more at Physique or Will Average/Fair, three more at Good/Great) | Stress and Consequences |
| `conditions/mild`, `moderate`, `severe`, `physical_hit`, `mental_hit`, `taken_out` (stress absorbs one shift a box; consequences absorb 2, 4 and 6; a hit that can't be absorbed takes you out) | Taking Harm, Stress, Consequences, Getting Taken Out |
| `checks/` (4dF plus a skill against the defender's 4dF plus a skill; fail, tie, success, success with style at three shifts or more) | Taking Action, Rolling the Dice; Outcomes |
| `actions/` (attack with Fight, Shoot or Provoke; create an advantage) | The Four Actions |
| `characters/` (minor NPCs with a few stress boxes and no consequences; a supporting NPC with consequences) | Running the Game: NPCs |
| `features/` (stunts: +2 to an action with a skill, or an extra stress box) | Stunts |
| `combat/conflict` (three shared zones, adjacent-zone movement, and elective/popcorn turn order) | [Challenges, Conflicts, and Contests](https://fate-srd.com/fate-condensed/challenges-conflicts-and-contests), “Zones” and “Turn Order” |

The NPCs, their names and the stunts are original examples written for this
module in the shape the source describes.

## Simplifications

Fate is a narrative game; a combat module keeps its conflict arithmetic and
leaves out what needs a table to decide:

- Aspects, invokes, compels and fate points are not modelled. Create an
  advantage gives its creator +2 on its attacks for the next exchange (two
  with style), standing in for an aspect with free invokes.
- Turn order uses the default elective ("popcorn") order: after the first
  actor, the current actor chooses who goes next. The headless AI uses the
  declared initiative_score policy to make that choice.
- Conflicts use three shared zones in the combat field; everyone in one zone
  can reach everyone there (distance 0). Fight may move one adjacent zone into
  the target's zone before its attack in the same one-action budget; this is
  the module's data expression of Fate's free movement alongside an action.
  Ties and success with style give no boost. Defending is always with
  Athletics (physical) or Will (mental).
- A hit is absorbed with stress first, then the smallest consequence (or pair)
  that covers the rest. The extra mild consequence at Superb Physique or Will
  is not modelled.
- Milestone advancement is represented by the generic campaign choices: a
  module may permit one skill swap, one skill raise and one new stunt. Aspect
  rewrites, refresh and consequence recovery remain authored narrative
  decisions outside this data format. There is no concession, and
  consequences don't recover on their own.
