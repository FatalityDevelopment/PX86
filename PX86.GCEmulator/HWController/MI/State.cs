using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class MI
    {
        public const int SavedStateSize = 0x5C;

        public static byte[] DumpState()
        {
            return MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, SavedStateSize / 4)).ToArray();
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize ||
                (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x1C)) & ~0x001F001Fu) != 0)
                throw new InvalidDataException("Invalid MI register state.");
            data.CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, SavedStateSize / 4)));
            uint interrupts = RAM.HW_REGS[INTERRUPT];
            if (((interrupts >> 16) & interrupts & 0x1F) != 0)
                PI.SetInterrupt(PI.IRQ.MI);
            else
                PI.ClearInterrupt(PI.IRQ.MI);
        }
    }
}
