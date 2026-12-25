using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController;

// ============================================================================
//  The smartV2 catalog's live state, native: each cataloged program's record (its
//  publication, placed image, entries, runs, words and pair bitmap), the published list,
//  each pair's entering programs, each master's free copies, the upload regions and
//  micro memory as last seen. The managed catalog (SmartV2.cs / SmartV2Vu0.cs) keeps
//  the compile path -- discovery, compiles, copy placement -- and reads and writes this
//  state; everything an upload, a withdrawal, a republish by pointer and a launch's
//  entry lookup do runs in the emitted routines here, one implementation for both:
//
//    void CompleteUpload(uint startWord, uint wordCount)
//         the words that changed taken into Seen, the batch's region, every published
//         program holding a changed pair withdrawn
//    void Publish(int id)      rows of its entries, the published list; a dormant
//                              copy's block taken back from its master's free copies
//    void Unpublish(int id)    rows it owns cleared, the published list; a copy's block
//                              back to its master's free copies (VU1), the resume point
//                              dropped
//    int EnsureFast(int pair)  1: the pair has an entry -- already, or by republishing
//                              the newest unpublished entering program whose words are
//                              in micro memory again; 0: the managed path (a copy to
//                              place, the code range low (VU1), a compile)
// ============================================================================
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SmartV2Prog
{
    public int Published;          // 0x00
    public int PublishedIndex;     // 0x04
    public int Master;             // 0x08 its master's record (VU1)
    public int EntryCount;         // 0x0C
    public long Image;             // 0x10 the placed code, 0 = none (the compile path places it)
    public long ImageBytes;        // 0x18
    public long MasterImage;       // 0x20 the master's own image: any other image is a copy
    public int* Entries;           // 0x28 entry pairs
    public int* EntryOffsets;      // 0x30 per entry, its offset in the image
    public int* Runs;              // 0x38 {start, length} in pairs
    public uint* Words;            // 0x40 the runs' words back to back
    public ulong* PairBits;        // 0x48
    public int RunCount;           // 0x50
    public int Id;                 // 0x54
}

[StructLayout(LayoutKind.Sequential)]
internal struct SmartV2FreeCopy
{
    public long Block;
    public int Dormant;            // the withdrawn program the block still holds, -1 none
    public int Pad;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SmartV2MasterNative
{
    public SmartV2FreeCopy* Free;
    public int Count;
    public int Cap;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SmartV2IdList
{
    public int* Ids;
    public int Count;
    public int Cap;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SmartV2CatalogNative
{
    public SmartV2Prog** Chunks;          // ChunkSlots chunks of ChunkSize records
    public int* Published;
    public SmartV2IdList* ByEntry;        // per pair
    public SmartV2MasterNative* Masters;
    public int* RegionOf;
    public uint* Seen;
    public uint* Code;
    public byte* Rows;
    public int* BatchRegion;
    public ulong* SmartResume;
    public ulong* SmartCarry;             // VU1 SmartCarryOn, VU0 SmartGateRow
    public long* ArenaUsed;
    public long ArenaSize;
    public long CompileReserve;
    public int PublishedCount;
    public int PublishedCap;
    public int BatchEnd;
    public int NextRegion;
    public long Hits;
    public int ProgramCount;
    public int MasterCount;
    public int MasterCap;
    public int Pad;
}

internal static unsafe class SmartV2Native
{
    internal const int ChunkShift = 8, ChunkSize = 1 << ChunkShift, ChunkSlots = 65536 / ChunkSize;

    internal sealed class Routines
    {
        // Returns 1 when a word changed.
        internal delegate* unmanaged<uint, uint, int> CompleteUpload;
        internal delegate* unmanaged<int, void> Publish;
        internal delegate* unmanaged<int, void> Unpublish;
        internal delegate* unmanaged<int, int> EnsureFast;
        internal nint EnsureFastEntry;
    }

    internal static SmartV2CatalogNative* NewCatalog(int pairCount)
    {
        var c = (SmartV2CatalogNative*)NativeMemory.AllocZeroed((nuint)sizeof(SmartV2CatalogNative));
        c->Chunks = (SmartV2Prog**)NativeMemory.AllocZeroed(ChunkSlots, (nuint)sizeof(void*));
        c->ByEntry = (SmartV2IdList*)NativeMemory.AllocZeroed((nuint)pairCount, (nuint)sizeof(SmartV2IdList));
        c->PublishedCap = 64;
        c->Published = (int*)NativeMemory.Alloc((nuint)c->PublishedCap, sizeof(int));
        c->MasterCap = 16;
        c->Masters = (SmartV2MasterNative*)NativeMemory.AllocZeroed((nuint)c->MasterCap, (nuint)sizeof(SmartV2MasterNative));
        c->NextRegion = 1;
        c->BatchEnd = -1;
        return c;
    }

    internal static SmartV2Prog* Program(SmartV2CatalogNative* c, int id) =>
        c->Chunks[id >> ChunkShift] + (id & (ChunkSize - 1));

    // A program's record: its static parts, unpublished, no image yet (the caller sets it).
    internal static SmartV2Prog* AddProgram(SmartV2CatalogNative* c, int id, int[] pairs, uint[] words, int[] entries,
        int[] runs, ulong[] pairBits, int master, long masterImage)
    {
        if (id >= ChunkSlots * ChunkSize)
            throw new InvalidOperationException("smartV2 catalog full");
        ref SmartV2Prog* chunk = ref c->Chunks[id >> ChunkShift];
        if (chunk == null)
            chunk = (SmartV2Prog*)NativeMemory.AllocZeroed(ChunkSize, (nuint)sizeof(SmartV2Prog));
        SmartV2Prog* p = chunk + (id & (ChunkSize - 1));
        if (p->Entries != null)
        {
            // A record reused (VU0's catalog restarts its ids when it drops everything).
            NativeMemory.Free(p->Entries); NativeMemory.Free(p->EntryOffsets); NativeMemory.Free(p->Runs);
            NativeMemory.Free(p->Words); NativeMemory.Free(p->PairBits);
        }
        p->Id = id;
        p->Published = 0;
        p->PublishedIndex = -1;
        p->Master = master;
        p->MasterImage = masterImage;
        p->EntryCount = entries.Length;
        p->Entries = Copy(entries);
        p->EntryOffsets = (int*)NativeMemory.AllocZeroed((nuint)Math.Max(1, entries.Length), sizeof(int));
        p->Runs = Copy(runs);
        p->RunCount = runs.Length / 2;
        fixed (uint* w = words)
        {
            p->Words = (uint*)NativeMemory.Alloc((nuint)Math.Max(1, words.Length), sizeof(uint));
            Buffer.MemoryCopy(w, p->Words, words.Length * 4L, words.Length * 4L);
        }
        fixed (ulong* b = pairBits)
        {
            p->PairBits = (ulong*)NativeMemory.Alloc((nuint)pairBits.Length, sizeof(ulong));
            Buffer.MemoryCopy(b, p->PairBits, pairBits.Length * 8L, pairBits.Length * 8L);
        }
        if (id >= c->ProgramCount)
            c->ProgramCount = id + 1;
        if (c->PublishedCap < c->ProgramCount)
        {
            int cap = Math.Max(c->ProgramCount, c->PublishedCap * 2);
            c->Published = (int*)NativeMemory.Realloc(c->Published, (nuint)cap * sizeof(int));
            c->PublishedCap = cap;
        }
        for (int k = 0; k < entries.Length; k++)
        {
            SmartV2IdList* list = c->ByEntry + entries[k];
            if (list->Count == list->Cap)
            {
                int cap = Math.Max(2, list->Cap * 2);
                list->Ids = (int*)NativeMemory.Realloc(list->Ids, (nuint)cap * sizeof(int));
                list->Cap = cap;
            }
            list->Ids[list->Count++] = id;
        }
        return p;
    }

    // The program's placed image (null: none), and each entry's offset in it.
    internal static void SetImage(SmartV2Prog* p, IntPtr image, int imageBytes, int[]? entryOffset)
    {
        p->Image = image;
        p->ImageBytes = imageBytes;
        if (entryOffset != null)
            for (int k = 0; k < p->EntryCount; k++)
                p->EntryOffsets[k] = entryOffset[p->Entries[k]];
    }

    internal static int AddMaster(SmartV2CatalogNative* c)
    {
        if (c->MasterCount == c->MasterCap)
        {
            int cap = c->MasterCap * 2;
            var grown = (SmartV2MasterNative*)NativeMemory.AllocZeroed((nuint)cap, (nuint)sizeof(SmartV2MasterNative));
            Buffer.MemoryCopy(c->Masters, grown, (long)c->MasterCount * sizeof(SmartV2MasterNative), (long)c->MasterCount * sizeof(SmartV2MasterNative));
            SmartV2MasterNative* old = c->Masters;
            c->Masters = grown;
            NativeMemory.Free(old);
            c->MasterCap = cap;
        }
        return c->MasterCount++;
    }

    // Room for one more of the master's blocks in its free copies (a block is there at most once).
    internal static void ReserveFreeCopy(SmartV2CatalogNative* c, int master, int blocks)
    {
        SmartV2MasterNative* m = c->Masters + master;
        if (m->Cap >= blocks)
            return;
        int cap = Math.Max(blocks, Math.Max(4, m->Cap * 2));
        m->Free = (SmartV2FreeCopy*)NativeMemory.Realloc(m->Free, (nuint)cap * (nuint)sizeof(SmartV2FreeCopy));
        m->Cap = cap;
    }

    internal static void ClearEntryLists(SmartV2CatalogNative* c, int pairCount)
    {
        for (int p = 0; p < pairCount; p++)
            c->ByEntry[p].Count = 0;
    }

    private static int* Copy(int[] values)
    {
        int* d = (int*)NativeMemory.Alloc((nuint)Math.Max(1, values.Length), sizeof(int));
        for (int i = 0; i < values.Length; i++) d[i] = values[i];
        return d;
    }

    private static int C(string f) => (int)Marshal.OffsetOf<SmartV2CatalogNative>(f);
    private static int P(string f) => (int)Marshal.OffsetOf<SmartV2Prog>(f);

    // vu1: VU1's catalog (32-byte rows with Resume/Carry/Flags, copies, the code range
    // test before republishing); otherwise VU0's (16-byte rows, no copies).
    internal static Routines Build(SmartV2CatalogNative* cat, int pairCount, bool vu1, string name)
    {
        int wordCount = pairCount * 2;
        int bitWords = pairCount / 64;
        int rowStride = vu1 ? 32 : 16;
        int ownerOff = vu1 ? 28 : 8;
        int progSize = sizeof(SmartV2Prog);
        int masterSize = sizeof(SmartV2MasterNative);
        var x = new X64Emitter();
        var labels = new List<(string, int)>();

        // dst = the record of the program whose id is in idReg (RBX the catalog). tmp scratch.
        void Rec(X64Reg dst, X64Reg idReg, X64Reg tmp)
        {
            x.MovReg32Reg32(tmp, idReg);
            x.Shr32Imm(tmp, ChunkShift);
            x.Mov64(dst, RBX, C(nameof(SmartV2CatalogNative.Chunks)));
            x.Mov64BaseIndexScale8(dst, dst, tmp);
            x.MovReg32Reg32(tmp, idReg);
            x.And32Imm(tmp, ChunkSize - 1);
            x.Imul64RegRegImm32(tmp, tmp, progSize);
            x.Add64RegReg(dst, tmp);
        }

        // ================= Unpublish(ECX id), internal: RBX the catalog =================
        // Clobbers RAX, RCX, RDX, R8-R11.
        int unpublish = x.Position;
        labels.Add(("unpublish", unpublish));
        {
            var ret = new List<int>();
            x.MovReg32Reg32(R9, RCX);
            Rec(R10, R9, RAX);
            x.CmpMem32Imm8(R10, P(nameof(SmartV2Prog.Published)), 0);
            ret.Add(x.JeRel32Placeholder());
            // The rows it owns.
            x.Mov32(R8, R10, P(nameof(SmartV2Prog.EntryCount)));
            x.Mov64(R11, R10, P(nameof(SmartV2Prog.Entries)));
            x.Xor32RegReg(RCX, RCX);
            int loop = x.Position;
            x.Cmp32RegReg(RCX, R8);
            int rowsDone = x.JgeRel32Placeholder();
            x.Mov32BaseIndexScale4(RAX, R11, RCX);
            x.Imul64RegRegImm32(RAX, RAX, rowStride);
            x.Add64(RAX, RBX, C(nameof(SmartV2CatalogNative.Rows)));
            x.Cmp32(R9, RAX, ownerOff);
            int notOwner = x.JnzRel32Placeholder();
            x.MovMem64Imm32(RAX, 0, 0);
            if (vu1)
            {
                x.MovMem64Imm32(RAX, 8, 0);                        // Resume
                x.MovMem64Imm32(RAX, 16, 0);                       // Carry
                x.MovMem32Imm32(RAX, 24, 0);                       // Flags
            }
            x.MovMem32Imm32(RAX, ownerOff, -1);
            x.PatchRel32(notOwner, x.Position);
            x.Add32Imm(RCX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(rowsDone, x.Position);
            // The published list: the last one takes its place.
            x.Mov32(RAX, RBX, C(nameof(SmartV2CatalogNative.PublishedCount)));
            x.Sub32Imm(RAX, 1);
            x.MovMem32(RBX, C(nameof(SmartV2CatalogNative.PublishedCount)), RAX);
            x.Mov64(RDX, RBX, C(nameof(SmartV2CatalogNative.Published)));
            x.Mov32BaseIndexScale4(RCX, RDX, RAX);                 // the moved id
            x.Mov32(R8, R10, P(nameof(SmartV2Prog.PublishedIndex)));
            x.MovMem32BaseIndexScale4(RDX, R8, RCX);
            Rec(R11, RCX, RAX);
            x.MovMem32(R11, P(nameof(SmartV2Prog.PublishedIndex)), R8);
            x.MovMem32Imm32(R10, P(nameof(SmartV2Prog.PublishedIndex)), -1);
            x.MovMem32Imm32(R10, P(nameof(SmartV2Prog.Published)), 0);
            if (vu1)
            {
                // ReleaseCopy: a copy's block goes back to its master, still holding the code;
                // a resume point inside it is dropped.
                x.Mov64(RAX, R10, P(nameof(SmartV2Prog.Image)));
                x.Test64RegReg(RAX, RAX);
                ret.Add(x.JzRel32Placeholder());
                x.Cmp64(RAX, R10, P(nameof(SmartV2Prog.MasterImage)));
                ret.Add(x.JeRel32Placeholder());
                x.Mov64(RDX, R10, P(nameof(SmartV2Prog.ImageBytes)));
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartResume)));
                x.Mov64(R8, RCX, 0);
                x.Sub64RegReg(R8, RAX);
                x.Cmp64RegReg(R8, RDX);
                int inside = x.JbRel32Placeholder();
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartCarry)));
                x.Mov64(R8, RCX, 0);
                x.Sub64RegReg(R8, RAX);
                x.Cmp64RegReg(R8, RDX);
                int outside = x.JaeRel32Placeholder();
                x.PatchRel32(inside, x.Position);
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartResume)));
                x.MovMem64Imm32(RCX, 0, 0);
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartCarry)));
                x.MovMem64Imm32(RCX, 0, 0);
                x.PatchRel32(outside, x.Position);
                x.Mov32(RCX, R10, P(nameof(SmartV2Prog.Master)));
                x.Imul64RegRegImm32(RCX, RCX, masterSize);
                x.Add64(RCX, RBX, C(nameof(SmartV2CatalogNative.Masters)));
                x.Mov32(RDX, RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Count)));
                x.Mov64(R8, RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Free)));
                x.MovReg32Reg32(R11, RDX);
                x.Shl64Imm(R11, 4);
                x.Add64RegReg(R8, R11);
                x.MovMem64(R8, 0, RAX);
                x.MovMem32(R8, 8, R9);
                x.Add32Imm(RDX, 1);
                x.MovMem32(RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Count)), RDX);
            }
            else
            {
                // A run that left off inside it resumes through dispatch instead.
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartResume)));
                x.MovMem64Imm32(RCX, 0, 0);
                x.Mov64(RCX, RBX, C(nameof(SmartV2CatalogNative.SmartCarry)));
                x.MovMem64Imm32(RCX, 0, 0);
            }
            foreach (int j in ret) x.PatchRel32(j, x.Position);
            x.Ret();
        }

        // ================= Publish(ECX id), internal: RBX the catalog =================
        // The image is placed. Clobbers RAX, RCX, RDX, R8-R11.
        int publish = x.Position;
        labels.Add(("publish", publish));
        {
            var ret = new List<int>();
            x.MovReg32Reg32(R9, RCX);
            Rec(R10, R9, RAX);
            x.CmpMem32Imm8(R10, P(nameof(SmartV2Prog.Published)), 0);
            ret.Add(x.JnzRel32Placeholder());
            x.Mov64(RAX, R10, P(nameof(SmartV2Prog.Image)));
            if (vu1)
            {
                // A dormant copy: its block back from the master's free copies (the newest
                // holding it), the rest keeping their order.
                x.Cmp64(RAX, R10, P(nameof(SmartV2Prog.MasterImage)));
                int own = x.JeRel32Placeholder();
                x.Mov32(RCX, R10, P(nameof(SmartV2Prog.Master)));
                x.Imul64RegRegImm32(RCX, RCX, masterSize);
                x.Add64(RCX, RBX, C(nameof(SmartV2CatalogNative.Masters)));
                x.Mov32(RDX, RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Count)));
                x.Mov64(R8, RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Free)));
                x.MovReg32Reg32(R11, RDX);
                int search = x.Position;
                x.Sub32Imm(R11, 1);
                int notFound = x.JlRel32Placeholder();
                x.MovReg32Reg32(RAX, R11);
                x.Shl64Imm(RAX, 4);
                x.Add64RegReg(RAX, R8);
                x.Mov64(RAX, RAX, 0);
                x.Cmp64(RAX, R10, P(nameof(SmartV2Prog.Image)));
                x.PatchRel32(x.JnzRel32Placeholder(), search);
                // Entries past it move down one.
                int shift = x.Position;
                x.MovReg32Reg32(RAX, R11);
                x.Add32Imm(RAX, 1);
                x.Cmp32RegReg(RAX, RDX);
                int shifted = x.JgeRel32Placeholder();
                x.Shl64Imm(RAX, 4);
                x.Add64RegReg(RAX, R8);
                x.MovdquLoad(0, RAX, 0);
                x.MovdquStore(RAX, -16, 0);
                x.Add32Imm(R11, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), shift);
                x.PatchRel32(shifted, x.Position);
                x.Sub32Imm(RDX, 1);
                x.MovMem32(RCX, (int)Marshal.OffsetOf<SmartV2MasterNative>(nameof(SmartV2MasterNative.Count)), RDX);
                x.PatchRel32(notFound, x.Position);
                x.PatchRel32(own, x.Position);
                x.Mov64(RAX, R10, P(nameof(SmartV2Prog.Image)));
            }
            // The rows of its entries no published program gives already.
            x.Mov32(R8, R10, P(nameof(SmartV2Prog.EntryCount)));
            x.Mov64(R11, R10, P(nameof(SmartV2Prog.Entries)));
            x.Xor32RegReg(RCX, RCX);
            int loop = x.Position;
            x.Cmp32RegReg(RCX, R8);
            int rowsDone = x.JgeRel32Placeholder();
            x.Mov32BaseIndexScale4(RDX, R11, RCX);
            x.Imul64RegRegImm32(RDX, RDX, rowStride);
            x.Add64(RDX, RBX, C(nameof(SmartV2CatalogNative.Rows)));
            x.CmpMem64Imm8(RDX, 0, 0);
            int taken = x.JnzRel32Placeholder();
            x.Mov64(RAX, R10, P(nameof(SmartV2Prog.EntryOffsets)));
            x.Mov32BaseIndexScale4(RAX, RAX, RCX);
            x.Movsxd32To64(RAX, RAX);                                  // EntryOffsets[k]
            x.Add64(RAX, R10, P(nameof(SmartV2Prog.Image)));
            x.MovMem64(RDX, 0, RAX);
            x.MovMem32(RDX, ownerOff, R9);
            x.PatchRel32(taken, x.Position);
            x.Add32Imm(RCX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(rowsDone, x.Position);
            x.Mov32(RAX, RBX, C(nameof(SmartV2CatalogNative.PublishedCount)));
            x.MovMem32(R10, P(nameof(SmartV2Prog.PublishedIndex)), RAX);
            x.Mov64(RDX, RBX, C(nameof(SmartV2CatalogNative.Published)));
            x.MovMem32BaseIndexScale4(RDX, RAX, R9);
            x.Add32Imm(RAX, 1);
            x.MovMem32(RBX, C(nameof(SmartV2CatalogNative.PublishedCount)), RAX);
            x.MovMem32Imm32(R10, P(nameof(SmartV2Prog.Published)), 1);
            foreach (int j in ret) x.PatchRel32(j, x.Position);
            x.Ret();
        }

        // Public wrappers: RBX the catalog for the internal routine.
        int publishEntry = x.Position;
        labels.Add(("publish entry", publishEntry));
        x.Vzeroupper();
        x.Push(RBX);
        x.MovReg64Imm64(RBX, (long)cat);
        x.PatchRel32(x.CallRel32Placeholder(), publish);
        x.Pop(RBX);
        x.Ret();
        int unpublishEntry = x.Position;
        labels.Add(("unpublish entry", unpublishEntry));
        x.Vzeroupper();
        x.Push(RBX);
        x.MovReg64Imm64(RBX, (long)cat);
        x.PatchRel32(x.CallRel32Placeholder(), unpublish);
        x.Pop(RBX);
        x.Ret();

        // ================= CompleteUpload(ECX startWord, EDX wordCount) =================
        const int UFrame = 0x30;                                       // locals below the bits
        int bitsOff = UFrame;
        int frame = UFrame + bitWords * 8;
        frame = (frame + 15) & ~15;                                   // 7 pushes + ret: 16-aligned
        const int L_KLo = 0x00, L_KHi = 0x04, L_First = 0x08, L_End = 0x0C;
        int completeEntry = x.Position;
        labels.Add(("complete upload", completeEntry));
        x.Vzeroupper();
        {
            x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.SubRspImm32(frame);
            x.MovReg64Imm64(RBX, (long)cat);
            x.Xor32RegReg(R15, R15);
            var outList = new List<int>();
            x.Test32RegReg(RDX, RDX);
            outList.Add(x.JzRel32Placeholder());
            x.Cmp32Imm(RDX, wordCount);
            int countOk = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RDX, wordCount);
            x.PatchRel32(countOk, x.Position);
            x.MovReg32Reg32(R12, RCX);
            x.And32Imm(R12, wordCount - 1);                              // firstWord
            x.MovReg32Reg32(R13, RDX);                                   // wordCount
            x.Xor32RegReg(RAX, RAX);
            for (int k = 0; k < bitWords; k++)
                x.MovMem64(X64Reg.RSP, bitsOff + k * 8, RAX);
            x.Xor32RegReg(R15, R15);                                     // any word differed
            x.Mov64(R8, RBX, C(nameof(SmartV2CatalogNative.Code)));
            x.Mov64(R9, RBX, C(nameof(SmartV2CatalogNative.Seen)));

            // The pair of word W (in reg) changed: its bit, and any.
            void MarkPair(X64Reg w)
            {
                x.MovReg32Reg32(RCX, w);
                x.Shr32Imm(RCX, 1);
                x.MovReg32Reg32(RDX, RCX);
                x.Shr32Imm(RDX, 6);
                x.MovReg32Imm32(RAX, 1);
                x.Shl64Cl(RAX);
                x.Lea64(R11, X64Reg.RSP, bitsOff);
                x.Mov64BaseIndexScale8(R10, R11, RDX);
                x.Or64RegReg(R10, RAX);
                x.MovMem64BaseIndexScale8Disp32(R11, RDX, 0, R10);
                x.MovReg32Imm32(R15, 1);
            }
            // Word RSI against Seen; a difference taken and marked.
            void Word()
            {
                x.Lea64BaseIndexScale4(R10, R8, RSI);
                x.Mov32(RAX, R10, 0);
                x.Lea64BaseIndexScale4(R11, R9, RSI);
                x.Cmp32(RAX, R11, 0);
                int same = x.JeRel32Placeholder();
                x.MovMem32(R11, 0, RAX);
                MarkPair(RSI);
                x.PatchRel32(same, x.Position);
            }
            // Pair RSI (even) against Seen as one compare; a difference taken and marked.
            void Pair()
            {
                x.Lea64BaseIndexScale4(R10, R8, RSI);
                x.Mov64(RAX, R10, 0);
                x.Lea64BaseIndexScale4(R11, R9, RSI);
                x.Cmp64(RAX, R11, 0);
                int same = x.JeRel32Placeholder();
                x.MovMem64(R11, 0, RAX);
                MarkPair(RSI);
                x.PatchRel32(same, x.Position);
            }
            // Words [RSI, RDI): an odd head word, pairs up to an eight-word boundary, eight
            // words (four pairs) at a time, then pairs and an odd tail word.
            void Segment()
            {
                var done = new List<int>();
                x.Cmp32RegReg(RSI, RDI);
                done.Add(x.JaeRel32Placeholder());
                x.Test32Imm(RSI, 1);
                int even = x.JzRel32Placeholder();
                Word();
                x.Add32Imm(RSI, 1);
                x.PatchRel32(even, x.Position);
                // Pairs up to the boundary.
                int align = x.Position;
                x.Test32Imm(RSI, 7);
                int aligned = x.JzRel32Placeholder();
                x.Lea32(RAX, RSI, 2);
                x.Cmp32RegReg(RAX, RDI);
                int alignTail = x.JaRel32Placeholder();
                Pair();
                x.Add32Imm(RSI, 2);
                x.PatchRel32(x.JmpRel32Placeholder(), align);
                x.PatchRel32(aligned, x.Position);
                // Eight words at a time: equal, nothing; else taken, their pairs marked.
                int blocks = x.Position;
                x.Lea32(RAX, RSI, 8);
                x.Cmp32RegReg(RAX, RDI);
                int blocksDone = x.JaRel32Placeholder();
                x.Lea64BaseIndexScale4(R10, R8, RSI);
                x.Lea64BaseIndexScale4(R11, R9, RSI);
                x.MovdquLoad(0, R10, 0);
                x.MovdquLoad(2, R10, 16);
                x.MovdquLoad(1, R11, 0);
                x.MovdquLoad(3, R11, 16);
                x.Pcmpeqd(1, 0);
                x.Pcmpeqd(3, 2);
                x.Movmskps(RAX, 1);
                x.Movmskps(RDX, 3);
                x.Shl32Imm(RDX, 4);
                x.Or32RegReg(RAX, RDX);
                x.Xor32Imm(RAX, 0xFF);                                   // the words that differ
                int blockSame = x.JzRel32Placeholder();
                x.MovdquStore(R11, 0, 0);
                x.MovdquStore(R11, 16, 2);
                // Word bits 2k, 2k + 1 -> pair bit k; RSI is a multiple of 8, so the four
                // pair bits sit in one bitmap word.
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 1);
                x.Or32RegReg(RAX, RDX);
                x.And32Imm(RAX, 0x55);
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 1);
                x.Or32RegReg(RAX, RDX);                                  // bits 0,1 pairs 0,1; bits 3,5 pairs 2,3
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 2);
                x.And32Imm(RAX, 3);
                x.And32Imm(RDX, 0xC);
                x.Or32RegReg(RAX, RDX);                                  // pairs 0..3
                x.MovReg32Reg32(RCX, RSI);
                x.Shr32Imm(RCX, 1);                                      // the first pair; shl takes its low 6 bits
                x.Shl64Cl(RAX);
                x.MovReg32Reg32(RDX, RSI);
                x.Shr32Imm(RDX, 7);
                x.Lea64(R11, X64Reg.RSP, bitsOff);
                x.Mov64BaseIndexScale8(R10, R11, RDX);
                x.Or64RegReg(R10, RAX);
                x.MovMem64BaseIndexScale8Disp32(R11, RDX, 0, R10);
                x.MovReg32Imm32(R15, 1);
                x.PatchRel32(blockSame, x.Position);
                x.Add32Imm(RSI, 8);
                x.PatchRel32(x.JmpRel32Placeholder(), blocks);
                x.PatchRel32(blocksDone, x.Position);
                x.PatchRel32(alignTail, x.Position);
                int pairs = x.Position;
                x.Lea32(RAX, RSI, 2);
                x.Cmp32RegReg(RAX, RDI);
                int tail = x.JaRel32Placeholder();
                Pair();
                x.Add32Imm(RSI, 2);
                x.PatchRel32(x.JmpRel32Placeholder(), pairs);
                x.PatchRel32(tail, x.Position);
                x.Cmp32RegReg(RSI, RDI);
                done.Add(x.JaeRel32Placeholder());
                Word();
                foreach (int j in done) x.PatchRel32(j, x.Position);
            }
            // head = min(count, wordCount - firstWord)
            x.MovReg32Imm32(R14, wordCount);
            x.Sub32RegReg(R14, R12);
            x.Cmp32RegReg(R14, R13);
            x.Cmova32RegReg(R14, R13);
            x.MovReg32Reg32(RSI, R12);
            x.Lea32(RDI, R12, 0);
            x.Add32RegReg(RDI, R14);
            Segment();
            x.Cmp32RegReg(R13, R14);
            int noWrap = x.JbeRel32Placeholder();
            x.Xor32RegReg(RSI, RSI);
            x.MovReg32Reg32(RDI, R13);
            x.Sub32RegReg(RDI, R14);
            Segment();
            x.PatchRel32(noWrap, x.Position);

            // Nothing changed: the batch stops here.
            x.Test32RegReg(R15, R15);
            int changed = x.JnzRel32Placeholder();
            x.Mov64(RAX, RBX, C(nameof(SmartV2CatalogNative.BatchRegion)));
            x.MovMem32Imm32(RAX, 0, -1);
            outList.Add(x.JmpRel32Placeholder());
            x.PatchRel32(changed, x.Position);

            // firstPair, endPair (unwrapped, exclusive).
            x.MovReg32Reg32(RSI, R12);
            x.Shr32Imm(RSI, 1);
            x.MovReg32Reg32(RDI, R12);
            x.Add32RegReg(RDI, R13);
            x.Add32Imm(RDI, 1);
            x.Shr32Imm(RDI, 1);
            // The region: the batch's when this continues it, else a new one.
            x.Mov64(R8, RBX, C(nameof(SmartV2CatalogNative.BatchRegion)));
            x.Mov32(RCX, R8, 0);
            x.Test32RegReg(RCX, RCX);
            int fresh = x.JlRel32Placeholder();
            x.Cmp32(RSI, RBX, C(nameof(SmartV2CatalogNative.BatchEnd)));
            int haveRegion = x.JeRel32Placeholder();
            x.PatchRel32(fresh, x.Position);
            x.Mov32(RCX, RBX, C(nameof(SmartV2CatalogNative.NextRegion)));
            x.Lea32(RAX, RCX, 1);
            x.MovMem32(RBX, C(nameof(SmartV2CatalogNative.NextRegion)), RAX);
            x.PatchRel32(haveRegion, x.Position);
            x.MovMem32(R8, 0, RCX);
            x.MovMem32(RBX, C(nameof(SmartV2CatalogNative.BatchEnd)), RDI);
            x.Mov64(R8, RBX, C(nameof(SmartV2CatalogNative.RegionOf)));
            x.MovReg32Reg32(RAX, RSI);
            int regionLoop = x.Position;
            x.Cmp32RegReg(RAX, RDI);
            int regionsDone = x.JgeRel32Placeholder();
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, pairCount - 1);
            x.MovMem32BaseIndexScale4(R8, RDX, RCX);
            x.Add32Imm(RAX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), regionLoop);
            x.PatchRel32(regionsDone, x.Position);

            // The bitmap words the upload can touch.
            x.MovMem32Imm32(X64Reg.RSP, L_KLo, 0);
            x.MovMem32Imm32(X64Reg.RSP, L_KHi, bitWords - 1);
            x.Cmp32Imm(RDI, pairCount);
            int wraps = x.JaRel32Placeholder();
            x.MovReg32Reg32(RAX, RSI);
            x.Shr32Imm(RAX, 6);
            x.MovMem32(X64Reg.RSP, L_KLo, RAX);
            x.Lea32(RAX, RDI, -1);
            x.Shr32Imm(RAX, 6);
            x.MovMem32(X64Reg.RSP, L_KHi, RAX);
            x.PatchRel32(wraps, x.Position);
            x.MovMem32(X64Reg.RSP, L_First, RSI);
            x.MovMem32(X64Reg.RSP, L_End, RDI);

            // Every published program holding a changed pair is withdrawn.
            x.Mov32(R14, RBX, C(nameof(SmartV2CatalogNative.PublishedCount)));
            int scan = x.Position;
            x.Sub32Imm(R14, 1);
            int scanned = x.JlRel32Placeholder();
            x.Mov64(RAX, RBX, C(nameof(SmartV2CatalogNative.Published)));
            x.Mov32BaseIndexScale4(R12, RAX, R14);                       // the id
            Rec(R10, R12, RAX);
            x.Mov64(R10, R10, P(nameof(SmartV2Prog.PairBits)));
            x.Mov32(RCX, X64Reg.RSP, L_KLo);
            x.Lea64(R11, X64Reg.RSP, bitsOff);
            int bitsLoop = x.Position;
            x.Cmp32(RCX, X64Reg.RSP, L_KHi);
            x.PatchRel32(x.JgRel32Placeholder(), scan);                   // no changed pair held
            x.Mov64BaseIndexScale8(RAX, R10, RCX);
            x.Mov64BaseIndexScale8(RDX, R11, RCX);
            x.Add32Imm(RCX, 1);
            x.Test64RegReg(RAX, RDX);
            x.PatchRel32(x.JzRel32Placeholder(), bitsLoop);
            x.MovReg32Reg32(RCX, R12);
            x.PatchRel32(x.CallRel32Placeholder(), unpublish);
            x.PatchRel32(x.JmpRel32Placeholder(), scan);
            x.PatchRel32(scanned, x.Position);

            foreach (int j in outList) x.PatchRel32(j, x.Position);
            x.MovReg32Reg32(RAX, R15);                                   // a word changed
            x.AddRspImm32(frame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.Ret();
        }

        // ================= int EnsureFast(ECX pair) =================
        int ensureEntry = x.Position;
        labels.Add(("ensure entry", ensureEntry));
        x.Vzeroupper();
        {
            x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14);
            x.SubRspImm32(8);
            x.MovReg64Imm64(RBX, (long)cat);
            var hit = new List<int>();
            var miss = new List<int>();
            x.MovReg32Reg32(R12, RCX);
            x.And32Imm(R12, pairCount - 1);
            x.MovReg32Reg32(R13, R12);
            x.Imul64RegRegImm32(R13, R13, rowStride);
            x.Add64(R13, RBX, C(nameof(SmartV2CatalogNative.Rows)));      // the row
            x.CmpMem64Imm8(R13, 0, 0);
            hit.Add(x.JnzRel32Placeholder());
            if (vu1)
            {
                // The code range low: the managed path drops every program first.
                x.Mov64(RAX, RBX, C(nameof(SmartV2CatalogNative.ArenaUsed)));
                x.Mov64(RAX, RAX, 0);
                x.Mov64(RDX, RBX, C(nameof(SmartV2CatalogNative.ArenaSize)));
                x.Sub64RegReg(RDX, RAX);
                x.Cmp64(RDX, RBX, C(nameof(SmartV2CatalogNative.CompileReserve)));
                miss.Add(x.JlRel32Placeholder());
            }
            // The programs giving an entry here, newest first.
            x.MovReg32Reg32(RAX, R12);
            x.Shl64Imm(RAX, 4);
            x.Add64(RAX, RBX, C(nameof(SmartV2CatalogNative.ByEntry)));
            x.Mov64(RSI, RAX, (int)Marshal.OffsetOf<SmartV2IdList>(nameof(SmartV2IdList.Ids)));
            x.Mov32(R14, RAX, (int)Marshal.OffsetOf<SmartV2IdList>(nameof(SmartV2IdList.Count)));
            int next = x.Position;
            x.Sub32Imm(R14, 1);
            miss.Add(x.JlRel32Placeholder());
            x.Mov32BaseIndexScale4(RDI, RSI, R14);                         // the candidate
            Rec(R10, RDI, RAX);
            x.CmpMem32Imm8(R10, P(nameof(SmartV2Prog.Published)), 0);
            x.PatchRel32(x.JnzRel32Placeholder(), next);
            // Its words in micro memory again?
            x.Mov64(R8, R10, P(nameof(SmartV2Prog.Runs)));
            x.Mov32(R9, R10, P(nameof(SmartV2Prog.RunCount)));
            x.Mov64(R11, R10, P(nameof(SmartV2Prog.Words)));
            x.Mov64(RDX, RBX, C(nameof(SmartV2CatalogNative.Code)));
            int run = x.Position;
            x.Sub32Imm(R9, 1);
            int matched = x.JlRel32Placeholder();
            x.Mov32(RAX, R8, 0);                                           // start pair
            x.Mov32(RCX, R8, 4);                                           // length
            x.Add64Imm(R8, 8);
            x.Shl64Imm(RAX, 3);
            x.Add64RegReg(RAX, RDX);
            int pairLoop = x.Position;
            x.Mov64(R10, RAX, 0);
            x.Cmp64(R10, R11, 0);
            int differs = x.JnzRel32Placeholder();
            x.Add64Imm(RAX, 8);
            x.Add64Imm(R11, 8);
            x.Sub32Imm(RCX, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), pairLoop);
            x.PatchRel32(x.JmpRel32Placeholder(), run);
            x.PatchRel32(differs, x.Position);
            x.PatchRel32(x.JmpRel32Placeholder(), next);
            x.PatchRel32(matched, x.Position);
            Rec(R10, RDI, RAX);
            // No placed code: the managed path places it.
            x.CmpMem64Imm8(R10, P(nameof(SmartV2Prog.Image)), 0);
            miss.Add(x.JeRel32Placeholder());
            x.MovReg32Reg32(RCX, RDI);
            x.PatchRel32(x.CallRel32Placeholder(), publish);
            x.CmpMem64Imm8(R13, 0, 0);
            x.PatchRel32(x.JeRel32Placeholder(), next);
            x.Mov64(RAX, RBX, C(nameof(SmartV2CatalogNative.Hits)));
            x.Add64Imm(RAX, 1);
            x.MovMem64(RBX, C(nameof(SmartV2CatalogNative.Hits)), RAX);
            foreach (int j in hit) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 1);
            int done = x.JmpRel32Placeholder();
            foreach (int j in miss) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(done, x.Position);
            x.AddRspImm32(8);
            x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
            x.Ret();
        }

        IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        JITx86ExecutableMemory.NameRegionLabels(code, name, labels.ConvertAll(l => l.Item1).ToArray(),
            labels.ConvertAll(l => l.Item2).ToArray());
        return new Routines
        {
            CompleteUpload = (delegate* unmanaged<uint, uint, int>)(code + completeEntry),
            Publish = (delegate* unmanaged<int, void>)(code + publishEntry),
            Unpublish = (delegate* unmanaged<int, void>)(code + unpublishEntry),
            EnsureFast = (delegate* unmanaged<int, int>)(code + ensureEntry),
            EnsureFastEntry = code + ensureEntry,
        };
    }
}
