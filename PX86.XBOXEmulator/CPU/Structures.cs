using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        // Native ABI. Offsets are shared with the emitter. PackedFlags holds
        // LAHF bits in AH and OF in AL; system flags never enter host RFLAGS.
        [StructLayout(LayoutKind.Explicit, Size = 15152)]
        internal struct RuntimeState
        {
            [FieldOffset(0)] public fixed uint GPR[8];
            [FieldOffset(32)] public uint PC;
            [FieldOffset(36)] public uint PackedFlags;
            [FieldOffset(40)] public int Remaining;
            [FieldOffset(44)] public int Status;
            [FieldOffset(48)] public nint MainRAM;
            [FieldOffset(56)] public nint RAMCache;
            [FieldOffset(64)] public uint WriteAddress;
            [FieldOffset(68)] public int WriteWidth;
            [FieldOffset(72)] public uint FaultAddress;
            [FieldOffset(76)] public uint Target;
            [FieldOffset(80)] public nint FlashBacking;
            [FieldOffset(88)] public uint BusValue;
            [FieldOffset(92)] public uint BusAddress;
            [FieldOffset(96)] public ulong RetiredInstructions;
            [FieldOffset(104)] public nint TLB;
            [FieldOffset(112)] public nint CodePages;
            [FieldOffset(120)] public uint Scratch;
            [FieldOffset(124)] public uint PageWrite;
            [FieldOffset(128)] public uint BusPending;
            [FieldOffset(132)] public uint SplitLinear;
            [FieldOffset(136)] public uint SplitValue;
            [FieldOffset(140)] public fixed uint SplitPhysical[4];
            [FieldOffset(160)] public ulong ClockBase;
            [FieldOffset(168)] public ulong TSCOffset;
            [FieldOffset(176)] public fixed uint StackValues[8];
            [FieldOffset(208)] public fixed uint StackPhysical[32];
            [FieldOffset(336)] public uint StackLinear;
            [FieldOffset(340)] public int PageFaultCode;
            [FieldOffset(344)] public uint PageFaultAddress;
            [FieldOffset(348)] public uint FrameReadOffset; // native split descriptor/return staging
            [FieldOffset(408)] public uint SystemFlags;
            [FieldOffset(412)] public uint CR0;
            [FieldOffset(416)] public uint CR2;
            [FieldOffset(420)] public uint CR3;
            [FieldOffset(424)] public uint CR4;
            [FieldOffset(428)] public fixed uint DR[8];
            [FieldOffset(464)] public fixed uint Segment[32];
            [FieldOffset(592)] public uint GDTRBase;
            [FieldOffset(596)] public uint GDTRLimit;
            [FieldOffset(600)] public uint IDTRBase;
            [FieldOffset(604)] public uint IDTRLimit;
            [FieldOffset(608)] public uint SystemAddress;
            [FieldOffset(612)] public uint SystemSelector;
            [FieldOffset(616)] public uint DescriptorLow;
            [FieldOffset(620)] public uint DescriptorHigh;
            [FieldOffset(624)] public uint DescriptorBase;
            [FieldOffset(628)] public uint DescriptorLimit;
            [FieldOffset(632)] public uint DescriptorFlags;
            [FieldOffset(636)] public fixed uint DescriptorPhysical[6];
            [FieldOffset(660)] public uint DescriptorAddress;
            [FieldOffset(664)] public int BusWidth;
            [FieldOffset(668)] public uint BusFaultPC;
            [FieldOffset(672)] public int BusCycles;
            [FieldOffset(676)] public uint PortPending;
            [FieldOffset(680)] public uint StackAfter;
            [FieldOffset(684)] public uint SystemValue;
            [FieldOffset(688)] public ulong InterruptShadow;
            [FieldOffset(696)] public uint Halted;
            [FieldOffset(700)] public uint InterruptVector;
            [FieldOffset(704)] public fixed ulong MSR[0x414];
            [FieldOffset(9056)] public fixed byte MSRAccess[0x414];
            [FieldOffset(10104)] public nint HostFP;
            [FieldOffset(10112)] public nint GuestFP;
            [FieldOffset(10120)] public nint TempFP;
            [FieldOffset(10128)] public uint FPInstruction;
            [FieldOffset(10132)] public uint FPSelectorOpcode;
            [FieldOffset(10136)] public uint FPData;
            [FieldOffset(10140)] public uint FPDataSelector;
            [FieldOffset(10144)] public uint FPAddress;
            // Wide native operands are staged only when crossing translations.
            [FieldOffset(10152)] public fixed byte WideSplit[512];
            [FieldOffset(10664)] public fixed uint WidePhysical[512];
            [FieldOffset(12712)] public ulong TotalCycles;
            [FieldOffset(12720)] public int SliceBudget;
            [FieldOffset(12724)] public int PendingIRQ;
            [FieldOffset(12728)] public nint ResumeEntry;
            [FieldOffset(12736)] public nint ROMCache;
            [FieldOffset(12744)] public uint GlobalIndex;
            [FieldOffset(12748)] public uint GlobalBaseAddress;
            [FieldOffset(12752)] public nint EXECRAM;
            [FieldOffset(12760)] public nint ICache;
            [FieldOffset(12768)] public int MappingValid;
            [FieldOffset(12772)] public int SingleStep;
            [FieldOffset(12776)] public ulong TraceRetired;
            [FieldOffset(12784)] public uint ModeWriteAddress;
            [FieldOffset(12788)] public int ModeWritePending;
            [FieldOffset(12792)] public int ModeStackWrites;
            [FieldOffset(12800)] public ulong NativePageWalks;
            [FieldOffset(12808)] public ulong NativeCodeWrites;
            // Cold chain ABI. Only actual MMIO/port/INTA requests leave native execution.
            [FieldOffset(12816)] public int HardwareRequest;
            [FieldOffset(12820)] public int NativeFailure;
            [FieldOffset(12824)] public int CompileMode;
            [FieldOffset(12828)] public int NativeFirmware;
            [FieldOffset(12832)] public int AcknowledgedIRQ;
            [FieldOffset(12836)] public int NativeROMReady;
            [FieldOffset(12840)] public nint Dependencies;
            [FieldOffset(12848)] public uint DependencyCount;
            [FieldOffset(12852)] public uint ContextValid;
            [FieldOffset(12856)] public uint ContextMode;
            [FieldOffset(12860)] public uint ContextFP;
            [FieldOffset(12864)] public ulong ModeEvents;
            [FieldOffset(12872)] public ulong TranslationEvents;
            [FieldOffset(12880)] public ulong ContextUnpublishes;
            [FieldOffset(12888)] public ulong MappingUnpublishes;
            [FieldOffset(12896)] public ulong PageInvalidations;
            [FieldOffset(12904)] public int LastExceptionVector;
            [FieldOffset(12908)] public uint LastExceptionPC;
            [FieldOffset(12912)] public fixed uint ContextSegments[24];
            [FieldOffset(13008)] public nint ExceptionCounters;
            [FieldOffset(13016)] public ulong NativePageFaultCount;
            [FieldOffset(13024)] public fixed byte NativePageFaults[24 * 72];
            [FieldOffset(14752)] public nint RecoveryBase;
            [FieldOffset(14760)] public uint RecoveryGeneration;
            [FieldOffset(14768)] public ulong SplitReuses;
            [FieldOffset(14776)] public ulong StepReuses;
            [FieldOffset(14784)] public nint BusResume;
            [FieldOffset(14792)] public uint FPLive;
            // Fast translation cache bookkeeping (tables follow the state, see FastReadOffset).
            [FieldOffset(14800)] public uint FastLogCount;
            // Always zero: the "head" of an unresolved block-link cell reads
            // its native entry here, so the cell never matches until filled.
            [FieldOffset(14808)] public ulong LinkNull;
            // Never matches: what empty return predictions point at.
            [FieldOffset(14824)] public fixed byte NullReturn[32];
            // Call-poll iteration mark (X64Emitter.CallIdleSkip): the loop head
            // of the iteration in progress and the quota there; 0 = none.
            [FieldOffset(15112)] public uint CallIdleHead;
            [FieldOffset(15116)] public int CallIdleQuota;
            // JIT cache pools (CPU.JitHeads, CPU.JitOwners): native code finds heads and
            // head-owner lists through these.
            [FieldOffset(15120)] public nint JitHeads;
            [FieldOffset(15128)] public nint JitOwners;
        }
        // One native allocation: RuntimeState, then the per-linear-page fast
        // read/write host-bias tables (0 = take the full checked path), then the
        // log of filled pages used to clear them. Emitted code indexes the
        // tables from R12 with a 32-bit displacement. A full log stops new
        // fills until the console thread compacts it at a slice boundary.
        // Fake cache-entry "head" for empty link cells, return descriptors and target
        // cache entries: its x86DelegatePtr field lands on LinkNull (always zero).
        internal const int LinkNullOffset = 14808, NullHeadOffset = LinkNullOffset - JitHead.DelegateOffset;
        internal const int JitHeadsOffset = 15120, JitOwnersOffset = 15128;
        internal const int NullReturnOffset = 14824;
        internal const int CallIdleOffset = 15112;
        internal const int FastReadOffset = 0x4000;
        internal const int FastWriteOffset = FastReadOffset + (1 << 23);
        internal const int FastLogOffset = FastWriteOffset + (1 << 23);
        internal const int FastLogCapacity = 1 << 16;
        internal const int TLBOffset = FastLogOffset + FastLogCapacity * 4;
        // Indirect-target cache: 32-byte entries {pc, TLB entry, native
        // entry, head}, filled by the dispatcher, probed by RET and indirect
        // JMP/CALL. Valid only while head->x86DelegatePtr == entry and the
        // target page's TLB entry is unchanged.
        internal const int TargetCacheOffset = TLBOffset + (4 << 20);
        internal const int TargetCacheEntries = 4096;
        internal const uint TargetHash = 0x9E3779B1;
        // GPU guard lines: one bit per 64-byte line of RAM, set (conservatively)
        // for every byte a pending GPU result occupies / an unpublished batch
        // reads. Consulted only on pages whose flag bit 3 / bit 4 is set, by the
        // out-of-line guard: an access touching no marked line proceeds.
        internal const int GpuLineBytes = RAM.SIZE_RAM / 64 / 8;
        internal const int GpuResultLinesOffset = TargetCacheOffset + TargetCacheEntries * 32;
        internal const int GpuSourceLinesOffset = GpuResultLinesOffset + GpuLineBytes;
        // Surface watch lines: same layout, every line a renderer watch covers.
        // A store to a watched page (flag bit 1) dirties it only when it
        // touches one of these lines (stores wider than a line: always).
        internal const int SurfaceLinesOffset = GpuSourceLinesOffset + GpuLineBytes;
        // TLB chunk bitmap: one bit per 1024 TLB entries (4 MiB of linear
        // space), set by every TLB fill. A clear bit means the whole chunk
        // is zero, so a full flush clears only the marked chunks.
        internal const int TLBChunksOffset = SurfaceLinesOffset + GpuLineBytes;
        // Block-link generation: advanced whenever a published block entry is
        // withdrawn or replaced. A link cell is valid while it matches.
        internal const int LinkGenerationOffset = TLBChunksOffset + 128;
        // A checked copy being emitted on first use (CPU.SlowEmit): its
        // descriptor and whether guest FP was resident.
        internal const int SlowDescriptorOffset = LinkGenerationOffset + 16, SlowFPOffset = LinkGenerationOffset + 24, SlowGroupOffset = LinkGenerationOffset + 32;
        // Memory watches (Debugger.MemoryWatches): per physical RAM page the offset of its watch
        // slot in the pool (0: not watched), the pool's address, and the pass armed for the
        // instruction a watch stopped (its PC | 1 << 32 while it runs once).
        internal const int WatchDirectoryOffset = LinkGenerationOffset + 64;
        internal const int WatchPoolOffset = WatchDirectoryOffset + (RAM.SIZE_RAM >> 12) * 4, WatchPassOffset = WatchPoolOffset + 8;
        // Return-address prediction: per stack slot (its address modulo the
        // table) the call site descriptor {return PC, generation, continuation,
        // caller head, caller entry} of the CALL that wrote it.
        internal const int ReturnStackOffset = WatchPassOffset + 64, ReturnEntries = 1024, ReturnMask = (ReturnEntries - 1) * 4;
        internal const int StateAllocation = ReturnStackOffset + ReturnEntries * 8;
        internal const uint ArithmeticFlags = 0x8D5;
        internal const int BudgetEnd = 0, CompileMiss = 1, InvalidatePage = 2, CodeWrite = 3, TraceBoundary = 4, BusRead = 5, TailComplete = 6, PageMiss = 7, BusWrite = 8, DivideFault = 9, SplitAccess = 10, SplitWrite = 11, MSRFault = 12, CPUIDFault = 13, ModeChanged = 14, TranslationChanged = 15, ControlFault = 16, DebugFault = 17, PortRead = 18, PortWrite = 19, DescriptorWrite = 20, DescriptorFault = 21, HaltFault = 22, FlagsFault = 23, PortWriteResume = 24, StackWrite = 25, SoftwareInterrupt = 26, Halted = 27, InterruptBoundary = 28, GuestFault = 29, FPControlUnavailable = 30, NativeDataRefill = 31, PageFaultFallback = 32, NativeCodeCheck = 33, NativeSplitFault = 34, NativeMemoryUnavailable = 35, FastFillRead = 36, FastFillWrite = 37, ChainResolve = 38, GpuResultSync = 39, PCHook = 40, FastMissRead = 41, FastMissWrite = 42, FastMissGroup = 43, SlowEmit = 44, MemoryWatch = 45, ServiceCount = 46;
        public const int UnknownInstruction = -1, HardwareUnavailable = -2;
        public const int BreakPointOperation = -4, UnknownBreakPointOperation = -5;
    }
}
