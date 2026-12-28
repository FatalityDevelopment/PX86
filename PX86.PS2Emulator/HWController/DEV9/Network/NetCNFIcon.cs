using System;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator
{
    // What the console's memory card browser shows for the save: a title and a box with a
    // drawing of two connected computers.
    internal static class NetCNFIcon
    {
        private const int TextureSize = 128;

        public static byte[] Description(string icon)
        {
            byte[] data = new byte[964];
            using BinaryWriter writer = new(new MemoryStream(data));
            writer.Write("PS2D"u8);
            writer.Write((ushort)4);
            writer.Write((ushort)24); // The second line of the title starts here.
            writer.Write(0);
            writer.Write(0x60);
            foreach (int[] corner in (int[][])[[20, 28, 48], [20, 28, 48], [40, 56, 96], [40, 56, 96]])
            {
                foreach (int part in corner) writer.Write(part);
                writer.Write(0);
            }
            foreach (float value in (float[])[0.5f, 0.5f, 0.5f, 0, 0, -0.4f, -1, 0, -0.5f, -0.5f, 0.5f, 0,
                0.5f, 0.5f, 0.5f, 0, 0.35f, 0.35f, 0.35f, 0, 0.2f, 0.2f, 0.2f, 0, 0.3f, 0.3f, 0.3f, 0]) writer.Write(value);
            foreach (char letter in "Your NetworkConfiguration")
            {
                int code = letter switch { ' ' => 0x8140, <= 'Z' => 0x8260 + letter - 'A', _ => 0x8281 + letter - 'a' };
                writer.Write((byte)(code >> 8));
                writer.Write((byte)code);
            }
            for (int i = 0; i < 3; i++) Encoding.ASCII.GetBytes(icon).CopyTo(data, 260 + i * 64);
            return data;
        }

        public static byte[] Model()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            foreach (int value in (int[])[0x10000, 1, 7]) writer.Write(value);
            writer.Write(1f);
            writer.Write(36);
            const int half = 3000, middle = -4000;
            for (int axis = 0; axis < 3; axis++)
                for (int side = -1; side <= 1; side += 2)
                    foreach ((int u, int v) in ((int, int)[])[(0, 0), (1, 0), (0, 1), (1, 0), (1, 1), (0, 1)])
                    {
                        int across = (u * 2 - 1) * half, down = (v * 2 - 1) * half, out_ = side * half;
                        (int x, int y, int z) = axis switch
                        {
                            0 => (out_, down, across * side),
                            1 => (across, out_, -down * side),
                            _ => (across * -side, down, out_)
                        };
                        foreach (int value in (int[])[x, y + middle, z, 1024, axis == 0 ? side * 4096 : 0, axis == 1 ? side * 4096 : 0, axis == 2 ? side * 4096 : 0, 0, u * 4095, v * 4095])
                            writer.Write((short)value);
                        writer.Write(0x80808080u);
                    }
            foreach (int value in (int[])[1, 1]) writer.Write(value);
            writer.Write(1f);
            foreach (int value in (int[])[0, 1, 0, 1, 0]) writer.Write(value);
            writer.Write(1f);
            for (int y = 0; y < TextureSize; y++)
                for (int x = 0; x < TextureSize; x++) writer.Write(Texel(x, y));
            return stream.ToArray();
        }

        private static ushort Texel(int x, int y)
        {
            static bool In(int x, int y, int left, int top, int width, int height) => x >= left && y >= top && x < left + width && y < top + height;
            bool edge = x < 4 || y < 4 || x >= TextureSize - 4 || y >= TextureSize - 4;
            bool screen = In(x, y, 18, 24, 36, 24) || In(x, y, 74, 24, 36, 24);
            bool computer = In(x, y, 14, 20, 44, 32) || In(x, y, 70, 20, 44, 32) || In(x, y, 32, 52, 8, 8) || In(x, y, 88, 52, 8, 8) || In(x, y, 22, 60, 28, 5) || In(x, y, 78, 60, 28, 5);
            bool cable = In(x, y, 34, 65, 4, 27) || In(x, y, 90, 65, 4, 27) || In(x, y, 34, 88, 60, 4) || In(x, y, 56, 82, 16, 16);
            (int red, int green, int blue) = edge ? (12, 16, 24) : screen ? (9, 20, 29) : computer ? (28, 29, 30) : cable ? (30, 22, 12) : (4, 7, 13);
            return (ushort)(0x8000 | blue << 10 | green << 5 | red);
        }
    }
}
