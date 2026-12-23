using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.Grpc;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Debugger;

// The code loaded now: the disc's executable (DOL), and the relocatable modules (REL) the game
// linked, from the Dolphin OS's module list (low memory 0x800030C8).
public sealed unsafe partial class Grpc
{
    private const int MostModules = 1024, MostSections = 64;

    // The REL files of a disc by module id, with the header fields that identify the module.
    private GCM? relDisc;
    private readonly Dictionary<uint, (string Path, uint Sections, uint Version)> relFiles = new();

    public override bool SupportsModules => true;
    public override IReadOnlyList<ConsoleModule> Modules()
    {
        List<ConsoleModule> modules = [];
        if (!backend.running && !backend.paused) return modules;
        GCM? disc = HWController.DI.Disc;
        if (backend.executable is { } dol && dol.Loaded())
        {
            List<ConsoleModuleSection> sections = [];
            int text = 0;
            for (int i = 1; i < 7; i++) if (dol.Sizes[i] > dol.Sizes[text]) text = i;
            for (int i = 0; i < 18; i++)
                if (dol.Sizes[i] != 0)
                    sections.Add(new(i == text ? "text" : i < 7 ? $"text{i}" : $"data{i - 7}", 1, dol.Addresses[i] & 0x3FFFFFFF, dol.Sizes[i]));
            if (dol.BSSSize != 0) sections.Add(new("bss", 1, dol.BSSAddress & 0x3FFFFFFF, dol.BSSSize));
            modules.Add(new("dol", disc?.Title ?? Path.GetFileName(backend.gameFile), 0, sections.ToArray(),
                disc != null ? $"1.{disc.Header[7]:D2}" : "", backend.gameFile));
        }
        if (!GuestWord(0x800030C8, out uint module) || !GuestWord(0x800030D0, out uint names)) return modules;
        if (disc != relDisc) ReadRelFiles(disc);
        // Each names the one before it, so a list half built or overwritten ends there.
        for (uint previous = 0, count = 0; module != 0 && count < MostModules; count++)
        {
            Span<uint> header = stackalloc uint[13];
            for (int i = 0; i < header.Length; i++)
                if (!GuestWord(module + (uint)i * 4, out header[i])) return modules;
            (uint id, uint next, uint total, uint table) = (header[0], header[1], header[3], header[4]);
            if (header[2] != previous || total is 0 or > MostSections || !GuestWord(table, out _) || !GuestWord(table + total * 8 - 4, out _)) break;
            int bss = (int)header[12] & 0xFF; // the last of the section numbers at 0x30
            uint largest = 0;
            int text = -1;
            for (int pass = 0; pass < total; pass++)
            {
                GuestWord(table + (uint)pass * 8, out uint at);
                GuestWord(table + (uint)pass * 8 + 4, out uint size);
                if ((at & 1) != 0 && size > largest) (largest, text) = (size, pass);
            }
            List<ConsoleModuleSection> sections = [];
            for (int i = 0; i < total; i++)
            {
                GuestWord(table + (uint)i * 8, out uint at);
                GuestWord(table + (uint)i * 8 + 4, out uint size);
                uint start = at & 0x3FFFFFFE;
                if (at >> 30 is not (2 or 3) || size == 0 || start >= RAM.SIZE_MAIN_RAM || size > RAM.SIZE_MAIN_RAM - start) continue;
                sections.Add(new(i == text ? "text" : (at & 1) != 0 ? $"text{i}" : i == bss ? "bss" : $"data{i}", 1, start, size));
            }
            string name = ModuleName(names, header[5], header[6]), source = "";
            if (relFiles.TryGetValue(id, out var file) && file.Sections == total && file.Version == header[7])
            {
                source = file.Path;
                if (name.Length == 0) name = Path.GetFileNameWithoutExtension(file.Path);
            }
            modules.Add(new($"rel{id}@0x{module:X8}", name.Length != 0 ? name : $"module {id}", 0, sections.ToArray(), Source: source));
            (previous, module) = (module, next);
        }
        return modules;
    }

    // A module's name: in the game's string table when it set one, or where the module points.
    private static string ModuleName(uint names, uint offset, uint length)
    {
        if (offset == 0 || length is 0 or > 256) return "";
        uint at = (names != 0 ? names + offset : offset) & 0x3FFFFFFF;
        if (at >= RAM.SIZE_MAIN_RAM || length > RAM.SIZE_MAIN_RAM - at) return "";
        StringBuilder name = new();
        for (uint i = 0; i < length; i++)
        {
            char c = (char)((byte*)RAM.MAIN_RAM)[at + i ^ 3];
            if (c == 0) break;
            if (c is < ' ' or > '~') return "";
            if (c is '\\' or '/') name.Clear();
            else name.Append(c);
        }
        return Path.GetFileNameWithoutExtension(name.ToString());
    }

    private void ReadRelFiles(GCM? disc)
    {
        relDisc = disc;
        relFiles.Clear();
        if (disc == null || disc.FSTSize < 12) return;
        try
        {
            byte[] fst = new byte[disc.FSTSize];
            disc.Read(disc.FSTOffset, fst);
            uint entries = BinaryPrimitives.ReadUInt32BigEndian(fst.AsSpan(8));
            if ((ulong)entries * 12 > (ulong)fst.Length) return;
            Span<byte> header = stackalloc byte[0x20];
            HashSet<uint> shared = [];
            for (uint i = 1; i < entries; i++)
            {
                var entry = fst.AsSpan((int)i * 12, 12);
                uint name = entries * 12 + (BinaryPrimitives.ReadUInt32BigEndian(entry) & 0xFFFFFF);
                if (entry[0] != 0 || name >= fst.Length || BinaryPrimitives.ReadUInt32BigEndian(entry[8..]) < 0x40) continue;
                int end = Array.IndexOf(fst, (byte)0, (int)name);
                if (end < 0) continue;
                string file = Encoding.ASCII.GetString(fst, (int)name, end - (int)name);
                if (!file.EndsWith(".rel", StringComparison.OrdinalIgnoreCase)) continue;
                disc.Read(BinaryPrimitives.ReadUInt32BigEndian(entry[4..]), header);
                uint id = BinaryPrimitives.ReadUInt32BigEndian(header);
                // Two files of one id: neither is known to be the module.
                if (!relFiles.TryAdd(id, (file, BinaryPrimitives.ReadUInt32BigEndian(header[0xC..]), BinaryPrimitives.ReadUInt32BigEndian(header[0x1C..])))) shared.Add(id);
            }
            foreach (uint id in shared) relFiles.Remove(id);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { relFiles.Clear(); }
    }
}
