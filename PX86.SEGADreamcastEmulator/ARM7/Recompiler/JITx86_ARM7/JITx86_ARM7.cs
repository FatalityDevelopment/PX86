#nullable disable
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    // Public front-end. This class compiles only. Native execution uses ICache[index].x86DelegatePtr.
    //
    // Pipeline, as in the other recompilers: Decode -> Scan -> BlockShape -> Build -> Emit, with
    // ICache.cacheValid the sole freshness authority. A block is entered at its head and owns every
    // instruction it holds; its clocks are settled where control leaves it, and what it ran past a
    // slice comes off the next one. The executable pool and the owner lists are shared with the
    // SH4 recompiler, as the IOP's are with the EE's.
    public static unsafe partial class JITx86_ARM7
    {
        // Instructions a block may hold (ARM7.Setx86Limit).
        public static int DefaultLinearScanLimit = 32;
        public static long CompileCount;

        internal const int WordMask = RAM.SIZE_AICA_RAM / 4 - 1;
        internal const int ICacheEntryShift = 6;
        internal static readonly int ICacheIsBlockHeadOffset = OffsetOfEntry(nameof(ICacheEntry.isBlockHead));
        internal static readonly int ICacheCacheValidOffset = OffsetOfEntry(nameof(ICacheEntry.cacheValid));
        internal static readonly int ICacheOwnerCountOffset = OffsetOfEntry(nameof(ICacheEntry.ownerCount));
        internal static readonly int ICacheBlockOwnersOffset = OffsetOfEntry(nameof(ICacheEntry.blockOwners));
        internal static readonly int ICacheDelegatePtrOffset = OffsetOfEntry(nameof(ICacheEntry.x86DelegatePtr));

        private static int OffsetOfEntry(string field) => (int)Marshal.OffsetOf<ICacheEntry>(field);

        internal static ARM7 _arm7;
        private static ICacheEntry* _icache;
        private static uint* _waveWords;
        // Per word of wave memory: compiled code was made of it. Every writer tests it.
        internal static byte* CodeWords;
        // Per instruction: the heads of the blocks that hold it.
        private static readonly SharedJIT.OwnerStore ARM7Owners = new SharedJIT.OwnerStore();
        // Wave memory pages compiled code was made of.
        internal static readonly byte[] CodePages = new byte[RAM.SIZE_AICA_RAM >> 12];

        public static void InitializeARM7(ARM7 cpu)
        {
            _arm7 = cpu;
            _icache = cpu.ICache;
            _waveWords = cpu.WaveWords;
            if (CodeWords == null)
                CodeWords = (byte*)NativeMemory.AllocZeroed(RAM.SIZE_AICA_RAM / 4 + 64);
            SharedJIT.JITx86ExecutableMemory.CommitInitialSlabs();
            InitializeNativeInvalidateRange(cpu);
            InitializeX86Chain(cpu);
        }

        // Stopped reset, after the cache entries were cleared: the block lists and the code go
        // back to their pools, and no word holds code any more.
        public static void ReleaseResetState()
        {
            if (CodeWords == null) return;
            ARM7Owners.ReleaseAll();
            SharedJIT.JITx86ExecutableMemory.ReleaseGroup(SharedJIT.JITx86ExecutableMemory.PoolGroupARM7);
            for (int page = 0; page < CodePages.Length; page++)
            {
                if (CodePages[page] == 0) continue;
                CodePages[page] = 0;
                new Span<byte>(CodeWords + page * CachePageEntries, CachePageEntries).Clear();
                SharedJIT.SetWaveStorePages(page, true);
            }
        }

        // A word is about to count as code: the SH4's stores to its page take their checked path.
        private static void MarkCodeWord(int index)
        {
            CodeWords[index] = 1;
            int page = index / CachePageEntries;
            if (CodePages[page] != 0) return;
            CodePages[page] = 1;
            SharedJIT.SetWaveStorePages(page, false);
        }

        // ---- Compile -----------------------------------------------------------------------
        private static readonly X64RegPlan _recompilePlan = new X64RegPlan();
        private static int _compilesSinceSweep;

        // Compiles the block that starts at 'index'.
        internal static void RecompileNativeCore(int index)
        {
            if (++_compilesSinceSweep >= 256)
            {
                _compilesSinceSweep = 0;
                SharedJIT.JITx86ExecutableMemory.ReleasePooledBlocks(SharedJIT.JITx86ExecutableMemory.PoolGroupARM7, IsDeadBlock);
            }
            X86BlockShape shape = X86BlockScanner.Build(index, DefaultLinearScanLimit);
            _recompilePlan.ResetChainDefaults();
            X64Emitter x = X86BlockBuilder.Build(shape, _recompilePlan);
            int length = x.Position;
            IntPtr mem = PlaceBlock(index, x, length);
            MarkCompiled(index, shape, mem);
            CompileCount++;
            EmitTrace(index, shape, x, length);
        }

        // A compiled block's place in the shared pool, keyed by its head. No block is on the stack
        // while one is compiled, and nothing enters a block whose gates are down, so a head's old
        // place can be written over.
        private static IntPtr PlaceBlock(int index, X64Emitter x, int length)
        {
            IntPtr mem = SharedJIT.JITx86ExecutableMemory.PlacePooledBlock(PoolKey(index), SharedJIT.JITx86ExecutableMemory.PoolGroupARM7,
                length, x.WindowsUnwindInfoSize, out IntPtr unwindAt, out _);
            x.PatchAbsoluteRel32(mem);
            x.Code.CopyTo(mem);
            if (unwindAt != IntPtr.Zero)
                x.CopyWindowsUnwindInfoTo(unwindAt);
            return mem;
        }

        // A routine of the chain: placed once, for the life of the process.
        private static IntPtr PlaceImage(X64Emitter x)
        {
            IntPtr mem = SharedJIT.JITx86ExecutableMemory.Allocate(x.Code.ToArray());
            x.PatchAbsoluteRel32(mem);
            x.Code.CopyTo(mem);
            return mem;
        }

        private static long PoolKey(int index) => (1L << 40) + index;
        private static bool IsDeadBlock(long key) => !IsLiveHead((int)(key - (1L << 40)));

        // Decode as the interpreter does. An entry is valid from here until a write to its word.
        internal static ref ICacheEntry EnsureDecoded(int index)
        {
            ref ICacheEntry entry = ref _icache[index];
            if (entry.cacheValid) return ref entry;
            PruneStaleOwners(index);
            int* owners = entry.blockOwners;
            int ownerCount = entry.ownerCount;
            uint raw = _waveWords[index];
            MarkCodeWord(index);
            if (!_arm7.Decode(index, raw))
            {
                entry = default;
                entry.Index = UndefinedOpcode;
                entry.Raw32 = raw;
                _arm7.XCache[index].Clocks = 0;     // the interpreter decodes the word again
            }
            entry.iIndex = index;
            entry.blockOwners = owners;
            entry.ownerCount = ownerCount;
            entry.isBlockHead = entry.isBlockJit = false;
            entry.x86DelegatePtr = IntPtr.Zero;
            entry.cacheValid = true;
            entry.canJIT = CanJitDecoded(index);
            return ref entry;
        }

        internal const ushort UndefinedOpcode = 255;

        private static void MarkCompiled(int start, X86BlockShape shape, IntPtr nativeEntry)
        {
            for (int n = 0; n < shape.OrderedIndices.Length; n++)
            {
                PruneStaleOwners(shape.OrderedIndices[n]);
                AddOwner(shape.OrderedIndices[n], start);
            }
            // Publish only after every owner is recorded.
            _icache[start].x86DelegatePtr = nativeEntry;
            _icache[start].isBlockJit = true;
            _icache[start].isBlockHead = true;
        }

        private static bool IsLiveHead(int owner) =>
            _icache[owner].cacheValid && _icache[owner].isBlockHead && _icache[owner].isBlockJit;

        private static void PruneStaleOwners(int index)
        {
            ref ICacheEntry entry = ref _icache[index];
            int kept = 0;
            for (int i = 0; i < entry.ownerCount; i++)
                if (IsLiveHead(entry.blockOwners[i]))
                    entry.blockOwners[kept++] = entry.blockOwners[i];
            entry.ownerCount = kept;
        }

        private static void AddOwner(int index, int head)
        {
            ref ICacheEntry entry = ref _icache[index];
            int count = entry.ownerCount, capacity = SharedJIT.OwnerStore.Capacity(entry.blockOwners);
            for (int i = 0; i < count; i++)
                if (entry.blockOwners[i] == head)
                    return;
            if (count == capacity)
            {
                int* next = ARM7Owners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < count; i++)
                    next[i] = entry.blockOwners[i];
                ARM7Owners.Free(entry.blockOwners);
                entry.blockOwners = next;
            }
            entry.blockOwners[count] = head;
            entry.ownerCount = count + 1;
        }

        // ---- Invalidation ------------------------------------------------------------------
        // Writes to wave memory that emitted ARM stores do not make: the SH4, DMA, the effects DSP.
        internal static void InvalidateRange(uint byteOffset, uint bytes)
        {
            if (bytes == 0) return;
            uint first = byteOffset >> 2, last = Math.Min((byteOffset + bytes - 1) >> 2, (uint)WordMask);
            int count = (int)(last - first + 1);
            if (new ReadOnlySpan<byte>(CodeWords + first, count).IndexOfAnyExcept((byte)0) < 0) return;
            _invalidateRange((int)first, count);
        }

        // ---- Trace -------------------------------------------------------------------------
        // Optional block trace logger. Disabled by default.
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "ARM7_JITx86_blockJit_trace.txt");
        private static long _traceTotalGuest, _traceTotalNative;

        private static void EmitTrace(int start, X86BlockShape shape, X64Emitter x, int length)
        {
            if (!EnableTraceLog) return;
            StringBuilder sb = new StringBuilder(4096);
            sb.AppendLine($"Recompiling [{start << 2:X6}]:");
            int previous = -1;
            for (int n = 0; n < shape.OrderedIndices.Length; n++)
            {
                int index = shape.OrderedIndices[n];
                if (n != 0 && index != previous + 1) sb.AppendLine($"                  ~ Skip To {index << 2:X6} ~");
                sb.AppendLine($"    {index << 2:X6} {_icache[index].Raw32:X8} {ISA.Disassemble(_icache[index].Raw32)}");
                previous = index;
            }
            int native = SharedJIT.X64InstructionDecoder.CountInstructions(x.Code.AsSpan(), length), guest = shape.OrderedIndices.Length;
            _traceTotalGuest += guest;
            _traceTotalNative += native;
            sb.AppendLine($"Emitted ARM Instructions: {guest}");
            sb.AppendLine($"Emitted Block Size: {native} x86 Instructions, {length} bytes");
            sb.AppendLine($"        Efficiency (x86:ARM): {(double)native / guest:F2}:1 {{Average {(double)_traceTotalNative / _traceTotalGuest:F2}:1}}");
            sb.AppendLine();
            if (Path.GetDirectoryName(TraceLogPath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            File.AppendAllText(TraceLogPath, sb.ToString());
        }
    }
}
