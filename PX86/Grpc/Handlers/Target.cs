using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

internal static partial class Cdp
{
    internal const string ExtensionService = "px86.v1.Emulator";
    private static GrpcAdapter? describedTarget;
    private static string describedGame = "";
    private static ulong describedHardware;
    private static ulong descriptionRevision;

    private static void RegisterTarget()
    {
        Handle<V1.HelloRequest, V1.HelloReply>("Target/Hello", Hello);
        Handle<V1.DescribeRequest, V1.TargetDescription>("Target/Describe", (_, cancel) =>
            Task.FromResult(CdpContext.Locked(cancel, () => Describe(CdpContext.Active(game: false)))));
        Handle<V1.ListSystemsRequest, V1.ListSystemsReply>("Target/ListSystems", _ => ListSystems());
    }

    private static V1.HelloReply Hello(V1.HelloRequest request)
    {
        if (request.ProtocolVersions.Count != 0 && !request.ProtocolVersions.Any(v => v.Split('.')[0] == "1"))
            throw RpcError.Unavailable("PX86 speaks CDP 1.0");
        var hello = new V1.HelloReply
        {
            ProtocolVersion = "1.0", EmulatorName = "PX86",
            EmulatorVersion = UpdateCheck.RunningVersion,
            MaxMessageBytes = (uint)Array.MaxLength
        };
        foreach (var service in Services) hello.Services.Add(service);
        return hello;
    }

    private static V1.ListSystemsReply ListSystems()
    {
        var list = new V1.ListSystemsReply { Current = GameConsole.ActiveConsole?.Grpc?.SystemId ?? "" };
        foreach (var adapter in GameConsole.GrpcAdapters)
            list.Systems.Add(new V1.SystemEntry { System = SystemInfo(adapter), Available = true });
        return list;
    }

    internal static V1.System SystemInfo(GrpcAdapter adapter) => new() { Id = adapter.SystemId, Name = adapter.Name };

    // Advances whenever the described target or its game changes.
    internal static ulong Revision(CdpContext context)
    {
        // By the game itself: Loaded is briefly false while a pause or resume is in flight.
        string game = context.Target.GamePath;
        if (describedTarget != context.Target || describedGame != game || describedHardware != hardwareChanges)
        {
            describedHardware = hardwareChanges;
            describedTarget = context.Target;
            describedGame = game;
            descriptionRevision++;
        }
        return descriptionRevision;
    }

    // What one CPU can do, by its capability ids.
    private static string[] CpuCapabilities(GrpcAdapter target, int cpu)
    {
        List<string> ids = new();
        if (target.CanBreak(cpu)) ids.AddRange(["breakpoints.exec", "execution.run-to"]);
        if (target.SupportsWatches) ids.Add("breakpoints.memory");
        if (target.CanBreak(cpu) || target.SupportsWatches) ids.AddRange(["breakpoints.condition", "breakpoints.log"]);
        if (CanRunSteps(target, cpu)) ids.AddRange(["execution.step-over", "execution.step-out"]);
        if (target.SupportsStack) ids.Add("call-stack");
        if (target.SupportsThreads(cpu)) ids.Add("threads");
        if (target.SupportsTrace(cpu)) ids.Add("trace.execution");
        if (target.Processors[cpu].InstructionBytes > 0) ids.AddRange(["code.disassemble", "code.hints", "code.search"]);
        if (IsaAssembler.For(target.Processors[cpu].Isa) != null) ids.Add("code.assemble");
        return ids.ToArray();
    }

    private static void AddRegions(GrpcAdapter target, int processor, V1.MemorySpace bus)
    {
        foreach (var part in target.Parts(processor))
            bus.Regions.Add(new V1.Region
            {
                Id = part.Id, Name = part.Name, Start = part.Start, Length = part.Length, Kind = V1.RegionKind.Mirror, View = part.View,
                MirrorOf = new V1.Address { Space = target.Spaces[part.Space].Id }
            });
    }

    private static V1.TargetDescription Describe(CdpContext context)
    {
        GrpcAdapter target = context.Target;
        var result = new V1.TargetDescription { System = SystemInfo(target), Revision = Revision(context), Renderer = "Vulkan" };
        result.Extensions.Add(ExtensionService);
        if (context.Loaded)
            result.Game = new V1.Game { Title = target.Title, Serial = target.Serial, Path = target.GamePath };
        string[][] scoped = Enumerable.Range(0, target.Processors.Length).Select(i => CpuCapabilities(target, i)).ToArray();
        result.Capabilities.AddRange(scoped.SelectMany(ids => ids).Distinct());
        result.Capabilities.Add("execution.frame-advance");
        if (target.SupportsGameplayControls) result.Capabilities.AddRange(["state.save", "state.load", "execution.reset"]);
        if (target.Ports > 0) result.Capabilities.Add("input.inject");
        result.Capabilities.AddRange(["media.frames", "media.frames.png", "media.audio"]);
        result.Capabilities.Add("memory.translate");
        if (target.SupportsWatches) result.Capabilities.Add("trace.access");
        if (target.SupportsModules) result.Capabilities.Add("modules");
        if (target.SupportsSymbols || SymbolMaps.Any(target)) result.Capabilities.Add("symbols");
        result.Capabilities.Add("cheats.native");
        result.CheatFormats.AddRange(target.CheatFormats);
        if (target.Spaces.Length > 0) result.Capabilities.AddRange(["memory.watch", "search", "snapshots", "snapshots.history"]);
        foreach (var slot in target.StorageSlots()) result.Storage.Add(StorageSlot(slot));
        foreach (var slot in target.ExpansionSlots()) result.Expansions.Add(ExpansionSlot(slot));
        if (result.Storage.Count != 0) result.Capabilities.Add("storage.create");
        if (result.Storage.Any(s => s.HotSwap)) result.Capabilities.Add("storage.hot-swap");
        if (GameConsole.ActiveConsole?.Grpc == target)
        {
            result.SettingsSchemaJson = SettingsSchemaJson(GameConsole.ActiveType);
            if (result.SettingsSchemaJson.Length != 0) result.Capabilities.Add("settings.write");
        }

        for (int i = 0; i < target.Processors.Length; i++)
        {
            Processor p = target.Processors[i];
            var cpu = new V1.Cpu
            {
                Id = p.Id, Name = p.Name, Isa = p.Isa, BigEndian = p.BigEndian, AddressBits = (uint)p.Bits,
                IndependentlySteppable = target.SupportsStep
            };
            cpu.Capabilities.AddRange(scoped[i]);
            if (p.Isa is "arm-v4t" or "arm-v5te" && p.InstructionBytes > 0) cpu.AlternateIsas.Add("thumb");
            cpu.CodeSpace = CdpContext.CodeSpace(target, i);
            foreach (var group in p.Registers.GroupBy(r => r.Group))
            {
                var info = new V1.RegisterGroup { Id = group.Key, Name = group.Key.ToUpperInvariant() };
                foreach (var reg in group)
                {
                    var kind = reg.Id switch
                    {
                        "pc" => V1.RegisterKind.ProgramCounter, "sp" => V1.RegisterKind.StackPointer,
                        "f" or "p" or "cpsr" => V1.RegisterKind.Flags,
                        _ when reg.Group == "fpu" => V1.RegisterKind.Float,
                        _ when reg.Group is "vector" or "vu0" => V1.RegisterKind.Vector,
                        _ when reg.Group is "cop0" or "gs" => V1.RegisterKind.Control, _ => V1.RegisterKind.General
                    };
                    var described = new V1.Register
                    {
                        Id = reg.Id, Name = reg.Id.ToUpperInvariant(), Bits = (uint)reg.Bits, Kind = kind, Writable = reg.Writable
                    };
                    if (reg.Alias != null) described.Aliases.Add(reg.Alias);
                    info.Registers.Add(described);
                }
                cpu.RegisterGroups.Add(info);
            }
            result.Cpus.Add(cpu);
        }
        for (int index = 0; index < target.Spaces.Length; index++)
        {
            var space = target.Spaces[index];
            // Its owner (a space may have none) and every processor that runs from it.
            List<int> cpus = new();
            for (int i = 0; i < target.Processors.Length; i++)
                if (space.Cpu == i || !space.Bus && target.ExecutesFrom(i, index)) cpus.Add(i);
            Processor p = target.Processors[cpus.Count != 0 ? cpus[0] : 0];
            var described = new V1.MemorySpace
            {
                Id = space.Id, Name = space.Id, Kind = space.Bus ? V1.SpaceKind.CpuBus : V1.SpaceKind.Memory,
                Size = space.Size, Writable = space.Writable, BigEndian = p.BigEndian, Watchable = true
            };
            foreach (int cpu in cpus) described.Cpus.Add(target.Processors[cpu].Id);
            if (space.Bus && space.Cpu >= 0) AddRegions(target, space.Cpu, described);
            result.Spaces.Add(described);
        }
        for (int i = 0; i < target.Processors.Length; i++)
        {
            Processor p = target.Processors[i];
            if (p.InstructionBytes == 0 || CdpContext.CodeSpace(target, i) != p.Id || target.Spaces.Any(s => s.Id == p.Id)) continue;
            var own = new V1.MemorySpace { Id = p.Id, Name = p.Id, Kind = V1.SpaceKind.CpuBus, Size = 1UL << p.Bits, BigEndian = p.BigEndian };
            own.Cpus.Add(p.Id);
            AddRegions(target, i, own);
            result.Spaces.Add(own);
        }
        for (int port = 0; port < target.Ports; port++)
        {
            var device = new V1.InputDevice { Id = target.Device, Name = target.Device };
            var pointer = target.Pointer;
            if (pointer is { } touch)
            {
                device.Controls.Add(new V1.InputControl { Id = touch.Id, Name = touch.Id, Kind = V1.InputControlKind.Pointer });
                if (port == 0)
                    result.Screens.Add(new V1.Screen { Id = touch.Screen, Name = touch.Screen, Width = (uint)touch.Width, Height = (uint)touch.Height, Touch = true });
            }
            foreach (var control in target.Controls)
            {
                if (pointer is { } pen && (control.Id == pen.Touch || control.Id == pen.X || control.Id == pen.Y)) continue; // the pointer's own parts
                device.Controls.Add(new V1.InputControl
                {
                    Id = control.Id, Name = control.Id, Pressure = control.Pressure,
                    Kind = control.Axis ? V1.InputControlKind.Axis : control.Trigger ? V1.InputControlKind.Trigger : V1.InputControlKind.Button,
                    Max = control.Axis || control.Trigger ? 255 : 1
                });
            }
            var input = new V1.InputPort { Id = $"port-{port + 1}", Name = $"Port {port + 1}" };
            input.Devices.Add(device);
            if (context.Loaded && target.Connected(port)) input.CurrentDevice = target.Device;
            result.InputPorts.Add(input);
        }
        return result;
    }
}
