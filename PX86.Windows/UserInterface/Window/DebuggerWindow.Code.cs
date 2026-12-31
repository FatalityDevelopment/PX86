using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PX86
{
    // How wide the instructions of a processor get, and the registers of the selected one coloured wherever they are named.
    internal sealed partial class DebuggerWindow
    {
        private static readonly uint[] RegisterColors = [0x006666FF, 0x00FF8C4A, 0x0050E6FF];
        private readonly string?[] markedRegisters = new string?[3];
        private readonly Dictionary<(Consoles, int), HashSet<string>> registerNames = new();
        private int smallestWidth = SmallestWidth;

        // The most bytes and the most characters of one instruction.
        private static (int Bytes, int Text) CodeSize(int processor) => GameConsole.ActiveType switch
        {
            Consoles.PS2 => processor switch { 1 or 2 => (4, 38), 3 => (4, 24), _ => (4, 30) },
            Consoles.PS1 => (4, 24),
            Consoles.N64 => processor switch { 0 => (4, 25), 1 => (4, 26), _ => (4, 14) },
            Consoles.GameCube => processor == 0 ? (4, 30) : (4, 22),
            Consoles.GBA or Consoles.NDS => (4, 66),
            Consoles.Dreamcast => processor == 0 ? (2, 22) : (4, 66),
            Consoles.Sega => processor == 0 ? (10, 38) : (4, 18),
            Consoles.Saturn => processor < 2 ? (2, 22) : (10, 38),
            Consoles.SNES => (4, 16),
            Consoles.NES or Consoles.GameBoy or Consoles.GameBoyColor => (3, 14),
            Consoles.Xbox => processor == 0 ? (13, 58) : (8, 40),
            _ => (4, 40)
        };

        private static int LongestCode(int processor) => GameConsole.ActiveType == Consoles.Xbox && processor == 0 ? 15 : Math.Max(8, CodeSize(processor).Bytes);

        // Where the decoded instruction starts in a line, in characters. The memory pages head the bytes with "INSTRUCTION".
        private static int CodeColumn(int processor, bool memory) => 11 + Math.Max(memory ? 11 : 8, CodeSize(processor).Bytes * 2);
        private int CodePixels(int processor, bool memory) => MemoryTextX + (CodeColumn(processor, memory) + CodeSize(processor).Text) * monoWidth;

        // The window never gets narrower than this, and widens to it when a page needs more.
        private void NeedWidth(int client)
        {
            GetClientRect(hwnd, out RECT inside);
            GetWindowRect(hwnd, out RECT outside);
            int width = Math.Max(SmallestWidth, client + outside.right - outside.left - inside.right);
            MONITORINFO monitor = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor)) width = Math.Min(width, monitor.rcWork.right - monitor.rcWork.left);
            smallestWidth = width;
            if (outside.right - outside.left >= width || IsZoomed(hwnd) || IsIconic(hwnd)) return;
            Post(() =>
            {
                GetWindowRect(hwnd, out RECT now);
                if (now.right - now.left >= smallestWidth || IsZoomed(hwnd)) return;
                int left = now.left;
                if (monitor.rcWork.right > monitor.rcWork.left) left = Math.Max(monitor.rcWork.left, Math.Min(left, monitor.rcWork.right - smallestWidth));
                SetWindowPos(hwnd, IntPtr.Zero, left, now.top, smallestWidth, now.bottom - now.top, 0x0014); // no z-order, no activation
            });
        }

        private static string IsaOf(int processor) => CpuOf(processor) is int cpu and >= 0 && Target is { } target ? target.Isa(cpu) : GameConsole.ActiveType == Consoles.PS2 ? "vu" : "";

        // The names of a processor's registers as its page lists them.
        private HashSet<string> NamesOf(int of)
        {
            if (registerNames.TryGetValue((GameConsole.ActiveType, of), out HashSet<string>? names)) return names;
            names = new();
            if (GameConsole.ActiveConsole?.DebuggerWindow is not { } debugger) return names;
            int shown = processor;
            if (group != 2) { processor = of; ReadRegisters(debugger); processor = shown; }
            string isa = IsaOf(of);
            foreach (var (name, _) in registers) names.Add(RegisterKey(isa, name));
            if (group != 2) { registers.Clear(); registerFamilies.Clear(); }
            if (names.Count != 0) registerNames[(GameConsole.ActiveType, of)] = names;
            return names;
        }

        // One key for the names a register goes by: al, ax and eax; r13 and sp; vf03 and vf3xyz.
        private static string RegisterKey(string isa, string name, string mnemonic = "")
        {
            name = name.ToLowerInvariant();
            if (name.StartsWith("cp0.", StringComparison.Ordinal)) name = name[4..];
            bool part = name.Contains('[');
            if (part) name = name[..name.IndexOf('[')];
            int letters = 0, end;
            while (letters < name.Length && char.IsLetter(name[letters])) letters++;
            for (end = letters; end < name.Length && char.IsDigit(name[end]);) end++;
            string word = name[..letters];
            int number = end > letters && end - letters < 4 ? int.Parse(name[letters..end]) : -1;
            if (number >= 0 && (end == name.Length || word is "vf" or "vi")) name = word + number;
            switch (isa)
            {
                case "x86":
                    return name switch
                    {
                        "al" or "ah" or "ax" => "eax", "cl" or "ch" or "cx" => "ecx", "dl" or "dh" or "dx" => "edx", "bl" or "bh" or "bx" => "ebx",
                        "sp" => "esp", "bp" => "ebp", "si" => "esi", "di" => "edi", _ => name
                    };
                case "arm-v5te" or "arm-v4t" or "arm-v3" or "thumb":
                    return name switch { "sp" => "r13", "lr" => "r14", "r15" => "pc", _ => name.Split('_')[0] };
                case "rsp" when word == "v" && number >= 0:
                    return part || number > 1 || mnemonic.StartsWith('v') || mnemonic.EndsWith('v') ? "vector" + number : name;
                case "mips-r3000" or "mips-r5900" or "mips-vr4300" or "rsp":
                    if (word == "r" && number is >= 0 and < 32) return R3000A.GetIOPRegStr(number).ToLowerInvariant();
                    return name == "s8" ? "fp" : name;
                case "m68000": return name is "sp" ? "a7" : name;
                case "6502" or "65816": return name is "s" ? "sp" : name;
                default: return name;
            }
        }

        private static bool SameRegister(string isa, string? marked, string key) => marked != null && (marked == key ||
            // The halves of a register pair.
            RegisterPair(isa, marked) && key.Length == 1 && marked.Contains(key[0]) || RegisterPair(isa, key) && marked.Length == 1 && key.Contains(marked[0]));

        private static bool RegisterPair(string isa, string key) => isa is "z80" or "sm83" ? key is "af" or "bc" or "de" or "hl" : isa == "spc700" && key == "ya";

        // The registers an instruction names, where they stand in its text.
        private List<(int At, int Length, string Key)> RegistersIn(int of, string code)
        {
            List<(int, int, string)> found = new();
            string isa = IsaOf(of);
            if (isa.Length == 0) return found;
            HashSet<string> names = NamesOf(of);
            int at = code.IndexOfAny([' ', '\t']);
            if (at < 0) return found;
            string mnemonic = code[..at].ToLowerInvariant();
            bool dollars = isa is "mips-vr4300" or "rsp";
            while (at < code.Length)
            {
                if (!char.IsLetterOrDigit(code[at])) { at++; continue; }
                int start = at;
                while (at < code.Length && (char.IsLetterOrDigit(code[at]) || code[at] is '_' or '\'')) at++;
                if (!char.IsLetter(code[start]) || start > 0 && code[start - 1] == '.') continue;
                if (start > 0 && code[start - 1] == '$' != dollars) continue;
                if (dollars && char.IsUpper(code[start])) continue;
                if (isa == "dsp56300" && at < code.Length && code[at] == ':') continue;
                string key = RegisterKey(isa, code[start..at], mnemonic);
                if (isa is "z80" or "sm83" && key == "c" && mnemonic is "jp" or "jr" or "call" or "ret") continue; // the carry condition
                if (names.Contains(key) || NumberedRegister(key) || RegisterPair(isa, key)) found.Add((start, at - start, key));
            }
            return found;
        }

        private static bool NumberedRegister(string key)
        {
            int letters = key.TrimEnd(['0', '1', '2', '3', '4', '5', '6', '7', '8', '9']).Length;
            return letters < key.Length && key[..letters] is "r" or "f" or "vf" or "vi" or "vector" or "xmm" or "mm" or "fr" or "dr" or "xf" or "xd";
        }

        // The first three registers of the selected instruction.
        private void MarkRegisters(int of, string? code)
        {
            Array.Clear(markedRegisters);
            if (code == null) return;
            int count = 0;
            foreach (var (_, _, key) in RegistersIn(of, code))
                if (count < 3 && Array.IndexOf(markedRegisters, key) < 0) markedRegisters[count++] = key;
        }

        private uint RegisterColor(string isa, string key, uint otherwise)
        {
            for (int i = 0; i < 3; i++)
                if (SameRegister(isa, markedRegisters[i], key)) return RegisterColors[i];
            return otherwise;
        }

        private void DrawCode(IntPtr dc, int of, string line, string code, int x, int y, int right, int height, uint ink)
        {
            int drawn = 0, begins = line.Length - code.Length;
            void Draw(int to, uint color)
            {
                if (to > drawn) DrawTextLine(dc, line[drawn..to], x + drawn * monoWidth, y, right - x - drawn * monoWidth, height, color, monoFont);
                drawn = to;
            }
            if (markedRegisters[0] != null && begins >= 0)
            {
                string isa = IsaOf(of);
                foreach (var (at, length, key) in RegistersIn(of, code))
                {
                    uint color = RegisterColor(isa, key, ink);
                    if (color == ink) continue;
                    Draw(begins + at, ink);
                    Draw(begins + at + length, color);
                }
            }
            Draw(line.Length, ink);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    }
}
