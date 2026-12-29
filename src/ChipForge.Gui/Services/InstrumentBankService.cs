using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.Services;

public sealed record SavedPatchEntry(
    string Name,
    byte Ad,
    byte Sr,
    byte GateTimer,
    byte FirstWave,
    byte VibDelay,
    List<SidFontWtRow> WtSteps,
    int StPtr = 0,
    List<SidFontWtRow>? StRows = null,
    int? BaseProg = null,
    SidFontGenomeData? Genome = null,
    SidFontFilterData? Filter = null);

/// <summary>
/// Shared serialization and import logic for `.chipforge-bank.json` instrument patch banks
/// used by both Synth and Tracker workspaces.
/// </summary>
internal static class InstrumentBankService
{
    public static void SerializeInstrumentBank(string path)
    {
        var st = PreviewAudioService.GetCustomSpeedTable();
        List<SidFontWtRow>? stRows = st.Count > 0
            ? st.Select(r => new SidFontWtRow(r.L, r.R)).ToList()
            : null;
        var list = new List<SavedPatchEntry>();
        foreach (var ins in PreviewAudioService.LastSidInstruments)
        {
            var snap = PreviewAudioService.ExportInstrumentPatch(ins);
            bool usesSt = ins.StPtr > 0
                || snap.Wavetable.Any(w => w.Wave is 0xF1 or 0xF2 or 0xF3 or 0xF4 && w.Note > 0);
            list.Add(new SavedPatchEntry(
                ins.Name,
                ins.Ad,
                ins.Sr,
                ins.GateTimer,
                ins.FirstWave,
                ins.VibDelay,
                snap.Wavetable,
                ins.StPtr,
                usesSt ? stRows : null,
                ins.BaseProg,
                snap.Genome,
                snap.Filter));
        }
        string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public static (int Added, int SkippedDueToCap) DeserializeAndApplyInstrumentBank(string path)
    {
        string json = File.ReadAllText(path);
        var entries = JsonSerializer.Deserialize<List<SavedPatchEntry>>(json);
        if (entries is null || entries.Count == 0) return (0, 0);

        var currentSt = PreviewAudioService.GetCustomSpeedTable();
        bool stChanged = false;

        int EnsureStRow(byte l, byte r)
        {
            for (int i = 0; i < currentSt.Count; i++)
            {
                if (currentSt[i].L == l && currentSt[i].R == r)
                    return i + 1;
            }
            if (currentSt.Count >= Gt2Constants.MaxTableRows)
                return 0;
            currentSt.Add((l, r));
            stChanged = true;
            return currentSt.Count;
        }

        int added = 0;
        int skipped = 0;
        foreach (var e in entries)
        {
            if (PreviewAudioService.LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
            {
                skipped++;
                continue;
            }

            List<SidFontWtRow> wtSteps = e.WtSteps is { Count: > 0 } ? [.. e.WtSteps] : [];
            if (e.StRows is { Count: > 0 } srcSt && wtSteps.Count > 0)
            {
                for (int wi = 0; wi < wtSteps.Count; wi++)
                {
                    var row = wtSteps[wi];
                    if (row.Wave is 0xF1 or 0xF2 or 0xF3 or 0xF4 && row.Note >= 1 && row.Note <= srcSt.Count)
                    {
                        var stRow = srcSt[row.Note - 1];
                        int mapped = EnsureStRow(stRow.Wave, stRow.Note);
                        if (mapped > 0 && mapped != row.Note)
                            wtSteps[wi] = new SidFontWtRow(row.Wave, (byte)mapped);
                    }
                }
            }

            var created = PreviewAudioService.ImportInstrumentPatch(
                e.Name,
                e.Ad,
                e.Sr,
                e.GateTimer,
                e.FirstWave,
                e.VibDelay,
                wtSteps,
                e.Genome,
                e.Filter);
            if (created is null)
            {
                skipped++;
                continue;
            }

            bool updated = false;
            if (e.BaseProg is int bp)
            {
                created.BaseProg = bp;
                updated = true;
            }

            if (e.StPtr > 0)
            {
                if (e.StRows is { Count: > 0 } srcStForPtr && e.StPtr <= srcStForPtr.Count)
                {
                    var stRow = srcStForPtr[e.StPtr - 1];
                    int mapped = EnsureStRow(stRow.Wave, stRow.Note);
                    if (mapped > 0 && ((stRow.Wave & 0x80) == 0 || created.StPtr == 0 || created.StPtr != mapped))
                    {
                        created.StPtr = mapped;
                        updated = true;
                    }
                }
                else if (e.StPtr <= currentSt.Count && ((currentSt[e.StPtr - 1].L & 0x80) == 0 || created.StPtr == 0))
                {
                    created.StPtr = e.StPtr;
                    updated = true;
                }
            }

            if (updated)
                PreviewAudioService.MarkInstrumentCustomized(created);

            added++;
        }

        if (stChanged)
            PreviewAudioService.SetCustomSpeedTable(currentSt);

        return (added, skipped);
    }
}
