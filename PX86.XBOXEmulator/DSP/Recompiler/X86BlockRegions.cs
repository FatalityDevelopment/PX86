using static PX86.DSP56300;
using O = PX86.DSP56300.OpIndexes;
using ICacheEntry = PX86.DSP56300.ICacheEntry;
using X = PX86.XBOXEmulator.DSP.X64DSPEmitter;

namespace PX86.XBOXEmulator.DSP;

public sealed unsafe partial class DSP
{
    private readonly byte[] modeMisses = new byte[4096];
    private readonly long[] entryVersions = new long[4096];

    private static partial class JITx86_DSP56300
    {
        // Scaling, saturation and rounding bits of SR.
        private const uint ModeBits = 0x300C00;
        private const int ModeMissLimit = 3, Word = 0xFFFFFF;

        // Runs of instructions that keep their registers in host registers.
        // Accumulators are held as value << 8, so 56-bit overflow is the host
        // overflow flag; X0-Y1 sign-extended; R and N as stored. Modes and
        // linear addressing are checked once, at the block's entry.
        // RAX, RCX and RDX are scratch.
        internal sealed class RegionEmitter
        {
            private const int Keys = 22, KeyX0 = 2, KeyR0 = 6, KeyN0 = 14;
            private const int Move = 0x8B, Store = 0x89, Add = 0x03, Sub = 0x2B, Compare = 0x3B, Or = 0x0B, And = 0x23, Test = 0x85, Lea = 0x8D, Multiply = 0x1AF;
            private const int Overflow = 0, Below = 2, AboveEqual = 3, Equal = 4, NotEqual = 5, Sign = 8, NotSign = 9, Less = 12;

            private readonly DSP dsp;
            private readonly X e;
            private readonly List<DecodedOp> ops;
            private byte[] liveOut = [];
            private uint mode;
            private readonly bool[] linear = new bool[8];
            private readonly List<Exit> edges, sideExits;
            private readonly List<Stub> stubs = new(TraceLimit * 4);

            private readonly int[] uses = new int[Keys], range = new int[2];
            // One set per run: the stubs are emitted after the last one.
            private readonly int[][] hostSets = new int[TraceLimit + 2][];
            private readonly int[] before = new int[Keys], pool = new int[7];
            private int hostSet;
            private int[] host = [];
            private uint loaded, dirty, written;
            private bool usesY, borrowedY, looping, fused;
            private int at, regionEnd;
            // Accumulators each instruction of the run writes, from the first pass.
            private readonly byte[] changes = new byte[TraceLimit];
            // In a loop, N, Z, U and E of the held accumulator that are only
            // needed after the last turn are written on the ways out.
            private int waiting = -1, waitingCodes;
            private bool leaves;

            internal bool UsesModes { get; private set; }
            internal int UsedLinear { get; private set; }
            internal bool LoopForm { get; private set; }
            internal bool UsesDeadFlags { get; private set; }

            internal RegionEmitter(DSP dsp, X e, List<DecodedOp> ops, List<Exit> edges, List<Exit> sideExits)
            {
                this.dsp = dsp; this.e = e; this.ops = ops; this.edges = edges; this.sideExits = sideExits;
                for (int i = 0; i < hostSets.Length; i++) hostSets[i] = new int[Keys];
            }

            internal void Start(byte[] liveOut, ulong writtenRegisters)
            {
                this.liveOut = liveOut; stubs.Clear(); hostSet = 0;
                UsesModes = LoopForm = UsesDeadFlags = false; UsedLinear = 0;
                waitingCodes = 0; borrowedY = looping = false;
                mode = dsp.Reg[SR] & ModeBits;
                for (int i = 0; i < 8; i++) linear[i] = dsp.Reg[M0 + i] == Word && (writtenRegisters >> (M0 + i) & 1) == 0;
            }

            private bool Saturating => (mode & 0x100000) != 0;
            private uint PC => ops[at].PC;
            private int Live(int kill)
            {
                int live = liveOut[PC] & kill;
                UsesDeadFlags |= live != kill;
                return live;
            }

            private static int Key(uint reg) => reg switch
            {
                A => 0, B => 1, >= X0 and <= Y1 => (int)reg - X0 + KeyX0,
                >= R0 and < R0 + 8 => (int)reg - R0 + KeyR0, >= N0 and < N0 + 8 => (int)reg - N0 + KeyN0, _ => -1
            };
            private static int Offset(int key) => (key < KeyR0 ? key - KeyX0 + X0 : key < KeyN0 ? key - KeyR0 + R0 : key - KeyN0 + N0) * 4;
            private static bool IsWord(int key) => key is >= KeyX0 and < KeyR0;
            private static bool IsPart(uint reg) => reg is >= A0 and <= B1;

            // Emits the run that starts at start; returns the first instruction
            // after it. loopKind: 0 none, 1 DO, 2 REP of this one instruction.
            internal int Emit(int start, int loopKind, int count, int lastPC)
            {
                var mark = e.Mark();
                int edgeCount = edges.Count, exitCount = sideExits.Count, stubCount = stubs.Count;
                Array.Clear(uses); host = hostSets[0]; Array.Fill(host, -1); host[0] = X.R15; host[1] = X.RDI;
                usesY = false; written = 0; borrowedY = looping = false; regionEnd = ops.Count;
                Begin();
                int end = start;
                bool modes = UsesModes; int used = UsedLinear;
                while (end < ops.Count)
                {
                    at = end;
                    var instruction = e.Mark();
                    var keep = (loaded, dirty, written, usesY, UsesModes, UsedLinear);
                    uses.CopyTo(before, 0);
                    written = 0;
                    bool supported = Instruction();
                    changes[end] = (byte)(written & 3); written |= keep.written;
                    if (!supported)
                    {
                        e.Rollback(instruction); before.CopyTo(uses, 0);
                        (loaded, dirty, written, usesY, UsesModes, UsedLinear) = keep;
                        break;
                    }
                    end++;
                }
                e.Rollback(mark);
                edges.RemoveRange(edgeCount, edges.Count - edgeCount);
                sideExits.RemoveRange(exitCount, sideExits.Count - exitCount);
                stubs.RemoveRange(stubCount, stubs.Count - stubCount);
                if (end == start) return start;
                looping = loopKind != 0 && start == 0 && end == ops.Count;
                Allocate();
                regionEnd = end;
                Begin();
                int top = 0;
                if (looping)
                {
                    for (int k = 0; k < Keys; k++) if (host[k] >= 0 && uses[k] != 0) Load(k);
                    dirty = written;
                    top = e.Here;
                }
                for (at = start; at < end; at++)
                {
                    if (waiting >= 0 && (changes[at] >> waiting & 1) != 0) WaitingCodes();
                    Instruction();
                }
                at = end - 1;
                if (looping)
                {
                    LoopForm = loopKind == 1;
                    if (loopKind == 1) LoopEdge(count, top); else RepeatEdge(lastPC, top);
                }
                WaitingCodes();
                Flush();
                e.InvalidateAccumulators();
                return end;
            }

            internal void EmitStubs() { for (int i = 0; i < stubs.Count; i++) EmitStub(stubs[i]); }

            private void Begin() { loaded = dirty = 0; range[0] = range[1] = 56; fused = leaves = false; waiting = -1; }

            private void Allocate()
            {
                host = hostSets[++hostSet]; Array.Fill(host, -1);
                pool[0] = X.R15; pool[1] = X.RDI; pool[2] = X.R8; pool[3] = X.R9; pool[4] = X.R10; pool[5] = X.R11; pool[6] = X.RSI;
                int available = usesY ? 6 : 7;
                int next = 0;
                for (int k = 0; k < 2; k++) if (uses[k] != 0) host[k] = pool[next++];
                while (next < available)
                {
                    int best = -1;
                    for (int k = 2; k < Keys; k++)
                        if (host[k] < 0 && uses[k] >= (looping ? 1 : 2) && (best < 0 || uses[k] > uses[best])) best = k;
                    if (best < 0) break;
                    if (pool[next] == X.RSI) borrowedY = true;
                    host[best] = pool[next++];
                }
            }

            private void LoopEdge(int count, int top)
            {
                e.OpImm(7, X.R14, count * 2, false); int shortSlice = e.BranchIf(Less);
                e.OpMemImm(7, X.R12, LC * 4, 2); int last = e.BranchIf(Below);
                e.OpImm(5, X.R14, count, false);
                e.OpMemImm(5, X.R12, LC * 4, 1);
                e.Patch(e.Branch(), top);
                e.Patch(shortSlice); e.Patch(last);
            }

            private void RepeatEdge(int pc, int top)
            {
                e.OpImm(7, X.R14, 2, false); int shortSlice = e.BranchIf(Less);
                e.OpMemImm(7, X.R13, 4, pc); int other = e.BranchIf(NotEqual);
                e.OpMem(Move, X.RAX, X.R13, 8);
                e.OpImm(7, X.RAX, 2, false); int last = e.BranchIf(Below);
                e.OpImm(5, X.RAX, 1, false); e.OpMem(Store, X.RAX, X.R13, 8);
                e.OpImm(4, X.RAX, Word, false); e.OpMem(Store, X.RAX, X.R12, LC * 4);
                e.OpImm(5, X.R14, 1, false);
                e.Patch(e.Branch(), top);
                e.Patch(shortSlice); e.Patch(other); e.Patch(last);
            }

            // Modes, linear registers and loop state this block was built for.
            internal void EmitGuard(uint head, uint lastEnd, List<int> misses)
            {
                if (LoopForm)
                {
                    if (ops.Count == 1) { e.OpMemImm(7, X.R13, 8, 0); misses.Add(e.BranchIf(NotEqual)); }
                    e.OpMem(Move, X.RAX, X.R12, SR * 4);
                    e.OpImm(4, X.RAX, (int)(ModeBits | 0x18000), false);
                    e.OpImm(7, X.RAX, (int)(mode | 0x8000), false); misses.Add(e.BranchIf(NotEqual));
                    e.OpMemImm(7, X.R12, LA * 4, (int)lastEnd); misses.Add(e.BranchIf(NotEqual));
                    e.OpMem(Move, X.RAX, X.R13, 32);
                    e.OpMem(Move, X.RDX, X.RBX, 0x30, true);
                    e.OpIndexed(0x81, 7, X.RDX); e.Raw32((int)head); misses.Add(e.BranchIf(NotEqual));
                }
                else if (UsesModes)
                {
                    if (mode == 0) e.TestMemImm(X.R12, SR * 4, (int)ModeBits);
                    else
                    {
                        e.OpMem(Move, X.RAX, X.R12, SR * 4);
                        e.OpImm(4, X.RAX, (int)ModeBits, false); e.OpImm(7, X.RAX, (int)mode, false);
                    }
                    misses.Add(e.BranchIf(NotEqual));
                }
                for (int i = 0; i < 8; i++)
                    if ((UsedLinear >> i & 1) != 0) { e.OpMemImm(7, X.R12, (M0 + i) * 4, Word); misses.Add(e.BranchIf(NotEqual)); }
            }

            private void Load(int k)
            {
                if ((loaded >> k & 1) != 0) return;
                loaded |= 1u << k;
                int h = host[k];
                if (k < 2)
                {
                    e.OpMem(Move, h, X.R12, (A2 + k) * 4); e.Shift(4, h, 24);
                    e.OpMem(Move, X.RAX, X.R12, (A1 + k) * 4); e.Op(Or, h, X.RAX); e.Shift(4, h, 24);
                    e.OpMem(Move, X.RAX, X.R12, (A0 + k) * 4); e.Op(Or, h, X.RAX); e.Shift(4, h, 8);
                }
                else LoadWord(k, h);
            }
            private void LoadWord(int k, int target)
            {
                e.OpMem(Move, target, X.R12, Offset(k));
                if (IsWord(k)) { e.Shift(4, target, 40); e.Shift(7, target, 40); }
            }
            private void Flush()
            {
                for (int k = 0; k < Keys; k++)
                {
                    if ((dirty >> k & 1) == 0 || host[k] < 0) continue;
                    int h = host[k];
                    if (k < 2)
                    {
                        e.Op(Move, X.RAX, h, false); e.Shift(5, X.RAX, 8, false); e.OpMem(Store, X.RAX, X.R12, (A0 + k) * 4);
                        e.Op(Move, X.RAX, h); e.Shift(5, X.RAX, 32);
                        e.Op(Move, X.RCX, X.RAX, false); e.OpImm(4, X.RCX, Word, false); e.OpMem(Store, X.RCX, X.R12, (A1 + k) * 4);
                        e.Shift(5, X.RAX, 24, false); e.OpMem(Store, X.RAX, X.R12, (A2 + k) * 4);
                    }
                    else if (IsWord(k))
                    { e.Op(Move, X.RAX, h, false); e.OpImm(4, X.RAX, Word, false); e.OpMem(Store, X.RAX, X.R12, Offset(k)); }
                    else e.OpMem(Store, h, X.R12, Offset(k));
                }
                if (borrowedY) e.OpMem(Move, X.RSI, X.RBX, 0x18, true);
            }
            // Code for a rare case, after the block, with this run's registers.
            private enum StubKind : byte { Limit, LimitWord, Wrapped, OutOfRange, Compare, Tie, Read, Write, Round, Leave }
            private struct Stub
            {
                public StubKind Kind;
                public bool Borrowed;
                public int[] Hosts;
                public int Site, Back, Register, Source, Codes;
                public long High, Low;
                // Memory accesses
                public Place Place;
                public int Limit, Next, Fault, Key;
                public uint Loaded;
                // Rounding
                public int Sum, Done;
                // Leaving the run
                public uint Dirty;
                public int Waiting, WaitingCodes, Count;
                public DecodedOp Op;
            }
            private void Later(Stub stub)
            {
                stub.Hosts = host; stub.Borrowed = borrowedY;
                stubs.Add(stub);
            }
            // Leaves the run from a stub with the registers as they are here.
            private void Leaving(ref Stub stub)
            {
                stub.Dirty = dirty; stub.Waiting = waiting; stub.WaitingCodes = waitingCodes; stub.Op = ops[at]; stub.Count = at + 1;
                leaves = true;
            }
            private void Leave(in Stub stub)
            {
                if (stub.Waiting >= 0) ValueCodes(host[stub.Waiting], stub.WaitingCodes);
                dirty = stub.Dirty; Flush();
            }
            private void EmitStub(in Stub s)
            {
                host = s.Hosts; borrowedY = s.Borrowed;
                int h = s.Register;
                if (s.Kind != StubKind.Round) e.Patch(s.Site);
                switch (s.Kind)
                {
                    case StubKind.Limit: SetLimit(s.Codes); break;
                    case StubKind.LimitWord:
                        SetLimit();
                        e.Op(Test, X.RCX, X.RCX, false);
                        e.MoveImm(X.RCX, 0x7FFFFF);
                        int positive = e.BranchIf(NotSign);
                        e.MoveImm(X.RCX, 0xFF800000);
                        e.Patch(positive);
                        break;
                    // The wrapped sign is the opposite of the true one.
                    case StubKind.Wrapped: case StubKind.OutOfRange:
                        SetLimit(s.Codes); e.Op(Test, h, h); e.MoveImm(h, s.High);
                        int kept = e.BranchIf(s.Kind == StubKind.Wrapped ? Sign : NotSign); e.MoveImm(h, s.Low); e.Patch(kept);
                        break;
                    case StubKind.Compare: SetLimit(); e.Op(Compare, h, s.Source); break;
                    case StubKind.Tie: e.ClearBit(h, 32); break;
                    case StubKind.Read:
                        if (s.Place.Mode == Displaced) e.OpImm(4, X.RAX, Word, false);
                        if (s.Place.Space == 0) e.ReadX(s.Limit, dsp.mixLength, s.Next, s.Fault); else e.ReadMemY(s.Limit, s.Fault);
                        e.Op(Move, h, X.RAX, false);
                        if (host[s.Key] >= 0) FinishWord(s.Key);
                        break;
                    case StubKind.Write:
                        if (s.Place.Mode == Displaced) e.OpImm(4, X.RAX, Word, false);
                        e.OpMem(Store, X.RCX, X.RSP, 40);
                        if (s.Place.Space == 0) e.WriteX(s.Limit, dsp.mixLength, 40, s.Next, s.Fault); else e.WriteMemY(s.Limit, 40, s.Fault);
                        loaded = s.Loaded;
                        Update(s.Place, false);
                        if (s.Place.Space != 0) break;
                        e.OpMemImm(7, X.RBX, 0x6C, 0);
                        e.Patch(e.BranchIf(Equal), s.Back);
                        Leave(s);
                        edges.Add(new(s.Count, s.Op.PC, s.Op.End, e.Branch(), s.Op.Next));
                        return;
                    case StubKind.Round:
                        if (s.Sum >= 0)
                        {
                            e.Patch(s.Sum);
                            e.OpImm(5, h, int.MinValue, true);
                            e.Patch(e.BranchIf(Overflow), s.Back);
                        }
                        e.Patch(s.Site);
                        SetLimit(s.Codes);
                        if (Saturating)
                        {
                            e.Op(Test, h, h); e.MoveImm(h, s.High);
                            int above = e.BranchIf(Sign); e.MoveImm(h, s.Low); e.Patch(above);
                        }
                        e.Patch(e.Branch(), Saturating ? s.Done : s.Back);
                        return;
                    case StubKind.Leave:
                        Leave(s);
                        sideExits.Add(new(s.Count, s.Op.PC, s.Op.End, e.Branch(), s.Op.Inline.Target));
                        return;
                }
                e.Patch(e.Branch(), s.Back);
            }

            private int Read(int k, int scratch)
            {
                uses[k]++;
                if (host[k] >= 0) { Load(k); return host[k]; }
                LoadWord(k, scratch);
                return scratch;
            }
            private void Written(int k) { uint bit = 1u << k; written |= bit; if (host[k] >= 0) { loaded |= bit; dirty |= bit; } }
            // Destination host register of an accumulator, contents undefined.
            private int Replace(int n) { uses[n]++; Written(n); return host[n]; }

            // The stub returns to the position after this call.
            private void StubBack(int condition, Stub stub)
            {
                stub.Site = e.BranchIf(condition); stub.Back = e.Here;
                Later(stub);
            }
            private void LimitOn(int condition, int codes = 0x40) => StubBack(condition, new() { Kind = StubKind.Limit, Codes = codes });
            private void SetLimit(int bits = 0x40) => e.OpMemImm(1, X.R12, SR * 4, bits);
            // Codes an overflow stub sets: L, and V when a later instruction
            // reads it. V is cleared here, before the operation.
            private int OverflowCodes(ref int live, bool possible)
            {
                if (!possible || (live & 2) == 0) return 0x40;
                e.OpMemImm(4, X.R12, SR * 4, ~2); live &= ~2;
                return 0x42;
            }

            // Signed 24-bit limited word of an accumulator in ECX.
            private void Limited(int n)
            {
                UsesModes = true;
                int h = Read(n, 0);
                e.Op(Move, X.RCX, h); e.Shift(7, X.RCX, 32);
                if (range[n] <= 48) return;
                e.OpMem(Lea, X.RDX, X.RCX, 0x800000);
                e.OpImm(7, X.RDX, 0x1000000, false);
                StubBack(AboveEqual, new() { Kind = StubKind.LimitWord });
            }
            // 24-bit value of a register in ECX.
            private bool ReadWord(uint reg)
            {
                int k = Key(reg);
                if (IsPart(reg))
                {
                    int n = (int)(reg - A0) & 1, h = Read(n, 0);
                    if (reg < A2) { e.Op(Move, X.RCX, h, false); e.Shift(5, X.RCX, 8, false); return true; }
                    e.Op(Move, X.RCX, h); e.Shift(reg < A1 ? 7 : 5, X.RCX, reg < A1 ? 56 : 32);
                }
                else if (k < 0) return false;
                else if (k < 2) Limited(k);
                else
                {
                    uses[k]++;
                    if (host[k] < 0) e.OpMem(Move, X.RCX, X.R12, Offset(k));
                    else { Load(k); e.Op(Move, X.RCX, host[k], false); if (!IsWord(k)) return true; }
                }
                e.OpImm(4, X.RCX, Word, false);
                return true;
            }
            private static bool Writable(uint reg) => Key(reg) >= 0;
            // Stores the 24-bit word in the given scratch register.
            private void WriteWord(uint reg, int from)
            {
                int k = Key(reg);
                uses[k]++; Written(k);
                int h = host[k];
                if (k < 2) { e.Op(Move, h, from, false); e.Shift(4, h, 40); e.Shift(7, h, 8); range[k] = 48; }
                else if (h < 0) { e.OpImm(4, from, Word, false); e.OpMem(Store, from, X.R12, Offset(k)); }
                else
                {
                    e.Op(Move, h, from, false);
                    if (IsWord(k)) { e.Shift(4, h, 40); e.Shift(7, h, 40); } else e.OpImm(4, h, Word, false);
                }
            }
            private bool WriteImmediate(uint reg, uint value)
            {
                int k = Key(reg);
                if (k < 0) return false;
                uses[k]++; Written(k);
                long signed = (int)(value << 8) >> 8;
                if (k < 2) { e.MoveImm(host[k], signed << 32); range[k] = 48; }
                else if (host[k] < 0) e.MoveMemImm(X.R12, Offset(k), (int)(value & Word));
                else e.MoveImm(host[k], IsWord(k) ? signed : value & Word);
                return true;
            }
            private bool Transfer(uint from, uint to)
            {
                if (!Writable(to)) return false;
                int source = Key(from), dest = Key(to);
                if (source >= 0 && IsWord(source) && dest < KeyR0 && host[dest] >= 0)
                {
                    int s = Read(source, X.RAX);
                    uses[dest]++; Written(dest);
                    e.Op(Move, host[dest], s);
                    if (dest < 2) { e.Shift(4, host[dest], 32); range[dest] = 48; }
                    return true;
                }
                if (!ReadWord(from)) return false;
                WriteWord(to, X.RCX);
                return true;
            }

            private readonly record struct Place(int Space, int Mode, int R, int Displacement, uint Fixed);
            private const int Displaced = 8, Absolute = 9;

            private bool Resolve(int space, uint field, out Place place)
            {
                int r = (int)(field & 7), m = (int)(field >> 3);
                place = new(space, m, r, 0, 0);
                if (m == 6)
                {
                    if (r != 0 || ops[at].Op.Width != 2) return false;
                    place = new(space, Absolute, 0, 0, dsp.pp[PC + 1]);
                    return true;
                }
                if (m > 7) return false;
                if (m == 4) return true;
                if (!linear[r]) return false;
                UsedLinear |= 1 << r;
                return true;
            }
            private bool Updates(in Place p) => p.Mode is <= 3 or 7;
            private int Limit(int space) => space == 0 ? dsp.x.Length : dsp.y.Length;
            private int Base(int space) { if (space == 1) usesY = true; return space == 0 ? X.RBP : X.RSI; }
            // Word offset of a fixed address in its host memory, or -1.
            private int FixedWord(in Place p)
            {
                if (p.Fixed < (uint)Limit(p.Space)) return (int)p.Fixed;
                if (p.Space == 0 && p.Fixed - 0x1400 < (uint)dsp.mixLength) return (int)(p.Fixed - 0x1400) + 0xC00;
                return -1;
            }

            // R after an access: masked, except a step up from a checked index.
            private void Update(in Place p, bool bounded)
            {
                if (p.Mode > 3) return;
                int k = KeyR0 + p.R;
                int n = p.Mode < 2 ? Read(KeyN0 + p.R, X.RDX) : 0;
                int h = host[k];
                if (h >= 0) Load(k);
                uses[k]++; Written(k);
                if (h < 0) { h = X.RAX; e.OpMem(Move, h, X.R12, Offset(k)); }
                if (p.Mode < 2) e.Op(p.Mode == 0 ? Sub : Add, h, n, false);
                else e.OpImm(p.Mode == 2 ? 5 : 0, h, 1, false);
                if (p.Mode != 3 || !bounded) e.OpImm(4, h, Word, false);
                if (host[k] < 0) e.OpMem(Store, h, X.R12, Offset(k));
            }
            // Index of an access in EAX.
            private void Index(in Place p)
            {
                int k = KeyR0 + p.R;
                if (p.Mode == 7)
                {
                    uses[k]++;
                    if (host[k] >= 0) { Load(k); Written(k); e.OpImm(5, host[k], 1, false); e.OpImm(4, host[k], Word, false); e.Op(Move, X.RAX, host[k], false); return; }
                    Written(k);
                    e.OpMem(Move, X.RAX, X.R12, Offset(k)); e.OpImm(5, X.RAX, 1, false); e.OpImm(4, X.RAX, Word, false); e.OpMem(Store, X.RAX, X.R12, Offset(k));
                    return;
                }
                // Loaded here so both ways out of the bounds check have it.
                if (p.Mode < 2 && host[KeyN0 + p.R] >= 0) Load(KeyN0 + p.R);
                int r = Read(k, X.RAX);
                if (p.Mode == Displaced)
                {
                    if (r == X.RAX) e.OpImm(0, X.RAX, p.Displacement, false); else e.OpMem(Lea, X.RAX, r, p.Displacement);
                    return;
                }
                if (r != X.RAX) e.Op(Move, X.RAX, r, false);
                if (p.Mode == 5) { e.Op(Add, X.RAX, Read(KeyN0 + p.R, X.RDX), false); e.OpImm(4, X.RAX, Word, false); }
            }

            private bool ReadMemory(in Place p, uint reg)
            {
                if (!Writable(reg)) return false;
                int from = Base(p.Space), k = Key(reg);
                if (p.Mode == Absolute)
                {
                    int word = FixedWord(p);
                    if (word < 0) return false;
                    e.OpMem(Move, X.RCX, from, word * 4);
                    WriteWord(reg, X.RCX);
                    return true;
                }
                if (p.Mode <= 3 && (k == KeyR0 + p.R || k == KeyN0 + p.R)) return false;
                int limit = Limit(p.Space);
                Index(p);
                e.OpImm(7, X.RAX, limit, false);
                int slow = e.BranchIf(AboveEqual);
                int h = host[k] >= 0 ? host[k] : X.RCX;
                e.OpIndexed(Move, h, from);
                if (host[k] >= 0) FinishWord(k);
                uses[k]++; Written(k);
                int back = e.Here;
                Later(new() { Kind = StubKind.Read, Site = slow, Back = back, Register = h, Key = k, Place = p, Limit = limit, Next = (int)ops[at].End + 1, Fault = -10000 - at });
                if (host[k] < 0) { e.OpImm(4, X.RCX, Word, false); e.OpMem(Store, X.RCX, X.R12, Offset(k)); }
                if (k < 2) range[k] = 48;
                Update(p, true);
                return true;
            }
            private void FinishWord(int k)
            {
                int h = host[k];
                if (k < 2) { e.Shift(4, h, 40); e.Shift(7, h, 8); }
                else if (IsWord(k)) { e.Shift(4, h, 40); e.Shift(7, h, 40); }
                else e.OpImm(4, h, Word, false);
            }

            private bool WriteMemory(in Place p, uint reg)
            {
                int to = Base(p.Space);
                if (Updates(p) && Key(reg) == KeyR0 + p.R) return false;
                if (p.Mode == Absolute)
                {
                    int word = FixedWord(p);
                    if (word < 0 || !ReadWord(reg)) return false;
                    e.OpMem(Store, X.RCX, to, word * 4);
                    return true;
                }
                if (!ReadWord(reg)) return false;
                int limit = Limit(p.Space);
                Index(p);
                e.OpImm(7, X.RAX, limit, false);
                int slow = e.BranchIf(AboveEqual);
                uint loadedHere = loaded;
                e.OpIndexed(Store, X.RCX, to);
                Update(p, true);
                int back = e.Here;
                Stub stub = new() { Kind = StubKind.Write, Site = slow, Back = back, Place = p, Limit = limit, Next = (int)ops[at].End + 1, Fault = -10000 - at, Loaded = loadedHere };
                Leaving(ref stub);
                Later(stub);
                return true;
            }

            // Operand of an addition as value << 8: a held accumulator or RAX.
            private bool Source(in ICacheEntry o, bool parallel, out int reg, out int bits)
            {
                reg = X.RAX; bits = 48;
                if (!parallel) { e.MoveImm(X.RAX, (long)((int)(o.Reg1 << 8) >> 8) << 32); return true; }
                uint r = (o.Reg0 >> 8) & 255;
                if ((o.Reg0 & 4) != 0)
                {
                    int k = Key(r);
                    if (k < 0 || !IsWord(k)) return false;
                    int s = Read(k, X.RAX);
                    if (s != X.RAX) e.Op(Move, X.RAX, s);
                    e.Shift(4, X.RAX, 32);
                    return true;
                }
                if ((o.Reg0 & 2) != 0 || r > 1) return false;
                reg = Read((int)r, 0); bits = range[r];
                return true;
            }

            // Writes the live codes of value << 8 in v (not RAX or RCX). Carry
            // and overflow come from the host flags of the operation before, or
            // carry from a register (0 or 1, not RCX).
            private void Codes(int v, int live, bool arithmetic, bool mayOverflow, int carry = -1)
            {
                if (arithmetic)
                {
                    if ((live & 1) != 0) e.Op(0x192, 0, X.RCX, false);
                    if ((live & 2) != 0) e.Op(0x190, 0, X.RAX, false);
                    if (mayOverflow) LimitOn(Overflow);
                }
                if (live == 0) return;
                // E and U depend on the scaling mode.
                UsesModes |= (live & 0x30) != 0;
                Overwritten(live);
                int held = v == host[0] ? 0 : v == host[1] ? 1 : -1;
                if (looping && !leaves && waiting < 0 && held >= 0 && (live & 0x3C) != 0 && !MoveChanges(held))
                {
                    waiting = held; waitingCodes = live & 0x3C; live &= ~0x3C;
                    if (live == 0) return;
                }
                if (arithmetic && (live & 2) != 0) { e.Op(0x1B6, X.RAX, X.RAX, false); e.Op(Add, X.RAX, X.RAX, false); }
                else if (carry < 0 || (live & 1) == 0) e.Op(0x33, X.RAX, X.RAX, false);
                else if (carry != X.RAX) e.Op(Move, X.RAX, carry, false);
                if (arithmetic && (live & 1) != 0) { e.Op(0x1B6, X.RCX, X.RCX, false); e.Op(Or, X.RAX, X.RCX, false); }
                ValueBits(v, live);
                StoreCodes(live);
            }
            private void ValueCodes(int v, int live)
            {
                e.Op(0x33, X.RAX, X.RAX, false);
                ValueBits(v, live);
                StoreCodes(live);
            }
            // Writes what waited, before the accumulator changes or its codes are read.
            private void WaitingCodes()
            {
                if (waiting < 0) return;
                ValueCodes(host[waiting], waitingCodes); waiting = -1;
            }
            private void Overwritten(int codes)
            {
                waitingCodes &= ~codes;
                if (waitingCodes == 0) waiting = -1;
            }
            // Whether the parallel move of this instruction writes accumulator n.
            private bool MoveChanges(int n)
            {
                ICacheEntry o = ops[at].Op;
                uint to = (o.Form & 128) == 0 ? 0 : (o.Form & 127) switch { 1 => o.Reg2, 2 => o.Reg1, 3 => o.Reg1, _ => 0 };
                return to is >= A0 and <= B && (to & 1) == n;
            }
            private void ValueBits(int v, int live)
            {
                if ((live & 8) != 0) { e.Op(Move, X.RCX, v); e.Shift(5, X.RCX, 63); e.LeaScaled(X.RAX, X.RAX, X.RCX, 3); }
                if ((live & 4) != 0) { e.Op(0x33, X.RCX, X.RCX, false); e.Op(Test, v, v); e.Op(0x194, 0, X.RCX, false); e.LeaScaled(X.RAX, X.RAX, X.RCX, 2); }
                if ((live & 0x10) != 0)
                {
                    // U: the two bits under the extension are equal.
                    e.Op(Move, X.RCX, v); e.Shift(5, X.RCX, 54); e.OpImm(0, X.RCX, 1, false);
                    e.OpImm(4, X.RCX, 2, false); e.OpImm(6, X.RCX, 2, false); e.LeaScaled(X.RAX, X.RAX, X.RCX, 3);
                }
                if ((live & 0x20) != 0)
                {
                    e.Op(Move, X.RCX, v); e.Shift(7, X.RCX, 55); e.OpImm(0, X.RCX, 1, false);
                    e.OpImm(7, X.RCX, 1, false); e.Op(0x197, 0, X.RCX, false); e.Op(0x1B6, X.RCX, X.RCX, false);
                    e.Shift(4, X.RCX, 5, false); e.Op(Or, X.RAX, X.RCX, false);
                }
            }
            private void StoreCodes(int live)
            {
                e.OpMem(Move, X.RCX, X.R12, SR * 4); e.OpImm(4, X.RCX, ~live, false);
                e.Op(Or, X.RCX, X.RAX, false); e.OpMem(Store, X.RCX, X.R12, SR * 4);
            }

            // Overflow of the 56-bit result (from the host flag), then the
            // saturation mode's 48-bit rails.
            private void Rails(int n, bool mayOverflow, bool rounded, int bits)
            {
                int h = host[n];
                long high = rounded ? 0x7FFFFF00000000L : 0x7FFFFFFFFFFF00L, low = -0x80000000000000L;
                if (mayOverflow)
                    StubBack(Overflow, new() { Kind = StubKind.Wrapped, Register = h, Codes = bits, High = high, Low = low });
                if (range[n] > 48)
                {
                    e.Op(Move, X.RCX, h); e.Shift(7, X.RCX, 32);
                    e.OpMem(Lea, X.RDX, X.RCX, 0x800000); e.OpImm(7, X.RDX, 0x1000000, false);
                    StubBack(AboveEqual, new() { Kind = StubKind.OutOfRange, Register = h, Codes = bits, High = high, Low = low });
                }
                range[n] = 48;
            }

            private bool Sum(in ICacheEntry o, bool parallel)
            {
                int d = (int)(o.Reg0 & 1), live = Live(0x3F);
                bool subtract = o.Index != O.ASM_ADD, compare = o.Index == O.ASM_CMP;
                UsesModes = true;
                int h = Read(d, 0);
                if (!Source(o, parallel, out int s, out int bits)) return false;
                int result = Math.Max(range[d], bits) + 1;
                bool mayOverflow = result > 56;
                if (compare)
                {
                    if (Fusible(live))
                    {
                        e.Op(Compare, h, s);
                        if (mayOverflow) StubBack(Overflow, new() { Kind = StubKind.Compare, Register = h, Source = s });
                        fused = true;
                        return true;
                    }
                    if (live == 0 && !mayOverflow) return true;
                    e.Op(Move, X.RDX, h); e.Op(Sub, X.RDX, s);
                    Codes(X.RDX, live, true, mayOverflow);
                    return true;
                }
                int codes = Saturating ? OverflowCodes(ref live, true) : 0x40;
                e.Op(subtract ? Sub : Add, h, s);
                Written(d);
                range[d] = Math.Min(result, 56);
                if (Saturating)
                {
                    if ((live & 1) != 0) { e.Op(0x192, 0, X.RAX, false); e.Op(0x1B6, X.RAX, X.RAX, false); }
                    Rails(d, mayOverflow, false, codes); Codes(h, live, false, false, X.RAX);
                }
                else Codes(h, live, true, mayOverflow);
                return true;
            }
            // The codes of a comparison feed only the branch after it.
            private bool Fusible(int live)
            {
                // A parallel move would change the host flags in between.
                if (live == 0 || at + 1 >= regionEnd || (ops[at].Op.Form & 128) != 0 && (ops[at].Op.Form & 127) != 0) return false;
                DecodedOp next = ops[at + 1];
                bool fusible = next.Op.Index is O.ASM_BCC or O.ASM_JCC && next.Inline.Kind == InlineKind.Branch &&
                    (next.Op.Reg1 & 7) is not (4 or 5 or 6) && (liveOut[next.PC] & 0x3F) == 0;
                UsesDeadFlags |= fusible;
                return fusible;
            }

            private bool Product(in ICacheEntry o)
            {
                int first = Key((o.Reg0 >> 8) & 255), second = Key((o.Reg0 >> 16) & 255), d = (int)(o.Reg0 & 1), live = Live(0x3E);
                if (first < 0 || second < 0 || !IsWord(first) || !IsWord(second)) return false;
                UsesModes = true;
                bool negative = (o.Reg0 & 0x1000000) != 0, accumulate = o.Index is O.ASM_MAC or O.ASM_MACR, rounded = o.Index is O.ASM_MPYR or O.ASM_MACR;
                int codes = OverflowCodes(ref live, Saturating || accumulate && range[d] >= 55);
                int h = accumulate ? Read(d, 0) : 0;
                int a = Read(first, X.RAX), b = second == first ? a : Read(second, X.RCX);
                bool mayOverflow = false;
                if (accumulate)
                {
                    if (a != X.RAX) e.Op(Move, X.RAX, a);
                    e.Op(Multiply, X.RAX, b); e.Shift(4, X.RAX, 9);
                    e.Op(negative ? Sub : Add, h, X.RAX); Written(d);
                    mayOverflow = range[d] >= 56;
                    range[d] = Math.Min(Math.Max(range[d], 49) + 1, 56);
                }
                else
                {
                    h = Replace(d);
                    e.Op(Move, h, a); e.Op(Multiply, h, b); e.Shift(4, h, 9);
                    if (negative) e.NegateHost(h);
                    range[d] = 49;
                }
                if (rounded) Round(d, mayOverflow, codes);
                else if (Saturating) Rails(d, mayOverflow, false, codes);
                else if (mayOverflow) LimitOn(Overflow, codes);
                Codes(h, live, false, false);
                return true;
            }

            // Adds half a word and drops the low word; a tie goes to even.
            // Overflow counts once over the sum and the rounding together.
            private void Round(int d, bool sumOverflow, int codes)
            {
                int h = host[d];
                bool mayOverflow = range[d] >= 56, saturating = Saturating;
                const long High = 0x7FFFFF00000000L, Low = -0x80000000000000L;
                int sum = sumOverflow ? e.BranchIf(Overflow) : -1;
                e.OpImm(5, h, int.MinValue, true);
                int step = mayOverflow ? e.BranchIf(Overflow) : -1;
                int back = e.Here;
                if ((mode & 0x200000) == 0)
                {
                    e.Op(Test, h, h, false);
                    StubBack(Equal, new() { Kind = StubKind.Tie, Register = h });
                }
                e.Shift(5, h, 32); e.Shift(4, h, 32);
                range[d] = Math.Min(range[d] + 1, 56);
                if (saturating) Rails(d, false, true, codes);
                int done = e.Here;
                if (mayOverflow)
                    Later(new() { Kind = StubKind.Round, Site = step, Back = back, Register = h, Codes = codes, High = High, Low = Low, Sum = sum, Done = done });
            }

            private bool ShiftWhole(in ICacheEntry o, bool parallel)
            {
                int d = (int)(o.Reg0 & 1), s = parallel ? d : (int)o.Reg2, count = parallel ? 1 : (int)o.Reg1, live = Live(0x3F);
                if (!parallel && o.Form != 1 || s > 1 || count is < 1 or > 40) return false;
                int from = Read(s, 0), h = host[d];
                int codes = OverflowCodes(ref live, o.Index == O.ASM_ASL && range[s] + count > 56);
                bool carry = (live & 1) != 0;
                if (s != d) { h = Replace(d); e.Op(Move, h, from); range[d] = range[s]; } else Written(d);
                if (o.Index == O.ASM_ASR)
                {
                    if (carry) { e.Op(Move, X.RDX, h); e.Shift(5, X.RDX, count + 7); e.OpImm(4, X.RDX, 1, false); }
                    e.Shift(7, h, count); e.OpImm(4, h, -256, true);
                    range[d] = Math.Max(range[d] - count, 1);
                }
                else
                {
                    bool mayOverflow = range[d] + count > 56;
                    if (mayOverflow) e.Op(Move, X.RAX, h);
                    e.Shift(4, h, count);
                    if (carry) { e.Op(0x192, 0, X.RDX, false); e.Op(0x1B6, X.RDX, X.RDX, false); }
                    if (mayOverflow)
                    {
                        e.Op(Move, X.RCX, h); e.Shift(7, X.RCX, count); e.Op(Compare, X.RCX, X.RAX);
                        LimitOn(NotEqual, codes);
                    }
                    range[d] = Math.Min(range[d] + count, 56);
                }
                Codes(h, live, false, false, X.RDX);
                return true;
            }

            private bool Logic(in ICacheEntry o, bool parallel)
            {
                int d = (int)(o.Reg0 & 1), live = Live(0x0E);
                if (o.Index == O.ASM_NOT) e.MoveImm(X.RCX, Word);
                else if (!parallel) e.MoveImm(X.RCX, o.Reg1 & Word);
                else
                {
                    uint r = (o.Reg0 >> 8) & 255;
                    if ((o.Reg0 & 4) != 0) { if (Key(r) < 0 || !IsWord(Key(r)) || !ReadWord(r)) return false; }
                    else if ((o.Reg0 & 2) != 0 || r > 1 || !ReadWord((uint)A1 + r)) return false;
                }
                e.Shift(4, X.RCX, 32);
                if (o.Index == O.ASM_AND) { e.MoveImm(X.RDX, unchecked((long)0xFF000000FFFFFFFFUL)); e.Op(Or, X.RCX, X.RDX); }
                int h = Read(d, 0); Written(d);
                e.Op(o.Index == O.ASM_AND ? And : o.Index == O.ASM_OR ? Or : 0x33, h, X.RCX);
                range[d] = 56;
                if (live != 0) { e.Op(Move, X.RDX, h); e.Shift(5, X.RDX, 32); e.Shift(4, X.RDX, 40); Codes(X.RDX, live, false, false); }
                return true;
            }

            private bool Arithmetic(in ICacheEntry o, bool parallel)
            {
                int d = (int)(o.Reg0 & 1), live, h;
                switch (o.Index)
                {
                    case O.ASM_NOP: return true;
                    case O.ASM_MOVE: return parallel;
                    case O.ASM_ADD: case O.ASM_SUB: case O.ASM_CMP: return Sum(o, parallel);
                    case O.ASM_MPY: case O.ASM_MPYR: case O.ASM_MAC: case O.ASM_MACR: return parallel && Product(o);
                    case O.ASM_ASL: case O.ASM_ASR: return ShiftWhole(o, parallel);
                    case O.ASM_AND: case O.ASM_OR: case O.ASM_EOR: case O.ASM_NOT: return Logic(o, parallel);
                    case O.ASM_CLR:
                        live = Live(0x3E);
                        h = Replace(d); e.Op(0x33, h, h, false); range[d] = 1;
                        Overwritten(live);
                        if (live != 0) { e.OpMemImm(4, X.R12, SR * 4, ~live); if ((live & 0x14) != 0) e.OpMemImm(1, X.R12, SR * 4, live & 0x14); }
                        return true;
                    case O.ASM_TST:
                        live = Live(0x3E);
                        if (live != 0) Codes(Read(d, 0), live, false, false);
                        return true;
                    case O.ASM_TFR:
                        live = Live(0x3C);
                        if (!Source(o, true, out int s, out int bits)) return false;
                        h = Replace(d); e.Op(Move, h, s); range[d] = bits;
                        Codes(h, live, false, false);
                        return true;
                    case O.ASM_NEG:
                        live = Live(0x3E);
                        UsesModes = true;
                        int codes = OverflowCodes(ref live, Saturating || range[d] >= 56);
                        h = Read(d, 0); Written(d); e.NegateHost(h);
                        bool mayOverflow = range[d] >= 56;
                        range[d] = Math.Min(range[d] + 1, 56);
                        if (Saturating) Rails(d, mayOverflow, false, codes); else if (mayOverflow) LimitOn(Overflow, codes);
                        Codes(h, live, false, false);
                        return true;
                    default: return false;
                }
            }

            private static bool Replaces(in ICacheEntry o, uint reg) => reg is >= A0 and <= B && (reg & 1) == (o.Reg0 & 1) &&
                o.Index is not (O.ASM_MOVE or O.ASM_NOP or O.ASM_CMP or O.ASM_TST);

            private void SideExit(int condition, in DecodedOp d)
            {
                int site = e.BranchIf(condition), count = at + 1;
                DecodedOp op = d;
                if (dirty == 0 && !borrowedY && waiting < 0) { leaves = true; sideExits.Add(new(count, op.PC, op.End, site, op.Inline.Target)); return; }
                Stub stub = new() { Kind = StubKind.Leave, Site = site };
                Leaving(ref stub);
                Later(stub);
            }

            private bool ConditionalBranch(in DecodedOp d, bool compared)
            {
                if (!compared) WaitingCodes();
                uint cc = d.Op.Reg1 & 15;
                int condition = cc < 8 ? Equal : NotEqual;
                if (compared)
                    condition = (cc & 7) switch { 0 => Below, 1 => Less, 2 => Equal, 3 => Sign, _ => 14 } ^ (cc < 8 ? 1 : 0);
                else if ((cc & 7) == 4) return false;
                else if ((cc & 7) is 1 or 7)
                {
                    e.OpMem(Move, X.RAX, X.R12, SR * 4);
                    e.Op(Move, X.RCX, X.RAX, false); e.Shift(5, X.RCX, 2, false); e.Op(0x33, X.RCX, X.RAX, false);
                    if ((cc & 7) == 7) { e.OpImm(4, X.RCX, 2, false); e.OpImm(4, X.RAX, 4, false); e.Op(Or, X.RCX, X.RAX, false); }
                    else e.TestImm(X.RCX, 2);
                }
                else e.TestMemImm(X.R12, SR * 4, (cc & 7) switch { 0 => 1, 2 => 4, 3 => 8, 5 => 32, _ => 64 });
                SideExit(condition, d);
                return true;
            }

            private bool BitBranch(in DecodedOp d)
            {
                uint reg = d.Op.Reg1;
                int k = Key(reg), bit = 1 << (int)d.Op.Reg0;
                if (k >= 2)
                {
                    uses[k]++;
                    if (host[k] < 0) e.TestMemImm(X.R12, Offset(k), bit); else { Load(k); e.TestImm(host[k], bit); }
                }
                else { if (!ReadWord(reg)) return false; e.TestImm(X.RCX, bit); }
                SideExit(d.Op.Index is O.ASM_BRSET or O.ASM_JSET ? NotEqual : Equal, d);
                return true;
            }

            private bool Instruction()
            {
                if ((mode & 0xC00) != 0) return false;
                DecodedOp d = ops[at];
                ICacheEntry o = d.Op;
                bool parallel = (o.Form & 128) != 0, compared = fused;
                fused = false;
                if (parallel) return Parallel(o);
                Place place;
                switch (o.Index)
                {
                    case O.ASM_BRA: case O.ASM_JMP: return d.Inline.Kind == InlineKind.Jump;
                    case O.ASM_BCC: case O.ASM_JCC: return d.Inline.Kind == InlineKind.Branch && ConditionalBranch(d, compared);
                    case O.ASM_BRCLR: case O.ASM_BRSET: case O.ASM_JCLR: case O.ASM_JSET: return d.Inline.Kind == InlineKind.Branch && BitBranch(d);
                    case O.ASM_MOVE:
                        if (o.Form > 4 || o.Reg1 > 7) return false;
                        place = new((o.Form - 1) >> 1, Displaced, (int)o.Reg1, (int)o.Reg2, 0);
                        return (o.Form & 1) == 0 ? ReadMemory(place, o.Reg0) : WriteMemory(place, o.Reg0);
                    case O.ASM_MOVEC:
                        if (o.Form < 2) return WriteImmediate(o.Reg0, o.Reg1);
                        bool to = (o.Reg3 & 0x8000) != 0;
                        if (o.Form == 4) return Transfer(to ? o.Reg1 : o.Reg0, to ? o.Reg0 : o.Reg1);
                        int space = (int)((o.Reg3 >> 6) & 1);
                        if (o.Form == 2 && to && o.Reg1 == 0x34 && o.Width == 2) return WriteImmediate(o.Reg0, dsp.pp[d.PC + 1]);
                        if (o.Form == 2) { if (!Resolve(space, o.Reg1, out place)) return false; }
                        else place = new(space, Absolute, 0, 0, o.Reg1);
                        return to ? ReadMemory(place, o.Reg0) : WriteMemory(place, o.Reg0);
                    case O.ASM_LUA:
                        int r = (int)(o.Reg1 & 7), kind = (int)(o.Reg1 >> 3);
                        if (!Writable(o.Reg0) || o.Form != 0 && (kind > 3 || !linear[r])) return false;
                        if (o.Form != 0) UsedLinear |= 1 << r;
                        int h = Read(KeyR0 + r, X.RAX);
                        if (h != X.RAX) e.Op(Move, X.RAX, h, false);
                        if (o.Form == 0) e.OpImm(0, X.RAX, (int)o.Reg2, false);
                        else if (kind < 2) e.Op(kind == 0 ? Sub : Add, X.RAX, Read(KeyN0 + r, X.RDX), false);
                        else e.OpImm(kind == 2 ? 5 : 0, X.RAX, 1, false);
                        e.OpImm(4, X.RAX, Word, false);
                        WriteWord(o.Reg0, X.RAX);
                        return true;
                    default: return Arithmetic(o, false);
                }
            }

            private bool Parallel(in ICacheEntry o)
            {
                Place place;
                switch (o.Form & 127)
                {
                    case 0: return Arithmetic(o, true);
                    case 1: return !Replaces(o, o.Reg1) && Arithmetic(o, true) && Transfer(o.Reg1, o.Reg2);
                    case 2: return Arithmetic(o, true) && WriteImmediate(o.Reg1, o.Reg1 is >= X0 and <= Y1 or A or B ? o.Reg2 << 16 : o.Reg2);
                    case 3:
                        int space = (int)((o.Reg3 >> 19) & 1);
                        bool read = (o.Reg3 & 0x8000) != 0, indirect = (o.Reg3 & 0x4000) != 0;
                        if (!read && Replaces(o, o.Reg1)) return false;
                        if (read && indirect && o.Reg2 == 0x34 && o.Width == 2) return Arithmetic(o, true) && WriteImmediate(o.Reg1, dsp.pp[PC + 1]);
                        if (indirect) { if (!Resolve(space, o.Reg2, out place)) return false; }
                        else place = new(space, Absolute, 0, 0, o.Reg2);
                        return Arithmetic(o, true) && (read ? ReadMemory(place, o.Reg1) : WriteMemory(place, o.Reg1));
                    case 4:
                        uint field = (o.Reg3 >> 8) & 31;
                        if (field >> 3 > 3) return false;
                        if (!Resolve(0, field, out place) || !Arithmetic(o, true)) return false;
                        if (place.Mode < 2 && host[KeyN0 + place.R] >= 0) Load(KeyN0 + place.R);
                        Update(place, false);
                        return true;
                    default: return false;
                }
            }
        }
    }
}
