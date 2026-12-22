using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;

namespace RustyTales.Tests;

public sealed class AudioSoundscapesTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void AudioSchemaValidatesSoundBanksSoundCuesAndSpatialEmitters()
    {
        using TempModules scratch = new();
        byte[] wav = TinyWav();

        scratch.Module("audio-rules", "ruleset");
        scratch.Write("audio-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "Hit points", "max": "10", "min": "0" },
              { "type": "action", "id": "slash", "name": "Slash", "target": "enemy", "cost": { "action": 1 }, "always": [ { "op": "damage", "amount": "2", "damage_type": "slashing" } ] },
              { "type": "condition", "id": "burned", "name": "Burned", "modifiers": [] },
              { "type": "sound_bank", "id": "illegal_bank", "clips": [] },
              { "type": "sound_cue", "id": "illegal_cue", "defaults": true }
            ]
            """);

        string artPath = scratch.Module("audio-art", "assets");
        scratch.Write("audio-art/audio.json", """
            [
              { "type": "asset", "id": "clip_a", "media": "audio", "file": "sounds/a.wav" },
              { "type": "asset", "id": "clip_b", "media": "audio", "file": "sounds/b.wav" },
              { "type": "sound_bank", "id": "good_bank", "clips": ["clip_a", "clip_b"], "volume": [0.8, 1.0], "pitch": [0.9, 1.1], "cooldown_ms": 40 },
              { "type": "sound_bank", "id": "bad_nested", "clips": ["good_bank"], "volume": [1.5, 0.5], "pitch": [0.1, 5.0], "cooldown_ms": -5 }
            ]
            """);
        File.WriteAllBytes(Path.Combine(artPath, "sounds", "a.wav").EnsureDir(), wav);
        File.WriteAllBytes(Path.Combine(artPath, "sounds", "b.wav").EnsureDir(), wav);

        string campPath = scratch.Module("audio-camp", "campaign", requires: $"{TempModules.Require("audio-rules", "*")}, {TempModules.Require("audio-art", "*")}");
        scratch.Write("audio-camp/camp.json", """
            [
              { "type": "sound_cue", "id": "cue_no_subject", "hit": "audio-art:good_bank" },
              { "type": "sound_cue", "id": "cue_two_subjects", "action": "audio-rules:slash", "condition": "audio-rules:burned", "hit": "audio-art:clip_a" },
              { "type": "sound_cue", "id": "cue_empty", "action": "audio-rules:slash" },
              { "type": "sound_cue", "id": "cue_ok_1", "damage_type": "fire", "impact": "audio-art:good_bank" },
              { "type": "sound_cue", "id": "cue_dup", "damage_type": "FIRE", "impact": "audio-art:clip_b" },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "atmosphere": {
                  "ambient": { "sound": "audio-art:clip_a", "volume": 3.0, "pitch": 0.1 }
                },
                "map": ["+--+", "|  |", "+--+"],
                "cells": [
                  { "at": [0, 0], "sounds": [ { "sound": "audio-art:good_bank", "range": 0 } ] }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 4 } }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campPath, [scratch.Root]);
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_bank.module");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_cue.module");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_bank.clips" && d.Message.Contains("not another sound_bank", StringComparison.Ordinal));
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_bank.volume");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_bank.pitch");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_bank.cooldown");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_cue.subject");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_cue.empty");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "sound_cue.duplicate");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "area.audio" && d.JsonPath!.EndsWith(".atmosphere.ambient.volume", StringComparison.Ordinal));
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "area.audio" && d.JsonPath!.EndsWith(".atmosphere.ambient.pitch", StringComparison.Ordinal));
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "area.audio" && d.JsonPath!.EndsWith(".cells[0].sounds[0].range", StringComparison.Ordinal));

        // Schema discoverability
        Assert.NotNull(DefinitionTypes.Find("sound_bank"));
        Assert.NotNull(DefinitionTypes.Find("sound_cue"));
        Assert.Contains("sound_bank", Media.FindSlot("sound")!.Accepts, StringComparison.Ordinal);
    }

    [Fact]
    public void UltimaValeValidatesAndExportsSoundBanksInModuleGraph()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        ModuleSet set = ModuleLoader.Load(Path.Combine(modulesRoot, "ultima-vale"), [modulesRoot]);
        Assert.Empty(set.Diagnostics);
        Assert.NotNull(set.Rules);

        Assert.NotNull(set.Rules!.DefaultSoundCue);
        Assert.NotEmpty(set.Rules.ActionSoundCues);

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.NotNull(graph.SoundBanks);
        Assert.Contains(graph.SoundBanks!, b => b.Id == "placeholder-art:weapon_swing" && b.Clips.Count == 2 && b.UsedBy.Count > 0);
        Assert.Contains(graph.SoundBanks!, b => b.Id == "placeholder-art:weapon_hit" && b.Clips.Count == 2);
        Assert.Contains(graph.SoundBanks!, b => b.Id == "placeholder-art:footsteps" && b.Clips.Count == 2);
    }

    [Fact]
    public void GameAudioRealizesFourBusesAmbientBedsSpatialEmittersSoundBanksAndUiCues()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> moduleIds = ["classic", "placeholder-art", "ultima-vale"];
        List<string> containers = moduleIds
            .Select(id => PackModule(Path.Combine(modulesRoot, id), Path.Combine(scratch.Root, $"{id}.rpak")))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using GameAudio audio = new(engine, library);

            // Start Ultima Vale (starts in oakvale [4,5] facing east).
            CampaignChoice vale = Assert.Single(session.Campaigns, c => c.Id == "ultima-vale");
            StartVale(session, engine, vale.Bundle);
            Assert.Equal(Screen.Play, session.Screen);

            // Set all 4 buses and verify persistence & projection.
            session.SetVolume("music", 0.30f);
            session.SetVolume("sound", 0.70f);
            session.SetVolume("ambient", 0.55f);
            session.SetVolume("ui", 0.80f);
            PlayerSettings.Save(engine, session);

            GameSession reloaded = new(library);
            reloaded.Refresh();
            PlayerSettings.Load(engine, reloaded);
            Assert.Equal(0.30f, reloaded.MusicVolume, 3);
            Assert.Equal(0.70f, reloaded.SoundVolume, 3);
            Assert.Equal(0.55f, reloaded.AmbientVolume, 3);
            Assert.Equal(0.80f, reloaded.UiVolume, 3);

            JsonObject projected = SessionProjection.Build(session);
            Assert.Equal(0.55f, projected["volumes"]!["ambient"]!.GetValue<float>(), 3);
            Assert.Equal(0.80f, projected["volumes"]!["ui"]!.GetValue<float>(), 3);

            audio.Update(session);
            Assert.Equal(0.30f, engine.Audio.ReadBus(new AudioBusReadRequest(AudioBus.Music)).Volume, 3);
            Assert.Equal(0.70f, engine.Audio.ReadBus(new AudioBusReadRequest(AudioBus.Sfx)).Volume, 3);
            Assert.Equal(0.55f, engine.Audio.ReadBus(new AudioBusReadRequest(AudioBus.Ambient)).Volume, 3);
            Assert.Equal(0.80f, engine.Audio.ReadBus(new AudioBusReadRequest(AudioBus.Ui)).Volume, 3);

            // Oakvale has 1 looping ambient bed (amb_village) + 1 spatial 3D emitter (brook_flow at [8,5]).
            AudioResult oakvaleAudio = engine.Audio.Read();
            Assert.Empty(oakvaleAudio.Diagnostics.ToArray());
            Assert.Equal(2u, oakvaleAudio.ActiveVoices);

            // Stepping triggers footsteps sound_bank; opening overlay + clicking triggers skin UI cues on Ui bus.
            session.Execute(engine, "east");
            session.PickSkin("placeholder-art:stone");
            session.SetOverlayOpen(true);
            session.QueueUiSound("click");
            audio.Update(session);

            AudioResult afterStepAndUi = engine.Audio.Read();
            Assert.Empty(afterStepAndUi.Diagnostics.ToArray());
            Assert.True(afterStepAndUi.EmittedSignals >= 3ul, $"Expected footsteps + menu_open + click signals, got {afterStepAndUi.EmittedSignals}.");

            // Stepping onto bridge ambush [8,5] enters combat and triggers combat SFX cues without perturbing Core RNG.
            // She is alone against three, so give her the health to last until her turn whatever they roll.
            session.SetOverlayOpen(false);
            TrackValue health = session.Runner!.State.Party[0].Tracks.Values.First();
            (health.Max, health.Current) = (500, 500);
            session.Execute(engine, "east");
            session.Execute(engine, "east");
            session.Execute(engine, "east");
            audio.Update(session);
            Assert.Equal(Screen.Combat, session.Screen);
            ulong beforeCombatTurn = engine.Audio.Read().EmittedSignals;
            Run(session, engine, """{ "action": "combat-mode", "mode": "automatic" }""");
            audio.Update(session);
            Assert.Empty(engine.Audio.Read().Diagnostics.ToArray());
            Assert.True(engine.Audio.Read().EmittedSignals > beforeCombatTurn, "Expected combat round to emit combat SFX cues.");

            // Warp to barrow to verify ambient transition + prop spatial 3D emitter (fire_crackle on bones prop).
            session.Quit();
            audio.Update(session);
            Assert.Equal(0u, engine.Audio.Read().ActiveVoices);

            StartVale(session, engine, vale.Bundle);
            Definition barrow = session.Set!.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "barrow");
            Assert.True(session.Teleport(barrow, 1, 1, Facing.East));
            audio.Update(session);
            AudioResult barrowAudio = engine.Audio.Read();
            Assert.Empty(barrowAudio.Diagnostics.ToArray());
            Assert.Equal(2u, barrowAudio.ActiveVoices);

            session.Quit();
            audio.Update(session);
            Assert.Equal(0u, engine.Audio.Read().ActiveVoices);
        });
    }

    private static void StartVale(GameSession session, IEngineContext engine, string bundle)
    {
        Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "1" }));
        for (int attempt = 0; attempt < 50 && session.Party.Count == 0; attempt++)
        {
            Run(session, engine, """{ "action": "roll", "name": "Ada", "race": "classic:human", "class": "classic:fighter" }""");
        }

        Run(session, engine, """{ "action": "begin" }""");
    }

    private static void Run(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }

    private static string PackModule(string sourceDir, string outputPath)
    {
        string? error = ContentPacker.Pack(sourceDir, outputPath);
        Assert.Null(error);
        return outputPath;
    }

    private static byte[] TinyWav()
    {
        using MemoryStream ms = new();
        using BinaryWriter bw = new(ms);
        const int sampleCount = 256;
        const int dataBytes = sampleCount * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(22050);
        bw.Write(22050 * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < sampleCount; i++)
        {
            bw.Write((short)0);
        }

        return ms.ToArray();
    }
}

file static class PathExtensions
{
    public static string EnsureDir(this string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
