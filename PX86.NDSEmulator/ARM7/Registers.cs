using System.Runtime.CompilerServices;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetStatus(uint value)
        {
            int oldBank = (*CPSR & 31) switch
            {
                0x11 => 1,
                0x12 => 2,
                0x13 => 3,
                0x17 => 4,
                0x1B => 5,
                _ => 0
            };
            int newBank = (value & 31) switch
            {
                0x11 => 1,
                0x12 => 2,
                0x13 => 3,
                0x17 => 4,
                0x1B => 5,
                _ => 0
            };

            if (oldBank != newBank)
            {
                banked[oldBank * 3] = GPr[SP].u32;
                banked[oldBank * 3 + 1] = GPr[LR].u32;

                if (oldBank == 1 || newBank == 1)
                {
                    for (int register = 8; register <= 12; register++)
                    {
                        uint previous = GPr[register].u32;
                        GPr[register].u32 = banked[18 + register - 8];
                        banked[18 + register - 8] = previous;
                    }
                }

                GPr[SP].u32 = banked[newBank * 3];
                GPr[LR].u32 = banked[newBank * 3 + 1];
            }

            *CPSR = value;
            SPSR = newBank != 0 ? banked + newBank * 3 + 2 : null;
        }
    }
}
