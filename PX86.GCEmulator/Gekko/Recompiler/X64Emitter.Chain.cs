using PX86.GCEmulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed unsafe partial class X64Emitter
    {
        private void Qword(long v) { Dword((int)v); Dword((int)(v >> 32)); }
        // Per-block cold MMU paths are shared by all integer memory opcodes.
        // Normal RAM accesses always remain entirely inline/native.
        private readonly List<int> readColdEdges = new();
        private readonly List<int> writeColdEdges = new();
        private void EmitColdMMU(bool store)
        {
            // The native slow edge supplies R8D=effective address, R10=resume
            // and R11=packed compile-time PC/retired/width/register. Decode the
            // per-op constants here ONCE per block rather than materializing
            // them at every ordinary RAM instruction. This path executes only
            // for an MMU miss, hardware access, protection or alignment fault.
            // The native chain owns the Win64 frame and callback shadow space.
            Bytes(0x44, 0x89, 0x44, 0x24, 0x20); // mov [rsp+32],r8d: update EA
            Bytes(0x44, 0x89, 0xc1);             // mov ecx,r8d: callback address
            Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation); // save resume
            Bytes(0x44, 0x89, 0xd8);             // mov eax,r11d
            Bytes(0xc1, 0xe8, 16);               // retired prefix (16-bit)
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.Layout.ColdRetired);
            Bytes(0x4c, 0x89, 0xd8);             // mov rax,r11
            Bytes(0x48, 0xc1, 0xe8, 32);         // PC (upper dword)
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.Layout.ColdPC);
            Bytes(0x44, 0x89, 0xda);             // mov edx,r11d
            Bytes(0x83, 0xe2, 31);               // GPR index (5 bits)
            Bytes(0x45, 0x89, 0xd8);             // mov r8d,r11d
            Bytes(0x41, 0xc1, 0xe8, 8);          // access width (8 bits)
            Bytes(0x41, 0x81, 0xe0); Dword(255);
            CallHost(store ? (long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryWrite
                : (long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryRead);
            Bytes(0x85, 0xc0); // test eax,eax
            int failed = Near(0x85);
            RestoreRegisterBank();
            RestoreMemoryMappings();
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation); // r10 = continuation
            Bytes(0x41, 0xff, 0xe2); // jmp r10, never a hot trampoline
            Patch(failed, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdRetired);
            Bytes(0x48, 0x01, 0xd7);    // retire the section prefix
            Bytes(0x8b, 0x83); Dword(JITx86_Gekko.Layout.ColdPC);
            ExitChain();
        }

        // Refresh retained mapping selection only on an actual hardware/MMU
        // callback. All ordinary RAM instructions reuse the chain registers.
        private void RestoreMemoryMappings()
        {
            Bytes(0x4c, 0x8b, 0xab); Dword(JITx86_Gekko.ReadMapOffset);
            Bytes(0x4c, 0x8b, 0xb3); Dword(StoreMapOffset);
            Bytes(0x44, 0x8b, 0xbb); Dword(JITx86_Gekko.MapAccessTagOffset);
            Bytes(0x4c, 0x8b, 0xa3); Dword(JITx86_Gekko.PageStampsOffset); // mov r12,[rbx+stamps]
            Bytes(0x48, 0x8b, 0xb3); Dword(JITx86_Gekko.WriteEpochOffset);
            // The callback may have changed a mapping or read the page stamps.
            for (int slot = 0; slot < MemorySlots; slot++) EmitClearSlot(slot);
        }

        // Called once after every CFG section has been emitted. These are
        // actual shared native instructions counted in the total block size.
        public void FinishColdMemoryCode() { }
        private void Bytes(params ReadOnlySpan<byte> b)
        {
            if (b.Length > code.Length - length)
                Array.Resize(ref code, Math.Max(code.Length * 2, length + b.Length));
            b.CopyTo(code.AsSpan(length));
            length += b.Length;
        }
        private int Near(byte cc) { Byte(0x0f); Byte(cc); int at = length; Dword(0); return at; }
        // Jcc rel8 (cc = the short opcode, 0x70..0x7f) to a nearby forward label.
        private int ShortJump(byte cc) { Byte(cc); Byte(0); return length - 1; }
        private void PatchShort(int at, int target)
        {
            int distance = target - (at + 1);
            if (distance is < -128 or > 127) throw new InvalidOperationException("Gekko short jump out of range.");
            code[at] = (byte)distance;
        }
        private int LongJump() { Byte(0xe9); int at = length; Dword(0); return at; }
        private void Patch(int at, int target)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at), target - at - 4);
            if (ColdAt >= 0 && (at < ColdAt) != (target < ColdAt)) coldLinks.Add((at, target));
        }
        // The rare paths of a block (from ColdAt) are placed apart from the code
        // that runs: these jumps cross between the two parts.
        internal int ColdAt { get; private set; } = -1;
        private readonly List<(int At, int Target)> coldLinks = new();
        internal void BeginColdCode()
        {
            while ((length & 15) != 0) Byte(0xcc);
            ColdAt = length;
        }
        private void ImmEax(int value) { Byte(0xb8); Dword(value); }
        // R9 = (EDX >> 12) * sizeof(MapEntry): the map entry offset of EDX's page.
        private void PageIndexR9()
        {
            if (System.Runtime.Intrinsics.X86.Bmi2.IsSupported)
            {
                Bytes(0xc4, 0x63, 0x7b, 0xf0, 0xca, 7);       // rorx r9d,edx,7
                Bytes(0x41, 0x81, 0xe1); Dword(0x01ffffe0);   // and r9d,page*32
                return;
            }
            Bytes(0x41, 0x89, 0xd1);                           // mov r9d,edx
            Bytes(0x41, 0xc1, 0xe9, 12);
            Bytes(0x49, 0xc1, 0xe1, 5);
        }
        // All Gekko integer, FP, quantized, string, and atomic memory emitters
        // use the SAME address expression. RA=0 is a zero base for D-form and
        // indexed addressing, while RB=0 remains a real GPR for X-form.
        // Fold the zero-base and zero-displacement cases at compile time;
        // this changes no MMU or device handling.
        private void EmitEffectiveAddress(int ra, int rb, int displacement, bool indexed)
        {
            if ((ra == 0 || (constantGprs & (1u << ra)) != 0) &&
                (!indexed || (constantGprs & (1u << rb)) != 0))
            {
                uint address = unchecked((ra == 0 ? 0 : constantValues[ra]) +
                    (indexed ? constantValues[rb] : (uint)displacement));
                Bytes(0xba); Dword(unchecked((int)address));
                return;
            }
            if (indexed)
            {
                if (ra == 0) LoadEdx(rb);
                else
                {
                    LoadEdx(ra);
                    if (ra == rb)
                        Bytes(0xD1, 0xE2); // shl edx,1: same PPC register twice
                    if (ra != rb && eaxSource == rb) Bytes(0x01, 0xc2); // add edx,eax
                    else if (ra != rb) { Byte(0x03); GprSource(2, rb); } // add edx,[GPR RB]
                }
            }
            else if (ra == 0)
            {
                if (displacement == 0) Bytes(0x31, 0xd2); // xor edx,edx
                else { Bytes(0xba); Dword(displacement); } // mov edx,imm32
            }
            else if (IsCached(ra) && displacement != 0)
            {
                // lea edx,[rbp+D]
                if (displacement is >= -128 and <= 127) Bytes(0x8d, 0x55, (byte)displacement);
                else { Bytes(0x8d, 0x95); Dword(displacement); }
            }
            else
            {
                LoadEdx(ra);
                if (displacement is >= -128 and <= 127 and not 0) Bytes(0x83, 0xc2, (byte)displacement);
                else if (displacement != 0) { Bytes(0x81, 0xc2); Dword(displacement); }
            }
        }

        private void StoreEdx(int reg)
        {
            if ((uint)reg < 32) Bytes(0x89, 0x51, (byte)(reg * 4));
            else { Bytes(0x89, 0x91); Dword(reg * 4); }
            if (IsCached(reg)) Bytes(0x89, 0xd5);                 // mov ebp,edx
        }
        private void LoadR9d(int reg)
        {
            if (IsCached(reg)) Bytes(0x41, 0x89, 0xe9);           // mov r9d,ebp
            else if ((uint)reg < 32) Bytes(0x44, 0x8b, 0x49, (byte)(reg * 4));
            else { Bytes(0x44, 0x8b, 0x89); Dword(reg * 4); }
        }
        private void StoreR9d(int reg)
        {
            if ((uint)reg < 32) Bytes(0x44, 0x89, 0x49, (byte)(reg * 4));
            else { Bytes(0x44, 0x89, 0x89); Dword(reg * 4); }
            if (IsCached(reg)) Bytes(0x44, 0x89, 0xcd);           // mov ebp,r9d
        }
        private void LoadSpecialEax(int spr) { Bytes(0x8b, 0x81); Dword((160 + spr) * 4); }
        private void StoreSpecialEax(int spr) { Bytes(0x89, 0x81); Dword((160 + spr) * 4); }
        // All production blocks transfer into the CPU-owned native chain link.
        // No CALL/RET or managed block runner sits between successive blocks.
        // Blocks and handlers share the code arena with the chain itself: the
        // link is one rel32 jump (patched like the handler jumps).
        internal bool RelativeChainLink;
        private void ExitChain()
        {
            if (RelativeChainLink) { JumpToHandler(HandlerChainLink); return; }
            Bytes(0x49, 0xbb); Qword((long)JITx86_Gekko.ChainLinkPtr);
            Bytes(0x41, 0xff, 0xe3); // jmp r11
        }
        private static int PhaseOffset()
        {
            Gekko.RuntimeState s = default;
            unsafe { return (int)((byte*)&s.TimeBasePhase - (byte*)&s); }
        }
        private static int TimeBaseOffset()
        {
            Gekko.RuntimeState s = default;
            unsafe { return (int)((byte*)&s.TimeBase - (byte*)&s); }
        }
        // EE/IOP physical-cache coherence: every 4 KiB physical page that has
        // held compiled code carries a never-cleared byte (CodePageMap).
        // Stores to untouched data pages avoid the native owner invalidator.
        // R9 is the selected physical MapEntry and EDX is the backing offset.
        private readonly List<int> codeInvalidateEdges = new();
        private void MarkExecutableWrite(int bytes = 4, int dynamicWidthOffset = -1)
        {
            // Dense physical code-page byte (banks + 64 + page): one load from
            // a 1 MiB map. The cold invalidator re-checks the real owners.
            Bytes(0x41, 0x8b, 0x41, 20); // eax = map.pBase
            Bytes(0x01, 0xd0);           // + backing offset = physical address
            Bytes(0xc1, 0xe8, 12);
            MovR10Immediate((long)JITx86_Gekko.InstructionBanksPointer);
            Bytes(0x41, 0x80, 0x7c, 0x02, JITx86_Gekko.CodePageMapOffset, 0);
            int dataPage = Near(0x84);
            if (dynamicWidthOffset < 0)
                { Bytes(0x41, 0xbb); Dword(bytes); }
            else
                { Bytes(0x44, 0x8b, 0x9b); Dword(dynamicWidthOffset); }
            Bytes(0x4c, 0x8d, 0x15); int continuation = length; Dword(0);
            JumpToHandler(HandlerCodeInvalidate);
            Patch(continuation, length);
            Patch(dataPage, length);
        }

        public void FinishColdCodeInvalidation() { }
        private void EmitCodeInvalidateHandler()
        {
            // The Win64 native-chain frame is stable across this cold callback.
            // Save map, offset and R8 before the call; all must be restored for
            // stamp/reservation/update code that follows the store.
            Bytes(0x4c, 0x89, 0x8b); Dword(JITx86_Gekko.Layout.InvalidateSavedMap);
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.Layout.InvalidateSavedOffset);
            Bytes(0x4c, 0x89, 0x83); Dword(JITx86_Gekko.Layout.InvalidateSavedR8);
            Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            // Most stores to a page holding code write data words: when no
            // written word is part of compiled code (cacheValid),
            // InvalidateCodeWrite would change nothing. Check
            // the (at most two) words natively; R9/EDX/R8/RCX stay intact.
            List<int> owned = new();
            Bytes(0x41, 0x0f, 0xbf, 0x41, 30);       // eax = backing index
            MovR10Immediate((long)JITx86_Gekko.InstructionBanksPointer);
            Bytes(0x49, 0x8b, 0x04, 0xc2);           // rax = [banks+rax*8]
            Bytes(0x48, 0x85, 0xc0);
            owned.Add(Near(0x84));
            Bytes(0x41, 0x89, 0xd2);                 // r10d = offset
            Bytes(0x41, 0x83, 0xe2, 3);
            Bytes(0x45, 0x01, 0xda);                 // + width
            Bytes(0x41, 0x83, 0xfa, 8);
            owned.Add(Near(0x87));                   // spans three words
            Bytes(0x46, 0x8d, 0x54, 0x1a, 0xff);     // r10d = last written byte
            for (int word = 0; word < 2; word++)
            {
                if (word == 1) Bytes(0x41, 0x89, 0xd2); // r10d = first written byte
                Bytes(0x41, 0xc1, 0xea, 2);              // word index
                Bytes(0x49, 0xc1, 0xe2, JITx86_Gekko.JitEntryShift); // * sizeof(JitICacheEntry)
                Bytes(0x42, 0xf6, 0x44, 0x10, JITx86_Gekko.JitEntryFlags, // test byte [rax+r10+flags],cacheValid
                    (byte)Gekko.JitICacheEntry.FlagCacheValid);
                owned.Add(Near(0x85));
            }
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            Bytes(0x41, 0xff, 0xe2);                 // data words only: resume
            foreach (int edge in owned) Patch(edge, length);
            Bytes(0x41, 0x0f, 0xbf, 0x49, 30); // ecx = physical backing index
            Bytes(0x45, 0x89, 0xd8); // mov r8d,r11d: exact code-write width
            CallHost((long)(delegate* unmanaged[Cdecl]<int, uint, int, void>)&JITx86_Gekko.NativeInvalidateCodeWrite);
            Bytes(0x4c, 0x8b, 0x8b); Dword(JITx86_Gekko.Layout.InvalidateSavedMap);
            Bytes(0x8b, 0x93); Dword(JITx86_Gekko.Layout.InvalidateSavedOffset);
            Bytes(0x4c, 0x8b, 0x83); Dword(JITx86_Gekko.Layout.InvalidateSavedR8);
            RestoreRegisterBank();
            RestoreMemoryMappings();
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            Bytes(0x41, 0xff, 0xe2);
        }

        // Only if this instruction overwrote source owned by the currently
        // executing block do we return to the native direct-cache dispatcher.
        // Other executable heads may be invalidated without interrupting the
        // current CFG, and the page mapping itself remains selected.
        // The executing block's linked entry; a code write that invalidates
        // that block clears it (X86CodeOwnership).
        private void CmpActiveEntryZero()
        {
            Bytes(0x48, 0x83, 0xbb); Dword(JITx86_Gekko.Layout.ActiveCodeEntry); Byte(0); // cmp qword [entry],0
        }
        private void ExitAfterCodeWrite(uint pc, int retiredBefore)
        {
            CmpActiveEntryZero();
            int stillValid = Near(0x85);
            EmitCfgRetire(retiredBefore + 1);
            ImmEax(unchecked((int)(pc + 4)));
            ExitChain();
            Patch(stillValid, length);
        }

        // An ordinary store needs only a reservation-validity test on the
        // fast path. The address comparison and potential line invalidation
        // run in ONE shared native section, reached only while a lwarx
        // reservation is actually present. Other stores have no extra jump.
        private readonly List<int> reservationColdEdges = new();
        // R9 = page * sizeof(MapEntry) (indexed fast paths) instead of the entry.
        private readonly List<int> reservationIndexedReadEdges = new(), reservationIndexedWriteEdges = new();
        private void EmitStoreReservationCheck(bool indexedWriteMap = false)
        {
            Bytes(0x80, 0xbb); Dword(ReservationValidOffset()); Byte(0); // cmp [rbx+valid],0
            int noReservation = Near(0x84);
            Bytes(0x4c, 0x8d, 0x15); int resume = length; Dword(0);
            Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            (indexedWriteMap ? reservationIndexedWriteEdges : reservationColdEdges).Add(LongJump());
            Patch(resume, length);
            Patch(noReservation, length);
        }
        public void FinishColdReservationCode()
        {
            if (reservationIndexedWriteEdges.Count != 0)
            {
                foreach (int edge in reservationIndexedWriteEdges) Patch(edge, length);
                Bytes(0x4d, 0x01, 0xf1); // r9 = write-map entry pointer
                reservationIndexedWriteEdges.Clear();
                reservationColdEdges.Add(LongJump());
            }
            if (reservationColdEdges.Count == 0) return;
            int start = length;
            foreach (int edge in reservationColdEdges) Patch(edge, start);
            Bytes(0x89, 0xd0);                        // mov eax,edx: backing offset
            Bytes(0x41, 0x03, 0x41, 20);             // add eax,[r9+pBase]
            Imm(0x25, unchecked((int)~31u));
            Bytes(0x3b, 0x83); Dword(ReservationAddressOffset()); // cmp reserved line
            int otherLine = Near(0x85);
            Bytes(0xc6, 0x83); Dword(ReservationValidOffset()); Byte(0);
            Patch(otherLine, length);
            Bytes(0x4c, 0x8b, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
            Bytes(0x41, 0xff, 0xe2); // jmp r10, continue same native store
            reservationColdEdges.Clear();
        }

        private static int ReservationValidOffset()
        {
            Gekko.RuntimeState s = default;
            unsafe { return (int)((byte*)&s.ReservationValid - (byte*)&s); }
        }
        private static int ReservationAddressOffset()
        {
            Gekko.RuntimeState s = default;
            unsafe { return (int)((byte*)&s.ReservationAddress - (byte*)&s); }
        }

        // The TLB publishes complete 4 KiB ordinary RAM pages. Physical pages
        // have flags==1 (or 5 for read-only), while translated pages carry
        // their generation/privilege tag in flags bits other than bit 2.
        // Comparing (flags & ~4) with MapAccessTag works for both map modes.
        // Store permissions are checked independently, on both map modes.
        private void EmitRamMapValidation(bool store, List<int> slow)
        {
            if (store)
            {
                // A writable mapping has flags == MapAccessTag exactly.
                // Read-only mappings have bit 2 set and must enter the MMU
                // fault path. Comparing directly avoids masking flags and
                // testing write permission separately on every store.
                Bytes(0x45, 0x39, 0x79, 24); // cmp [r9+flags],r15d
                slow.Add(Near(0x85));
            }
            else
            {
                // Read views store readable pages with the exact access tag
                // (no read-only bit); device pages carry FLAG_SLOW.
                Bytes(0x45, 0x39, 0x79, 24); // cmp [r9+flags],r15d
                slow.Add(Near(0x85));
            }
        }

        // Retire each executed CFG section into RDI. The
        // deadline compares at backedges, links and linked entries read it
        // directly. Exception paths add the prefix executed inside that
        // section; there are no per-op counters.
        public void EmitCfgRetire(int count)
        {
            if (count == 0) return;
            bool shortCount = count <= 127;
            Bytes(0x48, shortCount ? (byte)0x83 : (byte)0x81, 0xc7); // add rdi,count
            if (shortCount) Byte((byte)count); else Dword(count);
        }
        // EE/IOP-style MarkPolling: after an actual taken backward polling
        // branch, hand the remainder of the CPU slice to the synchronous
        // scheduler instead of repeatedly reading unchanged device state.
        // This is not a 12-cycle dispatcher exit. No opcode is interpreted.
        // Decline the park if a serviceable IRQ or DEC wrap could occur before
        // the slice deadline, in which case the ordinary native backedge runs.
        private void EmitPollingPark(uint targetPC, Gekko cpu, int watchRegister)
        {
            // Observe at least two consecutive *actual* iterations before
            // parking. A loop polling a changing hardware value continues
            // executing normally; no read is silently dropped on first pass.
            LoadEax(watchRegister);
            Bytes(0x3b, 0x83); Dword(JITx86_Gekko.Layout.LastPollValue); // cmp eax,[previous]
            int changedValue = Near(0x85);
            Bytes(0x81, 0xbb); Dword(JITx86_Gekko.Layout.LastPollPC); Dword(unchecked((int)targetPC));
            int otherLoop = Near(0x85);
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.LastPollValid); Byte(0);
            int firstPass = Near(0x84);
            // The main loop runs hardware after this CPU slice. A poll is only
            // safe to park once the branch has actually looped, not at scan time.
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.InterruptPending); Byte(0);
            int pendingExternal = Near(0x85);
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.DecrementerPending); Byte(0);
            int pendingDec = Near(0x85);
            // Check remaining slice budget including the guest instructions
            // already executed within this CFG section.
            Bytes(0x4c, 0x8b, 0x93); Dword(RealSliceEndOffset); // mov r10,[slice end]
            Bytes(0x4c, 0x2b, 0xd7); // sub r10,rdi
            Bytes(0x4d, 0x85, 0xd2); // test r10,r10 (the path is already retired)
            int outOfBudget = Near(0x84); // none left: let the normal backedge exit
            // Native RunX86Chain receives a bounded CPU slice (currently 2048).
            // Avoid overflowing the signed retirement counter on huge requests.
            Bytes(0x49, 0x81, 0xfa); Dword(0x7fffffff); // cmp r10,INT_MAX
            int oversized = Near(0x87);
            // An enabled DEC interrupt cannot be skipped. Use the upper bound
            // on ticks for the remaining slice (phase is at most 11).
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x8000);  // test [MSR],EE
            int masked = Near(0x84);
            EmitElapsedTicks(0);
            Bytes(0x49, 0xb9); Qword((long)(cpu.SPr + Gekko.DEC)); // mov r9,&DEC
            Bytes(0x45, 0x8b, 0x19);                     // r11d = stored DEC
            Bytes(0x41, 0x29, 0xc3);                     // sub r11d,eax: DEC now
            Bytes(0x41, 0x8d, 0x42, 11);                 // lea eax,[r10+11]
            Bytes(0xba); Dword(unchecked((int)0xAAAAAAABu));
            Bytes(0x48, 0x0f, 0xaf, 0xc2);               // imul rax,rdx
            Bytes(0x48, 0xc1, 0xe8, 35);                 // /12
            Bytes(0x41, 0x39, 0xc3);                     // cmp r11d,eax (unsigned)
            int decCrosses = Near(0x82); // jb: DEC may hit -1
            Patch(masked, length);
            // Fill only the actually idle remainder of this *same* CPU slice.
            // The ordinary native link advances TB/DEC and returns to the
            // scheduler with exactly the slice's requested cycle count.
            Bytes(0x48, 0x8b); RbxOperand(7, RealSliceEndOffset); // mov rdi,[slice end]
            Bytes(0xc6, 0x83); Dword(JITx86_Gekko.Layout.PollingMode); Byte(1);
            EmitCfgExit(targetPC, direct: false);
            // Only a new observation rewrites the watcher. Skipped polls
            // preserve the previously confirmed value and branch PC.
            int observed = LongJump();
            int record = length;
            Patch(changedValue, record); Patch(otherLoop, record); Patch(firstPass, record);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.Layout.LastPollValue);
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.Layout.LastPollPC); Dword(unchecked((int)targetPC));
            Bytes(0xc6, 0x83); Dword(JITx86_Gekko.Layout.LastPollValid); Byte(1);
            int normal = length;
            Patch(observed, normal);
            Patch(pendingExternal, normal); Patch(pendingDec, normal);
            Patch(outOfBudget, normal); Patch(oversized, normal);
            Patch(decCrosses, normal);
        }

        // A loop can stay inside one executable CFG block. Check scheduler
        // boundaries only on backward edges; forward straight-line code has
        // no synthetic per-instruction budget gate.
        public int EmitCfgBackedge(uint targetPC, Gekko cpu, int watchRegister, ReadOnlySpan<Assembly.ICacheEntry> copy = default)
        {
            if (watchRegister >= 0) EmitPollingPark(targetPC, cpu, watchRegister);
            // The native CFG owns its loop. The only compulsory scheduler
            // boundary is the CPU slice deadline (which includes the DEC wrap).
            // Sections retire into Cycles as they end. The deadline is the
            // slice end, the DEC wrap, or now when an interrupt became
            // deliverable mid-slice (JITx86_Gekko.PublishTimeDeadline and
            // Gekko.InterruptPending): one compare covers all three.
            int checkBudget = length;
            Bytes(0x48, 0x3b); RbxOperand(7, JITx86_Gekko.SliceEndOffset); // cmp rdi,[deadline]
            if (copy.IsEmpty)
            {
                int taken = Near(0x82);                                    // jb: local target
                EmitCfgExit(targetPC, direct: false);
                return taken;
            }
            int exit = Near(0x83);
            int source = copy[0].Ra, destination = copy[1].Ra;
            int data = copy[0].Rd, counter = copy[2].Rd;
            int step = copy[0].Displacement;
            // LBZU / STBU / ADDIC. / BNE. Four aligned iterations move
            // one host word in either direction. Aligned words are equal
            // or disjoint even through aliases. Both exact tags must pass
            // before the store. Any miss resumes at the original LBZU.
            int floor = step > 0 ? 1 : -4;
            Bytes(0x8b, 0x51, (byte)(source * 4));                     // edx = source
            Bytes(0x44, 0x8b, 0x41, (byte)(destination * 4));          // r8d = destination
            EmitAddEdx(floor);
            Bytes(0x41, 0x83, 0xc0, (byte)floor);
            Bytes(0x41, 0x89, 0xd1);                                   // mov r9d,edx
            Bytes(0x45, 0x09, 0xc1);                                   // or r9d,r8d
            Bytes(0x41, 0xf6, 0xc1, 3);                                // test r9b,3
            int unaligned = Near(0x85);
            Bytes(0x83, 0x79, (byte)(counter * 4), 5);                // cmp count,5
            int tail = Near(0x8c);                                     // jl: leave final iteration scalar
            Bytes(0x48, 0x8d, 0x47, 12);                             // lea rax,[rdi+12]: fourth iteration
            Bytes(0x48, 0x3b); RbxOperand(0, JITx86_Gekko.SliceEndOffset);
            int deadline = Near(0x83);
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, 0x0d, 4);                         // r10 = read bias
            Bytes(0x47, 0x39, 0x7c, 0x0d, 24);
            int readMiss = Near(0x85);
            Bytes(0x45, 0x8b, 0x1c, 0x12);                            // r11d = source word
            Bytes(0x44, 0x89, 0xc2);                                   // mov edx,r8d
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, 0x0e, 12);                        // r10 = write backing
            Bytes(0x47, 0x39, 0x7c, 0x0e, 24);
            int writeMiss = Near(0x85);
            Bytes(0x43, 0x2b, 0x54, 0x0e, 0);
            Bytes(0x45, 0x89, 0x1c, 0x12);                            // store word
            EmitGxStamp();

            // Each positive nonterminal decrement keeps CR0.GT and
            // XER.CA set. The last loaded guest byte depends on direction.
            if (step > 0) Bytes(0x45, 0x0f, 0xb6, 0xdb);               // movzx r11d,r11b
            else Bytes(0x41, 0xc1, 0xeb, 24);                         // shr r11d,24
            Bytes(0x44, 0x89, 0x59, (byte)(data * 4));
            Bytes(0x83, 0x41, (byte)(source * 4), (byte)(step * 4));
            Bytes(0x83, 0x41, (byte)(destination * 4), (byte)(step * 4));
            Bytes(0x83, 0x69, (byte)(counter * 4), 4);
            LoadCachedGpr();
            EmitCfgRetire(16);
            Patch(LongJump(), checkBudget);

            Patch(tail, length); Patch(deadline, length);
            Patch(unaligned, length);
            Patch(readMiss, length); Patch(writeMiss, length);
            int withinBudget = LongJump();
            Patch(exit, length);
            EmitCfgExit(targetPC, direct: false);
            return withinBudget;
        }

        // Dynamic LR/CTR branches share one native local-target table per
        // compiled block. The source PC in volatile R8D lets the table tell
        // backward CFG edges from forward local returns; R10 names this
        // site's exit cell (the last target it linked), which a site without
        // predicted local returns tests first. Returns the table jump.
        public int EmitCfgDynamicSite(uint sourcePC, bool checkCell)
        {
            Bytes(0x41, 0xb8); Dword(unchecked((int)sourcePC)); // mov r8d,sourcePC
            if (LinkPage == uint.MaxValue) return LongJump();
            Bytes(0x4c, 0x8d, 0x15); linkSites.Add(length); Dword(0); // lea r10,[rip+cell]
            if (!checkCell) return LongJump();
            Bytes(0x41, 0x3b, 0x42, 0x08);                             // cmp eax,[r10+8]
            int table = Near(0x85);
            Bytes(0x41, 0xff, 0x22);                                   // jmp [r10]
            return table;
        }
        // Local-target membership is tested before any scheduler work.
        // JE fixups from this first table all enter the same local-target
        // handler. The final exact-address dispatch is emitted once.
        public int EmitCfgTargetEqualTest(uint targetPC)
        {
            Bytes(0x3D); Dword(unchecked((int)targetPC)); // cmp eax,target
            return Near(0x84); // JE: matched local target
        }
        public int EmitCfgBelowJump() => Near(0x82); // jb after a target compare
        public int EmitCfgSourceBeforeTargetTest(uint targetPC)
        {
            Bytes(0x41, 0x81, 0xf8); Dword(unchecked((int)targetPC)); // cmp r8d,targetPC
            return Near(0x82); // jb: this is a forward (not backward) edge
        }
        public int EmitCfgJump() => LongJump();
        public void PatchCfgJump(int patchAt, int target) => Patch(patchAt, target);
        // LR/CTR successor outside the block (EAX, R10 = the site's exit
        // cell): the cell caches the last target it linked (PC and linked
        // entry); another target takes the resolve link, which relinks it.
        // Once the cell holds one, further targets go through the shared table
        // (IndirectTable) and leave it alone.
        public void EmitCfgTableExit(bool checkCell)
        {
            if (LinkPage == uint.MaxValue) { ExitChain(); return; }
            if (checkCell)
            {
                Bytes(0x41, 0x3b, 0x42, 0x08);                         // cmp eax,[r10+8]
                int other = ShortJump(0x75);
                Bytes(0x41, 0xff, 0x22);                               // jmp [r10]
                PatchShort(other, length);
            }
            Bytes(0x41, 0x83, 0x7a, 0x08, 0x00);                       // cmp dword [r10+8],0
            NearToHandler(0x84, HandlerChainResolve);
            Bytes(0x8d, 0x14, 0x85); Dword(0);                         // lea edx,[rax*4]
            Bytes(0x81, 0xe2); Dword((JITx86_Gekko.IndirectCells - 1) * 16);
            Bytes(0x4c, 0x8d, 0x15); RipConstant((int)(JITx86_Gekko.IndirectTable - JITx86_Gekko.QuantConstants)); // lea r10,[rip+table]
            Bytes(0x49, 0x01, 0xd2);                                   // add r10,rdx
            Bytes(0x41, 0x3b, 0x42, 0x08);                             // cmp eax,[r10+8]
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x41, 0xff, 0x22);                                   // jmp [r10]
        }
        public void EmitCfgExit(uint pc, bool direct = true)
        {
            ImmEax(unchecked((int)pc));
            // Direct block link: a constant successor jumps through its own
            // exit cell. The cell starts at the chain's
            // resolve link, which does the link's work and then points the
            // cell at the dispatched block's linked entry; that entry repeats
            // the link's retirement, budget, interrupt and head checks, and
            // anything they do not pass goes back to the resolve link. (An
            // open FP run is closed by the link, so such an exit keeps it.)
            if (direct && LinkPage != uint.MaxValue)
            {
                Bytes(0x4c, 0x8d, 0x15); linkSites.Add(length); Dword(0); // lea r10,[rip+cell]
                Bytes(0x41, 0xff, 0x22);                                   // jmp [r10]
                return;
            }
            ExitChain();
        }

        // Chain block (head page): its exits link directly (none: ~0).
        internal uint LinkPage = uint.MaxValue;
        private readonly List<int> linkSites = new();
        internal IReadOnlyList<int> LinkSites => linkSites;
        internal const int LinkedEntryBytes = 41, FarEntryBytes = 49;
        internal static readonly int GprBankOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->GprBank));
        // mov rcx,[rbx+GprBank]: RCX = the GPR bank after a clobber.
        private void RestoreRegisterBank() { Bytes(0x48, 0x8b); RbxOperand(1, GprBankOffset); }
        internal static readonly int LinkFarCellOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->LinkFarCell));

        // What the native page select derives for a block's instruction page
        // (from its map entry at compile time), and the block's head.
        internal readonly record struct LinkInfo(nint Head, uint Page, bool Translated, nint MapEntry,
            uint VirtualBase, uint PhysicalBase, int Backing, nint Cache, uint Count, uint PhysicalPage, short RamType)
        {
            internal nint Selection { get; init; }
        }
        // Linked entries, the first bytes of every chain block (its head entry
        // follows). Reached only through an exit cell with EAX = this block's
        // PC and R10 = the cell. Together they are the link's normal path for
        // this block; anything they do not pass goes to the resolve link,
        // which does the link's work. Fixed encodings: the sizes are constants.
        //
        // Far entry: the native page select for this block's page. Whatever
        // changes the translation mode clears CodeValid, which the near entry
        // tests, so the mode is the last select's: its CodeTag. The page's
        // selection record names the tag it was last checked with; under
        // another one the map entry is compared with what it held when the
        // block was compiled (out of line). It installs the record as one.
        internal void EmitLinkedEntries(in LinkInfo link)
        {
            int start = length;
            LinkInfo target = link;
            Bytes(0x49, 0xb9); Qword(link.Selection);                             // r9 = selection
            Bytes(0x41, 0x8b, 0x51, 28);                                          // edx = the tag it was checked with
            Bytes(0x3b, 0x93); Dword(CodeTagOffset);                              // cmp edx,[tag]
            int check = Near(0x85), selected = length;
            Bytes(0x41, 0x0f, 0x10, 0x01);                                        // movups xmm0,[r9]
            Bytes(0x41, 0x0f, 0x10, 0x49, 16);                                    // movups xmm1,[r9+16]
            Bytes(0x0f, 0x11, 0x83); Dword(JITx86_Gekko.JitInstructionCacheOffset);
            Bytes(0x0f, 0x11, 0x8b); Dword(JITx86_Gekko.JitInstructionCacheOffset + 16);
            DeferStub(check, () =>
            {
                Bytes(0x49, 0xb9); Qword(target.MapEntry);                        // r9 = map entry
                Bytes(0x8b, 0x93); Dword(CodeTagOffset);                          // edx = tag
                if (target.Translated)
                {
                    Bytes(0x45, 0x8b, 0x41, 24);                                  // r8d = flags
                    Bytes(0x41, 0x83, 0xe0, 0xfb);                                // but for read-only
                    Bytes(0x41, 0x39, 0xd0);                                      // cmp r8d,edx
                }
                else Bytes(0x83, 0xfa, unchecked((byte)JITx86_Gekko.CodeTagPhysical));
                NearToHandler(0x85, HandlerChainResolve);
                Bytes(0x41, 0x81, 0x79, 28); Dword((ushort)target.RamType | target.Backing << 16); // RAM type, backing
                NearToHandler(0x85, HandlerChainResolve);
                Bytes(0x41, 0x81, 0x39); Dword(unchecked((int)target.VirtualBase));
                NearToHandler(0x85, HandlerChainResolve);
                Bytes(0x41, 0x81, 0x79, 20); Dword(unchecked((int)target.PhysicalBase));
                NearToHandler(0x85, HandlerChainResolve);
                Bytes(0x49, 0xb9); Qword(target.Selection);
                Bytes(0x41, 0x89, 0x51, 28);                                      // mov [r9+28],edx
                Patch(LongJump(), selected);
            });
            if (length - start != FarEntryBytes)
                throw new InvalidOperationException($"Gekko far linked entry is {length - start} bytes, expected {FarEntryBytes}.");
            EmitNearLinkedEntry();
        }

        // At an idle loop's head: the first time in a slice, its turns may be skipped.
        private static readonly unsafe int IdleGateOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->IdleGate));
        internal void EmitIdleCheck(uint pc)
        {
            Bytes(0x48, 0x3b); RbxOperand(7, IdleGateOffset);                     // cmp rdi,[gate]
            int first = Near(0x82);
            ulong meta = ((ulong)pc << 32) | (byte)JITx86_Gekko.ModeIdle;
            DeferStub(first, () =>
            {
                Bytes(0x49, 0xbb); Qword(unchecked((long)meta));
                JumpToHandler(HandlerModeSwitch);
            });
        }

        // Entry stub (see JITx86_Gekko.CompileEntryStub): the linked entries of
        // a label's page, its entry count (a data cell; when it runs out the
        // stub is replaced by a compiled head), the head's SO guard when its
        // block assumed SO clear, then a rel32 jump to the label. Returns the
        // displacement offsets of the count and the jump, patched once the
        // stub is placed.
        internal (int Count, int Jump) EmitEntryStub(in LinkInfo link, uint pc, bool soAssumed, int cachedGpr)
        {
            BeginChain();
            RelativeChainLink = true;
            LinkPage = pc >> 12;
            EmitLinkedEntries(link);
            if (JITx86_Gekko.IsIdleLoop(pc)) EmitIdleCheck(pc);
            Bytes(0x83, 0x2d); int count = length; Dword(0); Byte(1);           // sub dword [rip+count],1
            int expired = Near(0x82);                                             // jb: promote
            ulong meta = ((ulong)pc << 32) | (byte)JITx86_Gekko.ModePromote;
            DeferStub(expired, () =>
            {
                Bytes(0x49, 0xbb); Qword(unchecked((long)meta));
                JumpToHandler(HandlerModeSwitch);
            });
            SoAssumed = soAssumed;
            EmitSoGuard(pc);
            CachedGpr = cachedGpr;                                                // the block's cached GPR
            LoadCachedGpr();
            CachedGpr = -1;
            int jump = LongJump();
            FinishDeferredStubs();
            return (count, jump);
        }

        // Near entry: the source path's retirement against the slice deadline
        // (which includes the DEC wrap), then a recorded error and the
        // selected instruction page in one compare. A near fill happens only
        // when the resolve dispatched without a page select, so the source
        // block's page is this block's: the selection that dispatched the
        // source maps this PC to the same head. A block that is no longer its
        // head's entry starts with a jump to the resolve link instead
        // (JITx86_Gekko.RetireEntry). RCX = GPR bank, as in every block.
        private void EmitNearLinkedEntry()
        {
            int start = length;
            // The source path is already retired into Cycles; the deadline
            // also covers an interrupt that became deliverable (see
            // EmitCfgBackedge), so no separate interrupt tests here.
            Bytes(0x48, 0x3b); RbxOperand(7, JITx86_Gekko.SliceEndOffset);       // cmp rdi,[deadline]
            NearToHandler(0x83, HandlerChainResolve);                             // jae
            Bytes(0x48, 0x83); RbxOperand(7, JITx86_Gekko.ErrorOffset); Byte(0);  // cmp qword [error, page to select],0
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x4c, 0x8d, 0x1d); Dword(start + LinkedEntryBytes - (length + 4)); // r11 = entry
            Byte(0x89); RbxOperand(0, JITx86_Gekko.PCOffset);
            Bytes(0x4c, 0x89); RbxOperand(3, JITx86_Gekko.Layout.ActiveCodeEntry);
            if (length - start != LinkedEntryBytes)
                throw new InvalidOperationException($"Gekko linked entry is {length - start} bytes, expected {LinkedEntryBytes}.");
        }

        public void BeginChain()
        {
            length = 0;
            ColdAt = -1;
            coldLinks.Clear();
            BeginCfgSection();
            BranchTerminal = SoAssumed = false;
            CachedGpr = -1;
            BranchFails.Clear(); linkSites.Clear(); handlerJumps.Clear(); slowRecords.Clear(); constantRefs.Clear();
            deferredStubs.Clear(); deferredMemory.Clear(); fpTrapStubs.Clear();
            readColdEdges.Clear(); writeColdEdges.Clear(); codeInvalidateEdges.Clear();
            reservationColdEdges.Clear(); reservationIndexedReadEdges.Clear(); reservationIndexedWriteEdges.Clear();
            fpStatusColdEdges.Clear(); fpClassColdEdges.Clear(); fpMergeColdEdges.Clear();
            storeSingleColdEdges.Clear(); loadSingleColdEdges.Clear();
            handlerFaultEdges.Clear(); handlerCodeExitEdges.Clear();
        }

        public void BeginStandalone()
        {
            Bytes(0x53, 0x41, 0x54, 0x48, 0x83, 0xec, 0x28);
            Bytes(0x49, 0x89, 0xcc); // R12 = input GPR bank
        }

        public void FinishStandalone()
        {
            Bytes(0x48, 0x83, 0xc4, 0x28, 0x41, 0x5c, 0x5b, 0xc3);
        }

        // Branches end their CFG section; the block compiler links the
        // successors. The body applies the section's retirement first (the
        // condition tests' flags select the successor), then LR/CTR effects,
        // then the tests: a failed test jumps through BranchFails to the
        // fallthrough link, the taken path continues (EAX = target for
        // LR/CTR branches, which enter the shared dynamic target table).
        internal readonly List<int> BranchFails = new();
        // A failed-test jcc (rel32 at failAt) directly followed by the taken
        // edge's plain jmp (the last bytes emitted) becomes one inverted jcc to
        // the taken target; the not-taken path then falls through.
        internal bool InvertBranchOverJump(int failAt, int jumpAt)
        {
            if (failAt + 4 != jumpAt || length != jumpAt + 5 || code[jumpAt] != 0xe9 ||
                code[failAt - 2] != 0x0f || (code[failAt - 1] & 0xf0) != 0x80) return false;
            code[failAt - 1] ^= 1;
            length = jumpAt;
            return true;
        }
        internal bool BranchTerminal;
        internal int ConditionalFmrDestination = -1, ConditionalFmrSource;
        // Compile-time forwarding for an immediately preceding comparison.
        // CR is already written through; EDX only avoids reloading that value.
        private bool comparisonCrInEdx;
        // The CR field of that comparison: DL holds its four bits.
        private int comparisonField;
        // Where the host flags of that comparison still stand.
        private int comparisonFlagsAt = -1;
        private bool comparisonSigned;
        private bool EmitBranch(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            BranchFails.Clear();
            BranchTerminal = false;
            int lr = (160 + Gekko.LR) * 4, ctr = (160 + Gekko.CTR) * 4;
            if (op.Index == Assembly.OpIndexes.ASM_B)
            {
                EmitCfgRetire(retiredBefore + 1);
                if (op.LK != 0) { Bytes(0xc7, 0x81); Dword(lr); Dword(unchecked((int)(pc + 4))); }
                return true;
            }
            if (op.Index is not (Assembly.OpIndexes.ASM_BC or Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR))
                return false;
            if (op.Index == Assembly.OpIndexes.ASM_BCCTR && (op.BO & 4) == 0)
            {
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                BranchTerminal = true;
                return true;
            }
            if (ConditionalFmrDestination >= 0)
            {
                // The preceding compare proved FP access and left this CR
                // field in EDX. FMR selects raw ps0 bits and leaves ps1 alone.
                EmitCfgRetire(retiredBefore + 2);
                Bytes(0xf6, 0xc2, (byte)(8 >> (op.BI & 3)));           // test dl,bit
                Bytes(0x48, 0x8b, 0x81); Dword(128 + ConditionalFmrDestination * 16);
                Bytes(0x48, 0x0f, (op.BO & 8) == 0 ? (byte)0x44 : (byte)0x45, 0x81);
                Dword(128 + ConditionalFmrSource * 16);
                Bytes(0x48, 0x89, 0x81); Dword(128 + ConditionalFmrDestination * 16);
                ForgetHostFpr(ConditionalFmrDestination);
                return true;
            }
            int bit = op.BI & 3;
            bool hostFlags = comparisonCrInEdx && comparisonFlagsAt == length && (op.BI >> 2) == comparisonField &&
                bit < 3 && (op.BO & 20) == 4;
            if (hostFlags)
            {
                bool shortCount = retiredBefore < 127;
                Bytes(0x48, 0x8d, shortCount ? (byte)0x7f : (byte)0xbf);  // lea rdi,[rdi+count]: keeps the flags
                if (shortCount) Byte((byte)(retiredBefore + 1)); else Dword(retiredBefore + 1);
            }
            else EmitCfgRetire(retiredBefore + 1);
            bool register = op.Index != Assembly.OpIndexes.ASM_BC;
            // BCLR with LK branches to the LR value before the link update.
            bool savedTarget = op.Index == Assembly.OpIndexes.ASM_BCLR && op.LK != 0;
            if (savedTarget) { Bytes(0x44, 0x8b, 0x91); Dword(lr); }   // mov r10d,[LR]
            if (op.LK != 0) { Bytes(0xc7, 0x81); Dword(lr); Dword(unchecked((int)(pc + 4))); }
            if ((op.BO & 4) == 0)
            {
                Bytes(0x83, 0xa9); Dword(ctr); Byte(1);                // sub dword [CTR],1
                BranchFails.Add(Near((op.BO & 2) == 0 ? (byte)0x84 : (byte)0x85));
            }
            if ((op.BO & 16) == 0)
            {
                // RecordCr0 writes CR through but preserves its signed result
                // in EAX. An adjacent LT/GT/EQ branch can test that result;
                // SO and other fields still read their architectural CR bits.
                if (hostFlags)
                {
                    byte failed = bit == 2 ? (byte)0x85 : comparisonSigned ? (byte)(0x8d + bit) : bit == 0 ? (byte)0x83 : (byte)0x86;
                    if ((op.BO & 8) == 0) failed ^= 1;
                    BranchFails.Add(Near(failed));
                }
                else if (cr0ResultInEax && op.BI < 3)
                {
                    Bytes(0x85, 0xc0); // test eax,eax
                    byte failed = op.BI switch { 0 => 0x89, 1 => 0x8e, _ => 0x85 };
                    if ((op.BO & 8) == 0) failed ^= 1;
                    BranchFails.Add(Near(failed));
                }
                else
                {
                    if (comparisonCrInEdx && (op.BI >> 2) == comparisonField) Bytes(0xf6, 0xc2); // test dl,bit
                    else { Byte(0xf6); RbxOperand(0, CrFieldOffset(op.BI >> 2)); }                // test byte [field],bit
                    Byte((byte)(8 >> (op.BI & 3)));
                    BranchFails.Add(Near((op.BO & 8) != 0 ? (byte)0x84 : (byte)0x85));
                }
            }
            if (register)
            {
                if (savedTarget) Bytes(0x44, 0x89, 0xd0);               // mov eax,r10d
                else LoadSpecialEax(op.Index == Assembly.OpIndexes.ASM_BCLR ? Gekko.LR : Gekko.CTR);
                Bytes(0x83, 0xe0, 0xfc);                                // and eax,~3
            }
            return true;
        }

        private bool EmitComparison(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool signed = op.Index is Assembly.OpIndexes.ASM_CMP or Assembly.OpIndexes.ASM_CMPI;
            if (!signed && op.Index is not (Assembly.OpIndexes.ASM_CMPL or Assembly.OpIndexes.ASM_CMPLI)) return false;
            if ((op.Rd & 1) != 0)
            {
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                return true;
            }
            int field = op.Rd >> 2;
            comparisonField = field;
            comparisonFlagsAt = -1;
            if (SoAssumed)
            {
                // EDX forwards the field to an adjacent BC.
                if (op.Index is Assembly.OpIndexes.ASM_CMPI or Assembly.OpIndexes.ASM_CMPLI)
                {
                    int value = signed ? op.Displacement : op.Immediate;
                    bool short8 = signed ? value is >= -128 and <= 127 : value is >= 0 and <= 127;
                    Byte(short8 ? (byte)0x83 : (byte)0x81);                        // cmp dword [GPR],imm
                    if (eaxSource == op.Ra) Byte(0xf8);
                    else if (IsCached(op.Ra)) Byte(0xfd);
                    else Bytes(0x79, (byte)(op.Ra * 4));
                    if (short8) Byte((byte)value); else Dword(value);
                }
                else
                {
                    if (eaxSource == op.Rb && op.Ra != op.Rb) { Byte(0x39); GprSource(0, op.Ra); } // cmp GPR,eax
                    else { LoadEax(op.Ra); Byte(0x3b); GprSource(0, op.Rb); }
                }
                Bytes(0xba); Dword(2);                                         // mov edx,EQ
                CmovCrBit(signed ? (byte)0x4c : (byte)0x42, CrLt);             // cmovl/b
                CmovCrBit(signed ? (byte)0x4f : (byte)0x47, CrGt);             // cmovg/a
                StoreCrFieldDl(field);
                comparisonFlagsAt = length;
                comparisonSigned = signed;
                return true;
            }
            LoadEax(op.Ra);
            if (op.Index is Assembly.OpIndexes.ASM_CMPI or Assembly.OpIndexes.ASM_CMPLI)
            {
                Imm(0x3d, signed ? op.Displacement : op.Immediate);
            }
            else
            {
                Byte(0x3b); GprSource(0, op.Rb);
            }
            // XER.SO is merged out of line only when it is set.
            Bytes(0xba); Dword(2);                                // mov edx,EQ
            Bytes(0x41, 0xb9); Dword(8);                          // mov r9d,LT
            Bytes(0x41, 0x0f, signed ? (byte)0x4c : (byte)0x42, 0xd1); // cmovl/b edx,r9d
            Bytes(0x41, 0xb9); Dword(4);                          // mov r9d,GT
            Bytes(0x41, 0x0f, signed ? (byte)0x4f : (byte)0x47, 0xd1); // cmovg/a edx,r9d
            Bytes(0x0f, 0xba, 0xa1); Dword((160 + Gekko.XER) * 4); Byte(31); // bt [XER],31
            int summaryOverflow = Near(0x82);                     // jc
            int merge = length;
            StoreCrFieldDl(field);
            DeferStub(summaryOverflow, () =>
            {
                Bytes(0x83, 0xca, 1);                             // or edx,SO
                int back = LongJump(); Patch(back, merge);
            });
            return true;
        }

        // Privileged SPR access remains native and raises the same supervisor
        // Program exception as the Gekko architectural instruction handler.
        private void EmitSprPrivilegeCheck(uint pc, int retiredBefore)
        {
            // A change to MSR.PR exits the section. Keep the first
            // privileged instruction's fault PC and retirement count.
            if (supervisorChecked) return;
            supervisorChecked = true;
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x4000); // MSR.PR
            int supervisor = Near(0x84); // allowed when PR == 0
            EmitFault(Gekko.EXC_Program, 0x00040000u, pc, retiredBefore);
            Patch(supervisor, length);
        }

        private bool EmitSpecial(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_DCBI:
                case Assembly.OpIndexes.ASM_TLBSYNC:
                    // The backing is synchronous. Keep the privilege fault
                    // and the exact slice boundary. The CFG can continue
                    // locally without dispatching the next instruction.
                    EmitSprPrivilegeCheck(pc, retiredBefore);
                    EmitCfgRetire(retiredBefore + 1);
                    Bytes(0x48, 0x3b); RbxOperand(7, JITx86_Gekko.SliceEndOffset);
                    int expired = Near(0x83);
                    DeferStub(expired, () => EmitCfgExit(pc + 4, direct: false));
                    return true;
                case Assembly.OpIndexes.ASM_MFCR:
                    JoinCrEax(); StoreEax(op.Rd); return true;
                case Assembly.OpIndexes.ASM_MFMSR:
                    // Supervisor-only register read: native, as the hardware
                    // boundary did it (Program exception in user mode).
                    EmitSprPrivilegeCheck(pc, retiredBefore);
                    Bytes(0x8b, 0x81); Dword(1201 * 4);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MFSPR:
                    if ((op.SPR & 16) != 0) EmitSprPrivilegeCheck(pc, retiredBefore);
                    if (op.SPR is 268 or 269)
                    {
                        // The architectural time-base aliases read the same
                        // CPU-owned value as MFTB, without a hardware callback.
                        EmitReadTimeBase(op.SPR, retiredBefore);
                    }
                    else if (op.SPR == Gekko.DEC)
                    {
                        EmitElapsedTicks(retiredBefore);
                        Bytes(0xf7, 0xd8); // neg eax
                        Bytes(0x03, 0x81); Dword((160 + Gekko.DEC) * 4); // DEC at last sync minus elapsed ticks
                    }
                    else LoadSpecialEax(op.SPR);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MFTB:
                    if (op.SPR is not (268 or 269)) return false;
                    // MFTB has its own unprivileged ISA semantics; MFSPR to
                    // the same SPR encoding still follows MFSPR protection.
                    EmitReadTimeBase(op.SPR, retiredBefore);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MTSPR:
                    if (!X86ControlFlowRules.IsNativeSprWrite(op.SPR)) return false;
                    if ((op.SPR & 16) != 0) EmitSprPrivilegeCheck(pc, retiredBefore);
                    LoadEax(op.Rd);
                    if (op.SPR == Gekko.XER) Imm(0x25, unchecked((int)0xE000007F));
                    if (op.SPR == 921) Bytes(0x83, 0xe0, 0xfe);    // WPAR: BNE reads clear
                    StoreSpecialEax(op.SPR);
                    if (op.SPR == 921)
                    {
                        // Writing WPAR resets the write-gather pipe: a partial
                        // burst is discarded (pinned gather byte count = 0).
                        Bytes(0x49, 0xba); Qword((long)JITx86_Gekko.FifoCountPointer); // r10 = count
                        Bytes(0x41, 0xc7, 0x02); Dword(0);                              // mov dword [r10],0
                    }
                    // HID2.PSE can change without ending this CFG section.
                    // Any following paired instruction must test its new value.
                    if (op.SPR == 920) InvalidatePairedSection();
                    return true;
                case Assembly.OpIndexes.ASM_SYNC:
                case Assembly.OpIndexes.ASM_ISYNC:
                case Assembly.OpIndexes.ASM_EIEIO:
                case Assembly.OpIndexes.ASM_DCBF:
                case Assembly.OpIndexes.ASM_DCBST:
                case Assembly.OpIndexes.ASM_DCBT:
                case Assembly.OpIndexes.ASM_DCBTST:
                case Assembly.OpIndexes.ASM_ICBI: // code changes are followed by the stores
                    return true; // all hardware and CPU ordering is synchronous
            }
            return false;
        }

        // PowerPC trap conditions run as native x64 comparisons. On a matching
        // condition the current instruction raises the guest Program exception;
        // it must not execute an interpreter handler or count as retired.
        private bool EmitTrap(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Index is not (Assembly.OpIndexes.ASM_TW or Assembly.OpIndexes.ASM_TWI))
                return false;
            if ((op.Rd & 31) == 0) return true;
            LoadEax(op.Ra);
            if (op.Index == Assembly.OpIndexes.ASM_TW)
            {
                Byte(0x3b); GprSource(0, op.Rb); // cmp eax,[rcx+RB]
            }
            else
            {
                Imm(0x3d, op.Displacement); // cmp eax,signed immediate
            }
            List<int> triggers = new();
            if ((op.Rd & 16) != 0) triggers.Add(Near(0x8c)); // signed LT
            if ((op.Rd & 8) != 0) triggers.Add(Near(0x8f));  // signed GT
            if ((op.Rd & 4) != 0) triggers.Add(Near(0x84));  // EQ
            if ((op.Rd & 2) != 0) triggers.Add(Near(0x82));  // unsigned LT
            if ((op.Rd & 1) != 0) triggers.Add(Near(0x87));  // unsigned GT
            int noTrap = LongJump();
            foreach (int at in triggers) Patch(at, length);
            EmitFault(Gekko.EXC_Program, 0x00020000u, pc, retiredBefore);
            Patch(noTrap, length);
            return true;
        }

        // LMW/STMW are single PowerPC instructions. Select the ordinary mapped
        // RAM path once for the entire word range, keeping the source EA in the
        // native runtime state (LMW may overwrite the source base GPR).
        // Cross-page, MMIO, and invalid maps retain per-word MMU semantics in
        // a cold native loop, including partial register/write completion.
        private bool EmitMultipleMemory(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            bool store = op.Index == Assembly.OpIndexes.ASM_STMW;
            if (!store && op.Index != Assembly.OpIndexes.ASM_LMW) return false;
            int byteCount = (32 - op.Rd) * 4;
            int firstRegister = op.Rd;
            if (op.Ra == 0) Bytes(0x31, 0xd2); // xor edx,edx
            else LoadEdx(op.Ra);
            if (op.Displacement is >= -128 and <= 127) Bytes(0x83, 0xc2, (byte)op.Displacement); // add edx,D
            else { Bytes(0x81, 0xc2); Dword(op.Displacement); }
            Bytes(0xf6, 0xc2, 3); // test dl,3: alignment before the first transfer
            int misaligned = Near(0x85);

            // Every word must fit the same virtual 4 KiB page (RAM mappings
            // are whole pages, so the backing span is one page too). Device,
            // code, protected and stale pages fail the exact tag compare.
            List<int> slow = new();
            Bytes(0x89, 0xd0); // mov eax,edx
            Bytes(0x25); Dword(0xfff);
            Bytes(0x3d); Dword(4096 - byteCount);
            slow.Add(Near(0x87)); // ja cold
            PageIndexR9(); // r9 = page * sizeof(MapEntry)
            Bytes(0x4d, 0x01, store ? (byte)0xf1 : (byte)0xe9); // add r9,r14/r13
            Bytes(0x4d, 0x8b, 0x51, store ? (byte)12 : (byte)4); // r10 = backing (store) / host bias (load)
            EmitRamMapValidation(store, slow);
            if (store) Bytes(0x41, 0x2b, 0x11); // offset = EA - map.vBase

            EmitMultipleMoves(in op, 0);
            if (store) EmitGxStamp();
            int resume = length;

            DeferStub(misaligned, () =>
            {
                StoreEdx(160 + Gekko.DAR);
                Bytes(0xc7, 0x81); Dword((160 + Gekko.DSISR) * 4);
                Dword(store ? 0x02000000 : 0);
                Bytes(0xc7, 0x83); Dword(JITx86_Gekko.ErrorOffset); Dword(Gekko.EXC_Alignment);
                EmitCfgRetire(retiredBefore);
                ImmEax(unchecked((int)pc));
                ExitChain();
            });

            // Cold native loop (EDX = EA on every edge): one MMU callback
            // per word, observing partial completion if a later word faults
            // or crosses pages.
            DeferStub(slow, () =>
            {
                Bytes(0x89, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
                Bytes(0x41, 0xb9); Dword(firstRegister); // r9d = current GPR index
                int coldLoop = length;
                Bytes(0x44, 0x89, 0x4c, 0x24, 0x20); // preserve register across call
                Bytes(0x8b, 0x8b); Dword(JITx86_Gekko.MultipleAddressOffset); // ecx = EA
                Bytes(0x44, 0x89, 0xca); // edx = current register
                Bytes(0x83, 0xea, (byte)firstRegister); // displacement index (0..31)
                Bytes(0xc1, 0xe2, 2);
                Bytes(0x01, 0xd1); // ecx += index*4
                Bytes(0x44, 0x89, 0xca); // edx = source/dest GPR index
                Bytes(0x41, 0xb8); Dword(32); // r8d = word width
                unsafe { CallHost(store ? (long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryWrite :
                        (long)(delegate* unmanaged[Cdecl]<uint, int, int, int>)&JITx86_Gekko.MemoryRead); }
                Bytes(0x85, 0xc0); // result != 0 -> exception
                int fault = Near(0x85);
                Bytes(0x44, 0x8b, 0x4c, 0x24, 0x20);
                Bytes(0x41, 0xff, 0xc1);
                Bytes(0x41, 0x83, 0xf9, 32);
                int moreCold = Near(0x85); Patch(moreCold, coldLoop);
                RestoreRegisterBank();
                RestoreMemoryMappings();
                if (store) ExitAfterCodeWrite(pc, retiredBefore);
                int back = LongJump(); Patch(back, resume);
                Patch(fault, length);
                Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
                EmitCfgRetire(retiredBefore);
                ImmEax(unchecked((int)pc));
                ExitChain();
            });
            return true;
        }

        private void EmitMultipleMoves(in Assembly.ICacheEntry op, int at)
        {
            bool store = op.Index == Assembly.OpIndexes.ASM_STMW;
            // The GPR bank and RAM use the same host word order. Copy
            // four registers per move pair, keeping the tail inside the
            // bank. EDX already holds the address even if LMW replaces RA.
            for (int register = op.Rd; register < 32; register++)
            {
                int offset = at + (register - op.Rd) * 4;
                if (register <= 28)
                {
                    if (store)
                    {
                        Bytes(0xf3, 0x0f, 0x6f, 0x41, (byte)(register * 4));
                        Bytes(0xf3, 0x41, 0x0f, 0x7f); GroupRamOperand(offset);
                    }
                    else
                    {
                        Bytes(0xf3, 0x41, 0x0f, 0x6f); GroupRamOperand(offset);
                        Bytes(0xf3, 0x0f, 0x7f, 0x41, (byte)(register * 4));
                    }
                    register += 3;
                    continue;
                }
                if (store)
                {
                    Bytes(0x8b, 0x41, (byte)(register * 4)); // mov eax,[GPR]
                    Bytes(0x41, 0x89); GroupRamOperand(offset); // mov [r10+rdx+d],eax
                }
                else
                {
                    Bytes(0x41, 0x8b); GroupRamOperand(offset); // mov eax,[r10+rdx+d]
                    Bytes(0x89, 0x41, (byte)(register * 4)); // mov [GPR],eax
                }
            }
        }

        // The first seven aligned STWs of a GX gather burst are pure writes
        // into the pinned 32-byte hardware gather latch. Generate the store
        // directly in the native Gekko block. The eighth STW, mixed widths,
        // invalid mappings, and all FIFO side effects stay on the original
        // bus path. No managed callback is executed for these seven stores.
        // R8D still carries the effective address for update-form stores.
        private int EmitNativeFifoGather32(int register, bool update, int baseRegister,
            List<int> rejected)
        {
            // Never bypass a stale translated map, a protected write, or an
            // address that maps to some other physical hardware controller.
            Bytes(0x41, 0x8b, 0x41, 24); // eax = flags
            Imm(0x25, unchecked((int)~TLB.FLAG_SLOW));
            Bytes(0x44, 0x39, 0xf8);     // cmp eax,r15d
            rejected.Add(Near(0x85));
            Bytes(0x89, 0xD0); // eax = effective address
            Bytes(0x41, 0x2B, 0x01); // eax -= MapEntry.vBase
            Bytes(0x41, 0x03, 0x41, 20); // eax += MapEntry.pBase
            Bytes(0x25); Dword(unchecked((int)~31u)); // physical gather window
            Bytes(0x3D); Dword(0x0C008000);
            rejected.Add(Near(0x85));
            Bytes(0x49, 0xBA); Qword((long)JITx86_Gekko.FifoCountPointer); // r10 = counter
            Bytes(0x45, 0x8B, 0x1A); // r11d = gather byte count
            Bytes(0x41, 0x83, 0xFB, 28); // if count>=28, commit via CP bus
            rejected.Add(Near(0x83)); // JAE
            Byte(0x8B); GprSource(2, register); // edx = guest value
            Bytes(0x0F, 0xCA); // bswap edx: gather bytes are guest ordered
            Bytes(0x48, 0xB8); Qword((long)JITx86_Gekko.FifoGatherPointer);
            Bytes(0x4C, 0x01, 0xD8); // add rax,r11: direct pinned gather offset
            Bytes(0x89, 0x10); // mov [rax],edx
            Bytes(0x41, 0x83, 0x02, 4); // add dword [r10],4
            // Profiling counters are also pinned; count this exact bus write
            // without a managed callback or a per-slice reporting function.
            Bytes(0x48, 0xB8); Qword((long)JITx86_Gekko.FifoMetricsPointer);
            Bytes(0x48, 0xFF, 0x00); // inc qword [rax] (MMIO writes)
            Bytes(0x48, 0x83, 0x40, 8, 4); // add qword [rax+8],4 (FIFO bytes)
            if (update) StoreR8dAsRegister(baseRegister);
            return LongJump();
        }

        // Regular integer memory operations are emitted with a selected-map
        // direct fast path. MMIO and TLB misses call the existing bus layer,
        // not an interpreter opcode handler. Fast writes maintain the GPU RAM
        // page stamp and clear a conflicting atomic reservation.
        private bool EmitMemory(ref Assembly.ICacheEntry op, uint pc, int retiredBefore, bool multiple = false)
        {
            int bits;
            bool store, update, indexed;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_LBZ: bits = 8; store = false; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LBZU: bits = 8; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LBZX: bits = 8; store = false; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LBZUX: bits = 8; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_LHBRX: bits = 61; store = update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LWBRX: bits = 23; store = update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LHZ: bits = 17; store = false; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LHZU: bits = 17; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LHZX: bits = 17; store = false; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LHZUX: bits = 17; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_LHA: bits = 16; store = false; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LHAU: bits = 16; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LHAX: bits = 16; store = false; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LHAUX: bits = 16; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_LWZ: bits = 32; store = false; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_LWZU: bits = 32; store = false; update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_LWZX: bits = 32; store = false; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_LWZUX: bits = 32; store = false; update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STB: bits = 8; store = true; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_STBU: bits = 8; store = update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_STBX: bits = 8; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STBUX: bits = 8; store = update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STHBRX: bits = 61; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STWBRX: bits = 23; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STH: bits = 16; store = true; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_STHU: bits = 16; store = update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_STHX: bits = 16; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STHUX: bits = 16; store = update = indexed = true; break;
                case Assembly.OpIndexes.ASM_STW: bits = 32; store = true; update = indexed = false; break;
                case Assembly.OpIndexes.ASM_STWU: bits = 32; store = update = true; indexed = false; break;
                case Assembly.OpIndexes.ASM_STWX: bits = 32; store = true; update = false; indexed = true; break;
                case Assembly.OpIndexes.ASM_STWUX: bits = 32; store = update = indexed = true; break;
                default: return false;
            }
            if (update && (op.Ra == 0 || (!store && op.Ra == op.Rd)))
            {
                EmitFloatingFault(Gekko.EXC_Program, pc, retiredBefore, program: true);
                return true;
            }
            if (!multiple) return EmitMemoryInline(ref op, pc, retiredBefore, bits, store, update, indexed);
            if (multiple)
            {
                Bytes(0x8b, 0x93);
                Dword(JITx86_Gekko.MultipleAddressOffset);
            }
            else
            {
                EmitEffectiveAddress(op.Ra, op.Rb, op.Displacement, indexed);
            }
            // Update forms need the original EA after the RAM access.
            // Ordinary loads/stores pass EDX directly to the cold MMU edge
            // only on a miss; don't save it to R8D on every RAM hit.
            if (update) Bytes(0x41, 0x89, 0xd0); // mov r8d,edx

            List<int> slow = new();
            if (bits is 16 or 17 or 32 or 61 or 23)
            {
                Bytes(0xf7, 0xc2); Dword(bits is 32 or 23 ? 3 : 1);
                slow.Add(Near(0x85));
            }
            PageIndexR9();
            Bytes(0x4d, 0x01, store ? (byte)0xf1 : (byte)0xe9); // add r9,r14/r13
            // Map flags are the validity gate. Every valid ordinary RAM mapping
            // has a pinned pointer, and MMIO remains on the cold bus path.
            Bytes(0x4d, 0x8b, 0x51, 0x0c);       // mov r10,[r9+12]
            // Device pages fail the exact tag compare (FLAG_SLOW); an aligned
            // 32-bit store then tries the GX gather latch before the bus.
            Bytes(0x45, 0x39, 0x79, 24);         // cmp [r9+flags],r15d
            int fifoHardware = store && bits == 32 && !multiple ? Near(0x85) : -1;
            if (fifoHardware < 0) slow.Add(Near(0x85));
            Bytes(0x41, 0x2b, 0x11);             // sub edx,[r9+vBase]
            // Valid mapped RAM entries cover complete 4 KiB pages; the
            // alignment gate above makes 8/16/32-bit accesses page-contained.
            // Translate/MMIO still runs for absent or protected map entries.
            if (bits is 16 or 17 or 61) Bytes(0x83, 0xf2, 0x02); // xor edx,2
            else if (bits == 8) Bytes(0x83, 0xf2, 0x03);   // xor edx,3
            if (!store)
            {
                if (bits == 8) Bytes(0x41, 0x0f, 0xb6, 0x04, 0x12);
                else if (bits == 16) Bytes(0x41, 0x0f, 0xbf, 0x04, 0x12);
                else if (bits is 17 or 61) Bytes(0x41, 0x0f, 0xb7, 0x04, 0x12);
                else Bytes(0x41, 0x8b, 0x04, 0x12);
                if (bits == 61) Bytes(0x66, 0xc1, 0xc0, 0x08); // rol ax,8
                else if (bits == 23) Bytes(0x0f, 0xc8); // bswap eax
                StoreEax(op.Rd);
            }
            else
            {
                LoadEax(op.Rd);
                if (bits == 61) Bytes(0x66, 0xc1, 0xc0, 0x08); // rol ax,8
                else if (bits == 23) Bytes(0x0f, 0xc8); // bswap eax
                if (bits == 8) Bytes(0x41, 0x88, 0x04, 0x12);
                else if (bits is 16 or 61) Bytes(0x66, 0x41, 0x89, 0x04, 0x12);
                else Bytes(0x41, 0x89, 0x04, 0x12);
                // Recover the unmodified backing offset, stamp the modified
                // main RAM page and clear a conflicting lwarx reservation.
                if (bits is 8 or 16 or 61) Bytes(0x83, 0xf2, (byte)(bits == 8 ? 3 : 2));
                MarkExecutableWrite(bits is 8 ? 1 : bits is 16 or 61 ? 2 : 4);
                Bytes(0x66, 0x41, 0x83, 0x79, 30, 0); // cmp backingIndex,0
                int notMain = Near(0x85);
                Bytes(0x89, 0xd0);                 // mov eax,edx
                Bytes(0xc1, 0xe8, 0x0c);         // shr eax,12
                Bytes(0x49, 0x89, 0x34, 0xc4); // mov [r12+rax*8],rsi (pinned stamps/epoch)
                Patch(notMain, length);
            }
            if (update) StoreR8dAsRegister(op.Ra);
            int success = LongJump();
            int fifoSuccess = -1;
            if (fifoHardware >= 0)
            {
                Patch(fifoHardware, length);
                List<int> rejected = new();
                Bytes(0x66, 0x41, 0x83, 0x79, 28, 1); // device page?
                rejected.Add(Near(0x85));
                fifoSuccess = EmitNativeFifoGather32(op.Rd, update, op.Ra, rejected);
                slow.AddRange(rejected);
            }
            int slowEntry = length;
            foreach (int at in slow) Patch(at, slowEntry);
            if (!update) Bytes(0x41, 0x89, 0xd0); // mov r8d,edx only on slow edge
            // Shared cold path: the existing MMU callback remains authoritative
            // for unaligned, missing and hardware accesses. Every instruction
            // supplies its own PC and executed prefix for exact fault delivery.
            // No cold-path call or native helper is made on ordinary RAM hits.
            // Pack PC:32 | retired-prefix:16 | access-width:8 | GPR-index:8.
            // An instruction section is limited by DefaultLinearScanLimit
            // (2048), so retiredBefore fits without discarding cycle state.
            ulong metadata = ((ulong)pc << 32) | ((ulong)(ushort)retiredBefore << 16) |
                ((ulong)(byte)bits << 8) | (byte)op.Rd;
            Bytes(0x49, 0xbb); Qword(unchecked((long)metadata)); // mov r11,metadata
            Bytes(0x4c, 0x8d, 0x15); int resume = length; Dword(0); // lea r10,[rip+return]
            JumpToHandler(store ? HandlerColdMmuWrite : HandlerColdMmuRead);
            Patch(resume, length);
            // The shared native body restores RCX/RDX, and on a fault exits
            // to the existing chain; this continuation runs on success only.
            if (update)
            {
                Bytes(0x8b, 0x54, 0x24, 0x20); // original EA, not overwritten register value
                StoreEdx(op.Ra);
            }
            Patch(success, length);
            if (fifoSuccess >= 0) Patch(fifoSuccess, length);
            if (store && !multiple) ExitAfterCodeWrite(pc, retiredBefore);
            return true;
        }

        // EDX = EA -> backing offset; the RAM access itself (R9 = map, R10 = backing).
        // biased: R10 is the map entry's host bias and EDX the EA (a load):
        // no backing offset is formed.
        private void EmitRamAccess(int rd, int bits, bool store, bool indexedMap = false, int constantMap = -1,
            bool biased = false)
        {
            if (biased) { }
            else if (constantMap >= 0)
            {
                Bytes(0x41, 0x2b, store ? (byte)0x96 : (byte)0x95);
                Dword(constantMap);
            }
            else if (indexedMap)
                Bytes(0x43, 0x2b, 0x54, store ? (byte)0x0e : (byte)0x0d, 0x00); // sub edx,[r14/r13+r9]
            else Bytes(0x41, 0x2b, 0x11);        // sub edx,[r9+vBase]
            if (bits is 16 or 17 or 61) Bytes(0x83, 0xf2, 0x02); // xor edx,2
            else if (bits == 8) Bytes(0x83, 0xf2, 0x03);   // xor edx,3
            if (!store)
            {
                if (bits == 8) Bytes(0x41, 0x0f, 0xb6, 0x04, 0x12);
                else if (bits == 16) Bytes(0x41, 0x0f, 0xbf, 0x04, 0x12);
                else if (bits is 17 or 61) Bytes(0x41, 0x0f, 0xb7, 0x04, 0x12);
                else Bytes(0x41, 0x8b, 0x04, 0x12);
                if (bits == 61) Bytes(0x66, 0xc1, 0xc0, 0x08); // rol ax,8
                else if (bits == 23) Bytes(0x0f, 0xc8); // bswap eax
                StoreEax(rd);
                return;
            }
            if (IsCached(rd) && eaxSource != rd && bits is 8 or 16 or 32)
            {
                // The cached source stores straight from EBP.
                eaxSource = -1;
                if (bits == 8) Bytes(0x41, 0x88, 0x2c, 0x12);          // mov [r10+rdx],bpl
                else if (bits == 16) Bytes(0x66, 0x41, 0x89, 0x2c, 0x12); // mov [r10+rdx],bp
                else Bytes(0x41, 0x89, 0x2c, 0x12);                    // mov [r10+rdx],ebp
                if (bits is 8 or 16) Bytes(0x83, 0xf2, (byte)(bits == 8 ? 3 : 2));
                return;
            }
            LoadEax(rd);
            if (bits == 61) Bytes(0x66, 0xc1, 0xc0, 0x08);
            else if (bits == 23) Bytes(0x0f, 0xc8);
            if (bits == 8) Bytes(0x41, 0x88, 0x04, 0x12);
            else if (bits is 16 or 61) Bytes(0x66, 0x41, 0x89, 0x04, 0x12);
            else Bytes(0x41, 0x89, 0x04, 0x12);
            if (bits is 8 or 16 or 61) Bytes(0x83, 0xf2, (byte)(bits == 8 ? 3 : 2)); // backing offset again
        }

        // A store whose compile-time address is the GX write gather port.
        private static bool IsGatherPort(uint address, int size) =>
            (address & ~31u) == 0xCC008000u && (address & (uint)(size - 1)) == 0 && JITx86_Gekko.HwRegsPointer != 0;

        // Known-address store to the GX write gather port (0xCC0080xx). It is
        // appended inline while the store map still maps the page to the port
        // (current tag, plus FLAG_SLOW as every device page; the host bias of
        // the physical port) and the store neither completes nor crosses a
        // burst. Otherwise the slow edges take the shared handler, which
        // appends and commits the burst (EDX = EA and EAX are untouched).
        // On the inline path R9 = gather + count and R10 = the count.
        private List<int> EmitGatherPortChecks(uint address, int size)
        {
            List<int> slow = new();
            int entry = (int)(address >> 12) * 32;
            long portBias = (long)JITx86_Gekko.HwRegsPointer + 0x8000 - 0xCC008000L;
            Bytes(0x45, 0x8d, 0x4f, 0x02);                           // lea r9d,[r15+2]: tag | FLAG_SLOW
            Bytes(0x45, 0x39, 0x8e); Dword(entry + 24);              // cmp [r14+flags],r9d
            slow.Add(Near(0x85));
            Bytes(0x49, 0xb9); Qword(portBias);
            Bytes(0x4d, 0x39, 0x8e); Dword(entry + 4);               // cmp [r14+hostBias],r9
            slow.Add(Near(0x85));
            Bytes(0x49, 0xba); Qword((long)JITx86_Gekko.FifoCountPointer);
            Bytes(0x45, 0x8b, 0x1a);                                 // r11d = count
            Bytes(0x41, 0x83, 0xfb, (byte)(31 - size));
            slow.Add(Near(0x87));                                    // ja: completes or crosses a burst
            Bytes(0x49, 0xb9); Qword((long)JITx86_Gekko.FifoGatherPointer);
            Bytes(0x4d, 0x01, 0xd9);                                 // r9 = gather + count
            return slow;
        }

        // GX page stamp for a main-RAM store (EDX = backing offset).
        // Writable RAM is main RAM or the 16 KiB locked cache; a locked-cache
        // store marks main-RAM pages 0-3 as written, which can only cause an
        // extra GX re-check of identical data, never a different result.
        private void EmitGxStamp()
        {
            Bytes(0x89, 0xd0);
            Bytes(0xc1, 0xe8, 0x0c);
            Bytes(0x49, 0x89, 0x34, 0xc4); // mov [r12+rax*8],rsi
        }

        // Integer load/store. The executed RAM path is one exact tag compare
        // and the access: device pages and pages holding compiled code carry
        // TLB.FLAG_SLOW in the data views, so the code-write invalidation, GX
        // gather and bus/MMU paths are out of line and never run for ordinary
        // RAM. Fault delivery, retirement and update forms are unchanged.
        private bool EmitMemoryInline(ref Assembly.ICacheEntry op, uint pc, int retiredBefore, int bits,
            bool store, bool update, bool indexed)
        {
            bool knownAddress = (op.Ra == 0 || (constantGprs & (1u << op.Ra)) != 0) &&
                (!indexed || (constantGprs & (1u << op.Rb)) != 0);
            uint address = unchecked((op.Ra == 0 ? 0 : constantValues[op.Ra]) +
                (indexed ? constantValues[op.Rb] : (uint)op.Displacement));
            EmitEffectiveAddress(op.Ra, op.Rb, op.Displacement, indexed);
            int fifoSize = bits == 8 ? 1 : bits == 16 ? 2 : bits == 32 ? 4 : 0;
            if (store && !update && fifoSize != 0 && knownAddress && IsGatherPort(address, fifoSize))
            {
                // GX write gather port: append inline (see EmitGatherPortChecks).
                List<int> fifoSlow = EmitGatherPortChecks(address, fifoSize);
                LoadEdx(op.Rd);
                if (bits == 32) { Bytes(0x0f, 0xca); Bytes(0x41, 0x89, 0x11); }         // bswap edx; mov [r9],edx
                else if (bits == 16) { Bytes(0x66, 0xc1, 0xc2, 0x08); Bytes(0x66, 0x41, 0x89, 0x11); } // guest byte order
                else Bytes(0x41, 0x88, 0x11);                                           // mov [r9],dl
                Bytes(0x41, 0x83, 0x02, (byte)fifoSize);                                // count += size
                deferredMemory.Add((fifoSlow[0], fifoSlow[1], fifoSlow[2],
                    SlowMetadata(pc, retiredBefore, bits, op.Rd, store, update, op.Ra), length, HandlerIntegerMemory, -1));
                return true;
            }
            if (update) Bytes(0x41, 0x89, 0xd0); // mov r8d,edx: original EA
            int misaligned = -1;
            if (bits is 16 or 17 or 32 or 61 or 23 &&
                (!knownAddress || (address & (bits is 32 or 23 ? 3u : 1u)) != 0))
            {
                Bytes(0xf6, 0xc2, bits is 32 or 23 ? (byte)3 : (byte)1); // test dl,mask
                misaligned = Near(0x85);
            }
            // R9 = page * sizeof(MapEntry); fields addressed [r13/r14 + r9 + field].
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            int constantMap = knownAddress ? (int)(address >> 12) * 32 : -1;
            // Loads take the host bias ([bias + EA]); stores the backing
            // pointer and offset, which the GX page stamp needs.
            if (knownAddress)
            {
                Bytes(0x4d, 0x8b, store ? (byte)0x96 : (byte)0x95); Dword(constantMap + (store ? 12 : 4));
                Bytes(0x45, 0x39, store ? (byte)0xbe : (byte)0xbd); Dword(constantMap + 24);
            }
            else
            {
                PageIndexR9();
                Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04);
                Bytes(0x47, 0x39, 0x7c, mapSib, 24);
            }
            int tagMiss = Near(0x85);
            EmitRamAccess(op.Rd, bits, store, indexedMap: true, constantMap, biased: !store);
            if (store)
            {
                EmitGxStamp();
            }
            if (update) StoreR8dAsRegister(op.Ra);
            int done = length;
            // Device, MMU miss, misalignment, code page, GX gather: the shared
            // handler (EDX is still the EA on both edges).
            ulong metadata = SlowMetadata(pc, retiredBefore, bits, op.Rd, store, update, op.Ra);
            // The fast path writes a cached RD (load) or RA (update) through
            // EBP; the handler's resume reloads it.
            int reload = (!store && IsCached(op.Rd)) || (update && IsCached(op.Ra)) ? CachedGpr : -1;
            deferredMemory.Add((misaligned, tagMiss, -1, metadata, done, HandlerIntegerMemory, reload));
            CachedGprSynced = reload >= 0;
            return true;
        }

        // MSR bits no compiled code or page selection depends on: EE (read
        // where interrupts are recognized), ME, IP (read at exception
        // delivery) and RI. A write or RFI changing only these needs no
        // hardware boundary, data map or page select.
        private const int MsrPassiveBits = 0x8000 | 0x1000 | 0x40 | 0x2;
        private static readonly int InExceptionOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->InException));

        // MTMSR. A write that changes only passive bits (OSDisableInterrupts,
        // OSRestoreInterrupts, the RI toggles of OSLoadContext) stays in the
        // block: it stores the new MSR, and when it enables interrupts with
        // one pending the block leaves at the next instruction, where the link
        // takes the interrupt. Any other changed bit (translation, privilege,
        // FP, trace modes) takes the hardware boundary as before.
        private bool EmitMoveToMsr(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            Assembly.ICacheEntry hardware = op;
            EmitSprPrivilegeCheck(pc, retiredBefore);
            LoadEax(op.Rd);
            Bytes(0x8b, 0x91); Dword(1201 * 4);                     // mov edx,[MSR]
            Bytes(0x31, 0xc2);                                      // xor edx,eax
            Bytes(0xf7, 0xc2); Dword(~(MsrPassiveBits | 0x2000));   // test edx,~(passive|FP)
            int otherBits = Near(0x85);
            Bytes(0x89, 0x81); Dword(1201 * 4);                     // mov [MSR],eax
            Bytes(0xa9); Dword(0x8000);                             // test eax,EE
            int masked = Near(0x84);
            Byte(0x80); RbxOperand(7, JITx86_Gekko.Layout.InterruptPending); Byte(0);
            int external = Near(0x85);
            Byte(0x80); RbxOperand(7, JITx86_Gekko.Layout.DecrementerPending); Byte(0);
            int decrementer = Near(0x85);
            Patch(masked, length);
            DeferStub(new List<int> { external, decrementer }, () =>
            {
                EmitCfgRetire(retiredBefore + 1);
                ImmEax(unchecked((int)(pc + 4)));
                ExitChain();
            });
            DeferStub(otherBits, () => EmitHardware(ref hardware, pc, retiredBefore));
            // MSR.FP may have changed: later FP ops test it again (an FP run
            // never spans MTMSR).
            fpSectionEnabled = false;
            return true;
        }

        private static readonly int PhysicalReadMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->PhysicalReadMap));
        private static readonly int PhysicalWriteMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->PhysicalWriteMap));
        private static readonly int TranslatedReadMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->TranslatedReadMap));
        private static readonly int TranslatedWriteMapOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->TranslatedWriteMap));
        private static readonly int TranslatedMapTagOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->TranslatedMapTag));

        // MSR.DR changed in compiled code (supervisor, no reservation): select
        // the physical or translated data maps as TLB.SelectDataMap does, in
        // R13/R14/R15D and in the RuntimeState copy everything else reads.
        private void EmitSwitchDataMap(bool translated)
        {
            Bytes(0x4c, 0x8b); RbxOperand(5, translated ? TranslatedReadMapOffset : PhysicalReadMapOffset);   // mov r13
            Bytes(0x4c, 0x8b); RbxOperand(6, translated ? TranslatedWriteMapOffset : PhysicalWriteMapOffset); // mov r14
            if (translated) { Bytes(0x44, 0x8b); RbxOperand(7, TranslatedMapTagOffset); }               // mov r15d,tag
            else { Bytes(0x41, 0xbf); Dword(1); }                                                         // mov r15d,1
            Bytes(0x4c, 0x89); RbxOperand(5, JITx86_Gekko.ReadMapOffset);
            Bytes(0x4c, 0x89); RbxOperand(6, JITx86_Gekko.WriteMapOffset);
            Bytes(0x4c, 0x89); RbxOperand(6, StoreMapOffset);
            Bytes(0x44, 0x89); RbxOperand(7, JITx86_Gekko.MapAccessTagOffset);
            if (translated) { Bytes(0x44, 0x89); RbxOperand(7, JITx86_Gekko.MapTagOffset); }
            else { Byte(0xc7); RbxOperand(0, JITx86_Gekko.MapTagOffset); Dword(0); }
        }

        // SC: the system call exception entered natively (PPCSync and the
        // OS syscalls run this ~50K times a second) unless the MSR holds a
        // mode the managed entry handles (user mode, FP exception modes,
        // trace, power save, a little-endian switch) or a reservation is held.
        // As Gekko.ProcessException: SRR0/SRR1, the cleared MSR bits, the data
        // map for MSR.DR, one cycle, then the vector.
        private void EmitSystemCall(uint pc, int retiredBefore) =>
            EmitExceptionEntry(Gekko.EXC_SystemCall, pc + 4, pc, retiredBefore);

        // A synchronous exception without cause bits (SC, FP unavailable)
        // entered natively: SRR0 = srr0, then as above.
        private void EmitExceptionEntry(int exception, uint srr0, uint pc, int retiredBefore)
        {
            List<int> slow = new();
            Bytes(0x8b, 0x81); Dword(1201 * 4);                     // eax = MSR
            Bytes(0xa9); Dword(0x4000 | 0x800 | 0x100 | 0x400 | 0x200 | 0x40000); // PR FE0 FE1 SE BE POW
            slow.Add(Near(0x85));
            Bytes(0x89, 0xc2); Bytes(0xc1, 0xea, 16); Bytes(0x31, 0xc2);
            Bytes(0xf6, 0xc2, 1); slow.Add(Near(0x85));             // ILE != LE
            Byte(0x80); RbxOperand(7, ReservationValidOffset()); Byte(0);
            slow.Add(Near(0x85));
            Bytes(0x89, 0xc2); Bytes(0x81, 0xe2); Dword(unchecked((int)0x87C0FFFFu));
            Bytes(0x89, 0x91); Dword((160 + Gekko.SRR1) * 4);       // SRR1
            Bytes(0xc7, 0x81); Dword((160 + Gekko.SRR0) * 4); Dword(unchecked((int)srr0));
            Bytes(0x89, 0xc2); Bytes(0x81, 0xe2); Dword(unchecked((int)~0x0004EF36u));
            Bytes(0x89, 0x91); Dword(1201 * 4);                     // MSR: EE PR FP FE SE BE IR DR RI POW cleared
            Byte(0xc6); RbxOperand(0, InExceptionOffset); Byte(1);
            Byte(0xc6); RbxOperand(0, JITx86_Gekko.Layout.MappingValid); Byte(0);
            Byte(0xc6); RbxOperand(0, JITx86_Gekko.Layout.LastPollValid); Byte(0);
            Byte(0xc6); RbxOperand(0, JITx86_Gekko.CodeStaleOffset); Byte(1);   // IR off: reselect the page
            Bytes(0xa8, 0x10); int physical = ShortJump(0x74);      // DR was off: maps unchanged
            EmitSwitchDataMap(false);
            PatchShort(physical, length);
            EmitCfgRetire(retiredBefore + 1);                       // the entry's cycle
            Bytes(0xa8, 0x40);                                      // MSR.IP: vector base
            ImmEax(exception);
            int low = ShortJump(0x74);
            ImmEax(unchecked((int)(0xFFF00000u | (uint)exception)));
            PatchShort(low, length);
            ExitChain();
            DeferStub(slow, () =>
            {
                Bytes(0xc7, 0x83); Dword(JITx86_Gekko.ErrorOffset); Dword(exception);
                EmitCfgRetire(retiredBefore);
                ImmEax(unchecked((int)pc));
                ExitChain();
            });
        }

        // RFI. When the restored MSR differs only in passive bits, FP, or the
        // IR/DR translation bits, in supervisor mode with no reservation held
        // (OSLoadContext's thread switch, exception returns), restore the MSR,
        // switch the data maps for DR, reselect the code page for IR, and
        // branch to SRR0 natively; the link recognizes a pending interrupt
        // there. Otherwise the hardware boundary as before.
        private bool EmitReturnFromInterrupt(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            Assembly.ICacheEntry hardware = op;
            EmitSprPrivilegeCheck(pc, retiredBefore);
            List<int> slow = new();
            LoadSpecialEax(Gekko.SRR1);
            Imm(0x25, unchecked((int)0x87C0FFFFu));                  // restored bits
            Bytes(0x8b, 0x91); Dword(1201 * 4);                     // mov edx,[MSR]
            Bytes(0x41, 0x89, 0xd1);                                // mov r9d,edx
            Bytes(0x41, 0x81, 0xe1); Dword(unchecked((int)~0x87C0FFFFu)); // kept bits
            Bytes(0x41, 0x09, 0xc1);                                // or r9d,eax: new MSR
            Bytes(0x44, 0x31, 0xca);                                // xor edx,r9d
            Bytes(0xf7, 0xc2); Dword(~(MsrPassiveBits | 0x2000 | 0x30)); // passive, FP, IR, DR
            slow.Add(Near(0x85));
            Bytes(0x41, 0xf7, 0xc1); Dword(0x4000);                 // returning to user mode
            slow.Add(Near(0x85));
            Byte(0x80); RbxOperand(7, ReservationValidOffset()); Byte(0);
            slow.Add(Near(0x85));
            Bytes(0x44, 0x89, 0x89); Dword(1201 * 4);               // mov [MSR],r9d
            Byte(0xc6); RbxOperand(0, InExceptionOffset); Byte(0);
            Byte(0xc6); RbxOperand(0, JITx86_Gekko.Layout.MappingValid); Byte(0);
            Bytes(0xf6, 0xc2, 0x20); int sameIr = ShortJump(0x74);  // IR changed: reselect the page
            Byte(0xc6); RbxOperand(0, JITx86_Gekko.CodeStaleOffset); Byte(1);
            PatchShort(sameIr, length);
            Bytes(0xf6, 0xc2, 0x10); int sameDr = Near(0x84);       // DR changed: switch the data maps
            Bytes(0x41, 0xf6, 0xc1, 0x10); int toPhysical = Near(0x84);
            EmitSwitchDataMap(true);
            int switched = LongJump();
            Patch(toPhysical, length);
            EmitSwitchDataMap(false);
            Patch(switched, length); Patch(sameDr, length);
            EmitCfgRetire(retiredBefore + 1);
            LoadSpecialEax(Gekko.SRR0);
            Bytes(0x83, 0xe0, 0xfc);                                // and eax,~3
            ExitChain();
            DeferStub(slow, () => EmitHardware(ref hardware, pc, retiredBefore));
            return true;
        }

        // DCBZ on an ordinary mapped page zeroes one 32-byte line of plain RAM (the
        // exact write tag excludes device, code, GX-pending and reserved-store
        // pages). Everything else takes the hardware operation out of line.
        private bool EmitCacheBlock(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Ra == 0) LoadEdx(op.Rb);
            else { LoadEdx(op.Ra); Byte(0x03); GprSource(2, op.Rb); }      // add edx,[RB]
            Bytes(0x83, 0xe2, 0xe0);                                        // and edx,~31
            const byte mapSib = 0x0e;
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, mapSib, 0x0c);                // r10 = backing
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);                            // cmp [map+r9+flags],r15d
            int slow = Near(0x85);
            Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);                          // sub edx,[map+r9+vBase]
            Bytes(0x66, 0x0f, 0xef, 0xc0);                                  // pxor xmm0,xmm0
            Bytes(0xf3, 0x41, 0x0f, 0x7f, 0x04, 0x12);                      // movdqu [r10+rdx],xmm0
            Bytes(0xf3, 0x41, 0x0f, 0x7f, 0x44, 0x12, 0x10);                // movdqu [r10+rdx+16],xmm0
            EmitGxStamp();
            Assembly.ICacheEntry hardware = op;
            DeferStub(slow, () => EmitHardware(ref hardware, pc, retiredBefore));
            return true;
        }

        private bool EmitHardware(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Index is Assembly.OpIndexes.ASM_SC)
            {
                EmitSystemCall(pc, retiredBefore);
                return true;
            }
            int operand = op.Index switch
            {
                Assembly.OpIndexes.ASM_MTSPR or Assembly.OpIndexes.ASM_MFSPR => op.SPR,
                Assembly.OpIndexes.ASM_MTSR or Assembly.OpIndexes.ASM_MFSR => op.Ra,
                Assembly.OpIndexes.ASM_MTSRIN or Assembly.OpIndexes.ASM_MFSRIN or
                Assembly.OpIndexes.ASM_TLBIE => op.Rb,
                Assembly.OpIndexes.ASM_DCBZ or
                Assembly.OpIndexes.ASM_DCBZ_L or Assembly.OpIndexes.ASM_ECIWX or
                Assembly.OpIndexes.ASM_ECOWX => op.Rb,
                _ => 0
            };
            if (op.Index is not (Assembly.OpIndexes.ASM_MTSPR or Assembly.OpIndexes.ASM_MFSPR or
                Assembly.OpIndexes.ASM_MFMSR or Assembly.OpIndexes.ASM_MFSR or
                Assembly.OpIndexes.ASM_MFSRIN or Assembly.OpIndexes.ASM_MTMSR or
                Assembly.OpIndexes.ASM_MTSR or Assembly.OpIndexes.ASM_MTSRIN or
                Assembly.OpIndexes.ASM_RFI or Assembly.OpIndexes.ASM_TLBIE or
                Assembly.OpIndexes.ASM_TLBSYNC or Assembly.OpIndexes.ASM_DCBI or
                Assembly.OpIndexes.ASM_DCBZ or
                Assembly.OpIndexes.ASM_DCBZ_L or Assembly.OpIndexes.ASM_ECIWX or
                Assembly.OpIndexes.ASM_ECOWX)) return false;

            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.PCOffset); Dword(unchecked((int)pc));
            Bytes(0xb9); Dword(op.Index);              // RCX = instruction index
            Bytes(0xba); Dword(op.Index is Assembly.OpIndexes.ASM_DCBZ or
                Assembly.OpIndexes.ASM_DCBZ_L or Assembly.OpIndexes.ASM_ECIWX or
                Assembly.OpIndexes.ASM_ECOWX ? op.Ra : op.Rd);
            Bytes(0x41, 0xb8); Dword(operand);         // R8D = decoded register/SPR
            Bytes(0x49, 0x89, 0xd9);                  // R9 = chain context
            unsafe { CallHost((long)(delegate* unmanaged[Cdecl]<int, int, int, nint, int>)&JITx86_Gekko.HardwareOperation); }
            Bytes(0x85, 0xc0);
            int error = Near(0x85);
            // A hardware instruction returns to the native dispatch link for
            // precise architectural ordering. Only operations that actually
            // change instruction translation clear CodeValid in HardwareOperation;
            // register reads, unrelated SPR writes and data-only controls do not
            // cause another expensive code-page translation. Unlike a
            // branch, these operations have retired one normal guest opcode.
            // RFI supplies its own next PC from the restored SRR0.
            EmitCfgRetire(retiredBefore + 1);
            if (op.Index == Assembly.OpIndexes.ASM_RFI)
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.PCOffset);
            }
            else
            {
                ImmEax(unchecked((int)(pc + 4)));
            }
            ExitChain();
            Patch(error, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            EmitCfgRetire(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            return true;
        }

        private void StoreR8dAsRegister(int reg)
        {
            Bytes(0x44, 0x89); GprOperand(0, reg);
            if (IsCached(reg)) Bytes(0x44, 0x89, 0xc5);           // mov ebp,r8d
        }
    }
}
