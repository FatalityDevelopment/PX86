using System;
using System.Collections.Generic;
using Assembly = PX86.DSP16;
using E = PX86.DSP16.ExtensionOpIndexes;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public static unsafe partial class JITx86_DSP
    {
        // Compiler-owned host workspaces, copied only at native publication.
        // Independent buffers keep variant offsets stable while assembling a head.
        private static readonly byte[] fastEmission = new byte[256 * 1024];
        private static readonly byte[] preciseEmission = new byte[256 * 1024];
        private static readonly byte[] guardedEmission = new byte[256 * 1024];
        private static readonly byte[] loopEmission = new byte[256 * 1024];
        private static byte[] headEmission = new byte[1024 * 1024];
        private static readonly byte[] guardEmission = new byte[2048];
        private static readonly byte[] modeEmission = new byte[2048];
        // Like EE's scanner workspace, these collections belong to the single
        // compiler owner. Clear their contents between heads, retain capacity.
        // Runtime invalidation still uses only each instruction's owner list.
        private static readonly HashSet<int> visitedHeads = new(256);
        private static readonly List<(int Site, int PreciseOffset)> productChecks = new(24);
        private const int CheckpointInterval = 32;
        // A conditional branch, call, return or IF tests SR status bits.
        private static bool ReadsStatus(ref ICacheEntry op) => op.Flags < 15 && op.Index is
            O.ASM_JMP or O.ASM_JR or O.ASM_CALL or O.ASM_CALLR or O.ASM_RET or O.ASM_RTI or O.ASM_IF;
        private static readonly List<(int Site, int PreciseOffset)> fastCheckpoints = new(8), guardedCheckpoints = new(8);
        private static readonly HashSet<int> ownedWords = new(512);
        private static readonly Dictionary<int, (int Fast, int Precise, int Ordinal, int FastPending, int Mode, bool Wrap,
            uint FastAccumulators, uint PreciseAccumulators)> emittedLabels = new(256);
        private static readonly List<(ICacheEntry Op, ushort Pc, int Position, bool Observe, bool Conditional, bool First,
            bool Inline, int Ahead, bool Branch)> emittedOps = new(256);
        // Per emitted instruction: dead SR status proof (see NextOverwritesFlags).
        // Record: the status may be left as a lazy record (LazyStatusOk).
        private static readonly List<(bool Kill, bool Lazy, bool Record)> emittedFlagKills = new(256);
        // Decoded lookahead belongs only to this compilation, never to runtime
        // instruction ownership. Generation changes before every native head.
        private static readonly ICacheEntry[] decodedWork = new ICacheEntry[4096];
        private static readonly int[] decodedGeneration = new int[4096];
        private static int compileGeneration;
        // The DSP interrupt masks occupy SR bits 9/11; the arithmetic/status
        // instructions below only update SR bits 0..7 and architectural data
        // registers. None touch DSP hardware control, pending exceptions,
        // instruction RAM or hardware mailboxes. Parallel extensions are
        // excluded because they can write DSP hardware and arbitrary registers.
        private static bool PreservesDSPBoundaryState(ref ICacheEntry op)
        {
            if (op.ExtIndex != 0)
            {
                // Extensions write AX/AC/AR registers (never SR or a stack);
                // their device accesses are the conditional memory boundary.
                if (op.ExtReg0 is >= 12 and <= 15 || op.ExtReg1 is >= 12 and <= 15 ||
                    op.ExtReg0 == DSP.SR || op.ExtReg1 == DSP.SR) return false;
                ICacheEntry primary = op;
                primary.ExtIndex = 0;
                return primary.Index is O.ASM_NOP or O.ASM_NX || PreservesDSPBoundaryState(ref primary) ||
                    HasConditionalMemoryBoundary(ref primary);
            }
            // The destination is fixed in the byte-chain decode. Ordinary
            // register and stack writes cannot assert DSP host control or
            // change the two SR interrupt-enable masks. Writing SR can.
            if (op.Index is O.ASM_LRI or O.ASM_LRIS or O.ASM_MRR)
                return op.Reg0 != DSP.SR;
            // Status-bit operations not addressing the IRQ mask bits also
            // preserve the host/guest interrupt boundary state.
            if (op.Index is O.ASM_SBSET or O.ASM_SBCLR)
                return (op.Reg0 & 0x0A00) == 0;
            if (op.Index is O.ASM_M0 or O.ASM_M2 or
                O.ASM_SET15 or O.ASM_CLR15 or O.ASM_SET16 or
                O.ASM_SET40 or O.ASM_CLRP or O.ASM_CLR or
                O.ASM_ANDF or O.ASM_ANDCF or
                O.ASM_ADDARN or O.ASM_SUBARN or O.ASM_IAR or O.ASM_DAR or
                O.ASM_NOT or O.ASM_ANDI or O.ASM_ORI or O.ASM_XORI or
                O.ASM_ANDR or O.ASM_ORR or O.ASM_XORR or
                O.ASM_ANDC or O.ASM_ORC or O.ASM_XORC)
                return true;
            return op.Index is
                O.ASM_NOP or O.ASM_NX or
                O.ASM_ADD or O.ASM_ADDAX or O.ASM_ADDAXL or O.ASM_ADDI or O.ASM_ADDIS or O.ASM_ADDR or
                O.ASM_SUB or O.ASM_SUBAX or O.ASM_SUBR or O.ASM_INC or O.ASM_INCM or
                O.ASM_DEC or O.ASM_DECM or O.ASM_CMP or O.ASM_CMPAXH or O.ASM_CMPI or O.ASM_CMPIS or
                O.ASM_ADDP or O.ASM_SUBP or O.ASM_MOV or O.ASM_MOVAX or O.ASM_MOVR or
                O.ASM_TSTAXH or O.ASM_TST or O.ASM_MOVP or O.ASM_MOVNP or O.ASM_MOVPZ or
                O.ASM_TSTPROD or O.ASM_ADDPAXZ or O.ASM_NEG or O.ASM_ABS or O.ASM_CLRL or
                O.ASM_LSL or O.ASM_ASL or O.ASM_LSR or O.ASM_ASR or
                O.ASM_LSL16 or O.ASM_LSR16 or O.ASM_ASR16 or
                O.ASM_LSRN or O.ASM_ASRN or O.ASM_LSRNR or O.ASM_ASRNR or
                O.ASM_LSRNRX or O.ASM_ASRNRX or
                O.ASM_MUL or O.ASM_MULAXH or O.ASM_MULC or O.ASM_MULX or
                O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX or
                O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX or
                O.ASM_MULAC or O.ASM_MULMV or O.ASM_MULMVZ or
                O.ASM_MULXAC or O.ASM_MULXMV or O.ASM_MULXMVZ or
                O.ASM_MULCAC or O.ASM_MULCMV or O.ASM_MULCMVZ;
        }

        // LR/SR/SI with a decoded address in the DSP data RAM are guaranteed
        // hardware-event-free. Emit them as plain native memory operations,
        // without a boundary poll or a dispatcher transition.
        private static bool IsDirectDataRamMemory(ref ICacheEntry op)
        {
            if (op.ExtIndex != 0 || op.Index is not (O.ASM_LR or O.ASM_SR or O.ASM_SI))
                return false;
            int address = (int)(op.Index == O.ASM_SI ? op.Reg2 : op.Immediate);
            if ((uint)address >= 0x1000 || op.Reg0 is >= 12 and <= 15)
                return false;
            return op.Index != O.ASM_LR || op.Reg0 != DSP.SR;
        }

        // For dynamic data-bus loads/stores the hardware-map path is cold.
        // Only that path can raise a control/IRQ/code-ownership event. The
        // following guest instruction tests the event byte, and rejoins the
        // existing native selector only if the hardware path was taken.
        private static bool HasConditionalMemoryBoundary(ref ICacheEntry op)
        {
            if (op.ExtIndex != 0)
            {
                if (op.ExtReg0 is >= 12 and <= 15 || op.ExtReg1 is >= 12 and <= 15 ||
                    op.ExtReg0 == DSP.SR || op.ExtReg1 == DSP.SR) return false;
                ICacheEntry primary = op;
                primary.ExtIndex = 0;
                bool extensionMemory = op.ExtIndex is not (PX86.DSP16.ExtensionOpIndexes.ASM_DR or
                    PX86.DSP16.ExtensionOpIndexes.ASM_IR or PX86.DSP16.ExtensionOpIndexes.ASM_NR or
                    PX86.DSP16.ExtensionOpIndexes.ASM_MV);
                return extensionMemory || HasConditionalMemoryBoundary(ref primary);
            }
            if (IsDirectDataRamMemory(ref op)) return false;
            bool load = op.Index is O.ASM_LR or O.ASM_LRS or O.ASM_LRR or
                O.ASM_LRRD or O.ASM_LRRI or O.ASM_LRRN;
            bool store = op.Index is O.ASM_SR or O.ASM_SRS or O.ASM_SRSH or
                O.ASM_SRR or O.ASM_SRRD or O.ASM_SRRI or O.ASM_SRRN or O.ASM_SI;
            if (!load && !store) return false;
            if (op.Reg0 is >= 12 and <= 15) return false;
            if (load && op.Reg0 == DSP.SR) return false;
            return true;
        }

        // This test is about ST2/ST3 specifically, not generic interrupt state.
        // A valid unchecked prefix must not create a loop, push/pop either
        // loop stack, or write either architectural endpoint/count register.
        // The first unsafe opcode is emitted WITH loop checks, along with all
        // following instructions. A terminator never disqualifies the prefix.
        private static bool PreservesLoopEndpoint(ref ICacheEntry op, bool inlineTarget)
        {
            if (op.ExtIndex != 0)
            {
                // Parallel extensions address AX/AC and AR registers only; any
                // field naming a stack register (reading pops it) disqualifies.
                if (op.ExtReg0 is >= 12 and <= 15 || op.ExtReg1 is >= 12 and <= 15) return false;
                ICacheEntry primary = op;
                primary.ExtIndex = 0;
                return PreservesLoopEndpoint(ref primary, inlineTarget);
            }
            if (inlineTarget && op.Index is O.ASM_JMP or O.ASM_CALL) return true;
            if (op.Index is O.ASM_LRI or O.ASM_LRIS or O.ASM_MRR)
                return op.Reg0 is not (14 or 15) &&
                    (op.Index != O.ASM_MRR || op.Reg1 is not (14 or 15));
            if (op.Index is O.ASM_LR or O.ASM_LRS or O.ASM_LRR or
                O.ASM_LRRD or O.ASM_LRRI or O.ASM_LRRN or
                O.ASM_ILRR or O.ASM_ILRRD or O.ASM_ILRRI or O.ASM_ILRRN or
                O.ASM_SR or O.ASM_SRS or O.ASM_SRSH or
                O.ASM_SRR or O.ASM_SRRD or O.ASM_SRRI or O.ASM_SRRN)
                return op.Reg0 is not (14 or 15);
            if (op.Index == O.ASM_SI) return true;
            return PreservesDSPBoundaryState(ref op);
        }

        // A head entered at the start of an active hardware loop (ST0 = head,
        // ST2 = E inside the straight-line head, no instruction before E able
        // to change ST0/ST2/ST3) gets a variant guarded by exactly that state.
        // It omits every per-instruction loop check and PC/cycle store (one
        // retirement per iteration) and iterates natively. Any other state
        // takes the unchanged variants that follow the guard.
        private static byte[]? EmitLoopSpecializedHead(DSP cpu, int backing, int head,
            List<(ICacheEntry Op, ushort Pc, int Position, bool Observe, bool Conditional, bool First,
                bool Inline, int Ahead, bool Branch)> ops, List<(bool Kill, bool Lazy, bool Record)> flagKills)
        {
            int baseAddress = backing == 0 ? 0 : 0x8000;
            ushort headPc = unchecked((ushort)(baseAddress + head));
            ushort end = cpu.R[14];
            if (cpu.R[12] != headPc) return null;
            int last = -1;
            for (int i = 0; i < ops.Count; i++)
            {
                var o = ops[i];
                ICacheEntry op = o.Op;
                if (o.Inline || o.Branch || !PreservesLoopEndpoint(ref op, false)) return null;
                if (i > 0 && o.Position != ops[i - 1].Position + ops[i - 1].Op.Width) return null;
                if (unchecked((ushort)(o.Pc + op.Width - 1)) == end) { last = i; break; }
            }
            if (last < 0) return null;
            int mode = cpu.R[DSP.SR] & X64DspEmitter.ModeBits;
            bool wrap = cpu.R[8] == 0xFFFF && cpu.R[9] == 0xFFFF && cpu.R[10] == 0xFFFF && cpu.R[11] == 0xFFFF;
            X64DspEmitter body = new(loopEmission) { WrapKnown = wrap, OmitHardwareLoopChecks = true, AggregateRetirement = true,
                LazyStatusHooks = true,
               
                ModeKnown = X64DspEmitter.ModeBits, ModeValue = mode };
            int bodyStart = body.Length;
            for (int i = 0; i <= last; i++)
            {
                var o = ops[i];
                ICacheEntry op = o.Op;
                body.AheadWordWidth = o.Ahead;
                body.SetLocalJmpBackedge(-1, -1, false, 0);
                // The instruction ending at E is followed by the loop-end
                // observer, not by the straight-line successor.
                body.NextOverwritesFlags = i < last && flagKills[i].Kill;
                body.FlagsEventLazy = flagKills[i].Lazy;
                body.LazyStatusOk = flagKills[i].Record;
                if (!body.EmitDSPInstruction(ref op, o.Pc, o.Position, backing, true,
                    o.Observe, o.Conditional, o.First, false, out bool terminal) || terminal)
                    return null;
            }
            // The native back-edge re-enters the body: the mode must not change.
            if (body.ModeKnown != X64DspEmitter.ModeBits || body.ModeValue != mode) return null;
            if (wrap && !body.WrapKnown) return null;
            // A fully deferred iteration cannot touch the stack registers,
            // change the interrupt masks or branch. A hardware access still
            // exits at the following instruction boundary.
            if (body.PendingRetirement != last + 1) return null;
            ICacheEntry tail = ops[last].Op;
            body.EmitInlineLoopEnd(end, bodyStart, HasConditionalMemoryBoundary(ref tail));
            body.FinalizeNativeLinks();
            ReadOnlySpan<byte> bodyCode = body.Code;
            X64DspEmitter gate = new();
            gate.Cmp16ImmMemory(12, 14 * 2, end);
            int other1 = gate.Jcc(5);
            gate.Cmp16ImmMemory(12, 12 * 2, headPc);
            int other2 = gate.Jcc(5);
            // The body preserves all three loop stacks. Validate their
            // depths and the initial trip count once per entry.
            gate.Cmp16ImmMemory(12, 15 * 2, 0);
            int empty = gate.Jcc(4);
            gate.Load64(8, 3, OffsetStackDepth);
            gate.Cmp8ZeroMemory(8, 0);
            int noStart = gate.Jcc(4);
            gate.Cmp8ZeroMemory(8, 2);
            int noEnd = gate.Jcc(4);
            gate.Cmp8ZeroMemory(8, 3);
            int noCount = gate.Jcc(4);
            // The head's fast entry needs only its first checkpoint segment:
            // the first iteration must itself fit the slice here.
            gate.Load64(0, 13, JITx86_DSP.OffsetCycles);
            gate.AddImm(0, last + 1, true);
            gate.Cmp64Memory(0, 3, JITx86_DSP.OffsetSliceEnd);
            int other3 = gate.Jcc(7);
            int gateLength = gate.Length;
            ReadOnlySpan<byte> gateCode = gate.Code;
            byte[] result = new byte[gateLength + bodyCode.Length];
            gateCode.CopyTo(result);
            bodyCode.CopyTo(result.AsSpan(gateLength));
            // Mismatch: the unchanged variants start right after this one.
            foreach (int at in new[] { other1, other2, empty, noStart, noEnd, noCount, other3 })
            {
                int relative = result.Length - (at + 4);
                for (int b = 0; b < 4; b++) result[at + b] = (byte)(relative >> (b * 8));
            }
            return result;
        }

        // Possible hardware-loop ends: the last word of each BLOOP/BLOOPI end
        // instruction and of each LOOP/LOOPI body, decoded at every word of
        // IRAM and IROM (data decoded as code only adds candidates). An
        // explicit write of ST2 (register 14) anywhere makes every word
        // possible. Recomputed after any instruction-memory write.
        // A local loop whose iteration is a pure function of data RAM, of the
        // side-effect-free mailbox words (which only the CPU changes, never
        // during a DSP slice) and of registers the iteration does not write:
        // only such loads, immediate/register moves, CLR, flag tests and
        // jumps; no store, other MMIO, stack, parallel extension or
        // hardware-loop end. Once one iteration has taken the backedge, each
        // further one repeats it exactly.
        // Register groups: AR/IX/WR and AX parts individually, each
        // accumulator and the product as a whole, SR as status bits 0-5,
        // TB (bit 6) and mode.
        private const int GroupAc0 = 100, GroupAc1 = 101, GroupProd = 102, GroupSrStatus = 200, GroupSrMode = 201,
            GroupSrTb = 202;
        private static bool MailboxWord(int address) => address is 0xFFFC or 0xFFFD or 0xFFFE;
        private static int RegisterGroup(uint register) => register switch
        {
            <= 11 => (int)register,
            16 or 28 or 30 => GroupAc0,
            17 or 29 or 31 => GroupAc1,
            18 => 18,
            >= 20 and <= 23 => GroupProd,
            >= 24 and <= 27 => (int)register,
            _ => -1   // stack registers, SR
        };
        private static bool IdempotentLoop(
            List<(ICacheEntry Op, ushort Pc, int Position, bool Observe, bool Conditional, bool First,
                bool Inline, int Ahead, bool Branch)> emitted, int first, in ICacheEntry backedge, ushort backedgePc, bool[]? ends)
        {
            if (ends == null) return false;
            List<(ICacheEntry Op, ushort Pc)> path = new();
            for (int i = first; i < emitted.Count; i++) path.Add((emitted[i].Op, emitted[i].Pc));
            path.Add((backedge, backedgePc));
            var reads = new List<int>[path.Count];
            var writes = new List<int>[path.Count];
            HashSet<int> written = new();
            for (int i = 0; i < path.Count; i++)
            {
                ICacheEntry op = path[i].Op;
                if (op.ExtIndex != 0) return false;
                if (ends[(path[i].Pc + op.Width - 1) & 0xFFFF]) return false;
                List<int> r = new(), w = new();
                bool unclassified = false;   // a written register outside the tracked groups
                void WriteRegister(uint register)
                {
                    int group = RegisterGroup(register);
                    if (group < 0) { unclassified = true; return; }
                    w.Add(group);
                    if (group is GroupAc0 or GroupAc1) r.Add(GroupSrMode);
                }
                {
                    switch (op.Index)
                    {
                        case O.ASM_NOP:
                            break;
                        case O.ASM_LRI:
                        case O.ASM_LRIS:
                            WriteRegister(op.Reg0);
                            break;
                        case O.ASM_LR:
                            if (op.Immediate >= 0x1000 && !MailboxWord(op.Immediate)) return false;
                            WriteRegister(op.Reg0);
                            break;
                        case O.ASM_LRS:
                            // (CR << 8) | imm: data RAM or, with CR = 0xFF, a
                            // mailbox word; CR itself must stay unwritten.
                            if (!MailboxWord(0xFF00 | op.Immediate)) return false;
                            r.Add(18);
                            WriteRegister(op.Reg0);
                            break;
                        case O.ASM_CLR:
                            WriteRegister(op.Reg0 == 0 ? 16u : 17u);
                            w.Add(GroupSrStatus);
                            break;
                        case O.ASM_MRR:
                        {
                            if (op.Reg1 == DSP.SR) { r.Add(GroupSrStatus); r.Add(GroupSrTb); r.Add(GroupSrMode); }
                            else
                            {
                                int source = RegisterGroup(op.Reg1);
                                if (source < 0) return false;
                                r.Add(source);
                            }
                            WriteRegister(op.Reg0);
                            break;
                        }
                        case O.ASM_TSTAXH:
                        {
                            int source = RegisterGroup(op.Reg0);
                            if (source < 0) return false;
                            r.Add(source); r.Add(GroupSrMode); w.Add(GroupSrStatus);
                            break;
                        }
                        case O.ASM_TST:
                        case O.ASM_CMP:
                        case O.ASM_CMPI:
                            r.Add(GroupAc0); r.Add(GroupAc1); r.Add(GroupSrMode); w.Add(GroupSrStatus);
                            break;
                        case O.ASM_ANDF:
                        case O.ASM_ANDCF:
                            // Only SR.TB changes.
                            r.Add(GroupAc0); r.Add(GroupAc1); w.Add(GroupSrTb);
                            break;
                        case O.ASM_JMP:
                            if (op.Flags != 15) { r.Add(GroupSrStatus); r.Add(GroupSrTb); }
                            break;
                        default:
                            return false;
                    }
                }
                if (unclassified) return false;
                reads[i] = r; writes[i] = w;
                foreach (int group in w) written.Add(group);
            }
            // No loop-carried value: nothing is read before this iteration
            // writes it if any instruction of the loop writes it.
            HashSet<int> defined = new();
            for (int i = 0; i < path.Count; i++)
            {
                foreach (int group in reads[i])
                    if (written.Contains(group) && !defined.Contains(group)) return false;
                foreach (int group in writes[i]) defined.Add(group);
            }
            return true;
        }

        private static readonly bool[] loopEnds = new bool[65536];
        private static bool loopEndsAny = true, loopEndsStale = true;
        internal static void InvalidateLoopEnds() => loopEndsStale = true;
        private static bool[]? CurrentLoopEnds(DSP cpu)
        {
            if (loopEndsStale)
            {
                loopEndsStale = false;
                loopEndsAny = !ScanLoopEnds(cpu);
            }
            return loopEndsAny ? null : loopEnds;
        }
        private static bool ScanLoopEnds(DSP cpu)
        {
            Array.Clear(loopEnds);
            for (int backing = 0; backing < 2; backing++)
            {
                ushort[] words = cpu.tlb.dspBackings[backing];
                if (words == null) continue;
                int baseAddress = backing == 0 ? 0 : 0x8000;
                for (int position = 0; position < words.Length; position++)
                {
                    int index = Assembly.Fetch(words[position]);
                    if (index < 0) continue;
                    ICacheEntry op = default;
                    if (Assembly.FetchRegs(words, position, index, &op) < 0) continue;
                    if (op.Index is O.ASM_MRR or O.ASM_LRI or O.ASM_LR or O.ASM_LRR or
                        O.ASM_LRRD or O.ASM_LRRI or O.ASM_LRRN or O.ASM_LRS)
                    {
                        if (op.Reg0 == 14) return false;
                        continue;
                    }
                    int end;
                    if (op.Index is O.ASM_BLOOP or O.ASM_BLOOPI) end = op.Immediate;
                    else if (op.Index is O.ASM_LOOP or O.ASM_LOOPI) end = baseAddress + position + op.Width;
                    else continue;
                    end &= 0xFFFF;
                    int endBacking = end >= 0x8000 ? 1 : 0;
                    ushort[] endWords = cpu.tlb.dspBackings[endBacking];
                    int offset = end - (endBacking == 0 ? 0 : 0x8000);
                    if (endWords == null || offset >= endWords.Length) { loopEnds[end] = true; continue; }
                    int width = Assembly.WidthTable[endWords[offset]];
                    loopEnds[end] = true;
                    if (width != 0) loopEnds[(end + width - 1) & 0xFFFF] = true;
                }
            }
            return true;
        }

        private static nint CompileNativeHead(DSP cpu, ChainState* state, int backing, int head)
        {
            if (++compileGeneration == int.MaxValue)
            {
                Array.Clear(decodedGeneration);
                compileGeneration = 1;
            }
            ushort[] words = cpu.tlb.dspBackings[backing];
            ICacheEntry* cache = backing == 0 ? cpu.ramInstructions : cpu.romInstructions;
            bool[]? ends = CurrentLoopEnds(cpu);
            // The fast, guarded and loop variants are compiled for the SR mode
            // at compile time (checked at entry); precise stays generic and is
            // the target of a mode mismatch.
            int mode = cpu.R[DSP.SR] & X64DspEmitter.ModeBits;
            bool wrap = cpu.R[8] == 0xFFFF && cpu.R[9] == 0xFFFF && cpu.R[10] == 0xFFFF && cpu.R[11] == 0xFFFF;
            X64DspEmitter fast = new(fastEmission) { WrapKnown = wrap, AggregateRetirement = true, LoopEnds = ends,
                ModeKnown = X64DspEmitter.ModeBits, ModeValue = mode, LazyStatusHooks = true };
            // Precise computes status eagerly but honors a record left by a
            // fast variant that continued here at a checkpoint.
            X64DspEmitter precise = new(preciseEmission) { LoopEnds = ends, LazyStatusHooks = true };
            // Count removable hardware-loop checks before emitting the prefix.
            int prefixLength = 0;
            bool prefixOpen = true;
            // When the first unsafe opcode is reached, finish the optimized
            // prefix and jump into the same checked fast suffix already
            // emitted for normal entry. Never duplicate the entire suffix.
            int guardedPrefixExit = -1;
            int checkedSuffixOffset = -1;
            int skippedChecks = 0;
            int firstBoundary = ushort.MaxValue, lastBoundary = ushort.MinValue;
            int position = head;
            int instructions = 0;
            bool terminated = false;
            bool observePreviousInstruction = false;
            bool conditionalMemoryBoundary = false;
            // Compile-time only. Code ownership stays in each ICacheEntry's
            // reverse-owner list; no block-owned source array survives here.
            visitedHeads.Clear();
            // Local labels are native byte offsets within each separately
            // compiled fast/precise variant. Only backward JMP edges are
            // linked locally, so no unresolved forward branch is possible.
            // Ordinal is the number of decoded guest instructions preceding
            // the label, not the source word offset (width may be 1 or 2).
            // Only this value can determine exact remaining loop cycles.
            emittedLabels.Clear();
            ownedWords.Clear();
            List<TraceInstruction>? trace = EnableTraceLog ? new List<TraceInstruction>(256) : null;
            // Per instruction: what the fast variant was emitted with, for the
            // loop-specialized variant below.
            emittedOps.Clear();
            emittedFlagKills.Clear();
            // A new entry inside compiled code only needs a short prefix.
            // For single-word streams align prefixes to the same checkpoint
            // so different resume positions share the following native head.
            int headLimit = cache[head].ownerCount == 0 ? 256 : CheckpointInterval - head % CheckpointInterval;
            int productEnd = 0;
            productChecks.Clear();
            fastCheckpoints.Clear();
            guardedCheckpoints.Clear();
            while (position < words.Length && instructions < headLimit)
            {
                if (instructions != 0 && cache[position].cacheValid != 0) break;
                // A marked word is never compiled: the block ends before it, and a head on one
                // leaves the chain so the scheduler runs it in the interpreter.
                if (cpu.BreakpointCount != 0 && cpu.Breakpoints[(backing << 12) + position].OpType != 0)
                {
                    if (instructions != 0) break;
                    state->Error = DSP.BreakPointOperation;
                    return 0;
                }
                // Every CheckpointInterval instructions the fast variants test
                // the next segment against the slice and otherwise continue in
                // the precise variant here, so a long head runs fast whenever
                // its first segment fits (not only when all of it does). The
                // precise code at this point assumes no cached accumulators.
                if (instructions > 0 && instructions % CheckpointInterval == 0)
                {
                    precise.cachedAccumulators = 0;
                    int preciseAt = precise.Length;
                    fastCheckpoints.Add((fast.EmitBudgetCheckpoint(CheckpointInterval), preciseAt));
                }
                // Do not unroll a guest cycle back-edge indefinitely. The
                // native chain handles a repeated head and its cycle budget.
                if (!visitedHeads.Add(position)) break;
                ushort pc = unchecked((ushort)((backing == 0 ? 0 : 0x8000) + position));
                if (decodedGeneration[position] != compileGeneration)
                {
                    int decodedIndex = Assembly.Fetch(words[position]);
                    if (decodedIndex < 0)
                    {
                        cpu.LastError = $"DSP native unknown instruction (-1) at 0x{pc:X4}: 0x{words[position]:X4}.";
                        state->Error = DSP.UnknownInstruction;
                        return 0;
                    }
                    ICacheEntry decoded = default;
                    if (Assembly.FetchRegs(words, position, decodedIndex, &decoded) < 0)
                    {
                        cpu.LastError = $"DSP native truncated instruction (-2) at 0x{pc:X4}: 0x{words[position]:X4}.";
                        state->Error = DSP.HardwareUnavailable;
                        return 0;
                    }
                    decodedWork[position] = decoded;
                    decodedGeneration[position] = compileGeneration;
                }
                ICacheEntry op = decodedWork[position];
                int index = op.Index;
                // This source PC is a native entry boundary for backward JMP
                // edges. The PC/loop checks belonging to that guest word are
                // included at the label, not skipped by the branch.
                if (instructions >= productEnd)
                    emittedLabels.Add(position, (fast.Length, precise.Length, instructions, fast.PendingRetirement,
                        fast.ModeKnown << 16 | fast.ModeValue, fast.WrapKnown,
                        fast.cachedAccumulators, precise.cachedAccumulators));
                // A direct, unconditional same-bank JMP/CALL can continue in
                // the native stream without making a one-instruction head.
                // The guest branch still updates its architectural PC and
                // executes the hardware-loop boundary. If that boundary takes
                // a different target it returns through the native link.
                // The next native instruction is fetched from the exact same
                // physical bank, and every accessed word gains a reverse owner.
                int target = unchecked((ushort)(op.Immediate - (backing == 0 ? 0 : 0x8000)));
                bool inlineTarget = op.ExtIndex == 0 && op.Flags == 15 &&
                    (op.Index is O.ASM_JMP or O.ASM_CALL);
                inlineTarget = inlineTarget && target < words.Length &&
                    target != position && !visitedHeads.Contains(target) &&
                    !ownedWords.Contains(target);
                // LOOP looks at the first instruction after its opcode;
                // BLOOP uses its explicit end address when count is zero.
                // If that word belongs to this physical instruction bank,
                // register it as an owned source dependency. A DMA overwrite
                // invalidates the entire native head, including a change in
                // instruction width. Otherwise use the native bus lookup.
                int widthWord = -1;
                if (op.Index is O.ASM_LOOP or O.ASM_LOOPI or O.ASM_IF)
                    widthWord = position + op.Width;
                else if (op.Index is O.ASM_BLOOP or O.ASM_BLOOPI)
                {
                    int baseAddress = backing == 0 ? 0 : 0x8000;
                    int candidate = (int)op.Immediate - baseAddress;
                    if (candidate >= 0 && candidate < words.Length) widthWord = candidate;
                }
                int width = widthWord >= 0 && widthWord < words.Length
                    ? Assembly.WidthTable[words[widthWord]] : 0;
                fast.AheadWordWidth = precise.AheadWordWidth = width;
                if (prefixOpen && PreservesLoopEndpoint(ref op, inlineTarget))
                {
                    int fetched = unchecked((ushort)(pc + op.Width - 1));
                    if (fetched < firstBoundary) firstBoundary = fetched;
                    if (fetched > lastBoundary) lastBoundary = fetched;
                    prefixLength++;
                    if (ends == null || ends[fetched]) skippedChecks++;
                }
                else if (prefixOpen)
                {
                    prefixOpen = false;
                    // This offset is before EmitDSPInstruction's boundary
                    // check for the first unsafe instruction. The prefix's
                    // fused cycles are committed before arriving here.
                    // The prefix joins the fast body here with nothing pending.
                    fast.FlushPendingRetirement();
                    checkedSuffixOffset = fast.Length;
                }
                if (width != 0) ownedWords.Add(widthWord);
                int nativeStart = trace != null ? fast.Length : 0;
                bool firstInstruction = instructions == 0;
                // Only JMP has a compile-time target and does not change
                // hardware stack state. A backward target must already have
                // been decoded and emitted in the same physical bank.
                (int Fast, int Precise, int Ordinal, int FastPending, int Mode, bool Wrap,
                    uint FastAccumulators, uint PreciseAccumulators) localLabel = default;
                bool localJmp = op.ExtIndex == 0 && op.Index == O.ASM_JMP &&
                    emittedLabels.TryGetValue(target, out localLabel);
                // A native backedge executes one DSP clock per guest opcode,
                // including this JMP. Do NOT use the entire scanned head as
                // its budget: a three-op loop in a 256-op head requires three,
                // not 256, DSP clocks for another native iteration.
                int loopCycles = localJmp ? instructions - localLabel.Ordinal + 1 : 0;
                bool observesState = observePreviousInstruction && !conditionalMemoryBoundary;
                uint fastAccumulators = observesState ? 0 : fast.cachedAccumulators;
                uint preciseAccumulators = observesState ? 0 : precise.cachedAccumulators;
                // Each cached register has a fixed architectural identity and
                // always matches its backing. An edge can reuse a label only
                // when it supplies every accumulator that label expects.
                bool fastLocal = localJmp && localLabel.Mode == (fast.ModeKnown << 16 | fast.ModeValue) &&
                    (!localLabel.Wrap || fast.WrapKnown) &&
                    (localLabel.FastAccumulators & ~fastAccumulators) == 0;
                bool idempotent = fastLocal && IdempotentLoop(emittedOps, localLabel.Ordinal, in op, pc, ends);
                fast.SetLocalJmpBackedge(fastLocal ? localLabel.Fast : -1, target, false, loopCycles,
                    fastLocal ? localLabel.FastPending : 0, idempotent);
                precise.SetLocalJmpBackedge(localJmp &&
                    (localLabel.PreciseAccumulators & ~preciseAccumulators) == 0 ? localLabel.Precise : -1,
                    target, true, loopCycles);
                // The native selector already observes host control and guest
                // IRQ state at the first instruction. A straight-line native
                // arithmetic predecessor cannot modify those conditions.
                // Dead SR status: the next instruction (emitted right after
                // this one in the same straight line, with no boundary
                // observation in between) rewrites bits 0..5.
                bool nextKills = false;
                // A conditional instruction ahead reads the status: compute it
                // now. Otherwise an unproven status is left as a lazy record.
                bool readerAhead = false;
                // Only the conditional hardware-event exit at the next boundary
                // observes status: that exit materializes it (lazy status).
                bool eventOnly = HasConditionalMemoryBoundary(ref op) &&
                    (IsDirectDataRamMemory(ref op) || PreservesDSPBoundaryState(ref op));
                {
                    int next = inlineTarget ? target : position + op.Width;
                    bool observeNext = !eventOnly && (HasConditionalMemoryBoundary(ref op) ||
                        (!IsDirectDataRamMemory(ref op) && !PreservesDSPBoundaryState(ref op)));
                    // An observed boundary skips the proof; a conditional
                    // successor still reads the status at once.
                    if (observeNext && (uint)next < (uint)words.Length && next != position)
                    {
                        if (decodedGeneration[next] != compileGeneration)
                        {
                            int nextIndex = Assembly.Fetch(words[next]);
                            ICacheEntry decoded = default;
                            if (nextIndex >= 0 && Assembly.FetchRegs(words, next, nextIndex, &decoded) >= 0)
                            {
                                decodedWork[next] = decoded;
                                decodedGeneration[next] = compileGeneration;
                            }
                        }
                        if (decodedGeneration[next] == compileGeneration) readerAhead = ReadsStatus(ref decodedWork[next]);
                    }
                    // Status can stay dead across register-only instructions
                    // until a full overwrite. Stop at any observer or edge.
                    // A checkpoint may continue in the precise variant, which
                    // can link out before the overwrite: stop there.
                    for (int ahead = 1; !observeNext && ahead <= 8 && instructions + ahead < headLimit &&
                        (instructions + ahead) % CheckpointInterval != 0 &&
                        (uint)next < (uint)words.Length && next != position &&
                        cache[next].cacheValid == 0 && !visitedHeads.Contains(next); ahead++)
                    {
                        if (decodedGeneration[next] != compileGeneration)
                        {
                            int nextIndex = Assembly.Fetch(words[next]);
                            ICacheEntry decoded = default;
                            if (nextIndex < 0 || Assembly.FetchRegs(words, next, nextIndex, &decoded) < 0) break;
                            decodedWork[next] = decoded;
                            decodedGeneration[next] = compileGeneration;
                        }
                        ICacheEntry nextOp = decodedWork[next];
                        if (X64DspEmitter.WritesAllAccumulatorFlags(ref nextOp))
                        {
                            // A memory extension runs before the primary. Its
                            // only exit before the SR overwrite is a fatal bus
                            // error (the run stops); an MMIO event is acted on
                            // at the boundary after this primary.
                            nextKills = true;
                            break;
                        }
                        if (ReadsStatus(ref nextOp))
                        {
                            readerAhead = true;
                            break;
                        }
                        if (nextOp.ExtIndex != 0 ||
                            !PreservesDSPBoundaryState(ref nextOp) || !PreservesLoopEndpoint(ref nextOp, false)) break;
                        bool transparent = nextOp.Index is O.ASM_NOP or O.ASM_NX or O.ASM_CLRP or
                            O.ASM_IAR or O.ASM_DAR or O.ASM_ADDARN or O.ASM_SUBARN or
                            O.ASM_MUL or O.ASM_MULAXH or O.ASM_MULC or O.ASM_MULX or
                            O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX or O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX;
                        if (nextOp.Index is O.ASM_LRI or O.ASM_LRIS) transparent = nextOp.Reg0 != DSP.SR &&
                            nextOp.Reg0 is not (12 or 13 or 14 or 15);
                        if (nextOp.Index == O.ASM_MRR) transparent = nextOp.Reg0 != DSP.SR && nextOp.Reg1 != DSP.SR &&
                            nextOp.Reg0 is not (12 or 13 or 14 or 15) && nextOp.Reg1 is not (12 or 13 or 14 or 15);
                        if (!transparent) break;
                        // The checked body may observe status at a loop end.
                        // A guarded prefix only omits its own checks; do not
                        // extend this proof across an independently checked end.
                        int endPc = ((backing == 0 ? 0 : 0x8000) + next + nextOp.Width - 1) & 0xFFFF;
                        if (ends == null || ends[endPc]) break;
                        next += nextOp.Width;
                    }
                }
                fast.NextOverwritesFlags = nextKills;
                fast.FlagsEventLazy = eventOnly;
                bool record = !nextKills && !readerAhead;
                fast.LazyStatusOk = record;
                // Alternating AC0/AC1 product streams. Stay within the current
                // budget proof and keep each word owned and individually
                // executable in the precise body, including interior entries.
                if (instructions >= productEnd && op.Index == O.ASM_LRRI && op.Reg0 is 28 or 29 &&
                    op.Reg2 is 1 or 2 && fast.WrapKnown && fast.ModeKnown == X64DspEmitter.ModeBits &&
                    (fast.ModeValue & 0x4000) != 0 && ends != null)
                {
                    int available = Math.Min(CheckpointInterval - instructions % CheckpointInterval,
                        Math.Min(headLimit - instructions, words.Length - position));
                    int count = 0;
                    for (; count < available; count++)
                    {
                        int source = position + count;
                        if (ends[pc + count]) break;
                        if (count != 0 && (cache[source].cacheValid != 0 || visitedHeads.Contains(source))) break;
                        if (decodedGeneration[source] != compileGeneration)
                        {
                            int id = Assembly.Fetch(words[source]);
                            ICacheEntry decoded = default;
                            if (id < 0 || Assembly.FetchRegs(words, source, id, &decoded) < 0) break;
                            decodedWork[source] = decoded;
                            decodedGeneration[source] = compileGeneration;
                        }
                        ref ICacheEntry part = ref decodedWork[source];
                        int ac = (int)(op.Reg0 - 28) ^ ((count >> 2) & 1);
                        bool matches = (count & 3) switch
                        {
                            0 => part.Index == O.ASM_LRRI && part.ExtIndex == 0 &&
                                part.Reg0 == 28 + ac && part.Reg2 == op.Reg2,
                            1 => part.Index == O.ASM_LSL16 && part.Reg0 == ac && part.ExtIndex == E.ASM_LS &&
                                part.ExtReg0 == 26 && part.ExtReg1 == 31 - ac,
                            2 => part.Index == O.ASM_MULXAC && part.Reg0 == ac && part.Reg1 == 26 &&
                                part.Reg2 == 25 && (part.Flags & 3) == 2 && part.ExtIndex == E.ASM_S &&
                                part.ExtReg1 == 29 - ac && part.ExtReg2 == 3,
                            _ => part.Index == O.ASM_ASR16 && part.Reg0 == ac && part.ExtIndex == E.ASM_L &&
                                part.ExtReg0 == 31 - ac && part.ExtReg2 == op.Reg2
                        };
                        if (!matches || part.Width != 1) break;
                    }
                    if (count >= 8)
                    {
                        precise.cachedAccumulators = 0;
                        int groups = count / 4;
                        fast.EmitProductStream(position, (int)op.Reg2, (int)op.Reg0 - 28, groups,
                            observePreviousInstruction, conditionalMemoryBoundary, firstInstruction,
                            productChecks, precise.Length);
                        productEnd = instructions + groups * 4;
                    }
                }
                bool branch = false;
                bool fastValid = instructions < productEnd || fast.EmitDSPInstruction(ref op, pc, position, backing,
                    true, observePreviousInstruction, conditionalMemoryBoundary, firstInstruction, inlineTarget, out branch);
                bool preciseValid = precise.EmitDSPInstruction(ref op, pc, position, backing, false,
                    observePreviousInstruction, conditionalMemoryBoundary, firstInstruction, inlineTarget, out bool preciseBranch);
                if (!fastValid || !preciseValid)
                {
                    cpu.LastError = $"DSP native opcode unavailable (-2) at 0x{pc:X4}: " +
                        $"0x{words[position]:X4} ({Assembly.Instructions[index].Name}).";
                    state->Error = DSP.HardwareUnavailable;
                    return 0;
                }
                if (branch != preciseBranch)
                {
                    state->Error = DSP.HardwareUnavailable;
                    cpu.LastError = $"DSP native block variants disagree at 0x{pc:X4}.";
                    return 0;
                }
                emittedOps.Add((op, pc, position, observePreviousInstruction, conditionalMemoryBoundary,
                    firstInstruction, inlineTarget, width, branch));
                emittedFlagKills.Add((nextKills, eventOnly, record));
                if (trace != null)
                    trace.Add(new TraceInstruction(pc, op.Raw0, op.Raw1, op.Width, op.Index,
                        op.ExtIndex, nativeStart, fast.Length - nativeStart));
                // This is a compile-time property, never a runtime opcode
                // callback. Every opcode outside this explicit side-effect-
                // free set retains full instruction-boundary observation.
                // Only MMIO needs the expensive full boundary observer for
                // ordinary data-bus loads/stores. Direct RAM/DROM does not.
                conditionalMemoryBoundary = HasConditionalMemoryBoundary(ref op);
                observePreviousInstruction = conditionalMemoryBoundary ||
                    (!IsDirectDataRamMemory(ref op) && !PreservesDSPBoundaryState(ref op));
                for (int offset = 0; offset < op.Width; offset++)
                    ownedWords.Add(position + offset);
                position = inlineTarget ? target : position + op.Width;
                instructions++;
                if (branch) { terminated = true; break; }
            }
            if (instructions == 0) { state->Error = DSP.HardwareUnavailable; return 0; }
            if (!terminated)
            {
                fast.EmitNativeLink();
                precise.EmitNativeLink();
            }
            fast.FinalizeNativeLinks();
            precise.FinalizeNativeLinks();
            ReadOnlySpan<byte> fastCode = fast.Code;
            ReadOnlySpan<byte> preciseCode = precise.Code;
            // A single-instruction head can have identical fast and precise
            // bodies. Keep one copy; both selector entries address that body.
            bool sharedBody = fastCode.SequenceEqual(preciseCode);
            ReadOnlySpan<byte> optimized = default;
            ReadOnlySpan<byte> gate = default;
            if (skippedChecks >= 3)
            {
                // Emit only a prefix the entry gate can actually select. The
                // decoded ops and status proofs already belong to this head.
                X64DspEmitter loopGuarded = new(guardedEmission)
                {
                    ModeKnown = X64DspEmitter.ModeBits, ModeValue = mode, WrapKnown = wrap,
                    OmitHardwareLoopChecks = true, AggregateRetirement = true, LazyStatusHooks = true
                };
                for (int i = 0; i < prefixLength; i++)
                {
                    var instruction = emittedOps[i];
                    var flags = emittedFlagKills[i];
                    loopGuarded.AheadWordWidth = instruction.Ahead;
                    loopGuarded.SetLocalJmpBackedge(-1, -1, false, 0);
                    loopGuarded.NextOverwritesFlags = flags.Kill;
                    loopGuarded.FlagsEventLazy = flags.Lazy;
                    loopGuarded.LazyStatusOk = flags.Record;
                    if (!loopGuarded.EmitDSPInstruction(ref instruction.Op, instruction.Pc, instruction.Position,
                        backing, true, instruction.Observe, instruction.Conditional, instruction.First,
                        instruction.Inline, out bool terminal) || terminal != instruction.Branch)
                    {
                        state->Error = DSP.HardwareUnavailable;
                        cpu.LastError = $"DSP native loop prefix disagrees at 0x{instruction.Pc:X4}.";
                        return 0;
                    }

                    // Keep the fast body's exact segment boundaries, including
                    // a checkpoint immediately before the checked suffix.
                    if ((i + 1) % CheckpointInterval == 0 && guardedCheckpoints.Count < fastCheckpoints.Count)
                    {
                        int site = loopGuarded.EmitBudgetCheckpoint(CheckpointInterval);
                        int preciseAt = fastCheckpoints[guardedCheckpoints.Count].PreciseOffset;
                        guardedCheckpoints.Add((site, preciseAt));
                    }
                }
                if (!prefixOpen) guardedPrefixExit = loopGuarded.EmitGuardedPrefixExit();
                else if (!terminated) loopGuarded.EmitNativeLink();
                loopGuarded.FinalizeNativeLinks();
                optimized = loopGuarded.Code;

                X64DspEmitter guard = new(guardEmission);
                guard.Load16(0, 12, 14 * 2);
                guard.CmpImm(0, firstBoundary);
                int below = guard.Jcc(2);
                guard.CmpImm(0, lastBoundary);
                int above = guard.Jcc(7);
                int useChecked = guard.Jmp();
                guard.Patch(below, guard.Length);
                guard.Patch(above, guard.Length);
                guard.Inc64Memory(3, OffsetGuardedEntryCount);
                guard.Patch(useChecked, guard.Length + optimized.Length);
                gate = guard.Code;
            }
            byte[]? loopCode = EmitLoopSpecializedHead(cpu, backing, head, emittedOps, emittedFlagKills);

            X64DspEmitter modeGate = new(modeEmission);
            int generic = -1;
            int genericWrap = -1;
            if (!sharedBody || !optimized.IsEmpty || loopCode != null)
            {
                modeGate.Load16(0, 12, DSP.SR * 2);
                modeGate.AndImm(0, X64DspEmitter.ModeBits);
                modeGate.CmpImm(0, mode);
                generic = modeGate.Jcc(5);
                if (wrap)
                {
                    modeGate.Cmp64MinusOneMemory(12, 8 * 2);
                    genericWrap = modeGate.Jcc(5);
                }
            }
            int loopOffset = modeGate.Length;
            int guardOffset = loopOffset + (loopCode?.Length ?? 0);
            int optimizedOffset = guardOffset + gate.Length;
            int fastOffset = optimizedOffset + optimized.Length;
            int preciseOffset = sharedBody ? fastOffset : fastOffset + fastCode.Length;
            if (generic >= 0) modeGate.Patch(generic, preciseOffset);
            if (genericWrap >= 0) modeGate.Patch(genericWrap, preciseOffset);
            ReadOnlySpan<byte> gateBytes = modeGate.Code;

            // Assemble once into reusable host storage. Relative branches inside
            // each variant remain unchanged when copied to the executable arena.
            int codeLength = preciseOffset + preciseCode.Length;
            if (headEmission.Length < codeLength)
                Array.Resize(ref headEmission, codeLength);
            Span<byte> code = headEmission.AsSpan(0, codeLength);
            gateBytes.CopyTo(code);
            if (loopCode != null) loopCode.CopyTo(code.Slice(loopOffset));
            gate.CopyTo(code.Slice(guardOffset));
            optimized.CopyTo(code.Slice(optimizedOffset));
            fastCode.CopyTo(code.Slice(fastOffset));
            preciseCode.CopyTo(code.Slice(preciseOffset));
            if (skippedChecks >= 3 && guardedPrefixExit >= 0)
            {
                int source = optimizedOffset + guardedPrefixExit;
                int target = fastOffset + checkedSuffixOffset;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                    code.Slice(source), target - source - 4);
            }
            fastCheckpoints.AddRange(productChecks);
            foreach (var (site, at) in fastCheckpoints)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                    code.Slice(fastOffset + site), preciseOffset + at - (fastOffset + site) - 4);
            if (!optimized.IsEmpty)
                foreach (var (site, at) in guardedCheckpoints)
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                        code.Slice(optimizedOffset + site), preciseOffset + at - (optimizedOffset + site) - 4);
            nint entry = AllocateBlock(code);
            if (entry == 0)
            {
                cpu.LastError = "DSP native executable code allocation failed.";
                state->Error = DSP.HardwareUnavailable;
                return 0;
            }

            // Publish only AFTER the full block has been compiled into native
            // executable code. Every physical word carries its own reverse
            // references to the cache head; heads contain NO owned-word list.
            foreach (int word in ownedWords)
            {
                AddOwner(cache, word, head);
                cache[word].pageMayHoldCode = 1;
            }
            // Decoder fields on an instruction entry are owned by FetchRegs;
            // publication changes only native head fields.
            cache[head].nativeEntry = entry;
            // Budget the fast entry needs: its first checkpoint segment.
            cache[head].nativeCount = Math.Min(instructions, CheckpointInterval);
            cache[head].nativeSlowOffset = preciseOffset;
            cache[head].isBlockHead = 1;
            cache[head].cacheValid = 1;
            // Report the actual checked native head (not mutually exclusive
            // fast + precise code added together).
            // The reported fast head includes its mode gate.
            if (trace != null)
            {
                for (int i = 0; i < trace.Count; i++)
                    trace[i] = trace[i] with { NativeOffset = trace[i].NativeOffset + gateBytes.Length };
                byte[] reported = new byte[gateBytes.Length + fastCode.Length];
                gateBytes.CopyTo(reported);
                fastCode.CopyTo(reported.AsSpan(gateBytes.Length));
                fastCode = reported;
            }
            if (trace != null) WriteBlockTrace(backing, head, trace, fastCode,
                skippedChecks >= 3 ? skippedChecks : 0,
                skippedChecks >= 3 ? optimized.ToArray() : null,
                code.Length,
                Gekko.JITx86_Gekko.X64InstructionDecoder.CountInstructions(code, code.Length));
            return entry;
        }
    }
}
