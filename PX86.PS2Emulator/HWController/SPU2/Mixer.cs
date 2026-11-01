using PX86;
namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Mixer
    {
        private const uint SPU_RAM_MASK = 0x001FFFFF;

        // One authoritative mixer state. The C# reference path and emitted x64 both read
        // and write these exact unmanaged words; there is no native handoff copy/mirror.
        private Spu2RuntimeState* state;

        public short Left { get => (short)state->Left; private set => state->Left = value; }
        public short Right { get => (short)state->Right; private set => state->Right = value; }
        public int LastCore1InputL { get => state->LastCore1InputL; private set => state->LastCore1InputL = value; }
        public int LastCore1InputR { get => state->LastCore1InputR; private set => state->LastCore1InputR = value; }
        public int LastCore1VoiceDryL { get => state->LastCore1VoiceDryL; private set => state->LastCore1VoiceDryL = value; }
        public int LastCore1VoiceDryR { get => state->LastCore1VoiceDryR; private set => state->LastCore1VoiceDryR = value; }
        public int LastCore1VoiceWetL { get => state->LastCore1VoiceWetL; private set => state->LastCore1VoiceWetL = value; }
        public int LastCore1VoiceWetR { get => state->LastCore1VoiceWetR; private set => state->LastCore1VoiceWetR = value; }
        public int LastCore1PreMasterL { get => state->LastCore1PreMasterL; private set => state->LastCore1PreMasterL = value; }
        public int LastCore1PreMasterR { get => state->LastCore1PreMasterR; private set => state->LastCore1PreMasterR = value; }
        public uint OutPos { get => state->OutPos; private set => state->OutPos = value & 0x1FFu; }

        internal void Bind(Spu2RuntimeState* runtime)
        {
            state = runtime;
        }

        public void Reset()
        {
            Left = 0;
            Right = 0;
            OutPos = 0;
            LastCore1InputL = 0;
            LastCore1InputR = 0;
            LastCore1VoiceDryL = 0;
            LastCore1VoiceDryR = 0;
            LastCore1VoiceWetL = 0;
            LastCore1VoiceWetR = 0;
            LastCore1PreMasterL = 0;
            LastCore1PreMasterR = 0;
        }

        public void Mix(SPU2Core core0, SPU2Core core1, short adma0L, short adma0R, short adma1L, short adma1R, int playMode, short cddaL, short cddaR)
        {
            SPU2 spu = core0.Spu;
            if (spu.runningNative && spu.MixFrameX86 != null)
            {
                // The scheduler has already acquired ADMA/CDDA. Hand those scalar inputs to
                // one emitted frame entry; every SPU2 mixing operation after this point stays
                // in x64 until the final stereo sample and event mask have been published.
                Spu2RuntimeState* rt = spu.RuntimeState;
                rt->Adma0L = adma0L;
                rt->Adma0R = adma0R;
                rt->Adma1L = adma1L;
                rt->Adma1R = adma1R;
                rt->PlayMode = playMode;
                rt->CddaL = cddaL;
                rt->CddaR = cddaR;

                spu.MixFrameX86();

                // Output, diagnostics and OutPos already live in the same authoritative
                // runtime block the native mixer just updated. No copy-back is required.
                return;
            }

            Stereo32 input0 = ApplyVolume(new Stereo32(adma0L, adma0R), core0.InputVolL, core0.InputVolR);
            Stereo32 input1 = (playMode & 8) != 0
                ? default
                : ApplyVolume(new Stereo32(adma1L, adma1R), core1.InputVolL, core1.InputVolR);

            VoiceMixSet voice0 = MixCoreVoicesManaged(core0);
            VoiceMixSet voice1 = MixCoreVoicesManaged(core1);

            Stereo32 external = MixCore(core0, voice0, input0, default);
            external = (playMode & 4) != 0
                ? default
                : ApplyVolume(ClampMix(external), core0.MasterVolL, core0.MasterVolR);

            WriteSpuRam(core0, 0x0800u + OutPos, external.Left);
            WriteSpuRam(core0, 0x0A00u + OutPos, external.Right);

            Stereo32 core1External = ApplyVolume(external, core1.ExternalVolL, core1.ExternalVolR);
            Stereo32 output = MixCore(core1, voice1, input1, core1External);
            LastCore1InputL = input1.Left;
            LastCore1InputR = input1.Right;
            LastCore1VoiceDryL = voice1.Dry.Left;
            LastCore1VoiceDryR = voice1.Dry.Right;
            LastCore1VoiceWetL = voice1.Wet.Left;
            LastCore1VoiceWetR = voice1.Wet.Right;
            LastCore1PreMasterL = output.Left;
            LastCore1PreMasterR = output.Right;
            output = (playMode & 8) != 0
                ? new Stereo32(cddaL, cddaR)
                : ApplyVolume(ClampMix(output), core1.MasterVolL, core1.MasterVolR);

            Left = Clamp16(output.Left);
            Right = Clamp16(output.Right);

            OutPos = (OutPos + 1) & 0x1FFu;
        }

        private VoiceMixSet MixCoreVoicesManaged(SPU2Core core)
        {
            VoiceMixSet result = default;
            int previousOut = 0;
            short noise = core.CurrentNoiseSample;

            for (int i = 0; i < SPU2Core.VoiceCount; i++)
            {
                SPU2Voice voice = core.Voices[i];
                short sample = voice.GetSampleAndAdvance(noise, previousOut);
                previousOut = voice.OutX;

                if (voice.EndReached)
                {
                    core.SetEndxBit(i);
                    voice.EndReached = false;
                }

                if (i == 1)
                    WriteSpuRam(core, (core.CoreId == 0 ? 0x0400u : 0x0C00u) + OutPos, voice.OutX);
                else if (i == 3)
                    WriteSpuRam(core, (core.CoreId == 0 ? 0x0600u : 0x0E00u) + OutPos, voice.OutX);

                int volL = unchecked((short)voice.Regs->VOLXL);
                int volR = unchecked((short)voice.Regs->VOLXR);
                int left = (sample * volL) >> 15;
                int right = (sample * volR) >> 15;

                if (core.VoiceDryL[i])
                    result.Dry.Left += left;
                if (core.VoiceDryR[i])
                    result.Dry.Right += right;
                if (core.VoiceWetL[i])
                    result.Wet.Left += left;
                if (core.VoiceWetR[i])
                    result.Wet.Right += right;
            }

            return result;
        }

        private Stereo32 MixCore(SPU2Core core, VoiceMixSet voices, Stereo32 input, Stereo32 external)
        {
            core.masterLeft.Update();
            core.masterRight.Update();
            core.MasterVolL = (short)core.masterLeft.Value;
            core.MasterVolR = (short)core.masterRight.Value;
            core.UpdateNoise();

            Stereo32 dryVoices = ClampMix(voices.Dry);
            Stereo32 wetVoices = ClampMix(voices.Wet);

            uint dryBase = core.CoreId == 0 ? 0x1000u : 0x1800u;
            uint wetBase = core.CoreId == 0 ? 0x1400u : 0x1C00u;

            WriteSpuRam(core, dryBase + OutPos, dryVoices.Left);
            WriteSpuRam(core, dryBase + 0x0200u + OutPos, dryVoices.Right);
            WriteSpuRam(core, wetBase + OutPos, wetVoices.Left);
            WriteSpuRam(core, wetBase + 0x0200u + OutPos, wetVoices.Right);

            Stereo32 dry = default;
            if (core.DryGateInputL) dry.Left += input.Left;
            if (core.DryGateInputR) dry.Right += input.Right;
            if (core.DryGateSoundL) dry.Left += dryVoices.Left;
            if (core.DryGateSoundR) dry.Right += dryVoices.Right;
            if (core.DryGateExternalL) dry.Left += external.Left;
            if (core.DryGateExternalR) dry.Right += external.Right;

            Stereo32 wet = default;
            if (core.WetGateInputL) wet.Left += input.Left;
            if (core.WetGateInputR) wet.Right += input.Right;
            if (core.WetGateSoundL) wet.Left += wetVoices.Left;
            if (core.WetGateSoundR) wet.Right += wetVoices.Right;
            if (core.WetGateExternalL) wet.Left += external.Left;
            if (core.WetGateExternalR) wet.Right += external.Right;

            core.ProcessReverb(wet.Left, wet.Right, out int reverbL, out int reverbR);
            Stereo32 reverb = new Stereo32(reverbL, reverbR);
            reverb = ApplyVolume(reverb, core.EffectVolL, core.EffectVolR);

            return dry + reverb;
        }

        private static Stereo32 ApplyVolume(Stereo32 value, short leftVol, short rightVol)
        {
            return new Stereo32(
                (value.Left * leftVol) >> 15,
                (value.Right * rightVol) >> 15);
        }

        private static Stereo32 ClampMix(Stereo32 value)
        {
            return new Stereo32(Clamp16(value.Left), Clamp16(value.Right));
        }

        private static void WriteSpuRam(SPU2Core core, uint halfwordAddress, int value)
        {
            halfwordAddress &= 0x000FFFFFu;
            core.spu.CheckIrqAddress(halfwordAddress);
            core.spu.WriteSpuRam16((halfwordAddress << 1) & SPU_RAM_MASK, unchecked((ushort)(short)Clamp16(value)));
        }

        private static short Clamp16(int value)
        {
            if (value > short.MaxValue)
                return short.MaxValue;

            if (value < short.MinValue)
                return short.MinValue;

            return (short)value;
        }

        private struct Stereo32
        {
            public int Left;
            public int Right;

            public Stereo32(int left, int right)
            {
                Left = left;
                Right = right;
            }

            public static Stereo32 operator +(Stereo32 left, Stereo32 right)
            {
                return new Stereo32(left.Left + right.Left, left.Right + right.Right);
            }
        }

        private struct VoiceMixSet
        {
            public Stereo32 Dry;
            public Stereo32 Wet;
        }
    }
}
