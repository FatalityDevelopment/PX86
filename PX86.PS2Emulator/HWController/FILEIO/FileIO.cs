using PX86;
using System;
using System.Collections.Generic;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal class FileIO
    {
        private readonly Dictionary<string, IFileDevice> devices = new Dictionary<string, IFileDevice>(StringComparer.OrdinalIgnoreCase);
        private readonly HostDevice[] hosts = { new("host"), new("host0"), new("host1") };

        public int HostMode { get; private set; }
        public string HostRoot { get; private set; }

        public Rom0 Rom0 { get; private set; }
        public LoadFile LoadFile { get; private set; }

        public FileIO()
        {
            Rom0 = new Rom0();
            LoadFile = new LoadFile(this);

            RegisterDevice(Rom0);
            foreach (HostDevice host in hosts) RegisterDevice(host);
            SetHostMode();
        }

        // elfPath is the physical directory containing the booted ELF, not its filename.
        // Existing descriptors retain their original file; new opens use the new root.
        public bool SetHostMode(int mode = 0, string elfPath = null)
        {
            if (mode != 0 && mode != 1 || mode == 1 && string.IsNullOrWhiteSpace(elfPath)) return false;
            try
            {
                string root = Path.GetFullPath(mode == 0
                    ? Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Playstation 2", "Host")
                    : elfPath);
                if (mode == 0) Directory.CreateDirectory(root);
                else if (!Directory.Exists(root)) return false;
                foreach (HostDevice host in hosts) host.SetRoot(root);
                HostRoot = root;
                HostMode = mode;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return false; }
        }

        internal bool TryOpenHostStream(string fullPath, int flags, out FileStream stream)
        {
            stream = null;
            return TryGetDevice(fullPath, out IFileDevice device, out string path) &&
                device is HostDevice host && host.TryOpenStream(path, flags, out stream);
        }

        internal bool TryGetHostInfo(string fullPath, out FileSystemInfo info)
        {
            info = null;
            if (!TryGetDevice(fullPath, out IFileDevice device, out string path) ||
                device is not HostDevice host || !host.TryResolvePath(path, out string full)) return false;
            try
            {
                FileInfo file = new(full);
                if ((file.Attributes & FileAttributes.Directory) != 0 && file.Attributes != (FileAttributes)(-1))
                    info = new DirectoryInfo(full);
                else if (file.Exists) info = file;
                return info != null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return false; }
        }
        public void Refresh()
        {
            Rom0.Refresh();
        }
        public void Reset()
        {
            // Keep host devices registered but remove game-provided IOPRP
            // overrides from rom0: lookups before the next BIOS boot.
            Rom0.Reset();
        }
        public void RegisterDevice(IFileDevice device)
        {
            if (device == null)
                return;

            devices[device.Prefix] = device;
        }

        public bool TryOpen(string fullPath, out ReadOnlySpan<byte> data)
        {
            data = default;
            return TryGetDevice(fullPath, out IFileDevice device, out string path) && device.TryOpen(path, out data);
        }

        private bool TryGetDevice(string fullPath, out IFileDevice device, out string path)
        {
            device = null;
            path = null;
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;

            int colon = fullPath.IndexOf(':');
            if (colon <= 0)
                return false;

            if (!devices.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(fullPath.AsSpan(0, colon), out device))
                return false;
            path = fullPath.Substring(colon + 1);
            return true;
        }

        public bool Exists(string fullPath)
        {
            if (TryGetDevice(fullPath, out IFileDevice device, out _) && device is HostDevice)
                return TryGetHostInfo(fullPath, out _);
            return TryOpen(fullPath, out _);
        }

        public byte[] ReadAllBytes(string fullPath)
        {
            if (!TryOpen(fullPath, out ReadOnlySpan<byte> data))
                return null;

            return data.ToArray();
        }
    }

    internal interface IFileDevice
    {
        string Prefix { get; }

        bool TryOpen(string path, out ReadOnlySpan<byte> data);
    }

    internal sealed class CdromHostDevice : IFileDevice
    {
        public string Prefix { get; }

        public CdromHostDevice(string prefix)
        {
            Prefix = prefix;
        }

        public bool TryOpen(string path, out ReadOnlySpan<byte> data)
        {
            data = default;

            string root = Cdvd.instance?.Drive;
            if (string.IsNullOrWhiteSpace(root))
                return false;

            root = NormalizeRoot(root);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return false;

            string clean = NormalizeDiscPath(path);
            if (string.IsNullOrWhiteSpace(clean))
                return false;

            string full = Path.GetFullPath(Path.Combine(root, clean));
            string rootFull = Path.GetFullPath(root);

            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                rootFull += Path.DirectorySeparatorChar;

            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!File.Exists(full))
            {
                string noVersion = StripIsoVersionSuffix(full);
                if (!ReferenceEquals(noVersion, full) && File.Exists(noVersion))
                    full = noVersion;
                else
                    return false;
            }

            long len = new FileInfo(full).Length;
            if (len > (8L * 1024L * 1024L))
                return false;

            data = File.ReadAllBytes(full);
            return true;
        }

        private static string NormalizeRoot(string root)
        {
            root = root.Trim();

            if (root.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                if (root.Length >= 6 && char.IsLetter(root[4]) && root[5] == ':')
                    return char.ToUpperInvariant(root[4]) + ":\\";

                return string.Empty;
            }

            if (root.Length == 1 && char.IsLetter(root[0]))
                return char.ToUpperInvariant(root[0]) + ":\\";

            if (root.Length == 2 && char.IsLetter(root[0]) && root[1] == ':')
                return char.ToUpperInvariant(root[0]) + ":\\";

            if (root.Length >= 2 && char.IsLetter(root[0]) && root[1] == ':')
                return Path.GetFullPath(root);

            return Path.GetFullPath(root);
        }

        private static string NormalizeDiscPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string clean = path.Trim();

            if (clean.StartsWith("cdrom0:", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(7);
            else if (clean.StartsWith("cdrom:", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(6);

            clean = clean.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            clean = clean.TrimStart(Path.DirectorySeparatorChar);

            return clean;
        }

        private static string StripIsoVersionSuffix(string path)
        {
            int semi = path.LastIndexOf(';');
            if (semi < 0)
                return path;

            if (semi == path.Length - 1)
                return path;

            for (int i = semi + 1; i < path.Length; i++)
            {
                if (!char.IsDigit(path[i]))
                    return path;
            }

            return path.Substring(0, semi);
        }
    }

}
