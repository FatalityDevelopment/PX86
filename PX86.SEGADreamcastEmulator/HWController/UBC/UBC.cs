using PX86.SEGADreamcastEmulator.Memory;
using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // User break controller: two channels (A, B) compare instruction fetches or
    // operand accesses against BARA/BARB under the BAMR masks, BBR conditions and
    // (channel B) the BDRB/BDMRB data. A match sets CMFA/CMFB and raises the user
    // break exception (EXPEVT 0x1E0, to DBR when BRCR.UBDE) before the instruction,
    // or after it (PCBA/PCBB, and every operand break) through the interrupt path.
    public sealed unsafe partial class Ubc
    {
        public static Ubc instance = null!;
        private readonly HWController hw;

        public Ubc(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        private uint bara, barb, bdrb, bdmrb;
        private byte bamra, bamrb, basrUbc;
        private ushort bbra, bbrb, brcr;

        public void Reset()
        {
            bara = barb = bdrb = bdmrb = 0;
            bamra = bamrb = basrUbc = 0;
            bbra = bbrb = brcr = 0;
            userBreakPending = false;
            ArmUserBreaks();
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0xFF200000 when bits == 32: value = bara; return 0;
                case 0xFF200004 when bits == 8: value = bamra; return 0;
                case 0xFF200008 when bits == 16: value = bbra; return 0;
                case 0xFF20000C when bits == 32: value = barb; return 0;
                case 0xFF200010 when bits == 8: value = bamrb; return 0;
                case 0xFF200014 when bits == 16: value = bbrb; return 0;
                case 0xFF200018 when bits == 32: value = bdrb; return 0;
                case 0xFF20001C when bits == 32: value = bdmrb; return 0;
                case 0xFF200020 when bits == 16: value = brcr; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int Write(uint address, int bits, uint value)
        {
            switch (address)
            {
                case 0xFF200000 when bits == 32: bara = value; break;
                case 0xFF200004 when bits == 8: bamra = (byte)(value & 0x0F); break;
                case 0xFF200008 when bits == 16: bbra = (ushort)(value & 0x7F); break;
                case 0xFF20000C when bits == 32: barb = value; break;
                case 0xFF200010 when bits == 8: bamrb = (byte)(value & 0x0F); break;
                case 0xFF200014 when bits == 16: bbrb = (ushort)(value & 0x7F); break;
                case 0xFF200018 when bits == 32: bdrb = value; return 0;
                case 0xFF20001C when bits == 32: bdmrb = value; return 0;
                case 0xFF200020 when bits == 16: brcr = (ushort)(value & 0xC4C9); break;
                default: return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            }
            ArmUserBreaks();
            return 0;
        }

        // Pending-interrupt code that stands for "user break after this instruction".
        public const uint UserBreakCode = 0xFFFF01E0u;
        internal bool userBreakPending;
        private readonly List<(int Region, int Index)> userBreakSlots = [];

        // BRCR.UBDE: the handler is entered at DBR instead of VBR + 0x100.
        public bool UserBreakToDBR => (brcr & 1u) != 0;

        // Address bits ignored for BAMR (BAM2 bit 3, BAM1-0 bits 1-0); reserved codes mask all.
        private static readonly uint[] BreakMasks =
            [0u, 0x3FFu, 0xFFFu, 0xFFFFFFFFu, 0, 0, 0, 0, 0xFFFFu, 0xFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu];

        // Arms the decode slots (instruction breaks) and watch pages (operand breaks)
        // for the current UBC settings.
        private void ArmUserBreaks()
        {
            foreach ((int region, int index) in userBreakSlots)
                hw.sh4.RegionXCaches[region][index].UserBreak = 0;
            userBreakSlots.Clear();
            HashSet<int> pages = [];
            for (int ch = 0; ch < 2; ch++)
            {
                ushort bbr = ch == 0 ? bbra : bbrb;
                uint id = (uint)(bbr >> 4) & 3u, rw = (uint)(bbr >> 2) & 3u;
                if (id == 0 || rw == 0) continue;
                uint mask = BreakMasks[(ch == 0 ? bamra : bamrb) & 0x0B];
                uint first = (ch == 0 ? bara : barb) & ~mask, last = first | mask;
                if ((id & 1u) != 0)
                {
                    // Instruction access: every opcode slot the range reaches.
                    for (ulong at = first & ~1u; at <= last; at += 2)
                    {
                        if (!hw.sh4.ExecutionSlot((uint)at, out int region, out int index)) continue;
                        ref byte armed = ref hw.sh4.RegionXCaches[region][index].UserBreak;
                        if (armed == 0) userBreakSlots.Add((region, index));
                        armed = 1;
                    }
                }
                if ((id & 2u) != 0)
                {
                    for (uint page = first >> 12; page <= last >> 12; page++)
                        pages.Add((int)page);
                }
            }
            hw.sh4.tlb.SetWatchPages([.. pages.Order()]);
            hw.sh4.UserBreaksArmed = userBreakSlots.Count != 0;
        }

        private bool BreakAddressMatches(int ch, uint address)
        {
            byte bamr = ch == 0 ? bamra : bamrb;
            uint mask = BreakMasks[bamr & 0x0B];
            if ((((ch == 0 ? bara : barb) ^ address) & ~mask) != 0) return false;
            // BASM = 0: the ASID must also match (meaningful with the MMU on).
            return (bamr & 4u) != 0 || (hw.ccn.mmucr & 1u) == 0 || (ch == 0 ? hw.ccn.basra : hw.ccn.basrb) == (hw.ccn.pteh & 0xFFu);
        }

        // Instruction fetch at an armed slot. 1: break before the instruction (taken
        // now), 2: break after it (pending), 0: no break.
        internal int InstructionBreak(uint pc)
        {
            int result = 0;
            for (int ch = 0; ch < 2; ch++)
            {
                ushort bbr = ch == 0 ? bbra : bbrb;
                if ((((uint)bbr >> 4) & 1u) == 0 || ((uint)bbr >> 2 & 3u) == 0 || !BreakAddressMatches(ch, pc)) continue;
                // Match flag; sequential mode (SEQ) breaks only on B after A.
                brcr |= (ushort)(ch == 0 ? 0x8000 : 0x4000);
                if ((brcr & 8u) != 0 && !(ch == 1 && (brcr & 0x8000u) != 0)) continue;
                bool after = (brcr & (ch == 0 ? 0x400u : 0x40u)) != 0;
                if (!after) return 1;
                result = 2;
            }
            if (result == 2)
            {
                userBreakPending = true;
                hw.intc.CheckInterrupt();
            }
            return result;
        }

        // Operand access on a watched page (after the access completed).
        internal void OperandBreak(uint address, int bits, bool write, uint value)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                ushort bbr = ch == 0 ? bbra : bbrb;
                if ((((uint)bbr >> 5) & 1u) == 0) continue;
                uint rw = (uint)bbr >> 2 & 3u;
                if (rw == 0 || (write ? (rw & 2u) == 0 : (rw & 1u) == 0)) continue;
                uint size = ((uint)bbr & 3u) | ((uint)bbr >> 4 & 4u);
                if (size != 0 && size != (bits switch { 8 => 1u, 16 => 2u, 32 => 3u, _ => 4u })) continue;
                if (!BreakAddressMatches(ch, address)) continue;
                // Channel B data condition (BRCR.DBEB).
                if (ch == 1 && (brcr & 0x80u) != 0 && ((value ^ bdrb) & ~bdmrb) != 0) continue;
                brcr |= (ushort)(ch == 0 ? 0x8000 : 0x4000);
                if ((brcr & 8u) != 0 && !(ch == 1 && (brcr & 0x8000u) != 0)) continue;
                userBreakPending = true;
                hw.intc.CheckInterrupt();
            }
        }
        }
}
