using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Modules, Threads and Symbols: what the console knows of the software it runs.
internal static partial class Cdp
{
    private static void RegisterSoftware()
    {
        Handle<V1.ListModulesRequest, V1.ListModulesReply>("Modules/List", Locked<V1.ListModulesRequest, V1.ListModulesReply>(ListModules));
        Handle<V1.ListThreadsRequest, V1.ListThreadsReply>("Threads/List", Locked<V1.ListThreadsRequest, V1.ListThreadsReply>(ListThreads));
        Handle<V1.ListSymbolsRequest, V1.ListSymbolsReply>("Symbols/List", Locked<V1.ListSymbolsRequest, V1.ListSymbolsReply>(ListSymbols));
        Handle<V1.LookupSymbolRequest, V1.LookupSymbolReply>("Symbols/Lookup", Locked<V1.LookupSymbolRequest, V1.LookupSymbolReply>(LookupSymbol));
    }

    private static V1.ListModulesReply ListModules(CdpContext context, V1.ListModulesRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        if (!target.SupportsModules) throw RpcError.Unsupported();
        int only = request.Cpu.Length != 0 ? context.Cpu(request.Cpu) : -1;
        var reply = new V1.ListModulesReply();
        foreach (var module in target.Modules())
        {
            cancel.ThrowIfCancellationRequested();
            if (only >= 0 && module.Cpu != only) continue;
            var item = new V1.Module
            {
                Id = module.Id, Name = module.Name, Version = module.Version, Source = module.Source, Cpu = target.Processors[module.Cpu].Id
            };
            foreach (var section in module.Sections)
            {
                item.Sections.Add(new V1.ModuleSection { Name = section.Name, Range = RangeOf(target, section.Space, section.Address, section.Length) });
                if (section.Name != "text" || section.Length > 64 << 20) continue;
                byte[] code = new byte[section.Length];
                if (target.ReadSpace(section.Space, section.Address, code))
                    item.Sha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(code));
            }
            reply.Modules.Add(item);
        }
        return reply;
    }

    private static V1.AddressRange RangeOf(GrpcAdapter target, int space, ulong address, ulong length) =>
        new() { Space = target.Spaces[space].Id, Address = address, Length = length };

    private static V1.ListThreadsReply ListThreads(CdpContext context, V1.ListThreadsRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        int cpu = context.Cpu(request.Cpu);
        if (!target.SupportsThreads(cpu)) throw RpcError.Unsupported();
        var reply = new V1.ListThreadsReply();
        foreach (var thread in target.Threads(cpu))
        {
            var item = new V1.Thread
            {
                Id = thread.Id, Cpu = target.Processors[cpu].Id, Name = thread.Name, State = (V1.ThreadState)thread.State,
                Pc = thread.Pc, Sp = thread.Sp, Entry = thread.Entry, Priority = thread.Priority, Wait = thread.Wait
            };
            if (thread.Stack is { } stack) item.Stack = RangeOf(target, stack.Space, stack.Address, stack.Length);
            reply.Threads.Add(item);
        }
        return reply;
    }

    private static V1.CallStackReply CallStack(CdpContext context, V1.CallStackRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        int cpu = context.Cpu(request.Cpu);
        if (!target.SupportsStack || request.Thread.Length > 0 && !target.SupportsThreads(cpu)) throw RpcError.Unsupported();
        context.RequirePaused();
        List<(uint Entry, uint PC, uint SP, uint Size)> frames = [];
        var thread = request.Thread.Length != 0 ? target.Threads(cpu).FirstOrDefault(t => t.Id == request.Thread) ?? throw new RpcError(5, "Unknown thread") : null;
        // The thread on the CPU is the CPU as it is now.
        if (!(thread == null || thread.State == ConsoleThreadState.Running ? target.Stack(cpu, frames) : target.ThreadStack(cpu, thread.Id, frames)))
            throw RpcError.Unavailable("No stack");
        var symbols = SymbolsOf(target);
        var stack = new V1.CallStackReply();
        foreach (var f in frames)
            stack.Frames.Add(new V1.StackFrame
            {
                Pc = f.PC, Sp = f.SP, Function = f.Entry, FrameSize = f.Size,
                FunctionName = f.Entry != 0 ? SymbolAt(target, symbols, cpu, f.Entry)?.Name ?? "" : ""
            });
        return stack;
    }

    // Every symbol known, by the console and from a map file beside the game.
    private static IReadOnlyList<ConsoleSymbol> SymbolsOf(GrpcAdapter target)
    {
        var map = SymbolMaps.Of(target);
        if (!target.SupportsSymbols) return map;
        var own = target.Symbols();
        return map.Count == 0 ? own : [.. own, .. map];
    }

    // The symbol containing (or, with no size, at) a CPU address.
    private static ConsoleSymbol? SymbolAt(GrpcAdapter target, IReadOnlyList<ConsoleSymbol> symbols, int cpu, uint address)
    {
        if (symbols.Count == 0) return null;
        bool mapped = target.Translate(cpu, address, false, out int space, out ulong offset);
        return symbols.FirstOrDefault(s => target.Spaces[s.Space] is var at && (at.Bus
            ? at.Cpu == cpu && address >= s.Address && address < s.Address + Math.Max(1, s.Size)
            : mapped && s.Space == space && offset >= s.Address && offset < s.Address + Math.Max(1, s.Size)));
    }

    private static V1.Symbol SymbolRecord(GrpcAdapter target, ConsoleSymbol symbol) => new()
    {
        Name = symbol.Name, Address = new V1.Address { Space = target.Spaces[symbol.Space].Id, Address_ = symbol.Address },
        Size = symbol.Size, Kind = (V1.SymbolKind)symbol.Kind, Source = symbol.Source
    };

    private static V1.ListSymbolsReply ListSymbols(CdpContext context, V1.ListSymbolsRequest request, CancellationToken cancel)
    {
        if (!context.Target.SupportsSymbols && !SymbolMaps.Any(context.Target)) throw RpcError.Unsupported();
        var reply = new V1.ListSymbolsReply();
        foreach (var symbol in SymbolsOf(context.Target))
        {
            if (request.Filter.Length != 0 && !symbol.Name.Contains(request.Filter, StringComparison.OrdinalIgnoreCase)) continue;
            reply.Symbols.Add(SymbolRecord(context.Target, symbol));
            if (request.Limit != 0 && reply.Symbols.Count >= request.Limit) break;
        }
        return reply;
    }

    private static V1.LookupSymbolReply LookupSymbol(CdpContext context, V1.LookupSymbolRequest request, CancellationToken cancel)
    {
        GrpcAdapter target = context.Target;
        if (!target.SupportsSymbols && !SymbolMaps.Any(target)) throw RpcError.Unsupported();
        var symbols = SymbolsOf(target);
        ConsoleSymbol? found = null;
        if (request.KeyCase == V1.LookupSymbolRequest.KeyOneofCase.Name) found = symbols.FirstOrDefault(s => s.Name == request.Name);
        else if (request.KeyCase == V1.LookupSymbolRequest.KeyOneofCase.Address)
        {
            var address = request.Address!;
            MemorySpace space = Space(context, address.Space);
            int index = Array.IndexOf(target.Spaces, space);
            found = symbols.FirstOrDefault(s => s.Space == index && address.Address_ >= s.Address && address.Address_ < s.Address + Math.Max(1, s.Size));
            if (found == null && space is { Bus: true, Cpu: >= 0 } && address.Address_ < space.Size)
                found = SymbolAt(target, symbols, space.Cpu, (uint)address.Address_);
        }
        else throw RpcError.Invalid("Missing name or address");
        return new V1.LookupSymbolReply { Symbol = found != null ? SymbolRecord(target, found) : null };
    }

    // The watcher's: modules that came and went since it last looked.
    private static string[]? knownModules;
    private static GrpcAdapter? modulesOf;
    private static void WatchModules(CdpContext context)
    {
        GrpcAdapter target = context.Target;
        if (!target.SupportsModules || !context.Loaded || Volatile.Read(ref eventSubscribers) == 0) { knownModules = null; return; }
        string[] now = target.Modules().Select(m => m.Id).ToArray();
        string[]? before = modulesOf == target ? knownModules : null;
        (knownModules, modulesOf) = (now, target);
        if (before == null) return;
        foreach (string id in before.Except(now)) Publish(e => e.Module = new V1.ModuleEvent { Loaded = false, Module = id });
        foreach (string id in now.Except(before)) Publish(e => e.Module = new V1.ModuleEvent { Loaded = true, Module = id });
    }
}
