using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class VI
    {
        public const int SavedStateSize = 0x78 + 20;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 0x78 / 4)).CopyTo(data);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x78), HalfLineCycles);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x80), HalfLine);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x84), Fields);
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize || BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x78)) >= 1024 * 36 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x80)) >= 2 * (45 + 4 * 1023))
                throw new InvalidDataException("Invalid VI beam state.");
            data.AsSpan(0, 0x78).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 0x78 / 4)));
            HalfLineCycles = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x78));
            HalfLine = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x80));
            Fields = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x84));
            bool pending = false;
            for (int i = 0; i < 4; i++)
                pending |= (RAM.HW_REGS[INTERRUPT0 + i] & 0x90000000) == 0x90000000;
            if (pending) PI.SetInterrupt(PI.IRQ.VI);
            else PI.ClearInterrupt(PI.IRQ.VI);
        }
    }
}
