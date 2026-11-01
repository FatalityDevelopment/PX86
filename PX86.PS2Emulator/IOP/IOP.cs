using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP.Recompiler;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        public static void DumpMemory(string path)
        {
            byte[] bytes = new byte[RAM.IOP.Length * 4];
            Buffer.BlockCopy(RAM.IOP, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(path + ".bin", bytes);
            File.WriteAllText(path + "_IOP_Registers.txt", instance.regDump());

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"IOP Memory Dumped: {path}.bin");
        }

        public string DumpRegisters()
        {
            string ret = "";
            for (int i = 0; i < 32; i++)
            {
                ret += GPr[i].u32.ToString("X8") + ";";
            }
            for (int i = 0; i < 3; i++)
            {
                ret += HIloSA[i].u32.ToString("X8") + ";";
            }
            for (int i = 0; i < 32; i++)
            {
                ret += CPr[i].ToString("X8") + ";";
            }
            return ret;
        }



        //=================================================================================================================================================


        //=================================================================================================================================================


    }
}
