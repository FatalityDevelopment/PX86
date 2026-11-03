using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class SI
    {
        public long RunX(long cycles)
        {
            if (cycles <= 0 || cyclesRemaining == 0)
                return 0;
            if ((Status & 1u) == 0)
            {
                ErrorMessage = "SI DMA has pending transfer clocks without DMA busy status.";
                return -2;
            }
            cyclesRemaining -= cycles;
            if (cyclesRemaining > 0)
                return cycles;

            if (!toPif)
                pif.ExecuteCommands(true);

            for (uint i = 0; i < TransferBytes; i++)
            {
                uint address = (DramAddress + i) & 0x00ffffff;
                if (address >= RAM.InstalledRDRAMSize)
                    continue;
                if (toPif)
                    pif.WriteRAM((int)i, RAM.RDRAMPtr[address ^ 3]);
                else
                    RAM.RDRAMPtr[address ^ 3] = pif.ReadRAM((int)i);
            }
            if (toPif)
                pif.ExecuteCommands(false);
            else
                JITx86_VR4300.InvalidatePhysicalWrite(DramAddress & 0x00ffffff, TransferBytes);

            cyclesRemaining = 0;
            Status = (Status & ~1u) | 0x1000;
            mi.Pending |= MI.SI;
            return cycles;
        }
    }
}
