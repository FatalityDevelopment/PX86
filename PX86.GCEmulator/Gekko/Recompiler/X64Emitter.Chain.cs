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
            Bytes(0x01, 0x93); Dword(JITx86_Gekko.BlockInstructionsOffset); // add retired prefix, preserve prior CFG sections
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
            Bytes(0x48, 0x8b, 0xab); Dword(JITx86_Gekko.PageStampsOffset);
            Bytes(0x48, 0x8b, 0xb3); Dword(JITx86_Gekko.WriteEpochOffset);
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
        private int LongJump() { Byte(0xe9); int at = length; Dword(0); return at; }
        private void Patch(int at, int target)
        {
            int value = target - at - 4;
            for (int i = 0; i < 4; i++) code[at + i] = (byte)(value >> (8 * i));
        }
        private void ImmEax(int value) { Byte(0xb8); Dword(value); }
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
                    else
                        { Bytes(0x03, 0x91); Dword(rb * 4); } // add edx,[GPR RB]
                }
            }
            else if (ra == 0)
            {
                if (displacement == 0) Bytes(0x31, 0xd2); // xor edx,edx
                else { Bytes(0xba); Dword(displacement); } // mov edx,imm32
            }
            else
            {
                LoadEdx(ra);
                if (displacement != 0)
                {
                    Bytes(0x81, 0xc2); Dword(displacement);
                }
            }
        }

        private void StoreEdx(int reg)
        {
            if ((uint)reg < 32) Bytes(0x89, 0x51, (byte)(reg * 4));
            else { Bytes(0x89, 0x91); Dword(reg * 4); }
        }
        private void LoadR9d(int reg)
        {
            if ((uint)reg < 32) Bytes(0x44, 0x8b, 0x49, (byte)(reg * 4));
            else { Bytes(0x44, 0x8b, 0x89); Dword(reg * 4); }
        }
        private void StoreR9d(int reg)
        {
            if ((uint)reg < 32) Bytes(0x44, 0x89, 0x49, (byte)(reg * 4));
            else { Bytes(0x44, 0x89, 0x89); Dword(reg * 4); }
        }
        private void LoadSpecialEax(int spr) { Bytes(0x8b, 0x81); Dword((160 + spr) * 4); }
        private void StoreSpecialEax(int spr) { Bytes(0x89, 0x81); Dword((160 + spr) * 4); }
        private void LoadCrEax() { Bytes(0x8b, 0x81); Dword(1200 * 4); }
        private void StoreCrEax() { Bytes(0x89, 0x81); Dword(1200 * 4); }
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
        // EE/IOP physical-cache coherence: the first entry of every 4 KiB
        // physical code page carries its never-cleared pageMayHoldCode bit.
        // Stores to untouched data pages avoid the native owner invalidator.
        // R9 is the selected physical MapEntry and EDX is the backing offset.
        private readonly List<int> codeInvalidateEdges = new();
        private void MarkExecutableWrite(int bytes = 4, int dynamicWidthOffset = -1)
        {
            // Dense physical code-page byte (RDI + 64 + page): one load from
            // a 1 MiB map instead of the bank pointer and the page's first
            // ICache entry. The cold invalidator re-checks the real owners.
            Bytes(0x41, 0x8b, 0x41, 20); // eax = map.pBase
            Bytes(0x01, 0xd0);           // + backing offset = physical address
            Bytes(0xc1, 0xe8, 12);
            Bytes(0x80, 0x7c, 0x07, JITx86_Gekko.CodePageMapOffset, 0); // cmp byte [rdi+rax+64],0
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
            Bytes(0x41, 0x8b, 0x49, 28); // ecx = physical backing index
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
        private void ExitAfterCodeWrite(uint pc, int retiredBefore)
        {
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.ActiveCodeInvalidated); Byte(0);
            int stillValid = Near(0x84);
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore + 1);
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

        // One retirement per executed CFG section. Exception paths add the
        // prefix executed inside that section; there are no per-op counters.
        public void EmitCfgRetire(int count)
        {
            if (count == 0) return;
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(count);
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
            Bytes(0x4c, 0x2b, 0x93); Dword(JITx86_Gekko.Layout.Cycles); // sub r10,[cycles]
            Bytes(0x48, 0x63, 0x8b); Dword(JITx86_Gekko.BlockInstructionsOffset); // movsxd rcx,[rbx+retired]
            Bytes(0x49, 0x39, 0xca); // cmp r10,rcx
            int outOfBudget = Near(0x86); // jbe: let normal backedge retire
            // Native RunX86Chain receives a bounded CPU slice (currently 2048).
            // Avoid overflowing the signed retirement counter on huge requests.
            Bytes(0x49, 0x81, 0xfa); Dword(0x7fffffff); // cmp r10,INT_MAX
            int oversized = Near(0x87);
            // An enabled DEC interrupt cannot be skipped. Use the upper bound
            // on ticks for the remaining slice (phase is at most 11).
            Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x8000);
            int masked = Near(0x84);
            EmitElapsedTicks();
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
            Bytes(0x4c, 0x8b, 0x93); Dword(RealSliceEndOffset);
            Bytes(0x4c, 0x2b, 0x93); Dword(JITx86_Gekko.Layout.Cycles);
            Bytes(0x44, 0x89, 0x93); Dword(JITx86_Gekko.BlockInstructionsOffset);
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
        public int EmitCfgBackedge(uint targetPC, Gekko cpu, int watchRegister)
            => EmitCfgBackedgeCore(targetPC, cpu, watchRegister, false);

        // Indirect LR/CTR backedges all execute this *one* native scheduler
        // section. Their architectural target arrives in EAX and is preserved
        // across the TB/DEC arithmetic; no block lookup or managed callback.
        // The dynamic scheduler is block-independent: one shared handler,
        // entered with R10 = this block's local target dispatch (returned
        // for patching) and EAX = the target.
        public int EmitCfgBackedgeDynamic(Gekko cpu)
        {
            Bytes(0x4c, 0x8d, 0x15); int dispatch = length; Dword(0);   // lea r10,[rip+dispatch]
            JumpToHandler(HandlerDynamicBackedge);
            return dispatch;
        }
        private void EmitDynamicBackedgeHandler()
        {
            Bytes(0x4c, 0x89, 0x93); Dword(HandlerContinuationOffset);
            EmitCfgBackedgeCore(0, null, -1, true, shared: true);
        }

        private int EmitCfgBackedgeCore(uint targetPC, Gekko? cpu, int watchRegister, bool dynamicTarget, bool shared = false)
        {
            if (watchRegister >= 0) EmitPollingPark(targetPC, cpu!, watchRegister);
            if (dynamicTarget)
            {
                // The cold MMU callback uses this scratch only while it runs;
                // the CFG backedge contains no memory callback or guest store.
                Bytes(0x89, 0x83); Dword(JITx86_Gekko.Layout.ColdPC); // mov [rbx+ColdPC],eax
            }
            // The native CFG owns its loop. The only compulsory scheduler
            // boundary is the CPU slice deadline (which includes the DEC wrap).
            Bytes(0x48, 0x63, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); // movsxd rax,retired
            Bytes(0x4c, 0x8b, 0x8b); Dword(JITx86_Gekko.Layout.Cycles); // mov r9,[cycles]
            Bytes(0x49, 0x01, 0xc1); // add r9,rax
            Bytes(0x4c, 0x3b, 0x8b); Dword(JITx86_Gekko.SliceEndOffset); // cmp r9,[deadline]
            List<int> exits = new() { Near(0x83) }; // jae: the link retires the pending path

            // Commit the executed CFG path in place so an in-block backward
            // branch does not have to re-enter the cache-head dispatcher.
            // Reset the pending count: a later external exit must not retire
            // these same PowerPC instructions a second time.
            Bytes(0x4c, 0x89, 0x8b); Dword(JITx86_Gekko.Layout.Cycles); // mov [cycles],r9
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(0);

            // An enabled guest interrupt must be taken at this guest branch
            // boundary (the same exit: nothing further to retire).
            Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x8000); // test MSR.EE
            int noInterruptEnable = Near(0x84);
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.InterruptPending); Byte(0);
            exits.Add(Near(0x85));
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.DecrementerPending); Byte(0);
            exits.Add(Near(0x85));
            Patch(noInterruptEnable, length);
            // The polling park uses RCX; the bank pointer is restored for the body.
            if (watchRegister >= 0) Bytes(0x4c, 0x89, 0xe1); // mov rcx,r12
            if (dynamicTarget)
                { Bytes(0x8b, 0x83); Dword(JITx86_Gekko.Layout.ColdPC); } // reselect local CFG target
            int withinBudget = -1;
            if (shared) EmitHandlerReturn();     // the block's local target dispatch
            else withinBudget = LongJump(); // patched to the native local target/table
            foreach (int exit in exits) Patch(exit, length);
            if (dynamicTarget)
            {
                Bytes(0x8b, 0x83); Dword(JITx86_Gekko.Layout.ColdPC);
                ExitChain(); // link retires the outstanding path once
            }
            else EmitCfgExit(targetPC, direct: false);
            return withinBudget;
        }

        // Dynamic LR/CTR branches share one native local-target dispatch
        // per compiled block. Preserve the source PC in volatile R8D so the
        // shared target test can distinguish true backwards CFG edges from
        // forward local returns without invoking the host chain selector.
        public int EmitCfgDynamicRedirect(uint sourcePC)
        {
            Bytes(0x41, 0xb8); Dword(unchecked((int)sourcePC)); // mov r8d,sourcePC
            return LongJump();
        }
        // Local-target membership is tested before any scheduler work.
        // JE fixups from this first table all enter the same local-target
        // handler. The final exact-address dispatch is emitted once.
        public int EmitCfgTargetEqualTest(uint targetPC)
        {
            Bytes(0x3D); Dword(unchecked((int)targetPC)); // cmp eax,target
            return Near(0x84); // JE: matched local target
        }
        public int EmitCfgDynamicForwardTest()
        {
            Bytes(0x44, 0x39, 0xC0); // cmp eax,r8d (target - source)
            return Near(0x87); // JA: forward target, skip TB/DEC backedge
        }
        public int EmitCfgSourceBeforeTargetTest(uint targetPC)
        {
            Bytes(0x41, 0x81, 0xf8); Dword(unchecked((int)targetPC)); // cmp r8d,targetPC
            return Near(0x82); // jb: this is a forward (not backward) edge
        }
        public int EmitCfgJump() => LongJump();
        public void PatchCfgJump(int patchAt, int target) => Patch(patchAt, target);
        public int EmitCfgNotTargetTest(uint targetPC)
        {
            Bytes(0x3d); Dword(unchecked((int)targetPC));
            return Near(0x85); // jne: native indirect target did not match
        }
        // LR/CTR successor outside the block (EAX): the exit cell caches the
        // last target it linked (PC and linked entry); another target takes
        // the resolve link, which relinks the cell.
        public void EmitCfgDynamicExit()
        {
            if (LinkPage == uint.MaxValue || fpRunActive) { ExitChain(); return; }
            Bytes(0x4c, 0x8d, 0x15); linkSites.Add(length); Dword(0); // lea r10,[rip+cell]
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
            if (direct && LinkPage != uint.MaxValue && !fpRunActive)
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
        internal const int LinkedEntryBytes = 176, FarEntryBytes = 246, LinkedValidOffset = 96;
        internal static readonly int LinkFarCellOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->LinkFarCell));

        // What the native page select derives for a block's instruction page
        // (from its map entry at compile time), and the block's head.
        internal readonly record struct LinkInfo(nint Head, uint Page, bool Translated, nint MapEntry,
            uint VirtualBase, uint PhysicalBase, int Backing, nint Cache, nint Words, uint Count, uint PhysicalPage);
        // Valid byte of this block (set at publish, cleared with its head).
        private int linkedValidAt = -1;
        internal int LinkedValidAt => linkedValidAt;

        // Linked entries, the first bytes of every chain block (its head entry
        // follows). Reached only through an exit cell with EAX = this block's
        // PC and R10 = the cell. Together they are the link's normal path for
        // this block; anything they do not pass goes to the resolve link,
        // which does the link's work. Fixed encodings: the sizes are constants.
        //
        // Far entry: the native page select for this block's page. The same
        // MSR, map-entry and backing tests, against the values the page had
        // when the block was compiled; it then installs that selection (the
        // values the select would store) and falls into the near entry.
        internal void EmitLinkedEntries(in LinkInfo link)
        {
            int start = length;
            Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x600);         // MSR.SE/BE
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x20);          // MSR.IR
            NearToHandler(link.Translated ? (byte)0x84 : (byte)0x85, HandlerChainResolve);
            Bytes(0x49, 0xb9); Qword(link.MapEntry);                              // r9 = map entry
            int modeStart = length;
            if (link.Translated)
            {
                Bytes(0x8b, 0x93); Dword(InstructionVersionOffset);              // edx = version
                Bytes(0xc1, 0xe2, 4);
                Bytes(0x83, 0xca, 1);                                             // | valid
                Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x4000);   // MSR.PR
                Bytes(0x74, 3);
                Bytes(0x83, 0xca, 8);                                             // | user
                Bytes(0x41, 0x8b, 0x49, 24);                                      // ecx = flags
                Bytes(0x83, 0xe1, 0xfb);
                Bytes(0x39, 0xd1);
                NearToHandler(0x85, HandlerChainResolve);
            }
            else
            {
                Bytes(0x49, 0x83, 0x79, 12, 0);                                   // mem32 == null
                NearToHandler(0x84, HandlerChainResolve);
                Bytes(0xeb, 31);                                                  // same size as above
                for (int i = 0; i < 31; i++) Byte(0xcc);
            }
            if (length - modeStart != 44)
                throw new InvalidOperationException("Gekko far linked entry mode test size.");
            Bytes(0x41, 0x83, 0x79, 8, 0);                                        // ramType > CACHED
            NearToHandler(0x8f, HandlerChainResolve);
            Bytes(0x41, 0x81, 0x79, 28); Dword(link.Backing);
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x41, 0x81, 0x39); Dword(unchecked((int)link.VirtualBase));
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x41, 0x81, 0x79, 20); Dword(unchecked((int)link.PhysicalBase));
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x48, 0xba); Qword(link.Cache);                                 // rdx = cache bank
            Bytes(0x48, 0x3b, 0x97); Dword(link.Backing * 8);                     // cmp rdx,[rdi+backing*8]
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x48, 0x89, 0x93); Dword(JITx86_Gekko.JitInstructionCacheOffset);
            Bytes(0x48, 0xba); Qword(link.Words);
            Bytes(0x48, 0x89, 0x93); Dword(JITx86_Gekko.JitInstructionWordsOffset);
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.JitInstructionCountOffset); Dword(unchecked((int)link.Count));
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.JitVirtualBaseOffset); Dword(unchecked((int)link.VirtualBase));
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.CodePageOffset); Dword(unchecked((int)link.Page));
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.CodePhysicalPageOffset); Dword(unchecked((int)link.PhysicalPage));
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.CodeBackingIndexOffset); Dword(link.Backing);
            Bytes(0xc6, 0x83); Dword(JITx86_Gekko.CodeValidOffset); Byte(1);
            if (length - start != FarEntryBytes)
                throw new InvalidOperationException($"Gekko far linked entry is {length - start} bytes, expected {FarEntryBytes}.");
            EmitNearLinkedEntry(link.Head);
        }

        // Near entry: the source path's retirement against the slice deadline
        // (which includes the DEC wrap), a recorded error, interrupt
        // recognition, the selected instruction page, and this block still
        // being its head's native entry (its valid byte, cleared with the
        // head). A near fill happens only when the resolve dispatched without
        // a page select, so the source block's page is this block's: the
        // selection that dispatched the source maps this PC to the same head.
        private void EmitNearLinkedEntry(nint head)
        {
            int start = length;
            Bytes(0x4c, 0x8b, 0x8b); Dword(JITx86_Gekko.Layout.Cycles);          // mov r9,[cycles]
            Bytes(0x4c, 0x63, 0x9b); Dword(JITx86_Gekko.BlockInstructionsOffset); // movsxd r11,[retired]
            Bytes(0x4d, 0x01, 0xd9);                                              // add r9,r11
            Bytes(0x4c, 0x3b, 0x8b); Dword(JITx86_Gekko.SliceEndOffset);         // cmp r9,[deadline]
            NearToHandler(0x83, HandlerChainResolve);                             // jae
            Bytes(0x83, 0xbb); Dword(JITx86_Gekko.ErrorOffset); Byte(0);
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x41, 0xf7, 0x84, 0x24); Dword(1201 * 4); Dword(0x8000);       // test MSR.EE
            Bytes(0x74, 26);                                                      // jz: masked
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.InterruptPending); Byte(0);
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.Layout.DecrementerPending); Byte(0);
            NearToHandler(0x85, HandlerChainResolve);
            Bytes(0x80, 0xbb); Dword(JITx86_Gekko.CodeValidOffset); Byte(0);
            NearToHandler(0x84, HandlerChainResolve);
            if (length - start != LinkedValidOffset)
                throw new InvalidOperationException("Gekko linked entry valid-byte offset.");
            Bytes(0x80, 0x3d); linkedValidAt = length; Dword(0); Byte(0);         // cmp byte [rip+valid],0
            NearToHandler(0x84, HandlerChainResolve);
            Bytes(0x48, 0xba); Qword(head);                                       // rdx = head
            Bytes(0x4c, 0x8d, 0x1d); Dword(start + LinkedEntryBytes - (length + 4)); // r11 = entry
            Bytes(0x4c, 0x89, 0x8b); Dword(JITx86_Gekko.Layout.Cycles);          // retire
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.PCOffset);
            Bytes(0x48, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ActiveCodeHead);
            Bytes(0x4c, 0x89, 0x9b); Dword(JITx86_Gekko.Layout.ActiveCodeEntry);
            Bytes(0xc6, 0x83); Dword(JITx86_Gekko.Layout.ActiveCodeInvalidated); Byte(0);
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(0);
            Bytes(0x4c, 0x89, 0xe1);                                              // rcx = GPR bank
            Bytes(0x48, 0x89, 0xda);                                              // rdx = runtime
            if (length - start != LinkedEntryBytes)
                throw new InvalidOperationException($"Gekko linked entry is {length - start} bytes, expected {LinkedEntryBytes}.");
        }

        public void BeginChain()
        {
            length = 0;
            BeginCfgSection();
            fpRunActive = fpRunFprf = BranchTerminal = SoAssumed = false;
            linkedValidAt = -1;
            BranchFails.Clear(); linkSites.Clear(); handlerJumps.Clear(); slowRecords.Clear();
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
        internal bool BranchTerminal;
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
            EmitCfgRetire(retiredBefore + 1);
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
                // BI names the CR bit in PowerPC MSB-first order; BO[3] selects
                // the polarity.
                Bytes(0x0f, 0xba, 0xa1); Dword(1200 * 4);
                Byte((byte)(31 - op.BI));                               // bt dword [CR],31-BI
                BranchFails.Add(Near((op.BO & 8) != 0 ? (byte)0x83 : (byte)0x82));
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
            if (SoAssumed)
            {
                // EQ, then LT/GT by cmov from the field constants; SO = 0.
                if (op.Index is Assembly.OpIndexes.ASM_CMPI or Assembly.OpIndexes.ASM_CMPLI)
                {
                    int value = signed ? op.Displacement : op.Immediate;
                    bool short8 = signed ? value is >= -128 and <= 127 : value is >= 0 and <= 127;
                    Bytes(short8 ? (byte)0x83 : (byte)0x81, 0x79, (byte)(op.Ra * 4));  // cmp dword [GPR],imm
                    if (short8) Byte((byte)value); else Dword(value);
                }
                else
                {
                    LoadEax(op.Ra);
                    Bytes(0x3b, 0x81); Dword(op.Rb * 4);
                }
                Bytes(0xba); Dword(2 << (28 - field * 4));                     // mov edx,EQ
                CmovCrBits(signed ? (byte)0x4c : (byte)0x42, field);           // cmovl/b edx,LT
                CmovCrBits(signed ? (byte)0x4f : (byte)0x47, 8 + field);       // cmovg/a edx,GT
                Bytes(0x81, 0xA1); Dword(1200 * 4); Dword(unchecked((int)~(15u << (28 - field * 4))));
                Bytes(0x09, 0x91); Dword(1200 * 4);                            // or [CR],edx
                return true;
            }
            LoadEax(op.Ra);
            if (op.Index is Assembly.OpIndexes.ASM_CMPI or Assembly.OpIndexes.ASM_CMPLI)
            {
                Bytes(0x3d); Dword(signed ? op.Displacement : op.Immediate);
            }
            else
            {
                Bytes(0x3b, 0x81); Dword(op.Rb * 4);
            }
            // Pre-shifted field constants (no shift); XER.SO is merged out of
            // line only when it is set. Two memory RMWs rebuild the CR field.
            int shift = 28 - (op.Rd >> 2) * 4;
            Bytes(0xba); Dword(2 << shift);                       // mov edx,EQ
            Bytes(0x41, 0xb9); Dword(8 << shift);                 // mov r9d,LT
            Bytes(0x41, 0x0f, signed ? (byte)0x4c : (byte)0x42, 0xd1); // cmovl/b edx,r9d
            Bytes(0x41, 0xb9); Dword(4 << shift);                 // mov r9d,GT
            Bytes(0x41, 0x0f, signed ? (byte)0x4f : (byte)0x47, 0xd1); // cmovg/a edx,r9d
            Bytes(0x0f, 0xba, 0xa1); Dword((160 + Gekko.XER) * 4); Byte(31); // bt [XER],31
            int summaryOverflow = Near(0x82);                     // jc
            int merge = length;
            Bytes(0x81, 0xA1); Dword(1200 * 4);
            Dword(unchecked((int)~(15u << shift)));
            Bytes(0x09, 0x91); Dword(1200 * 4); // or [CR],edx
            DeferStub(summaryOverflow, () =>
            {
                Bytes(0x81, 0xca); Dword(1 << shift);             // or edx,SO
                int back = LongJump(); Patch(back, merge);
            });
            return true;
        }

        // Privileged SPR access remains native and raises the same supervisor
        // Program exception as the Gekko architectural instruction handler.
        private void EmitSprPrivilegeCheck(uint pc, int retiredBefore)
        {
            Bytes(0xf7, 0x81); Dword(1201 * 4); Dword(0x4000); // MSR.PR
            int supervisor = Near(0x84); // allowed when PR == 0
            EmitFault(Gekko.EXC_Program, 0x00040000u, pc, retiredBefore);
            Patch(supervisor, length);
        }

        private bool EmitSpecial(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_MFCR:
                    LoadCrEax(); StoreEax(op.Rd); return true;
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
                        EmitReadTimeBase(op.SPR);
                    }
                    else LoadSpecialEax(op.SPR);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MFTB:
                    if (op.SPR is not (268 or 269)) return false;
                    // MFTB has its own unprivileged ISA semantics; MFSPR to
                    // the same SPR encoding still follows MFSPR protection.
                    EmitReadTimeBase(op.SPR);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MTSPR:
                    if (!X86ControlFlowRules.IsNativeSprWrite(op.SPR)) return false;
                    if ((op.SPR & 16) != 0) EmitSprPrivilegeCheck(pc, retiredBefore);
                    LoadEax(op.Rd);
                    if (op.SPR == Gekko.XER) Imm(0x25, unchecked((int)0xE000007F));
                    StoreSpecialEax(op.SPR);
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
                Bytes(0x3b, 0x81); Dword(op.Rb * 4); // cmp eax,[rcx+RB]
            }
            else
            {
                Byte(0x3d); Dword(op.Displacement); // cmp eax,signed immediate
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
            if (op.Ra == 0) Bytes(0x31, 0xd2); // xor edx,edx
            else LoadEdx(op.Ra);
            Bytes(0x81, 0xc2); Dword(op.Displacement); // add edx,D
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.MultipleAddressOffset);
            Bytes(0xf7, 0xc2); Dword(3); // alignment before first transfer
            int aligned = Near(0x84);
            StoreEdx(160 + Gekko.DAR);
            Bytes(0xc7, 0x81); Dword((160 + Gekko.DSISR) * 4);
            Dword(store ? 0x02000000 : 0);
            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.ErrorOffset); Dword(Gekko.EXC_Alignment);
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            Patch(aligned, length);

            // Every word must fit the same virtual 4 KiB page. Otherwise the
            // cold loop retranslates each subsequent word independently.
            List<int> slow = new();
            Bytes(0x89, 0xd0); // mov eax,edx
            Bytes(0x25); Dword(0xfff);
            Bytes(0x3d); Dword(4096 - byteCount);
            slow.Add(Near(0x87)); // ja cold
            Bytes(0x41, 0x89, 0xd1); // mov r9d,edx
            Bytes(0x41, 0xc1, 0xe9, 12);
            Bytes(0x49, 0xc1, 0xe1, 5); // r9 = page * sizeof(MapEntry)
            Bytes(0x4d, 0x01, store ? (byte)0xf1 : (byte)0xe9); // add r9,r14/r13
            Bytes(0x4d, 0x8b, 0x51, 12); // valid map flags imply pinned backing
            Bytes(0x41, 0x83, 0x79, 8, 1); // never access MMIO as ordinary RAM
            slow.Add(Near(0x84));
            EmitRamMapValidation(store, slow);
            Bytes(0x41, 0x2b, 0x11); // offset = EA - map.vBase
            Bytes(0x41, 0x8b, 0x41, 4); // backing size
            Bytes(0x2d); Dword(byteCount); // must contain whole word range
            slow.Add(Near(0x82));
            Bytes(0x39, 0xc2);
            slow.Add(Near(0x87));
            // A virtual-page-contained span can still cross a backing page
            // if a mapping has a non-page-aligned physical base. The stamp,
            // reservation and code-coherency paths below operate on one page.
            Bytes(0x89, 0xd0); // mov eax,backing offset
            Bytes(0x41, 0x03, 0x41, 20); // add eax,map.pBase
            Bytes(0x25); Dword(0xfff);
            Bytes(0x3d); Dword(4096 - byteCount);
            slow.Add(Near(0x87));

            // The entire transfer is mapped ordinary RAM: only one translation
            // and one bounds check, rather than 1..32 copies of EmitMemory().
            Bytes(0x41, 0xb8); Dword(op.Rd); // r8d = GPR index
            int nativeLoop = length;
            if (store)
            {
                Bytes(0x43, 0x8b, 0x04, 0x84); // mov eax,[r12+r8*4]
                Bytes(0x41, 0x89, 0x04, 0x12); // mov [r10+rdx],eax
            }
            else
            {
                Bytes(0x41, 0x8b, 0x04, 0x12); // mov eax,[r10+rdx]
                Bytes(0x43, 0x89, 0x04, 0x84); // mov [r12+r8*4],eax
            }
            Bytes(0x83, 0xc2, 4); // add edx,4
            Bytes(0x41, 0xff, 0xc0); // inc r8d
            Bytes(0x41, 0x83, 0xf8, 32);
            int more = Near(0x85); Patch(more, nativeLoop);
            if (store)
            {
                Bytes(0x81, 0xea); Dword(byteCount); // restore first offset
                MarkExecutableWrite(byteCount);
                Bytes(0x41, 0x83, 0x79, 28, 0); // main RAM stamp once per page
                int otherBacking = Near(0x85);
                Bytes(0x89, 0xd0); Bytes(0xc1, 0xe8, 12);
                Bytes(0x48, 0x89, 0x74, 0xc5, 0x00); // mov [rbp+rax*8],rsi (pinned stamps/epoch)
                Patch(otherBacking, length);
            }
            int fastDone = LongJump();

            // Cold native loop: one MMU callback per word, not a guest opcode
            // interpreter or a separately dispatched helper block. The call
            // observes partial completion if later words fault or cross pages.
            int cold = length;
            foreach (int at in slow) Patch(at, cold);
            Bytes(0x41, 0xb9); Dword(op.Rd); // r9d = current GPR index
            int coldLoop = length;
            Bytes(0x44, 0x89, 0x4c, 0x24, 0x20); // preserve register across call
            Bytes(0x8b, 0x8b); Dword(JITx86_Gekko.MultipleAddressOffset); // ecx = EA
            Bytes(0x44, 0x89, 0xca); // edx = current register
            Bytes(0x83, 0xea, op.Rd); // displacement index (0..31)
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
            int slowDone = LongJump();
            Patch(fault, length);
            Bytes(0x89, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            Patch(fastDone, length); Patch(slowDone, length);
            if (store) ExitAfterCodeWrite(pc, retiredBefore);
            return true;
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
            Bytes(0x8B, 0x91); Dword(register * 4); // edx = guest value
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
            Bytes(0x41, 0x89, 0xd1);             // mov r9d,edx
            Bytes(0x41, 0xc1, 0xe9, 0x0c);       // shr r9d,12
            Bytes(0x49, 0xc1, 0xe1, 0x05);       // shl r9,5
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
                Bytes(0x41, 0x83, 0x79, 0x1c, 0x00); // cmp backingIndex,0
                int notMain = Near(0x85);
                Bytes(0x89, 0xd0);                 // mov eax,edx
                Bytes(0xc1, 0xe8, 0x0c);         // shr eax,12
                Bytes(0x48, 0x89, 0x74, 0xc5, 0x00); // mov [rbp+rax*8],rsi (pinned stamps/epoch)
                Patch(notMain, length);
            }
            if (update) StoreR8dAsRegister(op.Ra);
            int success = LongJump();
            int fifoSuccess = -1;
            if (fifoHardware >= 0)
            {
                Patch(fifoHardware, length);
                List<int> rejected = new();
                Bytes(0x41, 0x83, 0x79, 0x08, 0x01); // device page?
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
        private void EmitRamAccess(int rd, int bits, bool store, bool indexedMap = false, int constantMap = -1)
        {
            if (constantMap >= 0)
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
            LoadEax(rd);
            if (bits == 61) Bytes(0x66, 0xc1, 0xc0, 0x08);
            else if (bits == 23) Bytes(0x0f, 0xc8);
            if (bits == 8) Bytes(0x41, 0x88, 0x04, 0x12);
            else if (bits is 16 or 61) Bytes(0x66, 0x41, 0x89, 0x04, 0x12);
            else Bytes(0x41, 0x89, 0x04, 0x12);
            if (bits is 8 or 16 or 61) Bytes(0x83, 0xf2, (byte)(bits == 8 ? 3 : 2)); // backing offset again
        }

        // GX page stamp for a main-RAM store (EDX = backing offset).
        // Writable RAM is main RAM or the 16 KiB locked cache; a locked-cache
        // store marks main-RAM pages 0-3 as written, which can only cause an
        // extra GX re-check of identical data, never a different result.
        private void EmitGxStamp()
        {
            Bytes(0x89, 0xd0);
            Bytes(0xc1, 0xe8, 0x0c);
            Bytes(0x48, 0x89, 0x74, 0xc5, 0x00); // mov [rbp+rax*8],rsi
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
            if (update) Bytes(0x41, 0x89, 0xd0); // mov r8d,edx: original EA
            int misaligned = -1;
            if (bits is 16 or 17 or 32 or 61 or 23 &&
                (!knownAddress || (address & (bits is 32 or 23 ? 3u : 1u)) != 0))
            {
                Bytes(0xf7, 0xc2); Dword(bits is 32 or 23 ? 3 : 1);
                misaligned = Near(0x85);
            }
            // R9 = page * sizeof(MapEntry); fields addressed [r13/r14 + r9 + field].
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            int constantMap = knownAddress ? (int)(address >> 12) * 32 : -1;
            if (knownAddress)
            {
                Bytes(0x4d, 0x8b, store ? (byte)0x96 : (byte)0x95); Dword(constantMap + 12);
                Bytes(0x45, 0x39, store ? (byte)0xbe : (byte)0xbd); Dword(constantMap + 24);
            }
            else
            {
                Bytes(0x41, 0x89, 0xd1);             // mov r9d,edx
                Bytes(0x41, 0xc1, 0xe9, 0x0c);       // shr r9d,12
                Bytes(0x49, 0xc1, 0xe1, 0x05);       // shl r9,5
                Bytes(0x4f, 0x8b, 0x54, mapSib, 0x0c);
                Bytes(0x47, 0x39, 0x7c, mapSib, 24);
            }
            int tagMiss = Near(0x85);
            EmitRamAccess(op.Rd, bits, store, indexedMap: true, constantMap);
            if (store)
            {
                EmitGxStamp();
            }
            if (update) StoreR8dAsRegister(op.Ra);
            int done = length;
            // Device, MMU miss, misalignment, code page, GX gather: the shared
            // handler (EDX is still the EA on both edges).
            ulong metadata = SlowMetadata(pc, retiredBefore, bits, op.Rd, store, update, op.Ra);
            deferredMemory.Add((misaligned, tagMiss, -1, metadata, done, HandlerIntegerMemory));
            return true;
        }

        private bool EmitHardware(ref Assembly.ICacheEntry op, uint pc, int retiredBefore)
        {
            if (op.Index is Assembly.OpIndexes.ASM_SC)
            {
                Bytes(0xc7, 0x83); Dword(JITx86_Gekko.ErrorOffset); Dword(Gekko.EXC_SystemCall);
                Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
                ImmEax(unchecked((int)pc));
                ExitChain();
                return true;
            }
            int operand = op.Index switch
            {
                Assembly.OpIndexes.ASM_MTSPR or Assembly.OpIndexes.ASM_MFSPR => op.SPR,
                Assembly.OpIndexes.ASM_MTSR or Assembly.OpIndexes.ASM_MFSR => op.Ra,
                Assembly.OpIndexes.ASM_MTSRIN or Assembly.OpIndexes.ASM_MFSRIN or
                Assembly.OpIndexes.ASM_TLBIE => op.Rb,
                Assembly.OpIndexes.ASM_ICBI or Assembly.OpIndexes.ASM_DCBZ or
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
                Assembly.OpIndexes.ASM_ICBI or Assembly.OpIndexes.ASM_DCBZ or
                Assembly.OpIndexes.ASM_DCBZ_L or Assembly.OpIndexes.ASM_ECIWX or
                Assembly.OpIndexes.ASM_ECOWX)) return false;

            Bytes(0xc7, 0x83); Dword(JITx86_Gekko.PCOffset); Dword(unchecked((int)pc));
            Bytes(0xb9); Dword(op.Index);              // RCX = instruction index
            Bytes(0xba); Dword(op.Index is Assembly.OpIndexes.ASM_ICBI or Assembly.OpIndexes.ASM_DCBZ or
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
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore + 1);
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
            Bytes(0x81, 0x83); Dword(JITx86_Gekko.BlockInstructionsOffset); Dword(retiredBefore);
            ImmEax(unchecked((int)pc));
            ExitChain();
            return true;
        }

        private void StoreR8dAsRegister(int reg)
        {
            Bytes(0x44, 0x89, 0x81); Dword(reg * 4);
        }
    }
}
