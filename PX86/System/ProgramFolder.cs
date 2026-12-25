using System;
using System.IO;

namespace PX86
{
    // A release keeps its program files in the folder "app" beside PX86.exe, so that PX86.exe is
    // easy to find; a build has them all in one folder. The user's files (Devices, Screenshots,
    // Recordings) are beside PX86.exe in both: AppContext.BaseDirectory names that folder.
    public static class ProgramFolder
    {
        // Where PX86.dll, the console projects and the libraries are.
        public static readonly string Files = AppContext.BaseDirectory;

        // Before anything asks for a path.
        internal static void Init()
        {
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Files));
            string? executable = Path.GetDirectoryName(Environment.ProcessPath);
            if (parent != null && string.Equals(parent, executable, StringComparison.OrdinalIgnoreCase))
                AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar);
        }
    }
}
