using Assembly = PX86.x86ia32;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        // Guest EAX,ECX,EDX,EBX,EBP,ESI,EDI keep their native encoding.
        // Guest ESP = R8D. R9 = effective address, R10 = scratch, R11 = flags.
        // R12 = state, R13 = RAM, R14D = quota, R15D = guest byte PC.
        internal byte[] Code;
        // Blocks compile one at a time on the console thread: the block emitter
        // keeps the grown buffer of the previous block (ReturnBuffer), so a burst
        // of new code neither regrows nor allocates it per block.
        private static byte[]? blockBuffer;
        internal void ReturnBuffer() { blockBuffer = Code; spareLists = lists; }
        // The lists of a block are kept for the next one in the same way.
        private sealed class Lists
        {
            internal readonly List<(int At, int Target, bool Relax)> Relocations = new(1024);
            internal readonly List<MemoryFault> Faults = new();
            internal readonly List<GuardLines> GuardLines = new();
            internal readonly List<DataRefill> Refills = new();
            internal readonly List<BusOperand> Bus = new();
            internal readonly List<StringReadOperand> StringReads = new();
            internal readonly List<(int Branch, uint PC)> Budget = new(64);
            internal readonly Dictionary<uint, int> BudgetExits = new();
            internal readonly Dictionary<(uint, int, int), int> FaultExits = new();
            internal readonly List<FastOperand> Fast = new(256);
            internal readonly List<(int Miss, int Misalign, bool WriteTable, bool Write)> Lookups = new(256);
            internal readonly List<FPActivation> Activations = new();
            internal readonly List<byte> GroupTail = new(256);
            internal readonly List<(int At, int Operand)> SlowReferences = new(256);
            internal readonly List<uint> LinkCells = new(64);
            internal readonly List<(int At, int Cell, int Offset)> CellReferences = new(256);
            internal readonly List<(int Branch, uint PC, int Cell, int Revalidate)> Links = new(64);
            internal readonly List<(uint ReturnPC, int Section)> ReturnSites = new(32);
            internal readonly List<(int At, int Site)> ReturnReferences = new(32);
            internal void Clear()
            {
                Relocations.Clear(); Faults.Clear(); GuardLines.Clear(); Refills.Clear(); Bus.Clear(); StringReads.Clear();
                Budget.Clear(); BudgetExits.Clear(); FaultExits.Clear(); Fast.Clear(); Lookups.Clear(); SlowReferences.Clear();
                LinkCells.Clear(); CellReferences.Clear(); Links.Clear(); ReturnSites.Clear(); ReturnReferences.Clear(); GroupTail.Clear(); Activations.Clear();
            }
        }
        private static Lists? spareLists;
        private readonly Lists lists;
        internal int Length;
        private readonly int origin, dispatcher;
        private readonly int[]? service;
        private readonly CPU? cpu;
        internal X64Emitter(int origin, int dispatcher = 0, int[]? service = null, CPU? cpu = null)
        {
            this.origin = origin; this.dispatcher = dispatcher; this.service = service; this.cpu = cpu;
            byte[]? kept = cpu != null ? blockBuffer : null;
            if (kept != null) blockBuffer = null; // a second live emitter gets its own
            Code = kept ?? new byte[cpu != null ? 65536 : 4096];
            lists = spareLists ?? new();
            spareLists = null;
            lists.Clear();
            relocations = lists.Relocations; coldFaults = lists.Faults; coldGuardLines = lists.GuardLines; coldRefills = lists.Refills;
            coldBus = lists.Bus; coldStringReads = lists.StringReads; coldBudget = lists.Budget; budgetExits = lists.BudgetExits;
            faultExits = lists.FaultExits; coldFast = lists.Fast; fastLookups = lists.Lookups; slowReferences = lists.SlowReferences;
            linkCells = lists.LinkCells; cellReferences = lists.CellReferences; coldLinks = lists.Links;
            returnSites = lists.ReturnSites; returnReferences = lists.ReturnReferences; GroupTail = lists.GroupTail; coldActivations = lists.Activations;
        }
        internal int Position => origin + Length;
        internal void Emit(params ReadOnlySpan<byte> bytes)
        {
            if (Length + bytes.Length > Code.Length)
                Array.Resize(ref Code, Math.Max(Code.Length * 2, Length + bytes.Length));
            bytes.CopyTo(Code.AsSpan(Length));
            Length += bytes.Length;
        }
        // Short sequences are one store; the bytes after them are written over next.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void Store(ulong bytes, int count)
        {
            int at = Length;
            if ((uint)(at + 8) > (uint)Code.Length) Array.Resize(ref Code, Code.Length * 2);
            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.Add(
                ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(Code), at), bytes);
            Length = at + count;
        }
        internal void Emit(byte a) => Store(a, 1);
        internal void Emit(byte a, byte b) => Store(a | (uint)b << 8, 2);
        internal void Emit(byte a, byte b, byte c) => Store(a | (uint)b << 8 | (uint)c << 16, 3);
        internal void Emit(byte a, byte b, byte c, byte d) => Store(a | (uint)b << 8 | (uint)c << 16 | (uint)d << 24, 4);
        internal void Emit(byte a, byte b, byte c, byte d, byte e) => Store(a | (uint)b << 8 | (uint)c << 16 | (uint)d << 24 | (ulong)e << 32, 5);
        private void Byte(byte value) => Store(value, 1);
        private void U32(uint v)
        {
            Store(v, 4);
        }
        private void Imm(uint v, int bytes) { for (int i = 0; i < bytes; i++) Byte((byte)(v >> (8 * i))); }
        private void Rex(bool w, int r, int x, int b)
        {
            int prefix = 0x40 | (w ? 8 : 0) | ((r >> 3) & 1) * 4 | ((x >> 3) & 1) * 2 | ((b >> 3) & 1);
            if (prefix != 0x40) Emit((byte)prefix);
        }
        private static int Map(int register, int width) => width != 8 && register == 4 ? 8 : register;
        private void Prefix(int width) { if (width == 16) Emit(0x66); }
        private void Opcode(byte op, bool extended) { if (extended) Emit(0x0F); Emit(op); }
        private void RR(byte op, int reg, int rm, int width = 32, bool extended = false)
        {
            Prefix(width); Rex(width == 64, reg, 0, rm); Opcode(op, extended);
            Emit((byte)(0xC0 | ((reg & 7) << 3) | (rm & 7)));
        }
        private void Mov(int dst, int src, int width = 32) => RR(width == 8 ? (byte)0x88 : (byte)0x89, src, dst, width);
        private void MovI(int dst, uint value, int width = 32)
        { Prefix(width); Rex(false, 0, 0, dst); Emit((byte)((width == 8 ? 0xB0 : 0xB8) + (dst & 7))); Imm(value, width / 8); }
        private void GroupI(int group, int rm, uint value)
        {
            Rex(false, 0, 0, rm);
            byte modrm = (byte)(0xC0 | group * 8 | (rm & 7));
            if (unchecked((int)value) is >= -128 and <= 127) Emit(0x83, modrm, (byte)value);
            else { Emit(0x81, modrm); U32(value); }
        }
        private void ShiftI(int rm, int group, byte count)
        {
            Rex(false, 0, 0, rm);
            byte modrm = (byte)(0xC0 | group * 8 | (rm & 7));
            if (count == 1) Emit(0xD1, modrm);
            else Emit(0xC1, modrm, count);
        }
        // [R12 + disp8] = trusted state, never guest memory.
        private void StateMem(byte op, int reg, int disp, bool qword = false)
        {
            Rex(qword, reg, 0, 12);
            if (disp <= 127) Emit(op, (byte)(0x44 | ((reg & 7) << 3)), 0x24, (byte)disp);
            else { Emit(op, (byte)(0x84 | ((reg & 7) << 3)), 0x24); U32((uint)disp); }
        }
        private void StateI(int disp, uint value)
        {
            if (disp <= 127) Emit(0x41, 0xC7, 0x44, 0x24, (byte)disp);
            else { Emit(0x41, 0xC7, 0x84, 0x24); U32((uint)disp); }
            U32(value);
        }
        // AH holds SF/ZF/AF/PF/CF; AL holds OF. Exchange with the
        // resident flag register, not the native stack. Guest EAX is preserved.
        // Both leave host RFLAGS and R11 equal (the restore re-derives AL with
        // SETO). Straight after either, with no code and no label between,
        // another save or restore would recompute the same state: skip it.
        // free: R10 holds nothing (register moves are cheaper than exchanges).
        private void SaveFlags(bool free = false)
        {
            if (Position == r11SyncedAt) return;
            if (free) Emit(0x41, 0x89, 0xC2, 0x9F, 0x0F, 0x90, 0xC0, 0x44, 0x0F, 0xB7, 0xD8, 0x44, 0x89, 0xD0);
            else Emit(0x41, 0x93, 0x9F, 0x0F, 0x90, 0xC0, 0x0F, 0xB7, 0xC0, 0x41, 0x93);
            r11SyncedAt = Position;
        }
        private void RestoreFlags()
        {
            if (Position == r11SyncedAt) return;
            Emit(0x41, 0x93, 0x04, 0x7F, 0x9E, 0x0F, 0x90, 0xC0, 0x41, 0x93);
            r11SyncedAt = Position;
        }
        private void StateGroupI(int group, int disp, uint value)
        {
            Emit(0x41, 0x81, (byte)(0x84 | (group << 3)), 0x24); U32((uint)disp); U32(value);
        }
        private int Jcc(int condition) { Emit(0x0F, (byte)(0x80 + condition)); int at = Position; U32(0); return at; }
        private int Jump() { Emit(0xE9); int at = Position; U32(0); return at; }
        private void Jump(int target) { int at = Jump(); Patch(at, target); }
        private void Patch(int at, int target, bool relax = true)
        {
            if (target == r11SyncedAt) r11SyncedAt = -1; // another path joins here
            if (cpu != null) relocations.Add((at, target, relax));
            uint v = unchecked((uint)(target - at - 4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Code.AsSpan(at - origin, 4), v);
        }
        private bool tailBlock, splitBlock;
        internal bool HasSectionSuccessor;
        private int mmioContinuation = -1;
        // Dependencies are recorded during emission, never checked per instruction.
        internal int SegmentDependencies = 1 << 1; // CS: instruction decode and branch addresses
        private int fpChecked;
        private bool fpActivationEmitted;
        private void Charge(int count, bool repeat = false)
        {
            if (count == 0) return;
            // [R12+96] holds retired + remaining quota while compiled code runs
            // (SaveRegisters/LoadRegisters): only a clock that retires nothing changes it.
            if (repeat) Emit(0x49, 0x83, 0x6C, 0x24, 96, 1); // SUB QWORD [R12+96],1
            // Last, so the host flags describe the remaining quota.
            GroupI(5, 14, (uint)count);
        }
        // A hooked head: leave before the instruction executes (nothing retired).
        internal void HookExit(uint pc)
        {
            MovI(15, pc);
            MovI(10, 0);
            Exit(CPU.PCHook);
        }
        private void Exit(int status)
        {
            if (status < 0)
            {
                StateI(44, unchecked((uint)status));
                Jump(service![0]);
            }
            else
                Jump(service![status]);
        }
        // The slice quota is tested only where control is transferred: a
        // taken branch, CALL, RET, indirect target or REP iteration. Those
        // points are properties of the guest instruction stream. A section
        // or block may also end where the next instruction merely happens to
        // be a known target, or at a block limit; that depends on what was
        // compiled before (it differs after a reload), so such a fallthrough
        // edge charges its clocks but never ends the slice. Interrupts are
        // recognized at slice boundaries, so guest timing never follows the
        // code cache's history.
        private void Finish(uint next, int count, bool repeat = false, uint? pushReturn = null)
        {
            bool fallthrough = !repeat && next == currentNext;
            int index = tailBlock ? -1 : CFGTarget(next);
            if (index >= 0)
            {
                if (CFGFlagsLive(index) || pushReturn != null) PackFlags(true);
                if (pushReturn is uint call) PushReturn(call);
                Charge(count, repeat);
                if (count == 0 && !fallthrough) GroupI(7, 14, 0);
                if (!fallthrough && !repeat && pushReturn == null && next == PollTarget && count == PollCount && count is >= 2 and <= 4096)
                {
                    PollingSkip(next, count);
                    CFGEdge(next, index, false);
                    return;
                }
                if (!fallthrough && !repeat && pushReturn == null && IdleSkip(next))
                {
                    CFGEdge(next, index, false);
                    return;
                }
                if (!fallthrough && !repeat && pushReturn == null && CallIdleSkip(next))
                {
                    CFGEdge(next, index, false);
                    return;
                }
                CFGEdge(next, index, !fallthrough);
                return;
            }
            if (!tailBlock)
            {
                PackFlags(true);
                if (pushReturn is uint call) PushReturn(call);
                Charge(count, repeat);
                if (!fallthrough && !repeat && pushReturn == null && next == PollTarget && count == PollCount && count is >= 2 and <= 4096)
                    PollingSkip(next, count);
                else if (!fallthrough)
                {
                    if (count == 0) GroupI(7, 14, 0);
                    coldBudget.Add((Jcc(0xE), next)); // JLE
                }
                LinkedJump(next);
                return;
            }
            MovI(15, next); PackFlags(true);
            if (pushReturn is uint tailCall) PushReturn(tailCall);
            Charge(count, repeat);
            if (tailBlock) Exit(CPU.TailComplete); else Jump(dispatcher);
        }
        // X86 compiler: this section is a polling loop (JITx86_x86ia32.PollingLoads).
        internal uint PollTarget = uint.MaxValue;
        internal int PollCount; // clocks of the loop body: identifies its back edge
        internal Assembly.ICacheEntry[]? PollLoads;

        // Back edge of a polling loop, after its charge (flags = remaining
        // quota). With quota left and every load still on a fast-mapped RAM
        // page (no device, flash-only or pending GPU-result page), the
        // iterations up to the slice end are identical: charge exactly the
        // ones that would run, ceil(quota / count), then leave through the
        // budget exit as the last of them would. Otherwise loop normally.
        private void PollingSkip(uint next, int count)
        {
            coldBudget.Add((Jcc(0xE), next)); // JLE: quota spent this iteration
            var hot = new List<int>();
            foreach (Assembly.ICacheEntry load in PollLoads!)
            {
                EffectiveAddress(load, 9);
                Emit(0x41, 0xF6, 0xC1, 0x03); hot.Add(Jcc(5)); // TEST R9B,3
                Mov(15, 9); ShiftI(15, 5, 12);
                Emit(0x4B, 0x83, 0xBC, 0xFC); U32((uint)CPU.FastReadOffset); Emit(0x00); // CMP QWORD [R12+R15*8+read],0
                hot.Add(Jcc(4));
            }
            Mov(10, 14); GroupI(0, 10, (uint)count - 1);
            Emit(0x41, 0xB9); U32((uint)((1UL << 32) / (ulong)count + 1)); // MOV R9D,2^32/count+1
            Emit(0x4D, 0x0F, 0xAF, 0xD1); // IMUL R10,R9
            Emit(0x49, 0xC1, 0xEA, 0x20); // SHR R10,32: iterations
            Emit(0x45, 0x69, 0xD2); U32((uint)count); // IMUL R10D,R10D,count
            RR(0x29, 10, 14); // SUB R14D,R10D
            coldBudget.Add((Jcc(0xE), next));
            foreach (int branch in hot) Patch(branch, Position);
        }
        private void FinishDynamic(int count, uint? pushReturn = null, bool targetInR10 = false)
        {
            if (targetInR10) Mov(15, 10); else StateMem(0x8B, 15, 76);
            PackFlags(true);
            if (pushReturn is uint call) PushReturn(call);
            Charge(count);
            if (tailBlock) Exit(CPU.TailComplete);
            else { Patch(Jcc(0xE), service![CPU.BudgetEnd]); TargetLookup(); }
        }
        // The popped return address is in R15.
        private void FinishReturn(int count, int popped)
        {
            PackFlags(true); Charge(count);
            if (tailBlock) Exit(CPU.TailComplete); else PredictedReturn(popped);
        }

        internal void BeginBlock(bool tail, bool split = false, bool flagsLive = true)
        {
            tailBlock = tail; splitBlock = split; fpChecked = 0; fpActivationEmitted = false; TrackLater = false;
            // The chain and inline CFG edges own the execution budget.
            // Never regenerate a block because the current slice is ending.
            // Every section entry holds the packed guest flags in R11. Live
            // flags stay there (host RFLAGS stale) until an instruction needs
            // them in RFLAGS (FlagsBefore), so a section that starts with
            // memory operands does not restore and then save them again.
            flagsInR11 = flagsLive;
        }
        internal void EndBlock(uint next, int count) => Finish(next, count);

        // Generate a 32-bit effective address with wraparound. No guest register
        // is a host pointer. SIB base/index are translated independently.
        private void EffectiveAddress(in Assembly.ICacheEntry op, int destination = 9)
        {
            // LEA/MOV/MOVZX only: flag-neutral, R11 stays as current as it was.
            bool synced = Position == r11SyncedAt;
            AddressArithmetic(op, destination);
            if (synced) r11SyncedAt = Position;
        }
        private void AddressArithmetic(in Assembly.ICacheEntry op, int destination)
        {
            if (op.HasModRM == 0) { MovI(destination, unchecked((uint)op.Displacement)); return; }
            if (op.AddressSize == 16)
            {
                if (op.Mod == 0 && op.Rm == 6) { MovI(destination, (uint)op.Displacement & 0xFFFF); return; }
                int b16 = op.Rm switch { 0 or 1 or 7 => 3, 2 or 3 or 6 => 5, 4 => 6, _ => 7 };
                int i16 = op.Rm switch { 0 or 2 => 6, 1 or 3 => 7, _ => 4 };
                Rex(false, destination, i16, b16); Emit(0x8D, (byte)(0x84 | ((destination & 7) << 3)), (byte)(i16 * 8 | b16));
                U32(unchecked((uint)op.Displacement));
                RR(0xB7, destination, destination, 32, true);
                return;
            }
            int @base = op.HasSIB != 0 ? op.SIBBase : op.Rm;
            bool noBase = op.Mod == 0 && @base == 5;
            int index = op.HasSIB != 0 ? op.SIBIndex : 4;
            int scale = op.HasSIB != 0 ? op.SIBScale : 0;
            int hostBase = noBase ? 5 : Map(@base, 32);
            int displacement = unchecked((int)op.Displacement);
            int mod = noBase ? 0 : displacement == 0 && (hostBase & 7) != 5 ? 0 : displacement is >= -128 and <= 127 ? 1 : 2;
            Rex(false, destination, index, hostBase); Emit(0x8D, (byte)((mod << 6) | ((destination & 7) << 3) | 4));
            Emit((byte)(scale * 64 | (index & 7) * 8 | (hostBase & 7)));
            if (noBase || mod == 2) U32(unchecked((uint)displacement));
            else if (mod == 1) Emit(unchecked((byte)displacement));
        }
        private void StackAddress(int push)
        {
            SegmentDependencies |= 1 << 2;
            bool synced = Position == r11SyncedAt;
            if (push != 0) Emit(0x45, 0x8D, 0x48, unchecked((byte)-push)); // LEA R9D,[R8-size]
            else Mov(9, 8);
            if (synced) r11SyncedAt = Position;
        }
        private void CheckMemory(uint pc, int width, int retired, bool write = false, bool preserve = false)
        {
            StateI(CPU.CallIdleOffset, 0); // not a plain fast RAM access: no call-poll skip
            if (splitBlock) { SplitData(pc, width, retired, write, preserve); return; }
            if (cpu!.FirmwareMode) StateMem(0x8B, 13, 48, true);
            SaveFlags();
            if (cpu.Paging) TranslatePaging(pc, width, retired, write, preserve);
            var ram = PhysicalRAM(width, pc, retired);
            GuardMemoryFault(-1, pc, retired, CPU.HardwareUnavailable);
            FinishPhysicalRAM(ram); GpuResultGuard(pc, retired, write, width); RestoreFlags();
        }

        // Checked path only, R9D = physical RAM offset, flags saved: an access
        // to a line with a pending GPU result (or, for a store, a GPU source
        // of an unpublished batch) leaves the chain before this instruction
        // executes; the console completes the GPU work and reruns it. The page
        // flag selects the out-of-line line check (EmitGuardLines), so data
        // that merely shares a page with a render target or a vertex buffer
        // proceeds without a synchronization. A page with a memory watch in
        // the access's direction (bit 5 read, bit 6 write) takes the same
        // out-of-line edge, to its watch test.
        private void GpuResultGuard(uint pc, int retired, bool write, int width)
        {
            Mov(15, 9); ShiftI(15, 5, 12);
            Emit(0x4D, 0x03, 0x7C, 0x24, 112); // ADD R15,[R12+CodePages]
            Emit(0x41, 0xF6, 0x07, write ? (byte)0x58 : (byte)0x28); // TEST BYTE [R15],flags
            int branch = Jcc(5);
            coldGuardLines.Add(new(branch, Position, pc, retired, write, Math.Max(1, width)));
        }

        // The direct RAM branch skips the alias checks entirely. A translated
        // operand has already been checked against its 4 KiB page boundary.
        // Returns the two RAM success edges; non-RAM falls through.
        private (int Direct, int Mirror) PhysicalRAM(int width, uint pc, int retired)
        {
            if (cpu!.Paging)
            {
                // Direct physical RAM is the hot case. A low or F0-F7 alias
                // maps to the same 64 MiB backing. The LEA cannot change flags.
                GroupI(7, 9, RAM.SIZE_RAM); int direct = Jcc(2);
                GroupI(7, 9, RAM.RAM_APERTURE); int low = Jcc(2);
                Emit(0x45, 0x8D, 0xB9); U32(0x10000000); // LEA R15D,[R9+10000000h]
                GroupI(7, 15, RAM.RAM_APERTURE); int nonRAM = Jcc(3);
                Patch(low, Position); GroupI(4, 9, RAM.RAM_MASK); int mirrored = Jump();
                Patch(nonRAM, Position);
                return (direct, mirrored);
            }
            GroupI(7, 9, (uint)(RAM.SIZE_RAM - width)); int ram = Jcc(6);
            GroupI(7, 9, RAM.RAM_APERTURE - (uint)(cpu.Paging ? 1 : width)); int lowAlias = Jcc(6);
            GroupI(7, 9, 0xF0000000); int below = Jcc(2);
            GroupI(7, 9, 0xF8000000u - (uint)(cpu.Paging ? 1 : width)); int above = Jcc(7);
            Patch(lowAlias, Position);
            if (cpu.Paging)
                GroupI(4, 9, RAM.RAM_MASK);
            else
            {
                Mov(15, 9); GroupI(4, 15, RAM.RAM_MASK);
                GroupI(7, 15, (uint)(RAM.SIZE_RAM - width));
                GuardMemoryFault(7, pc, retired, CPU.SplitAccess);
                Mov(9, 15);
            }
            // Combine both successful branches without duplicating a tail.
            int alias = Jump();
            Patch(below, Position); Patch(above, Position);
            // The caller emits the non-RAM path. Record the two success edges.
            return (ram, alias);
        }
        private void FinishPhysicalRAM((int Direct, int Mirror) ram)
        {
            Patch(ram.Direct, Position); Patch(ram.Mirror, Position);
        }
        // Bounds are checked against the cached guest segment *before* adding
        // its base. Checks and address arithmetic may not change guest flags.
        private void SegmentAddress(in Assembly.ICacheEntry op, uint pc, int width, int retired, bool flagsSaved = false, bool pageChecked = false)
        {
            if (!cpu!.FirmwareMode) return;
            int segment = CPU.SegmentIndex(op);
            SegmentDependencies |= 1 << segment;
            uint limit = cpu.SegmentLimit(op), @base = cpu.SegmentBase(op);
            // For a flat 4 GiB segment, an operand inside one linear page
            // cannot cross the segment limit. Split blocks still check the
            // original limit before any architectural state is committed.
            bool flat = cpu.SegmentUsable(op) && limit == uint.MaxValue && segment < 4 && @base == 0;
            if (flat && (width == 1 || pageChecked && cpu.Paging && width <= 4096)) return;
            if (!flagsSaved) SaveFlags();
            if (cpu.SegmentUsable(op) && limit >= (uint)(width - 1))
            {
                GroupI(7, 9, limit - (uint)(width - 1));
                GuardMemoryFault(7, pc, retired, CPU.HardwareUnavailable);
            }
            else GuardMemoryFault(-1, pc, retired, CPU.HardwareUnavailable);
            if (segment >= 4) StateMem(0x03, 9, 464 + segment * 16 + 4);
            else if (@base != 0) GroupI(0, 9, @base);
            if (!flagsSaved) RestoreFlags();
        }
        private void CheckData(in Assembly.ICacheEntry op, uint pc, int width, int retired, bool preserve = false, bool memoryInstruction = false, bool linear = false, bool keepFlagsSaved = false, int stringReadRegister = -1)
        {
            if (!cpu!.FirmwareMode)
            {
                CheckMemory(pc, width, retired, op.WritesMemory != 0, preserve);
                if (stringReadRegister >= 0) MemoryOp(width == 1 ? (byte)0x8A : (byte)0x8B, stringReadRegister, width * 8, false);
                return;
            }
            if (splitBlock)
            {
                if (!linear) SegmentAddress(op, pc, width, retired);
                SplitData(pc, width, retired, op.WritesMemory != 0, preserve);
                if (stringReadRegister >= 0) MemoryOp(width == 1 ? (byte)0x8A : (byte)0x8B, stringReadRegister, width * 8, false);
                return;
            }
            SaveFlags();
            if (!linear) SegmentAddress(op, pc, width, retired, flagsSaved: true, pageChecked: true);
            if (cpu.Paging) TranslatePaging(pc, width, retired, op.WritesMemory != 0, preserve);
            StateMem(0x8B, 13, 48, true);
            // The ordinary paged RAM operand is the fallthrough, not a taken
            // branch over a second copy of the guest instruction and MMIO exit.
            // Emit aliases, flash and device accesses after the entire CFG.
            if (cpu.Paging && memoryInstruction)
            {
                GroupI(7, 9, RAM.SIZE_RAM);
                int branch = Jcc(3); // JAE: physical address is not canonical RAM
                int ramEntry = Position;
                GpuResultGuard(pc, retired, op.WritesMemory != 0, width);
                if (!keepFlagsSaved) RestoreFlags();
                pendingColdBus = coldBus.Count;
                coldBus.Add(new(branch, ramEntry, -1, op, pc, width, retired,
                    !tailBlock && HasSectionSuccessor && fpChecked == 0 && !fpActivationEmitted));
                return;
            }
            var ram = PhysicalRAM(width, pc, retired);
            int done = -1;
            if (op.WritesMemory == 0 && cpu.HasROM)
            {
                GroupI(7, 9, RAM.FLASH_BASE); int below = Jcc(2);
                int above = -1;
                if (!cpu.Paging && width > 1) { GroupI(7, 9, uint.MaxValue - (uint)(width - 1)); above = Jcc(7); }
                StateMem(0x8B, 13, 80, true); GroupI(5, 9, RAM.FLASH_BASE);
                done = Jump(); Patch(below, Position); if (above >= 0) Patch(above, Position);
            }
            if (stringReadRegister >= 0)
            {
                // RAM and ROM retain their ordinary native load. The MMIO
                // edge resumes immediately after that load, not at a new PC.
                int branch = Jump();
                FinishPhysicalRAM(ram); GpuResultGuard(pc, retired, false, width); if (done >= 0) Patch(done, Position);
                RestoreFlags();
                MemoryOp(width == 1 ? (byte)0x8A : (byte)0x8B, stringReadRegister, width * 8, false);
                coldStringReads.Add(new(branch, Position, pc, width, retired, stringReadRegister, fpActivationEmitted));
                return;
            }
            if (memoryInstruction)
            {
                // Hardware only: capture the physical address and obtain the
                // operand through the real device bus. The direct RAM/ROM
                // branches jump over this entire path.
                StateMem(0x89, 9, 92); StateI(664, (uint)(width * 8));
                bool read = op.WritesMemory == 0 || op.Index is not
                    (Assembly.OpIndexes.ASM_MOV or Assembly.OpIndexes.ASM_SETCC);
                if (read)
                {
                    // Keep the actual native continuation, not a new guest
                    // block head. Only the prefix has retired on the request.
                    Emit(0x4C, 0x8D, 0x15); int resume = Position; U32(0);
                    StateMem(0x89, 10, 14784, true);
                    MovI(15, pc); Charge(retired); Exit(CPU.BusRead);
                    Patch(resume, Position, relax: false);
                    StateI(128, 0); StateI(14784, 0); StateI(14788, 0);
                }
                else StateI(88, 0);
                // LEA R13,[R12+88]; R9D=0. The guest operation uses
                // only this trusted operand, never the device's guest address.
                Emit(0x4D, 0x8D, 0x6C, 0x24, 88);
                MovI(9, 0); RestoreFlags();
                MemoryInstruction(op, pc, read ? 0 : retired);
                StateMem(0x8B, 13, 48, true);
                int count = read ? 1 : retired + 1;
                if (op.WritesMemory != 0)
                {
                    SaveFlags(); StateI(668, pc); StateI(672, op.Cycles); MovI(15, cpu.NextPC(pc, op.Length)); Charge(count); Exit(CPU.BusWrite);
                }
                else
                {
                    SaveFlags();
                    if (!tailBlock && HasSectionSuccessor && fpChecked == 0 && !fpActivationEmitted)
                    {
                        // The prefix was published before the hardware read.
                        // Continue the original native section when there is
                        // no architectural event to service (the quota is
                        // tested only at control transfers, see Finish).
                        TestState(12772, uint.MaxValue); int trace = Jcc(5);
                        TestState(408, 0x100); int trap = Jcc(5);
                        TestState(12724, uint.MaxValue); int irq = Jcc(5);
                        StateMem(0x8B, 10, 12832); RR(0x85, 10, 10); int ack = Jcc(9);
                        if (retired != 0)
                        {
                            GroupI(0, 14, (uint)retired);
                        }
                        RestoreFlags(); mmioContinuation = Jump();
                        Patch(trace, Position); Patch(trap, Position);
                        Patch(irq, Position); Patch(ack, Position);
                    }
                    MovI(15, cpu.NextPC(pc, op.Length)); Charge(count); Exit(CPU.InterruptBoundary);
                }
            }
            else
                GuardMemoryFault(-1, pc, retired, CPU.HardwareUnavailable);
            FinishPhysicalRAM(ram); GpuResultGuard(pc, retired, op.WritesMemory != 0, width); if (done >= 0) Patch(done, Position); if (!keepFlagsSaved) RestoreFlags();
        }
        // In paging mode the emitted memory path uses the pinned guest TLB.
        // No managed call on a hit; a miss retires only preceding instructions.
        private void TranslatePaging(uint pc, int width, int retired, bool write, bool preserve)
        {
            // Caller saved guest arithmetic flags. A refill branches to a
            // native cold section, then retries this exact translation without
            // charging prior instructions or publishing a new block head.
            if (width > 1)
            {
                Mov(15, 9); GroupI(4, 15, 0xFFF); GroupI(7, 15, (uint)(4096 - width));
                GuardMemoryFault(7, pc, retired, CPU.SplitAccess);
            }
            if (preserve) StateMem(0x89, 10, 120);
            int retry = Position;
            Mov(15, 9); ShiftI(15, 5, 12); StateMem(0x8B, 10, 104, true);
            Emit(0x47, 0x8B, 0x3C, 0xBA); // MOV R15D,[R10+R15*4]
            Emit(0x41, 0xF6, 0xC7, write ? (byte)4 : (byte)1); // TEST R15B, permission
            coldRefills.Add(new(Jcc(4), retry, pc, retired, write));
            GroupI(4, 15, 0xFFFFF000); GroupI(4, 9, 0xFFF); RR(0x09, 15, 9);
            if (preserve) StateMem(0x8B, 10, 120);
        }
        // Only emitted into the one-instruction split block. Each byte is mapped
        // before the guest operation runs. A miss restarts the whole instruction;
        // no guest register, stack pointer, flags or memory store has committed.
        // Both operands of a string/stack instruction use this same path, and
        // R10 is retained when it contains the first operand.
        private void SplitData(uint pc, int width, int retired, bool write, bool preserve)
        {
            SaveFlags();
            StateMem(0x89, 9, 132);
            if (preserve) StateMem(0x89, 10, 120);
            for (int i = 0; i < width; i++)
            {
                StateMem(0x8B, 9, 132);
                if (i != 0) GroupI(0, 9, (uint)i);
                if (cpu!.Paging)
                {
                    Mov(15, 9); ShiftI(15, 5, 12); StateMem(0x8B, 10, 104, true);
                    Emit(0x47, 0x8B, 0x3C, 0xBA);
                    Emit(0x41, 0xF7, 0xC7); U32(write ? 4u : 1u); int hit = Jcc(5);
                    StateMem(0x89, 9, 72); StateI(124, write ? 1u : 0u);
                    MovI(15, pc); Charge(retired); Exit(CPU.PageMiss);
                    Patch(hit, Position);
                    GroupI(4, 15, 0xFFFFF000); GroupI(4, 9, 0xFFF); RR(0x09, 15, 9);
                }
                StateMem(0x8B, 13, 48, true);
                GroupI(7, 9, RAM.RAM_APERTURE); int low = Jcc(2);
                GroupI(7, 9, 0xF0000000); int below = Jcc(2);
                GroupI(7, 9, 0xF8000000); int shadow = Jcc(2);
                Patch(below, Position);
                int rom = -1;
                if (!write && cpu.FirmwareMode && cpu.HasROM)
                {
                    GroupI(7, 9, RAM.FLASH_BASE); int notROM = Jcc(2);
                    StateMem(0x8B, 13, 80, true); GroupI(5, 9, RAM.FLASH_BASE);
                    rom = Jump(); Patch(notROM, Position);
                }
                StateMem(0x89, 9, 72); StateI(12820, CPU.NativeMemoryUnavailable); MovI(15, pc); Charge(retired); Exit(CPU.HardwareUnavailable);
                Patch(low, Position); Patch(shadow, Position);
                GroupI(4, 9, RAM.RAM_MASK);
                GpuResultGuard(pc, retired, write, 1); // before any byte of the operand is used
                if (write) StateMem(0x89, 9, 10664 + i * 4);
                if (rom >= 0) Patch(rom, Position);
                MemoryOp(0x8A, 15, 8, false);
                StateMem(0x88, 15, 10152 + i);
            }
            // Native guest operation sees only the trusted contiguous operand.
            Emit(0x4D, 0x8D, 0xAC, 0x24); U32(10152); // LEA R13,[R12+WideSplit]
            MovI(9, 0);
            if (preserve) StateMem(0x8B, 10, 120);
            RestoreFlags();
        }
        // Guest memory operand: [R13+R9], only after CheckMemory. For AH..BH,
        // borrow RDI as a full pointer and restore it without changing flags.
        // The base is R13 (backing set by the checked path) or R15 (fast
        // translation bias, whose R9 is still the linear address).
        private void MemoryOp(byte opcode, int reg, int width, bool extended, bool highByte = false, bool locked = false)
        {
            if (highByte)
            {
                Mov(10, 7, 64);
                if (pinned) { Emit(0x49, 0x8D); PinnedOperand(7); } // LEA RDI,[R13+n]
                else if (memBase == 15) Emit(0x4B, 0x8D, 0x3C, 0x0F); // LEA RDI,[R15+R9]
                else Emit(0x4B, 0x8D, 0x7C, 0x0D, 0x00); // LEA RDI,[R13+R9]
                if (locked) Emit(0xF0);
                Opcode(opcode, extended); Emit((byte)(((reg & 7) << 3) | 7)); Mov(7, 10, 64);
                return;
            }
            if (locked) Emit(0xF0);
            Prefix(width);
            if (pinned) { Rex(false, reg, 0, 13); Opcode(opcode, extended); PinnedOperand(reg); return; }
            Rex(false, reg, 9, memBase); Opcode(opcode, extended);
            if (memBase == 15) Emit((byte)(0x04 | ((reg & 7) << 3)), 0x0F);
            else Emit((byte)(0x44 | ((reg & 7) << 3)), 0x0D, 0x00);
        }
        private void CheckCodeWrite(int width, uint next, int retired, bool dynamicTarget = false, bool repeat = false, bool flagsSaved = false)
        {
            if (splitBlock)
            {
                // All physical destinations were validated before the guest op.
                // Scatter the result natively, then invalidate both physical
                // pages before any further guest instruction can execute.
                SaveFlags(); StateMem(0x8B, 13, 48, true);
                for (int i = 0; i < width; i++)
                {
                    StateMem(0x8B, 9, 10664 + i * 4);
                    StateMem(0x8A, 15, 10152 + i); MemoryOp(0x88, 15, 8, false);
                }
                StateI(68, (uint)width);
                if (dynamicTarget) StateMem(0x8B, 15, 76); else MovI(15, next);
                Charge(retired, repeat); Exit(CPU.SplitWrite); return;
            }
            if (!flagsSaved) SaveFlags();
            StateMem(0x8B, 10, 112, true);
            Mov(15, 9); ShiftI(15, 5, 12);
            // TEST BYTE PTR [R10+R15],3 -- published code or an armed attachment watch.
            Emit(0x43, 0xF6, 0x04, 0x3A, 0x03);
            bool twoPages = width > 1 && !cpu!.Paging;
            int first = -1;
            if (twoPages)
            {
                first = Jcc(5);
                Emit(0x45, 0x8D, 0xB9); U32((uint)(width - 1)); // LEA R15D,[R9+width-1]
                ShiftI(15, 5, 12); Emit(0x43, 0xF6, 0x04, 0x3A, 0x03);
            }
            int clean = Jcc(4);
            if (first >= 0) Patch(first, Position);
            // The uncommon code-page path uses a single native chain section
            // rather than emitting a byte-by-byte slot probe at every store.
            StateMem(0x89, 9, 64); StateI(68, (uint)width);
            Emit(0x4C, 0x8D, 0x15); int continuation = Position; U32(0);
            Emit(0x4C, 0x89, 0x54, 0x24, 0x20);
            Exit(CPU.NativeCodeCheck);
            Patch(continuation, Position);
            int noInstruction = Jcc(4);
            if (dynamicTarget) StateMem(0x8B, 15, 76); else MovI(15, next);
            Charge(retired, repeat); Exit(CPU.CodeWrite);
            Patch(clean, Position); if (noInstruction >= 0) Patch(noInstruction, Position); RestoreFlags();
        }
    }
}
