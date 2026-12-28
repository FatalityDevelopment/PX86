using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PX86.GCEmulator.Gekko
{
    // Like the EE and IOP X86ChainInit, the recompiler's native chain is
    // generated through the same X64Emitter used for compiled guest blocks.
    // Guest blocks jump back into this one frame; they do not own host frames.
    public sealed unsafe partial class X64Emitter
    {
        private void MovRaxImmediate(long value) { Bytes(0x48, 0xB8); Qword(value); }
        private void MovR10Immediate(long value) { Bytes(0x49, 0xBA); Qword(value); }
        private void MovRbxImmediate(long value) { Bytes(0x48, 0xBB); Qword(value); }
        private void MovR12Immediate(long value) { Bytes(0x49, 0xBC); Qword(value); }
        private void ReadChainEax(int offset) { Bytes(0x8B, 0x83); Dword(offset); }
        private void ReadChainEdx(int offset) { Bytes(0x8B, 0x93); Dword(offset); }
        private void ReadChainRax(int offset) { Bytes(0x48, 0x8B, 0x83); Dword(offset); }
        private void ReadChainRcx(int offset) { Bytes(0x48, 0x8B, 0x8B); Dword(offset); }
        private void WriteChainEax(int offset) { Bytes(0x89, 0x83); Dword(offset); }
        private void WriteChainRax(int offset) { Bytes(0x48, 0x89, 0x83); Dword(offset); }
        private void StoreChainInt(int offset, int value) { Bytes(0xC7, 0x83); Dword(offset); Dword(value); }
        private void StoreChainByte(int offset, byte value) { Bytes(0xC6, 0x83); Dword(offset); Byte(value); }

        private const int ChainXmmOffset = 0x30, ChainFrameBytes = ChainXmmOffset + HostFprs * 16 + 8;
        internal int ChainPrologueBytes { get; private set; }
        private void MoveChainXmm(int index, bool store)
        {
            // movaps [rsp+disp32],xmm / movaps xmm,[rsp+disp32]: always 9 bytes with a REX prefix
            int xmm = FirstHostFpr + index;
            Bytes(xmm >= 8 ? (byte)0x44 : (byte)0x40, 0x0f, store ? (byte)0x29 : (byte)0x28, (byte)(0x84 | (xmm & 7) << 3), 0x24);
            Dword(ChainXmmOffset + index * 16);
        }
        // Windows unwind information of exactly the prologue above.
        internal static byte[] ChainUnwind(int prologueBytes)
        {
            List<byte> codes = new();
            void Code(int offset, int operation) { codes.Add((byte)offset); codes.Add((byte)operation); }
            void Slot(int value) { codes.Add((byte)value); codes.Add((byte)(value >> 8)); }
            for (int i = HostFprs - 1; i >= 0; i--)
            {
                Code(prologueBytes - (HostFprs - 1 - i) * 9, (FirstHostFpr + i) << 4 | 8);   // XMM saved at
                Slot((ChainXmmOffset + i * 16) / 16);
            }
            Code(prologueBytes - HostFprs * 9, 1);                                             // stack space
            Slot(ChainFrameBytes / 8);
            ReadOnlySpan<byte> pushes = [12, 0x70, 11, 0x60, 10, 0x50, 9, 0xF0, 7, 0xE0, 5, 0xD0, 3, 0xC0, 1, 0x30];
            foreach (byte value in pushes) codes.Add(value);
            return [1, (byte)prologueBytes, (byte)(codes.Count / 2), 0, .. codes];
        }

        internal byte[] EmitRunX86Chain(Gekko cpu, out int linkOffset, out int resolveOffset)
        {
            // One native frame for the entire Gekko execution slice. R13/R14
            // retain selected MapEntry banks, R15D retains the translation tag,
            // and R12/RSI retain the existing GPU-RAM page-stamp pointer/epoch.
            // RDI carries Cycles through direct links and the native dispatcher.
            // Publish at managed boundaries and reload after callbacks, which
            // can retire exception entry or change the time-base deadline.
            // RBP holds a block's cached guest GPR (loaded by each head).
            // All are preserved by Win64 callbacks; no per-op helper is needed.
            Bytes(0x53, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
                  0x55, 0x56, 0x57, 0x48, 0x81, 0xEC); Dword(ChainFrameBytes);
            for (int i = 0; i < HostFprs; i++) MoveChainXmm(i, store: true);
            ChainPrologueBytes = length;
            MovRbxImmediate((long)cpu.runState);
            // Host MXCSR and the guest FP-run MXCSR for this slice.
            EmitChainFpEntry();
            Bytes(0x49, 0x89, 0xca);                                 // mov r10,rcx
            EmitTakeCr();
            Bytes(0x4c, 0x89, 0xd1);                                 // mov rcx,r10
            // The Gekko CPU's cycle counter is the only retirement counter.
            // RCX holds the requested slice length on Win64 entry.
            ReadChainRax(JITx86_Gekko.Layout.Cycles);
            Bytes(0x48, 0x89, 0xc7); // mov rdi,rax: retired cycles across native links
            WriteChainRax(JITx86_Gekko.SliceStartOffset);
            Bytes(0x48, 0x01, 0xC8); // add rax,rcx: absolute cycle deadline
            WriteChainRax(RealSliceEndOffset);
            Bytes(0x48, 0x89, 0xfa); // mov rdx,rdi
            Bytes(0x48, 0x89, 0x93); Dword(TbSyncOffset);            // TB synced at entry
            MovR10Immediate((long)(cpu.SPr + Gekko.DEC));
            Bytes(0x41, 0x8b, 0x0a);                                 // ecx = DEC
            Bytes(0x48, 0xff, 0xc1);                                 // rcx = DEC + 1
            Bytes(0x48, 0x6b, 0xc9, 12);                             // * 12
            Bytes(0x48, 0x01, 0xd1);                                 // + Cycles
            Bytes(0x0f, 0xb6, 0x93); Dword(JITx86_Gekko.Layout.TimeBasePhase);
            Bytes(0x48, 0x29, 0xd1);                                 // - phase: wrap cycle
            Bytes(0x48, 0x39, 0xc1);                                 // cmp rcx,rax
            Bytes(0x48, 0x0f, 0x42, 0xc1);                           // cmovb rax,rcx
            WriteChainRax(JITx86_Gekko.SliceEndOffset);
            StoreChainInt(JITx86_Gekko.ErrorOffset, 0);
            StoreChainInt(JITx86_Gekko.BlockInstructionsOffset, 0);
            StoreChainInt(JITx86_Gekko.CodeStaleOffset, 1);
            StoreChainByte(JITx86_Gekko.Layout.PollingMode, 0);
            Bytes(0x48, 0xc7, 0x83); Dword(LinkFarCellOffset); Dword(0);
            Bytes(0x48, 0xc7, 0x83); Dword(IdleGateOffset); Dword(-1);
            MovRaxImmediate((long)JITx86_Gekko.stampPin.AddrOfPinnedObject());
            WriteChainRax(JITx86_Gekko.PageStampsOffset);
            ReadChainEax(JITx86_Gekko.Layout.BaseAddress);
            ReadChainEdx(JITx86_Gekko.Layout.GlobalIndex);
            Bytes(0x8D, 0x04, 0x90); // lea eax,[rax+rdx*4]
            WriteChainEax(JITx86_Gekko.PCOffset);

            // Managed returns and the chain entry reload the pinned map, tag,
            // stamp and epoch registers; block links keep them (blocks restore
            // them after every host call) and enter the checks directly.
            int reloadLoop = length;
            // Refresh only at the actual native chain boundary. This sees
            // translation changes from MSR/BAT/PTE hardware instructions and
            // MMU callbacks without loading the same three runtime fields in
            // every LWZ/STW/LFS/STFS/PSQ/string/atomic memory instruction.
            Bytes(0x4c, 0x8b, 0xab); Dword(JITx86_Gekko.ReadMapOffset); // mov r13,[rbx+read]
            Bytes(0x4c, 0x8b, 0xb3); Dword(StoreMapOffset); // mov r14,[rbx+store map]
            Bytes(0x44, 0x8b, 0xbb); Dword(JITx86_Gekko.MapAccessTagOffset); // mov r15d,[rbx+tag]
            Bytes(0x4c, 0x8b, 0xa3); Dword(JITx86_Gekko.PageStampsOffset); // mov r12,[rbx+stamps]
            Bytes(0x48, 0x8b, 0xb3); Dword(JITx86_Gekko.WriteEpochOffset); // mov rsi,[rbx+epoch]
            int loop = length;
            List<int> budgetEnds = new(), errorEnds = new(), nativeSelects = new(), selects = new(), recompiles = new();
            // The link's checks and the direct physical-cache head dispatch.
            // Emitted twice: for the link, and for the resolve link, which
            // also records the dispatched block's linked entry in the exit
            // cell R10 names (no other path writes a cell).
            // fill: 0 none, 1 near linked entry, 2 far linked entry.
            void EmitDispatch(int fill, List<int> pageSelects)
            {
                Bytes(0x48, 0x89, 0xf8); // mov rax,rdi
                Bytes(0x48, 0x3B, 0x83); Dword(JITx86_Gekko.SliceEndOffset);
                budgetEnds.Add(Near(0x83)); // jae: slice complete
                // A failure (negative) ends the slice; a guest exception
                // (positive: SC, DSI/ISI, program, FP unavailable, ...) is
                // delivered by ChainSelect within the slice, as interrupts
                // are, rather than by a slice end and a scheduler pass.
                Bytes(0x83, 0xBB); Dword(JITx86_Gekko.ErrorOffset); Bytes(0);
                errorEnds.Add(Near(0x8C));
                selects.Add(Near(0x8F));
                Bytes(0x80, 0xBB); Dword(JITx86_Gekko.CodeStaleOffset); Bytes(0);
                pageSelects.Add(Near(0x85));
                ReadChainEax(JITx86_Gekko.PCOffset);
                Bytes(0xC1, 0xE8, 12);
                Bytes(0x3B, 0x83); Dword(JITx86_Gekko.CodePageOffset);
                pageSelects.Add(Near(0x85));
                RestoreRegisterBank();
                Bytes(0xF7, 0x81); Dword(1201 * 4); Dword(0x8000);           // MSR.EE
                int noIrq = Near(0x84);
                Bytes(0x80, 0xBB); Dword(JITx86_Gekko.Layout.InterruptPending); Bytes(0);
                selects.Add(Near(0x85));
                Bytes(0x80, 0xBB); Dword(JITx86_Gekko.Layout.DecrementerPending); Bytes(0);
                selects.Add(Near(0x85));
                Patch(noIrq, length);

                // The CPU-owned instruction-cache bank is selected on the page boundary.
                // A cache head is indexed directly; there is no secondary lookup table.
                ReadChainEax(JITx86_Gekko.PCOffset);
                Bytes(0x2B, 0x83); Dword(JITx86_Gekko.JitVirtualBaseOffset); // sub eax,[rbx+vBase]
                Bytes(0xC1, 0xE8, 2);
                Bytes(0x3B, 0x83); Dword(JITx86_Gekko.JitInstructionCountOffset);
                recompiles.Add(Near(0x83)); // jae
                Bytes(0x89, 0xC2); // mov edx,eax
                Bytes(0xC1, 0xE2, JITx86_Gekko.JitEntryShift); // shl edx,4 (JitICacheEntry stride)
                Bytes(0x48, 0x03, 0x93); Dword(JITx86_Gekko.JitInstructionCacheOffset); // add rdx,[rbx+cache]
                Bytes(0x8B, 0x4A, JITx86_Gekko.JitEntryPC); // mov ecx,[rdx+native pc]
                Bytes(0x3B, 0x8B); Dword(JITx86_Gekko.PCOffset);
                recompiles.Add(Near(0x85));
                // A non-zero native entry is only ever stored with a valid,
                // published head; every invalidation clears it with the flags.
                // Every overwritten source word invalidates its recorded native owners
                // at write time. Cache-head validity is authoritative; no walk or
                // comparison against a copy of the original instructions at dispatch.
                Bytes(0x48, 0x8B, 0x02); // mov rax,[rdx] (native entry)
                Bytes(0x48, 0x85, 0xC0);
                recompiles.Add(Near(0x84));
                Bytes(0x48, 0x89, 0x83); Dword(JITx86_Gekko.Layout.ActiveCodeEntry); // exact compiled entry identity
                // Retire the actual executed CFG path at the native link. A
                // conditional taken edge, hardware fault, or code-write exit
                // overrides this full linear fallthrough count before linking.
                StoreChainInt(JITx86_Gekko.BlockInstructionsOffset, 0); // CFG path begins here
                if (fill != 0)
                {
                    // The linked entry: far from another page, else the cell's.
                    if (fill == 2) { Bytes(0x4c, 0x8d, 0x80); Dword(-(LinkedEntryBytes + FarEntryBytes)); } // lea r8,[rax-far]
                    else
                    {
                        Bytes(0x4d, 0x63, 0x42, 0x0c);                   // movsxd r8,dword [r10+12]
                        Bytes(0x49, 0x01, 0xc0);                         // add r8,rax
                    }
                    Bytes(0x4d, 0x89, 0x02);                             // mov [r10],r8
                    Bytes(0x41, 0x89, 0x4a, 0x08);                       // mov [r10+8],ecx: its PC
                }
                RestoreRegisterBank(); // RCX = pinned GPR bank
                Bytes(0xFF, 0xE0); // jmp rax; NO call/ret per guest block
            }
            EmitDispatch(0, nativeSelects);

            // Native page select: IRQ delivery, trace mode, translation misses
            // and every error case fall through to the managed ChainSelect.
            int nativeSelect = length;
            List<int> managed = new();
            RestoreRegisterBank();
            Bytes(0xF7, 0x81); Dword(1201 * 4); Dword(0x8000);                // MSR.EE
            int irqMasked = Near(0x84);
            Bytes(0x80, 0xBB); Dword(JITx86_Gekko.Layout.InterruptPending); Bytes(0);
            managed.Add(Near(0x85));
            Bytes(0x80, 0xBB); Dword(JITx86_Gekko.Layout.DecrementerPending); Bytes(0);
            managed.Add(Near(0x85));
            Patch(irqMasked, length);
            Bytes(0xF7, 0x81); Dword(1201 * 4); Dword(0x600);                 // MSR.SE/BE
            managed.Add(Near(0x85));
            ReadChainEax(JITx86_Gekko.PCOffset);
            Bytes(0x41, 0x89, 0xC0);                                           // mov r8d,eax
            Bytes(0x41, 0xC1, 0xE8, 12);                                       // r8d = page
            Bytes(0x45, 0x89, 0xC1);                                           // mov r9d,r8d
            Bytes(0x49, 0xC1, 0xE1, 5);                                        // r9 = page*32
            Bytes(0xF7, 0x81); Dword(1201 * 4); Dword(0x20);                  // MSR.IR
            int translated = Near(0x85);
            MovR10Immediate((long)JITx86_Gekko.PhysicalMapPointer);
            Bytes(0x4D, 0x01, 0xD1);                                           // add r9,r10
            Bytes(0x49, 0x83, 0x79, 12, 0);                                    // mem32 == null
            managed.Add(Near(0x84));
            Bytes(0xba); Dword(unchecked((int)JITx86_Gekko.CodeTagPhysical));  // edx = tag
            int mapped = LongJump();
            Patch(translated, length);
            MovR10Immediate((long)JITx86_Gekko.InstructionMapPointer);
            Bytes(0x4D, 0x01, 0xD1);
            Bytes(0x8B, 0x93); Dword(InstructionVersionOffset);                // edx = version
            Bytes(0xC1, 0xE2, 4);
            Bytes(0x83, 0xCA, 1);                                              // | valid
            Bytes(0xF7, 0x81); Dword(1201 * 4); Dword(0x4000);                // MSR.PR
            int supervisor = Near(0x84);
            Bytes(0x83, 0xCA, 8);                                              // | user
            Patch(supervisor, length);
            Bytes(0x41, 0x8B, 0x49, 24);                                       // ecx = flags
            Bytes(0x83, 0xE1, 0xFB);                                           // and ecx,~4
            Bytes(0x39, 0xD1);
            managed.Add(Near(0x85));
            Patch(mapped, length);
            Bytes(0x89, 0x93); Dword(CodeTagOffset);
            Bytes(0x66, 0x41, 0x83, 0x79, 28, 0);                                 // ramType > CACHED
            managed.Add(Near(0x8F));
            Bytes(0x45, 0x0F, 0xBF, 0x51, 30);                                 // r10d = backing
            Bytes(0x41, 0x83, 0xFA, 5);
            managed.Add(Near(0x83));
            Bytes(0x49, 0xbb); Qword((long)JITx86_Gekko.InstructionBanksPointer);
            Bytes(0x4f, 0x8b, 0x1c, 0xd3);                                     // r11 = [banks+r10*8]
            Bytes(0x4D, 0x85, 0xDB);
            managed.Add(Near(0x84));
            Bytes(0x89, 0xC1);                                                 // ecx = PC
            Bytes(0x41, 0x2B, 0x09);                                           // offset = PC - vBase
            Bytes(0x89, 0xCA); Bytes(0xC1, 0xEA, 2);                           // edx = word index
            MovRaxImmediate((long)JITx86_Gekko.BackingCountsPointer);
            Bytes(0x42, 0x3B, 0x14, 0x90);                                     // cmp edx,[rax+r10*4]
            managed.Add(Near(0x83));
            Bytes(0x42, 0x8B, 0x14, 0x90);                                     // edx = count
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.JitInstructionCountOffset);
            Bytes(0x4C, 0x89, 0x9B); Dword(JITx86_Gekko.JitInstructionCacheOffset);
            Bytes(0x41, 0x8B, 0x11);                                           // edx = vBase
            Bytes(0x89, 0x93); Dword(JITx86_Gekko.JitVirtualBaseOffset);
            Bytes(0x44, 0x89, 0x83); Dword(JITx86_Gekko.CodePageOffset);       // page
            Bytes(0x41, 0x03, 0x49, 20);                                       // ecx += pBase
            Bytes(0xC1, 0xE9, 12);
            Bytes(0x89, 0x8B); Dword(JITx86_Gekko.CodePhysicalPageOffset);
            Bytes(0x44, 0x89, 0x93); Dword(JITx86_Gekko.CodeBackingIndexOffset);
            StoreChainInt(JITx86_Gekko.CodeStaleOffset, 0);
            // A resolve that needed this select dispatches once more here and,
            // on success, points its cell at the far linked entry.
            Bytes(0x4c, 0x8b, 0x93); Dword(LinkFarCellOffset);                 // r10 = pending cell
            Bytes(0x4d, 0x85, 0xd2);
            int noFarCell = Near(0x84); Patch(noFarCell, reloadLoop);
            Bytes(0x48, 0xc7, 0x83); Dword(LinkFarCellOffset); Dword(0);
            EmitDispatch(2, nativeSelects);

            int budgetEnd = length;
            Bytes(0x48, 0x3B, 0x83); Dword(RealSliceEndOffset);
            int decDeadline = Near(0x83);                            // jae: real slice end
            int select = length;
            Bytes(0x48, 0xc7, 0x83); Dword(LinkFarCellOffset); Dword(0);       // no far fill
            foreach (int jump in managed)
                Patch(jump, select);
            EmitChainFpFlush();
            Bytes(0x48, 0x89, 0xD9); // RCX = native RuntimeState
            Bytes(0x48, 0x89); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            MovRaxImmediate((long)(delegate* unmanaged[Cdecl]<nint, int>)&JITx86_Gekko.ChainSelect);
            Bytes(0xFF, 0xD0);
            Bytes(0x48, 0x8b); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            Bytes(0x85, 0xC0); // negative error ends this slice
            int selectFailed = Near(0x88); // js
            int selected = LongJump(); Patch(selected, reloadLoop);

            int recompile = length;
            EmitChainFpFlush();
            EmitPublishCr();
            Bytes(0x48, 0x89, 0xD9); // RCX = native RuntimeState
            Bytes(0x48, 0x89); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            MovRaxImmediate((long)(delegate* unmanaged[Cdecl]<nint, nint>)&JITx86_Gekko.ChainRecompile);
            Bytes(0xFF, 0xD0);
            Bytes(0x48, 0x8b); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            Bytes(0x49, 0x89, 0xc2);                                 // mov r10,rax
            EmitTakeCr();                                            // an instruction may have been interpreted
            Bytes(0x4d, 0x85, 0xd2);                                 // test r10,r10
            int compileMissing = Near(0x84);
            // A native compilation callback clobbers volatile registers.
            // Re-enter the direct physical-cache head dispatcher.
            int compiled = LongJump(); Patch(compiled, reloadLoop);

            // A null native entry is never a successful dispatch. The callback
            // normally records its own negative error with PC/opcode context;
            // enforce the return-code contract if any path forgets to do so.
            int missingEntry = length;
            Patch(compileMissing, missingEntry);
            Bytes(0x83, 0xBB); Dword(JITx86_Gekko.ErrorOffset); Byte(0);
            int missingHasError = Near(0x85);
            StoreChainInt(JITx86_Gekko.ErrorOffset, Gekko.HardwareUnavailable);
            Patch(missingHasError, length);
            int missingExit = LongJump();

            // Compiled blocks JMP to this link with their successor PC in EAX.
            // The chain owns cycle retirement, interrupt boundaries and budget.
            linkOffset = length;
            // Native dispatch preserves the open FP run just like a direct
            // block link. Close it before leaving for the host below.
            WriteChainEax(JITx86_Gekko.PCOffset);               // (blocks retire into Cycles)
            // quotient/remainder for N retired instructions, not a one-tick
            // assumption. This is executed once per compiled CFG exit, never
            // for each PowerPC instruction. One Gekko TB/DEC tick = 12 cycles.
            int repeat = LongJump(); Patch(repeat, loop);

            // Resolve link: an exit cell's first use, a dynamic exit whose
            // target is not the cell's, or a linked entry whose checks did not
            // all pass (EAX = successor, R10 = cell). The same retirement and
            // checks as the link; a direct dispatch success also points the
            // cell at the block's linked entry and records its PC. A direct
            // dispatch requires the selected page, which is the source block
            // head's page, so a cell only ever names a block in that page.
            resolveOffset = length;
            // R10 stays live through resolution, including the first exit
            // from an FP run, so the next visit can use this cell.
            WriteChainEax(JITx86_Gekko.PCOffset);
            List<int> farSelects = new();
            EmitDispatch(1, farSelects);
            foreach (int jump in farSelects) Patch(jump, length);
            Bytes(0x4c, 0x89, 0x93); Dword(LinkFarCellOffset);                 // far fill pending
            int toSelect = LongJump(); nativeSelects.Add(toSelect);

            // A failed page selection or compilation exits without retiring a
            // block. Only actual guest-block exits may enter the link above.
            // Never patch a code label as though it were a rel32 placeholder:
            // doing so overwrites the beginning of the link's machine code.
            int end = length;
            Patch(selectFailed, end);
            Patch(missingExit, end);
            Patch(decDeadline, end);
            foreach (int jump in errorEnds) Patch(jump, end);
            foreach (int jump in budgetEnds) Patch(jump, budgetEnd);
            foreach (int jump in nativeSelects) Patch(jump, nativeSelect);
            foreach (int jump in selects) Patch(jump, select);
            foreach (int jump in recompiles) Patch(jump, recompile);
            EmitChainFpFlush();
            EmitPublishCr();
            Bytes(0x48, 0x89, 0xD9);
            Bytes(0x48, 0x89); RbxOperand(7, JITx86_Gekko.Layout.Cycles);
            MovRaxImmediate((long)(delegate* unmanaged[Cdecl]<nint, void>)&JITx86_Gekko.ChainFinish);
            Bytes(0xFF, 0xD0);
            ReadChainEax(JITx86_Gekko.PCOffset);
            WriteChainEax(JITx86_Gekko.Layout.BaseAddress);
            // The next slice starts with this PC's cache entry.
            Bytes(0x2B, 0x83); Dword(JITx86_Gekko.JitVirtualBaseOffset);
            Bytes(0xC1, 0xE0, JITx86_Gekko.JitEntryShift - 2);
            Bytes(0x48, 0x03, 0x83); Dword(JITx86_Gekko.JitInstructionCacheOffset);
            Bytes(0x0F, 0x18, 0x08);                                 // prefetcht0 [rax]
            StoreChainInt(JITx86_Gekko.Layout.GlobalIndex, 0);
            StoreChainByte(JITx86_Gekko.Layout.MappingValid, 0);
            Bytes(0x48, 0x63, 0x83); Dword(JITx86_Gekko.ErrorOffset);
            Bytes(0x83, 0xF8, unchecked((byte)Gekko.HardwarePending));
            int pending = Near(0x84);
            Bytes(0x48, 0x85, 0xC0);
            int failed = Near(0x85);
            Patch(pending, length);
            ReadChainRax(JITx86_Gekko.Layout.Cycles);
            Bytes(0x48, 0x2B, 0x83); Dword(JITx86_Gekko.SliceStartOffset);
            Patch(failed, length);
            for (int i = 0; i < HostFprs; i++) MoveChainXmm(i, store: false);
            Bytes(0x48, 0x81, 0xC4); Dword(ChainFrameBytes);
            Bytes(0x5F, 0x5E, 0x5D, 0x41, 0x5F,
                  0x41, 0x5E, 0x41, 0x5D, 0x41, 0x5C, 0x5B, 0xC3);
            return Code.ToArray();
        }
    }
}
