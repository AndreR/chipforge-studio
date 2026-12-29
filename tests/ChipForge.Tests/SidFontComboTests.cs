using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class SidFontComboTests
{
    [Fact]
    public void ComboLayers_SerializationRoundtrip_AndBuildComboProgramKey()
    {
        Assert.Equal("0+48+48", SidFontEntry.BuildComboProgramKey([48, 0, 48]));
        Assert.Equal("0+0", SidFontEntry.BuildComboProgramKey([0, 0]));
        Assert.Equal("0+48", SidFontEntry.BuildComboProgramKey([48, 0]));
        Assert.Equal("12", SidFontEntry.BuildComboProgramKey([12]));
        Assert.Equal("", SidFontEntry.BuildComboProgramKey([]));

        var comboEntry = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings",
            Category = SidFontCategories.Combo,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.7f, Transpose = 12 },
            ],
        };

        string json = JsonSerializer.Serialize(comboEntry, SidFontJson.Options);
        Assert.Contains("\"combo_layers\"", json);

        var roundtrip = JsonSerializer.Deserialize<SidFontEntry>(json, SidFontJson.Options);
        Assert.NotNull(roundtrip);
        Assert.NotNull(roundtrip!.ComboLayers);
        Assert.Equal(2, roundtrip.ComboLayers!.Count);
        Assert.Equal(0, roundtrip.ComboLayers[0].Program);
        Assert.Equal(1.0f, roundtrip.ComboLayers[0].Gain);
        Assert.Equal(48, roundtrip.ComboLayers[1].Program);
        Assert.Equal(0.7f, roundtrip.ComboLayers[1].Gain, 3);
        Assert.Equal(12, roundtrip.ComboLayers[1].Transpose);

        var singleEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = SidFontCategories.ForGmProgram(0),
            GmProgram = 0,
        };
        string singleJson = JsonSerializer.Serialize(singleEntry, SidFontJson.Options);
        Assert.DoesNotContain("combo_layers", singleJson);
    }

    [Fact]
    public void SidFontStack_ResolveComboPrograms_MatchesOrderIndependentAndRespectsMultispeed()
    {
        var combo1x = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings 1x",
            Category = SidFontCategories.Combo,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.7f, Transpose = 0 },
            ],
        };

        var combo2x = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings 2x",
            Category = SidFontCategories.Combo,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.8f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
            ],
        };

        var pack1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "p1x", Name = "P1x", Multispeed = 1 },
            Bank = new SidFontBank { Entries = [combo1x] },
        };
        var pack2x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "p2x", Name = "P2x", Multispeed = 2 },
            Bank = new SidFontBank { Entries = [combo2x] },
        };

        var stack = new SidFontStack([pack1x, pack2x]);

        Assert.Equal("Piano + Strings 1x", stack.ResolveComboPrograms([48, 0], targetMultispeed: 1)?.Name);
        Assert.Equal("Piano + Strings 2x", stack.ResolveComboPrograms([48, 0], targetMultispeed: 2)?.Name);
        Assert.Null(stack.ResolveComboPrograms([0]));
        Assert.Null(stack.ResolveComboPrograms([0, 0]));
        Assert.Null(stack.ResolveComboPrograms([0, 49]));
    }

    [Fact]
    public void SidFontStack_ResolveComboPrograms_SameProgramAndUserLocked()
    {
        var sameProgCombo = new SidFontEntry
        {
            Id = "combo:gm_0+0",
            Name = "Dual Detuned Piano",
            Category = SidFontCategories.Combo,
            UserLocked = true,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 0.8f, Transpose = 12 },
            ],
        };
        var singleGm0 = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = SidFontCategories.ForGmProgram(0),
            GmProgram = 0,
        };
        var basePack = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "base", Name = "Base", Multispeed = 1 },
            Bank = new SidFontBank { Entries = [singleGm0, sameProgCombo] },
        };
        var overlayUnlock = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "ov", Name = "Overlay", Multispeed = 1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    sameProgCombo with { Name = "Unlocked Override", UserLocked = false },
                ],
            },
        };

        var stack = new SidFontStack([basePack, overlayUnlock], respectUserLock: true);
        Assert.Equal("Dual Detuned Piano", stack.ResolveComboPrograms([0, 0])?.Name);
        Assert.Null(stack.ResolveComboPrograms([0]));
    }

    [Fact]
    public void SidFontArchive_ZipRoundtrip_AndLegacyJsonDeserialization()
    {
        const string legacyJson = """
        {
          "id": "gm:000",
          "name": "Acoustic Grand Piano",
          "category": "Piano",
          "gm_program": 0,
          "cells": []
        }
        """;
        var legacy = JsonSerializer.Deserialize<SidFontEntry>(legacyJson, SidFontJson.Options);
        Assert.NotNull(legacy);
        Assert.Null(legacy!.ComboLayers);
        Assert.Equal(0, legacy.GmProgram);

        var comboEntry = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings",
            Category = SidFontCategories.Combo,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.7f, Transpose = 12 },
            ],
        };
        var file = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "combo-pack", Name = "ComboPack", Multispeed = 1 },
            Bank = new SidFontBank { Entries = [legacy, comboEntry] },
        };

        string path = Path.Combine(Path.GetTempPath(), $"chipforge_combo_{Guid.NewGuid():N}.sidfont");
        try
        {
            SidFontArchive.Save(path, file);
            SidFontFile loaded = SidFontArchive.Load(path);
            Assert.Equal(2, loaded.Bank.Entries.Count);
            var loadedCombo = loaded.Bank.Entries.Single(e => e.Id == "combo:gm_0+48");
            Assert.NotNull(loadedCombo.ComboLayers);
            Assert.Equal(2, loadedCombo.ComboLayers!.Count);
            Assert.Equal(48, loadedCombo.ComboLayers[1].Program);
            Assert.Equal(12, loadedCombo.ComboLayers[1].Transpose);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static unsafe SidFontLayer MakeTestSidLayer(byte ad = 0x1A, byte sr = 0x48, byte wf = 0x41)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            FirstWave = wf,
            WtLen = 1,
        };
        g.WtWave[0] = wf;
        var f = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x60,
            FiltRes = 4,
            FiltVoiceMask = 0x01,
        };
        return SidFontLayer.FromNative(in g, in f, "8580");
    }

    [Fact]
    public void SidFontAutotuneHook_ResolvesComboPrograms_InChannelAllocator()
    {
        var comboLayer = MakeTestSidLayer(ad: 0x1A);
        var singleLayer = MakeTestSidLayer(ad: 0x55);
        var comboEntry = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings",
            Category = SidFontCategories.Combo,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.7f, Transpose = 0 },
            ],
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = "Filtered1v",
                            Voices = 1,
                            Chips = ["8580"],
                            Loss = 0.12f,
                            Layers = [comboLayer],
                        },
                    ],
                },
            ],
        };
        var singleGm0 = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Single Piano",
            Category = SidFontCategories.ForGmProgram(0),
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = "Filtered1v",
                            Voices = 1,
                            Chips = ["8580"],
                            Loss = 0.10f,
                            Layers = [singleLayer],
                        },
                    ],
                },
            ],
        };

        var stack = new SidFontStack([new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "test", Name = "Test", Multispeed = 1 },
            Bank = new SidFontBank { Entries = [singleGm0, comboEntry] },
        }]);
        var hook = new SidFontAutotuneHook(stack);
        var events = new List<QuantizedEvent>
        {
            new()
            {
                Id = 0, R0 = 0, R1 = 10, Pitch = 60, Vel = 96, Dyn = 0.80,
                Prog = 0, Progs = [0, 48], Trk = 0,
            },
        };

        var res = ChannelAllocator.AllocateChannels(
            events, totalRows: 16, autotune: true, secPerRow: 0.08,
            sidModel: "8580", numSids: 1, autotuneHook: hook, layering: true);

        Assert.Contains(res.Instruments, i => i.Ad == 0x1A && i.IsAutotunedMelodic);
        Assert.DoesNotContain(res.Instruments, i => i.Ad == 0x55);
    }

    [Fact]
    public void FinalizeEntryAliasesCore_HandlesComboEntries_AndCrossEvalMatrix()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");

        var layer = MakeTestSidLayer(ad: 0x1A);
        var comboEntry = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano + Strings",
            Category = SidFontCategories.Combo,
            GmProgram = null,
            ComboLayers =
            [
                new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
                new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.7f, Transpose = 0 },
            ],
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = "Filtered1v",
                            Voices = 1,
                            Chips = ["8580"],
                            Loss = 0.25f,
                            Layers = [layer],
                        },
                    ],
                },
            ],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/sustained/mid/retrigger"] = new SidFontCellAlias
                {
                    Target = "mid/long/mid/retrigger",
                    Reason = "percussive_decay",
                },
            },
        };

        var updated = SidFontBuilderService.FinalizeEntryAliasesCore(
            comboEntry,
            sf2Path: "",
            sampleRate: 22050u,
            is6581: false,
            multispeed: 1,
            ensureCompanionLegato: true,
            forceReevalAliases: false,
            useExtendedEval: true);

        Assert.NotNull(updated);
        Assert.NotNull(updated!.Aliases);
        Assert.True(updated.Aliases!.ContainsKey("mid/sustained/mid/retrigger"));
        Assert.True(updated.Aliases.ContainsKey("mid/sustained/mid/legato"));
        Assert.True(updated.Aliases["mid/sustained/mid/retrigger"].EvalLoss.HasValue);
        Assert.NotNull(updated.Cells[0].Tiers[0].CrossEvalMatrix);
        Assert.True(updated.Cells[0].Tiers[0].CrossEvalMatrix!.Count >= 27);
    }

    [Fact]
    public void RenderSf2ComboReferenceMono_Fallback_ProducesAudibleFiniteAudio()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");

        var layers = new List<SidFontComboLayer>
        {
            new() { Bank = 0, Program = 0, Gain = 1.0f, Transpose = 0 },
            new() { Bank = 0, Program = 48, Gain = 0.75f, Transpose = 12 },
        };

        float[] pcm = SidFontRenderer.RenderSf2ComboReferenceMono(
            "",
            layers,
            midiPitch: 60,
            gateSec: 0.20f,
            totalSec: 0.35f,
            sampleRate: 22050,
            velocity: 96);

        int expectedLen = (int)MathF.Round(0.35f * 22050);
        Assert.Equal(expectedLen, pcm.Length);
        Assert.All(pcm, s => Assert.True(float.IsFinite(s) && MathF.Abs(s) <= 1.0001f));

        double rms = Math.Sqrt(pcm.Sum(s => (double)s * s) / pcm.Length);
        Assert.True(rms > 0.01, $"Expected audible fallback combo probe, got RMS={rms}");

        // Short buffer (< 0.05s) must not silently truncate when native clamps duration to 0.05s.
        float[] shortPcm = SidFontRenderer.RenderSf2ComboReferenceMono(
            "",
            layers,
            midiPitch: 60,
            gateSec: 0.01f,
            totalSec: 0.01f,
            sampleRate: 22050,
            velocity: 127);
        int minClampedSamples = (int)MathF.Round(0.05f * 22050);
        Assert.True(shortPcm.Length >= minClampedSamples, $"Expected >= {minClampedSamples} samples, got {shortPcm.Length}");
        float peak127 = shortPcm.Max(MathF.Abs);
        Assert.True(peak127 <= 0.991f, $"Expected vel=127 fallback not to clip to 1.0, got peak={peak127}");
    }
}
