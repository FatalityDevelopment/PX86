using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator.CPU;

// Native shared chain sections, initialized once alongside the executable arena.
// The generated code uses the Windows x64 ABI and has its own unwind records.
// No native DLL loading, interpreter, or managed instruction dispatch.
internal static unsafe partial class NativeCold
{
    private static nint image;
    private static bool unwindRegistered;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualFree(nint address, nuint size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualProtect(nint address, nuint size, uint protection, out uint previous);
    [DllImport("kernel32.dll")]
    private static extern int FlushInstructionCache(nint process, nint address, nuint size);
    [DllImport("kernel32.dll")]
    private static extern byte RtlAddFunctionTable(nint table, uint count, ulong baseAddress);
    [DllImport("kernel32.dll")]
    private static extern byte RtlDeleteFunctionTable(nint table);

    internal static int Init()
    {
        image = VirtualAlloc(0, ImageSize, 0x3000, 0x04);
        if (image == 0) return -2;
        CopyCode();
        if (VirtualProtect(image, ImageSize, 0x20, out _) == 0 ||
            FlushInstructionCache((nint)(-1), image, ImageSize) == 0 ||
            RtlAddFunctionTable(image + UnwindOffset, UnwindCount, (ulong)(nuint)image) == 0)
        { Dispose(); return -2; }
        unwindRegistered = true;
        return 0;
    }
    internal static void Dispose()
    {
        if (image == 0) return;
        if (unwindRegistered) RtlDeleteFunctionTable(image + UnwindOffset);
        unwindRegistered = false;
        VirtualFree(image, 0, 0x8000);
        image = 0;
    }
}
