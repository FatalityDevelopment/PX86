using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86
{
    // Image decoding only. The UI paints and composites through Vulkan;
    // Windows GDI+ is used only for initial PNG/JPEG decoding into GPU textures.
    internal static partial class UIImages
    {
        private static readonly object sync = new();
        private static IntPtr gdiplusToken;
        private static bool startupAttempted;

        static UIImages()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Release();
        }

        public static void ClearArtwork() => UIRasterCache.ClearArtwork();

        // Stream directly into the fixed 320x320 artwork slot. WebP's scaled
        // decoder never needs a full-resolution intermediate image.
        internal static bool DecodeArtworkInto(byte[] encoded, int length, int[] pixels, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (length <= 0 || length > encoded.Length || pixels.Length < 320 * 320) return false;
            lock (sync)
            {
                if (length >= 12 && IsWebP(encoded))
                {
                    try { return DecodeScaledWebP(encoded, length, pixels, out width, out height); }
                    catch (DllNotFoundException) { return false; }
                    catch (EntryPointNotFoundException) { return false; }
                    catch (BadImageFormatException) { return false; }
                }

                if (!EnsureStarted()) return false;
                IntPtr stream = SHCreateMemStream(encoded, (uint)length);
                if (stream == IntPtr.Zero) return false;
                IntPtr image = IntPtr.Zero;
                try
                {
                    if (GdipLoadImageFromStream(stream, out image) != 0 || image == IntPtr.Zero ||
                        GdipGetImageWidth(image, out uint sourceWidth) != 0 ||
                        GdipGetImageHeight(image, out uint sourceHeight) != 0 ||
                        sourceWidth == 0 || sourceHeight == 0 || sourceWidth > 8192 || sourceHeight > 8192)
                        return false;
                    int divisor = ArtworkDivisor((int)sourceWidth, (int)sourceHeight);
                    width = Math.Max(1, (int)sourceWidth / divisor);
                    height = Math.Max(1, (int)sourceHeight / divisor);
                    ImageRectangle bounds = new() { Width = (int)sourceWidth, Height = (int)sourceHeight };
                    if (GdipBitmapLockBits(image, ref bounds, 1, 0x26200A, out BitmapData data) != 0)
                        return false;
                    try
                    {
                        unsafe
                        {
                            byte* source = (byte*)data.Scan0;
                            for (int y = 0; y < height; y++)
                            {
                                int* row = (int*)(source + y * divisor * data.Stride);
                                for (int x = 0; x < width; x++)
                                    pixels[y * width + x] = row[x * divisor];
                            }
                        }
                    }
                    finally { GdipBitmapUnlockBits(image, ref data); }
                }
                finally
                {
                    if (image != IntPtr.Zero) GdipDisposeImage(image);
                    Marshal.Release(stream);
                }
                return true;
            }
        }

        private static int ArtworkDivisor(int width, int height)
        {
            int divisor = 1;
            while ((width + divisor - 1) / divisor > 320 || (height + divisor - 1) / divisor > 320) divisor++;
            return divisor;
        }

        // Decode the embedded transparent splash logo without filesystem I/O.
        // The animated fragments are generated from its pixels at runtime.
        public static bool TryReadEmbeddedPixels(string relativePath, out int[] pixels, out int width, out int height)
        {
            pixels = Array.Empty<int>();
            width = 0;
            height = 0;

            lock (sync)
            {
                if (!EnsureStarted())
                {
                    return false;
                }

                IntPtr image = LoadEmbedded(relativePath, out IntPtr backingStream);
                if (image == IntPtr.Zero)
                    return false;

                try
                {
                    if (GdipGetImageWidth(image, out uint imageWidth) != 0 || GdipGetImageHeight(image, out uint imageHeight) != 0 || imageWidth == 0 || imageHeight == 0 || imageWidth > 4096 || imageHeight > 4096)
                    {
                        return false;
                    }

                    ImageRectangle bounds = new ImageRectangle { Width = (int)imageWidth, Height = (int)imageHeight };

                    if (GdipBitmapLockBits(image, ref bounds, 1, 0x26200A, out BitmapData data) != 0)
                    {
                        return false;
                    }

                    try
                    {
                        width = bounds.Width;
                        height = bounds.Height;
                        pixels = new int[width * height];

                        for (int row = 0; row < height; row++)
                        {
                            Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * width, width);
                        }

                        return true;
                    }
                    finally
                    {
                        GdipBitmapUnlockBits(image, ref data);
                    }
                }
                finally
                {
                    GdipDisposeImage(image);
                    if (backingStream != IntPtr.Zero)
                        Marshal.Release(backingStream);
                }
            }
        }

        // Decode unchanged BGRA/alpha data for the UI-owned Vulkan atlas.
        // No GDI paint operation occurs on the GPU rendering path.
        internal static bool TryReadPixels(string? relativePath, byte[]? encoded,
            out int[] pixels, out int width, out int height, bool fullSize = false)
        {
            pixels = Array.Empty<int>();
            width = 0;
            height = 0;
            lock (sync)
            {
                // GameDB preserves encoded covers, including WebP. Decode WebP directly
                // for the Vulkan atlas; Windows GDI+ does not reliably support it.
                if (encoded != null && IsWebP(encoded))
                    return TryReadWebPPixels(encoded, out pixels, out width, out height);

                if (encoded == null && !string.IsNullOrWhiteSpace(relativePath) &&
                    Path.GetExtension(relativePath).Equals(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    string webpPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                        relativePath.Replace('/', Path.DirectorySeparatorChar)));
                    try
                    {
                        if (File.Exists(webpPath))
                        {
                            var file = new FileInfo(webpPath);
                            if (file.Length > 0 && file.Length <= 8 * 1024 * 1024)
                                return TryReadWebPPixels(File.ReadAllBytes(webpPath), out pixels, out width, out height);
                        }
                    }
                    catch (IOException) { return false; }
                    catch (UnauthorizedAccessException) { return false; }
                }

                if (!EnsureStarted()) return false;
                IntPtr stream = IntPtr.Zero;
                IntPtr image = IntPtr.Zero;
                try
                {
                    if (encoded != null && encoded.Length > 0)
                    {
                        stream = SHCreateMemStream(encoded, (uint)encoded.Length);
                        if (stream != IntPtr.Zero && GdipLoadImageFromStream(stream, out image) != 0)
                            image = IntPtr.Zero;
                    }
                    else if (!string.IsNullOrWhiteSpace(relativePath))
                    {
                        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                            relativePath.Replace('/', Path.DirectorySeparatorChar)));
                        bool embeddedOnly = relativePath.Equals("Resources/PlainLogo3.png", StringComparison.OrdinalIgnoreCase);
                        if (!embeddedOnly && File.Exists(path) && GdipLoadImageFromFile(path, out image) != 0)
                            image = IntPtr.Zero;
                        if (image == IntPtr.Zero)
                            image = LoadEmbedded(relativePath, out stream);
                    }
                    if (image == IntPtr.Zero ||
                        GdipGetImageWidth(image, out uint sourceWidth) != 0 ||
                        GdipGetImageHeight(image, out uint sourceHeight) != 0 ||
                        sourceWidth == 0 || sourceHeight == 0 || sourceWidth > 8192 || sourceHeight > 8192)
                        return false;

                    var bounds = new ImageRectangle { Width = (int)sourceWidth, Height = (int)sourceHeight };
                    if (GdipBitmapLockBits(image, ref bounds, 1, 0x26200A, out BitmapData data) != 0)
                        return false;
                    try
                    {
                        int w = bounds.Width, h = bounds.Height;
                        int[] full = new int[checked(w * h)];
                        for (int row = 0; row < h; row++)
                            Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), full, row * w, w);

                        // The original encoded artwork remains unchanged in Games.gdb.
                        // Draw only a display-resolution copy: six 768x768 covers
                        // cannot fit the UI's 2048x2048 atlas at the same time.
                        int maximumDimension = fullSize ? int.MaxValue : encoded != null ? 320 : 768;
                        int divisor = 1;
                        while ((w + divisor - 1) / divisor > maximumDimension ||
                               (h + divisor - 1) / divisor > maximumDimension)
                            divisor++;
                        width = Math.Max(1, w / divisor);
                        height = Math.Max(1, h / divisor);
                        if (divisor == 1) pixels = full;
                        else
                        {
                            pixels = new int[width * height];
                            for (int y = 0; y < height; y++)
                                for (int x = 0; x < width; x++)
                                    pixels[y * width + x] = full[(y * divisor) * w + x * divisor];
                        }
                        return true;
                    }
                    finally { GdipBitmapUnlockBits(image, ref data); }
                }
                finally
                {
                    if (image != IntPtr.Zero) GdipDisposeImage(image);
                    if (stream != IntPtr.Zero) Marshal.Release(stream);
                }
            }
        }


        private static IntPtr LoadEmbedded(string relativePath, out IntPtr backingStream)
        {
            backingStream = IntPtr.Zero;

            var assembly = typeof(UserInterface).Assembly;
            string? resourceName = null;
            string suffix = relativePath.Replace('/', '.').Replace('\\', '.');

            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    resourceName = name;
                    break;
                }
            }

            if (resourceName == null)
            {
                return IntPtr.Zero;
            }

            using Stream? resource = assembly.GetManifestResourceStream(resourceName);
            if (resource == null)
            {
                return IntPtr.Zero;
            }

            using MemoryStream bytes = new MemoryStream();
            resource.CopyTo(bytes);
            byte[] data = bytes.ToArray();
            backingStream = SHCreateMemStream(data, (uint)data.Length);

            if (backingStream == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            if (GdipLoadImageFromStream(backingStream, out IntPtr bitmap) == 0 && bitmap != IntPtr.Zero)
            {
                return bitmap;
            }

            Marshal.Release(backingStream);
            backingStream = IntPtr.Zero;
            return IntPtr.Zero;
        }


        private static bool EnsureStarted()
        {
            if (startupAttempted)
            {
                return gdiplusToken != IntPtr.Zero;
            }

            startupAttempted = true;
            GdiplusStartupInput input = new GdiplusStartupInput { Version = 1 };
            return GdiplusStartup(out gdiplusToken, ref input, IntPtr.Zero) == 0;
        }

        private static void Release()
        {
            lock (sync)
            {
                if (gdiplusToken != IntPtr.Zero)
                {
                    GdiplusShutdown(gdiplusToken);
                    gdiplusToken = IntPtr.Zero;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GdiplusStartupInput
        {
            public uint Version;
            public IntPtr DebugEventCallback;
            public int SuppressBackgroundThread;
            public int SuppressExternalCodecs;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ImageRectangle
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapData
        {
            public uint Width;
            public uint Height;
            public int Stride;
            public int PixelFormat;
            public IntPtr Scan0;
            public IntPtr Reserved;
        }


        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern void GdiplusShutdown(IntPtr token);

        [DllImport("shlwapi.dll", ExactSpelling = true)]
        private static extern IntPtr SHCreateMemStream(byte[] data, uint length);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipLoadImageFromStream(IntPtr stream, out IntPtr image);

        [DllImport("gdiplus.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GdipLoadImageFromFile(string filename, out IntPtr image);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipGetImageWidth(IntPtr image, out uint width);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipGetImageHeight(IntPtr image, out uint height);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipDisposeImage(IntPtr image);


        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipBitmapLockBits(IntPtr bitmap, ref ImageRectangle rect, uint flags, int pixelFormat, out BitmapData data);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        private static extern int GdipBitmapUnlockBits(IntPtr bitmap, ref BitmapData data);

    }
}
