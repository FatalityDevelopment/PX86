using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCU
    {
        private uint IMS, IST;
        private int latchedLevel;
        private uint latchedVector;
        internal int PendingInterruptLevel => latchedLevel;
        internal uint InterruptMask => IMS;
        internal uint InterruptStatus => IST;
        private uint maskWrites, lastUnmasked;
        internal string MaskMetrics => $"SCU MASK W={maskWrites} LASTOPEN={lastUnmasked:X4}";
        public readonly SCUDSP dsp;

        public SCU()
        {
            dsp = new SCUDSP(this);
        }
        private bool abusAcknowledged;
        private uint timer0Compare, timer0Count;
        private int timer1Cycles;
        private uint timer1Set, timerMode;
        private uint abus0, abus1, abusRefresh, sdramSelect;

        public void Reset()
        {
            ResetDMA();
            dsp.Reset();
            IMS = 0xBFFF;
            maskWrites = lastUnmasked = 0;
            abusAcknowledged = false;
            IST = 0;
            latchedLevel = 0;
            latchedVector = 0;
            timer0Compare = timer0Count = timer1Set = timerMode = 0;
            timer1Cycles = 0;
            abus0 = abus1 = abusRefresh = sdramSelect = 0;
        }

        public void RaiseInterrupt(int bit)
        {
            IST |= 1u << bit;
            if (bit <= 4) SignalDMA(bit);
            else if (bit == 6) SignalDMA(5);
            else if (bit == 13) SignalDMA(6);
            LatchInterrupt();
        }

        public void VBlankOut()
        {
            timer0Count = 0;
            RaiseInterrupt(1);
        }

        public void HBlankIn()
        {
            RaiseInterrupt(2);
            timer0Count = (timer0Count + 1) & 0x3FF;
            bool compare = timer0Count == timer0Compare;
            if ((timerMode & 1) != 0)
            {
                if (compare) RaiseInterrupt(3);
                if (timer1Cycles == 0 && ((timerMode & 0x100) == 0 || compare))
                    timer1Cycles = (int)(timer1Set == 0 ? 512 : timer1Set) * 4;
            }
        }

        public void Advance(int cycles)
        {
            if (timer1Cycles == 0) return;
            timer1Cycles -= cycles;
            if (timer1Cycles <= 0)
            {
                timer1Cycles = 0;
                RaiseInterrupt(4);
            }
        }

        private void LatchInterrupt()
        {
            // Selection drives the current IRL level; it is not an acknowledgement.
            // Keep every source pending until accepted or explicitly cleared.
            uint pending = IST & ~IMS & 0x3FFFu;
            int level = 0;
            uint vector = 0;
            if ((IMS & 0x8000) == 0 && (IST & 0x10000) != 0 && abusAcknowledged)
            {
                level = 7;
                vector = 0x50;
            }
            for (int bit = 0; bit < 14; bit++)
            {
                if ((pending & (1u << bit)) == 0) continue;
                int priority = bit switch
                {
                    0 => 15, 1 => 14, 2 => 13, 3 => 12, 4 => 11,
                    5 => 10, 6 => 9, 7 or 8 => 8, 9 => 6,
                    10 => 6, 11 => 5, 12 => 3, 13 => 2, _ => 0
                };
                if (priority > level)
                {
                    level = priority;
                    vector = (uint)(0x40 + bit);
                }
            }
            latchedLevel = level;
            latchedVector = vector;
        }

        public void GetInterrupt(ref int level, ref uint vector)
        {
            if (latchedLevel > level)
            {
                level = latchedLevel;
                vector = latchedVector;
            }
        }

        public void Acknowledge(uint vector)
        {
            if (latchedLevel == 0 || vector != latchedVector) return;
            // Only vector acquisition consumes the selected interrupt.
            // IMS is software-owned: the SCU never changes it on acquisition.
            IST &= ~(1u << (int)(vector - 0x40));
            if (vector == 0x50) abusAcknowledged = false;
            LatchInterrupt();
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            uint lane = address & 3u;
            if ((lane & (uint)((bits >> 3) - 1)) != 0) return -2;
            uint offset = address & 0xFCu;
            if (offset < 0x80)
            {
                int result = ReadDMA(offset, out value);
                if (result < 0) return result;
            }
            else if (offset < 0x90)
            {
                // DSP ports retain their longword transaction semantics.
                if (bits != 32) return -2;
                return dsp.Read(offset, out value);
            }
            else
            {
                switch (offset)
                {
                    case 0xA4: value = IST; break;
                    case 0xA8: value = abusAcknowledged ? 1u : 0u; break;
                    case 0xC4: value = sdramSelect; break;
                    case 0xC8: value = 0; break;
                    default: return -2;
                }
            }
            // SCU register byte lanes follow the SH2 big-endian bus order.
            if (bits != 32)
                value = (value >> (32 - bits - (int)lane * 8)) & (bits == 8 ? 0xFFu : 0xFFFFu);
            return 0;
        }

        public int Write(uint address, int bits, uint value)
        {
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            uint lane = address & 3u;
            if ((lane & (uint)((bits >> 3) - 1)) != 0) return -2;
            uint offset = address & 0xFCu;
            int shift = 32 - bits - (int)lane * 8;
            uint mask = bits == 32 ? uint.MaxValue : (bits == 8 ? 0xFFu : 0xFFFFu) << shift;
            value = (value << shift) & mask;
            if (offset < 0x80) return WriteDMA(offset, value, mask);
            if (offset < 0x90)
            {
                // DSP ports are longword transactions. Do not perform a destructive
                // read of a DSP port to manufacture the other byte lanes.
                if (bits != 32) return -2;
                return dsp.Write(offset, value);
            }
            switch (offset)
            {
                case 0x90: timer0Compare = ((timer0Compare & ~mask) | value) & 0x3FF; return 0;
                case 0x94: timer1Set = ((timer1Set & ~mask) | value) & 0x1FF; return 0;
                case 0x98:
                    timerMode = ((timerMode & ~mask) | value) & 0x101;
                    if ((timerMode & 1) == 0) timer1Cycles = 0;
                    return 0;
                case 0xA0:
                    IMS = ((IMS & ~mask) | value) & 0xBFFF;
                    maskWrites++;
                    if ((IMS & 0x3FFF) != 0x3FFF) lastUnmasked = IMS;
                    LatchInterrupt();
                    return 0;
                case 0xA4:
                    // IST is clear-on-zero, not an ordinary storage register.
                    // A write cannot set pending bits or clear unwritten lanes.
                    IST &= value | ~mask;
                    LatchInterrupt();
                    return 0;
                case 0xA8:
                    if ((mask & 1) != 0) { abusAcknowledged = (value & 1) != 0; LatchInterrupt(); }
                    return 0;
                case 0xB0: abus0 = (abus0 & ~mask) | value; return 0;
                case 0xB4: abus1 = (abus1 & ~mask) | value; return 0;
                case 0xB8: abusRefresh = (abusRefresh & ~mask) | value; return 0;
                case 0xC4: sdramSelect = ((sdramSelect & ~mask) | value) & 1; return 0;
                default: return -2;
            }
        }
    }
}
