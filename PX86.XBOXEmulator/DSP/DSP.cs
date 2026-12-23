using System.Runtime.CompilerServices;
using PX86.XBOXEmulator.HWController;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        private readonly APU apu;
        public readonly bool Global;
        public readonly string Name;
        private readonly uint[] x, y;
        private readonly int mixLength;
        private readonly uint[] p = GC.AllocateArray<uint>(4096, pinned: true);
        private readonly uint* xp, yp, mp, pp;
        private readonly RuntimeState[] runtime = GC.AllocateArray<RuntimeState>(1, pinned: true);
        public ref RuntimeState runState => ref runtime[0];
        public string LastError { get; private set; } = string.Empty;
        public uint GlobalIndex => runState.GlobalIndex;
        public ulong RetiredInstructions => runState.RetiredInstructions;
        internal uint ProfileOpcode(uint pc) => pc < (uint)p.Length ? p[pc] : 0;
        public bool Running => !runState.ResetHeld && !runState.Stopped;
        public bool Waiting => runState.Waiting || !runState.FrameActive;
        public int ClockBudget(int cpuCycles)
        {
            // MCPX nominal DSP clock estimate: 160 MHz against 733 1/3 MHz CPU.
            ulong scaled = (ulong)cpuCycles * 12 + runState.ClockRemainder;
            runState.ClockRemainder = (uint)(scaled % 55);
            return (int)(scaled / 55);
        }

        // Processor-owned slice execution, matching the IA-32 runner. DMA
        // is performed by the APU at a synchronous native I/O boundary;
        // resuming the processor never advances the peripheral clock.
        internal int RunSlice(int budget)
        {
            if (Interpreting) return RunX(budget);
            if (!NativeDMARequested && (budget <= 0 || !Running || Waiting)) return 0;
            int ran = RunX86Chain(budget);
            while (ran >= 0 && NativeDMARequested)
            {
                int dma = apu.ServiceDSPDMA(this);
                if (dma < 0)
                {
                    LastError = $"Xbox {Name} DSP DMA failed at PC={GlobalIndex:X6}. {apu.LastError}";
                    return dma;
                }
                if (ran >= budget) break;
                int resumed = RunX86Chain(budget - ran);
                if (resumed < 0) return resumed;
                ran += resumed;
            }
            return ran;
        }

        // Error path only. Native execution never invokes this routine.
        public string ReadExecutionError(int result)
        {
            uint pc = GlobalIndex;
            var text = new System.Text.StringBuilder();
            text.Append($"result={result} native={NativeMode}");
            if (NativeMode)
            {
                int fault = nativeContext->Event;
                uint address = nativeContext->FaultAddress, detail = nativeContext->FaultDetail;
                string cause = fault switch
                {
                    2 => $"P-memory PC unavailable: {address:X6}",
                    3 => $"DO retirement stack underflow: depth={address}",
                    4 => $"X-memory read unavailable: X:{address:X6}",
                    5 => $"X-memory write unavailable: X:{address:X6} value={detail & 0xFFFFFF:X6}",
                    6 => $"{(detail == 24 ? 'Y' : 'P')}-memory read unavailable: {address:X6}",
                    7 => $"{(detail == 24 ? 'Y' : 'P')}-memory write unavailable: {address:X6}",
                    8 => $"P-memory write unavailable: {address:X6}",
                    9 => $"Stack push overflow: depth={address}",
                    10 => $"Stack pop underflow: depth={address}",
                    11 => $"DO stack overflow: depth={address}",
                    12 => $"ENDDO stack underflow: depth={address}",
                    13 => $"SSH read underflow: depth={address}",
                    14 => $"SSH write overflow: depth={address}",
                    15 => $"DMA control command unavailable: X:{address:X6} command={detail}",
                    _ => LastError.Length != 0 ? LastError : "Unclassified native failure"
                };
                text.Append($" event={fault} {cause}");
            }
            else text.Append($" {LastError}");
            if (pc < (uint)p.Length)
            {
                PX86.DSP56300.ICacheEntry op = default;
                uint next = pc + 1 < (uint)p.Length ? p[pc + 1] : 0;
                int decoded = PX86.DSP56300.Decode(p[pc], next, ref op);
                text.Append($"\nP:{pc:X6} opcode={p[pc]:X6} next={next:X6} decode={decoded} index={op.Index} form={op.Form} width={op.Width} regs={op.Reg0:X}/{op.Reg1:X}/{op.Reg2:X}/{op.Reg3:X}");
                text.Append("\nP memory:");
                for (uint i = 0; i < 32; i++) text.Append($" {p[i]:X6}");
            }
            text.Append($"\nretired={RetiredInstructions} depth={runState.StackDepth} REP={runState.RepeatAddress:X6}/{runState.RepeatRemaining:X6}");
            for (int i = 0; i < R.Length; i++)
            {
                if ((i & 7) == 0) text.Append('\n');
                text.Append($"R[{i:X2}]={R[i]:X6} ");
            }
            text.Append("\nStack:");
            for (int i = 0; i < stackPC.Length; i++) text.Append($" {i}:{stackPC[i]:X6}/{stackSR[i]:X6}");
            return text.ToString();
        }

        public void StartFrame()
        {
            if (!Running)
                return;
            runState.FrameStatus |= 2;
            runState.FrameActive = true;
            runState.Waiting = false;
        }

        public void AbortFrame()
        {
            runState.FrameStatus |= 1;
            runState.FrameActive = false;
        }

        internal void FinishFrame()
        {
            runState.FrameActive = false;
        }

        public DSP(APU controller, bool global)
        {
            apu = controller;
            Global = global;
            Name = global ? "GP" : "EP";
            x = GC.AllocateArray<uint>(global ? 4096 : 3072, pinned: true);
            y = GC.AllocateArray<uint>(global ? 2048 : 256, pinned: true);
            mixLength = global ? 1024 : 0;
            fixed (uint* r = R, a = x, b = y, program = p)
            {
                Reg = r; xp = a; yp = b; pp = program;
                // GP X:$0C00 and X:$1400 are aliases of the same 1024 words.
                // Both the native X RAM path and the VP/DMA mix aperture use this storage.
                mp = global ? a + 0xC00 : null;
            }
            Reset();
        }

        public void Wake()
        {
            runState.Waiting = false;
        }
        // DSP word addresses, not x86 byte addresses. X/Y/P memory selection is explicit.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read(int space, uint address, out uint value)
        {
            value = 0;
            address &= 0xFFFFFF;
            switch (space)
            {
                case 0:
                    if (address < x.Length)
                    {
                        value = xp[address];
                        return 0;
                    }
                    if (address - 0x1400 < (uint)mixLength)
                    {
                        value = mp[address - 0x1400];
                        return 0;
                    }
                    if (address >= 0xFFFF80)
                    {
                        if (address == 0xFFFFC5)
                        {
                            value = runState.FrameStatus;
                            return 0;
                        }
                        return apu.DSPRead(this, address, out value);
                    }
                    return -2;
                case 1:
                    if (address < y.Length)
                    {
                        value = yp[address];
                        return 0;
                    }
                    return -2;
                case 2:
                    if (address < p.Length)
                    {
                        value = pp[address];
                        return 0;
                    }
                    return -2;
                default:
                    return -2;
            }
        }

        // Words [address, address+count) of X (data or mix buffer) or Y when they
        // all lie in one plain memory range: Read/Write there have no side
        // effects beyond the 24-bit store. Null for P, peripherals or a split.
        internal uint* DataSpan(int space, uint address, uint count)
        {
            if (count == 0 || address > 0xFFFFFF || count > 0x1000000 - address) return null;
            switch (space)
            {
                case 0:
                    if (address + count <= (uint)x.Length) return xp + address;
                    if (address >= 0x1400 && address - 0x1400 + count <= (uint)mixLength) return mp + (address - 0x1400);
                    return null;
                case 1:
                    return address + count <= (uint)y.Length ? yp + address : null;
                default:
                    return null;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Write(int space, uint address, uint value)
        {
            value &= 0xFFFFFF;
            address &= 0xFFFFFF;
            switch (space)
            {
                case 0:
                    if (address < x.Length)
                    {
                        xp[address] = value;
                        return 0;
                    }
                    if (address - 0x1400 < (uint)mixLength)
                    {
                        mp[address - 0x1400] = value;
                        return 0;
                    }
                    if (address >= 0xFFFF80)
                    {
                        if (address == 0xFFFFC4)
                        {
                            if ((value & 1) != 0)
                                FinishFrame();
                            return 0;
                        }
                        if (address == 0xFFFFC5)
                        {
                            runState.FrameStatus &= ~value;
                            return 0;
                        }
                        return apu.DSPWrite(this, address, value);
                    }
                    return -2;
                case 1:
                    if (address < y.Length)
                    {
                        yp[address] = value;
                        return 0;
                    }
                    return -2;
                case 2:
                    if (address >= p.Length)
                        return -2;
                    if (pp[address] != value)
                    {
                        pp[address] = value;
                        if (nativeContext != null) nativeContext->ProgramVersion++;
                        InvalidateNative(address);
                        cache[address].Valid = false;
                        if (address != 0)
                            cache[address - 1].Valid = false;
                    }
                    return 0;
                default:
                    return -2;
            }
        }
        // The host aperture is expressed in bytes; each word occupies a 32-bit slot.
        internal int ReadMemory(uint address, out uint value)
        {
            if (address < 0x4000)
                return Read(0, address >> 2, out value);
            if (address >= 0x5000 && address < 0x6000 && Global)
                return Read(0, 0x1400 + ((address - 0x5000) >> 2), out value);
            if (address >= 0x6000 && address < 0xA000)
                return Read(1, (address - 0x6000) >> 2, out value);
            if (address >= 0xA000 && address < 0xE000)
                return Read(2, (address - 0xA000) >> 2, out value);
            value = 0;
            return -2;
        }

        internal int WriteMemory(uint address, uint value)
        {
            if (address < 0x4000)
                return Write(0, address >> 2, value);
            if (address >= 0x5000 && address < 0x6000 && Global)
                return Write(0, 0x1400 + ((address - 0x5000) >> 2), value);
            if (address >= 0x6000 && address < 0xA000)
                return Write(1, (address - 0x6000) >> 2, value);
            if (address >= 0xA000 && address < 0xE000)
                return Write(2, (address - 0xA000) >> 2, value);
            return -2;
        }
    }
}
