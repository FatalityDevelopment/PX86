using System.Runtime.InteropServices;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private struct BlockDependency
        {
            internal nint Entry;
            internal int Segments;
            internal bool FP;
            internal uint[]? SecondaryPages;
        }
        private static readonly Dictionary<nint, BlockDependency> dependencies = new();
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeDependency
        {
            internal nint Head, Entry;
            internal uint Segments, FP;
            internal uint* Pages;
            internal uint Count, Padding;
        }
        private static readonly Dictionary<nint, int> nativeDependencyIndices = new();
        private static NativeDependency* nativeDependencies;
        private static int nativeDependencyCapacity;

        private static void PublishDependency(nint head, BlockDependency dep)
        {
            if (!nativeDependencyIndices.TryGetValue(head, out int index))
            {
                index = nativeDependencyIndices.Count;
                if (index == nativeDependencyCapacity)
                {
                    nativeDependencyCapacity = Math.Max(256, nativeDependencyCapacity * 2);
                    nativeDependencies = (NativeDependency*)NativeMemory.Realloc(nativeDependencies,
                        (nuint)nativeDependencyCapacity * (nuint)sizeof(NativeDependency));
                    state->Dependencies = (nint)nativeDependencies;
                }
                nativeDependencyIndices.Add(head, index);
                nativeDependencies[index] = default;
            }
            ref NativeDependency record = ref nativeDependencies[index];
            if (record.Head == head && record.Entry == dep.Entry && record.Segments == (uint)dep.Segments &&
                record.FP == (dep.FP ? 1u : 0u) && record.Count == (uint)(dep.SecondaryPages?.Length ?? 0) &&
                (record.Count == 0 || new ReadOnlySpan<uint>(record.Pages, (int)record.Count).SequenceEqual(dep.SecondaryPages)))
                return;
            NativeMemory.Free(record.Pages);
            record = new NativeDependency { Head = head, Entry = dep.Entry, Segments = (uint)dep.Segments, FP = dep.FP ? 1u : 0u };
            if (dep.SecondaryPages is { Length: > 0 } pages)
            {
                record.Count = (uint)pages.Length;
                record.Pages = (uint*)NativeMemory.Alloc((nuint)pages.Length * sizeof(uint));
                pages.AsSpan().CopyTo(new Span<uint>(record.Pages, pages.Length));
            }
            state->DependencyCount = (uint)nativeDependencyIndices.Count;
        }

        private static void ClearNativeDependencies()
        {
            for (int i = 0; i < nativeDependencyIndices.Count; i++) NativeMemory.Free(nativeDependencies[i].Pages);
            NativeMemory.Free(nativeDependencies);
            nativeDependencies = null;
            nativeDependencyCapacity = 0;
            nativeDependencyIndices.Clear();
            state->Dependencies = 0;
            state->DependencyCount = 0;
        }

        private static void RegisterDependencies(Assembly.ICacheEntry* head, nint entry, uint pc, X64Emitter emitter)
        {
            // Inline edges may enter other linear pages without dispatching.
            // Retain those dependencies separately from the physical byte owners.
            uint headPage = pc >> 12;
            HashSet<uint>? pages = null;
            if (cpu.Paging)
            {
                for (int i = 0; i < retainedCount; i++)
                {
                    uint first = instructionPC[i] >> 12;
                    uint last = unchecked(instructionPC[i] + (uint)decoded[i].Instruction.Length - 1) >> 12;
                    if (first != headPage) (pages ??= new()).Add(first);
                    if (last != first && last != headPage) (pages ??= new()).Add(last);
                }
            }
            uint[]? secondary = null;
            if (pages != null) { secondary = new uint[pages.Count]; pages.CopyTo(secondary); }
            BlockDependency dep = new() { Entry = entry, Segments = emitter.SegmentDependencies,
                FP = false, SecondaryPages = secondary };
            dependencies[(nint)head] = dep;
            PublishDependency((nint)head, dep);
        }

        // Called only by compiler/debugger/external reset paths. The generated
        // chain enters these same native sections directly for CPU events.
        internal static void RefreshCompileContext() =>
            ((delegate* unmanaged<CPU.RuntimeState*, void>)NativeCold.RefreshContext)(state);

        internal static void InvalidateTranslationBlocks(uint firstPage = 0, uint pageCount = 1u << 20) =>
            ((delegate* unmanaged<CPU.RuntimeState*, uint, uint, void>)NativeCold.InvalidateMappings)(state, firstPage, pageCount);
    }
}
