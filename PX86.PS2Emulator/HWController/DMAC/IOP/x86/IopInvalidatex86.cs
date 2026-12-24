using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using IopJit = PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  IOP RAM written by DMA (the DMAC's channels, SIF1): the IOP code cache over what
    //  was written, invalidated -- JITx86_R3000A.InvalidateOverlappingBlocksForWrite over
    //  the range Dmac_IOP.InvalidateIopRange / Sif.InvalidateIopRange give it, emitted.
    //
    //    void Invalidate(uint byteAddress, uint byteCount)   leaf; RAX, RCX, RDX, R8-R11
    //
    //  Per word: cacheValid and the RAM validity map cleared, a block head's code dropped,
    //  and every block head owning the word likewise (the owner list capped at its
    //  store's capacity), then the owner list emptied.
    // ============================================================================
    internal static unsafe class IopInvalidateNative
    {
        internal static long Entry;
        internal static delegate* unmanaged<uint, uint, void> Invalidate;

        internal static void Build(PX86.PS2Emulator.IOP.IOP iop)
        {
            if (Entry != 0 || iop == null)
                return;
            long cache = (long)iop.IOP_RAM_JitCache;
            int words = PX86.PS2Emulator.IOP.IOP.Entries(iop.IOP_RAM_JitCache);
            int size = IopJit.ICacheEntrySize;
            int valid = IopJit.ICacheCacheValidOffset, head = IopJit.ICacheIsBlockHeadOffset;
            int code = IopJit.ICacheX86DelegateOffset;
            const uint ramBytes = 0x00200000u;

            var x = new X64Emitter();
            // ---- the range, wrapped as InvalidateIopRange splits it ----
            int entry = x.Position;
            x.Test32RegReg(RDX, RDX);
            int none = x.JzRel32Placeholder();
            x.Push(RBX); x.Push(RSI); x.Push(RDI);
            x.And32Imm(RCX, (int)(ramBytes - 1));                        // startByte
            x.MovReg32Imm32(RAX, (int)ramBytes);
            x.Sub32RegReg(RAX, RCX);
            x.Cmp32RegReg(RDX, RAX);
            x.Cmovb32RegReg(RAX, RDX);                                   // firstBytes
            x.Sub32RegReg(RDX, RAX);
            x.MovReg32Reg32(RDI, RDX);                                   // the bytes past the wrap
            x.MovReg32Reg32(RSI, RCX);
            x.Shr32Imm(RSI, 2);                                          // first word
            x.Add32Imm(RAX, 3);
            x.Shr32Imm(RAX, 2);
            x.MovReg32Reg32(RBX, RAX);                                   // words
            var calls = new System.Collections.Generic.List<int>();
            calls.Add(x.CallRel32Placeholder());
            x.Test32RegReg(RDI, RDI);
            int noWrap = x.JzRel32Placeholder();
            x.Xor32RegReg(RSI, RSI);
            x.Lea32(RBX, RDI, 3);
            x.Shr32Imm(RBX, 2);
            calls.Add(x.CallRel32Placeholder());
            x.PatchRel32(noWrap, x.Position);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.PatchRel32(none, x.Position);
            x.Ret();

            // ---- words [ESI, ESI + EBX), within RAM ----
            int run = x.Position;
            foreach (int c in calls) x.PatchRel32(c, run);
            x.MovReg64Imm64(R10, cache);
            x.MovReg64Imm64(R11, (long)IopJit.NativeIopRamCacheValidCell);
            x.Mov64(R11, R11, 0);                                        // the validity map (0: none)
            x.MovReg32Reg32(RAX, RSI);
            x.Add32RegReg(RAX, RBX);
            x.Cmp32Imm(RAX, words);
            int inRange = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RBX, words);
            x.Sub32RegReg(RBX, RSI);                                     // clamp to the cache's end
            x.PatchRel32(inRange, x.Position);
            int loop = x.Position;
            x.Test32RegReg(RBX, RBX);
            int done = x.JzRel32Placeholder();
            x.MovReg32Reg32(RAX, RSI);
            x.Imul64RegRegImm32(RAX, RAX, size);
            x.Add64RegReg(RAX, R10);                                     // the word's entry
            x.MovMem8Imm8(RAX, valid, 0);
            x.Test64RegReg(R11, R11);
            int noMap = x.JzRel32Placeholder();
            x.MovMem8Imm8BaseIndex(R11, RSI, 0);
            x.PatchRel32(noMap, x.Position);
            x.Movzx32FromMem8(RCX, RAX, head);
            x.Test32RegReg(RCX, RCX);
            int notHead = x.JzRel32Placeholder();
            x.MovMem64Imm32(RAX, code, 0);
            x.PatchRel32(notHead, x.Position);
            x.Mov32(R8, RAX, IopJit.ICacheOwnersAndFlagsOffset);
            x.And32Imm(R8, ~(int)OwnerStore.FlagBits);
            int next = x.JzRel32Placeholder();
            x.Shr32Imm(R8, OwnerStore.OffsetShift);
            x.MovReg64Imm64(R9, (long)IopJit.IopOwners.Base);
            x.Add64RegReg(R8, R9);
            x.Mov32(R9, R8, OwnerStore.CountOffset);
            x.MovMem32Imm32(R8, OwnerStore.CountOffset, 0);
            x.Test32RegReg(R9, R9);
            int next2 = x.JleRel32Placeholder();
            x.Mov32(RCX, R8, -8);                                        // OwnerStore.Capacity
            x.Cmp32RegReg(R9, RCX);
            x.Cmovg32RegReg(R9, RCX);
            int owner = x.Position;
            x.Test32RegReg(R9, R9);
            int ownersDone = x.JleRel32Placeholder();
            x.Mov32(RCX, R8, 0);
            x.Add64Imm(R8, 4);
            x.Sub32Imm(R9, 1);
            x.Cmp32Imm(RCX, words);                                      // (uint)owner < length (a negative one too)
            x.PatchRel32(x.JaeRel32Placeholder(), owner);
            x.MovReg32Reg32(RDX, RCX);
            x.Imul64RegRegImm32(RDX, RDX, size);
            x.Add64RegReg(RDX, R10);
            x.CmpMem8Imm8(RDX, head, 0);
            x.PatchRel32(x.JeRel32Placeholder(), owner);
            x.MovMem8Imm8(RDX, valid, 0);
            x.MovMem64Imm32(RDX, code, 0);
            x.Test64RegReg(R11, R11);
            x.PatchRel32(x.JzRel32Placeholder(), owner);
            x.MovMem8Imm8BaseIndex(R11, RCX, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), owner);
            x.PatchRel32(ownersDone, x.Position);
            x.PatchRel32(next, x.Position);
            x.PatchRel32(next2, x.Position);
            x.Add32Imm(RSI, 1);
            x.Sub32Imm(RBX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(done, x.Position);
            x.Ret();

            IntPtr p = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(p, "IOP DMA invalidate", new[] { "range", "words" }, new[] { entry, run });
            Entry = (long)p + entry;
            Invalidate = (delegate* unmanaged<uint, uint, void>)Entry;
        }
    }
}
