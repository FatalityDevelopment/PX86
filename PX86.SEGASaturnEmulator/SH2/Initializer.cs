using System.Runtime.InteropServices;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(slave ? RAM.SH2_SLAVE_REGISTERS : RAM.SH2_MASTER_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            runState->GlobalMaxIndex = -1;
            InitializeExecTable();
            InitICache();
        }
    }
}
