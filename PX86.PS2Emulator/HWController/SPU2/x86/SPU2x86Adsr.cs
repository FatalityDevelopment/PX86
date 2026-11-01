using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The ADSR envelope and the volume sweeps, emitted.
    //
    //  These used to be the reason the per-sample routine handed a voice back: the
    //  envelope's reload tick and a sweeping volume were "not per-sample work", so the
    //  managed routine took the whole voice for that sample. In practice a reload tick
    //  happens constantly and a sweep is on for any voice a game is fading, so the
    //  emitted path was being abandoned for a large share of voices and the routine was
    //  an island rather than the implementation.
    //
    //  Everything either needs is in the blittable voice state and the voice's register
    //  block, so both run here in full. The only shift counts either uses are derived
    //  from ADSR/sweep shift fields, which index two 32-entry tables baked in at build
    //  time -- no variable shift, so the state pointer keeps RCX and nothing spills.
    // ======================================================================================
    internal static unsafe partial class SPU2x86
    {
        // counterIncTable[shift] = 0x8000 >> max(0, shift - 11)
        // levelShiftTable[shift] = 1 << max(0, 11 - shift)
        //
        // Both envelope and sweep compute exactly these from their own shift field, so
        // the multiply below replaces a variable shift in either.
        private static readonly int[] CounterIncTable = BuildCounterIncTable();
        private static readonly int[] LevelShiftTable = BuildLevelShiftTable();

        private static int[] BuildCounterIncTable()
        {
            int[] table = new int[32];
            for (int shift = 0; shift < 32; shift++)
            {
                int excess = shift - 11;
                table[shift] = excess > 0 ? 0x8000 >> excess : 0x8000;
            }
            return table;
        }

        private static int[] BuildLevelShiftTable()
        {
            int[] table = new int[32];
            for (int shift = 0; shift < 32; shift++)
            {
                int headroom = 11 - shift;
                table[shift] = headroom > 0 ? 1 << headroom : 1;
            }
            return table;
        }

        private static long counterIncBase;
        private static long levelShiftBase;

        private const int PhaseAttack = 1;
        private const int PhaseDecay = 2;
        private const int PhaseSustain = 3;
        private const int PhaseRelease = 4;

        private const int RegAdsr1 = 0x06;
        private const int RegAdsr2 = 0x08;

        // ==================================================================================
        //  UpdateAdsr. Leaves 1 in R11 when the voice is sounding, 0 when it is not.
        //  RCX state, RDX regs. Scratch: RAX, R8, R9, R12.
        // ==================================================================================
        private static void EmitUpdateAdsr(X64Emitter x)
        {
            var toDone = new System.Collections.Generic.List<int>();
            var toActive = new System.Collections.Generic.List<int>();
            var toEndSwitch = new System.Collections.Generic.List<int>();

            x.Mov32(RAX, RCX, VoiceOffset.Phase);
            x.Cmp32Imm(RAX, PhaseOff);
            int silent0 = x.JzRel32Placeholder();
            x.Cmp32Imm(RAX, PhaseEnd);
            int silent1 = x.JzRel32Placeholder();

            // The countdown between reloads: the overwhelmingly common tick.
            x.Mov32(RAX, RCX, VoiceOffset.AdsrCycles);
            x.Cmp32Imm(RAX, 0);
            int needsReload = x.JleRel32Placeholder();
            x.Sub32Imm(RAX, 1);
            x.MovMem32(RCX, VoiceOffset.AdsrCycles, RAX);
            toActive.Add(x.JmpRel32Placeholder());

            x.PatchRel32(silent0, x.Position);
            x.PatchRel32(silent1, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.MovMem16FromReg16(RDX, RegEnvx, RAX);
            EmitClearFlag(x, Spu2VoiceState.FlagKeyOn);
            x.Xor32RegReg(R11, R11);
            toDone.Add(x.JmpRel32Placeholder());

            x.PatchRel32(needsReload, x.Position);
            EmitCalculateAdsrValues(x);

            x.Mov32(RAX, RCX, VoiceOffset.AdsrCounter);
            x.Add32(RAX, RCX, VoiceOffset.AdsrCyclesReload);
            x.MovMem32(RCX, VoiceOffset.AdsrCounter, RAX);
            x.Cmp32Imm(RAX, 0x8000);
            toActive.Add(x.JlRel32Placeholder());

            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCounter, 0);

            // level = clamp(ENVX + levelStep, 0, 0x7FFF)
            x.Movzx32FromMem16(RAX, RDX, RegEnvx);
            x.Add32(RAX, RCX, VoiceOffset.AdsrLevelStep);
            x.Xor32RegReg(R8, R8);
            x.Cmp32Imm(RAX, 0);
            x.Cmovl32RegReg(RAX, R8);
            x.MovReg32Imm32(R8, 0x7FFF);
            x.Cmp32RegReg(RAX, R8);
            x.Cmovg32RegReg(RAX, R8);

            x.Mov32(R9, RCX, VoiceOffset.Phase);

            // ---- Attack: rise to 0x7FFF, then decay ----------------------------------
            x.Cmp32Imm(R9, PhaseAttack);
            int notAttack = x.JnzRel32Placeholder();
            {
                x.MovMem16FromReg16(RDX, RegEnvx, RAX);
                x.Cmp32(RAX, RCX, VoiceOffset.AdsrTarget);
                toEndSwitch.Add(x.JlRel32Placeholder());
                EmitLoadDecay(x);
                toEndSwitch.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(notAttack, x.Position);

            // ---- Decay: fall to the sustain level, then sustain ----------------------
            x.Cmp32Imm(R9, PhaseDecay);
            int notDecay = x.JnzRel32Placeholder();
            {
                x.MovMem16FromReg16(RDX, RegEnvx, RAX);
                x.Cmp32(RAX, RCX, VoiceOffset.AdsrTarget);
                toEndSwitch.Add(x.JgRel32Placeholder());
                EmitLoadSustain(x);
                toEndSwitch.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(notDecay, x.Position);

            // ---- Sustain: reaching zero ends the voice -------------------------------
            x.Cmp32Imm(R9, PhaseSustain);
            int notSustain = x.JnzRel32Placeholder();
            {
                x.MovMem16FromReg16(RDX, RegEnvx, RAX);
                x.Cmp32Imm(RAX, 0);
                toEndSwitch.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseEnd);
                EmitClearFlag(x, Spu2VoiceState.FlagKeyOn);
                x.MovMem32Imm32(RCX, VoiceOffset.CurrentSample, 0);
                x.MovMem32Imm32(RCX, VoiceOffset.OutX, 0);
                x.Xor32RegReg(R11, R11);
                toDone.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(notSustain, x.Position);

            // ---- Release: reaching the target ends the voice and mutes it ------------
            x.Cmp32Imm(R9, PhaseRelease);
            int notRelease = x.JnzRel32Placeholder();
            {
                x.MovMem16FromReg16(RDX, RegEnvx, RAX);
                x.Cmp32(RAX, RCX, VoiceOffset.AdsrTarget);
                toEndSwitch.Add(x.JgRel32Placeholder());
                x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseEnd);
                x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);
                x.Xor32RegReg(RAX, RAX);
                x.MovMem16FromReg16(RDX, RegEnvx, RAX);
                EmitClearFlag(x, Spu2VoiceState.FlagKeyOn);
                x.MovMem32Imm32(RCX, VoiceOffset.CurrentSample, 0);
                x.MovMem32Imm32(RCX, VoiceOffset.OutX, 0);
                x.MovMem16FromReg16(RDX, RegVolxl, RAX);
                x.MovMem16FromReg16(RDX, RegVolxr, RAX);
                x.Xor32RegReg(R11, R11);
                toDone.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(notRelease, x.Position);

            int endSwitch = x.Position;
            foreach (int site in toEndSwitch)
                x.PatchRel32(site, endSwitch);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);

            int active = x.Position;
            foreach (int site in toActive)
                x.PatchRel32(site, active);
            x.MovReg32Imm32(R11, 1);

            int done = x.Position;
            foreach (int site in toDone)
                x.PatchRel32(site, done);
        }

        // counterInc and levelStep for the phase the voice is currently in.
        // Scratch: RAX, R8 (level step out), R9 (counter inc out), R12 (flags).
        private static void EmitCalculateAdsrValues(X64Emitter x)
        {
            // R12 is only needed while ADSR parameters are actually recalculated. Preserve
            // it here on the cold reload path instead of in every SampleVoice invocation.
            x.Push(R12);
            x.Mov32(R12, RCX, VoiceOffset.Flags);

            x.Mov32(RAX, RCX, VoiceOffset.AdsrShift);
            x.MovReg64Imm64(R9, counterIncBase);
            x.Mov32BaseIndexScale4(R9, R9, RAX);

            x.MovReg64Imm64(R8, levelShiftBase);
            x.Mov32BaseIndexScale4(R8, R8, RAX);
            x.Mov32(RAX, RCX, VoiceOffset.AdsrStep);
            x.Imul32RegReg(R8, RAX);

            x.Test32Imm(R12, Spu2VoiceState.FlagAdsrExponential);
            int notExponential = x.JzRel32Placeholder();
            {
                x.Test32Imm(R12, Spu2VoiceState.FlagAdsrDecrease);
                int decreasing = x.JnzRel32Placeholder();
                {
                    // Rising past three quarters slows the rate to a quarter.
                    x.Movzx32FromMem16(RAX, RDX, RegEnvx);
                    x.Cmp32Imm(RAX, 0x6000);
                    int notHigh = x.JleRel32Placeholder();
                    x.Shr32Imm(R9, 2);
                    x.PatchRel32(notHigh, x.Position);
                }
                int afterExponential = x.JmpRel32Placeholder();
                x.PatchRel32(decreasing, x.Position);
                {
                    // Falling scales the step by the current level, truncated to 16 bits.
                    x.Movzx32FromMem16(RAX, RDX, RegEnvx);
                    x.Imul32RegReg(R8, RAX);
                    x.Sar32Imm(R8, 15);
                    x.Shl32Imm(R8, 16);
                    x.Sar32Imm(R8, 16);
                }
                x.PatchRel32(afterExponential, x.Position);
            }
            x.PatchRel32(notExponential, x.Position);

            x.Cmp32Imm(R9, 1);
            int rateOk = x.JgeRel32Placeholder();
            x.MovReg32Imm32(R9, 1);
            x.PatchRel32(rateOk, x.Position);

            x.MovMem32(RCX, VoiceOffset.AdsrCyclesReload, R9);
            x.MovMem32(RCX, VoiceOffset.AdsrLevelStep, R8);
            x.Pop(R12);
        }

        // Attack finished: fall toward the sustain level, exponentially.
        private static void EmitLoadDecay(X64Emitter x)
        {
            x.Movzx32FromMem16(RAX, RDX, RegAdsr1);
            x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseDecay);

            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.Or32Imm(R8, Spu2VoiceState.FlagAdsrExponential | Spu2VoiceState.FlagAdsrDecrease);
            x.MovMem32(RCX, VoiceOffset.Flags, R8);

            x.MovReg32Reg32(R8, RAX);
            x.Shr32Imm(R8, 4);
            x.And32Imm(R8, 0x0F);
            x.MovMem32(RCX, VoiceOffset.AdsrShift, R8);

            x.MovMem32Imm32(RCX, VoiceOffset.AdsrStep, -8);
            x.Mov32(R8, RCX, VoiceOffset.AdsrSustainLevel);
            x.MovMem32(RCX, VoiceOffset.AdsrTarget, R8);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCounter, 0);

            EmitCalculateAdsrValues(x);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);
        }

        // Decay finished: hold, rising or falling as ADSR2 says.
        private static void EmitLoadSustain(X64Emitter x)
        {
            x.Movzx32FromMem16(RAX, RDX, RegAdsr2);
            x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseSustain);

            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.And32Imm(R8, ~(Spu2VoiceState.FlagAdsrExponential | Spu2VoiceState.FlagAdsrDecrease));

            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 15);
            x.And32Imm(R9, 1);
            x.Shl32Imm(R9, 9);              // FlagAdsrExponential
            x.Or32RegReg(R8, R9);

            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 14);
            x.And32Imm(R9, 1);
            x.Shl32Imm(R9, 10);             // FlagAdsrDecrease
            x.Or32RegReg(R8, R9);
            x.MovMem32(RCX, VoiceOffset.Flags, R8);

            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 8);
            x.And32Imm(R9, 0x1F);
            x.MovMem32(RCX, VoiceOffset.AdsrShift, R9);

            x.MovReg32Reg32(R9, RAX);
            x.Shr32Imm(R9, 6);
            x.And32Imm(R9, 0x3);

            x.Test32Imm(RAX, 0x4000);
            int notDecreasing = x.JzRel32Placeholder();
            x.Add32Imm(R9, -8);
            int haveStep = x.JmpRel32Placeholder();
            x.PatchRel32(notDecreasing, x.Position);
            x.MovReg32Imm32(R8, 7);
            x.Sub32RegReg(R8, R9);
            x.MovReg32Reg32(R9, R8);
            x.PatchRel32(haveStep, x.Position);

            x.MovMem32(RCX, VoiceOffset.AdsrStep, R9);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrTarget, 0);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCounter, 0);

            EmitCalculateAdsrValues(x);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);
        }


        // KON entry phase. Same state transition as SPU2Voice.LoadAttack(), emitted so the
        // native output path never enters managed ADSR code.
        private static void EmitLoadAttackNative(X64Emitter x)
        {
            x.Movzx32FromMem16(RAX, RDX, RegAdsr1);
            x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseAttack);

            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.And32Imm(R8, ~(Spu2VoiceState.FlagAdsrExponential |
                              Spu2VoiceState.FlagAdsrDecrease));
            x.Test32Imm(RAX, 0x8000);
            int linear = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagAdsrExponential);
            x.PatchRel32(linear, x.Position);
            x.MovMem32(RCX, VoiceOffset.Flags, R8);

            x.MovReg32Reg32(R8, RAX);
            x.Shr32Imm(R8, 10);
            x.And32Imm(R8, 0x1F);
            x.MovMem32(RCX, VoiceOffset.AdsrShift, R8);

            x.MovReg32Reg32(R8, RAX);
            x.Shr32Imm(R8, 8);
            x.And32Imm(R8, 0x03);
            x.MovReg32Imm32(R9, 7);
            x.Sub32RegReg(R9, R8);
            x.MovMem32(RCX, VoiceOffset.AdsrStep, R9);

            x.MovMem32Imm32(RCX, VoiceOffset.AdsrTarget, 0x7FFF);
            x.Xor32RegReg(R8, R8);
            x.MovMem16FromReg16(RDX, RegEnvx, R8);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCounter, 0);

            EmitCalculateAdsrValues(x);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);
        }

        // KOFF entry phase. Same state transition as SPU2Voice.LoadRelease().
        private static void EmitLoadReleaseNative(X64Emitter x)
        {
            x.Movzx32FromMem16(RAX, RDX, RegAdsr2);
            x.MovMem32Imm32(RCX, VoiceOffset.Phase, PhaseRelease);

            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.And32Imm(R8, ~Spu2VoiceState.FlagAdsrExponential);
            x.Or32Imm(R8, Spu2VoiceState.FlagAdsrDecrease);
            x.Test32Imm(RAX, 0x0020);
            int linear = x.JzRel32Placeholder();
            x.Or32Imm(R8, Spu2VoiceState.FlagAdsrExponential);
            x.PatchRel32(linear, x.Position);
            x.MovMem32(RCX, VoiceOffset.Flags, R8);

            x.MovReg32Reg32(R8, RAX);
            x.And32Imm(R8, 0x1F);
            x.MovMem32(RCX, VoiceOffset.AdsrShift, R8);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrStep, -8);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrTarget, 0);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCounter, 0);

            EmitCalculateAdsrValues(x);
            x.MovMem32Imm32(RCX, VoiceOffset.AdsrCycles, 0);
        }
        private static void EmitClearFlag(X64Emitter x, int flag)
        {
            x.Mov32(R8, RCX, VoiceOffset.Flags);
            x.And32Imm(R8, ~flag);
            x.MovMem32(RCX, VoiceOffset.Flags, R8);
        }
    }
}
