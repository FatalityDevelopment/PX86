using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  DMA channel 1 (VIF1)'s start and resume, emitted: the VIF1 walk (the MFIFO drain's
    //  or the source chain's and normal mode's, VIFx86Walk) and the transfer's size for the
    //  VIF/GIF counters. A walk that declines (0, before any write: a GS download, VU1 on its
    //  thread, a start queued behind another...) or hands a tag back (3) runs VIF1's
    //  managed handler and its completion.
    //
    //  Vif1Cells: [0] the MFIFO walk, [1] the source-chain walk, [2] VIF1's run state.
    // ============================================================================
    internal static unsafe partial class DmacNative
    {
        internal static readonly long* Vif1Cells = (long*)NativeMemory.AllocZeroed(4, 8);
        // Vif0Cells: [0] VIF0's walk (its source chain and normal mode).
        internal static readonly long* Vif0Cells = (long*)NativeMemory.AllocZeroed(2, 8);
        private static bool vif0Built;
        private const int VifDirectQwordCount = 0x200;
        private static bool vifBuilt;

        [UnmanagedCallersOnly]
        private static void ManagedHandlerOnly(int channel) => Dmac.instance?.RunHandlerOnlyFromNative(channel);

        internal static void BuildVif1Channel()
        {
            if (vifBuilt)
                return;
            vifBuilt = true;
            var x = new X64Emitter();
            int e = x.Position;
            var managed = new List<int>();
            x.Push(RBX); x.Push(RSI);
            x.SubRspImm32(40);
            x.MovReg64Imm64(RBX, (long)Vif1Cells);
            x.Mov64(RAX, RBX, 8);                                         // the source chain's walk
            x.CmpMem32Imm8(R13, NMfifoDrain, 1);
            int chainWalk = x.JnzRel32Placeholder();
            x.Mov64(RAX, RBX, 0);                                         // the MFIFO drain's
            Here(x, chainWalk);
            x.Test64RegReg(RAX, RAX); managed.Add(x.JzRel32Placeholder());
            x.Mov64(RBX, RBX, 16);
            x.Mov64(RSI, RBX, VifDirectQwordCount);                       // before
            x.CallReg(RAX);
            x.Cmp32Imm(RAX, 1);
            int ran = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 2);
            managed.Add(x.JnzRel32Placeholder());
            Here(x, ran);
            x.MovReg32Reg32(RCX, RAX);
            // RecordVifGifAllAtOnceTransferBytes((DirectQwordCount - before) * 16).
            x.Mov64(RAX, RBX, VifDirectQwordCount);
            x.Sub64RegReg(RAX, RSI);
            x.Shl64Imm(RAX, 4);
            x.Cmp64(RAX, R13, NMaxVifGif);
            int notMax = x.JbeRel32Placeholder();
            x.MovMem64(R13, NMaxVifGif, RAX);
            Here(x, notMax);
            x.Cmp64Imm(RAX, 16384);
            int od1 = x.JaeRel32Placeholder();
            x.Cmp64Imm(RAX, 16384 / 7);
            int notOd = x.JbRel32Placeholder();
            x.AddMem64Imm8(R13, NOd2, 1);
            x.AddMem64Imm8(R13, NOverBudget, 1);
            int recorded = x.JmpRel32Placeholder();
            Here(x, od1);
            x.AddMem64Imm8(R13, NOd1, 1);
            x.AddMem64Imm8(R13, NOverBudget, 1);
            Here(x, notOd, recorded);
            // 2: complete.
            x.Xor32RegReg(RAX, RAX);
            x.Cmp32Imm(RCX, 2);
            int notComplete = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            Here(x, notComplete);
            int done = x.JmpRel32Placeholder();
            Here(x, managed);
            x.MovReg32Imm32(RCX, 1);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, void>)&ManagedHandlerOnly);
            x.CallReg(RAX);
            x.Xor32RegReg(RAX, RAX);
            Here(x, done);
            x.AddRspImm32(40);
            x.Pop(RSI); x.Pop(RBX);
            x.Ret();

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMA1 (VIF1)", new[] { "handler" }, new[] { e });
            HandlerTable[1] = (long)code + e;
        }

        // DMA channel 0 (VIF0), start and resume: VIF0's walk; 2 complete, 1 ran. A walk
        // that declines (0, before any write) or hands a tag back (3) runs the managed
        // handler, which goes on from the handed-back tag, and its completion.
        internal static void BuildVif0Channel()
        {
            if (vif0Built || Vif0Cells[0] == 0)
                return;
            vif0Built = true;
            var x = new X64Emitter();
            int e = x.Position;
            x.SubRspImm32(40);
            x.MovReg64Imm64(RAX, Vif0Cells[0]);
            x.CallReg(RAX);
            x.Cmp32Imm(RAX, 1);
            int ran = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 2);
            int complete = x.JeRel32Placeholder();
            x.Xor32RegReg(RCX, RCX);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int, void>)&ManagedHandlerOnly);
            x.CallReg(RAX);
            Here(x, ran);
            x.Xor32RegReg(RAX, RAX);
            int done = x.JmpRel32Placeholder();
            Here(x, complete);
            x.MovReg32Imm32(RAX, 1);
            Here(x, done);
            x.AddRspImm32(40);
            x.Ret();

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "EE DMA0 (VIF0)", new[] { "handler" }, new[] { e });
            HandlerTable[0] = (long)code + e;
        }
    }
}
