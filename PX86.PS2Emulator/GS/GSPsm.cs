namespace PX86.PS2Emulator.GS
{
    internal static class GSPsm
    {
        public const uint PSMCT32 = 0x00;
        public const uint PSMCT24 = 0x01;
        public const uint PSMCT16 = 0x02;
        public const uint PSMCT16S = 0x0A;
        public const uint PSMT8 = 0x13;
        public const uint PSMT4 = 0x14;
        public const uint PSMT8H = 0x1B;
        public const uint PSMT4HL = 0x24;
        public const uint PSMT4HH = 0x2C;
        public const uint PSMZ32 = 0x30;
        public const uint PSMZ24 = 0x31;
        public const uint PSMZ16 = 0x32;
        public const uint PSMZ16S = 0x3A;

        public static bool Is16(uint psm) => psm == PSMCT16 || psm == PSMCT16S || psm == PSMZ16 || psm == PSMZ16S;
        public static bool Is32(uint psm) => psm == PSMCT32 || psm == PSMCT24 || psm == PSMZ32 || psm == PSMZ24;
        public static bool IsIndexed(uint psm) => psm == PSMT8 || psm == PSMT4 || psm == PSMT8H || psm == PSMT4HL || psm == PSMT4HH;
    }
}
