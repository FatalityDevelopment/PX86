using System.IO;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class YM2612
    {
        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(registers);
            writer.Write(addresses);
            for (int i = 0; i < 24; i++)
            {
                writer.Write(phase[i]);
                writer.Write(envelope[i]);
                writer.Write(envelopeState[i]);
                writer.Write(keyed[i]);
            }
            foreach (double sample in feedback) writer.Write(sample);
            writer.Write(timerA);
            writer.Write(timerB);
            writer.Write(timerACycles);
            writer.Write(timerBCycles);
            writer.Write(clockRemainder);
            writer.Write(busyCycles);
            writer.Write(status);
            writer.Write(dac);
            writer.Write(dacEnabled);
            writer.Write(Left);
            writer.Write(Right);
            writer.Write(envelopeClock);
            writer.Write(frequencyHigh);
            writer.Write(specialFrequencyHigh);
            writer.Write(lfoClock);
            writer.Write(lfoPhase);
            writer.Write(ssgInverted);
        }

        internal void ReadState(BinaryReader reader, int version)
        {
            reader.BaseStream.ReadExactly(registers);
            reader.BaseStream.ReadExactly(addresses);
            for (int i = 0; i < 24; i++)
            {
                phase[i] = reader.ReadUInt32();
                envelope[i] = reader.ReadDouble();
                envelopeState[i] = reader.ReadByte();
                keyed[i] = reader.ReadBoolean();
            }
            for (int i = 0; i < feedback.Length; i++) feedback[i] = reader.ReadDouble();
            timerA = reader.ReadInt32();
            timerB = reader.ReadInt32();
            timerACycles = reader.ReadInt32();
            timerBCycles = reader.ReadInt32();
            clockRemainder = reader.ReadInt32();
            busyCycles = reader.ReadInt32();
            status = reader.ReadByte();
            dac = reader.ReadByte();
            dacEnabled = reader.ReadBoolean();
            Left = reader.ReadInt32();
            Right = reader.ReadInt32();
            envelopeClock = version == 3 ? 0 : reader.ReadInt32();
            if (version >= 5)
            {
                frequencyHigh = reader.ReadByte();
                specialFrequencyHigh = reader.ReadByte();
                lfoClock = reader.ReadInt32();
                lfoPhase = reader.ReadInt32();
                if (frequencyHigh > 63 || specialFrequencyHigh > 63 || lfoClock < 0 || lfoClock >= 108 || lfoPhase < 0 || lfoPhase > 127)
                    throw new InvalidDataException("Invalid Genesis FM frequency or LFO state.");
            }
            else
            {
                frequencyHigh = specialFrequencyHigh = 0;
                lfoClock = lfoPhase = 0;
            }
            ssgInverted = version >= 7 ? reader.ReadUInt32() : 0;
            if ((ssgInverted & 0xFF000000) != 0)
                throw new InvalidDataException("Invalid Genesis FM SSG-EG state.");
            if (envelopeClock < 0 || envelopeClock >= 49152)
                throw new InvalidDataException("Invalid Genesis FM envelope clock.");
        }
    }
}
