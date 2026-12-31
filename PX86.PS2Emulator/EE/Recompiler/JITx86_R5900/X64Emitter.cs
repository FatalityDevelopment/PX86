using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public sealed unsafe class X64Emitter
    {
        public sealed class NativeCodeBuffer
        {
            private byte[] _buffer;
            private readonly int _maximum;
            private int _count;

            private const int InitialCapacity = 256 * 1024;

            public NativeCodeBuffer(int maximum)
            {
                // Reusable emission space. An ordinary block fits the first size; one emitter
                // that builds a large program grows once and stays that size.
                _maximum = maximum;
                _buffer = new byte[Math.Min(InitialCapacity, maximum)];
            }

            public int Count => _count;

            // Drop the bytes from count on (only code nothing has referenced yet).
            public void TruncateTo(int count)
            {
                if ((uint)count > (uint)_count)
                    throw new InvalidOperationException("EE JIT truncation past the end.");
                _count = count;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ReadOnlySpan<byte> AsSpan() => new ReadOnlySpan<byte>(_buffer, 0, _count);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Clear()
            {
                _count = 0;
            }

            public byte this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _buffer[index];
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                set => _buffer[index] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void Ensure(int additional)
            {
                if ((uint)additional > (uint)(_buffer.Length - _count))
                    Grow(additional);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private void Grow(int additional)
            {
                if (additional < 0 || additional > _maximum - _count)
                    throw new InvalidOperationException("EE JIT x86 workspace exhausted.");
                Array.Resize(ref _buffer, Math.Min(_maximum, Math.Max(_buffer.Length * 2, _count + additional)));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(byte value)
            {
                Ensure(1);
                _buffer[_count++] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddI32(int value)
            {
                Ensure(4);
                Unsafe.WriteUnaligned(ref _buffer[_count], value);
                _count += 4;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddI64(long value)
            {
                Ensure(8);
                Unsafe.WriteUnaligned(ref _buffer[_count], value);
                _count += 8;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyTo(IntPtr destination)
            {
                if (_count == 0)
                    return;
                fixed (byte* source = _buffer)
                    X86NativeHelpers.Copy((void*)destination, source, (nuint)_count);
            }

            // Compatibility output for other native-code builders. The EE JIT compiler
            // uses CopyTo() directly and must not call this allocating API.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public byte[] ToArray()
            {
                if (_count == 0)
                    return Array.Empty<byte>();

                byte[] result = new byte[_count];
                fixed (byte* source = _buffer)
                fixed (byte* destination = result)
                    X86NativeHelpers.Copy(destination, source, (nuint)_count);
                return result;
            }
        }



        public sealed class IntPatchBuffer
        {
            private readonly int[] _buffer;
            private int _count;

            public IntPatchBuffer(int capacity)
            {
                // One allocation per retained emitter/patch owner, no compile-time growth.
                _buffer = new int[Math.Max(4096, capacity)];
            }

            public int Count => _count;

            public int this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _buffer[index];
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(int value)
            {
                if (_count == _buffer.Length)
                    throw new InvalidOperationException("EE JIT fixed branch-patch workspace exhausted.");
                _buffer[_count++] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Clear()
            {
                _count = 0;
            }
        }

        public readonly NativeCodeBuffer Code = new NativeCodeBuffer(16 * 1024 * 1024);
        // Where the last chain COUNT retirement (ADD R15D, imm) starts and ends, and its
        // cycles: a delay slot emitted straight after its branch's retirement folds it in.
        public int LastRetireStart = -1, LastRetireEnd = -1, LastRetireCycles;
        public readonly IntPatchBuffer OverflowPatches = new IntPatchBuffer(16);
        // Guest instruction index of each OverflowPatches entry, same order.
        public readonly IntPatchBuffer OverflowIndices = new IntPatchBuffer(16);
        // COUNT cycles still pending (batched, not yet added) at each overflow site.
        public readonly IntPatchBuffer OverflowPending = new IntPatchBuffer(16);
        public readonly IntPatchBuffer EpiloguePatches = new IntPatchBuffer(16);
        public readonly IntPatchBuffer NegativeReturnPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer NativeInvalidationCallPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer MemoryResolveLoadCallPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer MemoryResolveStoreCallPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer SlowMemoryLoadCallPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer SlowMemoryStoreCallPatches = new IntPatchBuffer(8);
        // Integer HW/special accesses are width-specialized at compile time.
        // Index = bits + 65, covering every memory kind used by the EE emitter.
        public readonly IntPatchBuffer[] SlowMemoryLoadWidthCallPatches = new IntPatchBuffer[194];
        public readonly IntPatchBuffer[] SlowMemoryStoreWidthCallPatches = new IntPatchBuffer[194];
        public readonly IntPatchBuffer SlowCop1LoadCallPatches = new IntPatchBuffer(4);
        // Jumps to the shared managed-hardware trampoline, one footer at a time.
        public readonly IntPatchBuffer SlowMemoryManagedCallJumps = new IntPatchBuffer(16);
        public readonly IntPatchBuffer SlowCop1StoreCallPatches = new IntPatchBuffer(4);

        // Memory-op paths that run rarely -- a base register's first resolve, a HW
        // access -- are generated with their op's values and placed at the end of the
        // block, so the common path runs straight through instead of jumping over them.
        // Kind 1 = resolve + seed, 2 = GPR slow access, 3 = COP1 slow access,
        // 4 = address error, 5 = code invalidation calls, 6 = unmapped page (bus error),
        // 7 = register-jump target outside main RAM, 8 = misaligned register-jump target.
        // Kinds 4, 6 and 8 leave through the block's exception exit and never come back.
        // Kind 1 also uses Entry1 for a cached-address range miss. Entry1..3 are
        // the further jumps into a kind 5 path (one per written word);
        // 0 means unused (no rel32 placeholder can sit at position 0).
        public struct DeferredMemoryPath
        {
            public byte Kind;
            public bool Store;
            public X64Reg RamTypeReg;
            public int Entry;
            public int Entry1;
            public int Entry2;
            public int Entry3;
            public int Resume;
            public int Reg;
            public int Bits;
            public int OpIndex;
            // Kind 2 loads: 1 + the GPR cache host register the fast path filled with Rt
            // (0 = none), refreshed from the bank after the handler.
            public int CacheHostPlusOne;
            // COUNT cycles pending (not yet added) at the op: its rare path adds them
            // before any COUNT observer and, where it rejoins, takes them back off.
            public int PendingCount;
            // Kind 2: where the op's direct access begins, for an EE hardware access the
            // rare path finds is plain storage (0 = none).
            public int FastAt;
            // Kind 2 plain widths: the direct access a watched
            // RAM page's access goes back to when the watch bitmap passes it (0 = none).
            public int WatchAt;
            // The instruction a watch hit stops on -- the op, or the branch whose
            // delay slot it is -- and the cycles retired past that point (the branch's).
            public int WatchStopIndex;
            public int WatchStopBack;
            // Kind 1 from a reused base's range check: 1 + the index of the op's special
            // (hardware) path, which the resolve sends a ramType > CACHED page to (0 = none).
            public int SpecialPlusOne;
            // Kind 11: VU0 flag-cycle advances still pending at the op (added before the
            // exception, as each earlier macro would have added its own).
            // Kind 2/3: the common path tested ramType in the MapEntry (R10) without loading
            // it; the rare path loads it into its register first.
            public bool ReloadRamType;
            // Kind 1: the op computed its address in ECX (no RDX copy); ECX is vAddr - the
            // slot's vBase at the range check, so the resolve first rebuilds RDX = vAddr.
            public bool AddrInRcx;
            // Kind 9 and its Kind 2: the direct load addresses the page as RCX + RDX (RDX the
            // virtual address); a rare path that resolved R11 + RCX moves it there first.
            public bool HostInRcx;
            // The memory-run pointers standing at the op (AddDeferredMemoryPath sets it).
            public ulong LivePointers;
        }

        public readonly DeferredMemoryPath[] DeferredMemoryPaths = new DeferredMemoryPath[8192];
        public int DeferredMemoryPathCount;

        // Rarely-taken code moved out of the block's straight line: each is entered through
        // the rel32 jump at Jump and emitted after the block body by EmitColdPaths, so the
        // instructions that do run sit densely in the instruction cache. The body jumps back
        // on its own (it knows its resume points by then).
        private readonly System.Collections.Generic.List<(int Jump, Action<X64Emitter> Body, ulong Live)> _coldPaths = new System.Collections.Generic.List<(int, Action<X64Emitter>, ulong)>();

        // The memory-run pointers (MemoryRuns) standing at the instruction being emitted: a rare
        // path recorded now zeroes them once a hardware access of its own has run.
        public ulong LivePointers;

        public void AddColdPath(int jump, Action<X64Emitter> body) => _coldPaths.Add((jump, body, LivePointers));
        public void AddColdPath(int jump, Action<X64Emitter> body, ulong live) => _coldPaths.Add((jump, body, live));

        // Where the block's rarely-taken code begins (-1: not split). It is stored away from
        // the straight-line code (JITx86ExecutableMemory.PlaceEeBlock), so what runs every
        // frame is packed together in memory; the jumps between the two parts are recorded
        // here and moved with them (CopySplitTo). Everything from this point on must be
        // reached through PatchRel32 placeholders.
        public int ColdStart = -1;
        private int[] _crossRel32Positions = new int[1024];
        private int _crossRel32Count;

        public void BeginColdCode() => ColdStart = Position;

        /// <summary>
        /// Writes the straight-line code at <paramref name="hot"/> and the rest at
        /// <paramref name="cold"/>, with every jump between them and to absolute targets set.
        /// </summary>
        public void CopySplitTo(IntPtr hot, IntPtr cold)
        {
            // What a displacement from the straight-line code into the other part gains.
            int apart = _crossRel32Count == 0 ? 0 : checked((int)(cold.ToInt64() - ColdStart - hot.ToInt64()));
            for (int i = 0; i < _crossRel32Count; i++)
            {
                int at = _crossRel32Positions[i];
                PatchI32(at, checked(ReadI32(at) + (at < ColdStart ? apart : -apart)));
            }
            PatchAbsoluteRel32(hot, cold);
            fixed (byte* code = Code.AsSpan())
            {
                Buffer.MemoryCopy(code, (void*)hot, ColdStart, ColdStart);
                Buffer.MemoryCopy(code + ColdStart, (void*)cold, Position - ColdStart, Position - ColdStart);
            }
        }

        private int ReadI32(int pos) => Code[pos] | (Code[pos + 1] << 8) | (Code[pos + 2] << 16) | (Code[pos + 3] << 24);

        public void EmitColdPaths()
        {
            for (int i = 0; i < _coldPaths.Count; i++)
            {
                PatchRel32(_coldPaths[i].Jump, Position);
                LivePointers = _coldPaths[i].Live;
                _coldPaths[i].Body(this);
            }
            _coldPaths.Clear();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddDeferredMemoryPath(in DeferredMemoryPath path)
        {
            if (DeferredMemoryPathCount == DeferredMemoryPaths.Length)
                throw new InvalidOperationException("EE JIT fixed deferred-path workspace exhausted.");
            DeferredMemoryPaths[DeferredMemoryPathCount] = path;
            DeferredMemoryPaths[DeferredMemoryPathCount++].LivePointers = LivePointers;
        }
        // Every memory op of a block can leave through its exception exits (address error,
        // bus error, ...): a block at the 2048-instruction scan limit that is mostly loads and
        // stores needs over 4096 of these, and running out threw out of the compile.
        public readonly IntPatchBuffer MemoryExceptionJumpPatches = new IntPatchBuffer(16384);
        public readonly IntPatchBuffer ReturnEpilogueJumpPatches = new IntPatchBuffer(16);
        public readonly IntPatchBuffer ChainLink1ReturnPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer ChainLink2ReturnPatches = new IntPatchBuffer(8);
        public readonly IntPatchBuffer ChainLink3ReturnPatches = new IntPatchBuffer(8);

        private readonly int[] _absoluteRel32Positions = new int[1024];
        private readonly long[] _absoluteRel32Targets = new long[1024];
        private int _absoluteRel32Count;

        public int Position => Code.Count;

        private struct UnwindCode
        {
            public byte CodeOffset;
            public byte UnwindOp;
            public byte OpInfo;
            public ushort Extra;
        }

        private readonly UnwindCode[] _unwindCodes = new UnwindCode[256];
        private int _unwindCodeCount;
        private byte _unwindPrologSize;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddUnwindCode(byte codeOffset, byte unwindOp, byte opInfo, ushort extra)
        {
            if (_unwindCodeCount == _unwindCodes.Length)
                throw new InvalidOperationException("EE JIT fixed unwind-code workspace exhausted.");
            _unwindCodes[_unwindCodeCount++] = new UnwindCode
            {
                CodeOffset = codeOffset,
                UnwindOp = unwindOp,
                OpInfo = opInfo,
                Extra = extra
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset()
        {
            Code.Clear();
            LastRetireStart = LastRetireEnd = -1;
            LastRetireCycles = 0;
            OverflowPatches.Clear();
            OverflowPending.Clear();
            OverflowIndices.Clear();
            EpiloguePatches.Clear();
            NegativeReturnPatches.Clear();
            NativeInvalidationCallPatches.Clear();
            MemoryResolveLoadCallPatches.Clear();
            MemoryResolveStoreCallPatches.Clear();
            SlowMemoryLoadCallPatches.Clear();
            SlowMemoryStoreCallPatches.Clear();
            for (int i = 0; i < SlowMemoryLoadWidthCallPatches.Length; i++)
            {
                SlowMemoryLoadWidthCallPatches[i]?.Clear();
                SlowMemoryStoreWidthCallPatches[i]?.Clear();
            }
            SlowCop1LoadCallPatches.Clear();
            SlowCop1StoreCallPatches.Clear();
            DeferredMemoryPathCount = 0;
            LivePointers = 0;
            PointerDisp = 0;
            _coldPaths.Clear();
            ColdStart = -1;
            _crossRel32Count = 0;
            MemoryExceptionJumpPatches.Clear();
            ReturnEpilogueJumpPatches.Clear();
            ChainLink1ReturnPatches.Clear();
            ChainLink2ReturnPatches.Clear();
            ChainLink3ReturnPatches.Clear();
            _absoluteRel32Count = 0;
            _unwindCodeCount = 0;
            _unwindPrologSize = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IntPatchBuffer GetSlowMemoryWidthCallPatches(bool store, int bits)
        {
            int index = bits + 65;
            if ((uint)index >= 194u)
                throw new ArgumentOutOfRangeException(nameof(bits));

            IntPatchBuffer[] table = store ? SlowMemoryStoreWidthCallPatches : SlowMemoryLoadWidthCallPatches;
            IntPatchBuffer patches = table[index];
            if (patches == null)
                table[index] = patches = new IntPatchBuffer(4);
            return patches;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void RecordUnwindPush(X64Reg reg)
        {
            if (Position > byte.MaxValue) throw new InvalidOperationException("x64 unwind prologue exceeds 255 bytes.");
            AddUnwindCode((byte)Position, 0, (byte)reg, 0); // UWOP_PUSH_NONVOL
            _unwindPrologSize = (byte)Position;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void RecordUnwindStackAllocation(int size)
        {
            if (Position > byte.MaxValue || size <= 0 || (size & 7) != 0) throw new InvalidOperationException("Invalid x64 unwind stack allocation.");
            if (size <= 128)
                AddUnwindCode((byte)Position, 2, (byte)((size - 8) >> 3), 0); // UWOP_ALLOC_SMALL
            else if (size <= 524280)
                AddUnwindCode((byte)Position, 1, 0, checked((ushort)(size >> 3))); // UWOP_ALLOC_LARGE
            else
                throw new InvalidOperationException("x64 unwind stack allocation is too large.");
            _unwindPrologSize = (byte)Position;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void RecordUnwindSaveXmm128(byte xmm, int stackOffset)
        {
            if (Position > byte.MaxValue || xmm < 6 || xmm > 15 || stackOffset < 0 || (stackOffset & 15) != 0)
                throw new InvalidOperationException("Invalid x64 unwind XMM save.");
            AddUnwindCode((byte)Position, 8, xmm, checked((ushort)(stackOffset >> 4))); // UWOP_SAVE_XMM128
            _unwindPrologSize = (byte)Position;
        }


        public int WindowsUnwindInfoSize
        {
            get
            {
                int slotCount = 0;
                for (int i = 0; i < _unwindCodeCount; i++)
                    slotCount += (_unwindCodes[i].UnwindOp == 1 || _unwindCodes[i].UnwindOp == 8) ? 2 : 1;
                return (4 + (slotCount * 2) + 3) & ~3;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CopyWindowsUnwindInfoTo(IntPtr destination)
        {
            byte* data = (byte*)destination;
            int slotCount = 0;
            for (int i = 0; i < _unwindCodeCount; i++)
                slotCount += (_unwindCodes[i].UnwindOp == 1 || _unwindCodes[i].UnwindOp == 8) ? 2 : 1;

            int size = (4 + (slotCount * 2) + 3) & ~3;
            for (int i = 0; i < size; i++)
                data[i] = 0;

            data[0] = 1;
            data[1] = _unwindPrologSize;
            data[2] = checked((byte)slotCount);
            int o = 4;
            for (int i = _unwindCodeCount - 1; i >= 0; i--)
            {
                UnwindCode c = _unwindCodes[i];
                data[o++] = c.CodeOffset;
                data[o++] = (byte)(c.UnwindOp | (c.OpInfo << 4));
                if (c.UnwindOp == 1 || c.UnwindOp == 8)
                {
                    data[o++] = (byte)c.Extra;
                    data[o++] = (byte)(c.Extra >> 8);
                }
            }
        }

        // Compatibility API for the other native-code builders. The EE compiler
        // writes unwind information directly to native executable memory instead.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public byte[] BuildWindowsUnwindInfo()
        {
            byte[] result = new byte[WindowsUnwindInfoSize];
            fixed (byte* destination = result)
                CopyWindowsUnwindInfoTo((IntPtr)destination);
            return result;
        }

        public void U8(byte v) => Code.Add(v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void I32(int v) => Code.AddI32(v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void I64(long v) => Code.AddI64(v);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int ReserveI32()
        {
            int p = Position;
            I32(0);
            return p;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchI32(int pos, int value)
        {
            unchecked
            {
                Code[pos + 0] = (byte)value;
                Code[pos + 1] = (byte)(value >> 8);
                Code[pos + 2] = (byte)(value >> 16);
                Code[pos + 3] = (byte)(value >> 24);
            }
        }

        // A short jump to a label known to lie within 127 bytes. ccOpcode: the near form's
        // second byte (0x80-0x8F).
        public int JccRel8Placeholder(byte ccOpcode)
        {
            U8((byte)(ccOpcode - 0x10));
            U8(0);
            return Position - 1;
        }

        public void PatchRel8(int rel8Pos, int targetPos)
        {
            int distance = targetPos - (rel8Pos + 1);
            if (distance < sbyte.MinValue || distance > sbyte.MaxValue)
                throw new InvalidOperationException($"Short jump out of range ({distance}).");
            Code[rel8Pos] = (byte)distance;
        }

        // The conditional near jump whose placeholder this is, taken on the opposite condition.
        public void InvertJccRel32(int rel32Pos) => Code[rel32Pos - 1] ^= 1;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchRel32(int rel32Pos, int targetPos)
        {
            int next = rel32Pos + 4;
            PatchI32(rel32Pos, targetPos - next);
            if (ColdStart >= 0 && (rel32Pos < ColdStart) != (targetPos < ColdStart))
            {
                if (_crossRel32Count == _crossRel32Positions.Length)
                    Array.Resize(ref _crossRel32Positions, _crossRel32Count * 2);
                _crossRel32Positions[_crossRel32Count++] = rel32Pos;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchEpiloguePatches(int epiloguePos)
        {
            for (int i = 0; i < EpiloguePatches.Count; i++)
                PatchRel32(EpiloguePatches[i], epiloguePos);

            // Multiple metadata exits may exist in one retained-index block.
            // Once pending epilogue jumps are bound to the current exit, do not
            // let a later section exit repatch them to a different path.
            EpiloguePatches.Clear();
        }

        private static byte Low3(X64Reg r) => (byte)((byte)r & 7);
        private static bool High(X64Reg r) => ((byte)r & 8) != 0;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void Rex(bool w, X64Reg reg, X64Reg rm)
        {
            byte rex = 0x40;
            if (w) rex |= 0x08;
            if (High(reg)) rex |= 0x04; // R
            if (High(rm)) rex |= 0x01;  // B
            if (rex != 0x40) U8(rex);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void ModRmRegReg(byte regField, X64Reg rmReg)
        {
            U8((byte)(0xC0 | ((regField & 7) << 3) | Low3(rmReg)));
        }

        // [base+disp] in its shortest form: no displacement when it is 0 (except
        // rbp/r13, whose mod=00 encoding means RIP-relative), one byte when it fits,
        // four otherwise. Displacements are never patched after emission.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void ModRmDisp32(byte regField, X64Reg baseReg, int disp)
        {
            byte b = Low3(baseReg);
            byte reg = (byte)((regField & 7) << 3);
            if (disp == 0 && b != 5)
            {
                U8((byte)(reg | b));
                if (b == 4) U8(0x24); // rsp/r12 base requires SIB
            }
            else if (disp >= -128 && disp <= 127)
            {
                U8((byte)(0x40 | reg | b));
                if (b == 4) U8(0x24);
                U8((byte)disp);
            }
            else
            {
                U8((byte)(0x80 | reg | b));
                if (b == 4) U8(0x24);
                I32(disp);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void ModRmStackDisp8(byte regField, byte disp8)
        {
            U8((byte)(0x40 | ((regField & 7) << 3) | 4));
            U8(0x24);
            U8(disp8);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Push(X64Reg r)
        {
            if (High(r)) U8(0x41);
            U8((byte)(0x50 + Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pop(X64Reg r)
        {
            if (High(r)) U8(0x41);
            U8((byte)(0x58 + Low3(r)));
        }

        public void Ret() => U8(0xC3);

        // CET shadow stack. RDSSPQ r64 (F3 REX.W 0F 1E /1) reads the shadow-stack pointer and
        // INCSSPQ r64 (F3 REX.W 0F AE /5) pops the low byte of r64 entries off it. Where shadow
        // stacks are not enabled both are no-ops: RDSSP leaves its register as it was.
        public void Rdsspq(X64Reg r) { U8(0xF3); U8((byte)(0x48 | ((int)r >> 3))); U8(0x0F); U8(0x1E); U8((byte)(0xC8 | ((int)r & 7))); }
        public void Incsspq(X64Reg r) { U8(0xF3); U8((byte)(0x48 | ((int)r >> 3))); U8(0x0F); U8(0xAE); U8((byte)(0xE8 | ((int)r & 7))); }

        // A frame entered by CALL that can be left from below its own level (native frames
        // discarded by resetting RSP, return addresses dropped) leaves their entries on the
        // shadow stack, and its RET then returns past a mismatched entry: with shadow stacks
        // on, that is a control-protection fault the kernel resolves on every such return.
        // Saves the shadow-stack pointer at entry (0 where they are off); clobbers RAX.
        public void EmitSaveShadowStack(X64Reg baseReg, int disp)
        {
            Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            Rdsspq(X64Reg.RAX);
            MovMem64(baseReg, disp, X64Reg.RAX);
        }

        // Before the frame's RET: pops whatever was left above the entry's shadow-stack
        // pointer, so the RET matches. Clobbers RCX and RDX.
        public void EmitRestoreShadowStack(X64Reg baseReg, int disp)
        {
            Xor32RegReg(X64Reg.RCX, X64Reg.RCX);
            Rdsspq(X64Reg.RCX);
            Test64RegReg(X64Reg.RCX, X64Reg.RCX);
            int off = JzRel32Placeholder();
            Mov64(X64Reg.RDX, baseReg, disp);
            Sub64RegReg(X64Reg.RDX, X64Reg.RCX);
            int balanced = JbeRel32Placeholder();
            Shr64Imm(X64Reg.RDX, 3);
            int loop = Position;
            MovReg32Imm32(X64Reg.RCX, 255);
            Cmp64RegReg(X64Reg.RDX, X64Reg.RCX);
            int full = JaeRel32Placeholder();
            MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            PatchRel32(full, Position);
            Incsspq(X64Reg.RCX);
            Sub64RegReg(X64Reg.RDX, X64Reg.RCX);
            PatchRel32(JnzRel32Placeholder(), loop);
            PatchRel32(off, Position);
            PatchRel32(balanced, Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CallReg(X64Reg target)
        {
            Rex(false, (X64Reg)2, target);
            U8(0xFF);
            U8((byte)(0xD0 | Low3(target)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void JmpReg(X64Reg target)
        {
            Rex(false, (X64Reg)4, target);
            U8(0xFF);
            U8((byte)(0xE0 | Low3(target)));
        }

        public void CallMem(X64Reg baseReg, int disp)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xFF);
            ModRmDisp32(2, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void JmpMem(X64Reg baseReg, int disp)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xFF);
            ModRmDisp32(4, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg64Reg64(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x89);
            U8((byte)(0xC0 | (Low3(src) << 3) | Low3(dst)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovEaxImm32(int value)
        {
            U8(0xB8);
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg64Imm32(X64Reg dst, int value)
        {
            if (value >= 0)
            {
                // mov r32, imm32 zero-extends: same result for a non-negative value.
                if (High(dst)) U8(0x41);
                U8((byte)(0xB8 + Low3(dst)));
                I32(value);
                return;
            }

            // mov r64, imm32 sign-extended
            Rex(true, (X64Reg)0, dst);
            U8(0xC7);
            U8((byte)(0xC0 | Low3(dst)));
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg64Imm64(X64Reg dst, long value)
        {
            byte rex = 0x48;
            if (High(dst)) rex |= 0x01;
            U8(rex);
            U8((byte)(0xB8 + Low3(dst)));
            I64(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x8B);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x8B);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x8D);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        // LEA dst, [index * 2 + disp]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea32Index2(X64Reg dst, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, X64Reg.RAX, false);
            U8(0x8D);
            U8((byte)(0x04 | (Low3(dst) << 3)));
            U8((byte)(0x40 | (Low3(index) << 3) | 5));
            I32(disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x8D);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea64BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8D);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea32BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8D);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea64BaseIndexScale4(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8D);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0, 2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx64FromMem8(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x0F);
            U8(0xBE);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx64FromMem16(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x0F);
            U8(0xBF);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x89);
            ModRmDisp32(Low3(src), baseReg, disp);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov32BaseIndexScale4(X64Reg dst, X64Reg baseReg, X64Reg indexReg)
        {
            // mov dst32, dword ptr [base + index*4]
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x8B);
            U8((byte)(0x04 | (Low3(dst) << 3)));
            U8((byte)(0x80 | (Low3(indexReg) << 3) | Low3(baseReg)));
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64BaseIndexScale8(X64Reg dst, X64Reg baseReg, X64Reg indexReg)
        {
            // mov dst64, qword ptr [base + index*8]
            byte rex = 0x48;
            if (High(dst)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            U8(rex);
            U8(0x8B);
            U8((byte)(0x04 | (Low3(dst) << 3)));
            U8((byte)(0xC0 | (Low3(indexReg) << 3) | Low3(baseReg)));
        }



        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov32BaseIndexScale4Disp32(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int disp)
        {
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x8B);
            U8((byte)(0x84 | (Low3(dst) << 3)));
            U8((byte)(0x80 | (Low3(indexReg) << 3) | Low3(baseReg)));
            I32(disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64BaseIndexScale8Disp32(X64Reg dst, X64Reg baseReg, X64Reg indexReg, int disp)
        {
            byte rex = 0x48;
            if (High(dst)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            U8(rex);
            U8(0x8B);
            U8((byte)(0x84 | (Low3(dst) << 3)));
            U8((byte)(0xC0 | (Low3(indexReg) << 3) | Low3(baseReg)));
            I32(disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndexScale4(X64Reg baseReg, X64Reg indexReg, X64Reg src)
        {
            // mov dword ptr [base + index*4], src
            byte rex = 0x40;
            if (High(src)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x89);
            U8((byte)(0x04 | (Low3(src) << 3)));
            U8((byte)(0x80 | (Low3(indexReg) << 3) | Low3(baseReg)));
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndexScale4Disp32(X64Reg baseReg, X64Reg indexReg, int disp, X64Reg src)
        {
            // mov dword ptr [base + index*4 + disp32], src
            byte rex = 0x40;
            if (High(src)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x89);
            U8((byte)(0x84 | (Low3(src) << 3)));
            U8((byte)(0x80 | (Low3(indexReg) << 3) | Low3(baseReg)));
            I32(disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64BaseIndexScale8Disp32(X64Reg baseReg, X64Reg indexReg, int disp, X64Reg src)
        {
            // mov qword ptr [base + index*8 + disp32], src
            byte rex = 0x48;
            if (High(src)) rex |= 0x04;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            U8(rex);
            U8(0x89);
            U8((byte)(0x84 | (Low3(src) << 3)));
            U8((byte)(0xC0 | (Low3(indexReg) << 3) | Low3(baseReg)));
            I32(disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndexScale4Imm32(X64Reg baseReg, X64Reg indexReg, int value)
        {
            // mov dword ptr [base + index*4], imm32
            byte rex = 0x40;
            if (High(indexReg)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0xC7);
            U8(0x04);
            U8((byte)(0x80 | (Low3(indexReg) << 3) | Low3(baseReg)));
            I32(value);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32Imm32(X64Reg baseReg, int disp, int value)
        {
            // mov dword ptr [baseReg+disp], imm32
            Rex(false, (X64Reg)0, baseReg);
            U8(0xC7);
            ModRmDisp32(0, baseReg, disp);
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem8Imm8(X64Reg baseReg, int disp, byte value)
        {
            // mov byte ptr [baseReg+disp], imm8
            Rex(false, (X64Reg)0, baseReg);
            U8(0xC6);
            ModRmDisp32(0, baseReg, disp);
            U8(value);
        }


        // Locked read-modify-writes, for the few words two threads share: the GIF's
        // PATH1 occupancy and VU0's VPU_STAT, whose low byte the EE owns and whose VU1
        // busy bit VU1 owns. Without the prefix each side's plain load/modify/store can
        // drop the other's update, and a lost VPU_STAT clear leaves a spin loop stuck
        // forever. Only transition points use these, never a per-instruction path.
        // add dword [base+disp], src
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add32MemReg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x01);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void LockAdd32Mem(X64Reg baseReg, int disp, X64Reg src)
        {
            U8(0xF0);
            Rex(false, src, baseReg);
            U8(0x01);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void LockAndMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                U8(0xF0);
                Rex(false, (X64Reg)4, baseReg);
                U8(0x83);
                ModRmDisp32(4, baseReg, disp);
                U8((byte)imm);
                return;
            }

            U8(0xF0);
            Rex(false, (X64Reg)4, baseReg);
            U8(0x81);
            ModRmDisp32(4, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void LockOrMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                U8(0xF0);
                Rex(false, (X64Reg)1, baseReg);
                U8(0x83);
                ModRmDisp32(1, baseReg, disp);
                U8((byte)imm);
                return;
            }

            U8(0xF0);
            Rex(false, (X64Reg)1, baseReg);
            U8(0x81);
            ModRmDisp32(1, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AndMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)4, baseReg);
                U8(0x83);
                ModRmDisp32(4, baseReg, disp);
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)4, baseReg);
            U8(0x81);
            ModRmDisp32(4, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void OrMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)1, baseReg);
                U8(0x83);
                ModRmDisp32(1, baseReg, disp);
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)1, baseReg);
            U8(0x81);
            ModRmDisp32(1, baseReg, disp);
            I32(imm);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(true, src, baseReg);
            U8(0x89);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64Imm32(X64Reg baseReg, int disp, int value)
        {
            // mov qword ptr [baseReg+disp], imm32 (sign-extended by x64)
            Rex(true, (X64Reg)0, baseReg);
            U8(0xC7);
            ModRmDisp32(0, baseReg, disp);
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp32(X64Reg left, X64Reg baseReg, int disp)
        {
            Rex(false, left, baseReg);
            U8(0x3B);
            ModRmDisp32(Low3(left), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JmpToNegativeReturnRel32Placeholder()
        {
            int p = JmpRel32Placeholder();
            NegativeReturnPatches.Add(p);
            return p;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovStackDisp8Reg64(byte disp8, X64Reg src)
        {
            Rex(true, src, X64Reg.RSP);
            U8(0x89);
            ModRmStackDisp8(Low3(src), disp8);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg64StackDisp32(X64Reg dst, int disp)
        {
            Rex(true, dst, X64Reg.RSP);
            U8(0x8B);
            ModRmDisp32(Low3(dst), X64Reg.RSP, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x03);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        // add qword ptr [baseReg+disp], imm8 -- one read-modify-write, no scratch
        // register and no separate load and store.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddMem64Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            Rex(true, (X64Reg)0, baseReg);
            U8(0x83);
            ModRmDisp32(0, baseReg, disp);
            U8((byte)imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)0, baseReg);
                U8(0x83);
                ModRmDisp32(0, baseReg, disp);
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)0, baseReg);
            U8(0x81);
            ModRmDisp32(0, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add32Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)0, dst);
                U8(0x83);
                U8((byte)(0xC0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            if (dst == X64Reg.RAX)
            {
                U8(0x05);
                I32(imm);
                return;
            }

            Rex(false, (X64Reg)0, dst);
            U8(0x81);
            U8((byte)(0xC0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub32Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)5, dst);
                U8(0x83);
                U8((byte)(0xE8 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            if (dst == X64Reg.RAX)
            {
                U8(0x2D);
                I32(imm);
                return;
            }

            Rex(false, (X64Reg)5, dst);
            U8(0x81);
            U8((byte)(0xE8 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // cmp reg8, byte [base + disp] (AL/CL/DL/BL or R8B-R15B only: no REX-only byte regs).
        public void Cmp8RegMem(X64Reg reg, X64Reg baseReg, int disp)
        {
            Rex(false, reg, baseReg);
            U8(0x3A);
            ModRmDisp32(Low3(reg), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x03);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add64Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(true, (X64Reg)0, dst);
                U8(0x83);
                U8((byte)(0xC0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            if (dst == X64Reg.RAX)
            {
                U8(0x48);
                U8(0x05);
                I32(imm);
                return;
            }

            Rex(true, (X64Reg)0, dst);
            U8(0x81);
            U8((byte)(0xC0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And32Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)4, dst);
                U8(0x83);
                U8((byte)(0xE0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            if (dst == X64Reg.RAX)
            {
                U8(0x25);
                I32(imm);
                return;
            }
            Rex(false, (X64Reg)4, dst);
            U8(0x81);
            U8((byte)(0xE0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or32Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)1, dst);
                U8(0x83);
                U8((byte)(0xC8 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)1, dst);
            U8(0x81);
            U8((byte)(0xC8 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor32Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)6, dst);
                U8(0x83);
                U8((byte)(0xF0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)6, dst);
            U8(0x81);
            U8((byte)(0xF0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Test32Imm(X64Reg dst, int imm)
        {
            if (imm >= 0 && imm <= 0x7F)
            {
                // test r8, imm8: for a mask below 0x80 the result's byte and dword have
                // the same ZF, SF (both 0), PF (low byte) and CF/OF (0).
                if (dst == X64Reg.RAX)
                {
                    U8(0xA8);
                    U8((byte)imm);
                    return;
                }
                // SPL/BPL/SIL/DIL and r8b-r15b need a REX prefix to be byte-addressable.
                if (High(dst)) U8(0x41);
                else if (Low3(dst) >= 4) U8(0x40);
                U8(0xF6);
                U8((byte)(0xC0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            if (imm == -1)
            {
                Rex(false, dst, dst);
                U8(0x85);
                ModRmRegReg(Low3(dst), dst);
                return;
            }

            Rex(false, (X64Reg)0, dst);
            U8(0xF7);
            U8((byte)(0xC0 | Low3(dst))); // /0 test r/m32, imm32
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SignExtend32To64(X64Reg r)
        {
            if (r == X64Reg.RAX)
            {
                U8(0x48);
                U8(0x98);
                return;
            }

            Rex(true, r, r);
            U8(0x63);
            U8((byte)(0xC0 | (Low3(r) << 3) | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void LoadAddress(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x8D);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JoRel32Placeholder(int instructionIndex, int pendingCount = 0)
        {
            U8(0x0F);
            U8(0x80);
            int p = ReserveI32();
            OverflowPatches.Add(p);
            OverflowIndices.Add(instructionIndex);
            OverflowPending.Add(pendingCount);
            return p;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JzRel32Placeholder()
        {
            U8(0x0F);
            U8(0x84);
            return ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JnzRel32Placeholder()
        {
            U8(0x0F);
            U8(0x85);
            return ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int CallRel32Placeholder()
        {
            U8(0xE8);
            return ReserveI32();
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void JmpAbsoluteRel32(long target)
        {
            U8(0xE9);
            int rel32 = ReserveI32();

            if (_absoluteRel32Count == _absoluteRel32Positions.Length)
                throw new InvalidOperationException("EE JIT fixed absolute-rel32 workspace exhausted.");

            _absoluteRel32Positions[_absoluteRel32Count] = rel32;
            _absoluteRel32Targets[_absoluteRel32Count] = target;
            _absoluteRel32Count++;
        }

        /// <summary>Points jumps left open at an absolute target. False: too many to record.</summary>
        public bool TryPatchAbsolute(IntPatchBuffer rel32s, long target)
        {
            if (rel32s.Count > _absoluteRel32Positions.Length / 2 - _absoluteRel32Count)
                return false;
            for (int i = 0; i < rel32s.Count; i++)
            {
                _absoluteRel32Positions[_absoluteRel32Count] = rel32s[i];
                _absoluteRel32Targets[_absoluteRel32Count] = target;
                _absoluteRel32Count++;
            }
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CallAbsoluteRel32(long target)
        {
            U8(0xE8);
            int rel32 = ReserveI32();

            if (_absoluteRel32Count == _absoluteRel32Positions.Length)
                throw new InvalidOperationException("EE JIT fixed absolute-rel32 workspace exhausted.");

            _absoluteRel32Positions[_absoluteRel32Count] = rel32;
            _absoluteRel32Targets[_absoluteRel32Count] = target;
            _absoluteRel32Count++;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchAbsoluteRel32(IntPtr codeAddress) => PatchAbsoluteRel32(codeAddress, IntPtr.Zero);

        // cold: where the code from ColdStart on goes (0: right behind the rest).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void PatchAbsoluteRel32(IntPtr codeAddress, IntPtr cold)
        {
            for (int i = 0; i < _absoluteRel32Count; i++)
            {
                int rel32 = _absoluteRel32Positions[i];
                long codeBase = cold != IntPtr.Zero && rel32 >= ColdStart ? cold.ToInt64() - ColdStart : codeAddress.ToInt64();
                long nextInstruction = codeBase + rel32 + 4L;
                long displacement = _absoluteRel32Targets[i] - nextInstruction;
                if (displacement < int.MinValue || displacement > int.MaxValue)
                    throw new InvalidOperationException("Native chain-link target is outside rel32 range.");
                PatchI32(rel32, unchecked((int)displacement));
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JmpRel32Placeholder()
        {
            U8(0xE9);
            return ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JmpToEpilogueRel32Placeholder()
        {
            int p = JmpRel32Placeholder();
            EpiloguePatches.Add(p);
            return p;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JlToNegativeReturnRel32Placeholder()
        {
            int p = JlRel32Placeholder();
            NegativeReturnPatches.Add(p);
            return p;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SubRspImm8(byte imm)
        {
            U8(0x48);
            U8(0x83);
            U8(0xEC);
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddRspImm8(byte imm)
        {
            U8(0x48);
            U8(0x83);
            U8(0xC4);
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SubRspImm32(int imm)
        {
            U8(0x48);
            U8(0x81);
            U8(0xEC);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddRspImm32(int imm)
        {
            U8(0x48);
            U8(0x81);
            U8(0xC4);
            I32(imm);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x2B); // sub r32, r/m32
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x2B); // sub r64, r/m64
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x23); // and r64, r/m64
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x23); // and r32, r/m32
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x0B); // or r32, r/m32
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x33); // xor r32, r/m32
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And64Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(true, (X64Reg)4, dst);
                U8(0x83);
                U8((byte)(0xE0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            Rex(true, (X64Reg)4, dst);
            U8(0x81);
            U8((byte)(0xE0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x0B); // or r64, r/m64
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or64Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(true, (X64Reg)1, dst);
                U8(0x83);
                U8((byte)(0xC8 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            Rex(true, (X64Reg)1, dst);
            U8(0x81);
            U8((byte)(0xC8 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x33); // xor r64, r/m64
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x31);
            ModRmRegReg(Low3(src), dst);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Not32(X64Reg r)
        {
            Rex(false, (X64Reg)2, r);
            U8(0xF7);
            U8((byte)(0xD0 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Bsr32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xBD);
            ModRmRegReg(Low3(dst), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Not64(X64Reg r)
        {
            Rex(true, (X64Reg)2, r);
            U8(0xF7);
            U8((byte)(0xD0 | Low3(r))); // /2
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp64(X64Reg left, X64Reg baseReg, int disp)
        {
            Rex(true, left, baseReg);
            U8(0x3B); // cmp r64, r/m64
            ModRmDisp32(Low3(left), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem64Reg(X64Reg baseReg, int disp, X64Reg right)
        {
            Rex(true, right, baseReg);
            U8(0x39); // cmp r/m64, r64
            ModRmDisp32(Low3(right), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp64Imm(X64Reg left, int imm)
        {
            if (imm == 0)
            {
                Rex(true, left, left);
                U8(0x85);
                ModRmRegReg(Low3(left), left);
                return;
            }

            if (imm >= -128 && imm <= 127)
            {
                Rex(true, (X64Reg)7, left);
                U8(0x83);
                U8((byte)(0xF8 | Low3(left)));
                U8((byte)imm);
                return;
            }

            Rex(true, (X64Reg)7, left);
            U8(0x81);
            U8((byte)(0xF8 | Low3(left)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SetccReg8(byte ccOpcode, X64Reg dst)
        {
            // Any REX prefix selects SPL/BPL/SIL/DIL instead of AH/CH/DH/BH for
            // low-byte register encodings 4..7. R8B..R15B additionally require REX.B.
            byte rex = 0x40;
            if (High(dst)) rex |= 0x01;
            if (High(dst) || Low3(dst) >= 4) U8(rex);
            U8(0x0F);
            U8(ccOpcode);
            U8((byte)(0xC0 | Low3(dst)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SetccMem8(byte ccOpcode, X64Reg baseReg, int disp)
        {
            // setcc byte ptr [base+disp]. This is especially useful for branch latches:
            // it avoids setcc -> movzx -> dword store on the hot path.
            Rex(false, (X64Reg)0, baseReg);
            U8(0x0F);
            U8(ccOpcode);
            ModRmDisp32(0, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromReg8(X64Reg dst, X64Reg src)
        {
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if (High(src)) rex |= 0x01;
            if (High(dst) || High(src) || Low3(src) >= 4) U8(rex);
            U8(0x0F);
            U8(0xB6);
            U8((byte)(0xC0 | (Low3(dst) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmove32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0x44);
            U8((byte)(0xC0 | (Low3(dst) << 3) | Low3(src)));
        }

        public void Cmovg32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x4F, dst, src);
        public void Cmovl32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x4C, dst, src);
        public void Cmovb32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x42, dst, src);
        public void Cmovae32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x43, dst, src);
        public void Cmova32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x47, dst, src);
        public void Cmovg64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x4F, dst, src);
        public void Cmovl64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x4C, dst, src);
        public void Cmove64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x44, dst, src);
        public void Cmovne64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x45, dst, src);
        public void Cmovb64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x42, dst, src);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmovcc32RegReg(byte ccOpcode, X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(ccOpcode);
            U8((byte)(0xC0 | (Low3(dst) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void Cmovcc64RegReg(byte ccOpcode, X64Reg dst, X64Reg src)
        {
            Rex(true, dst, src);
            U8(0x0F);
            U8(ccOpcode);
            U8((byte)(0xC0 | (Low3(dst) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shl32Imm(X64Reg r, byte imm)
        {
            Rex(false, (X64Reg)4, r);
            U8(0xC1);
            U8((byte)(0xE0 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shr32Imm(X64Reg r, byte imm)
        {
            Rex(false, (X64Reg)5, r);
            U8(0xC1);
            U8((byte)(0xE8 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sar32Imm(X64Reg r, byte imm)
        {
            Rex(false, (X64Reg)7, r);
            U8(0xC1);
            U8((byte)(0xF8 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shl64Imm(X64Reg r, byte imm)
        {
            Rex(true, (X64Reg)4, r);
            U8(0xC1);
            U8((byte)(0xE0 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shr64Imm(X64Reg r, byte imm)
        {
            Rex(true, (X64Reg)5, r);
            U8(0xC1);
            U8((byte)(0xE8 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sar64Imm(X64Reg r, byte imm)
        {
            Rex(true, (X64Reg)7, r);
            U8(0xC1);
            U8((byte)(0xF8 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shl32Cl(X64Reg r)
        {
            Rex(false, (X64Reg)4, r);
            U8(0xD3);
            U8((byte)(0xE0 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shr32Cl(X64Reg r)
        {
            Rex(false, (X64Reg)5, r);
            U8(0xD3);
            U8((byte)(0xE8 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sar32Cl(X64Reg r)
        {
            Rex(false, (X64Reg)7, r);
            U8(0xD3);
            U8((byte)(0xF8 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shl64Cl(X64Reg r)
        {
            Rex(true, (X64Reg)4, r);
            U8(0xD3);
            U8((byte)(0xE0 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Shr64Cl(X64Reg r)
        {
            Rex(true, (X64Reg)5, r);
            U8(0xD3);
            U8((byte)(0xE8 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sar64Cl(X64Reg r)
        {
            Rex(true, (X64Reg)7, r);
            U8(0xD3);
            U8((byte)(0xF8 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor64Imm(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(true, (X64Reg)6, dst);
                U8(0x83);
                U8((byte)(0xF0 | Low3(dst)));
                U8((byte)imm);
                return;
            }

            Rex(true, (X64Reg)6, dst);
            U8(0x81);
            U8((byte)(0xF0 | Low3(dst)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Test64RegReg(X64Reg left, X64Reg right)
        {
            Rex(true, right, left);
            U8(0x85);
            ModRmRegReg(Low3(right), left);
        }

        public void Test32RegReg(X64Reg left, X64Reg right)
        {
            Rex(false, right, left);
            U8(0x85);
            ModRmRegReg(Low3(right), left);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg32Reg32(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x89);
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x21);
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x09); // or r/m32, r32
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp32RegReg(X64Reg left, X64Reg right)
        {
            Rex(false, left, right);
            U8(0x3B); // cmp r32, r/m32
            ModRmRegReg(Low3(left), right);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int JccRel32Placeholder(byte ccOpcode)
        {
            U8(0x0F);
            U8(ccOpcode);
            return ReserveI32();
        }

        public int JlRel32Placeholder()  => JccRel32Placeholder(0x8C);
        public int JgeRel32Placeholder() => JccRel32Placeholder(0x8D);
        public int JleRel32Placeholder() => JccRel32Placeholder(0x8E);
        public int JgRel32Placeholder()  => JccRel32Placeholder(0x8F);
        public int JbRel32Placeholder()  => JccRel32Placeholder(0x82);
        public int JaeRel32Placeholder() => JccRel32Placeholder(0x83);
        public int JpRel32Placeholder()  => JccRel32Placeholder(0x8A);
        public int JnpRel32Placeholder() => JccRel32Placeholder(0x8B);
        public int JnsRel32Placeholder() => JccRel32Placeholder(0x89);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsxd64FromMem32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x63); // movsxd r64, r/m32
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsxd32To64(X64Reg dst, X64Reg src)
        {
            Rex(true, dst, src);
            U8(0x63); // movsxd r64, r/m32
            ModRmRegReg(Low3(dst), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, dst, src);
            U8(0x0F);
            U8(0xAF);
            ModRmRegReg(Low3(dst), src);
        }

        // imul dst, src, imm: the copy and the multiply in one instruction.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul64RegRegImm32(X64Reg dst, X64Reg src, int imm)
        {
            Rex(true, dst, src);
            if (imm >= -128 && imm <= 127)
            {
                U8(0x6B);
                ModRmRegReg(Low3(dst), src);
                U8((byte)imm);
                return;
            }
            U8(0x69);
            ModRmRegReg(Low3(dst), src);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul64RegImm32(X64Reg dst, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(true, dst, dst);
                U8(0x6B);
                ModRmRegReg(Low3(dst), dst);
                U8((byte)imm);
                return;
            }

            // imul r64, r/m64, imm32
            Rex(true, dst, dst);
            U8(0x69);
            ModRmRegReg(Low3(dst), dst);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xAF);
            ModRmRegReg(Low3(dst), src);
        }

        // imul dst32, src32, imm: the copy and the multiply in one instruction.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul32RegRegImm32(X64Reg dst, X64Reg src, int imm)
        {
            Rex(false, dst, src);
            if (imm >= -128 && imm <= 127)
            {
                U8(0x6B);
                ModRmRegReg(Low3(dst), src);
                U8((byte)imm);
                return;
            }
            U8(0x69);
            ModRmRegReg(Low3(dst), src);
            I32(imm);
        }

        // movzx dst32, src16
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromReg16(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xB7);
            ModRmRegReg(Low3(dst), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx32FromReg16(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xBF);
            ModRmRegReg(Low3(dst), src);
        }

        // or dword [base + disp], src
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub32MemReg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x29);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        public void Or32MemReg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x09);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x01); // add r/m64, r64
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x09); // or r/m64, r64
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x31); // xor r/m64, r64
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void And64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x21); // and r/m64, r64
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp32Imm(X64Reg left, int imm)
        {
            if (imm == 0)
            {
                // test r,r sets the same ZF/SF/CF/OF as cmp r,0.
                Rex(false, left, left);
                U8(0x85);
                ModRmRegReg(Low3(left), left);
                return;
            }

            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)7, left);
                U8(0x83);
                U8((byte)(0xF8 | Low3(left)));
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)7, left);
            U8(0x81);
            U8((byte)(0xF8 | Low3(left)));
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cdq()
        {
            // sign-extend EAX into EDX:EAX
            U8(0x99);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cqo()
        {
            // sign-extend RAX into RDX:RAX
            U8(0x48);
            U8(0x99);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Div32Reg(X64Reg divisor)
        {
            // div r/m32: EDX:EAX / r32 -> EAX quotient, EDX remainder
            Rex(false, (X64Reg)6, divisor);
            U8(0xF7);
            ModRmRegReg(6, divisor);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Idiv32Reg(X64Reg divisor)
        {
            // idiv r/m32: EDX:EAX / r32 -> EAX quotient, EDX remainder
            Rex(false, (X64Reg)7, divisor);
            U8(0xF7);
            ModRmRegReg(7, divisor);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Idiv64Reg(X64Reg divisor)
        {
            // idiv r/m64: RDX:RAX / r64 -> RAX quotient, RDX remainder
            Rex(true, (X64Reg)7, divisor);
            U8(0xF7);
            ModRmRegReg(7, divisor);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Neg64(X64Reg r)
        {
            U8((byte)(High(r) ? 0x49 : 0x48));
            U8(0xF7);
            U8((byte)(0xD8 | Low3(r)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Neg32(X64Reg r)
        {
            Rex(false, (X64Reg)3, r);
            U8(0xF7);
            U8((byte)(0xD8 | Low3(r))); // /3 neg r/m32
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovReg32Imm32(X64Reg dst, int value)
        {
            if (dst == X64Reg.RAX)
            {
                U8(0xB8);
                I32(value);
                return;
            }

            // mov r32, imm32 (B8+r): one byte shorter than the C7 /0 form.
            if (High(dst)) U8(0x41);
            U8((byte)(0xB8 + Low3(dst)));
            I32(value);
        }

        public int JeRel32Placeholder()  => JccRel32Placeholder(0x84);
        public int JbeRel32Placeholder() => JccRel32Placeholder(0x86);
        public int JaRel32Placeholder()  => JccRel32Placeholder(0x87);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdXmmFromReg32(byte xmm, X64Reg src)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x04; // REX.R for XMM8-XMM15
            if (High(src)) rex |= 0x01;       // REX.B for source GPR
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x6E);
            U8((byte)(0xC0 | ((xmm & 7) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdXmmFromMem32(byte xmm, X64Reg baseReg, int disp)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x04;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x6E);
            ModRmDisp32((byte)(xmm & 7), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdReg32FromXmm(X64Reg dst, byte xmm)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x04; // REX.R for XMM8-XMM15
            if (High(dst)) rex |= 0x01;       // REX.B for destination GPR encoded in r/m
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x7E);
            U8((byte)(0xC0 | ((xmm & 7) << 3) | Low3(dst)));
        }

        public void Ucomiss(byte leftXmm, byte rightXmm) => XmmRegOp(0x00, 0x2E, leftXmm, rightXmm);
        public void Ucomisd(byte leftXmm, byte rightXmm) => XmmRegOp(0x66, 0x2E, leftXmm, rightXmm);
        public void Cvtss2sd(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x5A, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovqXmmFromReg64(byte dstXmm, X64Reg src)
        {
            U8(0x66);
            byte rex = 0x48;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if (High(src)) rex |= 0x01;
            U8(rex);
            U8(0x0F);
            U8(0x6E);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | Low3(src)));
        }

        public void Addss(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x58, dstXmm, srcXmm);
        public void Subss(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x5C, dstXmm, srcXmm);
        public void Mulss(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x59, dstXmm, srcXmm);

        public void AddssMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0xF3, 0x58, dstXmm, baseReg, disp);
        public void SubssMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0xF3, 0x5C, dstXmm, baseReg, disp);
        public void MulssMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0xF3, 0x59, dstXmm, baseReg, disp);

        public void Addps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x58, dstXmm, srcXmm);
        public void Subps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5C, dstXmm, srcXmm);
        public void Mulps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x59, dstXmm, srcXmm);
        public void Maxps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5F, dstXmm, srcXmm);

        // Packed forms taking the second operand straight out of memory. Non-VEX SSE
        // requires that memory to be 16-byte aligned, which the constant block these
        // are used with guarantees. The memory operand folds into the same uop, so a
        // broadcast constant costs nothing to keep out of a register.
        public void MinpsMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x00, 0x5D, dstXmm, baseReg, disp);
        public void MaxpsMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x00, 0x5F, dstXmm, baseReg, disp);
        public void PcmpgtdMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x66, 0x66, dstXmm, baseReg, disp);
        public void MulpsMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x00, 0x59, dstXmm, baseReg, disp);
        public void AddpsMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x00, 0x58, dstXmm, baseReg, disp);
        public void SubpsMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x00, 0x5C, dstXmm, baseReg, disp);
        public void PxorMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x66, 0xEF, dstXmm, baseReg, disp);
        public void PandMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x66, 0xDB, dstXmm, baseReg, disp);
        public void PadddMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x66, 0xFE, dstXmm, baseReg, disp);
        public void Minps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5D, dstXmm, srcXmm);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmpps(byte dstXmm, byte srcXmm, byte imm)
        {
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0xC2);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        public void Divps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5E, dstXmm, srcXmm);
        public void Cvtdq2ps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5B, dstXmm, srcXmm);
        public void Cvttps2dq(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x5B, dstXmm, srcXmm);

        public void Mulsd(byte dstXmm, byte srcXmm) => XmmRegOp(0xF2, 0x59, dstXmm, srcXmm);

        public void Divss(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x5E, dstXmm, srcXmm);

        // stmxcsr / ldmxcsr [baseReg + disp]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Stmxcsr(X64Reg baseReg, int disp) { Rex(false, (X64Reg)0, baseReg); U8(0x0F); U8(0xAE); ModRmDisp32(3, baseReg, disp); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Ldmxcsr(X64Reg baseReg, int disp) { Rex(false, (X64Reg)0, baseReg); U8(0x0F); U8(0xAE); ModRmDisp32(2, baseReg, disp); }

        public void Sqrtss(byte dstXmm, byte srcXmm) => XmmRegOp(0xF3, 0x51, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cvtsi2ssFromReg32(byte dstXmm, X64Reg src)
        {
            U8(0xF3);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04; // REX.R: XMM destination
            if (High(src)) rex |= 0x01;          // REX.B: GPR source
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x2A);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cvttss2siReg32FromXmm(X64Reg dst, byte srcXmm)
        {
            U8(0xF3);
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;           // REX.R: GPR destination
            if ((srcXmm & 8) != 0) rex |= 0x01; // REX.B: XMM source
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x2C);
            U8((byte)(0xC0 | (Low3(dst) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cvttsd2siReg32FromXmm(X64Reg dst, byte srcXmm)
        {
            U8(0xF2);
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x2C);
            U8((byte)(0xC0 | (Low3(dst) << 3) | (srcXmm & 7)));
        }


        // ----------------------------- XMM/SSE2 packed integer helpers
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void XmmMemOp(byte prefix, byte opcode, byte xmm, X64Reg baseReg, int disp)
        {
            if (prefix != 0) U8(prefix);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x04;      // R
            if (High(baseReg)) rex |= 0x01;       // B
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(opcode);
            ModRmDisp32((byte)(xmm & 7), baseReg, disp);
        }

        // ---- VEX (AVX) 128-bit three-operand forms: dst = src1 OP src2 ----
        // map 1 = 0F, 2 = 0F38, 3 = 0F3A; pp 0 = none, 1 = 66, 2 = F3, 3 = F2. A VEX.128 op
        // zeroes the upper YMM half, so it mixes with legacy SSE at no transition cost.
        // Used only when the CPU and OS support AVX (UseAvx); the SSE forms stay the fallback.
        internal static readonly bool UseAvx = System.Runtime.Intrinsics.X86.Avx.IsSupported;
        // VPSLLVD, the only AVX2 form emitted: a shift count per lane.
        internal static readonly bool UseAvx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported;

        internal static readonly bool UseBmi2 = System.Runtime.Intrinsics.X86.Bmi2.IsSupported;

        // SHRX dst32, src32, count32 (VEX.LZ.F2.0F38.W0 F7 /r): the count is the low five bits
        // of its register, and no flag changes.
        public void Shrx32(X64Reg dst, X64Reg src, X64Reg count) => VexRRR(2, 3, 0xF7, (byte)dst, (byte)count, (byte)src);

        // Clears the upper halves of the vector registers. .NET code can call emitted code with
        // them still in use, and until they are cleared every change between SSE and VEX
        // instructions can cost many cycles. Every entry that leads to vector code starts with it.
        public void Vzeroupper()
        {
            if (!UseAvx) return;
            U8(0xC5); U8(0xF8); U8(0x77);
        }

        private void VexPrefix(int map, int pp, byte reg, byte vvvv, bool rmHigh)
        {
            bool r = (reg & 8) != 0;
            if (map == 1 && !rmHigh)
            {
                U8(0xC5);
                U8((byte)((r ? 0 : 0x80) | ((~vvvv & 15) << 3) | pp));
            }
            else
            {
                U8(0xC4);
                U8((byte)((r ? 0 : 0x80) | 0x40 | (rmHigh ? 0 : 0x20) | map));
                U8((byte)(((~vvvv & 15) << 3) | pp));
            }
        }

        private void VexRRR(int map, int pp, byte op, byte dst, byte src1, byte src2)
        {
            VexPrefix(map, pp, dst, src1, (src2 & 8) != 0);
            U8(op);
            U8((byte)(0xC0 | ((dst & 7) << 3) | (src2 & 7)));
        }

        private void VexRRM(int map, int pp, byte op, byte dst, byte src1, X64Reg baseReg, int disp)
        {
            VexPrefix(map, pp, dst, src1, High(baseReg));
            U8(op);
            ModRmDisp32((byte)(dst & 7), baseReg, disp);
        }

        // VMOVDQU ymm, [base + index + disp] and its store (AVX). Followed by Vzeroupper once done.
        public void Vmovdqu256LoadBaseIndexDisp(byte dst, X64Reg baseReg, X64Reg index, int disp) => Vmovdqu256BaseIndex(0x6F, dst, baseReg, index, disp);
        public void Vmovdqu256StoreBaseIndexDisp(X64Reg baseReg, X64Reg index, int disp, byte src) => Vmovdqu256BaseIndex(0x7F, src, baseReg, index, disp);
        private void Vmovdqu256BaseIndex(byte op, byte ymm, X64Reg baseReg, X64Reg index, int disp)
        {
            U8(0xC4);
            U8((byte)(((ymm & 8) != 0 ? 0 : 0x80) | (High(index) ? 0 : 0x40) | (High(baseReg) ? 0 : 0x20) | 1));
            U8(0x7E);                                            // W0, vvvv unused, L1, F3
            U8(op);
            ModRmBaseIndex((byte)(ymm & 7), baseReg, index, disp);
        }

        public void Vpand(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0xDB, dst, src1, src2);
        public void VpandMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 1, 0xDB, dst, src1, b, disp);
        public void Vpandn(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0xDF, dst, src1, src2);
        public void Vpsubd(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0xFA, dst, src1, src2);
        public void VpadddMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 1, 0xFE, dst, src1, b, disp);
        public void Vpmaxsd(byte dst, byte src1, byte src2) => VexRRR(2, 1, 0x3D, dst, src1, src2);
        public void VpmaxsdMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(2, 1, 0x3D, dst, src1, b, disp);
        public void VpcmpgtdMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 1, 0x66, dst, src1, b, disp);
        public void Vcvttps2dq(byte dst, byte src) => VexRRR(1, 2, 0x5B, dst, 0, src);
        public void Vpor(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0xEB, dst, src1, src2);
        public void Vpabsd(byte dst, byte src) => VexRRR(2, 1, 0x1E, dst, 0, src);
        // VPSRLD dst, src, imm8 (VEX.128.66.0F 72 /2 ib: the destination is VEX.vvvv).
        public void Vpsrld(byte dst, byte src, byte imm)
        {
            VexPrefix(1, 1, 2, dst, (src & 8) != 0);
            U8(0x72);
            U8((byte)(0xC0 | (2 << 3) | (src & 7)));
            U8(imm);
        }
        // VPSLLVD dst, src, count (AVX2): a count of 32 or more gives zero.
        public void Vpsllvd(byte dst, byte src, byte count) => VexRRR(2, 1, 0x47, dst, src, count);
        public void VmovdquLoad(byte dst, X64Reg b, int disp) => MovdquLoad(dst, b, disp);
        // VPSRAD dst, src, imm8 (VEX.128.66.0F 72 /4 ib: the destination is VEX.vvvv).
        public void Vpsrad(byte dst, byte src, byte imm)
        {
            VexPrefix(1, 1, 4, dst, (src & 8) != 0);
            U8(0x72);
            U8((byte)(0xC0 | (4 << 3) | (src & 7)));
            U8(imm);
        }

        // The two-operand form where it is the same operation: no longer, often a byte shorter.
        private void ArithPs(byte op, byte dst, byte src1, byte src2)
        {
            if (dst == src1) XmmRegOp(0x00, op, dst, src2);
            else VexRRR(1, 0, op, dst, src1, src2);
        }
        public void Vaddps(byte dst, byte src1, byte src2) => ArithPs(0x58, dst, src1, src2);
        public void Vmulps(byte dst, byte src1, byte src2) => ArithPs(0x59, dst, src1, src2);
        public void Vsubps(byte dst, byte src1, byte src2) => ArithPs(0x5C, dst, src1, src2);
        public void Vpcmpgtd(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0x66, dst, src1, src2);
        public void Vpxor(byte dst, byte src1, byte src2) => VexRRR(1, 1, 0xEF, dst, src1, src2);
        public void VpminsdMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(2, 1, 0x39, dst, src1, b, disp);
        public void VpminudMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(2, 1, 0x3B, dst, src1, b, disp);
        public void VpacksswbMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 1, 0x63, dst, src1, b, disp);
        // blendvps dst, src: src's lanes where XMM0's sign bits are set (SSE4.1).
        public void Blendvps(byte dst, byte src) => XmmReg38Op(0x14, dst, src);
        public void Orps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x56, dstXmm, srcXmm);
        public void VmulpsMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 0, 0x59, dst, src1, b, disp);
        public void VbroadcastssMem(byte dst, X64Reg b, int disp) => VexRRM(2, 1, 0x18, dst, 0, b, disp);
        // VBLENDPS dst, src1, [b + disp], imm: the memory's lane i where imm bit i is set.
        public void VblendpsMem(byte dst, byte src1, X64Reg b, int disp, byte imm)
        {
            VexRRM(3, 1, 0x0C, dst, src1, b, disp);
            U8(imm);
        }
        public void Vpminsd(byte dst, byte src1, byte src2) => VexRRR(2, 1, 0x39, dst, src1, src2);
        // VBLENDPS dst, src1, src2, imm: src2's lane i where imm bit i is set.
        public void Vblendps(byte dst, byte src1, byte src2, byte imm)
        {
            VexRRR(3, 1, 0x0C, dst, src1, src2);
            U8(imm);
        }
        // The upper lanes of dst come from src1.
        public void VsqrtssMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 2, 0x51, dst, src1, b, disp);
        public void VdivssMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 2, 0x5E, dst, src1, b, disp);
        // VMOVD [b + disp], src.
        public void VmovdStore(X64Reg b, int disp, byte src) => VexRRM(1, 1, 0x7E, src, 0, b, disp);
        // VCMPEQPS dst, src1, [b + disp].
        public void VcmpeqpsMem(byte dst, byte src1, X64Reg b, int disp)
        {
            VexRRM(1, 0, 0xC2, dst, src1, b, disp);
            U8(0);
        }
        // VPCMPEQD dst, src1, [b + disp].
        public void VpcmpeqdMem(byte dst, byte src1, X64Reg b, int disp) => VexRRM(1, 1, 0x76, dst, src1, b, disp);
        // VBLENDVPS dst, whenClear, whenSet, mask: per lane by the mask's sign bit.
        public void Vblendvps(byte dst, byte whenClear, byte whenSet, byte mask)
        {
            VexRRR(3, 1, 0x4A, dst, whenClear, whenSet);
            U8((byte)(mask << 4));
        }

        // The keep mask of the FMAC adder alignment (see VU1_JITx86.AlignAddends). Per lane
        // the addend with the smaller exponent shifts by d = |e_a - e_b| and keeps
        // ~(d > 23 << 23) & cvttps2dq(-2^d) (d is a multiple of 1 << 23; all ones for d = 0);
        // the other keeps everything. mask = that keep mask, sign = e_a - e_b (negative where
        // a is the smaller). With AVX2 the same mask is all ones shifted left by d, or zero from
        // d = 24 up: a shift is one cycle, the conversion four, and adds chain through this.
        // Constants at constBase: +eOff 0x7F800000, +shiftOff AlignShiftConstant,
        // +c23Off 23 << 23 (each four lanes).
        internal static readonly int AlignShiftConstant = UseAvx2 ? 24 << 23 : unchecked((int)0xBF800000u);

        // shiftXmm: a register holding the constant at shiftOff (AVX2; 0xFF none).
        private void AlignMaskAvx(byte a, byte b, byte t1, byte mask, byte sign, X64Reg constBase,
            int eOff, int shiftOff, int c23Off, byte shiftXmm = 0xFF)
        {
            VpandMem(t1, a, constBase, eOff);
            VpandMem(mask, b, constBase, eOff);
            Vpsubd(sign, t1, mask);
            Vpabsd(mask, sign);
            if (UseAvx2)
            {
                if (shiftXmm == 0xFF)
                    VmovdquLoad(t1, constBase, shiftOff);
                Vpcmpgtd(t1, shiftXmm == 0xFF ? t1 : shiftXmm, mask);
                Vpsrld(mask, mask, 23);
                Vpsllvd(mask, t1, mask);
                return;
            }
            VpcmpgtdMem(t1, mask, constBase, c23Off);
            VpadddMem(mask, mask, constBase, shiftOff);
            Vcvttps2dq(mask, mask);
            Vpandn(mask, t1, mask);
        }

        // dst = a + b through the aligned adder. Addition commutes, so the pair is sorted by
        // exponent and only the smaller addend masked. a and b are left alone (dst may be either, or t1).
        public void AddAlignedAvx(byte dst, byte a, byte b, byte t1, byte t2, byte t3, X64Reg constBase,
            int eOff, int shiftOff, int c23Off, byte shiftXmm = 0xFF)
        {
            AlignMaskAvx(a, b, t1, t2, t3, constBase, eOff, shiftOff, c23Off, shiftXmm);
            Vblendvps(t1, b, a, t3);     // the smaller
            Vpand(t1, t1, t2);
            Vblendvps(t2, a, b, t3);     // the larger
            Vaddps(dst, t2, t1);
        }

        // dst = a - b through the aligned adder; a and b are left alone (dst may be either, or t1).
        public void SubAlignedAvx(byte dst, byte a, byte b, byte t1, byte t2, byte t3, X64Reg constBase,
            int eOff, int shiftOff, int c23Off, byte shiftXmm = 0xFF)
        {
            AlignMaskAvx(a, b, t1, t2, t3, constBase, eOff, shiftOff, c23Off, shiftXmm);
            Vpand(t1, a, t2);
            Vblendvps(t1, a, t1, t3);
            Vpand(t2, b, t2);
            Vblendvps(t2, t2, b, t3);
            Vsubps(dst, t1, t2);
        }

        // The alignment alone, for callers that add afterwards: both addends in place, one
        // mask for both, no register copies.
        public void AlignAddendsAvx(byte a, byte b, byte t1, byte t2, byte t3, X64Reg constBase,
            int eOff, int shiftOff, int zeroOff, int c23Off)
        {
            AlignMaskAvx(a, b, t1, t2, t3, constBase, eOff, shiftOff, c23Off);
            VpcmpgtdMem(t1, t3, constBase, zeroOff);  // e_a > e_b: a keeps everything
            Vpsrad(t3, t3, 31);                       // e_a < e_b: b keeps everything
            Vpor(t1, t1, t2);
            Vpand(a, a, t1);
            Vpor(t3, t3, t2);
            Vpand(b, b, t3);
        }


        // PREFETCHW [base + disp]: the line into this core's cache for writing. A hint: no
        // architectural effect and no fault. Windows 10/11 x64 requires it of the CPU.
        public void PrefetchW(X64Reg baseReg, int disp)
        {
            if (High(baseReg)) U8(0x41);
            U8(0x0F); U8(0x0D);
            ModRmDisp32(1, baseReg, disp);
        }

        // PREFETCHT0 [base + disp]: the same for reading.
        public void PrefetchT0(X64Reg baseReg, int disp)
        {
            if (High(baseReg)) U8(0x41);
            U8(0x0F); U8(0x18);
            ModRmDisp32(1, baseReg, disp);
        }

        // PSHUFB xmm, [base + disp] (SSSE3).
        public void PshufbMem(byte xmm, X64Reg baseReg, int disp) => XmmMem38Op(0x00, xmm, baseReg, disp);
        public void Pshufb(byte dstXmm, byte srcXmm) => XmmReg38Op(0x00, dstXmm, srcXmm);

        // 66 [REX] 0F 38 op /r with a memory operand (SSE4.1 integer forms).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void XmmMem38Op(byte opcode, byte xmm, X64Reg baseReg, int disp)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x04;      // R
            if (High(baseReg)) rex |= 0x01;       // B
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x38);
            U8(opcode);
            ModRmDisp32((byte)(xmm & 7), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void XmmReg38Op(byte opcode, byte dstXmm, byte srcXmm)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x38);
            U8(opcode);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        // pminsd xmm, m128 / pminud xmm, m128 (SSE4.1).
        public void PminsdMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x39, dstXmm, baseReg, disp);
        public void PminudMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x3B, dstXmm, baseReg, disp);
        public void PmaxsdMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x3D, dstXmm, baseReg, disp);
        public void Pminsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x39, dstXmm, srcXmm);
        public void Pmaxsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x3D, dstXmm, srcXmm);
        public void PtestMem(byte xmm, X64Reg baseReg, int disp) => XmmMem38Op(0x17, xmm, baseReg, disp);
        public void Pminud(byte dstXmm, byte srcXmm) => XmmReg38Op(0x3B, dstXmm, srcXmm);
        public void Pabsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x1E, dstXmm, srcXmm);
        public void Pmovzxbd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x31, dstXmm, srcXmm);
        public void Pmovsxbd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x21, dstXmm, srcXmm);
        public void Pmovsxwd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x23, dstXmm, srcXmm);
        public void Pmovzxwd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x33, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void XmmRegOp(byte prefix, byte opcode, byte dstXmm, byte srcXmm)
        {
            if (prefix != 0) U8(prefix);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;   // R
            if ((srcXmm & 8) != 0) rex |= 0x01;   // B
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(opcode);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquLoad(byte dstXmm, X64Reg baseReg, int disp)
        {
            XmmMemOp(0x00, 0x10, dstXmm, baseReg, disp);
        }

        // The same 128 bits under any move: MOVUPS and MOVAPS have no prefix byte.
        public void MovdquReg(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x28, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStore(X64Reg baseReg, int disp, byte srcXmm)
        {
            XmmMemOp(0x00, 0x11, srcXmm, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // SHUFPS dst, src, imm: lanes 0-1 from dst, 2-3 from src (a pure bit move).
        public void Shufps(byte dstXmm, byte srcXmm, byte imm)
        {
            XmmRegOp(0x00, 0xC6, dstXmm, srcXmm);
            U8(imm);
        }

        public void Pshufd(byte dstXmm, byte srcXmm, byte imm)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x70);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        // pslldq xmm, imm8 (SSE2): shift packed bytes left, zero filling low bytes.
        // Used by the VU FMAC pipeline to age four 32-bit stages entirely in-register.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pslldq(byte xmm, byte bytes)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x73);
            U8((byte)(0xF8 | (xmm & 7))); // /7, register form
            U8(bytes);
        }

        public void Psrldq(byte xmm, byte bytes)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x73);
            U8((byte)(0xD8 | (xmm & 7))); // /3, register form
            U8(bytes);
        }

        // pinsrd xmm, r32, lane (SSE4.1).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pinsrd(byte dstXmm, X64Reg src, byte lane)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if (High(src)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x3A);
            U8(0x22);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | Low3(src)));
            U8(lane);
        }

        // pinsrq xmm, r64, lane (SSE4.1).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pinsrq(byte dstXmm, X64Reg src, byte lane)
        {
            U8(0x66);
            byte rex = 0x48;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if (High(src)) rex |= 0x01;
            U8(rex);
            U8(0x0F);
            U8(0x3A);
            U8(0x22);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | Low3(src)));
            U8(lane);
        }

        // pextrd r32, xmm, lane (SSE4.1).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pextrd(X64Reg dst, byte srcXmm, byte lane)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((srcXmm & 8) != 0) rex |= 0x04;
            if (High(dst)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x3A);
            U8(0x16);
            U8((byte)(0xC0 | ((srcXmm & 7) << 3) | Low3(dst)));
            U8(lane);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PextrdMem(X64Reg baseReg, int disp, byte srcXmm, byte lane)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((srcXmm & 8) != 0) rex |= 0x04;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F); U8(0x3A); U8(0x16);
            ModRmDisp32((byte)(srcXmm & 7), baseReg, disp);
            U8(lane);
        }

        // The chosen lanes (bit 0 = x) of an XMM to [base + index + disp], the others untouched.
        // No load: reading a qword just after one of its lanes was stored stalls the read.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void StoreLanesBaseIndex(X64Reg baseReg, X64Reg index, int disp, byte srcXmm, int lanes)
        {
            if ((lanes & 3) == 3) StoreHalfOrLane(0, 0x13, 0, baseReg, index, disp, srcXmm);
            else if ((lanes & 1) != 0) StoreHalfOrLane(0xF3, 0x11, 0, baseReg, index, disp, srcXmm);
            else if ((lanes & 2) != 0) StoreHalfOrLane(0x66, 0x17, 1, baseReg, index, disp + 4, srcXmm);
            if ((lanes & 12) == 12) StoreHalfOrLane(0, 0x17, 0, baseReg, index, disp + 8, srcXmm);
            else if ((lanes & 4) != 0) StoreHalfOrLane(0x66, 0x17, 2, baseReg, index, disp + 8, srcXmm);
            else if ((lanes & 8) != 0) StoreHalfOrLane(0x66, 0x17, 3, baseReg, index, disp + 12, srcXmm);
        }

        // MOVLPS, MOVHPS, MOVSS or (lane != 0) EXTRACTPS to memory. RSP as the index: none.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void StoreHalfOrLane(byte prefix, byte opcode, byte lane, X64Reg baseReg, X64Reg index, int disp, byte srcXmm)
        {
            if (prefix != 0) U8(prefix);
            RexBaseIndex(false, (X64Reg)(srcXmm & 15), index, baseReg, false);
            U8(0x0F);
            if (lane != 0) U8(0x3A);
            U8(opcode);
            if (index == X64Reg.RSP) ModRmDisp32((byte)(srcXmm & 7), baseReg, disp);
            else ModRmBaseIndex((byte)(srcXmm & 7), baseReg, index, disp);
            if (lane != 0) U8(lane);
        }

        // insertps dst, src, imm (SSE4.1): imm[7:6] source lane, [5:4] destination lane,
        // [3:0] lanes of dst zeroed.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Insertps(byte dstXmm, byte srcXmm, byte imm)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x3A);
            U8(0x21);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        // blendps dst, src, imm (SSE4.1): lane i of dst takes src's lane i where imm bit i is set.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Blendps(byte dstXmm, byte srcXmm, byte imm)
        {
            if (UseAvx && ((dstXmm | srcXmm) & 8) != 0)
            {
                VexRRR(3, 1, 0x0C, dstXmm, dstXmm, srcXmm);
                U8(imm);
                return;
            }
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x3A);
            U8(0x0C);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pshuflw(byte dstXmm, byte srcXmm, byte imm)
        {
            U8(0xF2);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F); U8(0x70);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pshufhw(byte dstXmm, byte srcXmm, byte imm)
        {
            U8(0xF3);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F); U8(0x70);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movmskps(X64Reg dst, byte srcXmm)
        {
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(0x50);
            U8((byte)(0xC0 | (Low3(dst) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Pmovmskb(X64Reg dst, byte srcXmm)
        {
            U8(0x66);
            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;
            if ((srcXmm & 8) != 0) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F); U8(0xD7);
            U8((byte)(0xC0 | (Low3(dst) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromBytePtrR10PlusIndex(X64Reg dst, X64Reg index)
        {
            byte rex = 0x41; // REX.B for R10 base
            if (High(dst)) rex |= 0x04;
            if (High(index)) rex |= 0x02;
            U8(rex);
            U8(0x0F);
            U8(0xB6);
            U8((byte)(0x04 | (Low3(dst) << 3))); // mod=00, r/m=SIB
            U8((byte)((Low3(index) << 3) | 0x02)); // scale=1, index, base=R10
        }

        public void Paddb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xFC, dstXmm, srcXmm);
        public void Paddw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xFD, dstXmm, srcXmm);
        public void Paddd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xFE, dstXmm, srcXmm);

        public void Psubb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xF8, dstXmm, srcXmm);
        public void Psubw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xF9, dstXmm, srcXmm);
        public void Psubd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xFA, dstXmm, srcXmm);

        public void Paddsb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEC, dstXmm, srcXmm);
        public void Paddsw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xED, dstXmm, srcXmm);
        public void Paddusb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xDC, dstXmm, srcXmm);
        public void Paddusw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xDD, dstXmm, srcXmm);

        public void Psubsb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xE8, dstXmm, srcXmm);
        public void Psubsw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xE9, dstXmm, srcXmm);
        public void Psubusb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xD8, dstXmm, srcXmm);
        public void Psubusw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xD9, dstXmm, srcXmm);

        public void Pmaxsw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEE, dstXmm, srcXmm);
        public void Pminsw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEA, dstXmm, srcXmm);

        public void Pcmpeqb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x74, dstXmm, srcXmm);
        public void Pcmpeqw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x75, dstXmm, srcXmm);
        public void Pcmpeqd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x76, dstXmm, srcXmm);

        public void Pcmpgtb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x64, dstXmm, srcXmm);
        public void Pcmpgtw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x65, dstXmm, srcXmm);
        public void Pcmpgtd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x66, dstXmm, srcXmm);

        public void PandXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xDB, dstXmm, srcXmm);
        public void PandnXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xDF, dstXmm, srcXmm);
        public void PorXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEB, dstXmm, srcXmm);
        public void PxorXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEF, dstXmm, srcXmm);

        public void MovqLoad(byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0xF3, 0x7E, dstXmm, baseReg, disp);
        public void MovqStore(X64Reg baseReg, int disp, byte srcXmm) => XmmMemOp(0x66, 0xD6, srcXmm, baseReg, disp);

        public void Pmullw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xD5, dstXmm, srcXmm);
        public void Pmulhw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xE5, dstXmm, srcXmm);
        public void Pmaddwd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xF5, dstXmm, srcXmm);
        public void Packssdw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x6B, dstXmm, srcXmm);
        public void Packsswb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x63, dstXmm, srcXmm);
        public void Packuswb(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x67, dstXmm, srcXmm);
        public void Punpcklbw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x60, dstXmm, srcXmm);
        public void Punpckhbw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x68, dstXmm, srcXmm);
        public void Punpcklwd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x61, dstXmm, srcXmm);
        public void Punpckhwd(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x69, dstXmm, srcXmm);
        public void Punpckldq(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x62, dstXmm, srcXmm);
        public void Punpckhdq(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x6A, dstXmm, srcXmm);
        public void Punpcklqdq(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x6C, dstXmm, srcXmm);
        public void Punpckhqdq(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0x6D, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void XmmShiftImm(byte opcode, byte subOpcode, byte xmm, byte imm)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((xmm & 8) != 0) rex |= 0x01; // B, xmm encoded in r/m
            if (rex != 0x40) U8(rex);
            U8(0x0F);
            U8(opcode);
            U8((byte)(0xC0 | ((subOpcode & 7) << 3) | (xmm & 7)));
            U8(imm);
        }

        public void PsllwImm(byte xmm, byte imm) => XmmShiftImm(0x71, 6, xmm, imm);
        public void PslldImm(byte xmm, byte imm) => XmmShiftImm(0x72, 6, xmm, imm);
        public void PsrlwImm(byte xmm, byte imm) => XmmShiftImm(0x71, 2, xmm, imm);
        public void PsrldImm(byte xmm, byte imm) => XmmShiftImm(0x72, 2, xmm, imm);
        public void PsrawImm(byte xmm, byte imm) => XmmShiftImm(0x71, 4, xmm, imm);
        public void PsradImm(byte xmm, byte imm) => XmmShiftImm(0x72, 4, xmm, imm);


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx32FromMem16(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x0F);
            U8(0xBF);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromMem8(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x0F);
            U8(0xB6);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            if (imm >= -128 && imm <= 127)
            {
                Rex(false, (X64Reg)7, baseReg);
                U8(0x83);
                ModRmDisp32(7, baseReg, disp);
                U8((byte)imm);
                return;
            }

            Rex(false, (X64Reg)7, baseReg);
            U8(0x81);
            ModRmDisp32(7, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem32Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            // cmp dword ptr [baseReg+disp], imm8 (sign-extended).  One fused
            // load-compare uop; no scratch register is consumed.
            Rex(false, (X64Reg)7, baseReg);
            U8(0x83);
            ModRmDisp32(7, baseReg, disp);
            U8((byte)imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem64Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            // cmp qword ptr [baseReg+disp], imm8 (sign-extended).
            Rex(true, (X64Reg)7, baseReg);
            U8(0x83);
            ModRmDisp32(7, baseReg, disp);
            U8((byte)imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem16Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            // cmp word ptr [baseReg+disp], imm8 (sign-extended). The operand-size prefix
            // precedes REX.
            U8(0x66);
            Rex(false, (X64Reg)7, baseReg);
            U8(0x83);
            ModRmDisp32(7, baseReg, disp);
            U8((byte)imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem8Imm8(X64Reg baseReg, int disp, byte imm)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0x80);
            ModRmDisp32(7, baseReg, disp);
            U8(imm);
        }

        // ---- [base+index(+disp)] forms. A guest access addresses its backing as
        // mem32 + offset in the access itself, so the offset is never added into the base
        // first (one instruction less, and no flags written between the ramType test and
        // the store's uncached exit). RSP as the index means none: [base + PointerDisp], an
        // access through a memory run's pointer (MemoryRuns).
        public int PointerDisp;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void RexBaseIndex(bool w, X64Reg reg, X64Reg index, X64Reg baseReg, bool byteReg)
        {
            byte rex = 0x40;
            if (w) rex |= 0x08;
            if (High(reg)) rex |= 0x04;
            if (High(index)) rex |= 0x02;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40 || (byteReg && Low3(reg) >= 4)) U8(rex);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void ModRmBaseIndex(byte regField, X64Reg baseReg, X64Reg index, int disp, byte scale = 0)
        {
            byte reg = (byte)((regField & 7) << 3);
            byte sib = (byte)((scale << 6) | (Low3(index) << 3) | Low3(baseReg));
            if (index == X64Reg.RSP)
                disp = PointerDisp;
            if (disp == 0 && Low3(baseReg) != 5)
            {
                U8((byte)(0x04 | reg));
                U8(sib);
            }
            else if (disp >= -128 && disp <= 127)
            {
                U8((byte)(0x44 | reg));
                U8(sib);
                U8((byte)disp);
            }
            else
            {
                U8((byte)(0x84 | reg));
                U8(sib);
                I32(disp);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov32BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8B);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8B);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsxd64FromMem32BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x63);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx64FromMem8BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xBE);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromMem8BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xB6);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        // movzx r32, word ptr [base + index * 2 + disp32]
        public void Movzx32FromMem16BaseIndexScale2Disp32(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            U8((byte)(0x40 | (High(dst) ? 4 : 0) | (High(index) ? 2 : 0) | (High(baseReg) ? 1 : 0)));
            U8(0x0F);
            U8(0xB7);
            U8((byte)(0x84 | (Low3(dst) << 3)));
            U8((byte)(0x40 | (Low3(index) << 3) | Low3(baseReg)));
            Code.AddI32(disp);
        }

        // movsx r32, word ptr [base + index * 2 + disp32]
        public void Movsx32FromMem16BaseIndexScale2Disp32(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            U8((byte)(0x40 | (High(dst) ? 4 : 0) | (High(index) ? 2 : 0) | (High(baseReg) ? 1 : 0)));
            U8(0x0F);
            U8(0xBF);
            U8((byte)(0x84 | (Low3(dst) << 3)));
            U8((byte)(0x40 | (Low3(index) << 3) | Low3(baseReg)));
            Code.AddI32(disp);
        }

        // mov word ptr [base + index * 2 + disp32], r16
        public void MovMem16BaseIndexScale2Disp32(X64Reg baseReg, X64Reg index, int disp, X64Reg src)
        {
            U8(0x66);
            U8((byte)(0x40 | (High(src) ? 4 : 0) | (High(index) ? 2 : 0) | (High(baseReg) ? 1 : 0)));
            U8(0x89);
            U8((byte)(0x84 | (Low3(src) << 3)));
            U8((byte)(0x40 | (Low3(index) << 3) | Low3(baseReg)));
            Code.AddI32(disp);
        }

        // pextrw word ptr [base + index * 2 + disp32], xmm, lane (SSE4.1)
        public void PextrwMemBaseIndexScale2Disp32(X64Reg baseReg, X64Reg index, int disp, byte srcXmm, byte lane)
        {
            U8(0x66);
            U8((byte)(0x40 | ((srcXmm & 8) != 0 ? 4 : 0) | (High(index) ? 2 : 0) | (High(baseReg) ? 1 : 0)));
            U8(0x0F); U8(0x3A); U8(0x15);
            U8((byte)(0x84 | ((srcXmm & 7) << 3)));
            U8((byte)(0x40 | (Low3(index) << 3) | Low3(baseReg)));
            Code.AddI32(disp);
            U8(lane);
        }

        public void MovdStore(X64Reg baseReg, int disp, byte srcXmm) => XmmMemOp(0x66, 0x7E, srcXmm, baseReg, disp);

        // pinsrw xmm, word ptr [base + disp32], lane
        public void PinsrwMem(byte dstXmm, X64Reg baseReg, int disp, byte lane)
        {
            U8(0x66);
            byte rex = 0x40;
            if ((dstXmm & 8) != 0) rex |= 0x04;
            if (High(baseReg)) rex |= 0x01;
            if (rex != 0x40) U8(rex);
            U8(0x0F); U8(0xC4);
            ModRmDisp32((byte)(dstXmm & 7), baseReg, disp);
            U8(lane);
        }

        public void Rol32Imm(X64Reg r, byte imm)
        {
            Rex(false, (X64Reg)0, r);
            U8(0xC1);
            ModRmRegReg(0, r);
            U8(imm);
        }

        // movzx r32, byte ptr [base + index + disp]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromMem8BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xB6);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx64FromMem16BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xBF);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromMem16BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xB7);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquLoadBaseIndex(byte dstXmm, X64Reg baseReg, X64Reg index, byte scale = 0)
        {
            RexBaseIndex(false, (X64Reg)(dstXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x10);
            ModRmBaseIndex((byte)(dstXmm & 7), baseReg, index, 0, scale);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStoreBaseIndex(X64Reg baseReg, X64Reg index, byte srcXmm, byte scale = 0)
        {
            RexBaseIndex(false, (X64Reg)(srcXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x11);
            ModRmBaseIndex((byte)(srcXmm & 7), baseReg, index, 0, scale);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem8FromReg8BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, true);
            U8(0x88);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem16FromReg16BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            U8(0x66);
            RexBaseIndex(false, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        // [base + index + disp] forms: the address add folded into the access.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8B);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp64BaseIndexScaleDisp(X64Reg left, X64Reg baseReg, X64Reg index, byte scale, int disp)
        {
            RexBaseIndex(true, left, index, baseReg, false);
            U8(0x3B);
            ModRmBaseIndex(Low3(left), baseReg, index, disp, scale);
        }

        // scale: 0..3 for x1/x2/x4/x8.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp32BaseIndexScaleDisp(X64Reg left, X64Reg baseReg, X64Reg index, byte scale, int disp)
        {
            RexBaseIndex(false, left, index, baseReg, false);
            U8(0x3B);
            ModRmBaseIndex(Low3(left), baseReg, index, disp, scale);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov64BaseIndexScaleDisp(X64Reg dst, X64Reg baseReg, X64Reg index, byte scale, int disp)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8B);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp, scale);
        }

        public void Mov32BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8B);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx32FromMem16BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xBF);
            ModRmBaseIndex(Low3(dst), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndexDisp(X64Reg baseReg, X64Reg index, int disp, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquLoadBaseIndexDisp(byte dstXmm, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, (X64Reg)(dstXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x10);
            ModRmBaseIndex((byte)(dstXmm & 7), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStoreBaseIndexDisp(X64Reg baseReg, X64Reg index, int disp, byte srcXmm)
        {
            RexBaseIndex(false, (X64Reg)(srcXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x11);
            ModRmBaseIndex((byte)(srcXmm & 7), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(true, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem8Imm8BaseIndex(X64Reg baseReg, X64Reg index, byte value)
        {
            RexBaseIndex(false, (X64Reg)0, index, baseReg, false);
            U8(0xC6);
            ModRmBaseIndex(0, baseReg, index, 0);
            U8(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32Imm32BaseIndex(X64Reg baseReg, X64Reg index, int value)
        {
            RexBaseIndex(false, (X64Reg)0, index, baseReg, false);
            U8(0xC7);
            ModRmBaseIndex(0, baseReg, index, 0);
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64Imm32BaseIndex(X64Reg baseReg, X64Reg index, int value)
        {
            RexBaseIndex(true, (X64Reg)0, index, baseReg, false);
            U8(0xC7);
            ModRmBaseIndex(0, baseReg, index, 0);
            I32(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void TestMem8Imm8BaseIndex(X64Reg baseReg, X64Reg index, int disp, byte value)
        {
            RexBaseIndex(false, (X64Reg)0, index, baseReg, false);
            U8(0xF6);
            ModRmBaseIndex(0, baseReg, index, disp);
            U8(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void TestMem32Imm32(X64Reg baseReg, int disp, int value)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xF7);
            ModRmDisp32(0, baseReg, disp);
            I32(value);
        }

        // left == [base + index + disp], 64 bits.
        public void Cmp64BaseIndexDisp(X64Reg left, X64Reg baseReg, X64Reg index, int disp) =>
            Cmp64BaseIndexScaleDisp(left, baseReg, index, 0, disp);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void TestMem8Imm8(X64Reg baseReg, int disp, byte value)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xF6);
            ModRmDisp32(0, baseReg, disp);
            U8(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromMem16(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x0F);
            U8(0xB7);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem8FromReg8(X64Reg baseReg, int disp, X64Reg src)
        {
            byte rex = 0x40;
            if (High(src)) rex |= 0x04;      // source is ModRM.reg
            if (High(baseReg)) rex |= 0x01; // base is ModRM.r/m
            if (High(src) || High(baseReg) || Low3(src) >= 4) U8(rex);
            U8(0x88);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        // add word ptr [base+disp], imm (imm8 form when it fits).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add16MemImm(X64Reg baseReg, int disp, int imm)
        {
            U8(0x66);
            Rex(false, X64Reg.RAX, baseReg);
            if (imm >= -128 && imm <= 127)
            {
                U8(0x83);
                ModRmDisp32(0, baseReg, disp);
                U8((byte)imm);
            }
            else
            {
                U8(0x81);
                ModRmDisp32(0, baseReg, disp);
                U8((byte)imm);
                U8((byte)(imm >> 8));
            }
        }

        // mov word [base + disp], imm16
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem16Imm16(X64Reg baseReg, int disp, int imm)
        {
            U8(0x66);
            Rex(false, X64Reg.RAX, baseReg);
            U8(0xC7);
            ModRmDisp32(0, baseReg, disp);
            U8((byte)imm);
            U8((byte)(imm >> 8));
        }

        // 16-bit ALU on memory: op word [base + disp], src16. opcode is the r/m,reg form
        // (0x01 add, 0x09 or, 0x21 and, 0x29 sub).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Alu16MemReg(byte opcode, X64Reg baseReg, int disp, X64Reg src)
        {
            U8(0x66);
            Rex(false, src, baseReg);
            U8(opcode);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        // 16-bit ALU from memory: op dst16, word [base + disp]. opcode is the reg,r/m form
        // (0x03 add, 0x0B or, 0x23 and, 0x2B sub).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Alu16RegMem(byte opcode, X64Reg dst, X64Reg baseReg, int disp)
        {
            U8(0x66);
            Rex(false, dst, baseReg);
            U8(opcode);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem16FromReg16(X64Reg baseReg, int disp, X64Reg src)
        {
            U8(0x66);
            Rex(false, src, baseReg);
            U8(0x89);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cmp64RegReg(X64Reg left, X64Reg right)
        {
            Rex(true, left, right);
            U8(0x3B);
            ModRmRegReg(Low3(left), right);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x29);
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, src, dst);
            U8(0x01); // add r/m32, r32
            ModRmRegReg(Low3(src), dst);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sub64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x29);
            ModRmRegReg(Low3(src), dst);
        }

    }
}
}
