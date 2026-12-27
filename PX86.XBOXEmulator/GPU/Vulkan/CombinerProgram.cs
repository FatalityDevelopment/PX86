using PX86.XBOXEmulator.HWController;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        // The register combiners of a draw as a short list of operations for the
        // pixel shader. Outputs nothing reads, zero products and factors of one are
        // dropped; the arithmetic of what is left is unchanged.
        internal sealed class CombinerProgram
        {
            internal const int KeyWords = (0x194C - 0x18C0) / 4;
            private const int Control = (0x1940 - 0x18C0) / 4, MaxSteps = NV2A.CombinerProgramWords / 4;
            // An operation: bits 0-3, 4-7 and 8-11 are the destinations of CD, AB and the
            // sum, 12-14 and 15-17 the stage constants, 18-20 the output scale.
            internal const uint UseAB = 1u << 21, UseCD = 1u << 22, DotAB = 1u << 23, DotCD = 1u << 24, Mux = 1u << 25,
                MuxMsb = 1u << 26, BlueCD = 1u << 27, BlueAB = 1u << 28, OneB = 1u << 29, OneD = 1u << 30;
            internal const uint FinalA = 1, FinalC = 2, FinalD = 4, FinalProduct = 8, FinalSum = 16;
            private const uint Writable = 0x3F30;

            private struct Op { internal uint Inputs, Flags, Reads, Writes; }

            internal readonly uint[] Key = new uint[KeyWords];
            // A step is a color and an alpha operation (inputs, flags) that read the
            // registers before either stores.
            internal readonly uint[] Words = new uint[MaxSteps * 4];
            internal int Count;
            internal uint Final0, Final1;
            // Registers the program reads before writing them: bit n is the color of
            // register n, bit 16+n its alpha.
            internal uint EntryReads;
            internal uint Batch;
            internal int Offset;

            private readonly Op[] ops = new Op[8 * 2], steps = new Op[MaxSteps * 2];

            private static uint Field(uint field, bool stage)
            {
                uint r = field & 15;
                return r is 0 or 6 or 7 || (stage && r >= 14) ? field & 0xE0u : field;
            }
            private static bool Zero(uint field) => (field & 15) == 0 && (field >> 5) is 0 or 6 or 7;
            private static bool One(uint field) => (field & 15) == 0 && (field >> 5) is 1 or 3;
            private static uint Reads(uint field)
            {
                uint r = field & 15;
                return ((1u << (int)r) & Writable) == 0 ? 0 : (field & 16) != 0 ? 0x10000u << (int)r : 1u << (int)r;
            }

            private static bool Product(ref uint x, ref uint y, ref uint reads, out bool one)
            {
                one = false;
                if (Zero(x) || Zero(y)) { x = y = 0; return false; }
                if (One(x) && !One(y)) (x, y) = (y, x);
                one = One(y);
                reads |= Reads(x) | Reads(y);
                return true;
            }

            internal void Build(ReadOnlySpan<uint> key)
            {
                key.CopyTo(Key);
                uint live = BuildFinal(key[Control + 1], key[Control + 2]);
                uint control = key[Control];
                int stages = (int)Math.Min(control & 255, 8u);
                for (int i = stages - 1; i >= 0; i--)
                {
                    uint before = live;
                    Op alpha = BuildHalf(key, control, i, true, before, out uint alphaWrites);
                    Op color = BuildHalf(key, control, i, false, before & ~alphaWrites, out uint colorWrites);
                    ops[i * 2] = color; ops[i * 2 + 1] = alpha;
                    live = (before & ~(alphaWrites | colorWrites)) | color.Reads | alpha.Reads;
                }
                EntryReads = live;
                Array.Clear(steps);
                Count = 0;
                for (int i = 0; i < stages; i++) Place(in ops[i * 2], in ops[i * 2 + 1]);
                for (int i = 0; i < Count * 2; i++)
                {
                    Words[i * 2] = steps[i].Inputs;
                    Words[i * 2 + 1] = steps[i].Flags;
                }
            }

            private uint BuildFinal(uint word0, uint word1)
            {
                // A disabled final combiner leaves the last general stage's R0 intact.
                if ((word0 | word1) == 0) { word0 = 0x0C; word1 = 0x1C00; }
                uint a = Field(word0 >> 24, false), b = Field((word0 >> 16) & 255, false), c = Field((word0 >> 8) & 255, false), d = Field(word0 & 255, false);
                uint g = Field((word1 >> 8) & 255, false), e = Field(word1 >> 24, true), f = Field((word1 >> 16) & 255, true);
                uint flags = 0;
                if (Zero(a)) b = 0; else flags |= FinalA;
                if (Zero(c) || ((flags & FinalA) != 0 && One(a))) c = 0; else flags |= FinalC;
                if (!Zero(d)) flags |= FinalD;
                uint used = Named(a) | Named(b) | Named(c) | Named(d) | Named(g);
                uint live = Reads(a) | Reads(b) | Reads(c) | Reads(d) | Reads(g);
                if ((used & 0x8000) != 0) { flags |= FinalProduct; live |= Reads(e) | Reads(f) | Both(e) | Both(f); }
                else e = f = 0;
                if ((used & 0x4000) != 0) { flags |= FinalSum; live |= Both(5) | Both(12); }
                Final0 = (a << 24) | (b << 16) | (c << 8) | d;
                Final1 = (e << 24) | (f << 16) | (g << 8) | (word1 & 0xE0) | flags;
                return live;
            }
            private static uint Named(uint field) => 1u << (int)(field & 15);
            private static uint Both(uint field) => ((1u << (int)(field & 15)) & Writable) * 0x10001u;

            private static Op BuildHalf(ReadOnlySpan<uint> key, uint control, int i, bool alpha, uint live, out uint writes)
            {
                uint inputs = key[(alpha ? 0 : 16) + i], outputs = key[(alpha ? 8 : 24) + i];
                Op op = default;
                writes = 0;
                // In reverse store order: a later destination naming the same register wins.
                for (int output = 2; output >= 0; output--)
                {
                    uint dest = output == 2 ? (outputs >> 8) & 15 : output == 1 ? outputs & 15 : (outputs >> 4) & 15;
                    uint color = (1u << (int)dest) & Writable;
                    if (color == 0) continue;
                    uint blue = alpha || output == 2 ? 0 : output == 1 ? (outputs >> 18) & 1 : (outputs >> 19) & 1;
                    uint stored = (alpha ? 0 : color) | (alpha || blue != 0 ? color << 16 : 0);
                    if ((stored & live & ~writes) != 0)
                    {
                        op.Flags |= dest << (output == 2 ? 8 : output == 1 ? 0 : 4);
                        if (blue != 0) op.Flags |= output == 1 ? BlueCD : BlueAB;
                        op.Writes |= stored;
                    }
                    writes |= stored;
                }
                if (op.Flags == 0) return op;
                bool sum = (op.Flags & 0xF00) != 0;
                uint a = Field(inputs >> 24, true), b = Field((inputs >> 16) & 255, true), c = Field((inputs >> 8) & 255, true), d = Field(inputs & 255, true);
                if ((sum || (op.Flags & 0xF0) != 0) && Product(ref a, ref b, ref op.Reads, out bool oneB))
                    op.Flags |= UseAB | (!alpha && (outputs & 8192) != 0 ? DotAB : oneB ? OneB : 0);
                else a = b = 0;
                if ((sum || (op.Flags & 0xF) != 0) && Product(ref c, ref d, ref op.Reads, out bool oneD))
                    op.Flags |= UseCD | (!alpha && (outputs & 4096) != 0 ? DotCD : oneD ? OneD : 0);
                else c = d = 0;
                if (sum && (outputs & 16384) != 0 && (op.Flags & (UseAB | UseCD)) != 0)
                {
                    op.Flags |= Mux | ((control & 0xF00) != 0 ? MuxMsb : 0);
                    op.Reads |= 0x10000u << 12;
                }
                op.Flags |= ((control & 0xF000) != 0 ? (uint)i << 12 : 0) | ((control & 0xFFFF0000) != 0 ? (uint)i << 15 : 0) |
                    (((outputs >> 15) & 7) << 18);
                op.Inputs = (a << 24) | (b << 16) | (c << 8) | d;
                return op;
            }

            // Every operation goes to the first step that keeps its order with the ones
            // placed before it, so independent stages share a step.
            private void Place(in Op color, in Op alpha)
            {
                int first = Earliest(in color, 0), second = Earliest(in alpha, 1);
                if (color.Flags != 0 && alpha.Flags != 0)
                {
                    // Both halves of a stage read the registers as they were before it,
                    // and the alpha half stores last.
                    bool alphaFirst = (alpha.Reads & color.Writes) != 0;
                    bool colorFirst = (color.Reads & alpha.Writes) != 0 || (color.Writes & alpha.Writes) != 0;
                    if ((alphaFirst && second > first) || (colorFirst && first > second))
                    {
                        first = Math.Max(first, second);
                        while (steps[first * 2].Flags != 0 || steps[first * 2 + 1].Flags != 0) first++;
                        second = first;
                    }
                }
                if (color.Flags != 0) { steps[first * 2] = color; Count = Math.Max(Count, first + 1); }
                if (alpha.Flags != 0) { steps[second * 2 + 1] = alpha; Count = Math.Max(Count, second + 1); }
            }
            private int Earliest(in Op op, int slot)
            {
                int step = 0;
                for (int i = 0; i < Count * 2; i++)
                {
                    ref Op placed = ref steps[i];
                    if (placed.Flags == 0) continue;
                    if ((placed.Writes & (op.Reads | op.Writes)) != 0) step = Math.Max(step, i / 2 + 1);
                    else if ((placed.Reads & op.Writes) != 0) step = Math.Max(step, i / 2);
                }
                while (steps[step * 2 + slot].Flags != 0) step++;
                return step;
            }
        }

        private const int CombinerCacheSize = 1024;
        private readonly CombinerProgram?[] combinerCache = new CombinerProgram?[CombinerCacheSize];
        private uint combinerBatch;
        private int combinerWords;

        private CombinerProgram FindCombinerProgram(ReadOnlySpan<uint> key)
        {
            uint hash = 0;
            foreach (uint word in key) hash = System.Numerics.BitOperations.Crc32C(hash, word);
            ref CombinerProgram? entry = ref combinerCache[hash & (CombinerCacheSize - 1)];
            if (entry == null || !key.SequenceEqual(entry.Key))
            {
                entry ??= new CombinerProgram();
                entry.Build(key);
                entry.Batch = 0;
            }
            return entry;
        }

        // Replaces the combiner words of every draw by its program, stored once per
        // submission at the end of the storage.
        private void PrepareCombiners(ReadOnlySpan<NV2A.SurfaceTransfer> transfers)
        {
            uint[] words = executing.Draw;
            if (++combinerBatch == 0) combinerBatch = 1;
            combinerWords = 0;
            CombinerProgram? program = null;
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
            {
                if (transfer.Operation != 4) continue;
                int registers = (int)transfer.Mask + NV2A.DrawRasterRegisters - 0x1800 / 4;
                Span<uint> key = words.AsSpan(registers + 0x18C0 / 4, CombinerProgram.KeyWords);
                if (program == null || !key.SequenceEqual(program.Key)) program = FindCombinerProgram(key);
                if (program.Batch != combinerBatch)
                {
                    program.Batch = combinerBatch;
                    program.Offset = NV2A.DrawDataLimit + combinerWords;
                    program.Words.AsSpan(0, program.Count * 4).CopyTo(words.AsSpan(program.Offset));
                    combinerWords += program.Count * 4;
                }
                words[registers + 0x1940 / 4] = (uint)program.Count | ((uint)program.Offset << 8);
                words[registers + 0x1944 / 4] = program.Final0;
                words[registers + 0x1948 / 4] = program.Final1;
                DropUnusedStages(ref words[registers + 0x199C / 4], words.AsSpan(registers + 0x19CC / 4, 4), program.EntryReads);
            }
        }

        // A plain texture fetch that no combiner and no later stage reads.
        private static void DropUnusedStages(ref uint stages, ReadOnlySpan<uint> control, uint reads)
        {
            if ((stages & 31) != 0 && (reads & (0x10000u << 12)) != 0) reads |= 0x10000u << 8;
            for (int stage = 3; stage >= 0; stage--)
            {
                uint mode = (stages >> (stage * 5)) & 31;
                if (mode > 4) return;
                if (mode is 1 or 2 or 3 && (reads & (0x10001u << (8 + stage))) == 0 && (control[stage] & 4) == 0)
                    stages &= ~(31u << (stage * 5));
            }
        }
    }
}
