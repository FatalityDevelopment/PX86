using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private void MovPtr(int register, nint pointer)
        {
            Rex(true, 0, 0, register);
            Emit((byte)(0xB8 + (register & 7)));
            U32((uint)(nuint)pointer);
            U32((uint)((ulong)(nuint)pointer >> 32));
        }

        private void SaveRegisters()
        {
            for (int i = 0; i < 8; i++)
                StateMem(0x89, Map(i, 32), i * 4);
            StateMem(0x89, 15, 32);
            StateMem(0x89, 11, 36);
            StateMem(0x89, 14, 40);
            // Compiled code keeps retired + remaining quota in [R12+96]; everything
            // outside it sees the retired count. R13 is reloaded with the registers.
            Emit(0x4D, 0x63, 0xEE); // MOVSXD R13,R14D
            StateMem(0x29, 13, 96, true);
        }

        private void LoadRegisters()
        {
            for (int i = 0; i < 8; i++)
                StateMem(0x8B, Map(i, 32), i * 4);
            StateMem(0x8B, 15, 32);
            StateMem(0x8B, 11, 36);
            StateMem(0x8B, 14, 40);
            Emit(0x4D, 0x63, 0xEE); // MOVSXD R13,R14D
            StateMem(0x01, 13, 96, true);
            StateMem(0x8B, 13, 48, true);
        }

        private void HostFP()
        {
            TestState(14792, 1); int inactive = Jcc(4);
            StateMem(0x8B, 10, 10112, true);
            Emit(0x41, 0x0F, 0xAE, 0x02); // FXSAVE guest
            StateMem(0x8B, 10, 10104, true);
            Emit(0xDB, 0xE3); // FNINIT: the host's x87 stack is empty
            Emit(0x41, 0xD9, 0x2A); // FLDCW [R10]
            Emit(0x41, 0x0F, 0xAE, 0x52, 24); // LDMXCSR [R10+24]
            for (int i = 6; i <= 8; i++) { Rex(false, i, 0, 10); Emit(0x0F, 0x10, (byte)(0x82 | ((i & 7) << 3))); U32((uint)(160 + i * 16)); } // MOVUPS XMMi,[R10+n]
            StateI(14792, 0); Patch(inactive, Position);
        }

        // .NET code may return with the upper vector halves in use; SSE after that is slow on some processors.
        private void LoadGuestFP()
        {
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported) Emit(0xC5, 0xF8, 0x77); // VZEROUPPER
            // Compiled code uses XMM0-8; of those the host only needs XMM6-8 back.
            StateMem(0x8B, 10, 10104, true);
            Emit(0x41, 0xD9, 0x3A); // FNSTCW [R10]
            Emit(0x41, 0x0F, 0xAE, 0x5A, 24); // STMXCSR [R10+24]
            for (int i = 6; i <= 8; i++) { Rex(false, i, 0, 10); Emit(0x0F, 0x11, (byte)(0x82 | ((i & 7) << 3))); U32((uint)(160 + i * 16)); } // MOVUPS [R10+n],XMMi
            StateMem(0x8B, 10, 10112, true);
            Emit(0x41, 0x0F, 0xAE, 0x0A); // FXRSTOR guest
        }

        // Emitted only at the first FP operation in a native section. Integer
        // MMIO/port exits never copy an untouched host or guest FP image.
        private void EnsureGuestFP()
        {
            if (fpActivationEmitted) return;
            fpActivationEmitted = true;
            bool packed = flagsInR11 || !FlagsLiveIn;
            if (!packed) SaveFlags();
            TestState(14792, 1); int active = Jcc(5);
            LoadGuestFP();
            StateI(14792, 1); Patch(active, Position);
            if (!packed) RestoreFlags();
        }

        private void NativeCall(nint address)
        {
            MovPtr(10, address);
            Emit(0x41, 0xFF, 0xD2); // CALL R10 (Windows x64 ABI)
        }

        private void TestState(int offset, uint mask)
        {
            // All callers branch on ZF. Use a byte TEST when the mask only
            // touches one byte of the state field, including IF and TF.
            int byteIndex = 0;
            uint bits = mask;
            if (bits != 0)
            {
                while ((bits & 0xFF) == 0) { bits >>= 8; byteIndex++; }
                if (bits <= 0xFF)
                {
                    Emit(0x41, 0xF6, 0x84, 0x24); U32((uint)(offset + byteIndex)); Emit((byte)bits);
                    return;
                }
            }
            Emit(0x41, 0xF7, 0x84, 0x24);
            U32((uint)offset);
            U32(mask);
        }

        // Only the chain owns the host frame. Compiled instruction blocks are
        // direct JMP targets, and every cold handler resumes this same frame.
        internal int EmitRunX86Chain(CPU.RuntimeState* state, int[] labels, nint recompile, nint emitSlow)
        {
            Emit(0x53, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55,
                0x41, 0x56, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x28);
            MovPtr(12, (nint)state);
            StateMem(0x89, 1, 40);
            StateMem(0x89, 1, 12720);
            StateI(44, 0);
            StateI(12820, 0);
            StateMem(0x8B, 10, 12712, true);
            Mov(9, 1);
            RR(0x01, 9, 10, 64);
            StateMem(0x89, 10, 160, true);
            StateI(14792, 0);
            StateI(CPU.CallIdleOffset, 0); // a call-poll iteration never spans chain runs
            LoadRegisters();
            // Only a completed hardware read may resume an interior native
            // instruction. No guest lookup, decode or recompile on this edge.
            TestState(128, 1); int normal = Jcc(4);
            StateMem(0x8B, 10, 14784, true);
            RR(0x85, 10, 10, 64); int noResume = Jcc(4);
            Emit(0x41, 0xFF, 0xE2);
            Patch(normal, Position); Patch(noResume, Position);
            int sliceBoundary = Jump();
            List<int> exits = new();

            // The quota ends a slice only at a control transfer (see
            // X64Emitter.Finish), never here: the dispatcher is also reached
            // from fallthrough edges whose links are unresolved, code writes
            // and refills, which depend on the code cache's history. A guest
            // that runs a million clocks without one (a far-transfer loop)
            // still ends its slice.
            int link = Position;
            GroupI(7, 14, unchecked((uint)-0x100000));
            int budget = Jcc(0xE);
            TestState(12772, uint.MaxValue);
            int trace = Jcc(5);
            TestState(696, uint.MaxValue);
            int halted = Jcc(5);
            // A slice mostly starts at a target entered before.
            List<int> unknown = new();
            TargetLookup(unknown);
            foreach (int branch in unknown) Patch(branch, Position);

            // Translate the linear target through the hardware TLB, then use
            // the byte offset in the existing contiguous RAM/ROM ICache bank.
            Mov(9, 15);
            Emit(0xC7, 0x44, 0x24, 0x10); U32(0); // MOV DWORD [RSP+10h],0 (no paging: no TLB entry)
            TestState(412, 0x80000000);
            int physical = Jcc(4);
            Mov(10, 9);
            ShiftI(10, 5, 12);
            StateMem(0x8B, 13, 104, true);
            Emit(0x47, 0x8B, 0x54, 0x95, 0x00); // MOV R10D,[R13+R10*4]
            Emit(0x41, 0xF7, 0xC2);
            U32(1);
            int mapMiss = Jcc(4);
            Emit(0x44, 0x89, 0x54, 0x24, 0x10); // MOV [RSP+10h],R10D (TLB entry for the target cache)
            GroupI(4, 10, 0xFFFFF000);
            GroupI(4, 9, 0xFFF);
            RR(0x09, 10, 9);
            Patch(physical, Position);
            GroupI(7, 9, RAM.RAM_APERTURE);
            int ram = Jcc(2);
            GroupI(7, 9, 0xF0000000);
            int notAlias = Jcc(2);
            GroupI(7, 9, 0xF8000000);
            int alias = Jcc(2);
            Patch(notAlias, Position);
            GroupI(7, 9, RAM.FLASH_BASE);
            int unmapped = Jcc(2);
            GroupI(5, 9, RAM.FLASH_BASE);
            StateMem(0x8B, 10, 12736, true);
            StateMem(0x8B, 13, 80, true);
            int selected = Jump();
            Patch(ram, Position);
            Patch(alias, Position);
            GroupI(4, 9, RAM.RAM_MASK);
            StateMem(0x8B, 10, 56, true);
            StateMem(0x8B, 13, 48, true);
            Patch(selected, Position);
            Emit(0x47, 0x8B, 0x0C, 0xCA); // MOV R9D,[R10+R9*8] (JitCacheEntry.Head)
            RR(0x85, 9, 9);
            int emptySlot = Jcc(4);
            Emit(0x4D, 0x01, 0xCA); // ADD R10,R9: the head, relative to its cache
            Emit(0x45, 0x39, 0x7A, JitHead.VirtualPCOffset); // CMP [head.virtualPC],R15D
            int aliasMiss = Jcc(5);
            Emit(0x45, 0x8B, 0x4A, JitHead.EntryPrefixOffset); // head.EntryPrefix
            Mov(13, 10, 64); // head
            Emit(0x4D, 0x8B, 0x52, JitHead.DelegateOffset); // head.x86DelegatePtr
            RR(0x85, 10, 10, 64);
            int compileMiss = Jcc(4);
            RR(0x85, 9, 9); int prefixEntry = Jcc(5);
            // Remember the target for RET and indirect JMP/CALL sites.
            Emit(0x45, 0x69, 0xCF); U32(CPU.TargetHash); // IMUL R9D,R15D,hash
            Emit(0x41, 0xC1, 0xE9, 20); Emit(0x41, 0xC1, 0xE1, 5); // SHR R9D,20; SHL R9D,5
            Emit(0x4F, 0x8D, 0x8C, 0x0C); U32(CPU.TargetCacheOffset); // LEA R9,[R12+R9+cache]
            Emit(0x45, 0x89, 0x39); // MOV [R9],R15D
            Emit(0x4D, 0x89, 0x51, 0x08); // MOV [R9+8],R10
            Emit(0x4D, 0x89, 0x69, 0x10); // MOV [R9+16],R13
            Emit(0x44, 0x8B, 0x6C, 0x24, 0x10); Emit(0x45, 0x89, 0x69, 0x04); // TLB entry -> [R9+4]
            Emit(0x45, 0x8B, 0xAC, 0x24); U32((uint)CPU.LinkGenerationOffset); Emit(0x45, 0x89, 0x69, 0x18); // generation -> [R9+24]
            StateMem(0x8B, 13, 48, true);
            Emit(0x41, 0xFF, 0xE2); // JMP compiled head
            // The shared section exit charges its original static prefix.
            // Cancel the unexecuted prefix on entry, so the net retirement
            // and scheduler cycles are exactly those actually executed.
            Patch(prefixEntry, Position);
            StateMem(0x8B, 13, 48, true);
            RR(0x01, 9, 14);
            RestoreFlags(); // interior instruction requires live guest flags
            Emit(0x41, 0xFF, 0xE2);

            // A translation refill is not a compiler miss. Even the rare
            // page-walker fallback is native, including guest fault delivery.
            Patch(mapMiss, Position);
            Mov(10, 15);
            StateMem(0x2B, 10, 484);
            StateMem(0x3B, 10, 488);
            int fetchLimit = Jcc(7);
            StateMem(0x89, 15, 72);
            StateI(124, 0);
            EmitNativePageWalk();
            Patch(Jcc(5), link);
            int fetchPageFault = Jump();
            labels[CPU.CompileMiss] = Position;
            Patch(emptySlot, Position);
            Patch(aliasMiss, Position);
            Patch(compileMiss, Position);
            StateI(12824, 0);
            int compileNormal = Jump();
            // Invalid executable mappings terminate rather than calling C#.
            Patch(fetchLimit, Position);
            Patch(unmapped, Position);
            StateI(12820, CPU.CompileMiss);
            StateI(44, unchecked((uint)CPU.HardwareUnavailable));
            exits.Add(Jump());

            EmitChainResolve(labels, link);

            // These are native chain edges, not callbacks. All guest registers
            // and floating-point state remain live across RAM writes.
            labels[CPU.CodeWrite] = Position;
            StateMem(0x8B, 9, 64); MovI(10, 0);
            int contiguousWrite = Jump();
            labels[CPU.SplitWrite] = Position;
            Emit(0x4D, 0x8D, 0x8C, 0x24); U32(10664);
            int splitWrite = Jump();
            labels[CPU.StackWrite] = Position;
            Emit(0x4D, 0x8D, 0x8C, 0x24); U32(208);
            int stackWrite = Jump();
            labels[CPU.DescriptorWrite] = Position;
            StateI(68, 6);
            Emit(0x4D, 0x8D, 0x8C, 0x24); U32(636);
            Patch(splitWrite, Position); Patch(stackWrite, Position);
            MovI(10, 1);
            Patch(contiguousWrite, Position);
            EmitNativeCodeInvalidation();
            // No managed interrupt polling. Only an actual PIC INTA request
            // exits the chain; vector delivery itself is native.
            labels[CPU.InterruptBoundary] = Position;
            Patch(sliceBoundary, Position);
            StateMem(0x8B, 10, 12832); RR(0x85, 10, 10); int acknowledged = Jcc(9);
            TestState(12772, uint.MaxValue); int tracePending = Jcc(5);
            TestState(408, 0x100); int tfPending = Jcc(5);
            TestState(408, 0x200); int maskedIRQ = Jcc(4);
            TestState(12724, uint.MaxValue); int irqPending = Jcc(5);
            Patch(maskedIRQ, Position);
            Jump(link);
            int eventGate = Position;
            Patch(acknowledged, Position); Patch(irqPending, Position); Patch(tracePending, Position); Patch(tfPending, Position);
            CallCold(NativeCold.InterruptBoundary, CPU.InterruptBoundary, exits);
            TestState(696, uint.MaxValue); int eventHalted = Jcc(5);
            TestState(12772, uint.MaxValue); int eventTrace = Jcc(5);
            Jump(link);

            // Halted CPU consumes guest time, not retired instructions. It
            // resumes only when an architectural event clears HLT.
            labels[CPU.Halted] = Position;
            TestState(12772, uint.MaxValue); Patch(Jcc(5), eventGate);
            TestState(408, 0x100); Patch(Jcc(5), eventGate);
            TestState(408, 0x200); int haltMasked = Jcc(4);
            TestState(12724, uint.MaxValue); Patch(Jcc(5), eventGate);
            Patch(haltMasked, Position); Patch(eventHalted, Position);
            Emit(0x4D, 0x63, 0xEE); StateMem(0x29, 13, 96, true); // the rest of the slice retires nothing
            MovI(14, 0); exits.Add(Jump());

            // Cold data translation: R10 addresses {retryRel32, PC, retired,
            // write}. The page walker owns stack bytes 0..31; retain the
            // immutable descriptor in the existing last eight-byte slot.
            labels[CPU.NativeDataRefill] = Position;
            Emit(0x4C, 0x89, 0x54, 0x24, 0x20);
            StateMem(0x89, 9, 72);
            Emit(0x45, 0x8B, 0x7A, 0x0C); // MOV R15D,[R10+12]
            StateMem(0x89, 15, 124);
            EmitNativePageWalk();
            Emit(0x4C, 0x8B, 0x54, 0x24, 0x20); // MOV R10,[RSP+32], preserves ZF
            int refillFailed = Jcc(4);
            StateMem(0x8B, 9, 72);
            Emit(0x4D, 0x63, 0x3A); // MOVSXD R15,DWORD PTR [R10]
            Emit(0x4F, 0x8D, 0x54, 0x3A, 0x04); // LEA R10,[R10+R15+4]
            Emit(0x41, 0xFF, 0xE2); // JMP R10
            Patch(refillFailed, Position);
            Emit(0x45, 0x8B, 0x7A, 0x04); // guest PC
            Emit(0x45, 0x8B, 0x4A, 0x08); // retired prefix
            RR(0x29, 9, 14); // SUB R14D,R9D
            int refillFault = Jump();

            EmitFastFill(labels, CPU.FastFillRead);
            EmitFastFill(labels, CPU.FastFillWrite);
            EmitFastFill(labels, CPU.FastMissRead);
            EmitFastFill(labels, CPU.FastMissWrite);
            EmitFastFill(labels, CPU.FastMissGroup);
            EmitSlowEntry(labels, emitSlow, link, exits);

            // Probe the actual byte slots, only on writes to marked pages.
            // An allocated but invalidated slot is not published code.
            // Retire only if a head or reverse owners still need invalidation.
            // Return ZF=1 for a clean range. Preserve R9 and R13.
            labels[CPU.NativeCodeCheck] = Position;
            StateMem(0x8B, 10, 112, true);
            Mov(15, 9); ShiftI(15, 5, 12);
            // A watched page is dirtied only through a watched 64-byte line
            // (CPU.SurfaceLinesOffset); a store wider than a line always dirties.
            Emit(0x43, 0xF6, 0x04, 0x3A, 0x02); // TEST BYTE [R10+R15],2
            int firstNotWatched = Jcc(4);
            Emit(0x41, 0x83, 0x7C, 0x24, 0x44, 0x40); // CMP DWORD [R12+68],64
            int firstWide = Jcc(7);
            Mov(10, 9); ShiftI(10, 5, 6);
            Emit(0x45, 0x0F, 0xA3, 0x94, 0x24); U32(CPU.SurfaceLinesOffset); // BT [R12+lines],R10D
            StateMem(0x8B, 10, 112, true);
            int firstClean = Jcc(3);
            Patch(firstWide, Position);
            Emit(0xF0, 0x43, 0x80, 0x0C, 0x3A, 0x04); // LOCK OR BYTE [R10+R15],4
            Emit(0xF0, 0x43, 0x80, 0x24, 0x3A, 0xFD); // LOCK AND BYTE [R10+R15],~2
            Patch(firstNotWatched, Position); Patch(firstClean, Position);
            StateMem(0x8B, 15, 68); RR(0x01, 9, 15); GroupI(5, 15, 1); ShiftI(15, 5, 12);
            Emit(0x43, 0xF6, 0x04, 0x3A, 0x02);
            int lastNotWatched = Jcc(4);
            Emit(0x41, 0x83, 0x7C, 0x24, 0x44, 0x40);
            int lastWide = Jcc(7);
            StateMem(0x8B, 10, 68); RR(0x01, 9, 10); GroupI(5, 10, 1); ShiftI(10, 5, 6);
            Emit(0x45, 0x0F, 0xA3, 0x94, 0x24); U32(CPU.SurfaceLinesOffset);
            StateMem(0x8B, 10, 112, true);
            int lastClean = Jcc(3);
            Patch(lastWide, Position);
            Emit(0xF0, 0x43, 0x80, 0x0C, 0x3A, 0x04);
            Emit(0xF0, 0x43, 0x80, 0x24, 0x3A, 0xFD);
            Patch(lastNotWatched, Position); Patch(lastClean, Position);
            Emit(0x43, 0xF6, 0x04, 0x3A, 0x01); // last page code?
            int lastHasCode = Jcc(5);
            Mov(15, 9); ShiftI(15, 5, 12);
            Emit(0x43, 0xF6, 0x04, 0x3A, 0x01); // first page code?
            int firstHasCode = Jcc(5);
            RR(0x31, 10, 10); // ZF=1, no compiled instruction to invalidate
            Emit(0xFF, 0x64, 0x24, 0x20);
            Patch(lastHasCode, Position); Patch(firstHasCode, Position);
            StateMem(0x8B, 15, 68); RR(0x01, 9, 15);
            Emit(0x44, 0x89, 0x3C, 0x24);
            Mov(15, 9);
            int probe = Position;
            StateMem(0x8B, 10, 56, true);
            Emit(0x4B, 0x83, 0x3C, 0xFA, 0x00); // CMP QWORD [R10+R15*8],0: no JIT cache entry
            int empty = Jcc(4);
            Emit(0x47, 0x8B, 0x54, 0xFA, JitCacheEntry.OwnersOffset); // MOV R10D,[R10+R15*8+Owners]
            RR(0x85, 10, 10);
            int noOwners = Jcc(4);
            Emit(0x4D, 0x03, 0x94, 0x24); U32((uint)CPU.JitOwnersOffset); // ADD R10,[R12+JitOwners]
            Emit(0x41, 0x83, 0x7A, OwnerList.CountOffset, 0x00); // CMP DWORD [list.Count],0
            int owned = Jcc(5);
            Patch(noOwners, Position);
            StateMem(0x8B, 10, 56, true);
            Emit(0x47, 0x8B, 0x14, 0xFA); // MOV R10D,[R10+R15*8] (JitCacheEntry.Head)
            RR(0x85, 10, 10);
            int noHead = Jcc(4);
            Emit(0x4D, 0x03, 0x54, 0x24, 56); // ADD R10,[R12+RAMCache]: the head
            Emit(0x49, 0x83, 0x3A, 0x00); // CMP QWORD [head.x86DelegatePtr],0
            int published = Jcc(5);
            Patch(noHead, Position);
            Patch(empty, Position);
            Emit(0x41, 0xFF, 0xC7);
            Emit(0x44, 0x3B, 0x3C, 0x24);
            Patch(Jcc(2), probe);
            Patch(published, Position); Patch(owned, Position);
            Emit(0xFF, 0x64, 0x24, 0x20);

            // Hardware endpoints do not execute guest instructions. They
            // publish the request and return the actual retired slice prefix.
            foreach (int request in new int[] { CPU.BusRead, CPU.BusWrite, CPU.PortRead, CPU.PortWrite, CPU.PortWriteResume })
            {
                labels[request] = Position;
                StateI(12816, (uint)request);
                exits.Add(Jump());
            }
            // Already unsupported guest operations retain an explicit -2.
            foreach (int failure in new int[] { CPU.CPUIDFault, CPU.ControlFault, CPU.DebugFault, CPU.DescriptorFault, CPU.HaltFault, CPU.FlagsFault, CPU.FPControlUnavailable })
            {
                labels[failure] = Position;
                StateI(12820, (uint)failure);
                StateI(44, unchecked((uint)CPU.HardwareUnavailable));
                exits.Add(Jump());
            }
            labels[CPU.PageMiss] = Position;
            EmitNativePageWalk();
            Patch(Jcc(5), link);
            labels[CPU.PageFaultFallback] = Position;
            Patch(refillFault, Position); Patch(fetchPageFault, Position);
            CallCold(NativeCold.PageMiss, CPU.PageMiss, exits);
            Jump(link);
            labels[CPU.InvalidatePage] = Position;
            CallCold(NativeCold.InvalidatePage, CPU.InvalidatePage, exits);
            Jump(labels[CPU.InterruptBoundary]);
            labels[CPU.ModeChanged] = Position;
            CallCold(NativeCold.ModeChange, CPU.ModeChanged, exits);
            Jump(labels[CPU.InterruptBoundary]);
            labels[CPU.TranslationChanged] = Position;
            CallCold(NativeCold.TranslationChange, CPU.TranslationChanged, exits);
            Jump(labels[CPU.InterruptBoundary]);
            labels[CPU.SoftwareInterrupt] = Position;
            CallCold(NativeCold.SoftwareInterrupt, CPU.SoftwareInterrupt, exits);
            Jump(link);
            labels[CPU.GuestFault] = Position;
            CallCold(NativeCold.GuestFault, CPU.GuestFault, exits);
            Jump(link);
            labels[CPU.DivideFault] = Position;
            CallCold(NativeCold.DivideFault, CPU.DivideFault, exits);
            Jump(link);
            labels[CPU.MSRFault] = Position;
            CallCold(NativeCold.MSRFault, CPU.MSRFault, exits);
            Jump(link);

            // The only unmanaged-to-managed call target in the entire IA-32
            // chain is Recompile. A cold split/step requests emission, not
            // execution of the guest instruction through managed code.
            labels[CPU.SplitAccess] = Position;
            StateI(12824, 1);
            int compileSplit = Jump();
            labels[CPU.TraceBoundary] = Position;
            Jump(eventGate);
            Patch(eventTrace, Position);
            GroupI(7, 14, 0); exits.Add(Jcc(0xE));
            StateI(12824, 2);
            Patch(compileSplit, Position);
            // Recovery entries live on the physical ICache head. The shared
            // native cold edge validates the current opcode and emitter
            // context, then returns the existing entry without a managed
            // transition or a host/guest floating-point context swap.
            SaveRegisters();
            Mov(1, 12, 64);
            NativeCall(NativeCold.LookupRecovery);
            StateMem(0x89, 0, 12728, true);
            RR(0x85, 0, 0, 64);
            int recoveryMiss = Jcc(4);
            LoadRegisters();
            StateMem(0x8B, 10, 12728, true);
            Emit(0x41, 0xFF, 0xE2);
            Patch(compileNormal, Position);
            SaveRegisters();
            Patch(recoveryMiss, Position);
            HostFP();
            NativeCall(recompile);
            StateMem(0x89, 0, 12728, true);
            LoadRegisters();
            TestState(44, 0x80000000); int compileFailed = Jcc(5);
            StateMem(0x8B, 10, 12728, true);
            RR(0x85, 10, 10, 64); Patch(Jcc(4), link);
            TestState(12824, uint.MaxValue); Patch(Jcc(4), link); // normal head: apply entry prefix
            Emit(0x41, 0xFF, 0xE2);
            Patch(compileFailed, Position);
            // A truncated instruction fetch may raise a real guest #PF.
            // Other compile failures keep the compiler's original return code.
            StateMem(0x8B, 10, 340); RR(0x85, 10, 10); exits.Add(Jcc(8));
            TestState(12828, uint.MaxValue); exits.Add(Jcc(4));
            CallCold(NativeCold.FetchFault, CPU.PageMiss, exits);
            Jump(link);

            Patch(trace, labels[CPU.TraceBoundary]);
            Patch(halted, labels[CPU.Halted]);
            labels[CPU.TailComplete] = link;
            // Cold memory guards pass the faulting linear/physical address
            // in R9D, instruction PC in R15D, and exact retired prefix in R10D.
            // No duplicated fault retirement epilogues in compiled blocks.
            labels[CPU.NativeSplitFault] = Position;
            StateMem(0x89, 9, 72);
            RR(0x29, 10, 14);
            Jump(labels[CPU.SplitAccess]);
            // A guest access reached a page whose GPU result is pending. The
            // instruction has not executed; publish the retired prefix, leave
            // the chain for the console to complete the GPU work, then rerun it.
            labels[CPU.GpuResultSync] = Position;
            StateMem(0x89, 9, 92); // BusAddress: the physical RAM offset
            RR(0x29, 10, 14);
            StateI(12816, (uint)CPU.GpuResultSync);
            exits.Add(Jump());
            // A guest access reached a watched byte (Debugger.MemoryWatches): the
            // instruction has not executed; publish the retired prefix and leave
            // the chain; the console stops before it.
            labels[CPU.MemoryWatch] = Position;
            StateMem(0x89, 9, 92); // BusAddress: the physical RAM offset
            RR(0x29, 10, 14);
            StateI(12816, (uint)CPU.MemoryWatch);
            exits.Add(Jump());
            // An armed execution hook: the instruction at R15 has not run.
            // Publish the retired prefix; the console services the hook and
            // the chain resumes at whatever PC the service leaves.
            labels[CPU.PCHook] = Position;
            RR(0x29, 10, 14);
            StateI(12816, (uint)CPU.PCHook);
            exits.Add(Jump());
            labels[CPU.NativeMemoryUnavailable] = Position;
            StateMem(0x89, 9, 72);
            StateI(12820, CPU.NativeMemoryUnavailable);
            RR(0x29, 10, 14);
            StateI(44, unchecked((uint)CPU.HardwareUnavailable));
            labels[0] = Position;
            Patch(budget, Position);
            foreach (int exit in exits) Patch(exit, Position);
            SaveRegisters();
            HostFP();
            StateMem(0x8B, 0, 12720);
            RR(0x29, 14, 0);
            StateMem(0x8B, 10, 12712, true);
            Mov(9, 0);
            // Sign extension permits a clock rollback on an error path.
            Emit(0x4D, 0x63, 0xC9);
            RR(0x01, 9, 10, 64);
            StateMem(0x89, 10, 12712, true);
            StateMem(0x8B, 10, 44);
            RR(0x85, 10, 10);
            int success = Jcc(9); // JNS
            Mov(0, 10);
            Patch(success, Position);
            Emit(0x48, 0x83, 0xC4, 0x28, 0x41, 0x5F, 0x41, 0x5E,
                0x41, 0x5D, 0x41, 0x5C, 0x5F, 0x5E, 0x5D, 0x5B, 0xC3);
            return link;
        }

        // Block-link resolve. R15D = target PC, R10 = the exit's cell
        // {entry, head}. The same lookup as the dispatcher; a published head
        // with no interior-entry prefix is cached in the cell and entered.
        // Every other case (trace, halt, TLB miss, compile, interior entry)
        // is left to the ordinary dispatcher, which repeats the checks.
        private void EmitChainResolve(int[] labels, int link)
        {
            labels[CPU.ChainResolve] = Position;
            Emit(0x4C, 0x89, 0x54, 0x24, 0x18); // MOV [RSP+18h],R10
            Emit(0xC7, 0x44, 0x24, 0x10); U32(0); // MOV DWORD [RSP+10h],0 (no paging: no TLB entry)
            TestState(12772, uint.MaxValue); Patch(Jcc(5), link);
            TestState(696, uint.MaxValue); Patch(Jcc(5), link);
            Mov(9, 15);
            TestState(412, 0x80000000); int physical = Jcc(4);
            Mov(10, 9); ShiftI(10, 5, 12);
            StateMem(0x8B, 13, 104, true);
            Emit(0x47, 0x8B, 0x54, 0x95, 0x00); // MOV R10D,[R13+R10*4]
            Emit(0x41, 0xF6, 0xC2, 0x01); Patch(Jcc(4), link);
            Emit(0x44, 0x89, 0x54, 0x24, 0x10); // MOV [RSP+10h],R10D (TLB entry)
            GroupI(4, 10, 0xFFFFF000); GroupI(4, 9, 0xFFF); RR(0x09, 10, 9);
            Patch(physical, Position);
            GroupI(7, 9, RAM.RAM_APERTURE); int ram = Jcc(2);
            GroupI(7, 9, 0xF0000000); int notAlias = Jcc(2);
            GroupI(7, 9, 0xF8000000); int alias = Jcc(2);
            Patch(notAlias, Position);
            GroupI(7, 9, RAM.FLASH_BASE); Patch(Jcc(2), link);
            GroupI(5, 9, RAM.FLASH_BASE);
            StateMem(0x8B, 10, 12736, true);
            int selected = Jump();
            Patch(ram, Position); Patch(alias, Position);
            GroupI(4, 9, RAM.RAM_MASK);
            StateMem(0x8B, 10, 56, true);
            Patch(selected, Position);
            Emit(0x47, 0x8B, 0x0C, 0xCA); // MOV R9D,[R10+R9*8] (JitCacheEntry.Head)
            RR(0x85, 9, 9); Patch(Jcc(4), link);
            Emit(0x4D, 0x01, 0xCA); // ADD R10,R9: the head, relative to its cache
            Emit(0x45, 0x39, 0x7A, JitHead.VirtualPCOffset); Patch(Jcc(5), link); // head.virtualPC
            Emit(0x41, 0x83, 0x7A, JitHead.EntryPrefixOffset, 0); Patch(Jcc(5), link); // head.EntryPrefix
            Mov(13, 10, 64);
            Emit(0x4D, 0x8B, 0x52, JitHead.DelegateOffset); // head.x86DelegatePtr
            RR(0x85, 10, 10, 64); Patch(Jcc(4), link);
            Emit(0x4C, 0x8B, 0x4C, 0x24, 0x18); // MOV R9,[RSP+18h]
            Emit(0x4D, 0x89, 0x11); // MOV [R9],R10
            Emit(0x4D, 0x89, 0x69, 0x08); // MOV [R9+8],R13
            Emit(0x44, 0x8B, 0x6C, 0x24, 0x10); // MOV R13D,[RSP+10h]
            Emit(0x45, 0x89, 0x69, 0x10); // MOV [R9+16],R13D
            Emit(0x45, 0x8B, 0xAC, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R13D,[R12+linkGeneration]
            Emit(0x45, 0x89, 0x69, 0x14); // MOV [R9+20],R13D: valid until an entry is withdrawn
            StateMem(0x8B, 13, 48, true);
            Emit(0x41, 0xFF, 0xE2); // JMP R10
        }

        // Refill one fast translation entry on a miss. R9D = linear operand,
        // R10 = continuation. Preserves R9 and every guest register; restores
        // R13 to the RAM base. Fills only from a valid TLB entry with the
        // required permission, for plain RAM (writes: no compiled code and no
        // watched surface on the page) or, for reads, the flash window. Each
        // fill is logged; a full log fills nothing until it is compacted.
        // FastMiss variants: R10 = the instruction's SlowDescriptor. A missing
        // translation is walked first (as this access, read or write), a filled
        // entry restarts the instruction with its flags restored, and anything
        // else enters the checked copy.
        private void EmitFastFill(int[] labels, int service)
        {
            bool write = service is not (CPU.FastFillRead or CPU.FastMissRead);
            bool miss = service is CPU.FastMissRead or CPU.FastMissWrite or CPU.FastMissGroup;
            labels[service] = Position;
            Emit(0x4C, 0x89, 0x54, 0x24, 0x20); // MOV [RSP+20h],R10
            if (miss) StateMem(0x89, 13, CPU.SlowGroupOffset, true); // a memory group's address
            int lookup = Position;
            TestState(412, 0x80000000); int done0 = Jcc(4); // paging only
            Mov(15, 9); ShiftI(15, 5, 12); // R15D = linear page
            StateMem(0x8B, 10, 104, true);
            Emit(0x47, 0x8B, 0x14, 0xBA); // MOV R10D,[R10+R15*4]
            Emit(0x41, 0xF6, 0xC2, write ? (byte)4 : (byte)1); int done1 = Jcc(4);
            GroupI(4, 10, 0xFFFFF000);
            GroupI(7, 10, RAM.RAM_APERTURE); int ram = Jcc(2);
            Emit(0x45, 0x8D, 0xAA); U32(0x10000000); // LEA R13D,[R10+10000000h]
            GroupI(7, 13, RAM.RAM_APERTURE); int mirror = Jcc(2);
            List<int> done = [done0];
            int walk = -1;
            if (miss && service != CPU.FastMissGroup) walk = done1; else done.Add(done1);
            int rom = -1;
            if (!write)
            {
                GroupI(7, 10, RAM.FLASH_BASE); done.Add(Jcc(2));
                TestState(12836, uint.MaxValue); done.Add(Jcc(4));
                GroupI(5, 10, RAM.FLASH_BASE);
                StateMem(0x8B, 13, 80, true);
                rom = Jump();
            }
            done.Add(Jump());
            Patch(ram, Position); Patch(mirror, Position);
            GroupI(4, 10, RAM.RAM_MASK);
            {
                // Writes: no compiled code, watched surface, pending GPU
                // result, GPU source or write watch on the page. Reads: no pending
                // GPU result or read watch.
                Emit(0x4C, 0x89, 0x7C, 0x24, 0x18); // MOV [RSP+18h],R15 (linear page)
                Mov(15, 10); ShiftI(15, 5, 12);
                Emit(0x4C, 0x89, 0x7C, 0x24, 0x10); // MOV [RSP+10h],R15 (physical page)
                StateMem(0x8B, 13, 112, true);
                Emit(0x43, 0xF6, 0x44, 0x3D, 0x00, write ? (byte)0x5B : (byte)0x28); // TEST BYTE [R13+R15],flags
                done.Add(Jcc(5));
                Emit(0x4C, 0x8B, 0x7C, 0x24, 0x18); // MOV R15,[RSP+18h]
            }
            StateMem(0x8B, 13, 48, true);
            if (rom >= 0) Patch(rom, Position);
            RR(0x01, 10, 13, 64); // R13 = host frame
            Mov(10, 9); GroupI(4, 10, 0xFFFFF000);
            RR(0x29, 10, 13, 64); // R13 = host frame - linear page
            StateMem(0x8B, 10, 14800);
            GroupI(7, 10, CPU.FastLogCapacity); done.Add(Jcc(3));
            Emit(0x47, 0x89, 0xBC, 0x94); U32(CPU.FastLogOffset); // MOV [R12+R10*4+log],R15D
            Emit(0x41, 0xFF, 0xC2); // INC R10D
            StateMem(0x89, 10, 14800);
            Emit(0x4F, 0x89, 0xAC, 0xFC); U32((uint)(write ? CPU.FastWriteOffset : CPU.FastReadOffset)); // MOV [R12+R15*8+table],R13
            int filled = -1;
            if (write)
            {
                // A surface watch may be armed concurrently: fence, then
                // recheck the page flags and withdraw the entry if needed.
                Emit(0xF0, 0x83, 0x0C, 0x24, 0x00); // LOCK OR DWORD [RSP],0
                Emit(0x4C, 0x8B, 0x7C, 0x24, 0x10);
                StateMem(0x8B, 13, 112, true);
                Emit(0x43, 0xF6, 0x44, 0x3D, 0x00, 0x5B);
                filled = Jcc(4);
                Emit(0x4C, 0x8B, 0x7C, 0x24, 0x18);
                Emit(0x4B, 0xC7, 0x84, 0xFC); U32(CPU.FastWriteOffset); U32(0); // MOV QWORD [R12+R15*8+table],0
            }
            else if (miss) filled = Jump();
            if (!miss)
            {
                if (filled >= 0) done.Add(filled);
                foreach (int branch in done) Patch(branch, Position);
                StateMem(0x8B, 13, 48, true);
                Emit(0xFF, 0x64, 0x24, 0x20); // JMP [RSP+20h]
                return;
            }
            foreach (int branch in done) Patch(branch, Position);
            int slow = Position;
            StateMem(0x8B, 13, 48, true);
            Emit(0x4C, 0x8B, 0x54, 0x24, 0x20); // MOV R10,[RSP+20h]
            Emit(0x41, 0xFF, 0x22); // JMP [R10+Slow]
            Patch(filled, Position);
            StateMem(0x8B, 13, CPU.SlowGroupOffset, true);
            StateI(CPU.CallIdleOffset, 0); // this iteration was not all plain fast accesses: no call-poll skip
            Emit(0x4C, 0x8B, 0x54, 0x24, 0x20); // MOV R10,[RSP+20h]
            Emit(0x4D, 0x63, 0x4A, 0x08); // MOVSXD R9,DWORD [R10+Start]
            Emit(0x4F, 0x8D, 0x54, 0x0A, 0x0C); // LEA R10,[R10+R9+12]
            RestoreFlags();
            Emit(0x41, 0xFF, 0xE2); // JMP R10
            if (walk < 0) return;
            Patch(walk, Position);
            StateMem(0x89, 9, 72); StateI(124, write ? 1u : 0u);
            EmitNativePageWalk();
            Patch(Jcc(4), slow); // the checked copy delivers the fault
            StateMem(0x8B, 9, 72);
            Jump(lookup);
        }

        // R10 = SlowDescriptor of an instruction whose checked copy does not
        // exist yet. The compiler emits it and the same frame enters it: no
        // guest state has changed, and resident guest FP is put back.
        private void EmitSlowEntry(int[] labels, nint emitSlow, int link, List<int> exits)
        {
            labels[CPU.SlowEmit] = Position;
            StateMem(0x89, 10, CPU.SlowDescriptorOffset, true);
            SaveRegisters();
            StateMem(0x8B, 10, 14792); StateMem(0x89, 10, CPU.SlowFPOffset);
            HostFP();
            NativeCall(emitSlow);
            StateMem(0x89, 0, 12728, true);
            LoadRegisters();
            TestState(44, 0x80000000); exits.Add(Jcc(5));
            StateMem(0x8B, 10, 12728, true);
            RR(0x85, 10, 10, 64); int reset = Jcc(4);
            TestState(CPU.SlowFPOffset, 1); int integer = Jcc(4);
            LoadGuestFP();
            StateMem(0x8B, 10, CPU.SlowFPOffset); StateMem(0x89, 10, 14792);
            StateMem(0x8B, 10, 12728, true);
            Patch(integer, Position);
            Emit(0x41, 0xFF, 0xE2); // JMP R10
            // The code arena was reset: retire the prefix, dispatch this PC.
            Patch(reset, Position);
            StateMem(0x8B, 10, CPU.SlowDescriptorOffset, true);
            Emit(0x45, 0x8B, 0x7A, 0x10); // MOV R15D,[R10+PC]
            Emit(0x45, 0x8B, 0x4A, 0x14); // MOV R9D,[R10+Retired]
            RR(0x29, 9, 14);
            Jump(link);
        }

        // Calls only pre-emitted native x64 cold sections. These sections
        // never execute on a normal compiled block edge or a RAM/TLB hit.
        // They use general registers only, so guest FP remains resident.
        private void CallCold(nint address, int reason, List<int> exits)
        {
            SaveRegisters();
            StateI(12820, (uint)reason);
            Mov(1, 12, 64); // RCX = pinned guest register state
            NativeCall(address);
            StateMem(0x89, 0, 44);
            LoadRegisters();
            TestState(44, 0x80000000); exits.Add(Jcc(5));
            StateI(12820, 0);
            TestState(12816, uint.MaxValue); exits.Add(Jcc(5));
        }
    }
}
