using System;

namespace PX86.GCEmulator.HLE.NoBios
{
    // The replacement for the console font that games read from the IPL ROM: the characters 20-FF,
    // in the ROM's sheet format and packing (Yay0).
    internal static unsafe partial class Font
    {
        private const uint Address = 0x1FCF00;          // Latin characters
        private const uint JapaneseAddress = 0x1AFF00;  // the same characters for a program that asks for this one

        internal static void Load(uint* ipl)
        {
            Data.CopyTo(new Span<uint>(ipl + Address / 4, Data.Length));
            Data.CopyTo(new Span<uint>(ipl + JapaneseAddress / 4, Data.Length));
        }
    }
}
