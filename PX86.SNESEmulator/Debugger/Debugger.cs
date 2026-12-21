using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.Debugger
{
    // S-CPU work-RAM access only. PPU memory and SMP ARAM are separate address spaces.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = S-CPU, 1 = SMP, 2 = GSU. Preserve the supplied addresses.
        internal static readonly Dictionary<uint, (byte Type, byte Flags)>[] BreakPoints = [new(), new(), new()];

        internal static SCPU.SCPU? scpu;
        internal static SMP.SMP? smp;
        internal static GSU.GSUProcessor? gsu;

        public static bool CpuStep(int cpuIndex)
        {
            if (cpuIndex == 0)
                return scpu != null && scpu.runState != null && scpu.Exec1() == 0;
            if (cpuIndex == 1)
                return smp != null && smp.runState != null && smp.Exec1() == 0;
            if (cpuIndex == 2)
                return gsu != null && gsu.Exec1() == 0;

            return false;
        }

        // Match PS2: skip the current instruction without executing it.
        public static void CpuStepOver(int cpuIndex)
        {
            switch (cpuIndex)
            {
                case 0 when scpu != null && scpu.runState != null:
                {
                    uint address = scpu.Position;
                    MapEntry mapping = scpu.bus.table[address >> 12];
                    if (mapping.mem8 == null || mapping.size == 0)
                        return;

                    int offset = (mapping.pBase + (int)(address & 0xfff)) % mapping.size;
                    byte opcode = mapping.mem8[offset];
                    int width = W65C816.DecodeTable[opcode].Width;
                    switch (opcode)
                    {
                        case 0x09: case 0x29: case 0x49: case 0x69:
                        case 0x89: case 0xA9: case 0xC9: case 0xE9:
                            width = (*scpu.P & SCPU.SCPU.FLAG_M) != 0 ? 2 : 3;
                            break;
                        case 0xA0: case 0xA2: case 0xC0: case 0xE0:
                            width = (*scpu.P & SCPU.SCPU.FLAG_X) != 0 ? 2 : 3;
                            break;
                    }

                    scpu.GPr[SCPU.SCPU.PC].u16 += (ushort)width;
                    // RunX/Exec1 select the physical WRAM index from the new PC.
                    scpu.runState->GlobalIndex = uint.MaxValue;
                    break;
                }
                case 1 when smp != null && smp.runState != null:
                {
                    ushort address = smp.GPr[SMP.SMP.PC].u16;
                    if (address >= 0xf0 && address <= 0xff)
                        return;
                    byte opcode = smp.bus.AudioIPL && address >= 0xffc0
                        ? SMP.SMP.IPLROM[address & 63] : RAM.ARAM[address];
                    smp.GPr[SMP.SMP.PC].u16 += SPC700.DecodeTable[opcode].Width;
                    smp.runState->GlobalIndex = smp.GPr[SMP.SMP.PC].u16;
                    break;
                }
                case 2 when gsu != null && gsu.GPr != null:
                {
                    int context = ((gsu.status & GSU.GSUProcessor.FlagB) != 0 ? 0x400 : 0)
                        | (gsu.status & 0x300) | gsu.pipeline;
                    int width = PX86.GSU.DecodeTable[context].Width;
                    if (width == 0)
                        return;

                    // R15 already points one byte beyond the pipelined opcode.
                    ushort nextOpcode = (ushort)(gsu.GPr[15].u16 + width - 1);
                    int offset = (ushort)(nextOpcode - gsu.cacheBase);
                    if (offset < 512 && gsu.cacheValid[offset >> 4])
                    {
                        gsu.pipeline = gsu.cache[offset];
                    }
                    else
                    {
                        uint scratch = gsu.GPr[GSU.GSUProcessor.TMP].u32;
                        gsu.bus.Read_GSU(gsu, ((uint)gsu.programBank << 16) | nextOpcode, GSU.GSUProcessor.TMP, 8);
                        gsu.pipeline = (byte)gsu.GPr[GSU.GSUProcessor.TMP].u16;
                        gsu.GPr[GSU.GSUProcessor.TMP].u32 = scratch;
                    }
                    gsu.GPr[15].u16 += (ushort)width;
                    break;
                }
            }
        }

        public static bool ReapplyBreakpoints()
        {
            // Keep the managed records across reset. CPU breakpoint setters are not implemented yet.
            lock (BreakPointLock)
            {
                foreach (var breakpoints in BreakPoints)
                {
                    if (breakpoints.Count != 0)
                        return false;
                }
            }
            return true;
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, uint vAddr, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            // Management only; installing the CPU breakpoint remains unwired.
            lock (BreakPointLock)
                BreakPoints[cpuIndex][vAddr] = (bpType, bpFlags);

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, uint vAddr)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                return BreakPoints[cpuIndex].Remove(vAddr);
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
                BreakPoints[cpuIndex].Clear();

            return true;
        }

        public static byte[] Read(uint address, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || address > 0xffffff)
                return [];

            uint bank = address >> 16;
            uint offset = address & 0xffff;
            if (bank is 0x7e or 0x7f)
                offset = address - 0x7e0000;
            else if ((bank & 0x7f) < 0x40 && offset + length <= 0x2000)
                offset = address & 0x1fff;
            else
                return [];

            if (offset + length > RAM.SIZE_WRAM)
                return [];
            return new ReadOnlySpan<byte>(RAM.WRAM + (int)offset, length).ToArray();
        }

        public static bool Write(uint address, byte[] data, byte length)
        {
            if (length is not (1 or 2 or 4 or 8) || data == null || data.Length != length || address > 0xffffff)
                return false;

            uint bank = address >> 16;
            uint offset = address & 0xffff;
            if (bank is 0x7e or 0x7f)
                offset = address - 0x7e0000;
            else if ((bank & 0x7f) < 0x40 && offset + length <= 0x2000)
                offset = address & 0x1fff;
            else
                return false;

            if (offset + length > RAM.SIZE_WRAM)
                return false;
            // S-CPU instruction reuse already checks the current opcode/operands.
            data.CopyTo(new Span<byte>(RAM.WRAM + (int)offset, length));
            return true;
        }

        // Remaining access: bank-aware disassembly with live M/X widths, auxiliary
        // memory and I/O snapshots. Managed breakpoints still need CPU installers.
    }
}
