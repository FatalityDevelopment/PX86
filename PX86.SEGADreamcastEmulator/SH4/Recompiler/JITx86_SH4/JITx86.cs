#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    // Public front-end. This class compiles only. Native execution uses ICache[head].x86DelegatePtr.
    //
    // Pipeline, as in the EE recompiler: Decode -> Scan -> BlockShape -> Build -> Emit, with
    // ICache.cacheValid the sole freshness authority and per-instruction owner lists naming the
    // block heads a write has to invalidate.
    public static unsafe partial class JITx86
    {
        // ===================================================================
        //  TUNING -- edit these directly and rebuild.
        // ===================================================================

        // Maximum call inline depth (BSR, and JSR through a literal-pool address).
        //   0 = no inlining: a call emits its link + delay slot and leaves to the dispatcher.
        //   1 = calls from the main body only.
        //   8 = full depth (structural maximum).
        public static int MaxJalInlineDepth = 8;

        // Instructions a block may hold, inlined routines included, and the share of them
        // inlined routines may take.
        public static int DefaultLinearScanLimit = 2048;
        public static int InlineInstructionLimit = 512;

        // What a block is compiled for (RuntimeState.Mode): the region's base address -- 64 KB
        // aligned, so PR, MOVA and literal addresses are compile-time constants -- and the
        // state bits that select an opcode's meaning.
        internal const uint ModeSZ = 1, ModePR = 2, ModeFD = 4, ModeUser = 8, ModeFlags = 31;
        // The code runs in a mapped page: the block stays inside it, and any other page is
        // reached through the page tables.
        internal const uint ModePaged = 16;
        private static bool _paged;
        private static int _pageIndex;
        private static bool OutsidePage(int index) => _paged && (index ^ _pageIndex) >> 11 != 0;

        private const int OpConditionalBranch = 1 << 0;
        private const int OpDelaySlotOwner = 1 << 1;
        private const int OpRegisterJump = 1 << 2;
        private const int OpFpu = 1 << 4;
        // Undefined with FPSCR.PR = 1 / PR = 0.
        private const int OpSingleOnly = 1 << 5;
        private const int OpDoubleOnly = 1 << 6;
        private const int OpPrivileged = 1 << 7;

        private static readonly int[] OpcodeFlags = BuildOpcodeFlags();

        private static int[] BuildOpcodeFlags()
        {
            int[] table = new int[256];
            SetOpcodeFlags(table, OpConditionalBranch, ISA.OpIndexes.ASM_BT, ISA.OpIndexes.ASM_BF);
            SetOpcodeFlags(table, OpConditionalBranch | OpDelaySlotOwner, ISA.OpIndexes.ASM_BT_S, ISA.OpIndexes.ASM_BF_S);
            SetOpcodeFlags(table, OpDelaySlotOwner, ISA.OpIndexes.ASM_BRA, ISA.OpIndexes.ASM_BSR);
            SetOpcodeFlags(table, OpDelaySlotOwner | OpRegisterJump, ISA.OpIndexes.ASM_JMP, ISA.OpIndexes.ASM_JSR,
                ISA.OpIndexes.ASM_BRAF, ISA.OpIndexes.ASM_BSRF, ISA.OpIndexes.ASM_RTS);
            SetOpcodeFlags(table, OpDelaySlotOwner | OpRegisterJump | OpPrivileged, ISA.OpIndexes.ASM_RTE);
            SetOpcodeFlags(table, OpPrivileged, ISA.OpIndexes.ASM_SLEEP, ISA.OpIndexes.ASM_LDTLB);
            SetOpcodeFlags(table, OpFpu, ISA.OpIndexes.ASM_FABS, ISA.OpIndexes.ASM_FADD, ISA.OpIndexes.ASM_FCMP_EQ, ISA.OpIndexes.ASM_FCMP_GT,
                ISA.OpIndexes.ASM_FDIV, ISA.OpIndexes.ASM_FLDS, ISA.OpIndexes.ASM_FLOAT, ISA.OpIndexes.ASM_FMOV, ISA.OpIndexes.ASM_FMOV_S,
                ISA.OpIndexes.ASM_FMUL, ISA.OpIndexes.ASM_FNEG, ISA.OpIndexes.ASM_FSQRT, ISA.OpIndexes.ASM_FSTS, ISA.OpIndexes.ASM_FSUB, ISA.OpIndexes.ASM_FTRC);
            SetOpcodeFlags(table, OpFpu | OpSingleOnly, ISA.OpIndexes.ASM_FIPR, ISA.OpIndexes.ASM_FLDI0, ISA.OpIndexes.ASM_FLDI1,
                ISA.OpIndexes.ASM_FMAC, ISA.OpIndexes.ASM_FRCHG, ISA.OpIndexes.ASM_FSCA, ISA.OpIndexes.ASM_FSCHG, ISA.OpIndexes.ASM_FSRRA, ISA.OpIndexes.ASM_FTRV);
            SetOpcodeFlags(table, OpFpu | OpDoubleOnly, ISA.OpIndexes.ASM_FCNVDS, ISA.OpIndexes.ASM_FCNVSD);
            // LDC/STC: every form but GBR needs SR.MD (ModeFault tests the form).
            SetOpcodeFlags(table, OpPrivileged, ISA.OpIndexes.ASM_LDC, ISA.OpIndexes.ASM_LDC_L, ISA.OpIndexes.ASM_STC, ISA.OpIndexes.ASM_STC_L);
            return table;
        }

        private static void SetOpcodeFlags(int[] table, int flags, params int[] opcodes)
        {
            foreach (int opcode in opcodes)
                table[opcode] |= flags;
        }

        // Native block metadata offsets, resolved once. Generated code uses raw offsets only.
        internal const int ICacheEntryShift = 6;
        internal static readonly int ICacheEntrySize = sizeof(ISA.ICacheEntry);
        internal static readonly int ICacheCacheValidOffset = OffsetOfEntry(nameof(ISA.ICacheEntry.cacheValid));
        internal static readonly int ICacheCanJitOffset = OffsetOfEntry(nameof(ISA.ICacheEntry.canJIT));
        internal static readonly int ICacheOwnerCountOffset = OffsetOfEntry(nameof(ISA.ICacheEntry.ownerCount));
        internal static readonly int ICacheDelegatePtrOffset = OffsetOfEntry(nameof(ISA.ICacheEntry.x86DelegatePtr));

        private static int OffsetOfEntry(string field) => (int)Marshal.OffsetOf<ISA.ICacheEntry>(field);

        private static SH4 _sh4;
        // The cache, opcodes and region being compiled.
        private static ISA.ICacheEntry* _icache;
        private static int _icacheEntries;
        private static XCacheEntry* _xcache;
        private static ushort* _execRAM;
        private static int _region;
        // Blocks compiled, and entries that switched a block to another mode's version.
        public static long CompileCount, VersionSwitchCount;

        // ---- Tables emitted code reads, in one allocation made at initialization -----------
        // Per 64 KB page: host address = entry + vAddr for a page a plain load may read (RAM,
        // boot ROM), 0 for any other. The index is the address rotated right by 16 with its low
        // two bits kept, so a misaligned 16/32-bit access indexes a part that is all 0.
        internal static long* FastLoadTable;
        // The stores' twin per 4 KB page: RAM whose page never held compiled code; 0 otherwise.
        internal static long* FastStoreTable;
        // Main RAM per 64-byte line: set once a halfword of it was decoded or owned.
        internal static byte* CodeLineTable;
        // FSCA: sine, cosine per 1/65536 turn, as the interpreter computes them.
        internal static float* SinCosTable;
        // The same tables for MMUCR.AT = 1, in privileged and in user mode: P1 and P2 (privileged
        // only) as without translation, and the mapped pages the MMU has put there (MapPage).
        internal static long* TranslatedTables, UserTables;
        internal const int FastLoadEntries = 0x10000 * 4;
        internal const int FastStoreEntries = 0x100000 * 4;
        // Loads per 4 KB page, for translation: after the load, store and FSCA tables.
        internal const int PagedLoadIndex = FastLoadEntries + FastStoreEntries + 65536;

        public static void InitializeSH4(SH4 cpu)
        {
            _sh4 = cpu;
            JITx86ExecutableMemory.CommitInitialSlabs();
            X86NativeHelpers.Initialize();
            if (FastLoadTable == null)
            {
                nuint set = (nuint)(PagedLoadIndex + FastStoreEntries) * 8;
                FastLoadTable = (long*)NativeMemory.AllocZeroed(set * 3 + RAM.SIZE_MAIN_RAM / 64);
                TranslatedTables = (long*)((byte*)FastLoadTable + set);
                UserTables = (long*)((byte*)FastLoadTable + set * 2);
                FastStoreTable = FastLoadTable + FastLoadEntries;
                SinCosTable = (float*)(FastStoreTable + FastStoreEntries);
                CodeLineTable = (byte*)FastLoadTable + set * 3;
                for (int n = 0; n < 65536; n++)
                {
                    double angle = n * (Math.PI * 2.0 / 65536.0);
                    SinCosTable[n * 2] = (float)Math.Sin(angle);
                    SinCosTable[n * 2 + 1] = (float)Math.Cos(angle);
                    TranslatedTables[FastLoadEntries + FastStoreEntries + n] = UserTables[FastLoadEntries + FastStoreEntries + n] = ((long*)SinCosTable)[n];
                }
            }
            BuildFastMemoryTables(cpu);
            InitializeNativeInvalidateRange(cpu);
            InitializeX86Chain(cpu);
        }

        public static void Detach(SH4 cpu)
        {
            if (ReferenceEquals(_sh4, cpu)) _sh4 = null;
        }

        private static void BuildFastMemoryTables(SH4 cpu)
        {
            TLB.MapEntry[] table = cpu.tlb.physical;
            for (int page = 0; page < table.Length >> 4; page++)
            {
                ref TLB.MapEntry entry = ref table[page << 4];
                if (entry.ramType is not (TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_ROM)) continue; // 0 already
                long host = (long)entry.mem8 - entry.vBase;
                FastLoadTable[page] = entry.ramType is TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_ROM ? host : 0;
                for (int k = 0; k < 16; k++)
                    FastStoreTable[page * 16 + k] = entry.ramType == TLB.RAM_TYPE_RAM ? host : 0;
                if (page is < 0x8000 or >= 0xC000)
                    continue;
                TranslatedTables[page] = FastLoadTable[page];
                for (int k = 0; k < 16; k++)
                {
                    TranslatedTables[FastLoadEntries + page * 16 + k] = FastStoreTable[page * 16 + k];
                    TranslatedTables[PagedLoadIndex + page * 16 + k] = FastLoadTable[page];
                }
            }
        }

        // Main RAM as the bus shows it: seven 512 MB aliases of four 16 MB mirrors.
        private static void SetStorePages(int codePage, long host)
        {
            if ((MainWatched[codePage] & 2) != 0) host = 0;     // a write watch keeps it off
            for (uint alias = 0; alias < 7; alias++)
                for (uint mirror = 0; mirror < 4; mirror++)
                {
                    uint vBase = (alias << 29) + 0x0C000000u + mirror * RAM.SIZE_MAIN_RAM;
                    uint page = (vBase >> 12) + (uint)codePage;
                    FastStoreTable[page] = host == 0 ? 0 : host - vBase;
                    if (alias is 4 or 5)
                        TranslatedTables[FastLoadEntries + page] = FastStoreTable[page];
                }
        }

        // Wave memory as the bus shows it: seven aliases of four 2 MB mirrors. Pages the sound CPU's
        // compiled code was made of take the checked path.
        internal static void SetWaveStorePages(int codePage, bool plain)
        {
            if (FastStoreTable == null || _sh4 == null) return;
            long host = (long)_sh4.tlb.physical[0x00800].mem8;
            if ((WaveWatched[codePage] & 2) != 0) plain = false;  // a write watch keeps it off
            for (uint alias = 0; alias < 7; alias++)
                for (uint mirror = 0; mirror < 4; mirror++)
                {
                    uint vBase = (alias << 29) + 0x00800000u + mirror * RAM.SIZE_AICA_RAM;
                    uint page = (vBase >> 12) + (uint)codePage;
                    FastStoreTable[page] = plain ? host - vBase : 0;
                    if (alias is 4 or 5)
                        TranslatedTables[FastLoadEntries + page] = FastStoreTable[page];
                }
        }

        // A halfword is about to count as code: its page's stores take the invalidating path.
        private static void MarkCodePage(int index)
        {
            _icache[index & ~(CachePageEntries - 1)].pageMayHoldCode = 1;
            if (_region != TLB.REGION_MAIN_RAM)
                return;
            CodeLineTable[index >> 5] = 1;
            int page = index / CachePageEntries;
            if (_sh4.tlb.codePages[page] != 0)
                return;
            _sh4.tlb.codePages[page] = 1;
            SetStorePages(page, 0);
            UnmapStores(page);
        }

        /// <summary>
        /// Stopped reset, after all cache entries were cleared: the owner lists and compiled
        /// blocks go back to their pools, and no page holds code any more.
        /// </summary>
        public static void ReleaseResetState()
        {
            if (_sh4 == null || FastLoadTable == null)
                return;
            MapsPages = false;
            SH4Owners.ReleaseAll();
            versionLists.Clear();
            JITx86ExecutableMemory.ReleaseGroup(JITx86ExecutableMemory.PoolGroupSH4);
            byte[] codePages = _sh4.tlb.codePages;
            long ram = (long)_sh4.tlb.physical[0x0C000].mem8;
            for (int page = 0; page < codePages.Length; page++)
                if (codePages[page] != 0)
                {
                    codePages[page] = 0;
                    SetStorePages(page, ram);
                }
            new Span<byte>(CodeLineTable, RAM.SIZE_MAIN_RAM / 64).Clear();
        }

        // ---- Versions ----------------------------------------------------------------------
        // A head is usually entered in one mode. Entered in another (FPSCR.SZ flipped around a
        // shared routine, a RAM alias), its guard asks for that version: the active one is
        // kept here and swapped back in when its mode returns. Invalidating the head drops all.
        private struct BlockVersion
        {
            internal uint Mode;
            internal uint ModeMask;         // what of the mode it depends on
            internal IntPtr Entry;
            internal int PoolSlot;
        }

        private static readonly List<List<BlockVersion>> versionLists = new List<List<BlockVersion>>();

        private static BlockVersion ActiveVersion(int index) => new BlockVersion
        {
            Mode = _xcache[index].Mode, ModeMask = _xcache[index].ModeMask, Entry = _icache[index].x86DelegatePtr, PoolSlot = _xcache[index].PoolSlot
        };

        private static bool TryActivateVersion(int index, uint mode, out IntPtr entry)
        {
            entry = IntPtr.Zero;
            ref XCacheEntry x = ref _xcache[index];
            if (x.VersionList == 0 || !IsLiveHead(index))
                return false;
            List<BlockVersion> list = versionLists[x.VersionList - 1];
            for (int i = 0; i < list.Count; i++)
            {
                if (((list[i].Mode ^ mode) & list[i].ModeMask) != 0)
                    continue;
                BlockVersion found = list[i];
                list[i] = ActiveVersion(index);
                x.Mode = found.Mode;
                x.ModeMask = found.ModeMask;
                x.PoolSlot = found.PoolSlot;
                _icache[index].x86DelegatePtr = entry = found.Entry;
                VersionSwitchCount++;
                return true;
            }
            return false;
        }

        // A new version of a live head is about to be published: keep the one it replaces.
        private static void StashActiveVersion(int index)
        {
            ref XCacheEntry x = ref _xcache[index];
            if (x.VersionList == 0)
            {
                versionLists.Add(new List<BlockVersion>(2));
                x.VersionList = versionLists.Count;
            }
            versionLists[x.VersionList - 1].Add(ActiveVersion(index));
            x.PoolSlot = 0;
        }

        private static void DropVersions(int index)
        {
            ref XCacheEntry x = ref _xcache[index];
            if (x.PoolSlot != 0)
                JITx86ExecutableMemory.ReleaseSH4Block(x.PoolSlot - 1);
            x.PoolSlot = 0;
            if (x.VersionList == 0)
                return;
            List<BlockVersion> list = versionLists[x.VersionList - 1];
            foreach (BlockVersion version in list)
                JITx86ExecutableMemory.ReleaseSH4Block(version.PoolSlot - 1);
            list.Clear();
        }

        // Safe point, no block on the stack: the places of blocks whose head was invalidated and
        // not compiled again (code that was overwritten and is not coming back) become free.
        private static void CollectDeadBlocks()
        {
            SH4 cpu = _sh4;
            if (cpu == null) return;
            for (int slot = JITx86ExecutableMemory.PlaceCount - 1; slot >= 0; slot--)
            {
                if (!JITx86ExecutableMemory.TryGetBlockKey(slot, out long key)) continue;
                int region = (int)((key - 1) >> 32), index = (int)(key - 1);
                if (cpu.RegionCaches[region][index].cacheValid) continue;
                _icache = cpu.RegionCaches[region];
                _icacheEntries = SH4.RegionEntries[region];
                _xcache = cpu.RegionXCaches[region];
                if (_xcache[index].PoolSlot != 0 || _xcache[index].VersionList != 0)
                    ClearInvalidatedEntryForRecompile(index);
            }
        }

        // ---- Compile -----------------------------------------------------------------------
        private static readonly X64RegPlan _recompilePlan = new X64RegPlan();

        // Compiles (or re-activates) the block at the CPU's GlobalIndex. Zero: the instruction
        // there runs in the interpreter.
        internal static IntPtr RecompileChain(SH4 cpu)
        {
            RuntimeState* rs = cpu.runState;
            _sh4 = cpu;
            _icache = cpu.ICache;
            _icacheEntries = SH4.RegionEntries[rs->Region];
            _xcache = cpu.XCache;
            _execRAM = cpu.execRAM;
            _region = _icache == cpu.SH4_MAIN_RAM_Cache ? TLB.REGION_MAIN_RAM
                : _icache == cpu.SH4_BIOS_Cache ? TLB.REGION_BIOS : 0;
            return RecompileNativeCore(rs->GlobalIndex, rs->Mode);
        }

        private static IntPtr RecompileNativeCore(int index, uint mode)
        {
            ISA.ICacheEntry* cache = _icache;
            if ((uint)index >= (uint)_icacheEntries)
                return IntPtr.Zero;

            // Recompile never invalidates owners. An invalid entry only has its own stale block
            // metadata detached before decode; a valid head may have this mode's version.
            if (!cache[index].cacheValid)
                ClearInvalidatedEntryForRecompile(index);
            else if (TryActivateVersion(index, mode, out IntPtr active))
                return active;

            if (!EnsureDecoded(index) || !cache[index].canJIT)
                return IntPtr.Zero;

            X64RegPlan plan = _recompilePlan;
            plan.ResetChainDefaults();
            plan.BlockMode = mode;
            plan.CurrentCacheBasePtr = (long)_sh4.ICachePtrs[_region];
            _paged = (mode & ModePaged) != 0;
            _pageIndex = index;

            X86BlockShape shape = X86BlockScanner.Build(index, mode, DefaultLinearScanLimit);
            // Nothing retained: a branch whose slot, or a literal that, lies past the end of
            // the region.
            if (shape.OrderedIndices.Length == 0)
                return IntPtr.Zero;
            X86BuildResult build = X86BlockBuilder.Build(cache, shape, plan);

            CompileCount++;
            if (IsLiveHead(index))
                StashActiveVersion(index);
            IntPtr mem = JITx86ExecutableMemory.PlaceSH4Block(((long)_region << 32 | (uint)index) + 1, -1, build.CodeLength,
                build.Emitter.WindowsUnwindInfoSize, out IntPtr unwindAt, out int slot, out int region, out _);
            build.Emitter.PatchAbsoluteRel32(mem);
            build.Emitter.Code.CopyTo(mem);
            if (unwindAt != IntPtr.Zero)
                build.Emitter.CopyWindowsUnwindInfoTo(unwindAt);
            _xcache[index].PoolSlot = slot + 1;
            _xcache[index].Mode = mode;
            _xcache[index].ModeMask = shape.ModeMask;
            // Guest PC per emitted offset, for the sampling profiler (compile time only).
            JITx86ExecutableMemory.NameSH4Block(region, mode & ~ModeFlags, index, build.InstructionIndices.AsSpan(), build.InstructionOffsets.AsSpan());
            MarkCompiled(index, shape, mem);
            EmitTrace(index, shape, build);
            return mem;
        }

        // Decode must match the interpreter. An entry is valid from here until a write to it.
        internal static bool EnsureDecoded(int index)
        {
            if ((uint)index >= (uint)_icacheEntries)
                return false;
            ref ISA.ICacheEntry entry = ref _icache[index];
            if (entry.cacheValid)
                return true;

            ClearInvalidatedEntryForRecompile(index);
            ushort raw = _execRAM[index];
            // 0x0000 executes as a no-op (compilers place it in delay slots).
            int op = ISA.Fetch(raw == 0 ? (ushort)0x0009 : raw, out byte form);
            MarkCodePage(index);
            entry.iIndex = index;
            entry.cacheValid = true;
            entry.isPolling = false;
            entry.bTarget = entry.iTarget = -1;
            // Blocks are compiled for system RAM and the boot ROM, the regions whose writers
            // all invalidate. Code anywhere else, and an opcode with a breakpoint, runs in the
            // interpreter.
            entry.canJIT = _region != 0 && _sh4.RegionBreakpoints[_region][index].OpType == 0;
            if (op < 0)
            {
                // Not an instruction: it raises.
                entry.Width = 0;
                entry.Index = UndefinedOpcode;
                entry.Raw32 = raw;
                return true;
            }
            fixed (ISA.ICacheEntry* p = &entry)
                ISA.FetchRegs(raw, op, form, p);
            _xcache[index].Exec = _sh4.ExecTable[op];
            if ((OpcodeFlags[op] & OpConditionalBranch) != 0)
                entry.bTarget = index + 2 + (sbyte)entry.Reg0;
            else if (op == ISA.OpIndexes.ASM_BRA || op == ISA.OpIndexes.ASM_BSR)
                entry.iTarget = index + 2 + ((int)(entry.Reg0 << 20) >> 20);
            return true;
        }

        internal const byte UndefinedOpcode = 255;

        // The result an instruction fails with in this mode, or 0: undefined opcodes, branches
        // in a delay slot, the FPU switched off, opcodes FPSCR.PR takes away, and privileged
        // ones in user mode -- tested in the interpreter's order.
        internal static int ModeFault(ref ISA.ICacheEntry op, uint mode, bool inSlot)
        {
            if (op.Index == UndefinedOpcode)
                return _sh4.StopAtUndefined ? UnknownInstruction : EXC_ILLEGAL;
            int flags = OpcodeFlags[op.Index];
            if (inSlot && (IsControlFlow(ref op) || op.Index == ISA.OpIndexes.ASM_TRAPA))
                return EXC_SLOT_ILLEGAL;
            bool system = op.Index is ISA.OpIndexes.ASM_LDS or ISA.OpIndexes.ASM_LDS_L or ISA.OpIndexes.ASM_STS or ISA.OpIndexes.ASM_STS_L;
            if ((mode & ModeFD) != 0 && ((flags & OpFpu) != 0 || system && op.Form >= 3))
                return EXC_FPU_DISABLE;
            if ((flags & OpSingleOnly) != 0 && (mode & ModePR) != 0 || (flags & OpDoubleOnly) != 0 && (mode & ModePR) == 0)
                return EXC_ILLEGAL;
            bool gbr = op.Form == 1 && op.Index is ISA.OpIndexes.ASM_LDC or ISA.OpIndexes.ASM_LDC_L or ISA.OpIndexes.ASM_STC or ISA.OpIndexes.ASM_STC_L;
            if ((flags & OpPrivileged) != 0 && (mode & ModeUser) != 0 && !(gbr && op.Form == 1))
                return EXC_ILLEGAL;
            return 0;
        }

        // FSCHG flips the transfer size for what follows it.
        internal static uint ModeAfter(ref ISA.ICacheEntry op, uint mode) =>
            op.Index == ISA.OpIndexes.ASM_FSCHG ? mode ^ ModeSZ : mode;

        private static void MarkCompiled(int start, X86BlockShape shape, IntPtr nativeEntry)
        {
            ISA.ICacheEntry* cache = _icache;
            IndexBuffer owned = shape.OwnedIndices;
            for (int n = 0; n < owned.Length; n++)
            {
                PruneStaleOwners(owned[n]);
                AddOwner(owned[n], start);
            }
            // Literal-pool words compiled in as constants: rewriting one recompiles the block.
            if (_region == TLB.REGION_MAIN_RAM)
                for (int n = 0; n < shape.LiteralIndices.Length; n++)
                {
                    int i = shape.LiteralIndices[n];
                    MarkCodePage(i);
                    PruneStaleOwners(i);
                    AddOwner(i, start);
                }
            // Publish only after every owner is recorded.
            cache[start].x86DelegatePtr = nativeEntry;
            cache[start].isBlockJit = true;
            cache[start].isBlockHead = true;
            AddOwner(start, start);
        }

        // ---- Invalidation ------------------------------------------------------------------
        /// <summary>
        /// The written halfwords' entries and every block head that owns one become invalid.
        /// Halfwords that hold no instruction and own nothing cost nothing. A chain that is
        /// running leaves after its current instruction, so it never runs replaced code.
        /// </summary>
        public static void InvalidateOverlappingBlocksForWrite(int region, int startIndex, int count)
        {
            if (region != TLB.REGION_MAIN_RAM || _sh4 == null)
                return;
            _invalidateRange(startIndex, Math.Min(count, RAM.SIZE_MAIN_RAM / 2 - startIndex));
        }

        // Recompile-side cleanup is deliberately non-propagating: the invalidator is the only
        // code allowed to invalidate owner heads.
        private static void ClearInvalidatedEntryForRecompile(int index)
        {
            PruneStaleOwners(index);
            DropVersions(index);
            _icache[index].x86DelegatePtr = IntPtr.Zero;
            _icache[index].isBlockHead = false;
            _icache[index].isBlockJit = false;
        }

        private static bool IsLiveHead(int owner) =>
            _icache[owner].cacheValid && _icache[owner].isBlockHead && _icache[owner].isBlockJit;

        private static void PruneStaleOwners(int index)
        {
            int* owners = _icache[index].blockOwners;
            if (owners == null)
                return;
            int count = Math.Min(_icache[index].ownerCount, OwnerStore.Capacity(owners));
            int kept = 0;
            for (int i = 0; i < count; i++)
                if (IsLiveHead(owners[i]))
                    owners[kept++] = owners[i];
            _icache[index].ownerCount = kept;
        }

        private static void AddOwner(int index, int head)
        {
            ref ISA.ICacheEntry entry = ref _icache[index];
            int* owners = entry.blockOwners;
            int capacity = OwnerStore.Capacity(owners);
            int count = entry.ownerCount;
            for (int i = 0; i < count; i++)
                if (owners[i] == head)
                    return;
            // The list is reused for as long as it has room; only a full one moves to the next
            // size class (its old block is free for the next list of that size).
            if (count == capacity)
            {
                int* next = SH4Owners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < count; i++)
                    next[i] = owners[i];
                SH4Owners.Free(owners);
                entry.blockOwners = owners = next;
            }
            owners[count] = head;
            entry.ownerCount = count + 1;
        }

        // ---- Trace -------------------------------------------------------------------------
        // Optional block trace logger. Disabled by default. Each compiled block is appended with
        // its guest instructions -- delay slots under their branch, inlined routines marked by
        // '>' -- its size and its x86:SH4 ratio.
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_blockJit_trace.txt");
        private static long _traceTotalGuest, _traceTotalNative;

        private static void EmitTrace(int start, X86BlockShape shape, X86BuildResult build)
        {
            if (!EnableTraceLog)
                return;
            StringBuilder sb = new StringBuilder(4096);
            uint baseAddress = _recompilePlan.BlockMode & ~ModeFlags;
            uint Address(int index) => baseAddress + (uint)index * 2;
            sb.Append($"Recompiling [{Address(start):X8}] mode {_recompilePlan.BlockMode & ModeFlags:X}:");
            if (shape.IsVerticalBranchBlock) sb.Append(" vertical branch block");
            sb.AppendLine();
            int previous = int.MinValue, guest = 0;
            void Row(int index, int body, string indent)
            {
                ref ISA.ICacheEntry op = ref _icache[index];
                sb.Append($"    {Address(index):X8} {op.Raw32:X4} {(body > 0 ? ">" : "")}{indent}{ISA.Disassemble((ushort)op.Raw32)}");
                int target = op.Width == 2 ? Math.Max(op.bTarget, op.iTarget) : -1;
                if (target >= 0) sb.Append($"  -> [{Address(target):X8}]");
                if (shape.PollingBranches.Contains(index)) sb.Append("  polling loop");
                sb.AppendLine();
                guest++;
            }
            for (int n = 0; n < shape.OrderedIndices.Length; n++)
            {
                int index = shape.OrderedIndices[n];
                shape.Nodes.TryGetValue(index, out int node);
                if (previous != int.MinValue && index != previous)
                    sb.AppendLine($"                  ~ Skip To {Address(index):X8} ~");
                Row(index, node >> 8, "");
                previous = index + 1;
                if (_icache[index].Width != 2 || !HasDelaySlot(ref _icache[index]))
                    continue;
                Row(index + 1, node >> 8, "  ");
                previous++;
            }
            int native = X64InstructionDecoder.CountInstructions(build.Emitter.Code.AsSpan(), build.CodeLength);
            _traceTotalGuest += guest;
            _traceTotalNative += native;
            sb.AppendLine($"Emitted SH4 Instructions: {guest}");
            sb.AppendLine($"Emitted Block Size: {native} x86 Instructions, {build.CodeLength} bytes");
            sb.AppendLine($"        Efficiency (x86:SH4): {(double)native / guest:F2}:1 {{Average {(double)_traceTotalNative / _traceTotalGuest:F2}:1}}");
            sb.AppendLine();
            if (Path.GetDirectoryName(TraceLogPath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            File.AppendAllText(TraceLogPath, sb.ToString());
        }
    }
}
