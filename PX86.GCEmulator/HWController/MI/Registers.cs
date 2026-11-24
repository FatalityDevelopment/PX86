namespace PX86.GCEmulator.HWController
{
    public static partial class MI
    {
        // Word indices in the shared Flipper register backing. Physical addresses
        // 0x0C004000-0x0C00405B normally appear at effective 0xCC004000-0xCC00405B.
        // Each region word holds the first/last 1-KiB page in its high/low halves.
        public const int BASE = 0x4000 / 4;
        public const int REGION0 = 0x4000 / 4;
        public const int PROTECTION = 0x4010 / 4;
        public const int INTERRUPT = 0x401C / 4;
        public const int FAULT_LOW = 0x4020 / 4;
        public const int FAULT_HIGH = 0x4024 / 4;
    }
}
