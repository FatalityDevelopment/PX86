using System.Runtime.CompilerServices;
using System;
using System.Collections.Generic;
using System.Text;

namespace PX86
{
    public static partial class MicroLowerAsm
    {
        // Shared fixed opcode table; no object and no explicit initializer.
        private static readonly ushort[] OpcodeTable =
        [
                0x0030, 0x003D, 0x0000, 0x0000, 0x0027, 0x002C, 0x0000, 0x0000, 0x001F, 0x002B, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0012, 0x0015, 0x0011, 0x0014, 0x001A, 0x001C, 0x0019, 0x001B, 
                0x0017, 0x0000, 0x0016, 0x0018, 0x0013, 0x0000, 0x0000, 0x0000, 0x0001, 0x0002, 0x0000, 0x0000, 
                0x002F, 0x002E, 0x0000, 0x0000, 0x0021, 0x0026, 0x0000, 0x0000, 0x0025, 0x0023, 0x0024, 0x0022, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x001D, 0x002A, 0x001E, 0x0000, 
                0x0020, 0x0029, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0035, 0x0032, 0x0003, 0x0037, 0x003A, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0034, 0x0045, 0x0043, 0x000D, 0x0005, 0x000F, 0x000E, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0036, 0x003F, 0x0040, 0x0033, 
                0x0038, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0044, 0x0000, 
                0x000B, 0x0006, 0x000C, 0x0004, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0031, 0x003B, 0x0028, 0x0039, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0008, 0x0010, 0x0009, 0x0007, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x003E, 0x0042, 0x002D, 0x003C, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 
                0x0000, 0x0000, 0x0000, 0x0000, 0x000A, 0x0000, 0x0041, 0x0000
        ];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Fetch(uint u32)
        {
            int u7 = (int)(u32 >> 25);
            int index = OpcodeTable[u7] - 1;
            if (index >= 0) return index;
            if (u7 != 0x40) return -1;

            int l6 = (int)(u32 & 0x3F);
            index = OpcodeTable[128 + l6] - 1;
            if (index >= 0) return index;
            if ((uint)(l6 - 60) >= 4) return -1;

            return OpcodeTable[192 + ((l6 - 60) << 5) + (int)((u32 >> 6) & 0x1F)] - 1;
        }

        private struct MicroLowerOp
        {
            public uint Raw;
            public short Index;

            // Decoded bit fields mapped directly from your FetchRegs method
            public int L_DEST;
            public int L_FT;
            public int L_FS;
            public int L_FD;

            public int L_IT;
            public int L_IS;
            public int L_ID;

            public int L_FTF;
            public int L_FSF;

            public int L_IMM5;
            public int L_IMM11;
            public int L_IMM12;
            public int L_IMM15;
            public int L_IMM16;
            public int L_IMM24;

            public int L_FUNC6;
            public int L_FUNC11;
        }


        public static string Disassemble(uint u32)
        {
            MicroLowerOp lowerOp = default;
            int index = Fetch(u32);
            if (index < 0)
                return "Invalid Lower Macro";

            if (DecodeLowerOp(u32, index, ref lowerOp) < 0)
                return "Invalid Lower Macro";

            var dbEntry = Instructions[index];
            string ret = dbEntry.Syntax;

            if (string.IsNullOrEmpty(ret))
            {
                return dbEntry.Name?.ToLower() ?? $"unknown_lower_{u32:X8}";
            }

            if (ret.Contains(".dest"))
            {
                string destStr = "";
                if ((lowerOp.L_DEST & 0x08) != 0) destStr += "x";
                if ((lowerOp.L_DEST & 0x04) != 0) destStr += "y";
                if ((lowerOp.L_DEST & 0x02) != 0) destStr += "z";
                if ((lowerOp.L_DEST & 0x01) != 0) destStr += "w";

                destStr = destStr.Length > 0 ? "." + destStr : "";
                ret = ret.Replace(".dest", destStr);
            }
            ret = ret.Replace("dest", "");

            string[] components = { "x", "y", "z", "w" };
            string fsfStr = components[lowerOp.L_FSF];
            string ftfStr = components[lowerOp.L_FTF];

            ret = ret.Replace("VF[fs]fsf", $"vf{lowerOp.L_FS}{fsfStr}");
            ret = ret.Replace("VF[ft]ftf", $"vf{lowerOp.L_FT}{ftfStr}");
            ret = ret.Replace("VF[fs]", $"vf{lowerOp.L_FS}");
            ret = ret.Replace("VF[ft]", $"vf{lowerOp.L_FT}");

            ret = ret.Replace("VI[id]", $"vi{lowerOp.L_ID}");
            ret = ret.Replace("VI[is]", $"vi{lowerOp.L_IS}");
            ret = ret.Replace("VI[it]", $"vi{lowerOp.L_IT}");

            ret = ret.Replace("VI01", "vi01");

            ret = ret.Replace("Imm24", lowerOp.L_IMM24.ToString());
            ret = ret.Replace("Imm15", lowerOp.L_IMM15.ToString());
            ret = ret.Replace("Imm12", lowerOp.L_IMM12.ToString());
            ret = ret.Replace("Imm11", lowerOp.L_IMM11.ToString());
            ret = ret.Replace("Imm5", lowerOp.L_IMM5.ToString());

            return ret.ToLower();
        }


        private static int DecodeLowerOp(uint u32, int index, ref MicroLowerOp op)
        {
            if (index < 0) return -1;
            if (index >= Instructions.Length) return -1;

            op.Raw = u32;
            op.Index = -2;

            op.L_DEST = (byte)((u32 >> 21) & 0xF);

            op.L_FT = (byte)((u32 >> 16) & 0x1F);
            op.L_FS = (byte)((u32 >> 11) & 0x1F);
            op.L_FD = (byte)((u32 >> 6) & 0x1F);

            op.L_IT = (byte)((u32 >> 16) & 0xF);
            op.L_IS = (byte)((u32 >> 11) & 0xF);
            op.L_ID = (byte)((u32 >> 6) & 0xF);

            op.L_FTF = (byte)((u32 >> 23) & 0x3);
            op.L_FSF = (byte)((u32 >> 21) & 0x3);

            int imm5 = (int)((u32 >> 6) & 0x1F);
            op.L_IMM5 = (imm5 & 0x10) != 0 ? imm5 | unchecked((int)0xFFFFFFE0) : imm5;

            int imm11 = (int)(u32 & 0x7FF);
            op.L_IMM11 = (imm11 & 0x400) != 0 ? imm11 | unchecked((int)0xFFFFF800) : imm11;

            op.L_IMM12 = (int)((((u32 >> 21) & 0x1u) << 11) | (u32 & 0x07FFu));
            op.L_IMM15 = (int)((((u32 >> 21) & 0x0Fu) << 11) | (u32 & 0x07FFu));
            op.L_IMM16 = unchecked((short)(u32 & 0xFFFF));
            op.L_IMM24 = (int)(u32 & 0xFFFFFF);

            op.L_FUNC6 = (byte)(u32 & 0x3F);
            op.L_FUNC11 = (ushort)(u32 & 0x7FF);

            return 0;
        }

        public static unsafe int FetchRegs(uint u32, int index, ref VUiCache.ICacheEntry ic)
        {
            ic.LowerRaw = u32;
            ic.LowerIndex = (short)index;

            ic.L_DEST = (int)((u32 >> 21) & 0xF);

            ic.L_FT = (int)((u32 >> 16) & 0x1F);
            ic.L_FS = (int)((u32 >> 11) & 0x1F);
            ic.L_FD = (int)((u32 >> 6) & 0x1F);

            ic.L_IT = (int)((u32 >> 16) & 0xF);
            ic.L_IS = (int)((u32 >> 11) & 0xF);
            ic.L_ID = (int)((u32 >> 6) & 0xF);

            ic.L_FTF = (int)((u32 >> 23) & 0x3);
            ic.L_FSF = (int)((u32 >> 21) & 0x3);

            int imm5 = (int)((u32 >> 6) & 0x1F);
            ic.L_IMM5 = (imm5 & 0x10) != 0 ? imm5 | unchecked((int)0xFFFFFFE0) : imm5;
            int imm11 = (int)(u32 & 0x7FF);
            ic.L_IMM11 = (imm11 & 0x400) != 0 ? imm11 | unchecked((int)0xFFFFF800) : imm11;
            ic.L_IMM12 = (int)((((u32 >> 21) & 0x1u) << 11) | (u32 & 0x07FFu));
            ic.L_IMM15 = (int)((((u32 >> 21) & 0x0Fu) << 11) | (u32 & 0x07FFu));
            ic.L_IMM16 = unchecked((short)(u32 & 0xFFFF));
            ic.L_IMM24 = (int)(u32 & 0xFFFFFF);

            ic.L_FUNC6 = (int)(u32 & 0x3F);
            ic.L_FUNC11 = (int)(u32 & 0x7FF);

            return 0;
        }
    }
}
