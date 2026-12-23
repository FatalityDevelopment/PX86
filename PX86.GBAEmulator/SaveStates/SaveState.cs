using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using PX86.GBAEmulator.Memory;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.SaveStates
{
    // Same archive convention as the PS2 emulator: one verified binary entry per hardware owner.
    // Only emulator state is stored; native Vulkan and WASAPI resources remain owned by the host.
    public static class SaveState
    {

        // Slot files and selection belong to this console's save-state subsystem.
        internal static string StateDirectory(string gameFile)
        {
            string file = Path.GetFileName(gameFile);
            if (string.IsNullOrWhiteSpace(file)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(file)));
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy Advance", "SaveStates", hash);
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

        private const int FormatVersion = 1;

        public static bool Save(string path, MainCPU cpu, Bus bus)
        {
            // Called on the emulator execution thread, between instructions.
            byte[] cpuData = cpu.DumpState();
            byte[] memoryData = bus.DumpState();
            byte[] cartridgeData = bus.cartridge.DumpState();
            byte[] ppuData = bus.ppu.DumpState();
            byte[] apuData = bus.apu.DumpState();
            byte[] controllerData = bus.controllers.DumpState();
            byte[] timerData = bus.timers.DumpState();
            byte[] dmaData = bus.dmac.DumpState();
            byte[] ioData = bus.cpuio.DumpState();
            byte[] romHash = SHA256.HashData(bus.cartridge.ROM.AsSpan(0, bus.cartridge.ROMSize));

            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    using (var version = new BinaryWriter(zip.CreateEntry("format.sbin").Open()))
                        version.Write(FormatVersion);
                    WriteEntry(zip, "cpu", cpuData);
                    WriteEntry(zip, "memory", memoryData);
                    WriteEntry(zip, "cartridge", cartridgeData);
                    WriteEntry(zip, "ppu", ppuData);
                    WriteEntry(zip, "apu", apuData);
                    WriteEntry(zip, "controller", controllerData);
                    WriteEntry(zip, "timers", timerData);
                    WriteEntry(zip, "dmac", dmaData);
                    WriteEntry(zip, "cpuio", ioData);
                    WriteEntry(zip, "rom", romHash);
                    // A state made on a BIOS file continues on it, whatever is in use.
                    if (cpu.UseBIOS) WriteEntry(zip, "bios", RAM.BIOS);
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static bool Load(string path, MainCPU cpu, Bus bus)
        {
            if (!File.Exists(path)) return false;
            byte[]? cpuData, memoryData, cartridgeData, ppuData, apuData, controllerData, timerData, dmaData, ioData, romHash, bios;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                ZipArchiveEntry? format = zip.GetEntry("format.sbin");
                if (format == null || format.Length != sizeof(int)) return false;
                using (var version = new BinaryReader(format.Open()))
                    if (version.ReadInt32() != FormatVersion) return false;

                cpuData = ReadEntry(zip, "cpu");
                memoryData = ReadEntry(zip, "memory");
                cartridgeData = ReadEntry(zip, "cartridge");
                ppuData = ReadEntry(zip, "ppu");
                apuData = ReadEntry(zip, "apu");
                controllerData = ReadEntry(zip, "controller");
                timerData = ReadEntry(zip, "timers");
                dmaData = ReadEntry(zip, "dmac");
                ioData = ReadEntry(zip, "cpuio");
                romHash = ReadEntry(zip, "rom");
                bios = ReadEntry(zip, "bios");
                if (cpuData == null || memoryData == null || cartridgeData == null ||
                    ppuData == null || apuData == null || controllerData == null ||
                    timerData == null || dmaData == null || ioData == null || romHash == null ||
                    !SHA256.HashData(bus.cartridge.ROM.AsSpan(0, bus.cartridge.ROMSize)).AsSpan().SequenceEqual(romHash) ||
                    cpuData.Length != cpu.DumpState().Length ||
                    memoryData.Length != bus.DumpState().Length ||
                    cartridgeData.Length != bus.cartridge.DumpState().Length ||
                    ppuData.Length != bus.ppu.DumpState().Length ||
                    controllerData.Length != bus.controllers.DumpState().Length ||
                    timerData.Length != bus.timers.DumpState().Length ||
                    dmaData.Length != bus.dmac.DumpState().Length ||
                    ioData.Length != bus.cpuio.DumpState().Length ||
                    apuData.Length < 138 || apuData.Length > 4096) return false;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }

            bool needsBIOS = MainCPU.StateUsesBIOS(cpuData);
            if (needsBIOS)
            {
                // Older states do not hold it: the one in use, else the settings' file.
                if (bios?.Length == RAM.BIOS.Length) bios.CopyTo(RAM.BIOS, 0);
                else if (!bus.BIOSLoaded && bus.LoadBIOS(Program.BIOSFile()) < 0)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "This older save state does not hold its BIOS, and there is none in the GameBoy Advance settings.");
                    return false;
                }
            }
            bus.LoadState(memoryData);
            bus.cartridge.LoadState(cartridgeData);
            bus.ppu.LoadState(ppuData);
            bus.apu.LoadState(apuData);
            bus.controllers.LoadState(controllerData);
            bus.timers.LoadState(timerData);
            bus.dmac.LoadState(dmaData);
            bus.cpuio.LoadState(ioData);
            bus.UpdateWaitStates();
            cpu.LoadState(cpuData);
            return true;
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] data)
        {
            using Stream stream = zip.CreateEntry(name + ".sbin", CompressionLevel.Optimal).Open();
            stream.Write(SHA256.HashData(data));
            stream.Write(data);
        }

        private static byte[]? ReadEntry(ZipArchive zip, string name)
        {
            ZipArchiveEntry? entry = zip.GetEntry(name + ".sbin");
            if (entry == null || entry.Length < 32 || entry.Length > int.MaxValue) return null;
            using Stream stream = entry.Open();
            Span<byte> expected = stackalloc byte[32];
            stream.ReadExactly(expected);
            byte[] data = new byte[(int)entry.Length - 32];
            stream.ReadExactly(data);
            return SHA256.HashData(data).AsSpan().SequenceEqual(expected) ? data : null;
        }
    }
}
