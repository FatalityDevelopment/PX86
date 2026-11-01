using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;

namespace PX86
{
    public static partial class R3000A
    {
        public static uint Assemble(string strInstruction)
        {
            string[] sp = (strInstruction + " ").Split(' ');
            if (sp[0].StartsWith("//"))
                return 0;

            if (sp[0].ToLower() == "nop")
            {
                return 0;
            }

            int index = InstrToIndex(sp[0], Instructions);
            if (index < 0)
                return 0;

            var E = Instructions[index];
            string syntax = E.Syntax;
            int l = 0;
            while (l != syntax.Length)
            {
                l = syntax.Length;

                syntax = syntax.Replace("(", " ");
                syntax = syntax.Replace(")", " ");
                syntax = syntax.Replace(",", " ");
                syntax = syntax.Replace("  ", " ");
            }
            l = 0;
            while (l != strInstruction.Length)
            {
                l = strInstruction.Length;

                strInstruction = strInstruction.Replace("(", " ");
                strInstruction = strInstruction.Replace(")", " ");
                strInstruction = strInstruction.Replace(",", " ");
                strInstruction = strInstruction.Replace("  ", " ");
            }

            uint val = E.u32Value;
            string[] syns = syntax.Split(' ');
            string[] args = strInstruction.Split(' ');
            for (int s = 1; s < syns.Length; s++)
            {
                uint rs, rt, rd, sa, imm;

                switch (syns[s])
                {
                    case "rs":
                    case "base":
                        rs = (uint)GetIOPRegVal(args[s]);
                        val |= (rs << 21);
                        break;
                    case "rt":
                        rt = (uint)GetIOPRegVal(args[s]);
                        val |= (rt << 16);
                        break;
                    case "rd":
                        rd = (uint)GetIOPRegVal(args[s]);
                        val |= (rd << 11);
                        break;
                    case "sa":
                        sa = (uint)GetIOPRegVal(args[s]);
                        val |= (sa << 6);
                        break;
                    case "immediate":
                    case "offset":
                    case "%i":
                        if (args[s].StartsWith("$"))
                            imm = uint.Parse(args[s].Substring(1), System.Globalization.NumberStyles.HexNumber);
                        else
                            imm = uint.Parse(args[s]);

                        val |= imm;
                        break;
                    case "code":
                        if (args[s].StartsWith("$"))
                            imm = uint.Parse(args[s].Substring(1), System.Globalization.NumberStyles.HexNumber);
                        else
                            imm = uint.Parse(args[s]);

                        val |= (imm << 6);
                        break;
                    case "target":
                        if (args[s].StartsWith("$"))
                            imm = uint.Parse(args[s].Substring(1), System.Globalization.NumberStyles.HexNumber);
                        else
                            imm = uint.Parse(args[s]);
                        val |= (imm / 4);
                        break;
                    default:
                        break;
                }
            }

            return val;
        }
        public static int InstrToIndex(string Instruction, AssemblyStruct[] asmOps)
        {
            string strIn = Instruction.ToUpper();
            int low = 0;
            int high = asmOps.Length - 1;

            while (low <= high)
            {
                int i = (low + high) / 2;
                switch (strIn.CompareTo(asmOps[i].Instruction))
                {
                    case -1:
                        high = i - 1;
                        break;
                    case 0:
                        return i;
                    case 1:
                        low = i + 1;
                        break;
                }
            }

            return -1;
        }
    }
}
