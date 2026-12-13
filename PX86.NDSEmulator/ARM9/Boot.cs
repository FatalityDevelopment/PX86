namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        internal void Boot(uint entry)
        {
            CP15Control = 0x00052078;
            CP15DTCM = 0x0300000A;
            CP15ITCM = 0x20;
            CP15DataCache = CP15InstructionCache = 0x42;
            CP15WriteBuffer = 2;
            CP15DataPermissions = 0x15111011;
            CP15InstructionPermissions = 0x05100011;
            CP15Regions[0] = 0x04000033;
            CP15Regions[1] = 0x0200002B;
            CP15Regions[2] = 0;
            CP15Regions[3] = 0x08000035;
            CP15Regions[4] = 0x0300001B;
            CP15Regions[5] = 0;
            CP15Regions[6] = 0xFFFF001D;
            CP15Regions[7] = 0x027FF017;
            tlb.MapTCM(CP15Control, CP15DTCM, CP15ITCM);

            SetStatus(0x13);
            GPr[SP].u32 = 0x03003FC0;
            SetStatus(0x12);
            GPr[SP].u32 = 0x03003F80;
            SetStatus(0x1F | ((entry & 1) != 0 ? T : 0));
            GPr[SP].u32 = 0x03002F7C;
            GPr[12].u32 = GPr[LR].u32 = entry;
            Position = entry & ~1u;
            GPr[PC].u32 = Position + ((entry & 1) != 0 ? 4u : 8u);
        }
    }
}
