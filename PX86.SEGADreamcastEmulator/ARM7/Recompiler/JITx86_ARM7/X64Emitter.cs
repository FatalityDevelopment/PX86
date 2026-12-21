#nullable disable
using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
    public sealed unsafe class X64Emitter
    {
        public sealed class NativeCodeBuffer
        {
            private readonly byte[] _buffer;
            private int _count;

            public NativeCodeBuffer(int capacity)
            {
                // Fixed reusable ARM7 emission space. Never resize/copy during compilation.
                _buffer = new byte[capacity];
            }

            public int Count => _count;

            // Drop the bytes from count on (only code nothing has referenced yet).
            public void TruncateTo(int count)
            {
                if ((uint)count > (uint)_count)
                    throw new InvalidOperationException("ARM7 JIT truncation past the end.");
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
                    throw new InvalidOperationException("ARM7 JIT fixed x86 workspace exhausted.");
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
                    NativeHelpers.Copy((void*)destination, source, (nuint)_count);
            }

            // Compatibility output for other native-code builders. The ARM7 JIT compiler
            // uses CopyTo() directly and must not call this allocating API.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public byte[] ToArray()
            {
                if (_count == 0)
                    return Array.Empty<byte>();

                byte[] result = new byte[_count];
                fixed (byte* source = _buffer)
                fixed (byte* destination = result)
                    NativeHelpers.Copy(destination, source, (nuint)_count);
                return result;
            }
        }



        public readonly NativeCodeBuffer Code = new NativeCodeBuffer(1024 * 1024);
        public int DeferredMemoryPathCount;

        // Rarely-taken code moved out of the block's straight line: each is entered through
        // the rel32 jump at Jump and emitted after the block body by EmitColdPaths, so the
        // instructions that do run sit densely in the instruction cache. The body jumps back
        // on its own (it knows its resume points by then).
        private readonly System.Collections.Generic.List<(int Jump, Action<X64Emitter> Body)> _coldPaths = new System.Collections.Generic.List<(int, Action<X64Emitter>)>();

        public void AddColdPath(int jump, Action<X64Emitter> body) => _coldPaths.Add((jump, body));

        public void EmitColdPaths()
        {
            for (int i = 0; i < _coldPaths.Count; i++)
            {
                PatchRel32(_coldPaths[i].Jump, Position);
                _coldPaths[i].Body(this);
            }
            _coldPaths.Clear();
        }

        // A memory op's rare path needs four of these, and a block at the scan limit can hold
        // little else (each delay slot twice).
        private readonly int[] _absoluteRel32Positions = new int[32768];
        private readonly long[] _absoluteRel32Targets = new long[32768];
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
                throw new InvalidOperationException("ARM7 JIT fixed unwind-code workspace exhausted.");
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
            DeferredMemoryPathCount = 0;
            _coldPaths.Clear();
            _absoluteRel32Count = 0;
            _unwindCodeCount = 0;
            _unwindPrologSize = 0;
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchRel32(int rel32Pos, int targetPos)
        {
            int next = rel32Pos + 4;
            PatchI32(rel32Pos, targetPos - next);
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void Lea64BaseIndexScale4(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(true, dst, index, baseReg, false);
            U8(0x8D);
            ModRmBaseIndex(Low3(dst), baseReg, index, 0, 2);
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
                throw new InvalidOperationException("ARM7 JIT fixed absolute-rel32 workspace exhausted.");

            _absoluteRel32Positions[_absoluteRel32Count] = rel32;
            _absoluteRel32Targets[_absoluteRel32Count] = target;
            _absoluteRel32Count++;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void CallAbsoluteRel32(long target)
        {
            U8(0xE8);
            int rel32 = ReserveI32();

            if (_absoluteRel32Count == _absoluteRel32Positions.Length)
                throw new InvalidOperationException("ARM7 JIT fixed absolute-rel32 workspace exhausted.");

            _absoluteRel32Positions[_absoluteRel32Count] = rel32;
            _absoluteRel32Targets[_absoluteRel32Count] = target;
            _absoluteRel32Count++;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public void PatchAbsoluteRel32(IntPtr codeAddress)
        {
            long codeBase = codeAddress.ToInt64();
            for (int i = 0; i < _absoluteRel32Count; i++)
            {
                int rel32 = _absoluteRel32Positions[i];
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
        public int JaeRel32Placeholder() => JccRel32Placeholder(0x83);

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
        public void Imul32RegReg(X64Reg dst, X64Reg src)
        {
            Rex(false, dst, src);
            U8(0x0F);
            U8(0xAF);
            ModRmRegReg(Low3(dst), src);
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
        public int JaRel32Placeholder()  => JccRel32Placeholder(0x87);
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
        // the store's uncached exit). The index register is never RSP.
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
        public void Mov32BaseIndex(X64Reg dst, X64Reg baseReg, X64Reg index)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8B);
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
        public void MovMem8FromReg8BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, true);
            U8(0x88);
            ModRmBaseIndex(Low3(src), baseReg, index, 0);
        }

        public void Mov32BaseIndexDisp(X64Reg dst, X64Reg baseReg, X64Reg index, int disp)
        {
            RexBaseIndex(false, dst, index, baseReg, false);
            U8(0x8B);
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
        public void MovMem32BaseIndex(X64Reg baseReg, X64Reg index, X64Reg src)
        {
            RexBaseIndex(false, src, index, baseReg, false);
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
        public void CmpMem8Imm8BaseIndex(X64Reg baseReg, X64Reg index, byte imm) { RexBaseIndex(false, (X64Reg)0, index, baseReg, false); U8(0x80); ModRmBaseIndex(7, baseReg, index, 0); U8(imm); }
        public void Bt32Imm(X64Reg r, byte bit) { Rex(false, (X64Reg)0, r); U8(0x0F); U8(0xBA); U8((byte)(0xE0 | Low3(r))); U8(bit); }
        public void Adc32RegReg(X64Reg dst, X64Reg src) { Rex(false, src, dst); U8(0x11); U8((byte)(0xC0 | (Low3(src) << 3) | Low3(dst))); }
        public void Sbb32RegReg(X64Reg dst, X64Reg src) { Rex(false, src, dst); U8(0x19); U8((byte)(0xC0 | (Low3(src) << 3) | Low3(dst))); }
        // Shift-group by one or by imm8: /0 ROL /1 ROR /2 RCL /3 RCR.
        public void Rotate32Imm(byte group, X64Reg r, byte imm)
        {
            Rex(false, (X64Reg)0, r);
            if (imm == 1) { U8(0xD1); U8((byte)(0xC0 | (group << 3) | Low3(r))); return; }
            U8(0xC1); U8((byte)(0xC0 | (group << 3) | Low3(r))); U8(imm);
        }
        public void TestMem32Imm32(X64Reg baseReg, int disp, int imm) { Rex(false, (X64Reg)0, baseReg); U8(0xF7); ModRmDisp32(0, baseReg, disp); I32(imm); }
    }
}
}
