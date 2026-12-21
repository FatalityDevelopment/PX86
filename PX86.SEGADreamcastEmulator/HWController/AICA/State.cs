using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class AICA
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Write(RAM.Bytes(RAM.AICA_RAM));
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.AICA_RAM));
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid AICA state.");
        }

        // States of format 1 kept KYONB on slots whose one-shot sample had ended.
        internal void DropFinishedKeys()
        {
            for (int slot = 0; slot < 64; slot++)
                if (envelopePhase[slot] == Release && envelopeLevel[slot] == 0x3FF)
                    registers[slot * 0x80 + 1] &= 0xBF;
        }

        internal void WriteState(BinaryWriter writer)
        {
            StoreEffects();
            writer.Write(registers);
            writer.Put<ushort>([mcieb, mcipd, scieb, scipd, scilv0, scilv1, scilv2]);
            writer.Put(timerControl); writer.Put(timerBase); writer.Write(timerStart);
            writer.Write(ArmReset);
            writer.Write(armPhase); writer.Write(armOverrun); writer.Write(armLevel); writer.Write(timerDue);
            writer.Write(rtcSeconds); writer.Write(rtcCycle); writer.Write(rtcWriteEnable);
            writer.Put(currentAddress); writer.Put(phaseFraction); writer.Write(envelopePhase); writer.Put(envelopeLevel);
            writer.Write(lfoCounter); writer.Put(lfoTimer); writer.Put(adpcmSample); writer.Put(adpcmStep);
            writer.Put(loopSample); writer.Put(loopStep); writer.Put(loopSaved); writer.Put(loopEnd);
            writer.Write(keyExecute); writer.Write(lfsr); writer.Write(sampleCounter); writer.Write(samplePhase);
            writer.Put(mixInputs); writer.Write(dspRunning);
            writer.Put<int>([dspCounter, dspAccumulator, dspFraction, dspY, dspAddress, dspMemory, dspBusAddress, dspBusWord, dspInputLatch]);
            writer.Write(dspReadPending); writer.Write(dspWritePending); writer.Write(dspReadLinear);
            writer.Write(filterPhase); writer.Put(filterLevel); writer.Put(filterHistory1); writer.Put(filterHistory2);
        }

        internal void ReadState(BinaryReader reader)
        {
            programStale = true;
            effectsLoaded = false;
            reader.BaseStream.ReadExactly(registers);
            Span<ushort> h = stackalloc ushort[7];
            reader.Get(h);
            mcieb = h[0]; mcipd = h[1]; scieb = h[2]; scipd = h[3]; scilv0 = h[4]; scilv1 = h[5]; scilv2 = h[6];
            reader.Get(timerControl); reader.Get(timerBase); reader.BaseStream.ReadExactly(timerStart);
            ArmReset = reader.ReadBoolean();
            armPhase = reader.ReadUInt64(); armOverrun = reader.ReadInt64(); armLevel = reader.ReadInt32(); timerDue = reader.ReadUInt64();
            rtcSeconds = reader.ReadUInt32(); rtcCycle = reader.ReadUInt64(); rtcWriteEnable = reader.ReadBoolean();
            reader.Get(currentAddress); reader.Get(phaseFraction); reader.BaseStream.ReadExactly(envelopePhase); reader.Get(envelopeLevel);
            reader.BaseStream.ReadExactly(lfoCounter); reader.Get(lfoTimer); reader.Get(adpcmSample); reader.Get(adpcmStep);
            reader.Get(loopSample); reader.Get(loopStep); reader.Get(loopSaved); reader.Get(loopEnd);
            keyExecute = reader.ReadBoolean(); lfsr = reader.ReadUInt32(); sampleCounter = reader.ReadUInt32(); samplePhase = reader.ReadUInt64();
            reader.Get(mixInputs); dspRunning = reader.ReadBoolean();
            Span<int> dsp = stackalloc int[9];
            reader.Get(dsp);
            dspCounter = dsp[0]; dspAccumulator = dsp[1]; dspFraction = dsp[2]; dspY = dsp[3]; dspAddress = dsp[4];
            dspMemory = dsp[5]; dspBusAddress = dsp[6] & 0x1FFFFE; dspBusWord = dsp[7]; dspInputLatch = dsp[8];
            dspReadPending = reader.ReadBoolean(); dspWritePending = reader.ReadBoolean(); dspReadLinear = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(filterPhase); reader.Get(filterLevel); reader.Get(filterHistory1); reader.Get(filterHistory2);
        }
    }
}
