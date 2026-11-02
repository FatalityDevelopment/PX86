using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        public string StackTrace()
        {
            string ret = "";

            int pos = runState->GlobalIndex;
            uint[] backing = execRAM;
            uint cur_bAddr = runState->BaseAddress;

            uint sp = GPr[(int)GprRegs.sp].u32;
            uint ra = 0;
            uint prev_ra = 0;
            while (pos > 0)
            {
                uint u32 = backing[pos];

                //---------------------------------------------- ADDIU SP, SP, -VAL
                if ((u32 >> 16) == 0x27BD)
                {
                    short s16 = (short)(u32 & 0xFFFF);

                    if (s16 >= 0)
                        break;

                    sp += 0x10000 - (u32 & 0xFFFF);

                    uint prev_bAddr = 0, prev_pAddr = 0;
                    uint* prev_ptr = null;

                    if (tlb.TranslateAddress(ra, ref prev_bAddr, ref prev_pAddr, ref backing, ref prev_ptr) != 0)
                        break;

                    int prevPos = (int)(prev_pAddr >> 2) - 2;

                    ret = $"Addr={prev_bAddr | (prevPos << 2):X8} -> Call({cur_bAddr | (pos << 2):X8})\n{ret}";

                    pos = prevPos;
                    cur_bAddr = prev_bAddr;
                    continue;
                }

                //---------------------------------------------- SW/SD/SQ RA, VAL(SP)
                if (((u32 >> 16) == 0xAFBF) ||
                    ((u32 >> 16) == 0xFFBF) ||
                    ((u32 >> 16) == 0x7FBF))
                {
                    uint bAddr = 0, pAddr = 0;
                    uint[] tBacking = null;
                    uint* ptr = null;

                    short s16 = (short)(u32 & 0xFFFF);

                    if (s16 < 0)
                        break;

                    uint sp2 = sp + (uint)s16;

                    if (tlb.TranslateAddress(sp2, ref bAddr, ref pAddr, ref tBacking, ref ptr) != 0)
                        break;

                    prev_ra = ra;
                    ra = tBacking[pAddr >> 2];
                }

                //---------------------------------------------- JR RA (no SP action)
                if (u32 == 0x03e00008)
                {
                    ra = GPr[(int)GprRegs.ra].u32;
                    uint prev_bAddr = 0, prev_pAddr = 0;
                    uint* prev_ptr = null;

                    if (tlb.TranslateAddress(ra, ref prev_bAddr, ref prev_pAddr, ref backing, ref prev_ptr) != 0)
                        break;

                    int prevPos = (int)(prev_pAddr >> 2) - 2;

                    ret = $"Addr={prev_bAddr | (prevPos << 2):X8} -> Call({cur_bAddr | ((pos + 8) << 2):X8}?)\n{ret}";

                    pos = prevPos;
                    cur_bAddr = prev_bAddr;
                    continue;
                }

                pos--;
            }
            if (prev_ra != ra)
            {
                uint prev_bAddr = 0, prev_pAddr = 0;
                uint* prev_ptr = null;

                tlb.TranslateAddress(prev_ra, ref prev_bAddr, ref prev_pAddr, ref backing, ref prev_ptr);
                int prevPos = (int)(prev_pAddr >> 2) - 2;

                ret = $"Addr={prev_bAddr | (prevPos << 2):X8} -> Call({cur_bAddr | (pos << 2):X8})\n{ret}";
            }
            return $"{ret}";
        }
    }
}
