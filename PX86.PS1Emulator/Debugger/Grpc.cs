using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.PS1Emulator.Debugger;

public sealed unsafe class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "ps1";
    public override string Name => "PlayStation";
    public override Processor[] Processors { get; } =
    [
        new("cpu", "R3000A", "mips-r3000", 32, [new("pc", 32, 32, Writable: false)])
    ];

    public override bool InstallsBreakpoints => true;
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, uint address) => Debugger.SetBreakPoint(processor, address, 1, 8);
    public override bool RemoveBreakpoint(int processor, uint address) => Debugger.ClearBreakPoint(processor, address);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool Step(int processor, bool over) => !over && Debugger.CpuStep(processor);
}
