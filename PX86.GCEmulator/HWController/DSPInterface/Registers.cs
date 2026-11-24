namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        // Gekko register word indices. Each word holds the two big-endian
        // 16-bit hardware ports at +0 (high) and +2 (low).
        public const int MAIL_TO_DSP = 0x5000 / 4;
        public const int MAIL_TO_CPU = 0x5004 / 4;
        public const int CONTROL = 0x5008 / 4;
        public const int AR_INFO = 0x5010 / 4;
        public const int AR_MODE = 0x5014 / 4;
        public const int AR_REFRESH = 0x5018 / 4;
        public const int AR_MAIN_ADDRESS = 0x5020 / 4;
        public const int AR_ARAM_ADDRESS = 0x5024 / 4;
        public const int AR_COUNT = 0x5028 / 4;
        public const int AUDIO_ADDRESS = 0x5030 / 4;
        public const int AUDIO_CONTROL = 0x5034 / 4;
        public const int AUDIO_REMAINING = 0x5038 / 4;

        // DSP data-bus IFX offsets, in 16-bit words relative to 0xFF00.
        public const int DSCR = 0xC9, DSBL = 0xCB, DSPA = 0xCD;
        public const int DSMAH = 0xCE, DSMAL = 0xCF;
        public const int COEF = 0xA0;
        public const int FORMAT = 0xD1, ACUNK = 0xD2, ACDRAW = 0xD3;
        public const int ACSAH = 0xD4, ACSAL = 0xD5, ACEAH = 0xD6, ACEAL = 0xD7;
        public const int ACCAH = 0xD8, ACCAL = 0xD9, PRED_SCALE = 0xDA;
        public const int YN1 = 0xDB, YN2 = 0xDC, ACDSAMP = 0xDD, GAIN = 0xDE, ACIN = 0xDF;
        public const int AMDM = 0xEF;
    }
}
