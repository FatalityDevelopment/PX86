using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;
using Ccn = PX86.SEGADreamcastEmulator.HWController.Ccn;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4 : IDisposable
    {
        public const int R0 = 0, R1 = 1, R2 = 2, R3 = 3;
        public const int R4 = 4, R5 = 5, R6 = 6, R7 = 7;
        public const int R8 = 8, R9 = 9, R10 = 10, R11 = 11;
        public const int R12 = 12, R13 = 13, R14 = 14, R15 = 15;
        public const int PC = 16, PR = 17, GBR = 18, VBR = 19;
        public const int MACH = 20, MACL = 21, SR = 22, SSR = 23;
        public const int SPC = 24, SGR = 25, DBR = 26, FPUL = 27;
        public const int FPSCR = 28, R0_BANK = 29, R1_BANK = 30, R2_BANK = 31;
        public const int R3_BANK = 32, R4_BANK = 33, R5_BANK = 34, R6_BANK = 35;
        public const int R7_BANK = 36, FR0 = 37, FR1 = 38, FR2 = 39;
        public const int FR3 = 40, FR4 = 41, FR5 = 42, FR6 = 43;
        public const int FR7 = 44, FR8 = 45, FR9 = 46, FR10 = 47;
        public const int FR11 = 48, FR12 = 49, FR13 = 50, FR14 = 51;
        public const int FR15 = 52, XF0 = 53, XF1 = 54, XF2 = 55;
        public const int XF3 = 56, XF4 = 57, XF5 = 58, XF6 = 59;
        public const int XF7 = 60, XF8 = 61, XF9 = 62, XF10 = 63;
        public const int XF11 = 64, XF12 = 65, XF13 = 66, XF14 = 67;
        public const int XF15 = 68;
        public const int RegisterCount = 69;

        // SR bits.
        public const uint SR_T = 0x00000001u;
        public const uint SR_S = 0x00000002u;
        public const uint SR_IMASK = 0x000000F0u;
        public const uint SR_Q = 0x00000100u;
        public const uint SR_M = 0x00000200u;
        public const uint SR_FD = 0x00008000u;
        public const uint SR_BL = 0x10000000u;
        public const uint SR_RB = 0x20000000u;
        public const uint SR_MD = 0x40000000u;
        public const uint SR_MASK = 0x700083F3u;

        // FPSCR bits.
        public const uint FPSCR_RM = 0x00000003u;
        public const uint FPSCR_DN = 0x00040000u;
        public const uint FPSCR_PR = 0x00080000u;
        public const uint FPSCR_SZ = 0x00100000u;
        public const uint FPSCR_FR = 0x00200000u;
        public const uint FPSCR_MASK = 0x003FFFFFu;

        public readonly TLB tlb = new(TLB.CPU_SH4);
        private GCHandle registerPin;
        public Register* GPr;
        public RuntimeState* runState;

        public uint Position
        {
            get => unchecked(runState->BaseAddress + (uint)(runState->GlobalIndex * 2));
            set
            {
                ref TLB.MapEntry entry = ref tlb.table[value >> 12];
                GPr[PC].u32 = value;
                runState->GlobalMinIndex = 0;
                runState->FetchFault = 0;
                runState->ICachePtr = IntPtr.Zero;
                runState->ChainStop = true;
                if (entry.ramType == TLB.RAM_TYPE_MMU && (value & 1u) == 0)
                {
                    // Translated fetch: execution stays inside the page it maps to.
                    int code = tlb.hw.ccn.Translate(value, Ccn.AccessFetch, out uint physical, out uint pageMask);
                    if (code == 0) tlb.hw.ccn.MapPage(value, physical, pageMask, false);
                    pageMask &= 0xFFFu;
                    ref TLB.MapEntry target = ref tlb.physical[physical >> 12];
                    if (code != 0 || target.region == 0)
                    {
                        runState->FetchFault = code;
                        runState->BaseAddress = value;
                        runState->GlobalIndex = 0;
                        runState->GlobalMaxIndex = -1;
                        return;
                    }
                    ICache = RegionCaches[target.region];
                    runState->Region = target.region;
                    XCache = RegionXCaches[target.region];
                    Breakpoints = RegionBreakpoints[target.region];
                    execRAM = target.mem16;
                    uint regionOffset = physical - target.vBase;
                    runState->BaseAddress = value - regionOffset;
                    runState->GlobalIndex = (int)(regionOffset >> 1);
                    if (pageMask == 0)
                        runState->GlobalMaxIndex = RegionEntries[target.region] - 1;
                    else
                    {
                        runState->GlobalMinIndex = (int)((regionOffset & ~pageMask) >> 1);
                        runState->GlobalMaxIndex = Math.Min(RegionEntries[target.region] - 1, runState->GlobalMinIndex + (int)(pageMask >> 1));
                    }
                    return;
                }
                int region = entry.region;
                if ((value & 1u) != 0 || region == 0)
                {
                    // Not fetchable: the next fetch resolves this address and faults.
                    runState->BaseAddress = value;
                    runState->GlobalIndex = 0;
                    runState->GlobalMaxIndex = -1;
                    return;
                }

                ICache = RegionCaches[region];
                runState->Region = region;
                XCache = RegionXCaches[region];
                Breakpoints = RegionBreakpoints[region];
                uint offset = value - entry.vBase;
                execRAM = entry.mem16;
                runState->BaseAddress = entry.vBase;
                runState->GlobalIndex = (int)(offset >> 1);
                runState->GlobalMaxIndex = RegionEntries[region] - 1;
            }
        }

        // The boot ROM's system call addresses: five words here, one at 0xE0.
        internal const int SystemCallVectors = 0xB0, SystemCallVectorMenu = 0xE0;

        // A jump to one of the system calls the boot ROM has installed.
        private static bool IsSystemCall(uint target)
        {
            if (target == 0) return false;
            for (int at = SystemCallVectors; at < SystemCallVectors + 20; at += 4)
                if (RAM.MAIN_RAM[at >> 2] == target) return true;
            return RAM.MAIN_RAM[SystemCallVectorMenu >> 2] == target;
        }

        // Enter a loaded boot file with the register state the boot ROM passes on.
        public void ExecBoot(uint entry)
        {
            // The loaded files may replace code the boot ROM ran.
            InvalidateCacheRange(TLB.REGION_MAIN_RAM, 0, RAM.SIZE_MAIN_RAM);
            SetSR(BootLoader.IP.EntrySR);
            SetFPSCR(BootLoader.IP.EntryFPSCR);
            for (int i = R0; i <= R14; i++) GPr[i].u32 = 0;
            GPr[GBR].u32 = BootLoader.IP.EntryGBR;
            GPr[VBR].u32 = BootLoader.IP.EntryVBR;
            GPr[R15].u32 = BootLoader.IP.EntryStack;
            GPr[PR].u32 = entry;
            runState->isBranching = BranchNone;
            runState->InDelay = 0;
            runState->isParked = false;
            Position = entry;
        }

        // The decode slot (region and index) holding the opcode at a virtual address.
        public bool ExecutionSlot(uint address, out int region, out int index)
        {
            if (tlb.Translating)
            {
                region = index = 0;
                if (tlb.hw.ccn.Translate(address, Ccn.AccessPeek, out uint physical, out _) != 0) return false;
                address = physical;
            }
            ref TLB.MapEntry entry = ref (tlb.Translating ? ref tlb.physical[address >> 12] : ref tlb.table[address >> 12]);
            region = entry.region;
            index = (int)((address - entry.vBase) >> 1);
            return region != 0 && (address & 1u) == 0 && (uint)index < (uint)RegionEntries[region];
        }

        public static void DumpMemory(string path)
        {
            File.WriteAllBytes(path + ".bin", RAM.Bytes(RAM.MAIN_RAM));
            File.WriteAllText(path + "_SH4_Registers.txt", instance.regDump());
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"SH4 Memory Dumped: {path}.bin");
        }

        public void Dispose()
        {
            ClearICache();
            JITx86.Detach(this);
            tlb.Dispose();
            NativeMemory.Free(runState);
            runState = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
        }
    }
}
