using System;
using System.Collections.Generic;
using PX86.Grpc;

namespace PX86.PS2Emulator.Debugger;

// The threads of the EE's BIOS kernel and of the IOP's thread manager, read where they keep them.
public sealed unsafe partial class Grpc
{
    private bool Loaded => backend.running || backend.paused;

    // Words of a RAM by any of its direct addresses; 0 outside it.
    private static uint EeWord(uint address)
    {
        if (address >= 0x80000000 && address < 0xC0000000) address &= 0x1FFFFFFF;
        return (address & 3) == 0 && address < Memory.RAM.SIZE_EE ? Memory.RAM.EE[address >> 2] : 0;
    }

    private static uint IopWord(uint address)
    {
        address &= 0x1FFFFFFF;
        return (address & 3) == 0 && address < Memory.RAM.SIZE_IOP ? Memory.RAM.IOP[address >> 2] : 0;
    }

    private static bool InIop(uint address) => (address & 3) == 0 && address != 0 && address < Memory.RAM.SIZE_IOP;

    private record struct GuestThread(ConsoleThread Thread, uint ReturnAddress, bool Running);

    public override bool SupportsThreads(int processor) => processor is 0 or 1;
    public override IReadOnlyList<ConsoleThread> Threads(int processor)
    {
        List<ConsoleThread> threads = [];
        if (Loaded)
            foreach (GuestThread thread in processor == 0 ? EeThreads() : IopThreads())
                threads.Add(thread.Thread);
        return threads;
    }

    public override bool ThreadStack(int processor, string id, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (!Loaded) return false;
        foreach (GuestThread thread in processor == 0 ? EeThreads() : IopThreads())
        {
            if (thread.Thread.Id != id) continue;
            if (thread.Running) return Stack(processor, frames);
            if (thread.Thread.Sp == 0) return false;
            uint pc = (uint)thread.Thread.Pc, sp = (uint)thread.Thread.Sp;
            if (processor == 0) EE.EE.instance.StackTrace(pc, sp, thread.ReturnAddress, frames);
            else IOP.IOP.instance.StackTrace(pc, sp, thread.ReturnAddress, frames);
            return true;
        }
        return false;
    }

    // Both kernels' status bits.
    private static ConsoleThreadState ThreadState(uint status) => status switch
    {
        0x01 => ConsoleThreadState.Running,
        0x02 => ConsoleThreadState.Ready,
        0x04 => ConsoleThreadState.Waiting,
        0x08 => ConsoleThreadState.Suspended,
        0x0C => ConsoleThreadState.WaitingSuspended,
        0x10 => ConsoleThreadState.Dormant,
        _ => ConsoleThreadState.None
    };

    // The kernel's start-up clears its 256 thread blocks from their status on, with a loop its
    // address is read from: sw zero, 0(v0); addiu v0, v0, 8 ... lui v0, hi; addiu v0, v0, lo.
    private const uint EeThreadSize = 0x4C, EeThreadCount = 256;

    private static uint EeThreadTable()
    {
        for (uint at = 0; at < 0x5000; at += 4)
        {
            if (EeWord(at) != 0xAC420000 || EeWord(at + 4) != 0 || EeWord(at + 8) != 0) continue;
            uint high = EeWord(at + 0x14), low = EeWord(at + 0x18);
            if (high >> 16 != 0x3C02 || low >> 16 != 0x2442) continue;
            uint table = ((high << 16) + (uint)(short)low - 8) & 0x1FFFFFFF;
            if ((table & 3) == 0 && table >= 0x1000 && table + EeThreadCount * EeThreadSize <= 0x100000) return table;
        }
        return 0;
    }

    private static List<GuestThread> EeThreads()
    {
        List<GuestThread> threads = [];
        uint table = EeThreadTable();
        if (table == 0) return threads;
        var ee = EE.EE.instance;
        for (uint i = 0; i < EeThreadCount; i++)
        {
            uint at = table + i * EeThreadSize;
            ConsoleThreadState state = ThreadState(EeWord(at + 8));
            if (state == ConsoleThreadState.None) continue;
            bool running = state == ConsoleThreadState.Running;
            // The registers a thread that is not running left on its stack, 16 bytes each.
            uint context = EeWord(at + 0x10), entry = EeWord(at + 0x30), stack = EeWord(at + 0x3C), size = EeWord(at + 0x40);
            uint pc = running ? (uint)ee.Position : EeWord(at + 0x0C);
            uint sp = running ? ee.GPr[29].u32_1 : EeWord(context + 16 + 28 * 16);
            string wait = state is ConsoleThreadState.Waiting or ConsoleThreadState.WaitingSuspended
                ? EeWord(at + 0x1C) switch { 1 => "sleep", 2 => $"semaphore {EeWord(at + 0x20)}", _ => "" } : "";
            threads.Add(new(new($"{i}", i == 0 ? "Idle" : $"Thread {i}", state, pc, sp, entry, EeWord(at + 0x18) >> 16, wait,
                size != 0 && (ulong)stack + size <= Memory.RAM.SIZE_EE ? (0, stack, size) : null),
                running ? 0 : EeWord(context + 16 + 30 * 16), running));
        }
        return threads;
    }

    // thbase's export 3 returns the thread manager's own data: lui v0, hi; addiu v0, v0, lo; jr ra.
    // Its first word is the running thread; a list in it, which moved in version 1.2, has them all
    // but the idle one.
    private const uint IopThreadTag = 0x7F01;

    private static List<GuestThread> IopThreads()
    {
        List<GuestThread> threads = [];
        foreach (var library in IopLibraries())
        {
            if (library.Name != "thbase") continue;
            uint function = IopWord(library.Exports + 3 * 4);
            uint high = IopWord(function), low = IopWord(function + 4);
            if (high >> 16 != 0x3C02 || low >> 16 is not (0x2442 or 0x3442)) break;
            uint manager = (high << 16) + (low >> 16 == 0x2442 ? (uint)(short)low : (ushort)low);
            if (!InIop(manager)) break;
            var modules = IopModules();
            var iop = IOP.IOP.instance;
            uint current = IopWord(manager), thread = IopWord(manager + (library.Version > 0x101 ? 0x430u : 0x42Cu));
            bool listed = false;
            for (int i = 0; i < 1024 && InIop(thread) && (ushort)IopWord(thread + 8) == IopThreadTag; i++, thread = IopWord(thread + 0x24))
            {
                threads.Add(IopThread(thread, thread == current, modules, iop));
                listed |= thread == current;
            }
            if (!listed && InIop(current) && (ushort)IopWord(current + 8) == IopThreadTag)
                threads.Add(IopThread(current, true, modules, iop));
            break;
        }
        return threads;
    }

    private static GuestThread IopThread(uint at, bool current, List<IopModule> modules, IOP.IOP iop)
    {
        ConsoleThreadState state = ThreadState(IopWord(at + 0x0C) & 0xFF);
        bool running = current && state == ConsoleThreadState.Running;
        uint id = IopWord(at + 8) >> 16, context = IopWord(at + 0x10), entry = IopWord(at + 0x38);
        uint stack = IopWord(at + 0x3C), size = IopWord(at + 0x40), pc = entry, sp = 0, ra = 0;
        if (running)
        {
            pc = (uint)iop.Position;
            sp = iop.GPr[29].u32;
        }
        else if (state != ConsoleThreadState.Dormant && InIop(context))
        {
            pc = IopWord(context + 0x8C);
            sp = IopWord(context + 0x74);
            ra = IopWord(context + 0x7C);
        }
        uint waitId = IopWord(at + 0x20);
        string wait = state is not (ConsoleThreadState.Waiting or ConsoleThreadState.WaitingSuspended) ? "" : (ushort)IopWord(at + 0x1C) switch
        {
            1 => "sleep", 2 => "delay", 3 => $"semaphore 0x{waitId:x}", 4 => $"event flag 0x{waitId:x}",
            5 => $"message box 0x{waitId:x}", 6 => $"variable pool 0x{waitId:x}", 7 => $"fixed pool 0x{waitId:x}", _ => ""
        };
        // Threads have no names of their own: the module one starts in tells them apart.
        int home = modules.FindIndex(m => (entry & 0x1FFFFFFF) - m.Text < m.TextSize);
        return new(new($"{id}", home >= 0 ? modules[home].Name : $"Thread {id}", state, pc, sp, entry, IopWord(at + 0x0C) >> 16, wait,
            size != 0 && (ulong)stack + size <= Memory.RAM.SIZE_IOP ? (2, stack, size) : null), ra, running);
    }
}
