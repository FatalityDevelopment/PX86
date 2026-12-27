using System;
using System.Collections.Generic;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    // Shared slow-path handlers. They hold the rarely executed cases of an
    // operation (device registers, misalignment, MMU misses, stores to pages
    // holding compiled code, the GX gather latch) ONCE, at the start of the
    // code arena, instead of a copy per compiled instruction. An ordinary RAM
    // access never reaches them: the inline fast path falls through. A slow
    // case jumps here from a 3-instruction stub (R11 = metadata, R10 = the
    // instruction's continuation, JMP); the handler returns with JMP [R10'].
    //
    // Metadata: [63:32] guest PC, [31:23] instructions retired before the op
    // in its CFG section, [22:18] RA, [17] update form, [16] store,
    // [15:8] access code, [4:0] GPR.
    public sealed unsafe partial class X64Emitter
    {
        internal const int HandlerIntegerMemory = 0, HandlerFloatingMemory = 1, HandlerQuantizedLoad = 2,
            HandlerQuantizedStore = 3, HandlerFault = 4, HandlerModeSwitch = 5,
            // Shared cold bodies (formerly one copy per block); R9/R10 or
            // ColdContinuation carry the return as before.
            HandlerCodeInvalidate = 6, HandlerColdMmuRead = 7, HandlerColdMmuWrite = 8, HandlerFpMerge = 9,
            HandlerFpClass = 10, HandlerFpStatus = 11, HandlerStoreSingle = 12, HandlerLoadSingle = 13,
            HandlerLoadSinglePse = 14, HandlerFpCompareNaN = 15,
            HandlerChainLink = 16,      // not a handler: the chain link (absolute)
            HandlerChainResolve = 17,   // not a handler: the chain's resolve link
            HandlerSlotMiss = 18, HandlerCount = 22;

        internal static ulong SlowMetadata(uint pc, int retired, int bits, int reg, bool store, bool update, int ra) =>
            ((ulong)pc << 32) | ((ulong)(uint)retired << 23) | ((ulong)(uint)(ra & 31) << 18) |
            (update ? 1ul << 17 : 0) | (store ? 1ul << 16 : 0) | ((ulong)(byte)bits << 8) | (uint)(reg & 31);

        internal static readonly int HandlerContinuationOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerContinuation));
        internal static readonly int HandlerMetaOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerMeta));
        internal static readonly int HandlerEAOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerEA));
        internal static readonly int HandlerWidthOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerWidth));
        internal static readonly int HandlerFprOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerFpr));
        internal static readonly int HandlerRunSuspendedOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerRunSuspended));
        internal static readonly int HandlerFprfSuspendedOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerFprfSuspended));
        internal static readonly int StoreMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->StoreMap));
        internal static readonly int ReservedStoreMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->ReservedStoreMap));
        // R14 = [StoreMap] = WriteMap, after a native reservation clear.
        private void EmitRestoreStoreMap()
        {
            Bytes(0x4c, 0x8b, 0xb3); Dword(JITx86_Gekko.WriteMapOffset);
            Bytes(0x4c, 0x89, 0xb3); Dword(StoreMapOffset);
        }
        internal static readonly int TbSyncOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->TbSyncCycles));
        internal static readonly int RealSliceEndOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->RealSliceEnd));
        // RAX = TB ticks since the last sync: (phase + Cycles + retiredBefore - TbSync) / 12
        // (the operand is below 2^32 within a slice; exact reciprocal). RDX clobbered.
        private void EmitElapsedTicks(int retiredBefore)
        {
            // A read inside a section sees its preceding instructions even
            // though their cycles retire together at the section boundary.
            if (retiredBefore == 0) Bytes(0x48, 0x89, 0xf8); // mov rax,rdi
            else if (retiredBefore <= 127) Bytes(0x48, 0x8d, 0x47, (byte)retiredBefore);
            else { Bytes(0x48, 0x8d, 0x87); Dword(retiredBefore); } // lea rax,[rdi+prefix]
            Bytes(0x48, 0x2b, 0x83); Dword(TbSyncOffset);
            Bytes(0x0f, 0xb6, 0x93); Dword(JITx86_Gekko.Layout.TimeBasePhase);
            Bytes(0x01, 0xd0);                                       // add eax,edx
            Bytes(0xba); Dword(unchecked((int)0xAAAAAAABu));
            Bytes(0x48, 0x0f, 0xaf, 0xc2);                           // imul rax,rdx
            Bytes(0x48, 0xc1, 0xe8, 35);                             // shr rax,35
        }
        private void EmitReadTimeBase(int spr, int retiredBefore)
        {
            EmitElapsedTicks(retiredBefore);
            Bytes(0x48, 0x03, 0x83); Dword(JITx86_Gekko.Layout.TimeBase);
            if (spr == 269) Bytes(0x48, 0xc1, 0xe8, 32);
        }
        internal static readonly int CrFieldBitsOffset = StateOffset(p => (nint)(((Gekko.RuntimeState*)p)->CrFieldBits));
        internal static readonly int CrFieldsOffset = StateOffset(p => (nint)(((Gekko.RuntimeState*)p)->CrFields));
        private static int CrFieldOffset(int field) => CrFieldsOffset + 7 - field;
        // Set by the block compiler: this block compiles compares/record forms
        // without XER.SO (head guard emitted by EmitSoGuard).
        internal bool SoAssumed;
        public void EmitSoGuard(uint pc)
        {
            if (!SoAssumed) return;
            EmitCompileModeGuard(0x81, (160 + Gekko.XER) * 4, unchecked((int)0x80000000), 0x85,
                JITx86_Gekko.ModeSo, pc, 0);
        }
        private const int CrLt = 0, CrGt = 1, CrEq = 2;
        // cmov<cc> edx,[rbx+CrFieldBits[bit]]
        private void CmovCrBit(byte cc, int bit) { Bytes(0x0f, cc); RbxOperand(2, CrFieldBitsOffset + bit * 4); }
        private void StoreCrFieldDl(int field) { Byte(0x88); RbxOperand(2, CrFieldOffset(field)); }
        private void StoreCrFieldAl(int field) { Byte(0x88); RbxOperand(0, CrFieldOffset(field)); }
        private void LoadCrFieldEax(int field) { Bytes(0x0f, 0xb6); RbxOperand(0, CrFieldOffset(field)); }
        private void LoadCrFieldEdx(int field) { Bytes(0x0f, 0xb6); RbxOperand(2, CrFieldOffset(field)); }
        // EAX = CR from its fields, and back. RDX is clobbered.
        private void JoinCrEax()
        {
            Bytes(0x48, 0x8b); RbxOperand(0, CrFieldsOffset);
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xea, 4, 0x48, 0x09, 0xd0);   // rax |= rax >> 4
            Bytes(0x48, 0xba); Qword(0x00ff00ff00ff00ff);
            Bytes(0x48, 0x21, 0xd0);
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xea, 8, 0x48, 0x09, 0xd0);
            Bytes(0x48, 0xba); Qword(0x0000ffff0000ffff);
            Bytes(0x48, 0x21, 0xd0);
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xea, 16, 0x09, 0xd0);
        }
        private void SplitCrEax()
        {
            Bytes(0x89, 0xc0);                                                // zero extend
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xe2, 16, 0x48, 0x09, 0xd0);  // rax |= rax << 16
            Bytes(0x48, 0xba); Qword(0x0000ffff0000ffff);
            Bytes(0x48, 0x21, 0xd0);
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xe2, 8, 0x48, 0x09, 0xd0);
            Bytes(0x48, 0xba); Qword(0x00ff00ff00ff00ff);
            Bytes(0x48, 0x21, 0xd0);
            Bytes(0x48, 0x89, 0xc2, 0x48, 0xc1, 0xe2, 4, 0x48, 0x09, 0xd0);
            Bytes(0x48, 0xba); Qword(0x0f0f0f0f0f0f0f0f);
            Bytes(0x48, 0x21, 0xd0);
            Bytes(0x48, 0x89); RbxOperand(0, CrFieldsOffset);
        }
        // Between the bank's CR, which managed code sees, and the fields. RCX = the bank.
        private void EmitPublishCr()
        {
            RestoreRegisterBank();
            JoinCrEax();
            Bytes(0x89, 0x81); Dword(1200 * 4);
        }
        private void EmitTakeCr()
        {
            RestoreRegisterBank();
            Bytes(0x8b, 0x81); Dword(1200 * 4);
            SplitCrEax();
        }
        // ModRM (+disp) of [rbx+offset] with the given reg field: disp8 when it fits.
        // JITx86_Gekko.PlainMmioReadsPointer kinds; the HW_REGS backing index.
        internal const byte PlainMmioHalf = 1, PlainMmioWord = 2, PlainMmioSwapped = 4, PlainMmioBacking = 2;
        private void RbxOperand(int reg, int offset)
        {
            if (offset is >= -128 and <= 127) { Byte((byte)(0x43 | (reg & 7) << 3)); Byte((byte)offset); }
            else { Byte((byte)(0x83 | (reg & 7) << 3)); Dword(offset); }
        }
        private readonly List<int> handlerFaultEdges = new(), handlerCodeExitEdges = new();

        // Block side: rel32 jumps to handlers, patched once the block has its
        // executable address (the handlers live in the same arena).
        private readonly List<(int At, int Handler)> handlerJumps = new();
        internal IReadOnlyList<(int At, int Handler)> HandlerJumps => handlerJumps;
        private void JumpToHandler(int handler)
        {
            Byte(0xe9);
            handlerJumps.Add((length, handler));
            Dword(0);
        }
        // Jcc rel32 to a handler (or the chain), patched like JumpToHandler.
        private void NearToHandler(byte cc, int handler)
        {
            Byte(0x0f); Byte(cc);
            handlerJumps.Add((length, handler));
            Dword(0);
        }
        internal static readonly int HandlerPCOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->HandlerPC));
        // Per site: lea r11,[rip+record]; jmp handler. The 16-byte record
        // (metadata, continuation relative to the record) is data appended
        // after the block's code by FinishCode, not executed.
        private readonly List<(int DispAt, ulong Meta, int Continuation, int Access, byte Coded)> slowRecords = new();
        private void EmitSlowStub(ulong metadata, int continuation, int handler)
        {
            Bytes(0x4c, 0x8d, 0x1d); int at = length; Dword(0);      // lea r11,[rip+record]
            slowRecords.Add((at, metadata, continuation, 0, 0));
            JumpToHandler(handler + HandlerCount);
        }
        internal int CodeBytes => slowRecords.Count == 0 ? length : ((length + 7) & ~7) + slowRecords.Count * 16;
        // split: how much farther the rare part lies from the block than in the buffer.
        internal ReadOnlySpan<byte> FinishCode(int split = 0)
        {
            foreach (var (at, target) in coldLinks)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at), target - at - 4 + (at < ColdAt ? split : -split));
            if (slowRecords.Count == 0) return Code;
            int recordsAt = (length + 7) & ~7;
            int end = recordsAt + slowRecords.Count * 16;
            if (code.Length < end) Array.Resize(ref code, Math.Max(code.Length * 2, end));
            for (int i = length; i < recordsAt; i++) code[i] = 0xcc;
            for (int i = 0; i < slowRecords.Count; i++)
            {
                var (at, meta, continuation, access, coded) = slowRecords[i];
                int record = recordsAt + i * 16;
                BitConverter.TryWriteBytes(code.AsSpan(at), record - (at + 4) + (at < ColdAt ? split : 0));
                BitConverter.TryWriteBytes(code.AsSpan(record), meta);
                BitConverter.TryWriteBytes(code.AsSpan(record + 8), continuation - record - (continuation < ColdAt ? split : 0));
                BitConverter.TryWriteBytes(code.AsSpan(record + 12), (access - record) << 8 | coded);
            }
            return code.AsSpan(0, end);
        }
        // Handler prefixes: the record entry loads R10/R11 from the record, then
        // (like a direct R11/R10 entry) sets HandlerPC.
        private void EmitHandlerEntries(int[] entry, int handler)
        {
            entry[handler + HandlerCount] = length;
            Bytes(0x4d, 0x63, 0x4b, 0x08);                           // movsxd r9,[r11+8]
            Bytes(0x4f, 0x8d, 0x14, 0x0b);                           // lea r10,[r11+r9]: continuation
            Bytes(0x4d, 0x8b, 0x1b);                                 // mov r11,[r11]: metadata
            entry[handler] = length;
            Bytes(0x4d, 0x89, 0xd9); Bytes(0x49, 0xc1, 0xe9, 32);    // r9 = PC (EAX is preserved)
            Bytes(0x44, 0x89, 0x8b); Dword(HandlerPCOffset);
        }

        internal int[] EmitSlowHandlers()
        {
            RelativeChainLink = true;
            int[] entry = new int[2 * HandlerCount];
            EmitHandlerEntries(entry, HandlerIntegerMemory);
            EmitIntegerMemoryHandler();
            EmitHandlerEntries(entry, HandlerFloatingMemory);
            EmitFloatingMemoryHandler();
            EmitHandlerEntries(entry, HandlerQuantizedLoad);
            EmitQuantizedHandler(false);
            EmitHandlerEntries(entry, HandlerQuantizedStore);
            EmitQuantizedHandler(true);
            entry[HandlerFault] = entry[HandlerFault + HandlerCount] = length;
            EmitFaultHandler();
            entry[HandlerModeSwitch] = entry[HandlerModeSwitch + HandlerCount] = length;
            EmitModeSwitchHandler();
            EmitHandlerExits();
            void Shared(int handler, Action body)
            {
                entry[handler] = entry[handler + HandlerCount] = length;
                body();
            }
            Shared(HandlerCodeInvalidate, EmitCodeInvalidateHandler);
            Shared(HandlerColdMmuRead, () => EmitColdMMU(false));
            Shared(HandlerColdMmuWrite, () => EmitColdMMU(true));
            Shared(HandlerFpMerge, EmitFpMergeHandler);
            Shared(HandlerFpClass, EmitFpClassHandler);
            Shared(HandlerFpStatus, EmitFpStatusHandler);
            Shared(HandlerStoreSingle, EmitStoreSingleHandler);
            Shared(HandlerLoadSingle, () => EmitLoadSingleHandler(false));
            Shared(HandlerLoadSinglePse, () => EmitLoadSingleHandler(true));
            for (int kind = HandlerIntegerMemory; kind <= HandlerQuantizedStore; kind++)
            {
                entry[HandlerSlotMiss + kind] = entry[HandlerSlotMiss + kind + HandlerCount] = length;
                EmitSlotMissHandler(kind, entry[kind + HandlerCount]);
            }
            EmitHandlerEntries(entry, HandlerFpCompareNaN);
            EmitFpCompareNaNHandler();
            FinishDeferredStubs();
            EmitQuantConstantTable();
            foreach (var (at, offset) in constantRefs) Patch(at, QuantTableOffset + offset);
            // Handler code reaching another handler (faults) links internally.
            // Jumps to the chain link stay in HandlerJumps for absolute patching.
            foreach (var (at, handler) in handlerJumps)
                if (handler != HandlerChainLink) Patch(at, entry[handler]);
            handlerJumps.RemoveAll(jump => jump.Handler != HandlerChainLink);
            return entry;
        }

        // A slot group member without a shared translation (EDX = EA, R11 = its
        // record): R10 for its access alone and the page stamp of a store, or
        // its slow handler. EAX and the FP registers are preserved.
        private void EmitSlotMissHandler(int kind, int slowEntry)
        {
            List<int> slow = new();
            Bytes(0x45, 0x8b, 0x03);                                 // r8d = metadata
            int aligned = -1, aligned2 = -1;
            if (kind == HandlerIntegerMemory)
            {
                Bytes(0x41, 0xf7, 0xc0); Dword(32 << 8);
                int notWord = ShortJump(0x74);
                Bytes(0xf6, 0xc2, 3); slow.Add(Near(0x85));
                aligned = ShortJump(0xeb);
                PatchShort(notWord, length);
                Bytes(0x41, 0xf7, 0xc0); Dword(16 << 8);
                aligned2 = ShortJump(0x74);
                Bytes(0xf6, 0xc2, 1); slow.Add(Near(0x85));
            }
            else
            {
                Bytes(0xf6, 0xc2, 3); slow.Add(Near(0x85));
                if (kind != HandlerFloatingMemory)
                {
                    Bytes(0x45, 0x89, 0xc1); Bytes(0x41, 0xc1, 0xe9, 8); Bytes(0x41, 0x83, 0xe1, 7); // r9d = GQR index
                    Bytes(0x42, 0xf7, 0x84, 0x89); Dword((160 + 912) * 4);                            // test [GQR],type
                    Dword(kind == HandlerQuantizedStore ? 7 : 0x70000);
                    slow.Add(Near(0x85));
                }
                else
                {
                    Bytes(0x41, 0xf7, 0xc0); Dword(64 << 8);
                    aligned = ShortJump(0x74);
                }
                // An access (16 bytes: a pair of loads) across two pages.
                Bytes(0x41, 0x89, 0xd1); Bytes(0x41, 0x81, 0xe1); Dword(0xfff);
                Bytes(0x41, 0x81, 0xf9); Dword(kind == HandlerFloatingMemory ? 0xff8 : 0xff0);
                slow.Add(Near(0x87));
            }
            if (aligned >= 0) PatchShort(aligned, length);
            if (aligned2 >= 0) PatchShort(aligned2, length);
            PageIndexR9();
            Bytes(0x41, 0xf7, 0xc0); Dword(1 << 16);                 // store?
            int load = ShortJump(0x74);
            Bytes(0x4d, 0x01, 0xf1);                                 // r9 = write-map entry
            Bytes(0x45, 0x39, 0x79, 24); slow.Add(Near(0x85));
            Bytes(0x4d, 0x8b, 0x51, 0x04);                           // r10 = host bias
            Bytes(0x45, 0x8b, 0x09); Bytes(0x41, 0xf7, 0xd9);        // r9d = EA - vBase
            Bytes(0x41, 0x01, 0xd1); Bytes(0x41, 0xc1, 0xe9, 12);
            Bytes(0x4b, 0x89, 0x34, 0xcc);                           // GX page stamp
            int mapped = ShortJump(0xeb);
            PatchShort(load, length);
            Bytes(0x4d, 0x01, 0xe9);                                 // r9 = read-map entry
            Bytes(0x45, 0x39, 0x79, 24); slow.Add(Near(0x85));
            Bytes(0x4d, 0x8b, 0x51, 0x04);
            PatchShort(mapped, length);
            if (kind == HandlerIntegerMemory)
            {
                Bytes(0x41, 0xf7, 0xc0); Dword(8 << 8);
                int notByte = ShortJump(0x74);
                Bytes(0x83, 0xf2, 3);
                int swapped = ShortJump(0xeb);
                PatchShort(notByte, length);
                Bytes(0x41, 0xf7, 0xc0); Dword(16 << 8);
                int word = ShortJump(0x74);
                Bytes(0x83, 0xf2, 2);
                PatchShort(swapped, length); PatchShort(word, length);
            }
            Bytes(0x49, 0x01, 0xd2);                                 // r10 += EA
            Bytes(0x4d, 0x63, 0x43, 12);                             // r8 = access << 8 | coded offset
            Bytes(0x45, 0x0f, 0xb6, 0xc8); Bytes(0x4d, 0x29, 0xca);  // r10 -= coded offset
            Bytes(0x49, 0xc1, 0xf8, 8); Bytes(0x4d, 0x01, 0xd8);
            Bytes(0x41, 0xff, 0xe0);                                 // jmp r8
            foreach (int edge in slow) Patch(edge, slowEntry);
        }

        private void EmitHandlerUpdate()
        {
            Bytes(0x0f, 0xba, 0xa3); Dword(HandlerMetaOffset); Byte(17); // bt dword [meta],17
            int noUpdate = Near(0x83);
            Bytes(0x8b, 0x83); Dword(HandlerMetaOffset);
            Bytes(0xc1, 0xe8, 18);
            Bytes(0x83, 0xe0, 31);                                   // RA
            Bytes(0x8b, 0x93); Dword(HandlerEAOffset);
            Bytes(0x89, 0x14, 0x81);                                 // mov [rcx+rax*4],edx
            Patch(noUpdate, length);
        }
        private void EmitHandlerReturn()
        {
            Bytes(0xff, 0xa3); Dword(HandlerContinuationOffset);    // jmp [rbx+continuation]
        }

        // Integer load/store slow cases. EDX = EA (unchanged by the fast path
        // up to its tag test), RCX = register bank.
        private void EmitIntegerMemoryHandler()
        {
            List<int> bus = new();
            Bytes(0x4c, 0x89, 0x93); Dword(HandlerContinuationOffset);
            Bytes(0x4c, 0x89, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x89, 0x93); Dword(HandlerEAOffset);
            Bytes(0x41, 0x0f, 0xba, 0xe3, 16);                       // bt r11d,16: store?
            int loads = Near(0x83);                                  // loads: plain registers or bus
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 8);           // eax = access code
            Bytes(0x3c, 8); int aligned = Near(0x84);                // byte: always aligned
            Bytes(0x3c, 32); int word1 = Near(0x84);
            Bytes(0x3c, 23); int word2 = Near(0x84);
            Bytes(0xf6, 0xc2, 1); bus.Add(Near(0x85));
            int halfOk = LongJump();
            Patch(word1, length); Patch(word2, length);
            Bytes(0xf6, 0xc2, 3); bus.Add(Near(0x85));
            Patch(aligned, length); Patch(halfOk, length);
            PageIndexR9();
            Bytes(0x4d, 0x01, 0xf1);                                 // r9 = write-map entry
            Bytes(0x41, 0x8b, 0x41, 24);                             // flags without FLAG_SLOW
            Imm(0x25, unchecked((int)~TLB.FLAG_SLOW));
            Bytes(0x44, 0x39, 0xf8);
            bus.Add(Near(0x85));                                     // stale/protected: MMU
            Bytes(0x66, 0x41, 0x83, 0x79, 28, 1);
            int device = Near(0x84);

            // A write-watched main RAM page (Debugger.MemoryWatches) is slow too: the bus.
            Bytes(0x66, 0x41, 0x83, 0x79, 30, 0);                    // cmp backingIndex,0
            int notMain = ShortJump(0x75);
            Bytes(0x89, 0xd0); Bytes(0x41, 0x2b, 0x01);              // eax = backing offset
            Bytes(0xc1, 0xe8, 12);                                   // page
            Bytes(0x49, 0xba); Qword((long)Debugger.MemoryWatches.Pages);
            Bytes(0x41, 0xf6, 0x04, 0x02, Debugger.MemoryWatches.WritePage | Debugger.MemoryWatches.ReadPage); // test byte [r10+rax]
            bus.Add(Near(0x85));
            // So is one with a deferred EFB copy: the bus completes the copy under the store first.
            Bytes(0x49, 0xba); Qword(Memory.RAM.GpuPendingPagesPointer);
            Bytes(0x41, 0xf6, 0x04, 0x02, 0xff);                     // test byte [r10+rax]
            bus.Add(Near(0x85));
            PatchShort(notMain, length);

            // RAM page holding compiled code: the store, then owner invalidation.
            Bytes(0x4d, 0x8b, 0x51, 0x0c);                           // r10 = backing
            Bytes(0x41, 0x89, 0xd0);                                 // r8d = EA
            Bytes(0x45, 0x2b, 0x01);                                 // r8d -= vBase: offset
            Bytes(0x41, 0x0f, 0xb6, 0xc3);                           // eax = GPR index
            Bytes(0x8b, 0x14, 0x81);                                 // edx = value
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 8);           // al = access code
            Bytes(0x3c, 8); int notByte = Near(0x85);
            Bytes(0x41, 0x83, 0xf0, 3);
            Bytes(0x43, 0x88, 0x14, 0x02);                           // mov [r10+r8],dl
            Bytes(0x41, 0x83, 0xf0, 3);
            Bytes(0xc7, 0x83); Dword(HandlerWidthOffset); Dword(1);
            int stored1 = LongJump();
            Patch(notByte, length);
            Bytes(0x3c, 16); int half = Near(0x84);
            Bytes(0x3c, 61); int notReversedHalf = Near(0x85);
            Bytes(0x66, 0xc1, 0xc2, 0x08);                           // rol dx,8
            Patch(half, length);
            Bytes(0x41, 0x83, 0xf0, 2);
            Bytes(0x66, 0x43, 0x89, 0x14, 0x02);                     // mov [r10+r8],dx
            Bytes(0x41, 0x83, 0xf0, 2);
            Bytes(0xc7, 0x83); Dword(HandlerWidthOffset); Dword(2);
            int stored2 = LongJump();
            Patch(notReversedHalf, length);
            Bytes(0x3c, 23); int plain = Near(0x85);
            Bytes(0x0f, 0xca);                                       // bswap edx
            Patch(plain, length);
            Bytes(0x43, 0x89, 0x14, 0x02);                           // mov [r10+r8],edx
            Bytes(0xc7, 0x83); Dword(HandlerWidthOffset); Dword(4);
            Patch(stored1, length); Patch(stored2, length);
            Bytes(0x44, 0x89, 0xc2);                                 // edx = backing offset
            MarkExecutableWrite(4, HandlerWidthOffset);
            Bytes(0x89, 0xd0); Bytes(0xc1, 0xe8, 0x0c);
            Bytes(0x49, 0x89, 0x34, 0xc4);                     // GX page stamp
            RestoreRegisterBank();
            EmitHandlerUpdate();
            CmpActiveEntryZero();
            int codeExit1 = Near(0x84);
            EmitHandlerReturn();

            // Device page: an 8/16/32-bit store may enter the GX gather latch.
            Patch(device, length);
            EmitGatherSize(bus);                                     // r8d = 1, 2 or 4
            Bytes(0x89, 0xd0);                                       // eax = EA
            EmitFifoPhysicalCheck(bus);
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset);       // movzx eax,byte [meta]: GPR
            Bytes(0x8b, 0x14, 0x81);                                 // edx = value
            EmitGatherAppend(bus);
            EmitHandlerUpdate();
            EmitHandlerReturn();

            // Loads of plain hardware register storage (the managed read
            // returns RAM.HW_REGS unchanged, no side effects): a halfword or
            // word from the selected read map's HW_REGS page, as the device
            // read path forms it. Polled FIFO pointers and mailbox status
            // otherwise cost a host callback per guest load.
            Patch(loads, length);
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 8);           // eax = access code
            Bytes(0x3c, 32); int wordLoad = Near(0x84);
            Bytes(0x3c, 17); int halfLoad = Near(0x84);
            Bytes(0x3c, 16); bus.Add(Near(0x85));
            Patch(halfLoad, length);
            Bytes(0xf6, 0xc2, 1); bus.Add(Near(0x85));
            int aligned2 = LongJump();
            Patch(wordLoad, length);
            Bytes(0xf6, 0xc2, 3); bus.Add(Near(0x85));
            Patch(aligned2, length);
            PageIndexR9();
            Bytes(0x4d, 0x01, 0xe9);                                 // r9 = read-map entry
            Bytes(0x45, 0x8b, 0x51, 24);                             // r10d = flags
            Bytes(0x41, 0x83, 0xe2, unchecked((byte)~TLB.FLAG_SLOW)); // without FLAG_SLOW
            Bytes(0x45, 0x39, 0xfa);                                 // cmp r10d,r15d
            bus.Add(Near(0x85));
            Bytes(0x66, 0x41, 0x83, 0x79, 30, PlainMmioBacking);           // HW_REGS backing?
            bus.Add(Near(0x85));
            Bytes(0x41, 0x89, 0xd0);                                 // r8d = EA
            Bytes(0x45, 0x2b, 0x01);                                 // r8d -= vBase: register offset
            Bytes(0x4d, 0x8b, 0x51, 0x0c);                           // r10 = HW_REGS
            Bytes(0x45, 0x89, 0xc1); Bytes(0x41, 0xd1, 0xe9);        // r9d = offset >> 1
            Bytes(0x49, 0xbb); Qword((long)JITx86_Gekko.PlainMmioReadsPointer);
            Bytes(0x47, 0x0f, 0xb6, 0x0c, 0x0b);                     // r9d = kind
            Bytes(0x45, 0x89, 0xc3);                                 // r11d = offset
            Bytes(0x41, 0x83, 0xe0, 0xfc);                           // r8d = word offset
            Bytes(0x43, 0x8b, 0x14, 0x02);                           // edx = register word
            Bytes(0x3c, 32); int halfRead = Near(0x85);
            Bytes(0x41, 0xf6, 0xc1, PlainMmioWord); bus.Add(Near(0x84));
            Bytes(0x41, 0xf6, 0xc1, PlainMmioSwapped);
            int wordReady = Near(0x84);
            Bytes(0xc1, 0xc2, 16);                                   // rol edx,16: CP halves
            int wordDone = LongJump();
            Patch(halfRead, length);
            Bytes(0x41, 0xf6, 0xc1, PlainMmioHalf); bus.Add(Near(0x84));
            Bytes(0x41, 0x83, 0xe3, 2);                              // r11d = offset & 2
            Bytes(0x41, 0xf6, 0xc1, PlainMmioSwapped);
            int normalHalves = Near(0x84);
            Bytes(0x41, 0x83, 0xf3, 2);                              // CP: the halves are swapped
            Patch(normalHalves, length);
            Bytes(0x45, 0x85, 0xdb);                                 // 0: the high half
            int lowHalf = Near(0x85);
            Bytes(0xc1, 0xea, 16);
            Patch(lowHalf, length);
            Bytes(0x0f, 0xb7, 0xd2);                                 // movzx edx,dx (LHZ)
            Bytes(0x3c, 16); int unsignedHalf = Near(0x85);
            Bytes(0x0f, 0xbf, 0xd2);                                 // movsx edx,dx (LHA)
            Patch(unsignedHalf, length);
            Patch(wordReady, length); Patch(wordDone, length);
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset);       // eax = GPR
            Bytes(0x89, 0x14, 0x81);                                 // mov [rcx+rax*4],edx
            EmitHandlerUpdate();
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset);
            Bytes(0x8b, 0x04, 0x81);                                 // eax = loaded GPR
            EmitHandlerReturn();

            // Bus/MMU: the existing device and translation callbacks.
            foreach (int edge in bus) Patch(edge, length);
            Bytes(0x8b, 0x8b); Dword(HandlerEAOffset);              // ecx = EA
            Bytes(0x0f, 0xb6, 0x93); Dword(HandlerMetaOffset);       // edx = GPR
            Bytes(0x44, 0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset + 1); // r8d = access code
            Bytes(0x0f, 0xba, 0xa3); Dword(HandlerMetaOffset); Byte(16);
            int busStore = Near(0x82);
            CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryRead);
            int busDone = LongJump();
            Patch(busStore, length);
            CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryWrite);
            Patch(busDone, length);
            Bytes(0x85, 0xc0);
            int fault = Near(0x85);
            RestoreRegisterBank();
            RestoreMemoryMappings();
            EmitHandlerUpdate();
            Bytes(0x0f, 0xba, 0xa3); Dword(HandlerMetaOffset); Byte(16);
            int load = Near(0x83);
            CmpActiveEntryZero();
            int codeExit2 = Near(0x84);
            Patch(load, length);
            // Match the RAM load's EAX result at the shared continuation.
            // The next cache-aware instruction may consume it directly;
            // callbacks and update-form bookkeeping have clobbered EAX.
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset);
            Bytes(0x8b, 0x04, 0x81); // mov eax,[rcx+GPR*4]
            EmitHandlerReturn();

            handlerFaultEdges.Add(fault);
            handlerCodeExitEdges.Add(codeExit1);
            handlerCodeExitEdges.Add(codeExit2);
        }

        // Shared exits. Fault: EAX = guest exception; retire the section
        // prefix, PC = op. Code write: the store invalidated the executing
        // block; retire it and continue at PC + 4. An FP run suspended by the
        // handler stays closed (the chain link needs none).
        private void EmitHandlerExits()
        {
            foreach (int edge in handlerFaultEdges) Patch(edge, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x4c, 0x8b, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 23);
            Bytes(0x48, 0x01, 0xc7); // add rdi,rax: retire the prefix
            Bytes(0x8b, 0x83); Dword(HandlerPCOffset);                             // eax = PC
            ExitChain();
            foreach (int edge in handlerCodeExitEdges) Patch(edge, length);
            Bytes(0x4c, 0x8b, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 23);
            Bytes(0xff, 0xc0);
            Bytes(0x48, 0x01, 0xc7); // add rdi,rax
            Bytes(0x8b, 0x83); Dword(HandlerPCOffset);
            Bytes(0x83, 0xc0, 4);
            ExitChain();
            handlerFaultEdges.Clear(); handlerCodeExitEdges.Clear();
        }

        // Guest exception at an op: mov r11,meta; jmp here. Metadata: [63:32] PC,
        // [31:23] retired before the op, [20:16] ExceptionCause bit (0: none),
        // [15:0] exception.
        private void EmitFault(int exception, uint cause, uint pc, int retiredBefore)
        {
            int causeBit = cause == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(cause);
            ulong meta = ((ulong)pc << 32) | ((ulong)(uint)retiredBefore << 23) | ((ulong)(uint)causeBit << 16) | (ushort)exception;
            Bytes(0x49, 0xbb); Qword(unchecked((long)meta));
            JumpToHandler(HandlerFault);
        }
        private void EmitFaultHandler()
        {
            Bytes(0x44, 0x89, 0xd8); Bytes(0x25); Dword(0xFFFF);                 // eax = exception
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x44, 0x89, 0xd9); Bytes(0xc1, 0xe9, 16); Bytes(0x83, 0xe1, 31); // ecx = cause bit
            int noCause = Near(0x84);
            Bytes(0xb8); Dword(1); Bytes(0xd3, 0xe0);                            // eax = 1 << cl
            Bytes(0x89, 0x83); Dword(ExceptionCauseOffset());
            Patch(noCause, length);
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 23);
            Bytes(0x48, 0x01, 0xc7); // add rdi,rax
            Bytes(0x4c, 0x89, 0xd8); Bytes(0x48, 0xc1, 0xe8, 32);                 // eax = PC
            ExitChain();
        }

        // Compile-mode guard failure (flush + recompile under the other
        // assumption), then resume at the op. Metadata: [63:32] PC,
        // [31:23] retired before the op, [7:0] mode.
        private void EmitModeSwitchHandler()
        {
            Bytes(0x4c, 0x89, 0x9b); Dword(HandlerMetaOffset);
            EmitPublishCr();
            Bytes(0x41, 0x0f, 0xb6, 0xcb);                                       // ecx = mode
            CallHost((long)(delegate* unmanaged[Cdecl]<int, void>)&JITx86_Gekko.SwitchCompileMode);
            Bytes(0x4c, 0x8b, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x44, 0x89, 0xd8); Bytes(0xc1, 0xe8, 23);
            Bytes(0x48, 0x01, 0xc7); // add rdi,rax
            Bytes(0x4c, 0x89, 0xd8); Bytes(0x48, 0xc1, 0xe8, 32);
            ExitChain();
        }

        // R8D = gather size for the integer access code (8, 16, 32); others bus.
        private void EmitGatherSize(List<int> other)
        {
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset + 1);   // eax = access code
            Bytes(0x41, 0xb8); Dword(4);
            Bytes(0x83, 0xf8, 32); int done4 = Near(0x84);
            Bytes(0x41, 0xb8); Dword(2);
            Bytes(0x83, 0xf8, 16); int done2 = Near(0x84);
            Bytes(0x41, 0xb8); Dword(1);
            Bytes(0x83, 0xf8, 8); other.Add(Near(0x85));
            Patch(done4, length); Patch(done2, length);
        }
        // EAX = EA, R9 = its store-map entry: physical line must be the GX port.
        private void EmitFifoPhysicalCheck(List<int> other)
        {
            Bytes(0x41, 0x2b, 0x01); Bytes(0x41, 0x03, 0x41, 20);    // physical
            Imm(0x25, unchecked((int)~31u));
            Bytes(0x3d); Dword(0x0C008000);
            other.Add(Near(0x85));
        }
        // Append R8D (1, 2, 4, 8) bytes of RDX, big-endian, to the gather
        // buffer when they do not complete a burst (the burst commit stays
        // with CP.WriteFifo). R10/R11/RAX clobbered.
        private void EmitGatherAppend(List<int> other)
        {
            Bytes(0x49, 0xba); Qword((long)JITx86_Gekko.FifoCountPointer);
            Bytes(0x45, 0x8b, 0x1a);                                 // r11d = count
            Bytes(0x43, 0x8d, 0x04, 0x03);                           // eax = count + size
            Bytes(0x83, 0xf8, 32);
            int complete = Near(0x83);                               // completes a burst: commit
            Bytes(0x48, 0xb8); Qword((long)JITx86_Gekko.FifoGatherPointer);
            Bytes(0x4c, 0x01, 0xd8);                                 // rax = gather + count
            Bytes(0x41, 0x83, 0xf8, 4); int s4 = Near(0x84);
            Bytes(0x41, 0x83, 0xf8, 2); int s2 = Near(0x84);
            Bytes(0x41, 0x83, 0xf8, 8); int s8 = Near(0x84);
            Bytes(0x88, 0x10);                                       // mov [rax],dl
            int d1 = LongJump();
            Patch(s2, length); Bytes(0x66, 0xc1, 0xc2, 0x08); Bytes(0x66, 0x89, 0x10);
            int d2 = LongJump();
            Patch(s4, length); Bytes(0x0f, 0xca); Bytes(0x89, 0x10);
            int d4 = LongJump();
            Patch(s8, length); Bytes(0x48, 0x0f, 0xca); Bytes(0x48, 0x89, 0x10);
            Patch(d1, length); Patch(d2, length); Patch(d4, length);
            Bytes(0x45, 0x01, 0x02);                                 // count += size
            Bytes(0x48, 0xb8); Qword((long)JITx86_Gekko.FifoMetricsPointer);
            Bytes(0x48, 0xff, 0x00);
            Bytes(0x4c, 0x01, 0x40, 0x08);
            int done = LongJump();

            // The store completes a burst (or crosses into the next one).
            // While CP.FastBursts allows it (the linked CP FIFO, no wrap,
            // watermark, page or interrupt change) the commit is the copy, the
            // page stamp, and the write pointers and distance, and bytes past
            // the burst start the next one; otherwise the bus path stores,
            // commits and recounts.
            Patch(complete, length);
            Bytes(0x49, 0xb9); Qword((long)HWController.CP.NativeFifoPointer); // r9 = CP native slots
            Bytes(0x49, 0x83, 0x39, 0x00);                           // cmp qword [r9],0: FastBursts
            other.Add(Near(0x84));
            Bytes(0x49, 0xff, 0x09);                                 // dec qword [r9]
            Bytes(0x48, 0xb8); Qword((long)JITx86_Gekko.FifoGatherPointer);
            Bytes(0x4c, 0x01, 0xd8);                                 // rax = gather + count
            EmitGatherStore();                                       // may run up to 7 bytes past 32
            Bytes(0x45, 0x01, 0xd8);                                 // r8d = count + size
            Bytes(0x41, 0x83, 0xe8, 32);                             // - 32: bytes past the burst
            Bytes(0x45, 0x89, 0x02);                                 // count = those bytes
            Bytes(0x49, 0xff, 0x41, 0x08);                           // issued bursts++
            Bytes(0x48, 0xba); Qword((long)JITx86_Gekko.HwRegsPointer); // rdx = HW_REGS
            Bytes(0x8b, 0x42, HWController.CP.FIFO_WRITE * 4);       // eax = write pointer
            Bytes(0x49, 0xbb); Qword((long)JITx86_Gekko.MainRamPointer);
            Bytes(0x49, 0x01, 0xc3);                                 // r11 = RAM + write
            Bytes(0x41, 0x89, 0xc2); Bytes(0x41, 0xc1, 0xea, 12);    // r10d = page
            Bytes(0x4b, 0x89, 0x34, 0xd4);                           // mov [r12+r10*8],rsi: GX stamp
            Bytes(0x83, 0xc0, 32);                                   // the next burst's address
            Bytes(0x89, 0x42, HWController.CP.FIFO_WRITE * 4);       // CP write pointer
            Bytes(0x89, 0x82); Dword(HWController.PI.FIFO_WRITE * 4); // PI write pointer
            Bytes(0x83, 0x42, HWController.CP.FIFO_DISTANCE * 4, 32); // distance += 32
            Bytes(0x48, 0xba); Qword((long)JITx86_Gekko.FifoGatherPointer); // rdx = gather
            if (System.Runtime.Intrinsics.X86.Ssse3.IsSupported)
            {
                Bytes(0xf3, 0x41, 0x0f, 0x6f, 0x49, 16);             // movdqu xmm1,[r9+16]: word-swap mask
                for (int half = 0; half < 32; half += 16)
                {
                    Bytes(0xf3, 0x0f, 0x6f, 0x42, (byte)half);       // movdqu xmm0,[rdx+half]
                    Bytes(0x66, 0x0f, 0x38, 0x00, 0xc1);             // pshufb xmm0,xmm1
                    Bytes(0xf3, 0x41, 0x0f, 0x7f, 0x43, (byte)half); // movdqu [r11+half],xmm0
                }
            }
            else
            {
                for (int word = 0; word < 32; word += 8)
                {
                    Bytes(0x48, 0x8b, 0x42, (byte)word);             // mov rax,[rdx+word]
                    Bytes(0x48, 0x0f, 0xc8);                         // bswap rax
                    Bytes(0x48, 0xc1, 0xc0, 32);                     // rol rax,32: words in order
                    Bytes(0x49, 0x89, 0x43, (byte)word);             // mov [r11+word],rax
                }
            }
            Bytes(0x45, 0x85, 0xc0);                                 // bytes past the burst?
            int aligned = ShortJump(0x74);
            Bytes(0x48, 0x8b, 0x42, 32); Bytes(0x48, 0x89, 0x02);    // carry them to the start
            PatchShort(aligned, length);
            Patch(done, length);
        }

        // The completing store into the gather buffer at RAX (size R8D, value EDX/RDX).
        private void EmitGatherStore()
        {
            Bytes(0x41, 0x83, 0xf8, 4); int s4 = Near(0x84);
            Bytes(0x41, 0x83, 0xf8, 2); int s2 = Near(0x84);
            Bytes(0x41, 0x83, 0xf8, 8); int s8 = Near(0x84);
            Bytes(0x88, 0x10);                                       // mov [rax],dl
            int d1 = LongJump();
            Patch(s2, length); Bytes(0x66, 0xc1, 0xc2, 0x08); Bytes(0x66, 0x89, 0x10);
            int d2 = LongJump();
            Patch(s4, length); Bytes(0x0f, 0xca); Bytes(0x89, 0x10);
            int d4 = LongJump();
            Patch(s8, length); Bytes(0x48, 0x0f, 0xca); Bytes(0x48, 0x89, 0x10);
            Patch(d1, length); Patch(d2, length); Patch(d4, length);
        }

        // Program exception from a handler (cause in RuntimeState), at the op.
        private void EmitHandlerProgramFault()
        {
            Bytes(0xc7, 0x83); Dword(ExceptionCauseOffset()); Dword(0x00080000);
            Bytes(0xb8); Dword(Gekko.EXC_Program);
            handlerFaultEdges.Add(LongJump());
        }

        // FP loads/stores (FloatingRead/FloatingWrite). Access code byte:
        // 32, 64 or -32 (STFIWX); GPR field = FPR index.
        private void EmitFloatingMemoryHandler()
        {
            Bytes(0x4c, 0x89, 0x93); Dword(HandlerContinuationOffset);
            Bytes(0x4c, 0x89, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x89, 0x93); Dword(HandlerEAOffset);
            {
                // A store to the GX gather port appends natively (STFS: the
                // converted single arrives in EAX).
                List<int> other = new();
                Bytes(0x41, 0x0f, 0xba, 0xe3, 16);                   // bt r11d,16: store?
                other.Add(Near(0x83));
                Bytes(0x41, 0x89, 0xc0);                             // r8d = EAX (STFS value)
                PageIndexR9(); Bytes(0x4d, 0x01, 0xf1); // r9 = store-map entry
                Bytes(0x41, 0x8b, 0x41, 24);                         // eax = flags
                Imm(0x25, unchecked((int)~TLB.FLAG_SLOW));
                Bytes(0x44, 0x39, 0xf8); other.Add(Near(0x85));
                Bytes(0x66, 0x41, 0x83, 0x79, 28, 1); other.Add(Near(0x85)); // device page
                Bytes(0x89, 0xd0);                                   // eax = EA
                EmitFifoPhysicalCheck(other);
                Bytes(0x0f, 0xbe, 0x83); Dword(HandlerMetaOffset + 1); // eax = bits (signed)
                Bytes(0x83, 0xf8, 32); int single = Near(0x84);
                Bytes(0x0f, 0xb6, 0x93); Dword(HandlerMetaOffset);   // edx = FPR
                Bytes(0x83, 0xe2, 31); Bytes(0xc1, 0xe2, 4);
                Bytes(0x83, 0xf8, 64); int integerWord = Near(0x85);
                Bytes(0x48, 0x8b, 0x94, 0x11); Dword(128);           // rdx = FPR bits (STFD)
                Bytes(0x41, 0xb8); Dword(8);
                int haveDouble = LongJump();
                Patch(integerWord, length);
                Bytes(0x8b, 0x94, 0x11); Dword(128);                 // edx = low word (STFIWX)
                Bytes(0x41, 0xb8); Dword(4);
                int haveWord = LongJump();
                Patch(single, length);
                Bytes(0x44, 0x89, 0xc2);                             // edx = STFS value
                Bytes(0x41, 0xb8); Dword(4);
                Patch(haveDouble, length); Patch(haveWord, length);
                EmitGatherAppend(other);
                EmitHandlerUpdate();
                EmitHandlerReturn();
                foreach (int edge in other) Patch(edge, length);
                Bytes(0x8b, 0x93); Dword(HandlerEAOffset);           // edx = EA again
                Bytes(0x4c, 0x8b, 0x9b); Dword(HandlerMetaOffset);   // r11 = metadata again
            }
            Bytes(0x89, 0xd1);                                       // ecx = EA
            Bytes(0x41, 0x0f, 0xb6, 0xd3);                           // edx = FPR (movzx edx,r11b)
            Bytes(0x83, 0xe2, 31);
            Bytes(0x44, 0x0f, 0xbe, 0x83); Dword(HandlerMetaOffset + 1); // r8d = bits (signed)
            Bytes(0x41, 0x0f, 0xba, 0xe3, 16);                       // bt r11d,16
            int store = Near(0x82);
            CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.FloatingRead);
            int called = LongJump();
            Patch(store, length);
            CallHost((long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.FloatingWrite);
            Patch(called, length);
            Bytes(0x85, 0xc0);
            handlerFaultEdges.Add(Near(0x85));
            RestoreRegisterBank();
            RestoreMemoryMappings();
            EmitHandlerUpdate();
            Bytes(0x0f, 0xba, 0xa3); Dword(HandlerMetaOffset); Byte(16);
            int load = Near(0x83);
            CmpActiveEntryZero();
            handlerCodeExitEdges.Add(Near(0x84));
            Patch(load, length);
            EmitHandlerReturn();
        }

        // An open FP run is closed for the generic quantized transfer (host
        // MXCSR conversions, as the per-op code did) and reopened afterwards.
        private void EmitHandlerRunSuspend()
        {
            Bytes(0x0f, 0xb6, 0x83); Dword(FpRunOffset);
            Bytes(0x88, 0x83); Dword(HandlerRunSuspendedOffset);
            Bytes(0x0f, 0xb6, 0x83); Dword(FprfPendingOffset);
            Bytes(0x88, 0x83); Dword(HandlerFprfSuspendedOffset);
            Bytes(0x80, 0xbb); Dword(FpRunOffset); Byte(0);
            int closed = Near(0x84);
            StmxcsrRbx(MxcsrScratchOffset);
            LdmxcsrRbx(HostMxcsrOffset);
            Bytes(0xc6, 0x83); Dword(FpRunOffset); Byte(0);
            Bytes(0xf6, 0x83); Dword(MxcsrScratchOffset); Byte(0x3f);
            int noFlags = Near(0x84);
            EmitMergeScratchFlags();
            Patch(noFlags, length);
            Bytes(0x80, 0xbb); Dword(FprfPendingOffset); Byte(0);
            int noFprf = Near(0x84);
            EmitMergePendingFprf(true);
            Patch(noFprf, length);
            Patch(closed, length);
        }
        private void EmitHandlerRunResume()
        {
            Bytes(0x80, 0xbb); Dword(HandlerRunSuspendedOffset); Byte(0);
            int wasClosed = Near(0x84);
            LdmxcsrRbx(GuestMxcsrOffset);
            Bytes(0xc6, 0x83); Dword(FpRunOffset); Byte(1);
            // Restore the pending marker as it was: re-classifying the already
            // merged value at the run's end gives the same FPRF.
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerFprfSuspendedOffset);
            Bytes(0x88, 0x83); Dword(FprfPendingOffset);
            Patch(wasClosed, length);
        }

        // Generic PSQ transfer (any GQR type, device pages, misalignment, page
        // crossing): the original per-op sequence with the FPR, GQR and W taken
        // from the metadata. Access code byte: GQR index | W << 3.
        // A float pair stored to the GX gather port is one 8-byte append, without
        // a floating-point operation. R11 = metadata, EDX = EA.
        private void EmitGatherFloatPair()
        {
            List<int> other = new();
            Bytes(0x41, 0xf7, 0xc3); Dword(1 << 17 | 1 << 11); other.Add(Near(0x85)); // update form, one lane
            Bytes(0xf6, 0xc2, 31); other.Add(Near(0x85));
            Bytes(0x44, 0x89, 0xd8, 0xc1, 0xe8, 8, 0x83, 0xe0, 7);
            Bytes(0xf6, 0x84, 0x81); Dword((160 + 912) * 4); Byte(7); other.Add(Near(0x85)); // GQR[n] store type
            PageIndexR9(); Bytes(0x4d, 0x01, 0xf1);                  // r9 = store-map entry
            Bytes(0x41, 0x8b, 0x41, 24);
            Imm(0x25, unchecked((int)~Memory.TLB.FLAG_SLOW));
            Bytes(0x44, 0x39, 0xf8); other.Add(Near(0x85));
            Bytes(0x66, 0x41, 0x83, 0x79, 28, 1); other.Add(Near(0x85));
            Bytes(0x89, 0xd0);
            EmitFifoPhysicalCheck(other);
            Bytes(0x44, 0x89, 0xd8, 0x83, 0xe0, 31, 0xc1, 0xe0, 4);  // eax = FPR * 16
            Bytes(0xf3, 0x0f, 0x6f, 0x84, 0x01); Dword(128);         // movdqu xmm0,[FPR]
            EmitPairedSingleBits();
            Bytes(0x66, 0x48, 0x0f, 0x7e, 0xd2);                     // movq rdx,xmm2
            Bytes(0x48, 0xc1, 0xc2, 32);                             // rol rdx,32: ps0 first
            Bytes(0x41, 0xb8); Dword(8);
            EmitGatherAppend(other);
            EmitHandlerReturn();
            foreach (int edge in other) Patch(edge, length);
        }
        private void EmitQuantizedHandler(bool store)
        {
            Bytes(0x4c, 0x89, 0x93); Dword(HandlerContinuationOffset);
            Bytes(0x4c, 0x89, 0x9b); Dword(HandlerMetaOffset);
            Bytes(0x89, 0x93); Dword(HandlerEAOffset);
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            if (store) EmitGatherFloatPair();
            EmitHandlerRunSuspend();
            Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset);       // FPR * 16
            Bytes(0x83, 0xe0, 31); Bytes(0xc1, 0xe0, 4);
            Bytes(0x89, 0x83); Dword(HandlerFprOffset);
            void LoadGqrHalf()
            {
                Bytes(0x0f, 0xb6, 0x83); Dword(HandlerMetaOffset + 1);
                Bytes(0x83, 0xe0, 7);
                Bytes(0x8b, 0x84, 0x81); Dword((160 + 912) * 4);     // eax = GQR[n]
                if (!store) Bytes(0xc1, 0xe8, 16);
            }
            LoadGqrHalf();
            Bytes(0x89, 0xc2); Bytes(0x83, 0xe2, 7);
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.QuantTypeOffset);
            Bytes(0x85, 0xd2); int typeZero = Near(0x84);
            Bytes(0x83, 0xfa, 4); int valid = Near(0x83);
            EmitHandlerProgramFault();
            Patch(typeZero, length); Patch(valid, length);
            Bytes(0x83, 0xfa, 0); int floatWidth = Near(0x84);
            Bytes(0x89, 0xd0); Bytes(0x83, 0xe0, 1); Bytes(0x83, 0xc0, 1);
            int widthDone = LongJump();
            Patch(floatWidth, length);
            ImmEax(4);
            Patch(widthDone, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.QuantWidthOffset);
            LoadGqrHalf();
            Bytes(0xc1, 0xe0, 18); Bytes(0xc1, 0xf8, 26);
            if (!store) Bytes(0xf7, 0xd8);
            Bytes(0x05); Dword(1023);
            Bytes(0x48, 0x98); Bytes(0x48, 0xc1, 0xe0, 52);
            Bytes(0x48, 0x89, 0x83); Dword(JITx86_Gekko.QuantScaleOffset);
            Bytes(0x0f, 0xba, 0xa3); Dword(HandlerMetaOffset); Byte(11); // W
            int single = Near(0x82);
            Bytes(0xc7, 0x44, 0x24, 0x24); Dword(0);                 // lane = 0
            int loop = length;
            if (store) EmitQuantizeStore(-1, 0, pairedLoop: true);
            EmitQuantizedTransfer(store, 0, 0, dynamicFault: true);
            if (!store) EmitQuantizeLoad(-1, 0, pairedLoop: true);
            Bytes(0x83, 0x44, 0x24, 0x24, 1);
            Bytes(0x83, 0x7c, 0x24, 0x24, 2);
            int bothDone = Near(0x83);
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.QuantWidthOffset);
            Bytes(0x01, 0x83); Dword(JITx86_Gekko.MultipleAddressOffset);
            int next = LongJump(); Patch(next, loop);
            Patch(single, length);
            if (store) EmitQuantizeStore(-1, 0);
            EmitQuantizedTransfer(store, 0, 0, dynamicFault: true);
            if (!store)
            {
                EmitQuantizeLoad(-1, 0);
                Bytes(0x44, 0x8b, 0x9b); Dword(HandlerFprOffset);   // ps1 = 1.0
                Bytes(0x49, 0xb9); Qword(unchecked((long)0x3FF0000000000000ul));
                Bytes(0x4e, 0x89, 0x8c, 0x19); Dword(136);           // mov [rcx+r11+136],r9
            }
            Patch(bothDone, length);
            RestoreRegisterBank();
            EmitHandlerUpdate();
            if (store)
            {
                CmpActiveEntryZero();
                handlerCodeExitEdges.Add(Near(0x84));
            }
            EmitHandlerRunResume();
            EmitHandlerReturn();
        }
    }
}
