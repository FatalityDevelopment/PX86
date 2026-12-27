using System;
using Assembly = PX86.DSP16;
using E = PX86.DSP16.ExtensionOpIndexes;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    // A DSP program waits for its next task in a loop that only reads: data RAM and the
    // mailboxes change between slices, never inside one. Once the registers, the stacks and
    // the PC return to where they were, every further turn repeats the last one, so a slice
    // that starts anywhere in such a turn has a known end.
    public static unsafe partial class JITx86_DSP
    {
        private const int IdleTurnCount = 8, IdleTurnSteps = 64, IdleSearchSteps = 160, IdleReads = 8,
            IdleSampleInterval = 32, IdleRetryInterval = 8;
        private const int IdleStateBytes = 64 + 64 + 4 + 8;

        private sealed class IdleTurn
        {
            public int Length, ReadCount;
            public uint Status;             // every SR bit set anywhere in the turn
            public long Used;
            public readonly byte[] States = new byte[IdleTurnSteps * IdleStateBytes];
            public readonly ulong[] Places = new ulong[IdleTurnSteps];      // the PC part of every state
            public readonly nint[] Reads = new nint[IdleReads];
            public readonly ushort[] Values = new ushort[IdleReads];
            public Span<byte> State(int step) => States.AsSpan(step * IdleStateBytes, IdleStateBytes);
        }
        private static readonly IdleTurn[] idleTurns = NewIdleTurns();
        private static readonly byte[] idleWords = new byte[2 * 4096], idleSample = new byte[IdleStateBytes];
        private static int idleSampleAge, idleRetry;
        private static bool idleKnown;
        private static long idleClock;

        private static IdleTurn[] NewIdleTurns()
        {
            var turns = new IdleTurn[IdleTurnCount];
            for (int i = 0; i < turns.Length; i++) turns[i] = new IdleTurn();
            return turns;
        }

        private static void ClearIdleTurns()
        {
            idleSample.AsSpan().Clear();
            idleSampleAge = idleRetry = 0;
            if (!idleKnown) return;
            idleKnown = false;
            foreach (IdleTurn turn in idleTurns) turn.Length = 0;
            idleWords.AsSpan().Clear();
        }

        private static void ReadIdleState(DSP cpu, Span<byte> state)
        {
            new ReadOnlySpan<byte>(cpu.R, 64).CopyTo(state);
            new ReadOnlySpan<byte>((void*)cpu.nativeState->Stacks, 64).CopyTo(state.Slice(64));
            new ReadOnlySpan<byte>((void*)cpu.nativeState->StackDepth, 4).CopyTo(state.Slice(128));
            new ReadOnlySpan<byte>(cpu.runState, 8).CopyTo(state.Slice(132));
        }
        private static void WriteIdleState(DSP cpu, ReadOnlySpan<byte> state)
        {
            state.Slice(0, 64).CopyTo(new Span<byte>(cpu.R, 64));
            state.Slice(64, 64).CopyTo(new Span<byte>((void*)cpu.nativeState->Stacks, 64));
            state.Slice(128, 4).CopyTo(new Span<byte>((void*)cpu.nativeState->StackDepth, 4));
            state.Slice(132, 8).CopyTo(new Span<byte>(cpu.runState, 8));
        }
        private static bool IsIdleState(DSP cpu, ReadOnlySpan<byte> state) =>
            *(ulong*)cpu.runState == BitConverter.ToUInt64(state.Slice(132)) &&
            new ReadOnlySpan<byte>(cpu.R, 64).SequenceEqual(state.Slice(0, 64)) &&
            new ReadOnlySpan<byte>((void*)cpu.nativeState->Stacks, 64).SequenceEqual(state.Slice(64, 64)) &&
            new ReadOnlySpan<byte>((void*)cpu.nativeState->StackDepth, 4).SequenceEqual(state.Slice(128, 4));

        private static bool InterruptDue(DSP cpu, uint status)
        {
            uint control = RAM.HW_REGS[HWController.DSPInterface.CONTROL];
            return (control & 4) != 0 || ((control & 2) != 0 && (status & 0x800) != 0) ||
                (cpu.runState->PendingExceptions != 0 && (status & 0x200) != 0);
        }

        // The cycles of this slice that are done when it returns, or an error.
        internal static long RunIdleTurns(DSP cpu, long cycles)
        {
            DSP.RuntimeState* state = cpu.runState;
            if (cpu.BreakpointCount != 0 || (uint)state->BackingIndex > 1 || state->GlobalIndex >= 4096) return 0;
            if (idleWords[(state->BackingIndex << 12) + state->GlobalIndex] != 0)
            {
                ulong place = *(ulong*)state;
                for (int i = 0; i < IdleTurnCount; i++)
                {
                    IdleTurn turn = idleTurns[i];
                    Span<ulong> places = turn.Places.AsSpan(0, turn.Length);
                    for (int step = 0; step < places.Length; step++)
                        if (places[step] == place && IsIdleState(cpu, turn.State(step)))
                        {
                            if (!TurnRepeats(cpu, turn)) break;
                            // The turn it waits in now is the first one to try.
                            for (; i > 0; i--) idleTurns[i] = idleTurns[i - 1];
                            idleTurns[0] = turn;
                            FinishTurns(cpu, turn, step, cycles);
                            return cycles;
                        }
                }
                if (idleRetry > 0) idleRetry--;
                else return FindIdleTurn(cpu, cycles);
                return 0;
            }
            if (IsIdleState(cpu, idleSample)) return FindIdleTurn(cpu, cycles);
            if (++idleSampleAge >= IdleSampleInterval)
            {
                idleSampleAge = 0;
                ReadIdleState(cpu, idleSample);
            }
            return 0;
        }

        private static bool TurnRepeats(DSP cpu, IdleTurn turn)
        {
            if (InterruptDue(cpu, turn.Status)) return false;
            for (int i = 0; i < turn.ReadCount; i++)
                if (*(ushort*)turn.Reads[i] != turn.Values[i]) return false;
            return true;
        }

        private static void FinishTurns(DSP cpu, IdleTurn turn, int step, long cycles)
        {
            turn.Used = ++idleClock;
            WriteIdleState(cpu, turn.State((int)((step + cycles) % turn.Length)));
            cpu.runState->Cycles += (ulong)cycles;
        }

        // Runs the slice one instruction at a time until a state returns.
        private static long FindIdleTurn(DSP cpu, long cycles)
        {
            IdleTurn turn = idleTurns[0];
            foreach (IdleTurn other in idleTurns)
                if (other.Length == 0) { turn = other; break; }
                else if (other.Used < turn.Used) turn = other;
            turn.Length = turn.ReadCount = 0;
            turn.Status = 0;
            ulong misses = cpu.runState->DecodeMisses;
            int length = 0, longest = 8;
            long ran = 0;
            bool found = false;
            ReadIdleState(cpu, turn.State(0));
            for (; ran < cycles && ran < IdleSearchSteps; ran++)
            {
                turn.Status |= cpu.R[DSP.SR];
                if (InterruptDue(cpu, turn.Status) || !OnlyReads(cpu, turn)) break;
                long result = cpu.RunX(1);
                if (result != 1) { cpu.runState->DecodeMisses = misses; return result < 0 ? result : ran; }
                if (IsIdleState(cpu, turn.State(0))) { ran++; length++; found = true; break; }
                // The steps so far may only lead into the turn: search on from here.
                if (++length == longest)
                {
                    if (longest < IdleTurnSteps) longest *= 2;
                    length = turn.ReadCount = 0;
                    turn.Status = 0;
                }
                ReadIdleState(cpu, turn.State(length));
            }
            cpu.runState->DecodeMisses = misses;
            idleRetry = found ? 0 : IdleRetryInterval;
            if (found) turn.Length = length;
            idleWords.AsSpan().Clear();
            idleKnown = false;
            foreach (IdleTurn known in idleTurns)
                for (int step = 0; step < known.Length; step++)
                {
                    ReadOnlySpan<byte> at = known.State(step).Slice(132);
                    known.Places[step] = BitConverter.ToUInt64(at);
                    idleWords[(BitConverter.ToInt32(at.Slice(4)) << 12) + BitConverter.ToUInt16(at)] = 1;
                    idleKnown = true;
                }
            if (!found) return ran;
            FinishTurns(cpu, turn, 0, cycles - ran);
            return cycles;
        }

        // The next instruction changes nothing but registers and stacks. A word it reads is noted.
        private static bool OnlyReads(DSP cpu, IdleTurn turn)
        {
            int backing = cpu.runState->BackingIndex, position = cpu.runState->GlobalIndex;
            if ((uint)backing > 1 || position >= 4096) return false;
            ushort[] words = cpu.tlb.dspBackings[backing];
            int index = Assembly.Fetch(words[position]);
            ICacheEntry op = default;
            if (index < 0 || Assembly.FetchRegs(words, position, index, &op) < 0) return false;
            if (op.ExtIndex is not (0 or E.ASM_DR or E.ASM_IR or E.ASM_NR or E.ASM_MV)) return false;
            ushort address;
            switch (op.Index)
            {
                case O.ASM_HALT:
                case O.ASM_SR: case O.ASM_SRS: case O.ASM_SRSH: case O.ASM_SI:
                case O.ASM_SRR: case O.ASM_SRRD: case O.ASM_SRRI: case O.ASM_SRRN:
                    return false;
                case O.ASM_LR: address = op.Immediate; break;
                case O.ASM_LRS: address = (ushort)((cpu.R[DSP.CR] << 8) | op.Immediate); break;
                case O.ASM_LRR: case O.ASM_LRRD: case O.ASM_LRRI: case O.ASM_LRRN: address = cpu.R[op.Reg2]; break;
                default: return true;
            }
            ref TLB.MapEntry entry = ref cpu.tlb.dspDataMapPointer[address >> 8];
            if (entry.mem16 == null) return false;
            ushort* word;
            if (entry.ramType != TLB.RAM_TYPE_HW) word = entry.mem16 + (address - entry.vBase);
            else
            {
                ushort* registers = (ushort*)cpu.nativeState->HWRegisters;
                switch (address)
                {
                    case 0xFFFC: word = registers + HWController.DSPInterface.MAIL_TO_CPU * 2 + 1; break;
                    case 0xFFFD: word = registers + HWController.DSPInterface.MAIL_TO_CPU * 2; break;
                    case 0xFFFE: word = registers + HWController.DSPInterface.MAIL_TO_DSP * 2 + 1; break;
                    default: return false;
                }
            }
            if (turn.Reads.AsSpan(0, turn.ReadCount).Contains((nint)word)) return true;
            if (turn.ReadCount == IdleReads) return false;
            turn.Reads[turn.ReadCount] = (nint)word;
            turn.Values[turn.ReadCount++] = *word;
            return true;
        }
    }
}
