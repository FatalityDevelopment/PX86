using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using PX86.SEGAGenesisEmulator.Memory;
using Hardware = PX86.SEGAGenesisEmulator.HWController.HWController;

namespace PX86.SEGAGenesisEmulator.SaveStates
{
    // Same archive convention as the PS2 emulator: one verified binary entry per hardware owner.
    // Only emulator state is stored; native Vulkan and WASAPI resources remain owned by the host.
    public static unsafe class SaveState
    {

        internal const int FormatVersion = 8;
        private static readonly string[] Sections = ["cpuio", "hwcontroller", "memory", "m68000", "z80", "controller", "cartridge", "vdp", "psg", "ym2612"];

        private static void WriteSection(BinaryWriter w, string section, Program console)
        {
            Hardware hw = console.hw;
            switch (section)
            {
                case "hwcontroller": hw.WriteAudioState(w); break;
                case "memory": w.Write(new ReadOnlySpan<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM)); w.Write(new ReadOnlySpan<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM)); break;
                case "m68000": hw.m68000.WriteState(w); break;
                case "z80": hw.z80.WriteState(w); break;
                case "cpuio": hw.cpuio.WriteState(w); break;
                case "controller": hw.controller.WriteState(w); break;
                case "cartridge": hw.cartridge.WriteState(w); break;
                case "vdp": hw.vdp.WriteState(w); break;
                case "psg": hw.psg.WriteState(w); break;
                case "ym2612": hw.ym2612.WriteState(w); break;
            }
        }

        // State IO is a cold path. Count without copying, then serialize once
        // into a pooled backing array. No MemoryStream growth or ToArray copy.
        private static StateBuffer Dump(string section, Program console)
        {
            using var counter = new SectionSizeStream();
            using (var writer = new BinaryWriter(counter, System.Text.Encoding.UTF8, true))
                WriteSection(writer, section, console);
            StateBuffer buffer = new(checked((int)counter.Length));
            try
            {
                using var stream = new MemoryStream(buffer.Data!, 0, buffer.Length, true);
                using var writer = new BinaryWriter(stream);
                WriteSection(writer, section, console);
                if (stream.Position != buffer.Length) throw new InvalidDataException("Unexpected serialized state length: " + section);
                StateBuffer result = buffer;
                buffer = default;
                return result;
            }
            finally { buffer.Release(); }
        }

        private static void Restore(string section, StateBuffer bytes, Program console, int version = FormatVersion)
        {
            using var stream = new MemoryStream(bytes.Data!, 0, bytes.Length, false);
            using var r = new BinaryReader(stream);
            Hardware hw = console.hw;
            switch (section)
            {
                case "hwcontroller": hw.ReadAudioState(r); break;
                case "memory": r.BaseStream.ReadExactly(new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM)); r.BaseStream.ReadExactly(new Span<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM)); break;
                case "m68000": hw.m68000.ReadState(r); break;
                case "z80": hw.z80.ReadState(r, version); break;
                case "cpuio": hw.cpuio.ReadState(r, hw.cartridge.PAL, hw.cartridge.Overseas); break;
                case "controller": hw.controller.ReadState(r); break;
                case "cartridge": hw.cartridge.ReadState(r, version); break;
                case "vdp": hw.vdp.ReadState(r, hw.cartridge.PAL, version); break;
                case "psg": hw.psg.ReadState(r); break;
                case "ym2612": hw.ym2612.ReadState(r, version); break;
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected state section length: " + section);
        }

        public static bool Save(string path, Program console)
        {
            Hardware hw = console.hw;
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    using (var version = new BinaryWriter(zip.CreateEntry("format.sbin").Open())) version.Write(FormatVersion);
                    Span<byte> identity = stackalloc byte[32];
                    SHA256.HashData(hw.cartridge.ROM.AsSpan(0, hw.cartridge.ROMSize), identity);
                    WriteEntry(zip, "rom", identity);
                    foreach (string section in Sections)
                    {
                        StateBuffer buffer = Dump(section, console);
                        try { WriteEntry(zip, section, buffer.Span); }
                        finally { buffer.Release(); }
                    }
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static bool Load(string path, Program console)
        {
            Hardware hw = console.hw;
            StateBuffer[] incoming = new StateBuffer[Sections.Length];
            StateBuffer[] original = new StateBuffer[Sections.Length];
            int version = FormatVersion;
            try
            {
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                    var format = zip.GetEntry("format.sbin");
                    if (format == null || format.Length != 4) return false;
                    using (var reader = new BinaryReader(format.Open())) version = reader.ReadInt32();
                    if (version < 3 || version > FormatVersion) return false;
                    if (!MatchesIdentity(zip, "rom", hw.cartridge.ROM.AsSpan(0, hw.cartridge.ROMSize))) return false;
                    for (int i = 0; i < Sections.Length; i++)
                    {
                        original[i] = Dump(Sections[i], console);
                        int expectedLength = original[i].Length;
                        if (version < 8 && Sections[i] == "vdp")
                            expectedLength -= 4 * sizeof(ushort);
                        if (version < 7 && Sections[i] == "ym2612")
                            expectedLength -= sizeof(uint);
                        if (version < 6 && Sections[i] == "z80")
                            expectedLength -= sizeof(int);
                        if (version < 5)
                        {
                            switch (Sections[i])
                            {
                                case "vdp": expectedLength -= sizeof(ushort) + 80 * 4; break;
                                case "cartridge": expectedLength -= 9; break;
                                case "ym2612": expectedLength -= 2 + sizeof(int) * 2; break;
                            }
                        }
                        if (version == 3 && Sections[i] == "ym2612")
                            expectedLength -= sizeof(int);
                        if (!ReadEntry(zip, Sections[i], out incoming[i]) ||
                            incoming[i].Length != expectedLength) return false;
                    }
                }
                catch (IOException) { return false; }
                catch (InvalidDataException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                // Preserve pending writes to the previously selected hardware before
                // restoring another device. The incoming state is never written to disk
                // until every section has restored successfully.
                if (hw.cartridge.Flush() < 0) return false;
                // No live state is touched until all entries and their hashes are verified.
                try
                {
                    for (int i = 0; i < Sections.Length; i++) Restore(Sections[i], incoming[i], console, version);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException)
                {
                    for (int i = 0; i < Sections.Length; i++) Restore(Sections[i], original[i], console);
                    return false;
                }
            }
            finally
            {
                // Both successful loads and every early-rejection/rollback path
                // return all rentals. Nothing retains a reference to a state copy.
                for (int i = 0; i < Sections.Length; i++)
                {
                    incoming[i].Release();
                    original[i].Release();
                }
            }
        }

        private static bool MatchesIdentity(ZipArchive zip, string name, ReadOnlySpan<byte> data)
        {
            if (!ReadEntry(zip, name, out StateBuffer saved)) return false;
            try
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(data, hash);
                return hash.SequenceEqual(saved.Span);
            }
            finally { saved.Release(); }
        }

        private static void WriteEntry(ZipArchive zip, string name, ReadOnlySpan<byte> data)
        {
            using Stream stream = zip.CreateEntry(name + ".sbin", CompressionLevel.Optimal).Open();
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(data, hash);
            stream.Write(hash);
            stream.Write(data);
        }

        private static bool ReadEntry(ZipArchive zip, string name, out StateBuffer buffer)
        {
            buffer = default;
            var entry = zip.GetEntry(name + ".sbin");
            long maximum = 16 * 1024 * 1024;
            if (entry == null || entry.Length < 32 || entry.Length > maximum) return false;
            using Stream stream = entry.Open();
            Span<byte> expected = stackalloc byte[32];
            stream.ReadExactly(expected);
            StateBuffer candidate = new((int)entry.Length - 32);
            try
            {
                stream.ReadExactly(candidate.Data!.AsSpan(0, candidate.Length));
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(candidate.Span, hash);
                if (!hash.SequenceEqual(expected)) return false;
                buffer = candidate;
                candidate = default;
                return true;
            }
            finally { candidate.Release(); }
        }

        private struct StateBuffer
        {
            public byte[]? Data;
            public int Length;
            public readonly ReadOnlySpan<byte> Span => Data.AsSpan(0, Length);

            public StateBuffer(int length)
            {
                Data = ArrayPool<byte>.Shared.Rent(length);
                Length = length;
            }

            public void Release()
            {
                if (Data == null) return;
                ArrayPool<byte>.Shared.Return(Data);
                Data = null;
                Length = 0;
            }
        }

        // BinaryWriter uses this only to count the hardware section's encoded
        // length. No state data is stored and no backing buffer is allocated.
        private sealed class SectionSizeStream : Stream
        {
            private long length;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => length;
            public override long Position { get => length; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override void Write(byte[] buffer, int offset, int count) => length += count;
            public override void Write(ReadOnlySpan<byte> buffer) => length += buffer.Length;
            public override void WriteByte(byte value) => length++;
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
