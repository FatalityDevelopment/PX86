using PX86;
using System;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class HostDevice : IFileDevice
    {
        private string root;

        public string Prefix { get; }

        public HostDevice(string prefix = "host", string rootPath = null)
        {
            Prefix = prefix;
            SetRoot(Path.GetFullPath(rootPath ?? Path.Combine(AppContext.BaseDirectory,
                "Devices", "Consoles", "Playstation 2", "Host")));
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
