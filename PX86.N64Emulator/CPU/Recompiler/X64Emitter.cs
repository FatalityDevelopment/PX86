using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
    public sealed unsafe class X64Emitter
    {
        public sealed class CodeBuffer
        {
            private byte[] _buffer;
            private int _count;

            public CodeBuffer(int capacity)
            {
                _buffer = new byte[capacity > 0 ? capacity : 256];
            }

            public int Count => _count;
            // Owned by the reusable emitter. Read only until the next Reset().
            public byte[] Buffer => _buffer;
            public void Clear() => _count = 0;

            public byte this[int index]
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _buffer[index];
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                set => _buffer[index] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(byte value)
            {
                if (_count >= _buffer.Length)
                    throw new InvalidOperationException("VR4300 JIT x86 emission exceeded fixed workspace capacity.");
                _buffer[_count++] = value;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void WriteI32(int value)
            {
                Ensure(4);
                unchecked
                {
                    _buffer[_count + 0] = (byte)value;
                    _buffer[_count + 1] = (byte)(value >> 8);
                    _buffer[_count + 2] = (byte)(value >> 16);
                    _buffer[_count + 3] = (byte)(value >> 24);
                }
                _count += 4;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void WriteI64(long value)
            {
                Ensure(8);
                unchecked
                {
                    _buffer[_count + 0] = (byte)value;
                    _buffer[_count + 1] = (byte)(value >> 8);
                    _buffer[_count + 2] = (byte)(value >> 16);
                    _buffer[_count + 3] = (byte)(value >> 24);
                    _buffer[_count + 4] = (byte)(value >> 32);
                    _buffer[_count + 5] = (byte)(value >> 40);
                    _buffer[_count + 6] = (byte)(value >> 48);
                    _buffer[_count + 7] = (byte)(value >> 56);
                }
                _count += 8;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void Ensure(int bytes)
            {
                if (bytes > _buffer.Length - _count)
                    throw new InvalidOperationException("VR4300 JIT x86 emission exceeded fixed workspace capacity.");
            }
        }

        // 4 MiB fixed scratch buffer, allocated once per thread-owned emitter.
        // Runtime maximum seen in IOP allocation logs is 12 KiB.
        // Never resize; fail before writing outside the buffer.
        public readonly CodeBuffer Code = new CodeBuffer(4 * 1024 * 1024);
        // Compiler-only branch offsets. Fixed backing arrays prevent List<T>.Add
        // from reallocating in the middle of emitted-code patching.
        public sealed class FixedPatchList
        {
            private readonly int[] _items;
            public int Count { get; private set; }
            public int this[int index] => _items[index];
            public FixedPatchList(int capacity) => _items = new int[capacity];
            public void Clear() => Count = 0;
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public void Add(int position)
            {
                if (Count == _items.Length)
                    throw new InvalidOperationException("VR4300 JIT branch patch workspace exhausted.");
                _items[Count++] = position;
            }
        }

        public readonly FixedPatchList OverflowPatches = new FixedPatchList(4096);
        public readonly FixedPatchList EpiloguePatches = new FixedPatchList(4096);
        public readonly FixedPatchList NegativeReturnPatches = new FixedPatchList(4096);
        public readonly FixedPatchList NativeInvalidationCallPatches = new FixedPatchList(4096);
        public readonly FixedPatchList SpecialMemoryCallPatches = new FixedPatchList(4096);
        public readonly Dictionary<int, FixedPatchList> SpecialMemoryCallPatchesByKey = new Dictionary<int, FixedPatchList>(32);
        private readonly Stack<FixedPatchList> _freeSpecialMemoryPatches = new Stack<FixedPatchList>(32);

        public X64Emitter()
        {
            // The 12/24 distinct IOP MMIO width/direction keys share 32 preallocated
            // fixed lists, without creating lists when a new key is encountered.
            for (int i = 0; i < 32; i++)
                _freeSpecialMemoryPatches.Push(new FixedPatchList(1024));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public FixedPatchList GetSpecialMemoryPatches(int key)
        {
            if (!SpecialMemoryCallPatchesByKey.TryGetValue(key, out FixedPatchList patches))
            {
                if (_freeSpecialMemoryPatches.Count == 0)
                    throw new InvalidOperationException("VR4300 JIT special-memory patch keys exhausted.");
                patches = _freeSpecialMemoryPatches.Pop();
                SpecialMemoryCallPatchesByKey.Add(key, patches);
            }
            return patches;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ReleaseSpecialMemoryPatches()
        {
            foreach (FixedPatchList patches in SpecialMemoryCallPatchesByKey.Values)
            {
                patches.Clear();
                _freeSpecialMemoryPatches.Push(patches);
            }
            SpecialMemoryCallPatchesByKey.Clear();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Reset()
        {
            Code.Clear();
            OverflowPatches.Clear();
            EpiloguePatches.Clear();
            NegativeReturnPatches.Clear();
            NativeInvalidationCallPatches.Clear();
            SpecialMemoryCallPatches.Clear();
            ReleaseSpecialMemoryPatches();
            DeferredMemoryPathCount = 0;
            DeferredMemoryPlan = null;
            _unwindCodes.Clear();
            _unwindPrologSize = 0;
        }

        // Memory-op paths that run rarely -- a base register's first resolve, a HW
        // access, an address or bus error, a store over compiled code -- are generated
        // with their op's values and placed at the end of the block, so the common path
        // runs straight through instead of jumping over them.
        // Kind 1 = resolve + seed, 2 = HW access, 4 = address error, 5 = invalidation
        // call, 6 = unmapped page (bus error), 9 = bad register-jump target, 10 = register
        // jump into ROM0. Kinds 4 and 6 leave through the block's exception exit and never
        // come back. Entry1 is a second jump into the same path
        // (0 = unused; no rel32 placeholder can sit at position 0).
        public struct DeferredMemoryPath
        {
            public byte Kind;
            public bool Store;
            public bool DelaySlot;
            public int Entry;
            public int Entry1;
            public int Resume;
            public int Reg;
            public int Bits;
            public int FaultIndex;
            public int ExceptionCode;
            // The guest instruction a slow memory path redoes: op index, base, offset, rt.
            public int Op;
            public int Base;
            public int Imm;
        }

        // Sized for the largest block: a check per instruction, two slow paths per memory
        // access, delay slots emitted on both edges.
        public readonly DeferredMemoryPath[] DeferredMemoryPaths = new DeferredMemoryPath[8192];
        public int DeferredMemoryPathCount;
        // The block's register plan, for emitting the deferred paths with the footers.
        public X64RegPlan DeferredMemoryPlan;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddDeferredMemoryPath(in DeferredMemoryPath path)
        {
            if (DeferredMemoryPathCount == DeferredMemoryPaths.Length)
                throw new InvalidOperationException("VR4300 JIT deferred path workspace exhausted.");
            DeferredMemoryPaths[DeferredMemoryPathCount++] = path;
        }

        // ---- [base+index] forms: the guest access addresses its backing as
        // mem32 + offset in the access itself. The index register is never RSP.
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
        public void Lea64BaseIndexScale4(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8D);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0, 2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mov32BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8B);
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
        public void Movzx32FromMem8BaseIndexSib(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x0F);
            U8(0xB6);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movsx32FromMem16BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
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
        public void MovMem8FromReg8BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, true);
            U8(0x88);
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
        public void MovMem16FromReg16BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            U8(0x66);
            RexBaseIndex(false, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem32BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        // cmp dword ptr [baseReg+disp], imm8 (sign-extended): a GPR compared in place.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem32Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0x83);
            ModRmDisp32(7, baseReg, disp);
            U8((byte)imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem8Imm8(X64Reg baseReg, int disp, byte value)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0x80);
            ModRmDisp32(7, baseReg, disp);
            U8(value);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem8Imm8BaseIndex(X64Reg baseReg, X64Reg index, byte value)
        {
            RexBaseIndex(false, (X64Reg)7, index, baseReg, false);
            U8(0x80);
            ModRmBaseIndex(7, baseReg, index, 0);
            U8(value);
        }

        public int Position => Code.Count;

        private readonly List<(byte CodeOffset, byte UnwindOp, byte OpInfo, ushort Extra)> _unwindCodes = new List<(byte, byte, byte, ushort)>(256);
        private byte _unwindPrologSize;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void RecordUnwindPush(X64Reg reg)
        {
            if (Position > byte.MaxValue)
                throw new InvalidOperationException("IOP x64 unwind prologue exceeds 255 bytes.");
            if (_unwindCodes.Count == _unwindCodes.Capacity)
                throw new InvalidOperationException("VR4300 JIT unwind code workspace exhausted.");
            _unwindCodes.Add(((byte)Position, 0, (byte)reg, 0));
            _unwindPrologSize = (byte)Position;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void RecordUnwindStackAllocation(int size)
        {
            if (Position > byte.MaxValue || size <= 0 || (size & 7) != 0)
                throw new InvalidOperationException("Invalid IOP x64 unwind stack allocation.");

            if (_unwindCodes.Count == _unwindCodes.Capacity)
                throw new InvalidOperationException("VR4300 JIT unwind code workspace exhausted.");
            if (size <= 128)
                _unwindCodes.Add(((byte)Position, 2, (byte)((size - 8) >> 3), 0));
            else if (size <= 524280)
                _unwindCodes.Add(((byte)Position, 1, 0, checked((ushort)(size >> 3))));
            else
                throw new InvalidOperationException("IOP x64 unwind stack allocation is too large.");

            _unwindPrologSize = (byte)Position;
        }

        // Windows x64 nonvolatile SIMD saves use UWOP_SAVE_XMM128 (8).
        // The stack slot is relative to the established RSP and encoded in
        // units of 16 bytes in the unwind record.
        public void RecordUnwindSaveXmm(byte register, int offset)
        {
            if (Position > byte.MaxValue || register < 6 || register > 15 ||
                (offset & 15) != 0 || offset < 0 || offset > 1048560)
                throw new InvalidOperationException("Invalid x64 nonvolatile XMM save.");
            _unwindCodes.Add(((byte)Position, 8, register, checked((ushort)(offset >> 4))));
            _unwindPrologSize = (byte)Position;
        }

        private readonly byte[] _unwindBuffer = new byte[1024];

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public byte[] GetWindowsUnwindBuffer(out int size)
        {
            _unwindCodes.Sort((a, b) => b.CodeOffset.CompareTo(a.CodeOffset));
            int slotCount = 0;
            for (int i = 0; i < _unwindCodes.Count; i++)
                slotCount += _unwindCodes[i].UnwindOp is 1 or 8 ? 2 : 1;

            size = (4 + (slotCount * 2) + 3) & ~3;
            if (_unwindBuffer.Length < size)
                throw new InvalidOperationException("VR4300 JIT Windows unwind workspace exhausted.");
            byte[] data = _unwindBuffer;
            data[0] = 1;
            data[1] = _unwindPrologSize;
            data[2] = checked((byte)slotCount);
            data[3] = 0;
            int o = 4;
            for (int i = 0; i < _unwindCodes.Count; i++)
            {
                var c = _unwindCodes[i];
                data[o++] = c.CodeOffset;
                data[o++] = (byte)(c.UnwindOp | (c.OpInfo << 4));
                if (c.UnwindOp is 1 or 8)
                {
                    data[o++] = (byte)c.Extra;
                    data[o++] = (byte)(c.Extra >> 8);
                }
            }
            return data;
        }

        public void U8(byte v) => Code.Add(v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void I32(int v) => Code.WriteI32(v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void I64(long v) => Code.WriteI64(v);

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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchRel32(int rel32Pos, int targetPos)
        {
            int next = rel32Pos + 4;
            PatchI32(rel32Pos, targetPos - next);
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
            // FF /4: JMP r/m64. REX.B selects R8-R15.
            Rex(false, (X64Reg)4, target);
            U8(0xFF);
            U8((byte)(0xE0 | Low3(target)));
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
            // mov qword ptr [baseReg+disp], sign-extended imm32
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
        public void MovStackDisp32Reg32(int disp, X64Reg src)
        {
            Rex(false, src, X64Reg.RSP);
            U8(0x89);
            ModRmDisp32(Low3(src), X64Reg.RSP, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Add32(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(false, dst, baseReg);
            U8(0x03);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddMem32Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            Rex(false, (X64Reg)0, baseReg);
            U8(0x83);
            ModRmDisp32(0, baseReg, disp);
            U8(unchecked((byte)imm));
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
        public void AddMem32Reg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x01);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SubMem32Reg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x29);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AndMem32Reg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x21);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void OrMem32Reg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x09);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void XorMem32Reg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x31);
            ModRmDisp32(Low3(src), baseReg, disp);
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

            Rex(false, (X64Reg)4, dst);
            U8(0x81);
            U8((byte)(0xE0 | Low3(dst)));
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
        public void XorMem32Imm32(X64Reg baseReg, int disp, int imm)
        {
            Rex(false, (X64Reg)6, baseReg);
            U8(0x81);
            ModRmDisp32(6, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Test32RegReg(X64Reg left, X64Reg right)
        {
            Rex(false, right, left);
            U8(0x85);
            ModRmRegReg(Low3(right), left);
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
        public void TestMem32Imm(X64Reg baseReg, int disp, int imm)
        {
            // test dword ptr [baseReg+disp], imm32
            Rex(false, (X64Reg)0, baseReg);
            U8(0xF7);
            ModRmDisp32(0, baseReg, disp);
            I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CmpMem32Imm(X64Reg baseReg, int disp, int imm)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0x81);
            ModRmDisp32(7, baseReg, disp);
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
        public int JoRel32Placeholder()
        {
            U8(0x0F);
            U8(0x80);
            int p = ReserveI32();
            OverflowPatches.Add(p);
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
        public int JmpRel32Placeholder()
        {
            U8(0xE9);
            return ReserveI32();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public int CallRel32Placeholder()
        {
            U8(0xE8);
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
            U8(0x48); U8(0x81); U8(0xEC); I32(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void AddRspImm32(int imm)
        {
            U8(0x48); U8(0x81); U8(0xC4); I32(imm);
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
            // A REX prefix is mandatory for SPL/BPL/SIL/DIL; without it the
            // encodings 4..7 select AH/CH/DH/BH instead. R8B-R15B need REX.B.
            byte rex = 0x40;
            if (High(dst)) rex |= 0x01;
            if (High(dst) || Low3(dst) >= 4) U8(rex);
            U8(0x0F);
            U8(ccOpcode);
            U8((byte)(0xC0 | Low3(dst)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromReg8(X64Reg dst, X64Reg src)
        {
            // Any REX prefix disables AH/CH/DH/BH and selects SPL/BPL/SIL/DIL.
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
        public void ShlMem32Imm(X64Reg baseReg, int disp, byte imm)
        {
            Rex(false, (X64Reg)4, baseReg);
            U8(0xC1);
            ModRmDisp32(4, baseReg, disp);
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ShrMem32Imm(X64Reg baseReg, int disp, byte imm)
        {
            Rex(false, (X64Reg)5, baseReg);
            U8(0xC1);
            ModRmDisp32(5, baseReg, disp);
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SarMem32Imm(X64Reg baseReg, int disp, byte imm)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0xC1);
            ModRmDisp32(7, baseReg, disp);
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ShlMem32Cl(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)4, baseReg);
            U8(0xD3);
            ModRmDisp32(4, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void ShrMem32Cl(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)5, baseReg);
            U8(0xD3);
            ModRmDisp32(5, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SarMem32Cl(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)7, baseReg);
            U8(0xD3);
            ModRmDisp32(7, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void NotMem32(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)2, baseReg);
            U8(0xF7);
            ModRmDisp32(2, baseReg, disp);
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

        public int JnoRel32Placeholder() => JccRel32Placeholder(0x81);
        public int JlRel32Placeholder()  => JccRel32Placeholder(0x8C);
        public int JgeRel32Placeholder() => JccRel32Placeholder(0x8D);
        public int JleRel32Placeholder() => JccRel32Placeholder(0x8E);
        public int JgRel32Placeholder()  => JccRel32Placeholder(0x8F);
        public int JbRel32Placeholder()  => JccRel32Placeholder(0x82);
        public int JaeRel32Placeholder() => JccRel32Placeholder(0x83);
        public int JpRel32Placeholder()  => JccRel32Placeholder(0x8A);
        public int JnpRel32Placeholder() => JccRel32Placeholder(0x8B);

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

            Rex(true, dst, dst);
            U8(0x69); // imul r64, r/m64, imm32
            ModRmRegReg(Low3(dst), dst);
            I32(imm);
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
        public void Mul32Reg(X64Reg src)
        {
            // mul r/m32: EDX:EAX = EAX * r32
            Rex(false, (X64Reg)4, src);
            U8(0xF7);
            ModRmRegReg(4, src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mul32(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)4, baseReg);
            U8(0xF7);
            ModRmDisp32(4, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul32(X64Reg baseReg, int disp)
        {
            Rex(false, (X64Reg)5, baseReg);
            U8(0xF7);
            ModRmDisp32(5, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Imul32Reg(X64Reg src)
        {
            // imul r/m32: EDX:EAX = EAX * r32
            Rex(false, (X64Reg)5, src);
            U8(0xF7);
            ModRmRegReg(5, src);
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdXmmFromReg32(byte xmm, X64Reg src)
        {
            U8(0x66);
            if (High(src)) U8(0x41); // REX.B for source GPR
            U8(0x0F);
            U8(0x6E);
            U8((byte)(0xC0 | ((xmm & 7) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdReg32FromXmm(X64Reg dst, byte xmm)
        {
            U8(0x66);
            if (High(dst)) U8(0x41); // REX.B for destination GPR encoded in r/m
            U8(0x0F);
            U8(0x7E);
            U8((byte)(0xC0 | ((xmm & 7) << 3) | Low3(dst)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Ucomiss(byte leftXmm, byte rightXmm)
        {
            U8(0x0F);
            U8(0x2E);
            U8((byte)(0xC0 | ((leftXmm & 7) << 3) | (rightXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Addss(byte dstXmm, byte srcXmm)
        {
            U8(0xF3);
            U8(0x0F);
            U8(0x58);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Subss(byte dstXmm, byte srcXmm)
        {
            U8(0xF3);
            U8(0x0F);
            U8(0x5C);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Mulss(byte dstXmm, byte srcXmm)
        {
            U8(0xF3);
            U8(0x0F);
            U8(0x59);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Divss(byte dstXmm, byte srcXmm)
        {
            U8(0xF3);
            U8(0x0F);
            U8(0x5E);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Sqrtss(byte dstXmm, byte srcXmm)
        {
            U8(0xF3);
            U8(0x0F);
            U8(0x51);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | (srcXmm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cvtsi2ssFromReg32(byte dstXmm, X64Reg src)
        {
            U8(0xF3);
            if (High(src)) U8(0x41); // REX.B for source GPR
            U8(0x0F);
            U8(0x2A);
            U8((byte)(0xC0 | ((dstXmm & 7) << 3) | Low3(src)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Cvttss2siReg32FromXmm(X64Reg dst, byte srcXmm)
        {
            U8(0xF3);
            if (High(dst)) U8(0x44); // REX.R for destination GPR encoded in reg field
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
            XmmMemOp(0xF3, 0x6F, dstXmm, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStore(X64Reg baseReg, int disp, byte srcXmm)
        {
            // F3 0F 7F /r : store xmm in r/m128. reg field = src xmm.
            XmmMemOp(0xF3, 0x7F, srcXmm, baseReg, disp);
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
        public void PorXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEB, dstXmm, srcXmm);
        public void PxorXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xEF, dstXmm, srcXmm);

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
        public void Movzx32FromMem8BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg indexReg)
        {
            // movzx r32, byte ptr [base + index].  The invalidation gate uses
            // R10 + R9, so fold the address add into the load itself.
            if (Low3(indexReg) == 4)
                throw new InvalidOperationException("RSP/R12 cannot be used as an x64 SIB index.");

            byte rex = 0x40;
            if (High(dst)) rex |= 0x04;   // R
            if (High(indexReg)) rex |= 0x02; // X
            if (High(baseReg)) rex |= 0x01;  // B
            if (rex != 0x40) U8(rex);

            U8(0x0F);
            U8(0xB6);

            byte b = Low3(baseReg);
            byte mod = b == 5 ? (byte)0x40 : (byte)0x00;
            U8((byte)(mod | (Low3(dst) << 3) | 4));
            U8((byte)((Low3(indexReg) << 3) | b));
            if (b == 5) U8(0);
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
            // Byte sources 4..7 require a REX prefix to mean SPL/BPL/SIL/DIL.
            byte rex = 0x40;
            if (High(src)) rex |= 0x04;
            if (High(baseReg)) rex |= 0x01;
            if (High(src) || High(baseReg) || Low3(src) >= 4) U8(rex);
            U8(0x88);
            ModRmDisp32(Low3(src), baseReg, disp);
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

        // ---- 64-bit and SSE forms (from the EE emitter) ----
        // ---- Scalar SSE for the VR4300 FPU: [prefix] [REX] 0F op ModRM. reg/rm are XMM
        // or GPR numbers as the instruction defines them. ----
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SseRegReg(byte prefix, bool w, byte op, byte reg, byte rm)
        {
            if (prefix != 0) U8(prefix);
            Rex(w, (X64Reg)reg, (X64Reg)rm);
            U8(0x0F);
            U8(op);
            U8((byte)(0xC0 | ((reg & 7) << 3) | (rm & 7)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void SseRegMem(byte prefix, bool w, byte op, byte reg, X64Reg baseReg, int disp)
        {
            if (prefix != 0) U8(prefix);
            Rex(w, (X64Reg)reg, baseReg);
            U8(0x0F);
            U8(op);
            ModRmDisp32(reg, baseReg, disp);
        }

        // roundsd xmm, xmm, imm8 (SSE4.1): 66 0F 3A 0B /r ib.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Roundsd(byte dst, byte src, byte mode)
        {
            U8(0x66);
            Rex(false, (X64Reg)dst, (X64Reg)src);
            U8(0x0F); U8(0x3A); U8(0x0B);
            U8((byte)(0xC0 | ((dst & 7) << 3) | (src & 7)));
            U8(mode);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Rol64Imm(X64Reg r, byte imm)
        {
            Rex(true, (X64Reg)0, r);
            U8(0xC1);
            U8((byte)(0xC0 | Low3(r)));
            U8(imm);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void JmpMem(X64Reg baseReg, int disp)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xFF);
            ModRmDisp32(4, baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea64(X64Reg dst, X64Reg baseReg, int disp)
        {
            Rex(true, dst, baseReg);
            U8(0x8D);
            ModRmDisp32(Low3(dst), baseReg, disp);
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
        public void AddMem64Imm8(X64Reg baseReg, int disp, sbyte imm)
        {
            Rex(true, (X64Reg)0, baseReg);
            U8(0x83);
            ModRmDisp32(0, baseReg, disp);
            U8((byte)imm);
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

        public void Cmovg32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x4F, dst, src);

        public void Cmovl32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x4C, dst, src);

        public void Cmovb32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x42, dst, src);

        public void Cmovae32RegReg(X64Reg dst, X64Reg src) => Cmovcc32RegReg(0x43, dst, src);

        public void Cmovg64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x4F, dst, src);

        public void Cmovl64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x4C, dst, src);

        public void Cmove64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x44, dst, src);

        public void Cmovne64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x45, dst, src);

        public void Cmovb64RegReg(X64Reg dst, X64Reg src) => Cmovcc64RegReg(0x42, dst, src);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private void Cmovcc32RegReg(byte ccOpcode, X64Reg dst, X64Reg src)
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

        public int JnsRel32Placeholder() => JccRel32Placeholder(0x89);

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
        public void Imul32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xAF);
            ModRmRegReg(Low3(dst), src);
        }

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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Movzx32FromReg16(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xB7);
            ModRmRegReg(Low3(dst), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Or32MemReg(X64Reg baseReg, int disp, X64Reg src)
        {
            Rex(false, src, baseReg);
            U8(0x09);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Xor64RegReg(X64Reg dst, X64Reg src)
        {
            Rex(true, src, dst);
            U8(0x31); // xor r/m64, r64
            ModRmRegReg(Low3(src), dst);
        }

        public void Div64Reg(X64Reg divisor)
        {
            // div r/m64: RDX:RAX / r64 -> RAX quotient, RDX remainder
            Rex(true, (X64Reg)6, divisor);
            U8(0xF7);
            ModRmRegReg(6, divisor);
        }

        public void Mul64Reg(X64Reg source)
        {
            // mul r/m64: RDX:RAX = RAX * r64, unsigned
            Rex(true, (X64Reg)4, source);
            U8(0xF7);
            ModRmRegReg(4, source);
        }

        public void Imul64Reg(X64Reg source)
        {
            // imul r/m64: RDX:RAX = RAX * r64, signed
            Rex(true, (X64Reg)5, source);
            U8(0xF7);
            ModRmRegReg(5, source);
        }

        public int JaRel32Placeholder()  => JccRel32Placeholder(0x87);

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

        public void Addps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x58, dstXmm, srcXmm);

        public void Subps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5C, dstXmm, srcXmm);

        public void Mulps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x59, dstXmm, srcXmm);

        public void Maxps(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x5F, dstXmm, srcXmm);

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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Stmxcsr(X64Reg baseReg, int disp) { Rex(false, (X64Reg)0, baseReg); U8(0x0F); U8(0xAE); ModRmDisp32(3, baseReg, disp); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Ldmxcsr(X64Reg baseReg, int disp) { Rex(false, (X64Reg)0, baseReg); U8(0x0F); U8(0xAE); ModRmDisp32(2, baseReg, disp); }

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

        public void PminsdMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x39, dstXmm, baseReg, disp);

        public void PminudMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x3B, dstXmm, baseReg, disp);

        public void PmaxsdMem(byte dstXmm, X64Reg baseReg, int disp) => XmmMem38Op(0x3D, dstXmm, baseReg, disp);

        public void Pminsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x39, dstXmm, srcXmm);

        public void Pmaxsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x3D, dstXmm, srcXmm);

        public void PtestMem(byte xmm, X64Reg baseReg, int disp) => XmmMem38Op(0x17, xmm, baseReg, disp);

        public void Pminud(byte dstXmm, byte srcXmm) => XmmReg38Op(0x3B, dstXmm, srcXmm);

        public void Pabsd(byte dstXmm, byte srcXmm) => XmmReg38Op(0x1E, dstXmm, srcXmm);

        public void MovdquReg(byte dstXmm, byte srcXmm) => XmmRegOp(0x00, 0x28, dstXmm, srcXmm);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Blendps(byte dstXmm, byte srcXmm, byte imm)
        {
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
        public void Pshufb(byte dstXmm, byte srcXmm) => XmmReg38Op(0x00, dstXmm, srcXmm);
        public void Psignw(byte dstXmm, byte srcXmm) => XmmReg38Op(0x09, dstXmm, srcXmm);
        public void Packusdw(byte dstXmm, byte srcXmm) => XmmReg38Op(0x2B, dstXmm, srcXmm);
        public void Pmulhuw(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xE4, dstXmm, srcXmm);
        // A 66 0F <opcode> packed-integer op with a memory source (pcmpeqw 75, pcmpgtw 65,
        // paddw FD, psubw F9, pand DB, pandn DF, por EB, pxor EF).
        public void Sse66Mem(byte opcode, byte dstXmm, X64Reg baseReg, int disp) => XmmMemOp(0x66, opcode, dstXmm, baseReg, disp);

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

        public void PandnXmm(byte dstXmm, byte srcXmm) => XmmRegOp(0x66, 0xDF, dstXmm, srcXmm);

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
        public void MovdquLoadBaseIndex(byte dstXmm, X64Reg baseReg, X64Reg index)
        {
            U8(0xF3);
            RexBaseIndex(false, (X64Reg)(dstXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x6F);
            ModRmBaseIndex((byte)(dstXmm & 7), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStoreBaseIndex(X64Reg baseReg, X64Reg index, byte srcXmm)
        {
            U8(0xF3);
            RexBaseIndex(false, (X64Reg)(srcXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x7F);
            ModRmBaseIndex((byte)(srcXmm & 7), baseReg, index, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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
            U8(0xF3);
            RexBaseIndex(false, (X64Reg)(dstXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x6F);
            ModRmBaseIndex((byte)(dstXmm & 7), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovdquStoreBaseIndexDisp(X64Reg baseReg, X64Reg index, int disp, byte srcXmm)
        {
            U8(0xF3);
            RexBaseIndex(false, (X64Reg)(srcXmm & 15), index, baseReg, false);
            U8(0x0F);
            U8(0x7F);
            ModRmBaseIndex((byte)(srcXmm & 7), baseReg, index, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void MovMem64BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(true, src, index, baseReg, false);
            U8(0x89);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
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
        public void TestMem8Imm8(X64Reg baseReg, int disp, byte value)
        {
            if (High(baseReg)) U8(0x41);
            U8(0xF6);
            ModRmDisp32(0, baseReg, disp);
            U8(value);
        }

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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Alu16MemReg(byte opcode, X64Reg baseReg, int disp, X64Reg src)
        {
            U8(0x66);
            Rex(false, src, baseReg);
            U8(opcode);
            ModRmDisp32(Low3(src), baseReg, disp);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Alu16RegMem(byte opcode, X64Reg dst, X64Reg baseReg, int disp)
        {
            U8(0x66);
            Rex(false, dst, baseReg);
            U8(opcode);
            ModRmDisp32(Low3(dst), baseReg, disp);
        }
    }
}
}
