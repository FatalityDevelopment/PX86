using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.N64Emulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "n64";
    public override string Name => "Nintendo 64";
    public override Processor[] Processors { get; } =
    [
        new("vr4300", "VR4300", "mips-vr4300", 32, [.. Mips(64), new("pc", 64, 32, Group: "special"),
            new("hi", 64, 33, Group: "special"), new("lo", 64, 34, Group: "special"),
            .. Bank("cop0.", 32, 64, 1, "cop0", 0), .. Bank("f", 32, 64, 2, "fpu"),
            new("fcr31", 32, 31, 3, "fpu")], 0, true, 4),
        new("rsp", "RSP", "rsp", 12, [.. Mips(32), new("pc", 32, 32, Group: "special"),
            .. Bank("vec", 32, 128, 2, "vector")], 1, true, 4)
    ];

    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, uint address) => Debugger.SetBreakPoint(processor, address, 1, 8);
    public override bool RemoveBreakpoint(int processor, uint address) => Debugger.ClearBreakPoint(processor, address);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool SupportsStepOver => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => Debugger.cpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor, bool over)
    {
        if (!over) return Debugger.CpuStep(processor);
        Debugger.CpuStepOver(processor);
        return true;
    }

    public override MemorySpace[] Spaces { get; } = [new("vr4300", 0, 1UL << 32, false), new("rsp", 1, 4096, false, 0x04001000)];
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        if (processor == 0 && Debugger.cpu != null && Debugger.cpu.runState != null)
        {
            var cpu = Debugger.cpu;
            if (category == 0 && index < 32 && cpu.GPr != null)
            {
                if (writing && index != 0) cpu.GPr[index].u64 = value;
                else if (writing) valid = false;
                else value = index == 0 ? 0 : cpu.GPr[index].u64;
            }
            else if (category == 0 && index == 32)
            {
                if (writing)
                {
                    if ((value & 3) != 0) return false;
                    cpu.runState->GlobalIndex = value >> 2;
                    cpu.runState->BranchPending = 0;
                    cpu.runState->SkipDelay = 0;
                    cpu.runState->ExecRAM = null;
                }
                else value = cpu.runState->GlobalIndex << 2;
            }
            else if (category == 0 && (index == 33 || index == 34) && cpu.HIlo != null)
            {
                if (writing) cpu.HIlo[index - 33].u64 = value;
                else value = cpu.HIlo[index - 33].u64;
            }
            else if (category == 1 && index < 32 && !writing && cpu.CPr != null)
                value = cpu.CPr[index];
            else if (category == 2 && index < 32)
            {
                if (writing) cpu.FPU_REGISTERS[index] = value;
                else value = cpu.FPU_REGISTERS[index];
            }
            else if (category == 3 && index == 31)
            {
                if (writing) cpu.runState->FCR31 = (uint)value & 0x0183FFFF;
                else value = cpu.runState->FCR31;
            }
            else valid = false;
        }
        else if (processor == 1 && Debugger.rsp != null && Debugger.rsp.State != null)
        {
            var state = Debugger.rsp.State;
            if (category == 0 && index < 32)
            {
                if (writing && index != 0) state->Gpr[index] = (uint)value;
                else if (writing) valid = false;
                else value = index == 0 ? 0 : state->Gpr[index];
            }
            else if (category == 0 && index == 32)
            {
                if (writing)
                {
                    if ((value & 3) != 0 || value > 0xFFC) return false;
                    state->PC = (uint)value;
                    state->IsBranching = 0;
                }
                else value = state->PC;
            }
            else if (category == 2 && index < 32)
            {
                if (writing) bytes[..16].CopyTo(new Span<byte>(state->Vector + index * 8, 16));
                else new ReadOnlySpan<byte>(state->Vector + index * 8, 16).CopyTo(bytes);
                return true;
            }
            else valid = false;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("cup"), new("b"), new("a"), new("cleft"), new("start"), new("l"), new("z"), new("r"), new("cdown"), new("cright"), new("stick-x", true), new("stick-y", true)];

    public override bool ReadInput(int port, Span<byte> values) => Input(port, values, default);

    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release) =>
        Input(port, default, values);

    private static bool Input(int port, Span<byte> values, ReadOnlySpan<byte> replacement)
    {
        if (Debugger.cpu == null) return false;
        var pad = Debugger.cpu.bus.pif.controller;
        ReadOnlySpan<ushort> masks = [HWController.Controller.Up,
            HWController.Controller.Right,
            HWController.Controller.Down,
            HWController.Controller.Left,
            HWController.Controller.CUp,
            HWController.Controller.B,
            HWController.Controller.A,
            HWController.Controller.CLeft,
            HWController.Controller.Start,
            HWController.Controller.L,
            HWController.Controller.Z,
            HWController.Controller.R,
            HWController.Controller.CDown,
            HWController.Controller.CRight];
        int state = pad.State;
        int buttons = state & 0xFFFF;
        if (replacement.IsEmpty)
        {
            for (int i = 0; i < masks.Length; i++)
                values[i] = (buttons & masks[i]) != 0 ? (byte)255 : (byte)0;
            values[^2] = (byte)((sbyte)(state >> 16) + 128);
            values[^1] = (byte)Math.Clamp(128 - (sbyte)(state >> 24), 0, 255);
            return true;
        }
        buttons = 0;
        for (int i = 0; i < masks.Length; i++)
            if (replacement[i] != 0) buttons |= masks[i];
        pad.SetState((ushort)buttons, (sbyte)(replacement[^2] - 128), (sbyte)Math.Clamp(128 - replacement[^1], -128, 127));
        return true;
    }
}
