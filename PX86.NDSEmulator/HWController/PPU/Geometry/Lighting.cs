using System.Numerics;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Geometry
    {
        private readonly Vector3[] transformedLights = new Vector3[4];
        private readonly Vector3[] halfLights = new Vector3[4];
        private short rawS, rawT, currentS, currentT;
        private static int Signed10(uint data) => (int)(data << 22) >> 22;
        private static Vector3 UnpackNormal(uint data) => new(Signed10(data) / 512f, Signed10(data >> 10) / 512f, Signed10(data >> 20) / 512f);
        private static Vector3 ColorVector(uint color) => new(color & 31, (color >> 5) & 31, (color >> 10) & 31);
        private Vector3 TransformDirection(Vector3 v) => new(
            (v.X * direction[0] + v.Y * direction[4] + v.Z * direction[8]) / 4096f,
            (v.X * direction[1] + v.Y * direction[5] + v.Z * direction[9]) / 4096f,
            (v.X * direction[2] + v.Y * direction[6] + v.Z * direction[10]) / 4096f);
        private void SetLight(uint data)
        {
            int i = (int)(data >> 30);
            LightVectors[i] = data;
            Vector3 light = TransformDirection(UnpackNormal(data));
            transformedLights[i] = light;
            halfLights[i] = (light - Vector3.UnitZ) * 0.5f;
        }
        private void SetNormal(uint data)
        {
            Vector3 normal = UnpackNormal(data);
            if (TextureParameters >> 30 == 2)
            {
                int x = Signed10(data), y = Signed10(data >> 10), z = Signed10(data >> 20);
                currentS = unchecked((short)(rawS + (((long)x * texture[0] + (long)y * texture[4] + (long)z * texture[8]) >> 21)));
                currentT = unchecked((short)(rawT + (((long)x * texture[1] + (long)y * texture[5] + (long)z * texture[9]) >> 21)));
            }
            normal = TransformDirection(normal);
            Vector3 diffuse = ColorVector(DiffuseAmbient), ambient = ColorVector(DiffuseAmbient >> 16);
            Vector3 specular = ColorVector(SpecularEmission), color = ColorVector(SpecularEmission >> 16);
            uint lights = (PrimitiveOpen ? activeAttributes : PolygonAttributes) & 15;
            for (int i = 0; i < 4; i++)
            {
                if ((lights & (1u << i)) == 0) continue;
                float d = Math.Clamp(-Vector3.Dot(transformedLights[i], normal), 0, 1);
                float s = Math.Clamp(-Vector3.Dot(halfLights[i], normal), 0, 1);
                s *= s;
                if ((SpecularEmission & 0x8000) != 0)
                {
                    int index = Math.Min((int)(s * 128), 127);
                    s = ((Shininess[index >> 2] >> ((index & 3) * 8)) & 255) / 256f;
                }
                color += (ambient + diffuse * d + specular * s) * (ColorVector(LightColors[i]) / 32f);
            }
            VertexColor = (uint)Math.Clamp((int)color.X, 0, 31) | ((uint)Math.Clamp((int)color.Y, 0, 31) << 5) | ((uint)Math.Clamp((int)color.Z, 0, 31) << 10);
        }
        private void SetTextureCoordinates(uint data)
        {
            TextureCoordinates = data;
            rawS = currentS = (short)data;
            rawT = currentT = (short)(data >> 16);
            if (TextureParameters >> 30 != 1) return;
            currentS = unchecked((short)(((long)rawS * texture[0] + (long)rawT * texture[4] + texture[8] + texture[12]) >> 12));
            currentT = unchecked((short)(((long)rawS * texture[1] + (long)rawT * texture[5] + texture[9] + texture[13]) >> 12));
        }
        private Vector2 VertexTextureCoordinates()
        {
            // Mode 3 generates coordinates for this vertex only, not the TEXCOORD latch.
            if (TextureParameters >> 30 != 3) return new Vector2(currentS, currentT) / 16f;
            short s = unchecked((short)(rawS + (((long)vertexX * texture[0] + (long)vertexY * texture[4] + (long)vertexZ * texture[8]) >> 24)));
            short t = unchecked((short)(rawT + (((long)vertexX * texture[1] + (long)vertexY * texture[5] + (long)vertexZ * texture[9]) >> 24)));
            return new Vector2(s, t) / 16f;
        }
    }
}
