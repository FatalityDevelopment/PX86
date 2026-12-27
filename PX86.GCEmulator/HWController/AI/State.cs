using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class AI
    {
        public const int SavedStateSize = 24;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(CONTROL, 4)).CopyTo(data);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), SampleCycles);
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid AI state size.");
            uint control = BinaryPrimitives.ReadUInt32LittleEndian(data);
            ulong phase = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16));
            if ((control & ~0x5Fu) != 0 || phase >= ((control & 2) != 0 ? 10116UL : 15174UL) ||
                (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) & 0xFFFF0000) != 0)
                throw new InvalidDataException("Invalid AI clock or register state.");
            data.AsSpan(0, 16).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(CONTROL, 4)));
            SampleCycles = phase;
            ResetMusic();
            if ((control & 0x0C) == 0x0C)
                PI.SetInterrupt(PI.IRQ.AI);
            else
                PI.ClearInterrupt(PI.IRQ.AI);
        }
    }
}
