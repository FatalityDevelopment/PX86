using System;
using System.IO;
using System.Text;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe partial class JITx86_Gekko
    {
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_Gekko_blockJit_trace.txt");
        private static readonly object traceWriteLock = new();
        private static StreamWriter? traceWriter;
        private static string? traceWriterPath;

        public static void SetTrace(bool enabled)
        {
            lock (traceWriteLock)
            {
                if (!enabled) CloseTraceWriter();
                EnableTraceLog = enabled;
            }
        }

        private static void CloseTraceWriter()
        {
            traceWriter?.Dispose();
            traceWriter = null;
            traceWriterPath = null;
        }
        private static long tracePowerPC, traceNative;
        private static int traceBestPowerPC, traceBestNative, traceWorstPowerPC, traceWorstNative;

        private static void ResetTraceStats()
        {
            lock (traceWriteLock)
            {
                CloseTraceWriter();
                tracePowerPC = traceNative = 0;
                traceBestPowerPC = traceBestNative = traceWorstPowerPC = traceWorstNative = 0;
            }
        }

        // Mirrors the EE's Block Scanned | Block JIT presentation. No native
        // runtime logging or per-op byte dump is inserted into the hot path.
        private static void EmitBlockTrace(X86BlockScanner.Block scan, int compiled,
            ReadOnlySpan<byte> executable, int[]? instructionNative, int[]? instructionBytes,
            int sharedColdNative, int sharedFpNative, int sharedStoreSingleNative,
            int sharedReservationNative, int sharedLoadSingleNative)
        {
            if (!EnableTraceLog || compiled == 0) return;
            int nativeCount = X64InstructionDecoder.CountInstructions(executable, executable.Length);
            StringBuilder sb = new(512 + scan.RetainedCount * 160);
            sb.Append("Recompiling [").Append(scan.Address.ToString("X8")).AppendLine("]:");
            sb.AppendLine("                  PowerPC Block Scanned                      PowerPC Block JIT");

            for (int i = 0; i < scan.RetainedCount; i++)
            {
                uint pc = scan.Addresses[i];
                ref readonly Assembly.ICacheEntry op = ref scan.Instructions[i];
                string instruction = pc.ToString("X8") + " " + op.Raw32.ToString("X8") + "  " + Assembly.Disassemble(op.Raw32);
                sb.Append("    ").Append(instruction.PadRight(54));
                if (scan.Emitted[i]) sb.Append("    ").Append(instruction);
                else if (scan.Retained[i]) sb.Append("    ~ Native exit: opcode unavailable");
                else sb.Append("    ~ CFG not retained");
                sb.AppendLine();
            }
            sb.Append("Emitted PowerPC Instructions: ").Append(compiled).AppendLine(" Gekko Instructions");
            sb.Append("Emitted Block Size: ").Append(nativeCount > 0 ? nativeCount.ToString() : "unavailable").AppendLine(" x86-64 Instructions");
            sb.Append("Emitted Native Bytes: ").Append(executable.Length).AppendLine(" bytes");
            sb.Append("        Efficiency (x86-64:PowerPC): ")
                .Append(nativeCount > 0 ? ((double)nativeCount / compiled).ToString("F2") + ":1" : "unavailable");
            lock (traceWriteLock)
            {
                if (!EnableTraceLog) return;
                if (nativeCount > 0)
                {
                if (tracePowerPC == 0 || (long)nativeCount * traceBestPowerPC < (long)traceBestNative * compiled)
                {
                    traceBestNative = nativeCount;
                    traceBestPowerPC = compiled;
                }
                if (tracePowerPC == 0 || (long)nativeCount * traceWorstPowerPC > (long)traceWorstNative * compiled)
                {
                    traceWorstNative = nativeCount;
                    traceWorstPowerPC = compiled;
                }
                tracePowerPC += compiled;
                traceNative += nativeCount;
                sb.Append(" {Best ").Append(((double)traceBestNative / traceBestPowerPC).ToString("F2"))
                    .Append(":1}, {Worst ").Append(((double)traceWorstNative / traceWorstPowerPC).ToString("F2"))
                    .Append(":1}, {Average ").Append(((double)traceNative / tracePowerPC).ToString("F2"))
                    .AppendLine(":1}");
                }
                else sb.AppendLine();
                // Polling is classified on concrete native CFG backedges;
                // the section is instrumented only at compile-time for trace.
                int polls = 0;
                for (int i = 0; i < scan.RetainedCount; i++)
                {
                    if (!scan.PollingBackedges[i]) continue;
                    polls++;
                    sb.Append("MarkPolling: taken backward native edge at 0x")
                        .Append(scan.Addresses[i].ToString("X8")).AppendLine();
                }
                sb.Append("MarkPolling loops: ").Append(polls).AppendLine();
                // Exact opcode emission measured at compile time. CFG edges,
                // retirement, and shared code are deliberately left unassigned.
                // The x86Emission byte footer stays the FINAL block component.
                if (instructionNative != null && instructionBytes != null)
                {
                    int attributed = 0;
                    sb.AppendLine("Instruction Emission (guest PC | opcode | native instructions | bytes):");
                    for (int i = 0; i < scan.RetainedCount; i++)
                    {
                        if (!scan.Emitted[i]) continue;
                        int count = instructionNative[i];
                        if (count >= 0) attributed += count;
                        sb.Append("    ").Append(scan.Addresses[i].ToString("X8"))
                            .Append(' ').Append(Assembly.Disassemble(scan.Instructions[i].Raw32).Split(' ')[0])
                            .Append(" | ").Append(count >= 0 ? count.ToString() : "unavailable")
                            .Append(" | ").Append(instructionBytes[i]).AppendLine();
                    }
                    sb.Append("Shared native MMU cold-path instructions: ").Append(sharedColdNative).AppendLine();
                    sb.Append("Shared native FP exception-path instructions: ").Append(sharedFpNative).AppendLine();
                    sb.Append("Shared native STFS small-exponent instructions: ").Append(sharedStoreSingleNative).AppendLine();
                    sb.Append("Shared native LFS NaN/infinity instructions: ").Append(sharedLoadSingleNative).AppendLine();
                    sb.Append("Shared native reservation-check instructions: ").Append(sharedReservationNative).AppendLine();
                    sb.Append("Native CFG/link/retirement instructions: ")
                        .Append(nativeCount >= 0 ? (nativeCount - attributed - sharedColdNative - sharedFpNative - sharedStoreSingleNative - sharedReservationNative - sharedLoadSingleNative).ToString() : "unavailable")
                        .AppendLine();
                }
                sb.Append("Block Start: ").Append(scan.Address.ToString("X8")).AppendLine();
                int lastEmitted = -1;
                for (int i = 0; i < scan.RetainedCount; i++)
                    if (scan.Emitted[i]) lastEmitted = i;
                sb.Append("Block End: ").Append((lastEmitted >= 0 ? scan.Addresses[lastEmitted] : scan.Address).ToString("X8")).AppendLine();
                sb.Append("Block Exit: CFG (native branch edges and exits)").AppendLine();
                // The native emission is a dump of the exact bytes passed to
                // AllocateCode, not an x86 instruction-count approximation.
                // Keep it outside the executable path and behind EnableTraceLog.
                const int emissionBytesPerLine = 32;
                sb.Append("x86Emission: ");
                for (int n = 0; n < executable.Length; n++)
                {
                    if (n != 0)
                    {
                        if (n % emissionBytesPerLine == 0)
                            sb.AppendLine().Append("             ");
                        else
                            sb.Append('-');
                    }
                    sb.Append(executable[n].ToString("X2"));
                }
                sb.AppendLine();
                sb.AppendLine();
                string path = string.IsNullOrWhiteSpace(TraceLogPath)
                    ? Path.Combine("dumps", "JITx86_Gekko_blockJit_trace.txt") : TraceLogPath;
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (traceWriter == null || traceWriterPath != path)
                {
                    CloseTraceWriter();
                    FileStream file = new(path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                    traceWriter = new StreamWriter(file, new UTF8Encoding(false), 65536);
                    traceWriterPath = path;
                }
                traceWriter.Write(sb);
                // A crash should not lose the offending block's emitted code.
                traceWriter.Flush();
            }
        }
    }
}
