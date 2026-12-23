using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class SPU2x86
    {
        private const int XA_SpuClock = 0xA0;
        private const int XA_SpuLastClock = 0xA4;
        private const int XA_PlainDmaCounter0 = 0xA8;
        private const int XA_PlainDmaCounter1 = 0xAC;
        private const int XA_AdmaPendingMadr0 = 0xB0;
        private const int XA_AdmaPendingMadr1 = 0xB4;
        private const int XA_AdmaPendingBytes0 = 0xB8;
        private const int XA_AdmaPendingBytes1 = 0xBC;
        private const int XA_AdmaInputPosWrite0 = 0xC0;
        private const int XA_AdmaInputPosWrite1 = 0xC4;
        private const int XA_AdmaDataTransferred0 = 0xC8;
        private const int XA_AdmaDataTransferred1 = 0xCC;
        private const int XA_AdmaFlags = 0xD0;

        private const int AQ_ReadFrame = 0x00;
        private const int AQ_WriteFrame = 0x04;
        private const int AQ_Dropped = 0x08;
        private const int AQ_Pushed = 0x10;

        private const int AdvCore0Attr = 0x019A;
        private const int AdvCore0IrqAddr = 0x019C;
        private const int Core0Admas = 0x01B0;
        private const int Core0Stat = 0x0344;
        private const int AdvCore1Attr = 0x059A;
        private const int AdvCore1IrqAddr = 0x059C;
        private const int Core1Admas = 0x05B0;
        private const int Core1Stat = 0x0744;

        private const int SpuCyclesPerSampleNative = 768;
        private const int SanityMaxDelta = SpuCyclesPerSampleNative * 4800;

        // RCX = source byte offset in IOP RAM, RDX = destination pointer. Exactly 0x200
        // bytes are copied. The loop is only entered at an ADMA half-buffer refill, not per
        // output sample. Source wrap is handled without any managed NativeHelpers call.
        private static void EmitCopyAdmaBlock512(X64Emitter x, SPU2 spu)
        {
            long iopBase = (long)NativeHelpers.IopRamPtr;
            long iopEnd = iopBase + 0x00200000L;

            x.And32Imm(RCX, 0x001FFFFF);
            x.MovReg64Imm64(R10, iopBase);
            x.Add64RegReg(R10, RCX);
            // The block read from IOP RAM (a wrapping one checked to the RAM's end).
            PX86.PS2Emulator.Debugger.MemoryWatches.EmitDmaCheck(x, () => { x.MovReg32Imm32(RDX, 0x200); x.MovReg64Reg64(RCX, R10); }, write: false);

            // Normal DMA blocks do not straddle the 2 MiB IOP-RAM wrap. Make that case a
            // straight, fully unrolled 512-byte copy: no loop counter, pointer bumps or
            // per-dword wrap branch. The emitted body is cold code (~1 KiB) but cuts the
            // dynamic copy path to exactly 128 loads + 128 stores.
            x.MovReg64Imm64(R11, iopEnd - 0x200);
            x.Cmp64RegReg(R10, R11);
            int wrapped = x.JgRel32Placeholder();
            for (int off = 0; off < 0x200; off += 4)
            {
                x.Mov32(RAX, R10, off);
                x.MovMem32(RDX, off, RAX);
            }
            x.Ret();

            // Extremely rare wrap-around block. Keep the exact modulo behavior here rather
            // than burdening every normal copy with 128 wrap comparisons.
            x.PatchRel32(wrapped, x.Position);
            x.MovReg64Imm64(R11, iopEnd);
            x.MovReg32Imm32(R8, 128);

            int loop = x.Position;
            x.Mov32(RAX, R10, 0);
            x.MovMem32(RDX, 0, RAX);
            x.Add64Imm(R10, 4);
            x.Add64Imm(RDX, 4);
            x.Cmp64RegReg(R10, R11);
            int noWrap = x.JlRel32Placeholder();
            x.MovReg64Imm64(R10, iopBase);
            x.PatchRel32(noWrap, x.Position);
            x.Sub32Imm(R8, 1);
            int again = x.JnzRel32Placeholder();
            x.PatchRel32(again, loop);
            x.Ret();
        }

        // One core-specific native AutoDMA refill helper. No arguments; all state is in the
        // authoritative runtime block. At most two 0x100-halfword chunks are copied.
        private static void EmitContinueAdmaNative(X64Emitter x, SPU2 spu, int coreId, int copy512Offset)
        {
            long rt = (long)spu.RuntimeState;
            long regs = (long)spu.REGS8;
            long ram = (long)spu.SPU_RAM8;
            int offMadr = coreId == 0 ? XA_AdmaPendingMadr0 : XA_AdmaPendingMadr1;
            int offBytes = coreId == 0 ? XA_AdmaPendingBytes0 : XA_AdmaPendingBytes1;
            int offPos = coreId == 0 ? XA_AdmaInputPosWrite0 : XA_AdmaInputPosWrite1;
            int offXfer = coreId == 0 ? XA_AdmaDataTransferred0 : XA_AdmaDataTransferred1;
            int admas = coreId == 0 ? Core0Admas : Core1Admas;
            int coreBase = coreId == 0 ? 0x2000 : 0x2400;

            x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14);
            x.MovReg64Imm64(R14, rt);
            x.Mov32(R13, R14, offPos);
            x.Cmp32Imm(R13, (int)Spu2RuntimeState.AdmaNoRefill);
            int work = x.JnzRel32Placeholder();
            x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX); x.Ret();
            x.PatchRel32(work, x.Position);

            x.MovReg64Imm64(R10, regs);
            x.Movzx32FromMem16(RAX, R10, admas);
            x.And32Imm(RAX, 0x0003);
            x.MovMem16FromReg16(R10, admas, RAX);

            // RBX=pending madr, RSI=pending halfwords, RDI=input position, R12=transferred.
            x.MovReg64Imm64(R14, rt);
            x.Mov32(RBX, R14, offMadr);
            x.Mov32(RSI, R14, offBytes);
            x.Mov32(RDI, R14, offPos);
            x.Mov32(R12, R14, offXfer);

            // Up to two fixed-size channel chunks fill a half-buffer. Branching here is
            // cold (once per 128 output positions) and keeps the 48-voice loop untouched.
            for (int chunk = 0; chunk < 2; chunk++)
            {
                x.Cmp32Imm(RSI, 0x100);
                int enough = x.JaeRel32Placeholder();
                int stop = x.JmpRel32Placeholder();
                x.PatchRel32(enough, x.Position);

                int secondStop = -1;
                if (chunk == 1)
                {
                    // Starting at 0x80/0x180 means chunk 0 completed the requested R side;
                    // do not spill into the next half. Starting at 0/0x100 needs L then R.
                    x.Test32Imm(RDI, 0x80);
                    int secondAllowed = x.JnzRel32Placeholder();
                    secondStop = x.JmpRel32Placeholder();
                    x.PatchRel32(secondAllowed, x.Position);
                }

                // target halfword = coreBase + (inputPos & 0x100) + ((inputPos&0x80)?0x200:0)
                x.MovReg32Reg32(R8, RDI);
                x.And32Imm(R8, 0x100);
                x.Add32Imm(R8, coreBase);
                x.Test32Imm(RDI, 0x80);
                int left = x.JzRel32Placeholder();
                x.Add32Imm(R8, 0x200);
                x.PatchRel32(left, x.Position);
                x.Shl32Imm(R8, 1);
                x.MovReg64Imm64(RDX, ram);
                x.Add64RegReg(RDX, R8);
                x.MovReg32Reg32(RCX, RBX);
                EmitNativeCall(x, copy512Offset);

                x.Add32Imm(RBX, 0x200);
                x.And32Imm(RBX, 0x001FFFFF);
                x.Sub32Imm(RSI, 0x100);
                x.Add32Imm(R12, 0x200);
                x.Add32Imm(RDI, 0x80);
                int chunkDone = x.Position;
                x.PatchRel32(stop, chunkDone);
                if (secondStop >= 0) x.PatchRel32(secondStop, chunkDone);
            }

            // Full half-buffer: (inputPos & 0x80)==0 after L+R -> park at 0xffff.
            x.Test32Imm(RDI, 0x80);
            int keepPos = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RDI, (int)Spu2RuntimeState.AdmaNoRefill);
            x.PatchRel32(keepPos, x.Position);

            x.MovMem32(R14, offMadr, RBX);
            x.MovMem32(R14, offBytes, RSI);
            x.MovMem32(R14, offPos, RDI);
            x.MovMem32(R14, offXfer, R12);
            x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.Ret();
        }

        // Native equivalent of CheckAdmaReadIrq(). R8D = MEMIN halfword address.
        private static void EmitCheckAdmaReadIrqNative(X64Emitter x, SPU2 spu)
        {
            long regs = (long)spu.REGS8;
            long rt = (long)spu.RuntimeState;
            x.MovReg32Reg32(R9, R8);
            x.And32Imm(R9, unchecked((int)0xFFFFFDFFu));

            for (int core = 0; core < 2; core++)
            {
                int attr = core == 0 ? AdvCore0Attr : AdvCore1Attr;
                int irqa = core == 0 ? AdvCore0IrqAddr : AdvCore1IrqAddr;
                int eventBit = core == 0 ? 1 : 2;
                x.MovReg64Imm64(R10, regs);
                x.Movzx32FromMem16(RAX, R10, attr);
                x.Test32Imm(RAX, 0x40);
                int enabled = x.JnzRel32Placeholder();
                int next = x.JmpRel32Placeholder();
                x.PatchRel32(enabled, x.Position);
                x.Movzx32FromMem16(RAX, R10, irqa);
                x.Shl32Imm(RAX, 16);
                x.Movzx32FromMem16(R11, R10, irqa + 2);
                x.Or32RegReg(RAX, R11);
                x.And32Imm(RAX, unchecked((int)0xFFFFFDFFu));
                x.Cmp32RegReg(RAX, R9);
                int noHit = x.JnzRel32Placeholder();
                x.MovReg64Imm64(R10, rt);
                x.Mov32(RAX, R10, XR_EventFlags);
                x.Or32Imm(RAX, eventBit);
                x.MovMem32(R10, XR_EventFlags, RAX);
                x.PatchRel32(noHit, x.Position);
                x.PatchRel32(next, x.Position);
            }
        }

        // RCX = refillRead. Core-specific version of AdvanceAdmaInput().
        private static void EmitAdvanceAdmaInputNative(X64Emitter x, SPU2 spu, int coreId, int continueOffset)
        {
            long rt = (long)spu.RuntimeState;
            long regs = (long)spu.REGS8;
            long hwregs = (long)spu.IOP_HW_REGS32;
            int offBytes = coreId == 0 ? XA_AdmaPendingBytes0 : XA_AdmaPendingBytes1;
            int offPos = coreId == 0 ? XA_AdmaInputPosWrite0 : XA_AdmaInputPosWrite1;
            int offXfer = coreId == 0 ? XA_AdmaDataTransferred0 : XA_AdmaDataTransferred1;
            int flag = coreId == 0 ? 1 : 2;
            int completion = coreId == 0 ? 4 : 8;
            int stat = coreId == 0 ? Core0Stat : Core1Stat;
            int attr = coreId == 0 ? AdvCore0Attr : AdvCore1Attr;
            int admas = coreId == 0 ? Core0Admas : Core1Admas;
            int dmaBase = coreId == 0 ? 0x0C0 : 0x500;

            x.Push(RBX); x.Push(R14);
            x.MovReg32Reg32(RBX, RCX); // preserve refillRead across native helper call
            x.MovReg64Imm64(R14, rt);
            x.Mov32(R10, R14, offXfer);
            x.Cmp32Imm(R10, 0);
            int noDrain = x.JzRel32Placeholder();

            // amount=min(dataTransferred,0x180)
            x.MovReg32Reg32(R11, R10);
            x.Cmp32Imm(R11, 0x180);
            int small = x.JleRel32Placeholder();
            x.MovReg32Imm32(R11, 0x180);
            x.PatchRel32(small, x.Position);
            x.Sub32RegReg(R10, R11);
            x.MovMem32(R14, offXfer, R10);

            x.MovReg64Imm64(R9, hwregs);
            x.Mov32(RAX, R9, dmaBase);
            x.Add32RegReg(RAX, R11);
            x.And32Imm(RAX, 0x001FFFFF);
            x.MovMem32(R9, dmaBase, RAX);

            x.Cmp32Imm(R10, 0);
            int notDrained = x.JnzRel32Placeholder();
            x.Mov32(RAX, R14, offBytes);
            x.Cmp32Imm(RAX, 0);
            int notComplete = x.JnzRel32Placeholder();

            // EndSpuDma in place; completion scheduling itself is a cold post-return event.
            x.MovReg64Imm64(R9, regs);
            x.Movzx32FromMem16(RAX, R9, stat);
            x.And32Imm(RAX, unchecked((int)~0x0400));
            x.Movzx32FromMem16(R10, R9, attr);
            x.Test32Imm(R10, 0x0030);
            int noReady = x.JzRel32Placeholder();
            x.Or32Imm(RAX, 0x0080);
            x.PatchRel32(noReady, x.Position);
            x.MovMem16FromReg16(R9, stat, RAX);
            x.Mov32(RAX, R14, XR_EventFlags);
            x.Or32Imm(RAX, completion);
            x.MovMem32(R14, XR_EventFlags, RAX);
            x.PatchRel32(notComplete, x.Position);
            x.PatchRel32(notDrained, x.Position);
            x.PatchRel32(noDrain, x.Position);

            // InputPosWrite toggles at the two half boundaries.
            x.Cmp32Imm(RBX, 0x100);
            int not100 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R14, offPos, 0);
            int posDone = x.JmpRel32Placeholder();
            x.PatchRel32(not100, x.Position);
            x.Cmp32Imm(RBX, 0);
            int not0 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R14, offPos, 0x100);
            x.PatchRel32(not0, x.Position);
            x.PatchRel32(posDone, x.Position);

            // Refill boundaries: 0,80,100,180.
            x.MovReg32Reg32(RAX, RBX);
            x.And32Imm(RAX, 0x7F);
            x.Cmp32Imm(RAX, 0);
            int boundary = x.JzRel32Placeholder();
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(boundary, x.Position);
            x.Mov32(RAX, R14, offBytes);
            x.Cmp32Imm(RAX, 0x100);
            int canFill = x.JaeRel32Placeholder();

            // Insufficient input: only mark underrun when AutoDMA remains enabled.
            x.MovReg64Imm64(R9, regs);
            x.Movzx32FromMem16(R10, R9, admas);
            x.Test32Imm(R10, flag);
            int noUnderrun = x.JzRel32Placeholder();
            x.Or32Imm(R10, unchecked((int)0xFFFC));
            x.MovMem16FromReg16(R9, admas, R10);
            int skipFill = x.JmpRel32Placeholder();
            x.PatchRel32(noUnderrun, x.Position);
            int skipFillDisabled = x.JmpRel32Placeholder();

            x.PatchRel32(canFill, x.Position);
            EmitNativeCall(x, continueOffset);
            x.MovReg64Imm64(R14, rt);
            x.Mov32(RAX, R14, XA_AdmaFlags);
            x.Or32Imm(RAX, flag);
            x.MovMem32(R14, XA_AdmaFlags, RAX);
            x.Mov32(RAX, R14, offBytes);
            x.Cmp32Imm(RAX, 0x100);
            int keepRemainder = x.JaeRel32Placeholder();
            x.MovMem32Imm32(R14, offBytes, 0);
            x.PatchRel32(keepRemainder, x.Position);
            int fillDone = x.Position;
            x.PatchRel32(skipFill, fillDone);
            x.PatchRel32(skipFillDisabled, fillDone);
            x.PatchRel32(done, fillDone);
            x.Pop(R14); x.Pop(RBX);
            x.Ret();
        }

        private static void EmitAcquireAdmaFrameNative(X64Emitter x, SPU2 spu,
            int advance0Offset, int advance1Offset)
        {
            long rt = (long)spu.RuntimeState;
            long ram = (long)spu.SPU_RAM8;

            x.Push(R12); x.Push(R14);
            // read = OutPos & 0x1ff
            x.MovReg64Imm64(R14, rt);
            x.Mov32(R12, R14, XR_OutPos);
            x.And32Imm(R12, 0x1FF);

            // ---------------- core 0 normal input ----------------
            x.MovReg32Reg32(R8, R12);
            x.Add32Imm(R8, 0x2000);
            EmitCheckAdmaReadIrqNative(x, spu);
            x.Mov32(RAX, R14, XR_PlayMode);
            x.Test32Imm(RAX, 2);
            int core0Muted = x.JnzRel32Placeholder();
            x.MovReg32Reg32(R8, R12); x.Add32Imm(R8, 0x2000); x.Shl32Imm(R8, 1);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_Adma0L, RAX);
            x.MovReg32Reg32(R8, R12); x.Add32Imm(R8, 0x2200); x.Shl32Imm(R8, 1);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_Adma0R, RAX);
            int core0ValueDone = x.JmpRel32Placeholder();
            x.PatchRel32(core0Muted, x.Position);
            x.MovMem32Imm32(R14, XR_Adma0L, 0); x.MovMem32Imm32(R14, XR_Adma0R, 0);
            x.PatchRel32(core0ValueDone, x.Position);

            // refillRead = playMode==2 ? read*2 : read (exact managed behavior)
            x.MovReg32Reg32(RCX, R12);
            x.Mov32(RAX, R14, XR_PlayMode);
            x.Cmp32Imm(RAX, 2);
            int noDouble = x.JnzRel32Placeholder();
            x.Shl32Imm(RCX, 1); x.And32Imm(RCX, 0x1FF);
            x.PatchRel32(noDouble, x.Position);
            EmitNativeCall(x, advance0Offset);

            // ---------------- core 1 normal / HiFi input ----------------
            // R14 (RuntimeState*) and R12 (read position) survive AdvanceAdmaInputNative.
            x.Mov32(RAX, R14, XR_PlayMode);
            x.Test32Imm(RAX, 8);
            int normal1 = x.JzRel32Placeholder();

            // HiFi: read=(OutPos*2)&1ff, fetch high halfword of each 32-bit source.
            x.MovReg32Reg32(RCX, R12); x.Shl32Imm(RCX, 1); x.And32Imm(RCX, 0x1FF);
            x.MovReg32Reg32(R8, RCX); x.Add32Imm(R8, 0x2400); x.Shl32Imm(R8, 1); x.Add32Imm(R8, 2);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_CddaL, RAX);
            x.MovReg32Reg32(R8, RCX); x.Add32Imm(R8, 0x2600); x.Shl32Imm(R8, 1); x.Add32Imm(R8, 2);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_CddaR, RAX);
            x.MovMem32Imm32(R14, XR_Adma1L, 0); x.MovMem32Imm32(R14, XR_Adma1R, 0);
            EmitNativeCall(x, advance1Offset);
            int core1Done = x.JmpRel32Placeholder();

            x.PatchRel32(normal1, x.Position);
            x.MovReg32Reg32(R8, R12); x.Add32Imm(R8, 0x2400);
            EmitCheckAdmaReadIrqNative(x, spu);
            x.MovReg32Reg32(R8, R12); x.Add32Imm(R8, 0x2400); x.Shl32Imm(R8, 1);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_Adma1L, RAX);
            x.MovReg32Reg32(R8, R12); x.Add32Imm(R8, 0x2600); x.Shl32Imm(R8, 1);
            x.MovReg64Imm64(R10, ram); x.Add64RegReg(R10, R8); x.Movsx32FromMem16(RAX, R10, 0); x.MovMem32(R14, XR_Adma1R, RAX);
            x.MovMem32Imm32(R14, XR_CddaL, 0); x.MovMem32Imm32(R14, XR_CddaR, 0);
            x.MovReg32Reg32(RCX, R12);
            EmitNativeCall(x, advance1Offset);
            x.PatchRel32(core1Done, x.Position);
            x.Pop(R14); x.Pop(R12); x.Ret();
        }

        private static void EmitNativePcmPush(X64Emitter x, SPU2 spu)
        {
            long q = (long)spu.audio.NativeState;
            long left = (long)spu.audio.LeftPtr;
            long right = (long)spu.audio.RightPtr;
            long rt = (long)spu.RuntimeState;

            x.MovReg64Imm64(R10, q);
            x.Mov32(RAX, R10, AQ_WriteFrame);
            x.Mov32(R8, R10, AQ_ReadFrame);
            x.MovReg32Reg32(R9, RAX);
            x.Sub32RegReg(R9, R8);
            x.Cmp32Imm(R9, AudioBuffer.MaxQueuedFrames);
            int room = x.JlRel32Placeholder();
            x.Mov32(R8, R10, AQ_Dropped); x.Add32Imm(R8, 1); x.MovMem32(R10, AQ_Dropped, R8);
            x.Ret();
            x.PatchRel32(room, x.Position);

            x.MovReg32Reg32(R8, RAX); x.And32Imm(R8, AudioBuffer.FrameMask); x.Shl32Imm(R8, 1);
            x.MovReg64Imm64(R11, left); x.Add64RegReg(R11, R8);
            x.MovReg64Imm64(R9, rt); x.Mov32(RDX, R9, XR_Left); x.MovMem16FromReg16(R11, 0, RDX);
            x.MovReg64Imm64(R11, right); x.Add64RegReg(R11, R8);
            x.Mov32(RDX, R9, XR_Right); x.MovMem16FromReg16(R11, 0, RDX);
            x.Add32Imm(RAX, 1); x.MovMem32(R10, AQ_WriteFrame, RAX);
            x.Mov32(R8, R10, AQ_Pushed); x.Add32Imm(R8, 1); x.MovMem32(R10, AQ_Pushed, R8);
            x.Ret();
        }

        private static void EmitAdvancePlainDmaNative(X64Emitter x, SPU2 spu, int coreId)
        {
            long rt = (long)spu.RuntimeState;
            long regs = (long)spu.REGS8;
            long hwregs = (long)spu.IOP_HW_REGS32;
            int counter = coreId == 0 ? XA_PlainDmaCounter0 : XA_PlainDmaCounter1;
            int stat = coreId == 0 ? Core0Stat : Core1Stat;
            int attr = coreId == 0 ? AdvCore0Attr : AdvCore1Attr;
            int dmaBase = coreId == 0 ? 0x0C0 : 0x500;
            int completion = coreId == 0 ? 4 : 8;

            // EDX = cycles for this Advance call.
            x.MovReg64Imm64(R10, rt);
            x.Mov32(RAX, R10, counter);
            x.Cmp32Imm(RAX, 0);
            int active = x.JgRel32Placeholder();
            x.Ret();
            x.PatchRel32(active, x.Position);
            x.Cmp32RegReg(RAX, RDX);
            int remains = x.JgRel32Placeholder();

            // Expired: counter=0, MADR=TADR, EndSpuDma and queue the cold completion edge.
            x.MovMem32Imm32(R10, counter, 0);
            x.MovReg64Imm64(R11, hwregs);
            x.Mov32(RAX, R11, dmaBase + 0x0C);
            x.MovMem32(R11, dmaBase + 0x00, RAX);
            x.MovReg64Imm64(R11, regs);
            x.Movzx32FromMem16(RAX, R11, stat);
            x.And32Imm(RAX, unchecked((int)~0x0400));
            x.Movzx32FromMem16(R8, R11, attr);
            x.Test32Imm(R8, 0x0030);
            int noReady = x.JzRel32Placeholder();
            x.Or32Imm(RAX, 0x0080);
            x.PatchRel32(noReady, x.Position);
            x.MovMem16FromReg16(R11, stat, RAX);
            x.MovReg64Imm64(R10, rt);
            x.Mov32(RAX, R10, XR_EventFlags); x.Or32Imm(RAX, completion); x.MovMem32(R10, XR_EventFlags, RAX);
            x.Ret();

            x.PatchRel32(remains, x.Position);
            x.Sub32RegReg(RAX, RDX);
            x.MovMem32(R10, counter, RAX);
            x.Ret();
        }

        // RCX=cycles, EAX=event mask. This is the only AdvanceX86 runtime entry.
        private static void EmitAdvanceNative(X64Emitter x, SPU2 spu, int acquireFrameOffset,
            int mixFrameOffset, int pcmPushOffset, int plain0Offset, int plain1Offset)
        {
            long rt = (long)spu.RuntimeState;
            x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14);
            x.MovReg32Reg32(R13, RCX); // original cycles
            x.MovReg64Imm64(R14, rt);

            x.Mov32(RBX, R14, XA_SpuClock);
            x.Add32RegReg(RBX, R13);                 // currentClock
            x.Mov32(RSI, R14, XA_SpuLastClock);
            x.MovReg32Reg32(RDI, RBX);
            x.Sub32RegReg(RDI, RSI);                 // dClocks

            // unsigned wrap guard: if dClocks > uint.MaxValue-15, leave clocks untouched.
            x.Cmp32Imm(RDI, unchecked((int)0xFFFFFFF2u));
            int skipFrames = x.JaeRel32Placeholder();

            // Clamp pathological catch-up to 4800 samples, exactly like TimeUpdate.
            x.Cmp32Imm(RDI, SanityMaxDelta + 1);
            int hugeDelta = x.JaeRel32Placeholder();
            int deltaReady = x.JmpRel32Placeholder();
            x.PatchRel32(hugeDelta, x.Position);
            x.MovReg32Imm32(RDI, SanityMaxDelta);
            x.MovReg32Reg32(RSI, RBX);
            x.Sub32Imm(RSI, SanityMaxDelta);
            x.MovMem32(R14, XA_SpuLastClock, RSI);
            x.PatchRel32(deltaReady, x.Position);

            int frameTest = x.Position;
            x.Cmp32Imm(RDI, SpuCyclesPerSampleNative);
            int frame = x.JaeRel32Placeholder();
            int framesDone = x.JmpRel32Placeholder();
            x.PatchRel32(frame, x.Position);
            EmitNativeCall(x, acquireFrameOffset);
            EmitNativeCall(x, mixFrameOffset);
            EmitNativeCall(x, pcmPushOffset);
            // Private helpers preserve our nonvolatile scheduler registers.
            x.Add32Imm(RSI, SpuCyclesPerSampleNative);
            x.MovMem32(R14, XA_SpuLastClock, RSI);
            x.Sub32Imm(RDI, SpuCyclesPerSampleNative);
            int back = x.JmpRel32Placeholder();
            x.PatchRel32(back, frameTest);
            x.PatchRel32(framesDone, x.Position);
            x.MovMem32(R14, XA_SpuClock, RBX);
            x.PatchRel32(skipFrames, x.Position);

            // Plain DMA timers burn actual IOP cycles, not sample-quantised time.
            x.MovReg32Reg32(RDX, R13); EmitNativeCall(x, plain0Offset);
            x.MovReg32Reg32(RDX, R13); EmitNativeCall(x, plain1Offset);

            x.Mov32(RAX, R14, XR_EventFlags);
            x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.Ret();
        }
    }
}
