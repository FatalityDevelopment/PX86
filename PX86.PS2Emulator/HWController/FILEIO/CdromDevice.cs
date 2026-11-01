using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class CdromDevice : IFileDevice
    {
        private readonly Dictionary<string, byte[]> cache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public string Prefix { get; }

        public CdromDevice(string prefix)
        {
            Prefix = prefix;
        }

        public bool TryOpen(string path, out ReadOnlySpan<byte> data)
        {
            data = default;

            if (string.IsNullOrWhiteSpace(path) || Cdvd.instance == null)
                return false;

            string key = NormalizeCacheKey(path);
            if (cache.TryGetValue(key, out byte[] cached))
            {
                data = cached;
                return true;
            }

            if (!Cdvd.instance.TryReadIsoFile(path, out byte[] bytes) || bytes == null)
                return false;

            cache[key] = bytes;
            data = bytes;
            return true;
        }

        private static string NormalizeCacheKey(string path)
        {
            path = path.Trim().Replace('\\', '/');

            while (path.StartsWith("/"))
                path = path.Substring(1);

            return path.ToUpperInvariant();
        }
    }
}
