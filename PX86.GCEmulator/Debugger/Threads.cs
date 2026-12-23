using System.Collections.Generic;
using PX86.Grpc;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Debugger;

// The threads of the Dolphin OS, from its list of active threads (low memory 0x800000DC). An
// OSThread begins with its saved context: r0-r31, cr, lr ... srr0 at 0x198.
public sealed unsafe partial class Grpc
{
    private const int MostThreads = 256, MostFrames = 64;

    public override bool SupportsThreads(int processor) => processor == 0;

    // A word at a cached or uncached main RAM address.
    private static bool GuestWord(uint address, out uint value)
    {
        value = 0;
        uint at = address & 0x3FFFFFFF;
        if (address >> 30 is not (2 or 3) || (address & 3) != 0 || at >= RAM.SIZE_MAIN_RAM) return false;
        value = RAM.MAIN_RAM[at >> 2];
        return true;
    }

    public override IReadOnlyList<ConsoleThread> Threads(int processor)
    {
        List<ConsoleThread> threads = [];
        var cpu = backend.gekko;
        if (processor != 0 || cpu?.runState == null || !GuestWord(0x800000DC, out uint thread) || !GuestWord(0x800000E4, out uint current)) return threads;
        // Each names the one before it: a list half built or overwritten ends at the first that does not.
        for (uint previous = 0; thread != 0 && threads.Count < MostThreads; previous = thread, GuestWord(thread + 0x2FC, out thread))
        {
            if ((thread & 7) != 0 || !GuestWord(thread + 0x300, out uint before) || before != previous ||
                !GuestWord(thread + 0x2C8, out uint state) || !GuestWord(thread + 0x2CC, out uint suspended) ||
                !GuestWord(thread + 0x2D0, out uint priority) || priority > 32 ||
                !GuestWord(thread + 0x304, out uint stackBase) || !GuestWord(thread + 0x308, out uint stackEnd) ||
                stackEnd >= stackBase || !GuestWord(stackEnd, out _) || !GuestWord(stackBase - 4 & ~3u, out _)) break;
            state >>= 16;
            if (state is not (1 or 2 or 4 or 8)) break;
            bool running = state == 2 && thread == current;
            uint pc, sp;
            if (running) (pc, sp) = (cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2), cpu.GPr[1].u32);
            else if (!GuestWord(thread + 0x198, out pc) || !GuestWord(thread + 4, out sp)) break;
            bool held = (int)suspended > 0;
            string wait = "";
            if (state == 4 && GuestWord(thread + 0x2DC, out uint queue) && GuestWord(thread + 0x2F0, out uint mutex))
                wait = mutex != 0 ? $"mutex 0x{mutex:X8}" : queue != 0 ? $"queue 0x{queue:X8}" : "";
            threads.Add(new($"0x{thread:X8}", "", running ? ConsoleThreadState.Running : state switch
            {
                4 => held ? ConsoleThreadState.WaitingSuspended : ConsoleThreadState.Waiting,
                8 => ConsoleThreadState.Dormant,
                _ => held ? ConsoleThreadState.Suspended : ConsoleThreadState.Ready
            }, pc, sp, 0, priority, wait, (0, stackEnd, stackBase - stackEnd)));
        }
        return threads;
    }

    public override bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        foreach (var found in Threads(processor))
        {
            if (found.Id != thread) continue;
            // The back chain: each frame's first word is its caller's, which holds the return address.
            uint sp = (uint)found.Sp;
            frames.Add((0, (uint)found.Pc, sp, 0));
            while (frames.Count < MostFrames && GuestWord(sp, out uint next) && next > sp && GuestWord(next + 4, out uint saved))
            {
                frames.Add((0, saved, next, next - sp));
                sp = next;
            }
            return true;
        }
        return false;
    }
}
