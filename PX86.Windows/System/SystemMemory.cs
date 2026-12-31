using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // Pages from the system, for what lives outside the unified memory.
    public static unsafe class SystemMemory
    {
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_DECOMMIT = 0x4000, MEM_RELEASE = 0x8000;
        private const uint PAGE_NOACCESS = 0x01, PAGE_READWRITE = 0x04, PAGE_EXECUTE_READ = 0x20, PAGE_EXECUTE_READWRITE = 0x40;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualFree(nint address, nuint size, uint type);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualProtect(nint address, nuint size, uint protect, out uint previous);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int FlushInstructionCache(nint process, nint address, nuint size);

        public static nint Reserve(nuint bytes) => VirtualAlloc(0, bytes, MEM_RESERVE, PAGE_NOACCESS);
        public static bool Commit(nint address, nuint bytes, bool executable = false) =>
            VirtualAlloc(address, bytes, MEM_COMMIT, executable ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE) != 0;
        public static bool Decommit(nint address, nuint bytes) => VirtualFree(address, bytes, MEM_DECOMMIT) != 0;

        // Fresh pages read as zero and take no RAM until they are written.
        public static nint Allocate(nuint bytes, bool executable = false) =>
            VirtualAlloc(0, bytes, MEM_COMMIT | MEM_RESERVE, executable ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE);
        public static bool Free(nint address) => VirtualFree(address, 0, MEM_RELEASE) != 0;

        public static bool MakeExecutable(nint address, nuint bytes) => VirtualProtect(address, bytes, PAGE_EXECUTE_READ, out _) != 0;
        public static bool FlushCode(nint address, nuint bytes) => FlushInstructionCache(-1, address, bytes) != 0;
    }
}
