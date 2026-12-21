using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // Adjacent D-form integer loads (or stores) off one unchanged base
        // register share one translation: the base is aligned and the whole
        // displacement span lies in one 4 KiB page, so a single exact tag
        // compare covers every access and each op is its data move alone.
        // Anything else (misaligned base, page-crossing span, device, code or
        // unmapped page) runs the unchanged per-op code, emitted after the
        // shared path, from the same machine state.
        internal const int MaxMemoryGroup = 32;
        // Largest byte span (lowest 4-aligned offset to the end of the last
        // access) of one group.
        private const int MaxGroupSpan = 256;
        private readonly int[] groupOffsets = new int[MaxMemoryGroup + 1];

        // Access width in bytes of a groupable op (0: not groupable). PSQ_L
        // joins when its GQR loads floats at compile time (checked again at
        // run time by the group header).
        private int GroupAccess(in Assembly.ICacheEntry op, out bool store)
        {
            store = false;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_PSQ_L:
                    if (((GqrValues[op.GQR] >> 16) & 7) != 0) return 0;
                    return op.W != 0 ? 4 : 8;
                case Assembly.OpIndexes.ASM_PSQ_ST:
                    if ((GqrValues[op.GQR] & 7) != 0) return 0;
                    store = true;
                    return op.W != 0 ? 4 : 8;
                case Assembly.OpIndexes.ASM_LWZ: return 4;
                case Assembly.OpIndexes.ASM_LHZ:
                case Assembly.OpIndexes.ASM_LHA: return 2;
                case Assembly.OpIndexes.ASM_LBZ: return 1;
                case Assembly.OpIndexes.ASM_LFS: return 4;
                case Assembly.OpIndexes.ASM_LFD: return 8;
                case Assembly.OpIndexes.ASM_STFS: store = true; return 4;
                case Assembly.OpIndexes.ASM_STW: store = true; return 4;
                case Assembly.OpIndexes.ASM_STH: store = true; return 2;
                case Assembly.OpIndexes.ASM_STB: store = true; return 1;
                default: return 0;
            }
        }

        // D-form displacement; PSQ_L carries a 12-bit one.
        private static int GroupDisplacement(in Assembly.ICacheEntry op) =>
            IsPairedAccess(in op) ? (short)(op.Immediate << 4) >> 4 : op.Displacement;
        private static bool IsPairedAccess(in Assembly.ICacheEntry op) =>
            op.Index is Assembly.OpIndexes.ASM_PSQ_L or Assembly.OpIndexes.ASM_PSQ_ST;

        // HID2.PSE and LSQE, as the immediate PSQ forms require them.
        private const uint PsqImmediateHid2 = 0xA0000000u;
        private bool PsqGuardProven =>
            ((psqProven | (pairedSectionEnabled ? 0x20000000u : 0)) & PsqImmediateHid2) == PsqImmediateHid2;

        // Ops [first, first+n) form a group (n >= 2), or 0.
        internal int MemoryGroupLength(Assembly.ICacheEntry[] ops, int first, int last)
        {
            ref readonly Assembly.ICacheEntry head = ref ops[first];
            int size = GroupAccess(in head, out bool store);
            int ra = head.Ra;
            if (size == 0 || ra == 0 || (constantGprs & (1u << ra)) != 0) return 0;
            if (!store && head.Rd == ra && !IsFloatingAccess(in head)) return 0;
            // FP ops after the first need their section guards already proven
            // (the first op's guards run ahead of the shared path).
            bool fpProven = fpSectionEnabled || IsFloatingAccess(in head);
            bool pseProven = pseSectionChecked || head.Index == Assembly.OpIndexes.ASM_LFS;
            bool psqGuarded = PsqGuardProven || IsPairedAccess(in head);
            int headDisplacement = GroupDisplacement(in head);
            int floor = headDisplacement & ~3;
            int end = headDisplacement + size;
            int n = 1;
            while (first + n <= last && n < MaxMemoryGroup)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[first + n];
                int width = GroupAccess(in op, out bool isStore);
                if (width == 0 || isStore != store || op.Ra != ra) break;
                if (IsFloatingAccess(in op) && !fpProven) break;
                if (op.Index == Assembly.OpIndexes.ASM_LFS && !pseProven) break;
                if (IsPairedAccess(in op) && !psqGuarded) break;
                // A wide span crosses a page for many base values, and then
                // every op of the group takes the shared slow handlers. Far
                // accesses keep their own page check instead.
                int displacement = GroupDisplacement(in op);
                int nextFloor = System.Math.Min(floor, displacement & ~3);
                int nextEnd = System.Math.Max(end, displacement + width);
                if (nextEnd - nextFloor > MaxGroupSpan) break;
                floor = nextFloor;
                end = nextEnd;
                n++;
                if (!store && op.Rd == ra && !IsFloatingAccess(in op)) break; // later ops see the new base
            }
            if (n < 2) return 0;
            // Every access must be naturally aligned relative to the 4-aligned
            // group base, and the span must fit in a page. A group of byte
            // accesses only is not formed: a byte pointer base is often not
            // 4-aligned (then the whole group takes the slow handlers), while
            // single byte accesses have no alignment test at all.
            int span = 0;
            bool wider = false;
            for (int k = 0; k < n; k++)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[first + k];
                int width = GroupAccess(in op, out _);
                if (width > 1) wider = true;
                int offset = GroupDisplacement(in op) - floor;
                if ((offset & (System.Math.Min(width, 4) - 1)) != 0) return 0; // doubles: word aligned
                span = System.Math.Max(span, offset + width);
            }
            return wider && span <= MaxGroupSpan ? n : 0;
        }

        private static bool IsFloatingAccess(in Assembly.ICacheEntry op) =>
            op.Index is Assembly.OpIndexes.ASM_LFS or Assembly.OpIndexes.ASM_LFD or Assembly.OpIndexes.ASM_STFS or
                Assembly.OpIndexes.ASM_PSQ_L or Assembly.OpIndexes.ASM_PSQ_ST;

        // groupOffsets[k] = native start of op k's shared-path move; [n] = end.
        internal ReadOnlySpan<int> GroupOffsets(int n) => groupOffsets.AsSpan(0, n + 1);

        internal void EmitMemoryGroup(Assembly.ICacheEntry[] ops, uint[] pcs, int first, int n, int retiredBefore)
        {
            bool store = false;
            int floor = int.MaxValue, span = 0;
            for (int k = 0; k < n; k++) floor = System.Math.Min(floor, GroupDisplacement(in ops[first + k]) & ~3);
            for (int k = 0; k < n; k++)
            {
                int width = GroupAccess(in ops[first + k], out store);
                span = System.Math.Max(span, GroupDisplacement(in ops[first + k]) - floor + width);
            }
            span = (span + 3) & ~3;
            int ra = ops[first].Ra;
            groupOffsets[0] = length;
            // The first op's FP guards, exactly as its own code emits them
            // (they then stand proven for the rest of the section).
            if (IsFloatingAccess(in ops[first]))
            {
                EmitFpUnitEnabled(pcs[first], retiredBefore);
                if (ops[first].Index == Assembly.OpIndexes.ASM_LFS) EmitPseGuard(pcs[first], retiredBefore);
                if (IsPairedAccess(in ops[first])) EmitPsqGuard(PsqImmediateHid2, pcs[first], retiredBefore);
            }
            // Each GQR of the group's PSQ_L (PSQ_ST) must still load (store) floats.
            uint gqrsTested = 0;
            var gqrFails = new List<int>();
            for (int k = 0; k < n; k++)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[first + k];
                if (!IsPairedAccess(in op) || (gqrsTested & (1u << op.GQR)) != 0) continue;
                gqrsTested |= 1u << op.GQR;
                Bytes(0xf7, 0x81); Dword((160 + 912 + op.GQR) * 4); Dword(store ? 7 : 0x70000); // test [GQR],type
                gqrFails.Add(Near(0x85));
            }
            // EDX = base + floor.
            if (IsCached(ra))
            {
                if (floor == 0) Bytes(0x89, 0xea);                          // mov edx,ebp
                else if (floor is >= -128 and <= 127) Bytes(0x8d, 0x55, (byte)floor); // lea edx,[rbp+floor]
                else { Bytes(0x8d, 0x95); Dword(floor); }
            }
            else
            {
                Bytes(0x8b, 0x51, (byte)(ra * 4));                      // mov edx,[GPR RA]
                EmitAddEdx(floor);
            }
            // R8D = (EDX & 3) << 30 | (EDX & 0xFFF) >> 2: misaligned or a span
            // past the page end compares above the limit.
            if (System.Runtime.Intrinsics.X86.Bmi2.IsSupported)
                Bytes(0xc4, 0x63, 0x7b, 0xf0, 0xc2, 2);                  // rorx r8d,edx,2
            else { Bytes(0x41, 0x89, 0xd0); Bytes(0x41, 0xc1, 0xc8, 2); } // mov r8d,edx; ror r8d,2
            Bytes(0x41, 0x81, 0xe0); Dword(unchecked((int)0xC00003FF));  // and r8d
            int limit = (0x1000 - span) >> 2;
            if (limit <= 127) Bytes(0x41, 0x83, 0xf8, (byte)limit);
            else { Bytes(0x41, 0x81, 0xf8); Dword(limit); }               // cmp r8d,limit
            int outside = Near(0x87);                                     // ja
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            PageIndexR9();
            // Loads address [host bias + EA]; stores need the backing offset
            // (EDX) for the GX page stamp.
            Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04); // mov r10,[map+r9+mem/bias]
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);                         // cmp [map+r9+flags],r15d
            int tagMiss = Near(0x85);
            if (store) Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);            // sub edx,[map+r9+vBase]
            Span<int> laneMisses = stackalloc int[n];
            laneMisses.Clear();
            for (int k = 0; k < n; k++)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[first + k];
                groupOffsets[k] = k == 0 ? groupOffsets[0] : length;
                // Two adjacent float PSQ loads share the exponent check.
                // A special lane joins the existing cold path at this pair,
                // after any earlier loads have already committed.
                if (op.Index == Assembly.OpIndexes.ASM_PSQ_L && k + 1 < n &&
                    ops[first + k + 1].Index == op.Index && ops[first + k + 1].W == op.W &&
                    GroupDisplacement(in ops[first + k + 1]) == GroupDisplacement(in op) + (op.W == 0 ? 8 : 4) &&
                    System.Runtime.Intrinsics.X86.Avx.IsSupported)
                {
                    if (op.W == 0) Bytes(0x41, 0x0f, 0x10);          // movups xmm0,[RAM]
                    else Bytes(0xf3, 0x41, 0x0f, 0x7e);              // movq xmm0,[RAM]
                    GroupRamOperand(GroupDisplacement(in op) - floor);
                    if (fpRunActive)
                    {
                        EmitRunLaneCheck(gqrFails, paired: true);
                        laneMisses[k] = gqrFails[^1];
                        gqrFails.RemoveAt(gqrFails.Count - 1);
                    }
                    Bytes(0x0f, 0x5a, 0xc8);                         // cvtps2pd xmm1,xmm0
                    if (op.W != 0)
                    {
                        Bytes(0x66, 0x0f, 0x28, 0xc1);               // movapd xmm0,xmm1
                        Bytes(0x66, 0x0f, 0x14, 0x0d); RipConstant(QuantScaleConstant(0));
                    }
                    Bytes(0x66, 0x0f, 0x11, 0x89); Dword(128 + op.Rd * 16);
                    groupOffsets[++k] = length;
                    if (op.W == 0)
                    {
                        Bytes(0x0f, 0x12, 0xc0);                     // movhlps xmm0,xmm0
                        Bytes(0x0f, 0x5a, 0xc0);                     // cvtps2pd xmm0,xmm0
                    }
                    else
                    {
                        Bytes(0x66, 0x0f, 0x15, 0x05); RipConstant(QuantScaleConstant(0));
                    }
                    Bytes(0x66, 0x0f, 0x11, 0x81); Dword(128 + ops[first + k].Rd * 16);
                    continue;
                }
                // Repeated STFS from one FPR leave the same converted
                // word in EAX on both the normal and underflow paths.
                // The group header also preserves an adjacent rounded
                // single in XMM3. Misses still convert each store in order.
                if (op.Index == Assembly.OpIndexes.ASM_STFS &&
                    (k == 0 ? singleStoreFpr == op.Rd && singleStorePc == pcs[first] :
                     ops[first + k - 1].Index == op.Index && ops[first + k - 1].Rd == op.Rd))
                {
                    if (k == 0) Bytes(0x66, 0x0f, 0x7e, 0xd8); // movd eax,xmm3
                    Bytes(0x41, 0x89); GroupRamOperand(op.Displacement - floor);
                    continue;
                }
                EmitGroupMemberAccess(in op, GroupDisplacement(in op) - floor, ra, floor, store,
                    pcs[first + k], retiredBefore + k);
            }
            if (store) EmitGxStamp(); // EDX: the group's backing offset (one page)
            int done = length;
            groupOffsets[n] = length;
            // Misaligned base, page-crossing span, device, code, protected or
            // unmapped page: every op of the group through its own shared
            // slow handler, in order (exact PC and retirement per op), out of
            // line. The handlers complete each access architecturally.
            ref readonly Assembly.ICacheEntry last = ref ops[first + n - 1];
            int lastLoad = !store && !IsFloatingAccess(in last) ? last.Rd : -1;
            var groupOps = groupFallback;
            groupOps.Clear();
            for (int k = 0; k < n; k++)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[first + k];
                bool fp = IsFloatingAccess(in op);
                if (IsPairedAccess(in op))
                {
                    // The quantized handler: metadata names the GQR and W;
                    // a store reads its FPR itself.
                    groupOps.Add((GroupDisplacement(in op), op.Rd, false,
                        SlowMetadata(pcs[first + k], retiredBefore + k, op.GQR | (op.W != 0 ? 8 : 0), op.Rd, store, false, ra),
                        store ? HandlerQuantizedStore : HandlerQuantizedLoad, laneMisses[k]));
                    continue;
                }
                int bits = op.Index switch
                {
                    Assembly.OpIndexes.ASM_LBZ or Assembly.OpIndexes.ASM_STB => 8,
                    Assembly.OpIndexes.ASM_LHZ => 17,
                    Assembly.OpIndexes.ASM_LHA or Assembly.OpIndexes.ASM_STH => 16,
                    Assembly.OpIndexes.ASM_LFD => 64,
                    _ => 32,
                };
                groupOps.Add((op.Displacement, op.Rd, op.Index == Assembly.OpIndexes.ASM_STFS,
                    SlowMetadata(pcs[first + k], retiredBefore + k, bits, op.Rd, store, false, ra),
                    fp ? HandlerFloatingMemory : HandlerIntegerMemory, 0));
            }
            var captured = groupOps.ToArray();
            gqrFails.Add(outside);
            gqrFails.Add(tagMiss);
            DeferStub(gqrFails, () =>
            {
                foreach (var (displacement, rd, single, metadata, handler, laneMiss) in captured)
                {
                    if (laneMiss != 0) Patch(laneMiss, length);
                    if (single) EmitStoreSingleBits(rd);                 // EAX: the converted single
                    Bytes(0x8b, 0x51, (byte)(ra * 4));                   // mov edx,[GPR RA]
                    EmitAddEdx(displacement);
                    int continuation = length + 12;                      // lea r11 (7) + jmp (5)
                    EmitSlowStub(metadata, continuation, handler);
                }
                if (lastLoad >= 0) Bytes(0x8b, 0x41, (byte)(lastLoad * 4)); // EAX = the last loaded GPR
                int back = LongJump(); Patch(back, done);
            });
            // Compile-time facts after the group, as its per-op code leaves them.
            for (int k = 0; k < n; k++)
                if (!store && !IsFloatingAccess(in ops[first + k])) constantGprs &= ~(1u << ops[first + k].Rd);
            eaxSource = -1;
            eaxResult = lastLoad;
            cr0ResultInEax = false;
            comparisonCrInEdx = false;
        }

        private readonly List<(int Displacement, int Rd, bool Single, ulong Metadata, int Handler, int LaneMiss)> groupFallback = new(MaxMemoryGroup);

        // One member's data move, the translation in R10 (and, adjacent
        // groups, EDX): [r10+rdx+offset], or [r10+offset] in a slot group.
        private void EmitGroupMemberAccess(in Assembly.ICacheEntry op, int offset, int ra, int floor, bool store,
            uint pc, int retiredBefore)
        {
            int width = GroupAccess(in op, out _);
            // Main RAM holds big-endian words as host words: a byte or
            // halfword inside the 4-aligned base sits at offset ^3 / ^2.
            if (width == 1) offset ^= 3;
            else if (width == 2) offset ^= 2;
            if (op.Index == Assembly.OpIndexes.ASM_PSQ_L)
                EmitGroupLoadPaired(op.Rd, offset, width == 4, ra, floor,
                    SlowMetadata(pc, retiredBefore, op.GQR | (width == 4 ? 8 : 0), op.Rd, false, false, ra),
                    GroupDisplacement(in op));
            else if (op.Index == Assembly.OpIndexes.ASM_PSQ_ST)
            {
                if (width == 8)
                {
                    EmitPairedSingleBits(128 + op.Rd * 16, pc);              // XMM2 = ps1:ps0 bits
                    Bytes(0x66, 0x41, 0x0f, 0xd6);                            // movq [r10(+rdx)+d],xmm2
                    if (slotMode)
                    {
                        if (offset is >= -128 and <= 127) Bytes(0x52, (byte)offset);
                        else { Byte(0x92); Dword(offset); }
                    }
                    else if (offset is >= -128 and <= 127) Bytes(0x54, 0x12, (byte)offset);
                    else { Bytes(0x94, 0x12); Dword(offset); }
                }
                else
                {
                    EmitGroupSingleBits(128 + op.Rd * 16);
                    Bytes(0x41, 0x89); GroupRamOperand(offset);              // mov [r10+rdx+d],eax
                }
            }
            else if (op.Index == Assembly.OpIndexes.ASM_LFS) EmitGroupLoadSingle(op.Rd, offset, ra, floor);
            else if (op.Index == Assembly.OpIndexes.ASM_LFD)
            {
                Bytes(0x49, 0x8b); GroupRamOperand(offset);                   // mov rax,[r10+rdx+d]
                Bytes(0x48, 0xc1, 0xc0, 32);                                   // rol rax,32
                Bytes(0x48, 0x89, 0x81); Dword(128 + op.Rd * 16);
            }
            else if (op.Index == Assembly.OpIndexes.ASM_STFS) EmitGroupStoreSingle(op.Rd, offset, ra, floor);
            else if (!store)
            {
                if (width == 1) Bytes(0x41, 0x0f, 0xb6);
                else if (width == 2)
                    Bytes(0x41, 0x0f, op.Index == Assembly.OpIndexes.ASM_LHA ? (byte)0xbf : (byte)0xb7);
                else Bytes(0x41, 0x8b);
                GroupRamOperand(offset);
                Bytes(0x89, 0x41, (byte)(op.Rd * 4));                    // mov [GPR RD],eax
            }
            else
            {
                if (IsCached(op.Rd)) Bytes(0x89, 0xe8);                 // mov eax,ebp
                else Bytes(0x8b, 0x41, (byte)(op.Rd * 4));               // mov eax,[GPR RS]
                if (width == 1) Bytes(0x41, 0x88);
                else if (width == 2) Bytes(0x66, 0x41, 0x89);
                else Bytes(0x41, 0x89);
                GroupRamOperand(offset);
            }
        }

        // ---- Slot groups ----
        // Same-base D-form accesses separated only by register-only
        // instructions (no other memory access, branch, exception return or
        // MMU/HID2 write). The first member validates the whole span once
        // (alignment, one page, exact map tag; the write map when any member
        // stores) and leaves the host address of base + floor in
        // RuntimeState.GroupSlot, or 0 when it failed; every member then
        // loads the slot, tests it and accesses [slot + offset], else takes
        // its own shared slow handler. Between members no host code can run
        // that changes a mapping, issues GX work or reads page stamps, so a
        // group with stores stamps its page once, in the header.
        private bool slotMode;
        internal static readonly unsafe int GroupSlotOffset = StateOffset(p => (nint)(&((Gekko.RuntimeState*)p)->GroupSlot));

        // Instructions that touch only registers and run no host callback.
        private static bool IsRegisterOnly(in Assembly.ICacheEntry op)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_MTSPR:
                    return X86ControlFlowRules.IsNativeSprWrite(op.SPR) && op.SPR is not (>= 912 and <= 921);
                case Assembly.OpIndexes.ASM_ADD: case Assembly.OpIndexes.ASM_ADDC: case Assembly.OpIndexes.ASM_ADDE:
                case Assembly.OpIndexes.ASM_ADDI: case Assembly.OpIndexes.ASM_ADDIC: case Assembly.OpIndexes.ASM_ADDIC_:
                case Assembly.OpIndexes.ASM_ADDIS: case Assembly.OpIndexes.ASM_ADDME: case Assembly.OpIndexes.ASM_ADDZE:
                case Assembly.OpIndexes.ASM_AND: case Assembly.OpIndexes.ASM_ANDC: case Assembly.OpIndexes.ASM_ANDI_:
                case Assembly.OpIndexes.ASM_ANDIS_: case Assembly.OpIndexes.ASM_CMP: case Assembly.OpIndexes.ASM_CMPI:
                case Assembly.OpIndexes.ASM_CMPL: case Assembly.OpIndexes.ASM_CMPLI: case Assembly.OpIndexes.ASM_CNTLZW:
                case Assembly.OpIndexes.ASM_CRAND: case Assembly.OpIndexes.ASM_CRANDC: case Assembly.OpIndexes.ASM_CREQV:
                case Assembly.OpIndexes.ASM_CRNAND: case Assembly.OpIndexes.ASM_CRNOR: case Assembly.OpIndexes.ASM_CROR:
                case Assembly.OpIndexes.ASM_CRORC: case Assembly.OpIndexes.ASM_CRXOR: case Assembly.OpIndexes.ASM_DIVW:
                case Assembly.OpIndexes.ASM_DIVWU: case Assembly.OpIndexes.ASM_EQV: case Assembly.OpIndexes.ASM_EXTSB:
                case Assembly.OpIndexes.ASM_EXTSH: case Assembly.OpIndexes.ASM_MCRF: case Assembly.OpIndexes.ASM_MCRXR:
                case Assembly.OpIndexes.ASM_MFCR: case Assembly.OpIndexes.ASM_MFSPR: case Assembly.OpIndexes.ASM_MFTB:
                case Assembly.OpIndexes.ASM_MTCRF: case Assembly.OpIndexes.ASM_MULHW: case Assembly.OpIndexes.ASM_MULHWU:
                case Assembly.OpIndexes.ASM_MULLI: case Assembly.OpIndexes.ASM_MULLW: case Assembly.OpIndexes.ASM_NAND:
                case Assembly.OpIndexes.ASM_NEG: case Assembly.OpIndexes.ASM_NOR: case Assembly.OpIndexes.ASM_OR:
                case Assembly.OpIndexes.ASM_ORC: case Assembly.OpIndexes.ASM_ORI: case Assembly.OpIndexes.ASM_ORIS:
                case Assembly.OpIndexes.ASM_RLWIMI: case Assembly.OpIndexes.ASM_RLWINM: case Assembly.OpIndexes.ASM_RLWNM:
                case Assembly.OpIndexes.ASM_SLW: case Assembly.OpIndexes.ASM_SRAW: case Assembly.OpIndexes.ASM_SRAWI:
                case Assembly.OpIndexes.ASM_SRW: case Assembly.OpIndexes.ASM_SUBF: case Assembly.OpIndexes.ASM_SUBFC:
                case Assembly.OpIndexes.ASM_SUBFE: case Assembly.OpIndexes.ASM_SUBFIC: case Assembly.OpIndexes.ASM_SUBFME:
                case Assembly.OpIndexes.ASM_SUBFZE: case Assembly.OpIndexes.ASM_XOR: case Assembly.OpIndexes.ASM_XORI:
                case Assembly.OpIndexes.ASM_XORIS:
                case Assembly.OpIndexes.ASM_FABS: case Assembly.OpIndexes.ASM_FADD: case Assembly.OpIndexes.ASM_FADDS:
                case Assembly.OpIndexes.ASM_FCMPO: case Assembly.OpIndexes.ASM_FCMPU: case Assembly.OpIndexes.ASM_FCTIW:
                case Assembly.OpIndexes.ASM_FCTIWZ: case Assembly.OpIndexes.ASM_FDIV: case Assembly.OpIndexes.ASM_FDIVS:
                case Assembly.OpIndexes.ASM_FMADD: case Assembly.OpIndexes.ASM_FMADDS: case Assembly.OpIndexes.ASM_FMR:
                case Assembly.OpIndexes.ASM_FMSUB: case Assembly.OpIndexes.ASM_FMSUBS: case Assembly.OpIndexes.ASM_FMUL:
                case Assembly.OpIndexes.ASM_FMULS: case Assembly.OpIndexes.ASM_FNABS: case Assembly.OpIndexes.ASM_FNEG:
                case Assembly.OpIndexes.ASM_FNMADD: case Assembly.OpIndexes.ASM_FNMADDS: case Assembly.OpIndexes.ASM_FNMSUB:
                case Assembly.OpIndexes.ASM_FNMSUBS: case Assembly.OpIndexes.ASM_FRES: case Assembly.OpIndexes.ASM_FRSP:
                case Assembly.OpIndexes.ASM_FRSQRTE: case Assembly.OpIndexes.ASM_FSEL: case Assembly.OpIndexes.ASM_FSQRT:
                case Assembly.OpIndexes.ASM_FSQRTS: case Assembly.OpIndexes.ASM_FSUB: case Assembly.OpIndexes.ASM_FSUBS:
                case Assembly.OpIndexes.ASM_PS_ABS: case Assembly.OpIndexes.ASM_PS_ADD: case Assembly.OpIndexes.ASM_PS_CMPO0:
                case Assembly.OpIndexes.ASM_PS_CMPO1: case Assembly.OpIndexes.ASM_PS_CMPU0: case Assembly.OpIndexes.ASM_PS_CMPU1:
                case Assembly.OpIndexes.ASM_PS_DIV: case Assembly.OpIndexes.ASM_PS_MADD: case Assembly.OpIndexes.ASM_PS_MADDS0:
                case Assembly.OpIndexes.ASM_PS_MADDS1: case Assembly.OpIndexes.ASM_PS_MERGE00: case Assembly.OpIndexes.ASM_PS_MERGE01:
                case Assembly.OpIndexes.ASM_PS_MERGE10: case Assembly.OpIndexes.ASM_PS_MERGE11: case Assembly.OpIndexes.ASM_PS_MR:
                case Assembly.OpIndexes.ASM_PS_MSUB: case Assembly.OpIndexes.ASM_PS_MUL: case Assembly.OpIndexes.ASM_PS_MULS0:
                case Assembly.OpIndexes.ASM_PS_MULS1: case Assembly.OpIndexes.ASM_PS_NABS: case Assembly.OpIndexes.ASM_PS_NEG:
                case Assembly.OpIndexes.ASM_PS_NMADD: case Assembly.OpIndexes.ASM_PS_NMSUB: case Assembly.OpIndexes.ASM_PS_RES:
                case Assembly.OpIndexes.ASM_PS_RSQRTE: case Assembly.OpIndexes.ASM_PS_SEL: case Assembly.OpIndexes.ASM_PS_SUB:
                case Assembly.OpIndexes.ASM_PS_SUM0: case Assembly.OpIndexes.ASM_PS_SUM1:
                    return true;
                default:
                    return false;
            }
        }

        // Members (indices) of a slot group headed by ops[first]; false when
        // it has no member separated from the previous one (an adjacent
        // group serves that) or fewer than two.
        internal bool PlanSlotGroup(Assembly.ICacheEntry[] ops, int first, int last, List<int> members,
            out int floor, out int span, out bool anyStore)
        {
            members.Clear();
            floor = span = 0;
            ref readonly Assembly.ICacheEntry head = ref ops[first];
            int size = GroupAccess(in head, out anyStore);
            int ra = head.Ra;
            if (size == 0 || ra == 0 || (constantGprs & (1u << ra)) != 0) return false;
            if (!anyStore && head.Rd == ra && !IsFloatingAccess(in head)) return false;
            int headDisplacement = GroupDisplacement(in head);
            int low = headDisplacement & ~3, high = headDisplacement + size;
            // (Every false return leaves members empty: the caller tests it.)
            bool separated = false, wider = size > 1;
            uint changedGqrs = 0;
            members.Add(first);
            for (int j = first + 1; j <= last && members.Count < MaxMemoryGroup; j++)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[j];
                int width = GroupAccess(in op, out bool isStore);
                if (width != 0 && op.Ra == ra)
                {
                    if (IsPairedAccess(in op) && (changedGqrs & (1u << op.GQR)) != 0) break;
                    int displacement = GroupDisplacement(in op);
                    int nextLow = System.Math.Min(low, displacement & ~3);
                    int nextHigh = System.Math.Max(high, displacement + width);
                    if (nextHigh - nextLow > MaxGroupSpan) break;
                    low = nextLow; high = nextHigh;
                    if (j != members[^1] + 1) separated = true;
                    members.Add(j);
                    anyStore |= isStore;
                    wider |= width > 1;
                    if (!isStore && op.Rd == ra && !IsFloatingAccess(in op)) break;   // later code sees a new base
                    continue;
                }
                // A GQR restore does not change the mapping. Only a later
                // PSQ using that GQR needs a new type check.
                if (op.Index == Assembly.OpIndexes.ASM_MTSPR && op.SPR is >= 912 and <= 919)
                {
                    changedGqrs |= 1u << (op.SPR - 912);
                    continue;
                }
                if (!IsRegisterOnly(in op) || (JITx86_Gekko.GprWrites(in op) & (1u << ra)) != 0) break;
            }
            // The header costs about one translation more than a single access
            // and each later member saves about one: at least three members.
            if (members.Count < 3 || !separated || !wider) { members.Clear(); return false; }
            foreach (int j in members)
            {
                int width = GroupAccess(in ops[j], out _);
                if (((GroupDisplacement(in ops[j]) - low) & (System.Math.Min(width, 4) - 1)) != 0) { members.Clear(); return false; }
            }
            floor = low;
            span = (high - low + 3) & ~3;
            return true;
        }

        internal void EmitSlotGroupHeader(Assembly.ICacheEntry[] ops, uint[] pcs, List<int> members, int floor, int span,
            bool anyStore, int retiredBefore)
        {
            int ra = ops[members[0]].Ra;
            // The first member's FP guards come first: a failed header enters
            // that member's slow handler directly, which must not skip them.
            ref readonly Assembly.ICacheEntry head = ref ops[members[0]];
            if (IsFloatingAccess(in head))
            {
                EmitFpUnitEnabled(pcs[members[0]], retiredBefore);
                if (head.Index == Assembly.OpIndexes.ASM_LFS) EmitPseGuard(pcs[members[0]], retiredBefore);
                if (IsPairedAccess(in head)) EmitPsqGuard(PsqImmediateHid2, pcs[members[0]], retiredBefore);
            }
            var fails = new List<int>();
            uint loadsTested = 0, storesTested = 0;
            foreach (int j in members)
            {
                ref readonly Assembly.ICacheEntry op = ref ops[j];
                if (!IsPairedAccess(in op)) continue;
                bool isStore = op.Index == Assembly.OpIndexes.ASM_PSQ_ST;
                ref uint tested = ref isStore ? ref storesTested : ref loadsTested;
                if ((tested & (1u << op.GQR)) != 0) continue;
                tested |= 1u << op.GQR;
                Bytes(0xf7, 0x81); Dword((160 + 912 + op.GQR) * 4); Dword(isStore ? 7 : 0x70000); // test [GQR],type
                fails.Add(Near(0x85));
            }
            // EDX = base + floor, 4-aligned, and the span inside its page.
            if (IsCached(ra))
            {
                if (floor == 0) Bytes(0x89, 0xea);                          // mov edx,ebp
                else if (floor is >= -128 and <= 127) Bytes(0x8d, 0x55, (byte)floor); // lea edx,[rbp+floor]
                else { Bytes(0x8d, 0x95); Dword(floor); }
            }
            else
            {
                Bytes(0x8b, 0x51, (byte)(ra * 4));                      // mov edx,[GPR RA]
                EmitAddEdx(floor);
            }
            if (System.Runtime.Intrinsics.X86.Bmi2.IsSupported)
                Bytes(0xc4, 0x63, 0x7b, 0xf0, 0xc2, 2);                  // rorx r8d,edx,2
            else { Bytes(0x41, 0x89, 0xd0); Bytes(0x41, 0xc1, 0xc8, 2); } // mov r8d,edx; ror r8d,2
            Bytes(0x41, 0x81, 0xe0); Dword(unchecked((int)0xC00003FF));  // and r8d
            int limit = (0x1000 - span) >> 2;
            if (limit <= 127) Bytes(0x41, 0x83, 0xf8, (byte)limit);
            else { Bytes(0x41, 0x81, 0xf8); Dword(limit); }               // cmp r8d,limit
            fails.Add(Near(0x87));                                        // ja
            byte mapSib = anyStore ? (byte)0x0e : (byte)0x0d;
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, mapSib, 0x04);                       // mov r10,[map+r9+bias]
            Bytes(0x47, 0x39, 0x7c, mapSib, 24);                         // cmp [map+r9+flags],r15d
            fails.Add(Near(0x85));
            Bytes(0x49, 0x01, 0xd2);                                      // add r10,rdx: host base+floor
            if (anyStore)
            {
                Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);                   // sub edx,[map+r9+vBase]
                EmitGxStamp();
            }
            Bytes(0x4c, 0x89, 0x93); Dword(GroupSlotOffset);              // mov [rbx+slot],r10
            // The first member uses R10 as is; a failed header enters that
            // member's slow handler (which clears the slot first).
            slotHeaderFails = fails;
        }
        private List<int>? slotHeaderFails;

        internal void EmitSlotMember(Assembly.ICacheEntry[] ops, uint[] pcs, int j, int floor, int retiredBefore)
        {
            ref readonly Assembly.ICacheEntry op = ref ops[j];
            uint pc = pcs[j];
            int ra = op.Ra;
            GroupAccess(in op, out bool store);
            if (IsFloatingAccess(in op))
            {
                EmitFpUnitEnabled(pc, retiredBefore);
                if (op.Index == Assembly.OpIndexes.ASM_LFS) EmitPseGuard(pc, retiredBefore);
                if (IsPairedAccess(in op)) EmitPsqGuard(PsqImmediateHid2, pc, retiredBefore);
            }
            List<int>? headFails = slotHeaderFails;
            slotHeaderFails = null;
            int cold = -1;
            if (headFails == null)
            {
                Bytes(0x4c, 0x8b, 0x93); Dword(GroupSlotOffset);          // mov r10,[rbx+slot]
                Bytes(0x4d, 0x85, 0xd2);                                  // test r10,r10
                cold = Near(0x84);                                        // jz: the slow handler
            }
            slotMode = true;
            // Integer-to-double conversions often write the low word just
            // before LFD. Read the two words separately on that path so the
            // dword store can forward. The slot covers both words or neither.
            if (op.Index == Assembly.OpIndexes.ASM_LFD && headFails == null &&
                ops[j - 1].Index == Assembly.OpIndexes.ASM_STW && ops[j - 1].Ra == ra &&
                ops[j - 1].Displacement == op.Displacement + 4)
            {
                int offset = op.Displacement - floor;
                Bytes(0x41, 0x8b); GroupRamOperand(offset);              // mov eax,[r10+offset]
                Bytes(0x48, 0xc1, 0xe0, 32);                            // shl rax,32
                Bytes(0x49, 0x89, 0xc3);                                // mov r11,rax
                Bytes(0x41, 0x8b); GroupRamOperand(offset + 4);
                Bytes(0x4c, 0x09, 0xd8);                                // or rax,r11
                Bytes(0x48, 0x89, 0x81); Dword(128 + op.Rd * 16);
            }
            else
                EmitGroupMemberAccess(in op, GroupDisplacement(in op) - floor, ra, floor, store, pc, retiredBefore);
            slotMode = false;
            int done = length;
            bool single = op.Index == Assembly.OpIndexes.ASM_STFS;
            int rd = op.Rd, displacement = GroupDisplacement(in op);
            ulong metadata;
            int handler;
            if (IsPairedAccess(in op))
            {
                metadata = SlowMetadata(pc, retiredBefore, op.GQR | (op.W != 0 ? 8 : 0), op.Rd, store, false, ra);
                handler = store ? HandlerQuantizedStore : HandlerQuantizedLoad;
            }
            else
            {
                int bits = op.Index switch
                {
                    Assembly.OpIndexes.ASM_LBZ or Assembly.OpIndexes.ASM_STB => 8,
                    Assembly.OpIndexes.ASM_LHZ => 17,
                    Assembly.OpIndexes.ASM_LHA or Assembly.OpIndexes.ASM_STH => 16,
                    Assembly.OpIndexes.ASM_LFD => 64,
                    _ => 32,
                };
                metadata = SlowMetadata(pc, retiredBefore, bits, op.Rd, store, false, ra);
                handler = IsFloatingAccess(in op) ? HandlerFloatingMemory : HandlerIntegerMemory;
            }
            List<int> coldEdges = headFails ?? new List<int> { cold };
            bool clearSlot = headFails != null;
            DeferStub(coldEdges, () =>
            {
                if (clearSlot) { Bytes(0x48, 0xc7, 0x83); Dword(GroupSlotOffset); Dword(0); } // slot = 0
                if (single) EmitStoreSingleBits(rd);                     // EAX: the converted single
                Bytes(0x8b, 0x51, (byte)(ra * 4));                       // mov edx,[GPR RA]
                EmitAddEdx(displacement);
                EmitSlowStub(metadata, done, handler);
            });
            if (!store && !IsFloatingAccess(in op)) constantGprs &= ~(1u << op.Rd);
            eaxSource = -1;
            eaxResult = -1;
            cr0ResultInEax = false;
            comparisonCrInEdx = false;
        }

        private void EmitAddEdx(int value)
        {
            if (value == 0) return;
            if (value is >= -128 and <= 127) Bytes(0x83, 0xc2, (byte)value);
            else { Bytes(0x81, 0xc2); Dword(value); }
        }

        // R10/EDX/R9 of the group again (a shared special-value handler used them).
        private void EmitGroupRetranslate(int ra, int floor, bool store, bool slot = false)
        {
            if (slot)
            {
                Bytes(0x4c, 0x8b, 0x93); Dword(GroupSlotOffset);          // mov r10,[rbx+slot]
                return;
            }
            byte mapSib = store ? (byte)0x0e : (byte)0x0d;
            Bytes(0x8b, 0x51, (byte)(ra * 4));
            EmitAddEdx(floor);
            PageIndexR9();
            Bytes(0x4f, 0x8b, 0x54, mapSib, store ? (byte)0x0c : (byte)0x04);
            if (store) Bytes(0x43, 0x2b, 0x54, mapSib, 0x00);
        }

        // LFS inside a group: the inline conversion of the per-op code; its
        // special values take the same shared handlers out of line, then the
        // group translation is rebuilt and the group continues.
        private void EmitGroupLoadSingle(int rd, int offset, int ra, int floor)
        {
            bool slot = slotMode;
            int fpr = 128 + rd * 16;
            Bytes(0x41, 0x8b); GroupRamOperand(offset);                  // mov eax,[r10+rdx+d]
            Bytes(0x44, 0x8d, 0x9c, 0x00); Dword(0x01000000);           // lea r11d,[rax+rax+2^24]
            Bytes(0x41, 0x81, 0xfb); Dword(fpRunActive ? 0x02000000 : 0x01000000);
            int special = Near(0x82);                                     // jb
            int convertAt = length;
            Bytes(0x66, 0x0f, 0x6e, 0xc0);                                // movd xmm0,eax
            Bytes(0xf3, 0x0f, 0x5a, 0xc0);                                // cvtss2sd xmm0,xmm0
            int storeAt = length;
            bool pse = JITx86_Gekko.PseAssumed;
            // Publish replicated lanes together, so a following paired load
            // can forward from one store rather than two partial writes.
            if (pse)
            {
                Bytes(0x66, 0x0f, 0x14, 0xc0);                           // unpcklpd xmm0,xmm0
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);               // movupd [FPR],xmm0
            }
            else { Bytes(0x66, 0x0f, 0xd6, 0x81); Dword(fpr); }
            int resumeAt = length;
            void NanOrInfinity()
            {
                Bytes(0x41, 0xb9); Dword(fpr);                            // r9d = target FPR offset
                Bytes(0x4c, 0x8d, 0x15); int rebuild = length; Dword(0);  // lea r10,[rip+rebuild]
                JumpToHandler(pse ? HandlerLoadSinglePse : HandlerLoadSingle);
                Patch(rebuild, length);
                EmitGroupRetranslate(ra, floor, false, slot);
                int back = LongJump(); Patch(back, resumeAt);
            }
            if (fpRunActive)
            {
                DeferStub(special, () =>
                {
                    Bytes(0x41, 0x81, 0xfb); Dword(0x01000000);
                    int nanStub = Near(0x82);                             // exponent 255
                    DeferStub(nanStub, NanOrInfinity);
                    Bytes(0xa9); Dword(0x007fffff);                       // test eax,mantissa
                    int zero = Near(0x84); Patch(zero, convertAt);
                    StmxcsrRbx(MxcsrScratchOffset);
                    LdmxcsrRbx(HostMxcsrOffset);
                    Bytes(0x66, 0x0f, 0x6e, 0xc0);
                    Bytes(0xf3, 0x0f, 0x5a, 0xc0);
                    LdmxcsrRbx(MxcsrScratchOffset);
                    int back = LongJump(); Patch(back, storeAt);
                });
            }
            else DeferStub(special, NanOrInfinity);
        }

        // PSQ_L (float GQR) inside a group: one load and one packed
        // conversion. Inside an FP run a subnormal, infinite or NaN lane
        // takes the op's quantized handler out of line, then the group
        // translation is rebuilt and the group continues.
        private void EmitGroupLoadPaired(int rd, int offset, bool one, int ra, int floor, ulong metadata, int displacement)
        {
            bool slot = slotMode;
            int fpr = 128 + rd * 16;
            List<int> laneFails = new();
            if (!one)
            {
                Bytes(0xf3, 0x41, 0x0f, 0x7e); GroupRamOperand(offset); // movq xmm0,[RAM]
                if (fpRunActive) EmitRunLaneCheck(laneFails, paired: true);
                Bytes(0x0f, 0x5a, 0xc0);                                 // cvtps2pd xmm0,xmm0
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);               // movupd [FPR],xmm0
            }
            else
            {
                Bytes(0x41, 0x8b); GroupRamOperand(offset);              // mov eax,[r10+rdx+d]
                if (fpRunActive) EmitRunLaneCheck(laneFails);
                Bytes(0x66, 0x0f, 0x6e, 0xc0);                           // movd xmm0,eax
                Bytes(0xf3, 0x0f, 0x5a, 0xc0);                           // cvtss2sd xmm0,xmm0
                // Keep the complete FPR in one store for paired consumers.
                Bytes(0x66, 0x0f, 0x14, 0x05); RipConstant(QuantScaleConstant(0)); // ps1 = 1.0
                Bytes(0x66, 0x0f, 0x11, 0x81); Dword(fpr);               // movupd [FPR],xmm0
            }
            if (laneFails.Count == 0) return;
            int resumeAt = length;
            DeferStub(laneFails, () =>
            {
                Bytes(0x8b, 0x51, (byte)(ra * 4));                       // mov edx,[GPR RA]
                EmitAddEdx(displacement);
                int continuation = length + 12;                          // lea r11 (7) + jmp (5)
                EmitSlowStub(metadata, continuation, HandlerQuantizedLoad);
                EmitGroupRetranslate(ra, floor, false, slot);
                int back = LongJump(); Patch(back, resumeAt);
            });
        }

        // EAX = single bits of the double at [FPR offset] as a float-typed
        // PSQ_ST lane stores them (EmitSingleFtzFromRax), with group-safe
        // scratch: R9 and R11 (R8 holds update EA, R10/EDX the mapped address).
        private void EmitGroupSingleBits(int fprOffset)
        {
            Bytes(0x48, 0x8b, 0x81); Dword(fprOffset);                  // mov rax,[FPR lane]
            if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
            {
                // PSQ_ST keeps the same bits as STFS but flushes a small
                // nonzero magnitude to signed zero. Signed zeros wrap past
                // the unsigned limit and already have the right bits.
                Bytes(0x4c, 0x8d, 0x4c, 0x00, 0xff); // lea r9,[rax+rax-1]
                Bytes(0xc4, 0xe2, 0xfa, 0xf5, 0x05); RipConstant(SingleExtractMask);
                Bytes(0x4c, 0x3b, 0x0d); RipConstant(SingleUnderflowLimit);
                int normal = ShortJump(0x73);
                Imm(0x25, unchecked((int)0x80000000));
                PatchShort(normal, length);
                return;
            }
            Bytes(0x4c, 0x8d, 0x0c, 0x00);                                // lea r9,[rax+rax]
            Bytes(0x49, 0xc1, 0xe9, 53);                                  // shr r9,53: exponent
            Bytes(0x49, 0x89, 0xc3);                                      // mov r11,rax
            Bytes(0x49, 0xc1, 0xeb, 29);                                  // shr r11,29
            Bytes(0x41, 0x81, 0xe3); Dword(0x3fffffff);                   // and r11d,0x3fffffff
            Bytes(0x48, 0xc1, 0xe8, 32);                                  // shr rax,32
            Bytes(0x25); Dword(unchecked((int)0xc0000000));               // and eax,0xc0000000
            Bytes(0x44, 0x09, 0xd8);                                      // or eax,r11d
            Bytes(0x41, 0x89, 0xc3);                                      // mov r11d,eax
            Bytes(0x41, 0x81, 0xe3); Dword(unchecked((int)0x80000000));   // and r11d,sign
            Bytes(0x41, 0x81, 0xf9); Dword(896);                          // cmp r9d,896
            Bytes(0x41, 0x0f, 0x46, 0xc3);                                // cmovbe eax,r11d: flush to zero
        }

        // STFS inside a group: the direct single conversion of
        // EmitStoreSingleBits (R11 for its scratch: R10 is the page); a small
        // exponent takes the shared conversion, then the translation is rebuilt.
        private void EmitGroupStoreSingle(int rs, int offset, int ra, int floor)
        {
            bool slot = slotMode;
            Bytes(0x48, 0x8b, 0x81); Dword(128 + rs * 16);               // mov rax,[FPR]
            // Bias the unsigned magnitude by -1. Both signed zeros wrap
            // above the limit and use the ordinary bit extraction.
            Bytes(0x4c, 0x8d, 0x4c, 0x00, 0xff);        // lea r9,[rax+rax-1]
            Bytes(0x4c, 0x3b, 0x0d); RipConstant(SingleUnderflowLimit);
            int cold = Near(0x82);                      // nonzero exponent < 897
            if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
            {
                // Pack bits 63:62 and 58:29 directly, with no FP rounding.
                Bytes(0xc4, 0xe2, 0xfa, 0xf5, 0x05); RipConstant(SingleExtractMask); // pext rax,rax,[mask]
            }
            else
            {
                Bytes(0x49, 0x89, 0xc3);                                      // mov r11,rax
                Bytes(0x49, 0xc1, 0xeb, 29);                                  // shr r11,29
                Bytes(0x41, 0x81, 0xe3); Dword(0x3fffffff);                   // and r11d,0x3fffffff
                Bytes(0x48, 0xc1, 0xe8, 32);                                  // shr rax,32
                Bytes(0x25); Dword(unchecked((int)0xc0000000));               // and eax,0xc0000000
                Bytes(0x44, 0x09, 0xd8);                                      // or eax,r11d
            }
            int storeAt = length;
            Bytes(0x41, 0x89); GroupRamOperand(offset);                  // mov [r10+rdx+d],eax
            DeferStub(cold, () =>
            {
                Bytes(0x4c, 0x8d, 0x15); int rebuild = length; Dword(0);  // lea r10,[rip+rebuild]
                Bytes(0x4c, 0x89, 0x93); Dword(JITx86_Gekko.Layout.ColdContinuation);
                JumpToHandler(HandlerStoreSingle);
                Patch(rebuild, length);                                   // EAX: the converted single
                EmitGroupRetranslate(ra, floor, true, slot);
                int back = LongJump(); Patch(back, storeAt);
            });
        }

        // ModRM/SIB/displacement of [r10+rdx+offset] with reg = EAX/AL/AX.
        private void GroupRamOperand(int offset)
        {
            if (slotMode)
            {
                // [r10+offset]: R10 is the host address of base + floor.
                if (offset is >= -128 and <= 127) Bytes(0x42, (byte)offset);
                else { Byte(0x82); Dword(offset); }
                return;
            }
            if (offset is >= -128 and <= 127) Bytes(0x44, 0x12, (byte)offset);
            else { Bytes(0x84, 0x12); Dword(offset); }
        }
    }
}
