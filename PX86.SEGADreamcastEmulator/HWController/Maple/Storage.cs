namespace PX86.SEGADreamcastEmulator.HWController
{
    // The VMUs' files, one per controller port.
    public sealed unsafe partial class Maple
    {
        private string vmuDirectory = string.Empty;

        private string VmuPath(int port) => Path.Combine(vmuDirectory, $"VMU_{(char)('A' + port)}1.bin");

        // Puts a VMU in the first expansion slot of the ports 'present' answers for, and takes it
        // out of the others.
        public bool ConfigureVmus(string directory, Func<int, bool> present, out string error)
        {
            if (!SaveVmus(out error)) return false;
            vmuDirectory = directory;
            for (int port = 0; port < 4; port++)
            {
                VmuPresent[port] = present(port);
                if (!VmuPresent[port]) continue;
                string path = VmuPath(port);
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length == VmuBytes)
                        File.ReadAllBytes(path).CopyTo(Vmu[port], 0);
                    else
                        FormatVmu(Vmu[port]);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    VmuPresent[port] = false;
                    error = "Dreamcast VMU load failed: " + e.Message;
                    return false;
                }
            }
            return true;
        }

        // Writes the cards that changed since the last time.
        public bool SaveVmus(out string error)
        {
            error = string.Empty;
            for (int port = 0; port < 4; port++)
            {
                if (!VmuPresent[port] || !VmuDirty[port] || vmuDirectory.Length == 0) continue;
                string path = VmuPath(port);
                try
                {
                    Directory.CreateDirectory(vmuDirectory);
                    File.WriteAllBytes(path + ".tmp", Vmu[port]);
                    File.Move(path + ".tmp", path, true);
                    VmuDirty[port] = false;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    error = "Dreamcast VMU save failed: " + e.Message;
                    return false;
                }
            }
            return true;
        }
    }
}
