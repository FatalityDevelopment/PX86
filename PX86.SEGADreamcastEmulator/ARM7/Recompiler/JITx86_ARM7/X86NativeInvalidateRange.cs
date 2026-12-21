#nullable disable
using System.Runtime.InteropServices;
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        // Native invalidation of written words.
        //   ECX = first word index, EDX = words
        // A word no code was made of costs one load. Otherwise its entry becomes invalid, its owner
        // list is consumed, and every recorded owner that is still a block head becomes invalid too.
        // Leaf; volatile registers only.
        private static delegate* unmanaged<int, int, void> _invalidateRange;

        private static void InitializeNativeInvalidateRange(ARM7 cpu)
        {
            X64Emitter x = new X64Emitter();
            x.MovReg64Imm64(R10, (long)cpu.ICache);
            x.MovReg64Imm64(R11, (long)CodeWords);
            int loop = x.Position;
            x.Sub32Imm(RDX, 1);
            int done = x.JlRel32Placeholder();
            x.CmpMem8Imm8BaseIndex(R11, RCX, 0);
            int notCode = x.JzRel32Placeholder();
            x.MovMem8Imm8BaseIndex(R11, RCX, 0);
            x.MovReg32Reg32(RAX, RCX);
            x.Shl64Imm(RAX, ICacheEntryShift);
            x.Add64RegReg(RAX, R10);
            x.MovMem8Imm8(RAX, ICacheCacheValidOffset, 0);
            x.Mov64(R8, RAX, ICacheBlockOwnersOffset);
            x.Mov32(R9, RAX, ICacheOwnerCountOffset);
            x.MovMem32Imm32(RAX, ICacheOwnerCountOffset, 0);
            int ownerLoop = x.Position;
            x.Sub32Imm(R9, 1);
            int next = x.JlRel32Placeholder();
            x.Mov32BaseIndexScale4(RAX, R8, R9);
            x.Shl64Imm(RAX, ICacheEntryShift);
            x.Add64RegReg(RAX, R10);
            x.CmpMem8Imm8(RAX, ICacheIsBlockHeadOffset, 0);
            x.PatchRel32(x.JzRel32Placeholder(), ownerLoop);
            x.MovMem8Imm8(RAX, ICacheCacheValidOffset, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), ownerLoop);
            x.PatchRel32(notCode, x.Position);
            x.PatchRel32(next, x.Position);
            x.Add32Imm(RCX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(done, x.Position);
            x.Ret();
            IntPtr code = PlaceImage(x);
            SharedJIT.JITx86ExecutableMemory.NameRegionLabels(code, "ARM7 invalidate range", ["walk"], [0]);
            _invalidateRange = (delegate* unmanaged<int, int, void>)code;
        }
    }
}
