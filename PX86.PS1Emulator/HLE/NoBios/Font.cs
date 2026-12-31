using System;

namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement for the font in the BIOS: the Shift-JIS symbols and letters 0x8140-0x84BE,
    // then the kanji 0x889F-0x9872. 16x15 pixels each, one bit a pixel, high bit first, in the
    // console's order.
    internal static partial class Font
    {
        // First and last code of each run without gaps.
        internal static readonly (int First, int Last)[] Ranges =
        [
            (0x8140, 0x817E), (0x8180, 0x81AC), (0x81B8, 0x81BF), (0x81C8, 0x81CE), (0x81DA, 0x81E8), (0x81F0, 0x81F7), (0x81FC, 0x81FC),
            (0x824F, 0x8258), (0x8260, 0x8279), (0x8281, 0x829A), (0x829F, 0x82F1), (0x8340, 0x837E), (0x8380, 0x8396), (0x839F, 0x83B6),
            (0x83BF, 0x83D6), (0x8440, 0x8460), (0x8470, 0x847E), (0x8480, 0x8491), (0x849F, 0x84BE)
        ];

        internal static void Load(Span<byte> rom) => Data.CopyTo(rom);
    }
}
