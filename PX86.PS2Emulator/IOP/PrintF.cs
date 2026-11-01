using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        private string iopPrintfOutput = "";
        private string printfAccum = "";

        public string PrintF()
        {
            string fmt = ReadString(GPr[4].u32);
            var arg = new PrintfArgReader(this);
            var sb  = new StringBuilder(fmt.Length + 64);

            for (int i = 0; i < fmt.Length; i++)
            {
                char ch = fmt[i];

                if (ch != '%' || i + 1 >= fmt.Length)
                {
                    sb.Append(ch);
                    continue;
                }

                i++;
                if (fmt[i] == '%') { sb.Append('%'); continue; }

                // ── flags ──
                bool leftAlign = false, showSign = false, spaceSign = false,
                     zeroPad  = false, alternate = false;
                bool parsingFlags = true;
                while (parsingFlags && i < fmt.Length)
                {
                    switch (fmt[i])
                    {
                        case '-': leftAlign = true;  i++; break;
                        case '+': showSign  = true;  i++; break;
                        case ' ': spaceSign = true;  i++; break;
                        case '0': zeroPad   = true;  i++; break;
                        case '#': alternate = true;  i++; break;
                        default:  parsingFlags = false; break;
                    }
                }

                // ── width ──
                int width = -1;
                if (i < fmt.Length && fmt[i] == '*') { width = (int)arg.NextU32(); i++; }
                else width = ParseNumber(fmt, ref i);

                // ── precision ──
                int precision = -1;
                if (i < fmt.Length && fmt[i] == '.')
                {
                    i++;
                    if (i < fmt.Length && fmt[i] == '*') { precision = (int)arg.NextU32(); i++; }
                    else { precision = ParseNumber(fmt, ref i); if (precision < 0) precision = 0; }
                }

                // ── length modifier ──
                string length = "";
                if (i < fmt.Length)
                {
                    if (fmt[i] == 'l') { length = "l"; i++; if (i < fmt.Length && fmt[i] == 'l') { length = "ll"; i++; } }
                    else if (fmt[i] == 'h') { length = "h"; i++; if (i < fmt.Length && fmt[i] == 'h') { length = "hh"; i++; } }
                }

                if (i >= fmt.Length) break;
                char spec = fmt[i];
                string text;

                switch (spec)
                {
                    case 'd': case 'i':
                    {
                        long v = length == "ll" ? arg.NextI64() : (int)arg.NextU32();
                        if (length == "h") v = (short)v; else if (length == "hh") v = (sbyte)v;
                        text = FormatSigned(v, width, precision, leftAlign, showSign, spaceSign, zeroPad);
                        break;
                    }
                    case 'u':
                    {
                        ulong v = length == "ll" ? arg.NextU64() : arg.NextU32();
                        if (length == "h") v = (ushort)v; else if (length == "hh") v = (byte)v;
                        text = FormatUnsigned(v, 10, false, width, precision, leftAlign, zeroPad, false);
                        break;
                    }
                    case 'x': case 'X':
                    {
                        ulong v = length == "ll" ? arg.NextU64() : arg.NextU32();
                        if (length == "h") v = (ushort)v; else if (length == "hh") v = (byte)v;
                        text = FormatUnsigned(v, 16, spec == 'X', width, precision, leftAlign, zeroPad, alternate);
                        break;
                    }
                    case 'o':
                    {
                        ulong v = length == "ll" ? arg.NextU64() : arg.NextU32();
                        text = FormatUnsigned(v, 8, false, width, precision, leftAlign, zeroPad, alternate);
                        break;
                    }
                    case 'p':
                    {
                        uint v = arg.NextU32();
                        text = ApplyWidth("0x" + v.ToString("X8"), width, leftAlign, false);
                        break;
                    }
                    case 's':
                    {
                        uint ptr = arg.NextU32();
                        text = ptr == 0 ? "(null)" : ReadString(ptr);
                        if (precision >= 0 && precision < text.Length) text = text[..precision];
                        text = ApplyWidth(text, width, leftAlign, false);
                        break;
                    }
                    case 'c':
                        text = ApplyWidth(((char)(arg.NextU32() & 0xFF)).ToString(), width, leftAlign, false);
                        break;
                    default:
                        text = "%" + spec;
                        break;
                }

                sb.Append(text);
            }

            printfAccum += sb.ToString();
            if (!printfAccum.Contains('\n'))
                return printfAccum;

            // Flush every complete line
            string output = "";
            int nl;
            while ((nl = printfAccum.IndexOf('\n')) >= 0)
            {
                string line = printfAccum[..nl];

                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, line);

                output += line + "\n";
                printfAccum = printfAccum[(nl + 1)..];
            }
            return output;
        }

        private sealed class PrintfArgReader
        {
            private readonly IOP cpu; // change IOP to your actual IOP CPU class name
            private int argIndex;

            public PrintfArgReader(IOP cpu)
            {
                this.cpu = cpu;
                argIndex = 0;
            }

            public uint NextU32()
            {
                switch (argIndex++)
                {
                    case 0: return cpu.GPr[5].u32; // a1
                    case 1: return cpu.GPr[6].u32; // a2
                    case 2: return cpu.GPr[7].u32; // a3

                    default:
                        {
                            uint sp = cpu.GPr[29].u32;
                            uint stackAddr = sp + 0x10u + (uint)((argIndex - 4) * 4);
                            return RAM.IOP[stackAddr >> 2];
                        }
                }
            }
            public long NextI64()
            {
                return unchecked((long)NextU64());
            }

            public ulong NextU64()
            {
                uint lo = NextU32();
                uint hi = NextU32();
                return ((ulong)hi << 32) | lo;
            }

            public double NextDouble()
            {
                ulong bits = NextU64();
                return BitConverter.Int64BitsToDouble(unchecked((long)bits));
            }
        }

        private static int ParseNumber(string s, ref int i)
        {
            int start = i;
            int value = 0;

            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                value = (value * 10) + (s[i] - '0');
                i++;
            }

            return i == start ? -1 : value;
        }

        private static string FormatSigned(
            long value,
            int width,
            int precision,
            bool leftAlign,
            bool showSign,
            bool spaceSign,
            bool zeroPad)
        {
            bool neg = value < 0;
            ulong abs = neg ? unchecked((ulong)(-value)) : (ulong)value;

            string digits = abs.ToString(CultureInfo.InvariantCulture);

            if (precision == 0 && value == 0)
                digits = "";

            if (precision > digits.Length)
                digits = new string('0', precision - digits.Length) + digits;

            string sign = "";
            if (neg) sign = "-";
            else if (showSign) sign = "+";
            else if (spaceSign) sign = " ";

            string text = sign + digits;

            return ApplyWidth(text, width, leftAlign, zeroPad && precision < 0);
        }

        private static string FormatUnsigned(
            ulong value,
            int numberBase,
            bool upper,
            int width,
            int precision,
            bool leftAlign,
            bool zeroPad,
            bool alternate)
        {
            string digits;

            if (numberBase == 10)
                digits = value.ToString(CultureInfo.InvariantCulture);
            else if (numberBase == 16)
                digits = value.ToString(upper ? "X" : "x", CultureInfo.InvariantCulture);
            else
                digits = ToOctal(value);

            if (precision == 0 && value == 0)
                digits = "";

            if (precision > digits.Length)
                digits = new string('0', precision - digits.Length) + digits;

            string prefix = "";

            if (alternate && value != 0)
            {
                if (numberBase == 16)
                    prefix = upper ? "0X" : "0x";
                else if (numberBase == 8 && !digits.StartsWith("0"))
                    prefix = "0";
            }

            string text = prefix + digits;

            return ApplyWidth(text, width, leftAlign, zeroPad && precision < 0);
        }

        private static string ApplyWidth(string text, int width, bool leftAlign, bool zeroPad)
        {
            if (width <= text.Length)
                return text;

            int pad = width - text.Length;

            if (leftAlign)
                return text + new string(' ', pad);

            char padChar = zeroPad ? '0' : ' ';

            if (zeroPad && (text.StartsWith("-") || text.StartsWith("+") || text.StartsWith(" ")))
                return text[0] + new string('0', pad) + text.Substring(1);

            if (zeroPad && (text.StartsWith("0x") || text.StartsWith("0X")))
                return text.Substring(0, 2) + new string('0', pad) + text.Substring(2);

            return new string(padChar, pad) + text;
        }

        private static string ToOctal(ulong value)
        {
            if (value == 0)
                return "0";

            Span<char> buffer = stackalloc char[22];
            int pos = buffer.Length;

            while (value != 0)
            {
                buffer[--pos] = (char)('0' + (value & 7));
                value >>= 3;
            }

            return new string(buffer.Slice(pos));
        }

    }
}
