using System;
using System.Runtime.InteropServices;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP : IDisposable
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;

        public Bus bus;
        public delegate* managed<SMP, ref SPC700.ICacheEntry, int>[] ExecTable = null!;
        private readonly byte[] instructionBytes = new byte[3];
        private SPC700.ICacheEntry* decodeCache;

        public SMP(Bus memory)
        {
            bus = memory;
        }

        public void Dispose()
        {
            if (decodeCache != null) NativeMemory.Free(decodeCache);
            decodeCache = null;
            if (runState != null)
            {
                Marshal.FreeHGlobal((IntPtr)runState);
                runState = null;
            }

            if (registerPin.IsAllocated)
                registerPin.Free();

            GPr = null;
            P = null;
        }
    }
}
