using System;
using System.Text;
using System.Diagnostics;

namespace PX86
{
    public static unsafe partial class ARM946ES
    {
        private static volatile int BenchmarkSink;
        private static string Rate(double v)
        {
            if (v >= 1e9) return (v / 1e9).ToString("F2") + "B/s";
            if (v >= 1e6) return (v / 1e6).ToString("F2") + "M/s";
            if (v >= 1e3) return (v / 1e3).ToString("F2") + "K/s";
            return v.ToString("F2") + "/s";
        }
        public static string SelfTest()
        {
            StringBuilder output = new();
            int mismatches = 0;
            (uint Word, int Index)[] armVectors = [(0xE3A00001u, 27), (0xE0812003u, 1), (0xE12FFF1Eu, 9), (0xE59F0004u, 17), (0xE1C100B2u, 57)];
            (ushort Word, int Index)[] thumbVectors = [(0x2001, 27), (0x1CD1, 1), (0x4770, 9), (0xB510, 37), (0xD000, 4), (0x46C0, 27), (0xF000, 7), (0xF800, 7), (0xDF00, 59), (0xDE00, -1)];
            foreach (var v in armVectors)
            {
                int index = FetchARM(v.Word);
                ICacheEntry cache = default;
                if (index != v.Index || (index >= 0 && (FetchRegsARM(v.Word, index, &cache) != 4 || cache.Index != index || cache.Width != 4)))
                { mismatches++; output.AppendLine($"ARM 0x{v.Word:X8}: {index}, expected {v.Index}"); }
            }
            foreach (var v in thumbVectors)
            {
                int index = FetchThumb(v.Word);
                ICacheEntry cache = default;
                if (index != v.Index || (index >= 0 && (FetchRegsThumb(v.Word, index, &cache) != 2 || cache.Index != index || cache.Width != 2)))
                { mismatches++; output.AppendLine($"Thumb 0x{v.Word:X4}: {index}, expected {v.Index}"); }
            }
            int armReference = 0, armReferenceWrong = 0, thumbReference = 0, thumbReferenceWrong = 0;
            int armTextExact = 0, thumbTextExact = 0, armTextUnsupported = 0, thumbTextUnsupported = 0, textMismatch = 0;
            (string Instruction, uint Word)[] compiledARM =
            [
                ("MOV", 0xE3A00001u), ("MOV", 0xE3A080FFu), ("MVN", 0xE1E02001u), ("ADD", 0xE0810002u),
                ("ADD", 0xE2943009u), ("ADC", 0xE0A10002u), ("SUB", 0xE242100Cu), ("SUB", 0xE2523003u),
                ("RSB", 0xE0604005u), ("AND", 0xE0023005u), ("ORR", 0xE3832080u), ("EOR", 0xE0254006u),
                ("BIC", 0xE1C65007u), ("CMP", 0xE3500001u), ("CMN", 0xE1720003u), ("TST", 0xE1140005u),
                ("TEQ", 0xE3350008u), ("BX", 0xE12FFF1Eu), ("BX", 0xE12FFF13u), ("LDR", 0xE5910004u),
                ("LDR", 0xE5187004u), ("STR", 0xE5832010u), ("LDRB", 0xE5D32001u), ("STRB", 0xE5C54002u),
                ("LDRH", 0xE1D430B2u), ("STRH", 0xE1C320B4u), ("LDRSH", 0xE1D650F2u), ("LDRSB", 0xE1D650D3u),
                ("MUL", 0xE0010392u), ("MLA", 0xE0214392u), ("UMULL", 0xE0810392u), ("SMULL", 0xE0C10392u),
                ("LDM", 0xE8B0000Eu), ("STM", 0xE92D4010u), ("SWI", 0xEF000123u), ("B", 0xEAFFFFFEu),
                ("BL", 0xEBFFFFFEu),
            ];
            (string Instruction, ushort Word)[] compiledThumb =
            [
                ("MOV", 0x200C), ("MOV", 0x27FF), ("ADD", 0x18D1), ("ADD", 0x1CD1), ("SUB", 0x1EAC),
                ("LSL", 0x0148), ("ASR", 0x10DC), ("AND", 0x4010), ("ORR", 0x4319), ("EOR", 0x406A),
                ("MUL", 0x4372), ("CMP", 0x2801), ("CMP", 0x4291), ("BX", 0x4770), ("STR", 0x6048),
                ("LDR", 0x68E3), ("LDRB", 0x791A), ("STRH", 0x8091), ("LDR", 0x9902), ("STR", 0x9203),
                ("LDR", 0x4904), ("ADD", 0xA506), ("ADD", 0xAD06), ("ADD", 0xB003), ("SUB", 0xB082), ("PUSH", 0xB510),
                ("POP", 0xBD10), ("SWI", 0xDF01), ("B", 0xE7FE), ("B", 0xD0FE),
            ];
            foreach (var v in compiledARM)
            {
                armReference++;
                int expected = InstrToIndex(v.Instruction);
                int resultIndex = FetchARM(v.Word);
                ICacheEntry cache = default;
                if (resultIndex != expected || expected < 0 || FetchRegsARM(v.Word, resultIndex, &cache) != 4 || cache.Index != resultIndex || cache.Raw32 != v.Word)
                {
                    armReferenceWrong++;
                    if (armReferenceWrong <= 8) output.AppendLine($"ARM reference {v.Instruction} 0x{v.Word:X8}: index {resultIndex}, expected {expected}");
                }
                string text = Disassemble(v.Word);
                if (text == "illegal" || text.StartsWith("unsupported", StringComparison.Ordinal)) { armTextUnsupported++; continue; }
                uint assembled = Assemble(text);
                if (assembled == v.Word) armTextExact++;
                else { textMismatch++; if (textMismatch <= 8) output.AppendLine($"ARM text 0x{v.Word:X8}: {text} -> 0x{assembled:X8}"); }
            }
            foreach (var v in compiledThumb)
            {
                thumbReference++;
                int expected = InstrToIndex(v.Instruction);
                int resultIndex = FetchThumb(v.Word);
                ICacheEntry cache = default;
                if (resultIndex != expected || expected < 0 || FetchRegsThumb(v.Word, resultIndex, &cache) != 2 || cache.Index != resultIndex || cache.Raw32 != v.Word)
                {
                    thumbReferenceWrong++;
                    if (thumbReferenceWrong <= 8) output.AppendLine($"Thumb reference {v.Instruction} 0x{v.Word:X4}: index {resultIndex}, expected {expected}");
                }
                string text = DisassembleThumb(v.Word);
                if (text == "illegal" || text.StartsWith("unsupported", StringComparison.Ordinal)) { thumbTextUnsupported++; continue; }
                ushort assembled = AssembleThumb(text);
                if (assembled == v.Word) thumbTextExact++;
                else { textMismatch++; if (textMismatch <= 8) output.AppendLine($"Thumb text 0x{v.Word:X4}: {text} -> 0x{assembled:X4}"); }
            }
            if (AssembleThumb("ADD r5, pc, #$18") != 0xA506)
            { textMismatch++; output.AppendLine("Thumb ADD PC base mismatch"); }
            if (AssembleThumb("ADD r5, sp, #$18") != 0xAD06)
            { textMismatch++; output.AppendLine("Thumb ADD SP base mismatch"); }
            if (DisassembleThumb(0xA506) != "ADD r5, pc, #$18" || DisassembleThumb(0xAD06) != "ADD r5, sp, #$18")
            { textMismatch++; output.AppendLine("Thumb ADD base disassembly mismatch"); }
            output.AppendLine($"Clang-assembled references: ARM {armReference} ({armReferenceWrong} fetch/cache mismatches), Thumb {thumbReference} ({thumbReferenceWrong} fetch/cache mismatches).");
            output.AppendLine($"Text reversals: ARM {armTextExact}/{armReference} ({armTextUnsupported} unsupported), Thumb {thumbTextExact}/{thumbReference} ({thumbTextUnsupported} unsupported), {textMismatch} unexpected mismatches.");
            (string Instruction, uint Word)[] arm9References =
            [
                ("CLZ", 0xE16F0F12u),
                ("QADD", 0xE1031052u),
                ("QSUB", 0xE1264055u),
                ("QDADD", 0xE1431052u),
                ("QDSUB", 0xE1664055u),
                ("SMLA", 0xE1014382u),
                ("SMUL", 0xE1610382u),
                ("SMLAL", 0xE1410382u),
                ("SMULW", 0xE12103A2u),
                ("SMLAW", 0xE1214382u),
                ("BLX", 0xE12FFF33u),
                ("BKPT", 0xE120007Cu),
                ("PLD", 0xF5D0F008u)
            ];
            int arm9Wrong = 0, arm9TextExact = 0, arm9TextUnsupported = 0;
            foreach (var v in arm9References)
            {
                int found = FetchARM(v.Word), expected = InstrToIndex(v.Instruction);
                ICacheEntry cache = default;
                if (found != expected || found < 0 || FetchRegsARM(v.Word, found, &cache) != 4 || cache.Raw32 != v.Word)
                { arm9Wrong++; output.AppendLine($"ARM9 reference {v.Instruction} 0x{v.Word:X8}: got {found}, expected {expected}"); continue; }
                string text = Disassemble(v.Word);
                if (text == "illegal" || text.StartsWith("unsupported", StringComparison.Ordinal)) { arm9TextUnsupported++; continue; }
                if (Assemble(text) == v.Word) arm9TextExact++;
                else { textMismatch++; if (textMismatch <= 8) output.AppendLine($"ARM9 text 0x{v.Word:X8}: {text}"); }
            }
            output.AppendLine($"ARM9-only references: {arm9References.Length}, {arm9Wrong} fetch/cache mismatches, {arm9TextExact} exact text reversals, {arm9TextUnsupported} unsupported.");
            output.Insert(0, "ARM946ES: " + (armVectors.Length + thumbVectors.Length) + " independent ARM/Thumb vectors, " + mismatches + " mismatches.\n");
            int generatedARM = 0, generatedThumb = 0, rejectedForms = 0, generatedFailures = 0;
            Random encodingRng = new(0x4D0128);
            for (int instructionIndex = 0; instructionIndex < Instructions.Length; instructionIndex++)
            {
                foreach (AssemblyForm form in Instructions[instructionIndex].Syntaxes)
                {
                    for (int i = 0; i < 16; i++)
                    {
                        uint random = ((uint)encodingRng.Next() << 1) ^ (uint)encodingRng.Next();
                        if (form.Thumb)
                        {
                            ushort opcode = (ushort)(form.u32Value | (random & ~form.u32Mask & 0x7FFu));
                            int found = FetchThumb(opcode);
                            if (found != instructionIndex) { rejectedForms++; continue; }
                            generatedThumb++;
                            ICacheEntry decoded = default;
                            if (FetchRegsThumb(opcode, found, &decoded) != 2 || decoded.Index != found || decoded.Width != 2 || decoded.Mode != 1 || decoded.Raw32 != opcode)
                            {
                                generatedFailures++;
                                if (generatedFailures <= 8) output.AppendLine($"Generated Thumb 0x{opcode:X4} cache mismatch");
                            }
                        }
                        else
                        {
                            uint opcode = form.u32Value | (random & ~form.u32Mask & 0x00FFF0FFu);
                            if (form.Form == "PLD" || form.Form == "BRANCHX") opcode |= 0xF0000000u;
                            else opcode |= 0xE0000000u;
                            int found = FetchARM(opcode);
                            if (found != instructionIndex) { rejectedForms++; continue; }
                            generatedARM++;
                            ICacheEntry decoded = default;
                            if (FetchRegsARM(opcode, found, &decoded) != 4 || decoded.Index != found || decoded.Width != 4 || decoded.Mode != 0 || decoded.Raw32 != opcode)
                            {
                                generatedFailures++;
                                if (generatedFailures <= 8) output.AppendLine($"Generated ARM 0x{opcode:X8} cache mismatch");
                            }
                        }
                    }
                }
            }
            output.AppendLine($"Expanded decode coverage: {generatedARM} ARM / {generatedThumb} Thumb accepted variants; {rejectedForms} encodings not in matching forms; {generatedFailures} cache mismatches.");
            const int sampleCount = 32768;
            uint[] arm = new uint[sampleCount];
            ushort[] thumb = new ushort[sampleCount];
            Random rng = new(0x57E301);
            uint[] validARM = [0xE3A00001u, 0xE0812003u, 0xE12FFF1Eu, 0xE59F0004u, 0xE1C100B2u];
            ushort[] validThumb = [0x2001, 0x1CD1, 0x4770, 0xB510, 0xD000, 0x46C0, 0xF000, 0xF800, 0xDF00];
            for (int i = 0; i < sampleCount; i++)
            {
                arm[i] = (i & 7) == 0 ? 0xF7FFFFFFu : validARM[rng.Next(validARM.Length)] ^ ((uint)rng.Next(16) << 12);
                thumb[i] = (ushort)((i & 7) == 0 ? 0xDE00 : validThumb[rng.Next(validThumb.Length)]);
            }
            long duration = Stopwatch.Frequency * 5L;
            long start = Stopwatch.GetTimestamp(), stop = start + duration, count = 0;
            int checksum = 0, cursor = 0;
            while (Stopwatch.GetTimestamp() < stop)
            {
                for (int i = 0; i < 256; i++) checksum += FetchARM(arm[cursor++ & (sampleCount - 1)]);
                count += 256;
            }
            output.AppendLine("ARM Fetch: " + Rate((double)count * Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start)));
            BenchmarkSink = checksum;
            start = Stopwatch.GetTimestamp(); stop = start + duration; count = 0; checksum = cursor = 0;
            ICacheEntry cacheARM = default;
            while (Stopwatch.GetTimestamp() < stop)
            {
                for (int i = 0; i < 256; i++)
                {
                    uint word = arm[cursor++ & (sampleCount - 1)];
                    int index = FetchARM(word);
                    if (index >= 0) { FetchRegsARM(word, index, &cacheARM); checksum += cacheARM.Index; }
                    else checksum--;
                }
                count += 256;
            }
            output.AppendLine("ARM Fetch+FetchRegs: " + Rate((double)count * Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start)));
            BenchmarkSink = checksum;
            start = Stopwatch.GetTimestamp(); stop = start + duration; count = 0; checksum = cursor = 0;
            while (Stopwatch.GetTimestamp() < stop)
            {
                for (int i = 0; i < 256; i++) checksum += FetchThumb(thumb[cursor++ & (sampleCount - 1)]);
                count += 256;
            }
            output.AppendLine("Thumb Fetch: " + Rate((double)count * Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start)));
            BenchmarkSink = checksum;
            start = Stopwatch.GetTimestamp(); stop = start + duration; count = 0; checksum = cursor = 0;
            ICacheEntry cacheThumb = default;
            while (Stopwatch.GetTimestamp() < stop)
            {
                for (int i = 0; i < 256; i++)
                {
                    ushort word = thumb[cursor++ & (sampleCount - 1)];
                    int index = FetchThumb(word);
                    if (index >= 0) { FetchRegsThumb(word, index, &cacheThumb); checksum += cacheThumb.Index; }
                    else checksum--;
                }
                count += 256;
            }
            output.AppendLine("Thumb Fetch+FetchRegs: " + Rate((double)count * Stopwatch.Frequency / (Stopwatch.GetTimestamp() - start)));
            BenchmarkSink = checksum;
            return output.ToString();
        }
    }
}
