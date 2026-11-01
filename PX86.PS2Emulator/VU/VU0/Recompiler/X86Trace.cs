using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using System;
using System.IO;
using System.Text;
using static PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_JITx86
    {
        // ====================================================================
        //  Compile-time trace. One pair is two lines -- the lower word, then the
        //  upper word -- with the emitted x86 size on the first and where the pair
        //  goes next on the second. Pairs accumulate as they compile and the whole
        //  MPG upload is written as one chunk, so a blank line separates uploads.
        //
        //      00000000 30000000 IADDIU                           } x86 Output: 41 Instructions; 187 bytes;
        //      00000004 4BF013FF MULAx ACC, VF19, VF00            } NextPC -> 00000008
        // ====================================================================
        private static readonly StringBuilder _trace = new StringBuilder(1 << 16);

        private static void TracePair(int pairIndex, in VU0.VU_ICacheEntry decoded,
            in VU0.VU_CD_ICacheEntry entry, X64Emitter x)
        {
            if (!EnableTraceLog)
                return;

            uint lowerAddress = (uint)(pairIndex * 8);
            int lowerIndex = MicroLowerAsm.Fetch(decoded.LowerRaw);
            string lower = lowerIndex >= 0 && lowerIndex < global::PX86.MicroLowerAsm.OpIndexes.Instr.Length
                ? global::PX86.MicroLowerAsm.OpIndexes.Instr[lowerIndex]
                : "NOP";
            string upper = MicroUpperAsm.Disassemble(decoded.UpperRaw);

            _trace.Append(lowerAddress.ToString("X8")).Append(' ')
                  .Append(decoded.LowerRaw.ToString("X8")).Append(' ')
                  .Append(lower.PadRight(32))
                  .Append("} x86 Output: ")
                  .Append(X64InstructionDecoder.CountInstructions(x.Code, x.Code.Count))
                  .Append(" Instructions; ").Append(x.Code.Count).Append(" bytes;")
                  .Append('\n');

            _trace.Append((lowerAddress + 4u).ToString("X8")).Append(' ')
                  .Append(decoded.UpperRaw.ToString("X8")).Append(' ')
                  .Append(upper.PadRight(32))
                  .Append("} NextPC -> ").Append(entry.NextPC.ToString("X8"))
                  .Append('\n');
        }

        /// <summary>
        /// Ends an MPG upload's chunk. Nothing is written until the whole upload has
        /// compiled, so the file is never interleaved with a second VIF's traffic.
        /// </summary>
        internal static void FlushTrace()
        {
            if (!EnableTraceLog || _trace.Length == 0)
                return;

            _trace.Append('\n');
            string directory = Path.GetDirectoryName(TraceLogPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.AppendAllText(TraceLogPath, _trace.ToString());
            _trace.Clear();
        }
    }
}
