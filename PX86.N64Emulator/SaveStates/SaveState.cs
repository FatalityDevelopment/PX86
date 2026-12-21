using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.SaveStates
{
    public static class SaveState
    {
        // Slot files and selection belong to this console's save-state subsystem.
        internal static string StateDirectory(string gameFile)
        {
            string file = Path.GetFileName(gameFile);
            if (string.IsNullOrWhiteSpace(file)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(file)));
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo 64", "SaveStates", hash);
        }

        public static string GetSlotPath(string gameFile, int slot)
        {
            if (slot < 0 || slot >= 10) return string.Empty;
            string directory = StateDirectory(gameFile);
            if (directory.Length == 0) return string.Empty;
            string path = Path.Combine(directory, $"Slot{slot}.sav");
            return File.Exists(path) ? path : string.Empty;
        }

        public static (int Slot, string Name)[] GetSlots(string gameFile)
        {
            string directory = StateDirectory(gameFile);
            if (directory.Length == 0) return [];
            string[] names = new string[10];
            try
            {
                string cfg = Path.Combine(directory, "Slots.cfg");
                if (File.Exists(cfg))
                {
                    foreach (string line in File.ReadLines(cfg))
                    {
                        int equals = line.IndexOf('=');
                        if (equals < 0) continue;
                        string key = line[..equals].Trim();
                        if (!key.StartsWith("slot", StringComparison.OrdinalIgnoreCase) ||
                            !int.TryParse(key.AsSpan(4), out int index) || index < 0 || index >= 10) continue;
                        string value = line[(equals + 1)..].Trim();
                        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                            names[index] = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            System.Collections.Generic.List<(int Slot, string Name)> slots = new();
            for (int i = 0; i < 10; i++)
            {
                if (File.Exists(Path.Combine(directory, $"Slot{i}.sav")))
                    slots.Add((i, string.IsNullOrWhiteSpace(names[i]) ? $"Slot {i}" : names[i]));
            }
            return slots.ToArray();
        }

        public static int GetSelectedSlot(string gameFile)
        {
            string directory = StateDirectory(gameFile);
            if (directory.Length == 0) return -1;
            try
            {
                string cfg = Path.Combine(directory, "Slots.cfg");
                if (File.Exists(cfg))
                {
                    foreach (string line in File.ReadLines(cfg))
                    {
                        int equals = line.IndexOf('=');
                        if (equals < 0 || !line[..equals].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase)) continue;
                        if (int.TryParse(line[(equals + 1)..].Trim(), out int slot) &&
                            GetSlotPath(gameFile, slot).Length != 0) return slot;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return -1;
        }

        public static bool SetSelectedSlot(string gameFile, int slot)
        {
            if (GetSlotPath(gameFile, slot).Length == 0) return false;
            string directory = StateDirectory(gameFile);
            string cfg = Path.Combine(directory, "Slots.cfg");
            try
            {
                Directory.CreateDirectory(directory);
                System.Collections.Generic.List<string> lines = File.Exists(cfg) ? new(File.ReadAllLines(cfg)) : new();
                lines.RemoveAll(line =>
                {
                    int equals = line.IndexOf('=');
                    return equals >= 0 && line[..equals].Trim().Equals("lastslot", StringComparison.OrdinalIgnoreCase);
                });
                lines.Add($"lastslot = {slot}");
                File.WriteAllLines(cfg, lines, new System.Text.UTF8Encoding(false));
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private const int FormatVersion = 24;
        private const int CoverageBytes = 0x800000 / 2 * sizeof(uint);
        private static readonly byte[] FormatHeader = "PX86N64STATE"u8.ToArray();

        public static bool Save(string path, CPU cpu, Bus bus, HWController.RDPVulkan renderer, long rspCyclesPending)
        {
            string temporary = path + ".tmp";
            try
            {
                byte[] tmem = new byte[4096];
                byte[] coverage = new byte[CoverageBytes];
                if (!renderer.CaptureTMEM(tmem) || !renderer.CaptureCoverage(coverage)) return false;
                using MemoryStream output = new();
                using (var writer = new BinaryWriter(output, Encoding.UTF8, true))
                {
                    writer.Write(FormatHeader);
                    writer.Write(FormatVersion);
                    writer.Write(SHA256.HashData(bus.cartridge.ROM.AsSpan(0, bus.cartridge.ROMSize)));
                    cpu.WriteState(writer);
                    bus.WriteState(writer, rspCyclesPending);
                    writer.Write(tmem);
                    writer.Write(coverage);
                }
                byte[] state = output.ToArray();
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                using (var entry = zip.CreateEntry("state.sbin", CompressionLevel.Optimal).Open())
                {
                    entry.Write(SHA256.HashData(state));
                    entry.Write(state);
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static bool Load(string path, CPU cpu, Bus bus, HWController.RDPVulkan renderer, out long rspCyclesPending)
        {
            rspCyclesPending = 0;
            if (!File.Exists(path)) return false;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                ZipArchiveEntry? stateEntry = zip.GetEntry("state.sbin");
                if (stateEntry == null || stateEntry.Length <= 64 || stateEntry.Length > 48 * 1024 * 1024) return false;
                using var entry = stateEntry.Open();
                Span<byte> expected = stackalloc byte[32];
                entry.ReadExactly(expected);
                byte[] bytes = new byte[(int)stateEntry.Length - 32];
                entry.ReadExactly(bytes);
                if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(expected)) return false;

                using MemoryStream input = new(bytes, false);
                using BinaryReader reader = new(input);
                if (!reader.ReadBytes(FormatHeader.Length).AsSpan().SequenceEqual(FormatHeader))
                    return false;
                int version = reader.ReadInt32();
                if (version < 1 || version > FormatVersion)
                    return false;
                if (!reader.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(bus.cartridge.ROM.AsSpan(0, bus.cartridge.ROMSize))))
                    return false;
                // The archive and cartridge identity must validate before hardware state is changed.
                if (!renderer.PrepareStateRestore()) return false;
                cpu.ReadState(reader);
                bus.ReadState(reader, version, out rspCyclesPending);
                cpu.tlb.ConfigureRDRAM();
                if (version <= 3)
                {
                    // Earlier states stored unconsumed RSP work in three-tick units.
                    rspCyclesPending /= 3;
                    if (version == 3)
                    {
                        reader.ReadInt64();
                        reader.ReadInt64();
                        reader.ReadInt64();
                    }
                }
                if (version >= 10)
                {
                    int bytesRemaining = version >= 13 ? CoverageBytes + 4096 : 4096;
                    if (input.Length - input.Position != bytesRemaining) return false;
                    byte[] tmem = reader.ReadBytes(4096);
                    if (tmem.Length != 4096 || !renderer.RestoreTMEM(tmem)) return false;
                }
                else
                {
                    // Older state formats never saved the GPU TMEM buffer.
                    renderer.InvalidateTMEM();
                }
                if (version >= 13)
                {
                    byte[] coverage = reader.ReadBytes(CoverageBytes);
                    if (coverage.Length != CoverageBytes || !renderer.RestoreCoverage(coverage)) return false;
                }
                else
                {
                    renderer.InvalidateCoverage();
                }
                return input.Position == input.Length;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
