using PX86;
namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // Native bulk invalidation for DMA writes into EE memory: the native store footer's
        // contract (EmitNativeInvalidationFooter) applied over a word range, called once per
        // bulk copy by the native copiers (NativeBuilder.BuildMemoryCopyToEe tail-jumps here).
        //   RCX = ICacheEntry* base of the cache owning the written memory
        //   EDX = first written word index, R8D = word count
        // A word that holds no valid instruction and owns nothing costs two loads. Otherwise:
        // the word's entry is invalidated, its owner list is consumed, and every recorded owner
        // that is still a block head is invalidated. Leaf; volatile registers only.
        private static readonly X64Emitter _invalidateRangeEmitter = new X64Emitter();

        internal static System.ReadOnlySpan<byte> EmitNativeInvalidateRange()
        {
            X64Emitter x = _invalidateRangeEmitter;
            x.Reset();
            int size = ICacheEntrySize;

            x.MovReg64Reg64(X64Reg.R10, X64Reg.RCX);
            x.Cmp32Imm(X64Reg.R8, 0);
            int doneEmpty = x.JleRel32Placeholder();

            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RDX);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Imul64RegImm32(X64Reg.RAX, size);
            x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

            int wordLoop = x.Position;
            x.Movzx32FromMem8(X64Reg.R9, X64Reg.RAX, ICacheCacheValidOffset);
            x.Mov32(X64Reg.R11, X64Reg.RAX, ICacheOwnerCountOffset);
            x.Cmp32Imm(X64Reg.R9, 0);
            int invalidate = x.JnzRel32Placeholder();
            x.Cmp32Imm(X64Reg.R11, 0);
            int nextWordIdle = x.JleRel32Placeholder();

            x.PatchRel32(invalidate, x.Position);
            x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
            x.MovMem32Imm32(X64Reg.RAX, ICacheOwnerCountOffset, 0);
            x.Cmp32Imm(X64Reg.R11, 0);
            int nextWordNoOwners = x.JleRel32Placeholder();

            // Owner entries are absolute ICache indices; consumed (-1) slots are skipped.
            x.Mov64(X64Reg.R9, X64Reg.RAX, ICacheBlockOwnersOffset);
            int ownerLoop = x.Position;
            x.Mov32(X64Reg.RDX, X64Reg.R9, 0);
            x.Cmp32Imm(X64Reg.RDX, -1);
            int skipOwner = x.JleRel32Placeholder();
            x.Movsxd32To64(X64Reg.RDX, X64Reg.RDX);
            x.Imul64RegImm32(X64Reg.RDX, size);
            x.Add64RegReg(X64Reg.RDX, X64Reg.R10);
            x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RDX, ICacheIsBlockHeadOffset);
            x.Cmp32Imm(X64Reg.RCX, 0);
            int notHead = x.JzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.RDX, ICacheCacheValidOffset, 0);
            x.PatchRel32(notHead, x.Position);
            x.PatchRel32(skipOwner, x.Position);
            x.Add64Imm(X64Reg.R9, 4);
            x.Sub32Imm(X64Reg.R11, 1);
            int ownerBack = x.JnzRel32Placeholder();
            x.PatchRel32(ownerBack, ownerLoop);

            x.PatchRel32(nextWordIdle, x.Position);
            x.PatchRel32(nextWordNoOwners, x.Position);
            x.Add64Imm(X64Reg.RAX, size);
            x.Sub32Imm(X64Reg.R8, 1);
            int wordBack = x.JnzRel32Placeholder();
            x.PatchRel32(wordBack, wordLoop);

            x.PatchRel32(doneEmpty, x.Position);
            x.Ret();
            return x.Code.AsSpan();
        }
    }
}
