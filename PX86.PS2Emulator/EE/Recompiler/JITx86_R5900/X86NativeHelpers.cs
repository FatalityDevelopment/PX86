using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        /// <summary>
        /// Process-lifetime native helper routines emitted once during JIT initialization.
        /// Keep raw host routines here so hot JIT paths do not pass bulk work through
        /// Marshal, Buffer, delegates, or managed byte/word loops.
        /// </summary>
        internal static unsafe class X86NativeHelpers
        {
            private const uint MEM_COMMIT = 0x1000;
            private const uint MEM_RESERVE = 0x2000;
            private const uint PAGE_EXECUTE_READWRITE = 0x40;

            private const int PROT_READ = 1;
            private const int PROT_WRITE = 2;
            private const int PROT_EXEC = 4;
            private const int MAP_PRIVATE = 2;
            private const int MAP_ANON = 0x20;

            private static readonly object InitLock = new object();
            private static nint copyRoutine;

            [DllImport("kernel32", SetLastError = true)]
            private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

            [DllImport("libc", SetLastError = true)]
            private static extern IntPtr mmap(IntPtr address, UIntPtr length, int protect, int flags, int fd, IntPtr offset);

            internal static void Initialize()
            {
                if (Volatile.Read(ref copyRoutine) != 0)
                    return;

                lock (InitLock)
                {
                    if (copyRoutine != 0)
                        return;

                    byte[] code = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                        ? EmitWindowsCopyRoutine()
                        : EmitSystemVCopyRoutine();

                    IntPtr memory = AllocateExecutable(code.Length);
                    fixed (byte* source = code)
                    {
                        // Bootstrap only: the helper does not exist yet, so copy its tiny
                        // body directly. All repeated JIT publication copies use the emitted
                        // native routine below.
                        byte* destination = (byte*)memory;
                        for (int i = 0; i < code.Length; i++)
                            destination[i] = source[i];
                    }

                    Volatile.Write(ref copyRoutine, (nint)memory);
                }
            }

            internal static void Copy(void* destination, void* source, nuint byteCount)
            {
                if (byteCount == 0 || destination == source)
                    return;
                if (destination == null)
                    throw new ArgumentNullException(nameof(destination));
                if (source == null)
                    throw new ArgumentNullException(nameof(source));

                nint routine = Volatile.Read(ref copyRoutine);
                if (routine == 0)
                {
                    Initialize();
                    routine = Volatile.Read(ref copyRoutine);
                }

                ((delegate* unmanaged<void*, void*, nuint, void>)routine)(destination, source, byteCount);
            }

            internal static void Copy(IntPtr destination, byte[] source)
            {
                if (source == null)
                    throw new ArgumentNullException(nameof(source));
                if (source.Length == 0)
                    return;

                fixed (byte* sourcePtr = source)
                    Copy((void*)destination, sourcePtr, (nuint)source.Length);
            }

            private static IntPtr AllocateExecutable(int size)
            {
                IntPtr memory = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE)
                    : mmap(IntPtr.Zero, (UIntPtr)(uint)size, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON, -1, IntPtr.Zero);

                if (memory == IntPtr.Zero || memory.ToInt64() == -1)
                    throw new InvalidOperationException("JITx86 native helper allocation failed.");

                return memory;
            }

            private static byte[] EmitWindowsCopyRoutine()
            {
                // Windows x64:
                //   RCX = destination, RDX = source, R8 = byteCount
                // RDI and RSI are nonvolatile and must be preserved.
                return new byte[]
                {
                    0x57,                         // push rdi
                    0x56,                         // push rsi
                    0x48, 0x89, 0xCF,             // mov rdi, rcx
                    0x48, 0x89, 0xD6,             // mov rsi, rdx
                    0x4C, 0x89, 0xC1,             // mov rcx, r8
                    0xF3, 0xA4,                   // rep movsb
                    0x5E,                         // pop rsi
                    0x5F,                         // pop rdi
                    0xC3                          // ret
                };
            }

            private static byte[] EmitSystemVCopyRoutine()
            {
                // System V x64:
                //   RDI = destination, RSI = source, RDX = byteCount
                // RDI/RSI are volatile under this ABI.
                return new byte[]
                {
                    0x48, 0x89, 0xD1,             // mov rcx, rdx
                    0xF3, 0xA4,                   // rep movsb
                    0xC3                          // ret
                };
            }

            [ModuleInitializer]
            internal static void ApplyHostFpuDefaults()
            {
                // stmxcsr [arg]; ret / ldmxcsr [arg]; ret -- first argument in RCX (Windows x64) or RDI (System V).
                byte[] code = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? new byte[] { 0x0F, 0xAE, 0x19, 0xC3, 0x0F, 0xAE, 0x11, 0xC3 }
                    : new byte[] { 0x0F, 0xAE, 0x1F, 0xC3, 0x0F, 0xAE, 0x17, 0xC3 };
                byte* stub = (byte*)AllocateExecutable(code.Length);
                for (int i = 0; i < code.Length; i++)
                    stub[i] = code[i];

                uint mxcsr = 0;
                ((delegate* unmanaged<uint*, void>)stub)(&mxcsr);
                mxcsr = (mxcsr & ~0x6000u) | 0x6000u; // RC = 11, round toward zero
                ((delegate* unmanaged<uint*, void>)(stub + 4))(&mxcsr);
            }
        }
    }
}
