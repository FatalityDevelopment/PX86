using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.Runtime.InteropServices;

namespace PX86
{
    public static partial class R5900
    {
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
