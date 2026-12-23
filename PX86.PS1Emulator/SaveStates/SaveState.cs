using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.SaveStates
{
    public static unsafe class SaveState
    {
        private const int FormatVersion = 11; // up to 10: only a hash of the BIOS
        private static Span<byte> Bios => new(RAM.ROM0, (int)RAM.SIZE_ROM0);

        public static bool Save(string path, Program console, string gameFile)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(gameFile))
                return false;
            uint[] video = new uint[1024 * 512 * 3 / 2];
            if (console.renderer.DumpState(video) < 0)
                return false;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using MemoryStream payload = new();
                using (BinaryWriter writer = new(payload, System.Text.Encoding.UTF8, true))
                {
                    writer.Write(FormatVersion);
                    writer.Write(Path.GetFileName(gameFile));
                    writer.Write(new FileInfo(gameFile).Length);
                    writer.Write(Bios); // the state goes on running on it, whatever BIOS the settings ask for
                    writer.Write(Path.GetFileName(console.MountedDiscPath ?? string.Empty));

                    //------------------------------- Processor and memory
                    writer.Write(new ReadOnlySpan<byte>(console.cpu.runState, sizeof(Processor.RuntimeState)));
                    writer.Write(MemoryMarshal.AsBytes(RAM.CPU_REGISTERS.AsSpan()));
                    writer.Write(MemoryMarshal.AsBytes(RAM.GTE_REGISTERS.AsSpan()));
                    writer.Write(new Span<byte>(RAM.MainRAM, (int)RAM.SIZE_RAM));
                    writer.Write(new Span<byte>(RAM.SCRATCHPAD, (int)RAM.SIZE_SCRATCHPAD));
                    writer.Write(new Span<byte>(RAM.HW_REGS, (int)RAM.SIZE_HW_REGS));
                    writer.Write(new Span<byte>(RAM.SPU_RAM, RAM.SIZE_SPU_RAM));
                    writer.Write(new Span<byte>(RAM.CACHE_CONTROL, RAM.SIZE_CACHE_CONTROL));

                    //------------------------------- Hardware
                    console.hw.gpu.DumpState(writer);
                    console.hw.timers.DumpState(writer);
                    console.hw.dmac.DumpState(writer);
                    console.hw.cdrom.DumpState(writer);
                    console.hw.mdec.DumpState(writer);
                    console.hw.spu.DumpState(writer);
                    console.hw.sio.DumpState(writer);

                    //------------------------------- Vulkan VRAM and guest readback FIFO
                    writer.Write(MemoryMarshal.AsBytes(video.AsSpan()));
                    console.hw.cdrom.DumpXAState(writer);
                }
                byte[] bytes = payload.ToArray();
                using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (ZipArchive archive = new(file, ZipArchiveMode.Create))
                using (Stream entry = archive.CreateEntry("ps1.sbin", CompressionLevel.Optimal).Open())
                {
                    entry.Write(SHA256.HashData(bytes));
                    entry.Write(bytes);
                }
                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // The BIOS of a state that holds only its hash: the one in use or the settings' file.
        private static byte[]? FindBios(ReadOnlySpan<byte> hash)
        {
            if (hash.SequenceEqual(SHA256.HashData(Bios))) return Bios.ToArray();
            byte[]? file = Program.ReadBiosFile(out _);
            return file != null && hash.SequenceEqual(SHA256.HashData(file)) ? file : null;
        }

        // A load that failed had begun to replace the machine: it cannot go on.
        internal static bool MachineLost { get; private set; }

        public static bool Load(string path, Program console, string gameFile)
        {
            MachineLost = false;
            try
            {
                byte[] bytes;
                using (ZipArchive archive = ZipFile.OpenRead(path))
                {
                    ZipArchiveEntry? stateEntry = archive.GetEntry("ps1.sbin");
                    if (stateEntry == null || stateEntry.Length < 64 || stateEntry.Length > 128 * 1024 * 1024)
                        return false;
                    using Stream entry = stateEntry.Open();
                    byte[] hash = new byte[32];
                    entry.ReadExactly(hash);
                    bytes = new byte[(int)stateEntry.Length - 32];
                    entry.ReadExactly(bytes);
                    if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))
                        return false;
                }
                using MemoryStream payload = new(bytes, false);
                using BinaryReader reader = new(payload);
                int version = reader.ReadInt32();
                if (version is < 1 or > FormatVersion ||
                    !reader.ReadString().Equals(Path.GetFileName(gameFile), StringComparison.OrdinalIgnoreCase) ||
                    reader.ReadInt64() != new FileInfo(gameFile).Length)
                {
                    console.ErrorMessageString = "The save state belongs to another game.";
                    return false;
                }
                byte[]? bios = version >= 11 ? reader.ReadBytes((int)RAM.SIZE_ROM0) : FindBios(reader.ReadBytes(32));
                if (bios == null || bios.Length != RAM.SIZE_ROM0)
                {
                    console.ErrorMessageString = "This older save state does not hold its BIOS, and the file it was made with is not the one in the Playstation 1 settings.";
                    return false;
                }
                if (version >= 10 && !reader.ReadString().Equals(Path.GetFileName(console.MountedDiscPath ?? string.Empty), StringComparison.OrdinalIgnoreCase))
                {
                    console.ErrorMessageString = "Insert the disc used by this save state before loading.";
                    return false;
                }

                Processor cpu = console.cpu;
                Processor.RuntimeState state = default;
                payload.ReadExactly(new Span<byte>(&state, sizeof(Processor.RuntimeState)));
                if (state.OldRam > 1 || state.NewRam > 2 || state.isBranching > 2 ||
                    state.GlobalMaxIndex < -1 || state.GlobalMaxIndex >= (state.OldRam == 1 ? RAM.SIZE_RAM / 4 : RAM.SIZE_ROM0 / 4) ||
                    state.LoadReg is < 0 or > 31 || state.NextLoadReg is < 0 or > 31)
                    return false;
                MachineLost = true;
                if (console.renderer.Reset() < 0)
                    return false;
                bios.CopyTo(Bios);
                cpu.Reset(); // drops everything decoded
                *cpu.runState = state;
                cpu.execRAM = state.OldRam == 1 ? RAM.MainRAM : RAM.ROM0;
                cpu.newRAM = state.NewRam == 1 ? RAM.MainRAM : RAM.ROM0;
                cpu.ICache = state.OldRam == 1 ? Processor.CPU_RAM_Cache : Processor.CPU_ROM0_Cache;
                cpu.XCache = state.OldRam == 1 ? Processor.CPU_RAM_XCache : Processor.CPU_ROM0_XCache;
                cpu.Breakpoints = state.OldRam == 1 ? Processor.CPU_RAM_Breakpoints : Processor.CPU_ROM0_Breakpoints;
                cpu.BreakpointResume = null;
                cpu.runState->isParked = false;
                cpu.runState->PollingMode = cpu.runState->wasPolling = false;

                //------------------------------- Processor and memory
                payload.ReadExactly(MemoryMarshal.AsBytes(RAM.CPU_REGISTERS.AsSpan()));
                payload.ReadExactly(MemoryMarshal.AsBytes(RAM.GTE_REGISTERS.AsSpan()));
                payload.ReadExactly(new Span<byte>(RAM.MainRAM, (int)RAM.SIZE_RAM));
                payload.ReadExactly(new Span<byte>(RAM.SCRATCHPAD, (int)RAM.SIZE_SCRATCHPAD));
                payload.ReadExactly(new Span<byte>(RAM.HW_REGS, (int)RAM.SIZE_HW_REGS));
                payload.ReadExactly(new Span<byte>(RAM.SPU_RAM, RAM.SIZE_SPU_RAM));
                // Versions 1–8 stored 4 KiB of physical instruction-cache data
                // followed by 1 KiB of tags. Discard both without restoring them.
                if (version < 9)
                {
                    const int legacyCacheBytes = 0x1400;
                    if (payload.Length - payload.Position < legacyCacheBytes)
                        return false;
                    payload.Position += legacyCacheBytes;
                }
                payload.ReadExactly(new Span<byte>(RAM.CACHE_CONTROL, RAM.SIZE_CACHE_CONTROL));

                //------------------------------- Hardware
                console.hw.gpu.LoadState(reader);
                console.hw.timers.LoadState(reader);
                if (!console.hw.dmac.LoadState(reader, version)) return false;
                console.hw.cdrom.LoadState(reader, version);
                console.hw.mdec.LoadState(reader, version);
                console.hw.spu.LoadState(reader, version);
                console.hw.sio.LoadState(reader, version);

                //------------------------------- Vulkan VRAM and guest readback FIFO
                uint[] video = new uint[1024 * 512 * 3 / 2];
                payload.ReadExactly(MemoryMarshal.AsBytes(video.AsSpan()));
                console.hw.cdrom.LoadXAState(reader, version);
                if (payload.Position != payload.Length || console.renderer.LoadState(video) < 0)
                    return false;
                Debugger.Debugger.ReapplyBreakpoints();
                GameConsole.Audio.Clear();
                MachineLost = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                console.ErrorMessageString = ex.Message;
                return false;
            }
        }
    }
}
