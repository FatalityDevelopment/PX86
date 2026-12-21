namespace PX86.SEGADreamcastEmulator.HWController
{
    // Four-channel DMA controller. Auto-request transfers run to completion when
    // started; channel 2 is driven by Holly's DDT path (SB_C2DST).
    public sealed unsafe partial class Dmac
    {
        public static Dmac instance = null!;
        private readonly HWController hw;

        public Dmac(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        private readonly uint[] sar = new uint[4];
        private readonly uint[] dar = new uint[4];
        private readonly uint[] dmatcr = new uint[4];
        internal readonly uint[] chcr = new uint[4];
        internal uint dmaor;

        public void Reset()
        {
            Array.Clear(sar); Array.Clear(dar); Array.Clear(dmatcr); Array.Clear(chcr);
            dmaor = 0;
        }


        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            uint offset = address - 0xFFA00000u;
            if (offset == 0x40) { value = dmaor; return 0; }
            if (offset >= 0x40) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            int ch = (int)(offset >> 4);
            switch (offset & 0xF)
            {
                case 0x0: value = sar[ch]; return 0;
                case 0x4: value = dar[ch]; return 0;
                case 0x8: value = dmatcr[ch]; return 0;
                case 0xC: value = chcr[ch]; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            if (bits != 32) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            uint offset = address - 0xFFA00000u;
            if (offset == 0x40)
            {
                // NMIF/AE: write 0 clears.
                dmaor = (value & 0x8307u & ~6u) | (dmaor & value & 6u);
                hw.intc.CheckInterrupt();
                return StartAutoRequests();
            }
            if (offset >= 0x40) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            int ch = (int)(offset >> 4);
            switch (offset & 0xF)
            {
                case 0x0: sar[ch] = value & 0x1FFFFFFFu; return 0;
                case 0x4: dar[ch] = value & 0x1FFFFFFFu; return 0;
                case 0x8: dmatcr[ch] = value & 0x00FFFFFFu; return 0;
                case 0xC:
                    // TE: write 0 clears.
                    chcr[ch] = (value & ~2u) | (chcr[ch] & value & 2u);
                    hw.intc.CheckInterrupt();
                    return StartAutoRequests();
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }

        private int StartAutoRequests()
        {
            for (int ch = 0; ch < 4; ch++)
            {
                if (!((dmaor & 7u) == 1u && (chcr[ch] & 3u) == 1u)) continue;
                // Auto request (4-6) and the SCI/SCIF transmitters (8, 0xA: always ready to
                // take data) run now. External DREQ, the receivers and TMU2 capture are
                // not connected on this board, so those channels wait without a request;
                // channel 2 DDT (2) is started by Holly.
                uint rs = (chcr[ch] >> 8) & 0xF;
                if (rs is 4 or 5 or 6 or 8 or 0xA)
                {
                    int result = RunChannel(ch, 0);
                    if (result < 0) return result;
                }
            }
            return 0;
        }

        // Run the channel to completion. destinationOverride != 0 is the DDT target
        // supplied by the external requester (Holly channel 2).
        internal int RunChannel(int ch, uint destinationOverride)
        {
            int unit = (((int)(chcr[ch] >> 4) & 7) switch { 0 => 8, 1 => 1, 2 => 2, 3 => 4, 4 => 32, _ => 0 });
            if (unit == 0)
            {
                // A reserved transfer size is an address error: DMAOR.AE stops every channel.
                dmaor |= 4u;
                hw.intc.CheckInterrupt();
                return 0;
            }
            uint count = dmatcr[ch] == 0 ? 0x01000000u : dmatcr[ch];
            uint sm = (chcr[ch] >> 12) & 3, dm = (chcr[ch] >> 14) & 3;
            uint src = sar[ch], dst = destinationOverride != 0 ? destinationOverride : dar[ch];
            int words = Math.Max(1, unit / 4);
            if (unit >= 4 && sm == 1 && (destinationOverride != 0 || dm == 1) && count <= 0x00800000u)
            {
                // Both sides advance: one run over the bus.
                uint bytes = count * (uint)unit;
                int moved = hw.sh4.tlb.Transfer(src & 0x1FFFFFFFu, dst & 0x1FFFFFFFu, bytes);
                if (moved < 0) return hw.Fail($"DMAC channel {ch} from {src:X8} to {dst:X8} ({bytes:X} bytes) failed ({moved}).");
                src += bytes;
                dst += bytes;
                count = 0;
            }
            for (uint n = 0; n < count; n++)
            {
                for (int w = 0; w < words; w++)
                {
                    int width = unit >= 4 ? 32 : unit * 8;
                    uint offset = (uint)(w * 4);
                    int r = hw.sh4.tlb.Bus_Read(0xA0000000u | (src + offset), width, out uint data);
                    if (r < 0) return hw.Fail($"DMAC channel {ch} read from {src + offset:X8} failed ({r}).");
                    uint target = dst + offset;
                    r = hw.sh4.tlb.Bus_Write(0xA0000000u | target, width, data);
                    if (r < 0) return hw.Fail($"DMAC channel {ch} write to {target:X8} failed ({r}).");
                }
                src += (sm switch { 1 => (uint)unit, 2 => (uint)-unit, _ => 0u });
                if (destinationOverride == 0) dst += (dm switch { 1 => (uint)unit, 2 => (uint)-unit, _ => 0u });
                else dst += (uint)unit;
            }
            sar[ch] = src;
            if (destinationOverride == 0) dar[ch] = dst;
            dmatcr[ch] = 0;
            chcr[ch] |= 2u;
            hw.intc.CheckInterrupt();
            return 0;
        }

        // Holly channel-2 request: the DMAC must be programmed for external DDT.
        internal int StartChannel2(uint destination, uint length, out uint transferred)
        {
            transferred = 0;
            if ((dmaor & 0x8007u) != 0x8001u || (chcr[2] & 3u) != 1u)
                return hw.Fail($"Holly channel-2 DMA started with DMAC not ready (DMAOR={dmaor:X8} CHCR2={chcr[2]:X8}).");
            uint units = dmatcr[2];
            transferred = units * 32u;
            if ((chcr[2] & 0x70u) != 0x40u)
                return hw.Fail($"Holly channel-2 DMA needs 32-byte units (CHCR2={chcr[2]:X8}).");
            if (length != 0 && length < transferred) transferred = length;
            dmatcr[2] = transferred / 32u;
            return RunChannel(2, destination);
        }
        }
}
