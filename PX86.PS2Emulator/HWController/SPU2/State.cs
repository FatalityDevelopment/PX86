using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal static class SPU2StateIO
    {
        public static void WriteUInt16(byte[] data, ref int offset, ushort value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
        }

        public static ushort ReadUInt16(byte[] data, ref int offset)
        {
            ushort value = (ushort)(data[offset] | (data[offset + 1] << 8));
            offset += 2;
            return value;
        }

        public static void WriteInt16(byte[] data, ref int offset, short value) =>
            WriteUInt16(data, ref offset, unchecked((ushort)value));

        public static short ReadInt16(byte[] data, ref int offset) =>
            unchecked((short)ReadUInt16(data, ref offset));

        public static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        public static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        public static void WriteInt32(byte[] data, ref int offset, int value) =>
            WriteUInt32(data, ref offset, unchecked((uint)value));

        public static int ReadInt32(byte[] data, ref int offset) =>
            unchecked((int)ReadUInt32(data, ref offset));

        public static void WriteSingle(byte[] data, ref int offset, float value) =>
            WriteInt32(data, ref offset, System.BitConverter.SingleToInt32Bits(value));

        public static float ReadSingle(byte[] data, ref int offset) =>
            System.BitConverter.Int32BitsToSingle(ReadInt32(data, ref offset));
    }

    internal unsafe partial class SPU2
    {
        // Host output configuration/buffering (_volume, AudioBuffer, NAudioOutput) is
        // deliberately not emulated state. Everything below is SPU2-owned execution,
        // register, sound-RAM, DMA-progress, timing, and filter state.
        public byte[] DumpState()
        {
            byte[] mixerState = mixer.DumpState();
            byte[] core0State = Core0.DumpState();
            byte[] core1State = Core1.DumpState();

            const int fixedSize = 98;
            byte[] data = new byte[
                fixedSize
                + 4 + mixerState.Length
                + 4 + core0State.Length
                + 4 + core1State.Length
                + (RAM.SPU2_REGS.Length * 4)
                + ((int)RAM.SIZE_SPU2_RAM) + 0x84 + 0x50 + 2 * 0x460];

            int offset = 0;

            SPU2StateIO.WriteUInt32(data, ref offset, keyOn0);
            SPU2StateIO.WriteUInt32(data, ref offset, keyOn1);
            SPU2StateIO.WriteUInt32(data, ref offset, keyOff0);
            SPU2StateIO.WriteUInt32(data, ref offset, keyOff1);

            data[offset++] = (byte)((admaInProgress0 ? 1 : 0) | (dmaIrqPending0 ? 2 : 0));
            data[offset++] = (byte)((admaInProgress1 ? 1 : 0) | (dmaIrqPending1 ? 2 : 0));

            SPU2StateIO.WriteUInt32(data, ref offset, admaPendingMadr0);
            SPU2StateIO.WriteUInt32(data, ref offset, admaPendingMadr1);
            SPU2StateIO.WriteUInt32(data, ref offset, admaPendingBytes0);
            SPU2StateIO.WriteUInt32(data, ref offset, admaPendingBytes1);
            SPU2StateIO.WriteUInt32(data, ref offset, admaInputPosWrite0);
            SPU2StateIO.WriteUInt32(data, ref offset, admaInputPosWrite1);
            SPU2StateIO.WriteUInt32(data, ref offset, admaDataTransferred0);
            SPU2StateIO.WriteUInt32(data, ref offset, admaDataTransferred1);

            SPU2StateIO.WriteUInt32(data, ref offset, spuClock);
            SPU2StateIO.WriteUInt32(data, ref offset, spuLastClock);
            SPU2StateIO.WriteInt32(data, ref offset, plainDmaCounter0);
            SPU2StateIO.WriteInt32(data, ref offset, plainDmaCounter1);

            SPU2StateIO.WriteUInt32(data, ref offset, spdifIrq);
            SPU2StateIO.WriteUInt16(data, ref offset, spdifOut);
            SPU2StateIO.WriteUInt16(data, ref offset, spdifMode);
            SPU2StateIO.WriteUInt16(data, ref offset, spdifMedia);
            SPU2StateIO.WriteUInt16(data, ref offset, spdifProtect);
            SPU2StateIO.WriteInt32(data, ref offset, playMode);

            SPU2StateIO.WriteSingle(data, ref offset, dcLastInL);
            SPU2StateIO.WriteSingle(data, ref offset, dcLastInR);
            SPU2StateIO.WriteSingle(data, ref offset, dcLastOutL);
            SPU2StateIO.WriteSingle(data, ref offset, dcLastOutR);

            SPU2StateIO.WriteInt32(data, ref offset, mixerState.Length);
            for (int i = 0; i < mixerState.Length; i++)
                data[offset++] = mixerState[i];

            SPU2StateIO.WriteInt32(data, ref offset, core0State.Length);
            for (int i = 0; i < core0State.Length; i++)
                data[offset++] = core0State[i];

            SPU2StateIO.WriteInt32(data, ref offset, core1State.Length);
            for (int i = 0; i < core1State.Length; i++)
                data[offset++] = core1State[i];

            for (int i = 0; i < RAM.SPU2_REGS.Length; i++)
                SPU2StateIO.WriteUInt32(data, ref offset, RAM.SPU2_REGS[i]);

            for (int i = 0; i < (int)(RAM.SIZE_SPU2_RAM / 4); i++)
                SPU2StateIO.WriteUInt32(data, ref offset, RAM.SPU2_RAM[i]);

            // Persist native logical state, including event latches and reverb rings.
            // Native mixer/reverb scratch and host output queues are not part of it.
            new System.ReadOnlySpan<byte>(RuntimeState, 0x84).CopyTo(data.AsSpan(offset));
            offset += 0x84;
            new System.ReadOnlySpan<byte>((byte*)RuntimeState + 0xA0, 0x50).CopyTo(data.AsSpan(offset));
            offset += 0x50;
            new System.ReadOnlySpan<byte>(CoreStates, 0x460).CopyTo(data.AsSpan(offset));
            offset += 0x460;
            new System.ReadOnlySpan<byte>(CoreStates + 1, 0x460).CopyTo(data.AsSpan(offset));
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            keyOn0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            keyOn1 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            keyOff0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            keyOff1 = SPU2StateIO.ReadUInt32(stateData, ref offset);

            byte dmaFlags0 = stateData[offset++];
            byte dmaFlags1 = stateData[offset++];
            admaInProgress0 = (dmaFlags0 & 1) != 0;
            admaInProgress1 = (dmaFlags1 & 1) != 0;
            dmaIrqPending0 = (dmaFlags0 & 2) != 0;
            dmaIrqPending1 = (dmaFlags1 & 2) != 0;

            admaPendingMadr0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaPendingMadr1 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaPendingBytes0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaPendingBytes1 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaInputPosWrite0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaInputPosWrite1 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaDataTransferred0 = SPU2StateIO.ReadUInt32(stateData, ref offset);
            admaDataTransferred1 = SPU2StateIO.ReadUInt32(stateData, ref offset);

            spuClock = SPU2StateIO.ReadUInt32(stateData, ref offset);
            spuLastClock = SPU2StateIO.ReadUInt32(stateData, ref offset);
            plainDmaCounter0 = SPU2StateIO.ReadInt32(stateData, ref offset);
            plainDmaCounter1 = SPU2StateIO.ReadInt32(stateData, ref offset);

            spdifIrq = SPU2StateIO.ReadUInt32(stateData, ref offset);
            spdifOut = SPU2StateIO.ReadUInt16(stateData, ref offset);
            spdifMode = SPU2StateIO.ReadUInt16(stateData, ref offset);
            spdifMedia = SPU2StateIO.ReadUInt16(stateData, ref offset);
            spdifProtect = SPU2StateIO.ReadUInt16(stateData, ref offset);
            playMode = SPU2StateIO.ReadInt32(stateData, ref offset);

            dcLastInL = SPU2StateIO.ReadSingle(stateData, ref offset);
            dcLastInR = SPU2StateIO.ReadSingle(stateData, ref offset);
            dcLastOutL = SPU2StateIO.ReadSingle(stateData, ref offset);
            dcLastOutR = SPU2StateIO.ReadSingle(stateData, ref offset);

            int mixerLength = SPU2StateIO.ReadInt32(stateData, ref offset);
            byte[] mixerState = new byte[mixerLength];
            for (int i = 0; i < mixerLength; i++)
                mixerState[i] = stateData[offset++];
            mixer.LoadState(mixerState);

            int core0Length = SPU2StateIO.ReadInt32(stateData, ref offset);
            byte[] core0State = new byte[core0Length];
            for (int i = 0; i < core0Length; i++)
                core0State[i] = stateData[offset++];
            Core0.LoadState(core0State);

            int core1Length = SPU2StateIO.ReadInt32(stateData, ref offset);
            byte[] core1State = new byte[core1Length];
            for (int i = 0; i < core1Length; i++)
                core1State[i] = stateData[offset++];
            Core1.LoadState(core1State);

            for (int i = 0; i < RAM.SPU2_REGS.Length; i++)
                RAM.SPU2_REGS[i] = SPU2StateIO.ReadUInt32(stateData, ref offset);

            for (int i = 0; i < (int)(RAM.SIZE_SPU2_RAM / 4); i++)
                RAM.SPU2_RAM[i] = SPU2StateIO.ReadUInt32(stateData, ref offset);

            stateData.AsSpan(offset, 0x84).CopyTo(new System.Span<byte>(RuntimeState, 0x84));
            offset += 0x84;
            stateData.AsSpan(offset, 0x50).CopyTo(new System.Span<byte>((byte*)RuntimeState + 0xA0, 0x50));
            offset += 0x50;
            stateData.AsSpan(offset, 0x460).CopyTo(new System.Span<byte>(CoreStates, 0x460));
            offset += 0x460;
            stateData.AsSpan(offset, 0x460).CopyTo(new System.Span<byte>(CoreStates + 1, 0x460));
            audio.Clear();
        }
    }

    internal unsafe partial class SPU2Core
    {
        public byte[] DumpState()
        {
            byte[][] voiceData = new byte[VoiceCount][];
            int voiceTotal = 0;
            for (int i = 0; i < VoiceCount; i++)
            {
                voiceData[i] = Voices[i].DumpState();
                voiceTotal += 4 + voiceData[i].Length;
            }

            byte[] data = new byte[62 + 1032 + (VoiceCount * 4) + voiceTotal];
            int offset = 0;

            data[offset++] = (byte)(IrqPending ? 1 : 0);
            data[offset++] = (byte)(FxEnable ? 1 : 0);

            SPU2StateIO.WriteInt16(data, ref offset, MasterVolL);
            SPU2StateIO.WriteInt16(data, ref offset, MasterVolR);
            SPU2StateIO.WriteInt16(data, ref offset, EffectVolL);
            SPU2StateIO.WriteInt16(data, ref offset, EffectVolR);
            SPU2StateIO.WriteInt16(data, ref offset, ExternalVolL);
            SPU2StateIO.WriteInt16(data, ref offset, ExternalVolR);
            SPU2StateIO.WriteInt16(data, ref offset, InputVolL);
            SPU2StateIO.WriteInt16(data, ref offset, InputVolR);

            data[offset++] = (byte)(DryGateInputL ? 1 : 0);
            data[offset++] = (byte)(DryGateInputR ? 1 : 0);
            data[offset++] = (byte)(DryGateSoundL ? 1 : 0);
            data[offset++] = (byte)(DryGateSoundR ? 1 : 0);
            data[offset++] = (byte)(DryGateExternalL ? 1 : 0);
            data[offset++] = (byte)(DryGateExternalR ? 1 : 0);
            data[offset++] = (byte)(WetGateInputL ? 1 : 0);
            data[offset++] = (byte)(WetGateInputR ? 1 : 0);
            data[offset++] = (byte)(WetGateSoundL ? 1 : 0);
            data[offset++] = (byte)(WetGateSoundR ? 1 : 0);
            data[offset++] = (byte)(WetGateExternalL ? 1 : 0);
            data[offset++] = (byte)(WetGateExternalR ? 1 : 0);

            SPU2StateIO.WriteInt32(data, ref offset, NoiseClock);
            SPU2StateIO.WriteUInt32(data, ref offset, noiseCount);
            SPU2StateIO.WriteUInt32(data, ref offset, noiseOut);

            for (int i = 0; i < VoiceCount; i++) data[offset++] = (byte)(VoiceDryL[i] ? 1 : 0);
            for (int i = 0; i < VoiceCount; i++) data[offset++] = (byte)(VoiceDryR[i] ? 1 : 0);
            for (int i = 0; i < VoiceCount; i++) data[offset++] = (byte)(VoiceWetL[i] ? 1 : 0);
            for (int i = 0; i < VoiceCount; i++) data[offset++] = (byte)(VoiceWetR[i] ? 1 : 0);

            for (int i = 0; i < VoiceCount; i++)
            {
                byte[] voice = voiceData[i];
                SPU2StateIO.WriteInt32(data, ref offset, voice.Length);
                for (int k = 0; k < voice.Length; k++)
                    data[offset++] = voice[k];
            }

            masterLeft.DumpState(data, ref offset);
            masterRight.DumpState(data, ref offset);
            SPU2StateIO.WriteUInt32(data, ref offset, state->ReverbCycles);
            SPU2StateIO.WriteUInt32(data, ref offset, state->ReverbPosition);
            for (int i = 0; i < 512; i++)
                SPU2StateIO.WriteInt16(data, ref offset, state->ReverbHistory[i]);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            IrqPending = stateData[offset++] != 0;
            FxEnable = stateData[offset++] != 0;

            MasterVolL = SPU2StateIO.ReadInt16(stateData, ref offset);
            MasterVolR = SPU2StateIO.ReadInt16(stateData, ref offset);
            EffectVolL = SPU2StateIO.ReadInt16(stateData, ref offset);
            EffectVolR = SPU2StateIO.ReadInt16(stateData, ref offset);
            ExternalVolL = SPU2StateIO.ReadInt16(stateData, ref offset);
            ExternalVolR = SPU2StateIO.ReadInt16(stateData, ref offset);
            InputVolL = SPU2StateIO.ReadInt16(stateData, ref offset);
            InputVolR = SPU2StateIO.ReadInt16(stateData, ref offset);

            DryGateInputL = stateData[offset++] != 0;
            DryGateInputR = stateData[offset++] != 0;
            DryGateSoundL = stateData[offset++] != 0;
            DryGateSoundR = stateData[offset++] != 0;
            DryGateExternalL = stateData[offset++] != 0;
            DryGateExternalR = stateData[offset++] != 0;
            WetGateInputL = stateData[offset++] != 0;
            WetGateInputR = stateData[offset++] != 0;
            WetGateSoundL = stateData[offset++] != 0;
            WetGateSoundR = stateData[offset++] != 0;
            WetGateExternalL = stateData[offset++] != 0;
            WetGateExternalR = stateData[offset++] != 0;

            NoiseClock = SPU2StateIO.ReadInt32(stateData, ref offset);
            noiseCount = SPU2StateIO.ReadUInt32(stateData, ref offset);
            noiseOut = SPU2StateIO.ReadUInt32(stateData, ref offset);

            for (int i = 0; i < VoiceCount; i++) VoiceDryL[i] = stateData[offset++] != 0;
            for (int i = 0; i < VoiceCount; i++) VoiceDryR[i] = stateData[offset++] != 0;
            for (int i = 0; i < VoiceCount; i++) VoiceWetL[i] = stateData[offset++] != 0;
            for (int i = 0; i < VoiceCount; i++) VoiceWetR[i] = stateData[offset++] != 0;

            for (int i = 0; i < VoiceCount; i++)
            {
                int length = SPU2StateIO.ReadInt32(stateData, ref offset);
                byte[] voice = new byte[length];
                for (int k = 0; k < length; k++)
                    voice[k] = stateData[offset++];
                Voices[i].LoadState(voice);
            }
            if (stateData.Length - offset >= 20)
            {
                masterLeft.LoadState(stateData, ref offset);
                masterRight.LoadState(stateData, ref offset);
            }
            else
            {
                masterLeft.RegSet((ushort)((ushort)MasterVolL >> 1));
                masterRight.RegSet((ushort)((ushort)MasterVolR >> 1));
            }
            state->ReverbCycles = state->ReverbPosition = 0;
            System.Runtime.InteropServices.NativeMemory.Clear(state->ReverbHistory, 512 * sizeof(short));
            if (stateData.Length - offset >= 1032)
            {
                state->ReverbCycles = SPU2StateIO.ReadUInt32(stateData, ref offset);
                state->ReverbPosition = SPU2StateIO.ReadUInt32(stateData, ref offset) & 63;
                for (int i = 0; i < 512; i++)
                    state->ReverbHistory[i] = SPU2StateIO.ReadInt16(stateData, ref offset);
            }
        }
    }

    internal unsafe partial class SPU2Voice
    {
        internal partial struct VolumeSlide
        {
            public void DumpState(byte[] data, ref int offset)
            {
                SPU2StateIO.WriteUInt16(data, ref offset, reg);
                SPU2StateIO.WriteUInt32(data, ref offset, counter);
                SPU2StateIO.WriteInt32(data, ref offset, Value);
            }

            public void LoadState(byte[] stateData, ref int offset)
            {
                reg = SPU2StateIO.ReadUInt16(stateData, ref offset);
                counter = SPU2StateIO.ReadUInt32(stateData, ref offset);
                Value = SPU2StateIO.ReadInt32(stateData, ref offset);
            }
        }

        public byte[] DumpState()
        {
            const int stateSize = 168;
            byte[] data = new byte[stateSize];
            int offset = 0;

            SPU2StateIO.WriteInt32(data, ref offset, hist1);
            SPU2StateIO.WriteInt32(data, ref offset, hist2);

            for (int i = 0; i < 28; i++)
                SPU2StateIO.WriteInt16(data, ref offset, decodedBlock[i]);

            SPU2StateIO.WriteUInt32(data, ref offset, counter);
            SPU2StateIO.WriteInt32(data, ref offset, previousSampleIndex);

            for (int i = 0; i < 4; i++)
                SPU2StateIO.WriteInt32(data, ref offset, sampleHistory[i]);

            data[offset++] = (byte)(loopStart ? 1 : 0);
            data[offset++] = (byte)(loop ? 1 : 0);
            data[offset++] = (byte)(loopEnd ? 1 : 0);
            data[offset++] = (byte)(loopMode ? 1 : 0);

            volumeLeft.DumpState(data, ref offset);
            volumeRight.DumpState(data, ref offset);

            data[offset++] = (byte)(KeyOn ? 1 : 0);
            data[offset++] = (byte)(Noise ? 1 : 0);
            data[offset++] = (byte)(Modulated ? 1 : 0);
            data[offset++] = (byte)(HitIrqAddress ? 1 : 0);
            data[offset++] = (byte)(EndReached ? 1 : 0);

            SPU2StateIO.WriteInt16(data, ref offset, CurrentSample);
            SPU2StateIO.WriteInt32(data, ref offset, OutX);
            SPU2StateIO.WriteInt32(data, ref offset, AdsrCounter);
            SPU2StateIO.WriteUInt32(data, ref offset, CurrentAddress);
            data[offset++] = (byte)Phase;

            SPU2StateIO.WriteInt32(data, ref offset, adsrCycles);
            SPU2StateIO.WriteInt32(data, ref offset, adsrCyclesReload);
            SPU2StateIO.WriteInt32(data, ref offset, adsrLevelStep);
            SPU2StateIO.WriteInt32(data, ref offset, adsrSustainLevel);
            SPU2StateIO.WriteInt32(data, ref offset, adsrTarget);
            SPU2StateIO.WriteInt32(data, ref offset, adsrShift);
            SPU2StateIO.WriteInt32(data, ref offset, adsrStep);
            data[offset++] = (byte)(adsrExponential ? 1 : 0);
            data[offset++] = (byte)(adsrDecrease ? 1 : 0);

            for (int i = 0; i < 3; i++)
                SPU2StateIO.WriteInt16(data, ref offset, state->PreviousBlockTail[i]);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            hist1 = SPU2StateIO.ReadInt32(stateData, ref offset);
            hist2 = SPU2StateIO.ReadInt32(stateData, ref offset);

            for (int i = 0; i < 28; i++)
                decodedBlock[i] = SPU2StateIO.ReadInt16(stateData, ref offset);

            counter = SPU2StateIO.ReadUInt32(stateData, ref offset);
            previousSampleIndex = SPU2StateIO.ReadInt32(stateData, ref offset);

            for (int i = 0; i < 4; i++)
                sampleHistory[i] = SPU2StateIO.ReadInt32(stateData, ref offset);

            loopStart = stateData[offset++] != 0;
            loop = stateData[offset++] != 0;
            loopEnd = stateData[offset++] != 0;
            loopMode = stateData[offset++] != 0;

            volumeLeft.LoadState(stateData, ref offset);
            volumeRight.LoadState(stateData, ref offset);

            KeyOn = stateData[offset++] != 0;
            Noise = stateData[offset++] != 0;
            Modulated = stateData[offset++] != 0;
            HitIrqAddress = stateData[offset++] != 0;
            EndReached = stateData[offset++] != 0;

            CurrentSample = SPU2StateIO.ReadInt16(stateData, ref offset);
            OutX = SPU2StateIO.ReadInt32(stateData, ref offset);
            AdsrCounter = SPU2StateIO.ReadInt32(stateData, ref offset);
            CurrentAddress = SPU2StateIO.ReadUInt32(stateData, ref offset);
            Phase = (AdsrPhase)stateData[offset++];

            adsrCycles = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrCyclesReload = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrLevelStep = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrSustainLevel = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrTarget = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrShift = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrStep = SPU2StateIO.ReadInt32(stateData, ref offset);
            adsrExponential = stateData[offset++] != 0;
            adsrDecrease = stateData[offset++] != 0;
            for (int i = 0; i < 3; i++)
                state->PreviousBlockTail[i] = offset + 2 <= stateData.Length
                    ? SPU2StateIO.ReadInt16(stateData, ref offset) : (short)0;
        }
    }

    internal unsafe partial class Mixer
    {
        public byte[] DumpState()
        {
            byte[] data = new byte[4];
            int offset = 0;
            SPU2StateIO.WriteUInt32(data, ref offset, OutPos);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;
            OutPos = SPU2StateIO.ReadUInt32(stateData, ref offset) & 0x1FFu;
        }
    }
}
