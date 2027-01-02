using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ChipForge.Core;

namespace ChipForge.Gui.State;

/// <summary>Formats the equivalent CLI command preview string for the current <see cref="ProjectSession"/>.</summary>
internal static class CliPreviewBuilder
{
    public static string Build(ProjectSession session)
    {
        if (session.IsStandaloneMode)
        {
            if (!string.IsNullOrWhiteSpace(session.StandaloneSong?.ImportedSngPath))
                return $"# Standalone SNG: {Path.GetFileName(session.StandaloneSong.ImportedSngPath)}";
            string standaloneTitle = ProjectSession.NullIfBlank(session.SongTitle) ?? "Untitled SID";
            return string.Format(CultureInfo.InvariantCulture,
                "# Standalone SID: {0} ({1}x SID, {2:F0} BPM, {3}/{4})",
                standaloneTitle, session.NumSids, session.StandaloneSong?.Bpm ?? 120.0, session.StandaloneSong?.TsNum ?? 4, session.StandaloneSong?.TsDen ?? 4);
        }

        var args = new List<string> { "chipforge" };
        args.Add(QuoteArg(ProjectSession.NullIfBlank(session.InputPath) ?? "<input.mid>"));

        var sngPath = ProjectSession.NullIfBlank(session.OutputPath);
        if (sngPath is not null && !session.IsBatch) { args.Add("-o"); args.Add(QuoteArg(sngPath)); }
        else if (session.IsBatch && sngPath is not null) { args.Add("--out-dir"); args.Add(QuoteArg(sngPath)); }

        if (session.IsBatch && session.Recursive) args.Add("--recursive");

        if (session.NumSids > 1) args.Add($"--num-sids {session.NumSids}");

        var sid1 = ProjectSession.ModelName(session.Sid1ModelIndex);
        if (session.NumSids > 1)
        {
            var sid2 = ProjectSession.ModelName(session.Sid2ModelIndex);
            var sid3 = ProjectSession.ModelName(session.Sid3ModelIndex);
            args.Add(session.NumSids == 2 ? $"--sid-models {sid1},{sid2}" : $"--sid-models {sid1},{sid2},{sid3}");
            if (session.StereoStageIndex == 1) args.Add("--stereo-stage spectral");
        }
        else if (sid1 != "8580")
        {
            args.Add($"--sid-model {sid1}");
        }

        if (session.Multispeed != 1) args.Add($"--multispeed {session.Multispeed}");
        if (session.StrophesValue is { } st) args.Add($"--strophes {st}");
        if (session.VideoStandardIndex == 1) args.Add("--video-standard ntsc");
        if (ProjectSession.NullIfBlank(session.TempoText) is { } tempo) args.Add($"--tempo {tempo}");
        if (session.VoiceAllocIndex == 1) args.Add("--voice-alloc fixed");
        else if (session.VoiceAllocIndex == 2) args.Add("--voice-alloc poly");
        if (session.ArpeggioPolicyIndex is >= 1 and <= 4)
            args.Add($"--arpeggio-policy {((ArpeggioPolicy)session.ArpeggioPolicyIndex).ToCliString()}");
        if (session.ReverbIndex == 1) args.Add("--reverb");
        else if (session.ReverbIndex == 2) args.Add("--no-reverb");
        if (session.AudibilityIndex == 1) args.Add("--audibility-mode relaxed");
        if (session.AccompanyModeIndex == 1) args.Add("--accompany always");
        else if (session.AccompanyModeIndex == 2) args.Add("--accompany off");
        var styleId = session.AccompanyStyleId;
        if (!styleId.Equals("auto", StringComparison.OrdinalIgnoreCase)) args.Add($"--accompany-style {styleId}");
        if (!session.Layering) args.Add("--no-layering");
        if (session.NoMasterVol) args.Add("--no-master-vol");
        if (session.FidelityReport) args.Add("--fidelity");
        if (ProjectSession.NullIfBlank(session.MaxRamBytesText) is { } maxRam) args.Add($"--max-ram-bytes {maxRam}");

        if (session.UseSidFont && ProjectSession.NullIfBlank(session.ActiveSidFontPaths) is { } sfPaths)
            args.Add($"--sidfont {QuoteArg(sfPaths)}");
        if (session.Autotune)
        {
            args.Add("--autotune");
            if (session.AutotuneAlways) args.Add("--autotune-always");
            if (ProjectSession.NullIfBlank(session.SoundFontPath) is { } sf2) args.Add($"--soundfont {QuoteArg(sf2)}");
            double bright = Math.Round(session.Brightness, 2);
            if (Math.Abs(bright) > 0.001) args.Add($"--brightness {bright.ToString("0.##", CultureInfo.InvariantCulture)}");
            if (session.FilterRoutingIndex == 1) args.Add("--filter-routing separate");
            else if (session.FilterRoutingIndex == 2) args.Add("--filter-routing all");
        }

        if (ProjectSession.NullIfBlank(session.SongTitle) is { } title) args.Add($"--title {QuoteArg(title)}");
        if (ProjectSession.NullIfBlank(session.Author) is { } author) args.Add($"--author {QuoteArg(author)}");
        if (ProjectSession.NullIfBlank(session.Copyright) is { } copy) args.Add($"--copyright {QuoteArg(copy)}");

        return string.Join(' ', args);
    }

    public static string QuoteArg(string val) => val.Contains(' ') ? $"\"{val}\"" : val;
}
