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

            // Stopped voices run straight through; the sampled ones follow the loop. RDX = 0
            // from one voice to the next.
            var sampled = new System.Collections.Generic.List<int>[SPU2Core.VoiceCount];
            var resume = new int[SPU2Core.VoiceCount];
            x.Xor32RegReg(RDX, RDX);
            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                int state = i * 0xC0, regs = i * 0x10;
                // A stopped voice between block crossings, neither volume sweeping, its pitch
                // its own: what SampleVoice does for it is these stores and the cursor.
                sampled[i] = new System.Collections.Generic.List<int>();
                x.TestMem8Imm8(R13, state + VoiceOffset.Flags, Spu2VoiceState.FlagHitIrqAddress |
                    Spu2VoiceState.FlagKeyOn | Spu2VoiceState.FlagEndReached | Spu2VoiceState.FlagModulated);
                sampled[i].Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R13, state + VoiceOffset.Phase);
                x.Cmp32Imm(RAX, PhaseEnd);
                int stopped = x.JeRel32Placeholder();
                x.Test32RegReg(RAX, RAX);
                sampled[i].Add(x.JnzRel32Placeholder());
                x.PatchRel32(stopped, x.Position);
                x.TestMem8Imm8(R13, state + VoiceOffset.VolLReg + 1, 0x80);
                sampled[i].Add(x.JnzRel32Placeholder());
                x.TestMem8Imm8(R13, state + VoiceOffset.VolRReg + 1, 0x80);
                sampled[i].Add(x.JnzRel32Placeholder());
                x.Mov32(R8, R13, state + VoiceOffset.Counter);
                x.Cmp32Imm(R8, 28 << 12);
                sampled[i].Add(x.JaeRel32Placeholder());
                x.Movzx32FromMem16(RAX, R14, regs + RegPitch);
                x.And32Imm(RAX, 0x3FFF);
                x.Add32RegReg(R8, RAX);
                x.MovMem32(R13, state + VoiceOffset.Counter, R8);
                x.MovMem32(R13, state + VoiceOffset.OutX, RDX);
                x.MovMem16FromReg16(R14, regs + RegEnvx, RDX);
                // VOLXL and VOLXR in one store.
                x.MovdXmmFromMem32(0, R13, state + VoiceOffset.VolLValue);
                x.PinsrwMem(0, R13, state + VoiceOffset.VolRValue, 1);
                x.MovdStore(R14, regs + RegVolxl, 0);
                resume[i] = x.Position;

                if (i == 1 || i == 3)
                    EmitVoiceTapWrite(x, ramBase, state, coreId, i);
            }
            int voicesDone = x.JmpRel32Placeholder();

            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                int state = i * 0xC0, regs = i * 0x10;
                foreach (int j in sampled[i]) x.PatchRel32(j, x.Position);

                // SampleVoice(state, regs, noise, previousOut). Every call target is raw
                // emitted x64. R13/R14 and all four accumulators are nonvolatile and the
                // sample routine preserves them.
                x.Lea64(RCX, R13, state);
                x.Lea64(RDX, R14, regs);
                x.Mov32(R8, RBP, noiseOff);
                if (i == 0)
                    x.MovReg32Imm32(R9, int.MinValue);
                else
                    x.Mov32(R9, R13, state + VoiceOffset.OutX - 0xC0);

                EmitNativeCall(x, sampleVoiceOffset);

                // A voice whose output is 0 adds 0 to every bus (sample * VOLX >> 15).
                x.Test32RegReg(RAX, RAX);
                int silent = x.JzRel32Placeholder();

                x.MovReg64Imm64(R10, coreState);

                // left = sample * VOLXL >> 15
                x.Movsx32FromMem16(R8, R14, regs + RegVolxl);
                x.Imul32RegReg(R8, RAX);
                x.Sar32Imm(R8, 15);
                EmitAccumulateGateLoaded(x, CoreVoiceDryL, 1 << i, RBX, R8);
                EmitAccumulateGateLoaded(x, CoreVoiceWetL, 1 << i, RDI, R8);

                // right = sample * VOLXR >> 15
                x.Movsx32FromMem16(R8, R14, regs + RegVolxr);
                x.Imul32RegReg(R8, RAX);
                x.Sar32Imm(R8, 15);
                EmitAccumulateGateLoaded(x, CoreVoiceDryR, 1 << i, RSI, R8);
                EmitAccumulateGateLoaded(x, CoreVoiceWetR, 1 << i, R12, R8);
                x.PatchRel32(silent, x.Position);

                EmitNativeEndx(x, regsBase, R13, state, coreId, i);
                x.Xor32RegReg(RDX, RDX);
                x.PatchRel32(x.JmpRel32Placeholder(), resume[i]);
            }
            x.PatchRel32(voicesDone, x.Position);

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
            X64Reg stateReg, int stateOffset, int coreId, int voice)
        {
            x.Mov32(R10, stateReg, stateOffset + VoiceOffset.Flags);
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
            x.MovMem32(stateReg, stateOffset + VoiceOffset.Flags, R10);
            x.PatchRel32(noEnd, x.Position);
        }

        // OutX was stored by this frame, already 16 bits wide. EmitFrameTapIrq tests the address.
        private static void EmitVoiceTapWrite(X64Emitter x, long ramBase, int stateOffset, int coreId, int voice)
        {
            int baseHalfword = (coreId == 0 ? 0x0400 : 0x0C00) + (voice == 1 ? 0 : 0x0200);
            x.Mov32(R8, RBP, XR_OutPos);
            x.Mov32(R11, R13, stateOffset + VoiceOffset.OutX);
            x.MovReg64Imm64(R10, ramBase);
            x.MovMem16BaseIndexScale2Disp32(R10, R8, baseHalfword * 2, R11);
        }

        // The frame writes one halfword at OutPos of each 0x200-halfword buffer from 0x400 up to
        // 0x2000: one test per core covers all fourteen.
        private static void EmitFrameTapIrq(X64Emitter x, long regsBase)
        {
            x.MovReg64Imm64(R10, regsBase);
            for (int core = 0; core < 2; core++)
            {
                x.TestMem8Imm8(R10, core == 0 ? Core0Attr : Core1Attr, 0x40);
                int disabled = x.JzRel32Placeholder();
                x.Mov32(RAX, R10, core == 0 ? Core0IrqAddr : Core1IrqAddr);
                x.Rol32Imm(RAX, 16);
                x.And32Imm(RAX, (int)SpuAddrMask);
                x.Sub32(RAX, RBP, XR_OutPos);
                x.Test32Imm(RAX, 0x1FF);
                int between = x.JnzRel32Placeholder();
                x.Sub32Imm(RAX, 0x400);
                x.Cmp32Imm(RAX, 0x1C00);
                int outside = x.JaeRel32Placeholder();
                x.OrMem32Imm32(RBP, XR_EventFlags, 1 << core);
                x.PatchRel32(disabled, x.Position);
                x.PatchRel32(between, x.Position);
                x.PatchRel32(outside, x.Position);
            }
        }
    }
}
