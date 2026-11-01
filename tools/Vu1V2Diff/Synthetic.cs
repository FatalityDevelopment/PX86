// Synthetic smartV2 test programs: loops built around Q/P interlocks (back-to-back DIVs at
// a chosen spacing, RSQRT, WAITQ, an EFU op and WAITP, MFP, Q readers) with FMAC
// dependencies in between, so the fast copy's predicted waits are exercised both ways.
static class Synthetic
{
    // Upper ops: dest xyzw = 0xF.
    const uint Dest = 0xFu << 21;
    public static uint UNop => 0x000002FFu;
    public static uint UAdd(int fd, int fs, int ft) => Dest | ((uint)ft << 16) | ((uint)fs << 11) | ((uint)fd << 6) | 0x28u;
    public static uint UMul(int fd, int fs, int ft) => Dest | ((uint)ft << 16) | ((uint)fs << 11) | ((uint)fd << 6) | 0x2Au;
    public static uint UMulQ(int fd, int fs) => Dest | ((uint)fs << 11) | ((uint)fd << 6) | 0x1Cu;
    // Lower ops.
    public static uint LNop => 0x8000033Cu;
    public static uint LDiv(int fs, int fsf, int ft, int ftf) => 0x800003BCu | ((uint)ftf << 23) | ((uint)fsf << 21) | ((uint)ft << 16) | ((uint)fs << 11);
    public static uint LRsqrt(int fs, int fsf, int ft, int ftf) => 0x800003BEu | ((uint)ftf << 23) | ((uint)fsf << 21) | ((uint)ft << 16) | ((uint)fs << 11);
    public static uint LWaitQ => 0x800003BFu;
    public static uint LWaitP => 0x800007BFu;
    public static uint LEsadd(int fs) => 0x8000073Cu | ((uint)fs << 11);
    public static uint LMfp(int ft) => 0x8000067Cu | (0x1u << 21) | ((uint)ft << 16);
    public static uint LIaddiu(int it, int @is, int imm) => (0x08u << 25) | ((uint)((imm >> 11) & 0xF) << 21) | ((uint)it << 16) | ((uint)@is << 11) | ((uint)imm & 0x7FFu);
    public static uint LIsubiu(int it, int @is, int imm) => (0x09u << 25) | ((uint)((imm >> 11) & 0xF) << 21) | ((uint)it << 16) | ((uint)@is << 11) | ((uint)imm & 0x7FFu);
    public static uint LIbne(int it, int @is, int offset) => (0x29u << 25) | ((uint)it << 16) | ((uint)@is << 11) | ((uint)offset & 0x7FFu);

    // spacing: NOP pairs between the two DIVs of an iteration (0..8).
    public static byte[] Build(int spacing)
    {
        var pairs = new List<(uint Upper, uint Lower)>();
        void P(uint u, uint l) => pairs.Add((u, l));
        P(UNop, LIaddiu(1, 0, 200));                          // vi1 = 200 iterations
        int loop = pairs.Count;
        P(UMul(3, 1, 2), LDiv(1, 0, 2, 1));                   // DIV Q = vf1x / vf2y
        P(UAdd(4, 3, 1), LNop);
        for (int k = 0; k < spacing; k++)
            P(k == 0 ? UAdd(10, 4, 2) : UNop, LNop);
        P(UNop, LDiv(2, 0, 1, 1));                            // back-to-back DIV: waits
        P(UMulQ(5, 4), LNop);                                 // reads Q
        P(UAdd(6, 5, 3), LRsqrt(1, 0, 3, 0));                 // RSQRT after a DIV
        P(UNop, LWaitQ);
        P(UMulQ(7, 6), LEsadd(1));                            // EFU: P
        P(UAdd(11, 7, 7), LWaitP);
        P(UNop, LMfp(8));
        P(UAdd(9, 8, 7), LIsubiu(1, 1, 1));
        int branch = pairs.Count;
        P(UNop, LIbne(1, 0, loop - (branch + 1)));            // target = branch + 1 + offset
        P(UMul(12, 9, 9), LNop);                              // delay pair
        P(UNop | 0x40000000u, LNop);                          // E bit
        P(UNop, LNop);
        byte[] code = new byte[16384];
        for (int i = 0; i < pairs.Count; i++)
        {
            BitConverter.GetBytes(pairs[i].Lower).CopyTo(code, i * 8);
            BitConverter.GetBytes(pairs[i].Upper).CopyTo(code, i * 8 + 4);
        }
        return code;
    }
}
