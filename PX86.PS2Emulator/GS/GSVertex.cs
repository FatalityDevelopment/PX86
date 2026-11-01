namespace PX86.PS2Emulator.GS
{
    internal struct GSVertex
    {
        public int X;
        public int Y;
        public int FixedX;
        public int FixedY;
        public uint Z;
        public uint Color; // GS memory native: AABBGGRR
        public byte Fog;
        public float S;
        public float T;
        public float Q;
        public int U;
        public int V;
    }
}
