namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        public uint CP15Control = 0x2078;
        public uint CP15DTCM, CP15ITCM;
        private uint CP15DataCache, CP15InstructionCache, CP15WriteBuffer;
        private uint CP15DataPermissions, CP15InstructionPermissions;
        private readonly uint[] CP15Regions = new uint[8];
        private uint CP15DataLockdown, CP15InstructionLockdown;
        public uint VectorBase => (CP15Control & 0x2000) != 0 ? 0xFFFF0000u : 0;
    }
}
