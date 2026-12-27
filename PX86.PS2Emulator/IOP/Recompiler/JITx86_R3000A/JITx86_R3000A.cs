using OpIndexes = global::PX86.R3000A.OpIndexes;
using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int BlockDelegateX86();

        public static int DefaultLinearScanLimit = 256;

        public static bool EnableTraceLog = false;

        public static string TraceLogPath = Path.Combine("dumps", "IOP_JITx86_blockJit_trace.txt");
        public static string LastTraceError { get; private set; }
        public static string CurrentTracePath => TraceLogPath;

        internal static readonly int ICacheEntrySize = sizeof(JitICacheEntry);
        // log2 of the stride when it is a power of two (one shift scales an index), else -1.
        internal static readonly int ICacheEntryShift = (ICacheEntrySize & (ICacheEntrySize - 1)) == 0 ? System.Numerics.BitOperations.Log2((uint)ICacheEntrySize) : -1;
        internal static readonly int ICacheCacheValidOffset = OffsetOfCacheValid();
        internal static readonly int ICacheIsBlockHeadOffset = OffsetOfIsBlockHead();
        internal static readonly int ICacheIsBlockJitOffset = OffsetOfIsBlockJit();
        internal static readonly int ICacheOwnersAndFlagsOffset = (int)Marshal.OffsetOf<JitICacheEntry>(nameof(JitICacheEntry.OwnersAndFlags));
        internal static readonly int ICacheX86DelegateOffset = OffsetOfX86Delegate();
        // The RAM validity map's address for emitted code outside the JIT (0 until pinned).
        internal static readonly ulong* NativeIopRamCacheValidCell = (ulong*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);
        internal const int TlbMapEntryVBaseOffset = 0;
        internal const int TlbMapEntrySizeOffset = 4;
        internal const int TlbMapEntryRamTypeOffset = 8;
        internal const int TlbMapEntryMem8Offset = 12;
        internal const int TlbMapEntryMem16Offset = 12;
        internal const int TlbMapEntryMem32Offset = 12;
        internal const int TlbMapEntryMem64Offset = 12;
        internal static readonly int TlbMapEntryBiasOffset = (int)Marshal.OffsetOf<PX86.PS2Emulator.Memory.TLB.MapEntry>(nameof(PX86.PS2Emulator.Memory.TLB.MapEntry.bias));
        internal static readonly int TlbMapEntrySize = sizeof(PX86.PS2Emulator.Memory.TLB.MapEntry);

        private static readonly object TraceLock = new object();
        private static IOP _iop = null!;
        // The breakpoint word IopChainRecompile is compiling alone: the scanner admits only it.
        internal static int _breakpointHead = -1;
        // Owner-array pins are kept PER CACHE and persist for the process. The
        // native store-invalidation footer always tears down the RAM cache (it is
        // emitted for RAM_TYPE_CACHED writes), so RAM's blockOwners pointers must
        // stay valid even while a ROM0/BIOS block is the active cache. A single
        // shared pin set (rebound on every RAM<->ROM0 swap) would null the
        // inactive cache's owners and make the footer miss owner heads.
        // Owner lists live in native memory (see the EE JIT's OwnerStore): nothing pinned,
        // nothing managed per instruction.
        internal static readonly PX86.PS2Emulator.EE.JITx86.OwnerStore IopOwners = new PX86.PS2Emulator.EE.JITx86.OwnerStore();

        // Called from IOP.Reset. The per-entry block flags went with
        // the launch clear; this drops the write-invalidation metadata that lives
        // outside the ICache arrays — the RAM valid-map and the owner-array pins —
        // so a fresh boot never sees a stale valid-map bit or a stale owner list
        // (AddBlockOwner appends, so a surviving list would accumulate dead heads).
        public static void ResetJitMetadata()
        {
            // Reset is a stopped boundary. Reclaim invalidated blocks only here;
            // invalidation itself may race a native fetch/execute on another thread.
            JITx86ExecutableMemory.DrainRetired();
            // Every compiled IOP block goes back on the pool's free list for later compiles.
            PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.ReleaseGroup(
                PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PoolGroupIop);

            if (_iopRamCacheValid != null)
                Array.Clear(_iopRamCacheValid, 0, _iopRamCacheValid.Length);

            // The caches were cleared before this: no owner list is reachable.
            IopOwners.ReleaseAll();
        }

        // A compiled block's place in the shared pool, keyed by its cache and head: a
        // recompile that fits reuses it in place (EE JITx86ExecutableMemory.PlacePooledBlock).
        // A compiled block in the IOP group's executable slabs: released whole at the IOP's
        // reset (ResetJitMetadata -> ReleaseGroup), never reused while it runs -- a
        // recompiled head gets a new place, so a frame still in the old one is unaffected.
        // These used to be one VirtualAlloc each, never freed: every block of every run
        // stayed committed for the life of the process.
        private static IntPtr PlaceGroupBlock(X86BuildResult build, out int allocatedBytes)
        {
            // A build without unwind info keeps the standalone allocation it always had.
            if (build.WindowsUnwindInfoLength <= 0 && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return JITx86ExecutableMemory.Allocate(build.Code, build.CodeLength,
                    build.WindowsUnwindInfo, build.WindowsUnwindInfoLength, out allocatedBytes);
            int hotLength = build.Emitter.ColdStart, coldLength = build.CodeLength - hotLength;
            IntPtr mem = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PlaceGroupBlock(
                PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PoolGroupIop, hotLength,
                build.WindowsUnwindInfoLength, out IntPtr unwindAt, out allocatedBytes);
            IntPtr cold = IntPtr.Zero, coldUnwindAt = IntPtr.Zero;
            if (coldLength > 0)
            {
                cold = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PlaceGroupBlock(
                    PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PoolGroupIopCold, coldLength,
                    build.WindowsUnwindInfoLength, out coldUnwindAt, out int coldBytes);
                allocatedBytes += coldBytes;
            }
            build.Emitter.CopySplitTo(mem, cold);
            if (unwindAt != IntPtr.Zero)
                NativeHelpers.Copy(build.WindowsUnwindInfo, (byte*)unwindAt, build.WindowsUnwindInfoLength);
            if (coldUnwindAt != IntPtr.Zero)
            {
                NativeHelpers.Copy(build.WindowsUnwindInfo, (byte*)coldUnwindAt, build.WindowsUnwindInfoLength);
                ((byte*)coldUnwindAt)[1] = 0;   // no prologue here: the frame is complete
            }
            return mem;
        }

        private static IntPtr PlaceBlock(IOP iop, IopDecodedOps cache, int index, X86BuildResult build, out int allocatedBytes)
        {
            // A build without unwind info keeps the standalone allocation it always had.
            if (build.WindowsUnwindInfoLength <= 0 && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return JITx86ExecutableMemory.Allocate(build.Code, build.CodeLength,
                    build.WindowsUnwindInfo, build.WindowsUnwindInfoLength, out allocatedBytes);
            int cacheId = cache.Jit == iop.IOP_ROM0_JitCache ? 1 : 0;
            IntPtr mem = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PlacePooledBlock(((long)cacheId << 32) | (uint)index,
                PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.PoolGroupIop, build.CodeLength, build.WindowsUnwindInfoLength,
                out IntPtr unwindAt, out allocatedBytes);
            NativeHelpers.Copy(build.Code, (void*)mem, build.CodeLength);
            if (unwindAt != IntPtr.Zero)
                NativeHelpers.Copy(build.WindowsUnwindInfo, (byte*)unwindAt, build.WindowsUnwindInfoLength);
            return mem;
        }

        private static GCHandle _iopRamCacheValidHandle;

        // All execution and branch-publication state is owned by one pinned RuntimeState.
        internal static IOP.RuntimeState* RunStatePtr => _iop != null ? _iop.runState : null;
        private static byte[] _iopRamCacheValid;
        private static ulong _nativeIopRam8;
        private static ulong _nativeIopScratch8;
        private static ulong _nativeRom08;
        private static ulong _nativeIopRamCacheValid;
        // Final hardware handler entry points. The generated x86 slow footer selects
        // the exact target by region and access width; no generic managed dispatcher
        // executes on the load/store path.
        private static int _traceBestMips;
        private static int _traceBestNative;
        private static int _traceWorstMips;
        private static int _traceWorstNative;
        private static long _traceTotalMips;
        private static long _traceTotalNative;
        private static int _traceCompiledBlocks;

        private static int OffsetOfCacheValid()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.cacheValid - (byte*)&v);
        }

        private static int OffsetOfIsBlockHead()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.isBlockHead - (byte*)&v);
        }

        private static int OffsetOfIsBlockJit()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.isBlockJit - (byte*)&v);
        }

        private static int OffsetOfX86Delegate()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.x86DelegatePtr - (byte*)&v);
        }

        public static void InitializeIOP(IOP cpuIOP)
        {
            _iop = cpuIOP;
            PinNativeMemory();
            InitializeNativePointerReferences();
            BuildIopNativeMemoryMap(cpuIOP);
            InitializeX86Chain(cpuIOP);
            ResetTraceStats();
        }

        // Real pinned TLB.MapEntry table used directly by emitted IOP loads/stores.
        // MapEntry is [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 32)]:
        //   vBase=0 size=4 ramType=8 mem8/mem16/mem32/mem64=12 stride=32.
        private static GCHandle _iopMemoryMapHandle;
        private static ulong _nativeIopMemoryMap;

        public static PX86.PS2Emulator.Memory.TLB.MapEntry* MapTablePtr =>
            (PX86.PS2Emulator.Memory.TLB.MapEntry*)_nativeIopMemoryMap;

        // The IOP TLB owns the pinned isolation flag (single source of truth for
        // both the interpreter property and this emitted-code pointer).
        internal static int* IsolatedCacheModePtr => _iop.tlb.IsolatedCacheModePtr;

        public static void SetIsolatedCacheMode(bool enabled)
        {
            if (_iop != null && _iop.tlb != null)
                _iop.tlb.IsolatedCacheMode = enabled;
        }

        private static void BuildIopNativeMemoryMap(IOP iop)
        {
            if (iop == null || iop.tlb == null || iop.tlb.table == null)
                return;

            if (_iopMemoryMapHandle.IsAllocated)
                _iopMemoryMapHandle.Free();

            _iopMemoryMapHandle = GCHandle.Alloc(iop.tlb.table, GCHandleType.Pinned);
            _nativeIopMemoryMap = (ulong)_iopMemoryMapHandle.AddrOfPinnedObject().ToInt64();
        }


        private static void InitializeNativePointerReferences()
        {
            if (_iop == null || _iop.runState == null)
                throw new InvalidOperationException("IOP x86 init: RuntimeState pointer is null.");
            if (_iop.GPrPtr == null || _iop.HIloSAPtr == null || _iop.CPrPtr == null)
                throw new InvalidOperationException("IOP x86 init: CPU register pointers are not pinned.");

            X64RegPlan rp = X64RegPlan.Default();
            if (rp.GPrBase == rp.HIloSABase || rp.GPrBase == rp.CPrBase ||
                rp.GPrBase == rp.IsBranchingBase || rp.GPrBase == rp.JumpTarget ||
                rp.HIloSABase == rp.CPrBase || rp.HIloSABase == rp.IsBranchingBase ||
                rp.HIloSABase == rp.JumpTarget || rp.CPrBase == rp.IsBranchingBase ||
                rp.CPrBase == rp.JumpTarget || rp.IsBranchingBase == rp.JumpTarget)
                throw new InvalidOperationException("IOP x86 init: persistent register plan overlaps.");
            if (rp.T0 == rp.GPrBase || rp.T0 == rp.HIloSABase || rp.T0 == rp.CPrBase || rp.T0 == rp.IsBranchingBase ||
                rp.T1 == rp.GPrBase || rp.T1 == rp.HIloSABase || rp.T1 == rp.CPrBase || rp.T1 == rp.IsBranchingBase ||
                rp.T2 == rp.GPrBase || rp.T2 == rp.HIloSABase || rp.T2 == rp.CPrBase || rp.T2 == rp.IsBranchingBase ||
                rp.T0 == rp.JumpTarget || rp.T1 == rp.JumpTarget || rp.T2 == rp.JumpTarget || rp.Count == rp.JumpTarget)
                throw new InvalidOperationException("IOP x86 init: scratch register plan overlaps persistent bases.");
        }

        // Called only by the existing managed runner after the native block has
        // returned. This is not a generated-code callback. The native JR/JALR
        // resolver has already completed address resolution and publication.
        // The JR/JALR resolver publishes {GlobalNewIndex, NewBaseAddress, backing}
        // to these pinned slots inline in native code; the run loop reads them back
        // (the same handoff the isBranching byte uses). These accessors let the loop
        // map the published native backing pointer onto its managed RAM array with no
        // call into the recompiler.
        internal static ulong NativeIopRam8 => _nativeIopRam8;
        internal static ulong NativeIopScratch8 => _nativeIopScratch8;
        internal static ulong NativeRom08 => _nativeRom08;

        private static void PinNativeMemory()
        {
            if (_iopRamCacheValid == null)
                _iopRamCacheValid = new byte[(int)(RAM.SIZE_IOP / 4)];
            if (!_iopRamCacheValidHandle.IsAllocated)
                _iopRamCacheValidHandle = GCHandle.Alloc(_iopRamCacheValid, GCHandleType.Pinned);

            _nativeIopRam8 = (ulong)RAM.IOP;
            _nativeIopScratch8 = (ulong)RAM.IOP_SCRATCHPAD;
            _nativeRom08 = (ulong)RAM.ROM0;
            _nativeIopRamCacheValid = (ulong)_iopRamCacheValidHandle.AddrOfPinnedObject().ToInt64();
            *NativeIopRamCacheValidCell = _nativeIopRamCacheValid;
        }

        private static readonly long _sifRead8SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifRead8S;
        private static readonly long _sifRead8UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifRead8U;
        private static readonly long _sifRead16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifRead16;
        private static readonly long _sifRead32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifRead32;
        private static readonly long _sifWrite8Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifWrite8;
        private static readonly long _sifWrite16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifWrite16;
        private static readonly long _sifWrite32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&SifWrite32;

        // A watched page (Debugger.MemoryWatches): the managed IOP accessor at the virtual
        // address (the access path hands it over instead of the offset), which tests the watch
        // and performs the access as the page's own type.
        internal static readonly long _watchRead8SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchRead8S;
        internal static readonly long _watchRead8UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchRead8U;
        internal static readonly long _watchRead16SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchRead16S;
        internal static readonly long _watchRead16UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchRead16U;
        internal static readonly long _watchRead32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchRead32;
        internal static readonly long _watchReadLwlPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchReadLwl;
        internal static readonly long _watchReadLwrPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchReadLwr;
        internal static readonly long _watchWrite8Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchWrite8;
        internal static readonly long _watchWrite16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchWrite16;
        internal static readonly long _watchWrite32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchWrite32;
        internal static readonly long _watchWriteSwlPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchWriteSwl;
        internal static readonly long _watchWriteSwrPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&WatchWriteSwr;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchRead8S(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, 8);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchRead8U(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, 9);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchRead16S(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, 16);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchRead16U(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, 17);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchRead32(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, 32);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchReadLwl(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, -32);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchReadLwr(Register32* g, uint a, int r) => _iop.tlb.TLB_Read_IOP(_iop, a, r & 31, -33);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchWrite8(Register32* g, uint a, int r) => _iop.tlb.TLB_Write_IOP(_iop, a, r & 31, 8);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchWrite16(Register32* g, uint a, int r) => _iop.tlb.TLB_Write_IOP(_iop, a, r & 31, 16);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchWrite32(Register32* g, uint a, int r) => _iop.tlb.TLB_Write_IOP(_iop, a, r & 31, 32);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchWriteSwl(Register32* g, uint a, int r) => _iop.tlb.TLB_Write_IOP(_iop, a, r & 31, -32);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int WatchWriteSwr(Register32* g, uint a, int r) => _iop.tlb.TLB_Write_IOP(_iop, a, r & 31, -33);

        private static readonly long _hwRead8SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwRead8S;
        private static readonly long _hwRead8UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwRead8U;
        private static readonly long _hwRead16SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwRead16S;
        private static readonly long _hwRead16UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwRead16U;
        private static readonly long _hwRead32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwRead32;
        internal static long SifWrite8Ptr => _sifWrite8Ptr;
        internal static long SifWrite16Ptr => _sifWrite16Ptr;
        internal static long SifWrite32Ptr => _sifWrite32Ptr;
        internal static long HwWrite8Ptr => _hwWrite8Ptr;
        internal static long HwWrite16Ptr => _hwWrite16Ptr;
        internal static long HwWrite32Ptr => _hwWrite32Ptr;
        internal static long SifRead8SPtr => _sifRead8SPtr;
        internal static long SifRead8UPtr => _sifRead8UPtr;
        internal static long SifRead16Ptr => _sifRead16Ptr;
        internal static long SifRead32Ptr => _sifRead32Ptr;

        // The TLB's emitted IOP hardware reader falls back to these for the registers
        // it does not carry. Same thunks the footer would have called directly.
        internal static long HwRead8SPtr => _hwRead8SPtr;
        internal static long HwRead8UPtr => _hwRead8UPtr;
        internal static long HwRead16SPtr => _hwRead16SPtr;
        internal static long HwRead16UPtr => _hwRead16UPtr;
        internal static long HwRead32Ptr => _hwRead32Ptr;

        private static readonly long _hwWrite8Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwWrite8;
        private static readonly long _hwWrite16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwWrite16;
        private static readonly long _hwWrite32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&HwWrite32;

        private static readonly long _spu2Read16SPtr = PX86.PS2Emulator.HWController.SPU2.Read16Entry(signed: true);
        private static readonly long _spu2Read16UPtr = PX86.PS2Emulator.HWController.SPU2.Read16Entry(signed: false);
        private static readonly long _spu2Write16Ptr = PX86.PS2Emulator.HWController.SPU2.Write16Entry();

        private static readonly long _cdvdRead8SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead8S;
        private static readonly long _cdvdRead8UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead8U;
        private static readonly long _cdvdRead16SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead16S;
        private static readonly long _cdvdRead16UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead16U;
        private static readonly long _cdvdRead32SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead32S;
        private static readonly long _cdvdRead32UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdRead32U;
        private static readonly long _cdvdWrite8Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdWrite8;
        private static readonly long _cdvdWrite16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdWrite16;
        private static readonly long _cdvdWrite32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&CdvdWrite32;

        private static readonly long _dev9Read8SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read8S;
        private static readonly long _dev9Read8UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read8U;
        private static readonly long _dev9Read16SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read16S;
        private static readonly long _dev9Read16UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read16U;
        private static readonly long _dev9Read32SPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read32S;
        private static readonly long _dev9Read32UPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Read32U;
        private static readonly long _dev9ReadLwlPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9ReadLwl;
        private static readonly long _dev9ReadLwrPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9ReadLwr;
        private static readonly long _dev9Write8Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Write8;
        private static readonly long _dev9Write16Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Write16;
        private static readonly long _dev9Write32Ptr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9Write32;
        private static readonly long _dev9WriteSwlPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9WriteSwl;
        private static readonly long _dev9WriteSwrPtr = (long)(delegate* unmanaged[Cdecl]<Register32*, uint, int, int>)&Dev9WriteSwr;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifRead8S(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Read_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 8, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifRead8U(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Read_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 8, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifRead16(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Read_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 16, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifRead32(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Read_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 32, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifWrite8(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Write_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 8); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifWrite16(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Write_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 16); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int SifWrite32(Register32* g, uint a, int r) { fixed (uint* s = RAM.IOP_SIF) _iop.tlb.HW_Write_IOP(_iop, a, (byte*)s, (ushort*)s, s, r & 31, 32); return 0; }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwRead8S(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Read_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 8, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwRead8U(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Read_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 8, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwRead16S(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Read_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 16, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwRead16U(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Read_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 16, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwRead32(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Read_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 32, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwWrite8(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Write_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 8); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwWrite16(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Write_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 16); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int HwWrite32(Register32* g, uint a, int r) { fixed (uint* h = RAM.IOP_HW_REGS) _iop.tlb.HW_Regs_Write_IOP(_iop, a, (byte*)h, (ushort*)h, h, r & 31, 32); return 0; }


        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead8S(Register32* g, uint a, int r) { g[r & 31].s32 = (sbyte)(byte)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead8U(Register32* g, uint a, int r) { g[r & 31].u32 = (byte)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead16S(Register32* g, uint a, int r) { g[r & 31].s32 = (short)(ushort)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead16U(Register32* g, uint a, int r) { g[r & 31].u32 = (ushort)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead32S(Register32* g, uint a, int r) { g[r & 31].s32 = (int)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdRead32U(Register32* g, uint a, int r) { g[r & 31].u32 = PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdWrite8(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a, g[r & 31].u8_1, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdWrite16(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a, g[r & 31].u16_1, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int CdvdWrite32(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a, g[r & 31].u32, 2); return 0; }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read8S(Register32* g, uint a, int r) { g[r & 31].s32 = (sbyte)(byte)PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read8U(Register32* g, uint a, int r) { g[r & 31].u32 = (byte)PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read16S(Register32* g, uint a, int r) { g[r & 31].s32 = (short)(ushort)PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read16U(Register32* g, uint a, int r) { g[r & 31].u32 = (ushort)PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read32S(Register32* g, uint a, int r) { g[r & 31].s32 = (int)PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Read32U(Register32* g, uint a, int r) { g[r & 31].u32 = PX86.PS2Emulator.HWController.Dev9.ReadStatic(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9ReadLwl(Register32* g, uint a, int r) { int i=r&31; uint w=PX86.PS2Emulator.HWController.Dev9.ReadStatic(a&~3u,2); int sh=(int)((a&3u)^3u)*8; uint m=0xFFFFFFFFu<<sh; g[i].u32=(g[i].u32&~m)|(w<<sh); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9ReadLwr(Register32* g, uint a, int r) { int i=r&31; uint w=PX86.PS2Emulator.HWController.Dev9.ReadStatic(a&~3u,2); int sh=(int)(a&3u)*8; uint m=0xFFFFFFFFu>>sh; g[i].u32=(g[i].u32&~m)|(w>>sh); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Write8(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Dev9.WriteStatic(a, g[r & 31].u8_1, 0); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Write16(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Dev9.WriteStatic(a, g[r & 31].u16_1, 1); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9Write32(Register32* g, uint a, int r) { PX86.PS2Emulator.HWController.Dev9.WriteStatic(a, g[r & 31].u32, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9WriteSwl(Register32* g, uint a, int r) { int i=r&31; uint aa=a&~3u,w=PX86.PS2Emulator.HWController.Dev9.ReadStatic(aa,2); int sh=(int)((a&3u)^3u)*8; uint m=0xFFFFFFFFu>>sh; PX86.PS2Emulator.HWController.Dev9.WriteStatic(aa,(w&~m)|(g[i].u32>>sh),2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Dev9WriteSwr(Register32* g, uint a, int r) { int i=r&31; uint aa=a&~3u,w=PX86.PS2Emulator.HWController.Dev9.ReadStatic(aa,2); int sh=(int)(a&3u)*8; uint m=0xFFFFFFFFu<<sh; PX86.PS2Emulator.HWController.Dev9.WriteStatic(aa,(w&~m)|(g[i].u32<<sh),2); return 0; }



        private static void MarkRamCacheValid(IOP iop, IopDecodedOps cache, int index)
        {
            if (_iopRamCacheValid == null || iop == null || cache == null)
                return;

            if (cache.Jit != iop.IOP_RAM_JitCache)
                return;

            if ((uint)index < (uint)_iopRamCacheValid.Length)
                _iopRamCacheValid[index] = 1;
        }

        public static BlockDelegateX86 Recompile(int index)
        {
            if (_iop == null)
                return null!;

            return Recompile(_iop, index, DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(int index, int scanLimit)
        {
            if (_iop == null)
                return null!;

            return Recompile(_iop, index, scanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(IOP iop, int index)
        {
            return iop != null ? Recompile(iop, index, DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet) : null;
        }


        public static void SetTrace(bool enabled)
        {
            EnableTraceLog = enabled;
            TouchTraceFile();
            if (enabled)
                TraceAppend("IOP JITx86 Trace Enabled");
        }

        public static void SetTracePath(string path)
        {
            TraceFlush();

            if (!string.IsNullOrWhiteSpace(path))
            {
                TraceLogPath = Path.IsPathRooted(path)
                    ? Path.GetFullPath(path)
                    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
            }

            TouchTraceFile();
        }

        // Trace records are committed immediately. Recompile logs must survive
        // native faults and must never be reconstructed after execution.
        public static void TraceAppend(string text)
        {
            if (!EnableTraceLog)
                return;

            lock (TraceLock)
            {
                try
                {
                    LastTraceError = null;
                    string dir = Path.GetDirectoryName(TraceLogPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    File.AppendAllText(
                        TraceLogPath,
                        text.EndsWith(Environment.NewLine) ? text : text + Environment.NewLine);
                }
                catch (Exception ex)
                {
                    LastTraceError = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        public static void TraceFlush()
        {
            // Immediate writes have nothing to flush.
        }

        private static void TouchTraceFile()
        {
            lock (TraceLock)
            {
                try
                {
                    LastTraceError = null;
                    string dir = Path.GetDirectoryName(TraceLogPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    if (!File.Exists(TraceLogPath))
                        File.WriteAllText(TraceLogPath, string.Empty);
                }
                catch (Exception ex)
                {
                    LastTraceError = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        public static BlockDelegateX86 Recompile(IOP iop, int index, int scanLimit)
        {
            return Recompile(iop, index, scanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(IOP iop, int index, int scanLimit, X86InstructionSet instructionSet)
        {
            if (IntPtr.Size != 8)
                return null;

            if (iop == null)
                return null;
            if (!ReferenceEquals(_iop, iop))
                _iop = iop;
            IopDecodedOps cache = _ops;
            cache.Begin(iop);
            if ((uint)index >= (uint)cache.Count)
                return null;

            if (scanLimit <= 0)
                scanLimit = DefaultLinearScanLimit;

            instructionSet ??= X86InstructionDispatch.ActiveInstructionSet;

            if (!cache.IsCached(index))
                ClearInvalidatedEntryForRecompile(cache.Jit, index);
            else
                PruneStaleOwners(cache.Jit, index);

            if (!EnsureDecoded(iop, cache, index))
            {
                MarkNotCompiled(cache, index);
                return null;
            }

            if (!CanJitDecoded(instructionSet, ref cache[index], index, cache.Count))
                return null;

            X86BlockShape shape = X86BlockScanner.Build(
                iop, cache, index, scanLimit, instructionSet, EnableTraceLog);

            if (shape == null || shape.OrderedIndices == null || shape.OrderedIndices.Length == 0 ||
                shape.OwnedIndices == null || shape.OwnedIndices.Length == 0)
            {
                EmitShapeTrace(iop, cache, index, shape, 0, 0);
                return null;
            }

            X86BuildResult build = X86BlockBuilder.Build(
                iop, cache, shape, X64RegPlan.Default(), instructionSet);

            if (build == null || !build.NativeComplete || build.Code == null ||
                build.CodeLength == 0 || build.NativeOpCount <= 0)
            {
                EmitShapeTrace(iop, cache, index, shape, 0, 0);
                return null;
            }

            // The scanner trace is committed before executable memory allocation and
            // before the native delegate is prepared. A native fault cannot erase it.
            EmitShapeTrace(iop, cache, index, shape, build.NativeOpCount, build.EmittedX86InstructionCount);

            IntPtr mem = PlaceGroupBlock(build, out int allocatedBytes);

            BlockDelegateX86 exec = Marshal.GetDelegateForFunctionPointer<BlockDelegateX86>(mem);
            RuntimeHelpers.PrepareDelegate(exec);

            MarkCompiled(cache, index, shape.MaxIndex, shape.OwnedIndices,
                         build.NativeOpCount, build.EmittedX86InstructionCount, exec, mem);
            return exec;
        }


        internal static IntPtr RecompileChain(IOP iop, int index, int scanLimit, X86InstructionSet instructionSet, nint chainLinkPtr, nint normalChainLinkPtr, nint staticBranchChainLinkPtr)
        {
            if (chainLinkPtr == 0 || normalChainLinkPtr == 0 || staticBranchChainLinkPtr == 0)
                return IntPtr.Zero;
            if (IntPtr.Size != 8)
                return IntPtr.Zero;
            if (iop == null)
                return IntPtr.Zero;
            if (!ReferenceEquals(_iop, iop))
                _iop = iop;
            IopDecodedOps cache = _ops;
            cache.Begin(iop);
            if ((uint)index >= (uint)cache.Count)
                return IntPtr.Zero;

            if (scanLimit <= 0)
                scanLimit = DefaultLinearScanLimit;
            instructionSet ??= X86InstructionDispatch.ActiveInstructionSet;

            if (!cache.IsCached(index))
                ClearInvalidatedEntryForRecompile(cache.Jit, index);
            else
                PruneStaleOwners(cache.Jit, index);

            if (!EnsureDecoded(iop, cache, index))
            {
                MarkNotCompiled(cache, index);
                return IntPtr.Zero;
            }

            if (!CanJitDecoded(instructionSet, ref cache[index], index, cache.Count))
                return IntPtr.Zero;

            X86BlockShape shape = X86BlockScanner.Build(
                iop, cache, index, scanLimit, instructionSet, EnableTraceLog);
            if (shape == null || shape.OrderedIndices == null || shape.OrderedIndices.Length == 0 ||
                shape.OwnedIndices == null || shape.OwnedIndices.Length == 0)
                return IntPtr.Zero;

            X64RegPlan plan = X64RegPlan.Chain(chainLinkPtr, normalChainLinkPtr, staticBranchChainLinkPtr);
            X86BuildResult build = X86BlockBuilder.Build(
                iop, cache, shape, plan, instructionSet);
            if (build == null || !build.NativeComplete || build.Code == null ||
                build.CodeLength == 0 || build.NativeOpCount <= 0)
                return IntPtr.Zero;

            IntPtr mem = PlaceGroupBlock(build, out int allocatedBytes);

            MarkCompiled(cache, index, shape.MaxIndex, shape.OwnedIndices,
                         build.NativeOpCount, build.EmittedX86InstructionCount, null, mem);
            return mem;
        }

        [ThreadStatic] private static X64Emitter _pendingDelayEmitter;
        private static IntPtr _pendingDelayCode;

        internal static IntPtr CompilePendingDelaySlot(IOP iop, bool chain)
        {
            int index = iop.runState->GlobalIndex;
            IopDecodedOps cache = _ops;
            cache.Begin(iop);
            if (!EnsureDecoded(iop, cache, index)) return IntPtr.Zero;
            ref ICacheEntry op = ref cache[index];
            X64RegPlan p = chain
                ? X64RegPlan.Chain(_iopChainLinkPtr, _iopNormalChainLinkPtr, _iopStaticBranchChainLinkPtr)
                : X64RegPlan.Default();
            p.ICacheBasePtr = (long)iop.JitICache;
            p.ICacheCount = cache.Count;
            p.EmittingDelaySlot = true;
            p.UseTlbMapBase = true;
            X64Emitter x = _pendingDelayEmitter ??= new X64Emitter();
            x.Reset();
            X86BlockEmitter.EmitInitBlock(x, p, iop);
            if (chain && op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL)
                x.MovMem32Imm32(X64Reg.RSP, ChainOldBranchRsp, 0);
            if (!X86InstructionDispatch.ActiveInstructionSet.TryEmit(x, p, ref op)) return IntPtr.Zero;
            if (!chain)
            {
                x.MovMem32Imm32(p.IsBranchingBase, RunStateGlobalIndex, index);
            }
            X86BlockEmitter.EmitReturnBlock(x, p, 0);
            EmitSpecialMemoryFooter(x);
            X86BlockEmitter.EmitNativeInvalidationFooter(x, p);
            IntPtr previous = _pendingDelayCode;
            byte[] unwind = x.GetWindowsUnwindBuffer(out int unwindLength);
            _pendingDelayCode = JITx86ExecutableMemory.Allocate(x.Code.Buffer, x.Code.Count,
                unwind, unwindLength, out int allocatedBytes);

            if (previous != IntPtr.Zero) JITx86ExecutableMemory.Free(previous);
            return _pendingDelayCode;
        }


        private sealed class EmitState
        {
            public IOP Iop;
            public IopDecodedOps Cache;
            public X64Emitter X;
            public X64RegPlan P;
            public X86InstructionSet Set;
            public int BlockStart;
            public int ScanLimit;
            // Compile-time scan/tracing limit only; never emitted as runtime cycles.
            public int Count;
            public int MaxIndex = -1;
            public HashSet<int> Owned = new HashSet<int>();
            public HashSet<int> JalStack;
            public List<TraceRow> Trace;
        }

        private struct TraceRow
        {
            public int Index;      // < 0 => marker-only row
            public int Depth;
            public string Note;    // JIT-column annotation
            public string Marker;  // full-line marker
        }

        private enum StreamResult { PathEnded, InlineReturned, Aborted }

        private static void Own(EmitState st, int index)
        {
            st.Owned.Add(index);
            if (index > st.MaxIndex)
                st.MaxIndex = index;
        }

        // ------------------------------------------------------------------
        // 5a.2: compile-time constant GPR tracking.
        //
        // The stream emits the block's single in-block runtime path (branch
        // taken edges are terminal), so values folded here are exact at the
        // matching runtime point.  Called once per emitted instruction, on
        // the FIRST emission only for dual-edge delay slots (re-emissions of
        // the same delay merely lose optimization, never correctness: both
        // runtime edges see the same pre-branch register state).
        // Unhandled opcodes conservatively clear all tracked values.
        private static void TrackConstants(X64RegPlan p, ref ICacheEntry op)
        {
            if (op.u32 == 0) // canonical NOP
                return;

            uint a, b;
            switch (op.Index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_LUI:
                    p.SetConstGpr(op.Rt, unchecked((uint)op.uImm << 16));
                    return;

                case global::PX86.R3000A.OpIndexes.ASM_ADDI:
                case global::PX86.R3000A.OpIndexes.ASM_ADDIU:
                    // ADDI overflow raises an exception exit; the in-block
                    // continuation is only reached without overflow, so the
                    // wrapped value is exact there.
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, unchecked(a + (uint)op.Imm));
                    else p.ClearConstGpr(op.Rt);
                    return;

                case global::PX86.R3000A.OpIndexes.ASM_ORI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a | (uint)op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_ANDI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a & (uint)op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_XORI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a ^ (uint)op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;

                case global::PX86.R3000A.OpIndexes.ASM_ADD:
                case global::PX86.R3000A.OpIndexes.ASM_ADDU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked(a + b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SUB:
                case global::PX86.R3000A.OpIndexes.ASM_SUBU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked(a - b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_AND:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a & b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_OR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a | b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_XOR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a ^ b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_NOR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, ~(a | b));
                    else p.ClearConstGpr(op.Rd);
                    return;

                case global::PX86.R3000A.OpIndexes.ASM_SLT:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, (int)a < (int)b ? 1u : 0u);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SLTU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a < b ? 1u : 0u);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SLTI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, (int)a < op.Imm ? 1u : 0u);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SLTIU:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a < unchecked((uint)op.Imm) ? 1u : 0u);
                    else p.ClearConstGpr(op.Rt);
                    return;

                case global::PX86.R3000A.OpIndexes.ASM_SLL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a << op.Sa);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SRL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a >> op.Sa);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SRA:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((uint)((int)a >> op.Sa)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SLLV:
                    if (p.TryGetConstGpr(op.Rt, out a) && p.TryGetConstGpr(op.Rs, out b)) p.SetConstGpr(op.Rd, a << (int)(b & 31));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SRLV:
                    if (p.TryGetConstGpr(op.Rt, out a) && p.TryGetConstGpr(op.Rs, out b)) p.SetConstGpr(op.Rd, a >> (int)(b & 31));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_SRAV:
                    if (p.TryGetConstGpr(op.Rt, out a) && p.TryGetConstGpr(op.Rs, out b)) p.SetConstGpr(op.Rd, unchecked((uint)((int)a >> (int)(b & 31))));
                    else p.ClearConstGpr(op.Rd);
                    return;

                // Loads and coprocessor moves write an unpredictable value.
                case global::PX86.R3000A.OpIndexes.ASM_LB:
                case global::PX86.R3000A.OpIndexes.ASM_LBU:
                case global::PX86.R3000A.OpIndexes.ASM_LH:
                case global::PX86.R3000A.OpIndexes.ASM_LHU:
                case global::PX86.R3000A.OpIndexes.ASM_LW:
                case global::PX86.R3000A.OpIndexes.ASM_LWL:
                case global::PX86.R3000A.OpIndexes.ASM_LWR:
                case global::PX86.R3000A.OpIndexes.ASM_MFC0:
                    p.ClearConstGpr(op.Rt);
                    return;
                case global::PX86.R3000A.OpIndexes.ASM_MFHI:
                case global::PX86.R3000A.OpIndexes.ASM_MFLO:
                    p.ClearConstGpr(op.Rd);
                    return;

                // No GPR writes.
                case global::PX86.R3000A.OpIndexes.ASM_SB:
                case global::PX86.R3000A.OpIndexes.ASM_SH:
                case global::PX86.R3000A.OpIndexes.ASM_SW:
                case global::PX86.R3000A.OpIndexes.ASM_SWL:
                case global::PX86.R3000A.OpIndexes.ASM_SWR:
                case global::PX86.R3000A.OpIndexes.ASM_MULT:
                case global::PX86.R3000A.OpIndexes.ASM_MULTU:
                case global::PX86.R3000A.OpIndexes.ASM_DIV:
                case global::PX86.R3000A.OpIndexes.ASM_DIVU:
                case global::PX86.R3000A.OpIndexes.ASM_MTHI:
                case global::PX86.R3000A.OpIndexes.ASM_MTLO:
                case global::PX86.R3000A.OpIndexes.ASM_MTC0:
                case global::PX86.R3000A.OpIndexes.ASM_RFE:
                case global::PX86.R3000A.OpIndexes.ASM_CACHE:
                case global::PX86.R3000A.OpIndexes.ASM_BC0F:
                case global::PX86.R3000A.OpIndexes.ASM_BC0T:
                case global::PX86.R3000A.OpIndexes.ASM_SYSCALL:
                case global::PX86.R3000A.OpIndexes.ASM_BREAK:
                case global::PX86.R3000A.OpIndexes.ASM_TEQ:
                case global::PX86.R3000A.OpIndexes.ASM_TEQI:
                case global::PX86.R3000A.OpIndexes.ASM_TGE:
                case global::PX86.R3000A.OpIndexes.ASM_TGEI:
                case global::PX86.R3000A.OpIndexes.ASM_TGEIU:
                case global::PX86.R3000A.OpIndexes.ASM_TGEU:
                case global::PX86.R3000A.OpIndexes.ASM_TLT:
                case global::PX86.R3000A.OpIndexes.ASM_TLTI:
                case global::PX86.R3000A.OpIndexes.ASM_TLTIU:
                case global::PX86.R3000A.OpIndexes.ASM_TLTU:
                case global::PX86.R3000A.OpIndexes.ASM_TNE:
                case global::PX86.R3000A.OpIndexes.ASM_TNEI:
                // Control flow: link writes are tracked at their emission sites.
                case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                case global::PX86.R3000A.OpIndexes.ASM_BNE:
                case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZAL:
                case global::PX86.R3000A.OpIndexes.ASM_J:
                case global::PX86.R3000A.OpIndexes.ASM_JAL:
                case global::PX86.R3000A.OpIndexes.ASM_JALR:
                case global::PX86.R3000A.OpIndexes.ASM_JR:
                    return;

                default:
                    p.ClearAllConstGpr();
                    return;
            }
        }

        private static uint[] SnapshotConsts(X64RegPlan p)
        {
            uint[] s = new uint[33];
            Array.Copy(p.ConstGprVal, s, 32);
            s[32] = p.ConstGprMask;
            return s;
        }

        private static void RestoreConsts(X64RegPlan p, uint[] s)
        {
            Array.Copy(s, p.ConstGprVal, 32);
            p.ConstGprMask = s[32];
        }

        private static uint TraceAddr(IOP iop, int index)
        {
            return unchecked((uint)(index << 2) | (iop != null ? iop.runState->BaseAddress : 0u));
        }

        private static void TraceInstr(EmitState st, int index, int depth, string note)
        {
            if (st.Trace == null)
                return;

            st.Trace.Add(new TraceRow { Index = index, Depth = depth, Note = note });
        }

        private static void TraceSkip(EmitState st, int target)
        {
            if (st.Trace == null)
                return;

            st.Trace.Add(new TraceRow { Index = -1, Marker = "~ Skip To " + TraceAddr(st.Iop, target).ToString("X8") + " ~" });
        }

        private static void TraceStop(EmitState st, int index, string reason)
        {
            if (st.Trace == null)
                return;

            st.Trace.Add(new TraceRow { Index = index, Note = "~~~~ Scan Stop: " + reason });
        }

        // A path that cannot continue ends with a normal exit so the run loop
        // advances PC to the stopping instruction; nothing is left half-open.
        private static StreamResult EndOpenPath(EmitState st, int cursor, string reason)
        {
            TraceStop(st, cursor, reason);
            if (st.Count == 0)
                return StreamResult.Aborted;

            X86BlockEmitter.EmitNormalBlockExitBlock(st.X, st.P, cursor - 1, 0);
            return StreamResult.PathEnded;
        }

        // Emits one delay-slot instruction.  SYSCALL/BREAK are legal delay-slot
        // work as path terminals (their exception exits fire in the slot).
        private static bool EmitStreamDelaySlot(EmitState st, int delayIndex, int jalDepth, bool traceRow, out bool terminated)
        {
            X86BlockEmitter.EmitRetireCount(st.X, st.P);
            terminated = false;
            ref ICacheEntry delay = ref st.Cache[delayIndex];
            delay.iIndex = delayIndex;
            st.Cache.Jit[delayIndex].isPolling = false;

            if (traceRow)
                TraceInstr(st, delayIndex, jalDepth, null);
            Own(st, delayIndex);

            if (delay.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL)
            {
                X86BlockEmitter.EmitSyscallExitBlock(st.X, st.P, delayIndex, delaySlot: true);
                terminated = true;
                return true;
            }

            if (delay.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK)
            {
                st.P.EmittingDelaySlot = true;
                X86BlockEmitter.EmitExceptionExitBlock(st.X, st.P, delayIndex, EXC_Breakpoint);
                st.P.EmittingDelaySlot = false;
                terminated = true;
                return true;
            }

            st.P.EmittingDelaySlot = true;
            bool emitted = st.Set.TryEmit(st.X, st.P, ref delay);
            st.P.EmittingDelaySlot = false;
            if (!emitted)
                return false;

            terminated = IsControlFlow(delay.Index) || IsUnconditionalTrap(delay.Index);

            // Constants follow the FIRST emission only (traceRow==false marks a
            // dual-edge re-emission of the same delay: both runtime edges see
            // identical pre-branch state, so tracking it twice would corrupt
            // the continuation's view).
            if (traceRow)
                TrackConstants(st.P, ref delay);
            return true;
        }


        // EE-style scan-first single-forward-branch block builder.
        // The scanner discovers the complete prefix, delay slot, fallthrough path,
        // and taken path before a single byte of native CFG is emitted.  The branch
        // itself is only a host conditional jump; it never publishes isBranching.
        // Each retained path must end in its own architectural terminal.
        private static bool TryEmitEeStyleForwardBranchBlock(EmitState st, int start, out StreamResult result)
        {
            result = StreamResult.Aborted;
            IOP iop = st.Iop;
            IopDecodedOps cache = st.Cache;
            X86InstructionSet set = st.Set;

            int branch = -1;
            int cursor = start;
            int hardEnd = Math.Min(cache.Count - 1, start + st.ScanLimit - 1);

            // Scan the common linear prefix exactly as the EE scanner does: stop
            // at the first control-flow instruction, but do not emit anything yet.
            while (cursor <= hardEnd)
            {
                if (!EnsureDecoded(iop, cache, cursor))
                    return false;
                ref ICacheEntry op = ref cache[cursor];
                if (IsConditionalBranch(ref op))
                {
                    int target = op.bTarget;
                    if (target > cursor + 1 && target <= hardEnd)
                        branch = cursor;
                    break;
                }
                if (IsControlFlow(op.Index) || op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL ||
                    op.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK || IsUnconditionalTrap(op.Index))
                    return false;
                cursor++;
            }

            if (branch < 0)
                return false;

            ref ICacheEntry branchOp = ref cache[branch];
            int delay = branch + 1;
            int fallthrough = branch + 2;
            int targetIndex = branchOp.bTarget;
            if ((uint)delay >= (uint)cache.Count ||
                !EnsureDecoded(iop, cache, delay) ||
                !IsLegalJitDelaySlot(set, ref cache[delay]))
                return false;

            // Discover both retained paths before emission.  A path is accepted
            // only when it reaches a real terminal (J/JAL/JR/JALR/system trap)
            // without another conditional branch.  More complex CFG shapes fall
            // through to the full scanner path instead of being half-emitted.
            if (!ScanEeLinearTerminalPath(st, fallthrough, hardEnd, out int fallTerminal, out int fallEnd) ||
                !ScanEeLinearTerminalPath(st, targetIndex, hardEnd, out int takenTerminal, out int takenEnd))
                return false;

            // Common prefix.
            for (int i = start; i < branch; i++)
            {
                ref ICacheEntry op = ref cache[i];
                op.iIndex = i;
                cache.Jit[i].isPolling = false;
                TraceInstr(st, i, 0, null);
                Own(st, i);
                if (!set.TryEmit(st.X, st.P, ref op))
                    return false;
                TrackConstants(st.P, ref op);
                st.Count++;
            }

            branchOp.iIndex = branch;
            st.Cache.Jit[branch].isPolling = false;
            TraceInstr(st, branch, 0, "-> [" + TraceAddr(iop, targetIndex).ToString("X8") + "]");
            Own(st, branch);

            bool link = branchOp.Index == global::PX86.R3000A.OpIndexes.ASM_BGEZAL || branchOp.Index == global::PX86.R3000A.OpIndexes.ASM_BLTZAL;
            if (link) EmitLinkWrite(st.X, st.P, 31, branchOp.iIndex);
            int takenRel = EmitBranchConditionToTaken(st.X, st.P, ref branchOp, out bool constKnown, out bool constTaken);
            if (!constKnown && takenRel < 0)
                return false;

            int prefixInstructions = st.Count;
            uint[] branchConsts = SnapshotConsts(st.P);

            if (!constKnown || !constTaken)
            {
                // Not-taken host path.  The delay slot belongs to this edge and is
                // emitted before the fallthrough body, exactly like the EE builder.
                st.Count = prefixInstructions;
                RestoreConsts(st.P, branchConsts);
                if (!EmitStreamDelaySlot(st, delay, 0, true, out bool delayTerminal))
                    return false;
                st.Count = prefixInstructions + 2;
                if (!delayTerminal && !EmitEeLinearTerminalPath(st, fallthrough, fallTerminal, fallEnd, 0))
                    return false;
            }

            if (!constKnown)
                st.X.PatchRel32(takenRel, st.X.Position);

            if (!constKnown || constTaken)
            {
                // Taken host path.  No dispatcher handoff is emitted by the
                // conditional branch; only the terminal reached by this path exits.
                st.Count = prefixInstructions;
                RestoreConsts(st.P, branchConsts);
                if (!EmitStreamDelaySlot(st, delay, 0, false, out bool delayTerminal))
                    return false;
                st.Count = prefixInstructions + 2;
                if (!delayTerminal && !EmitEeLinearTerminalPath(st, targetIndex, takenTerminal, takenEnd, 0))
                    return false;
            }

            st.MaxIndex = Math.Max(st.MaxIndex, Math.Max(fallEnd, takenEnd));
            result = StreamResult.PathEnded;
            return true;
        }

        private static bool ScanEeLinearTerminalPath(EmitState st, int start, int hardEnd, out int terminal, out int end)
        {
            terminal = -1;
            end = start - 1;
            for (int i = start; i <= hardEnd; i++)
            {
                if (!EnsureDecoded(st.Iop, st.Cache, i))
                    return false;
                ref ICacheEntry op = ref st.Cache[i];
                end = i;
                if (IsConditionalBranch(ref op))
                    return false;
                if (IsStaticAbsoluteJump(op.Index) || IsRegisterJump(ref op) ||
                    op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL || op.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                    IsUnconditionalTrap(op.Index))
                {
                    int delay = i + 1;
                    if ((IsStaticAbsoluteJump(op.Index) || IsRegisterJump(ref op)) &&
                        ((uint)delay >= (uint)st.Cache.Count ||
                         !EnsureDecoded(st.Iop, st.Cache, delay) ||
                         !IsLegalJitDelaySlot(st.Set, ref st.Cache[delay])))
                        return false;
                    terminal = i;
                    end = IsStaticAbsoluteJump(op.Index) || IsRegisterJump(ref op) ? delay : i;
                    return true;
                }
            }
            return false;
        }

        private static bool EmitEeLinearTerminalPath(EmitState st, int start, int terminal, int end, int depth)
        {
            for (int i = start; i < terminal; i++)
            {
                ref ICacheEntry op = ref st.Cache[i];
                op.iIndex = i;
                st.Cache.Jit[i].isPolling = false;
                TraceInstr(st, i, depth, null);
                Own(st, i);
                if (!st.Set.TryEmit(st.X, st.P, ref op))
                    return false;
                TrackConstants(st.P, ref op);
                st.Count++;
            }

            ref ICacheEntry term = ref st.Cache[terminal];
            term.iIndex = terminal;
            st.Cache.Jit[terminal].isPolling = false;
            Own(st, terminal);

            if (IsRegisterJump(ref term))
            {
                TraceInstr(st, terminal, depth, null);
                st.X.Mov32(X64Reg.RCX, st.P.GPrBase, Gpr(term.Rs));
                EmitRegisterJumpResolve(st.X, st.P, X64Reg.RCX, terminal);
                if (term.Index == global::PX86.R3000A.OpIndexes.ASM_JALR && term.Rd != 0)
                    EmitLinkWrite(st.X, st.P, term.Rd, term.iIndex);
                if (!EmitStreamDelaySlot(st, terminal + 1, depth, true, out bool delayTerminal))
                    return false;
                st.Count += 2;
                if (!delayTerminal)
                    X86BlockEmitter.EmitRegisterJumpExitBlock(st.X, st.P);
                return true;
            }

            if (term.Index == global::PX86.R3000A.OpIndexes.ASM_J || term.Index == global::PX86.R3000A.OpIndexes.ASM_JAL)
            {
                TraceInstr(st, terminal, depth, "-> [" + TraceAddr(st.Iop, term.iTarget).ToString("X8") + "]");
                if (term.Index == global::PX86.R3000A.OpIndexes.ASM_JAL)
                    EmitLinkWrite(st.X, st.P, 31, term.iIndex);
                if (!EmitStreamDelaySlot(st, terminal + 1, depth, true, out bool delayTerminal))
                    return false;
                st.Count += 2;
                if (!delayTerminal)
                    X86BlockEmitter.EmitTerminalBranchExitBlock(st.X, st.P, term.iTarget);
                return true;
            }

            TraceInstr(st, terminal, depth, null);
            if (!st.Set.TryEmit(st.X, st.P, ref term))
                return false;
            st.Count++;
            return true;
        }

        // Streaming recursive block emitter.  One forward pass; every path is
        // terminated explicitly before returning.  jalDepth > 0 means we are
        // inside a recursively inlined JAL body, where a `jr ra` emits no jump
        // but still owns its delay slot before control resumes at the caller's
        // continuation.  inlineReturnAddress is the enclosing call's link value:
        // an inline return is only legal when ra still holds it (runtime guard).
        private static StreamResult EmitStream(EmitState st, int cursor, int verticalLimit, int jalDepth, int inlineReturnAddress = 0)
        {
            IOP iop = st.Iop;
            IopDecodedOps cache = st.Cache;
            X64Emitter x = st.X;
            X64RegPlan p = st.P;
            X86InstructionSet set = st.Set;

            while (true)
            {
                if (verticalLimit >= 0 && cursor == verticalLimit)
                {
                    // The loop body flowed back to the up-branch head: vertical
                    // block return (isBranching=4); the run loop re-enters the head.
                    X86BlockEmitter.EmitVerticalBlockExitBlock(x, p, verticalLimit - 1, 0);
                    return StreamResult.PathEnded;
                }

                if (st.Count >= st.ScanLimit || (uint)cursor >= (uint)cache.Count)
                    return EndOpenPath(st, cursor, "scan limit");

                if (!EnsureDecoded(iop, cache, cursor))
                    return EndOpenPath(st, cursor, "decode failed");

                ref ICacheEntry op = ref cache[cursor];
                op.iIndex = cursor;
                cache.Jit[cursor].isPolling = false;

                if (IsConditionalBranch(ref op))
                {
                    int target = op.bTarget;
                    int delayIndex = cursor + 1;

                    if ((uint)target >= (uint)cache.Count ||
                        (uint)delayIndex >= (uint)cache.Count ||
                        !EnsureDecoded(iop, cache, delayIndex) ||
                        !IsLegalJitDelaySlot(set, ref cache[delayIndex]))
                        return EndOpenPath(st, cursor, "illegal branch shape");

                    bool link = op.Index == global::PX86.R3000A.OpIndexes.ASM_BGEZAL || op.Index == global::PX86.R3000A.OpIndexes.ASM_BLTZAL;
                    TraceInstr(st, cursor, jalDepth, "-> [" + TraceAddr(iop, target).ToString("X8") + "]");
                    Own(st, cursor);

                    if (link) EmitLinkWrite(x, p, 31, op.iIndex);
                    int takenRel = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
                    if (!constKnown && takenRel < 0)
                        return EndOpenPath(st, cursor, "unsupported branch");


                    if (constKnown && constTaken)
                    {
                        // Compile-time always-taken: taken edge only.

                        // Report the suicide loop; the entry prologue owns the break policy.
                        if (target == cursor)
                        {
                            TraceInstr(st, cursor, jalDepth, "system halt");
                            x.MovReg64Imm64(p.T0, (long)iop.runState);
                            x.MovMem8Imm8(p.T0, RunStateSystemHault, 1);
                        }

                        if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termT))
                            return EndOpenPath(st, delayIndex, "delay emit failed");
                        st.Count += 2;
                        if (termT)
                            return StreamResult.PathEnded;

                        // Match the EE block model: a forward branch target is part
                        // of this native block. isBranching is emitted only for a
                        // real terminal edge (backward/self/out of range).
                        if (target > delayIndex && (uint)target < (uint)cache.Count)
                        {
                            TraceSkip(st, target);
                            cursor = target;
                            continue;
                        }

                        X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                        if (target <= cursor)
                            TryMarkPollingLoop(iop, cache, target, cursor, delayIndex);
                        return StreamResult.PathEnded;
                    }

                    if (constKnown)
                    {
                        // Compile-time never-taken: delay executes, no link, fallthrough.
                        if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termN))
                            return EndOpenPath(st, delayIndex, "delay emit failed");
                        st.Count += 2;
                        if (termN)
                            return StreamResult.PathEnded;
                        cursor = delayIndex + 1;
                        continue;
                    }

                    // Dynamic conditional branch is an in-block host IF. It never
                    // publishes isBranching. Each retained edge is emitted as native
                    // control flow and only the terminal instruction reached by that
                    // edge may publish a dispatcher handoff.
                    int branchPathBase = st.Count;
                    int fallthroughInstructions = branchPathBase + 2;
                    uint[] preBranchConsts = SnapshotConsts(p);

                    // Host not-taken body.
                    if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termNotTaken))
                        return EndOpenPath(st, delayIndex, "delay emit failed");

                    if (!termNotTaken)
                    {
                        st.Count = fallthroughInstructions;
                        StreamResult fallthroughResult = EmitStream(st, delayIndex + 1, -1, jalDepth);
                        if (fallthroughResult == StreamResult.InlineReturned)
                            X86BlockEmitter.EmitNormalBlockExitBlock(x, p, delayIndex, 0);
                    }

                    // Host taken body. The conditional jump lands directly here.
                    x.PatchRel32(takenRel, x.Position);
                    RestoreConsts(p, preBranchConsts);
                    st.Count = branchPathBase;
                    if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, false, out bool termTaken))
                        return EndOpenPath(st, delayIndex, "delay emit failed");

                    if (!termTaken)
                    {
                        st.Count = fallthroughInstructions;
                        if (target > delayIndex && (uint)target < (uint)cache.Count)
                        {
                            StreamResult takenResult = EmitStream(st, target, -1, jalDepth);
                            if (takenResult == StreamResult.InlineReturned)
                                X86BlockEmitter.EmitNormalBlockExitBlock(x, p, target, 0);
                        }
                        else
                        {
                            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                            if (target <= cursor)
                                TryMarkPollingLoop(iop, cache, target, cursor, delayIndex);
                        }
                    }

                    return StreamResult.PathEnded;
                }

                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_J)
                {
                    int target = op.iTarget;
                    int delayIndex = cursor + 1;

                    if (target == cursor)
                    {
                        TraceInstr(st, cursor, jalDepth, "park");
                        Own(st, cursor);
                        x.MovReg64Imm64(p.T0, (long)iop.runState);
                        x.MovMem8Imm8(p.T0, RunStateIsParked, 1);
                        X86BlockEmitter.EmitRetireCount(x, p);
                        st.Count++;
                        X86BlockEmitter.EmitReturnBlock(x, p, 0);
                        return StreamResult.PathEnded;
                    }

                    if ((uint)delayIndex >= (uint)cache.Count ||
                        !EnsureDecoded(iop, cache, delayIndex) ||
                        !IsLegalJitDelaySlot(set, ref cache[delayIndex]))
                        return EndOpenPath(st, cursor, "illegal jump shape");

                    TraceInstr(st, cursor, jalDepth, "-> [" + TraceAddr(iop, target).ToString("X8") + "]");
                    Own(st, cursor);

                    int hleIndex = GetJumpHleIndexOverride(ref cache[delayIndex]);
                    long hleHook = hleIndex >= 0 ? ResolveJumpHleHookPtr(iop, cursor, hleIndex) : 0;
                    if (hleHook != 0)
                    {
                        // HLE handlers inspect architectural execution state. Publish
                        // the index of the J instruction before crossing into managed HLE.
                        x.MovMem32Imm32(p.IsBranchingBase, RunStateGlobalIndex, cursor);
                        x.MovReg64Imm64(X64Reg.RAX, hleHook);
                        x.CallReg(X64Reg.RAX);

                        x.Cmp32Imm(X64Reg.RAX, 0);
                        int hleDeclined = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RAX, 1);
                        int hleAccepted = x.JeRel32Placeholder();
                        x.Cmp32Imm(X64Reg.RAX, 2);
                        int hleRedirected = x.JeRel32Placeholder();
                        X86BlockEmitter.EmitExceptionEaxExitBlock(x, p, cursor);
                        x.PatchRel32(hleAccepted, x.Position);
                        EmitHleAcceptedExitBlock(x, p, cursor);
                        x.PatchRel32(hleRedirected, x.Position);
                        EmitHleRedirectExitBlock(x, p, cursor);
                        x.PatchRel32(hleDeclined, x.Position);

                        if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termHleDeclined))
                            return EndOpenPath(st, delayIndex, "delay emit failed");
                        st.Count += 2;
                        if (!termHleDeclined)
                            X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                        if (target <= cursor)
                            TryMarkPollingLoop(iop, cache, target, cursor, delayIndex);
                        return StreamResult.PathEnded;
                    }

                    if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termJ))
                        return EndOpenPath(st, delayIndex, "delay emit failed");
                    st.Count += 2;
                    if (termJ)
                        return StreamResult.PathEnded;

                    if (target > delayIndex && (uint)target < (uint)cache.Count)
                    {
                        // Compile-time always-taken forward control: inline continue.
                        TraceSkip(st, target);
                        cursor = target;
                        continue;
                    }

                    // Backward/self J: terminal branch-block exit (j-to-self spins
                    // as a terminal path; polling detection throttles it).
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    if (target <= cursor)
                        TryMarkPollingLoop(iop, cache, target, cursor, delayIndex);
                    return StreamResult.PathEnded;
                }

                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_JAL)
                {
                    int target = op.iTarget;
                    int returnIndex = cursor + 2;
                    int delayIndex = cursor + 1;
                    if ((uint)delayIndex >= (uint)cache.Count ||
                        !EnsureDecoded(iop, cache, delayIndex) ||
                        !IsLegalJitDelaySlot(set, ref cache[delayIndex]))
                        return EndOpenPath(st, cursor, "illegal jump shape");

                    TraceInstr(st, cursor, jalDepth, "-> [" + TraceAddr(iop, target).ToString("X8") + "]");
                    Own(st, cursor);

                    // RA is architectural state: it must be emitted whether the
                    // call is inlined or terminal, even though no jump is emitted
                    // for the inline case.
                    EmitLinkWrite(x, p, 31, op.iIndex);
                    if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termJal))
                        return EndOpenPath(st, delayIndex, "delay emit failed");
                    st.Count += 2;
                    if (termJal)
                        return StreamResult.PathEnded;

                    st.JalStack ??= new HashSet<int>();
                    bool canInline =
                        jalDepth < MaxInlineJalDepth &&
                        (uint)target < (uint)cache.Count &&
                        st.JalStack.Add(target);

                    if (canInline)
                    {
                        // Recursively pull the callee in.  Its `jr ra` emits no jump
                        // but owns its delay slot, then control resumes here.
                        StreamResult body = EmitStream(st, target, -1, jalDepth + 1, (op.iIndex << 2) + 8);
                        st.JalStack.Remove(target);
                        if (body != StreamResult.InlineReturned)
                            return body;

                        TraceSkip(st, returnIndex);
                        cursor = returnIndex;
                        continue;
                    }

                    // Recursion/depth limit: terminal JAL (RA already written).
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, target);
                    return StreamResult.PathEnded;
                }

                if (IsRegisterJump(ref op))
                {
                    int delayIndex = cursor + 1;
                    if ((uint)delayIndex >= (uint)cache.Count ||
                        !EnsureDecoded(iop, cache, delayIndex) ||
                        !IsLegalJitDelaySlot(set, ref cache[delayIndex]))
                        return EndOpenPath(st, cursor, "illegal jump shape");

                    bool jalr = op.Index == global::PX86.R3000A.OpIndexes.ASM_JALR;
                    bool inlineReturn = !jalr && (op.Rs & 31) == 31 && jalDepth > 0;

                    TraceInstr(st, cursor, jalDepth, inlineReturn ? "inline return" : null);
                    Own(st, cursor);

                    if (inlineReturn)
                    {
                        // jr ra inside an inlined call: no jump is emitted for the
                        // inline resume, but that resume is only legal while ra
                        // still holds the enclosing call's link value.  If the
                        // callee (or an HLE service) redirected ra, take the real
                        // register-jump handoff so the actual return address is
                        // honored unscathed.  The delay slot executes on both edges.
                        x.Mov32(p.T0, p.GPrBase, Gpr(31));
                        x.Mov32(p.T1, p.IsBranchingBase, RunStateBaseAddress);
                        x.Or32Imm(p.T1, inlineReturnAddress & 0x1FFFFFFF);
                        x.Cmp32RegReg(p.T0, p.T1);
                        int raMatches = x.JeRel32Placeholder();

                        x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(31));
                        EmitRegisterJumpResolve(x, p, X64Reg.RCX, cursor);
                        if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termRedir))
                        {
                            x.PatchRel32(raMatches, x.Position);
                            return EndOpenPath(st, delayIndex, "delay emit failed");
                        }
                        if (!termRedir)
                            X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);

                        x.PatchRel32(raMatches, x.Position);
                        if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, false, out bool termRet))
                            return EndOpenPath(st, delayIndex, "delay emit failed");
                        st.Count += 2;
                        return termRet ? StreamResult.PathEnded : StreamResult.InlineReturned;
                    }

                    // JR/JALR are the only region-changing control: dynamic target
                    // captured before the JALR link write, then delay slot, then
                    // the isBranching=5 handoff.
                    x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rs));
                    EmitRegisterJumpResolve(x, p, X64Reg.RCX, cursor);

                    if (jalr && op.Rd != 0)
                        EmitLinkWrite(x, p, op.Rd, op.iIndex);

                    if (!EmitStreamDelaySlot(st, delayIndex, jalDepth, true, out bool termReg))
                        return EndOpenPath(st, delayIndex, "delay emit failed");
                    st.Count += 2;
                    if (!termReg)
                        X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                    return StreamResult.PathEnded;
                }

                TraceInstr(st, cursor, jalDepth, null);
                Own(st, cursor);

                if (!set.TryEmit(x, p, ref op))
                    return EndOpenPath(st, cursor, "emit failed");

                TrackConstants(p, ref op);
                st.Count += 1;

                // Path terminals: their emitters returned with exception state.
                if (op.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL ||
                    op.Index == global::PX86.R3000A.OpIndexes.ASM_BREAK ||
                    IsUnconditionalTrap(op.Index))
                    return StreamResult.PathEnded;

                cursor += 1;
            }
        }

        // Up-branch block head (vertical block).  Stage 1 emits the taken body
        // inline ending in an isBranching=4 return at the branch head boundary;
        // Stage 2 emits the fallthrough unless the branch is always-taken.
        private static StreamResult EmitVerticalHeadBranch(EmitState st, int head)
        {
            IOP iop = st.Iop;
            IopDecodedOps cache = st.Cache;
            X64Emitter x = st.X;
            X64RegPlan p = st.P;

            ref ICacheEntry op = ref cache[head];
            op.iIndex = head;
            cache.Jit[head].isPolling = false;

            int target = op.bTarget;
            int delayIndex = head + 1;
            int fallthrough = head + 2;

            if ((uint)delayIndex >= (uint)cache.Count ||
                !EnsureDecoded(iop, cache, delayIndex) ||
                !IsLegalJitDelaySlot(st.Set, ref cache[delayIndex]))
            {
                TraceStop(st, head, "illegal branch shape");
                return StreamResult.Aborted;
            }

            bool link = op.Index == global::PX86.R3000A.OpIndexes.ASM_BGEZAL || op.Index == global::PX86.R3000A.OpIndexes.ASM_BLTZAL;
            TraceInstr(st, head, 0, "-> [" + TraceAddr(iop, target).ToString("X8") + "] (vertical)");
            Own(st, head);

            if (link) EmitLinkWrite(x, p, 31, op.iIndex);
            int takenRel = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
            if (!constKnown && takenRel < 0)
            {
                TraceStop(st, head, "unsupported branch");
                return StreamResult.Aborted;
            }

            if (constKnown && !constTaken)
            {
                // Never-taken up-branch: plain fallthrough block.
                if (!EmitStreamDelaySlot(st, delayIndex, 0, true, out bool termN))
                    return EndOpenPath(st, delayIndex, "delay emit failed");
                st.Count += 2;
                if (termN)
                    return StreamResult.PathEnded;
                return EmitStream(st, fallthrough, -1, 0);
            }

            if (constKnown)
            {
                // Always-taken up-branch: Stage 1 only; fallthrough is ignored.
                if (!EmitStreamDelaySlot(st, delayIndex, 0, true, out bool termT))
                    return EndOpenPath(st, delayIndex, "delay emit failed");
                st.Count += 2;
                if (termT)
                    return StreamResult.PathEnded;
                TryMarkPollingLoop(iop, cache, target, head, delayIndex);
                TraceSkip(st, target);
                return EmitStream(st, target, head, 0);
            }

            // Dynamic vertical head: not-taken edge first in the byte stream,
            // then the taken edge flowing into the inlined body.
            if (!EmitStreamDelaySlot(st, delayIndex, 0, true, out bool termNotTaken))
                return EndOpenPath(st, delayIndex, "delay emit failed");
            st.Count += 2;

            int skipTaken = termNotTaken ? 0 : x.JmpRel32Placeholder();

            // The taken edge (link + inlined body) is a separate runtime path;
            // its constant tracking must not leak into the fallthrough stage.
            uint[] forkConsts = SnapshotConsts(p);
            x.PatchRel32(takenRel, x.Position);
            if (!EmitStreamDelaySlot(st, delayIndex, 0, false, out bool termTaken))
                return EndOpenPath(st, delayIndex, "delay emit failed");

            if (!termTaken)
            {
                TryMarkPollingLoop(iop, cache, target, head, delayIndex);
                TraceSkip(st, target);
                StreamResult body = EmitStream(st, target, head, 0);
                if (body == StreamResult.Aborted)
                    return body;
            }

            if (termNotTaken)
                return StreamResult.PathEnded;

            RestoreConsts(p, forkConsts);
            x.PatchRel32(skipTaken, x.Position);
            return EmitStream(st, fallthrough, -1, 0);
        }

        private const int MaxInlineJalDepth = 8;
        private const int WaitMaxLoopDistance = 12;

        // Wait/polling loop detection for up-branch spin loops, performed at
        // scan time instead of in the run loop.  Source of truth:
        // IOP/WaitWatcher.cs DetectPollingLoop — the allowed-op set, the raw==0
        // nop skip, the distance window, the carried-register test and the flag writes
        // are identical.
        private static void TryMarkPollingLoop(IOP iop, IopDecodedOps cache, int targetIndex, int branchIndex, int delayIndex)
        {
            if (iop == null || cache == null ||
                (uint)targetIndex >= (uint)cache.Count ||
                (uint)branchIndex >= (uint)cache.Count ||
                (uint)delayIndex >= (uint)cache.Count)
                return;

            if (targetIndex >= branchIndex)
                return;

            int distance = branchIndex - targetIndex;
            if (distance <= 0 || distance > WaitMaxLoopDistance)
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                if (i == branchIndex)
                    continue;

                if (!EnsureDecoded(iop, cache, i))
                    return;

                if (cache[i].u32 == 0)
                    continue;

                switch (cache[i].Index)
                {
                    case global::PX86.R3000A.OpIndexes.ASM_LB:
                    case global::PX86.R3000A.OpIndexes.ASM_LBU:
                    case global::PX86.R3000A.OpIndexes.ASM_LH:
                    case global::PX86.R3000A.OpIndexes.ASM_LHU:
                    case global::PX86.R3000A.OpIndexes.ASM_LW:
                    case global::PX86.R3000A.OpIndexes.ASM_AND:
                    case global::PX86.R3000A.OpIndexes.ASM_ANDI:
                    case global::PX86.R3000A.OpIndexes.ASM_OR:
                    case global::PX86.R3000A.OpIndexes.ASM_ORI:
                    case global::PX86.R3000A.OpIndexes.ASM_XOR:
                    case global::PX86.R3000A.OpIndexes.ASM_XORI:
                    case global::PX86.R3000A.OpIndexes.ASM_NOR:
                    case global::PX86.R3000A.OpIndexes.ASM_SLT:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTI:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTU:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTIU:
                    case global::PX86.R3000A.OpIndexes.ASM_MFC0:
                        break;

                    default:
                        return;
                }
            }

            if (PollingLoopCarriesGprState(cache, targetIndex, delayIndex))
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                cache.Jit[i].isPolling = true;
            }
        }

        private static bool PollingLoopCarriesGprState(IopDecodedOps cache, int start, int end)
        {
            uint* words = stackalloc uint[WaitMaxLoopDistance + 2];
            for (int i = start; i <= end; i++)
                words[i - start] = cache[i].u32;
            return IOP.PollingLoopCarriesGprState(new System.ReadOnlySpan<uint>(words, end - start + 1));
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_PRINTF() => _iop != null ? _iop.BP_PRINTF() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_KPRINTF() => _iop != null ? _iop.BP_KPRINTF() : 1;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_OPEN() => _iop != null ? _iop.BP_IOMAN_OPEN() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_CLOSE() => _iop != null ? _iop.BP_IOMAN_CLOSE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_READ() => _iop != null ? _iop.BP_IOMAN_READ() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_WRITE() => _iop != null ? _iop.BP_IOMAN_WRITE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_LSEEK() => _iop != null ? _iop.BP_IOMAN_LSEEK() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_IOCTL() => _iop != null ? _iop.BP_IOMAN_IOCTL() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_REMOVE() => _iop != null ? _iop.BP_IOMAN_REMOVE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_MKDIR() => _iop != null ? _iop.BP_IOMAN_MKDIR() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_RMDIR() => _iop != null ? _iop.BP_IOMAN_RMDIR() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_DOPEN() => _iop != null ? _iop.BP_IOMAN_DOPEN() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_DCLOSE() => _iop != null ? _iop.BP_IOMAN_DCLOSE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_DREAD() => _iop != null ? _iop.BP_IOMAN_DREAD() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_GETSTAT() => _iop != null ? _iop.BP_IOMAN_GETSTAT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_CHSTAT() => _iop != null ? _iop.BP_IOMAN_CHSTAT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_ADDDRV() => _iop != null ? _iop.BP_IOMAN_ADDDRV() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMAN_DELDRV() => _iop != null ? _iop.BP_IOMAN_DELDRV() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_OPEN() => _iop != null ? _iop.BP_IOMANX_OPEN() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_CLOSE() => _iop != null ? _iop.BP_IOMANX_CLOSE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_READ() => _iop != null ? _iop.BP_IOMANX_READ() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_WRITE() => _iop != null ? _iop.BP_IOMANX_WRITE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_LSEEK() => _iop != null ? _iop.BP_IOMANX_LSEEK() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_IOCTL() => _iop != null ? _iop.BP_IOMANX_IOCTL() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_REMOVE() => _iop != null ? _iop.BP_IOMANX_REMOVE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_MKDIR() => _iop != null ? _iop.BP_IOMANX_MKDIR() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_RMDIR() => _iop != null ? _iop.BP_IOMANX_RMDIR() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_DOPEN() => _iop != null ? _iop.BP_IOMANX_DOPEN() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_DCLOSE() => _iop != null ? _iop.BP_IOMANX_DCLOSE() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_DREAD() => _iop != null ? _iop.BP_IOMANX_DREAD() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_GETSTAT() => _iop != null ? _iop.BP_IOMANX_GETSTAT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_CHSTAT() => _iop != null ? _iop.BP_IOMANX_CHSTAT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_RENAME() => _iop != null ? _iop.BP_IOMANX_RENAME() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_CHDIR() => _iop != null ? _iop.BP_IOMANX_CHDIR() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_SYNC() => _iop != null ? _iop.BP_IOMANX_SYNC() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_MOUNT() => _iop != null ? _iop.BP_IOMANX_MOUNT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_UNMOUNT() => _iop != null ? _iop.BP_IOMANX_UNMOUNT() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_LSEEK64() => _iop != null ? _iop.BP_IOMANX_LSEEK64() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_DEVCTL() => _iop != null ? _iop.BP_IOMANX_DEVCTL() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_SYMLINK() => _iop != null ? _iop.BP_IOMANX_SYMLINK() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_READLINK() => _iop != null ? _iop.BP_IOMANX_READLINK() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_IOMANX_IOCT12() => _iop != null ? _iop.BP_IOMANX_IOCT12() : 1;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LOADCORE_RegisterLibrary() => _iop != null ? _iop.BP_LOADCORE_RegisterLibrary() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LOADCORE_ReleaseLibrary() => _iop != null ? _iop.BP_LOADCORE_ReleaseLibrary() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LOADCORE_QueryBootMode() => _iop != null ? _iop.BP_LOADCORE_QueryBootMode() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LOADCORE_RegisterModule() => _iop != null ? _iop.BP_LOADCORE_RegisterModule() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LOADCORE_ReleaseModule() => _iop != null ? _iop.BP_LOADCORE_ReleaseModule() : 1;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_MODLOAD_LoadStartModule() => _iop != null ? _iop.BP_MODLOAD_LoadStartModule() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_MODLOAD_StartModuleBuffer() => _iop != null ? _iop.BP_MODLOAD_StartModuleBuffer() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_MODLOAD_LoadModuleBuffer() => _iop != null ? _iop.BP_MODLOAD_LoadModuleBuffer() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_MODLOAD_IsIllegalBootDevice() => _iop != null ? _iop.BP_MODLOAD_IsIllegalBootDevice() : 1;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_SIFCMD_RpcLoop() => _iop != null ? _iop.BP_SIFCMD_RpcLoop() : 1;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LMBHACK_Dispatch() => _iop != null ? _iop.BP_LMBHACK_Dispatch() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LMBHACK_LoadModule() => _iop != null ? _iop.BP_LMBHACK_LoadModule() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LMBHACK_StartModule() => _iop != null ? _iop.BP_LMBHACK_StartModule() : 1;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int Hle_LMBHACK_Reserved() => _iop != null ? _iop.BP_LMBHACK_Reserved() : 1;

        private static int GetJumpHleIndexOverride(ref ICacheEntry delayOp)
        {
            uint raw = delayOp.u32;
            return (ushort)(raw >> 16) == 0x2400u ? (int)(raw & 0xFFu) : -1;
        }

        private static long ResolveJumpHleHookPtr(IOP iop, int jumpIndex, int fncIndex)
        {
            if (iop == null || iop.execRAM == null || jumpIndex <= 0 || (uint)jumpIndex >= (uint)RAM.Words(iop.execRAM))
                return 0;

            for (int i = 1; i < 50 && jumpIndex - i >= 0; i++)
            {
                int moduleIndex = jumpIndex - i;
                if (iop.execRAM[moduleIndex] != 0x41e00000u)
                    continue;

                if ((uint)(moduleIndex + 4) >= (uint)RAM.Words(iop.execRAM))
                    return 0;

                uint name1 = iop.execRAM[moduleIndex + 3];
                uint name2 = iop.execRAM[moduleIndex + 4];
                return ResolveJumpHleHookPtr(name1, name2, fncIndex);
            }

            return 0;
        }

        private static long ResolveJumpHleHookPtr(uint name1, uint name2, int fncIndex)
        {
            if (name1 == 0x69647473u && name2 == 0x0000006fu) // stdio
                return fncIndex == 4 ? (long)(delegate* unmanaged[Cdecl]<int>)&Hle_PRINTF : 0;

            if (name1 == 0x6d737973u && name2 == 0x00006d65u) // sysmem
                return fncIndex == 16 ? (long)(delegate* unmanaged[Cdecl]<int>)&Hle_KPRINTF : 0;

            if (name1 == 0x616d6f69u && name2 == 0x0000006eu) // ioman
            {
                switch (fncIndex)
                {
                    case 4: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_OPEN;
                    case 5: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_CLOSE;
                    case 6: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_READ;
                    case 7: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_WRITE;
                    case 8: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_LSEEK;
                    case 9: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_IOCTL;
                    case 10: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_REMOVE;
                    case 11: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_MKDIR;
                    case 12: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_RMDIR;
                    case 13: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_DOPEN;
                    case 14: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_DCLOSE;
                    case 15: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_DREAD;
                    case 16: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_GETSTAT;
                    case 17: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_CHSTAT;
                    case 20: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_ADDDRV;
                    case 21: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMAN_DELDRV;
                    default: return 0;
                }
            }

            if (name1 == 0x616d6f69u && name2 == 0x0000786eu) // iomanx
            {
                switch (fncIndex)
                {
                    case 4: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_OPEN;
                    case 5: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_CLOSE;
                    case 6: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_READ;
                    case 7: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_WRITE;
                    case 8: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_LSEEK;
                    case 9: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_IOCTL;
                    case 10: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_REMOVE;
                    case 11: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_MKDIR;
                    case 12: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_RMDIR;
                    case 13: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_DOPEN;
                    case 14: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_DCLOSE;
                    case 15: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_DREAD;
                    case 16: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_GETSTAT;
                    case 17: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_CHSTAT;
                    case 25: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_RENAME;
                    case 26: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_CHDIR;
                    case 27: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_SYNC;
                    case 28: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_MOUNT;
                    case 29: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_UNMOUNT;
                    case 30: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_LSEEK64;
                    case 31: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_DEVCTL;
                    case 32: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_SYMLINK;
                    case 33: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_READLINK;
                    case 34: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_IOMANX_IOCT12;
                    default: return 0;
                }
            }

            if ((name1 == 0x64616f6c) && (name2 == 0x65726f63)) // loadcore ("Module_Manager")
            {
                switch (fncIndex)
                {
                    case 6: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LOADCORE_RegisterLibrary;
                    case 7: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LOADCORE_ReleaseLibrary;
                    case 12: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LOADCORE_QueryBootMode;
                    case 16: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LOADCORE_RegisterModule;
                    case 17: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LOADCORE_ReleaseModule;
                    default: return 0;
                }
            }
            if ((name1 == 0x6c646f6d) && (name2 == 0x0064616f)) // modload ("Moldule_File_Loader")
            {
                switch (fncIndex)
                {
                    case 7: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_MODLOAD_LoadStartModule;
                    case 8: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_MODLOAD_StartModuleBuffer;
                    case 10: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_MODLOAD_LoadModuleBuffer;
                    case 15: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_MODLOAD_IsIllegalBootDevice;
                    default: return 0;
                }
            }
            if ((name1 == 0x63666973) && (name2 == 0x0000646d)) // sifcmd ("IOP_SIF_rpc_interface")
            {
                switch (fncIndex)
                {
                    case 22: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_SIFCMD_RpcLoop;
                    default: return 0;
                }
            }
            if ((name1 == 0x68626D6C) && (name2 == 0x006B6361)) // lmbhack
            {
                switch (fncIndex)
                {
                    case 0: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LMBHACK_Dispatch;
                    case 1: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LMBHACK_LoadModule;
                    case 2: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LMBHACK_StartModule;
                    case 3: return (long)(delegate* unmanaged[Cdecl]<int>)&Hle_LMBHACK_Reserved;
                    default: return 0;
                }
            }

            return 0;
        }

        private static void EmitHleAcceptedExitBlock(X64Emitter x, X64RegPlan p, int endIndex)
        {
            x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(31));
            EmitRegisterJumpResolve(x, p, X64Reg.RCX, endIndex);
            p.PendingCount++;
            X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
            p.PendingCount--;
        }

        private static void EmitHleRedirectExitBlock(X64Emitter x, X64RegPlan p, int endIndex)
        {
            // HLE return 2 redirects through RuntimeState.redirectAddress.  Emit the
            // same inlined translation/publication path used by JR/JALR so both the
            // managed runner and native chain consume the normal handoff fields.
            x.Mov32(X64Reg.RCX, p.IsBranchingBase, RunStateRedirectAddress);
            EmitRegisterJumpResolve(x, p, X64Reg.RCX, endIndex);
            p.PendingCount++;
            X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
            p.PendingCount--;
        }

        private static void EmitLinkWrite(X64Emitter x, X64RegPlan p, int linkReg, int instructionIndex)
        {
            if ((linkReg & 31) == 0) return;
            x.Mov32(p.T0, p.IsBranchingBase, RunStateBaseAddress);
            x.Or32Imm(p.T0, instructionIndex << 2);
            x.Add32Imm(p.T0, 8);
            x.MovMem32(p.GPrBase, X64RegPlan.GprOffset(linkReg & 31), p.T0);
            p.ClearConstGpr(linkReg);
        }

        private static void EmitRegisterJumpResolve(X64Emitter x, X64RegPlan p, X64Reg targetReg, int faultIndex)
        {
            // Preserve the architectural target in a dedicated nonvolatile register-plan slot.
            // p.T1 is RCX in the default plan, so using targetReg directly as scratch
            // corrupts the value on the first subtraction.
            x.MovReg32Reg32(p.JumpTarget, targetReg);

            // A misaligned or unmapped target is settled at the end of the block (it
            // publishes the raw address for the post-slot fault and comes back).
            x.Test32Imm(p.JumpTarget, 3);
            int unaligned = x.JnzRel32Placeholder();

            // Resolve the fetch target through the pinned TLB.MapEntry table, the
            // same way a load/store does — no region masking, no CALL, no managed
            // code. entry = table[target >> 12]; backing = entry.mem32;
            // base = entry.vBase; index = (target - base) >> 2.
            x.MovReg32Reg32(X64Reg.R10, p.JumpTarget);
            x.Shr32Imm(X64Reg.R10, 12);
            if (TlbMapEntrySize == 32)
                x.Shl64Imm(X64Reg.R10, 5);
            else if (TlbMapEntrySize == 20)
            {
                x.Lea64BaseIndexScale4(X64Reg.R10, X64Reg.R10, X64Reg.R10);
                x.Shl64Imm(X64Reg.R10, 2);
            }
            else
                x.Imul64RegImm32(X64Reg.R10, TlbMapEntrySize);
            if (p.CompileMode == X86CompileMode.Chain || p.UseTlbMapBase)
                x.Add64RegReg(X64Reg.R10, p.TlbMapBase);
            else
            {
                x.MovReg64Imm64(X64Reg.R9, (long)_iop.tlbMapTablePtr);
                x.Add64RegReg(X64Reg.R10, X64Reg.R9);
            }                                                          // R10 = &entry

            x.Mov64(X64Reg.R9, X64Reg.R10, TlbMapEntryMem32Offset);     // R9 = entry.mem32 (backing)
            x.Test64RegReg(X64Reg.R9, X64Reg.R9);
            int unmapped = x.JzRel32Placeholder();

            x.MovReg32Reg32(X64Reg.R11, p.JumpTarget);
            x.Sub32(X64Reg.R11, X64Reg.R10, TlbMapEntryVBaseOffset);    // R11 = target - vBase (offset)

            // Publish {GlobalNewIndex, newRAM, NewBaseAddress} straight to the pinned
            // handoff slots. base = entry.vBase, index = offset >> 2, backing resolved.
            x.Mov32(X64Reg.R8, X64Reg.R10, TlbMapEntryVBaseOffset);     // R8 = vBase
            x.Shr32Imm(X64Reg.R11, 2);                                  // R11 = word index

            x.MovMem32(p.IsBranchingBase, RunStateGlobalNewIndex, X64Reg.R11);
            x.MovMem32(p.IsBranchingBase, RunStateNewBaseAddress, X64Reg.R8);
            // Publish the already-resolved backing ID. No second lookup:
            // 0 = ROM0, 1 = IOP RAM. IOP RAM runs straight through; ROM0 is set at the
            // end of the block.
            x.MovMem8Imm8(p.IsBranchingBase, RunStateNewRam, 1);
            x.MovReg64Imm64(X64Reg.R11, unchecked((long)_nativeRom08));
            x.Cmp64RegReg(X64Reg.R9, X64Reg.R11);
            int isRom0 = x.JeRel32Placeholder();
            int resolved = x.Position;

            x.DeferredMemoryPlan = p;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 10, Entry = isRom0, Resume = resolved
            });
            // Defer a bad fetch target until the architectural slot has completed.
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 9, Entry = unaligned, Entry1 = unmapped, Resume = resolved,
                Reg = (int)p.JumpTarget
            });

            // Arm the JR/JALR handoff before the architectural delay slot.
            X86BlockEmitter.EmitWriteIsBranching(x, p, 5);
        }

        private static void EmitRegisterJumpPublish(
            X64Emitter x,
            X64RegPlan p,
            X64Reg indexReg,
            X64Reg baseReg,
            ulong backing)
        {
            // Preserve both values before using the plan temporaries for pointer
            // materialization. Some callers intentionally pass T0/T2 as baseReg.
            x.MovReg32Reg32(X64Reg.R9, baseReg);
            x.MovReg32Reg32(X64Reg.R10, indexReg);

            x.MovMem32(p.IsBranchingBase, RunStateGlobalNewIndex, X64Reg.R10);
            x.MovMem8Imm8(p.IsBranchingBase, RunStateNewRam, (byte)(backing == _nativeRom08 ? 0 : 1));
            x.MovMem32(p.IsBranchingBase, RunStateNewBaseAddress, X64Reg.R9);
        }

        // Emits the branch condition and returns a rel32 placeholder that jumps
        // when the branch is TAKEN.  GPr[0] is architecturally zero (interpreter
        // writes are rd!=0 guarded), so zero-register conditions fold to consts.
        private static int EmitBranchConditionToTaken(X64Emitter x, X64RegPlan p, ref ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false;
            constTaken = false;

            switch (op.Index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                    if (op.Rs == op.Rt) { constKnown = true; constTaken = true; return -1; }
                    // Against $zero the other register is compared in place.
                    if ((op.Rs & 31) == 0 || (op.Rt & 31) == 0)
                    {
                        int other = ((op.Rs & 31) == 0 ? op.Rt : op.Rs) & 31;
                        if (p.HotIn == other) x.Test32RegReg(p.T0, p.T0);
                        else x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(other), 0);
                        return x.JeRel32Placeholder();
                    }
                    if (p.HotIn == (op.Rt & 31))
                        x.Cmp32(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    else
                    {
                        LoadGprT0(x, p, op.Rs);
                        x.Cmp32(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rt & 31));
                    }
                    return x.JeRel32Placeholder();

                case global::PX86.R3000A.OpIndexes.ASM_BNE:
                    if (op.Rs == op.Rt) { constKnown = true; constTaken = false; return -1; }
                    // Against $zero the other register is compared in place.
                    if ((op.Rs & 31) == 0 || (op.Rt & 31) == 0)
                    {
                        int other = ((op.Rs & 31) == 0 ? op.Rt : op.Rs) & 31;
                        if (p.HotIn == other) x.Test32RegReg(p.T0, p.T0);
                        else x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(other), 0);
                        return x.JnzRel32Placeholder();
                    }
                    if (p.HotIn == (op.Rt & 31))
                        x.Cmp32(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    else
                    {
                        LoadGprT0(x, p, op.Rs);
                        x.Cmp32(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rt & 31));
                    }
                    return x.JnzRel32Placeholder();

                case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31), 0);
                    return x.JgeRel32Placeholder();

                case global::PX86.R3000A.OpIndexes.ASM_BLTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZAL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31), 0);
                    return x.JlRel32Placeholder();

                case global::PX86.R3000A.OpIndexes.ASM_BGTZ:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31), 0);
                    return x.JgRel32Placeholder();

                case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.CmpMem32Imm8(p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31), 0);
                    return x.JleRel32Placeholder();

                default:
                    return -1;
            }
        }

        private static bool IsTerminalAbsoluteJump(int index)
        {
            return index == global::PX86.R3000A.OpIndexes.ASM_J || index == global::PX86.R3000A.OpIndexes.ASM_JAL;
        }

        private static bool IsControlFlow(int index)
        {
            switch (index)
            {
                case global::PX86.R3000A.OpIndexes.ASM_BEQ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BGEZAL:
                case global::PX86.R3000A.OpIndexes.ASM_BGTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLEZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZ:
                case global::PX86.R3000A.OpIndexes.ASM_BLTZAL:
                case global::PX86.R3000A.OpIndexes.ASM_BNE:
                case global::PX86.R3000A.OpIndexes.ASM_J:
                case global::PX86.R3000A.OpIndexes.ASM_JAL:
                case global::PX86.R3000A.OpIndexes.ASM_JALR:
                case global::PX86.R3000A.OpIndexes.ASM_JR:
                    return true;
                default:
                    return false;
            }
        }

        // Real x86 instruction counter (EE protocol: "Emitted Block Size" counts
        // instructions, not bytes).
        private static int CountX86Instructions(byte[] code) => CountX86Instructions(code, code?.Length ?? 0);

        private static int CountX86Instructions(byte[] code, int length)
        {
            if (code == null)
                return 0;

            int count = 0;
            int pos = 0;
            int end = length;
            while (pos < end)
            {
                int next = NextX86Instruction(code, pos, end);
                if (next <= pos)
                    break;

                count++;
                pos = next;
            }
            return count;
        }

        private static int NextX86Instruction(byte[] code, int pos, int end)
        {
            bool rexW = false;
            while (pos < end)
            {
                byte b = code[pos];
                if (b == 0x66 || b == 0xF2 || b == 0xF3 || (b >= 0x40 && b <= 0x4F))
                {
                    if ((b & 0xF8) == 0x48)
                        rexW = true;
                    pos++;
                    continue;
                }
                break;
            }

            if (pos >= end)
                return end;

            byte op = code[pos++];
            if (op == 0x0F)
            {
                if (pos >= end)
                    return end;

                byte op2 = code[pos++];
                if (op2 >= 0x80 && op2 <= 0x8F)
                    return Math.Min(end, pos + 4);

                if (op2 == 0xAF || op2 == 0xB6 || op2 == 0xB7 || op2 == 0xBE || op2 == 0xBF ||
                    op2 == 0x6F || op2 == 0x7F || op2 == 0x10 || op2 == 0x11 || op2 == 0x28 || op2 == 0x29 ||
                    (op2 >= 0x90 && op2 <= 0x9F) || op2 == 0x63)
                {
                    pos = SkipX86ModRm(code, pos, end);
                }
                return pos > end ? end : pos;
            }

            if ((op >= 0x50 && op <= 0x5F) || op == 0x90 || op == 0x99 || op == 0xC3)
                return pos;

            if (op == 0xE8 || op == 0xE9)
                return Math.Min(end, pos + 4);

            if (op >= 0xB8 && op <= 0xBF)
                return Math.Min(end, pos + (rexW ? 8 : 4));

            switch (op)
            {
                case 0x05:
                case 0x25:
                case 0x35:
                case 0x3D:
                case 0xA9:
                    return Math.Min(end, pos + 4);
                case 0x69:
                    pos = SkipX86ModRm(code, pos, end);
                    return Math.Min(end, pos + 4);
                case 0x83:
                    pos = SkipX86ModRm(code, pos, end);
                    return Math.Min(end, pos + 1);
                case 0x81:
                case 0xC7:
                case 0xF7:
                    pos = SkipX86ModRm(code, pos, end);
                    return Math.Min(end, pos + 4);
                case 0xC6:
                    pos = SkipX86ModRm(code, pos, end);
                    return Math.Min(end, pos + 1);
                case 0x89:
                case 0x8B:
                case 0x8D:
                case 0x01:
                case 0x03:
                case 0x09:
                case 0x0B:
                case 0x21:
                case 0x23:
                case 0x29:
                case 0x2B:
                case 0x31:
                case 0x33:
                case 0x39:
                case 0x3B:
                case 0x63:
                case 0x85:
                case 0x88:
                case 0xD3:
                case 0xC1:
                case 0xFF:
                    if (op == 0xC1)
                    {
                        pos = SkipX86ModRm(code, pos, end);
                        return Math.Min(end, pos + 1);
                    }
                    return SkipX86ModRm(code, pos, end);
                default:
                    return pos;
            }
        }

        private static int SkipX86ModRm(byte[] code, int pos, int end)
        {
            if (pos >= end)
                return end;

            byte modrm = code[pos++];
            int mod = modrm >> 6;
            int rm = modrm & 7;
            if (mod != 3 && rm == 4 && pos < end)
                pos++;
            if (mod == 1)
                pos++;
            else if (mod == 2 || (mod == 0 && rm == 5))
                pos += 4;

            return pos > end ? end : pos;
        }

        // EE-protocol trace: two-column scanned/JIT listing driven by the actual
        // emission walk, with '>' depth prefixes for inlined JAL bodies, skip
        // markers, stop reasons, size/efficiency footer, and block bounds.

        private static void EmitShapeTrace(IOP iop, IopDecodedOps cache, int start, X86BlockShape shape, int nativeMipsCount, int nativeCount)
        {
            if (!EnableTraceLog)
                return;

            StringBuilder sb = new StringBuilder(4096);
            sb.Append("Recompiling [").Append(TraceAddr(iop, start).ToString("X8")).AppendLine("]:");
            sb.AppendLine("                  MIPS Block Scanned                         MIPS Block JIT");

            HashSet<int> jittedSet = new HashSet<int>();
            if (shape != null && shape.OwnedIndices != null)
            {
                for (int n = 0; n < shape.OwnedIndices.Length; n++)
                    jittedSet.Add(shape.OwnedIndices[n]);
            }

            List<int> rowsList = new List<int>();
            HashSet<int> rowSet = new HashSet<int>();
            int[] traceEvents = shape != null && shape.TraceEvents != null && shape.TraceEvents.Length != 0
                ? shape.TraceEvents
                : shape != null ? shape.ScannedIndices : null;
            bool scannerDrivenTrace = shape != null && shape.TraceEvents != null && shape.TraceEvents.Length != 0;
            bool showVerticalTrace =
                shape != null &&
                shape.IsVerticalBranchBlock &&
                shape.VerticalTargetIndex >= 0 &&
                shape.VerticalBranchIndex >= 0;

            if (traceEvents != null)
            {
                for (int n = 0; n < traceEvents.Length; n++)
                {
                    int ev = traceEvents[n];
                    if (ev < 0)
                    {
                        rowsList.Add(ev);
                        continue;
                    }

                    int rowIndex = TraceEventIndex(ev);
                    if (rowSet.Add(rowIndex))
                        rowsList.Add(ev);
                }
            }

            if (shape != null && shape.OwnedIndices != null)
            {
                for (int n = 0; n < shape.OwnedIndices.Length; n++)
                {
                    int idx = shape.OwnedIndices[n];
                    if (rowSet.Add(idx))
                    {
                        if (rowsList.Count != 0)
                        {
                            int prev = rowsList[rowsList.Count - 1];
                            if (prev >= 0 && idx > TraceEventIndex(prev) + 1)
                                rowsList.Add(~idx);
                        }
                        rowsList.Add(idx);
                    }
                }
            }

            if (shape != null && shape.StopIndex >= 0 && StopReasonHasInstructionRow(shape.StopReason) && (uint)shape.StopIndex < (uint)cache.Count)
            {
                if (rowSet.Add(shape.StopIndex))
                    rowsList.Add(shape.StopIndex);
            }

            if (rowsList.Count == 0)
                return;

            const int leftWidth = 44;
            const int gutterWidth = 3;

            int previousTraceIndex = int.MinValue;
            for (int r = 0; r < rowsList.Count; r++)
            {
                int encoded = rowsList[r];
                if (encoded < 0)
                {
                    int skipTarget = ~encoded;
                    if (previousTraceIndex == int.MinValue || skipTarget > previousTraceIndex + 1)
                    {
                        sb.Append("                                    ~ Skip To ");
                        sb.Append(TraceAddr(iop, skipTarget).ToString("X8"));
                        sb.AppendLine(" ~");
                    }
                    previousTraceIndex = skipTarget - 1;
                    continue;
                }

                int rowIndex = TraceEventIndex(encoded);
                int inlineDepth = TraceEventDepth(encoded);
                if (previousTraceIndex != int.MinValue && rowIndex > previousTraceIndex + 1 && !scannerDrivenTrace)
                {
                    sb.Append("                                    ~ Skip To ");
                    sb.Append(TraceAddr(iop, rowIndex).ToString("X8"));
                    sb.AppendLine(" ~");
                }
                previousTraceIndex = rowIndex;

                string left = FormatTraceOp(iop, cache, rowIndex);
                bool emittedOnRight = jittedSet.Contains(rowIndex) || (shape != null && shape.IsInlineReturnJump(rowIndex));
                string right = emittedOnRight ? new string('>', inlineDepth) + FormatTraceOp(iop, cache, rowIndex) + TraceBranchTargetSuffix(iop, cache, rowIndex) : string.Empty;
                string gutter = string.Empty;
                string suffix = string.Empty;

                if (showVerticalTrace)
                {
                    if (rowIndex == shape.VerticalTargetIndex)
                        gutter = " _> ";
                    else if (rowIndex > shape.VerticalTargetIndex && rowIndex < shape.VerticalBranchIndex)
                        gutter = "|   ";
                    else if (rowIndex == shape.VerticalBranchIndex)
                    {
                        gutter = "---";
                        suffix = " ~~~~ Branched Up To [" + TraceAddr(iop, shape.VerticalTargetIndex).ToString("X8") + "]";
                    }
                }

                if (shape != null && rowIndex == shape.StopIndex && !string.IsNullOrWhiteSpace(shape.StopReason) && StopReasonHasInstructionRow(shape.StopReason))
                    suffix += " ~~~~ Scan Stop: " + shape.StopReason;

                sb.Append("    ");
                sb.Append(left.Length < leftWidth ? left.PadRight(leftWidth) : left);
                sb.Append("    ");
                sb.Append(gutter.Length < gutterWidth ? gutter.PadRight(gutterWidth) : gutter);
                sb.Append(right);
                sb.AppendLine(suffix);
            }

            if (shape != null && shape.StopIndex >= 0 && !string.IsNullOrWhiteSpace(shape.StopReason) && !StopReasonHasInstructionRow(shape.StopReason))
            {
                sb.Append("                                    ~ Scan Stop: ");
                sb.Append(shape.StopReason);
                if ((uint)shape.StopIndex < (uint)cache.Count)
                {
                    sb.Append(" [");
                    sb.Append(TraceAddr(iop, shape.StopIndex).ToString("X8"));
                    sb.Append("]");
                }
                sb.AppendLine(" ~");
            }

            if (shape != null && shape.OwnedIndices != null && shape.OwnedIndices.Length != 0)
            {
                int mipsCount = nativeMipsCount > 0 ? nativeMipsCount : shape.OwnedIndices.Length;
                sb.Append("Emitted MIPS Instructions: ").Append(mipsCount.ToString()).AppendLine(" R3000A Instructions");
                sb.Append("Emitted Block Size: ").Append(nativeCount.ToString()).AppendLine(" x86 Instructions");
                double ratio = mipsCount > 0 ? (double)nativeCount / mipsCount : 0.0;
                sb.Append("        Efficiency (x86:MIPS): ").Append(ratio.ToString("F2")).Append(":1");
                if (nativeCount > 0)
                    sb.Append(' ').Append(UpdateTraceStatsAndFormat(mipsCount, nativeCount));
                sb.AppendLine();
                int[] ordered = shape.OrderedIndices != null && shape.OrderedIndices.Length != 0
                    ? shape.OrderedIndices
                    : shape.OwnedIndices;
                sb.Append("Block Start: ").AppendLine(TraceAddr(iop, ordered[0]).ToString("X8"));
                sb.Append("Block End: ").AppendLine(TraceAddr(iop, ordered[ordered.Length - 1]).ToString("X8"));
            }
            sb.AppendLine();

            TraceAppend(sb.ToString());
        }

        private static int TraceEventIndex(int encoded)
        {
            return encoded & 0x00FFFFFF;
        }

        private static int TraceEventDepth(int encoded)
        {
            return (encoded >> 24) & 0x7F;
        }

        private static bool StopReasonHasInstructionRow(string reason)
        {
            switch (reason)
            {
                case "decode failed":
                case "cannot jit":
                case "delay slot cannot jit":
                case "not retained":
                case "branch targets delay slot":
                case "path join":
                case "terminal branch":
                case "terminal jal":
                case "terminal jump":
                case "terminal register jump":
                case "terminal system":
                    return true;
                default:
                    return false;
            }
        }

        private static string FormatTraceOp(IOP iop, IopDecodedOps cache, int index)
        {
            if ((uint)index >= (uint)cache.Count)
                return string.Empty;

            uint raw = cache[index].u32;
            string decoded = iop != null ? R3000A.Disassemble(raw) : raw.ToString("X8");
            return TraceAddr(iop, index).ToString("X8") + " " + raw.ToString("X8") + " " + decoded;
        }

        private static string TraceBranchTargetSuffix(IOP iop, IopDecodedOps cache, int index)
        {
            if (cache == null || (uint)index >= (uint)cache.Count)
                return string.Empty;

            ref ICacheEntry op = ref cache[index];
            int target = -1;

            if (IsConditionalBranch(ref op))
                target = op.bTarget;
            else if (op.Index == global::PX86.R3000A.OpIndexes.ASM_J || op.Index == global::PX86.R3000A.OpIndexes.ASM_JAL)
                target = op.iTarget;

            if ((uint)target >= (uint)cache.Count)
                return string.Empty;

            return "  -> [" + TraceAddr(iop, target).ToString("X8") + "]";
        }

        private static void EmitTrace(IOP iop, IopDecodedOps cache, int start, EmitState st, int nativeCount)
        {
            if (!EnableTraceLog || st == null)
                return;

            var sb = new System.Text.StringBuilder(4096);
            sb.Append("Recompiling [").Append(TraceAddr(iop, start).ToString("X8")).AppendLine("]:");
            sb.AppendLine("                  MIPS Block Scanned                         MIPS Block JIT");

            const int leftWidth = 49;
            if (st.Trace != null)
            {
                for (int n = 0; n < st.Trace.Count; n++)
                {
                    TraceRow row = st.Trace[n];
                    if (row.Index < 0)
                    {
                        sb.Append("                                    ").AppendLine(row.Marker);
                        continue;
                    }

                    uint raw = 0;
                    if ((uint)row.Index < (uint)cache.Count && cache.IsCached(row.Index))
                        raw = cache[row.Index].u32;
                    else if (iop != null && iop.execRAM != null && (uint)row.Index < (uint)RAM.Words(iop.execRAM))
                        raw = iop.execRAM[row.Index];

                    string dis;
                    try
                    {
                        dis = iop != null ? R3000A.Disassemble(raw) : raw.ToString("X8");
                    }
                    catch
                    {
                        dis = "Uknown instruction";
                    }

                    string body = TraceAddr(iop, row.Index).ToString("X8") + " " + raw.ToString("X8") + " " + dis;
                    string left = "    " + body;
                    sb.Append(left.Length < leftWidth ? left.PadRight(leftWidth) : left + " ");
                    if (row.Depth > 0)
                        sb.Append(new string('>', row.Depth));
                    sb.Append(body);
                    if (!string.IsNullOrEmpty(row.Note))
                        sb.Append("  ").Append(row.Note);
                    sb.AppendLine();
                }
            }

            sb.Append("Scanned Block Size: ").Append(st.Count).AppendLine(" R3000A Instructions");
            sb.Append("Emitted Block Size: ").Append(nativeCount).AppendLine(" x86 Instructions");
            int ratio = st.Count > 0 ? (nativeCount + st.Count - 1) / st.Count : 0;
            sb.Append("        Efficiency (x86:MIPS): ").Append(ratio).Append(":1 ")
              .AppendLine(UpdateTraceStatsAndFormat(st.Count, nativeCount));
            sb.Append("Block Start: ").AppendLine(TraceAddr(iop, start).ToString("X8"));
            sb.Append("Block End: ").AppendLine(TraceAddr(iop, st.MaxIndex >= 0 ? st.MaxIndex : start).ToString("X8"));
            sb.AppendLine();

            TraceAppend(sb.ToString());
        }

        // Takes the word at 'index' into the recompiler's cache: false when it is no instruction.
        private static bool EnsureDecoded(IOP iop, IopDecodedOps cache, int index)
        {
            if ((uint)index >= (uint)cache.Count || iop == null)
                return false;

            ref JitICacheEntry entry = ref cache.Jit[index];
            if (entry.cacheValid)
            {
                entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref cache[index], index, cache.Count);
                MarkRamCacheValid(iop, cache, index);
                return true;
            }

            ClearInvalidatedEntryForRecompile(cache.Jit, index);

            if (iop.execRAM == null || (uint)index >= (uint)RAM.Words(iop.execRAM))
                return false;

            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.cantJIT = true;
            if (!cache.IsInstruction(index))
                return false;

            entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref cache[index], index, cache.Count);
            entry.cacheValid = true;
            MarkRamCacheValid(iop, cache, index);
            return true;
        }

        private static void MarkNotCompiled(IopDecodedOps cache, int index)
        {
            if ((uint)index >= (uint)cache.Count)
                return;

            // A compile refusal must not poison a cache-valid compiled block head
            // at this address. cacheValid is the authority; delegate storage is not.
            ref JitICacheEntry entry = ref cache.Jit[index];
            if (entry.cacheValid && entry.isBlockHead && entry.isBlockJit)
                return;

            entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref cache[index], index, cache.Count);
            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.x86DelegatePtr = IntPtr.Zero;
        }

        private static void MarkCompiled(IopDecodedOps ops, int start, int end, int[] owned, int mipsCount, int nativeCount, BlockDelegateX86 exec, IntPtr execPtr)
        {
            JitICacheEntry* cache = ops.Jit;
            if ((uint)start >= (uint)ops.Count || mipsCount <= 0 || execPtr == IntPtr.Zero || owned == null)
                return;

            if (end < start)
                end = start;
            if ((uint)end >= (uint)ops.Count)
                end = ops.Count - 1;

            // Retained indices are not necessarily contiguous (inlined JAL bodies,
            // forward jumps). Only the actually owned instructions are marked so
            // write invalidation tears down exactly the dependent blocks. Process
            // the head explicitly, then the scanner-owned array without allocating
            // a HashSet solely for publication.
            for (int ownedPos = -1; ownedPos < owned.Length; ownedPos++)
            {
                int i = ownedPos < 0 ? start : owned[ownedPos];
                if (ownedPos >= 0 && i == start)
                    continue;
                if ((uint)i >= (uint)ops.Count)
                    continue;

                bool existingBlockHead =
                    i != start &&
                    cache[i].cacheValid &&
                    cache[i].isBlockHead &&
                    cache[i].isBlockJit;

                if (!cache[i].cacheValid)
                    ClearInvalidatedEntryForRecompile(cache, i);
                else
                    PruneStaleOwners(cache, i);

                if (existingBlockHead)
                {
                    cache[i].cantJIT = false;
                    cache[i].cacheValid = true;
                    MarkRamCacheValid(_iop, ops, i);
                    AddBlockOwner(cache, i, start);
                    continue;
                }

                cache[i].cantJIT = false;
                cache[i].cacheValid = true;
                cache[i].isBlockJit = true;
                MarkRamCacheValid(_iop, ops, i);

                if (i != start)
                {
                    // isBlockHead is intentionally NOT cleared here. Only cache invalidation
                    // has the right to tear down a block head. Absorbing an address into this
                    // block's owned set must not flip an address that was (or will be) an
                    // independent head back to false; that causes repeated recompilation.
                    cache[i].x86DelegatePtr = IntPtr.Zero;
                }

                AddBlockOwner(cache, i, start);
            }

            cache[start].x86DelegatePtr = execPtr;
            cache[start].cantJIT = false;
            cache[start].cacheValid = true;
            cache[start].isBlockHead = true;
            cache[start].isBlockJit = true;
            AddBlockOwner(cache, start, start);
        }

        private static void AddBlockOwner(JitICacheEntry* cache, int index, int headIndex)
        {
            int entries = global::PX86.PS2Emulator.IOP.IOP.Entries(cache);
            if ((uint)index >= (uint)entries || (uint)headIndex >= (uint)entries)
                return;

            int* owners = cache[index].blockOwners;
            int capacity = PX86.PS2Emulator.EE.JITx86.OwnerStore.Capacity(owners);
            int count = cache[index].ownerCount;
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            bool alreadyPresent = false;
            if (owners != null)
            {
                for (int i = 0; i < count; i++)
                {
                    int owner = owners[i];
                    if (owner < 0)
                        continue;
                    if (owner == headIndex)
                        alreadyPresent = true;
                    owners[dst++] = owner;
                }
            }

            if (alreadyPresent)
            {
                cache[index].ownerCount = dst;
                return;
            }

            // Reused while it has room; only a full list moves to the next size class.
            if (owners == null || dst == capacity)
            {
                int* next = IopOwners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++)
                    next[i] = owners[i];
                IopOwners.Free(owners);
                owners = next;
                cache[index].blockOwners = owners;
            }

            owners[dst++] = headIndex;
            cache[index].ownerCount = dst;
        }

        private static void ClearInvalidatedEntryForRecompile(JitICacheEntry* icache, int index)
        {
            if (icache == null || (uint)index >= (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(icache))
                return;

            if (icache[index].cacheValid)
            {
                PruneStaleOwners(icache, index);
                return;
            }

            if (icache[index].isBlockHead && icache[index].x86DelegatePtr != IntPtr.Zero)
                JITx86ExecutableMemory.Retire(icache[index].x86DelegatePtr);

            icache[index].ownerCount = 0;
            icache[index].x86DelegatePtr = IntPtr.Zero;
            icache[index].isBlockHead = false;
            icache[index].isBlockJit = false;
        }

        private static void PruneStaleOwners(JitICacheEntry* icache, int index)
        {
            if (icache == null || (uint)index >= (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(icache))
                return;

            int* owners = icache[index].blockOwners;
            if (owners == null)
            {
                icache[index].ownerCount = 0;
                return;
            }

            int count = icache[index].ownerCount;
            int capacity = PX86.PS2Emulator.EE.JITx86.OwnerStore.Capacity(owners);
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            for (int i = 0; i < count; i++)
            {
                int owner = owners[i];
                if (owner < 0)
                    continue;

                if ((uint)owner < (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(icache) &&
                    icache[owner].cacheValid &&
                    icache[owner].isBlockHead &&
                    icache[owner].isBlockJit)
                {
                    owners[dst++] = owner;
                }
            }

            icache[index].ownerCount = dst;
        }

        public static void InvalidateOverlappingBlocksForWrite(IOP iop, uint* backing, int startIndex, int wordCount)
        {
            if (iop == null || backing == null || wordCount <= 0)
                return;

            JitICacheEntry* icache;

            if (backing == RAM.IOP)
            {
                icache = iop.IOP_RAM_JitCache;
            }
            else if (backing == RAM.ROM0)
            {
                icache = iop.IOP_ROM0_JitCache;
            }
            else
            {
                return;
            }

            if (icache == null || global::PX86.PS2Emulator.IOP.IOP.Entries(icache) == 0)
                return;

            long last = (long)startIndex + wordCount - 1L;
            int endIndex = last > int.MaxValue ? int.MaxValue : (int)last;
            if (startIndex < 0) startIndex = 0;
            if (endIndex >= global::PX86.PS2Emulator.IOP.IOP.Entries(icache)) endIndex = global::PX86.PS2Emulator.IOP.IOP.Entries(icache) - 1;
            if (endIndex < startIndex) return;

            bool ramBacking = backing == RAM.IOP;

            for (int index = startIndex; index <= endIndex; index++)
            {
                icache[index].cacheValid = false;
                if (ramBacking && _iopRamCacheValid != null && (uint)index < (uint)_iopRamCacheValid.Length)
                    _iopRamCacheValid[index] = 0;

                if (icache[index].isBlockHead)
                {
                    icache[index].x86DelegatePtr = IntPtr.Zero;
                }

                int* owners = icache[index].blockOwners;
                int ownerCount = icache[index].ownerCount;
                if (owners == null || ownerCount <= 0)
                {
                    icache[index].ownerCount = 0;
                    continue;
                }

                int ownerCapacity = PX86.PS2Emulator.EE.JITx86.OwnerStore.Capacity(owners);
                if (ownerCount > ownerCapacity)
                    ownerCount = ownerCapacity;

                for (int i = 0; i < ownerCount; i++)
                {
                    int owner = owners[i];
                    if (owner < 0)
                        continue;

                    if ((uint)owner < (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(icache) && icache[owner].isBlockHead)
                    {
                        icache[owner].cacheValid = false;
                        if (ramBacking && _iopRamCacheValid != null && (uint)owner < (uint)_iopRamCacheValid.Length)
                            _iopRamCacheValid[owner] = 0;
                        icache[owner].x86DelegatePtr = IntPtr.Zero;
                    }
                }

                icache[index].ownerCount = 0;
            }
        }


        private static void ResetTraceStats()
        {
            _traceBestMips = 0;
            _traceBestNative = 0;
            _traceWorstMips = 0;
            _traceWorstNative = 0;
            _traceTotalMips = 0;
            _traceTotalNative = 0;
            _traceCompiledBlocks = 0;
        }

        private static string UpdateTraceStatsAndFormat(int mipsCount, int nativeCount)
        {
            if (mipsCount <= 0 || nativeCount <= 0)
                return "{Best 0.00:1}, {Worst 0.00:1}, {Average 0.00:1}";

            if (_traceCompiledBlocks == 0 || IsBetterRatio(nativeCount, mipsCount, _traceBestNative, _traceBestMips))
            {
                _traceBestMips = mipsCount;
                _traceBestNative = nativeCount;
            }

            if (_traceCompiledBlocks == 0 || IsBetterRatio(_traceWorstNative, _traceWorstMips, nativeCount, mipsCount))
            {
                _traceWorstMips = mipsCount;
                _traceWorstNative = nativeCount;
            }

            _traceTotalMips += mipsCount;
            _traceTotalNative += nativeCount;
            _traceCompiledBlocks++;

            return "{Best " + FormatExactRatio(_traceBestNative, _traceBestMips) + "}, " +
                   "{Worst " + FormatExactRatio(_traceWorstNative, _traceWorstMips) + "}, " +
                   "{Average " + FormatExactRatio(_traceTotalNative, _traceTotalMips) + "}";
        }

        private static bool IsBetterRatio(long nativeA, long mipsA, long nativeB, long mipsB)
        {
            if (mipsA <= 0)
                return false;
            if (mipsB <= 0)
                return true;

            return nativeA * mipsB < nativeB * mipsA;
        }

        private static string FormatExactRatio(long nativeCount, long mipsCount)
        {
            double ratio = mipsCount > 0 ? (double)nativeCount / mipsCount : 0.0;
            return ratio.ToString("F2") + ":1";
        }
    }
}
