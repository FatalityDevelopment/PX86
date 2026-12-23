using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.Debugger
{
    // S-CPU work-RAM access only. PPU memory and SMP ARAM are separate address spaces.
    public static unsafe class Debugger
    {
        internal static readonly object BreakPointLock = new();
        // CPU selectors: 0 = S-CPU, 1 = SMP, 2 = GSU. Preserve the supplied addresses.
        // CPU selectors: 0 = S-CPU, 1 = SMP, 2 = GSU. Keyed (ulong)space << 32 | address: space 0 =
        // a CPU address; 2 = ROM, 3 = WRAM, 4 = SRAM (S-CPU), 5 = ARAM, 6 = the IPL ROM (SMP),
        // 7 = ROM, 8 = SRAM (GSU) offsets (Grpc.Spaces index + 1).
        internal static readonly Dictionary<ulong, (byte Type, byte Flags)>[] BreakPoints = [new(), new(), new()];

        internal static SCPU.SCPU? scpu;
        internal static SMP.SMP? smp;
        internal static GSU.GSUProcessor? gsu;

        public static bool CpuStep(int cpuIndex)
        {
            if (Pending) ApplyRequests();
            if (MemoryWatches.Dirty) MemoryWatches.Apply();
            // A memory watch stop held after its instruction: the step reports only its own hit.
            MemoryWatches.ClearHit();
            bool stepped = cpuIndex switch
            {
                0 => scpu != null && scpu.runState != null && scpu.Exec1() == 0,
                1 => smp != null && smp.runState != null && smp.Exec1() == 0,
                2 => gsu != null && gsu.Exec1() == 0,
                _ => false
            };
            MemoryWatches.Stops();
            return stepped;
        }

        // Something for the emulation thread between two slices: a trace that starts or ends, a
        // save to write.
        internal static volatile bool Pending;
        private static TaskCompletionSource? flush;

        internal static void ApplyRequests()
        {
            Pending = false;
            Trace.Apply();
            if (Interlocked.Exchange(ref flush, null) is not { } request) return;
            try
            {
                scpu?.bus.cartridge.WriteSave(true);
                request.SetResult();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { request.SetException(error); }
        }

        // The save written to its file, by the emulation thread while it runs; here while it does not.
        internal static void FlushSave()
        {
            TaskCompletionSource request = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Program.instance?.running == true)
            {
                flush = request;
                Pending = true;
                for (int i = 0; i < 100; i++)
                {
                    if (Task.WaitAny([request.Task], 20) == 0)
                    {
                        request.Task.GetAwaiter().GetResult();
                        return;
                    }
                    if (!Program.instance?.running == true) break;
                }
                // Taken after all: wait for it. Otherwise it is this thread's again.
                if (Interlocked.CompareExchange(ref flush, null, request) != request)
                {
                    request.Task.GetAwaiter().GetResult();
                    return;
                }
                if (Program.instance?.running == true) throw new InvalidOperationException("The console is busy: try again");
            }
            scpu?.bus.cartridge.WriteSave(true);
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
                    // The boot service is not code to skip through.
                    if (smp.bus.AudioIPL && address >= 0xffc0)
                        return;
                    byte opcode = RAM.ARAM[address];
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
                    gsu.PipelineAddress = ((uint)gsu.programBank << 16) | nextOpcode;
                    gsu.GPr[15].u16 += (ushort)width;
                    break;
                }
            }
        }

        // Sets (type 0 clears) one record in a breakpoint cache. False: nothing executes there.
        private static bool Install(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            uint address = (uint)key;
            int space = (int)(key >> 32);
            if (cpuIndex == 0 && scpu != null)
            {
                var cartridge = scpu.bus.cartridge;
                return space switch
                {
                    0 => address < 1 << 24 && scpu.SetBreakpoint(address, bpType, bpFlags),
                    2 => address < (uint)cartridge.ROMSize && scpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_ROM + (int)address, bpType, bpFlags),
                    3 => address < RAM.SIZE_WRAM && scpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_WRAM + (int)address, bpType, bpFlags),
                    4 => address < (uint)cartridge.SRAMSize && scpu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_SRAM + (int)address, bpType, bpFlags),
                    _ => false
                };
            }
            if (cpuIndex == 1 && smp != null)
                return space switch
                {
                    0 => address <= 0xFFFF && smp.SetBreakpoint(address, bpType, bpFlags),
                    5 => address < RAM.SIZE_ARAM && smp.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_ARAM + (int)address, bpType, bpFlags),
                    6 => address < 0x40 && smp.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_IPL + (int)address, bpType, bpFlags),
                    _ => false
                };
            if (cpuIndex == 2 && gsu != null)
            {
                var cartridge = gsu.bus.cartridge;
                return space switch
                {
                    0 => address < 1 << 24 && gsu.SetBreakpoint(address, bpType, bpFlags),
                    7 => address < (uint)cartridge.ROMSize && gsu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_GSU_ROM + (int)address, bpType, bpFlags),
                    8 => address < (uint)cartridge.SRAMSize && gsu.SetPhysicalBreakpoint(Memory.MemoryLayout.BREAKPOINT_GSU_SRAM + (int)address, bpType, bpFlags),
                    _ => false
                };
            }
            return false;
        }

        // A launch emptied the caches: every record goes back in.
        public static bool ReapplyBreakpoints()
        {
            lock (BreakPointLock)
            {
                bool all = true;
                for (int cpu = 0; cpu < BreakPoints.Length; cpu++)
                    foreach (var breakpoint in BreakPoints[cpu])
                        all &= Install(cpu, breakpoint.Key, breakpoint.Value.Type, breakpoint.Value.Flags);
                return all;
            }
        }

        public static int ResetSystem()
        {
            return Program.instance?.Restart() ?? -2;
        }

        public static bool SetBreakPoint(int cpuIndex, ulong key, byte bpType, byte bpFlags)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!Install(cpuIndex, key, bpType, bpFlags))
                    return false;
                BreakPoints[cpuIndex][key] = (bpType, bpFlags);
            }

            return true;
        }

        public static bool ClearBreakPoint(int cpuIndex, ulong key)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                if (!BreakPoints[cpuIndex].Remove(key))
                    return false;
                Install(cpuIndex, key, 0, 0);
                return true;
            }
        }

        public static bool ClearAllBreakPoints(int cpuIndex)
        {
            if ((uint)cpuIndex >= (uint)BreakPoints.Length)
                return false;

            lock (BreakPointLock)
            {
                foreach (ulong key in BreakPoints[cpuIndex].Keys)
                    Install(cpuIndex, key, 0, 0);
                BreakPoints[cpuIndex].Clear();
            }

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
            {
                // The cartridge, by the bus map; registers are not read.
                if (scpu == null || offset + length > 0x10000)
                    return [];
                byte[] bytes = new byte[length];
                for (uint i = 0; i < length; i++)
                {
                    ref MapEntry entry = ref scpu.bus.table[(address + i) >> 12];
                    if (entry.mem8 == null || entry.size == 0)
                        return [];
                    bytes[i] = entry.mem8[(entry.pBase + (int)((address + i) & 0xfff)) % entry.size];
                }
                return bytes;
            }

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
