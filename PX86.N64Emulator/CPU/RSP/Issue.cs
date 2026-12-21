using Op = PX86.RSP.OpIndexes;
using Entry = PX86.RSP.ICacheEntry;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        // SGI RSP Programmer's Guide, pp. 39-44. Vector memory operations and
        // coprocessor transfers use the scalar issue slot. A scalar load uses
        // bit 0 of the result mask, since r0 can never be a dependency.
        internal readonly record struct Issue(uint ScalarReads, uint ScalarWrites,
            uint VectorReads, uint VectorWrites, bool Store)
        {
            internal static Issue Decode(in Entry op)
            {
                uint scalar = (op.Flags & PX86.RSP.DelayedScalarResult) != 0 ? (1u << op.Rt) & ~1u : 0;
                if ((op.Flags & PX86.RSP.PipelineLoad) != 0) scalar |= 1;
                uint reads = 0, writes = 0;
                if (op.Index is >= Op.ASM_VABS and <= Op.ASM_VXOR)
                {
                    if (op.Index != Op.ASM_VNOP)
                    {
                        writes = 1u << op.Vd;
                        reads = op.Index switch
                        {
                            Op.ASM_VSAR or Op.ASM_VMACQ => 0,
                            Op.ASM_VMOV or Op.ASM_VRCP or Op.ASM_VRCPH or Op.ASM_VRCPL or
                            Op.ASM_VRSQ or Op.ASM_VRSQH or Op.ASM_VRSQL or
                            Op.ASM_VRNDN or Op.ASM_VRNDP => 1u << op.Vt,
                            _ => (1u << op.Vs) | (1u << op.Vt)
                        };
                    }
                }
                else if (op.Index == Op.ASM_MTC2) writes = 1u << op.Rd;
                else if (op.Index == Op.ASM_MFC2) reads = 1u << op.Rd;
                else if (op.Raw32 >> 26 == 0x32)
                    writes = op.Index == Op.ASM_LTV ? 255u << (op.Rt & 24) : 1u << op.Rt;
                else if (op.Raw32 >> 26 == 0x3a)
                    reads = op.Index == Op.ASM_STV ? 255u << (op.Rt & 24) : 1u << op.Rt;
                return new(op.ScalarReadMask, scalar, reads, writes, (op.Flags & PX86.RSP.PipelineStore) != 0);
            }

            internal static bool IsBranch(uint word) => word >> 26 is >= 1 and <= 7 ||
                (word >> 26 == 0 && (word & 63) is 8 or 9);

            internal static bool CanPair(in Entry first, in Entry second)
            {
                if (first.Width != 4 || second.Width != 4 ||
                    (first.Index is >= Op.ASM_VABS and <= Op.ASM_VXOR) ==
                    (second.Index is >= Op.ASM_VABS and <= Op.ASM_VXOR))
                    return false;
                // Do not move an instruction across a DMA, halt or control handoff.
                if (first.Index is Op.ASM_MTC0 or Op.ASM_BREAK || second.Index == Op.ASM_BREAK ||
                    IsBranch(first.Raw32))
                    return false;
                Issue a = Decode(first), b = Decode(second);
                return (a.VectorWrites & (b.VectorReads | b.VectorWrites)) == 0 &&
                       (b.VectorWrites & a.VectorReads) == 0;
            }

            internal Issue With(in Issue other) => new(ScalarReads | other.ScalarReads,
                ScalarWrites | other.ScalarWrites, VectorReads | other.VectorReads,
                VectorWrites | other.VectorWrites, Store || other.Store);
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct Pipeline
        {
            public uint S0, V0, S1, V1, V2;

            internal readonly bool Blocked(in Issue issue) =>
                ((S0 | S1) & issue.ScalarReads) != 0 ||
                ((V0 | V1 | V2) & issue.VectorReads) != 0 ||
                (issue.Store && (S1 & 1) != 0);

            internal void Shift(in Issue issue)
            {
                V2 = V1;
                V1 = V0;
                S1 = S0;
                V0 = issue.VectorWrites;
                S0 = issue.ScalarWrites;
            }

            internal int Advance(in Issue issue)
            {
                int clocks = 1;
                while (Blocked(issue))
                {
                    Shift(default);
                    clocks++;
                }
                Shift(issue);
                return clocks;
            }
        }
    }
}
