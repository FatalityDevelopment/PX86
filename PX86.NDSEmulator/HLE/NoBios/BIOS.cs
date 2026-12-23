using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HLE.NoBios
{
    // The replacement for the ARM9 and ARM7 BIOS files: exception vectors, the interrupt
    // dispatcher and the software interrupt services, written from their documented behaviour and
    // assembled into the BIOS memory at start. Both CPUs run it like any other code, so services
    // are interruptible, may wait, and call back into the game as on the console.
    //
    // It is no boot ROM: Fast Boot starts the cartridge. The ARM7 BIOS also holds the key table
    // for encrypted cartridge dumps, which is not reproduced; its place stays empty.
    internal static partial class BIOS
    {
        private const int KeyTable = 0x30, KeyTableSize = 0x1048;
        private static byte[]? arm9Image, arm7Image;

        internal static ReadOnlySpan<byte> ARM9Image => arm9Image ??= BuildARM9();
        internal static ReadOnlySpan<byte> ARM7Image => arm7Image ??= BuildARM7();

        private static byte[] BuildARM9()
        {
            GuestCode code = new(0xFFFF0000, RAM.SIZE_ARM9_BIOS, ARM946ES.Assemble);
            code.Code(Vectors);
            code.Code(ARM9Interrupt);
            code.Code(Dispatcher);
            code.Label("services");
            Services(code, new()
            {
                [0x00] = "soft_reset", [0x03] = "wait_by_loop", [0x04] = "intr_wait", [0x05] = "vblank_intr_wait",
                [0x06] = "halt", [0x09] = "div", [0x0B] = "cpu_set", [0x0C] = "cpu_fast_set", [0x0D] = "sqrt",
                [0x0E] = "crc16", [0x0F] = "is_debugger", [0x10] = "bit_unpack", [0x11] = "lz77_8",
                [0x12] = "lz77_16", [0x13] = "huffman", [0x14] = "rle_8", [0x15] = "rle_16", [0x16] = "diff_8",
                [0x18] = "diff_16", [0x1F] = "custom_post"
            });
            code.Code(ARM9Services);
            code.Code(ARM9Copy);
            code.Code(CommonServices);
            code.Code(Decompression);
            CrcTable(code);
            return code.Build();
        }

        private static byte[] BuildARM7()
        {
            GuestCode code = new(0, RAM.SIZE_ARM7_BIOS, ARM7TDMI.Assemble);
            code.Code(Vectors);
            code.Seek(KeyTable + KeyTableSize);
            code.Code(ARM7Interrupt);
            code.Code(Dispatcher);
            code.Label("services");
            Services(code, new()
            {
                [0x00] = "soft_reset", [0x03] = "wait_by_loop", [0x04] = "intr_wait", [0x05] = "vblank_intr_wait",
                [0x06] = "halt", [0x07] = "sleep", [0x08] = "sound_bias", [0x09] = "div", [0x0B] = "cpu_set",
                [0x0C] = "cpu_fast_set", [0x0D] = "sqrt", [0x0E] = "crc16", [0x0F] = "is_debugger",
                [0x10] = "bit_unpack", [0x11] = "lz77_8", [0x12] = "lz77_16", [0x13] = "huffman", [0x14] = "rle_8",
                [0x15] = "rle_16", [0x1A] = "sine_table", [0x1B] = "pitch_table", [0x1C] = "volume_table",
                [0x1D] = "boot_procs", [0x1F] = "custom_halt"
            });
            code.Code(ARM7Services);
            code.Code(ARM7Copy);
            code.Code(CommonServices);
            code.Code(Decompression);
            CrcTable(code);
            SoundTables(code);
            return code.Build();
        }

        private static void Services(GuestCode code, Dictionary<int, string> services)
        {
            for (int number = 0; number < 0x20; number++)
                code.Code(".word " + services.GetValueOrDefault(number, "exception"));
        }

        // CRC-16 (reflected 8005h) of each nibble.
        private static void CrcTable(GuestCode code)
        {
            code.Label("crc_table");
            Span<byte> table = stackalloc byte[32];
            for (int nibble = 0; nibble < 16; nibble++)
            {
                int crc = nibble;
                for (int bit = 0; bit < 4; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0);
                BitConverter.TryWriteBytes(table[(nibble * 2)..], (ushort)crc);
            }
            code.Data(table);
        }

        private static void SoundTables(GuestCode code)
        {
            // A quarter sine wave in 64 steps, 1.15 fixed point.
            code.Label("sine_data");
            byte[] sine = new byte[64 * 2];
            for (int i = 0; i < 64; i++)
                BitConverter.TryWriteBytes(sine.AsSpan(i * 2), (ushort)Math.Round(Math.Sin(i * Math.PI / 128) * 0x7FFF));
            code.Data(sine);

            // The fraction of a frequency ratio over one octave, in 1/64 semitones.
            code.Label("pitch_data");
            byte[] pitch = new byte[768 * 2];
            for (int i = 0; i < 768; i++)
                BitConverter.TryWriteBytes(pitch.AsSpan(i * 2), (ushort)Math.Round((Math.Pow(2, i / 768.0) - 1) * 0x10000));
            code.Data(pitch);

            // Channel volume for an attenuation in 0.1 dB steps (index 723 = 0 dB), scaled up by the
            // channel's volume divider (16, 4, 2, 1) for the range the index lies in.
            code.Label("volume_data");
            byte[] volume = new byte[724];
            for (int i = 0; i < volume.Length; i++)
            {
                int divider = i < 723 - 240 ? 16 : i < 723 - 120 ? 4 : i < 723 - 60 ? 2 : 1;
                volume[i] = (byte)Math.Min(127, Math.Round(128 * divider * Math.Pow(10, (i - 723) / 200.0)));
            }
            code.Data(volume);
        }
    }
}
