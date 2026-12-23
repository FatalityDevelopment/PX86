using System;
using System.Collections.Generic;
using PX86.Grpc;
using PX86.SEGADreamcastEmulator.BootLoader;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.Debugger;

// The programs the boot process loads from the disc: IP.BIN and the file it names. Each is there
// while the start of it is in memory at its place; what a game loads later says nowhere what it is.
public sealed unsafe partial class Grpc
{
    // A program on the disc: where in main RAM it goes, and bytes of its that tell it is there.
    private readonly record struct DiscProgram(string Name, string Version, uint Offset, uint Length, (uint At, byte[] Bytes)[] Marks);
    private DiscProgram[] discPrograms = [];
    private string? programsOf;

    public override bool SupportsModules => true;

    public override IReadOnlyList<ConsoleModule> Modules()
    {
        if (backend.sh4 == null) return [];
        if (programsOf != backend.gameFile) (discPrograms, programsOf) = (ReadPrograms(backend.gameFile), backend.gameFile);
        List<ConsoleModule> modules = [];
        Span<byte> memory = RAM.Bytes(RAM.MAIN_RAM);
        foreach (DiscProgram program in discPrograms)
        {
            bool there = true;
            foreach (var (at, bytes) in program.Marks)
                there &= memory.Slice((int)(program.Offset + at), bytes.Length).SequenceEqual(bytes);
            if (there)
                modules.Add(new ConsoleModule($"sh4:{program.Name}@0x{0x8C000000u + program.Offset:x8}", program.Name, 0,
                    [new ConsoleModuleSection("text", 1, program.Offset, program.Length)], program.Version, "gdrom:\\" + program.Name));
        }
        return modules;
    }

    // From an image of its own: the console's belongs to its drive.
    private static DiscProgram[] ReadPrograms(string path)
    {
        if (path.Length == 0) return [];
        using DiscImage disc = new();
        if (!disc.Mount(path, true) || IP.ReadBootstrap(disc, out DiscImage.Track? track, out bool gd, out byte[] ip, out _) < 0) return [];
        const int mark = 256;
        List<DiscProgram> programs = [];
        string version = System.Text.Encoding.ASCII.GetString(ip, 0x4A, 6).Trim();
        // The header, and the start of each of its two bootstraps.
        programs.Add(new("IP.BIN", version, IP.LoadAddress & 0x00FFFFFFu, (uint)ip.Length,
            [(0, ip[..mark]), (0x3800, ip[0x3800..(0x3800 + mark)]), (0x6000, ip[0x6000..(0x6000 + mark)])]));
        if (IP.ReadBootFile(disc, track!, gd, ip, out string name, out byte[] file, out _) >= 0)
            // A Windows CE kernel file starts with a sector that is not loaded.
            foreach (int skipped in (ReadOnlySpan<int>)[0, 0x800])
                if (file.Length >= skipped + mark)
                    programs.Add(new(name, version, IP.FirstRead & 0x00FFFFFFu, (uint)(file.Length - skipped), [(0, file[skipped..(skipped + mark)])]));
        return programs.ToArray();
    }
}
