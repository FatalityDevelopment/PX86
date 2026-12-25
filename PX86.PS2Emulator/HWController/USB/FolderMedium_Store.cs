using PX86;
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    // Brings the folder to what the console's file system says. New contents are complete in a
    // folder of their own before anything of the user's is touched, and what the console deleted
    // is gone only at the end.
    internal sealed partial class FolderMedium
    {
        private const string StagingName = ".px86-usb";

        // The host's files behind the stick, wherever they are now.
        private List<Node> known;
        private int stagedNames;
        private Node? staging;

        internal override bool Flush(bool last)
        {
            if (!Dirty) return true;
            bool whole = Compare(last, out Node newRoot, out List<Node> all, out Extent[] newExtents);
            // In the middle of a change: its other half is still to come.
            if (!whole && !last) return false;

            List<uint> evacuated = [];
            try
            {
                Stage(all, whole, evacuated);
                CloseFiles();
                if (whole) { SetAside(all); Discard(); }
                foreach (Node node in all) Place(node, whole);
                RemoveStaging();
            }
            catch
            {
                foreach (Node node in all)
                    if (node.Staged != null) try { File.Delete(node.Staged); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                KeepPlaced(all);
                throw;
            }
            if (whole) Adopt(newRoot, all, newExtents, evacuated);
            else
            {
                KeepPlaced(all);
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, "[USB] The stick's file system is in the middle of a change: what makes sense is stored, nothing is deleted.");
            }
            foreach (Node node in all) { node.Source = null; node.Written = null; node.Staged = null; }
            Dirty = false;
            return whole;
        }

        // What is new on the host belongs to the nodes known so far, which stay for now.
        private static void KeepPlaced(List<Node> all)
        {
            foreach (Node node in all)
                if (node is { Source: null, OnHost: true, Parent: { } parent }) node.Parent = parent.Source ?? parent;
        }

        // Reads the console's file system and finds what differs from the host. False when it does
        // not make sense as a whole; the differences are then found only if it is wanted anyway.
        private bool Compare(bool anyway, out Node newRoot, out List<Node> all, out Extent[] newExtents)
        {
            Dictionary<uint, Node> byCluster = [];
            foreach (Node node in known)
            {
                node.Claimed = false;
                if (node.OnHost && node.First != 0) byCluster[node.First] = node;
            }
            newRoot = new() { Directory = true, HostName = Path, OnHost = true, First = FatVolume.RootCluster, Source = root, Time = root.Time };
            root.Claimed = true;
            all = [];
            newExtents = [];
            BitArray used = new((int)volume.Clusters + 2);
            bool whole = Chain(newRoot, used) && Walk(newRoot, all, used, byCluster);
            if (!whole && !anyway) return false;
            Match(all, byCluster);
            newExtents = Extents(all);
            FindChanges(all, newExtents);
            return whole;
        }

        // The folder could not be brought up to date and the stick goes: what the console wrote is
        // put into a folder of its own.
        internal override void Rescue()
        {
            if (!Dirty) return;
            Compare(true, out _, out List<Node> all, out _);
            string target = RemainsPath();
            int files = 0;
            foreach (Node node in all)
            {
                if (node.Directory || !node.Changed) continue;
                string path = HostName(node);
                for (Node? parent = node.Parent; parent?.Parent != null; parent = parent.Parent) path = System.IO.Path.Combine(HostName(parent), path);
                path = System.IO.Path.Combine(target, path);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                WriteWhole(node, path);
                files++;
            }
            if (files != 0) ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[USB] What the console wrote is in \"{target}\".");
        }

        // ---- What the console's file system says -------------------------------------------------
        // The clusters of a file or directory. False when they do not make a chain of its own.
        private bool Chain(Node node, BitArray used)
        {
            uint cluster = node.First, start = cluster, count = 0;
            ulong total = 0;
            while (true)
            {
                if (cluster < FatVolume.RootCluster || cluster >= volume.Clusters + 2 || used[(int)cluster]) return false;
                used[(int)cluster] = true;
                count++; total++;
                uint next = table[cluster] & FatVolume.ClusterMask;
                if (next != cluster + 1)
                {
                    node.Runs.Add(new Run(start, count));
                    start = next;
                    count = 0;
                    if (next >= FatVolume.FirstEndMark) break;
                }
                cluster = next;
            }
            return node.Directory || total * (ulong)ClusterSize >= node.Size;
        }

        private bool Walk(Node directory, List<Node> all, BitArray used, Dictionary<uint, Node> byCluster)
        {
            all.Add(directory);
            bool whole = true;
            // Nobody looked into a directory that is not in memory, so it is as it was.
            if (byCluster.TryGetValue(directory.First, out Node? old) && old.Directory && !directoryData.ContainsKey(directory.First) &&
                !overlay.ContainsKey(directory.First) && Same(old.Runs, directory.Runs))
                foreach (Node child in old.Children)
                    directory.Children.Add(new Node
                    {
                        Parent = directory, Name = child.Name, ShortName = child.ShortName, Directory = child.Directory,
                        Attributes = child.Attributes, Time = child.Time, First = child.First, Size = child.Size
                    });
            else whole = Parse(directory);

            for (int i = 0; i < directory.Children.Count; i++)
            {
                Node node = directory.Children[i];
                bool sound = node.First == 0 ? !node.Directory && node.Size == 0 : Chain(node, used);
                if (!sound)
                {
                    whole = false;
                    directory.Children.RemoveAt(i--);
                }
                else if (node.Directory) whole &= Walk(node, all, used, byCluster);
                else all.Add(node);
            }
            return whole;
        }

        private static bool Same(List<Run> a, List<Run> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private bool Parse(Node directory)
        {
            byte[] data = new byte[ClusterSize];
            char[] longName = new char[20 * 13];
            int expected = 0, longLength = 0;
            byte sum = 0;
            foreach (Run run in directory.Runs)
                for (uint i = 0; i < run.Count; i++)
                {
                    ReadCluster(run.Start + i, 0, data);
                    for (int at = 0; at < ClusterSize; at += FatVolume.EntrySize)
                    {
                        ReadOnlySpan<byte> entry = data.AsSpan(at, FatVolume.EntrySize);
                        if (entry[0] == 0) return true;
                        if (entry[0] == 0xE5) { expected = longLength = 0; continue; }
                        if ((entry[11] & 0x3F) == FatVolume.LongNameAttribute)
                        {
                            int number = entry[0] & 0x1F;
                            if ((entry[0] & 0x40) != 0 && number is > 0 and <= 20) { expected = number; longLength = number * 13; sum = entry[13]; }
                            if (number == 0 || number != expected || entry[13] != sum) { expected = longLength = 0; continue; }
                            for (int k = 0; k < 13; k++)
                                longName[(number - 1) * 13 + k] = (char)BinaryPrimitives.ReadUInt16LittleEndian(entry[FatVolume.LongNamePlaces[k]..]);
                            expected--;
                            continue;
                        }
                        bool named = longLength != 0 && expected == 0 && sum == FatVolume.Checksum(entry);
                        string name = named ? new string(longName, 0, longLength) : "";
                        int end = name.IndexOf('\0');
                        if (end >= 0) name = name[..end];
                        expected = longLength = 0;
                        if ((entry[11] & FatVolume.LabelAttribute) != 0 || entry[0] == '.') continue;
                        if (name.Length == 0) name = FatVolume.ShortText(entry);
                        if (name.Length == 0) return false;
                        bool folder = (entry[11] & FatVolume.DirectoryAttribute) != 0;
                        directory.Children.Add(new Node
                        {
                            Parent = directory, Name = name, ShortName = entry[..11].ToArray(), Directory = folder, Attributes = (byte)(entry[11] & 0x37),
                            First = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) << 16 | BinaryPrimitives.ReadUInt16LittleEndian(entry[26..])) & FatVolume.ClusterMask,
                            Size = folder ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]),
                            Time = FatVolume.Unpack(BinaryPrimitives.ReadUInt16LittleEndian(entry[24..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[22..]))
                        });
                    }
                }
            return true;
        }

        // ---- Which host file is which ------------------------------------------------------------
        // A file keeps its first cluster when it is renamed or moved, and its name when it is
        // written anew.
        private void Match(List<Node> all, Dictionary<uint, Node> byCluster)
        {
            foreach (Node node in all)
                if (node.Source == null && node.First != 0 && byCluster.TryGetValue(node.First, out Node? old) && !old.Claimed && old.Directory == node.Directory)
                {
                    node.Source = old;
                    old.Claimed = true;
                }
            Dictionary<(Node, string), Node> byName = [];
            foreach (Node node in known)
                if (node.OnHost && !node.Claimed && node.Parent != null) byName[(node.Parent, node.Name.ToUpperInvariant())] = node;
            foreach (Node node in all)
                if (node.Source == null && node.Parent!.Source is { } parent && byName.TryGetValue((parent, node.Name.ToUpperInvariant()), out Node? old) &&
                    !old.Claimed && old.Directory == node.Directory)
                {
                    node.Source = old;
                    old.Claimed = true;
                }
        }

        private static bool SamePlace(Node node) => node.Parent == null ||
            node.Source!.Parent == node.Parent.Source && node.Source.HostName == node.HostName;

        private static bool HostUnchanged(Node node)
        {
            FileInfo info = new(HostPath(node));
            return info.Exists && info.Length == node.HostSize && info.LastWriteTimeUtc == node.HostTime;
        }

        private void FindChanges(List<Node> all, Extent[] newExtents)
        {
            // A cluster that was a directory's and now is a file's holds what was written there.
            foreach (uint cluster in new List<uint>(directoryData.Keys))
                if (Owner(newExtents, cluster, out Extent owner) && !owner.Node.Directory)
                {
                    byte[] data = directoryData[cluster];
                    directoryData.Remove(cluster);
                    WriteOverlay(cluster, 0, data);
                    fresh.Add(cluster);
                }
            foreach (uint cluster in overlay.Keys)
                if (Owner(newExtents, cluster, out Extent owner) && !owner.Node.Directory)
                {
                    (owner.Node.Written ??= []).Add(owner.Index + cluster - owner.Start);
                    owner.Node.Changed |= fresh.Contains(cluster);
                }
            foreach (Node node in all)
            {
                if (node.Parent == null) continue;
                // A file that someone changed on the host meanwhile stays, beside the console's.
                if (!node.Directory && node.Source != null)
                {
                    node.Changed |= node.Size != node.Source.Size || !Same(node.Runs, node.Source.Runs);
                    if (node.Changed && !HostUnchanged(node.Source)) { node.Source.Claimed = false; node.Source = null; }
                }
                node.Changed |= node.Source == null;
                node.HostName = node.Source?.Name == node.Name ? node.Source.HostName : HostName(node);
                // Moved by the console and deleted on the host.
                node.Gone = node is { Directory: false, Changed: false } && !SamePlace(node) && !File.Exists(HostPath(node.Source!));
                // Entries know the time in steps of two seconds.
                if (node.Source?.Time is { } time && node.Time is { } entryTime && FatVolume.Pack(time) == FatVolume.Pack(entryTime)) node.Time = time;
            }
        }

        // The console's name as one the host takes.
        private static string HostName(Node node)
        {
            char[] name = node.Name.ToCharArray();
            char[] forbidden = System.IO.Path.GetInvalidFileNameChars();
            for (int i = 0; i < name.Length; i++) if (Array.IndexOf(forbidden, name[i]) >= 0) name[i] = '_';
            string result = new(name);
            if (result[^1] is '.' or ' ') result += "_";
            string stem = result.Split('.')[0].TrimEnd().ToUpperInvariant();
            bool device = stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]);
            return device || result.Equals(StagingName, StringComparison.OrdinalIgnoreCase) ? "_" + result : result;
        }

        // ---- The steps ---------------------------------------------------------------------------
        private string StagedPath(string kind)
        {
            if (staging == null)
            {
                DirectoryInfo info = Directory.CreateDirectory(System.IO.Path.Combine(Path, StagingName));
                info.Attributes |= FileAttributes.Hidden;
                staging = new Node { Directory = true, HostName = info.FullName, OnHost = true };
            }
            return System.IO.Path.Combine(staging.HostName, kind + ++stagedNames);
        }

        // Whether writing the changed sectors into the host's file gives the console's file.
        private bool FitsInPlace(Node node)
        {
            uint index = 0;
            foreach (Run run in node.Runs)
                for (uint i = 0; i < run.Count; i++, index++)
                {
                    long at = (long)index * ClusterSize;
                    if (at >= node.Size) return true;
                    bool owned = Owner(extents, run.Start + i, out Extent owner);
                    if (owned && owner.Node == node.Source && owner.Index + run.Start + i - owner.Start == index) continue;
                    ulong wanted = Mask(0, (int)Math.Min(ClusterSize, node.Size - at));
                    if (overlay.TryGetValue(run.Start + i, out Slot slot) && (slot.Mask & wanted) == wanted) continue;
                    if (owned || at < node.Source!.HostSize) return false;
                }
            return true;
        }

        // Writes contents that cannot be changed in place, whole.
        private void Stage(List<Node> all, bool whole, List<uint> evacuated)
        {
            byte[] data = new byte[ClusterSize];
            foreach (Node node in all.FindAll(node => !node.Directory && node.Changed && (node.Source == null || !FitsInPlace(node))))
            {
                string path = StagedPath("n");
                node.Staged = path;
                WriteWhole(node, path);
                if (node.Source == null) continue;
                // The host's file is about to be replaced: what it held for the console is kept.
                foreach (Run run in node.Source.Runs)
                    for (uint i = 0; i < run.Count; i++)
                    {
                        uint cluster = run.Start + i;
                        if (overlay.TryGetValue(cluster, out Slot slot) && slot.Mask == ulong.MaxValue) continue;
                        ReadCluster(cluster, 0, data);
                        WriteOverlay(cluster, 0, data);
                        evacuated.Add(cluster);
                    }
                // To another place it goes as a new file.
                if (whole && !SamePlace(node)) { node.Source.Claimed = false; node.Source = null; }
            }
        }

        private void WriteWhole(Node node, string path)
        {
            byte[] data = new byte[ClusterSize];
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0);
            long left = node.Size;
            foreach (Run run in node.Runs)
                for (uint i = 0; i < run.Count && left > 0; i++)
                {
                    int length = (int)Math.Min(left, ClusterSize);
                    ReadCluster(run.Start + i, 0, data.AsSpan(0, (length + SectorSize - 1) & ~(SectorSize - 1)));
                    file.Write(data, 0, length);
                    left -= length;
                }
            file.Flush(true);
        }

        // Everything that gets another name or place goes out of the way first: names may be
        // exchanged, and folders may move into each other.
        private void SetAside(List<Node> all)
        {
            foreach (Node node in all)
            {
                if (node.Source == null || node.Gone || SamePlace(node)) continue;
                string path = StagedPath("m"), from = HostPath(node.Source);
                if (node.Directory) Directory.Move(from, path);
                else File.Move(from, path);
                node.Source.Parent = staging;
                node.Source.Name = ""; // its name on the host is not its own any more
                node.Source.HostName = System.IO.Path.GetFileName(path);
            }
        }

        // Files the console deleted and the host still uses.
        private readonly HashSet<string> held = new(StringComparer.OrdinalIgnoreCase);

        // What the console deleted.
        private void Discard()
        {
            held.Clear();
            for (int i = known.Count - 1; i >= 0; i--)
            {
                Node node = known[i];
                if (node.Claimed || !node.OnHost) continue;
                string path = HostPath(node);
                try
                {
                    if (!node.Directory)
                    {
                        if (HostUnchanged(node)) File.Move(path, StagedPath("d"));
                    }
                    // One that holds something that was never on the stick stays.
                    else if (Directory.Exists(path) && Directory.GetFileSystemEntries(path).Length == 0)
                    {
                        File.SetAttributes(path, FileAttributes.Directory);
                        Directory.Delete(path);
                    }
                    node.OnHost = false;
                }
                // In use on the host: it stays, and the rest goes on.
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    held.Add(path);
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "[USB] Not deleted: " + error.Message);
                }
            }
        }

        private void Place(Node node, bool whole)
        {
            if (node.Parent == null || node.Gone) return;
            Node? source = node.Source;
            // Not the whole picture yet: names and places stay.
            if (!whole && source != null) { node.Parent = source.Parent; node.HostName = source.HostName; }
            bool stays = source != null && (!whole || SamePlace(node));
            if (!stays)
            {
                string name = node.HostName;
                if (held.Contains(HostPath(node))) throw new IOException($"\"{HostPath(node)}\" is to be replaced and in use.");
                for (int i = 2; System.IO.Path.Exists(HostPath(node)); i++)
                    node.HostName = $"{System.IO.Path.GetFileNameWithoutExtension(name)} ({i}){System.IO.Path.GetExtension(name)}";
            }
            string path = HostPath(node);
            bool staged = node.Staged != null;
            if (node.Directory)
            {
                if (source == null) Directory.CreateDirectory(path);
                else if (!stays) Directory.Move(HostPath(source), path);
            }
            else
            {
                if (stays && node.Changed) File.SetAttributes(path, FileAttributes.Normal);
                if (staged)
                {
                    File.Move(node.Staged!, path, stays);
                    node.Staged = null;
                }
                else if (!stays) File.Move(HostPath(source!), path);
            }
            node.OnHost = true;
            if (source == null) known.Add(node);
            else
            {
                source.HostName = node.HostName;
                source.Parent = node.Parent!.Source ?? node.Parent;
            }
            if (!node.Directory) Complete(node, source, path, staged);
            else if ((node.Attributes ^ (source?.Attributes ?? FatVolume.DirectoryAttribute)) is not 0) SetAttributes(node, path);
            if (source == null) return;
            if (whole) source.Name = node.Name;
            source.Attributes = node.Attributes;
            source.Time = node.Time;
        }

        private static void SetAttributes(Node node, string path) =>
            File.SetAttributes(path, (FileAttributes)(node.Attributes & 0x07) | (node.Directory ? FileAttributes.Directory : FileAttributes.Archive));

        // The contents that change in place, the time and the attributes.
        private void Complete(Node node, Node? source, string path, bool staged)
        {
            bool attributes = source == null || node.Attributes != source.Attributes || node.Changed;
            bool time = node.Time != null && (node.Changed || node.Time != source!.Time);
            if (!node.Changed && !attributes && !time)
            {
                node.HostSize = source!.HostSize;
                node.HostTime = source.HostTime;
                return;
            }
            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, FileAttributes.Normal);
            if (node.Changed && !staged) WriteInPlace(node, path);
            if (time) File.SetLastWriteTime(path, node.Time!.Value);
            if (attributes) SetAttributes(node, path);
            FileInfo info = new(path);
            node.HostSize = info.Length;
            node.HostTime = info.LastWriteTimeUtc;
            if (source != null) { source.HostSize = node.HostSize; source.HostTime = node.HostTime; }
        }

        private void WriteInPlace(Node node, string path)
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 0);
            if (node.Written != null)
            {
                byte[] data = new byte[ClusterSize];
                node.Written.Sort();
                Dictionary<uint, uint> clusters = [];
                uint index = 0;
                foreach (Run run in node.Runs) { for (uint i = 0; i < run.Count; i++) clusters[index + i] = run.Start + i; index += run.Count; }
                foreach (uint place in node.Written)
                {
                    long at = (long)place * ClusterSize;
                    if (at >= node.Size) break;
                    Slot slot = overlay[clusters[place]];
                    ReadOverlay(slot, 0, data);
                    for (int s = 0; s < (int)PerCluster && at + s * SectorSize < node.Size; s++)
                    {
                        if ((slot.Mask >> s & 1) == 0) continue;
                        file.Position = at + s * SectorSize;
                        file.Write(data, s * SectorSize, (int)Math.Min(SectorSize, node.Size - file.Position));
                    }
                }
            }
            file.SetLength(node.Size);
            file.Flush(true);
        }

        // From here on the folder is what the stick is read from.
        private void Adopt(Node newRoot, List<Node> all, Extent[] newExtents, List<uint> evacuated)
        {
            foreach (uint cluster in new List<uint>(directoryData.Keys))
                if (!Owner(newExtents, cluster, out _))
                {
                    // Free now, or written and not in use yet.
                    byte[] data = directoryData[cluster];
                    directoryData.Remove(cluster);
                    WriteOverlay(cluster, 0, data);
                }
            foreach (Node node in all)
            {
                if (node.Directory && !Untouched(node))
                    foreach (Run run in node.Runs)
                        for (uint i = 0; i < run.Count; i++)
                        {
                            uint cluster = run.Start + i;
                            if (directoryData.ContainsKey(cluster)) continue;
                            byte[] data = new byte[ClusterSize];
                            ReadCluster(cluster, 0, data);
                            directoryData[cluster] = data;
                            DropOverlay(cluster, ulong.MaxValue);
                        }
            }
            CloseFiles();
            extents = newExtents;
            root = newRoot;
            known = all;
            fresh.Clear();
            foreach (uint cluster in new List<uint>(overlay.Keys))
                if (Owner(extents, cluster, out Extent owner))
                {
                    // Sectors past the end of the file stay: the file may grow over them.
                    long at = ((long)owner.Index + cluster - owner.Start) * ClusterSize, length = Math.Min(ClusterSize, owner.Node.Size - at);
                    if (length >= SectorSize) DropOverlay(cluster, Mask(0, (int)length & ~(SectorSize - 1)));
                }
            foreach (uint cluster in evacuated)
                if (!Owner(extents, cluster, out _)) DropOverlay(cluster, ulong.MaxValue);
        }

        // A directory still made from its nodes when it is read.
        private bool Untouched(Node directory)
        {
            foreach (Run run in directory.Runs)
                for (uint i = 0; i < run.Count; i++)
                    if (directoryData.ContainsKey(run.Start + i) || overlay.ContainsKey(run.Start + i)) return false;
            return true;
        }

        private void RemoveStaging()
        {
            if (staging == null) return;
            foreach (string path in Directory.GetFiles(staging.HostName))
                if (System.IO.Path.GetFileName(path)[0] is 'd' or 'n')
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            if (Directory.GetFileSystemEntries(staging.HostName).Length == 0) Directory.Delete(staging.HostName);
            staging = null;
        }

        // What an interrupted run left in the staging folder comes back as a folder of its own.
        private void KeepRemains()
        {
            string path = System.IO.Path.Combine(Path, StagingName);
            if (!Directory.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Directory);
            if (Directory.GetFileSystemEntries(path).Length == 0) { Directory.Delete(path); return; }
            string target = RemainsPath();
            Directory.Move(path, target);
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[USB] Files of an interrupted run are in \"{target}\".");
        }

        private string RemainsPath()
        {
            int number = 1;
            while (System.IO.Path.Exists(System.IO.Path.Combine(Path, "Recovered files " + number))) number++;
            return System.IO.Path.Combine(Path, "Recovered files " + number);
        }

        private bool Writable()
        {
            try
            {
                using FileStream probe = new(System.IO.Path.Combine(Path, StagingName + "-probe"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }
}
