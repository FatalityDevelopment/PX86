using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    // AICA sound CPU (ARM7DI, ARMv3, 32-bit modes). It sees the 2 MiB wave memory
    // at 0x00000000 (mirrored up to 0x007FFFFF) and the AICA registers at 0x00800000.
    public unsafe partial class ARM7 : IDisposable
    {
        public const int SP = 13, LR = 14, PC = 15;
        public const uint N = 0x80000000, Z = 0x40000000, C = 0x20000000, V = 0x10000000;
        public const uint I = 0x80, F = 0x40;
        public const uint MODE_USR = 0x10, MODE_FIQ = 0x11, MODE_IRQ = 0x12, MODE_SVC = 0x13, MODE_ABT = 0x17, MODE_UND = 0x1B, MODE_SYS = 0x1F;

        // Register file layout in RAM.CPU_REGISTERS_ARM7.
        internal const int CPSR_SLOT = 16;
        internal const int FIQ_BANK = 17;     // r8_fiq..r14_fiq
        internal const int USR_HIGH = 24;     // r8..r12 while FIQ is active
        internal const int BANK_USR = 29, BANK_SVC = 31, BANK_ABT = 33, BANK_IRQ = 35, BANK_UND = 37; // r13/r14 pairs
        internal const int SPSR_FIQ = 39, SPSR_SVC = 40, SPSR_ABT = 41, SPSR_IRQ = 42, SPSR_UND = 43;
        // Bus transfer registers.
        public const int DATA = 44, TMP = 45;

        public readonly TLB tlb = new(TLB.CPU_ARM7);
        private GCHandle registerPin;
        public Register* GPr;
        public RuntimeState* runState;
        public uint* CPSR;
        // Saved PSR of the current mode (null in User/System).
        internal uint* SPSR
        {
            get => runState->Spsr;
            private set => runState->Spsr = value;
        }
        public string FaultContext { get; private set; } = string.Empty;

        public uint Position => (uint)runState->GlobalIndex << 2;

        // Debugger: the current mode's SPSR (0 in User/System, which have none).
        public uint SavedStatus => SPSR == null ? 0u : *SPSR;

        public bool SetSavedStatus(uint value)
        {
            if (SPSR == null) return false;
            *SPSR = value;
            return true;
        }

        public string regDump()
        {
            System.Text.StringBuilder text = new();
            text.AppendLine($"PC={Position:X8} CPSR={*CPSR:X8} SPSR={SavedStatus:X8}");
            for (int i = 0; i < 15; i++)
                text.Append($"R{i}={GPr[i].u32:X8}").Append((i & 3) == 3 ? '\n' : ' ');
            return text.ToString();
        }

        public static void DumpMemory(string path)
        {
            File.WriteAllBytes(path + ".bin", RAM.Bytes(RAM.AICA_RAM));
            File.WriteAllText(path + "_ARM7_Registers.txt", instance.regDump());
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"ARM7 Memory Dumped: {path}.bin");
        }

        public void Dispose()
        {
            tlb.Dispose();
            NativeMemory.Free(runState);
            runState = null;
            if (registerPin.IsAllocated) registerPin.Free();
            GPr = null;
            CPSR = null;
        }
    }
}
