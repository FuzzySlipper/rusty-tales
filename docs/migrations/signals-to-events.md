# From `emit()` signals to exported events

`emit(name, payload)` and `on("signal:<name>", ...)` are gone. A module that still uses them fails
`tales module validate`: `emit()` is a compile error, and a `signal:` handler is refused with
`script.signal-removed`. Signals had no declaration, so a misspelt name or field did nothing and said nothing.
What a module sends or accepts is now declared in its `module.json`, under `scripts.exports`, and checked.

Which export replaces a signal depends on which of the two modules requires the other.

| The signal went | Use |
| --- | --- |
| from a module to one that requires it (a ruleset telling the campaign) | an exported **event** of the sender |
| from a module to one it requires (a campaign asking the ruleset to change something) | an exported **action** of the receiver |

## A ruleset tells the campaign

Declare the event in the sender's `module.json`:

```json
"scripts": {
  "files": ["scripts/rules.ts"],
  "exports": {
    "events": {
      "portal_opened": {
        "description": "A town portal was cast.",
        "payload": { "record": { "destination": "string", "caster": "string" } }
      }
    }
  }
}
```

```ts
// Before
emit("portal_opened", { destination, caster });                       // my-rules
on("signal:portal_opened", (payload) => { /* String(payload.destination) */ });   // my-campaign

// After
emitEvent("portal_opened", { destination, caster });                  // my-rules
on("my-rules:portal_opened", (event) => { /* event.destination */ });  // my-campaign
```

The payload is typed, so the handler needs no `String(...)` or `Number(...)`. The event goes out after the sending
handler's state and effects are in place, as a signal did. The listener's module must require the sender directly.

## A campaign asks the ruleset

Declare the action in the receiver's `module.json`:

```json
"exports": {
  "actions": {
    "adjust_standing": {
      "description": "Changes the party's reputation and fame.",
      "params": { "rep": "number", "fame": "number" }
    }
  }
}
```

```ts
// Before
emit("adjust_standing", { rep: 5, fame: 10 });                        // my-campaign
on("signal:adjust_standing", (payload, state) => { /* ... */ });       // my-rules

// After
action("my-rules:adjust_standing", { rep: 5, fame: 10 });             // my-campaign
exportAction("adjust_standing", (args, state) => { /* ... */ });       // my-rules
```

An action is queued and runs when the calling handler returns. Returning a text from it refuses it with that reason.

`tales schema scripts` describes both, and the field types a payload or a parameter may have.
