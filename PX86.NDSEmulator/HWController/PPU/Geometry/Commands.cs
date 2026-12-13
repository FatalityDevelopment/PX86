namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Geometry
    {
        public uint PolygonAttributes, TextureParameters, PaletteBase, Viewport, VertexColor, TextureCoordinates;
        public uint DiffuseAmbient, SpecularEmission;
        public uint PrimitiveMode;
        public bool PrimitiveOpen;
        public readonly uint[] LightVectors = new uint[4], LightColors = new uint[4], Shininess = new uint[32];
        private readonly uint[] positionResult = new uint[4];
        private readonly ushort[] vectorResult = new ushort[3];

        private void ResetCommands()
        {
            PolygonAttributes = TextureParameters = PaletteBase = Viewport = VertexColor = TextureCoordinates = DiffuseAmbient = SpecularEmission = 0;
            PrimitiveMode = 0;
            PrimitiveOpen = false;
            Array.Clear(LightVectors); Array.Clear(LightColors); Array.Clear(Shininess);
            Array.Clear(positionResult); Array.Clear(vectorResult);
            ResetPolygons();
        }

        private static int ParameterLength(byte command) => command switch
        {
            0 or 0x11 or 0x15 or 0x41 => 0,
            0x10 or 0x12 or 0x13 or 0x14 or 0x20 or 0x21 or 0x22 or >= 0x24 and <= 0x2B or
            >= 0x30 and <= 0x33 or 0x40 or 0x50 or 0x60 or 0x72 => 1,
            0x23 or 0x71 => 2,
            0x1B or 0x1C or 0x70 => 3,
            0x1A => 9,
            0x17 or 0x19 => 12,
            0x16 or 0x18 => 16,
            0x34 => 32,
            _ => -1
        };

        private int Execute(byte command)
        {
            uint data = parameters[0];
            switch (command)
            {
                case 0: return 1;
                case 0x10: matrixMode = (int)(data & 3); return 1;
                case 0x11: PushMatrix(); return 17;
                case 0x12: PopMatrix((int)(data << 26) >> 26); return 36;
                case 0x13: StoreMatrix((int)(data & 31)); return 17;
                case 0x14: RestoreMatrix((int)(data & 31)); return 36;
                case 0x15: Identity(operand); ApplyMatrix(true, true); return 19;
                case 0x16: case 0x18:
                    for (int n = 0; n < 16; n++) operand[n] = (int)parameters[n];
                    ApplyMatrix(command == 0x16, true);
                    return command == 0x16 ? 34 : matrixMode == 2 ? 65 : 35;
                case 0x17: case 0x19:
                    Identity(operand);
                    for (int n = 0; n < 12; n++) operand[(n / 3) * 4 + n % 3] = (int)parameters[n];
                    ApplyMatrix(command == 0x17, true);
                    return command == 0x17 ? 30 : matrixMode == 2 ? 61 : 31;
                case 0x1A:
                    Identity(operand);
                    for (int n = 0; n < 9; n++) operand[(n / 3) * 4 + n % 3] = (int)parameters[n];
                    ApplyMatrix(false, true); return matrixMode == 2 ? 58 : 28;
                case 0x1B:
                    Identity(operand);
                    operand[0] = (int)data; operand[5] = (int)parameters[1]; operand[10] = (int)parameters[2];
                    ApplyMatrix(false, false); return 22;
                case 0x1C:
                    Identity(operand);
                    operand[12] = (int)data; operand[13] = (int)parameters[1]; operand[14] = (int)parameters[2];
                    ApplyMatrix(false, true); return matrixMode == 2 ? 52 : 22;
                case 0x20: VertexColor = data & 0x7FFF; return 1;
                case 0x21: SetNormal(data); return 9 + 2 * System.Numerics.BitOperations.PopCount((PrimitiveOpen ? activeAttributes : PolygonAttributes) & 15);
                case 0x22: SetTextureCoordinates(data); return 1;
                case 0x23: vertexX = (short)data; vertexY = (short)(data >> 16); vertexZ = (short)parameters[1]; SubmitVertex(); return 9;
                case 0x24: vertexX = (short)(Signed10(data) << 6); vertexY = (short)(Signed10(data >> 10) << 6); vertexZ = (short)(Signed10(data >> 20) << 6); SubmitVertex(); return 8;
                case 0x25: vertexX = (short)data; vertexY = (short)(data >> 16); SubmitVertex(); return 8;
                case 0x26: vertexX = (short)data; vertexZ = (short)(data >> 16); SubmitVertex(); return 8;
                case 0x27: vertexY = (short)data; vertexZ = (short)(data >> 16); SubmitVertex(); return 8;
                case 0x28: vertexX = unchecked((short)(vertexX + Signed10(data))); vertexY = unchecked((short)(vertexY + Signed10(data >> 10))); vertexZ = unchecked((short)(vertexZ + Signed10(data >> 20))); SubmitVertex(); return 8;
                case 0x29: PolygonAttributes = data; return 1;
                case 0x2A: TextureParameters = data; return 1;
                case 0x2B: PaletteBase = data & 0x1FFF; return 1;
                case 0x30:
                    DiffuseAmbient = data & 0x7FFFFFFF;
                    if ((data & 0x8000) != 0) VertexColor = data & 0x7FFF;
                    return 4;
                case 0x31: SpecularEmission = data & 0x7FFFFFFF; return 4;
                case 0x32: SetLight(data); return 6;
                case 0x33: LightColors[data >> 30] = data & 0x7FFF; return 1;
                case 0x34: Array.Copy(parameters, Shininess, 32); return 32;
                case 0x40: Begin(data); return 1;
                case 0x41: return 1;
                case 0x50: PrimitiveOpen = false; swapControl = data & 3; swapPending = true; return 0;
                case 0x60: Viewport = data; return 1;
                case 0x70: BoxTest(); return 103;
                case 0x71:
                    int x = (short)data, y = (short)(data >> 16), z = (short)parameters[1];
                    vertexX = (short)x; vertexY = (short)y; vertexZ = (short)z;
                    for (int n = 0; n < 4; n++) positionResult[n] = unchecked((uint)(((long)x * clip[n]
                        + (long)y * clip[n + 4] + (long)z * clip[n + 8] + (long)4096 * clip[n + 12]) >> 12));
                    return 9;
                case 0x72:
                    int vx = (int)(data << 22) >> 22, vy = (int)(data << 12) >> 22, vz = (int)(data << 2) >> 22;
                    for (int n = 0; n < 3; n++) vectorResult[n] = unchecked((ushort)((((long)vx * direction[n]
                        + (long)vy * direction[n + 4] + (long)vz * direction[n + 8]) >> 9) & 0x1FFF));
                    for (int n = 0; n < 3; n++) if ((vectorResult[n] & 0x1000) != 0) vectorResult[n] |= 0xE000;
                    return 5;
               
                default: return -2;
            }
        }

        public uint ReadResult(uint address)
        {
            switch (address)
            {
                case >= 0x620 and <= 0x62C: return positionResult[(address - 0x620) >> 2];
                case 0x630: return vectorResult[0] | ((uint)vectorResult[1] << 16);
                case 0x634: return vectorResult[2];
                case >= 0x640 and <= 0x67C: return (uint)clip[(address - 0x640) >> 2];
                case >= 0x680 and <= 0x6A0:
                    int element = (int)((address - 0x680) >> 2);
                    return (uint)direction[(element / 3) * 4 + element % 3];
                default: return 0;
            }
        }
    }
}
