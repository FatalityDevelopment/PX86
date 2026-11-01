using PX86;
using System;

namespace PX86.PS2Emulator.HWController.X86.MPEG2
{
    // MPEG2 DCT-coefficient VLC tables (ISO/IEC 13818-2 Table B-14 / B-15), transcribed
    // deterministically from FFmpeg's authoritative ff_mpeg1_vlc_table / ff_mpeg2_vlc_table
    // plus the shared ff_mpeg12_run / ff_mpeg12_level arrays. Codes do NOT include the
    // trailing sign bit (read separately). Table0 = B-14 (non-intra, and intra when
    // intra_vlc_format=0); Table1 = B-15 (intra when intra_vlc_format=1). EOB and ESCAPE
    // codes are kept separate because they differ between the two tables.
    internal static class IPUx86DctTables
    {
        public readonly struct DctCode
        {
            public readonly ushort Code;
            public readonly byte Length;
            public readonly byte Run;
            public readonly short Level;
            public DctCode(int code, int length, int run, int level)
            { Code = (ushort)code; Length = (byte)length; Run = (byte)run; Level = (short)level; }
        }

        public const int Table0MaxLen = 16;
        public const int Table1MaxLen = 16;

        public const ushort Eob0Code = 0x2;  public const int Eob0Len = 2;
        public const ushort Esc0Code = 0x1;  public const int Esc0Len = 6;
        public const ushort Eob1Code = 0x6;  public const int Eob1Len = 4;
        public const ushort Esc1Code = 0x1;  public const int Esc1Len = 6;

        public static readonly DctCode[] Table0 =
        {
            new(0x3,2,0,1),
            new(0x4,4,0,2),
            new(0x5,5,0,3),
            new(0x6,7,0,4),
            new(0x26,8,0,5),
            new(0x21,8,0,6),
            new(0xA,10,0,7),
            new(0x1D,12,0,8),
            new(0x18,12,0,9),
            new(0x13,12,0,10),
            new(0x10,12,0,11),
            new(0x1A,13,0,12),
            new(0x19,13,0,13),
            new(0x18,13,0,14),
            new(0x17,13,0,15),
            new(0x1F,14,0,16),
            new(0x1E,14,0,17),
            new(0x1D,14,0,18),
            new(0x1C,14,0,19),
            new(0x1B,14,0,20),
            new(0x1A,14,0,21),
            new(0x19,14,0,22),
            new(0x18,14,0,23),
            new(0x17,14,0,24),
            new(0x16,14,0,25),
            new(0x15,14,0,26),
            new(0x14,14,0,27),
            new(0x13,14,0,28),
            new(0x12,14,0,29),
            new(0x11,14,0,30),
            new(0x10,14,0,31),
            new(0x18,15,0,32),
            new(0x17,15,0,33),
            new(0x16,15,0,34),
            new(0x15,15,0,35),
            new(0x14,15,0,36),
            new(0x13,15,0,37),
            new(0x12,15,0,38),
            new(0x11,15,0,39),
            new(0x10,15,0,40),
            new(0x3,3,1,1),
            new(0x6,6,1,2),
            new(0x25,8,1,3),
            new(0xC,10,1,4),
            new(0x1B,12,1,5),
            new(0x16,13,1,6),
            new(0x15,13,1,7),
            new(0x1F,15,1,8),
            new(0x1E,15,1,9),
            new(0x1D,15,1,10),
            new(0x1C,15,1,11),
            new(0x1B,15,1,12),
            new(0x1A,15,1,13),
            new(0x19,15,1,14),
            new(0x13,16,1,15),
            new(0x12,16,1,16),
            new(0x11,16,1,17),
            new(0x10,16,1,18),
            new(0x5,4,2,1),
            new(0x4,7,2,2),
            new(0xB,10,2,3),
            new(0x14,12,2,4),
            new(0x14,13,2,5),
            new(0x7,5,3,1),
            new(0x24,8,3,2),
            new(0x1C,12,3,3),
            new(0x13,13,3,4),
            new(0x6,5,4,1),
            new(0xF,10,4,2),
            new(0x12,12,4,3),
            new(0x7,6,5,1),
            new(0x9,10,5,2),
            new(0x12,13,5,3),
            new(0x5,6,6,1),
            new(0x1E,12,6,2),
            new(0x14,16,6,3),
            new(0x4,6,7,1),
            new(0x15,12,7,2),
            new(0x7,7,8,1),
            new(0x11,12,8,2),
            new(0x5,7,9,1),
            new(0x11,13,9,2),
            new(0x27,8,10,1),
            new(0x10,13,10,2),
            new(0x23,8,11,1),
            new(0x1A,16,11,2),
            new(0x22,8,12,1),
            new(0x19,16,12,2),
            new(0x20,8,13,1),
            new(0x18,16,13,2),
            new(0xE,10,14,1),
            new(0x17,16,14,2),
            new(0xD,10,15,1),
            new(0x16,16,15,2),
            new(0x8,10,16,1),
            new(0x15,16,16,2),
            new(0x1F,12,17,1),
            new(0x1A,12,18,1),
            new(0x19,12,19,1),
            new(0x17,12,20,1),
            new(0x16,12,21,1),
            new(0x1F,13,22,1),
            new(0x1E,13,23,1),
            new(0x1D,13,24,1),
            new(0x1C,13,25,1),
            new(0x1B,13,26,1),
            new(0x1F,16,27,1),
            new(0x1E,16,28,1),
            new(0x1D,16,29,1),
            new(0x1C,16,30,1),
            new(0x1B,16,31,1),
        };

        public static readonly DctCode[] Table1 =
        {
            new(0x2,2,0,1),
            new(0x6,3,0,2),
            new(0x7,4,0,3),
            new(0x1C,5,0,4),
            new(0x1D,5,0,5),
            new(0x5,6,0,6),
            new(0x4,6,0,7),
            new(0x7B,7,0,8),
            new(0x7C,7,0,9),
            new(0x23,8,0,10),
            new(0x22,8,0,11),
            new(0xFA,8,0,12),
            new(0xFB,8,0,13),
            new(0xFE,8,0,14),
            new(0xFF,8,0,15),
            new(0x1F,14,0,16),
            new(0x1E,14,0,17),
            new(0x1D,14,0,18),
            new(0x1C,14,0,19),
            new(0x1B,14,0,20),
            new(0x1A,14,0,21),
            new(0x19,14,0,22),
            new(0x18,14,0,23),
            new(0x17,14,0,24),
            new(0x16,14,0,25),
            new(0x15,14,0,26),
            new(0x14,14,0,27),
            new(0x13,14,0,28),
            new(0x12,14,0,29),
            new(0x11,14,0,30),
            new(0x10,14,0,31),
            new(0x18,15,0,32),
            new(0x17,15,0,33),
            new(0x16,15,0,34),
            new(0x15,15,0,35),
            new(0x14,15,0,36),
            new(0x13,15,0,37),
            new(0x12,15,0,38),
            new(0x11,15,0,39),
            new(0x10,15,0,40),
            new(0x2,3,1,1),
            new(0x6,5,1,2),
            new(0x79,7,1,3),
            new(0x27,8,1,4),
            new(0x20,8,1,5),
            new(0x16,13,1,6),
            new(0x15,13,1,7),
            new(0x1F,15,1,8),
            new(0x1E,15,1,9),
            new(0x1D,15,1,10),
            new(0x1C,15,1,11),
            new(0x1B,15,1,12),
            new(0x1A,15,1,13),
            new(0x19,15,1,14),
            new(0x13,16,1,15),
            new(0x12,16,1,16),
            new(0x11,16,1,17),
            new(0x10,16,1,18),
            new(0x5,5,2,1),
            new(0x7,7,2,2),
            new(0xFC,8,2,3),
            new(0xC,10,2,4),
            new(0x14,13,2,5),
            new(0x7,5,3,1),
            new(0x26,8,3,2),
            new(0x1C,12,3,3),
            new(0x13,13,3,4),
            new(0x6,6,4,1),
            new(0xFD,8,4,2),
            new(0x12,12,4,3),
            new(0x7,6,5,1),
            new(0x4,9,5,2),
            new(0x12,13,5,3),
            new(0x6,7,6,1),
            new(0x1E,12,6,2),
            new(0x14,16,6,3),
            new(0x4,7,7,1),
            new(0x15,12,7,2),
            new(0x5,7,8,1),
            new(0x11,12,8,2),
            new(0x78,7,9,1),
            new(0x11,13,9,2),
            new(0x7A,7,10,1),
            new(0x10,13,10,2),
            new(0x21,8,11,1),
            new(0x1A,16,11,2),
            new(0x25,8,12,1),
            new(0x19,16,12,2),
            new(0x24,8,13,1),
            new(0x18,16,13,2),
            new(0x5,9,14,1),
            new(0x17,16,14,2),
            new(0x7,9,15,1),
            new(0x16,16,15,2),
            new(0xD,10,16,1),
            new(0x15,16,16,2),
            new(0x1F,12,17,1),
            new(0x1A,12,18,1),
            new(0x19,12,19,1),
            new(0x17,12,20,1),
            new(0x16,12,21,1),
            new(0x1F,13,22,1),
            new(0x1E,13,23,1),
            new(0x1D,13,24,1),
            new(0x1C,13,25,1),
            new(0x1B,13,26,1),
            new(0x1F,16,27,1),
            new(0x1E,16,28,1),
            new(0x1D,16,29,1),
            new(0x1C,16,30,1),
            new(0x1B,16,31,1),
        
            new(0x10,12,0,11), new(0x13,12,0,10), new(0x14,12,2,4), new(0x18,12,0,9),
            new(0x1B,12,1,5), new(0x1D,12,0,8),
            new(0x17,13,0,15), new(0x18,13,0,14), new(0x19,13,0,13), new(0x1A,13,0,12),
        };

        public static readonly ushort[] Lut0 = BuildLut(Table0);
        public static readonly ushort[] Lut1 = BuildLut(Table1);

        public const int LutLengthMask = 0x1F;
        public const int LutRunShift = 5;
        public const int LutRunMask = 0x1F;
        public const int LutLevelShift = 10;

        private static ushort[] BuildLut(DctCode[] table)
        {
            ushort[] lut = new ushort[1 << Table0MaxLen];
            for (int i = 0; i < table.Length; i++)
            {
                ref readonly DctCode e = ref table[i];
                int span = 1 << (Table0MaxLen - e.Length);
                int first = e.Code << (Table0MaxLen - e.Length);
                ushort packed = (ushort)(e.Length | (e.Run << LutRunShift) | (e.Level << LutLevelShift));
                for (int w = first; w < first + span; w++)
                    if (lut[w] == 0)
                        lut[w] = packed;
            }
            return lut;
        }
    }
}
