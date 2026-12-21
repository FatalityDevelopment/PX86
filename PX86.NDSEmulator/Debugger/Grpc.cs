using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;

namespace PX86.NDSEmulator.Debugger;

public sealed unsafe class Grpc : GrpcAdapter
{
    public override string SystemId => "nds";
    public override string Name => "Nintendo DS";
    public override Processor[] Processors { get; } =
    [
        new("arm9", "ARM9", "arm-v5te", 32, []), new("arm7", "ARM7", "arm-v4t", 32, [], 1)
    ];

    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, uint address) => Debugger.SetBreakPoint(processor, address, 1, 8);
    public override bool RemoveBreakpoint(int processor, uint address) => Debugger.ClearBreakPoint(processor, address);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);
}
