using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator.CPU;

// Native shared chain sections, initialized once alongside the executable arena.
// The generated code uses the Windows x64 ABI and has its own unwind records.
// No native DLL loading, interpreter, or managed instruction dispatch.
internal static unsafe partial class NativeCold
{
    private static nint image;
    private static bool unwindRegistered;
    [DllImport("kernel32.dll")]
    private static extern byte RtlAddFunctionTable(nint table, uint count, ulong baseAddress);
    [DllImport("kernel32.dll")]
    private static extern byte RtlDeleteFunctionTable(nint table);

    internal static int Init()
    {
        image = SystemMemory.Allocate(ImageSize);
        if (image == 0) return -2;
        CopyCode();
        if (!SystemMemory.MakeExecutable(image, ImageSize) ||
            !SystemMemory.FlushCode(image, ImageSize) ||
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
        SystemMemory.Free(image);
        image = 0;
    }
}
