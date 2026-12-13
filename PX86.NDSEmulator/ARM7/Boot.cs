namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        internal void Boot(uint entry)
        {
            SetStatus(0x13);
            GPr[SP].u32 = 0x0380FFC0;
            SetStatus(0x12);
            GPr[SP].u32 = 0x0380FF80;
            SetStatus(0x1F | ((entry & 1) != 0 ? T : 0));
            GPr[SP].u32 = 0x0380FD80;
            GPr[12].u32 = GPr[LR].u32 = entry;
            Position = entry & ~1u;
            GPr[PC].u32 = Position + ((entry & 1) != 0 ? 4u : 8u);
        }
    }
}
