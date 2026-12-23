using ConsoleDebug.V1;

namespace PX86.Grpc;

// Where an instruction goes, from its own bytes (in guest order; `code` may run on past it):
// branch, call, return, the static target, whether the next instruction runs with it, and
// whether a jump or return is conditional (falls through otherwise).
internal static class CodeFlow
{
    internal readonly record struct Result(InstructionFlow Flow, ulong? Target = null, bool DelaySlot = false, bool Conditional = false);

    private static readonly Result Normal = new(InstructionFlow.Normal);

    // Whether every instruction has the processor's InstructionBytes.
    internal static bool FixedWidth(string isa) => isa.StartsWith("mips") || isa.StartsWith("arm") || isa is "thumb" or "rsp" or "sh2" or "sh4" or "ppc-750cl";

    internal static Result Of(string isa, ReadOnlySpan<byte> code, int width, ulong pc, string text) => isa switch
    {
        "mips-r5900" or "mips-r3000" => Mips(Little(code), (uint)pc),
        "mips-vr4300" => Mips(Big(code), (uint)pc),
        "rsp" => Rsp(Big(code), (uint)pc),
        "arm-v5te" or "arm-v4t" or "arm-v3" => Arm(Little(code), (uint)pc),
        "thumb" => Thumb(code, (uint)pc),
        "sh2" => SuperH((ushort)(code[0] << 8 | code[1]), (uint)pc),
        "sh4" => SuperH((ushort)(code[1] << 8 | code[0]), (uint)pc),
        "ppc-750cl" => PowerPC(Big(code), (uint)pc),
        "x86" => X86(code, width, (uint)pc),
        "sm83" => Z80(code, width, (uint)pc, sm83: true),
        "z80" => Z80(code, width, (uint)pc, sm83: false),
        "6502" => M6502(code, width, (uint)pc, wide: false),
        "65816" => M6502(code, width, (uint)pc, wide: true),
        "spc700" => Spc700(code, width, (uint)pc),
        "gsu" => Gsu(code, width, (uint)pc),
        "m68000" => M68000(code, (uint)pc),
        "gc-dsp" => GcDsp(code),
        "dsp56300" => Dsp56300(code, (uint)pc),
        _ => default
    };

    private static uint Little(ReadOnlySpan<byte> b) => b.Length < 4 ? 0 : (uint)(b[0] | b[1] << 8 | b[2] << 16 | b[3] << 24);
    private static uint Big(ReadOnlySpan<byte> b) => b.Length < 4 ? 0 : (uint)(b[3] | b[2] << 8 | b[1] << 16 | b[0] << 24);
    private static Result Jump(ulong? target = null, bool slot = false) => new(InstructionFlow.Jump, target, slot);
    private static Result Branch(ulong? target = null, bool slot = false) => new(InstructionFlow.Branch, target, slot);
    private static Result Call(ulong? target = null, bool slot = false) => new(InstructionFlow.Call, target, slot);
    private static Result Return(bool slot = false) => new(InstructionFlow.Return, null, slot);
    private static readonly Result Syscall = new(InstructionFlow.Syscall);

    private static Result Mips(uint word, uint pc)
    {
        uint near = pc + 4 + (uint)((short)word << 2);
        uint far = ((pc + 4) & 0xF0000000) | ((word & 0x3FFFFFF) << 2);
        int rs = (int)(word >> 21) & 31, rt = (int)(word >> 16) & 31;
        switch (word >> 26)
        {
            case 0:
                return (word & 63) switch { 8 => rs == 31 ? Return(true) : Jump(null, true), 9 => Call(null, true), 12 => Syscall, _ => Normal };
            case 1:
                if ((rt & 0x1C) == 0x10) return Call(near, true); // the linking branches
                return (rt & 0x1C) == 0 ? Branch(near, true) : Normal;
            case 2: return Jump(far, true);
            case 3: return Call(far, true);
            case 4: return rs == rt ? Jump(near, true) : Branch(near, true);
            case 5 or 6 or 7 or 20 or 21 or 22 or 23: return Branch(near, true);
            case 16 or 17 or 18:
                if (rs == 8) return Branch(near, true);
                return word == 0x42000018 ? Return() : Normal;
            default: return Normal;
        }
    }

    private static Result Rsp(uint word, uint pc)
    {
        if (word >> 26 is 16 or 17 or 18 or 20 or 21 or 22 or 23) return Normal; // no such branches
        Result flow = Mips(word, pc);
        return flow with { Target = flow.Target & 0xFFF };
    }

    private static Result Arm(uint word, uint pc) => ArmAlways(word, pc) with { Conditional = word >> 28 < 14 };

    private static Result ArmAlways(uint word, uint pc)
    {
        uint condition = word >> 28;
        uint near = pc + 8 + (uint)((int)(word << 8) >> 6);
        if (condition == 15) return (word & 0xFE000000) == 0xFA000000 ? Call(near + ((word >> 23) & 2)) : Normal;
        if ((word & 0x0FFFFFF0) == 0x012FFF10) return (word & 15) == 14 ? Return() : Jump();
        if ((word & 0x0FFFFFF0) == 0x012FFF30) return Call();
        if ((word & 0x0E000000) == 0x0A000000)
            return (word & 0x01000000) != 0 ? Call(near) : condition == 14 ? Jump(near) : Branch(near);
        if ((word & 0x0F000000) == 0x0F000000) return Syscall;
        bool stack = ((word >> 16) & 15) == 13;
        if ((word & 0x0E108000) == 0x08108000 || (word & 0x0C10F000) == 0x0410F000) return stack ? Return() : Jump(); // loads of PC
        // A data-processing result in PC (not a test, multiply or halfword transfer).
        if ((word & 0x0C00F000) == 0x0000F000 && ((word >> 23) & 3) != 2 && ((word & 0x02000000) != 0 || (word & 0x90) != 0x90))
            return (word & 0x0FFFFFFF) is 0x01A0F00E or 0x01B0F00E || (word & 0x0FFFF000) == 0x025EF000 ? Return() : Jump();
        return Normal;
    }

    private static Result Thumb(ReadOnlySpan<byte> code, uint pc)
    {
        uint op = (uint)(code[0] | code[1] << 8);
        switch (op >> 12)
        {
            case 13:
                return (op >> 8 & 15) switch { 15 => Syscall, 14 => Normal, _ => Branch(pc + 4 + (uint)((sbyte)op << 1)) };
            case 14: return (op & 0x800) != 0 ? Call() : Jump(pc + 4 + (uint)((int)(op << 21) >> 20));
            case 15:
                if ((op & 0x800) != 0 || code.Length < 4) return Call();
                uint low = (uint)(code[2] | code[3] << 8);
                uint target = pc + 4 + (uint)((int)(op << 21) >> 9) + ((low & 0x7FF) << 1);
                return Call((low & 0x1000) == 0 ? target & ~3u : target);
        }
        if ((op & 0xFF87) == 0x4700 || (op & 0xFF87) == 0x4687) return (op >> 3 & 15) == 14 ? Return() : Jump();
        if ((op & 0xFF87) == 0x4780) return Call();
        return (op & 0xFF00) == 0xBD00 ? Return() : Normal;
    }

    private static Result SuperH(uint op, uint pc)
    {
        uint near = pc + 4 + (uint)((sbyte)op << 1), far = pc + 4 + (uint)((int)(op << 20) >> 19);
        switch (op >> 8)
        {
            case 0x89 or 0x8B: return Branch(near);
            case 0x8D or 0x8F: return Branch(near, true);
            case 0xC3: return Syscall;
        }
        if (op >> 12 == 10) return Jump(far, true);
        if (op >> 12 == 11) return Call(far, true);
        if (op is 0x000B or 0x002B) return Return(true);
        return (op & 0xF0FF) switch { 0x0023 or 0x402B => Jump(null, true), 0x0003 or 0x400B => Call(null, true), _ => Normal };
    }

    private static Result PowerPC(uint word, uint pc)
    {
        bool link = (word & 1) != 0, always = (word >> 21 & 20) == 20;
        uint origin = (word & 2) != 0 ? 0 : pc;
        switch (word >> 26)
        {
            case 16:
                uint near = origin + (uint)(short)(word & 0xFFFC);
                return link ? Call(near) : always ? Jump(near) : Branch(near);
            case 17: return Syscall;
            case 18:
                uint far = origin + (uint)((int)((word & 0x3FFFFFC) << 6) >> 6);
                return link ? Call(far) : Jump(far);
            case 19:
                return (word >> 1 & 0x3FF) switch { 16 => link ? Call() : Return() with { Conditional = !always }, 528 => link ? Call() : Jump() with { Conditional = !always }, 50 => Return(), _ => Normal };
            default: return Normal;
        }
    }

    private static Result X86(ReadOnlySpan<byte> code, int width, uint pc)
    {
        int at = 0;
        while (at < width - 1 && code[at] is 0x66 or 0x67 or 0xF0 or 0xF2 or 0xF3 or 0x2E or 0x36 or 0x3E or 0x26 or 0x64 or 0x65) at++;
        byte op = code[at++];
        // A relative operand is what is left of the instruction.
        uint Near(ReadOnlySpan<byte> rest) => pc + (uint)width + (uint)(rest.Length switch
        {
            1 => (sbyte)rest[0], 2 => (short)(rest[0] | rest[1] << 8), 4 => (int)Little(rest), _ => 0
        });
        switch (op)
        {
            case 0xE8: return Call(Near(code[at..width]));
            case 0x9A: return Call();
            case 0xE9 or 0xEB: return Jump(Near(code[at..width]));
            case 0xEA: return Jump();
            case >= 0x70 and <= 0x7F or >= 0xE0 and <= 0xE3: return Branch(Near(code[at..width]));
            case 0xC2 or 0xC3 or 0xCA or 0xCB or 0xCF: return Return();
            case 0xCC or 0xCD or 0xCE: return Syscall;
            case 0xFF when at < width:
                return (code[at] >> 3 & 7) switch { 2 or 3 => Call(), 4 or 5 => Jump(), _ => Normal };
            case 0x0F when at < width:
                byte second = code[at++];
                return second is >= 0x80 and <= 0x8F ? Branch(Near(code[at..width]))
                    : second == 0x34 ? Syscall : second == 0x35 ? Return() : second == 0x0B ? new(InstructionFlow.Invalid) : Normal;
            default: return Normal;
        }
    }

    private static Result Z80(ReadOnlySpan<byte> code, int width, uint pc, bool sm83)
    {
        int at = 0;
        if (!sm83)
        {
            while (at < width - 1 && code[at] is 0xDD or 0xFD) at++;
            if (code[at] == 0xED) return at + 1 < width && (code[at + 1] & 0xC7) == 0x45 ? Return() : Normal;
        }
        byte op = code[at++];
        if (op == 0xCB) return Normal;
        uint near = at < width ? (pc + (uint)width + (uint)(sbyte)code[at]) & 0xFFFF : 0;
        uint far = at + 1 < width ? (uint)(code[at] | code[at + 1] << 8) : 0;
        switch (op)
        {
            case 0x18: return Jump(near);
            case 0x20 or 0x28 or 0x30 or 0x38: return Branch(near);
            case 0x10 when !sm83: return Branch(near);
            case 0xC3: return Jump(far);
            case 0xE9: return Jump();
            case 0xCD: return Call(far);
            case 0xC9: return Return();
            case 0xD9 when sm83: return Return();
        }
        if ((op & 0xC7) == 0xC7) return Call((uint)(op & 0x38));
        if (sm83 && op >= 0xE0) return Normal; // I/O loads there
        return (op & 0xC7) switch { 0xC0 => Return() with { Conditional = true }, 0xC2 => Branch(far), 0xC4 => Call(far), _ => Normal };
    }

    private static Result M6502(ReadOnlySpan<byte> code, int width, uint pc, bool wide)
    {
        uint bank = pc & 0xFF0000;
        byte op = code[0];
        uint far = width >= 3 ? bank | (uint)(code[1] | code[2] << 8) : 0;
        uint Near(int offset) => bank | (pc + (uint)width + (uint)offset) & 0xFFFF;
        switch (op)
        {
            case 0x00: return Syscall;
            case 0x20: return Call(far);
            case 0x4C: return Jump(far);
            case 0x6C: return Jump();
            case 0x40 or 0x60: return Return();
        }
        if ((op & 0x1F) == 0x10) return width >= 2 ? Branch(Near((sbyte)code[1])) : Branch();
        if (!wide) return Normal;
        uint longer = width >= 4 ? (uint)(code[1] | code[2] << 8 | code[3] << 16) : 0;
        return op switch
        {
            0x02 => Syscall, 0x22 => Call(longer), 0xFC => Call(), 0x5C => Jump(longer), 0x7C or 0xDC => Jump(), 0x6B => Return(),
            0x80 when width >= 2 => Jump(Near((sbyte)code[1])), 0x82 when width >= 3 => Jump(Near((short)(code[1] | code[2] << 8))), _ => Normal
        };
    }

    private static Result Spc700(ReadOnlySpan<byte> code, int width, uint pc)
    {
        byte op = code[0];
        uint far = width >= 3 ? (uint)(code[1] | code[2] << 8) : 0;
        uint near = width >= 2 ? (pc + (uint)width + (uint)(sbyte)code[width - 1]) & 0xFFFF : 0;
        switch (op)
        {
            case 0x3F: return Call(far);
            case 0x4F: return Call(width >= 2 ? 0xFF00u | code[1] : null);
            case 0x5F: return Jump(far);
            case 0x1F: return Jump();
            case 0x2F: return Jump(near);
            case 0x0F: return Syscall;
            case 0x6F or 0x7F: return Return();
            case 0x2E or 0xDE or 0x6E or 0xFE: return Branch(near);
        }
        if ((op & 0x0F) == 1) return Call();
        return (op & 0x1F) == 0x10 || (op & 0x0F) == 3 ? Branch(near) : Normal;
    }

    private static Result Gsu(ReadOnlySpan<byte> code, int width, uint pc)
    {
        uint near = width >= 2 ? pc & 0xFF0000 | (pc + 2 + (uint)(sbyte)code[1]) & 0xFFFF : 0;
        return code[0] switch
        {
            0x05 => Jump(near, true), >= 0x06 and <= 0x0F => Branch(near, true), 0x9B => Return(true), >= 0x98 and <= 0x9D => Jump(null, true), // R11 is the link
            0x3C => Branch(null, true), 0xFF when width >= 3 => Jump(pc & 0xFF0000 | (uint)(code[1] | code[2] << 8), true), _ => Normal
        };
    }

    private static Result M68000(ReadOnlySpan<byte> code, uint pc)
    {
        uint op = (uint)(code[0] << 8 | code[1]);
        uint extension = code.Length >= 4 ? (uint)(short)(code[2] << 8 | code[3]) : 0;
        uint near = (pc + 2 + ((op & 0xFF) == 0 ? extension : (uint)(sbyte)op)) & 0xFFFFFF;
        if (op >> 12 == 6) return (op >> 8 & 15) switch { 0 => Jump(near), 1 => Call(near), _ => Branch(near) };
        if (op is 0x4E73 or 0x4E75 or 0x4E77) return Return();
        if ((op & 0xFFF0) == 0x4E40) return Syscall;
        if ((op & 0xF0F8) == 0x50C8) return Branch((pc + 2 + extension) & 0xFFFFFF);
        if ((op & 0xFF80) != 0x4E80) return Normal;
        uint? target = (op & 0x3F) switch
        {
            0x38 => extension & 0xFFFFFF, 0x39 when code.Length >= 6 => (uint)(code[3] << 16 | code[4] << 8 | code[5]),
            0x3A => (pc + 2 + extension) & 0xFFFFFF, _ => null
        };
        return (op & 0x40) == 0 ? Call(target) : Jump(target);
    }

    private static Result GcDsp(ReadOnlySpan<byte> code)
    {
        uint op = (uint)(code[0] << 8 | code[1]);
        uint? next = code.Length >= 4 ? (uint)(code[2] << 8 | code[3]) : null;
        bool always = (op & 15) == 15;
        return (op & 0xFFF0) switch
        {
            0x0290 => always ? Jump(next) : Branch(next), 0x02B0 => Call(next), 0x02D0 or 0x02F0 => Return(),
            _ => (op & 0xFF10) switch { 0x1700 => Jump(), 0x1710 => Call(), _ => Normal }
        };
    }

    // By its mnemonic. Program addresses are words here, four bytes apart to the debugger.
    private static Result Dsp56300(ReadOnlySpan<byte> code, uint pc)
    {
        // Its addresses count words, a word is four bytes here.
        DSP56300.ICacheEntry op = default;
        if (DSP56300.Decode(Little(code), code.Length < 8 ? 0 : Little(code[4..]) & 0xFFFFFF, ref op) < 0) return Normal;
        ulong From(uint distance) => (ulong)(pc / 4 + distance & 0xFFFFFF) * 4;
        ulong? jump = op.Form == 1 ? null : op.Reg0 * 4UL, branch = op.Form % 3 == 2 ? null : From(op.Reg0);
        switch (op.Index)
        {
            case DSP56300.OpIndexes.ASM_RTS or DSP56300.OpIndexes.ASM_RTI: return Return();
            case DSP56300.OpIndexes.ASM_JMP: return Jump(jump);
            case DSP56300.OpIndexes.ASM_JCC: return Branch(jump);
            case DSP56300.OpIndexes.ASM_JSR or DSP56300.OpIndexes.ASM_JSCC: return Call(jump);
            case DSP56300.OpIndexes.ASM_BRA: return Jump(branch);
            case DSP56300.OpIndexes.ASM_BCC: return Branch(branch);
            case DSP56300.OpIndexes.ASM_BSR or DSP56300.OpIndexes.ASM_BSCC: return Call(branch);
            case DSP56300.OpIndexes.ASM_JSET or DSP56300.OpIndexes.ASM_JCLR: return Branch(op.Reg2 * 4UL);
            case DSP56300.OpIndexes.ASM_JSSET or DSP56300.OpIndexes.ASM_JSCLR: return Call(op.Reg2 * 4UL);
            case DSP56300.OpIndexes.ASM_BRSET or DSP56300.OpIndexes.ASM_BRCLR: return Branch(From(op.Reg2));
            case DSP56300.OpIndexes.ASM_BSSET or DSP56300.OpIndexes.ASM_BSCLR: return Call(From(op.Reg2));
        }
        return Normal;
    }
}
