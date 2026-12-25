using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class SPU2x86
    {
        private const int XR_EventFlags = 0x00;
        private const int XR_OutPos = 0x04;
        private const int XR_Noise0 = 0x08;
        private const int XR_Noise1 = 0x0C;
        private const int XR_Core0DryL = 0x10;
        private const int XR_Core0DryR = 0x14;
        private const int XR_Core0WetL = 0x18;
        private const int XR_Core0WetR = 0x1C;
        private const int XR_Core1DryL = 0x20;
        private const int XR_Core1DryR = 0x24;
        private const int XR_Core1WetL = 0x28;
        private const int XR_Core1WetR = 0x2C;
        private const int XR_KeyOn0 = 0x30;
        private const int XR_KeyOn1 = 0x34;
        private const int XR_KeyOff0 = 0x38;
        private const int XR_KeyOff1 = 0x3C;

        private const int CoreVoiceDryL = 0x00;
        private const int CoreVoiceDryR = 0x04;
        private const int CoreVoiceWetL = 0x08;
        private const int CoreVoiceWetR = 0x0C;

        private static void EmitMixAllVoices(X64Emitter x, SPU2 spu, long gaussBase,
            int sampleVoiceOffset, int keyOnOffset, int keyOffOffset)
        {
            x.Push(RBP); // RuntimeState* pinned for the complete batch
            x.Push(RBX); // dry L
            x.Push(RSI); // dry R
            x.Push(RDI); // wet L
            x.Push(R12); // wet R
            x.Push(R13); // voice-state cursor
            x.Push(R14); // voice-reg cursor
            x.Push(R15); // Gaussian row base pinned for SampleVoice
            x.MovReg64Imm64(RBP, (long)spu.RuntimeState);
            x.MovReg64Imm64(R15, gaussBase);

            // Match TimeUpdate ordering exactly: core0 KOFF/KON, then core1 KOFF/KON.
            EmitApplyKeyMask(x, spu, 0, XR_KeyOff0, keyOffOffset, false);
            EmitApplyKeyMask(x, spu, 0, XR_KeyOn0, keyOnOffset, true);
            EmitApplyKeyMask(x, spu, 1, XR_KeyOff1, keyOffOffset, false);
            EmitApplyKeyMask(x, spu, 1, XR_KeyOn1, keyOnOffset, true);

            EmitMixOneCore(x, spu, sampleVoiceOffset, 0);
            EmitMixOneCore(x, spu, sampleVoiceOffset, 1);

            x.Pop(R15);
            x.Pop(R14);
            x.Pop(R13);
            x.Pop(R12);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
            x.Pop(RBP);
            x.Ret();
        }

        private static void EmitApplyKeyMask(X64Emitter x, SPU2 spu, int coreId,
            int runtimeMaskOffset, int targetOffset, bool clearEndx)
        {
            long runtimeBase = (long)spu.RuntimeState;
            long voiceBase = (long)(spu.VoiceStates + (coreId * SPU2Core.VoiceCount));
            long voiceRegsBase = (long)spu.REGS8 + (coreId == 0 ? 0x0000 : 0x0400);

            // Key events are sparse. A zero mask is overwhelmingly common, so bypass all
            // 24 per-voice TESTs in that case. RBP is the pinned RuntimeState* and RBX can
            // hold the mask because voice accumulators are initialized only after KON/KOFF.
            x.Mov32(RBX, RBP, runtimeMaskOffset);
            x.Cmp32Imm(RBX, 0);
            int maskDone = x.JzRel32Placeholder();
            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                x.Test32Imm(RBX, 1 << i);
                int skip = x.JzRel32Placeholder();
                if (clearEndx)
                {
                    int endxOff = coreId == 0 ? 0x0340 : 0x0740;
                    int halfOff = i < 16 ? endxOff : endxOff + 2;
                    int endxBit = 1 << (i & 15);
                    x.MovReg64Imm64(R10, (long)spu.REGS8);
                    x.Movzx32FromMem16(RAX, R10, halfOff);
                    x.And32Imm(RAX, ~endxBit);
                    x.MovMem16FromReg16(R10, halfOff, RAX);
                }

                x.MovReg64Imm64(RCX, voiceBase + (i * 0xC0));
                x.MovReg64Imm64(RDX, voiceRegsBase + (i * 0x10));
                EmitNativeCall(x, targetOffset);
                x.PatchRel32(skip, x.Position);
            }
            x.MovMem32Imm32(RBP, runtimeMaskOffset, 0);
            x.PatchRel32(maskDone, x.Position);
        }

        // Deliberately unrolled at build time. The body itself is tiny because the heavy
        // sample routine is a native CALL. This removes loop-index/bit-generation work and
        // leaves each gate test as TEST mask,imm32.
        private static void EmitMixOneCore(X64Emitter x, SPU2 spu,
            int sampleVoiceOffset, int coreId)
        {
            long runtimeBase = (long)spu.RuntimeState;
            long regsBase = (long)spu.REGS8;
            long ramBase = (long)spu.SPU_RAM8;
            long coreState = (long)(spu.CoreStates + coreId);
            long voiceBase = (long)(spu.VoiceStates + (coreId * SPU2Core.VoiceCount));
            long voiceRegsBase = regsBase + (coreId == 0 ? 0x0000 : 0x0400);

            int noiseOff = coreId == 0 ? XR_Noise0 : XR_Noise1;
            int resultDryL = coreId == 0 ? XR_Core0DryL : XR_Core1DryL;
            int resultDryR = coreId == 0 ? XR_Core0DryR : XR_Core1DryR;
            int resultWetL = coreId == 0 ? XR_Core0WetL : XR_Core1WetL;
            int resultWetR = coreId == 0 ? XR_Core0WetR : XR_Core1WetR;

            x.Xor32RegReg(RBX, RBX);
            x.Xor32RegReg(RSI, RSI);
            x.Xor32RegReg(RDI, RDI);
            x.Xor32RegReg(R12, R12);
            x.MovReg64Imm64(R13, voiceBase);
            x.MovReg64Imm64(R14, voiceRegsBase);

            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                // A stopped voice between block crossings, neither volume sweeping, its pitch
                // its own: what SampleVoice does for it is these stores and the cursor.
                var sampled = new System.Collections.Generic.List<int>();
                x.Mov32(RAX, R13, VoiceOffset.Flags);
                x.Test32Imm(RAX, Spu2VoiceState.FlagHitIrqAddress | Spu2VoiceState.FlagKeyOn |
                    Spu2VoiceState.FlagEndReached | Spu2VoiceState.FlagModulated);
                sampled.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R13, VoiceOffset.Phase);
                x.Cmp32Imm(RAX, PhaseEnd);
                int stopped = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, PhaseOff);
                sampled.Add(x.JnzRel32Placeholder());
                x.PatchRel32(stopped, x.Position);
                x.Movzx32FromMem16(RAX, R13, VoiceOffset.VolLReg);
                x.Movzx32FromMem16(RCX, R13, VoiceOffset.VolRReg);
                x.Or32RegReg(RAX, RCX);
                x.Test32Imm(RAX, 0x8000);
                sampled.Add(x.JnzRel32Placeholder());
                x.Mov32(R8, R13, VoiceOffset.Counter);
                x.Cmp32Imm(R8, 28 << 12);
                sampled.Add(x.JaeRel32Placeholder());
                x.Movzx32FromMem16(RAX, R14, RegPitch);
                x.And32Imm(RAX, 0x3FFF);
                x.Add32RegReg(R8, RAX);
                x.MovMem32(R13, VoiceOffset.Counter, R8);
                x.Xor32RegReg(RAX, RAX);
                x.MovMem32(R13, VoiceOffset.OutX, RAX);
                x.MovMem16FromReg16(R14, RegEnvx, RAX);
                x.Mov32(RAX, R13, VoiceOffset.VolLValue);
                x.MovMem16FromReg16(R14, RegVolxl, RAX);
                x.Mov32(RAX, R13, VoiceOffset.VolRValue);
                x.MovMem16FromReg16(R14, RegVolxr, RAX);
                int voiceDone = x.JmpRel32Placeholder();
                foreach (int j in sampled) x.PatchRel32(j, x.Position);

                // SampleVoice(state, regs, noise, previousOut). Every call target is raw
                // emitted x64. R13/R14 and all four accumulators are nonvolatile and the
                // sample routine preserves them.
                x.MovReg64Reg64(RCX, R13);
                x.MovReg64Reg64(RDX, R14);
                x.Mov32(R8, RBP, noiseOff);
                if (i == 0)
                    x.MovReg32Imm32(R9, int.MinValue);
                else
                    x.Mov32(R9, R13, VoiceOffset.OutX - 0xC0);

                EmitNativeCall(x, sampleVoiceOffset);

                // A voice whose output is 0 adds 0 to every bus (sample * VOLX >> 15): most
                // of the 48 are stopped, still sampled for their address, ENDX and IRQ.
                x.Cmp32Imm(RAX, 0);
                int silent = x.JzRel32Placeholder();

                // Four routing tests share one core-state base load. This is in the 2.3M
                // voice-update/sec loop, so do not reload a 64-bit absolute pointer for
                // every individual dry/wet test.
                x.MovReg64Imm64(R10, coreState);

                // left = sample * VOLXL >> 15
                x.Movsx32FromMem16(R8, R14, RegVolxl);
                x.Imul32RegReg(R8, RAX);
                x.Sar32Imm(R8, 15);
                EmitAccumulateGateLoaded(x, CoreVoiceDryL, 1 << i, RBX, R8);
                EmitAccumulateGateLoaded(x, CoreVoiceWetL, 1 << i, RDI, R8);

                // right = sample * VOLXR >> 15
                x.Movsx32FromMem16(R8, R14, RegVolxr);
                x.Imul32RegReg(R8, RAX);
                x.Sar32Imm(R8, 15);
                EmitAccumulateGateLoaded(x, CoreVoiceDryR, 1 << i, RSI, R8);
                EmitAccumulateGateLoaded(x, CoreVoiceWetR, 1 << i, R12, R8);
                x.PatchRel32(silent, x.Position);

                EmitNativeEndx(x, regsBase, R13, coreId, i);
                x.PatchRel32(voiceDone, x.Position);

                if (i == 1 || i == 3)
                    EmitVoiceTapWrite(x, regsBase, ramBase, runtimeBase, R13, coreId, i);

                if (i != SPU2Core.VoiceCount - 1)
                {
                    x.Add64Imm(R13, 0xC0);
                    x.Add64Imm(R14, 0x10);
                }
            }

            x.MovMem32(RBP, resultDryL, RBX);
            x.MovMem32(RBP, resultDryR, RSI);
            x.MovMem32(RBP, resultWetL, RDI);
            x.MovMem32(RBP, resultWetR, R12);
        }

        // R10 already holds the current Spu2CoreState*. Keep that base live across all
        // four routing tests for a voice; only R11 is scratch here.
        private static void EmitAccumulateGateLoaded(X64Emitter x,
            int gateOffset, int bit, X64Reg accumulator, X64Reg value)
        {
            x.Mov32(R11, R10, gateOffset);
            x.Test32Imm(R11, bit);
            int disabled = x.JzRel32Placeholder();
            x.Add32RegReg(accumulator, value);
            x.PatchRel32(disabled, x.Position);
        }

        private static void EmitNativeEndx(X64Emitter x, long regsBase,
            X64Reg stateReg, int coreId, int voice)
        {
            x.Mov32(R10, stateReg, VoiceOffset.Flags);
            x.Test32Imm(R10, Spu2VoiceState.FlagEndReached);
            int noEnd = x.JzRel32Placeholder();

            int endxOff = coreId == 0 ? 0x0340 : 0x0740;
            int halfOff = voice < 16 ? endxOff : endxOff + 2;
            int bit = 1 << (voice & 15);

            x.MovReg64Imm64(R11, regsBase);
            x.Movzx32FromMem16(RAX, R11, halfOff);
            x.Or32Imm(RAX, bit);
            x.MovMem16FromReg16(R11, halfOff, RAX);

            x.And32Imm(R10, ~Spu2VoiceState.FlagEndReached);
            x.MovMem32(stateReg, VoiceOffset.Flags, R10);
            x.PatchRel32(noEnd, x.Position);
        }

        private static void EmitVoiceTapWrite(X64Emitter x, long regsBase, long ramBase,
            long runtimeBase, X64Reg stateReg, int coreId, int voice)
        {
            uint baseHalfword;
            if (coreId == 0)
                baseHalfword = voice == 1 ? 0x0400u : 0x0600u;
            else
                baseHalfword = voice == 1 ? 0x0C00u : 0x0E00u;

            x.MovReg64Imm64(R10, runtimeBase);
            x.Mov32(R8, R10, XR_OutPos);
            x.Add32Imm(R8, (int)baseHalfword); // halfword address

            EmitCheckMixerIrqHalfword(x, R8, regsBase, runtimeBase);

            x.Mov32(R11, stateReg, VoiceOffset.OutX);
            EmitClamp16(x, R11, RAX);
            x.Shl32Imm(R8, 1);
            x.And32Imm(R8, (int)SpuRamMask);
            x.MovReg64Imm64(R10, ramBase);
            x.Add64RegReg(R10, R8);
            x.MovMem16FromReg16(R10, 0, R11);
        }

        private static void EmitCheckMixerIrqHalfword(X64Emitter x, X64Reg addrReg,
            long regsBase, long runtimeBase)
        {
            EmitCheckOneCoreExactIrq(x, addrReg, 0, Core0Attr, Core0IrqAddr,
                regsBase, runtimeBase);
            EmitCheckOneCoreExactIrq(x, addrReg, 1, Core1Attr, Core1IrqAddr,
                regsBase, runtimeBase);
        }

        private static void EmitCheckOneCoreExactIrq(X64Emitter x, X64Reg addrReg,
            int coreId, int attrOff, int irqOff, long regsBase, long runtimeBase)
        {
            x.MovReg64Imm64(R10, regsBase);
            x.Movzx32FromMem16(RAX, R10, attrOff);
            x.Test32Imm(RAX, 0x0040);
            int disabled = x.JzRel32Placeholder();

            x.Movzx32FromMem16(R9, R10, irqOff);
            x.Shl32Imm(R9, 16);
            x.Movzx32FromMem16(RAX, R10, irqOff + 2);
            x.Or32RegReg(R9, RAX);
            x.And32Imm(R9, (int)SpuAddrMask);
            x.Cmp32RegReg(R9, addrReg);
            int noHit = x.JnzRel32Placeholder();

            x.MovReg64Imm64(R10, runtimeBase);
            x.Mov32(RAX, R10, XR_EventFlags);
            x.Or32Imm(RAX, 1 << coreId);
            x.MovMem32(R10, XR_EventFlags, RAX);

            int done = x.Position;
            x.PatchRel32(disabled, done);
            x.PatchRel32(noHit, done);
        }
    }
}
