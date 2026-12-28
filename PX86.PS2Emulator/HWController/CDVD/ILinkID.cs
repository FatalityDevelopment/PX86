using System;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private const int NvramSize = 0x400;
        // What PX86's own BIOS writes to an empty NVRAM when it starts.
        private static ReadOnlySpan<byte> ProvidedILinkID => [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0];

        // The ID a console with this BIOS file has, without starting it.
        internal static byte[] ReadILinkID(string biosFile)
        {
            byte[] bios = File.ReadAllBytes(biosFile);
            byte[] nvram = new byte[NvramSize];
            string file = Path.ChangeExtension(biosFile, ".NVM");
            if (File.Exists(file))
            {
                byte[] original = File.ReadAllBytes(file);
                if (original.Length <= NvramSize) original.CopyTo(nvram, 0);
            }
            file = Path.ChangeExtension(biosFile, ".NVM2");
            if (File.Exists(file))
            {
                byte[] saved = File.ReadAllBytes(file);
                if (saved.Length == NvramSize && saved.AsSpan().IndexOfAnyExcept((byte)0) >= 0) nvram = saved;
            }
            int offset = (RomVersion(bios) >= LayoutV170Plus.BiosVersion ? LayoutV170Plus : LayoutPreV170).IlinkIdOffset;
            byte[] id = nvram.AsSpan(offset, 8).ToArray();
            if (id.AsSpan().IndexOfAnyExcept((byte)0) < 0 && bios.AsSpan().IndexOf(ProvidedILinkID) >= 0) ProvidedILinkID.CopyTo(id);
            return id;
        }

        private static int RomVersion(ReadOnlySpan<byte> bios)
        {
            int entry = bios.IndexOf("RESET\0\0\0\0\0"u8);
            for (int file = 0; entry >= 0 && entry + 16 <= bios.Length && bios[entry] != 0; entry += 16)
            {
                int size = BitConverter.ToInt32(bios[(entry + 12)..]);
                if (size < 0 || size > bios.Length - file) break;
                if (bios.Slice(entry, 7).SequenceEqual("ROMVER\0"u8) && size >= 4)
                {
                    ReadOnlySpan<byte> text = bios.Slice(file, 4);
                    if (text.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0) break;
                    return ((text[0] - '0') * 10 + text[1] - '0') << 8 | (text[2] - '0') * 10 + text[3] - '0';
                }
                file += (size + 15) & ~15;
            }
            return 0x13C; // v1.60
        }
    }
}
