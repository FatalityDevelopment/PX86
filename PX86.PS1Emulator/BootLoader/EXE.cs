using System.Globalization;
using System.Text;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator
{
    public sealed class EXE
    {
        private readonly byte[] data;
        public string PathName { get; }
        public uint EntryPoint { get; }
        public uint GP { get; }
        public uint LoadAddress { get; }
        public uint LoadSize { get; }
        public uint BssAddress { get; }
        public uint BssSize { get; }
        public uint Stack { get; }
        public uint Events { get; }
        public uint Threads { get; }

        private EXE(string path, byte[] bytes, uint stack, uint events, uint threads)
        {
            data = bytes;
            PathName = path;
            EntryPoint = Read32(bytes, 0x10);
            GP = Read32(bytes, 0x14);
            LoadAddress = Read32(bytes, 0x18);
            LoadSize = Read32(bytes, 0x1C);
            BssAddress = Read32(bytes, 0x28);
            BssSize = Read32(bytes, 0x2C);
            Stack = stack;
            Events = events;
            Threads = threads;
        }

        // The PS1 uses BOOT, not the PS2 ISO helper's BOOT2 entry.
        // Read the same image mounted by the CDROM controller using the shared ISO reader.
        public static bool BootDisk(string image, out EXE? exe, out string error)
        {
            exe = null;
            error = string.Empty;
            try
            {
                using ISO iso = new ISO(image, allowCHD: true);
                string path = @"cdrom:\PSX.EXE;1";
                uint stack = 0x801FFF00, events = 0x10, threads = 4;
                if (iso.TryReadFile("SYSTEM.CNF;1", out byte[] cnf))
                {
                    foreach (string raw in Encoding.ASCII.GetString(cnf).Split('\r', '\n', '\0'))
                    {
                        int equals = raw.IndexOf('=');
                        if (equals <= 0)
                            continue;
                        string key = raw[..equals].Trim();
                        string value = raw[(equals + 1)..].Trim();
                        int end = value.IndexOfAny([' ', '\t', '#']);
                        if (end >= 0)
                            value = value[..end];
                        if (key.Equals("BOOT", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value.Length != 0)
                                path = value;
                            continue;
                        }
                        // Numeric SYSTEM.CNF values are hexadecimal, even without 0x.
                        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            value = value[2..];
                        int comment = value.IndexOf(';');
                        if (comment >= 0)
                            value = value[..comment];
                        if (key.Equals("STACK", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out stack))
                            { error = "Invalid STACK in SYSTEM.CNF."; return false; }
                        }
                        else if (key.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out events))
                            { error = "Invalid EVENT in SYSTEM.CNF."; return false; }
                        }
                        else if (key.Equals("TCB", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out threads))
                            { error = "Invalid TCB in SYSTEM.CNF."; return false; }
                        }
                    }
                }
                if (!iso.TryReadFile(path, out byte[] bytes))
                {
                    error = "Unable to read PS1 boot executable: " + path;
                    return false;
                }
                return ReadBytes(path, bytes, stack, events, threads, out exe, out error);
            }
            catch (InvalidDataException e) { error = e.Message; return false; }
            catch (IOException e) { error = e.Message; return false; }
            catch (UnauthorizedAccessException e) { error = e.Message; return false; }
            catch (ArgumentException e) { error = e.Message; return false; }
            catch (NotSupportedException e) { error = e.Message; return false; }
        }

        public static bool BootEXE(string path, out EXE? exe, out string error)
        {
            exe = null;
            error = string.Empty;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 0x800)
                {
                    error = "Invalid PS-X EXE: " + path;
                    return false;
                }
                uint stackBase = Read32(bytes, 0x30);
                uint stackOffset = Read32(bytes, 0x34);
                ulong stack = stackBase == 0 ? 0x801FFF00u : (ulong)stackBase + stackOffset;
                if (stack > uint.MaxValue)
                {
                    error = "Invalid PS-X EXE stack: " + path;
                    return false;
                }
                return ReadBytes(path, bytes, (uint)stack, 0x10, 4, out exe, out error);
            }
            catch (IOException e) { error = e.Message; return false; }
            catch (UnauthorizedAccessException e) { error = e.Message; return false; }
            catch (ArgumentException e) { error = e.Message; return false; }
            catch (NotSupportedException e) { error = e.Message; return false; }
        }

        public static bool ReadBytes(string path, byte[] bytes, uint stack, uint events, uint threads,
                                     out EXE? exe, out string error)
        {
            exe = null;
            error = "Invalid PS-X EXE: " + path;
            if (bytes.Length < 0x800 || Encoding.ASCII.GetString(bytes, 0, 8) != "PS-X EXE")
                return false;
            EXE candidate = new EXE(path, bytes, stack, events, threads);
            if (candidate.LoadSize == 0 || (ulong)candidate.LoadSize + 0x800 > (ulong)bytes.Length ||
                !RAMRange(candidate.LoadAddress, candidate.LoadSize) ||
                !RAMRange(candidate.EntryPoint, 4) ||
                (candidate.BssSize != 0 && !RAMRange(candidate.BssAddress, candidate.BssSize)))
                return false;
            uint entry = candidate.EntryPoint & 0x1FFFFFFF;
            uint start = candidate.LoadAddress & 0x1FFFFFFF;
            if (entry < start || (ulong)entry + 4 > (ulong)start + candidate.LoadSize)
                return false;
            uint sp = stack & 0x1FFFFFFF;
            if ((stack & 3) != 0 || !RAMSegment(stack) || sp < 0x10000 || sp > RAM.SIZE_RAM ||
                events == 0 || threads == 0 || events > int.MaxValue || threads > int.MaxValue)
            {
                error = "Invalid PS1 boot stack or kernel configuration: " + path;
                return false;
            }
            exe = candidate;
            error = string.Empty;
            return true;
        }

        public unsafe void Load(byte* ram)
        {
            data.AsSpan(0x800, (int)LoadSize).CopyTo(new Span<byte>(ram + (LoadAddress & 0x1FFFFFFF), (int)LoadSize));
            if (BssSize != 0)
                new Span<byte>(ram + (BssAddress & 0x1FFFFFFC), (int)(BssSize & ~3u)).Clear();
        }

        // Whether RAM holds this program: its first instructions (start-up code, which nothing
        // changes) are at the entry point.
        internal unsafe bool LoadedIn(byte* ram)
        {
            uint entry = EntryPoint & 0x1FFFFFFF, start = LoadAddress & 0x1FFFFFFF;
            int length = (int)Math.Min(128u, start + LoadSize - entry);
            return data.AsSpan((int)(0x800 + entry - start), length).SequenceEqual(new ReadOnlySpan<byte>(ram + entry, length));
        }

        private static bool RAMSegment(uint address)
        {
            uint segment = address & 0xE0000000;
            return segment == 0 || segment == 0x80000000 || segment == 0xA0000000;
        }

        private static bool RAMRange(uint address, uint size)
        {
            uint physical = address & 0x1FFFFFFF;
            return RAMSegment(address) && ((address | size) & 3) == 0 &&
                   physical >= 0x10000 && (ulong)physical + size <= RAM.SIZE_RAM;
        }

        private static uint Read32(byte[] bytes, int offset) =>
            (uint)bytes[offset] | ((uint)bytes[offset + 1] << 8) |
            ((uint)bytes[offset + 2] << 16) | ((uint)bytes[offset + 3] << 24);
    }
}
