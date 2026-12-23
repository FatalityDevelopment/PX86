using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Buffers.Binary;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.SaveStates
{
    public static unsafe class SaveState
    {
        // Slot files and selection belong to this console's save-state subsystem.
        internal static string StateDirectory(string gameFile)
        {
            string file = Path.GetFileName(gameFile);
            if (string.IsNullOrWhiteSpace(file)) return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(file)));
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameCube", "SaveStates", hash);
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


        // Gekko, DSP, all system controllers, GX registers, EFB, and the last
        // completed VI scanout are captured at a synchronous guest boundary.
        private const int FormatVersion = 19;

        public static bool Save(string path, Processor gekko)
        {
            if (string.IsNullOrWhiteSpace(path) || HWController.HWController.gx == null)
                return false;

            // Complete pending CPU-aperture writes before serializing either CP
            // or PE, so both owners describe the same emulated instant.
            if (HWController.HWController.gx != null && HWController.HWController.gx.DrainEfbWrites() < 0)
                return false;
            byte[] gekkoData = gekko.DumpState();
            byte[] piData = HWController.PI.DumpState();
            byte[] dspData = HWController.HWController.Dsp.DumpState();
            byte[] dspInterfaceData = HWController.DSPInterface.DumpState();
            byte[] dspRomHash = new byte[64];
            SHA256.HashData(MemoryMarshal.AsBytes(RAM.DSP_IROM.AsSpan())).CopyTo(dspRomHash, 0);
            SHA256.HashData(MemoryMarshal.AsBytes(RAM.DSP_DROM.AsSpan())).CopyTo(dspRomHash, 32);
            byte[] iplHash = RAM.IPLStateHash ?? SHA256.HashData(new Span<byte>(RAM.IPL, (int)RAM.SIZE_IPL));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (ZipArchive archive = new(file, ZipArchiveMode.Create))
                {
                    using (BinaryWriter version = new(archive.CreateEntry("format.sbin").Open()))
                        version.Write(FormatVersion);

                    (string Name, byte[] Data)[] states =
                    [
                        ("gekko.sbin", gekkoData),
                        ("pi.sbin", piData),
                        ("ipl.sbin", iplHash),
                        ("dsp.sbin", dspData),
                        ("dsp-interface.sbin", dspInterfaceData),
                        ("dsp-rom.sbin", dspRomHash),
                        ("di.sbin", HWController.DI.DumpState()),
                        ("exi.sbin", HWController.EXI.DumpState()),
                        ("vi.sbin", HWController.VI.DumpState()),
                        ("mi.sbin", HWController.MI.DumpState()),
                        ("ai.sbin", HWController.AI.DumpState()),
                        ("si.sbin", HWController.SI.DumpState()),
                        ("cp.sbin", HWController.CP.DumpState()),
                        ("pe.sbin", HWController.PE.DumpState()),
                        ("gx.sbin", HWController.HWController.gx.DumpState())
                    ];
                    foreach (var state in states)
                    {
                        using Stream entry = archive.CreateEntry(state.Name, CompressionLevel.Optimal).Open();
                        entry.Write(SHA256.HashData(state.Data));
                        entry.Write(state.Data);
                    }
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static bool Load(string path, Processor gekko)
        {
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using ZipArchive archive = new(file, ZipArchiveMode.Read);
                ZipArchiveEntry? format = archive.GetEntry("format.sbin");
                if (format == null || format.Length != sizeof(int) || HWController.HWController.gx == null)
                    return false;
                using (BinaryReader version = new(format.Open()))
                    if (version.ReadInt32() != FormatVersion)
                        return false;
                if (archive.Entries.Count != 16)
                    return false;

                (string Name, int Size)[] owners =
                [
                    ("gekko.sbin", Processor.SavedStateSize),
                    ("pi.sbin", HWController.PI.SavedStateSize),
                    ("ipl.sbin", 32),
                    ("dsp.sbin", DSP.DSP.SavedStateSize),
                    ("dsp-interface.sbin", HWController.DSPInterface.SavedStateSize),
                    ("dsp-rom.sbin", 64),
                    ("di.sbin", HWController.DI.SavedStateSize),
                    ("exi.sbin", HWController.EXI.SavedStateSize),
                    ("vi.sbin", HWController.VI.SavedStateSize),
                    ("mi.sbin", HWController.MI.SavedStateSize),
                    ("ai.sbin", HWController.AI.SavedStateSize),
                    ("si.sbin", HWController.SI.SavedStateSize),
                    ("cp.sbin", HWController.CP.SavedStateSize),
                    ("pe.sbin", HWController.PE.SavedStateSize),
                    ("gx.sbin", GX.GCVulkan.SavedStateSize)
                ];
                byte[][] states = new byte[owners.Length][];
                byte[] expectedHash = new byte[32];
                for (int index = 0; index < owners.Length; index++)
                {
                    var owner = owners[index];
                    ZipArchiveEntry? entry = archive.GetEntry(owner.Name);
                    if (entry == null || entry.Length != owner.Size + 32L)
                        return false;

                    using Stream stream = entry.Open();
                    stream.ReadExactly(expectedHash);
                    byte[] state = new byte[owner.Size];
                    stream.ReadExactly(state);
                    if (!SHA256.HashData(state).AsSpan().SequenceEqual(expectedHash))
                        return false;
                    states[index] = state;
                }
                if (!(RAM.IPLStateHash ?? SHA256.HashData(new Span<byte>(RAM.IPL, (int)RAM.SIZE_IPL))).AsSpan().SequenceEqual(states[2]))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "The save state was made with another IPL ROM (see Use BIOS in the GameCube settings).");
                    return false;
                }
                if (!SHA256.HashData(MemoryMarshal.AsBytes(RAM.DSP_IROM.AsSpan())).AsSpan().SequenceEqual(states[5].AsSpan(0, 32)) ||
                    !SHA256.HashData(MemoryMarshal.AsBytes(RAM.DSP_DROM.AsSpan())).AsSpan().SequenceEqual(states[5].AsSpan(32, 32)))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "The save state was made with other DSP ROMs (see Use BIOS in the GameCube settings).");
                    return false;
                }
                for (int stack = 0; stack < 4; stack++)
                    if (states[3][DSP.DSP.StackDepthOffset + stack] > (stack == 0 ? 8 : 4))
                        return false;
                DSP.DSP.RuntimeState dspRuntime = MemoryMarshal.Read<DSP.DSP.RuntimeState>(states[3].AsSpan(DSP.DSP.RuntimeStateOffset));
                if ((dspRuntime.PendingExceptions & ~0x38u) != 0 ||
                    (dspRuntime.BackingIndex != 0 && dspRuntime.BackingIndex != 1 && dspRuntime.BackingIndex != -1) ||
                    (dspRuntime.BackingIndex == 0 && (dspRuntime.BaseAddress != 0 || dspRuntime.GlobalIndex > RAM.DSP_IRAM.Length)) ||
                    (dspRuntime.BackingIndex == 1 && (dspRuntime.BaseAddress != 0x8000 || dspRuntime.GlobalIndex > RAM.DSP_IROM.Length)) ||
                    (dspRuntime.BackingIndex == -1 && dspRuntime.BaseAddress != 0))
                    return false;
                ReadOnlySpan<byte> aram = states[4].AsSpan(HWController.DSPInterface.ARAMStateOffset);
                ulong aramRemaining = BinaryPrimitives.ReadUInt64LittleEndian(aram);
                uint aramMain = BinaryPrimitives.ReadUInt32LittleEndian(aram[8..]);
                uint aramAddress = BinaryPrimitives.ReadUInt32LittleEndian(aram[12..]);
                uint aramCount = BinaryPrimitives.ReadUInt32LittleEndian(aram[16..]);
                uint dspControl = BinaryPrimitives.ReadUInt32LittleEndian(states[4].AsSpan((int)RAM.SIZE_ARAM + 8));
                if (aramRemaining > 246 || (aramRemaining != 0) != (aramCount != 0) ||
                    (aramRemaining != 0) != ((dspControl & 0x200) != 0) ||
                    ((aramMain | aramAddress | aramCount) & ~0x03FFFFE0u) != 0 ||
                    (ulong)aramMain + aramCount > RAM.SIZE_MAIN_RAM ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(aram[20..]) & ~0x80000000u) != 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(aram[24..]) > 15)
                    return false;
                ReadOnlySpan<ushort> dspPorts = MemoryMarshal.Cast<byte, ushort>(states[4].AsSpan((int)RAM.SIZE_ARAM + 0x40, 0x200));
                if (aram[28] > 1 || (dspPorts[HWController.DSPInterface.ACSAH] & 0xC000) != 0 ||
                    (dspPorts[HWController.DSPInterface.ACEAH] & 0xC000) != 0 ||
                    (dspPorts[HWController.DSPInterface.ACCAH] & 0x4000) != 0 ||
                    dspPorts[HWController.DSPInterface.PRED_SCALE] > 0x7F || dspPorts[HWController.DSPInterface.AMDM] > 1)
                    return false;
                ReadOnlySpan<byte> di = states[6];
                if (BinaryPrimitives.ReadUInt32LittleEndian(di[44..]) > 5 ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(di[60..]) & ~0x03FFFFE0u) != 0 ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(di[64..]) & ~0x03FFFFE0u) != 0 ||
                    BinaryPrimitives.ReadInt64LittleEndian(di[80..]) != (HWController.DI.Disc?.Length ?? 0))
                    return false;
                if (HWController.DI.Disc != null && !SHA256.HashData(HWController.DI.Disc.Header).AsSpan().SequenceEqual(di.Slice(88, 32)))
                    return false;
                ulong remaining = BinaryPrimitives.ReadUInt64LittleEndian(di[48..]);
                uint control = BinaryPrimitives.ReadUInt32LittleEndian(di[28..]);
                if ((remaining != 0) != ((control & 1) != 0) || remaining > 4860UL + 0x03FFFFE0UL * 162)
                    return false;
                ReadOnlySpan<byte> exi = states[7];
                if (BinaryPrimitives.ReadUInt64LittleEndian(exi[272..]) >= 486000000 ||
                    exi[280] > 1 || exi[281] != (HWController.EXI.IPLLoaded ? 1 : 0))
                    return false;
                ReadOnlySpan<HWController.EXI.Channel> channels = MemoryMarshal.Cast<byte, HWController.EXI.Channel>(exi[..144]);
                for (int i = 0; i < 3; i++)
                {
                    var channel = channels[i];
                    uint exiControl = BinaryPrimitives.ReadUInt32LittleEndian(exi[(144 + i * 20 + 12)..]);
                    if (channel.CommandBytes > 4 || channel.Clock > 5 || (channel.Device & ~0x380u) != 0 ||
                        channel.Control > 0x3F || channel.Length > 0x03FFFFE0 || (channel.Address & ~0x03FFFFE0u) != 0 ||
                        channel.RemainingCycles > 0x03FFFFE0UL * 8 * 480 ||
                        ((channel.RemainingCycles != 0) != ((exiControl & 1) != 0)))
                        return false;
                }

                if (BinaryPrimitives.ReadUInt64LittleEndian(states[8].AsSpan(0x78)) >= 1024 * 36 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(states[8].AsSpan(0x80)) >= 2 * (45 + 4 * 1023))
                    return false;
                if ((BinaryPrimitives.ReadUInt32LittleEndian(states[9].AsSpan(0x1C)) & ~0x001F001Fu) != 0)
                    return false;
                uint aiControl = BinaryPrimitives.ReadUInt32LittleEndian(states[10]);
                if ((aiControl & ~0x5Fu) != 0 ||
                    BinaryPrimitives.ReadUInt64LittleEndian(states[10].AsSpan(16)) >= ((aiControl & 2) != 0 ? 10116UL : 15174UL) ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(states[10].AsSpan(4)) & 0xFFFF0000) != 0)
                    return false;
                ReadOnlySpan<byte> audio = states[4].AsSpan(HWController.DSPInterface.AudioStateOffset);
                ulong audioCycles = BinaryPrimitives.ReadUInt64LittleEndian(audio);
                ulong audioStart = BinaryPrimitives.ReadUInt64LittleEndian(audio[8..]);
                uint audioAddress = BinaryPrimitives.ReadUInt32LittleEndian(audio[16..]);
                uint audioBlocks = BinaryPrimitives.ReadUInt32LittleEndian(audio[20..]);
                uint audioControl = BinaryPrimitives.ReadUInt32LittleEndian(states[4].AsSpan((int)RAM.SIZE_ARAM + 0x34));
                uint audioSource = BinaryPrimitives.ReadUInt32LittleEndian(states[4].AsSpan((int)RAM.SIZE_ARAM + 0x30));
                if (audioCycles >= ((aiControl & 0x40) != 0 ? 15174UL : 10116UL) * 8 || audioStart > 200 ||
                    ((audioAddress | audioSource) & ~0x03FFFFE0u) != 0 || audioBlocks > 0x7FFF || audioControl > 0xFFFF ||
                    ((audioControl & 0x8000) == 0 && (audioCycles != 0 || audioStart != 0)))
                    return false;
                ReadOnlySpan<byte> si = states[11];
                ulong siRemaining = BinaryPrimitives.ReadUInt64LittleEndian(si[256..]);
                if (siRemaining > (128UL * 8 + 1) * (2430 + 1944) ||
                    ((siRemaining != 0) != ((BinaryPrimitives.ReadUInt32LittleEndian(si[0x34..]) & 1) != 0)) ||
                    (BinaryPrimitives.ReadUInt32LittleEndian(si[264..]) & ~0x007F7F06u) != 0 ||
                    BinaryPrimitives.ReadUInt64LittleEndian(si[272..]) >= 1023UL * 1023 * 72 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(si[288..]) > 255)
                    return false;
                for (int i = 0; i < 4; i++)
                {
                    ReadOnlySpan<byte> device = si.Slice(292 + i * 20, 20);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(device[8..]) > 7 ||
                        BinaryPrimitives.ReadUInt32LittleEndian(device[12..]) > 3 || device[16] > 1 ||
                        device[17] != (HWController.SI.Controllers[i].Connected ? 1 : 0))
                        return false;
                }
                byte[] cpData = states[12];
                ReadOnlySpan<uint> cpRegisters = MemoryMarshal.Cast<byte, uint>(cpData.AsSpan(0, 0x68));
                HWController.CP.PacketState packet = MemoryMarshal.Read<HWController.CP.PacketState>(cpData.AsSpan(HWController.CP.RuntimeOffset + 8));
                if ((cpRegisters[HWController.CP.STATUS_CONTROL] & ~0x001F003Fu) != 0 ||
                    cpRegisters[HWController.CP.CLEAR_PERF] > 7 || cpRegisters[2] > 255 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(cpData.AsSpan(HWController.CP.RuntimeOffset)) > 31 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(cpData.AsSpan(HWController.CP.RuntimeOffset + 4)) > 32 ||
                    packet.Command > HWController.CP.Command.VertexData || packet.Bytes > (packet.Command == HWController.CP.Command.VertexData ? 129 : 4) ||
                    (packet.Command != HWController.CP.Command.Opcode && packet.Bytes == 0) ||
                    (packet.Command == HWController.CP.Command.Opcode && (packet.Bytes | packet.Value | packet.Address | packet.Words | packet.Array) != 0) ||
                    (packet.Command == HWController.CP.Command.CPAddress && packet.Bytes != 1) ||
                    (packet.Command == HWController.CP.Command.CPValue && packet.Address > 255) ||
                    (packet.Command == HWController.CP.Command.XFData && (packet.Words == 0 || packet.Words > 16 ||
                        (ulong)packet.Address + packet.Words > (ulong)RAM.GX_XF_REGS.Length)) ||
                    (packet.Command == HWController.CP.Command.IndexedXF && (packet.Array < 12 || packet.Array > 15)))
                    return false;
                uint vertices = BinaryPrimitives.ReadUInt32LittleEndian(cpData.AsSpan(HWController.CP.VertexStateOffset));
                if (vertices > RAM.GX_MAX_VERTICES || (packet.Command != HWController.CP.Command.VertexData && vertices != 0) ||
                    (packet.Command == HWController.CP.Command.VertexCount && (packet.Bytes > 2 || packet.Address < 0x80 || packet.Address > 0xBF)) ||
                    (packet.Command == HWController.CP.Command.VertexData && (packet.Address < 0x80 || packet.Address > 0xBF ||
                        packet.Words == 0 || packet.Words + (ulong)vertices > RAM.GX_MAX_VERTICES || packet.Value != 0)))
                    return false;
                if (packet.Command == HWController.CP.Command.VertexData)
                {
                    int slot = (int)(packet.Address & 7);
                    int decoded = HWController.CP.DecodeVertexFormat(slot, MemoryMarshal.Cast<byte, uint>(cpData.AsSpan(0xA8, 0x400)));
                    bool valid = decoded == 0 && packet.Bytes <= HWController.CP.vertexFormats[slot].Bytes && packet.Array == HWController.CP.vertexFormats[slot].Bytes;
                    Array.Clear(HWController.CP.vertexFormats);
                    if (!valid) return false;
                }
                uint listAddress = BinaryPrimitives.ReadUInt32LittleEndian(cpData.AsSpan(HWController.CP.RuntimeOffset + 32));
                uint listRemaining = BinaryPrimitives.ReadUInt32LittleEndian(cpData.AsSpan(HWController.CP.RuntimeOffset + 36));
                if (((listAddress | listRemaining) & 31) != 0 || (ulong)listAddress + listRemaining > RAM.SIZE_MAIN_RAM ||
                    (packet.Command == HWController.CP.Command.ListSize && (packet.Address & ~0x03FFFFE0u) != 0))
                    return false;
                for (int i = HWController.CP.FIFO_BASE; i <= HWController.CP.FIFO_BREAKPOINT; i++)
                    if ((cpRegisters[i] & ~0x03FFFFE0u) != 0)
                        return false;
                byte[] peData = states[13];
                ReadOnlySpan<uint> peRegisters = MemoryMarshal.Cast<byte, uint>(peData.AsSpan(0, 0x40));
                if ((peRegisters[2] & 0xFFFC) != 0 || peData[0x440] > 3 || peData[0x441] > 1 ||
                    ((peRegisters[4] | peRegisters[5]) & ~0x03FF03FFu) != 0)
                    return false;
                foreach (uint value in MemoryMarshal.Cast<byte, uint>(peData.AsSpan(0x40, 0x400)))
                    if (value > 0x00FFFFFF)
                        return false;
                foreach (uint value in MemoryMarshal.Cast<byte, uint>(peData.AsSpan(HWController.PE.TevStateOffset, 64)))
                    if ((value & ~0x7FF7FFu) != 0)
                        return false;
                foreach (uint value in MemoryMarshal.Cast<byte, uint>(peData.AsSpan(HWController.PE.ColorStateOffset, RAM.SIZE_EFB_PLANE * 2)))
                    if (value > 0xFFFFFF)
                        return false;
                if (!HWController.HWController.gx.ValidateState(states[14]))
                    return false;
                // All devices have passed validation. Gekko validates its own
                // runtime fields before beginning the first live-memory restore.
                gekko.LoadState(states[0]);
                HWController.PI.LoadState(states[1]);
                HWController.HWController.Dsp.LoadState(states[3]);
                HWController.DSPInterface.LoadState(states[4]);
                HWController.DI.LoadState(states[6]);
                HWController.EXI.LoadState(states[7]);
                HWController.VI.LoadState(states[8]);
                HWController.MI.LoadState(states[9]);
                HWController.AI.LoadState(states[10]);
                HWController.SI.LoadState(states[11]);
                HWController.CP.LoadState(states[12]);
                HWController.PE.LoadState(states[13]);
                HWController.HWController.gx.LoadState(states[14]);
                return true;
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
