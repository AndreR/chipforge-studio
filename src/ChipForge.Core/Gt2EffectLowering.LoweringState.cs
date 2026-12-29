namespace ChipForge.Core;

public static partial class Gt2EffectLowering
{
    private readonly record struct ChannelLowerState(int ActiveInstId, bool InstOverridden, byte LastSetWave);

    private sealed class LoweringContext
    {
        public readonly List<InstrumentDef> OutInsts;
        public readonly Dictionary<int, InstrumentDef> InstById;
        public readonly SongTables OutTables;
        public readonly List<IReadOnlyList<TrackerRow>> OrigPatterns;
        public readonly List<List<TrackerRow>> OutPatterns;
        public readonly int DefaultInstId;
        public readonly bool ReserveEmptyForTripleSid;

        private int _maxInstId;
        private int _stopArpWtPtr;

        private readonly Dictionary<(byte X, byte Y), int> _arpLoopCache = [];
        private readonly Dictionary<(byte X, byte Y, int Ticks), int> _arpFiniteCache = [];
        private readonly Dictionary<(byte Wave, byte StepByte, int JumpPtr), int> _arpPrefixCache = [];
        private readonly Dictionary<(byte WaveOff, int WaitCalls), int> _cutCache = [];
        private readonly Dictionary<(int OrigWtPtr, byte FirstWave, int HoldTicks, bool RunsTick0), int> _extCutCache = [];
        private readonly Dictionary<(byte Wave, byte WaveOff, int HoldTicks, bool RunsTick0), int> _cutWithInitWaveCache = [];
        private readonly Dictionary<(int BaseInstId, int HoldTicks), int> _cutInstCache = [];
        private readonly Dictionary<(byte WaveOff, byte WaveOn, int DelayTicks, byte JumpTarget), int> _delayKeyOnCache = [];
        private readonly Dictionary<(byte Wave, byte WaveOff, int DelayTicks, int OrigWtPtr, bool IsLegato, bool FirstWaveHasWave), int> _delayWtCache = [];
        private readonly Dictionary<(int BaseInstId, int DelayTicks), int> _delayInstCache = [];
        private readonly Dictionary<(int BaseInstId, byte Wave), int> _waveOverrideInstCache = [];

        public int WtblDrop0xy;
        public int WtblDrop0xyStop;
        public int WtblDropSxx;
        public int WtblDropGxx;
        public int InstDropSxx;
        public int InstDropGxx;
        public int UnknownDrop;
        public int PatSplitOverflow;

        public LoweringContext(
            IReadOnlyList<InstrumentDef> instruments,
            IReadOnlyList<List<TrackerRow>> patterns,
            SongTables tables,
            bool reserveEmptyForTripleSid)
        {
            OutInsts = instruments.Select(i => i.Clone()).ToList();
            InstById = new Dictionary<int, InstrumentDef>(OutInsts.Count);
            foreach (var ins in OutInsts)
            {
                InstById[ins.Id] = ins;
                if (ins.Id > _maxInstId)
                    _maxInstId = ins.Id;
            }

            OutTables = tables.Clone();
            OrigPatterns = new List<IReadOnlyList<TrackerRow>>(patterns.Count);
            OutPatterns = new List<List<TrackerRow>>(patterns.Count);
            foreach (var pat in patterns)
            {
                OrigPatterns.Add(new List<TrackerRow>(pat));
                OutPatterns.Add([.. pat]);
            }

            DefaultInstId = OutInsts.Any(i => i.Id == 1) ? 1 : (OutInsts.FirstOrDefault()?.Id ?? 1);
            ReserveEmptyForTripleSid = reserveEmptyForTripleSid;
        }

        public static bool RunsWtblOnTick0(byte note, InstrumentDef? ins)
        {
            if (note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                return true;
            if (ins is null)
                return true;
            return ins.FirstWave == 0 || ins.FirstWave >= 0xFE || ins.WtPtr == 0;
        }

        public static void AppendWaitCalls(List<(byte L, byte R)> rows, int waitCalls)
        {
            int rem = waitCalls;
            while (rem > 0)
            {
                int take = Math.Min(rem, 16);
                rows.Add(((byte)(take - 1), 0x80));
                rem -= take;
            }
        }

        public static string TruncateName(string name, int maxLen) =>
            string.IsNullOrEmpty(name) ? "" : (name.Length <= maxLen ? name : name[..maxLen]);

        public int TryAllocLinearWt(IReadOnlyList<(byte L, byte R)> rows)
        {
            if (OutTables.WtL.Count + rows.Count > Gt2Constants.MaxTableRows)
                return 0;
            int ptr = OutTables.WtL.Count + 1;
            foreach (var (l, r) in rows)
            {
                OutTables.WtL.Add(l);
                OutTables.WtR.Add(r);
            }
            return ptr;
        }

        public int EnsureStopArpWt()
        {
            if (_stopArpWtPtr > 0)
                return _stopArpWtPtr;
            _stopArpWtPtr = TryAllocLinearWt([(0x00, 0x00), (Gt2Constants.TableEndJump, 0x00)]);
            return _stopArpWtPtr;
        }

        public int GetOrCreateWaitAndWaveCutWt(byte waveOff, int waitCalls)
        {
            var key = (waveOff, waitCalls);
            if (_cutCache.TryGetValue(key, out int cached))
                return cached;

            var rows = new List<(byte L, byte R)>();
            AppendWaitCalls(rows, waitCalls);
            rows.Add((waveOff, 0x80));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int ptr = TryAllocLinearWt(rows);
            if (ptr > 0)
                _cutCache[key] = ptr;
            return ptr;
        }

        public int GetOrCreateCutWithInitWaveWt(byte wave, byte waveOff, int holdTicks, bool runsTick0)
        {
            var key = (wave, waveOff, holdTicks, runsTick0);
            if (_cutWithInitWaveCache.TryGetValue(key, out int cached))
                return cached;

            var rows = new List<(byte L, byte R)> { (wave, 0x80) };
            AppendWaitCalls(rows, runsTick0 ? holdTicks - 1 : holdTicks - 2);
            rows.Add((waveOff, 0x80));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int ptr = TryAllocLinearWt(rows);
            if (ptr > 0)
                _cutWithInitWaveCache[key] = ptr;
            return ptr;
        }

        public byte ResolveActiveWave(InstrumentDef? ins)
        {
            if (ins is { FirstWave: >= 0x10 and < 0xE0 })
                return ins.FirstWave;
            if (ins is { WtPtr: > 0 })
            {
                int idx = ins.WtPtr;
                for (int guard = 0; guard < 16 && idx >= 1 && idx <= OutTables.WtL.Count; guard++)
                {
                    byte lw = OutTables.WtL[idx - 1];
                    if (lw == Gt2Constants.TableEndJump)
                    {
                        byte target = OutTables.WtR[idx - 1];
                        if (target == 0)
                            break;
                        idx = target;
                        continue;
                    }
                    if (lw == 0xF7 && OutTables.WtR[idx - 1] is >= 0x10 and < 0xE0)
                        return OutTables.WtR[idx - 1];
                    if (lw is >= 0x10 and < 0xE0)
                        return lw;
                    idx++;
                }
            }
            return (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveGate); // $41 fallback
        }

        public int GetOrCreateExtendedCutWt(InstrumentDef ins, int holdTicks, bool runsTick0)
        {
            var key = (ins.WtPtr, ins.FirstWave, holdTicks, runsTick0);
            if (_extCutCache.TryGetValue(key, out int cached))
                return cached;

            int remTicks = runsTick0 ? holdTicks : Math.Max(0, holdTicks - 1);
            byte curWave = ResolveActiveWave(ins);
            var rows = new List<(byte L, byte R)>();

            int ptr = ins.WtPtr;
            int guard = 0;
            while (remTicks > 0 && ptr >= 1 && ptr <= OutTables.WtL.Count && guard++ < 256)
            {
                byte lw = OutTables.WtL[ptr - 1];
                byte rw = OutTables.WtR[ptr - 1];
                if (lw == Gt2Constants.TableEndJump)
                {
                    if (rw == 0)
                        break;
                    ptr = rw;
                    continue;
                }

                if (lw >= 0xF0)
                {
                    rows.Add((lw, rw));
                    remTicks--;
                    if (lw == 0xF7)
                        curWave = rw;
                    if (lw == 0xF8)
                    {
                        if (rw == 0)
                            break;
                        ptr = rw;
                    }
                    else
                    {
                        ptr++;
                    }
                }
                else if (lw > 0x0F)
                {
                    rows.Add((lw, rw));
                    remTicks--;
                    curWave = lw < 0xE0 ? lw : (byte)(lw & 0x0F);
                    ptr++;
                }
                else
                {
                    int rowCalls = lw + 1;
                    int take = Math.Min(remTicks, rowCalls);
                    if (take == rowCalls)
                    {
                        rows.Add((lw, rw));
                        remTicks -= take;
                        ptr++;
                    }
                    else
                    {
                        rows.Add(((byte)(take - 1), 0x80));
                        remTicks = 0;
                    }
                }
            }

            if (remTicks > 0)
                AppendWaitCalls(rows, remTicks);

            byte waveOff = (byte)(curWave & ~Gt2Constants.WaveGate);
            rows.Add((waveOff, 0x80));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int outPtr = TryAllocLinearWt(rows);
            if (outPtr > 0)
                _extCutCache[key] = outPtr;
            return outPtr;
        }

        public int GetOrCreateArpPrefixWt(byte wave, byte stepByte, int jumpPtr)
        {
            var key = (wave, stepByte, jumpPtr);
            if (_arpPrefixCache.TryGetValue(key, out int cached))
                return cached;
            int ptr = TryAllocLinearWt([(wave, stepByte), (Gt2Constants.TableEndJump, (byte)jumpPtr)]);
            if (ptr > 0)
                _arpPrefixCache[key] = ptr;
            return ptr;
        }

        public int GetOrCreateLoopingArpWt(byte x, byte y)
        {
            var key = (x, y);
            if (_arpLoopCache.TryGetValue(key, out int cached))
                return cached;
            if (OutTables.WtL.Count + 4 > Gt2Constants.MaxTableRows)
                return 0;
            int ptr = OutTables.WtL.Count + 1;
            OutTables.WtL.Add(0x00); OutTables.WtR.Add(0x00);
            OutTables.WtL.Add(0x00); OutTables.WtR.Add(x);
            OutTables.WtL.Add(0x00); OutTables.WtR.Add(y);
            OutTables.WtL.Add(Gt2Constants.TableEndJump); OutTables.WtR.Add((byte)(ptr & 0xFF));
            _arpLoopCache[key] = ptr;
            return ptr;
        }

        public bool TryGetCachedLoopingArpWt(byte x, byte y, out int ptr) =>
            _arpLoopCache.TryGetValue((x, y), out ptr);

        public int GetOrCreateFiniteArpWt(byte x, byte y, int ticks)
        {
            var key = (x, y, ticks);
            if (_arpFiniteCache.TryGetValue(key, out int cached))
                return cached;
            var rows = new List<(byte L, byte R)>(ticks + 2);
            for (int t = 0; t < ticks; t++)
            {
                byte semi = (t % 3) switch
                {
                    1 => x,
                    2 => y,
                    _ => 0x00,
                };
                rows.Add((0x00, semi));
            }
            rows.Add((0x00, 0x00));
            rows.Add((Gt2Constants.TableEndJump, 0x00));
            int ptr = TryAllocLinearWt(rows);
            if (ptr > 0)
                _arpFiniteCache[key] = ptr;
            return ptr;
        }

        public int GetOrCreateDelayKeyOnWt(byte waveOff, byte waveOn, int delayTicks, byte jumpTarget)
        {
            var key = (waveOff, waveOn, delayTicks, jumpTarget);
            if (_delayKeyOnCache.TryGetValue(key, out int cached))
                return cached;
            var wtRows = new List<(byte L, byte R)> { (waveOff, 0x80) };
            AppendWaitCalls(wtRows, delayTicks - 1);
            wtRows.Add((waveOn, 0x80));
            wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
            int ptr = TryAllocLinearWt(wtRows);
            if (ptr > 0)
                _delayKeyOnCache[key] = ptr;
            return ptr;
        }

        public int GetOrCreateDelayWt(
            byte wave,
            byte waveOff,
            int delayTicks,
            int origWtPtr,
            bool isLegato,
            bool firstWaveHasWave,
            byte jumpTarget)
        {
            var key = (wave, waveOff, delayTicks, origWtPtr, isLegato, firstWaveHasWave);
            if (_delayWtCache.TryGetValue(key, out int cached))
                return cached;

            var wtRows = new List<(byte L, byte R)>();
            if (isLegato)
            {
                wtRows.Add((waveOff, 0x80));
                AppendWaitCalls(wtRows, delayTicks - 1);
                if (origWtPtr > 0)
                {
                    wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
                }
                else
                {
                    wtRows.Add((wave, 0x00));
                    wtRows.Add((Gt2Constants.TableEndJump, 0x00));
                }
            }
            else if (origWtPtr > 0 && !firstWaveHasWave)
            {
                AppendWaitCalls(wtRows, delayTicks - 1);
                wtRows.Add((Gt2Constants.TableEndJump, jumpTarget));
            }
            else
            {
                AppendWaitCalls(wtRows, delayTicks - 1);
                wtRows.Add((wave, 0x00));
                wtRows.Add((Gt2Constants.TableEndJump, 0x00));
            }

            int ptr = TryAllocLinearWt(wtRows);
            if (ptr > 0)
                _delayWtCache[key] = ptr;
            return ptr;
        }

        public InstrumentDef? ResolveInst(int id)
        {
            if (id > 0 && InstById.TryGetValue(id, out var found))
                return found;
            if (InstById.TryGetValue(1, out var def1))
                return def1;
            return OutInsts.FirstOrDefault();
        }

        public int CloneInstWith(InstrumentDef baseIns, Action<InstrumentDef> mutator)
        {
            if (OutInsts.Count >= Gt2Constants.MaxInstruments || _maxInstId >= 255)
                return 0;
            var clone = baseIns.Clone();
            clone.Id = ++_maxInstId;
            mutator(clone);
            OutInsts.Add(clone);
            InstById[clone.Id] = clone;
            return clone.Id;
        }

        public int CloneCutInst(InstrumentDef baseIns, int holdTicks, int wtPtr)
        {
            var cKey = (baseIns.Id, holdTicks);
            if (_cutInstCache.TryGetValue(cKey, out int cached))
                return cached;
            int id = CloneInstWith(baseIns, ins =>
            {
                ins.WtPtr = wtPtr;
                ins.Name = TruncateName($"{ins.Name}+S{holdTicks:X1}", 15);
            });
            if (id > 0)
                _cutInstCache[cKey] = id;
            return id;
        }

        public int GetOrCreateWaveOverrideInst(InstrumentDef baseIns, byte wave)
        {
            var wKey = (baseIns.Id, wave);
            if (_waveOverrideInstCache.TryGetValue(wKey, out int cached))
                return cached;
            int id = CloneInstWith(baseIns, ins =>
            {
                ins.FirstWave = wave;
                ins.Name = TruncateName($"{ins.Name}+W", 15);
            });
            if (id > 0)
                _waveOverrideInstCache[wKey] = id;
            return id;
        }

        public int GetOrCreateDelayInst(InstrumentDef baseIns, int delayTicks, byte cloneFirstWave, int dWtPtr)
        {
            var iKey = (baseIns.Id, delayTicks);
            if (_delayInstCache.TryGetValue(iKey, out int cached))
                return cached;
            int id = CloneInstWith(baseIns, ins =>
            {
                ins.FirstWave = cloneFirstWave;
                ins.WtPtr = dWtPtr;
                ins.Name = TruncateName($"{ins.Name}+G{delayTicks:X1}", 15);
            });
            if (id > 0)
                _delayInstCache[iKey] = id;
            return id;
        }

        public int ResolveArpEntryPtr(int seqPtr, bool runsTick0, bool needsInitialWave, InstrumentDef? activeIns, byte x)
        {
            if (!needsInitialWave)
                return runsTick0 ? seqPtr : seqPtr + 1;
            byte wave = ResolveActiveWave(activeIns);
            return runsTick0
                ? GetOrCreateArpPrefixWt(wave, 0x00, seqPtr + 1)
                : GetOrCreateArpPrefixWt(wave, x, seqPtr + 2);
        }
    }
}
