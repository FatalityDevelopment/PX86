using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PX86.PS2Emulator
{
    public sealed partial class NetCNF
    {
        private const string SaveFolder = "BWNETCNF", IndexFile = SaveFolder + "/BWNETCNF", IconFile = "SYS_NET.ICO";
        private const string Adapter = "SCE/Ethernet (Network Adaptor)";
        public const int MaxProfiles = 6;

        private static string[] FieldsOf(string line) => line.TrimEnd('\r').Split(',').Select(field => field.Trim()).ToArray();
        private static bool IsRecord(string[] fields, string type) => fields.Length >= 3 && fields[0] == type && fields[2].Length != 0;

        // Opens the card without choosing a profile.
        private void Attach(string path)
        {
            cardPath = Path.GetFullPath(path.Trim('"'));
            directoryCard = !File.Exists(cardPath);
            imageCard = directoryCard ? null : new RawCard(cardPath);
            byte[]? index = ReadFile(IndexFile);
            indexText = index == null ? string.Empty : Encoding.Latin1.GetString(index).TrimEnd('\0');
        }

        private List<(string File, string Name)> Profiles()
        {
            List<(string File, string Name)> found = new();
            foreach (string line in indexText.Split('\n'))
            {
                string[] fields = FieldsOf(line);
                if (IsRecord(fields, "1") && fields.Length >= 4 && fields[1] == "1" && ValidProfileFilename(fields[2]) &&
                    !found.Exists(known => known.File.Equals(fields[2], StringComparison.OrdinalIgnoreCase)) && ReadFile(SaveFolder + "/" + fields[2]) != null)
                    found.Add((fields[2], fields[3]));
            }
            return found;
        }

        public static List<(string File, string Name)> List(string path)
        {
            NetCNF card = new(new byte[8]);
            card.Attach(path);
            return card.Profiles();
        }

        // Starts a new automatic profile. Nothing is on the card before Save.
        public void Create(string path)
        {
            Attach(path);
            if (Profiles().Count >= MaxProfiles) throw new IOException($"A memory card holds up to {MaxProfiles} network configurations.");
            profileFile = NextFilename("ifc", ".dat");
            profileLines.Clear();
            profileLines.AddRange([Header, string.Empty, "type nic", "dhcp"]);
            changed.Clear();
            Ps2IP = SubnetMask = DefaultGateway = Dns = Dns2 = "0.0.0.0";
            ProfileName = string.Empty;
            Dhcp = DnsAutomatic = creating = true;
            Mtu = 1500;
        }

        private bool creating;

        private void AddCombination()
        {
            if (ReadFile(SaveFolder + "/icon.sys") == null)
            {
                WriteFile(SaveFolder + "/icon.sys", NetCNFIcon.Description(IconFile));
                WriteFile(SaveFolder + "/" + IconFile, NetCNFIcon.Model());
            }

            string? device = null;
            HashSet<string> names = new();
            foreach (string line in indexText.Split('\n'))
            {
                string[] fields = FieldsOf(line);
                if (IsRecord(fields, "0") && fields.Length >= 4) names.Add(fields[3]);
                // A device file made by another console cannot be read by this one.
                if (device != null || !IsRecord(fields, "2") || fields.Length < 4 || fields[3] != Adapter || !fields[2].EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) continue;
                if (ReadFile(SaveFolder + "/" + fields[2]) is { } data && Encoding.Latin1.GetString(Transform(data, false)).StartsWith(Header, StringComparison.Ordinal)) device = fields[2];
            }
            bool newDevice = device == null;
            if (device == null)
            {
                device = NextFilename("dev", ".dat");
                WriteFile(SaveFolder + "/" + device, Transform(Encoding.Latin1.GetBytes(Header + "\n\ntype nic\nvendor \"SCE\"\nproduct \"Ethernet (Network Adaptor)\"\nphy_config auto\n"), true));
            }
            string combination = NextFilename("net", ".cnf");
            WriteFile(SaveFolder + "/" + combination, Encoding.Latin1.GetBytes($"{Header}\n\ninterface \"{profileFile} + {device}\" \"{profileFile}\" \"{device}\"\n"));

            int number = 1;
            while (names.Contains("Combination" + number)) number++;
            indexText = AppendIndex(indexText, $"0,1,{combination},Combination{number}");
            indexText = AppendIndex(indexText, $"1,1,{profileFile},{ProfileName}");
            if (newDevice) indexText = AppendIndex(indexText, $"2,1,{device},{Adapter}");
            creating = false;
        }

        // Also removes what only this profile used, and the whole save with the last one.
        public static void Delete(string path, string file)
        {
            NetCNF card = new(new byte[8]);
            card.Attach(path);
            card.Remove(file);
        }

        private void Remove(string file)
        {
            List<string> lines = indexText.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length != 0).ToList();
            HashSet<string> gone = new(StringComparer.OrdinalIgnoreCase) { file };
            HashSet<string> devices = new(StringComparer.OrdinalIgnoreCase), kept = new(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines)
            {
                string[] fields = FieldsOf(line);
                if (!IsRecord(fields, "0") || ReadFile(SaveFolder + "/" + fields[2]) is not { } data) continue;
                string[] used = Encoding.Latin1.GetString(data).Split('"');
                bool uses = used.Contains(file, StringComparer.OrdinalIgnoreCase);
                if (uses) gone.Add(fields[2]);
                foreach (string name in used)
                    if (name.Length == 10 && name.StartsWith("dev", StringComparison.OrdinalIgnoreCase)) (uses ? devices : kept).Add(name);
            }
            devices.ExceptWith(kept);
            gone.UnionWith(devices);
            lines.RemoveAll(line => FieldsOf(line) is { Length: >= 3 } fields && gone.Contains(fields[2]));

            bool last = !lines.Exists(line => FieldsOf(line) is var fields && (IsRecord(fields, "0") || IsRecord(fields, "1")) && ReadFile(SaveFolder + "/" + fields[2]) != null);
            if (last)
            {
                foreach (string line in lines)
                    if (FieldsOf(line) is var fields && IsRecord(fields, "2")) gone.Add(fields[2]);
                gone.UnionWith(["icon.sys", IconFile, "BWNETCNF"]);
            }
            else WriteFile(IndexFile, Encoding.Latin1.GetBytes(string.Join('\n', lines) + "\n"));

            foreach (string name in gone)
            {
                if (name != Path.GetFileName(name)) continue;
                if (!directoryCard) imageCard!.Delete(SaveFolder + "/" + name);
                else if (File.Exists(Path.Combine(cardPath!, SaveFolder, name))) File.Delete(Path.Combine(cardPath!, SaveFolder, name));
            }
            if (last)
            {
                string folder = Path.Combine(cardPath!, SaveFolder);
                if (!directoryCard) imageCard!.DeleteEmptyDirectory(SaveFolder);
                else if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            imageCard?.Save(cardPath!);
        }

        private sealed partial class RawCard
        {
            private int FreeSlot(List<int> chain, int count)
            {
                for (int slot = 2; slot < count && slot / 2 < chain.Count; slot++)
                    if ((U16(Offset(allocationOffset + chain[slot / 2], slot % 2 * 512)) & 0x8000) == 0) return slot;
                return count;
            }

            public void Delete(string path)
            {
                if (Find(path) is not { } entry) return;
                if (entry.Directory) throw new IOException("Expected a memory-card file: " + path);
                Free(entry);
            }

            public void DeleteEmptyDirectory(string path)
            {
                if (Find(path) is { Directory: true } entry && Entries(entry.Cluster, entry.Length).TrueForAll(child => child.Name is "." or "..")) Free(entry);
            }

            private void Free(Entry entry)
            {
                if (entry.Cluster >= 0)
                    foreach (int cluster in Chain(entry.Cluster)) SetFat(cluster, 0x7FFFFFFF);
                W16(entry.Offset, U16(entry.Offset) & 0x7FFF);
                TouchOffset(entry.Offset);
            }
        }
    }
}
