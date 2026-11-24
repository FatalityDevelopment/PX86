using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Assembly = PX86.DSP16;

namespace PX86.GCEmulator.DSP
{
    public static unsafe partial class JITx86_DSP
    {
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_DSP_blockJit_trace.txt");

        internal readonly record struct TraceInstruction(
            ushort PC, ushort Raw0, ushort Raw1, int Width,
            int Opcode, int Extension, int NativeOffset, int NativeBytes);

        private static readonly object traceLock = new();
        private static StreamWriter? traceWriter;
        private static string? traceWriterPath;
        private static long traceDspInstructions, traceX64Instructions;
        private static int traceBestDsp, traceBestX64, traceWorstDsp, traceWorstX64;

        public static void SetTrace(bool enabled)
        {
            lock (traceLock)
            {
                EnableTraceLog = enabled;
                if (!enabled) CloseTrace();
            }
        }

        private static void CloseTrace()
        {
            traceWriter?.Dispose();
            traceWriter = null;
            traceWriterPath = null;
        }

        private static void ResetTrace()
        {
            lock (traceLock)
            {
                CloseTrace();
                traceDspInstructions = traceX64Instructions = 0;
                traceBestDsp = traceBestX64 = traceWorstDsp = traceWorstX64 = 0;
            }
        }

        // This runs only after a new native head has been compiled. No logging,
        // managed decoding or instrumentation is inserted into DSP execution.
        private static void WriteBlockTrace(int backing, int head,
            IReadOnlyList<TraceInstruction> instructions, ReadOnlySpan<byte> executable,
            int guardedInstructions = 0, byte[]? guardedCode = null,
            int allocatedNativeBytes = 0, int allocatedX64Instructions = -1)
        {
            if (!EnableTraceLog || instructions.Count == 0) return;
            int nativeCount = Gekko.JITx86_Gekko.X64InstructionDecoder.CountInstructions(executable, executable.Length);
            int nativeAttributed = 0;
            StringBuilder sb = new(1024 + instructions.Count * 160 + executable.Length * 3);
            sb.Append("Recompiling [").Append(instructions[0].PC.ToString("X4")).AppendLine("]:");
            sb.AppendLine("                  DSP Block Scanned                         DSP Block JIT");
            for (int i = 0; i < instructions.Count; i++)
            {
                TraceInstruction item = instructions[i];
                string name = Assembly.Instructions[item.Opcode].Instruction;
                string text = item.PC.ToString("X4") + " " + item.Raw0.ToString("X4") +
                    (item.Width == 2 ? " " + item.Raw1.ToString("X4") : "     ") + "  " + name;
                if (item.Extension != 0) text += " + EXT " + item.Extension;
                sb.Append("    ").Append(text.PadRight(54)).Append("    ").AppendLine(text);
            }
            sb.Append("Emitted DSP Instructions: ").Append(instructions.Count).AppendLine(" DSP Instructions");
            sb.Append("Emitted Block Size: ").Append(nativeCount >= 0 ? nativeCount.ToString() : "unavailable").AppendLine(" x86-64 Instructions");
            sb.Append("Emitted Native Bytes: ").Append(executable.Length).AppendLine(" bytes (checked body)");
            if (allocatedNativeBytes != 0)
                sb.Append("Allocated native head, all selected variants: ")
                    .Append(allocatedNativeBytes).Append(" bytes, ")
                    .Append(allocatedX64Instructions >= 0 ? allocatedX64Instructions.ToString() : "unavailable")
                    .AppendLine(" x86-64 instructions (actual executable allocation, not a per-op ratio)");
            if (guardedCode != null)
            {
                int checkedCount = nativeCount;
                int optimizedCount = Gekko.JITx86_Gekko.X64InstructionDecoder.CountInstructions(
                    guardedCode, guardedCode.Length);
                sb.Append("Conditional guarded native prefix: ").Append(guardedInstructions)
                    .Append(" instruction loop-boundary checks omitted; checked body/guarded prefix x64 ")
                    .Append(checkedCount >= 0 ? checkedCount.ToString() : "unavailable")
                    .Append(" / ").Append(optimizedCount >= 0 ? optimizedCount.ToString() : "unavailable")
                    .AppendLine(" (guarded prefix shares the checked suffix; selected only when ST2 is outside the prefix range)");
            }
            sb.Append("        Efficiency (x86-64:DSP): ")
                .Append(nativeCount >= 0 ? ((double)nativeCount / instructions.Count).ToString("F2") + ":1" : "unavailable");
            lock (traceLock)
            {
                if (!EnableTraceLog) return;
                if (nativeCount >= 0)
                {
                    if (traceDspInstructions == 0 || (long)nativeCount * traceBestDsp < (long)traceBestX64 * instructions.Count)
                    { traceBestDsp = instructions.Count; traceBestX64 = nativeCount; }
                    if (traceDspInstructions == 0 || (long)nativeCount * traceWorstDsp > (long)traceWorstX64 * instructions.Count)
                    { traceWorstDsp = instructions.Count; traceWorstX64 = nativeCount; }
                    traceDspInstructions += instructions.Count;
                    traceX64Instructions += nativeCount;
                    sb.Append(" {Best ").Append(((double)traceBestX64 / traceBestDsp).ToString("F2"))
                        .Append(":1}, {Worst ").Append(((double)traceWorstX64 / traceWorstDsp).ToString("F2"))
                        .Append(":1}, {Average ").Append(((double)traceX64Instructions / traceDspInstructions).ToString("F2"))
                        .AppendLine(":1}");
                }
                else sb.AppendLine();
                sb.AppendLine("Instruction Emission (guest PC | opcode | x86 instructions | bytes):");
                for (int i = 0; i < instructions.Count; i++)
                {
                    TraceInstruction item = instructions[i];
                    int count = Gekko.JITx86_Gekko.X64InstructionDecoder.CountInstructions(
                        executable.Slice(item.NativeOffset, item.NativeBytes), item.NativeBytes);
                    if (count >= 0) nativeAttributed += count;
                    sb.Append("    ").Append(item.PC.ToString("X4")).Append(' ')
                        .Append(Assembly.Instructions[item.Opcode].Instruction);
                    if (item.Extension != 0) sb.Append(" +EXT").Append(item.Extension);
                    sb.Append(" | ").Append(count >= 0 ? count.ToString() : "unavailable")
                        .Append(" | ").Append(item.NativeBytes).AppendLine();
                }
                sb.Append("Native block link/retirement instructions: ")
                    .Append(nativeCount >= 0 ? (nativeCount - nativeAttributed).ToString() : "unavailable").AppendLine();
                sb.Append("Block Start: ").Append(instructions[0].PC.ToString("X4")).AppendLine();
                sb.Append("Block End: ").Append(instructions[^1].PC.ToString("X4")).AppendLine();
                sb.Append("Backing: ").Append(backing == 0 ? "IRAM" : "IROM")
                    .Append(" Head index: ").Append(head).AppendLine();
                sb.Append("x86Emission: ");
                for (int i = 0; i < executable.Length; i++)
                {
                    if (i != 0)
                    {
                        if (i % 32 == 0) sb.AppendLine().Append("             ");
                        else sb.Append('-');
                    }
                    sb.Append(executable[i].ToString("X2"));
                }
                sb.AppendLine().AppendLine();
                string path = string.IsNullOrWhiteSpace(TraceLogPath)
                    ? Path.Combine("dumps", "JITx86_DSP_blockJit_trace.txt") : TraceLogPath;
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (traceWriter == null || traceWriterPath != path)
                {
                    CloseTrace();
                    FileStream stream = new(path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                    traceWriter = new StreamWriter(stream, new UTF8Encoding(false), 65536);
                    traceWriterPath = path;
                }
                traceWriter.Write(sb);
                traceWriter.Flush();
            }
        }
    }
}
