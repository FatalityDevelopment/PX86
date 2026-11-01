using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    [Flags]
    public enum PadButton : ushort
    {
        Select = 1 << 0,
        L3 = 1 << 1,
        R3 = 1 << 2,
        Start = 1 << 3,
        Up = 1 << 4,
        Right = 1 << 5,
        Down = 1 << 6,
        Left = 1 << 7,
        L2 = 1 << 8,
        R2 = 1 << 9,
        L1 = 1 << 10,
        R1 = 1 << 11,
        Triangle = 1 << 12,
        Circle = 1 << 13,
        Cross = 1 << 14,
        Square = 1 << 15,
    }

    public readonly struct PadSnapshot
    {
        public readonly ushort ButtonBits;
        public readonly byte LeftX;
        public readonly byte LeftY;
        public readonly byte RightX;
        public readonly byte RightY;
        public readonly ulong AnalogToggleSequence;

        public PadSnapshot(ushort buttonBits, byte leftX, byte leftY, byte rightX, byte rightY, ulong analogToggleSequence = 0)
        {
            ButtonBits = buttonBits;
            LeftX = leftX;
            LeftY = leftY;
            RightX = rightX;
            RightY = rightY;
            AnalogToggleSequence = analogToggleSequence;
        }
    }
}
