namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class IDE
    {
        public int DMARead(uint offset, int width, out uint value)
        {
            value = 0;
            // Only the primary channel exists. The secondary BMIDE window is unused.
            if (offset >= 8 && offset + width / 8 <= 16 && width is 8 or 16 or 32) return 0;
            switch (offset)
            {
                case 0 when width == 8: value = bmCommand; return 0;
                case 2 when width == 8: value = bmStatus; return 0;
                case 0 when width == 32: value = (uint)(bmCommand | bmStatus << 16); return 0;
                case >= 4 and < 8 when width is 8 or 16 or 32 && offset + width / 8 <= 8:
                    value = (prdAddress >> (int)((offset - 4) * 8)) & (width == 32 ? uint.MaxValue : (1u << width) - 1); return 0;
                default: return -2;
            }
        }
        public int DMAWrite(uint offset, int width, uint value)
        {
            if (offset >= 8 && offset + width / 8 <= 16 && width is 8 or 16 or 32) return 0;
            switch (offset)
            {
                case 0 when width == 32:
                    DMAWrite(2, 8, value >> 16); return DMAWrite(0, 8, value);
                case 0 when width == 8:
                    bmCommand = (byte)(value & 9);
                    if ((bmCommand & 1) != 0) bmStatus |= 1;
                    else bmStatus &= 0xFE;
                    return 0;
                case 2 when width == 8:
                    bmStatus = (byte)((bmStatus & ~(value & 6) & 0x9F) | (value & 0x60)); return 0;
                case >= 4 and < 8 when width is 8 or 16 or 32 && offset + width / 8 <= 8:
                    int shift = (int)((offset - 4) * 8);
                    uint mask = (width == 32 ? uint.MaxValue : (1u << width) - 1) << shift;
                    prdAddress = ((prdAddress & ~mask) | (value << shift & mask)) & ~3u; return 0;
                default: return -2;
            }
        }
        // A PRD word, read by the bus master.
        private uint RAM32(uint address)
        {
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(address, 4, false);
            return ram.MainRAM[(int)address] | (uint)ram.MainRAM[(int)address + 1] << 8 |
                (uint)ram.MainRAM[(int)address + 2] << 16 | (uint)ram.MainRAM[(int)address + 3] << 24;
        }
        private void DMAError(Drive d)
        {
            bmStatus = (byte)((bmStatus & ~1) | 2);
            if (operation is 6 or 7 or 8) PacketError(d, 0x0B, 0x4B);
            else Abort(d);
        }
        private void RunDMA(Drive d)
        {
            // Bus-master direction bit is one for device-to-memory.
            if (((bmCommand & 8) != 0) == writing) { DMAError(d); return; }
            int unit = operation == 6 ? 2048 : operation is 7 or 8 ? length : 512;
            int count = operation is 7 or 8 ? 1 : sectors;
            if (unit <= 0 || count <= 0) { DMAError(d); return; }
            uint descriptor = prdAddress, address = 0, available = 0;
            bool end = false;
            // PRDs describe a physical scatter/gather list; each entry is <=64 KiB
            // and may not cross a 64 KiB boundary. Never follow descriptors outside RAM.
            // Whole runs per media access (up to the 64 KiB buffer), not one
            // host call per sector: the guest sees the same data and state.
            for (int i = 0; i < count;)
            {
                int run = operation is 3 or 4 or 6 ? Math.Min(count - i, buffer.Length / unit) : 1;
                int bytes = run * unit;
                if (!writing && operation != 7 && !ReadMedia(operation == 6, (long)lba * unit, bytes))
                { DMAError(d); return; }
                int copied = 0;
                while (copied < bytes)
                {
                    if (available == 0)
                    {
                        if (end || descriptor > Memory.RAM.SIZE_RAM - 8) { DMAError(d); return; }
                        address = RAM32(descriptor); uint flags = RAM32(descriptor + 4); descriptor += 8;
                        available = flags & 0xFFFE; if (available == 0) available = 0x10000;
                        end = (flags & 0x80000000) != 0;
                        if ((address & 1) != 0 || (address & 0xFFFF) + available > 0x10000 || (ulong)address + available > Memory.RAM.SIZE_RAM)
                        { DMAError(d); return; }
                    }
                    int chunk = (int)Math.Min(available, (uint)(bytes - copied));
                    fixed (byte* data = buffer)
                    {
                        int status = writing ? cpu.memory.ReadDMA(address, data + copied, chunk) :
                            cpu.memory.Load(address, data + copied, chunk);
                        if (status < 0) { DMAError(d); return; }
                    }
                    address += (uint)chunk; available -= (uint)chunk; copied += chunk;
                }
                if (writing && operation != 8 && !WriteMedia((long)lba * unit, bytes)) { DMAError(d); return; }
                for (int n = 0; n < run; n++)
                    if (operation is 3 or 4) NextSector(d); else lba++;
                i += run;
            }
            bmStatus &= 0xFE;
            if (operation == 8) { CompleteModeSelect(d); return; }
            Complete(d);
        }
    }
}
