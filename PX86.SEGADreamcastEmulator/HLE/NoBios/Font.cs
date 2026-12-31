using System;
using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.HLE.NoBios
{
    // The replacement for the font in the boot ROM: 288 narrow characters (12x24: ASCII, Latin-1,
    // half-width Japanese), then the 7056 wide ones of JIS X 0208 (24x24). One bit a pixel, high bit
    // first, rows without gaps. The ROM's own symbols that follow stay blank.
    internal static partial class Font
    {
        private const int Start = 0x100020;

        internal static void Load(Span<byte> rom) => MemoryMarshal.AsBytes(Data).CopyTo(rom[Start..]);
    }
}
