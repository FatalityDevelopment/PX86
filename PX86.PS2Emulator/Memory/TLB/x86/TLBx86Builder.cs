using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController;
using System;
using System.Collections.Generic;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.Memory
{
    public unsafe partial class TLB
    {
        // Native RAMTYPE handlers are emitted once.  They directly encode the same
        // address switches as HW_Read/HW_Write; there is no classifier/action table
        // in front of the actual dispatch.
        private bool hwX86Built;
        private static System.Runtime.InteropServices.GCHandle iopSifPin;
        private static IntPtr iopSifBase;

        private const int FrameSize = 0x48;
        private const int SavedGprBase = 0x20;
        private const int SavedAddress = 0x28;
        private const int SavedRt = 0x30;
        private const int SavedBits = 0x38;

        // One class byte per 4-byte register slot of the 64 KB EE HW window, indexed by
        // (offset >> 2): the dispatch is an index, a byte load and at most a few
        // compares, instead of a compare chain that walked ~50 tests before reaching the
        // default storage arm. Classified with exactly the rules, and first-match order,
        // the chains used.
        //   read:  0 storage, 1 managed device, 2 low 15 bits (INTC), 3 reads as zero
        //   write: 0 storage, 1 managed device, 2 discard, 3 mask 0xFFFF, 4 mask 0x7FFFFFFF,
        //          5 mask 0x3FF0 (SADR), 6 managed for a byte store to 0xF180 (console FIFO)
        private static byte* eeReadClass;
        private static byte* eeWriteClass;
        // Read by the EE JIT: an access whose slot is class 0 is plain storage, which the
        // emitted code serves itself (Instructions.EE.EmitDeferredMemoryPaths).
        internal static byte* EeReadClassTable => eeReadClass;
        internal static byte* EeWriteClassTable => eeWriteClass;

        private static readonly uint[] DmaChannelBases =
            { 0x8000, 0x9000, 0xA000, 0xB000, 0xB400, 0xC000, 0xC400, 0xC800, 0xD000, 0xD400 };

        private static readonly uint[] EeTimerRegs =
        {
            0x0000,0x0010,0x0020,0x0030,
            0x0800,0x0810,0x0820,0x0830,
            0x1000,0x1010,0x1020,0x1030,
            0x1800,0x1810,0x1820,0x1830
        };

        private static readonly uint[] GifRegs =
        {
            0x3000,0x3010,0x3020,0x3040,0x3050,0x3060,
            0x3070,0x3080,0x3090,0x30A0,0x6000
        };

        private static readonly uint[] SifEeRegs =
            { 0xF200,0xF210,0xF220,0xF230,0xF240,0xF260 };

        private static readonly uint[] IopTimerRegs =
        {
            0x0100,0x0104,0x0108,
            0x0110,0x0114,0x0118,
            0x0120,0x0124,0x0128,
            0x0480,0x0484,0x0488,
            0x0490,0x0494,0x0498,
            0x04A0,0x04A4,0x04A8
        };

        private static void EmitEq(X64Emitter x, X64Reg reg, uint value, List<int> targets)
        {
            x.Cmp32Imm(reg, unchecked((int)value));
            targets.Add(x.JeRel32Placeholder());
        }

        private static void EmitRange(X64Emitter x, X64Reg reg, uint low, uint high, List<int> targets)
        {
            x.Cmp32Imm(reg, unchecked((int)low));
            int below = x.JbRel32Placeholder();
            x.Cmp32Imm(reg, unchecked((int)high));
            targets.Add(x.JbeRel32Placeholder());
            x.PatchRel32(below, x.Position);
        }

        private static void EmitStep16Range(X64Emitter x, X64Reg reg, uint low, uint high, List<int> targets)
        {
            x.Cmp32Imm(reg, unchecked((int)low));
            int below = x.JbRel32Placeholder();
            x.Cmp32Imm(reg, unchecked((int)high));
            int above = x.JaRel32Placeholder();

            x.MovReg32Reg32(R10, reg);
            x.And32Imm(R10, 0xF);
            x.Cmp32Imm(R10, 0);
            targets.Add(x.JeRel32Placeholder());

            int done = x.Position;
            x.PatchRel32(below, done);
            x.PatchRel32(above, done);
        }

        private static void EmitExactSet(X64Emitter x, X64Reg reg, uint[] values, List<int> targets)
        {
            for (int i = 0; i < values.Length; i++)
                EmitEq(x, reg, values[i], targets);
        }

        private static void PatchAll(X64Emitter x, List<int> patches, int target)
        {
            for (int i = 0; i < patches.Count; i++)
                x.PatchRel32(patches[i], target);
        }

        public void BuildHwX86()
        {
            if (hwX86Built)
                return;

            if (!iopSifPin.IsAllocated)
            {
                iopSifPin = System.Runtime.InteropServices.GCHandle.Alloc(
                    RAM.IOP_SIF, System.Runtime.InteropServices.GCHandleType.Pinned);
                iopSifBase = iopSifPin.AddrOfPinnedObject();
            }

            X64Emitter readEe = new X64Emitter();
            EmitHwReadEe(readEe);
            HWx86_Read_EE = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                readEe.Code.ToArray(), readEe.BuildWindowsUnwindInfo());

            X64Emitter writeEe = new X64Emitter();
            EmitHwWriteEe(writeEe);
            HWx86_Write_EE = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                writeEe.Code.ToArray(), writeEe.BuildWindowsUnwindInfo());

            X64Emitter readIopRegs = new X64Emitter();
            EmitHwReadIop(readIopRegs, (long)Memory.X86.HwRegisterFile.Iop, sifWindow: false);
            HWx86_Regs_Read_IOP = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                readIopRegs.Code.ToArray(), readIopRegs.BuildWindowsUnwindInfo());

            X64Emitter readIopSif = new X64Emitter();
            EmitHwReadIop(readIopSif, (long)iopSifBase, sifWindow: true);
            HWx86_Read_IOP = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                readIopSif.Code.ToArray(), readIopSif.BuildWindowsUnwindInfo());

            X64Emitter writeIopRegs = new X64Emitter();
            EmitHwWriteIop(writeIopRegs, (long)Memory.X86.HwRegisterFile.Iop, sifWindow: false);
            HWx86_Regs_Write_IOP = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                writeIopRegs.Code.ToArray(), writeIopRegs.BuildWindowsUnwindInfo());

            X64Emitter writeIopSif = new X64Emitter();
            EmitHwWriteIop(writeIopSif, (long)iopSifBase, sifWindow: true);
            HWx86_Write_IOP = (delegate* unmanaged<int>)JITx86ExecutableMemory.Allocate(
                writeIopSif.Code.ToArray(), writeIopSif.BuildWindowsUnwindInfo());

            hwX86Built = true;
        }

        // ----------------------------------------------------------------------
        // EE HW read.  Default is the actual register backing, exactly like the
        // managed switch.  Only live-device cases branch away from that default.
        // ----------------------------------------------------------------------
        private void EmitHwReadEe(X64Emitter x)
        {
            var toManaged = new List<int>();
            var toLow15 = new List<int>();
            var toZero = new List<int>();

            x.SubRspImm32(FrameSize);
            x.RecordUnwindStackAllocation(FrameSize);
            x.MovMem64(X64Reg.RSP, SavedGprBase, RCX);
            x.MovMem64(X64Reg.RSP, SavedAddress, RDX);
            x.MovMem64(X64Reg.RSP, SavedRt, R8);
            x.MovMem64(X64Reg.RSP, SavedBits, R9);

            x.Cmp32Imm(R9, 0);
            toManaged.Add(x.JlRel32Placeholder());

            // The read class of every slot, built once. Live device arms in HW_Read_EE
            // are class 1.
            if (eeReadClass == null)
            {
                eeReadClass = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(0x4000);
                for (uint slot = 0; slot < 0x4000; slot++)
                {
                    uint a = slot << 2;
                    byte c = 0;
                    if (Array.IndexOf(EeTimerRegs, a) >= 0 || a == 0x2000 || a == 0x2004 || a == 0x2010 || a == 0x2020 ||
                        a == 0x2030 || a == 0x2034 || a == 0x7000 || Array.IndexOf(GifRegs, a) >= 0 ||
                        (a >= 0x3800 && a <= 0x3970 && (a & 0xF) == 0) ||
                        (a >= 0x3C00 && a <= 0x3D70 && (a & 0xF) == 0) ||
                        a == 0x4000 || a == 0x5000 || Array.IndexOf(SifEeRegs, a) >= 0 ||
                        a == 0xF440 || a == 0xF520)
                        c = 1;
                    else if (a == 0xF000 || a == 0xF010)
                        c = 2;
                    else if (a == 0xF130 || a == 0xF400 || a == 0xF410 || a == 0xF430 || a == 0xF590)
                        c = 3;
                    eeReadClass[slot] = c;
                }
            }

            x.MovReg32Reg32(RAX, RDX);
            x.Shr32Imm(RAX, 2);
            x.And32Imm(RAX, 0x3FFF);
            x.MovReg64Imm64(R11, (long)eeReadClass);
            x.Add64RegReg(R11, RAX);
            x.Movzx32FromMem8(RAX, R11, 0);
            x.Cmp32Imm(RAX, 0);
            int classified = x.JnzRel32Placeholder();

            // Class 0, the default switch arm: direct storage at the access's natural width.
            EmitEeStorageRead(x);

            x.PatchRel32(classified, x.Position);
            x.Cmp32Imm(RAX, 1);
            toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 2);
            toLow15.Add(x.JeRel32Placeholder());
            toZero.Add(x.JmpRel32Placeholder());

            int low15 = x.Position;
            PatchAll(x, toLow15, low15);
            x.Cmp32Imm(R9, 33);
            toManaged.Add(x.JgRel32Placeholder());
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, ~3);
            x.MovReg64Imm64(R11, (long)Memory.X86.HwRegisterFile.Ee);
            x.Add64RegReg(R11, RAX);
            x.Mov32(RAX, R11, 0);
            x.And32Imm(RAX, 0x7FFF);
            EmitEeWordLaneResult(x);

            int zero = x.Position;
            PatchAll(x, toZero, zero);
            x.Cmp32Imm(R9, 33);
            toManaged.Add(x.JgRel32Placeholder());
            x.Xor32RegReg(RAX, RAX);
            EmitEeStoreResult64(x);

            EmitEeManagedTail(x, toManaged, load: true);
        }

        private static void EmitEeStorageRead(X64Emitter x)
        {
            x.MovReg32Reg32(RAX, RDX);
            x.MovReg64Imm64(R11, (long)Memory.X86.HwRegisterFile.Ee);
            x.Add64RegReg(R11, RAX);

            x.Cmp32Imm(R9, 128);
            int notQuad = x.JnzRel32Placeholder();
            x.Mov64(RAX, R11, 0);
            x.Mov64(R10, R11, 8);
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, RCX);
            x.MovMem64(R8, 0, RAX);
            x.MovMem64(R8, 8, R10);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
            x.PatchRel32(notQuad, x.Position);

            x.Cmp32Imm(R9, 64);
            int notDouble = x.JnzRel32Placeholder();
            x.Mov64(RAX, R11, 0);
            EmitEeStoreResult64(x);
            x.PatchRel32(notDouble, x.Position);

            x.Cmp32Imm(R9, 17);
            int word = x.JgRel32Placeholder();
            x.Cmp32Imm(R9, 9);
            int half = x.JgRel32Placeholder();
            x.Movzx32FromMem8(RAX, R11, 0);
            int got = x.JmpRel32Placeholder();
            x.PatchRel32(half, x.Position);
            x.Movzx32FromMem16(RAX, R11, 0);
            int gotHalf = x.JmpRel32Placeholder();
            x.PatchRel32(word, x.Position);
            x.Mov32(RAX, R11, 0);
            x.PatchRel32(got, x.Position);
            x.PatchRel32(gotHalf, x.Position);

            EmitEeSignOrZeroExtend(x);
            EmitEeStoreResult64(x);
        }

        private static void EmitEeWordLaneResult(X64Emitter x)
        {
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 3);
            x.Shr32Cl(RAX);
            EmitEeSignOrZeroExtend(x);
            EmitEeStoreResult64(x);
        }

        private static void EmitEeSignOrZeroExtend(X64Emitter x)
        {
            x.Test32Imm(R9, 1);
            int unsignedLoad = x.JnzRel32Placeholder();

            x.Cmp32Imm(R9, 8);
            int notByte = x.JnzRel32Placeholder();
            x.Shl32Imm(RAX, 24);
            x.Sar32Imm(RAX, 24);
            x.PatchRel32(notByte, x.Position);

            x.Cmp32Imm(R9, 16);
            int notHalf = x.JnzRel32Placeholder();
            x.Shl32Imm(RAX, 16);
            x.Sar32Imm(RAX, 16);
            x.PatchRel32(notHalf, x.Position);

            x.Movsxd32To64(RAX, RAX);
            x.PatchRel32(unsignedLoad, x.Position);
        }

        private static void EmitEeStoreResult64(X64Emitter x)
        {
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, RCX);
            x.MovMem64(R8, 0, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
        }

        // ----------------------------------------------------------------------
        // EE HW write.  Live-device arms go to the existing implementation;
        // ordinary register backing and hardware masks are emitted directly.
        // ----------------------------------------------------------------------
        private void EmitHwWriteEe(X64Emitter x)
        {
            var toManaged = new List<int>();
            var toDiscard = new List<int>();
            var toMask16 = new List<int>();
            var toMask31 = new List<int>();
            var toMaskSadr = new List<int>();

            x.SubRspImm32(FrameSize);
            x.RecordUnwindStackAllocation(FrameSize);
            x.MovMem64(X64Reg.RSP, SavedGprBase, RCX);
            x.MovMem64(X64Reg.RSP, SavedAddress, RDX);
            x.MovMem64(X64Reg.RSP, SavedRt, R8);
            x.MovMem64(X64Reg.RSP, SavedBits, R9);

            x.Cmp32Imm(R9, 0);
            toManaged.Add(x.JlRel32Placeholder());

            // Wide HW stores are uncommon and can cross two switch arms. Keep them on
            // the exact managed implementation until each wide device arm is native.
            x.Cmp32Imm(R9, 32);
            toManaged.Add(x.JgRel32Placeholder());

            // The write class of every slot, built once (see eeWriteClass).
            if (eeWriteClass == null)
            {
                eeWriteClass = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(0x4000);
                for (uint slot = 0; slot < 0x4000; slot++)
                {
                    uint a = slot << 2;
                    byte c = 0;
                    bool dmaChcr = false, dmaQwc = false, dmaSadr = false;
                    for (int i = 0; i < DmaChannelBases.Length; i++)
                    {
                        dmaChcr |= a == DmaChannelBases[i];
                        dmaQwc |= a == DmaChannelBases[i] + 0x20;
                        dmaSadr |= a == DmaChannelBases[i] + 0x80;
                    }
                    if (Array.IndexOf(EeTimerRegs, a) >= 0 || a == 0x2000 || a == 0x2010 || a == 0x7010 ||
                        Array.IndexOf(GifRegs, a) >= 0 ||
                        (a >= 0x3800 && a <= 0x3970 && (a & 0xF) == 0) ||
                        (a >= 0x3C00 && a <= 0x3D70 && (a & 0xF) == 0) ||
                        a == 0x4000 || a == 0x5000 || dmaChcr ||
                        a == 0xE000 || a == 0xE010 || a == 0xE020 || a == 0xE100 ||
                        a == 0xF000 || a == 0xF010 || Array.IndexOf(SifEeRegs, a) >= 0 ||
                        a == 0xF430 || a == 0xF590)
                        c = 1;
                    else if (a == 0xF180)
                        c = 6;
                    else if (a == 0xF410 || a == 0xF520)
                        c = 2;
                    else if (dmaQwc)
                        c = 3;
                    else if (dmaSadr)
                        c = 5;
                    else if (a == 0xD010 || a == 0xD410)
                        c = 4;
                    eeWriteClass[slot] = c;
                }
            }

            x.MovReg32Reg32(RAX, RDX);
            x.Shr32Imm(RAX, 2);
            x.And32Imm(RAX, 0x3FFF);
            x.MovReg64Imm64(R11, (long)eeWriteClass);
            x.Add64RegReg(R11, RAX);
            x.Movzx32FromMem8(RAX, R11, 0);
            x.Cmp32Imm(RAX, 0);
            int plainStore = x.JzRel32Placeholder();
            x.Cmp32Imm(RAX, 1);
            toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 2);
            toDiscard.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 3);
            toMask16.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 4);
            toMask31.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 5);
            toMaskSadr.Add(x.JeRel32Placeholder());
            // 6: the byte console FIFO is a live device only for the byte access itself.
            x.Cmp32Imm(R9, 8);
            int notConsoleByte = x.JnzRel32Placeholder();
            x.Cmp32Imm(RDX, 0xF180);
            toManaged.Add(x.JeRel32Placeholder());
            x.PatchRel32(notConsoleByte, x.Position);
            x.PatchRel32(plainStore, x.Position);

            // Default switch arm: no register-specific mask.
            x.MovReg32Imm32(R10, -1);
            int haveMask = x.JmpRel32Placeholder();

            int mask16 = x.Position;
            PatchAll(x, toMask16, mask16);
            x.MovReg32Imm32(R10, 0xFFFF);
            int haveMask16 = x.JmpRel32Placeholder();

            int mask31 = x.Position;
            PatchAll(x, toMask31, mask31);
            x.MovReg32Imm32(R10, 0x7FFFFFFF);
            int haveMask31 = x.JmpRel32Placeholder();

            int maskSadr = x.Position;
            PatchAll(x, toMaskSadr, maskSadr);
            x.MovReg32Imm32(R10, 0x3FF0);

            int common = x.Position;
            x.PatchRel32(haveMask, common);
            x.PatchRel32(haveMask16, common);
            x.PatchRel32(haveMask31, common);

            // R11 = &EE_HW[wordAddr]
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, ~3);
            x.MovReg64Imm64(R11, (long)Memory.X86.HwRegisterFile.Ee);
            x.Add64RegReg(R11, RAX);

            // RAX = low 32-bit guest value
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, RCX);
            x.Mov32(RAX, R8, 0);

            x.Cmp32Imm(R9, 32);
            int fullWord = x.JzRel32Placeholder();

            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 3);

            x.Cmp32Imm(R9, 8);
            int halfStore = x.JnzRel32Placeholder();
            x.And32Imm(RAX, 0xFF);
            int laneReady = x.JmpRel32Placeholder();
            x.PatchRel32(halfStore, x.Position);
            x.And32Imm(RAX, 0xFFFF);
            x.PatchRel32(laneReady, x.Position);

            x.MovReg32Reg32(R8, RAX);
            x.Shl32Cl(R8);

            x.Cmp32Imm(R9, 8);
            int halfMask = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RAX, 0xFF);
            int maskReady = x.JmpRel32Placeholder();
            x.PatchRel32(halfMask, x.Position);
            x.MovReg32Imm32(RAX, 0xFFFF);
            x.PatchRel32(maskReady, x.Position);
            x.Shl32Cl(RAX);

            x.Not32(RAX);
            x.And32(RAX, R11, 0);
            x.Or32RegReg(RAX, R8);
            x.PatchRel32(fullWord, x.Position);

            x.And32RegReg(RAX, R10);
            x.MovMem32(R11, 0, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            int discard = x.Position;
            PatchAll(x, toDiscard, discard);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            EmitEeManagedTail(x, toManaged, load: false);
        }

        // ----------------------------------------------------------------------
        // IOP SIF / IOP HW reads.  The RAMTYPE has already selected the window.
        // The switch below is the window's actual address dispatch.
        // ----------------------------------------------------------------------
        private void EmitHwReadIop(X64Emitter x, long registerFileBase, bool sifWindow)
        {
            var toManaged = new List<int>();

            x.SubRspImm32(FrameSize);
            x.RecordUnwindStackAllocation(FrameSize);
            x.MovMem64(X64Reg.RSP, SavedGprBase, RCX);
            x.MovMem64(X64Reg.RSP, SavedAddress, RDX);
            x.MovMem64(X64Reg.RSP, SavedRt, R8);
            x.MovMem64(X64Reg.RSP, SavedBits, R9);

            if (sifWindow)
            {
                x.MovReg32Reg32(RAX, RDX);
                x.And32Imm(RAX, ~3);
                EmitEq(x, RAX, 0x0000, toManaged);
                EmitEq(x, RAX, 0x0010, toManaged);
                EmitEq(x, RAX, 0x0020, toManaged);
                EmitEq(x, RAX, 0x0030, toManaged);
                EmitEq(x, RAX, 0x0040, toManaged);
                EmitEq(x, RAX, 0x0060, toManaged);
            }
            else
            {
                EmitRange(x, RDX, 0x0200, 0x0280, toManaged);
                EmitRange(x, RDX, 0x7200, 0x7280, toManaged);
                EmitRange(x, RDX, 0x0600, 0x068F, toManaged);

                // I_CTRL is live only for a word read. Narrower reads stay on backing storage.
                x.Cmp32Imm(RDX, 0x0078);
                int notCtrl = x.JnzRel32Placeholder();
                x.Cmp32Imm(R9, 32);
                toManaged.Add(x.JeRel32Placeholder());
                x.PatchRel32(notCtrl, x.Position);

                EmitRange(x, RDX, 0x00F4, 0x00F7, toManaged);
                EmitRange(x, RDX, 0x0574, 0x0577, toManaged);
                EmitRange(x, RDX, 0x0578, 0x057B, toManaged);
                EmitRange(x, RDX, 0x057C, 0x057F, toManaged);

                // Timer device accesses.  Conservatively include the containing four
                // bytes; the managed switch still decides the exact sub-width semantics.
                for (int i = 0; i < IopTimerRegs.Length; i++)
                    EmitRange(x, RDX, IopTimerRegs[i], IopTimerRegs[i] + 3, toManaged);

                EmitEq(x, RDX, 0x046E, toManaged);
                EmitRange(x, RDX, 0x7000, 0x90FF, toManaged);
            }

            // Default switch arm: direct backing load at the access's own width.
            x.MovReg32Reg32(RAX, RDX);
            x.MovReg64Imm64(R11, registerFileBase);
            x.Add64RegReg(R11, RAX);

            x.Cmp32Imm(R9, 17);
            int word = x.JgRel32Placeholder();
            x.Cmp32Imm(R9, 9);
            int half = x.JgRel32Placeholder();
            x.Movzx32FromMem8(RAX, R11, 0);
            int got = x.JmpRel32Placeholder();
            x.PatchRel32(half, x.Position);
            x.Movzx32FromMem16(RAX, R11, 0);
            int gotHalf = x.JmpRel32Placeholder();
            x.PatchRel32(word, x.Position);
            x.Mov32(RAX, R11, 0);
            x.PatchRel32(got, x.Position);
            x.PatchRel32(gotHalf, x.Position);

            x.Test32Imm(R9, 1);
            int unsignedLoad = x.JnzRel32Placeholder();

            x.Cmp32Imm(R9, 8);
            int notByte = x.JnzRel32Placeholder();
            x.Shl32Imm(RAX, 24);
            x.Sar32Imm(RAX, 24);
            x.PatchRel32(notByte, x.Position);

            if (!sifWindow)
            {
                x.Cmp32Imm(R9, 16);
                int notHalfSigned = x.JnzRel32Placeholder();
                x.Shl32Imm(RAX, 16);
                x.Sar32Imm(RAX, 16);
                x.PatchRel32(notHalfSigned, x.Position);
            }

            x.PatchRel32(unsignedLoad, x.Position);

            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 2);
            x.Add64RegReg(R8, RCX);
            x.MovMem32(R8, 0, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            EmitIopManagedTail(x, toManaged, load: true, sifWindow);
        }

        // ----------------------------------------------------------------------
        // IOP SIF / IOP HW writes.  One writer per RAMTYPE, with device behavior
        // inside the address switch and direct backing storage as the default.
        // ----------------------------------------------------------------------
        private void EmitHwWriteIop(X64Emitter x, long registerFileBase, bool sifWindow)
        {
            var toManaged = new List<int>();
            var toDiscard = new List<int>();

            x.SubRspImm32(FrameSize);
            x.RecordUnwindStackAllocation(FrameSize);
            x.MovMem64(X64Reg.RSP, SavedGprBase, RCX);
            x.MovMem64(X64Reg.RSP, SavedAddress, RDX);
            x.MovMem64(X64Reg.RSP, SavedRt, R8);
            x.MovMem64(X64Reg.RSP, SavedBits, R9);

            if (sifWindow)
            {
                x.MovReg32Reg32(RAX, RDX);
                x.And32Imm(RAX, ~3);
                EmitEq(x, RAX, 0x0000, toManaged);
                EmitEq(x, RAX, 0x0010, toManaged);
                EmitEq(x, RAX, 0x0020, toManaged);
                EmitEq(x, RAX, 0x0030, toManaged);
                EmitEq(x, RAX, 0x0040, toManaged);
                EmitEq(x, RAX, 0x0060, toManaged);
            }
            else
            {
                EmitRange(x, RDX, 0x0200, 0x0280, toManaged);
                EmitRange(x, RDX, 0x7200, 0x7280, toManaged);
                EmitRange(x, RDX, 0x0600, 0x068F, toManaged);

                EmitRange(x, RDX, 0x0070, 0x007B, toManaged);

                // CHCR byte/half/word windows.
                uint[] chcr =
                {
                    0x0088,0x0098,0x00A8,0x00B8,0x00C8,0x00D8,0x00E8,
                    0x0508,0x0518,0x0528,0x0538,0x0548,0x0558
                };
                for (int i = 0; i < chcr.Length; i++)
                    EmitRange(x, RDX, chcr[i], chcr[i] + 3, toManaged);

                EmitRange(x, RDX, 0x00F0, 0x00F7, toManaged);
                EmitRange(x, RDX, 0x0570, 0x057F, toManaged);

                for (int i = 0; i < IopTimerRegs.Length; i++)
                    EmitRange(x, RDX, IopTimerRegs[i], IopTimerRegs[i] + 3, toManaged);

                EmitRange(x, RDX, 0x0048, 0x004F, toManaged);
                EmitRange(x, RDX, 0x0450, 0x0453, toManaged);
                EmitRange(x, RDX, 0x046C, 0x046F, toManaged);
                EmitRange(x, RDX, 0x7000, 0x90FF, toManaged);
                EmitRange(x, RDX, 0x280C, 0x280F, toManaged);

                EmitRange(x, RDX, 0x1000, 0x107F, toDiscard);
            }

            // Default switch arm: direct backing store at the access's natural width.
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 2);
            x.Add64RegReg(R8, RCX);
            x.Mov32(RAX, R8, 0);

            x.MovReg32Reg32(R10, RDX);
            x.MovReg64Imm64(R11, registerFileBase);
            x.Add64RegReg(R11, R10);

            x.Cmp32Imm(R9, 8);
            int notByte = x.JnzRel32Placeholder();
            x.MovMem8FromReg8(R11, 0, RAX);
            int stored = x.JmpRel32Placeholder();

            x.PatchRel32(notByte, x.Position);
            x.Cmp32Imm(R9, 16);
            int notHalf = x.JnzRel32Placeholder();
            x.MovMem16FromReg16(R11, 0, RAX);
            int storedHalf = x.JmpRel32Placeholder();

            x.PatchRel32(notHalf, x.Position);
            x.MovMem32(R11, 0, RAX);

            x.PatchRel32(stored, x.Position);
            x.PatchRel32(storedHalf, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            int discard = x.Position;
            PatchAll(x, toDiscard, discard);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            EmitIopManagedTail(x, toManaged, load: false, sifWindow);
        }

        private void EmitEeManagedTail(X64Emitter x, List<int> toManaged, bool load)
        {
            int tail = x.Position;
            PatchAll(x, toManaged, tail);

            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(RDX, X64Reg.RSP, SavedAddress);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.Mov64(R9, X64Reg.RSP, SavedBits);

            (int bits, IntPtr thunk)[] targets = load
                ? new[]
                {
                    (8, JITx86.NativeEeHwLoad8SPtr), (9, JITx86.NativeEeHwLoad8UPtr),
                    (16, JITx86.NativeEeHwLoad16SPtr), (17, JITx86.NativeEeHwLoad16UPtr),
                    (32, JITx86.NativeEeHwLoad32SPtr), (33, JITx86.NativeEeHwLoad32UPtr),
                    (-32, JITx86.NativeEeHwLoadLwlPtr), (-33, JITx86.NativeEeHwLoadLwrPtr),
                    (64, JITx86.NativeEeHwLoad64Ptr), (-64, JITx86.NativeEeHwLoadLdlPtr),
                    (-65, JITx86.NativeEeHwLoadLdrPtr), (128, JITx86.NativeEeHwLoad128Ptr)
                }
                : new[]
                {
                    (8, JITx86.NativeEeHwStore8Ptr), (16, JITx86.NativeEeHwStore16Ptr),
                    (32, JITx86.NativeEeHwStore32Ptr), (64, JITx86.NativeEeHwStore64Ptr),
                    (128, JITx86.NativeEeHwStore128Ptr)
                };

            var toCall = new List<int>();
            for (int i = 0; i < targets.Length; i++)
            {
                x.Cmp32Imm(R9, targets[i].bits);
                int notThis = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, targets[i].thunk.ToInt64());
                toCall.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notThis, x.Position);
            }

            x.MovReg32Imm32(RAX, EXC_BusError_Data);
            x.AddRspImm32(FrameSize);
            x.Ret();

            int call = x.Position;
            PatchAll(x, toCall, call);
            x.CallReg(RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
        }

        private void EmitIopManagedTail(X64Emitter x, List<int> toManaged, bool load, bool sifWindow)
        {
            int tail = x.Position;
            PatchAll(x, toManaged, tail);

            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(RDX, X64Reg.RSP, SavedAddress);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.Mov64(R9, X64Reg.RSP, SavedBits);

            (int bits, long thunk)[] targets;
            if (load)
            {
                targets = sifWindow
                    ? new[]
                    {
                        (8, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead8SPtr),
                        (9, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead8UPtr),
                        (16, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead16Ptr),
                        (17, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead16Ptr),
                        (32, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead32Ptr),
                        (33, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifRead32Ptr)
                    }
                    : new[]
                    {
                        (8, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead8SPtr),
                        (9, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead8UPtr),
                        (16, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead16SPtr),
                        (17, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead16UPtr),
                        (32, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead32Ptr),
                        (33, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwRead32Ptr)
                    };
            }
            else
            {
                targets = sifWindow
                    ? new[]
                    {
                        (8, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifWrite8Ptr),
                        (16, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifWrite16Ptr),
                        (32, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SifWrite32Ptr)
                    }
                    : new[]
                    {
                        (8, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwWrite8Ptr),
                        (16, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwWrite16Ptr),
                        (32, PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.HwWrite32Ptr)
                    };
            }

            var toCall = new List<int>();
            for (int i = 0; i < targets.Length; i++)
            {
                x.Cmp32Imm(R9, targets[i].bits);
                int notThis = x.JnzRel32Placeholder();
                x.MovReg64Imm64(RAX, targets[i].thunk);
                toCall.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notThis, x.Position);
            }

            x.MovReg32Imm32(RAX, EXC_BusError_Data);
            x.AddRspImm32(FrameSize);
            x.Ret();

            int call = x.Position;
            PatchAll(x, toCall, call);
            x.CallReg(RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
        }
    }
}
