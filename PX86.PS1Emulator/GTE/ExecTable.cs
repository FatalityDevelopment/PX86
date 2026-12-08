using Processor = PX86.PS1Emulator.CPU.CPU;
using ICacheEntry = PX86.GTE.ICacheEntry;
using GTEAsm = PX86.GTE;

namespace PX86.PS1Emulator.GTE
{
    public unsafe partial class GTE
    {
        public delegate*<Processor, GTE, ref ICacheEntry, int>[] ExecTable = null!;

        public void InitializeExecTable()
        {
            ExecTable = new delegate*<Processor, GTE, ref ICacheEntry, int>[GTEAsm.Instructions.Length];
            ExecTable[GTEAsm.OpIndexes.ASM_AVSZ3] = &_ASM_AVSZ3;
            ExecTable[GTEAsm.OpIndexes.ASM_AVSZ4] = &_ASM_AVSZ4;
            ExecTable[GTEAsm.OpIndexes.ASM_BC2F] = &_ASM_BC2F;
            ExecTable[GTEAsm.OpIndexes.ASM_BC2T] = &_ASM_BC2T;
            ExecTable[GTEAsm.OpIndexes.ASM_CC] = &_ASM_CC;
            ExecTable[GTEAsm.OpIndexes.ASM_CDP] = &_ASM_CDP;
            ExecTable[GTEAsm.OpIndexes.ASM_CFC2] = &_ASM_CFC2;
            ExecTable[GTEAsm.OpIndexes.ASM_CTC2] = &_ASM_CTC2;
            ExecTable[GTEAsm.OpIndexes.ASM_DCPL] = &_ASM_DCPL;
            ExecTable[GTEAsm.OpIndexes.ASM_DPCS] = &_ASM_DPCS;
            ExecTable[GTEAsm.OpIndexes.ASM_DPCT] = &_ASM_DPCT;
            ExecTable[GTEAsm.OpIndexes.ASM_GPF] = &_ASM_GPF;
            ExecTable[GTEAsm.OpIndexes.ASM_GPL] = &_ASM_GPL;
            ExecTable[GTEAsm.OpIndexes.ASM_INTPL] = &_ASM_INTPL;
            ExecTable[GTEAsm.OpIndexes.ASM_LWC2] = &_ASM_LWC2;
            ExecTable[GTEAsm.OpIndexes.ASM_MFC2] = &_ASM_MFC2;
            ExecTable[GTEAsm.OpIndexes.ASM_MTC2] = &_ASM_MTC2;
            ExecTable[GTEAsm.OpIndexes.ASM_MVMVA] = &_ASM_MVMVA;
            ExecTable[GTEAsm.OpIndexes.ASM_NCCS] = &_ASM_NCCS;
            ExecTable[GTEAsm.OpIndexes.ASM_NCCT] = &_ASM_NCCT;
            ExecTable[GTEAsm.OpIndexes.ASM_NCDS] = &_ASM_NCDS;
            ExecTable[GTEAsm.OpIndexes.ASM_NCDT] = &_ASM_NCDT;
            ExecTable[GTEAsm.OpIndexes.ASM_NCLIP] = &_ASM_NCLIP;
            ExecTable[GTEAsm.OpIndexes.ASM_NCS] = &_ASM_NCS;
            ExecTable[GTEAsm.OpIndexes.ASM_NCT] = &_ASM_NCT;
            ExecTable[GTEAsm.OpIndexes.ASM_OP] = &_ASM_OP;
            ExecTable[GTEAsm.OpIndexes.ASM_RTPS] = &_ASM_RTPS;
            ExecTable[GTEAsm.OpIndexes.ASM_RTPT] = &_ASM_RTPT;
            ExecTable[GTEAsm.OpIndexes.ASM_SQR] = &_ASM_SQR;
            ExecTable[GTEAsm.OpIndexes.ASM_SWC2] = &_ASM_SWC2;
        }
    }
}
