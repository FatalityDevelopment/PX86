using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The hardware event queue, as native code: the binary min-heap ordered by
    //  (DueTick, Sequence), its tick and sequence counters, scheduling and the advance's
    //  dispatch. The header and heap are blittable and hold no code addresses: an event
    //  is (due, sequence, kind, state), its kind an index into KindTable, the native
    //  handlers' entry points (called with the event's state, by the advance or in-line
    //  for a zero delay). Kind 0 is an event of a device still in managed code, its state
    //  its slot in HardwareEventScheduler's callback table: the advance returns that slot,
    //  the managed side runs the callback and continues the advance. One heap and one
    //  sequence counter serve both, so the order of events never depends on the side.
    //
    //  Entries (Win64):
    //    void Push(ulong delay, long kind, ulong state)       delay > 0
    //    void Schedule(ulong delay, long kind, ulong state)   a native kind; 0 runs it now
    //    long AdvanceTick()   Tick + 1, then dispatch; returns 0 when done, or a managed
    //                         event's slot + 1 (its entry already popped)
    //    long Continue()      the dispatch again, without moving the tick
    // ======================================================================================
    internal static unsafe class EventQueueNative
    {
        [StructLayout(LayoutKind.Explicit)]
        internal struct Header
        {
            [FieldOffset(0x00)] public ulong Tick;
            [FieldOffset(0x08)] public ulong NextSequence;
            [FieldOffset(0x10)] public int Count;
            [FieldOffset(0x18)] public ulong Heap;          // Entry*
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        internal struct Entry
        {
            [FieldOffset(0x00)] public ulong DueTick;
            [FieldOffset(0x08)] public ulong Sequence;
            [FieldOffset(0x10)] public long Kind;           // KindTable index; 0: a managed slot
            [FieldOffset(0x18)] public ulong State;
        }

        internal const int Capacity = 1 << 16;
        private const int HTick = 0x00, HNextSequence = 0x08, HCount = 0x10, HHeap = 0x18;

        internal static readonly Header* Ptr = (Header*)NativeMemory.AllocZeroed((nuint)sizeof(Header));
        internal static readonly Entry* Heap = (Entry*)NativeMemory.AllocZeroed(Capacity, (nuint)sizeof(Entry));
        // Native event kinds' handlers, by kind (entry 0 unused: managed). Registered once
        // at setup by each native device; the ids are part of the save format.
        internal const int MaxKinds = 64;
        internal static readonly long* KindTable = (long*)NativeMemory.AllocZeroed(MaxKinds, 8);

        internal static void RegisterKind(int kind, long handler)
        {
            if (kind <= 0 || kind >= MaxKinds)
                throw new ArgumentOutOfRangeException(nameof(kind));
            KindTable[kind] = handler;
        }

        internal static delegate* unmanaged[SuppressGCTransition]<ulong, long, ulong, void> Push;
        // Native handlers may reach managed device code (the DMAC's resume runs a managed
        // device's handler): the dispatch is entered with the GC transition.
        internal static delegate* unmanaged<long> AdvanceTick;
        internal static delegate* unmanaged<long> Continue;
        // For emitted devices: schedule a native handler.
        internal static long ScheduleEntry, PushEntry;

        static EventQueueNative()
        {
            Ptr->Heap = (ulong)Heap;
            Build();
        }

        internal static void EnsureBuilt() { }

        private static void Build()
        {
            var x = new X64Emitter();

            // ---- Push(RCX delay, RDX handler, R8 state) ----
            // Sift up from the new last slot: R9 = heap, R10 = index, the item in
            // RAX (due), R11 (sequence), RDX (handler), R8 (state).
            int ePush = x.Position;
            x.Vzeroupper();
            x.MovReg64Imm64(R9, (long)Ptr);
            x.Mov64(RAX, R9, HTick);
            x.Add64RegReg(RAX, RCX);                                     // due
            x.Mov64(R11, R9, HNextSequence);
            x.Add64Imm(R11, 1);
            x.MovMem64(R9, HNextSequence, R11);                          // ++NextSequence
            x.Movsxd64FromMem32(R10, R9, HCount);
            x.Mov32(RCX, R9, HCount);
            x.Add32Imm(RCX, 1);
            x.MovMem32(R9, HCount, RCX);
            x.MovReg64Imm64(R9, (long)Heap);
            int up = x.Position;
            x.Test64RegReg(R10, R10);
            int place = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, R10);
            x.Add64Imm(RCX, -1);
            x.Shr64Imm(RCX, 1);                                          // parent
            x.Push(RBX);
            x.MovReg64Reg64(RBX, RCX);
            x.Shl64Imm(RBX, 5);
            x.Add64RegReg(RBX, R9);                                      // &heap[parent]
            // item before parent? due < p.due || (due == p.due && seq < p.seq)
            x.Cmp64(RAX, RBX, 0);
            int before = x.JbRel32Placeholder();
            int notBefore = x.JaRel32Placeholder();
            x.Cmp64(R11, RBX, 8);
            int notBefore2 = x.JaeRel32Placeholder();
            x.PatchRel32(before, x.Position);
            // heap[index] = heap[parent]
            x.Push(RSI);
            x.MovReg64Reg64(RSI, R10);
            x.Shl64Imm(RSI, 5);
            x.Add64RegReg(RSI, R9);
            x.MovdquLoad(0, RBX, 0);
            x.MovdquStore(RSI, 0, 0);
            x.MovdquLoad(0, RBX, 16);
            x.MovdquStore(RSI, 16, 0);
            x.Pop(RSI);
            x.Pop(RBX);
            x.MovReg64Reg64(R10, RCX);
            x.PatchRel32(x.JmpRel32Placeholder(), up);
            x.PatchRel32(notBefore, x.Position);
            x.PatchRel32(notBefore2, x.Position);
            x.Pop(RBX);
            x.PatchRel32(place, x.Position);
            x.Shl64Imm(R10, 5);
            x.Add64RegReg(R10, R9);
            x.MovMem64(R10, 0, RAX);
            x.MovMem64(R10, 8, R11);
            x.MovMem64(R10, 16, RDX);
            x.MovMem64(R10, 24, R8);
            x.Ret();

            // ---- Schedule(RCX delay, RDX handler, R8 state): 0 runs the handler now ----
            int eSchedule = x.Position;
            x.Test64RegReg(RCX, RCX);
            x.PatchRel32(x.JnzRel32Placeholder(), ePush);
            x.MovReg64Reg64(RCX, R8);
            x.MovReg64Imm64(RAX, (long)KindTable);
            x.Mov64BaseIndexScale8(RAX, RAX, RDX);
            x.JmpReg(RAX);

            // ---- the dispatch: pop every due event; a native one is called, a managed one
            // returned (slot + 1). ----
            int eAdvance = x.Position;
            x.MovReg64Imm64(R9, (long)Ptr);
            x.Mov64(RAX, R9, HTick);
            x.Add64Imm(RAX, 1);
            x.MovMem64(R9, HTick, RAX);
            int eContinue = x.Position;
            x.Vzeroupper();
            x.SubRspImm32(0x28);
            int loop = x.Position;
            x.MovReg64Imm64(R9, (long)Ptr);
            x.CmpMem32Imm8(R9, HCount, 0);
            int empty = x.JeRel32Placeholder();
            x.MovReg64Imm64(R10, (long)Heap);
            x.Mov64(RAX, R10, 0);
            x.Cmp64(RAX, R9, HTick);
            int notDue = x.JaRel32Placeholder();
            // Pop the minimum into the stack slots [rsp+0x10] handler, [rsp+0x18] state.
            x.Mov64(RAX, R10, 16);
            x.MovMem64(X64Reg.RSP, 0x10, RAX);
            x.Mov64(RAX, R10, 24);
            x.MovMem64(X64Reg.RSP, 0x18, RAX);
            x.Mov32(RCX, R9, HCount);
            x.Sub32Imm(RCX, 1);
            x.MovMem32(R9, HCount, RCX);
            x.Test32RegReg(RCX, RCX);
            int popped = x.JzRel32Placeholder();
            EmitSiftDown(x);
            x.PatchRel32(popped, x.Position);
            x.Mov64(RAX, X64Reg.RSP, 0x10);
            x.Test64RegReg(RAX, RAX);
            int managed = x.JzRel32Placeholder();
            x.Mov64(RCX, X64Reg.RSP, 0x18);
            x.MovReg64Imm64(RDX, (long)KindTable);
            x.Mov64BaseIndexScale8(RAX, RDX, RAX);
            x.CallReg(RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(managed, x.Position);
            x.Mov64(RAX, X64Reg.RSP, 0x18);
            x.Add64Imm(RAX, 1);
            x.AddRspImm32(0x28);
            x.Ret();
            x.PatchRel32(empty, x.Position);
            x.PatchRel32(notDue, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.AddRspImm32(0x28);
            x.Ret();

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "event queue",
                new[] { "push", "schedule", "advance", "continue" }, new[] { ePush, eSchedule, eAdvance, eContinue });
            long b = (long)code;
            Push = (delegate* unmanaged[SuppressGCTransition]<ulong, long, ulong, void>)(b + ePush);
            AdvanceTick = (delegate* unmanaged<long>)(b + eAdvance);
            Continue = (delegate* unmanaged<long>)(b + eContinue);
            ScheduleEntry = b + eSchedule;
            PushEntry = b + ePush;
        }

        // The last entry (RCX = the new count, its index) moved to the root and sifted down.
        // R9 = the header, R10 = the heap. Uses RAX, RCX, RDX, R8, R11 and spills RBX/RSI/RDI.
        private static void EmitSiftDown(X64Emitter x)
        {
            x.Push(RBX);
            x.Push(RSI);
            x.Push(RDI);
            // tail = heap[count] (RCX = count after the decrement)
            x.MovReg64Reg64(RSI, RCX);
            x.Shl64Imm(RSI, 5);
            x.Add64RegReg(RSI, R10);
            x.MovdquLoad(1, RSI, 0);                                     // xmm1 = tail (due, seq)
            x.MovdquLoad(2, RSI, 16);                                    // xmm2 = tail (handler, state)
            x.Mov64(RBX, RSI, 0);                                        // tail due
            x.Mov64(RDI, RSI, 8);                                        // tail sequence
            x.MovReg64Reg64(R8, RCX);                                    // n = count
            x.MovReg64Reg64(R11, R8);
            x.Shr64Imm(R11, 1);                                          // half
            x.Xor32RegReg(RDX, RDX);                                     // index
            int loop = x.Position;
            x.Cmp64RegReg(RDX, R11);
            int done = x.JaeRel32Placeholder();
            x.MovReg64Reg64(RCX, RDX);
            x.Shl64Imm(RCX, 1);
            x.Add64Imm(RCX, 1);                                          // left
            // child = right < n && right before left ? right : left
            x.MovReg64Reg64(RAX, RCX);
            x.Add64Imm(RAX, 1);                                          // right
            x.Cmp64RegReg(RAX, R8);
            int useLeft = x.JaeRel32Placeholder();
            x.Push(RCX);
            x.Push(RAX);
            x.Shl64Imm(RCX, 5);
            x.Add64RegReg(RCX, R10);                                     // &left
            x.Shl64Imm(RAX, 5);
            x.Add64RegReg(RAX, R10);                                     // &right
            x.Mov64(RSI, RAX, 0);
            x.Cmp64(RSI, RCX, 0);
            int rightFirst = x.JbRel32Placeholder();
            int leftFirst = x.JaRel32Placeholder();
            x.Mov64(RSI, RAX, 8);
            x.Cmp64(RSI, RCX, 8);
            int leftFirst2 = x.JaeRel32Placeholder();
            x.PatchRel32(rightFirst, x.Position);
            x.Pop(RAX);
            x.Pop(RCX);
            x.MovReg64Reg64(RCX, RAX);
            int haveChild = x.JmpRel32Placeholder();
            x.PatchRel32(leftFirst, x.Position);
            x.PatchRel32(leftFirst2, x.Position);
            x.Pop(RAX);
            x.Pop(RCX);
            x.PatchRel32(useLeft, x.Position);
            x.PatchRel32(haveChild, x.Position);
            // RCX = child. child before tail? else stop.
            x.MovReg64Reg64(RAX, RCX);
            x.Shl64Imm(RAX, 5);
            x.Add64RegReg(RAX, R10);                                     // &child
            x.Cmp64(RBX, RAX, 0);                                        // tail.due vs child.due
            int childFirst = x.JaRel32Placeholder();
            int stop = x.JbRel32Placeholder();
            x.Cmp64(RDI, RAX, 8);
            int stop2 = x.JbeRel32Placeholder();
            x.PatchRel32(childFirst, x.Position);
            // heap[index] = heap[child]; index = child
            x.MovReg64Reg64(RSI, RDX);
            x.Shl64Imm(RSI, 5);
            x.Add64RegReg(RSI, R10);
            x.MovdquLoad(0, RAX, 0);
            x.MovdquStore(RSI, 0, 0);
            x.MovdquLoad(0, RAX, 16);
            x.MovdquStore(RSI, 16, 0);
            x.MovReg64Reg64(RDX, RCX);
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(done, x.Position);
            x.PatchRel32(stop, x.Position);
            x.PatchRel32(stop2, x.Position);
            // heap[index] = tail
            x.Shl64Imm(RDX, 5);
            x.Add64RegReg(RDX, R10);
            x.MovdquStore(RDX, 0, 1);
            x.MovdquStore(RDX, 16, 2);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
        }
    }
}
