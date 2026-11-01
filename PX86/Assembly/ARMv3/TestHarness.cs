using System;
using System.Diagnostics;
using System.Text;
namespace PX86 {
    public static unsafe partial class ARMv3 {
        public static string SelfTest() {
            int count = 0, wrong = 0, reversed = 0;
            ICacheEntry cache = default;
            StringBuilder failures = new StringBuilder();
            for (int i = 0; i < Instructions.Length; i++)
            {
                foreach (AssemblyForm form in Instructions[i].Syntaxes)
                {
                    uint word = 0xE0000000u | form.u32Value;
                    if (form.Form == "CPMEM") word |= 0x01000000u;
                    int index = FetchARM(word);
                    if (index < 0) continue;
                    count++;

                    int width = FetchRegsARM(word, index, &cache);
                    if (width != 4 || cache.Index != index || cache.Width != 4)
                    {
                        wrong++;
                        failures.Append("FetchRegs @0x").Append(word.ToString("X8"))
                            .Append(" (").Append(Instructions[i].Instruction).Append(", ").Append(form.Form).Append(")")
                            .Append(": index=").Append(index).Append(", cache.Index=").Append(cache.Index)
                            .Append(", return width=").Append(width).Append(", cache.Width=").Append(cache.Width)
                            .AppendLine();
                    }

                    string instruction = Disassemble(word);
                    uint assembled = Assemble(instruction);
                    if (assembled == word) reversed++;
                    else
                    {
                        wrong++;
                        failures.Append("Assembly @0x").Append(word.ToString("X8"))
                            .Append(" (").Append(Instructions[i].Instruction).Append(", ").Append(form.Form).Append(")")
                            .Append(": ").Append(instruction)
                            .Append(" -> 0x").Append(assembled.ToString("X8"))
                            .Append(", expected 0x").Append(word.ToString("X8"))
                            .AppendLine();
                    }
                }
            }
            (uint Word, string Text)[] references =
            [
                (0xE1100000u, "TST r0, r0"), (0xE1300000u, "TEQ r0, r0"),
                (0xE1500000u, "CMP r0, r0"), (0xE1700000u, "CMN r0, r0"),
                (0xED100000u, "LDC p0, c0, [r0, -#$0]"), (0xED000000u, "STC p0, c0, [r0, -#$0]"),
                (0xEC300000u, "LDC p0, c0, [r0], -#$0"), (0xEC200000u, "STC p0, c0, [r0], -#$0"),
                (0xED332005u, "LDC p0, c2, [r3, -#$14]!"), (0xECA54105u, "STC p1, c4, [r5], #$14"),
                (0xED973203u, "LDC p2, c3, [r7, #$C]"), (0xED021302u, "STC p3, c1, [r2, -#$8]"),
            ];
            int referencePassed = 0;
            foreach ((uint word, string expected) in references)
            {
                string actual = Disassemble(word);
                uint assembled = Assemble(actual);
                int index = FetchARM(word);
                if (actual == expected && assembled == word && index >= 0 && FetchRegsARM(word, index, &cache) == 4 && cache.Index == index)
                    referencePassed++;
                else
                {
                    wrong++;
                    failures.Append("Reference @0x").Append(word.ToString("X8"))
                        .Append(": expected '").Append(expected).Append("', got '").Append(actual)
                        .Append("', assembled 0x").Append(assembled.ToString("X8")).AppendLine();
                }
            }
            const int N=32768;uint[] samples=new uint[N];Random random=new Random(3183);
            for(int i=0;i<N;i++){uint x=(uint)random.Next(1<<26);samples[i]=0xE0000000u|(x<<2);}
            Stopwatch sw=Stopwatch.StartNew();long total=0,sum=0;
            while(sw.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){sum+=FetchARM(samples[i]);total++;}
            double first=total/sw.Elapsed.TotalSeconds;sw.Restart();total=0;
            while(sw.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){int ix=FetchARM(samples[i]);if(ix>=0)sum+=FetchRegsARM(samples[i],ix,&cache);total++;}
            double second=total/sw.Elapsed.TotalSeconds;
            return $"ARMv3: {count} reference forms, {reversed} exact text reversals, {referencePassed}/{references.Length} independent references, {wrong} mismatches.\n" + failures.ToString() + $"Fetch: {Rate(first)}\nFetch+FetchRegs: {Rate(second)}\nChecksum: {sum}";
        }
        private static string Rate(double n)=>n>=1e9?(n/1e9).ToString("F2")+"B/s":n>=1e6?(n/1e6).ToString("F2")+"M/s":(n/1e3).ToString("F2")+"K/s";
    }
}
