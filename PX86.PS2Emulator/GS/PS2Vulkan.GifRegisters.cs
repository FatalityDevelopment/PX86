namespace PX86.PS2Emulator.GS
{
    // GS register addresses as GIF A+D / PACKED / REGLIST descriptors name them.
    internal partial class PS2Vulkan
    {
        private const uint GIF_PRIM = 0x00;
        private const uint GIF_RGBAQ = 0x01;
        private const uint GIF_ST = 0x02;
        private const uint GIF_UV = 0x03;
        private const uint GIF_XYZF2 = 0x04;
        private const uint GIF_XYZ2 = 0x05;
        private const uint GIF_TEX0_1 = 0x06;
        private const uint GIF_TEX0_2 = 0x07;
        private const uint GIF_CLAMP_1 = 0x08;
        private const uint GIF_CLAMP_2 = 0x09;
        private const uint GIF_FOG = 0x0A;
        private const uint GIF_XYZF3 = 0x0C;
        private const uint GIF_XYZ3 = 0x0D;
        private const uint GIF_PACKED_NOP = 0x0F;
        private const uint GIF_TEX1_1 = 0x14;
        private const uint GIF_TEX1_2 = 0x15;
        private const uint GIF_TEX2_1 = 0x16;
        private const uint GIF_TEX2_2 = 0x17;
        private const uint GIF_XYOFFSET_1 = 0x18;
        private const uint GIF_XYOFFSET_2 = 0x19;
        private const uint GIF_PRMODECONT = 0x1A;
        private const uint GIF_PRMODE = 0x1B;
        private const uint GIF_TEXCLUT = 0x1C;
        private const uint GIF_SCANMSK = 0x22;
        private const uint GIF_MIPTBP1_1 = 0x34;
        private const uint GIF_MIPTBP1_2 = 0x35;
        private const uint GIF_MIPTBP2_1 = 0x36;
        private const uint GIF_MIPTBP2_2 = 0x37;
        private const uint GIF_TEXA = 0x3B;
        private const uint GIF_FOGCOL = 0x3D;
        private const uint GIF_TEXFLUSH = 0x3F;
        private const uint GIF_SCISSOR_1 = 0x40;
        private const uint GIF_SCISSOR_2 = 0x41;
        private const uint GIF_ALPHA_1 = 0x42;
        private const uint GIF_ALPHA_2 = 0x43;
        private const uint GIF_DIMX = 0x44;
        private const uint GIF_DTHE = 0x45;
        private const uint GIF_COLCLAMP = 0x46;
        private const uint GIF_TEST_1 = 0x47;
        private const uint GIF_TEST_2 = 0x48;
        private const uint GIF_PABE = 0x49;
        private const uint GIF_FBA_1 = 0x4A;
        private const uint GIF_FBA_2 = 0x4B;
        private const uint GIF_FRAME_1 = 0x4C;
        private const uint GIF_FRAME_2 = 0x4D;
        private const uint GIF_ZBUF_1 = 0x4E;
        private const uint GIF_ZBUF_2 = 0x4F;
        private const uint GIF_BITBLTBUF = 0x50;
        private const uint GIF_TRXPOS = 0x51;
        private const uint GIF_TRXREG = 0x52;
        private const uint GIF_TRXDIR = 0x53;
        private const uint GIF_HWREG = 0x54;
        private const uint GIF_SIGNAL = 0x60;
        private const uint GIF_FINISH = 0x61;
        private const uint GIF_LABEL = 0x62;
        private const uint GIF_AD_NOP = 0x7F;
    }
}
