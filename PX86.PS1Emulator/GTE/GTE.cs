using PX86.PS1Emulator.Memory;
using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.GTE
{
    public unsafe partial class GTE : IDisposable
    {
        internal long CommandCount;

        public void Init()
        {
            registerHandle = GCHandle.Alloc(RAM.GTE_REGISTERS, GCHandleType.Pinned);
            Data = (uint*)registerHandle.AddrOfPinnedObject();
            Control = Data + 32;
            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {
            Array.Clear(RAM.GTE_REGISTERS);
            CommandCount = 0;
        }

        public void Dispose()
        {
            if (registerHandle.IsAllocated)
                registerHandle.Free();
            Data = null;
            Control = null;
        }
    }
}
