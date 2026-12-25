using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private const int ArenaSize = 1024 * 1024 * 1024;
        private const int CommitSize = 4 * 1024 * 1024;
        private const int TailSize = 1024 * 1024;
        private const int MetadataOffset = ArenaSize - 4096;
        private const int CodeLimit = MetadataOffset - TailSize;
        private const int TailOffset = CodeLimit;
        internal const int DefaultLinearScanLimit = CPU.SliceCycles;
        internal static CPU cpu = null!;
        private static CPU.RuntimeState* state;
        private static nint arena, functionTable;
        private static byte* codePages;
        private static int used, firstBlock, link, committedCode;
        internal static ulong BlockCompiles, TransientCompiles, CacheResets, ArenaResets, NativeBytes, GuestBytes;
        internal static ulong TranslationRelinks;
        internal static ulong CFGReuses, RepeatedHeadCompiles, EmittedInstructions, SingleInstructionCompiles;
        internal static ulong EmittedSections, SingleInstructionSections;
        internal static int LargestSection;
        private static readonly HashSet<ulong> emittedHeads = new();
        internal static ulong SplitCompiles, StepCompiles, TailResets;
        internal static ulong SplitReuses => state->SplitReuses;
        internal static ulong StepReuses => state->StepReuses;
        internal static int TailBytes => tailUsed;
        internal static ulong ModeEvents => state->ModeEvents;
        internal static ulong TranslationEvents => state->TranslationEvents;
        internal static ulong PageInvalidations => state->PageInvalidations;
        internal static ulong ContextUnpublishes => state->ContextUnpublishes;
        internal static ulong MappingUnpublishes => state->MappingUnpublishes;
        internal static int CacheBytes => used - firstBlock;
        internal static void ResetCompileMetrics()
        {
            BlockCompiles = TransientCompiles = CacheResets = ArenaResets = NativeBytes = GuestBytes = 0;
            SplitCompiles = StepCompiles = TailResets = 0;
            CFGReuses = RepeatedHeadCompiles = EmittedInstructions = SingleInstructionCompiles = 0;
            EmittedSections = SingleInstructionSections = 0; LargestSection = 0;
            emittedHeads.Clear();
            state->SplitReuses = state->StepReuses = 0;
            state->ModeEvents = state->TranslationEvents = state->PageInvalidations = state->ContextUnpublishes = state->MappingUnpublishes = TranslationRelinks = 0;
        }
        private static readonly int[] labels = new int[CPU.ServiceCount];


        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualFree(nint address, nuint size, uint type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int FlushInstructionCache(nint process, nint address, nuint size);
        [DllImport("kernel32.dll")]
        private static extern byte RtlAddFunctionTable(nint table, uint count, ulong baseAddress);
        [DllImport("kernel32.dll")]
        private static extern byte RtlDeleteFunctionTable(nint table);

        internal static int Init(CPU processor)
        {
            // cold.c (LINKGEN) and the emitted chain share this state offset.
            if (CPU.LinkGenerationOffset != 0x14C4080) return Error("Xbox native link generation offset differs from the native cold code.");
            // cold.c reads the JIT cache layout at these fixed offsets (its JIT cache comment).
            if (CPU.JitHeadsOffset != 15120 || CPU.JitOwnersOffset != 15128 || sizeof(JitCacheEntry) != 8 ||
                sizeof(JitHead) != JitHead.Size || JitHead.Size != 32 || JitHead.DelegateOffset != 0 || JitHead.RecoveryKeyOffset != 8 ||
                JitHead.X86CountOffset != 20 || JitHead.CacheValidOffset != 28 || JitHead.GenerationOffset != 31 ||
                OwnerList.RefsOffset != 8 || CPU.NullHeadOffset != CPU.LinkNullOffset)
                return Error("Xbox JIT cache layout differs from the native cold code.");
            cpu = processor;
            state = processor.runState;
            committedCode = 0;
            used = firstBlock = 0;
            cpu.InitICache();
            ResetJitPools();
            codePages = (byte*)NativeMemory.AllocZeroed(1 << 20);
            state->CodePages = (nint)codePages;
            // Same reserved/committed arena model as the EE. A large virtual
            // reservation does not commit a gigabyte of physical RAM.
            arena = VirtualAlloc(0, ArenaSize, 0x2000, 0x01);
            if (arena == 0)
                return Error("Xbox native executable arena reservation failed.");
            if (VirtualAlloc(arena + TailOffset, (nuint)(ArenaSize - TailOffset), 0x1000, 0x40) == 0)
                return Error("Xbox native transient/unwind region commit failed.");
            state->RecoveryBase = arena + TailOffset;
            if (NativeCold.Init() < 0) return Error("Xbox native cold chain initialization failed.");
            X64Emitter emitter = new(0);
            link = emitter.EmitRunX86Chain(state, labels, (nint)(delegate* unmanaged<nint>)&Recompile, (nint)(delegate* unmanaged<nint>)&EmitSlow);
            if (!Publish(emitter, 0))
                return Error("Xbox native chain publication failed.");
            firstBlock = used = Align(emitter.Length);
            // One native frame across the arena, with eight saved nonvolatile
            // registers, 32-byte Windows shadow space and eight scratch bytes.
            byte[] unwind = [1, 16, 9, 0, 16, 0x42, 12, 0xF0, 10, 0xE0,
                8, 0xD0, 6, 0xC0, 4, 0x70, 3, 0x60, 2, 0x50, 1, 0x30, 0, 0];
            Marshal.Copy(unwind, 0, arena + MetadataOffset, unwind.Length);
            uint* table = (uint*)(arena + MetadataOffset + 32);
            table[0] = 0;
            table[1] = MetadataOffset;
            table[2] = MetadataOffset;
            if (RtlAddFunctionTable((nint)table, 1, (ulong)(nuint)arena) == 0)
                return Error("Xbox native chain unwind registration failed.");
            functionTable = (nint)table;
            cpu.RunX86Chain = (delegate* unmanaged<int, int>)arena;
            return 0;
        }

        internal static nint NativeAddress(int position) => arena + position;

        private static int Error(string message, int result = CPU.HardwareUnavailable)
        {
            cpu.LastError = message;
            return result;
        }

        private static int Align(int value) => (value + 15) & ~15;

        private static bool Publish(X64Emitter emitter, int offset)
        {
            int end = offset + emitter.Length;
            if (offset < CodeLimit && end > committedCode)
            {
                int next = Math.Min(CodeLimit, (end + CommitSize - 1) & -CommitSize);
                if (VirtualAlloc(arena + committedCode, (nuint)(next - committedCode), 0x1000, 0x40) == 0)
                    return false;
                committedCode = next;
            }
            Marshal.Copy(emitter.Code, 0, arena + offset, emitter.Length);
            emitter.ReturnBuffer();
            return FlushInstructionCache((nint)(-1), arena + offset, (nuint)emitter.Length) != 0;
        }

        private static void AssemblyCacheFree(JitCacheEntry* slot) => new Span<ulong>(slot, 4096).Clear();

        internal static void Invalidate()
        {
            state->BusResume = 0; state->BusPending = 0;
            ClearReturnStack(state);
            ClearTargetCache(state);
            if (used > firstBlock) CacheResets++;
            for (uint page = 0; page < 1 << 20; page++)
            {
                byte flags = Volatile.Read(ref codePages[page]);
                if ((flags & 2) != 0) OrPageFlags(page, 4);
                if ((flags & 1) == 0) continue;
                uint physical = page << 12;
                bool rom = physical >= RAM.FLASH_BASE;
                int offset = (int)(rom ? physical - RAM.FLASH_BASE : physical);
                AssemblyCacheFree(rom ? cpu.ROM_JitCache + offset : cpu.RAM_JitCache + offset);
                AndPageFlags(page, 0xFE);
            }
            ResetJitPools(); // every entry was just unlinked
            sharedSections.Clear();
            ClearTailCode();
            dependencies.Clear(); ClearNativeDependencies(); state->ContextValid = 0;
            state->MappingValid = 0;
            used = firstBlock;
        }

        // The game closed: what it compiled is gone, and so is the memory that held it.
        // The chain stays.
        internal static void ReleaseCode(CPU processor)
        {
            if (!ReferenceEquals(cpu, processor) || arena == 0) return;
            Invalidate();
            int kept = (firstBlock + 4095) & ~4095;
            if (committedCode > kept && VirtualFree(arena + kept, (nuint)(committedCode - kept), 0x4000) != 0)
                committedCode = kept;
        }

        public static void Dispose(CPU processor)
        {
            if (!ReferenceEquals(cpu, processor)) return;
            cpu.RunX86Chain = null;
            if (functionTable != 0)
            {
                RtlDeleteFunctionTable(functionTable);
                functionTable = 0;
            }
            if (arena != 0)
            {
                VirtualFree(arena, 0, 0x8000);
                arena = 0;
            }
            if (codePages != null)
            {
                Invalidate();
                NativeMemory.Free(codePages);
                codePages = null;
            }
            NativeCold.Dispose();
            cpu.DisposeICache();
            cpu = null!;
            state = null;
        }
    }
}
