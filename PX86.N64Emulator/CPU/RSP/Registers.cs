using RSPAssembly = PX86.RSP;
using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        private readonly SP sp;
        internal SP Controller => sp;
        // All architectural state is native (RspState), so the recompiler's code and
        // this interpreter address the same registers.
        internal readonly RspState* State = (RspState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(RspState));
        private readonly uint* gpr;
        private readonly ushort* vector;
        // SP IMEM contains 1,024 instruction words. Raw32 is checked on every
        // fetch so CPU writes and SP DMA automatically refresh changed code.
        internal readonly RSPAssembly.ICacheEntry* instructionCache =
            (RSPAssembly.ICacheEntry*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(1024, (nuint)sizeof(RSPAssembly.ICacheEntry));
        private readonly delegate* managed<RSP, ref RSPAssembly.ICacheEntry, void>[] execTable = new delegate* managed<RSP, ref RSPAssembly.ICacheEntry, void>[RSPAssembly.InstructionCount];
        private int executed;
        private int sliceLimit;
        private int faultCode;
        public uint FaultPC;
        public uint FaultInstruction;
        public int FaultIndex;

        // A failure of the recompiler's run, reported as the interpreter reports its own.
        internal void RecordFault(uint pc, int index)
        {
            FaultPC = pc & 0xffc;
            FaultInstruction = *(uint*)(PX86.N64Emulator.Memory.RAM.SPIMEMPtr + (pc & 0xffc));
            FaultIndex = index;
        }
        // The recompiler's native loop (JITx86_RSP.InitializeX86Chain): RunX's contract.
        public delegate* unmanaged<long, long> RunX86Chain;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct RspState
        {
            public fixed uint Gpr[32];
            public fixed ushort Vector[32 * 8];
            // The 48-bit accumulator as the vector unit holds it: three 8 x 16-bit
            // slices (bits 47-32, 31-16, 15-0 of each lane).
            public fixed ushort AccHigh[8];
            public fixed ushort AccMid[8];
            public fixed ushort AccLow[8];
            public ushort Vco;
            public ushort Vcc;
            public byte Vce;
            public byte DividerHigh;
            public byte IsBranching;
            // Set by an RDP submission (MTC0 DPC_END): the recompiler's run stops after it.
            public byte Stop;
            public uint BranchTarget;
            public int DividerInput;
            public int DividerResult;
            // SP_PC and SP_STATUS (HWController.SP's PC and Status).
            public uint PC;
            public uint Status;
            // Previous two issue stages: delayed scalar destination mask;
            // bit zero records a load because GPR zero never has a dependency.
            public uint ScalarStage0;
            public uint ScalarStage1;
            // Recompiled vector instructions' spill space (not architectural state).
            public fixed ushort VectorScratch[4 * 8];
        }

        // A lane of the accumulator as the signed 48-bit value the interpreter computes with.
        internal static long AccumulatorValue(RspState* s, int lane) =>
            ((long)(short)s->AccHigh[lane] << 32) | ((long)s->AccMid[lane] << 16) | s->AccLow[lane];

        private long ReadAccumulator(int lane) => AccumulatorValue(State, lane);

        private void WriteAccumulator(int lane, long value)
        {
            State->AccLow[lane] = (ushort)value;
            State->AccMid[lane] = (ushort)(value >> 16);
            State->AccHigh[lane] = (ushort)(value >> 32);
        }
    }
}
