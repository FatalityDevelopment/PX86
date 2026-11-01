using PX86;

namespace PX86.PS2Emulator.Memory.HLE
{
    public unsafe static partial class HLE_Ram
    {
        public static void PrintString()
        {
            byte* ram = null;
            uint pAddr = 0;
            string output = "";
            if (HLE_Ram.Registers->ConsoleTextCPU == 0)
                ram = global::PX86.PS2Emulator.EE.EE.instance.tlb.TranslateAddress8(HLE_Ram.Registers->ConsoleTextAddress, ref pAddr);
            else if (HLE_Ram.Registers->ConsoleTextCPU == 1)
                ram = global::PX86.PS2Emulator.IOP.IOP.instance.tlb.TranslateAddress8(HLE_Ram.Registers->ConsoleTextAddress, ref pAddr);
            else
                return;

            while (ram[pAddr] != 0)
            {
                output += (char)ram[pAddr];
                pAddr++;
            }

            ConsoleOutput.PrintLine(HLE_Ram.Registers->ConsoleTextR, HLE_Ram.Registers->ConsoleTextG, HLE_Ram.Registers->ConsoleTextB, output);
        }
    }
}
