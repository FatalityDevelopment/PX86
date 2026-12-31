using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public static partial class GameConsole
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct HeapOptimizeResources
        {
            public uint Version, Flags;
        }

        [DllImport("kernel32.dll")]
        private static extern unsafe bool HeapSetInformation(nint heap, int information, void* data, nuint size);

        // The process heaps keep the pages of what was freed (the graphics driver's allocations
        // for the closed game, mostly) until told to return them.
        private static unsafe void ReleaseFreedHeap()
        {
            if (!OperatingSystem.IsWindows()) return;
            HeapOptimizeResources request = new() { Version = 1 };
            HeapSetInformation(0, 3, &request, (nuint)sizeof(HeapOptimizeResources)); // every heap, HeapOptimizeResources
        }
    }
}
