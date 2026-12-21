namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class SCSP
    {
        // MIDI port. No MIDI device is attached: the input FIFO stays empty and
        // the four-byte output FIFO drains at the 31.25 kbaud serial rate.
        private const byte MidiInputEmpty = 0x01, MidiOutputEmpty = 0x08, MidiOutputFull = 0x10;
        private byte midiFlags;
        private int midiOutputCount;
        private int midiClockDivider, midiTransmitBits;

        private void ResetMIDI()
        {
            midiFlags = MidiInputEmpty | MidiOutputEmpty;
            midiOutputCount = 0;
            midiClockDivider = midiTransmitBits = 0;
        }

        // MIBUF read with an empty input FIFO.
        private static uint ReadMIDIInput() => 0;

        private void WriteMIDIOutput()
        {
            if (midiOutputCount == 4)
                return;
            midiOutputCount++;
            midiFlags &= unchecked((byte)~MidiOutputEmpty);
            if (midiOutputCount == 4)
                midiFlags |= MidiOutputFull;
            registers[0x420 / 2] &= unchecked((ushort)~0x200);
            registers[0x42C / 2] &= unchecked((ushort)~0x200);
            UpdateMainInterrupt();
        }

        // One bit period is 45/32 samples; a byte occupies ten bit periods.
        private void RunMIDI()
        {
            midiClockDivider += 32;
            if (midiClockDivider < 45)
                return;
            midiClockDivider -= 45;
            if (midiTransmitBits == 0 && midiOutputCount != 0)
            {
                midiTransmitBits = 10;
                midiOutputCount--;
                midiFlags &= unchecked((byte)~MidiOutputFull);
                if (midiOutputCount == 0)
                {
                    midiFlags |= MidiOutputEmpty;
                    RaisePending(0x200);
                }
            }
            if (midiTransmitBits != 0)
                midiTransmitBits--;
        }
    }
}
