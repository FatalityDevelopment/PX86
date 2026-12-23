using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class EXI
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Channel
        {
            public ulong RemainingCycles;
            public uint Command;
            public uint CommandBytes;
            public uint Offset;
            public uint Control;
            public uint Data;
            public uint Address;
            public uint Length;
            public uint Device;
            public uint Clock;
            public uint RTC;
        }

        public static readonly Channel[] Channels = new Channel[3];
        public static uint RTC = unchecked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 946684800));
        public static ulong RTCCycles;
        public static bool SRAMDirty;
        public static bool IPLLoaded;
        public static string LastError = string.Empty;
        public static void Reset()
        {
            Array.Clear(Channels);
            Array.Clear(RAM.HW_REGS, BASE, 15);
            for (int slot = 0; slot < 2; slot++)
            {
                if (memoryCards[slot].Next is { } card)
                {
                    memoryCards[slot] = card;
                    SetCardFlashID(slot);
                }
                ResetCardProtocol(slot);
                if (memoryCards[slot].Image.Length != 0) RAM.HW_REGS[BASE + slot * 5] |= 0x1000u;
            }
            PI.ClearInterrupt(PI.IRQ.EXI);
            LastError = string.Empty;
        }

        public static void WriteStatus(int channel, uint value)
        {
            int index = BASE + channel * 5;
            uint old = RAM.HW_REGS[index];
            uint writable = channel == 0 ? 0x27F5u : channel == 1 ? 0x07F5u : 0x00F5u;
            RAM.HW_REGS[index] = (old & ~writable & ~(value & 0x80A)) | (value & writable);
            if (((old ^ value) & 0x380) != 0)
            {
                if (channel < 2)
                {
                    if ((old & 0x380) == 0x80) CardSelect(channel, false);
                    if ((value & 0x380) == 0x80) CardSelect(channel, true);
                }
                Channels[channel].Command = 0;
                Channels[channel].CommandBytes = 0;
                Channels[channel].Offset = 0;
                Channels[channel].RTC = RTC;
            }
            // Each channel's enable must be paired with its own pending bit.
            bool pending = false;
            for (int i = 0; i < 3; i++)
            {
                uint status = RAM.HW_REGS[BASE + i * 5];
                pending |= ((status >> 1) & status & 0x405) != 0;
            }
            if (pending) PI.SetInterrupt(PI.IRQ.EXI);
            else PI.ClearInterrupt(PI.IRQ.EXI);
        }

        public static void StartTransfer(int channel, uint value)
        {
            int index = BASE + channel * 5;
            ref Channel state = ref Channels[channel];
            if (state.RemainingCycles != 0)
                return;
            RAM.HW_REGS[index + CONTROL] = value & 0x3F;
            if ((value & 1) == 0)
                return;
            state.Control = value & 0x3F;
            state.Address = RAM.HW_REGS[index + DMA_ADDRESS];
            state.Length = (value & 2) != 0 ? RAM.HW_REGS[index + DMA_LENGTH] : ((value >> 4) & 3) + 1;
            state.Data = RAM.HW_REGS[index + DATA];
            state.Device = RAM.HW_REGS[index] & 0x380;
            state.Clock = Math.Min((RAM.HW_REGS[index] >> 4) & 7, 5);
            // EXI clock divisors: 1.0125 MHz through 32.4 MHz, 8 bits per byte.
            state.RemainingCycles = Math.Max(1UL, (ulong)state.Length * 8 * 480 >> (int)state.Clock);
        }
    }
}
