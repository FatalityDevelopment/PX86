using System.Runtime.Intrinsics;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Copies into memory the graphics card reads. The runtime's own copy turns to string
        // instructions for longer blocks, which write such memory a few bytes at a time.
        private static void CopyToGpu(void* source, void* destination, long bytes)
        {
            byte* from = (byte*)source, to = (byte*)destination;
            if (bytes < 32)
            {
                for (; bytes >= 8; bytes -= 8, from += 8, to += 8) *(ulong*)to = *(ulong*)from;
                for (; bytes > 0; bytes--) *to++ = *from++;
                return;
            }
            byte* last = from + bytes - 32;
            byte* lastTo = to + bytes - 32;
            for (; from + 96 < last; from += 128, to += 128)
            {
                Vector256<byte> a = Vector256.Load(from), b = Vector256.Load(from + 32);
                Vector256<byte> c = Vector256.Load(from + 64), d = Vector256.Load(from + 96);
                a.Store(to);
                b.Store(to + 32);
                c.Store(to + 64);
                d.Store(to + 96);
            }
            for (; from < last; from += 32, to += 32) Vector256.Load(from).Store(to);
            Vector256.Load(last).Store(lastTo);
        }
    }
}
