using PX86;
namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2Core
    {
        public const int VoiceCount = 24;

        public readonly SPU2 spu;

        public readonly SPU2Voice[] Voices = new SPU2Voice[VoiceCount];

        // The gates were four bool[24]. As bitmasks in the core's state block the
        // mixer's per-voice test is one AND and emitted code can consume them directly;
        // the indexer keeps every existing call site reading and writing as before.
        internal Spu2CoreState* state;
        internal SPU2Voice.VolumeSlide masterLeft, masterRight;

        // Fields, not properties: assigning through an indexer needs a variable
        // receiver, and a property would hand back a temporary.
        public VoiceGate VoiceDryL;
        public VoiceGate VoiceDryR;
        public VoiceGate VoiceWetL;
        public VoiceGate VoiceWetR;

        internal readonly unsafe struct VoiceGate
        {
            private readonly uint* mask;
            public VoiceGate(uint* m) { mask = m; }

            public bool this[int index]
            {
                get => (*mask & (1u << index)) != 0;
                set
                {
                    if (value) *mask |= 1u << index;
                    else *mask &= ~(1u << index);
                }
            }
        }

        public int CoreId { get; }

        internal SPU2 Spu => spu;

        public int VoiceBaseOffset => CoreId == 0 ? 0x0000 : 0x0400;
        public int AddrBaseOffset => CoreId == 0 ? 0x01C0 : 0x05C0;
        public int EndxOffset => CoreId == 0 ? 0x0340 : 0x0740;
        public int StatxOffset => CoreId == 0 ? 0x0344 : 0x0744;
        public int AttrOffset => CoreId == 0 ? 0x019A : 0x059A;

        // All mutable per-core mixer/noise state lives in the blittable core slot so the
        // reference C# path and emitted x64 use the same words.
        public bool IrqPending { get => state->IrqPending != 0; set => state->IrqPending = value ? 1 : 0; }
        public bool FxEnable { get => state->FxEnable != 0; set => state->FxEnable = value ? 1 : 0; }

        public short MasterVolL { get => state->MasterVolL; set => state->MasterVolL = value; }
        public short MasterVolR { get => state->MasterVolR; set => state->MasterVolR = value; }
        public short EffectVolL { get => state->EffectVolL; set => state->EffectVolL = value; }
        public short EffectVolR { get => state->EffectVolR; set => state->EffectVolR = value; }
        public short ExternalVolL { get => state->ExternalVolL; set => state->ExternalVolL = value; }
        public short ExternalVolR { get => state->ExternalVolR; set => state->ExternalVolR = value; }
        public short InputVolL { get => state->InputVolL; set => state->InputVolL = value; }
        public short InputVolR { get => state->InputVolR; set => state->InputVolR = value; }

        private bool Gate(int bit) => (state->MixGates & (1u << bit)) != 0;
        private void SetGate(int bit, bool on)
        {
            if (on) state->MixGates |= 1u << bit;
            else state->MixGates &= ~(1u << bit);
        }

        public bool DryGateInputL { get => Gate(0); set => SetGate(0, value); }
        public bool DryGateInputR { get => Gate(1); set => SetGate(1, value); }
        public bool DryGateSoundL { get => Gate(2); set => SetGate(2, value); }
        public bool DryGateSoundR { get => Gate(3); set => SetGate(3, value); }
        public bool DryGateExternalL { get => Gate(4); set => SetGate(4, value); }
        public bool DryGateExternalR { get => Gate(5); set => SetGate(5, value); }
        public bool WetGateInputL { get => Gate(6); set => SetGate(6, value); }
        public bool WetGateInputR { get => Gate(7); set => SetGate(7, value); }
        public bool WetGateSoundL { get => Gate(8); set => SetGate(8, value); }
        public bool WetGateSoundR { get => Gate(9); set => SetGate(9, value); }
        public bool WetGateExternalL { get => Gate(10); set => SetGate(10, value); }
        public bool WetGateExternalR { get => Gate(11); set => SetGate(11, value); }

        public int NoiseClock { get => state->NoiseClock; set => state->NoiseClock = value; }
        private uint noiseCount { get => state->NoiseCount; set => state->NoiseCount = value; }
        private uint noiseOut { get => state->NoiseOut; set => state->NoiseOut = value; }

        public SPU2Core(int id, SPU2 parent)
        {
            CoreId = id;
            spu = parent;
            state = parent.CoreStates + id;
            state->CoreId = id;
            masterLeft.Bind(&state->MasterLReg, &state->MasterLCounter, &state->MasterLValue);
            masterRight.Bind(&state->MasterRReg, &state->MasterRCounter, &state->MasterRValue);
            VoiceDryL = new VoiceGate(&state->VoiceDryL);
            VoiceDryR = new VoiceGate(&state->VoiceDryR);
            VoiceWetL = new VoiceGate(&state->VoiceWetL);
            VoiceWetR = new VoiceGate(&state->VoiceWetR);

            for (int i = 0; i < Voices.Length; i++)
                Voices[i] = new SPU2Voice(i, this, spu);
        }

        public void Reset()
        {
            IrqPending = false;
            ResetMixState();

            for (int i = 0; i < VoiceCount; i++)
            {
                Voices[i].Reset();
            }
        }

        public void ResetMixState()
        {
            state->ReverbCycles = state->ReverbPosition = 0;
            System.Runtime.InteropServices.NativeMemory.Clear(state->ReverbHistory, 512 * sizeof(short));
            FxEnable = false;

            MasterVolL = 0;
            MasterVolR = 0;
            masterLeft.RegSet(0);
            masterRight.RegSet(0);
            EffectVolL = 0;
            EffectVolR = 0;
            ExternalVolL = 0x7FFF;
            ExternalVolR = 0x7FFF;
            InputVolL = 0x7FFF;
            InputVolR = 0x7FFF;

            DryGateInputL = true;
            DryGateInputR = true;
            DryGateSoundL = true;
            DryGateSoundR = true;
            DryGateExternalL = false;
            DryGateExternalR = false;
            WetGateInputL = true;
            WetGateInputR = true;
            WetGateSoundL = true;
            WetGateSoundR = true;
            WetGateExternalL = CoreId != 0;
            WetGateExternalR = CoreId != 0;

            NoiseClock = 0;
            noiseCount = 0;
            noiseOut = 0;

            for (int i = 0; i < VoiceCount; i++)
            {
                VoiceDryL[i] = true;
                VoiceDryR[i] = true;
                VoiceWetL[i] = true;
                VoiceWetR[i] = true;
            }
        }

        public short CurrentNoiseSample => unchecked((short)noiseOut);

        public void UpdateNoise()
        {
            uint level = 0x8000u >> (NoiseClock >> 2);
            level <<= 16;

            noiseCount += 0x10000u;

            ushort freqAdd = NoiseFrequencyAdd[NoiseClock & 3];
            noiseCount += freqAdd;

            if ((noiseCount & 0xFFFFu) >= NoiseFrequencyAdd[4])
            {
                noiseCount += 0x10000u;
                noiseCount -= freqAdd;
            }

            if (noiseCount < level)
                return;

            while (noiseCount >= level)
                noiseCount -= level;

            uint idx = (noiseOut >> 10) & 0x3Fu;
            uint low = idx & 0x07u;
            low ^= low >> 2;
            low ^= low >> 1;
            uint feedback = 1u ^ (low & 1u) ^ (idx >> 5);

            noiseOut = (noiseOut << 1) | feedback;
        }

        private static readonly ushort[] NoiseFrequencyAdd = { 0, 84, 140, 180, 210 };

        public void ClearEndxBit(int voice)
        {
            if ((uint)voice >= VoiceCount)
                return;

            uint v = ReadEndx();

            v &= ~(1u << voice);

            WriteEndx(v);
        }

        public void SetEndxBit(int voice)
        {
            if ((uint)voice >= VoiceCount)
                return;

            uint v = ReadEndx();

            v |= 1u << voice;

            WriteEndx(v);
        }

        public uint ReadEndx()
        {
            // libsd's switch helpers map the first ENDX halfword to voice bits 0..15.
            return (spu.REGS16[EndxOffset >> 1] |
                    ((uint)spu.REGS16[(EndxOffset + 2) >> 1] << 16)) & 0x00FFFFFFu;
        }

        public void WriteEndx(uint value)
        {
            value &= 0x00FFFFFFu;

            spu.REGS16[EndxOffset >> 1] = (ushort)(value & 0xFFFF);
            spu.REGS16[(EndxOffset + 2) >> 1] = (ushort)(value >> 16);
        }

        public void SetIrqPending()
        {
            IrqPending = true;
        }

        public int GetVoiceBaseOffset(int voice)
        {
            return VoiceBaseOffset + voice * 0x10;
        }

        public int GetVoiceAddrOffset(int voice)
        {
            return AddrBaseOffset + voice * 0x0C;
        }

    }
}
