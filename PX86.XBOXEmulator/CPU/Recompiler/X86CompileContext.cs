using System.Runtime.InteropServices;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private static void RegisterDependencies(JitHead* head, nint entry, uint pc, X64Emitter emitter)
        {
            // Inline edges may enter other linear pages without dispatching.
            // Retain those dependencies separately from the physical byte owners.
            uint headPage = pc >> 12;
            int pages = 0;
            if (cpu.Paging)
            {
                for (int i = 0; i < retainedCount; i++)
                {
                    uint first = instructionPC[i] >> 12;
                    uint last = unchecked(instructionPC[i] + (uint)decoded[i].Instruction.Length - 1) >> 12;
                    AddSecondaryPage(first);
                    AddSecondaryPage(last);
                }
            }
            PublishDependency(head, entry, emitter.SegmentDependencies, secondaryPages.AsSpan(0, pages));
            void AddSecondaryPage(uint page)
            {
                if (page != headPage && !secondaryPages.AsSpan(0, pages).Contains(page)) secondaryPages[pages++] = page;
            }
        }
        private static readonly uint[] secondaryPages = new uint[DefaultLinearScanLimit * 2];

        // Called only by compiler/debugger/external reset paths. The generated
        // chain enters these same native sections directly for CPU events.
        internal static void RefreshCompileContext() =>
            ((delegate* unmanaged<CPU.RuntimeState*, void>)NativeCold.RefreshContext)(state);

        internal static void InvalidateTranslationBlocks(uint firstPage = 0, uint pageCount = 1u << 20) =>
            ((delegate* unmanaged<CPU.RuntimeState*, uint, uint, void>)NativeCold.InvalidateMappings)(state, firstPage, pageCount);
    }
}
