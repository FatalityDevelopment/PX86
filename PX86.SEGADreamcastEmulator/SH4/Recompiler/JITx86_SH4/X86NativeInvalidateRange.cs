#nullable disable
using System;
using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Native invalidation for writes into system RAM that emitted stores do not make
        // themselves: DMA, loaders, and stores into halfwords that hold code.
        //   ECX = first written halfword index, EDX = halfword count
        // A 4 KB page that never held code is passed over whole, and a halfword that holds no
        // valid instruction and owns nothing costs two loads. Otherwise the halfword's entry is
        // invalidated, its owner list is consumed, and every recorded owner that is still a block
        // head is invalidated. A literal-pool halfword (owned, never an instruction) is marked
        // rewritten: it is data from then on. A running chain leaves after its current
        // instruction, so it never runs replaced code. Leaf; volatile registers only.
        private static delegate* unmanaged<int, int, void> _invalidateRange;

        private static void InitializeNativeInvalidateRange(SH4 cpu)
        {
            X64Emitter x = new X64Emitter();
            int valid = ICacheCacheValidOffset, owners = OffsetOfEntry(nameof(ISA.ICacheEntry.blockOwners));
            int rewritten = OffsetOfEntry(nameof(ISA.ICacheEntry.literalRewritten)), head = OffsetOfEntry(nameof(ISA.ICacheEntry.isBlockHead));

            x.MovReg64Imm64(R10, (long)cpu.ICachePtrs[TLB.REGION_MAIN_RAM]);
            x.Add32RegReg(RDX, RCX);                            // end index
            int loop = x.Position;
            x.Cmp32RegReg(RCX, RDX);
            int done = x.JgeRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.Shr32Imm(RAX, 11);
            x.MovReg64Imm64(R11, (long)Marshal.UnsafeAddrOfPinnedArrayElement(cpu.tlb.codePages, 0));
            x.CmpMem8Imm8BaseIndex(R11, RAX, 0);
            int pageHoldsCode = x.JnzRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.Shl32Imm(RAX, 11);
            x.MovReg32Reg32(RCX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);

            x.PatchRel32(pageHoldsCode, x.Position);
            x.MovReg32Reg32(RAX, RCX);
            x.Shl64Imm(RAX, ICacheEntryShift);
            x.Add64RegReg(RAX, R10);
            x.Add32Imm(RCX, 1);
            x.Mov32(R8, RAX, ICacheOwnerCountOffset);
            x.CmpMem8Imm8(RAX, valid, 0);
            int instruction = x.JnzRel32Placeholder();
            x.Test32RegReg(R8, R8);
            x.PatchRel32(x.JleRel32Placeholder(), loop);        // nothing here
            x.MovMem8Imm8(RAX, rewritten, 1);
            x.PatchRel32(instruction, x.Position);
            x.MovMem8Imm8(RAX, valid, 0);
            x.MovMem32Imm32(RAX, ICacheOwnerCountOffset, 0);
            x.MovReg64Imm64(R11, (long)cpu.runState);
            x.MovMem8Imm8(R11, RunStateChainStopOffset, 1);
            x.Test32RegReg(R8, R8);
            x.PatchRel32(x.JleRel32Placeholder(), loop);
            x.Mov64(R11, RAX, owners);
            int ownerLoop = x.Position;
            x.Mov32(RAX, R11, 0);
            x.Shl64Imm(RAX, ICacheEntryShift);
            x.Add64RegReg(RAX, R10);
            x.CmpMem8Imm8(RAX, head, 0);
            int notHead = x.JzRel32Placeholder();
            x.MovMem8Imm8(RAX, valid, 0);
            x.PatchRel32(notHead, x.Position);
            x.Add64Imm(R11, 4);
            x.Sub32Imm(R8, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), ownerLoop);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(done, x.Position);
            x.Ret();

            byte[] unwind = x.BuildWindowsUnwindInfo();
            IntPtr code = JITx86ExecutableMemory.Allocate(x.Code.ToArray(), unwind);
            JITx86ExecutableMemory.NameRegionLabels(code, "SH4 invalidate range", ["walk"], [0]);
            _invalidateRange = (delegate* unmanaged<int, int, void>)code;
        }
    }
}
