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
            internal uint DirectColor, DirectAlpha;
            internal bool Direct, Short;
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
                BuildFormulas();
            }

            // The program as one formula per half: a product, plus a second product, times more
            // factors, then a scale. Values stay within 0..1, so clamps and factors of one
            // between the steps change nothing. A factor is a byte: bits 0-2 texture 0-3,
            // diffuse, specular or one of two constants, then alpha, one minus, and in use.
            private struct Formula { internal uint First, Second, Rest, Scale; internal bool Zero, Bad; }
            private const uint FactorAlpha = 8, FactorInverse = 16, FactorUsed = 32, FactorOne = 64;
            private static readonly Formula[] values = new Formula[32]; // color and alpha of each register, only while building
            private static readonly Formula None = new() { Bad = true }, Nothing = new() { Zero = true };
            internal const int ShortWords = 8;
            private const uint ShortFog = 1u << 6, ShortSum = 1u << 7, ShortZeroColor = 1u << 8, ShortZeroAlpha = 1u << 9;
            private uint constantA, constantB;

            // The formulas that need only texture 0, once each: diffuse, specular, a constant.
            private const uint TextureColor = 1, TextureAlpha = 2, DiffuseColor = 4, DiffuseAlpha = 8, SpecularColor = 16, SpecularAlpha = 32,
                ConstantColor = 64, ConstantAlpha = 128, DirectZero = 1u << 15, DirectScale = 7u << 16, DirectFog = 1u << 19, DirectSum = 1u << 20,
                ShortForm = 1u << 30, NotDirect = 1u << 31;

            // The color form goes to a free word of the first sampler. A direct draw has one
            // texture at most: the constant factor (red, green, blue, alpha), the fog color and
            // the alpha form take the place of the third sampler. Registers from 0x1800.
            internal const int DirectWord = 0x18DC / 4;
            internal void WriteDirect(Span<uint> registers, uint stages)
            {
                bool direct = Direct && (stages & ~31u) == 0;
                registers[DirectWord - 0x1800 / 4] = (direct ? DirectColor : NotDirect) | (Short ? ShortForm : 0);
                if (!direct) return;
                Span<uint> words = registers.Slice((0x1900 - 0x1800) / 4, 8);
                for (int shift = 16, i = 0; i < 3; shift -= 8, i++) words[i] = Constant(registers, DirectColor, shift);
                words[3] = Constant(registers, DirectAlpha, 24);
                words[7] = DirectAlpha;
                uint fog = registers[(0x1980 - 0x1800) / 4];
                for (int shift = 16, i = 4; i < 7; shift -= 8, i++) words[i] = BitConverter.SingleToUInt32Bits(Unorm(fog, shift));
            }
            internal static bool IsDirect(uint form) => (form & NotDirect) == 0;
            internal static bool IsShort(uint form) => (form & ShortForm) != 0;
            private static float Unorm(uint word, int shift) => ((word >> shift) & 255) * (1f / 255f);
            private static uint Constant(ReadOnlySpan<uint> registers, uint form, int shift)
            {
                float value = 1;
                if ((form & (ConstantColor | ConstantAlpha)) != 0)
                    value = Unorm(registers[(0x1880 - 0x1800) / 4 + (int)((form >> 8) & 127)], (form & ConstantAlpha) != 0 ? 24 : shift);
                if ((form & DirectZero) != 0) value = 0;
                value *= Factor((form & DirectScale) >> 16);
                return BitConverter.SingleToUInt32Bits(value);
            }
            private static float Factor(uint scale) => scale switch { 2 => 2f, 4 => 4f, 6 => 0.5f, _ => 1f };

            private Formula Value(uint field, bool alpha, uint first, uint second)
            {
                uint r = field & 15, mapping = field >> 5;
                if (r == 0) return Zero(field) ? Nothing : One(field) ? default : None;
                bool useAlpha = (field & 16) != 0;
                if (mapping is not (0 or 1 or 6) || (alpha && !useAlpha)) return None;
                Formula value;
                uint constant = r == 1 ? first : r == 2 ? second : r == 3 && !useAlpha ? 0x1980u : 0;
                if (constant != 0)
                {
                    if (constantA == 0 || constantA == constant) { constantA = constant; value = new Formula { First = FactorUsed | 6 }; }
                    else if (constantB == 0 || constantB == constant) { constantB = constant; value = new Formula { First = FactorUsed | 7 }; }
                    else return None;
                    if (useAlpha) value.First |= FactorAlpha;
                }
                else value = values[(int)(r + (useAlpha ? 16u : 0u))];
                if (mapping != 1) return value;
                if (value.Zero) return default;
                // One minus a single factor.
                if (value.Bad || value.First == 0 || value.First > 255 || (value.First & FactorInverse) != 0 || value.Second != 0 || value.Rest != 0 || value.Scale != 0) return None;
                value.First |= FactorInverse;
                return value;
            }
            // Products are kept in order, first factor lowest: ((a*b)*c)*d.
            private static Formula Multiply(in Formula x, in Formula y)
            {
                if (x.Bad || y.Bad) return None;
                if (x.Zero || y.Zero) return Nothing;
                if (y.First == 0 && y.Scale == 0) return x;
                if (x.First == 0 && x.Scale == 0) return y;
                if (x.Scale != 0 || y.Scale != 0) return None;
                bool single = y.First <= 255 && y.Second == 0 && y.Rest == 0;
                if (!single && (x.First > 255 || x.Second != 0 || x.Rest != 0)) return None;
                Formula product = single ? x : y;
                uint factor = single ? y.First : x.First;
                if (product.Second == 0 && product.Rest == 0 && product.First >> 24 == 0) product.First |= factor << Free(product.First);
                else if (product.Rest >> 24 == 0) product.Rest |= factor << Free(product.Rest);
                else return None;
                return product;
            }
            private static int Free(uint factors) => factors == 0 ? 0 : factors <= 0xFF ? 8 : factors <= 0xFFFF ? 16 : 24;
            private static Formula Add(in Formula x, in Formula y)
            {
                if (x.Bad || y.Bad) return None;
                if (x.Zero) return y;
                if (y.Zero) return x;
                if (x.Second != 0 || x.Rest != 0 || x.Scale != 0 || y.Second != 0 || y.Rest != 0 || y.Scale != 0) return None;
                return new Formula { First = x.First == 0 ? FactorOne : x.First, Second = y.First == 0 ? FactorOne : y.First };
            }
            private static Formula Scale(Formula value, uint scale)
            {
                if (scale == 0) return value;
                if (scale is not (2 or 4 or 6) || value.Bad || value.Scale != 0) return None;
                if (scale == 6 && value.Second != 0) return None; // halved before the sum is clamped
                if (!value.Zero) value.Scale = scale;
                return value;
            }

            private void Run(in Op op, bool alpha, out Formula ab, out Formula cd, out Formula sum)
            {
                uint first = 0x1880 + ((op.Flags >> 12) & 7) * 4, second = 0x18A0 + ((op.Flags >> 15) & 7) * 4, scale = (op.Flags >> 18) & 7;
                ab = cd = Nothing;
                if ((op.Flags & UseAB) != 0)
                {
                    ab = Value(op.Inputs >> 24, alpha, first, second);
                    if ((op.Flags & OneB) == 0) ab = (op.Flags & DotAB) != 0 ? None : Multiply(ab, Value((op.Inputs >> 16) & 255, alpha, first, second));
                }
                if ((op.Flags & UseCD) != 0)
                {
                    cd = Value((op.Inputs >> 8) & 255, alpha, first, second);
                    if ((op.Flags & OneD) == 0) cd = (op.Flags & DotCD) != 0 ? None : Multiply(cd, Value(op.Inputs & 255, alpha, first, second));
                }
                sum = Scale((op.Flags & Mux) != 0 ? None : Add(ab, cd), scale);
                ab = Scale(ab, scale); cd = Scale(cd, scale);
            }

            private void BuildFormulas()
            {
                Array.Fill(values, None);
                constantA = constantB = 0;
                values[0] = values[12] = values[13] = values[16] = values[29] = Nothing;
                for (uint i = 0; i < 6; i++)
                {
                    uint register = i < 4 ? 8 + i : i;
                    values[(int)register].Bad = values[(int)register + 16].Bad = false;
                    values[(int)register].First = FactorUsed | i;
                    values[(int)register + 16].First = FactorUsed | FactorAlpha | i;
                }
                values[28] = values[24];
                for (int i = 0; i < Count; i++)
                {
                    ref Op color = ref steps[i * 2], alpha = ref steps[i * 2 + 1];
                    Run(in color, false, out Formula ab, out Formula cd, out Formula sum);
                    Run(in alpha, true, out Formula alphaAB, out Formula alphaCD, out Formula alphaSum);
                    if ((color.Flags & 0xF0) != 0)
                    {
                        values[(int)((color.Flags >> 4) & 15)] = ab;
                        if ((color.Flags & BlueAB) != 0) values[(int)((color.Flags >> 4) & 15) + 16] = None;
                    }
                    if ((color.Flags & 15) != 0)
                    {
                        values[(int)(color.Flags & 15)] = cd;
                        if ((color.Flags & BlueCD) != 0) values[(int)(color.Flags & 15) + 16] = None;
                    }
                    if ((color.Flags & 0xF00) != 0) values[(int)((color.Flags >> 8) & 15)] = sum;
                    if ((alpha.Flags & 0xF0) != 0) values[(int)((alpha.Flags >> 4) & 15) + 16] = alphaAB;
                    if ((alpha.Flags & 15) != 0) values[(int)(alpha.Flags & 15) + 16] = alphaCD;
                    if ((alpha.Flags & 0xF00) != 0) values[(int)((alpha.Flags >> 8) & 15) + 16] = alphaSum;
                }
                uint a = Final0 >> 24, b = (Final0 >> 16) & 255, c = (Final0 >> 8) & 255, d = Final0 & 255;
                Formula alphaResult = Value((Final1 >> 8) & 255, true, 0x19AC, 0x19B0), result;
                bool fog = false, added = false;
                // V1+R0, clamped, in place of R0.
                if ((Final1 & 0xFF) == (FinalA | FinalC | FinalSum | 0x80) && a == 0x13 && b == 0x0E && c == 3) { result = values[12]; fog = added = true; }
                else switch (Final1 & (FinalA | FinalC | FinalD | FinalProduct | FinalSum))
                {
                    case 0: result = Nothing; break;
                    case FinalC: result = Value(c, false, 0x19AC, 0x19B0); break;
                    case FinalD: result = Value(d, false, 0x19AC, 0x19B0); break;
                    case FinalA | FinalC when a == 0x13 && c == 3: result = Value(b, false, 0x19AC, 0x19B0); fog = true; break;
                    default: result = None; break;
                }
                DirectColor = DirectForm(in result) | (fog ? DirectFog : 0) | (added ? DirectSum : 0);
                DirectAlpha = DirectForm(in alphaResult);
                Direct = ((DirectColor | DirectAlpha) & NotDirect) == 0;
                Short = !result.Bad && !alphaResult.Bad && Count * 4 + ShortWords <= Words.Length;
                if (!Short) return;
                Span<uint> formula = Words.AsSpan(Count * 4, ShortWords);
                formula[0] = result.First; formula[1] = result.Second; formula[2] = result.Rest;
                formula[3] = result.Scale | (alphaResult.Scale << 3) | (fog ? ShortFog : 0) | (added ? ShortSum : 0) |
                    (result.Zero ? ShortZeroColor : 0) | (alphaResult.Zero ? ShortZeroAlpha : 0);
                formula[4] = alphaResult.First; formula[5] = alphaResult.Second; formula[6] = alphaResult.Rest;
                formula[7] = (Math.Max(constantA, 0x1880) - 0x1800) / 4 | ((Math.Max(constantB, 0x1880) - 0x1800) / 4 << 16);
            }

            private uint DirectForm(in Formula value)
            {
                if (value.Bad || value.Second != 0 || value.Rest != 0) return NotDirect;
                if (value.Zero) return DirectZero;
                uint form = value.Scale << 16, last = 0, factors = value.First;
                // The first two in either order.
                if (factors > 255 && Kind(factors & 7) > Kind((factors >> 8) & 7)) factors = (factors & 0xFFFF0000) | ((factors & 255) << 8) | ((factors >> 8) & 255);
                for (; factors != 0; factors >>= 8)
                {
                    uint source = factors & 7, kind = Kind(source);
                    if (kind <= last || source is 1 or 2 or 3 || (factors & FactorInverse) != 0) return NotDirect;
                    last = kind;
                    form |= ((factors & FactorAlpha) != 0 ? 2u : 1u) << (int)((kind - 1) * 2);
                    if (kind == 4) form |= ((source == 6 ? constantA : constantB) - 0x1880) / 4 << 8;
                }
                return form;
            }
            private static uint Kind(uint source) => source < 4 ? 1 : source > 5 ? 4 : source - 2;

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
                    int length = program.Count * 4 + (program.Short ? CombinerProgram.ShortWords : 0);
                    program.Words.AsSpan(0, length).CopyTo(words.AsSpan(program.Offset));
                    combinerWords += length;
                }
                words[registers + 0x1940 / 4] = (uint)program.Count | ((uint)program.Offset << 8);
                words[registers + 0x1944 / 4] = program.Final0;
                words[registers + 0x1948 / 4] = program.Final1;
                DropUnusedStages(ref words[registers + 0x199C / 4], words.AsSpan(registers + 0x19CC / 4, 4), program.EntryReads);
                for (int stage = 0; stage < 4; stage++)
                    if (((words[registers + 0x199C / 4] >> (stage * 5)) & 31) != 0)
                        WriteSampler(words.AsSpan((int)transfer.Mask + NV2A.DrawTextures + stage * 16, 16), words[registers + 0x19F4 / 4 + stage],
                            words[registers + 0x19CC / 4 + stage], words[registers + 0x19BC / 4 + stage], words.AsSpan(registers + 0x18C0 / 4 + stage * 8, 8));
                program.WriteDirect(words.AsSpan(registers + 0x1800 / 4), words[registers + 0x199C / 4]);
            }
        }

        // What the pixel shader needs to pick the level of a stage: extent and bias, the
        // level range, and flags. Goes where the combiner registers were.
        private static void WriteSampler(ReadOnlySpan<uint> texture, uint filter, uint control, uint address, Span<uint> sampler)
        {
            bool rect = texture[3] != 0, cube = texture[11] != 0, volume = texture[10] != 1;
            for (int i = 0; i < 3; i++) sampler[i] = BitConverter.SingleToUInt32Bits(rect ? 1f : texture[i == 2 ? 10 : i + 1]);
            sampler[3] = BitConverter.SingleToUInt32Bits(((int)(filter << 19) >> 19) / 256f);
            uint levels = Math.Clamp(texture[6], 1u, 15u), minFilter = (filter >> 16) & 63, magFilter = (filter >> 24) & 15;
            uint flags = (cube ? 1u : 0) | (rect ? 2u : 0) | (volume ? 4u : 0) | (minFilter == 2 ? 16u : 0) | (magFilter == 2 ? 32u : 0);
            if (volume || (!cube && ((address & 7) == 4 || ((address >> 8) & 7) == 4))) flags |= 8;
            float low = -float.MaxValue, high = float.MaxValue;
            if (!rect && levels > 1 && minFilter >= 3)
            {
                high = Math.Min(((control >> 6) & 4095) / 256f, levels - 1);
                low = Math.Min(((control >> 18) & 4095) / 256f, high);
                flags |= 64 | (minFilter is 5 or 6 ? 128u : 0) | (minFilter is 4 or 6 ? 256u : 0);
            }
            sampler[4] = BitConverter.SingleToUInt32Bits(low);
            sampler[5] = BitConverter.SingleToUInt32Bits(high);
            sampler[6] = flags;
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
