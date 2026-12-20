# Lane: Module surface

Use when adding or changing a module-facing definition, command, script
operation/query, hook/event point, or Engine primitive exposed to modules. Does
it serve an outside author with no PR access to Tales, or only the immediate
requester?

Check these four questions at file/line:

1. **No game or genre lock-in:** Does the C# surface name a specific game's
   concept, role, or narrow effect where a reusable game-agnostic primitive
   belongs (for example, a dedicated door animator instead of generic
   `tween_object`, or a single-purpose blast helper instead of composable voxel
   sculpting)?
2. **Complete openings:** Is the capability reachable through every opening
   that fits — authored data, script operation and read query, hook or event
   point where modules should intercept or react, and `tales schema` (with a
   discoverable example)?
3. **Composable with non-RPG modules:** Does it avoid assuming a classic party,
   turn-based grid, or town service when the underlying primitive is general?
4. **Proved beyond one shape:** Is the primitive exercised cleanly (without
   hardcoded fixture vocabulary) and ready for unlike downstream modules to
   compose from bounded TypeScript?

Generality of the module-facing surface is **not** ceremony. Keep internal
implementation simple, direct, and free of defensive fences, while keeping the
authored surface clean and broadly composable.
