using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // AICA sound block: register file, timers, interrupt routing to Holly and the
    // ARM7, the ARM7 itself and the sound generator (Slots.cs).
    public sealed unsafe partial class AICA
    {
        private readonly HWController hw;
        private readonly byte[] registers = new byte[0x8000];
        private ushort mcieb, mcipd, scieb, scipd;
        private readonly ushort[] timerControl = new ushort[3];
        private readonly ulong[] timerBase = new ulong[3];   // sample index when the counter held its value
        private readonly byte[] timerStart = new byte[3];
        public bool ArmReset { get; private set; } = true;

        public AICA(HWController hw)
        {
            this.hw = hw;
        }

        // Wave memory as the bytes the voices and the effects DSP address.
        private static readonly byte* WaveRam = (byte*)RAM.AICA_RAM;

        //================================================================ ARM7 execution
        // The sound CPU's clocks for the SH4 clocks of each slice; the run loop executes them.
        private const ulong ArmClock = 22_579_200;             // ARM clocks per second
        private ulong armPhase;
        private long armOverrun;                                // clocks the last opcode ran past its slice
        private ushort scilv0, scilv1, scilv2;
        private int armLevel;
        // SH4 clock of the next timer overflow interrupt (MaxValue: none).
        private ulong timerDue = ulong.MaxValue;
        private bool dmaActive;

        // ARM clocks due for a slice of SH4 clocks: none while the ARM7 is held in reset.
        public long ArmCycles(long cycles)
        {
            if (ArmReset) return 0;
            ulong numerator = (ulong)cycles * ArmClock + armPhase;
            armPhase = numerator % 200_000_000UL;
            return (long)(numerator / 200_000_000UL) - armOverrun;
        }

        // The last opcode runs to its end: what it ran past the slice comes off the next one.
        public void ArmRan(long budget, long ran)
        {
            if (!ArmReset) armOverrun = budget > 0 ? ran - budget : -budget;
        }

        // Timers and output samples for the elapsed SH4 clocks.
        public void Advance(long cycles)
        {
            if (hw.sh4.runState->Cycle >= timerDue)
            {
                timerDue = ulong.MaxValue;
                for (int t = 0; t < 3; t++) SyncTimer(t);
                hw.holly.SetExternal(Holly.EXT_AICA, (mcieb & mcipd) != 0);
                UpdateArmInterrupt();
                ScheduleTimers();
            }
            samplePhase += (ulong)cycles * SampleRate;
            while (samplePhase >= 200_000_000UL)
            {
                samplePhase -= 200_000_000UL;
                RunSample();
            }
        }

        // FIQ level: the lowest pending enabled source selects its SCILV bits.
        private void UpdateArmInterrupt()
        {
            for (int t = 0; t < 3; t++) SyncTimer(t);
            int pending = scieb & scipd;
            int level = 0;
            for (int bit = 0; bit < 11; bit++)
            {
                if ((pending & (1 << bit)) == 0) continue;
                int slot = Math.Min(bit, 7);
                if ((scilv0 & (1 << slot)) != 0) level |= 1;
                if ((scilv1 & (1 << slot)) != 0) level |= 2;
                if ((scilv2 & (1 << slot)) != 0) level |= 4;
                break;
            }
            armLevel = level;
            hw.arm7.runState->FIQLine = level != 0 ? (byte)1 : (byte)0;
        }

        public int ArmRead(uint address, int bits, out uint value)
        {
            uint offset = address & 0x7FFFu;
            if ((offset & ~3u) == 0x2D00u)
            {
                value = (uint)armLevel;
                return 0;
            }
            return Read(address, bits, out value);
        }

        public int ArmWrite(uint address, int bits, uint value)
        {
            uint offset = address & 0x7FFFu;
            if ((offset & ~3u) == 0x2D04u)
            {
                // INTClear: acknowledge the FIQ; the level re-evaluates from SCIPD.
                if ((value & 1) != 0) UpdateArmInterrupt();
                return 0;
            }
            if ((offset & ~3u) == 0x2D00u) return 0;
            return Write(address, bits, value);
        }

        public void Reset()
        {
            Array.Clear(registers);
            mcieb = mcipd = scieb = scipd = 0;
            Array.Clear(timerControl); Array.Clear(timerBase); Array.Clear(timerStart);
            ArmReset = true;
            registers[0x2C00] = 1;
            armPhase = 0; armOverrun = 0;
            scilv0 = scilv1 = scilv2 = 0;
            armLevel = 0;
            timerDue = ulong.MaxValue;
            ResetSlots();
            ResetEffects();
            ResetRTC();
        }

        // 44.1 kHz sample clock from the SH4 clock (200 MHz).
        // Counter value; overflow of any timer sets its pending bit (6 + timer).
        // timerBase is the sample at which the counter held timerStart.
        private byte SyncTimer(int t)
        {
            int prescale = (timerControl[t] >> 8) & 7;
            ulong ticks = ((hw.sh4.runState->Cycle * 441UL / 2_000_000UL) - timerBase[t]) >> prescale;
            if (ticks == 0) return timerStart[t];
            ulong total = timerStart[t] + ticks;
            timerBase[t] += ticks << prescale;
            timerStart[t] = (byte)total;
            if (total > 0xFF)
            {
                ushort bit = (ushort)(1 << (6 + t));
                mcipd |= bit;
                scipd |= bit;
            }
            return timerStart[t];
        }

        private void ScheduleTimers()
        {
            ulong next = ulong.MaxValue;
            for (int t = 0; t < 3; t++)
            {
                ushort bit = (ushort)(1 << (6 + t));
                bool main = (mcieb & bit) != 0 && (mcipd & bit) == 0;
                bool sound = (scieb & bit) != 0 && (scipd & bit) == 0;
                if (!main && !sound) continue;
                int prescale = (timerControl[t] >> 8) & 7;
                SyncTimer(t);
                ulong sample = timerBase[t] + ((ulong)(0x100 - timerStart[t]) << prescale);
                ulong due = ((sample * 2_000_000UL + 440UL) / 441UL);
                if (due < next) next = due;
            }
            timerDue = next == ulong.MaxValue ? ulong.MaxValue : Math.Max(next, hw.sh4.runState->Cycle + 1);
        }

        public int Read(uint address, int bits, out uint value)
        {
            uint offset = address & 0x7FFFu;
            value = 0;
            if (bits == 32 || bits == 16)
            {
                value = ReadRegister(offset);
                return 0;
            }
            value = (offset & 1) == 0 ? ReadRegister(offset) & 0xFFu : ReadRegister(offset & ~1u) >> 8;
            return 0;
        }

        private uint ReadRegister(uint offset)
        {
            if (offset >= 0x4000 && offset < 0x4500) StoreEffects();
            switch (offset)
            {
                case 0x2800: return (uint)(((ushort)(registers[0x2800] | registers[0x2800 + 1] << 8)) & ~0xF0) | 0x10u; // VER = 1
                case 0x2808: return 0x0900u | (uint)(((ushort)(registers[0x2808] | registers[0x2808 + 1] << 8)) & 0xFF); // MIDI in/out buffers empty
                case 0x2890: case 0x2894: case 0x2898:
                {
                    int t = (int)((offset - 0x2890) >> 2);
                    return (uint)(timerControl[t] & 0x0700) | SyncTimer(t);
                }
                case 0x289C: return scieb;
                case 0x28A8: return scilv0;
                case 0x28AC: return scilv1;
                case 0x28B0: return scilv2;
                case 0x28A0: for (int t = 0; t < 3; t++) SyncTimer(t); return scipd;
                case 0x28B4: return mcieb;
                case 0x28B8: for (int t = 0; t < 3; t++) SyncTimer(t); return mcipd;
                case 0x2810:
                {
                    // Slot monitor (MSLC): LP (cleared by the read), SGC envelope phase, EG level.
                    int slot = (registers[0x280D]) & 63;
                    uint monitor = (loopEnd[slot] ? 0x8000u : 0u) | (uint)envelopePhase[slot] << 13 | (uint)Math.Min(0x1FFF, envelopeLevel[slot] << 3);
                    loopEnd[slot] = false;
                    return monitor;
                }
                case 0x2814: return currentAddress[registers[0x280D] & 63] & 0xFFFFu;
                case 0x2C00: return (uint)(((ushort)(registers[0x2C00] | registers[0x2C00 + 1] << 8)) & ~1) | (ArmReset ? 1u : 0u);
            }
            return ((ushort)(registers[(offset & ~1u)] | registers[(offset & ~1u) + 1] << 8));
        }

        public int Write(uint address, int bits, uint value)
        {
            uint offset = address & 0x7FFFu;
            if (bits == 8)
            {
                // Byte writes merge into the 16-bit register.
                uint aligned = offset & ~1u;
                if (aligned >= 0x4000 && aligned < 0x4500) StoreEffects();
                uint current = ((ushort)(registers[aligned] | registers[aligned + 1] << 8));
                value = (offset & 1) == 0 ? (current & 0xFF00u) | (value & 0xFF) : (current & 0x00FFu) | (value & 0xFF) << 8;
                offset = aligned;
            }
            return WriteRegister(offset, value & 0xFFFFu);
        }

        private int WriteRegister(uint offset, uint value)
        {
            if (offset >= 0x3000 && offset < 0x3C00) programStale = true;
            else if (offset >= 0x4000 && offset < 0x4500) StoreEffects();
            switch (offset)
            {
                case 0x2890: case 0x2894: case 0x2898:
                {
                    int t = (int)((offset - 0x2890) >> 2);
                    SyncTimer(t);
                    timerControl[t] = (ushort)(value & 0x07FF);
                    timerStart[t] = (byte)value;
                    timerBase[t] = (hw.sh4.runState->Cycle * 441UL / 2_000_000UL);
                    ScheduleTimers();
                    return 0;
                }
                case 0x289C: scieb = (ushort)(value & 0x07FF); UpdateArmInterrupt(); ScheduleTimers(); return 0;
                case 0x28A0:
                    // Only the software interrupt (bit 5) can be set from the bus.
                    if ((value & 0x20) != 0) scipd |= 0x20;
                    UpdateArmInterrupt();
                    return 0;
                case 0x28A4: for (int t = 0; t < 3; t++) SyncTimer(t); scipd &= (ushort)~value; UpdateArmInterrupt(); ScheduleTimers(); return 0;
                case 0x28A8: scilv0 = (ushort)(value & 0xFF); UpdateArmInterrupt(); return 0;
                case 0x28AC: scilv1 = (ushort)(value & 0xFF); UpdateArmInterrupt(); return 0;
                case 0x28B0: scilv2 = (ushort)(value & 0xFF); UpdateArmInterrupt(); return 0;
                case 0x28B4:
                    mcieb = (ushort)(value & 0x07FF);
                    hw.holly.SetExternal(Holly.EXT_AICA, (mcieb & mcipd) != 0);
                    ScheduleTimers();
                    return 0;
                case 0x28B8:
                    if ((value & 0x20) != 0) mcipd |= 0x20;
                    hw.holly.SetExternal(Holly.EXT_AICA, (mcieb & mcipd) != 0);
                    return 0;
                case 0x28BC:
                    for (int t = 0; t < 3; t++) SyncTimer(t);
                    mcipd &= (ushort)~value;
                    hw.holly.SetExternal(Holly.EXT_AICA, (mcieb & mcipd) != 0);
                    ScheduleTimers();
                    return 0;
                case 0x2C00:
                {
                    bool reset = (value & 1) != 0;
                    if (!reset && ArmReset)
                    {
                        // Leaving reset starts the ARM at its reset vector.
                        hw.arm7.Reset();
                        armPhase = 0; armOverrun = 0;
                        UpdateArmInterrupt();
                    }
                    ArmReset = reset;
                    break;
                }
                case 0x288C:
                {
                    registers[offset] = (byte)value;
                    registers[offset + 1] = (byte)(value >> 8);
                    if ((value & 1) == 0 || dmaActive) return 0;
                    // Register DMA between wave memory (DMEA) and the register window
                    // (DRGA), DLG bytes in 32-bit units; DDIR 1 = registers to memory,
                    // DGATE transfers zeros. Completes at once with the DMA interrupt.
                    dmaActive = true;
                    uint memory = (uint)((registers[0x2881] >> 1) & 0x7F) << 16 | (uint)(registers[0x2884] | registers[0x2885] << 8) & 0xFFFCu;
                    uint register = (uint)(registers[0x2888] | registers[0x2889] << 8) & 0x7FFCu;
                    bool gate = (registers[0x2889] & 0x80) != 0;
                    bool toMemory = (value & 0x8000) != 0;
                    uint length = value & 0x7FFCu;
                    int result = 0;
                    for (uint n = 0; n < length && result >= 0; n += 2)
                    {
                        uint at = (memory + n) & 0x1FFFFEu;
                        uint regOffset = (register + n) & 0x7FFEu;
                        if (toMemory)
                        {
                            uint data = gate ? 0u : ReadRegister(regOffset);
                            hw.arm7.InvalidateCacheRange(at, 2);
                            WaveRam[at] = (byte)data;
                            WaveRam[at + 1] = (byte)(data >> 8);
                        }
                        else
                            result = WriteRegister(regOffset, gate ? 0u : (uint)(WaveRam[at] | WaveRam[at + 1] << 8));
                    }
                    registers[0x288C] &= 0xFE;
                    dmaActive = false;
                    scipd |= 0x10;
                    mcipd |= 0x10;
                    UpdateArmInterrupt();
                    hw.holly.SetExternal(Holly.EXT_AICA, (mcieb & mcipd) != 0);
                    return result;
                }
            }
            registers[offset] = (byte)value;
            registers[offset + 1] = (byte)(value >> 8);
            // A microprogram makes the effects DSP run.
            if (offset >= 0x3400 && offset < 0x3C00 && value != 0) dspRunning = true;
            // KYONEX executes the key bits of every slot at the next sample; it is not stored.
            if (offset < 0x2000 && (offset & 0x7F) == 0)
            {
                if ((value & 0x8000) != 0) keyExecute = true;
                registers[offset + 1] &= 0x7F;
            }
            return 0;
        }

        //================================================================ RTC 0x00710000
        // Seconds since 1950-01-01 00:00, counted from the SH4 clock.
        private uint rtcSeconds;
        private ulong rtcCycle;
        private bool rtcWriteEnable;

        private void ResetRTC()
        {
            DateTime epoch = new(1950, 1, 1, 0, 0, 0, DateTimeKind.Local);
            rtcSeconds = (uint)Math.Max(0, (DateTime.Now - epoch).TotalSeconds);
            rtcCycle = hw.sh4.runState->Cycle;
            rtcWriteEnable = false;
        }

        public int ReadRTC(uint address, int bits, out uint value)
        {
            // Three 16-bit registers in 32-bit slots, repeated through the 64 KiB window;
            // the unused fourth slot reads 0. A byte read takes the addressed half.
            value = ((address >> 2) & 3) switch
            {
                0 => (rtcSeconds + (uint)((hw.sh4.runState->Cycle - rtcCycle) / 200_000_000UL)) >> 16,
                1 => (rtcSeconds + (uint)((hw.sh4.runState->Cycle - rtcCycle) / 200_000_000UL)) & 0xFFFF,
                2 => rtcWriteEnable ? 1u : 0u,
                _ => 0u
            };
            if (bits == 8) value = (address & 1) == 0 ? value & 0xFF : (value >> 8) & 0xFF;
            return 0;
        }

        public int WriteRTC(uint address, int bits, uint value)
        {
            // With EN set each half is written as it arrives (the 1 Hz divider restarts);
            // the high half write ends the write and clears EN.
            uint now = rtcSeconds + (uint)((hw.sh4.runState->Cycle - rtcCycle) / 200_000_000UL);
            switch ((address >> 2) & 3)
            {
                case 0:
                    if (!rtcWriteEnable) return 0;
                    rtcSeconds = (now & 0xFFFFu) | (value & 0xFFFF) << 16;
                    rtcCycle = hw.sh4.runState->Cycle;
                    rtcWriteEnable = false;
                    return 0;
                case 1:
                    if (!rtcWriteEnable) return 0;
                    rtcSeconds = (now & 0xFFFF0000u) | (value & 0xFFFF);
                    rtcCycle = hw.sh4.runState->Cycle;
                    return 0;
                case 2:
                    rtcWriteEnable = (value & 1) != 0;
                    return 0;
            }
            return 0;
        }
    }
}
