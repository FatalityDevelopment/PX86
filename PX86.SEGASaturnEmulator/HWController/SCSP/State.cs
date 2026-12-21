using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public partial class SCSP
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(externalLeft);
            writer.Write(externalRight);
            writer.Write(samplePhase);
            writer.Write(mainInterrupt);
            writer.Write(MemoryMarshal.AsBytes(registers.AsSpan()));
            writer.Write(timerCounter);
            writer.Write(timerControl);
            writer.Write(MemoryMarshal.AsBytes(timerReload.AsSpan()));
            // Sound generator.
            writer.Write(MemoryMarshal.AsBytes(currentAddress.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(phaseFraction.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(inLoop.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(loopReverse.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(waveAccess.AsSpan()));
            writer.Write(envelopePhase);
            writer.Write(MemoryMarshal.AsBytes(envelopeLevel.AsSpan()));
            writer.Write(lfoCounter);
            writer.Write(MemoryMarshal.AsBytes(lfoTimer.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(soundStackDelay.AsSpan()));
            writer.Write(soundStackDelayIndex);
            writer.Write(keyExecute);
            writer.Write(lfsr);
            writer.Write(globalCounter);
            writer.Write(slotMonitor);
            // MIDI port.
            writer.Write(midiFlags);
            writer.Write(midiOutputCount);
            writer.Write(midiClockDivider);
            writer.Write(midiTransmitBits);
            // Effects DSP.
            writer.Write(MemoryMarshal.AsBytes(mixInputs.AsSpan()));
            writer.Write(dspRunning);
            writer.Write(dspCounter);
            writer.Write(dspAccumulator);
            writer.Write(dspFraction);
            writer.Write(dspY);
            writer.Write(dspAddress);
            writer.Write(dspMemory);
            writer.Write(dspBusAddress);
            writer.Write(dspBusWord);
            writer.Write(dspInputLatch);
            writer.Write(dspReadPending);
            writer.Write(dspWritePending);
            writer.Write(dspReadLinear);
        }

        internal void LoadState(BinaryReader reader)
        {
            externalLeft = reader.ReadInt16();
            externalRight = reader.ReadInt16();
            samplePhase = reader.ReadInt64();
            mainInterrupt = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(registers.AsSpan()));
            reader.BaseStream.ReadExactly(timerCounter);
            reader.BaseStream.ReadExactly(timerControl);
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(timerReload.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(currentAddress.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(phaseFraction.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(inLoop.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(loopReverse.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(waveAccess.AsSpan()));
            reader.BaseStream.ReadExactly(envelopePhase);
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(envelopeLevel.AsSpan()));
            reader.BaseStream.ReadExactly(lfoCounter);
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(lfoTimer.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(soundStackDelay.AsSpan()));
            soundStackDelayIndex = reader.ReadInt32();
            keyExecute = reader.ReadBoolean();
            lfsr = reader.ReadUInt32();
            globalCounter = reader.ReadUInt32();
            slotMonitor = reader.ReadUInt16();
            midiFlags = reader.ReadByte();
            midiOutputCount = reader.ReadInt32();
            midiClockDivider = reader.ReadInt32();
            midiTransmitBits = reader.ReadInt32();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(mixInputs.AsSpan()));
            dspRunning = reader.ReadBoolean();
            dspCounter = reader.ReadInt32();
            dspAccumulator = reader.ReadInt32();
            dspFraction = reader.ReadInt32();
            dspY = reader.ReadInt32();
            dspAddress = reader.ReadInt32();
            dspMemory = reader.ReadInt32();
            dspBusAddress = reader.ReadInt32();
            dspBusWord = reader.ReadInt32();
            dspInputLatch = reader.ReadInt32();
            dspReadPending = reader.ReadBoolean();
            dspWritePending = reader.ReadBoolean();
            dspReadLinear = reader.ReadBoolean();
            for (int i = 0; i < 3; i++)
                if (timerControl[i] > 7 || timerReload[i] < -1 || timerReload[i] > 255)
                    throw new InvalidDataException("Invalid SCSP timer state.");
            for (int slot = 0; slot < 32; slot++)
                if (envelopePhase[slot] > Release || (uint)envelopeLevel[slot] > 0x3FF || phaseFraction[slot] > 0x3FFF || lfoTimer[slot] == 0)
                    throw new InvalidDataException("Invalid SCSP slot state.");
            if ((uint)soundStackDelayIndex > 3 || midiOutputCount < 0 || midiOutputCount > 4 ||
                midiClockDivider < 0 || midiClockDivider >= 45 || midiTransmitBits < 0 || midiTransmitBits > 10)
                throw new InvalidDataException("Invalid SCSP state.");
            dmaActive = false;
            Error = string.Empty;
        }
    }
}
