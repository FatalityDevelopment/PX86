using System.Runtime.CompilerServices;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // RBX = pinned host chain state, R12 = DSP registers, R13 = DSP
        // RuntimeState, R14 = DSP data map, R15 = system HW register bank,
        // RDI = DSP IRAM iCache, RSI = DSP IROM iCache, RBP = hardware stacks.
        // Blocks JMP into/out of this ONE frame; they never call a managed
        // per-instruction dispatch or construct a second ABI frame.
        internal byte[] EmitChain(out int linkOffset, out int linkCellOffset, out int loopOffset)
        {
            PushNative(3); PushNative(5); PushNative(6); PushNative(7);
            PushNative(12); PushNative(13); PushNative(14); PushNative(15);
            Bytes(0x48, 0x83, 0xEC, 0x48); // shadow space, XMM6/7 saves, alignment
            Bytes(0xf3, 0x0f, 0x7f, 0x74, 0x24, 0x20); // movdqu [rsp+32],xmm6
            Bytes(0xf3, 0x0f, 0x7f, 0x7c, 0x24, 0x30); // movdqu [rsp+48],xmm7
            Mov64(3, 1); // RBX=ChainState* (Win64 RCX)
            Load64(12, 3, JITx86_DSP.OffsetRegisters);
            Load64(13, 3, JITx86_DSP.OffsetRuntime);
            Load64(14, 3, JITx86_DSP.OffsetDataMap);
            Load64(14, 14, 12); // R14 = pinned DSP data RAM (dataMap[0].mem16)
            Load64(15, 3, JITx86_DSP.OffsetHWRegisters);
            Load64(7, 3, JITx86_DSP.OffsetRamCache);
            Load64(6, 3, JITx86_DSP.OffsetRomCache);
            Load64(5, 3, JITx86_DSP.OffsetStacks);
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            Store64(3, JITx86_DSP.OffsetSliceStart, 0);
            Add64(0, 2); // Win64 RDX is the requested DSP cycle budget
            Store64(3, JITx86_DSP.OffsetSliceEnd, 0);
            Store32Imm(3, JITx86_DSP.OffsetError, 0);
            Store32Imm(3, JITx86_DSP.OffsetActiveBacking, -1);
            Store32Imm(3, JITx86_DSP.OffsetActiveHead, -1);
            Store8Imm(3, JITx86_DSP.OffsetMemoryHardwareEvent, 0);
            Store8Imm(3, JITx86_DSP.OffsetLazyMode, 0);
            Mov32Imm(0, 0);
            Store64(3, JITx86_DSP.OffsetActiveCacheEntry, 0);
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 0);

            int dispatch = Length;
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            Load64(1, 3, JITx86_DSP.OffsetSliceEnd);
            Cmp64(0, 1);
            int budgetExit = Jcc(3); // JAE
            Load32(0, 3, JITx86_DSP.OffsetError);
            Test32(0, 0);
            int errored = Jcc(8); // JS
            Load32(0, 15, HWController.DSPInterface.CONTROL * 4);
            TestImm(0, 4);
            int halted = Jcc(5); // JNE

            // Exact interrupt masks of the original DSP.RunX(), tested once
            // at each chain transition. Compiled blocks additionally check
            // before every guest instruction, so an SR change is observable
            // at the very next instruction boundary.
            TestImm(0, 2);
            int noExternal = Jcc(4); // JZ
            Load16(0, 12, DSP.SR * 2);
            TestImm(0, 0x800);
            int external = Jcc(5); // JNE
            Patch(noExternal, Length);
            Load32(0, 13, JITx86_DSP.OffsetPendingExceptions);
            Test32(0, 0);
            int noInternal = Jcc(4); // JZ
            Load16(0, 12, DSP.SR * 2);
            TestImm(0, 0x200);
            int internalPending = Jcc(5); // JNE
            Patch(noInternal, Length);
            int regular = Jmp();
            int service = Length;
            Patch(external, service);
            Patch(internalPending, service);
            EmitChainPendingStatus(); // the service pushes SR
            // The serviced vector is not the missing block's successor.
            Mov32Imm(0, 0);
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 0);
            Mov64(1, 3); // RCX = ChainState*
            Mov64Imm(0, (long)(delegate* unmanaged[Cdecl]<nint, int>)&JITx86_DSP.ServiceInterrupt);
            CallReg(0);
            ReloadDataRamBase();
            Test32(0, 0);
            int failedService = Jcc(8); // JS
            int serviced = Jmp(); Patch(serviced, dispatch);
            Patch(regular, Length);

            // Head entry is selected from physical IRAM/IROM instruction
            // caches. There is no dictionary, block-owned instruction array,
            // or source-snapshot comparison in native dispatch.
            Load32(0, 13, JITx86_DSP.OffsetBackingIndex);
            CmpImm(0, 0);
            int ram = Jcc(4); // JE
            CmpImm(0, 1);
            int invalidBacking = Jcc(5); // JNE
            Mov64(10, 6); // IROM
            int selected = Jmp();
            Patch(ram, Length);
            Mov64(10, 7); // IRAM
            Patch(selected, Length);
            Load16(1, 13, JITx86_DSP.OffsetGlobalIndex);
            CmpImm(1, 4096);
            int invalidIndex = Jcc(3); // JAE
            // ECX *= ICacheEntry sizeof: 88, with all metadata pinned.
            Bytes(0x69, 0xC9); Dword(88);
            Add64(10, 1);
            Load8(0, 10, 64);
            Test32(0, 0);
            int uncompiled = Jcc(4);
            Load8(0, 10, 65);
            Test32(0, 0);
            int notHead = Jcc(4);
            Load64(0, 10, 56);
            // Test the complete 64-bit machine-code entry.
            Test64(0);
            int noNativeEntry = Jcc(4);
            Load32(2, 13, JITx86_DSP.OffsetBackingIndex);
            Store32(3, JITx86_DSP.OffsetActiveBacking, 2);
            Load16(2, 13, JITx86_DSP.OffsetGlobalIndex);
            Store32(3, JITx86_DSP.OffsetActiveHead, 2);
            Store8Imm(3, JITx86_DSP.OffsetActiveCodeInvalidated, 0);
            Store64(3, JITx86_DSP.OffsetActiveCacheEntry, 10);
            // Fast native head is safe only when *all* its decoded guest
            // instructions fit in this exact DSP slice. Otherwise enter the
            // precise copy (same native code, with instruction budget guards).
            // Neither path calls managed opcodes or scales guest cycles.
            Load32(2, 10, 80); // ICacheEntry.nativeCount
            Load64(8, 3, JITx86_DSP.OffsetSliceEnd);
            Load64(9, 13, JITx86_DSP.OffsetCycles);
            Sub64(8, 9);
            Cmp64(8, 2);
            int enoughCycles = Jcc(3); // JAE
            Load32(2, 10, 84); // ICacheEntry.nativeSlowOffset
            Add64(0, 2);
            Patch(enoughCycles, Length);
            // A link that missed its block's exit cell: record this head.
            Load64(11, 3, JITx86_DSP.OffsetPendingLinkCell);
            Test64(11);
            int noCell = Jcc(4);
            Store64(11, 0, 10);
            Load16(2, 13, JITx86_DSP.OffsetGlobalIndex);
            Load32(1, 13, JITx86_DSP.OffsetBackingIndex);
            ShlImm(1, 16);
            Or32(2, 1);
            Store32(11, 8, 2);
            Xor32(2, 2);
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 2);
            Patch(noCell, Length);
            JmpReg(0);

            int compile = Length;
            Patch(invalidBacking, compile);
            Patch(invalidIndex, compile);
            Patch(uncompiled, compile);
            Patch(notHead, compile);
            Patch(noNativeEntry, compile);
            Mov64(1, 3);
            Mov64Imm(0, (long)(delegate* unmanaged[Cdecl]<nint, nint>)&JITx86_DSP.CompileHead);
            CallReg(0);
            ReloadDataRamBase();
            Test64(0);
            int compileFailed = Jcc(4);
            int compiled = Jmp(); Patch(compiled, dispatch);

            // Every compiled guest block ends with JMP here. Cycle retirement
            // is already committed by the native opcode, never by interpreter
            // or per-block managed dispatch. A block whose exit cell missed
            // enters one entry earlier with R11 = that cell.
            linkCellOffset = Length;
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 11);
            int linkBody = Jmp();
            linkOffset = Length;
            Mov32Imm(0, 0);
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 0);
            Patch(linkBody, Length);
            // A tight DSP loop very often returns to the same compiled head.
            // Do not reconstruct its physical iCache address or call the
            // compiler on every iteration. The normal chain checks remain the
            // fallback for changes of head, interrupts, exceptions and HALT.
            // No guest-cycle, polling or IRQ checks are dropped on this edge.
            // Check the architectural target FIRST. An ordinary cross-head
            // exit pays only this short mismatch test before the selector.
            Load32(0, 3, JITx86_DSP.OffsetActiveHead);
            Load16(1, 13, JITx86_DSP.OffsetGlobalIndex);
            Cmp32(0, 1);
            int otherHeadRelink = Jcc(5);
            Load32(0, 3, JITx86_DSP.OffsetActiveBacking);
            Load32(1, 13, JITx86_DSP.OffsetBackingIndex);
            Cmp32(0, 1);
            int otherBankRelink = Jcc(5);
            Cmp8ZeroMemory(3, JITx86_DSP.OffsetActiveCodeInvalidated);
            int invalidatedRelink = Jcc(5);
            Cmp32ZeroMemory(3, JITx86_DSP.OffsetError);
            int errorRelink = Jcc(5);
            Load32(0, 15, HWController.DSPInterface.CONTROL * 4);
            TestImm(0, 6); // HALT or pending external IRQ -> full selector
            int controlRelink = Jcc(5);
            Cmp32ZeroMemory(13, JITx86_DSP.OffsetPendingExceptions);
            int exceptionRelink = Jcc(5);
            // A native head is published only after compilation. When an IRAM
            // DMA changes any owned instruction word, the owner invalidator
            // sets ActiveCodeInvalidated for the executing head BEFORE
            // clearing its iCache validity. ClearNativeCache is run only
            // during reset/load, outside the active native frame. Therefore
            // a matching, non-invalidated head cannot become unpublished;
            // repeatedly testing the same three iCache fields on every
            // tight-loop back edge is unnecessary. The exact-budget selector
            // below still reads the existing active cache entry.
            Load64(10, 3, JITx86_DSP.OffsetActiveCacheEntry);
            // RAX was overwritten by the DSP control check above. Restore
            // the compiled native entry before adding the precise-path offset
            // and jumping to it on the same-head fast relink.
            Load64(0, 10, 56); // ICacheEntry.nativeEntry

            Load64(8, 3, JITx86_DSP.OffsetSliceEnd);
            Load64(9, 13, JITx86_DSP.OffsetCycles);
            Cmp64(9, 8);
            int exhaustedRelink = Jcc(3); // JAE
            Sub64(8, 9);
            Load32(2, 10, 80);
            Cmp64(8, 2);
            int fastRelink = Jcc(3);
            Load32(2, 10, 84); // exact-cycle short-slice variant
            Add64(0, 2);
            Patch(fastRelink, Length);
            Inc64Memory(3, JITx86_DSP.OffsetNativeSameHeadLinks);
            Xor32(11, 11);
            Store64(3, JITx86_DSP.OffsetPendingLinkCell, 11);
            JmpReg(0);
            int ordinaryLink = Length;
            Patch(invalidatedRelink, ordinaryLink);
            Patch(errorRelink, ordinaryLink);
            Patch(controlRelink, ordinaryLink);
            Patch(exceptionRelink, ordinaryLink);
            Patch(otherBankRelink, ordinaryLink);
            Patch(otherHeadRelink, ordinaryLink);
            Patch(exhaustedRelink, ordinaryLink);
            int link = Jmp(); Patch(link, dispatch);

            int exit = Length;
            Patch(budgetExit, exit);
            Patch(errored, exit);
            Patch(halted, exit);
            Patch(failedService, exit);
            Patch(compileFailed, exit);
            EmitChainPendingStatus(); // SR is complete outside the chain
            Load16(0, 13, JITx86_DSP.OffsetGlobalIndex);
            Load32(1, 13, JITx86_DSP.OffsetBackingIndex);
            ShlImm(1, 16);
            Or32(0, 1);
            Store32(3, JITx86_DSP.OffsetResumeKey, 0);
            Load64(0, 13, JITx86_DSP.OffsetCycles);
            Load64(1, 3, JITx86_DSP.OffsetSliceStart);
            Sub64(0, 1);
            Load32(2, 3, JITx86_DSP.OffsetError);
            Test32(2, 2);
            int noError = Jcc(9); // JNS
            // Sign-extend -1/-2/-3 into the 64-bit return value; MOV r32
            // alone would turn a negative error into a successful 4G count.
            Mov32(0, 2);
            ShlImm(0, 32, true);
            SarImm(0, 32, true);
            Patch(noError, Length);
            Bytes(0xf3, 0x0f, 0x6f, 0x74, 0x24, 0x20);
            Bytes(0xf3, 0x0f, 0x6f, 0x7c, 0x24, 0x30);
            Bytes(0x48, 0x83, 0xC4, 0x48);
            PopNative(15); PopNative(14); PopNative(13); PopNative(12);
            PopNative(7); PopNative(6); PopNative(5); PopNative(3);
            Ret();
            // The cold loop-unwind routine shares the one native chain frame.
            // It is not a second block and does not execute managed opcodes.
            loopOffset = Length;
            EmitSharedHardwareLoopUnwind(linkOffset);
            return Code.ToArray();
        }

        private void EmitChainPendingStatus()
        {
            Cmp8ZeroMemory(3, JITx86_DSP.OffsetLazyMode);
            int none = Jcc(4); // JE
            EmitPendingStatusCompute();
            Patch(none, Length);
        }
        private void Test64(int register)
        {
            Rex(true, register, 0, register);
            Byte(0x85); Modrm(3, register, register);
        }
        private void Store8Imm(int baseReg, int disp, byte value)
        {
            Rex(false, 0, 0, baseReg);
            Byte(0xC6); MemoryModrm(0, baseReg, disp); Byte(value);
        }
    }
}
