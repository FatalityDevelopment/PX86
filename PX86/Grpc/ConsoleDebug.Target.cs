namespace PX86.Grpc;

internal sealed partial class ConsoleDebug
{
    private static Reply SystemInfo(GrpcAdapter adapter) => new Reply().Text(1, adapter.SystemId).Text(2, adapter.Name);

    private Reply Describe()
    {
        Reply result = new Reply().Message(1, SystemInfo(target)).Text(12, Extension).Number(13, revision).Text(14, "Vulkan");
        if (Loaded)
            result.Message(2, new Reply().Text(1, target.Title).Text(2, target.Serial).Text(4, target.GamePath));

        if (target.InstallsBreakpoints) result.Text(10, "breakpoints.exec");
        if (target.SupportsStepOver) result.Text(10, "execution.step-over");
        if (target.SupportsStack) result.Text(10, "call-stack");
        if (target.SupportsGameplayControls) result.Text(10, "state.save").Text(10, "state.load").Text(10, "execution.reset");
        if (target.Processors.Any(p => p.InstructionBytes > 0)) result.Text(10, "code.disassemble");
        if (target.Ports > 0) result.Text(10, "input.inject");

        for (int i = 0; i < target.Processors.Length; i++)
        {
            Processor p = target.Processors[i];
            var cpu = new Reply().Text(1, p.Id).Text(2, p.Name).Text(3, p.Isa)
                .Flag(5, p.BigEndian).Number(6, (uint)p.Bits).Flag(9, target.SupportsStep);
            if (target.CanBreak(i)) cpu.Text(10, "breakpoints.exec");
            if (target.SupportsStack) cpu.Text(10, "call-stack");
            if (p.Isa == "arm-v4t" && p.InstructionBytes > 0) cpu.Text(4, "thumb");
            if (target.Spaces.FirstOrDefault(s => s.Cpu == i) is { } code) cpu.Text(7, code.Id);
            if (target.SupportsStepOver) cpu.Text(10, "execution.step-over");
            if (p.InstructionBytes > 0) cpu.Text(10, "code.disassemble");
            foreach (var group in p.Registers.GroupBy(r => r.Group))
            {
                Reply info = new Reply().Text(1, group.Key).Text(2, group.Key.ToUpperInvariant());
                foreach (var reg in group)
                {
                    ulong kind = reg.Id switch
                    {
                        "pc" => 2, "sp" => 3, "f" or "p" or "cpsr" => 4,
                        _ when reg.Group == "fpu" => 5,
                        _ when reg.Group is "vector" or "vu0" => 6,
                        _ when reg.Group is "cop0" or "gs" => 7, _ => 1
                    };
                    var item = new Reply().Text(1, reg.Id).Text(2, reg.Id.ToUpperInvariant())
                        .Number(4, (uint)reg.Bits).Number(5, kind).Flag(6, reg.Writable);
                    if (reg.Alias != null) item.Text(3, reg.Alias);
                    info.Message(3, item);
                }
                cpu.Message(8, info);
            }
            result.Message(3, cpu);
        }
        foreach (var space in target.Spaces)
        {
            Processor p = target.Processors[space.Cpu];
            result.Message(4, new Reply().Text(1, space.Id).Text(2, space.Id).Number(3, space.Bus ? 1UL : 2UL)
                .Number(4, space.Size).Flag(6, space.Writable).Flag(7, p.BigEndian).Text(8, p.Id));
        }
        for (int port = 0; port < target.Ports; port++)
        {
            var device = new Reply().Text(1, target.Device).Text(2, target.Device);
            foreach (var control in target.Controls)
                device.Message(3, new Reply().Text(1, control.Id).Text(2, control.Id)
                    .Number(3, control.Axis ? 2UL : 1UL).Double(5, control.Axis ? 255 : 1));
            var input = new Reply().Text(1, $"port-{port + 1}").Text(2, $"Port {port + 1}").Message(3, device);
            if (Loaded && target.Connected(port)) input.Text(4, target.Device);
            result.Message(6, input);
        }
        return result;
    }

    internal static async Task<Reply> State(Request r, bool save, CancellationToken cancel)
    {
        Task<bool> completed;
        string path;
        lock (UnifiedMemory.PageLock)
        {
            cancel.ThrowIfCancellationRequested();
            var owner = GameConsole.ActiveConsole;
            if (owner?.Grpc is not { } adapter) throw RpcError.Unavailable();
            if (!adapter.SupportsGameplayControls || r.Has(3) || (save && r.Flag(4))) throw RpcError.Unsupported();
            if (r.Has(1) == r.Has(2) || r.Number(1) >= 10) throw RpcError.Invalid("Specify a slot from 0 to 9 or a path");
            path = r.Has(1) ? adapter.StatePath((int)r.Number(1)) : r.Text(2);
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw RpcError.Invalid("Invalid save state path");
            if (!save && !File.Exists(path)) throw new RpcError(5, "Save state not found");
            bool paused = owner.DebuggerWindow?.Paused == true;
            if (!paused && !adapter.Running) throw RpcError.Unavailable();
            UnifiedMemory.Commit();
            completed = CrossThreadCMD.QueueState(owner, path, save, paused)
                ?? throw RpcError.Unavailable("Console command queue is busy");
        }
        try
        {
            if (!await completed.WaitAsync(cancel))
                throw RpcError.Unavailable(save ? "Save failed" : "Load failed");
        }
        finally { CrossThreadCMD.CancelState(completed); }
        if (!save) return new();
        FileInfo file = new(path);
        var state = new Reply().Text(2, path).Number(4, (ulong)file.Length)
            .Number(3, (ulong)new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds());
        if (r.Has(1)) state.Number(1, r.Number(1));
        return new Reply().Message(1, state);
    }

    private Reply Screenshot(Request r)
    {
        if (!target.SupportsGameplayControls || r.Text(1).Length != 0 || r.Number(2) is not (0 or 2)) throw RpcError.Unsupported();
        if (console.SidePanel == null || !console.SidePanel.CaptureScreenshot(out string path))
            throw RpcError.Unavailable("No screenshot available");
        byte[] png = File.ReadAllBytes(path);
        return new Reply().Number(4, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)))
            .Number(5, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)))
            .Number(6, 2).Bytes(7, png).Text(8, "window-capture");
    }

    private Reply Input(string call, Request r)
    {
        if (target.Ports == 0) throw RpcError.Unsupported();
        bool release = call == "Input/Release";
        if (call == "Input/Set" && (r.Has(3) || r.Number(4) != 0)) throw RpcError.Unsupported();
        string id = r.Text(1);
        var controls = target.Controls;
        byte[] values = new byte[controls.Length];
        for (int port = 0; port < target.Ports; port++)
        {
            if (id != $"port-{port + 1}" && !(release && id.Length == 0)) continue;
            if (!target.Connected(port))
            {
                if (release && id.Length == 0) continue;
                if (call == "PadState") return new Reply().Flag(1, false);
                throw RpcError.Unavailable("Controller is disconnected");
            }
            bool read = call == "PadState";
            if (read || !r.Flag(5))
            {
                if (!target.ReadInput(port, values)) throw RpcError.Unavailable();
            }
            else
                for (int i = 0; i < values.Length; i++) values[i] = controls[i].Axis ? (byte)128 : (byte)0;
            if (read)
            {
                var pad = new Reply().Flag(1, true);
                for (int i = 0; i < controls.Length; i++)
                    pad.Message(2, new Reply().Text(1, controls[i].Id).Double(2, controls[i].Axis ? values[i] : values[i] / 255.0));
                return pad;
            }
            uint previousMask = target.Injected.GetValueOrDefault(port);
            for (int i = 0; i < controls.Length; i++)
                if ((previousMask & (1u << i)) != 0) values[i] = controls[i].Axis ? (byte)128 : (byte)0;
            uint mask = !release && r.Flag(5) ? uint.MaxValue : 0;
            if (!release)
                foreach (var pair in r.Messages(2))
                {
                    string key = pair.Text(1);
                    int i = Array.FindIndex(controls, control => control.Id == key);
                    double value = pair.Double(2);
                    if (i < 0 || !double.IsFinite(value) || value < 0 || value > (controls[i].Axis ? 255 : 1))
                        throw RpcError.Invalid("Invalid control or value");
                    mask |= 1u << i;
                    values[i] = (byte)Math.Round(controls[i].Axis ? value : value * 255);
                }
            if (!target.SetInput(port, values, mask, release)) throw RpcError.Unavailable();
            target.Injected[port] = mask;
            if (id.Length != 0) return new();
        }
        if (release && id.Length == 0) return new();
        throw RpcError.Invalid("Unknown controller port");
    }
}
