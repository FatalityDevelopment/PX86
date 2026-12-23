using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class SI
    {
        private void Transfer(bool toPif)
        {
            if (!toPif)
                pif.ExecuteCommands(true);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.DeviceAccess(DramAddress, (uint)TransferBytes, !toPif);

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
            {
                uint start = DramAddress & 0x00ffffff;
                if (start < RAM.InstalledRDRAMSize)
                    JITx86_VR4300.InvalidatePhysicalWrite(start, Math.Min((uint)TransferBytes, RAM.InstalledRDRAMSize - start));
                if (start > 0x01000000u - TransferBytes)
                    JITx86_VR4300.InvalidatePhysicalWrite(0, start + TransferBytes - 0x01000000u);
            }

            Status = (Status & ~1u) | 0x1000;
            mi.Pending |= MI.SI;
        }
    }
}
