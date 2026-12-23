namespace PX86.SEGADreamcastEmulator.HWController
{
    // The VMUs' files, one per controller port.
    public sealed unsafe partial class Maple
    {
        // The cards' contents and files: the emulation thread's, and a debugger's that changes cards.
        private readonly object vmuLock = new();
        // The file of the card in each port (empty: none), and whether it may not be written.
        private readonly string[] vmuPath = ["", "", "", ""];
        private readonly bool[] vmuReadOnly = new bool[4];
        // Vertical blanks until a card put in place of another answers: a program finds a swap by
        // the slot being empty for a while.
        private readonly int[] vmuSeating = new int[4];
        private const int SeatingFields = 30;

        // Puts a VMU in the first expansion slot of the ports 'present' answers for, and takes it
        // out of the others.
        public bool ConfigureVmus(string directory, Func<int, bool> present, out string error)
        {
            if (!SaveVmus(out error)) return false;
            for (int port = 0; port < 4; port++)
                if (!present(port)) RemoveVmu(port);
                else if (!InsertVmu(port, StandardVmu(directory, port), false, false, out error)) return false;
            return true;
        }

        internal static string StandardVmu(string directory, int port) => Path.Combine(directory, $"VMU_{(char)('A' + port)}1.bin");

        // The card in a port's slot: its file, or null.
        internal (string Path, bool ReadOnly)? VmuFile(int port)
        {
            lock (vmuLock) return vmuPath[port].Length == 0 ? null : (vmuPath[port], vmuReadOnly[port]);
        }

        // A card into a port, after the one there was saved. swap: a running program sees the slot
        // empty in between. Without its file the card is a new one, written once it is used.
        internal bool InsertVmu(int port, string path, bool readOnly, bool swap, out string error)
        {
            lock (vmuLock)
            {
                if (!SaveVmu(port, out error)) return false;
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length == VmuBytes)
                        File.ReadAllBytes(path).CopyTo(Vmu[port], 0);
                    else
                        FormatVmu(Vmu[port]);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    RemoveVmu(port);
                    error = "Dreamcast VMU load failed: " + e.Message;
                    return false;
                }
                bool seated = vmuPath[port].Length != 0 && swap;
                vmuPath[port] = path;
                vmuReadOnly[port] = readOnly;
                VmuDirty[port] = false;
                vmuSeating[port] = seated ? SeatingFields : 0;
                VmuPresent[port] = !seated;
                return true;
            }
        }

        // Out of its port; what it holds is saved first by the caller (SaveVmu).
        private void RemoveVmu(int port)
        {
            lock (vmuLock)
            {
                VmuPresent[port] = VmuDirty[port] = false;
                vmuPath[port] = "";
                vmuSeating[port] = 0;
            }
        }

        internal bool EjectVmu(int port, out string error)
        {
            lock (vmuLock)
            {
                if (!SaveVmu(port, out error)) return false;
                RemoveVmu(port);
                return true;
            }
        }

        // Every vertical blank.
        private void SeatVmus()
        {
            for (int port = 0; port < 4; port++)
            {
                if (vmuSeating[port] == 0) continue;
                lock (vmuLock)
                    if (vmuSeating[port] != 0 && --vmuSeating[port] == 0) VmuPresent[port] = true;
            }
        }

        // Writes the cards that changed since the last time.
        public bool SaveVmus(out string error)
        {
            error = string.Empty;
            for (int port = 0; port < 4; port++)
                if (!SaveVmu(port, out error)) return false;
            return true;
        }

        internal bool SaveVmu(int port, out string error)
        {
            error = string.Empty;
            lock (vmuLock)
            {
                string path = vmuPath[port];
                if (path.Length == 0 || !VmuDirty[port] || vmuReadOnly[port]) return true;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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
