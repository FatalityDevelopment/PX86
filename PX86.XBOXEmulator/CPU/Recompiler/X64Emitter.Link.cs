namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // Direct block links. A static exit to a target outside this block's
        // graph jumps through a 24-byte cell {entry, head, TLB entry,
        // generation} kept in the block's cold data. The cell is valid while
        // its generation equals the link generation, which advances as soon
        // as any published entry is withdrawn or replaced (unpublished,
        // recompiled, its head reused for another linear PC), and (with
        // paging, for a target off the block head's page) while the target
        // page's TLB entry is unchanged. Otherwise ChainResolve repeats the
        // dispatcher lookup and refills the cell. A target on the head's page
        // is covered by the translation validated when this block was entered.
        internal uint HeadPC;
        private uint currentPC, currentNext;
        private readonly List<uint> linkCells = new(256);
        private readonly List<(int At, int Cell, int Offset)> cellReferences = new(1024);
        // Revalidate >= 0: a generation miss at the link starting there; the
        // cell's own target is checked before a full resolve.
        private readonly List<(int Branch, uint PC, int Cell, int Revalidate)> coldLinks = new(256);
        // Call sites whose continuation is a section of this block.
        internal nint HeadSlot, BlockEntry;
        private readonly List<(uint ReturnPC, int Section)> returnSites = new(128);
        private readonly List<(int At, int Site)> returnReferences = new(128);

        // CALL: push the continuation descriptor (or NullReturn). Host flags
        // must already be saved or dead.
        private void PushReturn(uint next)
        {
            Mov(10, 8); GroupI(4, 10, CPU.ReturnMask); // the return address' stack slot
            int section = tailBlock || HeadSlot == 0 ? -1 : CFGTarget(next);
            if (section >= 0)
            {
                Emit(0x4C, 0x8D, 0x0D); returnReferences.Add((Position, returnSites.Count)); U32(0); // LEA R9,[RIP+descriptor]
                returnSites.Add((next, section));
            }
            else { Emit(0x4D, 0x8D, 0x8C, 0x24); U32(CPU.NullReturnOffset); } // LEA R9,[R12+NullReturn]
            Emit(0x4F, 0x89, 0x8C, 0x54); U32(CPU.ReturnStackOffset); // MOV [R12+R10*2+stack],R9
        }

        // RET (R15D = popped target, flags saved, quota charged): enter the
        // caller's continuation directly when the predicted descriptor
        // matches the target and its block is still published.
        private void PredictedReturn(int popped)
        {
            Patch(Jcc(0xE), service![CPU.BudgetEnd]); // quota: end the slice at this RET
            if (popped <= 128) Emit(0x45, 0x8D, 0x50, unchecked((byte)-popped)); // LEA R10D,[R8-popped]
            else { Emit(0x45, 0x8D, 0x90); U32(unchecked((uint)-popped)); }
            GroupI(4, 10, CPU.ReturnMask);
            Emit(0x4F, 0x8B, 0x8C, 0x54); U32(CPU.ReturnStackOffset); // MOV R9,[R12+R10*2+stack]
            Emit(0x45, 0x3B, 0x39); int wrongTarget = Jcc(5); // CMP R15D,[R9]
            // Descriptor generation current: no published entry was withdrawn
            // since the caller block was last seen published.
            Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
            Emit(0x45, 0x3B, 0x51, 0x04); int stale = Jcc(5); // CMP R10D,[R9+4]
            int enter = Position;
            Emit(0x41, 0xFF, 0x61, 0x08); // JMP [R9+8]
            // Stale generation: the full check, then remember the generation.
            Patch(stale, Position);
            Emit(0x4D, 0x8B, 0x51, 0x10); // MOV R10,[R9+16] (head)
            Emit(0x4D, 0x8B, 0x52, JitHead.DelegateOffset); // MOV R10,[R10+x86DelegatePtr]
            Emit(0x4D, 0x3B, 0x51, 0x18); int unpublished = Jcc(5); // CMP R10,[R9+24] (entry)
            Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
            Emit(0x45, 0x89, 0x51, 0x04); // MOV [R9+4],R10D
            Jump(enter);
            Patch(wrongTarget, Position); Patch(unpublished, Position);
            TargetLookup();
        }

        // Interior entry of a shared section: what the dispatcher does for a
        // nonzero EntryPrefix, as a published entry of its own.
        internal void EmitPrefixStub(int prefix, int target)
        {
            GroupI(0, 14, (uint)prefix); // ADD R14D,prefix
            RestoreFlags();
            Jump(target);
        }

        // Dynamic target in R15D (flags packed, quota charged and checked):
        // enter it through the dispatcher's target cache, else dispatch.
        private void TargetLookup() => TargetLookup(null);
        private void TargetLookup(List<int>? misses)
        {
            void Miss()
            {
                int branch = Jcc(5);
                if (misses != null) misses.Add(branch); else Patch(branch, dispatcher);
            }
            Emit(0x45, 0x69, 0xD7); U32(CPU.TargetHash); // IMUL R10D,R15D,hash
            Emit(0x41, 0xC1, 0xEA, 20); Emit(0x41, 0xC1, 0xE2, 5); // SHR R10D,20; SHL R10D,5
            Emit(0x4F, 0x8D, 0x8C, 0x14); U32(CPU.TargetCacheOffset); // LEA R9,[R12+R10+cache]
            Emit(0x45, 0x3B, 0x39); Miss(); // CMP R15D,[R9]
            Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
            Emit(0x45, 0x3B, 0x51, 0x18); int stale = Jcc(5); // CMP R10D,[R9+24]: filled since the last withdrawal
            int checkTLB = Position;
            Mov(10, 15); ShiftI(10, 5, 12);
            Emit(0x47, 0x8B, 0x94, 0x94); U32(CPU.TLBOffset); // MOV R10D,[R12+R10*4+TLB]
            Emit(0x45, 0x3B, 0x51, 0x04); Miss(); // CMP R10D,[R9+4]
            Emit(0x41, 0xFF, 0x61, 0x08); // JMP [R9+8]
            // Stale generation: the entry's own check, then remember the generation.
            Patch(stale, Position);
            Emit(0x4D, 0x8B, 0x51, 0x10); // MOV R10,[R9+16] (head)
            Emit(0x4D, 0x8B, 0x52, JitHead.DelegateOffset); // MOV R10,[R10+x86DelegatePtr]
            Emit(0x4D, 0x3B, 0x51, 0x08); Miss(); // CMP R10,[R9+8] (entry)
            Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
            Emit(0x45, 0x89, 0x51, 0x18); // MOV [R9+24],R10D
            Jump(checkTLB);
        }

        private bool SamePage(uint target) => !cpu!.Paging ||
            (target >> 12) == (HeadPC >> 12) && (currentPC >> 12) == (HeadPC >> 12);

        private void CellReference(int cell, int offset)
        {
            cellReferences.Add((Position, cell, offset)); U32(0);
        }

        private void LinkedJump(uint target)
        {
            int cell = linkCells.Count;
            linkCells.Add(target);
            int start = Position;
            Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
            Emit(0x44, 0x3B, 0x15); CellReference(cell, 20); // CMP R10D,[RIP+cell.generation]
            coldLinks.Add((Jcc(5), target, cell, start));
            if (!SamePage(target))
            {
                Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)(CPU.TLBOffset + (target >> 12) * 4)); // MOV R10D,[R12+TLB+page*4]
                Emit(0x44, 0x3B, 0x15); CellReference(cell, 16); // CMP R10D,[RIP+cell.tlb]
                coldLinks.Add((Jcc(5), target, cell, -1));
            }
            Emit(0xFF, 0x25); CellReference(cell, 0); // JMP [RIP+cell.entry]
        }

        private void EmitColdLink((int Branch, uint PC, int Cell, int Revalidate) link)
        {
            Patch(link.Branch, Position);
            if (link.Revalidate >= 0)
            {
                // Another entry was withdrawn since this cell was filled: if its
                // own target is still the published entry, only the generation
                // is stale. Refresh it and take the link (TLB check included).
                Emit(0x4C, 0x8B, 0x0D); CellReference(link.Cell, 0); // MOV R9,[RIP+cell.entry]
                Emit(0x4C, 0x8B, 0x15); CellReference(link.Cell, 8); // MOV R10,[RIP+cell.head]
                Emit(0x4D, 0x3B, 0x4A, JitHead.DelegateOffset); int stale = Jcc(5); // CMP R9,[R10+x86DelegatePtr]
                Emit(0x45, 0x8B, 0x94, 0x24); U32((uint)CPU.LinkGenerationOffset); // MOV R10D,[R12+linkGeneration]
                Emit(0x44, 0x89, 0x15); CellReference(link.Cell, 20); // MOV [RIP+cell.generation],R10D
                Jump(link.Revalidate);
                Patch(stale, Position);
            }
            MovI(15, link.PC);
            Emit(0x4C, 0x8D, 0x15); CellReference(link.Cell, 0); // LEA R10,[RIP+cell]
            Jump(service![CPU.ChainResolve]);
        }

        // The code no longer moves: the continuations become addresses.
        internal void FinishReturnSites()
        {
            int at = Length - linkCells.Count * 24 - returnSites.Count * 32 + 8;
            for (int i = 0; i < returnSites.Count; i++, at += 32)
            {
                int target = origin + at + 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Code.AsSpan(at, 4));
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(Code.AsSpan(at, 8), JITx86_x86ia32.NativeAddress(target));
            }
        }

        // Data after every hot and cold section of the block.
        private void EmitLinkCells()
        {
            if (linkCells.Count == 0 && returnSites.Count == 0) return;
            while ((Position & 7) != 0) Emit(0xCC);
            for (int i = 0; i < returnSites.Count; i++)
            {
                int descriptor = Position;
                foreach (var (at, site) in returnReferences)
                    if (site == i) Patch(at, descriptor, relax: false);
                U32(returnSites[i].ReturnPC); U32(uint.MaxValue); // generation: checked on first use
                int continuation = Position; U32(0); U32(0);
                Patch(continuation, CFGSectionAddress(returnSites[i].Section), relax: false);
                for (int b = 0; b < 8; b++) Emit((byte)((ulong)HeadSlot >> (b * 8)));
                for (int b = 0; b < 8; b++) Emit((byte)((ulong)BlockEntry >> (b * 8)));
            }
            int first = Position;
            ulong nullHead = (ulong)(nint)cpu!.runState + CPU.NullHeadOffset;
            for (int i = 0; i < linkCells.Count; i++)
            {
                Emit(1, 0, 0, 0, 0, 0, 0, 0);
                for (int b = 0; b < 8; b++) Emit((byte)(nullHead >> (b * 8)));
                Emit(0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF); // TLB entry, generation (never current: unresolved)
            }
            foreach (var (at, cell, offset) in cellReferences)
                Patch(at, first + cell * 24 + offset, relax: false);
        }
    }
}
