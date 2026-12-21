using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class SI
    {
        public static void Advance(ulong cycles)
        {
            if (RemainingCycles != 0)
            {
                if (cycles < RemainingCycles)
                    RemainingCycles -= cycles;
                else
                {
                    RemainingCycles = 0;
                    Controller.SyncPads(Controllers);
                    int channel = (int)((TransferControl >> 1) & 3);
                    Controller controller = Controllers[channel];
                    uint output = (TransferControl >> 16) & 127;
                    uint input = (TransferControl >> 8) & 127;
                    if (input == 0) input = 128;
                    int length = 0;
                    Span<byte> response = stackalloc byte[10];
                    if (controller.Connected)
                    {
                        switch (TransferCommand >> 24)
                        {
                            case 0x00: case 0xFF:
                                if (channel == 0 && SystemMetrics.Enabled) SystemMetrics.SiStatusReads++;
                                if (output != 1) break;
                                if ((TransferCommand >> 24) == 0xFF)
                                {
                                    controller.Mode = 3;
                                    controller.Motor = 0;
                                    controller.OriginPending = 1;
                                    controller.Origin = unchecked((ulong)Volatile.Read(ref controller.State)) & 0x0000FFFFFFFFFFFF;
                                }
                                response[0] = 0x09; response[1] = 0;
                                response[2] = (byte)(controller.Mode | (controller.Motor << 3) | (controller.OriginPending << 5));
                                length = 3;
                                break;
                            case 0x40:
                                if (channel == 0 && SystemMetrics.Enabled) SystemMetrics.SiDirectReads++;
                                if (output != 3) break;
                                controller.Mode = (TransferCommand >> 16) & 7;
                                controller.Motor = (TransferCommand >> 8) & 3;
                                controller.Read(out uint high, out uint low);
                                long acknowledged = unchecked((long)((ulong)(high & 0xFFFF0000u) << 32));
                                Interlocked.And(ref controller.PendingButtons, ~acknowledged);
                                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(response, high);
                                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(response[4..], low);
                                length = 8;
                                break;
                            case 0x41: case 0x42:
                                if (output != ((TransferCommand >> 24) == 0x41 ? 1 : 3)) break;
                                if ((TransferCommand >> 24) == 0x42)
                                    controller.Origin = unchecked((ulong)Volatile.Read(ref controller.State)) & 0x0000FFFFFFFFFFFF;
                                controller.OriginPending = 0;
                                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(response, controller.Origin | 0x0080000000000000);
                                response[8] = response[9] = 0;
                                length = 10;
                                break;
                        }
                    }
                    uint error = length == 0 ? 8u : input > length ? 1u : input < length ? 2u : 0;
                    for (int i = 0; i < Math.Min(input, length); i++)
                    {
                        int shift = (3 - (i & 3)) * 8;
                        int index = BUFFER + i / 4;
                        RAM.HW_REGS[index] = (RAM.HW_REGS[index] & ~(255u << shift)) | ((uint)response[i] << shift);
                    }
                    RAM.HW_REGS[STATUS] |= error << ((3 - channel) * 8);
                    RAM.HW_REGS[CONTROL] = (RAM.HW_REGS[CONTROL] & ~0x20000001u) |
                        0x80000000 | (error != 0 ? 0x20000000u : 0);
                }
            }

            uint poll = RAM.HW_REGS[POLL];
            if (VI.Fields != PollField)
            {
                PollField = VI.Fields;
                PollCount = 0;
                PollCycles = 0;
                // Output registers with VBCPY enabled are latched on vblank,
                // not at the earlier guest write to SICnOUTBUF.
                uint deferred = RAM.HW_REGS[POLL];
                for (int channel = 0; channel < 4; channel++)
                {
                    uint pending = 0x10000000u >> (channel * 8);
                    if ((deferred & (0x08u >> channel)) != 0 &&
                        (RAM.HW_REGS[STATUS] & pending) != 0)
                        CopyOutput(channel);
                }
            }
            if ((poll & 0xF0) != 0)
            {
                uint halfWidth = RAM.HW_REGS[VI.HORIZONTAL0] & 0x3FF;
                if (halfWidth == 0) halfWidth = 429;
                ulong lineCycles = halfWidth * ((RAM.HW_REGS[VI.CLOCK] & 0x10000) != 0 ? 36UL : 72UL);
                ulong interval = Math.Max(7u, (poll >> 16) & 0x3FF) * lineCycles;
                PollCycles += cycles;
                if (SystemMetrics.Enabled)
                {
                    SystemMetrics.SiIntervalCycles = interval;
                    if (PollCycles > SystemMetrics.SiPeakPollCycles)
                        SystemMetrics.SiPeakPollCycles = PollCycles;
                }
                while (PollCycles >= interval)
                {
                    PollCycles -= interval;
                    if (PollCount >= ((poll >> 8) & 255)) continue;
                    PollCount++;
                    Controller.SyncPads(Controllers);
                    for (int channel = 0; channel < 4; channel++)
                    {
                        if ((poll & (0x80u >> channel)) == 0) continue;
                        Controller controller = Controllers[channel];
                        int index = BASE + channel * 3;
                        int shift = (3 - channel) * 8;
                        if (controller.Connected)
                        {
                            controller.Read(out uint high, out uint low);
                            PublishInput(channel, high, low);
                            if (channel == 0 && SystemMetrics.Enabled) SystemMetrics.SiAutoPolls++;
                        }
                        else
                        {
                            RAM.HW_REGS[index + 1] |= 0xC0000000;
                            RAM.HW_REGS[STATUS] |= 8u << shift;
                        }
                    }
                }
            }
            else PollCycles = 0;

            uint control = RAM.HW_REGS[CONTROL];
            if ((RAM.HW_REGS[STATUS] & 0x20202020) != 0) control |= 0x10000000;
            else control &= ~0x10000000u;
            RAM.HW_REGS[CONTROL] = control;
            if (((control >> 1) & control & 0x48000000) != 0) PI.SetInterrupt(PI.IRQ.SI);
            else PI.ClearInterrupt(PI.IRQ.SI);
        }
    }
}
