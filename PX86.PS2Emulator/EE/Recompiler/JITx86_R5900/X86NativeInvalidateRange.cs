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

        // Lowest and highest word index ever given a decoded instruction or a block owner, in
        // either EE cache. They only widen: a word inside may hold nothing, a word outside
        // never held anything.
        internal static readonly int* EeCodeBounds = NewEeCodeBounds();

        private static int* NewEeCodeBounds()
        {
            int* bounds = (int*)System.Runtime.InteropServices.NativeMemory.Alloc(8);
            bounds[0] = int.MaxValue;
            bounds[1] = -1;
            return bounds;
        }

        // Per 4 KB page (1024 words) of either EE cache: set once a word in it is given a
        // decoded instruction or a block owner, never cleared. A DMA range invalidation
        // skips every page never set -- DMA buffers -- without touching its 80-byte entries.
        // Only DMA reads it; EE stores do not.
        private const int EeCodePageShift = 10;
        private const int EeCodePageCount = (int)(PX86.PS2Emulator.Memory.RAM.SIZE_EE / 4) >> EeCodePageShift;
        internal static readonly byte* EeCodePages =
            (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)EeCodePageCount);

        private static void WidenEeCodeBounds(int index)
        {
            if (index < EeCodeBounds[0]) EeCodeBounds[0] = index;
            if (index > EeCodeBounds[1]) EeCodeBounds[1] = index;
            if ((uint)index < (uint)(EeCodePageCount << EeCodePageShift))
                EeCodePages[index >> EeCodePageShift] = 1;
        }

        internal static System.ReadOnlySpan<byte> EmitNativeInvalidateRange()
        {
            X64Emitter x = _invalidateRangeEmitter;
            x.Reset();
            int size = ICacheEntrySize;

            x.MovReg64Reg64(X64Reg.R10, X64Reg.RCX);
            x.Cmp32Imm(X64Reg.R8, 0);
            int doneEmpty = x.JleRel32Placeholder();

            // Nothing was ever decoded in this range of words: no entry in it can be valid
            // or own anything, and a DMA buffer costs no walk of its entries.
            x.MovReg64Imm64(X64Reg.R9, (long)EeCodeBounds);
            x.Cmp32(X64Reg.RDX, X64Reg.R9, 4);
            int aboveCode = x.JgRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RDX);
            x.Add32RegReg(X64Reg.RAX, X64Reg.R8);
            x.Sub32Imm(X64Reg.RAX, 1);
            x.Cmp32(X64Reg.RAX, X64Reg.R9, 0);
            int belowCode = x.JlRel32Placeholder();

            // EBX = the word index walked (RBX preserved around the walk).
            x.Push(X64Reg.RBX);
            x.MovReg32Reg32(X64Reg.RBX, X64Reg.RDX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RDX);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Imul64RegImm32(X64Reg.RAX, size);
            x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

            // At each page: a page that never held code is passed over whole.
            int pageCheck = x.Position;
            x.MovReg32Reg32(X64Reg.R9, X64Reg.RBX);
            x.Shr32Imm(X64Reg.R9, EeCodePageShift);
            x.Cmp32Imm(X64Reg.R9, EeCodePageCount);
            int pageOutside = x.JaeRel32Placeholder();
            x.MovReg64Imm64(X64Reg.R11, (long)EeCodePages);
            x.Add64RegReg(X64Reg.R11, X64Reg.R9);
            x.CmpMem8Imm8(X64Reg.R11, 0, 0);
            int pageHasCode = x.JnzRel32Placeholder();
            // R11D = words left in this page, at most the words left to do.
            x.MovReg32Reg32(X64Reg.R9, X64Reg.RBX);
            x.And32Imm(X64Reg.R9, (1 << EeCodePageShift) - 1);
            x.MovReg32Imm32(X64Reg.R11, 1 << EeCodePageShift);
            x.Sub32RegReg(X64Reg.R11, X64Reg.R9);
            x.Cmp32RegReg(X64Reg.R11, X64Reg.R8);
            int pageFits = x.JleRel32Placeholder();
            x.MovReg32Reg32(X64Reg.R11, X64Reg.R8);
            x.PatchRel32(pageFits, x.Position);
            x.Add32RegReg(X64Reg.RBX, X64Reg.R11);
            x.Sub32RegReg(X64Reg.R8, X64Reg.R11);
            x.Imul64RegImm32(X64Reg.R11, size);
            x.Add64RegReg(X64Reg.RAX, X64Reg.R11);
            x.Cmp32Imm(X64Reg.R8, 0);
            x.PatchRel32(x.JgRel32Placeholder(), pageCheck);
            int skippedToEnd = x.JmpRel32Placeholder();
            x.PatchRel32(pageOutside, x.Position);
            x.PatchRel32(pageHasCode, x.Position);

            int wordLoop = x.Position;
            x.Movzx32FromMem8(X64Reg.R9, X64Reg.RAX, ICacheCacheValidOffset);
            x.Cmp32Imm(X64Reg.R9, 0);
            int notValid = x.JzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
            x.PatchRel32(notValid, x.Position);
            // R9 = its owner list, R11D = the owners in it, taken out.
            x.Mov32(X64Reg.R9, X64Reg.RAX, ICacheOwnersAndFlagsOffset);
            x.And32Imm(X64Reg.R9, ~(int)OwnerStore.FlagBits);
            int nextWordIdle = x.JzRel32Placeholder();
            x.Shr32Imm(X64Reg.R9, OwnerStore.OffsetShift);
            x.MovReg64Imm64(X64Reg.R11, (long)EeOwners.Base);
            x.Add64RegReg(X64Reg.R9, X64Reg.R11);
            x.Mov32(X64Reg.R11, X64Reg.R9, OwnerStore.CountOffset);
            x.Cmp32Imm(X64Reg.R11, 0);
            int nextWordNoOwners = x.JleRel32Placeholder();
            x.MovMem32Imm32(X64Reg.R9, OwnerStore.CountOffset, 0);

            // Owner entries are absolute ICache indices; consumed (-1) slots are skipped.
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
            x.Add32Imm(X64Reg.RBX, 1);
            x.Sub32Imm(X64Reg.R8, 1);
            int wordsDone = x.JzRel32Placeholder();
            x.Test32Imm(X64Reg.RBX, (1 << EeCodePageShift) - 1);
            x.PatchRel32(x.JzRel32Placeholder(), pageCheck);
            x.PatchRel32(x.JmpRel32Placeholder(), wordLoop);
            x.PatchRel32(wordsDone, x.Position);
            x.PatchRel32(skippedToEnd, x.Position);
            x.Pop(X64Reg.RBX);

            x.PatchRel32(doneEmpty, x.Position);
            x.PatchRel32(aboveCode, x.Position);
            x.PatchRel32(belowCode, x.Position);
            x.Ret();
            return x.Code.AsSpan();
        }
    }
}
