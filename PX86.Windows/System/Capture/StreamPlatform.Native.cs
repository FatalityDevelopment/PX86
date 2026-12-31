using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PX86;

internal abstract partial class StreamPlatform
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    private static unsafe byte[] Protect(byte[] input, bool encrypt)
    {
        fixed (byte* bytes = input)
        {
            Blob source = new() { Size = input.Length, Data = (IntPtr)bytes };
            const uint NoPrompt = 1; // CRYPTPROTECT_UI_FORBIDDEN
            if (!(encrypt ? CryptProtectData(ref source, null, 0, 0, 0, NoPrompt, out Blob result)
                : CryptUnprotectData(ref source, 0, 0, 0, 0, NoPrompt, out result)))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            byte[] output = new byte[result.Size];
            Marshal.Copy(result.Data, output, 0, result.Size);
            new Span<byte>((void*)result.Data, result.Size).Clear();
            LocalFree(result.Data);
            return output;
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
