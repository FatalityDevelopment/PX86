using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class EXI
    {
        public const int ChannelStateBytes = 144;
        public const int CardProtocolBytes = 152;
        public const int SavedStateSize = ChannelStateBytes + 60 + 64 + 16 + 2 * CardProtocolBytes;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(Channels.AsSpan()).CopyTo(data);
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 15)).CopyTo(data.AsSpan(ChannelStateBytes));
            RAM.SRAM.CopyTo(data, ChannelStateBytes + 60);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(268), RTC);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(272), RTCCycles);
            data[280] = SRAMDirty ? (byte)1 : (byte)0;
            data[281] = IPLLoaded ? (byte)1 : (byte)0;
            for (int slot = 0; slot < 2; slot++)
            {
                Card card = memoryCards[slot];
                int offset = 284 + slot * CardProtocolBytes;
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), card.Position);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 4), card.Address);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 8), card.ProgramBytes);
                data[offset + 12] = card.Command;
                data[offset + 13] = card.Status;
                data[offset + 14] = card.Interrupt;
                data[offset + 15] = card.Image.Length != 0 ? (byte)1 : (byte)0;
                card.Page.CopyTo(data, offset + 16);
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 144), card.Image.Length != 0 ? card.BusyCycles : 0);
            }
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize || BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(272)) >= 486000000 ||
                data[280] > 1 || data[281] != (IPLLoaded ? 1 : 0))
                throw new InvalidDataException("Invalid EXI state or different IPL availability.");
            ReadOnlySpan<Channel> channels = MemoryMarshal.Cast<byte, Channel>(data.AsSpan(0, ChannelStateBytes));
            for (int i = 0; i < 3; i++)
            {
                Channel state = channels[i];
                uint control = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(ChannelStateBytes + i * 20 + 12));
                if (state.CommandBytes > 4 || state.Clock > 5 || (state.Device & ~0x380u) != 0 ||
                    state.Control > 0x3F || state.Length > 0x03FFFFE0 || (state.Address & ~0x03FFFFE0u) != 0 ||
                    state.RemainingCycles > 0x03FFFFE0UL * 8 * 480 ||
                    ((state.RemainingCycles != 0) != ((control & 1) != 0)))
                    throw new InvalidDataException("Invalid EXI transfer state.");
            }
            for (int slot = 0; slot < 2; slot++)
            {
                int offset = 284 + slot * CardProtocolBytes;
                int position = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
                int address = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
                int programming = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 8));
                if (position < 0 || position > 0x1000000 || address < 0 || programming < 0 || programming > 128 ||
                    BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset + 144)) > 5000 ||
                    data[offset + 15] > 1)
                    throw new InvalidDataException("Invalid GameCube memory card EXI transfer state.");
            }
            channels.CopyTo(Channels);
            for (int slot = 0; slot < 2; slot++)
            {
                Card card = memoryCards[slot];
                int offset = 284 + slot * CardProtocolBytes;
                if (card.Image.Length == 0) continue;
                card.Position = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
                card.Address = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
                card.ProgramBytes = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 8));
                card.Command = data[offset + 12];
                card.Status = data[offset + 13];
                card.Interrupt = data[offset + 14];
                data.AsSpan(offset + 16, 128).CopyTo(card.Page);
                card.BusyCycles = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset + 144));
            }
            data.AsSpan(ChannelStateBytes, 60).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(BASE, 15)));
            data.AsSpan(ChannelStateBytes + 60, 64).CopyTo(RAM.SRAM);
            // A slot whose card came or went since the state was saved: the console sees it change.
            for (int slot = 0; slot < 2; slot++)
                if (data[284 + slot * CardProtocolBytes + 15] != (memoryCards[slot].Image.Length != 0 ? 1 : 0))
                {
                    if (memoryCards[slot].Image.Length != 0) ResetCardProtocol(slot);
                    CardConnection(slot);
                }
            RTC = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(268));
            RTCCycles = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(272));
            // A restored SRAM image must reach persistent storage even when the
            // snapshot originally had no writes pending.
            SRAMDirty = true;
            bool pending = false;
            for (int i = 0; i < 3; i++)
            {
                uint status = RAM.HW_REGS[BASE + i * 5];
                pending |= ((status >> 1) & status & 0x405) != 0;
            }
            if (pending) PI.SetInterrupt(PI.IRQ.EXI);
            else PI.ClearInterrupt(PI.IRQ.EXI);
        }
    }
}
