namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        internal void SetStatus(ushort value)
        {
            if (((*SR ^ value) & S) != 0)
            {
                if ((*SR & S) != 0)
                {
                    GPr[SSP].u32 = GPr[A7].u32;
                    GPr[A7].u32 = GPr[USP].u32;
                }
                else
                {
                    GPr[USP].u32 = GPr[A7].u32;
                    GPr[A7].u32 = GPr[SSP].u32;
                }
            }
            *SR = (ushort)(value & 0xA71F);
        }
    }
}
