using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
    public static unsafe class JITx86ExecutableMemory
    {
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;
        private const uint MEM_RELEASE = 0x8000;

        private const int PROT_READ = 1;
        private const int PROT_WRITE = 2;
        private const int PROT_EXEC = 4;
        private const int MAP_PRIVATE = 2;
        private const int MAP_ANON = 0x20;

        private readonly struct AllocationRecord
        {
            internal readonly int Size;
            internal readonly IntPtr FunctionTable;

            internal AllocationRecord(int size, IntPtr functionTable)
            {
                Size = size;
                FunctionTable = functionTable;
            }
        }

        private static readonly Dictionary<nint, AllocationRecord> Allocations = new Dictionary<nint, AllocationRecord>();
        private static readonly List<IntPtr> Retired = new List<IntPtr>();
        private static readonly object AllocationLock = new object();

        [DllImport("kernel32", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool RtlAddFunctionTable(IntPtr table, uint count, ulong baseAddress);

        [DllImport("kernel32")]
        private static extern bool RtlDeleteFunctionTable(IntPtr table);

        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr mmap(IntPtr addr, UIntPtr length, int prot, int flags, int fd, IntPtr offset);

        [DllImport("libc", SetLastError = true)]
        private static extern int munmap(IntPtr addr, UIntPtr length);

        public static IntPtr Allocate(byte[] code)
        {
            return Allocate(code, null);
        }

        public static IntPtr Allocate(byte[] code, byte[] windowsUnwindInfo)
        {
            return Allocate(code, windowsUnwindInfo, out _);
        }

        public static IntPtr Allocate(byte[] code, byte[] windowsUnwindInfo, out int allocatedBytes)
        {
            return Allocate(code, code?.Length ?? 0, windowsUnwindInfo, windowsUnwindInfo?.Length ?? 0, out allocatedBytes);
        }

        // Copy only the populated portion of the reusable compilation buffer.
        public static IntPtr Allocate(byte[] code, int codeLength, byte[] windowsUnwindInfo, int unwindLength, out int allocatedBytes)
        {
            allocatedBytes = 0;
            if (code == null || codeLength <= 0)
                return IntPtr.Zero;
            if (codeLength > code.Length || unwindLength < 0 ||
                (windowsUnwindInfo != null && unwindLength > windowsUnwindInfo.Length))
                throw new ArgumentOutOfRangeException(nameof(codeLength));

            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            int unwindOffset = (codeLength + 3) & ~3;
            int functionTableOffset = (unwindOffset + unwindLength + 3) & ~3;
            int allocationSize = windows && windowsUnwindInfo != null
                ? functionTableOffset + 12
                : codeLength;

            IntPtr mem;
            if (windows)
                mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)allocationSize, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            else
                mem = mmap(IntPtr.Zero, (UIntPtr)allocationSize, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON, -1, IntPtr.Zero);

            if (mem == IntPtr.Zero || mem.ToInt64() == -1)
                throw new InvalidOperationException("JITx86 executable memory allocation failed.");

            NativeHelpers.Copy(code, (void*)mem, codeLength);

            IntPtr functionTable = IntPtr.Zero;
            if (windows && windowsUnwindInfo != null)
            {
                NativeHelpers.Copy(windowsUnwindInfo, (byte*)mem + unwindOffset, unwindLength);
                functionTable = IntPtr.Add(mem, functionTableOffset);
                Marshal.WriteInt32(functionTable, 0, 0);
                Marshal.WriteInt32(functionTable, 4, codeLength);
                Marshal.WriteInt32(functionTable, 8, unwindOffset);

                if (!RtlAddFunctionTable(functionTable, 1, unchecked((ulong)mem.ToInt64())))
                {
                    VirtualFree(mem, UIntPtr.Zero, MEM_RELEASE);
                    throw new InvalidOperationException("RtlAddFunctionTable failed for IOP RunX86Chain.");
                }
            }

            lock (AllocationLock)
                Allocations[(nint)mem] = new AllocationRecord(allocationSize, functionTable);
            int pageSize = Environment.SystemPageSize;
            allocatedBytes = ((allocationSize + pageSize - 1) / pageSize) * pageSize;
            return mem;
        }

        // One-shot Ctrl+F10 memory snapshot of retained executable blocks.
        internal static void AppendMemoryProfile(System.Text.StringBuilder sb)
        {
            lock (AllocationLock)
            {
                long logical = 0, committed = 0;
                foreach (AllocationRecord allocation in Allocations.Values)
                {
                    logical += allocation.Size;
                    committed += (allocation.Size + 4095L) & ~4095L;
                }
                sb.AppendLine($"IOP JIT x64 blocks: {Allocations.Count:N0}; payload={logical / 1048576.0:N2} MiB; page-rounded commit estimate={committed / 1048576.0:N2} MiB");
            }
        }

        public static void Retire(IntPtr mem)
        {
            // Native blocks are process-lifetime allocations. Invalidation removes
            // every executable reference but never releases the backing page while
            // an EE/IOP worker may still have the old target in flight.
        }

        public static void DrainRetired()
        {
            // Intentionally empty. There is no safe runtime quiescence point shared
            // by every direct block caller and the native chain dispatcher.
        }

        public static bool Free(IntPtr mem)
        {
            // Do not physically release JIT code during emulator execution.
            return false;
        }

        public static void Free(IntPtr mem, int size)
        {
            // Do not physically release JIT code during emulator execution.
        }
    }
}

}
