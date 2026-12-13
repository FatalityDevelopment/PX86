using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator.Memory
{
    // Same native REP MOVSB core as the PS2 hardware DMA copier. Source and
    // destination are disjoint ranges; callers validate bounds before transfer.
    internal static unsafe class NativeDMA
    {
        private static readonly object initLock = new();
        internal static delegate* unmanaged[SuppressGCTransition]<void*, void*, nuint, void> Copy;

        // Compare existing packed scanout buffers; never allocate a RAM snapshot.
        [DllImport("msvcrt.dll", EntryPoint = "memcmp", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int Compare(void* left, void* right, nuint length);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int FlushInstructionCache(nint process, nint address, nuint size);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int VirtualFree(nint address, nuint size, uint type);

        // One process-lifetime executable routine, installed before hardware runs.
        internal static int Init()
        {
            lock (initLock)
            {
                if (Copy != null) return 0;
                if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return -2;
                ReadOnlySpan<byte> code =
                [
                    0x56, 0x57,             // push rsi; push rdi
                    0x48, 0x89, 0xCE,       // mov rsi,rcx (source)
                    0x48, 0x89, 0xD7,       // mov rdi,rdx (destination)
                    0x4C, 0x89, 0xC1,       // mov rcx,r8  (byte count)
                    0xF3, 0xA4,             // rep movsb
                    0x5F, 0x5E, 0xC3        // pop rdi; pop rsi; ret
                ];
                nint address = VirtualAlloc(0, (nuint)code.Length, 0x3000, 0x04);
                if (address == 0) return -2;
                // Code installation only, not guest DMA.
                fixed (byte* source = code)
                    Buffer.MemoryCopy(source, (void*)address, code.Length, code.Length);
                if (VirtualProtect(address, (nuint)code.Length, 0x20, out _) == 0 ||
                    FlushInstructionCache((nint)(-1), address, (nuint)code.Length) == 0)
                {
                    VirtualFree(address, 0, 0x8000);
                    return -2;
                }
                Copy = (delegate* unmanaged[SuppressGCTransition]<void*, void*, nuint, void>)address;
                return 0;
            }
        }
    }
}
