using System;
using System.Collections.Generic;
using PX86.Grpc;
using PX86.SEGASaturnEmulator.BootLoader;

namespace PX86.SEGASaturnEmulator.Debugger;

// The programs the boot process loads from the disc: the initial program and the first file. Each
// is there while the start of it is in memory at its place; what a game loads later says nowhere
// what it is.
public sealed unsafe partial class Grpc
{
    // A program on the disc: where it goes, and bytes of its that tell it is there.
    private readonly record struct DiscProgram(string Name, string Version, uint Address, uint Length, (uint At, byte[] Bytes)[] Marks);
    private DiscProgram[] discPrograms = [];
    private string? programsOf;

    public override bool SupportsModules => true;

    public override IReadOnlyList<ConsoleModule> Modules()
    {
        if (backend.sh2Master == null) return [];
        if (programsOf != backend.gameFile) (discPrograms, programsOf) = (ReadPrograms(backend.gameFile), backend.gameFile);
        List<ConsoleModule> modules = [];
        foreach (DiscProgram program in discPrograms)
        {
            if (!Translate(0, program.Address, false, out int space, out ulong offset) || offset + program.Length > Spaces[space].Size) continue;
            bool there = true;
            foreach (var (at, bytes) in program.Marks)
            {
                Span<byte> now = stackalloc byte[bytes.Length];
                there = there && ReadPhysical(space, offset + at, now) && now.SequenceEqual(bytes);
            }
            if (there)
                modules.Add(new ConsoleModule($"sh2:{program.Name}@0x{program.Address:x8}", program.Name, 0,
                    [new ConsoleModuleSection("text", space, offset, program.Length)], program.Version, "cdrom:\\" + program.Name));
        }
        return modules;
    }

    // From an image of its own: the console's belongs to its drive.
    private static DiscProgram[] ReadPrograms(string path)
    {
        if (path.Length == 0) return [];
        using DiscImage disc = new();
        if (!disc.Mount(path, false) || IP.ReadIP(disc, out byte[] ip, out uint firstRead, out _) < 0) return [];
        const int mark = 256;
        List<DiscProgram> programs = [];
        string version = System.Text.Encoding.ASCII.GetString(ip, 0x2A, 6).Trim();
        // The header, the security code and the end of the disc's own code.
        programs.Add(new("IP.BIN", version, IP.LoadAddress, (uint)ip.Length, [(0, ip[..mark]), (0x100, ip[0x100..(0x100 + mark)]), ((uint)(ip.Length - mark), ip[^mark..])]));
        if (IP.ReadFirstFile(disc, out string name, out byte[] file, out _) >= 0)
            programs.Add(new(name, version, firstRead, (uint)file.Length, [(0, file[..Math.Min(mark, file.Length)])]));
        return programs.ToArray();
    }
}
