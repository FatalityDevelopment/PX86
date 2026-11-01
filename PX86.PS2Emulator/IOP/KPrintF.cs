using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        private string kprintfAccum = "";

        public string KPrintF()
        {
            string fmt = ReadString(GPr[4].u32);
            var arg = new PrintfArgReader(this);
            var sb  = new StringBuilder(fmt.Length + 64);

            for (int i = 0; i < fmt.Length; i++)
            {
                char ch = fmt[i];
                if (ch != '%' || i + 1 >= fmt.Length) { sb.Append(ch); continue; }
                i++;
                if (fmt[i] == '%') { sb.Append('%'); continue; }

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

                int width = -1;
                if (i < fmt.Length && fmt[i] == '*') { width = (int)arg.NextU32(); i++; }
                else width = ParseNumber(fmt, ref i);

                int precision = -1;
                if (i < fmt.Length && fmt[i] == '.')
                {
                    i++;
                    if (i < fmt.Length && fmt[i] == '*') { precision = (int)arg.NextU32(); i++; }
                    else { precision = ParseNumber(fmt, ref i); if (precision < 0) precision = 0; }
                }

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

            kprintfAccum += sb.ToString();
            if (!kprintfAccum.Contains('\n'))
                return kprintfAccum;

            string output = "";
            int nl;
            while ((nl = kprintfAccum.IndexOf('\n')) >= 0)
            {
                string line = kprintfAccum[..nl];
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, line);

                output += line + "\n";
                kprintfAccum = kprintfAccum[(nl + 1)..];
            }
            return output;
        }

    }
}
