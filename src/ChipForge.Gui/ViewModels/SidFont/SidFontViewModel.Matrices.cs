using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.ViewModels;

public sealed partial class SidFontViewModel
{
    private void EnsureMatrixInitialized(ObservableCollection<SidFontMatrixCell> target)
    {
        if (target.Count == 9) return;
        target.Clear();
        // Outer 3x3: Hard (2) -> Mid (1) -> Soft (0) × Low (0) -> Mid (1) -> High (2)
        // Inner 3x2 per cell: [Short, Long, Sust] × [Retrig, Legato]
        int[] velOrder = [2, 1, 0];
        (int DurIdx, int ArtIdx)[] quadOrder = [(0, 0), (1, 0), (2, 0), (0, 1), (1, 1), (2, 1)];
        foreach (int vi in velOrder)
        {
            for (int ri = 0; ri < RegisterOptions.Length; ri++)
            {
                var quads = new List<SidFontQuadCell>(6);
                foreach (var (di, ai) in quadOrder)
                    quads.Add(new SidFontQuadCell(ri, vi, di, ai));
                target.Add(new SidFontMatrixCell(ri, vi, quads));
            }
        }
    }

    private static string FormatCellKey(SidFontCell c) => $"{c.Register}/{c.Duration}/{c.VelocityBand}/{c.Articulation}";

    private void RebuildSamplerMatrix(SidFontEntry entry, bool isPerc, string? activeSourceKey = null)
    {
        EnsureMatrixInitialized(SamplerMatrixCells);
        var culture = Loc.Instance.CurrentCulture;
        IBrush primaryText = ThemeHelper.ResolveBrush("TextPrimaryBrush", "#E6E9EF");
        IBrush soloBrush = ThemeHelper.ResolveBrush("SoloBrush", "#4DA3FF");

        // Update all 54 quadrant ViewModels in-place so Avalonia never destroys clicked buttons or breaks DoubleTapped
        foreach (var outer in SamplerMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                string reg = RegisterOptions[q.RegisterIndex];
                string vel = VelocityOptions[q.VelocityIndex];
                string dur = DurationOptions[q.DurationIndex];
                string art = ArticulationOptions[q.ArticulationIndex];
                q.CellKey = SidFontCellKey.Format(reg, dur, vel, art);
                q.AliasTargetKey = null;
                q.IsAlias = false;
                q.IsAliasTargetHighlighted = false;
                q.IsAliasSourceHighlighted = false;
                bool isSel = q.RegisterIndex == SelectedRegisterIndex
                          && q.VelocityIndex == SelectedVelocityIndex
                          && q.DurationIndex == SelectedDurationIndex
                          && q.ArticulationIndex == SelectedArticulationIndex;

                var resolved = SidFontStack.ResolveCell(entry, reg, dur, vel, art);

                string quadKeyNa = SidFontCellKey.Format(reg, dur, vel, art);
                if (entry.Aliases is not null && entry.Aliases.TryGetValue(quadKeyNa, out var directAlias) && directAlias.IsSilentProbe)
                {
                    q.IsExact = false;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = null;
                    q.MainText = "n/a";
                    q.Tooltip = $"{reg} / {dur} / {vel} / {art}  ·  {Loc.Instance["SidFontSilentProbeTip"]}";
                    q.AccentBrush = MutedBorder;
                    q.TextBrush = soloBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.50;
                }
                else if (resolved is { IsExactMatch: true } hit)
                {
                    float bestLoss = hit.Cell.Tiers.Count > 0 ? hit.Cell.Tiers.Min(t => t.Loss) : 0f;
                    string effortInfo = !string.IsNullOrWhiteSpace(hit.Cell.Effort) ? $" · {hit.Cell.Effort}" : "";
                    string restartInfo = hit.Cell.TotalRestarts > 0 ? $" · {Loc.Format("SidFontRestartsCount", hit.Cell.TotalRestarts)}" : "";
                    q.IsExact = true;
                    q.IsSelected = isSel;
                    q.MainText = string.Format(culture, "{0}T·{1:F2}", hit.Cell.Tiers.Count, bestLoss);
                    q.Tooltip = string.Format(culture, "{0} / {1} / {2} / {3}  ·  {4}  ·  Loss {5:F3}{6}{7} {8}",
                        reg, dur, vel, art, Loc.Format("SidFontTiersCount", hit.Cell.Tiers.Count), bestLoss, effortInfo, restartInfo, Loc.Instance["SidFontDblClickAudition"]);
                    q.AccentBrush = GetLossBrush(bestLoss, isPerc);
                    q.TextBrush = primaryText;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 1.0;
                }
                else if (resolved is { ResolvedAlias: { } alias })
                {
                    IBrush aliasBrush = alias.EvalLoss is { } evLoss ? GetLossBrush(evLoss, isPerc) : soloBrush;
                    string reasonTxt = string.IsNullOrWhiteSpace(alias.Reason) ? "" : $" · {alias.Reason}";
                    string evalTxt = alias.EvalLoss is { } ev ? string.Format(culture, " · Eval {0:F3}", ev) : "";
                    string deltaTxt = alias.DeltaLoss is { } dl ? string.Format(culture, " · Δ {0:+0.000;-0.000;0.000}", dl) : "";
                    string restartTxt = alias.TotalRestarts > 0 ? $" · {Loc.Format("SidFontRestartsCount", alias.TotalRestarts)}" : "";
                    q.IsExact = false;
                    q.IsAlias = true;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = SidFontCellKey.TryParse(alias.Target, out string tR, out string tD, out string tV, out string tA)
                        ? SidFontCellKey.Format(tR, tD, tV, tA)
                        : alias.Target;
                    q.MainText = alias.EvalLoss is { } evShort ? evShort.ToString("F2", culture) : "";
                    q.Tooltip = $"{reg} / {dur} / {vel} / {art}  (AL → {alias.Target}{reasonTxt}{evalTxt}{deltaTxt}{restartTxt})";
                    q.AccentBrush = aliasBrush;
                    q.TextBrush = aliasBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.50;
                }
                else
                {
                    var fb = resolved?.Cell;
                    string quadKey = $"{reg}/{dur}/{vel}/{art}";
                    string? fbKey = fb is not null ? FormatCellKey(fb) : null;
                    q.IsExact = false;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = fbKey;
                    if (fbKey is not null
                        && entry.CrossEvalMatrix is { } fbCem
                        && fbCem.TryGetValue(fbKey, out var fbRow)
                        && fbRow.TryGetValue(quadKey, out float fbCrossLoss))
                    {
                        IBrush fbBrush = GetLossBrush(fbCrossLoss, isPerc);
                        q.MainText = string.Format(culture, "· {0:F2}", fbCrossLoss);
                        q.Tooltip = string.Format(culture, "{0} / {1} / {2} / {3}  (Fallback → {4} · Cross-Eval {5:F3})", reg, dur, vel, art, fbKey, fbCrossLoss);
                        q.AccentBrush = fbBrush;
                        q.TextBrush = fbBrush;
                        q.ContentOpacity = 0.55;
                    }
                    else
                    {
                        q.MainText = "·";
                        q.Tooltip = fb is not null
                            ? $"{reg} / {dur} / {vel} / {art}  (Fallback → {fb.Register}/{fb.Duration}/{fb.VelocityBand}/{fb.Articulation})"
                            : $"{reg} / {dur} / {vel} / {art}  {Loc.Instance["SidFontNoCellTag"]}";
                        q.AccentBrush = PrunedBrush;
                        q.TextBrush = PrunedBrush;
                        q.ContentOpacity = 0.45;
                    }
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                }

                if (!string.IsNullOrWhiteSpace(activeSourceKey))
                {
                    string targetKey = $"{reg}/{dur}/{vel}/{art}";
                    if (!string.Equals(targetKey, activeSourceKey, StringComparison.OrdinalIgnoreCase)
                        && entry.CrossEvalMatrix is { } activeCem
                        && activeCem.TryGetValue(activeSourceKey, out var activeRow)
                        && activeRow.TryGetValue(targetKey, out float activeCrossLoss))
                    {
                        q.Tooltip = $"{q.Tooltip}\n{Loc.Format("SidFontCrossEvalHover", activeSourceKey, activeCrossLoss)}";
                    }
                }
            }
        }
    }

    public void SetHoveredMatrixQuad(SidFontQuadCell? hovered)
    {
        string? targetKey = hovered?.AliasTargetKey;
        string? hoveredKey = hovered is not null && string.IsNullOrEmpty(targetKey) ? hovered.CellKey : null;
        foreach (var outer in SamplerMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                q.IsAliasTargetHighlighted = targetKey is not null
                    && !ReferenceEquals(q, hovered)
                    && string.Equals(q.CellKey, targetKey, StringComparison.OrdinalIgnoreCase);
                q.IsAliasSourceHighlighted = hoveredKey is not null
                    && !ReferenceEquals(q, hovered)
                    && q.AliasTargetKey is not null
                    && string.Equals(q.AliasTargetKey, hoveredKey, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static Dictionary<string, float>? ResolveCrossEvalRow(SidFontEntry entry, string? cellKey, SidFontTier? tier)
    {
        if (tier?.CrossEvalMatrix is { Count: > 0 } tierRow)
            return tierRow;
        if (!string.IsNullOrWhiteSpace(cellKey)
            && entry.CrossEvalMatrix is { } entryCem
            && entryCem.TryGetValue(cellKey, out var entryRow)
            && entryRow.Count > 0)
            return entryRow;
        return null;
    }

    private void RebuildCrossEvalMatrix(SidFontEntry entry, bool isPerc, string? activeSourceKey, SidFontTier? activeTier)
    {
        EnsureMatrixInitialized(CrossEvalMatrixCells);
        Dictionary<string, float>? row = ResolveCrossEvalRow(entry, activeSourceKey, activeTier);

        float? selfLoss = row is not null && !string.IsNullOrWhiteSpace(activeSourceKey) && row.TryGetValue(activeSourceKey, out float sl)
            ? sl
            : null;
        float minLoss = float.MaxValue;
        float maxLoss = float.MinValue;
        if (row is not null)
        {
            foreach (var v in row.Values)
            {
                if (v < minLoss) minLoss = v;
                if (v > maxLoss) maxLoss = v;
            }
        }
        float span = maxLoss > minLoss ? Math.Max(0.25f, maxLoss - minLoss) : 0.25f;
        byte tintAlpha = ThemeHelper.IsLightTheme ? (byte)0x42 : (byte)0x4A;
        var culture = Loc.Instance.CurrentCulture;
        IBrush primaryText = ThemeHelper.ResolveBrush("TextPrimaryBrush", "#E6E9EF");

        foreach (var outer in CrossEvalMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                string reg = RegisterOptions[q.RegisterIndex];
                string vel = VelocityOptions[q.VelocityIndex];
                string dur = DurationOptions[q.DurationIndex];
                string art = ArticulationOptions[q.ArticulationIndex];
                string targetKey = $"{reg}/{dur}/{vel}/{art}";
                bool isSel = q.RegisterIndex == SelectedRegisterIndex
                          && q.VelocityIndex == SelectedVelocityIndex
                          && q.DurationIndex == SelectedDurationIndex
                          && q.ArticulationIndex == SelectedArticulationIndex;
                bool isSource = !string.IsNullOrWhiteSpace(activeSourceKey)
                             && string.Equals(targetKey, activeSourceKey, StringComparison.OrdinalIgnoreCase);

                q.IsSelected = isSel;
                if (row is not null && row.TryGetValue(targetKey, out float loss))
                {
                    string deltaTxt = selfLoss.HasValue && !isSource
                        ? string.Format(culture, " · Δ {0:+0.000;-0.000;0.000}", loss - selfLoss.Value)
                        : "";
                    float norm = Math.Clamp((loss - minLoss) / span, 0f, 1f);
                    Color baseColor = InterpolateHeatmapColor(norm);
                    q.IsExact = true;
                    q.MainText = loss.ToString("F2", culture);
                    q.Tooltip = string.Format(culture, "{0}  ·  Cross-Eval {1:F3}{2}", targetKey, loss, deltaTxt);
                    q.AccentBrush = new SolidColorBrush(baseColor);
                    q.HeatmapBackground = new SolidColorBrush(Color.FromArgb(tintAlpha, baseColor.R, baseColor.G, baseColor.B));
                    q.TextBrush = primaryText;
                    q.BorderBrush = (isSel || isSource) ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 1.0;
                }
                else
                {
                    q.IsExact = false;
                    q.MainText = "·";
                    q.Tooltip = $"{targetKey}  ·  {Loc.Instance["SidFontCrossEvalNoData"]}";
                    q.AccentBrush = PrunedBrush;
                    q.HeatmapBackground = Brushes.Transparent;
                    q.TextBrush = PrunedBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.35;
                }
            }
        }
    }
}
