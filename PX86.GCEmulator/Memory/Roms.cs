using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PX86.GCEmulator.Memory
{
    // The console's ROMs as the machine reads them: the IPL (descrambled), the DSP's instructions and
    // its coefficients. A launch reads them; a save state holds them, and continues on its own.
    internal sealed unsafe class Roms
    {
        internal readonly uint[] IPL = new uint[RAM.SIZE_IPL / 4];
        internal readonly ushort[] IROM = new ushort[RAM.SIZE_DSP_IROM / 2], DROM = new ushort[RAM.SIZE_DSP_DROM / 2];
        internal bool HasIPL;
        // Of the IPL dump as stored (scrambled): older save states identify it so.
        private byte[] iplHash = [];

        // The last ones read, and which files they are: a launch waits for descrambling the IPL
        // otherwise. Nobody writes into them.
        private static Roms? read;
        private static string readFrom = "";

        // The settings' files, with replacements for those that are not set, or replacements only.
        internal static Roms Read(bool files)
        {
            string from = files + Identity("ipl_file") + Identity("dsp_rom_file") + Identity("dsp_coef_file");
            if (read != null && readFrom == from) return read;
            byte[] ipl = File("ipl_file"), irom = File("dsp_rom_file"), drom = File("dsp_coef_file");
            if ((ipl.Length != 0 && ipl.Length != RAM.SIZE_IPL) ||
                (irom.Length != 0 && irom.Length != RAM.SIZE_DSP_IROM) ||
                (drom.Length != 0 && drom.Length != RAM.SIZE_DSP_DROM))
                throw new InvalidDataException("Expected a 2 MiB IPL, 8 KiB DSP instruction ROM and 4 KiB DSP coefficient ROM.");
            Roms roms = new() { HasIPL = ipl.Length != 0 };
            HLE.NoBios.DspROM.Load(roms.IROM, roms.DROM);
            for (int i = 0; i < irom.Length / 2; i++)
                roms.IROM[i] = BinaryPrimitives.ReadUInt16BigEndian(irom.AsSpan(i * 2));
            for (int i = 0; i < drom.Length / 2; i++)
                roms.DROM[i] = BinaryPrimitives.ReadUInt16BigEndian(drom.AsSpan(i * 2));
            Words();
            roms.iplHash = SHA256.HashData(MemoryMarshal.AsBytes(roms.IPL.AsSpan()));
            if (roms.HasIPL)
            {
                // IPL dumps are stored scrambled from 0x100; the console
                // reads the ROM through its descrambler (BS1 executes it,
                // EXI copies BS2 and the fonts' region from it).
                DescrambleIPL(ipl.AsSpan(0x100, 0x1AFF00));
                Words();
            }
            else
                fixed (uint* image = roms.IPL) HLE.NoBios.Font.Load(image);
            (read, readFrom) = (roms, from);
            return roms;

            string? FilePath(string setting)
            {
                string? path = files ? Settings.GetString(setting, "GameCube") : null;
                return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, AppContext.BaseDirectory);
            }

            string Identity(string setting)
            {
                if (FilePath(setting) is not string path) return "|";
                FileInfo file = new(path);
                return $"|{path}|{(file.Exists ? file.Length : -1)}|{file.LastWriteTimeUtc.Ticks}";
            }

            byte[] File(string setting) => FilePath(setting) is string path ? System.IO.File.ReadAllBytes(path) : [];

            void Words()
            {
                for (int i = 0; i < ipl.Length / 4; i++)
                    roms.IPL[i] = BinaryPrimitives.ReadUInt32BigEndian(ipl.AsSpan(i * 4));
            }
        }

        // The Gekko's code from the ROM is dropped by its reset or state load, which follows.
        internal void Use(DSP.DSP dsp)
        {
            IPL.CopyTo(new Span<uint>(RAM.IPL, IPL.Length));
            IROM.CopyTo(RAM.DSP_IROM, 0);
            DROM.CopyTo(RAM.DSP_DROM, 0);
            HWController.EXI.IPLLoaded = HasIPL;
            DSP.JITx86_DSP.InvalidateInstructionWrite(dsp, 1, 0, RAM.DSP_IROM.Length);
        }

        internal static byte[] DumpIPL() => new ReadOnlySpan<byte>(RAM.IPL, (int)RAM.SIZE_IPL).ToArray();
        internal static byte[] DumpDSP() => [.. MemoryMarshal.AsBytes(RAM.DSP_IROM.AsSpan()), .. MemoryMarshal.AsBytes(RAM.DSP_DROM.AsSpan())];

        internal static Roms FromState(byte[] ipl, byte[] dsp, bool hasIPL)
        {
            Roms roms = new() { HasIPL = hasIPL };
            ipl.CopyTo(MemoryMarshal.AsBytes(roms.IPL.AsSpan()));
            dsp.AsSpan(0, (int)RAM.SIZE_DSP_IROM).CopyTo(MemoryMarshal.AsBytes(roms.IROM.AsSpan()));
            dsp.AsSpan((int)RAM.SIZE_DSP_IROM).CopyTo(MemoryMarshal.AsBytes(roms.DROM.AsSpan()));
            return roms;
        }

        // The ROMs of a state that holds only their hashes: replacements or the settings' files, each by itself.
        internal static Roms? Find(ReadOnlySpan<byte> iplHash, ReadOnlySpan<byte> dspHash)
        {
            Roms replacements = Read(false);
            Roms? files = null;
            try { files = Read(true); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
            Roms found = new();
            bool ipl = false, irom = false, drom = false;
            foreach (Roms? set in (ReadOnlySpan<Roms?>)[files, replacements])
            {
                if (set == null) continue;
                if (!ipl && iplHash.SequenceEqual(set.iplHash))
                {
                    ipl = true;
                    set.IPL.CopyTo(found.IPL, 0);
                    found.HasIPL = set.HasIPL;
                }
                if (!irom && dspHash[..32].SequenceEqual(SHA256.HashData(MemoryMarshal.AsBytes(set.IROM.AsSpan()))))
                {
                    irom = true;
                    set.IROM.CopyTo(found.IROM, 0);
                }
                if (!drom && dspHash[32..].SequenceEqual(SHA256.HashData(MemoryMarshal.AsBytes(set.DROM.AsSpan()))))
                {
                    drom = true;
                    set.DROM.CopyTo(found.DROM, 0);
                }
            }
            return ipl && irom && drom ? found : null;
        }

        // The GameCube IPL ROM descrambler: an XOR keystream from three LFSRs.
        private static void DescrambleIPL(Span<byte> data)
        {
            byte accumulator = 0;
            int bits = 0;
            ushort t = 0x2953, u = 0xD9C2, v = 0x3FF1;
            int x = 1;
            for (int index = 0; index < data.Length;)
            {
                int t0 = t & 1, t1 = (t >> 1) & 1;
                int u0 = u & 1, u1 = (u >> 1) & 1;
                int v0 = v & 1;
                x ^= t1 ^ v0;
                x ^= u0 | u1;
                x ^= (t0 ^ u1 ^ v0) & (t0 ^ u0);
                if (t0 == u0)
                {
                    v >>= 1;
                    if (v0 != 0) v ^= 0xB3D0;
                }
                if (t0 == 0)
                {
                    u >>= 1;
                    if (u0 != 0) u ^= 0xFB10;
                }
                t >>= 1;
                if (t0 != 0) t ^= 0xA740;
                accumulator = (byte)(accumulator * 2 + x);
                if (++bits == 8)
                {
                    data[index++] ^= accumulator;
                    bits = 0;
                }
            }
        }
    }
}
