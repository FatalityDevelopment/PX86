using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace PX86.PS2Emulator.Memory.HLE
{
    public unsafe static partial class HLE_Ram
    {
        /*
            Mouse Input: 0x00000000 - 0x0000000C
                Position:
                    X = 0000 (short)
                    Y = 0002 (short)

                Buttons: (clear on read)
                    LButton = 0004 (byte)
                    MButton = 0005 (byte)
                    RButton = 0006 (byte)

                Cursor:
                    Icon = 0007 (byte)

                Wheel: (clear on read)
                    Scroll = 0008
            ----------------------------------------------------------
            FPS Limiter: 0x00000010
        
            ----------------------------------------------------------
        */

        public static void EE_Read(EE.EE cpu, uint memAddr, int regIndex, int bits)
        {

        }

        public static void COP1_Read(EE.EE cpu, uint memAddr, int regIndex)
        {

        }

        public static void IOP_Read(IOP.IOP cpu, uint memAddr, int regIndex, int bits)
        {

        }
    }
}
