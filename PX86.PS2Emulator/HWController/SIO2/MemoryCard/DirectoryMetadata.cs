using PX86;
using System;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        private readonly Dictionary<string, List<FileSystemInfo>> importEntries = new(StringComparer.OrdinalIgnoreCase);

        private bool PlanDirectoryImport(string root)
        {
            importEntries.Clear();
            long required = 1;
            return Plan(root, 0) && required <= 8135;

            bool Plan(string path, int depth)
            {
                if (depth > 64) return false;
                var entries = new List<FileSystemInfo>();
                foreach (FileSystemInfo info in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    if (IsCardInternalPath(info.Name) || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (!IsSafeHostEntryName(info.Name) || info.Name.Length > 32) return false;
                    foreach (char c in info.Name) if (c > 255) return false;
                    entries.Add(info);
                }
                entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                importEntries[path] = entries;
                required += (entries.Count + 1) / 2;
                foreach (var info in entries)
                {
                    if ((info.Attributes & FileAttributes.Directory) != 0)
                    {
                        required++;
                        if (!Plan(info.FullName, depth + 1)) return false;
                    }
                    else required += Math.Max(1, (((FileInfo)info).Length + 1023) / 1024);
                    if (required > 8135) return false;
                }
                return true;
            }
        }

        private void ApplyImportedMetadata(string path, int offset)
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            WriteEntryTime(card, offset + 8, info.CreationTimeUtc);
            WriteEntryTime(card, offset + 24, info.LastWriteTimeUtc);
        }

        private static void WriteEntryTime(byte[] data, int offset, DateTime time)
        {
            data[offset] = 0;
            data[offset + 1] = (byte)time.Second;
            data[offset + 2] = (byte)time.Minute;
            data[offset + 3] = (byte)time.Hour;
            data[offset + 4] = (byte)time.Day;
            data[offset + 5] = (byte)time.Month;
            WriteU16(data, offset + 6, time.Year);
        }
    }
}
