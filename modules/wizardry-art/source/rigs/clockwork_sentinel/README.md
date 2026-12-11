# clockwork_sentinel

`models/clockwork_sentinel.glb` is an original rigged brass automaton for the
`rigged_glb` figure kind. Nothing went into it but numbers in
[`make_rig.py`](make_rig.py): every part is a box rigidly skinned to one joint
of a 17-joint humanoid skeleton, with three materials (brass, dark iron and a
glowing core) and nine clips: `idle`, `walk`, `attack`, `hit` and `die`, and
`windup`, `commit`, `effect` and `recovery`, the attack's swing cut into a timed
action's phases (the Game stretches each over its phase in a real-time area).

Regenerate it from the module directory (Python 3, standard library only):

```bash
python3 source/rigs/clockwork_sentinel/make_rig.py models/clockwork_sentinel.glb
```

The script writes the same bytes every run. The asset definition is in
`models.json`; its `figure.clips` and `figure.sockets` name the glTF animations
and joints the script writes, and `tales module validate modules/wizardry-art`
checks them against the file.

To see it in the Game, start Wizardry Delve and give a party member the model
from the `>_` console: `tales.look 1 wizardry-art:clockwork_sentinel`. Roland's
broadsword then rides the `hand_r` socket in the paperdoll and in combat.
