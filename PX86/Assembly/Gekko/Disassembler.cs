using System;
using System.Runtime.CompilerServices;
namespace PX86
{
    public static unsafe partial class Gekko
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(uint word)
        {
            int op = (int)(word >> 26), x = (int)((word >> 1) & 1023);
            byte entry;
            switch (op)
            {
                case 4:
                    entry = XO4Ptr[x];
                    if (entry == 0) entry = Paired6Ptr[x & 63];
                    if (entry == 0) entry = Paired5Ptr[x & 31];
                    break;
                case 19: entry = XO19Ptr[x]; break;
                case 31:
                    entry = XO31Ptr[x];
                    break;
                case 59:
                    entry = XO59Ptr[x];
                    if (entry == 0) entry = FloatingSingle5Ptr[x & 31];
                    break;
                case 63:
                    entry = XO63Ptr[x];
                    if (entry == 0) entry = Floating5Ptr[x & 31];
                    break;
                default: entry = PrimaryPtr[op]; break;
            }
            return entry - 1;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FetchRegs(uint word, int index, ICacheEntry* icache)
        {
            if ((uint)index >= InstructionCount || icache == null) return INVALID;
            icache->Index = (ushort)index; icache->Width = 4; icache->Mode = (byte)(word >> 26);
            icache->Raw32 = word;
            icache->Rd = (byte)((word >> 21) & 31); icache->Ra = (byte)((word >> 16) & 31); icache->Rb = (byte)((word >> 11) & 31);
            icache->Rc = (byte)((word >> 6) & 31);
            icache->Immediate = (ushort)word; icache->Displacement = unchecked((short)word);
            icache->BranchOffset = word & 0x03FFFFFCu;
            icache->AA = (byte)((word >> 1) & 1); icache->LK = (byte)(word & 1);
            icache->OE = (byte)((word >> 10) & 1); icache->Record = (byte)(word & 1);
            icache->W = (byte)((word >> 15) & 1); icache->GQR = (byte)((word >> 12) & 7);
            icache->BO = (byte)((word >> 21) & 31); icache->BI = (byte)((word >> 16) & 31);
            icache->SPR = (ushort)(((word >> 16) & 31) | ((word >> 6) & 992));
            icache->SH = (byte)((word >> 11) & 31); icache->MB = (byte)((word >> 6) & 31); icache->ME = (byte)((word >> 1) & 31);
            icache->FC = (byte)((word >> 6) & 31); icache->FE = (byte)((word >> 11) & 31); icache->FF = (byte)((word >> 16) & 31);
            icache->Flags = word & 0x7FF;
            icache->Reserved0 = 0; icache->Reserved1 = 0;
            return 4;
        }
        private static readonly AssemblyForm[] TextForms =
        [
            new() { Index = 7, Value = 0x7C0001D4u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ADDME" },
            new() { Index = 36, Value = 0x100007ECu, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "DCBZ_L" },
            new() { Index = 39, Value = 0x7C00026Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ECIWX" },
            new() { Index = 40, Value = 0x7C00036Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ECOWX" },
            new() { Index = 41, Value = 0x7C0006ACu, Mask = 0xFC0007FEu, Mode = "NO", Syntax = "EIEIO" },
            new() { Index = 91, Value = 0x7C0002EEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LHAUX" },
            new() { Index = 109, Value = 0x7C000400u, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MCRXR" },
            new() { Index = 114, Value = 0x7C0004A6u, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MFSR" },
            new() { Index = 115, Value = 0x7C000526u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "MFSRIN" },
            new() { Index = 116, Value = 0x7C0002E6u, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MFTB" },
            new() { Index = 199, Value = 0x7C00036Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STHUX" },
            new() { Index = 217, Value = 0x7C000264u, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "TLBIE" },
            new() { Index = 218, Value = 0x7C00046Cu, Mask = 0xFC0007FEu, Mode = "NO", Syntax = "TLBSYNC" },
            new() { Index = 220, Value = 0x0C000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "TWI" },
            new() { Index = 128, Value = 0x1C000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "MULLI" },
            new() { Index = 213, Value = 0x20000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "SUBFIC" },
            new() { Index = 20, Value = 0x28000000u, Mask = 0xFC000000u, Mode = "CMP", Syntax = "CMPLI" },
            new() { Index = 18, Value = 0x2C000000u, Mask = 0xFC000000u, Mode = "CMP", Syntax = "CMPI" },
            new() { Index = 4, Value = 0x30000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ADDIC" },
            new() { Index = 5, Value = 0x34000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ADDIC." },
            new() { Index = 3, Value = 0x38000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ADDI" },
            new() { Index = 6, Value = 0x3C000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ADDIS" },
            new() { Index = 14, Value = 0x40000000u, Mask = 0xFC000000u, Mode = "BC", Syntax = "BC" },
            new() { Index = 178, Value = 0x44000002u, Mask = 0xFC000002u, Mode = "NO", Syntax = "SC" },
            new() { Index = 13, Value = 0x48000000u, Mask = 0xFC000000u, Mode = "B", Syntax = "B" },
            new() { Index = 175, Value = 0x50000000u, Mask = 0xFC000000u, Mode = "RAW", Syntax = "RLWIMI" },
            new() { Index = 176, Value = 0x54000000u, Mask = 0xFC000000u, Mode = "RAW", Syntax = "RLWINM" },
            new() { Index = 177, Value = 0x5C000000u, Mask = 0xFC000000u, Mode = "RAW", Syntax = "RLWNM" },
            new() { Index = 135, Value = 0x60000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ORI" },
            new() { Index = 136, Value = 0x64000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ORIS" },
            new() { Index = 222, Value = 0x68000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "XORI" },
            new() { Index = 223, Value = 0x6C000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "XORIS" },
            new() { Index = 11, Value = 0x70000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ANDI." },
            new() { Index = 12, Value = 0x74000000u, Mask = 0xFC000000u, Mode = "D", Syntax = "ANDIS." },
            new() { Index = 103, Value = 0x80000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LWZ" },
            new() { Index = 104, Value = 0x84000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LWZU" },
            new() { Index = 77, Value = 0x88000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LBZ" },
            new() { Index = 78, Value = 0x8C000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LBZU" },
            new() { Index = 204, Value = 0x90000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STW" },
            new() { Index = 207, Value = 0x94000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STWU" },
            new() { Index = 183, Value = 0x98000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STB" },
            new() { Index = 184, Value = 0x9C000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STBU" },
            new() { Index = 94, Value = 0xA0000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LHZ" },
            new() { Index = 95, Value = 0xA4000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LHZU" },
            new() { Index = 89, Value = 0xA8000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LHA" },
            new() { Index = 90, Value = 0xAC000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LHAU" },
            new() { Index = 196, Value = 0xB0000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STH" },
            new() { Index = 198, Value = 0xB4000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STHU" },
            new() { Index = 98, Value = 0xB8000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LMW" },
            new() { Index = 201, Value = 0xBC000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STMW" },
            new() { Index = 85, Value = 0xC0000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LFS" },
            new() { Index = 86, Value = 0xC4000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LFSU" },
            new() { Index = 81, Value = 0xC8000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LFD" },
            new() { Index = 82, Value = 0xCC000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "LFDU" },
            new() { Index = 192, Value = 0xD0000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STFS" },
            new() { Index = 193, Value = 0xD4000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STFSU" },
            new() { Index = 187, Value = 0xD8000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STFD" },
            new() { Index = 188, Value = 0xDC000000u, Mask = 0xFC000000u, Mode = "MEM", Syntax = "STFDU" },
            new() { Index = 137, Value = 0xE0000000u, Mask = 0xFC000000u, Mode = "Q", Syntax = "PSQ_L" },
            new() { Index = 138, Value = 0xE4000000u, Mask = 0xFC000000u, Mode = "Q", Syntax = "PSQ_LU" },
            new() { Index = 141, Value = 0xF0000000u, Mask = 0xFC000000u, Mode = "Q", Syntax = "PSQ_ST" },
            new() { Index = 142, Value = 0xF4000000u, Mask = 0xFC000000u, Mode = "Q", Syntax = "PSQ_STU" },
            new() { Index = 107, Value = 0x4C000000u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "MCRF" },
            new() { Index = 16, Value = 0x4C000020u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "BCLR" },
            new() { Index = 26, Value = 0x4C000042u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRNOR" },
            new() { Index = 174, Value = 0x4C000064u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "RFI" },
            new() { Index = 23, Value = 0x4C000102u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRANDC" },
            new() { Index = 76, Value = 0x4C00012Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ISYNC" },
            new() { Index = 29, Value = 0x4C000182u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRXOR" },
            new() { Index = 25, Value = 0x4C0001C2u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRNAND" },
            new() { Index = 22, Value = 0x4C000202u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRAND" },
            new() { Index = 24, Value = 0x4C000242u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CREQV" },
            new() { Index = 28, Value = 0x4C000342u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CRORC" },
            new() { Index = 27, Value = 0x4C000382u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "CROR" },
            new() { Index = 15, Value = 0x4C000420u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "BCCTR" },
            new() { Index = 17, Value = 0x7C000000u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "CMP" },
            new() { Index = 219, Value = 0x7C000008u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "TW" },
            new() { Index = 211, Value = 0x7C000010u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SUBFC" },
            new() { Index = 1, Value = 0x7C000014u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ADDC" },
            new() { Index = 127, Value = 0x7C000016u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MULHWU" },
            new() { Index = 110, Value = 0x7C000026u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "MFCR" },
            new() { Index = 101, Value = 0x7C000028u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LWARX" },
            new() { Index = 106, Value = 0x7C00002Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LWZX" },
            new() { Index = 179, Value = 0x7C000030u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SLW" },
            new() { Index = 21, Value = 0x7C000034u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "CNTLZW" },
            new() { Index = 9, Value = 0x7C000038u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "AND" },
            new() { Index = 19, Value = 0x7C000040u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "CMPL" },
            new() { Index = 210, Value = 0x7C000050u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SUBF" },
            new() { Index = 32, Value = 0x7C00006Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBST" },
            new() { Index = 105, Value = 0x7C00006Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LWZUX" },
            new() { Index = 10, Value = 0x7C000078u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ANDC" },
            new() { Index = 126, Value = 0x7C000096u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MULHW" },
            new() { Index = 112, Value = 0x7C0000A6u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "MFMSR" },
            new() { Index = 80, Value = 0x7C0000AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LBZX" },
            new() { Index = 131, Value = 0x7C0000D0u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "NEG" },
            new() { Index = 79, Value = 0x7C0000EEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LBZUX" },
            new() { Index = 132, Value = 0x7C0000F8u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "NOR" },
            new() { Index = 212, Value = 0x7C000110u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SUBFE" },
            new() { Index = 2, Value = 0x7C000114u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ADDE" },
            new() { Index = 117, Value = 0x7C000120u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MTCRF" },
            new() { Index = 122, Value = 0x7C000124u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MTMSR" },
            new() { Index = 206, Value = 0x7C00012Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STWCX." },
            new() { Index = 209, Value = 0x7C00012Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STWX" },
            new() { Index = 208, Value = 0x7C00016Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STWUX" },
            new() { Index = 215, Value = 0x7C000190u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SUBFZE" },
            new() { Index = 8, Value = 0x7C000194u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ADDZE" },
            new() { Index = 124, Value = 0x7C0001A4u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MTSR" },
            new() { Index = 186, Value = 0x7C0001AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STBX" },
            new() { Index = 214, Value = 0x7C0001D0u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SUBFME" },
            new() { Index = 129, Value = 0x7C0001D6u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MULLW" },
            new() { Index = 125, Value = 0x7C0001E4u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MTSRIN" },
            new() { Index = 185, Value = 0x7C0001EEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STBUX" },
            new() { Index = 0, Value = 0x7C000214u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ADD" },
            new() { Index = 33, Value = 0x7C00022Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBT" },
            new() { Index = 97, Value = 0x7C00022Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LHZX" },
            new() { Index = 42, Value = 0x7C000238u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "EQV" },
            new() { Index = 96, Value = 0x7C00026Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LHZUX" },
            new() { Index = 221, Value = 0x7C000278u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "XOR" },
            new() { Index = 113, Value = 0x7C0002A6u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MFSPR" },
            new() { Index = 92, Value = 0x7C0002AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LHAX" },
            new() { Index = 200, Value = 0x7C00032Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STHX" },
            new() { Index = 134, Value = 0x7C000338u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ORC" },
            new() { Index = 182, Value = 0x7C000430u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SRW" },
            new() { Index = 180, Value = 0x7C000630u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SRAW" },
            new() { Index = 181, Value = 0x7C000670u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SRAWI" },
            new() { Index = 44, Value = 0x7C000734u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "EXTSH" },
            new() { Index = 43, Value = 0x7C000774u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "EXTSB" },
            new() { Index = 75, Value = 0x7C0007ACu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "ICBI" },
            new() { Index = 35, Value = 0x7C0007ECu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBZ" },
            new() { Index = 133, Value = 0x7C000378u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "OR" },
            new() { Index = 123, Value = 0x7C0003A6u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "MTSPR" },
            new() { Index = 31, Value = 0x7C0003ACu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBI" },
            new() { Index = 130, Value = 0x7C0003B8u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "NAND" },
            new() { Index = 216, Value = 0x7C0004ACu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "SYNC" },
            new() { Index = 38, Value = 0x7C000396u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DIVWU" },
            new() { Index = 37, Value = 0x7C0003D6u, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DIVW" },
            new() { Index = 191, Value = 0x7C0007AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STFIWX" },
            new() { Index = 88, Value = 0x7C00042Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LFSX" },
            new() { Index = 87, Value = 0x7C00046Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LFSUX" },
            new() { Index = 84, Value = 0x7C0004AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LFDX" },
            new() { Index = 83, Value = 0x7C0004EEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LFDUX" },
            new() { Index = 195, Value = 0x7C00052Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STFSX" },
            new() { Index = 194, Value = 0x7C00056Eu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STFSUX" },
            new() { Index = 190, Value = 0x7C0005AEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STFDX" },
            new() { Index = 189, Value = 0x7C0005EEu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STFDUX" },
            new() { Index = 30, Value = 0x7C0000ACu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBF" },
            new() { Index = 34, Value = 0x7C0001ECu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "DCBTST" },
            new() { Index = 100, Value = 0x7C00042Au, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LSWX" },
            new() { Index = 203, Value = 0x7C00052Au, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STSWX" },
            new() { Index = 99, Value = 0x7C0004AAu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LSWI" },
            new() { Index = 202, Value = 0x7C0005AAu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STSWI" },
            new() { Index = 102, Value = 0x7C00042Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LWBRX" },
            new() { Index = 205, Value = 0x7C00052Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STWBRX" },
            new() { Index = 93, Value = 0x7C00062Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "LHBRX" },
            new() { Index = 197, Value = 0x7C00072Cu, Mask = 0xFC0007FEu, Mode = "X", Syntax = "STHBRX" },
            new() { Index = 53, Value = 0xEC000024u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FDIVS" },
            new() { Index = 74, Value = 0xEC000028u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FSUBS" },
            new() { Index = 47, Value = 0xEC00002Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FADDS" },
            new() { Index = 72, Value = 0xEC00002Cu, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "FSQRTS" },
            new() { Index = 67, Value = 0xEC000030u, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "FRES" },
            new() { Index = 60, Value = 0xEC000032u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMULS" },
            new() { Index = 58, Value = 0xEC000038u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMSUBS" },
            new() { Index = 55, Value = 0xEC00003Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMADDS" },
            new() { Index = 66, Value = 0xEC00003Cu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FNMSUBS" },
            new() { Index = 64, Value = 0xEC00003Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FNMADDS" },
            new() { Index = 49, Value = 0xFC000000u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "FCMPU" },
            new() { Index = 68, Value = 0xFC000018u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FRSP" },
            new() { Index = 50, Value = 0xFC00001Cu, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FCTIW" },
            new() { Index = 51, Value = 0xFC00001Eu, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FCTIWZ" },
            new() { Index = 52, Value = 0xFC000024u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FDIV" },
            new() { Index = 73, Value = 0xFC000028u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FSUB" },
            new() { Index = 46, Value = 0xFC00002Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FADD" },
            new() { Index = 71, Value = 0xFC00002Cu, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "FSQRT" },
            new() { Index = 70, Value = 0xFC00002Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FSEL" },
            new() { Index = 59, Value = 0xFC000032u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMUL" },
            new() { Index = 69, Value = 0xFC000034u, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "FRSQRTE" },
            new() { Index = 57, Value = 0xFC000038u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMSUB" },
            new() { Index = 54, Value = 0xFC00003Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FMADD" },
            new() { Index = 65, Value = 0xFC00003Cu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FNMSUB" },
            new() { Index = 63, Value = 0xFC00003Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "FNMADD" },
            new() { Index = 48, Value = 0xFC000040u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "FCMPO" },
            new() { Index = 62, Value = 0xFC000050u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FNEG" },
            new() { Index = 56, Value = 0xFC000090u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FMR" },
            new() { Index = 61, Value = 0xFC000110u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FNABS" },
            new() { Index = 45, Value = 0xFC000210u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "FABS" },
            new() { Index = 111, Value = 0xFC00048Eu, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "MFFS" },
            new() { Index = 120, Value = 0xFC00058Eu, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MTFSF" },
            new() { Index = 118, Value = 0xFC00008Cu, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MTFSB0" },
            new() { Index = 119, Value = 0xFC00004Cu, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MTFSB1" },
            new() { Index = 121, Value = 0xFC00010Cu, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MTFSFI" },
            new() { Index = 108, Value = 0xFC000080u, Mask = 0xFC0007FEu, Mode = "RAW", Syntax = "MCRFS" },
            new() { Index = 149, Value = 0x10000000u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "PS_CMPU0" },
            new() { Index = 147, Value = 0x10000040u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "PS_CMPO0" },
            new() { Index = 150, Value = 0x10000080u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "PS_CMPU1" },
            new() { Index = 148, Value = 0x100000C0u, Mask = 0xFC0007FEu, Mode = "CMP", Syntax = "PS_CMPO1" },
            new() { Index = 165, Value = 0x10000050u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "PS_NEG" },
            new() { Index = 159, Value = 0x10000090u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "PS_MR" },
            new() { Index = 164, Value = 0x10000110u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "PS_NABS" },
            new() { Index = 145, Value = 0x10000210u, Mask = 0xFC0007FEu, Mode = "SINGLE", Syntax = "PS_ABS" },
            new() { Index = 155, Value = 0x10000420u, Mask = 0xFC0007FEu, Mode = "F", Syntax = "PS_MERGE00" },
            new() { Index = 156, Value = 0x10000460u, Mask = 0xFC0007FEu, Mode = "F", Syntax = "PS_MERGE01" },
            new() { Index = 157, Value = 0x100004A0u, Mask = 0xFC0007FEu, Mode = "F", Syntax = "PS_MERGE10" },
            new() { Index = 158, Value = 0x100004E0u, Mask = 0xFC0007FEu, Mode = "F", Syntax = "PS_MERGE11" },
            new() { Index = 140, Value = 0x1000000Cu, Mask = 0xFC00007Eu, Mode = "QX", Syntax = "PSQ_LX" },
            new() { Index = 144, Value = 0x1000000Eu, Mask = 0xFC00007Eu, Mode = "QX", Syntax = "PSQ_STX" },
            new() { Index = 139, Value = 0x1000004Cu, Mask = 0xFC00007Eu, Mode = "QX", Syntax = "PSQ_LUX" },
            new() { Index = 143, Value = 0x1000004Eu, Mask = 0xFC00007Eu, Mode = "QX", Syntax = "PSQ_STUX" },
            new() { Index = 172, Value = 0x10000014u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_SUM0" },
            new() { Index = 173, Value = 0x10000016u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_SUM1" },
            new() { Index = 162, Value = 0x10000018u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MULS0" },
            new() { Index = 163, Value = 0x1000001Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MULS1" },
            new() { Index = 153, Value = 0x1000001Cu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MADDS0" },
            new() { Index = 154, Value = 0x1000001Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MADDS1" },
            new() { Index = 151, Value = 0x10000024u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_DIV" },
            new() { Index = 171, Value = 0x10000028u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_SUB" },
            new() { Index = 146, Value = 0x1000002Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_ADD" },
            new() { Index = 170, Value = 0x1000002Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_SEL" },
            new() { Index = 168, Value = 0x10000030u, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "PS_RES" },
            new() { Index = 161, Value = 0x10000032u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MUL" },
            new() { Index = 169, Value = 0x10000034u, Mask = 0xFC00003Eu, Mode = "SINGLE", Syntax = "PS_RSQRTE" },
            new() { Index = 160, Value = 0x10000038u, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MSUB" },
            new() { Index = 152, Value = 0x1000003Au, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_MADD" },
            new() { Index = 167, Value = 0x1000003Cu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_NMSUB" },
            new() { Index = 166, Value = 0x1000003Eu, Mask = 0xFC00003Eu, Mode = "F", Syntax = "PS_NMADD" },
        ];
        public static string Disassemble(uint word)
        {
            int index = Fetch(word); if (index < 0) return "UNKNOWN";
            string name = Instructions[index].Instruction;
            int rd = (int)((word >> 21) & 31), ra = (int)((word >> 16) & 31), rb = (int)((word >> 11) & 31), rc = (int)((word >> 6) & 31);
            for (int i = 0; i < TextForms.Length; i++)
            {
                AssemblyForm form = TextForms[i]; if (form.Index != index || (word & form.Mask) != form.Value) continue;
                switch (form.Mode)
                {
                    case "NO": return name;
                    case "B": return name + " #$" + (word & 0x03FFFFFCu).ToString("X7") + ", " + (word & 3);
                    case "BC": return name + " " + rd + ", " + ra + ", #$" + (word & 0xFFFC).ToString("X4") + ", " + (word & 3);
                    case "D":
                        if (name == "ORI" || name == "ORIS" || name == "XORI" || name == "XORIS" || name == "ANDI." || name == "ANDIS.")
                            return name + " r" + ra + ", r" + rd + ", #$" + ((ushort)word).ToString("X4");
                        return name + " r" + rd + ", r" + ra + ", #$" + ((ushort)word).ToString("X4");
                    case "MEM": return name + " " + (name.StartsWith("LF") || name.StartsWith("STF") ? "f" : "r") + rd + ", " + unchecked((short)word) + "(r" + ra + ")";
                    case "Q": return name + " f" + rd + ", " + (short)((word & 4095) | ((word & 2048) != 0 ? 0xF000 : 0)) + "(r" + ra + "), " + ((word >> 15) & 1) + ", " + ((word >> 12) & 7);
                    case "QX": return name + " f" + rd + ", r" + ra + ", r" + rb + ", " + ((word >> 10) & 1) + ", " + ((word >> 7) & 7);
                    case "SINGLE": return name + " " + (name.StartsWith("F") || name.StartsWith("PS") ? "f" : "r") + rd + ", " + (name.StartsWith("F") || name.StartsWith("PS") ? "f" : "r") + rb;
                    case "F":
                        if (name == "FADD" || name == "FADDS" || name == "FSUB" || name == "FSUBS" || name == "FMUL" || name == "FMULS" || name == "FDIV" || name == "FDIVS" || name == "PS_ADD" || name == "PS_SUB" || name == "PS_MUL" || name == "PS_DIV")
                            return name + " f" + rd + ", f" + ra + ", f" + rb;
                        return name + " f" + rd + ", f" + ra + ", f" + rb + ", f" + rc;
                    case "X": return name + " r" + rd + ", r" + ra + ", r" + rb;
                    case "CMP":
                        int bf = (int)((word >> 23) & 7);
                        if (name == "MCRF") return name + " " + bf + ", " + ((word >> 18) & 7);
                        if (name == "CMPI" || name == "CMPLI") return name + " " + bf + ", r" + ra + ", #$" + ((ushort)word).ToString("X4");
                        if (name == "FCMPU" || name == "FCMPO" || name.StartsWith("PS_CMP", StringComparison.Ordinal))
                            return name + " " + bf + ", f" + ra + ", f" + rb;
                        return name + " " + bf + ", r" + ra + ", r" + rb;
                    default: return name + " #$" + word.ToString("X8");
                }
            }
            return name + " #$" + word.ToString("X8");
        }
    }
}
