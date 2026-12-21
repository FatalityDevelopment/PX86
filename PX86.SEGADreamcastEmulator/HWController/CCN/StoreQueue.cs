namespace PX86.SEGADreamcastEmulator.HWController
{
    // Store queues, and the operand cache used as RAM.
    public sealed unsafe partial class Ccn
    {
        public readonly uint[] storeQueues;
        public readonly byte[] OCRAM = new byte[0x2000];

        public int FlushStoreQueue(uint address)
        {
            uint queue = (address >> 5) & 1;
            uint area = queue == 0 ? qacr0 : qacr1;
            uint destination = (address & 0x03FFFFE0u) | (area << 24);
            if ((mmucr & 1u) != 0)
            {
                // With translation on, the store queue address is looked up in the UTLB.
                int code = Translate(address & 0xFFFFFFE0u, AccessStoreQueue, out uint physical, out _);
                if (code != 0) return code;
                destination = physical & 0x1FFFFFE0u;
            }
            // Area 7 is on-chip space, not the bus.
            if (destination >= 0x1C000000u)
            {
                for (uint word = 0; word < 8; word++)
                {
                    int result = hw.sh4.tlb.Bus_Write(destination + word * 4, 32, storeQueues[queue * 8 + word]);
                    if (result < 0) return result;
                }
                return 0;
            }
            return hw.sh4.tlb.WriteBlock(destination, (byte*)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(storeQueues, (int)queue * 8), 32);
        }

        // CCR.ORA: half of the operand cache becomes 8 KiB of RAM at 0x7C000000;
        public int ReadOCRAM(uint address, int bits, out uint value)
        {
            value = 0;
            int offset = ((ccr & 0x20u) == 0 ? -1 : (int)((((ccr & 0x80u) != 0 ? (address >> 25) & 1 : (address >> 12) & 1) << 12) | (address & 0xFFFu)));
            // Without CCR.ORA the area is reserved area 7: nothing responds.
            if (offset < 0) return 0;
            fixed (byte* p = OCRAM)
                value = bits switch { 8 => p[offset], 16 => *(ushort*)(p + offset), _ => *(uint*)(p + offset) };
            return 0;
        }

        public int WriteOCRAM(uint address, int bits, uint value)
        {
            int offset = ((ccr & 0x20u) == 0 ? -1 : (int)((((ccr & 0x80u) != 0 ? (address >> 25) & 1 : (address >> 12) & 1) << 12) | (address & 0xFFFu)));
            if (offset < 0) return 0;
            fixed (byte* p = OCRAM)
            {
                switch (bits)
                {
                    case 8: p[offset] = (byte)value; break;
                    case 16: *(ushort*)(p + offset) = (ushort)value; break;
                    default: *(uint*)(p + offset) = value; break;
                }
            }
            return 0;
        }
    }
}
