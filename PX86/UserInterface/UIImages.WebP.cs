using System;
using System.Runtime.InteropServices;

namespace PX86
{
    internal static partial class UIImages
    {
        private static bool IsWebP(byte[] bytes)
        {
            return bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                   bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);
        }

        // The libwebp advanced decoder scales directly into the caller-owned
        // 320x320 BGRA slot. No full-resolution image buffers are allocated.
        // Layout is the documented WebPDecoderConfig on Windows x64:
        // input[0..39], output[40..159], options[160..239].
        [StructLayout(LayoutKind.Explicit, Size = 240)]
        private struct WebPDecoderConfig
        {
            [FieldOffset(40)] public int ColorSpace;
            [FieldOffset(52)] public int ExternalMemory;
            [FieldOffset(56)] public IntPtr OutputPixels;
            [FieldOffset(64)] public int OutputStride;
            [FieldOffset(72)] public nuint OutputSize;
            [FieldOffset(188)] public int UseScaling;
            [FieldOffset(192)] public int ScaledWidth;
            [FieldOffset(196)] public int ScaledHeight;
        }

        private static unsafe bool DecodeScaledWebP(byte[] encoded, int length, int[] pixels, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (length < 12 || length > encoded.Length || pixels.Length < 320 * 320 ||
                WebPGetInfo(encoded, (nuint)length, out int sourceWidth, out int sourceHeight) == 0 ||
                sourceWidth <= 0 || sourceHeight <= 0 || sourceWidth > 8192 || sourceHeight > 8192)
                return false;

            int divisor = ArtworkDivisor(sourceWidth, sourceHeight);
            int scaledWidth = Math.Max(1, sourceWidth / divisor);
            int scaledHeight = Math.Max(1, sourceHeight / divisor);
            WebPDecoderConfig config = default;
            // WebPDecoder ABI 0x0209, unchanged across the bundled libwebp 1.x builds.
            if (WebPInitDecoderConfigInternal(ref config, 0x0209) == 0)
                return false;

            config.ColorSpace = 3; // MODE_BGRA
            config.ExternalMemory = 1;
            config.UseScaling = 1;
            config.ScaledWidth = scaledWidth;
            config.ScaledHeight = scaledHeight;
            config.OutputStride = scaledWidth * 4;
            config.OutputSize = (nuint)(pixels.Length * sizeof(int));
            fixed (int* output = pixels)
            {
                config.OutputPixels = (IntPtr)output;
                int status = WebPDecode(encoded, (nuint)length, ref config);
                WebPFreeDecBuffer((IntPtr)(&config) + 40);
                if (status != 0) return false; // VP8_STATUS_OK
            }
            width = scaledWidth;
            height = scaledHeight;
            return true;
        }

        // Small, immutable UI assets can use the same decoder without retaining
        // a second full-resolution decode of the cover.
        private static bool TryReadWebPPixels(byte[] encoded, out int[] pixels, out int width, out int height)
        {
            pixels = [];
            width = 0;
            height = 0;
            if (!IsWebP(encoded) || encoded.Length > 32 * 1024 * 1024)
                return false;
            try
            {
                int[] decoded = new int[320 * 320];
                if (!DecodeScaledWebP(encoded, encoded.Length, decoded, out width, out height))
                    return false;
                pixels = decoded;
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (BadImageFormatException) { return false; }
        }

        // libwebp ships with the Windows x64 NuGet package. No image conversions or
        // dependencies are introduced in the GameDB server.
        [DllImport("libwebp_x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "WebPGetInfo")]
        internal static extern int WebPGetInfo(byte[] data, nuint size, out int width, out int height);

        [DllImport("libwebp_x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "WebPInitDecoderConfigInternal")]
        private static extern int WebPInitDecoderConfigInternal(ref WebPDecoderConfig config, int abiVersion);

        [DllImport("libwebp_x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "WebPDecode")]
        private static extern int WebPDecode(byte[] data, nuint size, ref WebPDecoderConfig config);

        [DllImport("libwebp_x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "WebPFreeDecBuffer")]
        private static extern void WebPFreeDecBuffer(IntPtr buffer);
    }
}
