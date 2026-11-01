using System.Runtime.CompilerServices;
using System;
using System.Collections.Generic;
using System.Text;

namespace PX86
{
    public static partial class MicroUpperAsm
    {
        // Shared fixed opcode table; no object and no explicit initializer.
        private static readonly ushort[] OpcodeTable =
        [
                0x000D, 0x000E, 0x000F, 0x000C, 0x005D, 0x005E, 0x005F, 0x005C, 0x0024, 0x0025, 0x0026, 0x0023, 
                0x003E, 0x003F, 0x0040, 0x003D, 0x002A, 0x002B, 0x002C, 0x0029, 0x0030, 0x0031, 0x0032, 0x002F, 
                0x004C, 0x004D, 0x004E, 0x004B, 0x004A, 0x0028, 0x0049, 0x002E, 0x000B, 0x0022, 0x000A, 0x0021, 
                0x005B, 0x003C, 0x005A, 0x003B, 0x0002, 0x0019, 0x0041, 0x0027, 0x0052, 0x0033, 0x0050, 0x002D, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0007, 0x0057, 0x001E, 0x0038, 0x0015, 0x0011, 0x0046, 0x0044, 
                0x0005, 0x0055, 0x0003, 0x0053, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0008, 0x0058, 0x001F, 0x0039, 0x0018, 0x0014, 0x0047, 0x0001, 0x001C, 0x0036, 0x001A, 0x0034, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0009, 0x0059, 0x0020, 0x003A, 
                0x0016, 0x0012, 0x0048, 0x0043, 0x0004, 0x0054, 0x0042, 0x0051, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0006, 0x0056, 0x001D, 0x0037, 0x0017, 0x0013, 0x0045, 0x0010, 
                0x001B, 0x0035, 0x0000, 0x004F, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000
        ];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(uint u32)
        {
            int l6 = (int)(u32 & 0x3F);
            int index = OpcodeTable[l6] - 1;
            if (index >= 0) return index;
            if ((uint)(l6 - 60) >= 4) return -1;

            return OpcodeTable[64 + ((l6 - 60) << 5) + (int)((u32 >> 6) & 0x1F)] - 1;
        }

        private struct MicroUpperOp
        {
            public uint u32;
            public short Index;

            // Decoded register fields
            public byte U_DEST;
            public byte U_FT;
            public byte U_FS;
            public byte My_FD; // Named uniquely to avoid collision with native class variables

            public byte U_IT;
            public byte U_IS;
            public byte U_ID;

            public byte U_FTF;
            public byte U_FSF;

            // Immediates
            public int U_IMM5;
            public int U_IMM11;
            public int U_IMM12;
            public int U_IMM15;
            public int U_IMM16;
            public int U_IMM24;

            public byte U_FUNC6;
            public ushort U_FUNC11;

            // Control Bits
            public bool I_BIT;
            public bool E_BIT;
            public bool M_BIT;
            public bool D_BIT;
            public bool T_BIT;

            public uint Raw;
        }



        public static string Disassemble(uint u32)
        {
            MicroUpperOp upperOp = default;
            int index = Fetch(u32);
            if (index < 0)
                return "Invalid Upper Micro";

            if (DecodeUpperOp(u32, index, ref upperOp) < 0)
                return "Invalid Upper Micro";

            var dbEntry = Instructions[index];
            string ret = dbEntry.Syntax;

            if (ret.Contains(".dest"))
            {
                string destStr = "";
                if ((upperOp.U_DEST & 0x08) != 0) destStr += "x";
                if ((upperOp.U_DEST & 0x04) != 0) destStr += "y";
                if ((upperOp.U_DEST & 0x02) != 0) destStr += "z";
                if ((upperOp.U_DEST & 0x01) != 0) destStr += "w";

                destStr = destStr.Length > 0 ? "." + destStr : "";
                ret = ret.Replace(".dest", destStr);
            }

            ret = ret.Replace("VF[fd]", $"vf{upperOp.My_FD}");
            ret = ret.Replace("VF[fs]", $"vf{upperOp.U_FS}");
            ret = ret.Replace("VF[ft]", $"vf{upperOp.U_FT}");

            ret = ret.Replace("ACCdest", "ACC");

            ret = ret.Replace("fdxyz", $"vf{upperOp.My_FD}");
            ret = ret.Replace("fsxyz", $"vf{upperOp.U_FS}");
            ret = ret.Replace("ftxyz", $"vf{upperOp.U_FT}");
            ret = ret.Replace("ftw", $"vf{upperOp.U_FT}w");

            return ret.ToLower();
        }

        private static int DecodeUpperOp(uint u32, int index, ref MicroUpperOp op)
        {
            if (index < 0) return -1;
            if (index >= Instructions.Length) return -1;

            op.u32 = u32;
            op.Raw = u32;
            op.Index = (short)index;

            op.U_DEST = (byte)((u32 >> 21) & 0xF);

            op.U_FT = (byte)((u32 >> 16) & 0x1F);
            op.U_FS = (byte)((u32 >> 11) & 0x1F);
            op.My_FD = (byte)((u32 >> 6) & 0x1F);

            op.U_IT = (byte)((u32 >> 16) & 0xF);
            op.U_IS = (byte)((u32 >> 11) & 0xF);
            op.U_ID = (byte)((u32 >> 6) & 0xF);

            op.U_FTF = (byte)((u32 >> 23) & 0x3);
            op.U_FSF = (byte)((u32 >> 21) & 0x3);

            op.U_IMM5 = (int)((u32 >> 6) & 0x1F);
            op.U_IMM11 = (int)(u32 & 0x7FF);
            op.U_IMM12 = (int)(u32 & 0xFFF);
            op.U_IMM15 = (int)(u32 & 0x7FFF);
            op.U_IMM16 = unchecked((short)(u32 & 0xFFFF));
            op.U_IMM24 = (int)(u32 & 0xFFFFFF);

            op.U_FUNC6 = (byte)(u32 & 0x3F);
            op.U_FUNC11 = (ushort)(u32 & 0x7FF);

            op.I_BIT = ((u32 >> 31) & 1) != 0;
            op.E_BIT = ((u32 >> 30) & 1) != 0;
            op.M_BIT = ((u32 >> 29) & 1) != 0;
            op.D_BIT = ((u32 >> 28) & 1) != 0;
            op.T_BIT = ((u32 >> 27) & 1) != 0;

            return 0;
        }

        public static unsafe int FetchRegs(uint u32, int index, ref VUiCache.ICacheEntry ic)
        {
            ic.UpperRaw = u32;
            ic.UpperIndex = (short)index;

            ic.U_DEST = (int)((u32 >> 21) & 0xF);

            ic.U_FT = (int)((u32 >> 16) & 0x1F);
            ic.U_FS = (int)((u32 >> 11) & 0x1F);
            ic.U_FD = (int)((u32 >> 6) & 0x1F);

            ic.U_IT = (int)((u32 >> 16) & 0xF);
            ic.U_IS = (int)((u32 >> 11) & 0xF);
            ic.U_ID = (int)((u32 >> 6) & 0xF);

            ic.U_FTF = (int)((u32 >> 23) & 0x3);
            ic.U_FSF = (int)((u32 >> 21) & 0x3);

            ic.U_IMM5 = (int)((u32 >> 6) & 0x1F);
            ic.U_IMM11 = (int)(u32 & 0x7FF);
            ic.U_IMM12 = (int)(u32 & 0xFFF);
            ic.U_IMM15 = (int)(u32 & 0x7FFF);
            ic.U_IMM16 = unchecked((short)(u32 & 0xFFFF));
            ic.U_IMM24 = (int)(u32 & 0xFFFFFF);

            ic.U_FUNC6 = (int)(u32 & 0x3F);
            ic.U_FUNC11 = (int)(u32 & 0x7FF);

            ic.I_BIT = ((u32 >> 31) & 1) != 0;
            ic.E_BIT = ((u32 >> 30) & 1) != 0;
            ic.M_BIT = ((u32 >> 29) & 1) != 0;
            ic.D_BIT = ((u32 >> 28) & 1) != 0;
            ic.T_BIT = ((u32 >> 27) & 1) != 0;

            return 0;
        }
    }
}
