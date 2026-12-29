using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ChipForge.Gui.ViewModels;
using SkiaSharp;
using static ChipForge.Gui.Controls.VfdDisplayControl;
using static ChipForge.Gui.Controls.VfdPrimitives;

namespace ChipForge.Gui.Controls;
public readonly record struct VfdRegVoiceData(
    string Prefix,
    string FreqHex,
    string PwHex,
    string CtrlHex,
    string Wave7,
    bool Valid,
    bool GateOn,
    bool HasWave,
    byte CtrlByte = 0);

/// <summary>Fixed-width 5-column hardware register snapshot for one SID chip row (Chip/Addr | V1 | V2 | V3 | FLT).</summary>
public readonly record struct VfdRegChipData(
    string ChipLabel,
    string Addr,
    bool Valid,
    VfdRegVoiceData V1,
    VfdRegVoiceData V2,
    VfdRegVoiceData V3,
    string CutHex,
    string ResHex,
    string Routing7,
    string Mode5,
    string VolHex,
    bool HasRouting,
    bool HasMode,
    bool FilterActive,
    byte ResFiltByte = 0,
    byte ModeVolByte = 0);

/// <summary>14-segment VFD register telemetry tube ($D400–$D418) with 5 fixed columns for 1–3 SID chips.</summary>

public sealed class VfdRegsPanelControl : Control
{
    private readonly VfdRegChipData[] _rows = new VfdRegChipData[3];
    private int _chipCount = 1;
    private int _lastMeasuredHeight;

    static VfdRegsPanelControl()
    {
        ClipToBoundsProperty.OverrideDefaultValue<VfdRegsPanelControl>(true);
    }

    public static VfdRegChipData FormatChipData(int chipIndex, string? sid2Address, ReadOnlySpan<byte> regs, bool valid)
    {
        string chipLabel = chipIndex switch { 0 => "S1", 1 => "S2", _ => "S3" };
        string rawAddr = SidRegisterFormatter.FormatChipBaseAddress(chipIndex, sid2Address);
        string addr = rawAddr.Length == 5 ? rawAddr : rawAddr.PadRight(5)[..5];

        if (!valid || regs.Length < 25)
        {
            return new VfdRegChipData(
                chipLabel,
                addr,
                Valid: false,
                FormatUnavailableVoice("V1"),
                FormatUnavailableVoice("V2"),
                FormatUnavailableVoice("V3"),
                CutHex: "$--",
                ResHex: "-",
                Routing7: "(-----)",
                Mode5: "--   ",
                VolHex: "-",
                HasRouting: false,
                HasMode: false,
                FilterActive: false);
        }

        byte cutHi = regs[22];
        byte resFilt = regs[23];
        byte res = (byte)((resFilt >> 4) & 0x0F);
        byte modeVol = regs[24];
        byte vol = (byte)(modeVol & 0x0F);
        bool hasRouting = (resFilt & 0x0F) != 0;
        bool hasMode = (modeVol & 0x70) != 0;

        return new VfdRegChipData(
            chipLabel,
            addr,
            Valid: true,
            FormatVoice(regs, 0, "V1"),
            FormatVoice(regs, 1, "V2"),
            FormatVoice(regs, 2, "V3"),
            CutHex: $"${cutHi:X2}",
            ResHex: $"{res:X1}",
            Routing7: SidRegisterFormatter.FormatVfdFilterRouting7(resFilt),
            Mode5: SidRegisterFormatter.FormatVfdFilterMode5(modeVol),
            VolHex: $"{vol:X1}",
            HasRouting: hasRouting,
            HasMode: hasMode,
            FilterActive: hasRouting && hasMode,
            ResFiltByte: resFilt,
            ModeVolByte: modeVol);
    }

    private static VfdRegVoiceData FormatUnavailableVoice(string prefix) =>
        new(prefix, "$----", "$---", "$--", "---    ", Valid: false, GateOn: false, HasWave: false);

    private static VfdRegVoiceData FormatVoice(ReadOnlySpan<byte> regs, int v, string prefix)
    {
        int o = v * 7;
        ushort freq = (ushort)(regs[o] | (regs[o + 1] << 8));
        ushort pw = (ushort)((regs[o + 2] | (regs[o + 3] << 8)) & 0x0FFF);
        byte ctrl = regs[o + 4];
        return new VfdRegVoiceData(
            prefix,
            $"${freq:X4}",
            $"${pw:X3}",
            $"${ctrl:X2}",
            SidRegisterFormatter.FormatVfdWave7(ctrl),
            Valid: true,
            GateOn: (ctrl & 0x01) != 0,
            HasWave: (ctrl & 0xF0) != 0,
            CtrlByte: ctrl);
    }

    public void UpdateRegisters(int chipCount, ReadOnlySpan<VfdRegChipData> rows)
    {
        int nextCount = Math.Clamp(chipCount, 1, 3);
        bool countChanged = nextCount != _chipCount;
        bool changed = countChanged;
        for (int i = 0; i < nextCount; i++)
        {
            var next = i < rows.Length ? rows[i] : default;
            if (_rows[i] != next)
            {
                _rows[i] = next;
                changed = true;
            }
        }
        _chipCount = nextCount;
        if (!changed)
            return;

        float refW = Bounds.Width > 80 ? (float)Bounds.Width : 1200f;
        int nextH = ComputeRegsPanelLayout(refW, _chipCount, out _);
        if (countChanged || nextH != _lastMeasuredHeight)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float w = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? (float)availableSize.Width : 1200f;
        int h = ComputeRegsPanelLayout(w, _chipCount, out _);
        _lastMeasuredHeight = h;
        return new Size(Math.Min(600, w), h);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 80 || Bounds.Height < 16) return;
        context.Custom(new DrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _chipCount, _rows[0], _rows[1], _rows[2]));
    }

    private sealed class DrawOp(
        Rect bounds,
        int chipCount,
        VfdRegChipData r0,
        VfdRegChipData r1,
        VfdRegChipData r2) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            DrawRegsPanel(
                lease.SkCanvas,
                new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
                chipCount, in r0, in r1, in r2);
        }
    }

    internal readonly record struct RegsPanelLayout(
        float StartX,
        float SegW,
        float SegH,
        float SegGap,
        float CellW,
        float ColGap,
        float RowH,
        float PadY,
        float LabelFontSize,
        float AnnFontSize,
        float AnnBoxH,
        float LabelGap,
        float KvGap,
        float FieldGap,
        float FlagGap,
        float Col0W,
        float VoiceW,
        float FltW,
        float WaveBoxW,
        float ModeBoxW,
        float RouteBoxW,
        bool CompactFlags);

    internal static int ComputeRegsPanelLayout(
        float width,
        int chipCount,
        out RegsPanelLayout layout)
    {
        int rows = Math.Clamp(chipCount, 1, 3);
        float padX = Math.Clamp(width * 0.012f, 10f, 18f);
        float minGap = Math.Clamp(width * 0.009f, 7f, 18f);
        float availW = Math.Max(120f, width - padX * 2f - minGap * 4f);
        float unitScale = Math.Clamp(availW / 860f, 0.72f, 1.85f);

        float segH = Math.Clamp(9.2f * unitScale, 7.8f, 15.5f);
        float labelFontSize = Math.Clamp(6.9f * unitScale, 6.4f, 9.8f);
        float annFontSize = Math.Clamp(6.8f * unitScale, 6.2f, 9.5f);

        var scaleFont = GetSharedScaleFont(labelFontSize);
        var annFont = GetSharedAnnFont(annFontSize);

        void MeasureColumns(
            float curSegH,
            float curLabelSize,
            float curAnnSize,
            bool compactFlags,
            out float segW,
            out float segGap,
            out float cellW,
            out float labelGap,
            out float kvGap,
            out float fieldGap,
            out float flagGap,
            out float waveBoxW,
            out float modeBoxW,
            out float routeBoxW,
            out float col0W,
            out float voiceW,
            out float fltW)
        {
            scaleFont.Size = curLabelSize;
            annFont.Size = curAnnSize;

            segW = curSegH * 0.56f;
            segGap = Math.Max(1.5f, curSegH * 0.21f);
            cellW = segW + segGap;
            float segSlant = segW * 0.08f;

            float scaleRatio = curLabelSize / 7.5f;
            labelGap = Math.Max(3.5f, 5.0f * scaleRatio);
            kvGap = Math.Max(1.8f, 2.5f * scaleRatio);
            fieldGap = Math.Max(3.5f, 5.5f * scaleRatio);
            flagGap = Math.Max(1.5f, 2.0f * scaleRatio);

            float boxPad = Math.Max(3.6f, 5.0f * scaleRatio);
            string waveSample = compactFlags ? "G" : "TRI";
            waveBoxW = MeasureCachedAnnWidth(annFont, waveSample) + boxPad;
            modeBoxW = MeasureCachedAnnWidth(annFont, "HP") + boxPad;
            routeBoxW = MeasureCachedAnnWidth(annFont, "E") + boxPad;

            float wChip = MeasureCachedAnnWidth(scaleFont, "S3");
            col0W = wChip + kvGap + 5f * cellW - segGap + segSlant;

            float wVoice = MeasureCachedAnnWidth(scaleFont, "V3");
            float wF = MeasureCachedAnnWidth(scaleFont, "F");
            float wPw = MeasureCachedAnnWidth(scaleFont, "PW");
            float wC = MeasureCachedAnnWidth(scaleFont, "C");
            float waveStripW = 5f * waveBoxW + 4f * flagGap;
            voiceW = wVoice + labelGap
                + wF + kvGap + 4f * cellW
                + fieldGap + wPw + kvGap + 3f * cellW
                + fieldGap + wC + kvGap + 2f * cellW
                + labelGap + waveStripW;

            float wFlt = MeasureCachedAnnWidth(scaleFont, "FLT");
            float wCut = MeasureCachedAnnWidth(scaleFont, "CUT");
            float wR = MeasureCachedAnnWidth(scaleFont, "R");
            float wV = MeasureCachedAnnWidth(scaleFont, "V");
            float modeStripW = 3f * modeBoxW + 2f * flagGap;
            float routeStripW = 4f * routeBoxW + 3f * flagGap;
            fltW = wFlt + labelGap
                + wCut + kvGap + 2f * cellW
                + fieldGap + wR + kvGap + 1f * cellW
                + labelGap + modeStripW
                + fieldGap + routeStripW
                + fieldGap + wV + kvGap + 1f * cellW - segGap + segSlant;
        }

        bool compact = width < 900f;
        MeasureColumns(
            segH, labelFontSize, annFontSize, compact,
            out float segW, out float segGap, out float cellW,
            out float labelGap, out float kvGap, out float fieldGap, out float flagGap,
            out float waveBoxW, out float modeBoxW, out float routeBoxW,
            out float col0W, out float voiceW, out float fltW);

        float totalColsW = col0W + 3f * voiceW + fltW;
        if (totalColsW > availW && !compact)
        {
            compact = true;
            MeasureColumns(
                segH, labelFontSize, annFontSize, compact,
                out segW, out segGap, out cellW,
                out labelGap, out kvGap, out fieldGap, out flagGap,
                out waveBoxW, out modeBoxW, out routeBoxW,
                out col0W, out voiceW, out fltW);
            totalColsW = col0W + 3f * voiceW + fltW;
        }

        if (totalColsW > availW && totalColsW > 1f)
        {
            float shrink = Math.Clamp(availW / totalColsW, 0.55f, 0.99f);
            segH = Math.Max(6.8f, segH * shrink);
            labelFontSize = Math.Max(5.6f, labelFontSize * shrink);
            annFontSize = Math.Max(5.4f, annFontSize * shrink);
            MeasureColumns(
                segH, labelFontSize, annFontSize, compact,
                out segW, out segGap, out cellW,
                out labelGap, out kvGap, out fieldGap, out flagGap,
                out waveBoxW, out modeBoxW, out routeBoxW,
                out col0W, out voiceW, out fltW);
            totalColsW = col0W + 3f * voiceW + fltW;
        }

        float colGap = Math.Clamp((width - padX * 2f - totalColsW) / 4f, minGap, 80f);
        float contentW = totalColsW + colGap * 4f;
        float startX = Math.Max(padX, (width - contentW) * 0.5f);

        float annBoxH = Math.Clamp(segH + 2.6f, 11.5f, 17.0f);
        float rowPadY = Math.Clamp(segH * 0.38f, 3.8f, 6.2f);
        float rowH = MathF.Ceiling(Math.Max(segH, annBoxH) + rowPadY * 2f);
        float padY = 4f;

        layout = new RegsPanelLayout(
            startX, segW, segH, segGap, cellW, colGap, rowH, padY,
            labelFontSize, annFontSize, annBoxH, labelGap, kvGap, fieldGap, flagGap,
            col0W, voiceW, fltW, waveBoxW, modeBoxW, routeBoxW, compact);

        return (int)MathF.Ceiling(padY * 2f + rows * rowH);
    }

    private static void DrawRegsSilkLabel(
        SKCanvas canvas,
        string text,
        float x,
        float baselineY,
        SKFont font,
        SKPaint fill,
        SKColor color)
    {
        fill.Color = color;
        canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, fill);
    }

    private static float DrawRegsFlagBox(
        SKCanvas canvas,
        string label,
        bool active,
        SKColor activeColor,
        SKColor offColor,
        float x,
        float boxTop,
        float boxW,
        float boxH,
        SKFont annFont,
        SKPaint fill,
        SKPath offBoxPath,
        SKPath cyanBoxPath,
        SKPath amberBoxPath,
        bool isAmber)
    {
        var r = new SKRect(x, boxTop, x + boxW, boxTop + boxH);
        if (!active)
        {
            offBoxPath.AddRect(r);
        }
        else if (isAmber)
        {
            amberBoxPath.AddRect(r);
        }
        else
        {
            cyanBoxPath.AddRect(r);
        }

        float tw = MeasureCachedAnnWidth(annFont, label);
        float tx = r.MidX - tw * 0.5f;
        float ty = r.MidY + annFont.Size * 0.35f;
        fill.Color = active ? activeColor : offColor;
        canvas.DrawText(label, tx, ty, SKTextAlign.Left, annFont, fill);
        return x + boxW;
    }

    private static void DrawRegsVoiceColumn(
        SKCanvas canvas,
        in VfdRegVoiceData v,
        float vx,
        float segY,
        float labelBaselineY,
        float boxTop,
        in RegsPanelLayout layout,
        SKFont scaleFont,
        SKFont annFont,
        SKPaint fill,
        SKColor labelPrimaryCol,
        SKColor labelSecondaryCol,
        SKColor offSegCol,
        SKColor annOffCol,
        SKColor mutedCol,
        SKColor whiteCol,
        SKColor cyan,
        SKColor amber,
        SKPath offBoxPath,
        SKPath cyanBoxPath,
        SKPath amberBoxPath)
    {
        float x = vx;
        DrawRegsSilkLabel(canvas, v.Prefix, x, labelBaselineY, scaleFont, fill, labelPrimaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "V3") + layout.LabelGap;

        var hexCol = !v.Valid ? mutedCol : (v.GateOn || v.HasWave ? cyan : whiteCol);

        // F + 4-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "F", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "F") + layout.KvGap;
        int freqStart = v.FreqHex.Length == 5 && v.FreqHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.FreqHex, 4, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: freqStart);
        x += 4f * layout.CellW + layout.FieldGap;

        // PW + 3-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "PW", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "PW") + layout.KvGap;
        int pwStart = v.PwHex.Length == 4 && v.PwHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.PwHex, 3, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: pwStart);
        x += 3f * layout.CellW + layout.FieldGap;

        // C + 2-digit hex (14-segment VFD)
        DrawRegsSilkLabel(canvas, "C", x, labelBaselineY, scaleFont, fill, labelSecondaryCol);
        x += MeasureCachedAnnWidth(scaleFont, "C") + layout.KvGap;
        int ctrlStart = v.CtrlHex.Length == 3 && v.CtrlHex[0] == '$' ? 1 : 0;
        DrawBatched14Seg(canvas, v.CtrlHex, 2, x, segY, layout.SegW, layout.SegH, layout.SegGap, hexCol, offSegCol, useBlur: false, startIndex: ctrlStart);
        x += 2f * layout.CellW + layout.LabelGap;

        // Fixed-position waveform + gate/test VFD flag annunciators
        byte ctrl = v.Valid ? v.CtrlByte : (byte)0;
        bool triOn = (ctrl & 0x10) != 0;
        bool sawOn = (ctrl & 0x20) != 0;
        bool plsOn = (ctrl & 0x40) != 0;
        bool noiOn = (ctrl & 0x80) != 0;
        bool gateOrTestOn = (ctrl & 0x09) != 0;

        string lTri = layout.CompactFlags ? "T" : "TRI";
        string lSaw = layout.CompactFlags ? "S" : "SAW";
        string lPls = layout.CompactFlags ? "P" : "PLS";
        string lNoi = layout.CompactFlags ? "N" : "NOI";
        string lGat = layout.CompactFlags ? "G" : "GAT";

        x = DrawRegsFlagBox(canvas, lTri, triOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lSaw, sawOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lPls, plsOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        x = DrawRegsFlagBox(canvas, lNoi, noiOn, cyan, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: false) + layout.FlagGap;
        _ = DrawRegsFlagBox(canvas, lGat, gateOrTestOn, amber, annOffCol, x, boxTop, layout.WaveBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true);
    }

    internal static void DrawRegsPanel(
        SKCanvas canvas,
        SKRect rect,
        int chipCount,
        in VfdRegChipData r0,
        in VfdRegChipData r1,
        in VfdRegChipData r2)
    {
        float w = rect.Width, h = rect.Height;
        if (w < 80f || h < 16f) return;

        int rows = Math.Clamp(chipCount, 1, 3);
        ComputeRegsPanelLayout(w, rows, out var layout);

        var (fill, stroke, _, _, _, _) = GetThreadResources();
        var (offBoxPath, cyanBoxPath, amberBoxPath) = GetRegBoxPaths();

        var scaleFont = GetSharedScaleFont(layout.LabelFontSize);
        var annFont = GetSharedAnnFont(layout.AnnFontSize);

        canvas.Save();
        var clipRRect = GetRegsClipRRect();
        clipRRect.SetRect(rect, 5f, 5f);
        canvas.ClipRoundRect(clipRRect, antialias: true);

        fill.IsAntialias = true;
        fill.Color = new SKColor(4, 9, 12, 255);
        canvas.DrawRect(rect, fill);

        // Subtle smoked glass reflection across top edge matching SID1 tube
        fill.Color = new SKColor(255, 255, 255, 11);
        canvas.DrawRect(new SKRect(rect.Left, rect.Top, rect.Right, rect.Top + Math.Min(9f, h * 0.25f)), fill);

        float x0 = rect.Left + layout.StartX;
        float x1 = x0 + layout.Col0W + layout.ColGap;
        float x2 = x1 + layout.VoiceW + layout.ColGap;
        float x3 = x2 + layout.VoiceW + layout.ColGap;
        float x4 = x3 + layout.VoiceW + layout.ColGap;

        float halfGap = layout.ColGap * 0.5f;
        stroke.IsAntialias = false;
        stroke.StrokeCap = SKStrokeCap.Butt;
        stroke.StrokeWidth = 1f;
        stroke.Color = new SKColor(28, 52, 66, 175);
        canvas.DrawLine(x1 - halfGap, rect.Top + 3f, x1 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x2 - halfGap, rect.Top + 3f, x2 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x3 - halfGap, rect.Top + 3f, x3 - halfGap, rect.Bottom - 3f, stroke);
        canvas.DrawLine(x4 - halfGap, rect.Top + 3f, x4 - halfGap, rect.Bottom - 3f, stroke);
        stroke.IsAntialias = true;

        var offPhosphor = new SKColor(65, 98, 92, 74);
        var annOffCol = new SKColor(72, 108, 102, 84);
        var mutedCol = new SKColor(100, 152, 164, 210);
        var labelPrimaryCol = new SKColor(112, 168, 182, 235);
        var labelSecondaryCol = new SKColor(92, 142, 154, 220);
        var whiteCol = new SKColor(225, 246, 250, 245);
        var cyan = new SKColor(VfdCyan.R, VfdCyan.G, VfdCyan.B, 255);
        var amber = new SKColor(VfdAmber.R, VfdAmber.G, VfdAmber.B, 255);

        float totalRowsH = rows * layout.RowH;
        float yOrigin = rect.Top + Math.Max(layout.PadY, (h - totalRowsH) * 0.5f);

        for (int r = 0; r < rows; r++)
        {
            var row = r switch { 0 => r0, 1 => r1, _ => r2 };
            float rowTop = yOrigin + r * layout.RowH;
            float rowMidY = rowTop + layout.RowH * 0.5f;
            float segY = rowMidY - layout.SegH * 0.5f;
            float labelBaselineY = rowMidY + scaleFont.Size * 0.34f;
            float boxTop = rowMidY - layout.AnnBoxH * 0.5f;

            // Heater filament wire
            stroke.IsAntialias = true;
            stroke.StrokeCap = SKStrokeCap.Butt;
            stroke.StrokeWidth = 0.7f;
            stroke.Color = new SKColor(170, 95, 55, 38);
            canvas.DrawLine(rect.Left + 6f, rowMidY, rect.Right - 6f, rowMidY, stroke);
            if (r > 0)
            {
                stroke.IsAntialias = false;
                stroke.StrokeWidth = 1f;
                stroke.Color = new SKColor(20, 40, 52, 175);
                canvas.DrawLine(rect.Left + 8f, rowTop, rect.Right - 8f, rowTop, stroke);
                stroke.IsAntialias = true;
            }

            // Col 0: S1/S2/S3 silkscreen + $D400/$D420/$D440 14-segment VFD
            DrawRegsSilkLabel(canvas, row.ChipLabel, x0, labelBaselineY, scaleFont, fill, labelPrimaryCol);
            float addrX = x0 + MeasureCachedAnnWidth(scaleFont, "S3") + layout.KvGap;
            DrawBatched14Seg(canvas, row.Addr, 5, addrX, segY, layout.SegW, layout.SegH, layout.SegGap, cyan, offPhosphor, useBlur: false);

            // Cols 1..3: V1..V3
            DrawRegsVoiceColumn(
                canvas, row.V1, x1, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);
            DrawRegsVoiceColumn(
                canvas, row.V2, x2, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);
            DrawRegsVoiceColumn(
                canvas, row.V3, x3, segY, labelBaselineY, boxTop, layout,
                scaleFont, annFont, fill, labelPrimaryCol, labelSecondaryCol,
                offPhosphor, annOffCol, mutedCol, whiteCol, cyan, amber,
                offBoxPath, cyanBoxPath, amberBoxPath);

            // Col 4: FLT
            float fx = x4;
            DrawRegsSilkLabel(canvas, "FLT", fx, labelBaselineY, scaleFont, fill, labelPrimaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "FLT") + layout.LabelGap;

            SKColor fltHexCol = row.Valid ? cyan : mutedCol;

            DrawRegsSilkLabel(canvas, "CUT", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "CUT") + layout.KvGap;
            int cutStart = row.CutHex.Length == 3 && row.CutHex[0] == '$' ? 1 : 0;
            DrawBatched14Seg(canvas, row.CutHex, 2, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false, startIndex: cutStart);
            fx += 2f * layout.CellW + layout.FieldGap;

            DrawRegsSilkLabel(canvas, "R", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "R") + layout.KvGap;
            DrawBatched14Seg(canvas, row.ResHex, 1, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false);
            fx += 1f * layout.CellW + layout.LabelGap;

            byte modeVol = row.Valid ? row.ModeVolByte : (byte)0;
            byte resFilt = row.Valid ? row.ResFiltByte : (byte)0;
            bool lpOn = (modeVol & 0x10) != 0;
            bool bpOn = (modeVol & 0x20) != 0;
            bool hpOn = (modeVol & 0x40) != 0;
            bool r1On = (resFilt & 0x01) != 0;
            bool r2On = (resFilt & 0x02) != 0;
            bool r3On = (resFilt & 0x04) != 0;
            bool rEOn = (resFilt & 0x08) != 0;

            fx = DrawRegsFlagBox(canvas, "LP", lpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "BP", bpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "HP", hpOn, amber, annOffCol, fx, boxTop, layout.ModeBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FieldGap;

            fx = DrawRegsFlagBox(canvas, "1", r1On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "2", r2On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "3", r3On, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FlagGap;
            fx = DrawRegsFlagBox(canvas, "E", rEOn, amber, annOffCol, fx, boxTop, layout.RouteBoxW, layout.AnnBoxH, annFont, fill, offBoxPath, cyanBoxPath, amberBoxPath, isAmber: true) + layout.FieldGap;

            DrawRegsSilkLabel(canvas, "V", fx, labelBaselineY, scaleFont, fill, labelSecondaryCol);
            fx += MeasureCachedAnnWidth(scaleFont, "V") + layout.KvGap;
            DrawBatched14Seg(canvas, row.VolHex, 1, fx, segY, layout.SegW, layout.SegH, layout.SegGap, fltHexCol, offPhosphor, useBlur: false);
        }

        // Flush batched annunciator boxes (unlit dim outline + glowing active boxes)
        stroke.StrokeCap = SKStrokeCap.Butt;
        if (!offBoxPath.IsEmpty)
        {
            stroke.StrokeWidth = 0.8f;
            stroke.Color = annOffCol;
            canvas.DrawPath(offBoxPath, stroke);
        }
        static void FlushRegBoxBatch(SKCanvas c, SKPath p, SKPaint st, SKColor col)
        {
            if (p.IsEmpty) return;
            st.StrokeWidth = 2.0f;
            st.Color = col.WithAlpha(52);
            c.DrawPath(p, st);
            st.StrokeWidth = 0.85f;
            st.Color = col;
            c.DrawPath(p, st);
        }
        FlushRegBoxBatch(canvas, cyanBoxPath, stroke, cyan);
        FlushRegBoxBatch(canvas, amberBoxPath, stroke, amber);

        canvas.Restore();
    }
}