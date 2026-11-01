using PX86;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class IPUx86BuildContext
    {
        internal readonly IPU Ipu;
        internal readonly IPUX64Assembler Assembler = new IPUX64Assembler();
        private readonly List<Section> sections = new List<Section>(16);

        private readonly struct Section
        {
            internal readonly int Order;
            internal readonly Action<IPUX64Assembler> Emit;
            internal Section(int order, Action<IPUX64Assembler> emit) { Order = order; Emit = emit; }
        }

        internal IPUx86BuildContext(IPU ipu) => Ipu = ipu;
        internal void Add(int order, Action<IPUX64Assembler> emit)
        {
            if (emit == null) throw new ArgumentNullException(nameof(emit));
            sections.Add(new Section(order, emit));
        }
        internal void EmitAll()
        {
            sections.Sort(static (a, b) => a.Order.CompareTo(b.Order));
            for (int i = 0; i < sections.Count; i++) sections[i].Emit(Assembler);
        }
    }
}
