using System.Buffers.Binary;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;
using Processor = PX86.XBOXEmulator.CPU.CPU;

namespace PX86.XBOXEmulator.Debugger;

// The bytes the instruction a write watch stopped is about to store, from the registers and memory
// it would take them from. Instructions that store something else (PUSHA, far calls, BCD, tasks)
// are not known.
internal static unsafe class StoredValue
{
    internal static bool Read(Processor cpu, uint physical, Span<byte> value)
    {
        uint pc = cpu.PC;
        byte* code = stackalloc byte[Assembly.MaximumLength];
        int available = 0;
        while (available < Assembly.MaximumLength && cpu.memory.ReadDebug(pc + (uint)available, out code[available]) >= 0) available++;
        Assembly.ICacheEntry op = default;
        int index = Assembly.Fetch(code, available, cpu.Code32, cpu.Code32, ref op);
        if (index < 0 || Assembly.FetchRegs(code, available, index, ref op) < 0) return false;

        var state = cpu.runState;
        byte* fp = (byte*)state->GuestFP; // FXSAVE image; the chain stored it when it left
        int size = value.Length;
        ulong stored;
        switch (op.Index)
        {
            case Op.ASM_MOV: case Op.ASM_XCHG:
                stored = op.ImmediateSize != 0 && op.Opcode is 0xC6 or 0xC7 ? op.Immediate : op.HasModRM != 0 ? Register(cpu, op.Reg, size) : cpu.GPr[0];
                break;
            case Op.ASM_STOS: stored = cpu.GPr[0]; break;
            case Op.ASM_MOVS:
                uint source = cpu.GPr[6];
                return ReadMemory(cpu, cpu.SegmentBase(op) + (op.AddressSize == 16 ? source & 0xFFFF : source), value);
            case Op.ASM_PUSH:
                if (op.HasModRM != 0) return op.AddressSize == 32 && ReadMemory(cpu, Operand(cpu, op), value);
                if (op.ImmediateSize == 0) stored = cpu.GPr[op.Opcode & 7];
                else stored = op.ImmediateSize == 1 ? (uint)(sbyte)op.Immediate : op.Immediate;
                break;
            case Op.ASM_CALL: stored = cpu.NextPC(pc, op.Length) - cpu.CSBase; break;
            case Op.ASM_ADD: case Op.ASM_ADC: case Op.ASM_SUB: case Op.ASM_SBB: case Op.ASM_AND: case Op.ASM_OR: case Op.ASM_XOR:
            case Op.ASM_INC: case Op.ASM_DEC: case Op.ASM_NEG: case Op.ASM_NOT:
                if (size > 4 || physical > RAM.SIZE_RAM - 4) return false;
                uint old = *(uint*)((byte*)state->MainRAM + physical);
                uint with = op.ImmediateSize == 0 ? Register(cpu, op.Reg, size) : op.ImmediateSize == 1 ? (uint)(sbyte)op.Immediate : op.Immediate;
                uint carry = cpu.EFLAGS & 1;
                stored = op.Index switch
                {
                    Op.ASM_ADD => old + with, Op.ASM_ADC => old + with + carry, Op.ASM_SUB => old - with, Op.ASM_SBB => old - with - carry,
                    Op.ASM_AND => old & with, Op.ASM_OR => old | with, Op.ASM_XOR => old ^ with,
                    Op.ASM_INC => old + 1, Op.ASM_DEC => old - 1, Op.ASM_NEG => 0 - old, _ => ~old
                };
                break;
            case Op.ASM_MOVSS: case Op.ASM_MOVAPS: case Op.ASM_MOVNTPS: case Op.ASM_MOVLPS: case Op.ASM_MOVHPS:
                if (size > 16) return false;
                new ReadOnlySpan<byte>(fp + 160 + op.Reg * 16 + (op.Index == Op.ASM_MOVHPS ? 8 : 0), op.Index == Op.ASM_MOVHPS ? Math.Min(size, 8) : size).CopyTo(value);
                return true;
            case Op.ASM_MOVD: case Op.ASM_MOVQ: case Op.ASM_MOVNTQ:
                if (size > 8) return false;
                // The MMX registers are the x87 ones by number; the image holds those from the top of stack.
                stored = *(ulong*)(fp + 32 + ((op.Reg - Top(fp)) & 7) * 16);
                break;
            case Op.ASM_FST: case Op.ASM_FSTP:
                if (size == 10) { new ReadOnlySpan<byte>(fp + 32, 10).CopyTo(value); return true; }
                if (size is not (4 or 8) || !Narrow(*(ulong*)(fp + 32), *(ushort*)(fp + 40), *(ushort*)fp, size, out stored)) return false;
                break;
            case Op.ASM_FNSTCW: stored = *(ushort*)fp; break;
            default: return false;
        }
        if (size > 8) return false;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, stored);
        bytes[..size].CopyTo(value);
        return true;
    }

    private static int Top(byte* fp) => (*(ushort*)(fp + 2) >> 11) & 7;
    private static uint Register(Processor cpu, int register, int size) =>
        size == 1 && register >= 4 ? cpu.GPr[register - 4] >> 8 : cpu.GPr[register];

    private static bool ReadMemory(Processor cpu, uint linear, Span<byte> value)
    {
        for (int i = 0; i < value.Length; i++)
            if (cpu.memory.ReadDebug(linear + (uint)i, out value[i]) < 0) return false;
        return true;
    }

    // The linear address of a 32-bit ModR/M memory operand.
    private static uint Operand(Processor cpu, in Assembly.ICacheEntry op)
    {
        uint address = (uint)op.Displacement;
        if (op.HasSIB != 0)
        {
            if (op.SIBBase != 5 || op.Mod != 0) address += cpu.GPr[op.SIBBase];
            if (op.SIBIndex != 4) address += cpu.GPr[op.SIBIndex] << op.SIBScale;
        }
        else if (op.Rm != 5 || op.Mod != 0) address += cpu.GPr[op.Rm];
        return cpu.SegmentBase(op) + address;
    }

    // An extended real as the double or single a store makes of it, exact or rounded to nearest.
    // False when another rounding mode would decide, and for what is not an ordinary number of the
    // narrower kind.
    private static bool Narrow(ulong mantissa, ushort head, ushort control, int size, out ulong stored)
    {
        int bits = size == 8 ? 52 : 23, bias = size == 8 ? 1023 : 127;
        stored = (ulong)(head >> 15) << (size * 8 - 1);
        int exponent = head & 0x7FFF;
        if (exponent == 0 && mantissa == 0) return true;
        exponent += bias - 16383;
        if (mantissa >> 63 == 0 || exponent <= 0) return false;
        int drop = 63 - bits;
        ulong kept = mantissa >> drop, rest = mantissa << (64 - drop);
        if (rest != 0 && (control & 0xC00) != 0) return false;
        if (rest > 1UL << 63 || rest == 1UL << 63 && (kept & 1) != 0) kept++;
        if (kept >> (bits + 1) != 0) { kept >>= 1; exponent++; }
        if (exponent >= bias * 2 + 1) return false;
        stored |= (ulong)exponent << bits | kept & ((1UL << bits) - 1);
        return true;
    }
}
