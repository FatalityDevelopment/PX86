using PX86;
using System;

namespace PX86.PS2Emulator
{
    internal unsafe static class ADPCM
    {
        private static readonly int[] F0 = { 0, 60, 115, 98, 122 };
        private static readonly int[] F1 = { 0, 0, -52, -55, -60 };

        // Takes the voice's state block directly: the decoded samples and the carry
        // history all live there, which is also the shape the emitted decoder uses.
        public static void DecodeBlock(
            byte* ram,
            int address,
            PX86.PS2Emulator.HWController.Spu2VoiceState* state)
        {
            short* output = state->DecodedBlock;
            for (int i = 0; i < 3; i++)
                state->PreviousBlockTail[i] = output[25 + i];
            int hist1 = state->Hist1;
            int hist2 = state->Hist2;

            byte header = ram[address + 0];

            int shift = header & 0x0F;
            int filter = (header >> 4) & 0x07;

            if (filter > 4)
                filter = 4;

            int outIndex = 0;

            for (int i = 0; i < 14; i++)
            {
                byte b = ram[address + 2 + i];

                DecodeNibble(b & 0x0F, shift, filter, output, ref outIndex, ref hist1, ref hist2);
                DecodeNibble(b >> 4, shift, filter, output, ref outIndex, ref hist1, ref hist2);
            }

            state->Hist1 = hist1;
            state->Hist2 = hist2;
        }

        private static void DecodeNibble(
            int nibble,
            int shift,
            int filter,
            short* output,
            ref int outIndex,
            ref int hist1,
            ref int hist2)
        {
            int sample = (short)((nibble << 12) & 0xF000);
            sample >>= shift;

            sample += ((hist1 * F0[filter]) + (hist2 * F1[filter])) >> 6;

            if (sample > short.MaxValue)
                sample = short.MaxValue;
            else if (sample < short.MinValue)
                sample = short.MinValue;

            hist2 = hist1;
            hist1 = sample;

            output[outIndex++] = (short)sample;
        }
    }
}
