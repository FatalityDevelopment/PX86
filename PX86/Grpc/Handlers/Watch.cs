using System.Diagnostics;
using V1 = ConsoleDebug.V1;

namespace PX86.Grpc;

// Memory/Watch: ranges looked at once per presented frame, and what changed in them sent.
internal static partial class Cdp
{
    private const int MostWatchedBytes = 1 << 20;

    private static void RegisterWatch() => Stream<V1.WatchMemoryRequest, V1.MemoryChange>("Memory/Watch", WatchMemory);

    private static async Task WatchMemory(V1.WatchMemoryRequest request, Func<V1.MemoryChange, Task> send, CancellationToken cancel)
    {
        if (request.Ranges.Count == 0) throw RpcError.Invalid("Say which ranges to watch");
        var (owner, regions) = CdpContext.Locked(cancel, () =>
        {
            var context = CdpContext.Active();
            ulong total = 0;
            var watched = request.Ranges.Select(range =>
            {
                MemorySpace space = Space(context, range.Space);
                ulong length = Math.Max(1, range.Length);
                if (range.Address >= space.Size || length > space.Size - range.Address) throw RpcError.Invalid("Address outside memory space");
                if (length > MostWatchedBytes || (total += length) > MostWatchedBytes) throw new RpcError(8, $"At most {MostWatchedBytes >> 20} MB can be watched at once");
                return new Region(Array.IndexOf(context.Target.Spaces, space), range.Address, (int)length);
            }).ToArray();
            return (Owner.Of(context), watched);
        });
        byte[][] before = regions.Select(r => new byte[r.Length]).ToArray(), now = regions.Select(r => new byte[r.Length]).ToArray();
        List<(int, int)> holes = new(); // unreadable bytes are zero, as in Memory/Read
        var looked = new Stopwatch();
        for (bool first = true; ; first = false)
        {
            ulong frame = 0;
            looked.Restart();
            bool there = CdpContext.Locked(cancel, () =>
            {
                if (!owner.Active) return false;
                frame = VulkanCapture.Current?.Presented ?? 0;
                for (int i = 0; i < regions.Length; i++) CopyRange(owner.Target, regions[i].Space, regions[i].Address, now[i], holes, 0);
                return true;
            });
            if (!there) return; // the game has gone, and its memory with it
            holes.Clear();
            for (int i = 0; i < regions.Length; i++)
            {
                // From the first changed byte to the last: one message a range.
                int start = first ? 0 : before[i].AsSpan().CommonPrefixLength(now[i]), end = regions[i].Length;
                if (start < end)
                {
                    if (!first) while (before[i][end - 1] == now[i][end - 1]) end--;
                    await send(new V1.MemoryChange
                    {
                        Range = RangeOf(owner.Target, regions[i].Space, regions[i].Address + (uint)start, (uint)(end - start)),
                        Data = now[i].AsSpan(start, end - start).ToArray(), Frame = frame
                    });
                }
                (before[i], now[i]) = (now[i], before[i]);
            }
            // The next frame. Paused there is none, and only an edit changes memory; a game that
            // presents nothing for long is looked at all the same.
            while ((VulkanCapture.Current?.Presented ?? 0) == frame &&
                looked.ElapsedMilliseconds < (GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true ? 16 : 100))
                await Task.Delay(1, cancel);
        }
    }
}
