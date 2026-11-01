using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

        [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 0x100)]
        public struct HLELayout
        {
            // Mouse Position
            public short MouseX;             // 0x05390000
            public short MouseY;             // 0x05390002

            // Mouse Buttons
            public byte LButton;             // 0x05390004
            public byte MButton;             // 0x05390005
            public byte RButton;             // 0x05390006

            // Cursor
            public byte CursorIcon;          // 0x05390007

            // Mouse Wheel
            public int Scroll;               // 0x05390008

            // FPS Limiter
            public bool LimitFPS;            // 0x0539000C

            // Unused
            public byte Unused_1;            // 0x0539000D
            public byte Unused_2;            // 0x0539000E
            public byte Unused_3;            // 0x0539000F

            // Console Output
            public byte ConsoleTextCPU;      // 0x05390010
            public byte ConsoleTextR;        // 0x05390011
            public byte ConsoleTextG;        // 0x05390012
            public byte ConsoleTextB;        // 0x05390013
            public uint ConsoleTextAddress;  // 0x05390014
        }

    }
}
