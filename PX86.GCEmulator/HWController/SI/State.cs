using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class SI
    {
        public const int SavedStateSize = 372;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 64)).CopyTo(data);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(256), RemainingCycles);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(264), TransferControl);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(268), TransferCommand);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(272), PollCycles);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(280), PollField);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(288), PollCount);
            for (int i = 0; i < 4; i++)
            {
                Span<byte> device = data.AsSpan(292 + i * 20, 20);
                BinaryPrimitives.WriteUInt64LittleEndian(device, Controllers[i].Origin);
                BinaryPrimitives.WriteUInt32LittleEndian(device[8..], Controllers[i].Mode);
                BinaryPrimitives.WriteUInt32LittleEndian(device[12..], Controllers[i].Motor);
                device[16] = (byte)Controllers[i].OriginPending;
                device[17] = Controllers[i].Connected ? (byte)1 : (byte)0;
                device[18] = 0;
            }
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid SI state size.");
            ulong remaining = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(256));
            uint control = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x34));
            if (remaining > (128UL * 8 + 1) * (2430 + 1944) ||
                ((remaining != 0) != ((control & 1) != 0)) ||
                (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(264)) & ~0x007F7F06u) != 0 ||
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(272)) >= 1023UL * 1023 * 72 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(288)) > 255)
                throw new InvalidDataException("Invalid SI transfer or polling state.");
            for (int i = 0; i < 4; i++)
            {
                ReadOnlySpan<byte> device = data.AsSpan(292 + i * 20, 20);
                if (BinaryPrimitives.ReadUInt32LittleEndian(device[8..]) > 7 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(device[12..]) > 3 || device[16] > 1 ||
                    device[17] != (Controllers[i].Connected ? 1 : 0) || device[18] > 1)
                    throw new InvalidDataException("Invalid SI controller state or different connected devices.");
            }
            data.AsSpan(0, 256).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 64)));
            RemainingCycles = remaining;
            // The legacy state contains the visible words but no second-buffer
            // snapshot. Restore them unlocked rather than inheriting stale host
            // polling data from the previous execution session.
            Array.Clear(InputLocked);
            Array.Clear(QueuedValid);
            Array.Clear(QueuedHigh);
            Array.Clear(QueuedLow);
            TransferControl = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(264));
            TransferCommand = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(268));
            PollCycles = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(272));
            PollField = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(280));
            PollCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(288));
            for (int i = 0; i < 4; i++)
            {
                ReadOnlySpan<byte> device = data.AsSpan(292 + i * 20, 20);
                Controllers[i].Origin = BinaryPrimitives.ReadUInt64LittleEndian(device);
                Controllers[i].Mode = BinaryPrimitives.ReadUInt32LittleEndian(device[8..]);
                Controllers[i].Motor = BinaryPrimitives.ReadUInt32LittleEndian(device[12..]);
                Controllers[i].OriginPending = device[16];
            }
            if ((RAM.HW_REGS[STATUS] & 0x20202020) != 0) control |= 0x10000000;
            else control &= ~0x10000000u;
            RAM.HW_REGS[CONTROL] = control;
            if (((control >> 1) & control & 0x48000000) != 0) PI.SetInterrupt(PI.IRQ.SI);
            else PI.ClearInterrupt(PI.IRQ.SI);
        }
    }
}
