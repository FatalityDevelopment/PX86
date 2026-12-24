using PX86;
using System;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class HostDevice : IFileDevice
    {
        internal static readonly string DefaultFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "Devices", "Consoles", "Playstation 2", "Host", "host0"));

        private string root;

        public string Prefix { get; }

        public HostDevice(string prefix = "host", string rootPath = null)
        {
            Prefix = prefix;
            SetRoot(Path.GetFullPath(rootPath ?? DefaultFolder));
        }

        internal void SetRoot(string fullPath)
        {
            root = Path.EndsInDirectorySeparator(fullPath) ? fullPath : fullPath + Path.DirectorySeparatorChar;
        }

        internal bool TryResolvePath(string path, out string full)
        {
            full = null;
            if (path == null || path.AsSpan().IndexOfAny(':', '\0', '*') >= 0 || path.Contains('?')) return false;
            try
            {
                string clean = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)
                    .TrimStart(Path.DirectorySeparatorChar);
                string candidate = Path.GetFullPath(Path.Combine(root, clean));
                if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                    !candidate.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)) return false;
                full = candidate;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            { return false; }
        }

        internal bool TryOpenStream(string path, int flags, out FileStream stream)
        {
            stream = null;
            int access = flags & 3;
            if (access == 0 || (flags & 8) != 0 || !TryResolvePath(path, out string full)) return false;
            bool create = (flags & 0x200) != 0;
            bool truncate = (flags & 0x400) != 0;
            if (access == 1 && (truncate || (flags & 0x100) != 0)) return false;
            FileMode mode = create && (flags & 0x800) != 0 ? FileMode.CreateNew :
                create ? FileMode.OpenOrCreate : FileMode.Open;
            try
            {
                // Keep the OS file cache, but no private stream buffer: another
                // guest descriptor must observe writes without waiting for close.
                stream = new FileStream(full, mode, (FileAccess)access, FileShare.ReadWrite | FileShare.Delete, 1);
                if (truncate) stream.SetLength(0);
                if ((flags & 0x100) != 0) stream.Seek(0, SeekOrigin.End);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                stream?.Dispose();
                stream = null;
                return false;
            }
        }

        // For everything that changes the folder: the root itself is not to be touched, nor
        // anything that a link in it leads to.
        private bool TryResolveEntry(string path, out string full)
        {
            if (!TryResolvePath(path, out full)) return false;
            full = Path.TrimEndingDirectorySeparator(full);
            string top = Path.TrimEndingDirectorySeparator(root);
            if (full.Equals(top, StringComparison.OrdinalIgnoreCase)) return false;
            for (string above = Path.GetDirectoryName(full); above != null && above.Length > top.Length; above = Path.GetDirectoryName(above))
                if (new DirectoryInfo(above).LinkTarget != null) return false;
            return true;
        }

        private static bool Try(Func<bool> change)
        {
            try { return change(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return false; }
        }

        // Guest names are ASCII, so entries with other names cannot be opened and are left out. So
        // are links, which may lead out of the folder.
        internal bool TryListFolder(string path, out List<FileSystemInfo> entries)
        {
            List<FileSystemInfo> found = new();
            entries = found;
            return TryResolvePath(path, out string full) && Try(() =>
            {
                foreach (FileSystemInfo info in new DirectoryInfo(full).EnumerateFileSystemInfos())
                {
                    bool plain = info.LinkTarget == null;
                    foreach (char c in info.Name) plain &= c is >= ' ' and <= '~';
                    if (plain) found.Add(info);
                }
                found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                return true;
            });
        }

        internal bool TryRemove(string path, bool folder) => Try(() =>
        {
            if (!TryResolveEntry(path, out string full) || (folder ? !Directory.Exists(full) : !File.Exists(full))) return false;
            if (folder) Directory.Delete(full, false);
            else File.Delete(full);
            return true;
        });

        internal bool TryMakeFolder(string path) => Try(() =>
        {
            if (!TryResolveEntry(path, out string full) || Path.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full))) return false;
            Directory.CreateDirectory(full);
            return true;
        });

        internal bool TryRename(string path, string to) => Try(() =>
        {
            if (!TryResolveEntry(path, out string full) || !TryResolveEntry(to, out string target)) return false;
            if (Path.Exists(target) && !target.Equals(full, StringComparison.OrdinalIgnoreCase)) return false;
            if (Directory.Exists(full)) Directory.Move(full, target);
            else File.Move(full, target);
            return true;
        });

        internal bool TrySetDates(string path, DateTime? created, DateTime? accessed, DateTime? changed) => Try(() =>
        {
            if (!TryResolveEntry(path, out string full)) return false;
            FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            if (!info.Exists) return false;
            if (created != null) info.CreationTime = created.Value;
            if (accessed != null) info.LastAccessTime = accessed.Value;
            if (changed != null) info.LastWriteTime = changed.Value;
            return true;
        });

        public bool TryOpen(string path, out ReadOnlySpan<byte> data)
        {
            data = default;
            if (!TryOpenStream(path, 1, out FileStream stream)) return false;
            using (stream)
            {
                try
                {
                    long length = stream.Length;
                    if (length > Array.MaxLength || length > 8L * 1024 * 1024) return false;
                    byte[] bytes = new byte[(int)length];
                    stream.ReadExactly(bytes);
                    data = bytes;
                    return true;
                }
                catch (IOException) { return false; }
            }
        }
    }
}
