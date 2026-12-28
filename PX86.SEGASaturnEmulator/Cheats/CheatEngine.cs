using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator
{
    // Applies the game's patches. The run loop calls it once every vblank.
    // The command table is the PS2 engine's (CheatersLounge CheatsEngine v1.3r03b). Each code line is
    // an address word and a data word; the top digit of the address word is the command.
    // 4, 7, C, D and E are CodeBreaker's, which published codes use (D guards the rest of the cheat).
    public static unsafe class CheatEngine
    {
        private struct CheatEntry
        {
            public string Name;
            public PatchFile.OnceRun? Once;
            public uint[] Address;
            public uint[] Data;
        }

        // Replaced as a whole, never changed in place: the run loop may be reading it.
        private static CheatEntry[] cheatEntries = [];

        // The entries turned on for this game. A cheat with a line that is not a code is left out.
        public static void Load(List<PatchFile.Entry> patches)
        {
            List<CheatEntry> loaded = new(patches.Count);
            foreach (PatchFile.Entry patch in patches)
            {
                string[] lines = patch.Code.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                CheatEntry cheat = new() { Name = patch.Name, Once = patch.Once, Address = new uint[lines.Length], Data = new uint[lines.Length] };
                int bad = -1;
                for (int i = 0; i < lines.Length && bad < 0; i++)
                {
                    string[] words = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (words.Length != 2 || words[0].Length != 8 || words[1].Length != 8 ||
                        !uint.TryParse(words[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out cheat.Address[i]) ||
                        !uint.TryParse(words[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out cheat.Data[i]))
                        bad = i;
                }
                if (bad >= 0)
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"[CHEATS] '{patch.Name}' is not applied: line {bad + 1} is not a code: {lines[bad]}");
                else if (lines.Length != 0)
                    loaded.Add(cheat);
            }
            cheatEntries = loaded.ToArray();
            if (loaded.Count != 0)
                ConsoleOutput.PrintLine(ConsoleColor.Green, $"[CHEATS] {loaded.Count} applied.");
        }

        public static void ExecEngine()
        {
            CheatEntry[] cheats = cheatEntries;
            if (cheats.Length == 0) return;

            byte* m;
            byte* sound = RAM.SCSP_RAM;

            // Two memories: low work RAM at 002xxxxx, high work RAM at 06xxxxxx. Any other address ends the cheat.
            // A value already in place is not written again.
            for (int i = 0; i < cheats.Length; i++)
            {
                ref CheatEntry cheat = ref cheats[i];
                if (cheat.Once != null)
                {
                    if (cheat.Once.Done) continue;
                    cheat.Once.Done = true;
                }
                uint[] address = cheat.Address;
                uint[] data = cheat.Data;

                // An all-zero address word ends a cheat, as does a failed C or D test.
                for (int i2 = 0; i2 < address.Length && address[i2] != 0; i2++)
                {
                    uint a = address[i2] & 0x0FFFFFFF;
                    uint d = data[i2];

                    switch (address[i2] >> 28)
                    {
                        case 0x0: // 0aaaaaaa 000000dd: 8-bit write
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                            if (m == null) goto NextCheat;
                            if (*m != (byte)d)
                                *m = (byte)d;
                            break;

                        case 0x1: // 1aaaaaaa 0000dddd: 16-bit write
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                            if (m == null) goto NextCheat;
                            if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) != (ushort)d)
                                *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)d);
                            break;

                        case 0x2: // 2aaaaaaa dddddddd: 32-bit write
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                            if (m == null) goto NextCheat;
                            if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != d)
                                *(uint*)m = BinaryPrimitives.ReverseEndianness(d);
                            break;

                        case 0x3: // 30t0nnnn aaaaaaaa: add n to memory (t = 0, 2, 4) or subtract it (t = 1, 3, 5)
                        {
                            uint type = (a >> 16) & 0xFF;
                            uint n = (ushort)a;
                            a = d & 0x0FFFFFFF;
                            switch (type)
                            {
                                case 0x00:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                    if (m == null) goto NextCheat;
                                    *m = (byte)(*m + n);
                                    break;
                                case 0x10:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                    if (m == null) goto NextCheat;
                                    *m = (byte)(*m - n);
                                    break;
                                case 0x20:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                    if (m == null) goto NextCheat;
                                    *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)(BinaryPrimitives.ReverseEndianness(*(ushort*)m) + n));
                                    break;
                                case 0x30:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                    if (m == null) goto NextCheat;
                                    *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)(BinaryPrimitives.ReverseEndianness(*(ushort*)m) - n));
                                    break;
                                case 0x40: // 30400000 aaaaaaaa, nnnnnnnn 00000000
                                    if (++i2 >= address.Length) goto NextCheat;
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                    if (m == null) goto NextCheat;
                                    *(uint*)m = BinaryPrimitives.ReverseEndianness(BinaryPrimitives.ReverseEndianness(*(uint*)m) + address[i2]);
                                    break;
                                case 0x50: // 30500000 aaaaaaaa, nnnnnnnn 00000000
                                    if (++i2 >= address.Length) goto NextCheat;
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                    if (m == null) goto NextCheat;
                                    *(uint*)m = BinaryPrimitives.ReverseEndianness(BinaryPrimitives.ReverseEndianness(*(uint*)m) - address[i2]);
                                    break;
                                default: goto NextCheat;
                            }
                            break;
                        }

                        case 0x4: // 4aaaaaaa nnnnssss, dddddddd iiiiiiii: n 32-bit writes, s words from one to the next
                        {
                            if (++i2 >= address.Length) goto NextCheat;
                            uint value = address[i2];
                            for (uint count = d >> 16; count != 0; count--)
                            {
                                m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                if (m == null) goto NextCheat;
                                if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != value)
                                    *(uint*)m = BinaryPrimitives.ReverseEndianness(value);
                                value += data[i2];
                                a += (uint)((short)d * 4);
                            }
                            break;
                        }

                        case 0x5: // 5sssssss nnnnnnnn, dddddddd 00000000: copy n bytes from s to d
                        {
                            if (++i2 >= address.Length || d > 0x04000000) goto NextCheat;
                            uint source = a, target = address[i2] & 0x0FFFFFFF;
                            // Byte by byte upwards: a target that overlaps the source repeats it.
                            for (; d != 0; d--)
                            {
                                a = source++;
                                m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                if (m == null) goto NextCheat;
                                byte value = *m;
                                a = target++;
                                m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                if (m == null) goto NextCheat;
                                if (*m != value)
                                    *m = value;
                            }
                            break;
                        }

                        case 0x6: // 6aaaaaaa nnnnnnnn, then n pointer steps and a write (below), padded to a full line; or CodeBreaker's form
                        {
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                            if (m == null) goto NextCheat;
                            uint pointer = BinaryPrimitives.ReverseEndianness(*(uint*)m);
                            if (i2 + 1 < address.Length && address[i2 + 1] >> 24 == 0)
                            {
                                // CodeBreaker's form: 6aaaaaaa dddddddd, 000tnnnn oooooooo: d written n pointers deep (t: 0 = 8-bit, 1 = 16-bit,
                                // 2 = 32-bit), o the byte offsets, those after the first two to a line.
                                uint size = address[i2 + 1] >> 16, levels = Math.Max((ushort)address[i2 + 1], (ushort)1);
                                int at = i2 * 2 + 3;
                                i2 += 1 + (int)(levels >> 1);
                                if (size > 2 || i2 >= address.Length) goto NextCheat;
                                for (; pointer != 0; at++)
                                {
                                    a = (pointer + ((at & 1) == 0 ? address[at >> 1] : data[at >> 1])) & 0x0FFFFFFF;
                                    if (--levels == 0) break;
                                    pointer = 0;
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                    if (m == null) break;
                                    pointer = BinaryPrimitives.ReverseEndianness(*(uint*)m);
                                }
                                if (pointer == 0) break;
                                switch (size)
                                {
                                    case 0:
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                        if (m == null) break;
                                        if (*m != (byte)d)
                                            *m = (byte)d;
                                        break;

                                    case 1:
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                        if (m == null) break;
                                        if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) != (ushort)d)
                                            *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)d);
                                        break;

                                    case 2:
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                        if (m == null) break;
                                        if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != d)
                                            *(uint*)m = BinaryPrimitives.ReverseEndianness(d);
                                        break;
                                }
                                break;
                            }

                            int word = (i2 + 1) * 2; // Commands are single words here, not lines.
                            for (uint left = d; left != uint.MaxValue; left--, word++)
                            {
                                if (word + 1 >= address.Length * 2) goto NextCheat;
                                uint command = (word & 1) == 0 ? address[word >> 1] : data[word >> 1];
                                uint value = (word & 1) == 0 ? data[word >> 1] : address[(word + 1) >> 1];

                                // A pointer the game has not set yet, or one outside RAM, is followed no further.
                                switch (command >> 24)
                                {
                                    case 0x06: // 0600oooo: next pointer, o words on
                                        if (pointer == 0) break;
                                        a = (pointer + (uint)((short)command * 4)) & 0x0FFFFFFF;
                                        pointer = 0;
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                        if (m == null) break;
                                        pointer = BinaryPrimitives.ReverseEndianness(*(uint*)m);
                                        break;

                                    case 0x01: // 0100oooo 000000dd: 8-bit write, o bytes on
                                        if (pointer == 0) break;
                                        pointer += (uint)(short)command;
                                        a = pointer & 0x0FFFFFFF;
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                        if (m == null) break;
                                        if (*m != (byte)value)
                                            *m = (byte)value;
                                        break;

                                    case 0x02: // 0200oooo 0000dddd: 16-bit write, o halfwords on
                                        if (pointer == 0) break;
                                        pointer += (uint)((short)command * 2);
                                        a = pointer & 0x0FFFFFFF;
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                        if (m == null) break;
                                        if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) != (ushort)value)
                                            *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)value);
                                        break;

                                    case 0x03: // 0300oooo dddddddd: 32-bit write, o words on
                                        if (pointer == 0) break;
                                        pointer += (uint)((short)command * 4);
                                        a = pointer & 0x0FFFFFFF;
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                        if (m == null) break;
                                        if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != value)
                                            *(uint*)m = BinaryPrimitives.ReverseEndianness(value);
                                        break;

                                    default: goto NextCheat;
                                }
                            }
                            i2 = word / 2; // The line with the last command's value.
                            break;
                        }

                        case 0x7: // 7aaaaaaa 00t0dddd: OR (t = 0, 1), AND (t = 2, 3) or XOR (t = 4, 5) d into memory, 8-bit when t is even, else 16-bit
                        {
                            uint n;
                            switch ((d >> 20) & 0xF)
                            {
                                case 0:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(*m | (byte)d);
                                    if (*m == n) break;
                                    *m = (byte)n;
                                    break;

                                case 1:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(BinaryPrimitives.ReverseEndianness(*(ushort*)m) | (ushort)d);
                                    if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) == n) break;
                                    *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)n);
                                    break;

                                case 2:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(*m & (byte)d);
                                    if (*m == n) break;
                                    *m = (byte)n;
                                    break;

                                case 3:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(BinaryPrimitives.ReverseEndianness(*(ushort*)m) & (ushort)d);
                                    if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) == n) break;
                                    *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)n);
                                    break;

                                case 4:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(*m ^ (byte)d);
                                    if (*m == n) break;
                                    *m = (byte)n;
                                    break;

                                case 5:
                                    m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                    if (m == null) goto NextCheat;
                                    n = (uint)(BinaryPrimitives.ReverseEndianness(*(ushort*)m) ^ (ushort)d);
                                    if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) == n) break;
                                    *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)n);
                                    break;

                                default: goto NextCheat;
                            }
                            break;
                        }

                        case 0x8: // 8aaaaaaa ffffffff, rrrrrrrr 00t0nnnn: replace f by r in n values (t: 0 = 8-bit, 1 = 16-bit, 2 = 32-bit)
                        {
                            if (++i2 >= address.Length) goto NextCheat;
                            uint value = address[i2];
                            uint count = (ushort)data[i2];
                            switch ((data[i2] >> 16) & 0xFF)
                            {
                                case 0x00:
                                    for (; count != 0; count--, a += 1)
                                    {
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                        if (m == null) goto NextCheat;
                                        if (*m != (byte)d) continue;
                                        *m = (byte)value;
                                    }
                                    break;

                                case 0x10:
                                    for (; count != 0; count--, a += 2)
                                    {
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                        if (m == null) goto NextCheat;
                                        if (BinaryPrimitives.ReverseEndianness(*(ushort*)m) != (ushort)d) continue;
                                        *(ushort*)m = BinaryPrimitives.ReverseEndianness((ushort)value);
                                    }
                                    break;

                                case 0x20:
                                    for (; count != 0; count--, a += 4)
                                    {
                                        m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                                        if (m == null) goto NextCheat;
                                        if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != d) continue;
                                        *(uint*)m = BinaryPrimitives.ReverseEndianness(value);
                                    }
                                    break;

                                default: goto NextCheat;
                            }
                            break;
                        }

                        case 0x9: // Calls a routine on the console's CPU: needs an engine that CPU itself runs.
                        case 0xA: // A and B have no function.
                        case 0xB:
                            break;

                        case 0xC: // Caaaaaaa dddddddd: the rest of the cheat only while the 32-bit value is equal
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFC) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFC) : null;
                            if (m == null) goto NextCheat;
                            if (BinaryPrimitives.ReverseEndianness(*(uint*)m) != d) goto NextCheat;
                            break;

                        case 0xD: // Daaaaaaa 00t0dddd: the rest of the cheat only while the 16-bit value compares to d as t says
                        {
                            // t: 0 equal, 1 not equal, 2 less, 3 greater, 4 none of d's bits set, 5 all, 6 not all, 7 any.
                            m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                            if (m == null) goto NextCheat;
                            uint value = BinaryPrimitives.ReverseEndianness(*(ushort*)m), n = (ushort)d, type = (d >> 20) & 0xF;
                            if (type > 7) goto NextCheat;
                            bool holds = type switch
                            {
                                0 => value == n,
                                1 => value != n,
                                2 => value < n,
                                3 => value > n,
                                4 => (value & n) == 0,
                                5 => (value & n) == n,
                                6 => (value & n) != n,
                                _ => (value & n) != 0
                            };
                            if (!holds) goto NextCheat;
                            break;
                        }

                        case 0xE: // E0nndddd taaaaaaa: the next n lines only while the 16-bit value compares to d as t (above) says; E1nn00dd: 8-bit
                        {
                            uint value, n, type = d >> 28;
                            if (type > 7) goto NextCheat;
                            a = d & 0x0FFFFFFF;
                            if ((address[i2] & 0x01000000) != 0)
                            {
                                m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFF) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFF) : null;
                                if (m == null) goto NextCheat;
                                value = *m;
                                n = (byte)address[i2];
                            }
                            else
                            {
                                m = (a & 0x06000000) == 0x06000000 ? RAM.HIGH_RAM + (a & 0xFFFFE) : (a & 0x07F00000) == 0x00200000 ? RAM.LOW_RAM + (a & 0xFFFFE) : null;
                                if (m == null) goto NextCheat;
                                value = BinaryPrimitives.ReverseEndianness(*(ushort*)m);
                                n = (ushort)address[i2];
                            }
                            bool holds = type switch
                            {
                                0 => value == n,
                                1 => value != n,
                                2 => value < n,
                                3 => value > n,
                                4 => (value & n) == 0,
                                5 => (value & n) == n,
                                6 => (value & n) != n,
                                _ => (value & n) != 0
                            };
                            if (!holds) i2 += (int)((address[i2] >> 16) & 0xFF);
                            break;
                        }

                        case 0xF: // F0, F1, F2: 8, 16 and 32-bit writes to sound memory, the 68000's
                            switch (address[i2] >> 24)
                            {
                                case 0xF0:
                                    a &= 0x7FFFF;
                                    if (sound[a] != (byte)d)
                                        sound[a] = (byte)d;
                                    break;

                                case 0xF1:
                                    a &= 0x7FFFE;
                                    if (BinaryPrimitives.ReverseEndianness(*(ushort*)(sound + a)) != (ushort)d)
                                        *(ushort*)(sound + a) = BinaryPrimitives.ReverseEndianness((ushort)d);
                                    break;

                                case 0xF2:
                                    a &= 0x7FFFE;
                                    if (a > 0x7FFFC) goto NextCheat;
                                    if (BinaryPrimitives.ReverseEndianness(*(uint*)(sound + a)) != d)
                                        *(uint*)(sound + a) = BinaryPrimitives.ReverseEndianness(d);
                                    break;

                                default: goto NextCheat;
                            }
                            break;
                    }
                }

            NextCheat:;
            }
        }
    }
}
