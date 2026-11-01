using PX86;
using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS
{
    // GPU window snapshots and F10 previews do not depend on the legacy GS test harness.
    internal static class GSBitmapWriter
    {
        internal static void WritePng32(string path, int width, int height, byte[] bgraTopDown)
        {
            using MemoryStream compressed = new MemoryStream();
            using (ZLibStream zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true))
            {
                byte[] row = new byte[1 + width * 4]; // PNG filter 0 (None)
                for (int y = 0; y < height; y++)
                {
                    int source = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        int input = source + x * 4;
                        int output = 1 + x * 4;
                        row[output] = bgraTopDown[input + 2];
                        row[output + 1] = bgraTopDown[input + 1];
                        row[output + 2] = bgraTopDown[input];
                        row[output + 3] = 255; // Presented window is opaque.
                    }
                    zlib.Write(row);
                }
            }

            using FileStream file = new FileStream(path, FileMode.Create, FileAccess.Write);
            using BinaryWriter writer = new BinaryWriter(file);
            writer.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            byte[] header = new byte[13];
            header[0] = (byte)(width >> 24);
            header[1] = (byte)(width >> 16);
            header[2] = (byte)(width >> 8);
            header[3] = (byte)width;
            header[4] = (byte)(height >> 24);
            header[5] = (byte)(height >> 16);
            header[6] = (byte)(height >> 8);
            header[7] = (byte)height;
            header[8] = 8; // 8 bits per channel
            header[9] = 6; // RGBA
            WritePngChunk(writer, "IHDR", header);
            WritePngChunk(writer, "IDAT", compressed.ToArray());
            WritePngChunk(writer, "IEND", Array.Empty<byte>());
        }

        private static void WritePngChunk(BinaryWriter writer, string type, byte[] data)
        {
            int length = data.Length;
            writer.Write((byte)(length >> 24));
            writer.Write((byte)(length >> 16));
            writer.Write((byte)(length >> 8));
            writer.Write((byte)length);
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < 4; i++)
            {
                byte value = (byte)type[i];
                writer.Write(value);
                crc = UpdatePngCrc(crc, value);
            }
            writer.Write(data);
            for (int i = 0; i < data.Length; i++) crc = UpdatePngCrc(crc, data[i]);
            crc = ~crc;
            writer.Write((byte)(crc >> 24));
            writer.Write((byte)(crc >> 16));
            writer.Write((byte)(crc >> 8));
            writer.Write((byte)crc);
        }

        private static uint UpdatePngCrc(uint crc, byte value)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
            return crc;
        }

        internal static bool CaptureWindowClientToBmp(IntPtr hwnd, int width, int height, string path)
        {
            IntPtr srcDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;

            try
            {
                srcDc = GetDC(hwnd);
                if (srcDc == IntPtr.Zero)
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: GetDC failed.");
                    return false;
                }

                memDc = CreateCompatibleDC(srcDc);
                if (memDc == IntPtr.Zero)
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: CreateCompatibleDC failed.");
                    return false;
                }

                bitmap = CreateCompatibleBitmap(srcDc, width, height);
                if (bitmap == IntPtr.Zero)
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: CreateCompatibleBitmap failed.");
                    return false;
                }

                oldObj = SelectObject(memDc, bitmap);
                if (oldObj == IntPtr.Zero)
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: SelectObject failed.");
                    return false;
                }

                if (!BitBlt(memDc, 0, 0, width, height, srcDc, 0, 0, SRCCOPY))
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: BitBlt failed.");
                    return false;
                }

                byte[] bgra = new byte[width * height * 4];

                BITMAPINFO bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
                bmi.bmiHeader.biWidth = width;
                bmi.bmiHeader.biHeight = -height; // top-down, same orientation as the window
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = BI_RGB;

                int scanLines = GetDIBits(memDc, bitmap, 0, (uint)height, bgra, ref bmi, DIB_RGB_COLORS);
                if (scanLines == 0)
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[GS CAPTURE] Screenshot failed: GetDIBits failed.");
                    return false;
                }

                WriteBmp32(path, width, height, bgra);
                return true;
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                    SelectObject(memDc, oldObj);

                if (bitmap != IntPtr.Zero)
                    DeleteObject(bitmap);

                if (memDc != IntPtr.Zero)
                    DeleteDC(memDc);

                if (srcDc != IntPtr.Zero)
                    ReleaseDC(hwnd, srcDc);
            }
        }

        // The same file as WriteBmp32, built in memory.
        internal static byte[] Bmp32(int width, int height, byte[] bgraTopDown)
        {
            using var ms = new MemoryStream(54 + bgraTopDown.Length);
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
            {
                int pixelBytes = width * 4 * height;
                bw.Write((byte)'B');
                bw.Write((byte)'M');
                bw.Write(54 + pixelBytes);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(54);
                bw.Write(40);
                bw.Write(width);
                bw.Write(-height);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write(BI_RGB);
                bw.Write(pixelBytes);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(bgraTopDown);
            }
            return ms.ToArray();
        }

        internal static void WriteBmp32(string path, int width, int height, byte[] bgraTopDown)
        {
            int stride = width * 4;
            int pixelBytes = stride * height;
            int fileHeaderSize = 14;
            int dibHeaderSize = 40;
            int pixelOffset = fileHeaderSize + dibHeaderSize;
            int fileSize = pixelOffset + pixelBytes;

            using FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            using BinaryWriter bw = new BinaryWriter(fs);

            // BITMAPFILEHEADER
            bw.Write((byte)'B');
            bw.Write((byte)'M');
            bw.Write(fileSize);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(pixelOffset);

            // BITMAPINFOHEADER. Negative height means top-down BMP.
            bw.Write(dibHeaderSize);
            bw.Write(width);
            bw.Write(-height);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(BI_RGB);
            bw.Write(pixelBytes);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            bw.Write(bgraTopDown);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;
        private const uint SRCCOPY = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

    }
}
