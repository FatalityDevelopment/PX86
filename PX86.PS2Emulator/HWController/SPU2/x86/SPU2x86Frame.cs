using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class SPU2x86
    {
        // Spu2RuntimeState extension.
        private const int XR_Adma0L = 0x40;
        private const int XR_Adma0R = 0x44;
        private const int XR_Adma1L = 0x48;
        private const int XR_Adma1R = 0x4C;
        private const int XR_PlayMode = 0x50;
        private const int XR_CddaL = 0x54;
        private const int XR_CddaR = 0x58;
        private const int XR_Left = 0x5C;
        private const int XR_Right = 0x60;
        private const int XR_LastCore1InputL = 0x64;
        private const int XR_LastCore1InputR = 0x68;
        private const int XR_LastCore1VoiceDryL = 0x6C;
        private const int XR_LastCore1VoiceDryR = 0x70;
        private const int XR_LastCore1VoiceWetL = 0x74;
        private const int XR_LastCore1VoiceWetR = 0x78;
        private const int XR_LastCore1PreMasterL = 0x7C;
        private const int XR_LastCore1PreMasterR = 0x80;
        private const int XR_Scratch0 = 0x84; // core0 input L
        private const int XR_Scratch1 = 0x88; // core0 input R
        private const int XR_Scratch2 = 0x8C; // core1 input L
        private const int XR_Scratch3 = 0x90; // core1 input R
        private const int XR_Scratch4 = 0x94; // core0 external/output L
        private const int XR_Scratch5 = 0x98; // core0 external/output R
        private const int XR_Scratch6 = 0x9C;

        // Spu2CoreState.
        private const int CoreIrqPending = 0x14;
        private const int CoreFxEnable = 0x18;
        private const int CoreMasterVolL = 0x1C;
        private const int CoreMasterVolR = 0x1E;
        private const int CoreEffectVolL = 0x20;
        private const int CoreEffectVolR = 0x22;
        private const int CoreExternalVolL = 0x24;
        private const int CoreExternalVolR = 0x26;
        private const int CoreInputVolL = 0x28;
        private const int CoreInputVolR = 0x2A;
        private const int CoreMixGates = 0x2C;
        private const int CoreNoiseClock = 0x30;
        private const int CoreNoiseCount = 0x34;
        private const int CoreNoiseOut = 0x38;

        // One complete native sample frame. C# supplies only the already-acquired ADMA/CDDA
        // samples through Spu2RuntimeState. Everything from KON/KOFF through final L/R stays in
        // emitted x64 and no generated instruction targets managed code.
        private static void EmitMixFrame(X64Emitter x, SPU2 spu, int mixVoicesOffset, int reverb0Offset, int reverb1Offset)
        {
            long runtimeBase = (long)spu.RuntimeState;
            long core0State = (long)(spu.CoreStates + 0);
            long core1State = (long)(spu.CoreStates + 1);
            long regsBase = (long)spu.REGS8;
            long ramBase = (long)spu.SPU_RAM8;

            // Preserve the nonvolatile mixer registers used by this emitted routine.
            // RBP is the RuntimeState* for the entire frame.
            x.Push(RBP);
            x.Push(RBX);
            x.Push(RSI);
            x.Push(RDI);
            x.Push(R12);
            x.Push(R13);
            x.Push(R14);
            x.MovReg64Imm64(RBP, runtimeBase);

            // Voices use the noise sample that existed at the start of the frame. The managed
            // reference path updates the LFSR only after all voices have consumed this sample.
            x.MovReg64Imm64(R10, core0State);
            x.Movsx32FromMem16(RAX, R10, CoreNoiseOut);
            x.MovMem32(RBP, XR_Noise0, RAX);
            x.MovReg64Imm64(R10, core1State);
            x.Movsx32FromMem16(RAX, R10, CoreNoiseOut);
            x.MovMem32(RBP, XR_Noise1, RAX);

            // Complete 48-voice batch, including native KON/KOFF and ADPCM rare paths.
            EmitNativeCall(x, mixVoicesOffset);

            // Reuse the native sweep emitter against the core's own persistent state.
            for (int core = 0; core < 2; core++)
            {
                x.MovReg64Imm64(RCX, core == 0 ? core0State : core1State);
                EmitVolumeSlide(x, 0x40, 0x44, 0x48);
                EmitVolumeSlide(x, 0x4C, 0x50, 0x54);
                x.Mov32(RAX, RCX, 0x48);
                x.MovMem16FromReg16(RCX, CoreMasterVolL, RAX);
                x.Mov32(RAX, RCX, 0x54);
                x.MovMem16FromReg16(RCX, CoreMasterVolR, RAX);
            }

            // Input volumes. Store them in the native runtime scratch so the gate mixer can
            // reload them without stack traffic.
            x.MovReg64Imm64(R14, core0State);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Adma0L, R14, CoreInputVolL, XR_Scratch0);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Adma0R, R14, CoreInputVolR, XR_Scratch1);

            // SPDIF bit 3 bypasses normal core1 input entirely.
            x.Mov32(RAX, RBP, XR_PlayMode);
            x.Test32Imm(RAX, 8);
            int normalInput1 = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBP, XR_Scratch2, 0);
            x.MovMem32Imm32(RBP, XR_Scratch3, 0);
            int input1Done = x.JmpRel32Placeholder();
            x.PatchRel32(normalInput1, x.Position);
            x.MovReg64Imm64(R14, core1State);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Adma1L, R14, CoreInputVolL, XR_Scratch2);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Adma1R, R14, CoreInputVolR, XR_Scratch3);
            x.PatchRel32(input1Done, x.Position);

            // Diagnostics observe raw core1 voice accumulators and scaled input, before the
            // ClampMix performed by MixCore.
            EmitCopyRuntime32(x, runtimeBase, XR_Scratch2, XR_LastCore1InputL);
            EmitCopyRuntime32(x, runtimeBase, XR_Scratch3, XR_LastCore1InputR);
            EmitCopyRuntime32(x, runtimeBase, XR_Core1DryL, XR_LastCore1VoiceDryL);
            EmitCopyRuntime32(x, runtimeBase, XR_Core1DryR, XR_LastCore1VoiceDryR);
            EmitCopyRuntime32(x, runtimeBase, XR_Core1WetL, XR_LastCore1VoiceWetL);
            EmitCopyRuntime32(x, runtimeBase, XR_Core1WetR, XR_LastCore1VoiceWetR);

            // MixCore updates noise after voice sampling. Keep exact unsigned LFSR math in
            // native state so the reference and x64 backends see the same next-frame sample.
            EmitUpdateNoiseNative(x, core0State);
            EmitUpdateNoiseNative(x, core1State);

            // Clamp voice busses exactly where managed MixCore does, then write the four
            // per-core monitor taps into SPU RAM with native IRQ probes.
            EmitClampRuntimeField(x, runtimeBase, XR_Core0DryL);
            EmitClampRuntimeField(x, runtimeBase, XR_Core0DryR);
            EmitClampRuntimeField(x, runtimeBase, XR_Core0WetL);
            EmitClampRuntimeField(x, runtimeBase, XR_Core0WetR);
            EmitClampRuntimeField(x, runtimeBase, XR_Core1DryL);
            EmitClampRuntimeField(x, runtimeBase, XR_Core1DryR);
            EmitClampRuntimeField(x, runtimeBase, XR_Core1WetL);
            EmitClampRuntimeField(x, runtimeBase, XR_Core1WetR);

            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1000, XR_Core0DryL);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1200, XR_Core0DryR);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1400, XR_Core0WetL);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1600, XR_Core0WetR);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1800, XR_Core1DryL);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1A00, XR_Core1DryR);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1C00, XR_Core1WetL);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x1E00, XR_Core1WetR);

            // ------------------------------ core 0 --------------------------------------
            // RBX/RSI = dry, RDI/R12 = wet. External input for core0 is always zero.
            x.Xor32RegReg(RBX, RBX);
            x.Xor32RegReg(RSI, RSI);
            x.Xor32RegReg(RDI, RDI);
            x.Xor32RegReg(R12, R12);
            x.MovReg64Imm64(R14, core0State);
            x.Mov32(R13, R14, CoreMixGates);
            EmitGateAddRuntimeLoaded(x, R13, 0, XR_Scratch0, RBX);
            EmitGateAddRuntimeLoaded(x, R13, 1, XR_Scratch1, RSI);
            EmitGateAddRuntimeLoaded(x, R13, 2, XR_Core0DryL, RBX);
            EmitGateAddRuntimeLoaded(x, R13, 3, XR_Core0DryR, RSI);
            EmitGateAddRuntimeLoaded(x, R13, 6, XR_Scratch0, RDI);
            EmitGateAddRuntimeLoaded(x, R13, 7, XR_Scratch1, R12);
            EmitGateAddRuntimeLoaded(x, R13, 8, XR_Core0WetL, RDI);
            EmitGateAddRuntimeLoaded(x, R13, 9, XR_Core0WetR, R12);
            EmitNativeCall(x, reverb0Offset);
            x.MovReg32Reg32(RDI, RAX); x.MovReg32Reg32(R12, RDX);
            EmitAddEffectVolumeLoaded(x, R14, RBX, RSI, RDI, R12);

            // Core0 master output is disabled by SPDIF playMode bit 2. Otherwise MixCore's
            // sum is clamped first, then master-scaled.
            EmitClamp16(x, RBX, R8);
            EmitClamp16(x, RSI, R8);
            x.Mov32(RAX, RBP, XR_PlayMode);
            x.Test32Imm(RAX, 4);
            int core0Enabled = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBP, XR_Scratch4, 0);
            x.MovMem32Imm32(RBP, XR_Scratch5, 0);
            int core0MasterDone = x.JmpRel32Placeholder();
            x.PatchRel32(core0Enabled, x.Position);
            EmitScaleRegisterByCoreVolumeLoaded(x, RBX, R14, CoreMasterVolL);
            EmitScaleRegisterByCoreVolumeLoaded(x, RSI, R14, CoreMasterVolR);
            x.MovMem32(RBP, XR_Scratch4, RBX);
            x.MovMem32(RBP, XR_Scratch5, RSI);
            x.PatchRel32(core0MasterDone, x.Position);

            // Core0 output feed is also written to its two hardware output taps.
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x0800, XR_Scratch4);
            EmitWriteRuntimeTap(x, regsBase, ramBase, runtimeBase, 0x0A00, XR_Scratch5);

            // core1External = ApplyVolume(core0External, core1 external volume). Runtime
            // Left/Right are temporary here and become final output later in the routine.
            x.MovReg64Imm64(R14, core1State);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Scratch4, R14, CoreExternalVolL, XR_Left);
            EmitScaleRuntimeFieldByCoreVolumeLoaded(x, XR_Scratch5, R14, CoreExternalVolR, XR_Right);

            // ------------------------------ core 1 --------------------------------------
            x.Xor32RegReg(RBX, RBX);
            x.Xor32RegReg(RSI, RSI);
            x.Xor32RegReg(RDI, RDI);
            x.Xor32RegReg(R12, R12);
            x.MovReg64Imm64(R14, core1State);
            x.Mov32(R13, R14, CoreMixGates);
            EmitGateAddRuntimeLoaded(x, R13, 0, XR_Scratch2, RBX);
            EmitGateAddRuntimeLoaded(x, R13, 1, XR_Scratch3, RSI);
            EmitGateAddRuntimeLoaded(x, R13, 2, XR_Core1DryL, RBX);
            EmitGateAddRuntimeLoaded(x, R13, 3, XR_Core1DryR, RSI);
            EmitGateAddRuntimeLoaded(x, R13, 4, XR_Left, RBX);
            EmitGateAddRuntimeLoaded(x, R13, 5, XR_Right, RSI);
            EmitGateAddRuntimeLoaded(x, R13, 6, XR_Scratch2, RDI);
            EmitGateAddRuntimeLoaded(x, R13, 7, XR_Scratch3, R12);
            EmitGateAddRuntimeLoaded(x, R13, 8, XR_Core1WetL, RDI);
            EmitGateAddRuntimeLoaded(x, R13, 9, XR_Core1WetR, R12);
            EmitGateAddRuntimeLoaded(x, R13, 10, XR_Left, RDI);
            EmitGateAddRuntimeLoaded(x, R13, 11, XR_Right, R12);
            EmitNativeCall(x, reverb1Offset);
            x.MovReg32Reg32(RDI, RAX); x.MovReg32Reg32(R12, RDX);
            EmitAddEffectVolumeLoaded(x, R14, RBX, RSI, RDI, R12);

            // Diagnostics are deliberately pre-master and pre-final-clamp, exactly as the
            // managed Mixer.Mix path records them.
            x.MovMem32(RBP, XR_LastCore1PreMasterL, RBX);
            x.MovMem32(RBP, XR_LastCore1PreMasterR, RSI);

            // SPDIF HiFi bypass selects raw CDDA. Otherwise clamp MixCore output first and
            // apply core1 master volume. Final L/R are clamped in either case.
            x.Mov32(RAX, RBP, XR_PlayMode);
            x.Test32Imm(RAX, 8);
            int normalOutput = x.JzRel32Placeholder();
            x.Mov32(RBX, RBP, XR_CddaL);
            x.Mov32(RSI, RBP, XR_CddaR);
            int finalSelected = x.JmpRel32Placeholder();
            x.PatchRel32(normalOutput, x.Position);
            EmitClamp16(x, RBX, R8);
            EmitClamp16(x, RSI, R8);
            EmitScaleRegisterByCoreVolumeLoaded(x, RBX, R14, CoreMasterVolL);
            EmitScaleRegisterByCoreVolumeLoaded(x, RSI, R14, CoreMasterVolR);
            x.PatchRel32(finalSelected, x.Position);
            EmitClamp16(x, RBX, R8);
            EmitClamp16(x, RSI, R8);
            x.MovMem32(RBP, XR_Left, RBX);
            x.MovMem32(RBP, XR_Right, RSI);

            // outPos = (outPos + 1) & 0x1FF.
            x.Mov32(RAX, RBP, XR_OutPos);
            x.Add32Imm(RAX, 1);
            x.And32Imm(RAX, 0x1FF);
            x.MovMem32(RBP, XR_OutPos, RAX);

            x.Pop(R14);
            x.Pop(R13);
            x.Pop(R12);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
            x.Pop(RBP);
            x.Ret();
        }

        private static void EmitScaleRuntimeFieldByCoreVolumeLoaded(X64Emitter x,
            int sourceOffset, X64Reg coreBase, int volumeOffset, int destinationOffset)
        {
            x.Mov32(RAX, RBP, sourceOffset);
            x.Movsx32FromMem16(R8, coreBase, volumeOffset);
            x.Imul32RegReg(RAX, R8);
            x.Sar32Imm(RAX, 15);
            x.MovMem32(RBP, destinationOffset, RAX);
        }

        private static void EmitScaleRegisterByCoreVolumeLoaded(X64Emitter x, X64Reg value,
            X64Reg coreBase, int volumeOffset)
        {
            x.Movsx32FromMem16(R8, coreBase, volumeOffset);
            x.Imul32RegReg(value, R8);
            x.Sar32Imm(value, 15);
        }

        private static void EmitCopyRuntime32(X64Emitter x, long runtimeBase,
            int sourceOffset, int destinationOffset)
        {
            x.Mov32(RAX, RBP, sourceOffset);
            x.MovMem32(RBP, destinationOffset, RAX);
        }

        private static void EmitClampRuntimeField(X64Emitter x, long runtimeBase, int offset)
        {
            x.Mov32(RAX, RBP, offset);
            EmitClamp16(x, RAX, R8);
            x.MovMem32(RBP, offset, RAX);
        }

        private static void EmitGateAddRuntimeLoaded(X64Emitter x, X64Reg gateMask, int gateBit,
            int runtimeValueOffset, X64Reg accumulator)
        {
            x.Test32Imm(gateMask, 1 << gateBit);
            int disabled = x.JzRel32Placeholder();
            x.Mov32(R8, RBP, runtimeValueOffset);
            x.Add32RegReg(accumulator, R8);
            x.PatchRel32(disabled, x.Position);
        }

        private static void EmitAddEffectVolumeLoaded(X64Emitter x, X64Reg coreBase,
            X64Reg dryL, X64Reg dryR, X64Reg wetL, X64Reg wetR)
        {
            x.MovReg32Reg32(RAX, wetL);
            x.Movsx32FromMem16(R8, coreBase, CoreEffectVolL);
            x.Imul32RegReg(RAX, R8);
            x.Sar32Imm(RAX, 15);
            x.Add32RegReg(dryL, RAX);

            x.MovReg32Reg32(RAX, wetR);
            x.Movsx32FromMem16(R8, coreBase, CoreEffectVolR);
            x.Imul32RegReg(RAX, R8);
            x.Sar32Imm(RAX, 15);
            x.Add32RegReg(dryR, RAX);

        }

        private static void EmitWriteRuntimeTap(X64Emitter x, long regsBase, long ramBase,
            long runtimeBase, int baseHalfword, int runtimeValueOffset)
        {
            x.Mov32(R8, RBP, XR_OutPos);
            x.Add32Imm(R8, baseHalfword);
            x.And32Imm(R8, (int)SpuAddrMask);
            x.Mov32(R11, RBP, runtimeValueOffset);
            // WriteSpuRam() clamps independently of the value that continues through the
            // mixer (important for the -32768 * -32768 == +32768 edge case).
            EmitClamp16(x, R11, RAX);

            EmitCheckMixerIrqHalfword(x, R8, regsBase, runtimeBase);

            x.Shl32Imm(R8, 1);
            x.And32Imm(R8, (int)SpuRamMask);
            x.MovReg64Imm64(R10, ramBase);
            x.Add64RegReg(R10, R8);
            x.MovMem16FromReg16(R10, 0, R11);
        }

        // Exact native translation of SPU2Core.UpdateNoise(). It intentionally uses the same
        // 32-bit wrapping arithmetic and unsigned compare for noiseCount >= level.
        private static void EmitUpdateNoiseNative(X64Emitter x, long coreState)
        {
            x.MovReg64Imm64(R14, coreState);
            x.Mov32(R11, R14, CoreNoiseClock); // clock stays in R11

            // level = (0x8000u >> (NoiseClock >> 2)) << 16 == 0x80000000 >> shift.
            x.MovReg32Imm32(RAX, unchecked((int)0x80000000u));
            x.MovReg32Reg32(RCX, R11);
            x.Shr32Imm(RCX, 2);
            // shr eax, cl
            x.Code.Add(0xD3);
            x.Code.Add(0xE8);
            x.MovReg32Reg32(R13, RAX); // level

            x.Mov32(R10, R14, CoreNoiseCount);
            x.Add32Imm(R10, 0x10000);

            // freqAdd = {0,84,140,180}[NoiseClock & 3]. NoiseClock is generally stable for
            // long runs, so this tiny branch chain predicts better than a memory-table load.
            x.MovReg32Reg32(R8, R11);
            x.And32Imm(R8, 3);
            x.Xor32RegReg(R9, R9);
            x.Cmp32Imm(R8, 0);
            int freqReady0 = x.JzRel32Placeholder();
            x.Cmp32Imm(R8, 1);
            int notFreq1 = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R9, 84);
            int freqReady1 = x.JmpRel32Placeholder();
            x.PatchRel32(notFreq1, x.Position);
            x.Cmp32Imm(R8, 2);
            int notFreq2 = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R9, 140);
            int freqReady2 = x.JmpRel32Placeholder();
            x.PatchRel32(notFreq2, x.Position);
            x.MovReg32Imm32(R9, 180);
            int freqReady = x.Position;
            x.PatchRel32(freqReady0, freqReady);
            x.PatchRel32(freqReady1, freqReady);
            x.PatchRel32(freqReady2, freqReady);

            x.Add32RegReg(R10, R9);
            x.MovReg32Reg32(R8, R10);
            x.And32Imm(R8, 0xFFFF);
            x.Cmp32Imm(R8, 210);
            int belowThreshold = x.JlRel32Placeholder();
            x.Add32Imm(R10, 0x10000);
            x.Sub32RegReg(R10, R9);
            x.PatchRel32(belowThreshold, x.Position);

            // The managed path commits noiseCount even when the LFSR does not advance.
            x.MovMem32(R14, CoreNoiseCount, R10);
            x.Cmp32RegReg(R10, R13);
            int doAdvance = x.JaeRel32Placeholder();
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(doAdvance, x.Position);
            int reduce = x.Position;
            x.Sub32RegReg(R10, R13);
            x.Cmp32RegReg(R10, R13);
            int reduceAgain = x.JaeRel32Placeholder();
            x.PatchRel32(reduceAgain, reduce);
            x.MovMem32(R14, CoreNoiseCount, R10);

            // idx = (noiseOut >> 10) & 0x3f; feedback parity exactly as Core.UpdateNoise.
            x.Mov32(RAX, R14, CoreNoiseOut);
            x.MovReg32Reg32(R8, RAX);
            x.Shr32Imm(R8, 10);
            x.And32Imm(R8, 0x3F); // idx

            x.MovReg32Reg32(R9, R8);
            x.And32Imm(R9, 7); // low
            x.MovReg32Reg32(R10, R9);
            x.Shr32Imm(R10, 2);
            x.Xor32RegReg(R9, R10);
            x.MovReg32Reg32(R10, R9);
            x.Shr32Imm(R10, 1);
            x.Xor32RegReg(R9, R10);
            x.And32Imm(R9, 1);

            x.MovReg32Reg32(R10, R8);
            x.Shr32Imm(R10, 5);
            x.And32Imm(R10, 1);
            x.MovReg32Imm32(R8, 1);
            x.Xor32RegReg(R8, R9);
            x.Xor32RegReg(R8, R10); // feedback

            x.Shl32Imm(RAX, 1);
            x.Or32RegReg(RAX, R8);
            x.MovMem32(R14, CoreNoiseOut, RAX);

            x.PatchRel32(done, x.Position);
        }
    }
}
