using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.EE;
using X64Reg = PX86.PS2Emulator.EE.JITx86.X64Reg;
using JitEE = PX86.PS2Emulator.EE.JITx86.Instructions.EE;
using MapEntry = PX86.PS2Emulator.Memory.TLB.MapEntry;

namespace PX86.PS2Emulator.Debugger
{
    // Debugger memory watches (read, write or both) on any EE address, whatever it maps: RAM,
    // the scratchpad, VU memory, the GS or device registers. A watch is held by the memory it
    // covers (a MapEntry backing and an offset in it), so every virtual alias of it is watched.
    //
    // A page holding a watched byte gets RAM_TYPE_WATCH_* in every MapEntry mapping it, and no
    // entry in the JIT's load and store tables: each access to it takes the rare path, which
    // tests the page's bitmaps (natively in compiled code, here for the managed accessors).
    // Every other page is untouched. The EE always compiles this way (no base reuse, whose range
    // check spans a whole region), so a watch needs no recompile.
    //
    // The pool (near the VU0 register base, a chain block's RBP) holds a header and one slot per
    // watched page. A slot is a bitmap per access width (1, 2, 4, 8, 16 bytes) and direction,
    // each one bit per byte offset in the page: bit b of width N is set when any watched byte
    // is in the N-aligned unit holding b, so an aligned access tests the bit at its own offset.
    // After the bitmaps, the page's type before it was watched.
    public static unsafe class MemoryWatches
    {
        internal const int SlotCount = 256;
        // Slots 0-2 are shared by every page a watch covers whole: all its read bits (0), its
        // write bits (1) or both (2) set, for plain RAM pages (no original type to keep). Any
        // size of watch then takes at most its two edge pages' private slots.
        internal const int SharedSlots = 3;
        internal const int BitmapBytes = 4096 / 8;
        internal const int WriteBitmaps = 5 * BitmapBytes;
        internal const int OriginalTypeOffset = 2 * WriteBitmaps;
        internal const int SlotBytes = OriginalTypeOffset + 16;
        // Header: the resume token (the host address a stop was at: that access passes once
        // when it runs again), then the last hit's host address, direction (1 read, 2 write)
        // and width, and whether a hit is pending for the debugger to report.
        internal const int ResumeOffset = 0, HitHostOffset = 8, HitKindOffset = 16, HitBytesOffset = 20, HitPendingOffset = 24, HitCpuOffset = 28;
        // A hit by an access that cannot stop before itself (DMA): the console stops at the end
        // of the slice. HitCpu -1 then.
        internal const int StopRequestOffset = 48;
        // 16 bytes a watch-mode LQC2/SQC2 passes to and from its managed access.
        internal const int ScratchOffset = 32;
        // The compiled accesses' test (BuildAccessTest).
        internal const int AccessTestOffset = 56;
        internal const int SlotsOffset = 64;
        internal static readonly nuint PoolBytes = (nuint)(SlotsOffset + SlotCount * SlotBytes + 64);

        internal static byte* Pool;

        // IOP pages (virtual, by table index) the IOP recompiler compiled a constant address into:
        // those accesses test no type at run time, so watching such a page drops the IOP's code.
        internal static readonly byte[] IopConstantPages = new byte[1 << 20];

        // Space and Address: where the debugger set it (its own space's address of the bytes).
        internal readonly record struct Watch(ulong Id, nint Backing, uint Offset, uint Length, bool Read, bool Write, int Space, ulong Address);
        private static readonly List<Watch> watches = new();
        private static readonly object watchLock = new();
        private static volatile bool dirty;
        internal static bool Dirty => dirty;

        // Applied state (emulation thread only): each watched page of a backing, its slot and
        // the MapEntries (table: 0 EE, 1 IOP; by index) it took over with their own types.
        private sealed class Unit
        {
            internal int Slot;
            internal readonly List<(int Table, int Page, int Type)> Entries = new();
        }
        private static readonly Dictionary<(nint Backing, uint Page), Unit> units = new();
        private static readonly Stack<int> freeSlots = new();

        // ---- Accessors that are not CPUs (DMA, device copies) ------------------------------------
        // They reach RAM by host address, not through a MapEntry. While any watch exists
        // (*DmaActive), each of their transfers calls WatchRange over its bytes: one flag test per
        // transfer otherwise. The GS's queued downloads (PS2Vulkan.Downloads) use the same test:
        // DmaActive[1] says a watch exists, [16] and [24] bound the host range downloads have yet
        // to fill, and a transfer that meets it has them filled before it goes on. Cells and directories are fixed native memory (the routines are
        // built before the pool exists): the flag, the pool's address, and per RAM one int per
        // 4 KB page, its watch slot's offset in the pool (0: not watched).
        internal static readonly byte* DmaActive = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(32);
        private static readonly long* PoolCell = (long*)(DmaActive + 8);
        private static readonly (nint Base, uint Size, nint Directory)[] DmaBackings =
        [
            ((nint)RAM.EE, RAM.SIZE_EE, (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed(RAM.SIZE_EE / 4096 * 4)),
            ((nint)RAM.IOP, RAM.SIZE_IOP, (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed(RAM.SIZE_IOP / 4096 * 4)),
            ((nint)RAM.EE_SCRATCHPAD, RAM.SIZE_EE_SCRATCHPAD, (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed((RAM.SIZE_EE_SCRATCHPAD + 4095) / 4096 * 4))
        ];

        // WatchRange(RCX host, RDX bytes, R8D 1 write / 0 read), Win64, volatile registers only:
        // the first watched byte in the range is recorded as a hit (HitCpu -1) with a stop
        // request; the transfer itself goes on.
        internal static readonly nint WatchRange = BuildWatchRange();

        internal static bool Watching => DmaActive[1] != 0;

        // The host range queued downloads have yet to fill; null, null: none.
        internal static void GuardTransfers(byte* low, byte* high)
        {
            *(byte**)(DmaActive + 16) = low;
            *(byte**)(DmaActive + 24) = high;
            DmaActive[0] = (byte)(DmaActive[1] != 0 || high != null ? 1 : 0);
        }

        [System.Runtime.InteropServices.UnmanagedCallersOnly]
        private static void Touch(byte* host, ulong bytes) => PX86.PS2Emulator.GS.PS2Vulkan.TouchDownloads(host, bytes);

        // Touch(RCX host, RDX bytes) from emitted code, every register kept.
        private static nint touchKeep;
        private static nint TouchKeep => touchKeep != 0 ? touchKeep : touchKeep = BuildTouchKeep();

        private static nint BuildTouchKeep()
        {
            var x = new JITx86.X64Emitter();
            X64Reg[] kept = [X64Reg.RAX, X64Reg.RCX, X64Reg.RDX, X64Reg.R8, X64Reg.R9, X64Reg.R10, X64Reg.R11, X64Reg.RBP];
            foreach (X64Reg reg in kept) x.Push(reg);
            x.MovReg64Reg64(X64Reg.RBP, X64Reg.RSP);
            x.U8(0x48); x.U8(0x83); x.U8(0xE4); x.U8(0xF0);            // and rsp, -16
            x.SubRspImm32(32 + 6 * 16);
            for (int i = 0; i < 6; i++) x.MovdquStore(X64Reg.RSP, 32 + i * 16, (byte)i);
            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged<byte*, ulong, void>)&Touch);
            x.CallReg(X64Reg.RAX);
            for (int i = 0; i < 6; i++) x.MovdquLoad((byte)i, X64Reg.RSP, 32 + i * 16);
            x.MovReg64Reg64(X64Reg.RSP, X64Reg.RBP);
            for (int i = kept.Length - 1; i >= 0; i--) x.Pop(kept[i]);
            x.Ret();
            return PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // The EE's compiled accesses to a page with no direct path (EE.EmitWatchShortcut), called
        // through the pool's AccessTestOffset cell: EAX = log2 of the width, 8 more for a store;
        // R8D = the page's type, R10 = its MapEntry, R11 = the backing, RCX = the offset in it.
        // EAX back: 0, RAM the op accesses directly (R8D 0 cached, -1 uncached); 1, another page
        // (R8D its own type); -1, a watch hit, recorded. Every other register is kept.
        private static nint BuildAccessTest()
        {
            var x = new JITx86.X64Emitter();
            x.Cmp32Imm(X64Reg.R8, TLB.RAM_TYPE_DOWNLOAD);
            int watched = x.JnzRel32Placeholder();
            // Downloads fill whole quadwords: the access's own one says whether it meets one.
            x.Push(X64Reg.RCX); x.Push(X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, ~15);
            x.Add64RegReg(X64Reg.RCX, X64Reg.R11);
            x.MovReg32Imm32(X64Reg.RDX, 16);
            x.MovReg64Imm64(X64Reg.RAX, TouchKeep);
            x.CallReg(X64Reg.RAX);
            x.Pop(X64Reg.RDX); x.Pop(X64Reg.RCX);
            x.Xor32RegReg(X64Reg.R8, X64Reg.R8);
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            x.Ret();

            x.PatchRel32(watched, x.Position);
            x.Push(X64Reg.RBX); x.Push(X64Reg.RSI); x.Push(X64Reg.RDI);
            x.MovReg32Reg32(X64Reg.RBX, X64Reg.RAX);
            x.MovReg64Imm64(X64Reg.RDI, (long)Pool);
            x.MovReg32Reg32(X64Reg.RSI, X64Reg.RBX);
            x.And32Imm(X64Reg.RSI, 7);
            x.Shl32Imm(X64Reg.RSI, 9);                                 // BitmapBytes
            x.Test32Imm(X64Reg.RBX, 8);
            int load = x.JzRel32Placeholder();
            x.Add32Imm(X64Reg.RSI, WriteBitmaps);
            x.PatchRel32(load, x.Position);
            x.Add32(X64Reg.RSI, X64Reg.R10, JITx86.TlbMapEntryWatchSlotOffset);
            x.Add64RegReg(X64Reg.RSI, X64Reg.RDI);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, 0xFFF);
            x.U8(0x0F); x.U8(0xA3); x.U8(0x06);                        // BT [RSI], EAX
            int hit = x.JccRel32Placeholder(0x82);                     // JC
            var done = new List<int>();
            int miss = x.Position;
            x.Cmp32Imm(X64Reg.R8, TLB.RAM_TYPE_WATCH_UNCACHED);
            int uncached = x.JeRel32Placeholder();
            int special = x.JgRel32Placeholder();
            x.Xor32RegReg(X64Reg.R8, X64Reg.R8);
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(uncached, x.Position);
            x.MovReg32Imm32(X64Reg.R8, -1);
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(special, x.Position);
            x.Mov32(X64Reg.RAX, X64Reg.R10, JITx86.TlbMapEntryWatchSlotOffset);
            x.Mov32BaseIndexDisp(X64Reg.R8, X64Reg.RDI, X64Reg.RAX, OriginalTypeOffset);
            x.MovReg32Imm32(X64Reg.RAX, 1);
            done.Add(x.JmpRel32Placeholder());

            // The access that stopped, run again on resume: through once.
            x.PatchRel32(hit, x.Position);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R11);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RCX);
            x.Cmp64(X64Reg.RAX, X64Reg.RDI, ResumeOffset);
            int stop = x.JnzRel32Placeholder();
            x.MovMem64Imm32(X64Reg.RDI, ResumeOffset, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), miss);
            x.PatchRel32(stop, x.Position);
            x.MovMem64(X64Reg.RDI, ResumeOffset, X64Reg.RAX);
            x.MovMem64(X64Reg.RDI, HitHostOffset, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RBX);
            x.Shr32Imm(X64Reg.RAX, 3);
            x.Add32Imm(X64Reg.RAX, 1);                                 // 1 read, 2 write
            x.MovMem32(X64Reg.RDI, HitKindOffset, X64Reg.RAX);
            x.Push(X64Reg.RCX);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RBX);
            x.And32Imm(X64Reg.RCX, 7);
            x.MovReg32Imm32(X64Reg.RAX, 1);
            x.U8(0xD3); x.U8(0xE0);                                    // shl eax, cl
            x.Pop(X64Reg.RCX);
            x.MovMem32(X64Reg.RDI, HitBytesOffset, X64Reg.RAX);
            x.MovMem32Imm32(X64Reg.RDI, HitCpuOffset, 0);
            x.MovMem32Imm32(X64Reg.RDI, HitPendingOffset, 1);
            x.MovReg32Imm32(X64Reg.RAX, -1);
            foreach (int jump in done) x.PatchRel32(jump, x.Position);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBX);
            x.Ret();
            return PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        private static nint BuildWatchRange()
        {
            var x = new JITx86.X64Emitter();
            // The bytes queued downloads have yet to fill.
            x.MovReg64Imm64(X64Reg.RAX, (long)DmaActive);
            x.Cmp64(X64Reg.RCX, X64Reg.RAX, 24);
            int above = x.JccRel32Placeholder(0x83);                   // JAE
            x.MovReg64Reg64(X64Reg.R9, X64Reg.RCX);
            x.Add64RegReg(X64Reg.R9, X64Reg.RDX);
            x.Cmp64(X64Reg.R9, X64Reg.RAX, 16);
            int below = x.JccRel32Placeholder(0x86);                   // JBE
            x.MovReg64Imm64(X64Reg.R9, TouchKeep);
            x.CallReg(X64Reg.R9);
            x.PatchRel32(above, x.Position);
            x.PatchRel32(below, x.Position);
            x.CmpMem8Imm8(X64Reg.RAX, 1, 0);
            int watching = x.JnzRel32Placeholder();
            x.Ret();
            x.PatchRel32(watching, x.Position);
            x.Push(X64Reg.RBX); x.Push(X64Reg.RSI); x.Push(X64Reg.RDI);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            var done = new List<int> { x.JzRel32Placeholder() };
            x.MovReg64Reg64(X64Reg.RBX, X64Reg.RCX);
            var selected = new List<int>();
            foreach (var backing in DmaBackings)
            {
                x.MovReg64Imm64(X64Reg.RAX, backing.Base);
                x.MovReg64Reg64(X64Reg.R9, X64Reg.RBX);
                x.Sub64RegReg(X64Reg.R9, X64Reg.RAX);
                x.MovReg64Imm64(X64Reg.RAX, backing.Size);
                x.Cmp64RegReg(X64Reg.R9, X64Reg.RAX);
                int outside = x.JccRel32Placeholder(0x83);               // JAE
                x.MovReg64Imm64(X64Reg.R11, backing.Directory);
                x.MovReg64Imm64(X64Reg.R10, backing.Size);
                selected.Add(x.JmpRel32Placeholder());
                x.PatchRel32(outside, x.Position);
            }
            done.Add(x.JmpRel32Placeholder());
            foreach (int jump in selected) x.PatchRel32(jump, x.Position);
            // R9 = offset, R10 = end (clamped to the RAM), RBX = the RAM's base.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R9);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RDX);
            x.Cmp64RegReg(X64Reg.RAX, X64Reg.R10);
            int inRam = x.JccRel32Placeholder(0x86);                   // JBE
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R10);
            x.PatchRel32(inRam, x.Position);
            x.MovReg64Reg64(X64Reg.R10, X64Reg.RAX);
            x.Sub64RegReg(X64Reg.RBX, X64Reg.R9);
            int pageLoop = x.Position;
            x.Cmp64RegReg(X64Reg.R9, X64Reg.R10);
            done.Add(x.JccRel32Placeholder(0x83));
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R9);
            x.Shr64Imm(X64Reg.RAX, 12);
            x.Mov32BaseIndexScale4(X64Reg.RSI, X64Reg.R11, X64Reg.RAX);  // the page's slot
            x.MovReg64Reg64(X64Reg.RDI, X64Reg.RAX);
            x.Add64Imm(X64Reg.RDI, 1);
            x.Shl64Imm(X64Reg.RDI, 12);
            x.Cmp64RegReg(X64Reg.RDI, X64Reg.R10);
            int pageInRange = x.JccRel32Placeholder(0x86);
            x.MovReg64Reg64(X64Reg.RDI, X64Reg.R10);
            x.PatchRel32(pageInRange, x.Position);                     // RDI = this page's end
            x.Test32RegReg(X64Reg.RSI, X64Reg.RSI);
            int unwatched = x.JzRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RAX, (long)PoolCell);
            x.Mov64(X64Reg.RAX, X64Reg.RAX, 0);
            x.Add64RegReg(X64Reg.RSI, X64Reg.RAX);
            x.Test32RegReg(X64Reg.R8, X64Reg.R8);
            int read = x.JzRel32Placeholder();
            x.Add64Imm(X64Reg.RSI, WriteBitmaps);
            x.PatchRel32(read, x.Position);                            // RSI = the byte bitmap
            x.MovReg64Reg64(X64Reg.RCX, X64Reg.R9);
            int byteLoop = x.Position;
            x.Cmp64RegReg(X64Reg.RCX, X64Reg.RDI);
            int pageDone = x.JccRel32Placeholder(0x83);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, 0xFFF);
            x.U8(0x0F); x.U8(0xA3); x.U8(0x06);                        // BT [RSI], EAX
            int hit = x.JccRel32Placeholder(0x82);                     // JC
            x.Add64Imm(X64Reg.RCX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), byteLoop);
            x.PatchRel32(pageDone, x.Position);
            x.PatchRel32(unwatched, x.Position);
            x.MovReg64Reg64(X64Reg.R9, X64Reg.RDI);
            x.PatchRel32(x.JmpRel32Placeholder(), pageLoop);
            x.PatchRel32(hit, x.Position);
            x.MovReg64Imm64(X64Reg.R11, (long)PoolCell);
            x.Mov64(X64Reg.R11, X64Reg.R11, 0);
            x.CmpMem32Imm8(X64Reg.R11, HitPendingOffset, 0);           // the slice's first hit kept
            done.Add(x.JnzRel32Placeholder());
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RBX);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RCX);
            x.MovMem64(X64Reg.R11, HitHostOffset, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
            x.Add32Imm(X64Reg.RAX, 1);
            x.MovMem32(X64Reg.R11, HitKindOffset, X64Reg.RAX);
            x.MovMem32(X64Reg.R11, HitBytesOffset, X64Reg.RDX);
            x.MovMem32Imm32(X64Reg.R11, HitCpuOffset, -1);
            x.MovMem32Imm32(X64Reg.R11, HitPendingOffset, 1);
            x.MovMem32Imm32(X64Reg.R11, StopRequestOffset, 1);
            foreach (int jump in done) x.PatchRel32(jump, x.Position);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBX);
            x.Ret();
            return PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // WatchRange behind a call that keeps every register (EmitDmaCheck saves RAX, RCX, RDX
        // and R8; this saves R9-R11 and aligns the stack).
        internal static readonly nint WatchRangeKeep = BuildWatchRangeKeep();

        private static nint BuildWatchRangeKeep()
        {
            var x = new JITx86.X64Emitter();
            x.Push(X64Reg.R9); x.Push(X64Reg.R10); x.Push(X64Reg.R11);
            x.Push(X64Reg.RBP);
            x.MovReg64Reg64(X64Reg.RBP, X64Reg.RSP);
            x.U8(0x48); x.U8(0x83); x.U8(0xE4); x.U8(0xF0);            // and rsp, -16
            x.SubRspImm32(32);
            x.MovReg64Imm64(X64Reg.RAX, WatchRange);
            x.CallReg(X64Reg.RAX);
            x.MovReg64Reg64(X64Reg.RSP, X64Reg.RBP);
            x.Pop(X64Reg.RBP);
            x.Pop(X64Reg.R11); x.Pop(X64Reg.R10); x.Pop(X64Reg.R9);
            x.Ret();
            return PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // An emitted transfer's watch test, for routines that reach RAM directly. While no watch
        // exists it costs a flag load and a branch; every register is kept, the flags are not.
        // `load` emits the host address into RCX and the byte count into RDX: it runs with all
        // registers still as the routine left them (RCX is written last when RDX needs it).
        // raxFree: the caller keeps nothing in RAX.
        internal static void EmitDmaCheck(JITx86.X64Emitter x, Action load, bool write, bool raxFree = false)
        {
            if (!raxFree) x.Push(X64Reg.RAX);
            x.MovReg64Imm64(X64Reg.RAX, (long)DmaActive);
            x.CmpMem8Imm8(X64Reg.RAX, 0, 0);
            if (!raxFree) x.Pop(X64Reg.RAX);
            int idle = x.JzRel32Placeholder();
            x.Push(X64Reg.RAX); x.Push(X64Reg.RCX); x.Push(X64Reg.RDX); x.Push(X64Reg.R8);
            load();
            x.MovReg32Imm32(X64Reg.R8, write ? 1 : 0);
            x.MovReg64Imm64(X64Reg.RAX, WatchRangeKeep);
            x.CallReg(X64Reg.RAX);
            x.Pop(X64Reg.R8); x.Pop(X64Reg.RDX); x.Pop(X64Reg.RCX); x.Pop(X64Reg.RAX);
            x.PatchRel32(idle, x.Position);
        }

        // The queued downloads' part of the test alone, before a transfer whose watch test has to
        // follow it (it learns how much it moved).
        internal static void EmitDownloadCheck(JITx86.X64Emitter x, Action load)
        {
            x.Push(X64Reg.RAX);
            x.MovReg64Imm64(X64Reg.RAX, (long)DmaActive);
            x.CmpMem8Imm8(X64Reg.RAX, 0, 0);
            x.Pop(X64Reg.RAX);
            int idle = x.JzRel32Placeholder();
            x.Push(X64Reg.RAX); x.Push(X64Reg.RCX); x.Push(X64Reg.RDX);
            load();
            x.MovReg64Imm64(X64Reg.RAX, TouchKeep);
            x.CallReg(X64Reg.RAX);
            x.Pop(X64Reg.RDX); x.Pop(X64Reg.RCX); x.Pop(X64Reg.RAX);
            x.PatchRel32(idle, x.Position);
        }

        internal enum DmaRoutine { Copy, ZeroFill, SequenceFill }

        // A transfer primitive behind the flag test: unchanged while no watch exists; else the
        // bytes it reads (copies) and writes go through WatchRange first, then it runs as is.
        //   Copy: RCX+RDX source, R8+R9 destination, [RSP+28h] bytes.
        //   ZeroFill: RCX+RDX destination, R8 bytes. SequenceFill: RCX+RDX, R9 qwords.
        internal static nint Hook(nint routine, DmaRoutine kind)
        {
            var x = new JITx86.X64Emitter();
            x.MovReg64Imm64(X64Reg.RAX, (long)DmaActive);
            x.CmpMem8Imm8(X64Reg.RAX, 0, 0);
            int watched = x.JnzRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RAX, routine);
            x.JmpReg(X64Reg.RAX);
            x.PatchRel32(watched, x.Position);
            x.Push(X64Reg.RCX); x.Push(X64Reg.RDX); x.Push(X64Reg.R8); x.Push(X64Reg.R9);
            x.SubRspImm32(40);
            // The saved arguments: R9 [RSP+40], R8 [RSP+48], RDX [RSP+56], RCX [RSP+64]; the
            // caller's stack arguments from [RSP+112].
            void Range(int baseSlot, int offsetSlot, bool write)
            {
                x.Mov64(X64Reg.RCX, X64Reg.RSP, baseSlot);
                x.Mov64(X64Reg.RAX, X64Reg.RSP, offsetSlot);
                x.Add64RegReg(X64Reg.RCX, X64Reg.RAX);
                x.MovReg32Imm32(X64Reg.R8, write ? 1 : 0);
                x.MovReg64Imm64(X64Reg.RAX, WatchRange);
                x.CallReg(X64Reg.RAX);
            }
            if (kind == DmaRoutine.Copy)
            {
                x.Mov64(X64Reg.RDX, X64Reg.RSP, 112);
                Range(64, 56, false);
                x.Mov64(X64Reg.RDX, X64Reg.RSP, 112);
                Range(48, 40, true);
            }
            else
            {
                x.Mov64(X64Reg.RDX, X64Reg.RSP, kind == DmaRoutine.ZeroFill ? 48 : 40);
                if (kind == DmaRoutine.SequenceFill) x.Shl64Imm(X64Reg.RDX, 3);
                Range(64, 56, true);
            }
            x.AddRspImm32(40);
            x.Pop(X64Reg.R9); x.Pop(X64Reg.R8); x.Pop(X64Reg.RDX); x.Pop(X64Reg.RCX);
            x.MovReg64Imm64(X64Reg.RAX, routine);
            x.JmpReg(X64Reg.RAX);
            return PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // Managed transfers (the same test, in C#): host range, bytes, direction.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static void DmaAccess(void* host, uint bytes, bool write)
        {
            if (*DmaActive != 0)
                ((delegate* unmanaged<void*, ulong, int, void>)WatchRange)(host, bytes, write ? 1 : 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static uint DmaRead32(uint* word)
        {
            if (*DmaActive != 0)
                ((delegate* unmanaged<void*, ulong, int, void>)WatchRange)(word, 4, 0);
            return *word;
        }

        // A DMA hit is pending: the console stops at the end of its slice (consumed). A CPU's
        // stop in the same slice took its place (and was reported): no second stop then.
        internal static bool TakeStopRequest()
        {
            if (Pool == null || *(int*)(Pool + StopRequestOffset) == 0) return false;
            *(int*)(Pool + StopRequestOffset) = 0;
            return *(int*)(Pool + HitPendingOffset) != 0 && *(int*)(Pool + HitCpuOffset) == -1;
        }

        // A new machine: its tables hold no watched page yet (the list stays).
        internal static void Rebind()
        {
            units.Clear();
            freeSlots.Clear();
            for (int i = SlotCount - 1; i >= SharedSlots; i--) freeSlots.Push(i);
            ResetStop();
            if (watches.Count != 0) dirty = true;
        }

        // The pool, allocated once at start-up by the JIT next to its tables (RBP reach).
        internal static void AllocatePool()
        {
            if (Pool != null) return;
            Pool = (byte*)PX86.PS2Emulator.Memory.Vu0NearMemory.Alloc(PoolBytes);
            *PoolCell = (long)Pool;
            *(long*)(Pool + AccessTestOffset) = BuildAccessTest();
            for (int shared = 0; shared < SharedSlots; shared++)
            {
                byte* slot = Pool + SlotsOffset + shared * SlotBytes;
                if (shared != 1) new Span<byte>(slot, WriteBitmaps).Fill(0xFF);
                if (shared != 0) new Span<byte>(slot + WriteBitmaps, WriteBitmaps).Fill(0xFF);
                *(int*)(slot + OriginalTypeOffset) = int.MinValue;
            }
            if (freeSlots.Count == 0 && units.Count == 0)
                for (int i = SlotCount - 1; i >= SharedSlots; i--) freeSlots.Push(i);
        }

        internal static IReadOnlyList<Watch> Snapshot()
        {
            lock (watchLock) return watches.ToArray();
        }

        // Any thread: the emulation thread applies the change before the EE next runs.
        internal static bool Add(Watch watch)
        {
            if (watch.Length == 0 || !watch.Read && !watch.Write) return false;
            lock (watchLock)
            {
                watches.RemoveAll(w => w.Id == watch.Id);
                watches.Add(watch);
            }
            dirty = true;
            return true;
        }

        internal static bool Remove(ulong id)
        {
            bool removed;
            lock (watchLock) removed = watches.RemoveAll(w => w.Id == id) != 0;
            if (removed) dirty = true;
            return removed;
        }

        internal static void Clear()
        {
            lock (watchLock)
            {
                if (watches.Count == 0) return;
                watches.Clear();
            }
            dirty = true;
        }

        // The watch an EE address names: its backing and offset as mapped now.
        internal static bool Resolve(EE.EE ee, uint address, out nint backing, out uint offset)
        {
            ref MapEntry entry = ref ee.tlb.table[address >> 12];
            backing = (nint)entry.mem32;
            offset = address - entry.vBase;
            return entry.mem32 != null && offset < entry.size;
        }

        // Emulation thread, the EE stopped: the watched pages and their bitmaps follow the list.
        internal static void Apply(EE.EE ee, IOP.IOP? iop)
        {
            if (!dirty || ee?.tlb?.table == null || Pool == null) return;
            PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
            dirty = false;
            Watch[] list;
            lock (watchLock) list = watches.ToArray();
            if (freeSlots.Count == 0 && units.Count == 0)
                for (int i = SlotCount - 1; i >= SharedSlots; i--) freeSlots.Push(i);

            // The pages the list covers, each with the byte ranges it reads and writes.
            Dictionary<(nint, uint), (List<(uint, uint)> Read, List<(uint, uint)> Write)> covered = new();
            foreach (Watch w in list)
                for (uint page = w.Offset >> 12; page <= (w.Offset + w.Length - 1) >> 12; page++)
                {
                    var key = (w.Backing, page);
                    if (!covered.TryGetValue(key, out var ranges)) covered[key] = ranges = (new(), new());
                    uint pageStart = page << 12;
                    var range = (Math.Max(w.Offset, pageStart) - pageStart, Math.Min(w.Offset + w.Length, pageStart + 4096) - pageStart);
                    if (w.Read) ranges.Read.Add(range);
                    if (w.Write) ranges.Write.Add(range);
                }

            MapEntry[][] tables = iop?.tlb?.table != null ? [ee.tlb.table, iop.tlb.table] : [ee.tlb.table];
            // A page some entry maps with a special type keeps its original type in a slot of its own.
            HashSet<(nint, uint)> special = new();
            foreach (MapEntry[] table in tables)
                for (int i = 0; i < table.Length; i++)
                {
                    ref MapEntry e = ref table[i];
                    if (e.mem32 == null || e.ramType <= TLB.RAM_TYPE_CACHED || e.ramType == TLB.RAM_TYPE_WATCH_CACHED || e.ramType == TLB.RAM_TYPE_WATCH_UNCACHED) continue;
                    uint offset = unchecked(((uint)i << 12) - e.vBase);
                    if (offset < e.size && covered.ContainsKey(((nint)e.mem32, offset >> 12))) special.Add(((nint)e.mem32, offset >> 12));
                }
            Dictionary<(nint, uint), int> wanted = new();                // the slot kind: shared 0-2, or -1
            foreach (var (key, ranges) in covered)
            {
                int read = Coverage(ranges.Read), write = Coverage(ranges.Write);
                wanted[key] = special.Contains(key) || read == 1 || write == 1 ? -1
                    : read == 2 && write == 2 ? 2 : read == 2 ? 0 : 1;
            }

            bool dropIop = false;
            foreach (var key in units.Keys.Where(k => !wanted.TryGetValue(k, out int kind)
                || (kind >= 0) != (units[k].Slot < SharedSlots) || (kind >= 0 && kind != units[k].Slot)).ToList())
            {
                dropIop |= Release(tables, units[key]);
                units.Remove(key);
            }
            Dictionary<(nint, uint), Unit> added = new();
            int unplaced = 0;
            foreach (var (key, kind) in wanted)
            {
                if (units.ContainsKey(key)) continue;
                if (kind < 0 && freeSlots.Count == 0) { unplaced++; continue; }
                added[key] = new Unit { Slot = kind >= 0 ? kind : freeSlots.Pop() };
            }
            if (unplaced != 0)
                Console.WriteLine($"[Debugger] Memory watches: {unplaced} partly watched pages over the {SlotCount - SharedSlots} slots are not watched.");
            if (added.Count != 0) dropIop |= Take(tables, added);
            foreach (var (key, unit) in added) units[key] = unit;
            foreach (var backing in DmaBackings)
                new Span<int>((int*)backing.Directory, (int)((backing.Size + 4095) / 4096)).Clear();
            foreach (var (key, unit) in units)
                foreach (var backing in DmaBackings)
                    if (key.Backing == backing.Base && key.Page < (backing.Size + 4095) / 4096)
                        ((int*)backing.Directory)[key.Page] = SlotsOffset + unit.Slot * SlotBytes;
            DmaActive[1] = (byte)(list.Length != 0 ? 1 : 0);
            GuardTransfers(null, null);

            // Every private slot's bitmaps from the whole list.
            foreach (var (key, unit) in units)
            {
                if (unit.Slot < SharedSlots) continue;
                byte* slot = Pool + SlotsOffset + unit.Slot * SlotBytes;
                new Span<byte>(slot, OriginalTypeOffset).Clear();
                uint pageStart = key.Page << 12;
                foreach (Watch w in list)
                {
                    if (w.Backing != key.Backing) continue;
                    uint first = Math.Max(w.Offset, pageStart), end = Math.Min(w.Offset + w.Length, pageStart + 4096);
                    for (uint at = first; at < end; at++)
                    {
                        uint b = at - pageStart;
                        for (int width = 0; width < 5; width++)
                        {
                            uint unitStart = b & ~((1u << width) - 1);
                            if (w.Read) slot[width * BitmapBytes + (unitStart >> 3)] |= (byte)(1 << (int)(unitStart & 7));
                            if (w.Write) slot[WriteBitmaps + width * BitmapBytes + (unitStart >> 3)] |= (byte)(1 << (int)(unitStart & 7));
                        }
                    }
                }
            }
            *(ulong*)(Pool + ResumeOffset) = 0;
            *(int*)(Pool + StopRequestOffset) = 0;                   // a transfer's hit under the old list

            // IOP code that addresses a page whose watch changed by a constant recompiles.
            if (dropIop && iop != null)
            {
                iop.ResetCache(iop.IOP_RAM_JitCache);
                iop.ResetCache(iop.IOP_ROM0_JitCache);
                Array.Clear(IopConstantPages);
            }
        }

        // 0 none of the page, 2 all of it, 1 part of it.
        private static int Coverage(List<(uint Start, uint End)> ranges)
        {
            if (ranges.Count == 0) return 0;
            ranges.Sort();
            uint total = 0, reach = 0;
            foreach (var (start, end) in ranges)
            {
                uint from = Math.Max(start, reach);
                if (end > from) { total += end - from; reach = end; }
            }
            return total == 4096 ? 2 : total == 0 ? 0 : 1;
        }

        // Every MapEntry mapping a newly watched page becomes watched (one pass over each table).
        // True when an IOP page compiled by constant address is among them.
        private static bool Take(MapEntry[][] tables, Dictionary<(nint, uint), Unit> added)
        {
            bool constantPage = false;
            HashSet<nint> backings = new(added.Keys.Select(k => k.Item1));
            foreach (Unit unit in added.Values)
                *(int*)(Pool + SlotsOffset + unit.Slot * SlotBytes + OriginalTypeOffset) = int.MinValue;
            for (int t = 0; t < tables.Length; t++)
            {
                MapEntry[] table = tables[t];
                for (int i = 0; i < table.Length; i++)
                {
                    ref MapEntry e = ref table[i];
                    if (e.mem32 == null || !backings.Contains((nint)e.mem32) || e.ramType >= TLB.RAM_TYPE_WATCH_CACHED) continue;
                    uint offset = unchecked(((uint)i << 12) - e.vBase);
                    if (offset >= e.size || !added.TryGetValue(((nint)e.mem32, offset >> 12), out Unit? unit)) continue;
                    int slotOffset = SlotsOffset + unit.Slot * SlotBytes;
                    unit.Entries.Add((t, i, e.ramType));
                    if (e.ramType > TLB.RAM_TYPE_CACHED) *(int*)(Pool + slotOffset + OriginalTypeOffset) = e.ramType;
                    e.ramType = e.ramType == TLB.RAM_TYPE_CACHED ? TLB.RAM_TYPE_WATCH_CACHED
                        : e.ramType == TLB.RAM_TYPE_UNCACHED ? TLB.RAM_TYPE_WATCH_UNCACHED : TLB.RAM_TYPE_WATCH_SPECIAL;
                    e.watchSlot = slotOffset;
                    if (t == 0)
                    {
                        if (JitEE.FastLoadTable != null) JitEE.FastLoadTable[i] = 0;
                        if (JitEE.FastStoreTable != null) JitEE.FastStoreTable[i] = 0;
                    }
                    else constantPage |= IopConstantPages[i] != 0;
                }
            }
            return constantPage;
        }

        private static bool Release(MapEntry[][] tables, Unit unit)
        {
            bool constantPage = false;
            foreach (var (t, page, type) in unit.Entries)
            {
                if (t >= tables.Length) continue;
                ref MapEntry e = ref tables[t][page];
                e.ramType = type;
                e.watchSlot = 0;
                if (t == 0)
                {
                    if (JitEE.FastLoadTable != null) JitEE.FastLoadTable[page] = JitEE.FastLoadEntryFor(tables[0], page);
                    if (JitEE.FastStoreTable != null) JitEE.FastStoreTable[page] = JitEE.FastStoreEntryFor(tables[0], page);
                }
                else constantPage |= IopConstantPages[page] != 0;
            }
            if (unit.Slot >= SharedSlots) freeSlots.Push(unit.Slot);
            return constantPage;
        }

        // A watched page's type before it was watched.
        internal static int OriginalType(ref MapEntry entry) => entry.ramType switch
        {
            TLB.RAM_TYPE_WATCH_CACHED or TLB.RAM_TYPE_DOWNLOAD or TLB.RAM_TYPE_CACHED => TLB.RAM_TYPE_CACHED,
            TLB.RAM_TYPE_WATCH_UNCACHED => TLB.RAM_TYPE_UNCACHED,
            _ => *(int*)(Pool + entry.watchSlot + OriginalTypeOffset)
        };

        // The managed accessors' test of an access to a watched page: 0 to go on (a miss, or the
        // resumed stop's access), else the stop (EE.BreakPointOperation), recorded for the
        // debugger. bytes = the access width (a merge access its aligned unit).
        internal static int Check(ref MapEntry entry, uint pAddr, int bytes, bool write, int cpu)
        {
            if (entry.ramType == TLB.RAM_TYPE_DOWNLOAD)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.TouchDownloads(entry.mem8 + pAddr, (ulong)bytes);
                return 0;
            }
            uint offset = pAddr & 0xFFF;
            byte* bitmap = Pool + entry.watchSlot + (write ? WriteBitmaps : 0);
            bool hit = false;
            for (uint b = offset; b < offset + (uint)bytes && b < 4096; b++)
                hit |= (bitmap[b >> 3] & (1 << (int)(b & 7))) != 0;
            if (!hit) return 0;
            ulong host = (ulong)entry.mem8 + pAddr;
            ulong* resume = (ulong*)(Pool + ResumeOffset);
            if (*resume == host)
            {
                *resume = 0;
                return 0;
            }
            *resume = host;
            *(ulong*)(Pool + HitHostOffset) = host;
            *(int*)(Pool + HitKindOffset) = write ? 2 : 1;
            *(int*)(Pool + HitBytesOffset) = bytes;
            *(int*)(Pool + HitCpuOffset) = cpu;
            *(int*)(Pool + HitPendingOffset) = 1;
            return cpu == 1 ? IOP.IOP.BreakPointOperation : EE.EE.BreakPointOperation;
        }

        // The hit the console is stopped on (until the EE runs again): the watch it falls in,
        // the access's address by that watch's own space, its width and direction.
        internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
        {
            watch = default; address = 0; bytes = 0; write = false; cpu = -1;
            if (Pool == null || *(int*)(Pool + HitPendingOffset) == 0) return false;
            cpu = *(int*)(Pool + HitCpuOffset);
            ulong host = *(ulong*)(Pool + HitHostOffset);
            bytes = *(int*)(Pool + HitBytesOffset);
            write = *(int*)(Pool + HitKindOffset) == 2;
            lock (watchLock)
                foreach (Watch w in watches)
                {
                    ulong start = (ulong)w.Backing + w.Offset;
                    if (host + (ulong)bytes > start && host < start + w.Length)
                    {
                        watch = w;
                        address = w.Address + (host - start); // before the watch, when a wide access starts there
                        return true;
                    }
                }
            return true; // the watch has gone since: none
        }

        // The EE runs again: the stop it reported is over.
        internal static void ClearHit()
        {
            if (Pool != null) *(int*)(Pool + HitPendingOffset) = 0;
        }

        // A launch or state load: no access is mid-stop any more.
        internal static void ResetStop()
        {
            if (Pool == null) return;
            *(ulong*)(Pool + ResumeOffset) = 0;
            *(int*)(Pool + HitPendingOffset) = 0;
            *(int*)(Pool + StopRequestOffset) = 0;
        }

        // The widths an access names (JIT width codes): a merge access its aligned unit.
        internal static int AccessBytes(int bits) => bits switch
        {
            8 or 9 => 1, 16 or 17 => 2, 32 or 33 or -32 or -33 => 4, 64 or -64 or -65 => 8, _ => 16
        };
    }
}
