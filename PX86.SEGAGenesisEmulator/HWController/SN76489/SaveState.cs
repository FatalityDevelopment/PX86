using System.IO;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class SN76489
    {
        internal void WriteState(BinaryWriter w)
        {
            for (int i = 0; i < 3; i++)
                w.Write(tonePeriod[i]);
            w.Write(volume);
            for (int i = 0; i < 4; i++)
            {
                w.Write(counter[i]);
                w.Write(output[i]);
            }
            w.Write(noise);
            w.Write(latch);
            w.Write(shiftRegister);
            w.Write(clockRemainder);
        }

        internal void ReadState(BinaryReader r)
        {
            for (int i = 0; i < 3; i++)
            {
                tonePeriod[i] = r.ReadUInt16();
                if (tonePeriod[i] > 0x3FF)
                    throw new InvalidDataException("Invalid Genesis PSG tone period.");
            }
            r.BaseStream.ReadExactly(volume);
            for (int i = 0; i < 4; i++)
            {
                counter[i] = r.ReadInt32();
                output[i] = r.ReadBoolean();
                if (volume[i] > 15 || counter[i] <= 0 || counter[i] > 0x3FF)
                    throw new InvalidDataException("Invalid Genesis PSG channel state.");
            }
            noise = r.ReadByte();
            latch = r.ReadByte();
            shiftRegister = r.ReadUInt16();
            clockRemainder = r.ReadInt32();
            if (noise > 7 || latch > 7 || clockRemainder < 0 || clockRemainder >= 240)
                throw new InvalidDataException("Invalid Genesis PSG state.");
        }
    }
}
