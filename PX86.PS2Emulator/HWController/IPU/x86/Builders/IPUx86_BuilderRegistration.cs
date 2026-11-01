using PX86;
namespace PX86.PS2Emulator.HWController
{
    internal static partial class IPUx86_MMIOBuilder
    {
        internal static void Init(IPUx86BuildContext c) => c.Add(10, Emit);
    }
    internal static partial class BitReaderx86_Builder
    {
        internal static void Init(IPUx86BuildContext c)
        {
            c.Add(20, EmitA);
            c.Add(70, EmitB);
            c.Add(110, EmitC);
        }
    }
    internal static partial class MPEG2x86_Builder
    {
        internal static void Init(IPUx86BuildContext c)
        {
            c.Add(30, EmitCommand);
            c.Add(40, EmitBlocks);
            c.Add(90, EmitAC);
            c.Add(100, EmitVdec);
        }
    }
    internal static partial class CSCx86_Builder
    {
        internal static void Init(IPUx86BuildContext c) => c.Add(50, Emit);
    }
    internal static partial class DMAx86_Builder
    {
        internal static void Init(IPUx86BuildContext c) => c.Add(60, Emit);
    }
    internal static partial class IDCTx86_Builder
    {
        internal static void Init(IPUx86BuildContext c) => c.Add(80, Emit);
    }
}
