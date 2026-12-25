using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class SPU2x86
    {
        private const int Core0Attr = 0x019A;
        private const int Core1Attr = 0x059A;
        private const int Core0IrqAddr = 0x019C;
        private const int Core1IrqAddr = 0x059C;
        private const uint SpuAddrMask = 0x000FFFFFu;
        private const uint SpuRamMask = 0x001FFFFFu;

        // (state, voiceRegs, sampleIndex) -> adjusted sampleIndex
        //
        // Rare path only. It is still 100% emitted x64: address progression, loop/end,
        // IRQ-range probes and ADPCM decode are all native. DecodeBlock is called through
        // an ordinary native CALL using the already-emitted address.
        private static void EmitAdvanceBlock(X64Emitter x, SPU2 spu, int decodeBlockOffset)
        {
            long regsBase = (long)spu.REGS8;
            long ramBase = (long)spu.SPU_RAM8;
            long runtimeBase = (long)spu.RuntimeState;

            x.Push(RBX);
            x.Push(RSI);
            x.Push(RDI);
            x.Push(R12);
            x.Push(R13);
            x.Push(R14);

            x.MovReg64Reg64(R12, RCX); // state
            x.MovReg64Reg64(R13, RDX); // voice regs
            x.MovReg32Reg32(R14, R8);  // sample index

            // sampleIndex -= 28; counter = (counter & 0xFFF) | (sampleIndex << 12)
            x.Sub32Imm(R14, 28);
            x.Mov32(RAX, R12, VoiceOffset.Counter);
            x.And32Imm(RAX, 0xFFF);
            x.MovReg32Reg32(R8, R14);
            x.Shl32Imm(R8, 12);
            x.Or32RegReg(RAX, R8);
            x.MovMem32(R12, VoiceOffset.Counter, RAX);

            // RBX = this voice's six address halfwords.
            EmitLoadAddrRegsPointer(x, regsBase, R12, RBX);

            // NAX raw halfword address.
            EmitReadAddressPair(x, RBX, 2, RAX, R8);
            x.And32Imm(RAX, (int)SpuAddrMask);

            // If LOOP_START was seen and loop-mode is not already fixed, latch NAX as LSA.
            x.Mov32(R8, R12, VoiceOffset.Flags);
            x.Test32Imm(R8, Spu2VoiceState.FlagLoopStart);
            int noLoopStart = x.JzRel32Placeholder();
            x.Test32Imm(R8, Spu2VoiceState.FlagLoopMode);
            int alreadyLoopMode = x.JnzRel32Placeholder();
            {
                x.MovReg32Reg32(R9, RAX);
                x.And32Imm(R9, unchecked((int)0xFFFFFFF8u));
                EmitWriteAddressPair(x, RBX, 1, R9, R10);
            }
            int afterLoopStart = x.Position;
            x.PatchRel32(noLoopStart, afterLoopStart);
            x.PatchRel32(alreadyLoopMode, afterLoopStart);

            // next = ((NAX & ~7) + 8) & 0xFFFFF; NAX = next|1; CurrentAddress = next<<1.
            x.And32Imm(RAX, unchecked((int)0xFFFFFFF8u));
            x.Add32Imm(RAX, 8);
            x.And32Imm(RAX, (int)SpuAddrMask);
            x.MovReg32Reg32(R9, RAX);
            x.Or32Imm(R9, 1);
            EmitWriteAddressPair(x, RBX, 2, R9, R10);

            x.MovReg32Reg32(R10, RAX);
            x.Shl32Imm(R10, 1);
            x.And32Imm(R10, (int)SpuRamMask);
            x.MovMem32(R12, VoiceOffset.CurrentAddress, R10);
            EmitCheckVoiceIrqByteRange(x, R12, R10, 16, regsBase, runtimeBase);

            // LOOP_END: mark ENDX-pending, jump NAX to LSA, optionally stop the voice.
            x.Mov32(R8, R12, VoiceOffset.Flags);
            x.Test32Imm(R8, Spu2VoiceState.FlagLoopEnd);
            int notLoopEnd = x.JzRel32Placeholder();
            {
                x.Or32Imm(R8, Spu2VoiceState.FlagEndReached);
                x.MovMem32(R12, VoiceOffset.Flags, R8);

                EmitReadAddressPair(x, RBX, 1, RAX, R9);
                x.And32Imm(RAX, (int)SpuAddrMask);
                x.MovReg32Reg32(R9, RAX);
                x.Or32Imm(R9, 1);
                EmitWriteAddressPair(x, RBX, 2, R9, R10);

                x.And32Imm(RAX, unchecked((int)0xFFFFFFF8u));
                x.Shl32Imm(RAX, 1);
                x.And32Imm(RAX, (int)SpuRamMask);
                x.MovMem32(R12, VoiceOffset.CurrentAddress, RAX);
                EmitCheckVoiceIrqByteRange(x, R12, RAX, 16, regsBase, runtimeBase);

                x.Mov32(R8, R12, VoiceOffset.Flags);
                x.Test32Imm(R8, Spu2VoiceState.FlagLoop);
                int keepLooping = x.JnzRel32Placeholder();
                {
                    x.Xor32RegReg(RAX, RAX);
                    x.MovMem16FromReg16(R13, RegEnvx, RAX);
                    x.MovMem16FromReg16(R13, RegVolxl, RAX);
                    x.MovMem16FromReg16(R13, RegVolxr, RAX);
                    x.MovMem32Imm32(R12, VoiceOffset.Phase, PhaseEnd);
                    x.MovMem32Imm32(R12, VoiceOffset.CurrentSample, 0);
                    x.MovMem32Imm32(R12, VoiceOffset.OutX, 0);
                    x.Mov32(R8, R12, VoiceOffset.Flags);
                    x.And32Imm(R8, ~Spu2VoiceState.FlagKeyOn);
                    x.MovMem32(R12, VoiceOffset.Flags, R8);
                }
                x.PatchRel32(keepLooping, x.Position);
            }
            x.PatchRel32(notLoopEnd, x.Position);

            // DecodeCurrentBlock: flags from byte 1, IRQ range, then emitted ADPCM decode.
            x.Mov32(R10, R12, VoiceOffset.CurrentAddress);
            x.And32Imm(R10, unchecked((int)0xFFFFFFF0u));

            x.MovReg64Imm64(R9, ramBase);
            x.MovReg32Reg32(RAX, R10);
            x.Add64RegReg(R9, RAX);
            x.Movzx32FromMem8(RAX, R9, 1);

            x.Mov32(R8, R12, VoiceOffset.Flags);
            x.And32Imm(R8, ~(Spu2VoiceState.FlagLoopStart |
                              Spu2VoiceState.FlagLoop |
                              Spu2VoiceState.FlagLoopEnd));

            x.Test32Imm(RAX, 0x01);
            int noEnd = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoopEnd);
            x.PatchRel32(noEnd, x.Position);
            x.Test32Imm(RAX, 0x02);
            int noLoop = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoop);
            x.PatchRel32(noLoop, x.Position);
            x.Test32Imm(RAX, 0x04);
            int noStart = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoopStart);
            x.PatchRel32(noStart, x.Position);
            x.MovMem32(R12, VoiceOffset.Flags, R8);

            EmitCheckVoiceIrqByteRange(x, R12, R10, 16, regsBase, runtimeBase);

            // IRQ range probing uses R10/R11 internally; recover the byte-aligned block
            // address before entering the decoder.
            x.Mov32(R10, R12, VoiceOffset.CurrentAddress);
            x.And32Imm(R10, unchecked((int)0xFFFFFFF0u));
            // A stopped voice plays nothing of the block, and key-on starts from cleared
            // samples and filter history: only the address, flags and IRQ above matter.
            x.Mov32(RAX, R12, VoiceOffset.Phase);
            x.Cmp32Imm(RAX, PhaseOff);
            int stopped0 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, PhaseEnd);
            int stopped1 = x.JeRel32Placeholder();
            x.MovReg64Imm64(RCX, ramBase);
            x.MovReg32Reg32(RDX, R10);
            x.MovReg64Reg64(R8, R12);
            EmitNativeCall(x, decodeBlockOffset);
            x.PatchRel32(stopped0, x.Position);
            x.PatchRel32(stopped1, x.Position);

            x.MovReg32Reg32(RAX, R14);
            x.Pop(R14);
            x.Pop(R13);
            x.Pop(R12);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
            x.Ret();
        }

        private static void EmitLoadAddrRegsPointer(X64Emitter x, long regsBase,
            X64Reg stateReg, X64Reg dst)
        {
            x.MovReg64Imm64(dst, regsBase);
            x.Mov32(RAX, stateReg, VoiceOffset.CoreId);
            x.Cmp32Imm(RAX, 0);
            int core1 = x.JnzRel32Placeholder();
            x.Add64Imm(dst, 0x01C0);
            int coreDone = x.JmpRel32Placeholder();
            x.PatchRel32(core1, x.Position);
            x.Add64Imm(dst, 0x05C0);
            x.PatchRel32(coreDone, x.Position);

            x.Mov32(R8, stateReg, VoiceOffset.VoiceIndex);
            x.MovReg64Reg64(R9, R8);
            x.Shl64Imm(R8, 2); // *4
            x.Shl64Imm(R9, 3); // *8
            x.Add64RegReg(R8, R9); // *12
            x.Add64RegReg(dst, R8);
        }

        private static void EmitReadAddressPair(X64Emitter x, X64Reg addrRegs,
            int pair, X64Reg dst, X64Reg scratch)
        {
            int off = pair * 4;
            x.Movzx32FromMem16(dst, addrRegs, off);
            x.Shl32Imm(dst, 16);
            x.Movzx32FromMem16(scratch, addrRegs, off + 2);
            x.Or32RegReg(dst, scratch);
        }

        private static void EmitWriteAddressPair(X64Emitter x, X64Reg addrRegs,
            int pair, X64Reg value, X64Reg scratch)
        {
            int off = pair * 4;
            x.MovReg32Reg32(scratch, value);
            x.Shr32Imm(scratch, 16);
            x.MovMem16FromReg16(addrRegs, off, scratch);
            x.MovMem16FromReg16(addrRegs, off + 2, value);
        }

        // byteAddr is a SPU-RAM byte address. If either core's enabled IRQA lies in the
        // range, set the voice hit flag and OR the core bit into RuntimeState.EventFlags.
        private static void EmitCheckVoiceIrqByteRange(X64Emitter x, X64Reg stateReg,
            X64Reg byteAddrReg, int byteCount, long regsBase, long runtimeBase)
        {
            x.MovReg32Reg32(R10, byteAddrReg);
            x.Shr32Imm(R10, 1);
            x.And32Imm(R10, (int)SpuAddrMask); // start halfword
            x.MovReg32Reg32(R11, R10);
            x.Add32Imm(R11, (byteCount + 1) >> 1);
            x.And32Imm(R11, (int)SpuAddrMask); // end halfword, exclusive

            EmitCheckOneCoreIrqRange(x, stateReg, R10, R11, 0,
                Core0Attr, Core0IrqAddr, regsBase, runtimeBase);
            EmitCheckOneCoreIrqRange(x, stateReg, R10, R11, 1,
                Core1Attr, Core1IrqAddr, regsBase, runtimeBase);
        }

        private static void EmitCheckOneCoreIrqRange(X64Emitter x, X64Reg stateReg,
            X64Reg startReg, X64Reg endReg, int coreId, int attrOff, int irqOff,
            long regsBase, long runtimeBase)
        {
            x.MovReg64Imm64(R8, regsBase);
            x.Movzx32FromMem16(RAX, R8, attrOff);
            x.Test32Imm(RAX, 0x0040);
            int noHit0 = x.JzRel32Placeholder();

            x.Movzx32FromMem16(R9, R8, irqOff);
            x.Shl32Imm(R9, 16);
            x.Movzx32FromMem16(RAX, R8, irqOff + 2);
            x.Or32RegReg(R9, RAX);
            x.And32Imm(R9, (int)SpuAddrMask);

            x.Cmp32RegReg(startReg, endReg);
            int wrap = x.JgRel32Placeholder();

            // non-wrapped: irq >= start && irq < end
            x.Cmp32RegReg(R9, startReg);
            int noHit1 = x.JlRel32Placeholder();
            x.Cmp32RegReg(R9, endReg);
            int noHit2 = x.JgeRel32Placeholder();
            int doHit = x.JmpRel32Placeholder();

            // wrapped: irq >= start || irq < end
            x.PatchRel32(wrap, x.Position);
            x.Cmp32RegReg(R9, startReg);
            int wrapHit0 = x.JgeRel32Placeholder();
            x.Cmp32RegReg(R9, endReg);
            int noHit3 = x.JgeRel32Placeholder();
            int wrapHit1 = x.JmpRel32Placeholder();

            int hit = x.Position;
            x.PatchRel32(doHit, hit);
            x.PatchRel32(wrapHit0, hit);
            x.PatchRel32(wrapHit1, hit);

            x.Mov32(RAX, stateReg, VoiceOffset.Flags);
            x.Or32Imm(RAX, Spu2VoiceState.FlagHitIrqAddress);
            x.MovMem32(stateReg, VoiceOffset.Flags, RAX);

            x.MovReg64Imm64(R8, runtimeBase);
            x.Mov32(RAX, R8, 0x00);
            x.Or32Imm(RAX, 1 << coreId);
            x.MovMem32(R8, 0x00, RAX);

            int done = x.Position;
            x.PatchRel32(noHit0, done);
            x.PatchRel32(noHit1, done);
            x.PatchRel32(noHit2, done);
            x.PatchRel32(noHit3, done);
        }

        // (state) -> void. Shared native helper used by KON and block advance.
        private static void EmitDecodeCurrentBlock(X64Emitter x, SPU2 spu,
            int decodeBlockOffset)
        {
            long regsBase = (long)spu.REGS8;
            long ramBase = (long)spu.SPU_RAM8;
            long runtimeBase = (long)spu.RuntimeState;

            // Preserve the nonvolatile registers used by this emitted routine.
            x.Push(RBX);
            x.Push(R12);
            x.MovReg64Reg64(R12, RCX);

            x.Mov32(R10, R12, VoiceOffset.CurrentAddress);
            x.And32Imm(R10, unchecked((int)0xFFFFFFF0u));

            x.MovReg64Imm64(R9, ramBase);
            x.MovReg32Reg32(RAX, R10);
            x.Add64RegReg(R9, RAX);
            x.Movzx32FromMem8(RAX, R9, 1);

            x.Mov32(R8, R12, VoiceOffset.Flags);
            x.And32Imm(R8, ~(Spu2VoiceState.FlagLoopStart |
                              Spu2VoiceState.FlagLoop |
                              Spu2VoiceState.FlagLoopEnd));
            x.Test32Imm(RAX, 0x01);
            int noEnd = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoopEnd);
            x.PatchRel32(noEnd, x.Position);
            x.Test32Imm(RAX, 0x02);
            int noLoop = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoop);
            x.PatchRel32(noLoop, x.Position);
            x.Test32Imm(RAX, 0x04);
            int noStart = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagLoopStart);
            x.PatchRel32(noStart, x.Position);
            x.MovMem32(R12, VoiceOffset.Flags, R8);

            EmitCheckVoiceIrqByteRange(x, R12, R10, 16, regsBase, runtimeBase);

            // IRQ range probing uses R10/R11 internally; recover the byte-aligned block
            // address before entering the decoder.
            x.Mov32(R10, R12, VoiceOffset.CurrentAddress);
            x.And32Imm(R10, unchecked((int)0xFFFFFFF0u));
            x.MovReg64Imm64(RCX, ramBase);
            x.MovReg32Reg32(RDX, R10);
            x.MovReg64Reg64(R8, R12);
            EmitNativeCall(x, decodeBlockOffset);

            x.Pop(R12);
            x.Pop(RBX);
            x.Ret();
        }

        // (state, regs) -> void. Complete native KON path, including initial ADPCM decode.
        private static void EmitKeyOnVoice(X64Emitter x, SPU2 spu,
            int decodeCurrentOffset)
        {
            long regsBase = (long)spu.REGS8;

            // Preserve the nonvolatile registers used by this emitted routine.
            x.Push(RBX);
            x.Push(R12);
            x.Push(R13);
            x.Push(R14);
            x.MovReg64Reg64(R12, RCX);
            x.MovReg64Reg64(R13, RDX);

            // Preserve Noise/Modulated and unrelated flags, but reset all playback/loop
            // state exactly like SPU2Voice.KeyOnVoice().
            x.Mov32(RAX, R12, VoiceOffset.Flags);
            x.Or32Imm(RAX, Spu2VoiceState.FlagKeyOn);
            x.And32Imm(RAX, ~(Spu2VoiceState.FlagEndReached |
                              Spu2VoiceState.FlagHitIrqAddress |
                              Spu2VoiceState.FlagLoopStart |
                              Spu2VoiceState.FlagLoop |
                              Spu2VoiceState.FlagLoopEnd |
                              Spu2VoiceState.FlagLoopMode));
            x.MovMem32(R12, VoiceOffset.Flags, RAX);

            x.MovMem32Imm32(R12, VoiceOffset.Hist1, 0);
            x.MovMem32Imm32(R12, VoiceOffset.Hist2, 0);
            x.MovMem32Imm32(R12, VoiceOffset.Counter, 0);
            x.MovMem32Imm32(R12, VoiceOffset.PreviousSampleIndex, 0);
            x.MovMem32Imm32(R12, VoiceOffset.CurrentSample, 0);
            x.MovMem32Imm32(R12, VoiceOffset.OutX, 0);

            // Clear the 28 decoded shorts as 14 dwords and the 4 interpolation history ints.
            for (int off = 0; off < 56; off += 4)
                x.MovMem32Imm32(R12, VoiceOffset.DecodedBlock + off, 0);
            for (int off = 0; off < 16; off += 4)
                x.MovMem32Imm32(R12, VoiceOffset.SampleHistory + off, 0);

            // AddrRegs pair0 = SSA. Align to an 8-halfword ADPCM block.
            EmitLoadAddrRegsPointer(x, regsBase, R12, RBX);
            EmitReadAddressPair(x, RBX, 0, RAX, R8);
            x.And32Imm(RAX, (int)SpuAddrMask);
            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 7);
            x.Cmp32Imm(R8, 0);
            int aligned = x.JzRel32Placeholder();
            x.Add32Imm(RAX, 7);
            x.And32Imm(RAX, unchecked((int)0xFFFFFFF8u));
            x.And32Imm(RAX, (int)SpuAddrMask);
            x.PatchRel32(aligned, x.Position);

            x.MovReg32Reg32(R9, RAX);
            x.Or32Imm(R9, 1);
            EmitWriteAddressPair(x, RBX, 2, R9, R10);
            x.Shl32Imm(RAX, 1);
            x.And32Imm(RAX, (int)SpuRamMask);
            x.MovMem32(R12, VoiceOffset.CurrentAddress, RAX);

            // sustainLevel = min((((ADSR1 & 0xF)+1) << 11), 0x7FFF)
            x.Movzx32FromMem16(RAX, R13, 0x06);
            x.And32Imm(RAX, 0x0F);
            x.Add32Imm(RAX, 1);
            x.Shl32Imm(RAX, 11);
            x.MovReg32Imm32(R8, 0x7FFF);
            x.Cmp32RegReg(RAX, R8);
            x.Cmovg32RegReg(RAX, R8);
            x.MovMem32(R12, VoiceOffset.AdsrSustainLevel, RAX);

            // EmitCalculateAdsrValues uses R12 as scratch, so preserve the state pointer
            // in RBX now that the address-register work is finished.
            x.MovReg64Reg64(RBX, R12);
            x.MovReg64Reg64(RCX, R12);
            x.MovReg64Reg64(RDX, R13);
            EmitLoadAttackNative(x);

            x.MovReg64Reg64(RCX, RBX);
            EmitNativeCall(x, decodeCurrentOffset);

            x.Pop(R14);
            x.Pop(R13);
            x.Pop(R12);
            x.Pop(RBX);
            x.Ret();
        }

        // (state, regs) -> void. Complete native KOFF path.
        private static void EmitKeyOffVoice(X64Emitter x)
        {
            x.Push(R12);
            x.Mov32(RAX, RCX, VoiceOffset.Flags);
            x.Test32Imm(RAX, Spu2VoiceState.FlagKeyOn);
            int alreadyOff = x.JzRel32Placeholder();
            EmitLoadReleaseNative(x);
            x.PatchRel32(alreadyOff, x.Position);
            x.Pop(R12);
            x.Ret();
        }
    }
}
