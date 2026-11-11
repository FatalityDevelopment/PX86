namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class DPC
    {
        public struct RegisterFile
        {
            public readonly uint[] u32;
            // Pinned: compiled RSP MFC0 reads the DP registers directly.
            public RegisterFile() { u32 = GC.AllocateArray<uint>(42, pinned: true); }
        }

        public readonly RegisterFile Registers;

        public ref uint Start => ref Registers.u32[0];
        public ref uint End => ref Registers.u32[1];
        public ref uint Current => ref Registers.u32[2];
        public ref uint Status => ref Registers.u32[3];
        public ref uint Clock => ref Registers.u32[4];
        public ref uint BufferBusy => ref Registers.u32[5];
        public ref uint PipeBusy => ref Registers.u32[6];
        public ref uint TmemBusy => ref Registers.u32[7];
        public ref uint ImageAddress => ref Registers.u32[8];
        public ref uint ImageWidth => ref Registers.u32[9];
        public ref uint ImageSize => ref Registers.u32[10];
        public ref uint DepthAddress => ref Registers.u32[11];
        public ref uint TextureAddress => ref Registers.u32[12];
        public ref uint TextureWidth => ref Registers.u32[13];
        public ref uint TextureSize => ref Registers.u32[14];
        public ref uint TextureFormat => ref Registers.u32[15];
        public ref uint FillColor => ref Registers.u32[16];
        public ref uint PrimitiveColor => ref Registers.u32[17];
        public ref uint PrimitiveLodFraction => ref Registers.u32[18];
        public ref uint PrimitiveDepth => ref Registers.u32[19];
        public ref uint PrimitiveDelta => ref Registers.u32[20];
        public ref uint EnvironmentColor => ref Registers.u32[21];
        public ref uint BlendColor => ref Registers.u32[22];
        public ref uint FogColor => ref Registers.u32[23];
        public ref uint KeyCenter => ref Registers.u32[24];
        public ref uint KeyScale => ref Registers.u32[25];
        public ref uint KeyWidthGB => ref Registers.u32[26];
        public ref uint KeyWidthR => ref Registers.u32[27];
        public ref uint ConvertK0 => ref Registers.u32[28];
        public ref uint ConvertK1 => ref Registers.u32[29];
        public ref uint ConvertK2 => ref Registers.u32[30];
        public ref uint ConvertK3 => ref Registers.u32[31];
        public ref uint ConvertK4 => ref Registers.u32[32];
        public ref uint ConvertK5 => ref Registers.u32[33];
        public ref uint CombineHigh => ref Registers.u32[34];
        public ref uint CombineLow => ref Registers.u32[35];
        public ref uint OtherModes => ref Registers.u32[36];
        public ref uint OtherModesLow => ref Registers.u32[37];
        public ref uint ScissorLeft => ref Registers.u32[38];
        public ref uint ScissorTop => ref Registers.u32[39];
        public ref uint ScissorRight => ref Registers.u32[40];
        public ref uint ScissorBottom => ref Registers.u32[41];
    }
}
