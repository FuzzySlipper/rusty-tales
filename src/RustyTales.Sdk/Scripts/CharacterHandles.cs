using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Scripts;

/// <summary>
/// The character calls of one script call. A handle holds a character's ID and nothing else: each
/// field is a getter that looks the character up again and converts that field alone, so holding a
/// handle costs nothing and one read doesn't depend on how many characters there are.
/// </summary>
internal sealed class CharacterHandles
{
    private readonly Engine _engine;
    private DomainContext? _context;
    private DomainContext? _effectContext;
    private readonly ModuleScriptsLoaded _module;
    private readonly DomainRegistry _registry;
    private readonly ICharacterDirectory _directory;
    private List<Func<DomainContext, bool>>? _effects;
    private Action? _onExternalRead;
    private readonly Dictionary<string, JsObject> _handles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsObject> _viewShapes = new(StringComparer.Ordinal);
    private JsObject? _handleShape;

    private CharacterHandles(
        Engine engine,
        DomainContext? context,
        DomainContext? effectContext,
        ModuleScriptsLoaded module,
        DomainRegistry registry,
        ICharacterDirectory directory,
        List<Func<DomainContext, bool>>? effects,
        Action? onExternalRead)
    {
        _engine = engine;
        _context = context;
        _effectContext = effectContext;
        _module = module;
        _registry = registry;
        _directory = directory;
        _effects = effects;
        _onExternalRead = onExternalRead;
    }

    internal void Bind(DomainContext context, DomainContext effectContext, List<Func<DomainContext, bool>> effects, Action? onExternalRead)
    {
        _context = context;
        _effectContext = effectContext;
        _effects = effects;
        _onExternalRead = onExternalRead;
        _handles.Clear();
    }

    internal void Clear()
    {
        _context = null;
        _effectContext = null;
        _effects = null;
        _onExternalRead = null;
        _handles.Clear();
    }

    private DomainContext ActiveContext => _context!;

    private List<Func<DomainContext, bool>> ActiveEffects => _effects!;

    private IReadOnlyList<ScriptStateField> DeclaredData => _module.Declared.CharacterDataOrEmpty;

    private ModuleScriptState ModuleState => ActiveContext.State.Get(ScriptsSection.Instance).Of(_module.Id);

    public static CharacterHandles? Install(
        ScriptHostInstaller host,
        DomainContext? context,
        DomainContext? effectContext,
        ModuleScriptsLoaded? module,
        DomainRegistry registry,
        List<Func<DomainContext, bool>>? effects,
        Action? onExternalRead,
        bool pooled = false)
    {
        if (registry.Characters is not ICharacterDirectory directory)
        {
            return null;
        }

        CharacterHandles? instance = (pooled && module is not null) || (context is not null && effectContext is not null && module is not null && effects is not null)
            ? new CharacterHandles(host.Engine, context, effectContext, module, registry, directory, effects, onExternalRead)
            : null;
        InstallTagged(host, instance);
        return instance;
    }

    private static void InstallTagged(ScriptHostInstaller host, CharacterHandles? self)
    {
        host.Install("character", 1, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return self.Handle(ScriptSet.Text(args, 0, "character's ID"));
        });
        host.Install("character_exists", 1, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return self._directory.Exists(self.ActiveContext, ScriptSet.Text(args, 0, "character_exists's ID")) ? JsBoolean.True : JsBoolean.False;
        });
        host.Install("characters", 0, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return self.Handles(self.Matching(ScriptSet.Arg(args, 0)));
        });
        host.Install("party", 0, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            string? id = ScriptSet.Arg(args, 0).IsUndefined() ? null : ScriptSet.Text(args, 0, "party's ID");
            return self.Party(self._directory.Party(self.ActiveContext, id)
                ?? throw new ScriptValueException($"party(\"{id}\"): no party has that ID; it was never made, or has ended. party_exists(id) checks first"));
        });
        host.Install("party_exists", 1, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return self._directory.Party(self.ActiveContext, ScriptSet.Text(args, 0, "party_exists's ID")) is null ? JsBoolean.False : JsBoolean.True;
        });
        host.Install("parties", 0, ScriptFuncKind.Read, _ =>
        {
            self!._onExternalRead?.Invoke();
            JsArray list = new(self._engine, self._directory.PartyIds(self.ActiveContext).Select(id => (JsValue)self.Party(self._directory.Party(self.ActiveContext, id)!)).ToArray());
            ScriptSet.Freeze(self._engine, list);
            return list;
        });
        host.Install("party_id", 1, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return new JsString(self._directory.KeyedPartyId(
                self.ActiveContext,
                self._module.Id,
                ScriptSet.Text(args, 0, "party_id's key"),
                ScriptSet.Arg(args, 1).IsUndefined() ? null : ScriptSet.Text(args, 1, "party_id's definition")));
        });
        host.Install("character_id", 2, ScriptFuncKind.Read, args =>
        {
            self!._onExternalRead?.Invoke();
            return new JsString(self._directory.KeyedId(
                self.ActiveContext,
                self._module.Id,
                ScriptSet.Text(args, 0, "character_id's definition"),
                ScriptSet.Text(args, 1, "character_id's key")));
        });
        host.Install("set_character_data", 2, ScriptFuncKind.WorldEffect, args =>
        {
            string id = ScriptSet.Text(args, 0, "set_character_data's character ID");
            ScriptStateField declared = self!.Declared(ScriptSet.Text(args, 1, "set_character_data's name"), "set_character_data");
            JsValue given = ScriptSet.Arg(args, 2);
            JsonElement value = given.IsUndefined()
                ? declared.Default
                : ScriptSchema.FromScript(given, declared.Type, $"set_character_data(\"{id}\", \"{declared.Name}\") value");
            self.ActiveEffects.Add(active => self.SetData(active, id, declared.Name, value));
            return JsValue.Undefined;
        });
        host.Install("remove_character_data", 2, ScriptFuncKind.WorldEffect, args =>
        {
            string id = ScriptSet.Text(args, 0, "remove_character_data's character ID");
            ScriptStateField declared = self!.Declared(ScriptSet.Text(args, 1, "remove_character_data's name"), "remove_character_data");
            self.ActiveEffects.Add(active =>
            {
                if (!active.State.Get(ScriptsSection.Instance).Of(self._module.Id).RemoveCharacterData(declared.Name, id))
                {
                    return false;
                }

                active.Emit(new ScriptCharacterDataFact(self._module.Id, id, declared.Name, null));
                return true;
            });
            return JsValue.Undefined;
        });
    }

    private JsObject Party(PartyMembership party)
    {
        JsObject result = new(_engine);
        result.Set("id", party.Id);
        result.Set("members", Handles(party.Members));
        result.Set("leader", party.Leader is string leader ? Handle(leader) : JsValue.Null);
        if (party.Id.Length > 0)
        {
            foreach (CharacterField field in _directory.PartyFields)
            {
                result.Set(field.Shape.Name, ScriptSet.ToScript(_engine, field.Read(ActiveContext, party.Id)));
            }
        }

        ScriptSet.Freeze(_engine, result);
        return result;
    }

    private bool SetData(DomainContext active, string id, string name, JsonElement value)
    {
        if (!_directory.Exists(active, id))
        {
            active.Emit(new ScriptRefusedFact(_module.Id, $"set_character_data {name}", $"no character has the ID '{id}'."));
            return false;
        }

        active.State.Get(ScriptsSection.Instance).Of(_module.Id).SetCharacterData(name, id, value);
        active.Emit(new ScriptCharacterDataFact(_module.Id, id, name, value));
        return true;
    }

    private ScriptStateField Declared(string name, string call) => DeclaredData.FirstOrDefault(entry => entry.Name == name)
        ?? throw new ScriptValueException(DeclaredData.Count == 0
            ? $"{call}: {_module.Id} declares no character data, so \"{name}\" isn't one; declare it in module.json under scripts.character_data"
            : $"{call}: {_module.Id} declares no character data \"{name}\"; it declares {ScriptSet.Names(DeclaredData.Select(entry => entry.Name))}");

    internal JsArray Handles(IEnumerable<string> ids)
    {
        JsArray list = new(_engine, ids.Select(id => (JsValue)Handle(id)).ToArray());
        ScriptSet.Freeze(_engine, list);
        return list;
    }

    /// <summary>The IDs <c>characters(filter)</c> asks for, in ID order.</summary>
    private IEnumerable<string> Matching(JsValue filter)
    {
        if (filter.IsUndefined())
        {
            return _directory.Ids(ActiveContext);
        }

        if (!filter.IsObject() || filter.IsArray() || filter.IsCallable())
        {
            throw new ScriptValueException("characters(filter) takes an object { area?, with?, data? }");
        }

        ObjectInstance options = filter.AsObject();
        string? area = null;
        List<CharacterView> with = [];
        string? data = null;
        foreach (JsValue key in options.GetOwnPropertyKeys(Types.String))
        {
            JsValue value = options.Get(key);
            if (value.IsUndefined())
            {
                continue;
            }

            switch (key.AsString())
            {
                case "area" when value.IsString():
                    area = _directory.AreaNamed(ActiveContext, value.AsString());
                    break;
                case "with" when value.IsArray():
                    foreach (JsValue entry in value.AsArray())
                    {
                        with.Add(ViewNamed(entry, "characters({ with })"));
                    }

                    break;
                case "data" when value.IsString():
                    data = Declared(value.AsString(), "characters({ data })").Name;
                    break;
                case "area" or "with" or "data":
                    throw new ScriptValueException($"characters({{ {key.AsString()} }}) must be {(key.AsString() == "with" ? "a list of capability names" : "a string")}, but the script gave {value}");
                default:
                    throw new ScriptValueException($"characters(filter) has no option '{key.AsString()}'; its options are area, with, data");
            }
        }

        // An area and the data index each name who they have, so nobody else is looked at.
        IEnumerable<string>? here = area is null ? null : _directory.IdsIn(ActiveContext, area);
        if (data is not null)
        {
            HashSet<string>? local = here?.ToHashSet(StringComparer.Ordinal);
            here = ModuleState.WithCharacterData(data).Where(id => local?.Contains(id) ?? _directory.Exists(ActiveContext, id));
        }

        return (here ?? _directory.Ids(ActiveContext)).Where(id => with.All(view => view.Has(ActiveContext, id)));
    }

    private CharacterView ViewNamed(JsValue name, string call)
    {
        string? id = name.IsString() ? name.AsString() : null;
        return _registry.CharacterViews.FirstOrDefault(view => view.Id == id)
            ?? throw new ScriptValueException($"{call} names no capability '{name}'; capabilities: {ScriptSet.Names(_registry.CharacterViews.Select(view => view.Id))}");
    }

    /// <summary>The handle of <paramref name="id"/>, the same object each time within one call, so handles compare with <c>===</c>.</summary>
    internal JsObject Handle(string id)
    {
        if (!_handles.TryGetValue(id, out JsObject? handle))
        {
            handle = WithId(id, _handleShape ??= HandleShape());
            _handles[id] = handle;
        }

        return handle;
    }

    /// <summary>The handle of <paramref name="id"/> when a character with that ID exists, or <c>null</c> otherwise.</summary>
    internal JsValue HandleOrNull(string? id) =>
        !string.IsNullOrEmpty(id) && _directory.Exists(ActiveContext, id) ? Handle(id) : JsValue.Null;

    private JsObject WithId(string id, JsObject shape)
    {
        JsObject result = new(_engine) { Prototype = shape };
        result.Set("id", id);
        ScriptSet.Freeze(_engine, result);
        return result;
    }

    private JsObject HandleShape()
    {
        JsObject shape = new(_engine);
        foreach (CharacterField field in _directory.Fields)
        {
            Getter(shape, field.Shape.Name, id => ScriptSet.ToScript(_engine, field.Read(ActiveContext, id)));
        }

        foreach (CharacterView view in _registry.CharacterViews)
        {
            Getter(shape, view.Id, id => WithId(id, ViewShape(view)));
        }

        Method(shape, "has", (id, args) => ViewNamed(ScriptSet.Arg(args, 0), "has()").Has(ActiveContext, id) ? JsBoolean.True : JsBoolean.False);
        Method(shape, "data", (id, args) =>
        {
            ScriptStateField declared = Declared(ScriptSet.Text(args, 0, "data's name"), "data");
            return ModuleState.CharacterData(declared.Name, id) is JsonElement value ? ScriptSchema.ToScript(_engine, value) : JsValue.Null;
        });
        ScriptSet.Freeze(_engine, shape);
        return shape;
    }

    private JsObject ViewShape(CharacterView view)
    {
        if (_viewShapes.TryGetValue(view.Id, out JsObject? shape))
        {
            return shape;
        }

        shape = new JsObject(_engine);
        foreach (CharacterField field in view.Fields)
        {
            Getter(shape, field.Shape.Name, id => view.Has(ActiveContext, id)
                ? ScriptSet.ToScript(_engine, field.Read(ActiveContext, id))
                : throw new ScriptValueException($"character(\"{id}\").{view.Id}.{field.Shape.Name}: this character has no {view.Id}; check has(\"{view.Id}\") first"));
        }

        ScriptSet.Freeze(_engine, shape);
        _viewShapes[view.Id] = shape;
        return shape;
    }

    private void Getter(JsObject shape, string name, Func<string, JsValue> read)
    {
        ClrFunction get = new(_engine, name, (self, _) => read(Existing(self, name)), 0);
        shape.FastSetProperty(name, new GetSetPropertyDescriptor(get, JsValue.Undefined, enumerable: true, configurable: false));
    }

    private void Method(JsObject shape, string name, Func<string, JsValue[], JsValue> body)
    {
        shape.Set(name, new ClrFunction(_engine, name, (self, args) => body(Existing(self, name + "()"), args), 1));
    }

    /// <summary>The ID a handle holds, once it is known that the character is still there.</summary>
    private string Existing(JsValue self, string member)
    {
        JsValue held = self.IsObject() ? self.AsObject().Get("id") : JsValue.Undefined;
        if (!held.IsString())
        {
            throw new ScriptValueException($"{member} is read from a character handle, like character(id).{member}");
        }

        string id = held.AsString();
        return _directory.Exists(ActiveContext, id)
            ? id
            : throw new ScriptValueException($"character(\"{id}\").{member}: no character has the ID '{id}'; it was never created or has been removed. character_exists(id) checks first");
    }
}
