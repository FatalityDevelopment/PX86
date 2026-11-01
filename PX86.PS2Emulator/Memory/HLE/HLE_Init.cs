using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.Memory.HLE
{
    public unsafe static partial class HLE_Ram
    {
        private static GCHandle _hleHandle;
        public static HLELayout* Registers;

        public static void Initialize()
        {
            //----------------------------------------------- Initialize Structure
            if (_hleHandle.IsAllocated) return;
            _hleHandle = GCHandle.Alloc(RAM.HLE_RAM, GCHandleType.Pinned);
            Registers = (HLELayout*)_hleHandle.AddrOfPinnedObject();

            //----------------------------------------------- Default Values
            HLE_Ram.Registers->LimitFPS = true;
            HLE_Ram.Registers->ConsoleTextR = 255;
            HLE_Ram.Registers->ConsoleTextG = 255;
            HLE_Ram.Registers->ConsoleTextB = 255;
        }
    }
}
