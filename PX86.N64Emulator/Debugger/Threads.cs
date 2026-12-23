using PX86.Grpc;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger;

// The threads of libultra, the system library most games are linked with, read in RDRAM. The
// library keeps its scheduler's variables in one initialized block, wherever the game was linked:
//   +00 the tail thread every queue ends at: next = 0, priority = -1 (no other fields)
//   +08 run queue   +0C active queue (every thread)   +10 running thread   +14 faulted thread
// and each OSThread is:
//   +00 next in its queue   +04 priority   +08 the queue it is in   +0C next active thread
//   +10 state, flags (16 bits each)   +14 id   +20 saved registers (at, v0.. ra, lo, hi: 64 bits)
//   +118 sr   +11C pc
// The block is found by that shape, and only when its queues walk to the tail through whole
// threads; a game without the library has none.
public sealed unsafe partial class Grpc
{
    private const int MostThreads = 256;
    private const uint ThreadBytes = 0x130, SavedSp = 0xF4, SavedRa = 0x104, SavedPc = 0x11C;
    private const uint Stopped = 1, Runnable = 2, OnCpu = 4, Waiting = 8;
    // Where the block was last found (an RDRAM offset); looked at again before each use.
    private uint schedulerBlock;

    private readonly record struct GuestThread(uint Address, int Priority, uint Queue, uint State, uint Id, uint Pc, uint Sp, uint Ra);

    public override bool SupportsThreads(int processor) => processor == 0;

    public override IReadOnlyList<ConsoleThread> Threads(int processor)
    {
        if (processor != 0 || Debugger.cpu is not { } cpu || cpu.runState == null) return [];
        var threads = ReadThreads(out uint running);
        List<ConsoleThread> list = new(threads.Count);
        foreach (var thread in threads)
        {
            // The running thread's registers are the CPU's; until a dispatch ends, the one it was
            // is already queued again and says so.
            bool live = thread.Address == running && thread.State == OnCpu;
            list.Add(new(ThreadId(threads, thread), "", live ? ConsoleThreadState.Running : thread.State switch
                {
                    Runnable or OnCpu => ConsoleThreadState.Ready,
                    Waiting => ConsoleThreadState.Waiting,
                    _ => ConsoleThreadState.Suspended // stopped, or not started yet: the library does not say which
                },
                live ? (uint)(cpu.runState->GlobalIndex << 2) : thread.Pc, live ? cpu.GPr[29].u32 : thread.Sp,
                Priority: (uint)thread.Priority, Wait: thread.State == Waiting ? WaitOf(thread.Queue) : ""));
        }
        return list;
    }

    public override bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || Debugger.cpu is not { } cpu) return false;
        var threads = ReadThreads(out _);
        int index = threads.FindIndex(t => ThreadId(threads, t) == thread);
        if (index < 0) return false;
        var saved = threads[index];
        // A thread that gave the CPU up saved its return address as its pc: ra says nothing more.
        cpu.StackTrace(saved.Pc, saved.Sp, saved.Ra == saved.Pc ? 0 : saved.Ra, frames);
        return true;
    }

    // The game's own id, with the thread's address when it gave several the same.
    private static string ThreadId(List<GuestThread> threads, GuestThread thread) =>
        threads.Exists(t => t.Id == thread.Id && t.Address != thread.Address) ? $"{thread.Id}@{thread.Address:x8}" : $"{thread.Id}";

    // A word of RDRAM by its direct-mapped address; false for any other address.
    private static bool GuestWord(uint address, out uint word)
    {
        uint offset = address & 0x1FFFFFFF;
        bool mapped = address >> 30 == 2 && (address & 3) == 0 && offset <= RAM.InstalledRDRAMSize - 4;
        word = mapped ? *(uint*)(RAM.RDRAMPtr + offset) : 0;
        return mapped;
    }

    // What a waiting thread waits on: a message queue (whose waiting receivers are listed at its
    // +0 and senders at +4) when the structure there is one, which its counts say.
    private static string WaitOf(uint queue)
    {
        if (MessageQueue(queue, out uint count, out _) && count == 0) return $"message in queue {queue:x8}";
        if (queue >= 4 && MessageQueue(queue - 4, out count, out uint size) && count == size) return $"room in message queue {queue - 4:x8}";
        return $"thread queue {queue:x8}";
    }

    private static bool MessageQueue(uint address, out uint count, out uint size)
    {
        size = 0;
        return GuestWord(address + 8, out count) & GuestWord(address + 12, out uint first) & GuestWord(address + 16, out size) &
            GuestWord(address + 20, out uint messages) && size is > 0 and < 0x10000 && first < size && count <= size &&
            GuestWord(messages, out _) && GuestWord(messages + (size - 1) * 4, out _);
    }

    private List<GuestThread> ReadThreads(out uint running)
    {
        if (ReadScheduler(schedulerBlock, out running) is { } known) return known;
        // The tail's priority stands out: every aligned -1 with a 0 before it is looked at.
        var ram = new ReadOnlySpan<uint>(RAM.RDRAMPtr, (int)(RAM.InstalledRDRAMSize >> 2));
        for (int at = 1; at < ram.Length; at++)
        {
            int next = ram[at..].IndexOf(uint.MaxValue);
            if (next < 0) break;
            at += next;
            if (ram[at - 1] == 0 && ReadScheduler((uint)(at - 1) << 2, out running) is { } found)
            {
                schedulerBlock = (uint)(at - 1) << 2;
                return found;
            }
        }
        schedulerBlock = 0;
        running = 0;
        return [];
    }

    // Every active thread of the scheduler block at an RDRAM offset; null when there is none.
    private static List<GuestThread>? ReadScheduler(uint block, out uint running)
    {
        uint tail = 0x80000000 | block;
        running = 0;
        if (block == 0 || !GuestWord(tail, out uint next) || next != 0 || !GuestWord(tail + 4, out uint priority) || priority != uint.MaxValue ||
            !GuestWord(tail + 8, out uint run) || !GuestWord(tail + 12, out uint at) || !GuestWord(tail + 16, out running) ||
            !GuestWord(run, out _) || at == tail) return null;
        List<GuestThread> threads = new();
        for (; at != tail; GuestWord(at + 12, out at))
        {
            if (threads.Count == MostThreads || (at & 7) != 0 || !GuestWord(at + ThreadBytes, out _)) return null;
            GuestWord(at + 4, out uint level);
            GuestWord(at + 8, out uint queue);
            GuestWord(at + 16, out uint state);
            GuestWord(at + 20, out uint id);
            GuestWord(at + SavedPc, out uint pc);
            GuestWord(at + SavedSp, out uint sp);
            GuestWord(at + SavedRa, out uint ra);
            state >>= 16;
            if (level > 255 || state is not (Stopped or Runnable or OnCpu or Waiting) || (pc & 3) != 0 ||
                state == Waiting && !GuestWord(queue, out _)) return null;
            threads.Add(new(at, (int)level, queue, state, id, pc, sp, ra));
        }
        uint current = running;
        return current == 0 || threads.Exists(t => t.Address == current) ? threads : null;
    }
}
