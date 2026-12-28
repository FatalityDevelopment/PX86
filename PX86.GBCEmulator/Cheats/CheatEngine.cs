using System;
using System.Collections.Generic;
using System.Globalization;
using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator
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

            Bus bus = Debugger.Debugger.cpu!.bus;

            // Cartridge, work and high RAM as the bus has them banked now. Any other address ends the cheat.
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
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                            if (bus.Read((ushort)a) != (byte)d)
                                bus.Write((ushort)a, (byte)d);
                            break;

                        case 0x1: // 1aaaaaaa 0000dddd: 16-bit write
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                            if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) != (ushort)d)
                            {
                                bus.Write((ushort)a, (byte)(ushort)d);
                                bus.Write((ushort)(a + 1), (byte)((ushort)d >> 8));
                            }
                            break;

                        case 0x2: // 2aaaaaaa dddddddd: 32-bit write
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                            if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != d)
                            {
                                bus.Write((ushort)a, (byte)d);
                                bus.Write((ushort)(a + 1), (byte)(d >> 8));
                                bus.Write((ushort)(a + 2), (byte)(d >> 16));
                                bus.Write((ushort)(a + 3), (byte)(d >> 24));
                            }
                            break;

                        case 0x3: // 30t0nnnn aaaaaaaa: add n to memory (t = 0, 2, 4) or subtract it (t = 1, 3, 5)
                        {
                            uint type = (a >> 16) & 0xFF;
                            uint n = (ushort)a;
                            a = d;
                            switch (type)
                            {
                                case 0x00:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                    bus.Write((ushort)a, (byte)(bus.Read((ushort)a) + n));
                                    break;
                                case 0x10:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                    bus.Write((ushort)a, (byte)(bus.Read((ushort)a) - n));
                                    break;
                                case 0x20:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                    n = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) + n;
                                    bus.Write((ushort)a, (byte)n);
                                    bus.Write((ushort)(a + 1), (byte)(n >> 8));
                                    break;
                                case 0x30:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                    n = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) - n;
                                    bus.Write((ushort)a, (byte)n);
                                    bus.Write((ushort)(a + 1), (byte)(n >> 8));
                                    break;
                                case 0x40: // 30400000 aaaaaaaa, nnnnnnnn 00000000
                                    if (++i2 >= address.Length) goto NextCheat;
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                                    n = (uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) + address[i2];
                                    bus.Write((ushort)a, (byte)n);
                                    bus.Write((ushort)(a + 1), (byte)(n >> 8));
                                    bus.Write((ushort)(a + 2), (byte)(n >> 16));
                                    bus.Write((ushort)(a + 3), (byte)(n >> 24));
                                    break;
                                case 0x50: // 30500000 aaaaaaaa, nnnnnnnn 00000000
                                    if (++i2 >= address.Length) goto NextCheat;
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                                    n = (uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) - address[i2];
                                    bus.Write((ushort)a, (byte)n);
                                    bus.Write((ushort)(a + 1), (byte)(n >> 8));
                                    bus.Write((ushort)(a + 2), (byte)(n >> 16));
                                    bus.Write((ushort)(a + 3), (byte)(n >> 24));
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
                                a &= 0xFFFF;
                                if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                                if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != value)
                                {
                                    bus.Write((ushort)a, (byte)value);
                                    bus.Write((ushort)(a + 1), (byte)(value >> 8));
                                    bus.Write((ushort)(a + 2), (byte)(value >> 16));
                                    bus.Write((ushort)(a + 3), (byte)(value >> 24));
                                }
                                value += data[i2];
                                a += (uint)((short)d * 4);
                            }
                            break;
                        }

                        case 0x5: // 5sssssss nnnnnnnn, dddddddd 00000000: copy n bytes from s to d
                        {
                            if (++i2 >= address.Length || d > 0x04000000) goto NextCheat;
                            uint source = a, target = address[i2];
                            // Byte by byte upwards: a target that overlaps the source repeats it.
                            for (; d != 0; d--)
                            {
                                a = source++;
                                a &= 0xFFFF;
                                if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                byte value = bus.Read((ushort)a);
                                a = target++;
                                a &= 0xFFFF;
                                if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                if (bus.Read((ushort)a) != value)
                                    bus.Write((ushort)a, value);
                            }
                            break;
                        }

                        case 0x6: // 6aaaaaaa nnnnnnnn, then n pointer steps and a write (below), padded to a full line; or CodeBreaker's form
                        {
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                            // Pointers are 16-bit.
                            uint pointer = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8);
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
                                    a = pointer + ((at & 1) == 0 ? address[at >> 1] : data[at >> 1]);
                                    if (--levels == 0) break;
                                    pointer = 0;
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) break;
                                    pointer = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8);
                                }
                                if (pointer == 0) break;
                                switch (size)
                                {
                                    case 0:
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) break;
                                        if (bus.Read((ushort)a) != (byte)d)
                                            bus.Write((ushort)a, (byte)d);
                                        break;

                                    case 1:
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) break;
                                        if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) != (ushort)d)
                                        {
                                            bus.Write((ushort)a, (byte)(ushort)d);
                                            bus.Write((ushort)(a + 1), (byte)((ushort)d >> 8));
                                        }
                                        break;

                                    case 2:
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) break;
                                        if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != d)
                                        {
                                            bus.Write((ushort)a, (byte)d);
                                            bus.Write((ushort)(a + 1), (byte)(d >> 8));
                                            bus.Write((ushort)(a + 2), (byte)(d >> 16));
                                            bus.Write((ushort)(a + 3), (byte)(d >> 24));
                                        }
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
                                        a = (pointer + (uint)((short)command * 4));
                                        pointer = 0;
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) break;
                                        pointer = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8);
                                        break;

                                    case 0x01: // 0100oooo 000000dd: 8-bit write, o bytes on
                                        if (pointer == 0) break;
                                        pointer += (uint)(short)command;
                                        a = pointer;
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) break;
                                        if (bus.Read((ushort)a) != (byte)value)
                                            bus.Write((ushort)a, (byte)value);
                                        break;

                                    case 0x02: // 0200oooo 0000dddd: 16-bit write, o halfwords on
                                        if (pointer == 0) break;
                                        pointer += (uint)((short)command * 2);
                                        a = pointer;
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) break;
                                        if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) != (ushort)value)
                                        {
                                            bus.Write((ushort)a, (byte)(ushort)value);
                                            bus.Write((ushort)(a + 1), (byte)((ushort)value >> 8));
                                        }
                                        break;

                                    case 0x03: // 0300oooo dddddddd: 32-bit write, o words on
                                        if (pointer == 0) break;
                                        pointer += (uint)((short)command * 4);
                                        a = pointer;
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) break;
                                        if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != value)
                                        {
                                            bus.Write((ushort)a, (byte)value);
                                            bus.Write((ushort)(a + 1), (byte)(value >> 8));
                                            bus.Write((ushort)(a + 2), (byte)(value >> 16));
                                            bus.Write((ushort)(a + 3), (byte)(value >> 24));
                                        }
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
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                    n = (uint)(bus.Read((ushort)a) | (byte)d);
                                    if (bus.Read((ushort)a) == n) break;
                                    bus.Write((ushort)a, (byte)n);
                                    break;

                                case 1:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                    n = (uint)((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) | (ushort)d);
                                    if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) == n) break;
                                    bus.Write((ushort)a, (byte)(ushort)n);
                                    bus.Write((ushort)(a + 1), (byte)((ushort)n >> 8));
                                    break;

                                case 2:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                    n = (uint)(bus.Read((ushort)a) & (byte)d);
                                    if (bus.Read((ushort)a) == n) break;
                                    bus.Write((ushort)a, (byte)n);
                                    break;

                                case 3:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                    n = (uint)((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) & (ushort)d);
                                    if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) == n) break;
                                    bus.Write((ushort)a, (byte)(ushort)n);
                                    bus.Write((ushort)(a + 1), (byte)((ushort)n >> 8));
                                    break;

                                case 4:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                    n = (uint)(bus.Read((ushort)a) ^ (byte)d);
                                    if (bus.Read((ushort)a) == n) break;
                                    bus.Write((ushort)a, (byte)n);
                                    break;

                                case 5:
                                    a &= 0xFFFF;
                                    if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                    n = (uint)((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) ^ (ushort)d);
                                    if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) == n) break;
                                    bus.Write((ushort)a, (byte)(ushort)n);
                                    bus.Write((ushort)(a + 1), (byte)((ushort)n >> 8));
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
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                        if (bus.Read((ushort)a) != (byte)d) continue;
                                        bus.Write((ushort)a, (byte)value);
                                    }
                                    break;

                                case 0x10:
                                    for (; count != 0; count--, a += 2)
                                    {
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                        if ((ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8) != (ushort)d) continue;
                                        bus.Write((ushort)a, (byte)(ushort)value);
                                        bus.Write((ushort)(a + 1), (byte)((ushort)value >> 8));
                                    }
                                    break;

                                case 0x20:
                                    for (; count != 0; count--, a += 4)
                                    {
                                        a &= 0xFFFF;
                                        if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                                        if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != d) continue;
                                        bus.Write((ushort)a, (byte)value);
                                        bus.Write((ushort)(a + 1), (byte)(value >> 8));
                                        bus.Write((ushort)(a + 2), (byte)(value >> 16));
                                        bus.Write((ushort)(a + 3), (byte)(value >> 24));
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
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFDFD or >= 0xFF80 and < 0xFFFC)) goto NextCheat;
                            if ((uint)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8 | bus.Read((ushort)(a + 2)) << 16 | bus.Read((ushort)(a + 3)) << 24) != d) goto NextCheat;
                            break;

                        case 0xD: // Daaaaaaa 00t0dddd: the rest of the cheat only while the 16-bit value compares to d as t says
                        {
                            // t: 0 equal, 1 not equal, 2 less, 3 greater, 4 none of d's bits set, 5 all, 6 not all, 7 any.
                            a &= 0xFFFF;
                            if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                            uint value = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8), n = (ushort)d, type = (d >> 20) & 0xF;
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
                                a &= 0xFFFF;
                                if (a is not (>= 0xA000 and < 0xFE00 or >= 0xFF80 and < 0xFFFF)) goto NextCheat;
                                value = bus.Read((ushort)a);
                                n = (byte)address[i2];
                            }
                            else
                            {
                                a &= 0xFFFF;
                                if (a is not (>= 0xA000 and < 0xFDFF or >= 0xFF80 and < 0xFFFE)) goto NextCheat;
                                value = (ushort)(bus.Read((ushort)a) | bus.Read((ushort)(a + 1)) << 8);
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

                        case 0xF: // Writes to a second processor's memory: none here.
                            goto NextCheat;
                    }
                }

            NextCheat:;
            }
        }
    }
}
