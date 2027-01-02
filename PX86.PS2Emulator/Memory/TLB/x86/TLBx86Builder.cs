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
            IopTimerNative.Build();
            EeTimerNative.Build();
            IntcNative.Build();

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
                    if (Array.IndexOf(EeTimerRegs, a) >= 0)
                        c = (byte)(0x20 + (int)(a >> 11) * 4 + (int)((a >> 4) & 3));
                    else if (((a >= 0x3C00 && a <= 0x3D70) || (a >= 0x3800 && a <= 0x3970)) && (a & 0xF) == 0)
                        c = 12;                                              // a VIF unit's registers
                    else if (Array.IndexOf(GifRegs, a) >= 0)
                        c = 13;                                              // the GIF's registers
                    else if (a == 0x2000 || a == 0x2004 || a == 0x2010 || a == 0x2020 ||
                        a == 0x2030 || a == 0x2034 || a == 0x7000 || Array.IndexOf(GifRegs, a) >= 0 ||
                        (a >= 0x3800 && a <= 0x3970 && (a & 0xF) == 0) ||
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
            // A VIF unit's register: its native load (the word), then the lane as for a timer.
            x.Cmp32Imm(RAX, 12);
            int notVif1 = x.JnzRel32Placeholder();
            x.Cmp32Imm(R9, 33);
            toManaged.Add(x.JgRel32Placeholder());
            x.MovReg32Reg32(RAX, RDX);
            x.Shr32Imm(RAX, 10);
            x.And32Imm(RAX, 1);                                          // the unit
            x.MovReg64Imm64(R11, (long)HWController.VIFx86.VifLoadCells);
            x.Mov64BaseIndexScale8(RAX, R11, RAX);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JzRel32Placeholder());
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 0x1FC);
            int vif1Call = x.JmpRel32Placeholder();
            x.PatchRel32(notVif1, x.Position);
            // A GIF register: the native GIF load (its word), then the lane.
            x.Cmp32Imm(RAX, 13);
            int notGif = x.JnzRel32Placeholder();
            x.Cmp32Imm(R9, 33);
            toManaged.Add(x.JgRel32Placeholder());
            x.MovReg64Imm64(RAX, (long)HWController.GIFx86.GifLoadCell);
            x.Mov64(RAX, RAX, 0);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JzRel32Placeholder());
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, ~3);
            int gifCall = x.JmpRel32Placeholder();
            x.PatchRel32(notGif, x.Position);
            x.Cmp32Imm(RAX, 0x20);
            int notTimer = x.JbRel32Placeholder();
            // A timer register: EeTimerNative.Read(class), the access's lane of the word.
            x.Cmp32Imm(R9, 33);
            toManaged.Add(x.JgRel32Placeholder());
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Imm64(RAX, EeTimerNative.ReadEntry);
            x.PatchRel32(vif1Call, x.Position);
            x.PatchRel32(gifCall, x.Position);
            x.CallReg(RAX);
            x.Mov64(RDX, X64Reg.RSP, SavedAddress);
            x.Mov64(R9, X64Reg.RSP, SavedBits);
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 3);
            x.Shr32Cl(RAX);
            x.Cmp32Imm(R9, 17);
            int timerWord = x.JgRel32Placeholder();
            x.Cmp32Imm(R9, 9);
            int timerHalf = x.JgRel32Placeholder();
            x.Movzx32FromReg8(RAX, RAX);
            int timerCut = x.JmpRel32Placeholder();
            x.PatchRel32(timerHalf, x.Position);
            x.Movzx32FromReg16(RAX, RAX);
            x.PatchRel32(timerCut, x.Position);
            x.PatchRel32(timerWord, x.Position);
            EmitEeSignOrZeroExtend(x);
            EmitEeStoreResult64(x);
            x.PatchRel32(notTimer, x.Position);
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

        // A store to a register of a device that runs as native code: INTC_STAT (9, the
        // written bits acknowledged: IntcNative.Clear), INTC_MASK (10, the merged word toggles
        // the mask: IntcNative.WriteMask) and the timer registers (0x20+, the merged word:
        // EeTimerNative.Write). A narrower store's lane is merged into the stored word as
        // HW_Write_EE does. EAX = the class, EDX = the address, R9 = the width (<= 32).
        private static void EmitEeNativeDeviceStore(X64Emitter x)
        {
            x.MovReg32Reg32(R10, RAX);                                   // the class
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, ~3);
            x.MovReg64Imm64(R11, (long)Memory.X86.HwRegisterFile.Ee);
            x.Add64RegReg(R11, RAX);                                     // the word
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, RCX);
            x.Mov32(RAX, R8, 0);                                         // the value
            x.Cmp32Imm(R9, 32);
            int full = x.JeRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 3);
            x.MovReg32Imm32(R8, 0xFF);
            x.Cmp32Imm(R9, 8);
            int isByte = x.JeRel32Placeholder();
            x.MovReg32Imm32(R8, 0xFFFF);
            x.PatchRel32(isByte, x.Position);
            x.And32RegReg(RAX, R8);
            x.Shl32Cl(RAX);                                              // the lane, in place
            x.Shl32Cl(R8);                                               // its mask
            x.Not32(R8);
            x.And32(R8, R11, 0);
            x.Or32RegReg(R8, RAX);                                       // R8D = the merged word
            int merged = x.JmpRel32Placeholder();
            x.PatchRel32(full, x.Position);
            x.MovReg32Reg32(R8, RAX);
            x.PatchRel32(merged, x.Position);
            // EAX = the written bits (the lane), R8D = the merged word.
            x.Cmp32Imm(R10, 14);
            int notGifStore = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, ~3);
            x.MovReg32Reg32(RDX, R8);
            x.MovReg64Imm64(RAX, (long)HWController.GIFx86.GifStoreCell);
            x.Mov64(RAX, RAX, 0);
            x.Test64RegReg(RAX, RAX);
            int gifBuilt = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, HWController.Gif.NativeGifWrite32Entry);     // not built: Gif.Write32
            x.PatchRel32(gifBuilt, x.Position);
            int call5 = x.JmpRel32Placeholder();
            x.PatchRel32(notGifStore, x.Position);
            x.Cmp32Imm(R10, 11);
            int notVif1 = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.MovReg32Reg32(RDX, R8);
            x.MovReg32Reg32(RAX, RCX);
            x.Shr32Imm(RAX, 10);
            x.And32Imm(RAX, 1);                                          // the unit
            x.MovReg64Imm64(R11, (long)HWController.VIFx86.VifStoreCells);
            x.Mov64BaseIndexScale8(RAX, R11, RAX);
            x.Test64RegReg(RAX, RAX);
            int vif1Built = x.JnzRel32Placeholder();
            x.And32Imm(RCX, ~3);                                         // not built: Vif.Write32
            x.MovReg64Imm64(RAX, HWController.Vif.NativeVifWrite32Entry);
            int call3 = x.JmpRel32Placeholder();
            x.PatchRel32(vif1Built, x.Position);
            x.And32Imm(RCX, 0x1FC);                                      // the register in the unit's block
            int call4 = x.JmpRel32Placeholder();
            x.PatchRel32(notVif1, x.Position);
            x.Cmp32Imm(R10, 9);
            int notStat = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Imm64(RAX, IntcNative.ClearEntry);
            int call = x.JmpRel32Placeholder();
            x.PatchRel32(notStat, x.Position);
            x.Cmp32Imm(R10, 10);
            int notMask = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, R8);
            x.MovReg64Imm64(RAX, IntcNative.WriteMaskEntry);
            int call2 = x.JmpRel32Placeholder();
            x.PatchRel32(notMask, x.Position);
            x.MovReg32Reg32(RCX, R10);
            x.MovReg32Reg32(RDX, R8);
            x.MovReg64Imm64(RAX, EeTimerNative.WriteEntry);
            x.PatchRel32(call, x.Position);
            x.PatchRel32(call2, x.Position);
            x.PatchRel32(call3, x.Position);
            x.PatchRel32(call4, x.Position);
            x.PatchRel32(call5, x.Position);
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
        }

        private static void EmitEeWordLaneResult(X64Emitter x)
        {
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 3);
            x.Shr32Cl(RAX);
            x.Cmp32Imm(R9, 9);
            int notByte = x.JnzRel32Placeholder();
            x.Movzx32FromReg8(RAX, RAX);
            x.PatchRel32(notByte, x.Position);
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

            // A quadword into a VIF FIFO: VifUnit.WriteFifo128, native (VIFx86Fifo).
            x.Cmp32Imm(R9, 128);
            int notVifQuad = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, 0xFFF0);
            x.Cmp32Imm(RAX, 0x4000);
            int vif0Quad = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x5000);
            int notVifQuad2 = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)(HWController.VIFx86.FifoCells + 1));
            int haveCell = x.JmpRel32Placeholder();
            x.PatchRel32(vif0Quad, x.Position);
            x.MovReg64Imm64(RAX, (long)HWController.VIFx86.FifoCells);
            x.PatchRel32(haveCell, x.Position);
            x.Mov64(RAX, RAX, 0);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JzRel32Placeholder());
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(RCX, R8);                                      // the register's four words
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
            x.PatchRel32(notVifQuad, x.Position);
            x.PatchRel32(notVifQuad2, x.Position);

            // A quadword into the GIF FIFO: Gif.WriteFifo128 -> EnqueuePath3Qword, native.
            x.Cmp32Imm(R9, 128);
            int notGifQuad = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, 0xFFF0);
            x.Cmp32Imm(RAX, 0x6000);
            int notGifQuad2 = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)(HWController.GIFx86.Path3Cells + 11));
            x.Mov64(RAX, RAX, 0);
            x.Test64RegReg(RAX, RAX);
            toManaged.Add(x.JzRel32Placeholder());
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, RCX);
            x.Mov64(RCX, R8, 0);                                         // lo (u64_1)
            x.Mov64(RDX, R8, 8);                                         // hi (u64_3)
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
            x.PatchRel32(notGifQuad, x.Position);
            x.PatchRel32(notGifQuad2, x.Position);

            // Other wide HW stores are uncommon and can cross two switch arms. Keep them on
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
                    if (Array.IndexOf(EeTimerRegs, a) >= 0)
                        c = (byte)(0x20 + (int)(a >> 11) * 4 + (int)((a >> 4) & 3));
                    else if (a == 0xF000)
                        c = 9;
                    else if (a == 0xF010)
                        c = 10;
                    else if (((a >= 0x3C00 && a <= 0x3D70) || (a >= 0x3800 && a <= 0x3970)) && (a & 0xF) == 0)
                        c = 11;                                              // a VIF unit's registers
                    else if (Array.IndexOf(GifRegs, a) >= 0)
                        c = 14;                                              // the GIF's registers
                    else if (a == 0x2000 || a == 0x2010 || a == 0x7010 ||
                        Array.IndexOf(GifRegs, a) >= 0 ||
                        (a >= 0x3800 && a <= 0x3970 && (a & 0xF) == 0) ||
                        a == 0x4000 || a == 0x5000 || dmaChcr ||
                        a == 0xE000 || a == 0xE010 || a == 0xE020 || a == 0xE100 ||
                        Array.IndexOf(SifEeRegs, a) >= 0 ||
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
            x.Cmp32Imm(RAX, 9);
            int notNativeDevice = x.JbRel32Placeholder();
            EmitEeNativeDeviceStore(x);
            x.PatchRel32(notNativeDevice, x.Position);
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
            int classified = -1;
            if (!sifWindow)
            {
                // One class byte per register byte (iopReadClass): an index and a byte
                // load instead of the compare chain HW_Regs_Read_IOP's switch would take.
                x.MovReg32Reg32(RDX, RDX);
                x.MovReg32Reg32(RAX, RDX);
                x.MovReg64Imm64(R11, (long)IopReadClassTable);
                x.Movzx32FromMem8BaseIndex(RAX, R11, RAX);
                x.Test32RegReg(RAX, RAX);
                classified = x.JnzRel32Placeholder();
            }

            // Default switch arm: direct backing load at the access's own width.
            int storageArm = x.Position;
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

            int widthExtend = x.Position;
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

            if (!sifWindow)
                EmitIopClassifiedRead(x, registerFileBase, classified, storageArm, widthExtend, toManaged);

            EmitIopManagedTail(x, toManaged, load: true, sifWindow);
        }

        // The read class of every IOP register byte, built once: 0 storage, 1 a managed
        // device arm of HW_Regs_Read_IOP (SIO2, OHCI, DEV9), 2 I_CTRL (live for a word read
        // only), 0x20 + timer * 4 + register for the 18 timer words (COUNT 0, MODE 1,
        // TARGET 2; the switch matches the word's own address only, so its other bytes
        // are storage) -- IopTimerNative's register classes. DICR, DICR2, DMACEN and DMACINTEN read as their storage words:
        // Dmac_IOP keeps those, and its DMACEN / DMACINTEN fields, written together.
        private static byte* iopReadClass;
        private static byte* IopReadClassTable
        {
            get
            {
                if (iopReadClass == null)
                {
                    byte* t = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(0x10000);
                    for (uint a = 0; a < 0x10000; a++)
                    {
                        byte c = 0;
                        if ((a >= 0x0200 && a <= 0x0280) || (a >= 0x7200 && a <= 0x7280) ||
                            (a >= 0x0600 && a <= 0x068F) || a == 0x046E || (a >= 0x7000 && a <= 0x90FF))
                            c = 1;
                        else if (a == 0x0078)
                            c = 2;
                        else
                        {
                            int i = Array.IndexOf(IopTimerRegs, a);
                            if (i >= 0)
                                c = (byte)(0x20 + (i / 3) * 4 + (i % 3));
                        }
                        t[a] = c;
                    }
                    iopReadClass = t;
                }
                return iopReadClass;
            }
        }

        // The classified IOP reads. EAX = the class, EDX = the offset, R9 = the width code.
        // A value is produced in EAX and finished by the storage arm's width extension.
        private static void EmitIopClassifiedRead(X64Emitter x, long registerFileBase, int classified,
            int storageArm, int widthExtend, List<int> toManaged)
        {
            x.PatchRel32(classified, x.Position);
            x.Cmp32Imm(RAX, 1);
            toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 2);
            int timer = x.JnzRel32Placeholder();

            // I_CTRL: a word read returns it and clears it (IOP_Intc.Read32); narrower
            // reads are storage.
            x.Cmp32Imm(R9, 32);
            int notWord = x.JnzRel32Placeholder();
            x.PatchRel32(notWord, storageArm);
            x.MovReg64Imm64(R11, registerFileBase);
            x.Mov32(RAX, R11, 0x78);
            x.MovMem32Imm32(R11, 0x78, 0);
            int ctrlDone = x.JmpRel32Placeholder();
            x.PatchRel32(ctrlDone, widthExtend);

            // A timer register: IopTimerNative.Read(class).
            x.PatchRel32(timer, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Imm64(RAX, IopTimerNative.ReadEntry);
            x.CallReg(RAX);
            x.Mov64(R9, X64Reg.RSP, SavedBits);

            // The value, cut to the access's width; widthExtend sign-extends a signed one.
            int valueReady = x.Position;
            x.Cmp32Imm(R9, 17);
            int word = x.JgRel32Placeholder();
            x.PatchRel32(word, widthExtend);
            x.Cmp32Imm(R9, 9);
            int half = x.JgRel32Placeholder();
            x.Movzx32FromReg8(RAX, RAX);
            int byteDone = x.JmpRel32Placeholder();
            x.PatchRel32(byteDone, widthExtend);
            x.PatchRel32(half, x.Position);
            x.Movzx32FromReg16(RAX, RAX);
            int halfDone = x.JmpRel32Placeholder();
            x.PatchRel32(halfDone, widthExtend);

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
            int classified = -1;
            if (!sifWindow)
            {
                // One class byte per register byte (iopWriteClass), as for the reads.
                x.MovReg32Reg32(RDX, RDX);
                x.MovReg32Reg32(RAX, RDX);
                x.MovReg64Imm64(R11, (long)IopWriteClassTable);
                x.Movzx32FromMem8BaseIndex(RAX, R11, RAX);
                x.Test32RegReg(RAX, RAX);
                classified = x.JnzRel32Placeholder();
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

            if (!sifWindow)
                EmitIopClassifiedWrite(x, registerFileBase, classified, toManaged, toDiscard);

            int discard = x.Position;
            PatchAll(x, toDiscard, discard);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();

            EmitIopManagedTail(x, toManaged, load: false, sifWindow);
        }

        // The write class of every IOP register byte, built once: 0 storage, 1 a managed
        // arm of HW_Regs_Write_IOP (SIO2, OHCI, the DMA controller's other registers, the
        // SIO0 mode, SBUS, DEV9, the console port), 2 discard (expansion region 2), and at
        // every width: 3 I_STAT (acknowledge), 4 I_MASK / I_CTRL (store), 5 DICR, 6 DICR2,
        // and the timer words' own addresses as the read table classes them
        // (IopTimerNative.Write; a timer word's other bytes are storage, as the switch's
        // default arm has them).
        private static byte* iopWriteClass;
        private static byte* IopWriteClassTable
        {
            get
            {
                if (iopWriteClass == null)
                {
                    uint[] chcr =
                    {
                        0x0088,0x0098,0x00A8,0x00B8,0x00C8,0x00D8,0x00E8,
                        0x0508,0x0518,0x0528,0x0538,0x0548,0x0558
                    };
                    byte* t = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(0x10000);
                    for (uint a = 0; a < 0x10000; a++)
                    {
                        byte c = 0;
                        if (a >= 0x0070 && a <= 0x0073)
                            c = 3;
                        else if (a >= 0x0074 && a <= 0x007B)
                            c = 4;
                        else if (a >= 0x00F4 && a <= 0x00F7)
                            c = 5;
                        else if (a >= 0x0574 && a <= 0x0577)
                            c = 6;
                        else if (Array.IndexOf(chcr, a & ~3u) >= 0)
                            c = 7;                                       // a DMA channel's CHCR
                        else if (a >= 0x00F0 && a <= 0x00F3)
                            c = 8;                                       // DPCR
                        else if (a >= 0x0570 && a <= 0x0573)
                            c = 9;                                       // DPCR2
                        else if (a >= 0x0578 && a <= 0x057B)
                            c = 10;                                      // DMACEN
                        else if (a >= 0x057C && a <= 0x057F)
                            c = 11;                                      // DMACINTEN
                        else if (Array.IndexOf(IopTimerRegs, a) >= 0)
                        {
                            int i = Array.IndexOf(IopTimerRegs, a);
                            c = (byte)(0x20 + (i / 3) * 4 + (i % 3));
                        }
                        else if (Array.IndexOf(IopTimerRegs, a & ~3u) >= 0)
                            c = 0;
                        else if ((a >= 0x0200 && a <= 0x0280) || (a >= 0x7200 && a <= 0x7280) ||
                            (a >= 0x0600 && a <= 0x068F) || (a >= 0x0070 && a <= 0x007B) ||
                            Array.IndexOf(chcr, a & ~3u) >= 0 || (a >= 0x00F0 && a <= 0x00F7) ||
                            (a >= 0x0570 && a <= 0x057F) ||
                            (a >= 0x0048 && a <= 0x004F) || (a >= 0x0450 && a <= 0x0453) ||
                            (a >= 0x046C && a <= 0x046F) || (a >= 0x7000 && a <= 0x90FF) ||
                            (a >= 0x280C && a <= 0x280F))
                            c = 1;
                        else if (a >= 0x1000 && a <= 0x107F)
                            c = 2;
                        t[a] = c;
                    }
                    iopWriteClass = t;
                }
                return iopWriteClass;
            }
        }

        // The classified IOP stores. EAX = the class, EDX = the offset, R9 = the width.
        private static void EmitIopClassifiedWrite(X64Emitter x, long registerFileBase, int classified,
            List<int> toManaged, List<int> toDiscard)
        {
            x.PatchRel32(classified, x.Position);
            x.Cmp32Imm(RAX, 1);
            toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RAX, 2);
            toDiscard.Add(x.JeRel32Placeholder());

            // A timer register: IopTimerNative.Write(class, value, size code).
            x.Cmp32Imm(RAX, 0x20);
            int notTimer = x.JbRel32Placeholder();
            x.MovReg32Reg32(RCX, RAX);
            x.Mov64(RDX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 2);
            x.Add64RegReg(R8, RDX);
            x.Mov32(RDX, R8, 0);                                         // the value
            x.MovReg32Reg32(R8, R9);
            x.Shr32Imm(R8, 4);                                           // 8 -> 0, 16 -> 1, 32 -> 2
            x.MovReg64Imm64(RAX, IopTimerNative.WriteEntry);
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
            x.PatchRel32(notTimer, x.Position);

            // The store's lane: R8D its mask in the register's word, ECX the value in it
            // (a byte at (offset & 3) * 8, a halfword at (offset & 2) * 8, or the word).
            x.MovReg32Reg32(R10, RAX);                                   // R10D = the class
            x.Mov64(RCX, X64Reg.RSP, SavedGprBase);
            x.Mov64(R8, X64Reg.RSP, SavedRt);
            x.And64Imm(R8, 0x1F);
            x.Shl64Imm(R8, 2);
            x.Add64RegReg(R8, RCX);
            x.Mov32(RAX, R8, 0);                                         // EAX = the value
            x.MovReg32Imm32(R8, -1);
            x.Cmp32Imm(R9, 32);
            int lane = x.JeRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.Cmp32Imm(R9, 8);
            int half = x.JnzRel32Placeholder();
            x.And32Imm(RCX, 3);
            x.MovReg32Imm32(R8, 0xFF);
            int shifted = x.JmpRel32Placeholder();
            x.PatchRel32(half, x.Position);
            x.And32Imm(RCX, 2);
            x.MovReg32Imm32(R8, 0xFFFF);
            x.PatchRel32(shifted, x.Position);
            x.Shl32Imm(RCX, 3);
            x.Shl32Cl(R8);
            x.Shl32Cl(RAX);
            x.PatchRel32(lane, x.Position);
            x.And32RegReg(RAX, R8);
            x.MovReg32Reg32(RCX, RAX);                                   // ECX = the value in its lane
            x.And32Imm(RDX, ~3);                                         // the register
            x.MovReg64Imm64(R11, registerFileBase);
            var done = new List<int>();

            // I_STAT acknowledges inside the lane; I_MASK / I_CTRL store the lane
            // (IOP_Intc.CheckInterrupt after either only recomputes IOP_Intc.IRQ, which
            // nothing reads).
            x.Cmp32Imm(R10, 3);
            int notStat = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, R8);
            x.Not32(RAX);
            x.Or32RegReg(RAX, RCX);
            x.Mov32(R9, R11, 0x70);
            x.And32RegReg(R9, RAX);
            x.MovMem32(R11, 0x70, R9);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notStat, x.Position);
            x.Cmp32Imm(R10, 4);
            int notMask = x.JnzRel32Placeholder();
            x.Add64RegReg(R11, RDX);
            x.MovReg32Reg32(RAX, R8);
            x.Not32(RAX);
            x.And32(RAX, R11, 0);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(R11, 0, RAX);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notMask, x.Position);

            // The IOP DMAC's CHCR / DPCR / DPCR2 / DMACEN / DMACINTEN: the lane over the
            // register's word (Dmac_IOP's 8/16-bit merges), to the native DMAC's write.
            x.Cmp32Imm(R10, 7);
            int notDmac = x.JbRel32Placeholder();
            x.MovReg32Reg32(RAX, R8);
            x.Not32(RAX);
            x.Add64RegReg(R11, RDX);
            x.And32(RAX, R11, 0);
            x.Or32RegReg(RAX, RCX);                                      // the merged word
            x.Cmp32Imm(R10, 7);
            int notChcr = x.JnzRel32Placeholder();
            // the channel: 0x088 + 0x10 * ch (0-6), 0x508 + 0x10 * (ch - 7)
            x.MovReg32Reg32(RCX, RDX);
            x.Cmp32Imm(RDX, 0x100);
            int high = x.JaeRel32Placeholder();
            x.Add32Imm(RCX, -0x088);
            x.Shr32Imm(RCX, 4);
            int haveCh = x.JmpRel32Placeholder();
            x.PatchRel32(high, x.Position);
            x.Add32Imm(RCX, -0x508);
            x.Shr32Imm(RCX, 4);
            x.Add32Imm(RCX, 7);
            x.PatchRel32(haveCh, x.Position);
            x.MovReg32Reg32(RDX, RAX);
            x.MovReg64Imm64(RAX, (long)HWController.IopDmacNative.StoreCells);
            x.Mov64(RAX, RAX, 0);
            x.CallReg(RAX);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notChcr, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Imm64(RAX, (long)HWController.IopDmacNative.StoreCells);
            x.Lea32(R10, R10, -7);                                       // 1 DPCR .. 4 DMACINTEN
            x.Mov64BaseIndexScale8(RAX, RAX, R10);
            x.CallReg(RAX);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notDmac, x.Position);

            // DICR / DICR2 (Dmac_IOP.WriteDicr / WriteDicr2 with the lane as the write mask):
            // the lane's control bits store, a set flag bit in it acknowledges its flag; then
            // CheckDmaIrq.
            x.Cmp32Imm(R10, 5);
            int dicr2 = x.JnzRel32Placeholder();
            EmitDicrMerge(x, 0x00F4, 0x7F000000);
            int check = x.JmpRel32Placeholder();
            x.PatchRel32(dicr2, x.Position);
            EmitDicrMerge(x, 0x0574, 0x3F000000);
            x.PatchRel32(check, x.Position);
            EmitIopCheckDmaIrq(x);

            int end = x.Position;
            PatchAll(x, done, end);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(FrameSize);
            x.Ret();
        }

        // R11 = the register file, ECX = the value in its lane, R8D = the lane.
        private static void EmitDicrMerge(X64Emitter x, int offset, int flagMask)
        {
            x.MovReg32Reg32(R9, R8);
            x.And32Imm(R9, 0x00FFFFFF);                                  // the control bits written
            x.Mov32(RAX, R11, offset);
            x.MovReg32Reg32(RDX, R9);
            x.Not32(RDX);
            x.And32RegReg(RAX, RDX);
            x.And32RegReg(R9, RCX);
            x.Or32RegReg(RAX, R9);
            x.MovReg32Reg32(R9, RCX);
            x.And32Imm(R9, flagMask);
            x.Not32(R9);
            x.And32RegReg(RAX, R9);
            x.MovMem32(R11, offset, RAX);
        }

        // Dmac_IOP.CheckDmaIrq, exactly: the DICR / DICR2 master flags (bit 31) from the bus
        // error / force bits and the pending enabled channel flags (DICR2's SIF channels
        // always count), and the DMA interrupt (I_STAT bit 3) when anything is pending and
        // DMACINTEN allows it. DMACINTEN is read from its storage word, which Dmac_IOP keeps
        // written with its field. R11 = the register file.
        private static void EmitIopCheckDmaIrq(X64Emitter x)
        {
            x.Mov32(RAX, R11, 0x00F4);                                   // DICR
            x.Mov32(RCX, R11, 0x0574);                                   // DICR2
            x.Mov32(R8, R11, 0x057C);                                    // DMACINTEN
            x.MovReg32Reg32(RDX, RAX);
            x.Shr32Imm(RDX, 8);
            x.And32RegReg(RDX, RAX);
            x.Shr32Imm(RDX, 16);
            x.And32Imm(RDX, 0x7F);                                       // DICR pending
            x.MovReg32Reg32(R9, RCX);
            x.Shr32Imm(R9, 8);
            x.And32RegReg(R9, RCX);
            x.Shr32Imm(R9, 16);
            x.And32Imm(R9, 0x3F);
            x.MovReg32Reg32(R10, RCX);
            x.Shr32Imm(R10, 24);
            x.And32Imm(R10, 0x0C);
            x.Or32RegReg(R9, R10);                                       // DICR2 pending
            x.And32Imm(RAX, 0x7FFFFFFF);
            x.And32Imm(RCX, 0x7FFFFFFF);
            x.Test32Imm(R8, 1);
            var store = new List<int>();
            store.Add(x.JzRel32Placeholder());

            x.Test32Imm(RAX, 0x8000);
            int setD = x.JnzRel32Placeholder();
            x.Test32Imm(RAX, 0x800000);
            int noD = x.JzRel32Placeholder();
            x.Test32RegReg(RDX, RDX);
            int noD2 = x.JzRel32Placeholder();
            x.PatchRel32(setD, x.Position);
            x.Or32Imm(RAX, unchecked((int)0x80000000u));
            x.PatchRel32(noD, x.Position);
            x.PatchRel32(noD2, x.Position);

            x.Test32Imm(RCX, 0x8000);
            int setE = x.JnzRel32Placeholder();
            x.Test32Imm(RCX, 0x800000);
            int noE = x.JzRel32Placeholder();
            x.Test32RegReg(R9, R9);
            int noE2 = x.JzRel32Placeholder();
            x.PatchRel32(setE, x.Position);
            x.Or32Imm(RCX, unchecked((int)0x80000000u));
            x.PatchRel32(noE, x.Position);
            x.PatchRel32(noE2, x.Position);

            x.Test32Imm(R8, 2);
            store.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(R10, RAX);
            x.Or32RegReg(R10, RCX);
            x.And32Imm(R10, 0x8000);
            x.Or32RegReg(R10, RDX);
            x.Or32RegReg(R10, R9);
            store.Add(x.JzRel32Placeholder());
            x.OrMem32Imm32(R11, 0x0070, 8);                              // I_STAT |= DMA

            PatchAll(x, store, x.Position);
            x.MovMem32(R11, 0x00F4, RAX);
            x.MovMem32(R11, 0x0574, RCX);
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
