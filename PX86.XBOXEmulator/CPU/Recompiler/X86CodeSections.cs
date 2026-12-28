using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        // Compiled code that can be entered again, and what it depends on. All of it is in Unified Memory
        // (MemoryLayout.JIT_SECTIONS and after), handed out while compiling and released together when
        // the code cache is reset (Invalidate).

        // The guest code a graph was compiled from: this header, the physical address of each byte,
        // then the bytes.
        [StructLayout(LayoutKind.Sequential)]
        private struct SharedCFG
        {
            internal nint Head, PrimaryEntry;
            internal int Length, Count, References, Segments;
            internal uint CrossPagePC;
            internal int CrossPageLength;
            internal uint SecondaryPage, SecondaryPages; // the page a crossing instruction ends in: 0 or 1
            internal fixed uint Context[27];

            internal static int Size(int length) => sizeof(SharedCFG) + length * 5;
            internal static ReadOnlySpan<uint> Bytes(SharedCFG* graph) => new(graph + 1, graph->Length);
            internal static byte* Values(SharedCFG* graph) => (byte*)(graph + 1) + graph->Length * 4;
            internal static bool SameContent(SharedCFG* a, SharedCFG* b) =>
                a->Length == b->Length && a->Count == b->Count && a->CrossPagePC == b->CrossPagePC && a->CrossPageLength == b->CrossPageLength &&
                Bytes(a).SequenceEqual(Bytes(b)) &&
                new ReadOnlySpan<byte>(Values(a), a->Length).SequenceEqual(new ReadOnlySpan<byte>(Values(b), b->Length)) &&
                new ReadOnlySpan<uint>(a->Context, 27).SequenceEqual(new ReadOnlySpan<uint>(b->Context, 27));
        }

        // Retained versions per section key. A recompile of unchanged bytes
        // replaces its equal version; code that keeps changing keeps only the
        // newest few, so the compiler-miss lookup stays bounded.
        private const int SectionVersions = 8;
        // One entry of a graph. Next: the next one of its bucket, newest first; 0 ends the chain.
        [StructLayout(LayoutKind.Sequential)]
        private struct SharedSection
        {
            internal uint PC, Physical, Mode, Graph;
            internal int Entry, Prefix;
            internal uint Next;
            internal readonly bool Is(uint pc, uint physical, uint mode) => Physical == physical && PC == pc && Mode == mode;
        }
        private static SharedSection* Sections => (SharedSection*)(UnifiedMemory.Base + MemoryLayout.JIT_SECTIONS);
        private static uint* SectionBuckets => (uint*)(UnifiedMemory.Base + MemoryLayout.JIT_SECTION_BUCKETS);
        private static int sectionsUsed = 1;
        private static uint freeSection;
        private const int SectionReserve = DefaultLinearScanLimit;
        private static uint Bucket(uint physical) => physical * 0x9E3779B1u >> 32 - MemoryLayout.JIT_SECTION_BUCKET_BITS;

        // Blocks of a few sizes, four to each doubling. Offsets count 16 bytes; 0 = none.
        private const int StoreClasses = 64, StoreReserve = 1 << 20;
        private static readonly uint[] storeFree = new uint[StoreClasses];
        private static uint storeUsed = 1;
        private static byte* StoreAt(uint offset) => UnifiedMemory.Base + MemoryLayout.JIT_STORE + ((nuint)offset << 4);
        private static uint StoreClass(int bytes, out uint units)
        {
            uint size = Math.Max(((uint)bytes + 15) >> 4, 4);
            int shift = System.Numerics.BitOperations.Log2(size) - 2;
            uint step = (size + (1u << shift) - 1) >> shift; // 4..8
            units = step << shift;
            return (uint)shift * 4 + step - 4;
        }
        private static uint AllocateStore(int bytes)
        {
            uint size = StoreClass(bytes, out uint units), offset = storeFree[size];
            if (offset != 0) { storeFree[size] = *(uint*)StoreAt(offset); return offset; }
            if (storeUsed + units > MemoryLayout.JIT_STORE_BYTES >> 4)
                throw new InvalidOperationException("Xbox JIT section store exhausted.");
            offset = storeUsed; storeUsed += units;
            return offset;
        }
        private static void FreeStore(uint offset, int bytes)
        {
            uint size = StoreClass(bytes, out _);
            *(uint*)StoreAt(offset) = storeFree[size]; storeFree[size] = offset;
        }

        private static bool SectionPoolsLow() =>
            sectionsUsed > MemoryLayout.JIT_SECTION_CAPACITY - SectionReserve ||
            storeUsed > (MemoryLayout.JIT_STORE_BYTES - StoreReserve) >> 4;

        private static void ForgetSections()
        {
            if (sectionsUsed > 1) NativeMemory.Clear(SectionBuckets, (nuint)sizeof(uint) << MemoryLayout.JIT_SECTION_BUCKET_BITS);
            for (int i = 1; i < sectionsUsed; i++) ReleaseGraph(Sections[i].Graph);
            sectionsUsed = 1; freeSection = 0;
        }
        private static void ReleaseGraph(uint offset)
        {
            if (offset == 0) return;
            SharedCFG* graph = (SharedCFG*)StoreAt(offset);
            if (--graph->References <= 0) FreeStore(offset, SharedCFG.Size(graph->Length));
        }
        private static void AddSection(uint pc, uint physical, uint mode, uint graph, nint entry, int prefix)
        {
            SharedSection* sections = Sections;
            uint* head = SectionBuckets + Bucket(physical);
            SharedCFG* content = (SharedCFG*)StoreAt(graph);
            int kept = 0;
            for (uint* link = head; *link != 0;)
            {
                uint i = *link;
                SharedSection* section = sections + i;
                if (section->Is(pc, physical, mode))
                {
                    if (section->Graph == graph || kept == SectionVersions - 1 || SharedCFG.SameContent((SharedCFG*)StoreAt(section->Graph), content))
                    {
                        *link = section->Next;
                        ReleaseGraph(section->Graph);
                        section->Graph = 0; section->Next = freeSection;
                        freeSection = i;
                        continue;
                    }
                    kept++;
                }
                link = &section->Next;
            }
            uint added = freeSection;
            if (added != 0) freeSection = sections[added].Next; else added = (uint)sectionsUsed++;
            content->References++;
            sections[added] = new SharedSection { PC = pc, Physical = physical, Mode = mode, Graph = graph, Entry = (int)(entry - arena), Prefix = prefix, Next = *head };
            *head = added;
        }

        // Dependencies of the published heads, a list the generated chain walks. DependencyIndex: per
        // head, its place in the list plus one.
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeDependency
        {
            internal nint Head, Entry;
            internal uint Segments, FP;
            internal uint* Pages;
            internal uint Count, Padding;
        }
        private static NativeDependency* Dependencies => (NativeDependency*)(UnifiedMemory.Base + MemoryLayout.JIT_DEPENDENCIES);
        private static uint* DependencyIndex => (uint*)(UnifiedMemory.Base + MemoryLayout.JIT_DEPENDENCY_INDEX);
        private static uint dependencyCount;

        private static void PublishDependency(JitHead* head, nint entry, int segments, ReadOnlySpan<uint> pages)
        {
            uint* index = DependencyIndex + (head - cpu.JitHeads);
            if (*index == 0) { Dependencies[dependencyCount] = default; *index = ++dependencyCount; }
            NativeDependency* record = Dependencies + (*index - 1);
            uint* kept = record->Pages;
            if (record->Count != 0 && record->Count != (uint)pages.Length)
            {
                FreeStore(StoreOffset(kept), (int)record->Count * sizeof(uint));
                kept = null;
            }
            if (pages.Length == 0) kept = null;
            else if (kept == null) kept = (uint*)StoreAt(AllocateStore(pages.Length * sizeof(uint)));
            pages.CopyTo(new Span<uint>(kept, pages.Length));
            *record = new NativeDependency { Head = (nint)head, Entry = entry, Segments = (uint)segments, Pages = kept, Count = (uint)pages.Length };
            state->Dependencies = (nint)Dependencies;
            state->DependencyCount = dependencyCount;
        }
        private static uint StoreOffset(void* block) => (uint)((nuint)((byte*)block - StoreAt(0)) >> 4);

        private static void ClearNativeDependencies()
        {
            if (dependencyCount != 0) NativeMemory.Clear(DependencyIndex, MemoryLayout.JIT_HEAD_CAPACITY * (nuint)sizeof(uint));
            dependencyCount = 0;
            state->Dependencies = 0;
            state->DependencyCount = 0;
        }
        // With no section, dependency or code left.
        private static void ResetSectionStore() { storeUsed = 1; Array.Clear(storeFree); }
    }
}
