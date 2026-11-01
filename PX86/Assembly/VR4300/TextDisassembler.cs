using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public static unsafe partial class VR4300
    {
        public static string Disassemble(uint word)
        {
            int index = Fetch(word);
            if (index < 0) return "illegal";
            for (int i = 0; i < TextForms.Length; i++)
            {
                AssemblyForm form = TextForms[i];
                if (form.Index != index || (word & form.Mask) != form.Value) continue;
                string text = form.Syntax;
                int rs = (int)((word >> 21) & 31), rt = (int)((word >> 16) & 31), rd = (int)((word >> 11) & 31);
                int fs = rd, ft = rt, fd = (int)((word >> 6) & 31);
                int vs = rd, vt = rt, vd = fd;
                int e = form.Kind == 2 ? (int)((word >> 7) & 15) : (int)((word >> 21) & 15);
                int off = unchecked((sbyte)((int)(word << 25) >> 25));
                text = text.Replace("{base}", "$r" + rs).Replace("{vo}", off.ToString(System.Globalization.CultureInfo.InvariantCulture));
                text = text.Replace("{vd}", "$v" + vd).Replace("{vs}", "$v" + vs).Replace("{vt}", "$v" + vt).Replace("{ve}", e.ToString(System.Globalization.CultureInfo.InvariantCulture));
                text = text.Replace("{fd}", "$f" + fd).Replace("{fs}", "$f" + fs).Replace("{ft}", "$f" + ft);
                text = text.Replace("{rs}", "$r" + rs).Replace("{rt}", "$r" + rt).Replace("{rd}", "$r" + rd);
                text = text.Replace("{sa}", ((word >> 6) & 31).ToString(System.Globalization.CultureInfo.InvariantCulture));
                text = text.Replace("{imm}", "$" + ((ushort)word).ToString("X4"));
                text = text.Replace("{rel}", "$" + ((ushort)word).ToString("X4"));
                text = text.Replace("{target}", "$" + (word & 0x03FFFFFFu).ToString("X7"));
                return text;
            }
            return "illegal";
        }
    }
}
