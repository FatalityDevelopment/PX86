using E = Px86.V1;

namespace PX86.Grpc;

// px86.v1.Emulator: PX86's own controls without an equivalent in consoledbg.v1.
internal static partial class Cdp
{
    private const string Emulator = ExtensionService + "/";

    private static void RegisterEmulator()
    {
        Handle<E.Empty, E.Muted>(Emulator + "AudioState", _ => new E.Muted { Muted_ = GameConsole.Audio.Muted });
        Handle<E.Muted, E.Muted>(Emulator + "SetAudioMuted", request =>
        {
            GameConsole.Audio.Muted = request.Muted_;
            return new E.Muted { Muted_ = GameConsole.Audio.Muted };
        });
        Handle<E.Limiter, E.Empty>(Emulator + "SetLimiter", Locked<E.Limiter, E.Empty>((context, request, _) =>
        {
            if (!context.Target.SupportsGameplayControls) throw RpcError.Unsupported();
            context.Console.SetFpsLimit(request.Enabled);
            context.Console.SidePanel?.ShowLimiter(request.Enabled);
            return new E.Empty();
        }));
        Handle<E.Empty, E.FrameRate>(Emulator + "Fps", Locked<E.Empty, E.FrameRate>((context, _, _) =>
            new E.FrameRate { Fps = context.Target.Fps ?? throw RpcError.Unsupported(), Vbs = context.Target.Vbs ?? 0 }));
        Handle<E.Port, E.Pad>(Emulator + "PadState", Locked<E.Port, E.Pad>(PadState));
        Handle<E.Processor, E.Empty>(Emulator + "ClearBreakpoints", Locked<E.Processor, E.Empty>((context, request, _) =>
        {
            int only = request.Cpu.Length == 0 ? -1 : context.Cpu(request.Cpu);
            for (int i = 0; i < context.Target.Processors.Length; i++)
                if (only < 0 || i == only)
                {
                    CdpContext.Accepted(context.Target.ClearBreakpoints(i));
                    lock (context.Target.Points)
                        foreach (ulong id in context.Target.Points.Values.Where(p => !p.Watch && p.Cpu == i).Select(p => p.Id).ToArray())
                            context.Target.Points.Remove(id);
                }
            return new E.Empty();
        }, game: false, changes: true));
        Handle<E.Empty, E.Disc>(Emulator + "DiscInfo", Locked<E.Empty, E.Disc>((context, _, _) =>
            context.Target.GameVersion() is string version
                ? new E.Disc { Version = version, ExecutableId = context.Target.ExecutableId() ?? "" }
                : throw RpcError.Unsupported()));
        Handle<E.Ethernet, E.Description>(Emulator + "DecodeEthernet", Locked<E.Ethernet, E.Description>((context, request, _) =>
        {
            if (!context.Target.SupportsDiscInfo) throw RpcError.Unsupported();
            return new E.Description { Text = context.Target.DecodeFrame(request.Frame) ?? throw RpcError.Invalid() };
        }));
    }

    // The controls a port reads now, the console's own input and injected ones together.
    private static E.Pad PadState(CdpContext context, E.Port request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        if (target.Ports == 0) throw RpcError.Unsupported();
        int port = Port(context, request.Port_);
        if (!target.Connected(port)) return new E.Pad { Connected = false };
        var controls = target.Controls;
        byte[] values = new byte[controls.Length];
        if (!target.ReadInput(port, values)) throw RpcError.Unavailable();
        var pad = new E.Pad { Connected = true };
        for (int i = 0; i < controls.Length; i++)
            pad.Controls[controls[i].Id] = controls[i].Axis || controls[i].Trigger ? values[i] : values[i] / 255.0;
        return pad;
    }
}
