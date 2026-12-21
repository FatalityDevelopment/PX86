namespace PX86.SEGADreamcastEmulator.HWController
{
    // Visual Memory Unit in a controller's first expansion slot: 128 KiB of flash
    // (256 blocks of 512 bytes) plus the LCD and clock functions.
    public sealed unsafe partial class Maple
    {
        public const int VmuBytes = 128 * 1024;
        private const uint FT_STORAGE = 0x02000000u, FT_LCD = 0x04000000u, FT_CLOCK = 0x08000000u; // big-endian 2, 4, 8

        // Present per port (settings), contents and whether they changed since the last save.
        public readonly bool[] VmuPresent = new bool[4];
        public readonly byte[][] Vmu = [new byte[VmuBytes], new byte[VmuBytes], new byte[VmuBytes], new byte[VmuBytes]];
        public readonly bool[] VmuDirty = new bool[4];

        // A freshly formatted card: root block 255, FAT 254, directory 253-241, 200 user blocks.
        public static void FormatVmu(byte[] image)
        {
            Array.Clear(image);
            Span<byte> root = image.AsSpan(255 * 512, 512);
            root[..16].Fill(0x55);
            root[0x46] = 254; root[0x48] = 1;      // FAT location, size
            root[0x4A] = 253; root[0x4C] = 13;     // directory location, size
            root[0x50] = 200;                      // user blocks
            Span<byte> fat = image.AsSpan(254 * 512, 512);
            for (int block = 0; block < 256; block++)
            {
                ushort entry = 0xFFFC;                                  // free
                if (block == 254 || block == 255 || block == 241) entry = 0xFFFA; // end of chain
                else if (block > 241 && block <= 253) entry = (ushort)(block - 1);   // directory chain
                fat[block * 2] = (byte)entry;
                fat[block * 2 + 1] = (byte)(entry >> 8);
            }
        }

        // Commands to the expansion unit at slot 1; the reply comes from that address.
        private int VmuTransfer(int port, uint command, uint data, int dataWords, Span<uint> payload, out uint reply, out int length)
        {
            reply = 0x07; // acknowledge
            length = 0;
            byte[] card = Vmu[port];
            uint function = 0, location = 0;
            if (dataWords >= 1 && hw.sh4.tlb.Bus_Read(0xA0000000u | data, 32, out function) < 0) return hw.Fail("Maple VMU frame read failed.");
            if (dataWords >= 2 && hw.sh4.tlb.Bus_Read(0xA0000000u | data + 4, 32, out location) < 0) return hw.Fail("Maple VMU frame read failed.");
            // Location (big-endian on the bus): partition, phase, block high, block low.
            uint swapped = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(location);
            int block = (int)(swapped & 0xFFFF), phase = (int)((swapped >> 16) & 0xFF);
            switch (command)
            {
                case 0x01: // Device request
                case 0x02: // All status
                {
                    reply = command == 0x01 ? 0x05u : 0x06u;
                    length = 28;
                    Span<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(payload);
                    bytes[..112].Clear();
                    payload[0] = FT_STORAGE | FT_LCD | FT_CLOCK;
                    payload[1] = 0x403F7E7Eu;   // clock
                    payload[2] = 0x00100500u;   // LCD 48x32
                    payload[3] = 0x00410F00u;   // storage: 256 blocks of 512 bytes, 4 write phases
                    bytes[16] = 0xFF;           // all regions
                    bytes[17] = 0x00;
                    const string productName = "Visual Memory";
                    const string license = "Produced By or Under License From SEGA ENTERPRISES,LTD.";
                    bytes.Slice(18, 30).Fill((byte)' ');
                    for (int k = 0; k < productName.Length; k++) bytes[18 + k] = (byte)productName[k];
                    bytes.Slice(48, 60).Fill((byte)' ');
                    for (int k = 0; k < license.Length; k++) bytes[48 + k] = (byte)license[k];
                    bytes[108] = 0x7C; bytes[109] = 0x00; // standby current 12.4 mA
                    bytes[110] = 0x82; bytes[111] = 0x00; // maximum current 13.0 mA
                    return 0;
                }
                case 0x03: // Reset
                case 0x04: // Shutdown
                    return 0;
                case 0x09: // Get condition: the clock
                    if (function == FT_CLOCK)
                    {
                        DateTime now = DateTime.Now;
                        reply = 0x08;
                        length = 3;
                        payload[0] = FT_CLOCK;
                        payload[1] = (uint)(now.Year >> 8) | (uint)(now.Year & 0xFF) << 8 | (uint)now.Month << 16 | (uint)now.Day << 24;
                        payload[2] = (uint)now.Hour | (uint)now.Minute << 8 | (uint)now.Second << 16 | (uint)((int)now.DayOfWeek + 6) % 7 << 24;
                        return 0;
                    }
                    reply = 0xFE; // function not supported
                    return 0;
                case 0x0A: // Get media info
                {
                    if (function != FT_STORAGE) { reply = 0xFE; return 0; }
                    reply = 0x08;
                    length = 7;
                    Span<ushort> info = System.Runtime.InteropServices.MemoryMarshal.Cast<uint, ushort>(payload.Slice(1, 6));
                    payload[0] = FT_STORAGE;
                    info[0] = 0xFF;   // total size (last block)
                    info[1] = 0;      // partition
                    info[2] = 0xFF;   // system area (root block)
                    info[3] = 0xFE;   // FAT
                    info[4] = 1;      // FAT blocks
                    info[5] = 0xFD;   // directory
                    info[6] = 13;     // directory blocks
                    info[7] = 0;      // volume icon / reserved
                    info[8] = 0xC8;   // save area
                    info[9] = 0x1F;   // save area blocks
                    info[10] = 0; info[11] = 0;
                    return 0;
                }
                case 0x0B: // Block read: the whole 512-byte block
                {
                    if (function != FT_STORAGE) { reply = 0xFE; return 0; }
                    if ((uint)block > 255) { reply = 0xFA; return 0; } // file error
                    reply = 0x08;
                    length = 2 + 128;
                    payload[0] = FT_STORAGE;
                    payload[1] = location;
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(card.AsSpan(block * 512, 512)).CopyTo(payload.Slice(2, 128));
                    return 0;
                }
                case 0x0C: // Block write: one of four 128-byte phases (LCD writes are accepted)
                {
                    if (function == FT_LCD) return 0;
                    if (function != FT_STORAGE) { reply = 0xFE; return 0; }
                    int words = dataWords - 2;
                    if ((uint)block > 255 || phase > 3 || words < 0 || words > 32) { reply = 0xFA; return 0; }
                    int at = block * 512 + phase * 128;
                    for (int k = 0; k < words; k++)
                    {
                        if (hw.sh4.tlb.Bus_Read(0xA0000000u | data + 8 + (uint)k * 4, 32, out uint word) < 0)
                            return hw.Fail("Maple VMU frame read failed.");
                        card[at + k * 4] = (byte)word;
                        card[at + k * 4 + 1] = (byte)(word >> 8);
                        card[at + k * 4 + 2] = (byte)(word >> 16);
                        card[at + k * 4 + 3] = (byte)(word >> 24);
                    }
                    VmuDirty[port] = true;
                    return 0;
                }
                case 0x0D: // Get last error (block write complete)
                case 0x0E: // Set condition (clock / beep)
                    return 0;
            }
            // Commands the memory card does not know: "unknown command".
            reply = 0xFD;
            length = 0;
            return 0;
        }
    }
}
