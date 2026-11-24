using System.Buffers.Binary;
using System.IO;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class PI
    {
        public const int SavedStateSize = 24;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            BinaryPrimitives.WriteUInt32LittleEndian(data, RAM.HW_REGS[INTSR]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), RAM.HW_REGS[INTMR]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), RAM.HW_REGS[FIFO_BASE]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), RAM.HW_REGS[FIFO_END]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), RAM.HW_REGS[FIFO_WRITE]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), RAM.HW_REGS[RESET_CODE]);
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid PI state size.");
            RAM.HW_REGS[INTSR] = BinaryPrimitives.ReadUInt32LittleEndian(data);
            RAM.HW_REGS[INTMR] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            RAM.HW_REGS[FIFO_BASE] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
            RAM.HW_REGS[FIFO_END] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
            RAM.HW_REGS[FIFO_WRITE] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
            RAM.HW_REGS[RESET_CODE] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20));
            RAM.HW_REGS[REVISION] = FLIPPER_REV_C;
            HWController.Gekko.InterruptPending = (RAM.HW_REGS[INTSR] & RAM.HW_REGS[INTMR]) != 0;
        }
    }
}
