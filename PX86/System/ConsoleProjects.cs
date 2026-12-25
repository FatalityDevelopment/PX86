using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PX86
{
    // The console projects of this PX86. One that is removed waits in the folder "removed" and can
    // be installed again; its games, saves and settings stay. PX86 looks for them when it starts.
    internal static class ConsoleProjects
    {
        // Registration order is the persisted Consoles.gdb and carousel order.
        public static readonly (Consoles Type, string Name, string File)[] All =
        [
            (Consoles.GameBoy, "GameBoy", "PX86.GBEmulator.dll"),
            (Consoles.GameBoyColor, "GameBoy Color", "PX86.GBCEmulator.dll"),
            (Consoles.GBA, "GameBoy Advance", "PX86.GBAEmulator.dll"),
            (Consoles.NDS, "Nintendo DS", "PX86.NDSEmulator.dll"),
            (Consoles.NES, "Nintendo", "PX86.NESEmulator.dll"),
            (Consoles.SNES, "Super Nintendo", "PX86.SNESEmulator.dll"),
            (Consoles.N64, "Nintendo 64", "PX86.N64Emulator.dll"),
            (Consoles.GameCube, "GameCube", "PX86.GCEmulator.dll"),
            (Consoles.PS1, "Playstation 1", "PX86.PS1Emulator.dll"),
            (Consoles.PS2, "Playstation 2", "PX86.PS2Emulator.dll"),
            (Consoles.Xbox, "Xbox", "PX86.XBOXEmulator.dll"),
            (Consoles.Sega, "SEGA Genesis", "PX86.SEGAGenesisEmulator.dll"),
            (Consoles.Saturn, "SEGA Saturn", "PX86.SEGASaturnEmulator.dll"),
            (Consoles.Dreamcast, "SEGA Dreamcast", "PX86.SEGADreamcastEmulator.dll")
        ];

        private static readonly string RemovedFolder = Path.Combine(ProgramFolder.Files, "removed");
        private static readonly HashSet<string> atStart = In(ProgramFolder.Files), installed = In(ProgramFolder.Files), removed = In(RemovedFolder);
        private static HashSet<string> In(string folder) =>
            All.Select(project => project.File).Where(file => File.Exists(Path.Combine(folder, file))).ToHashSet();

        public static string PathOf(string file) => Path.Combine(ProgramFolder.Files, file);
        public static bool IsInstalled(string file) => installed.Contains(file);
        public static bool CanInstall(string file) => removed.Contains(file);

        // Consoles were installed or removed since PX86 started.
        public static bool Changed => !installed.SetEquals(atStart);

        // Moving the file also works while PX86 uses it.
        public static bool SetInstalled(string file, bool install)
        {
            string present = PathOf(file), aside = Path.Combine(RemovedFolder, file);
            try
            {
                Directory.CreateDirectory(RemovedFolder);
                if (install) File.Move(aside, present);
                else File.Move(present, aside, true);
                (install ? installed : removed).Add(file);
                (install ? removed : installed).Remove(file);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to move " + file + ": " + ex.Message);
                return false;
            }
        }
    }
}
