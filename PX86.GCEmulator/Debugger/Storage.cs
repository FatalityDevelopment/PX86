using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using PX86.Grpc;
using PX86.GCEmulator.HWController;

namespace PX86.GCEmulator.Debugger;

// The two memory card slots. The cards belong to the emulation thread: a change runs there,
// between two slices, or here while the console does not run.
public sealed partial class Grpc
{
    private const string RawCard = "raw", GciFolder = "gci-folder";
    private static readonly StorageFormatInfo[] CardFormats =
    [
        // 251 blocks first: the size of a card made with no size named.
        new(RawCard, "Memory card image", [2097152, 524288, 1048576, 4194304, 8388608, 16777216], [".raw", ".gcp"]),
        new(GciFolder, "Folder of GCI saves", [2097152], [])
    ];

    private static int CardSlot(string id) => id switch { "memory-card-a" => 0, "memory-card-b" => 1, _ => throw new ArgumentException("Unknown storage slot") };

    public override StorageSlotInfo[] StorageSlots()
    {
        if (!backend.initialized) return [];
        StorageSlotInfo[] slots = new StorageSlotInfo[2];
        for (int slot = 0; slot < 2; slot++)
        {
            var card = EXI.MemoryCard(slot);
            slots[slot] = new(slot == 0 ? "memory-card-a" : "memory-card-b", slot == 0 ? "Memory Card Slot A" : "Memory Card Slot B",
                StorageMediumKind.MemoryCard, CardFormats, true,
                card.Size == 0 ? null : new(card.Path, card.Folder ? GciFolder : RawCard, (ulong)card.Size, card.ReadOnly));
        }
        return slots;
    }

    public override void CreateStorage(string slot, string format, ulong size, string path) =>
        EXI.CreateMemoryCard(CardSlot(slot), format == GciFolder, path, (int)size);

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        int index = CardSlot(slot);
        bool folder = Directory.Exists(path);
        if (format.Length != 0 && folder != (format == GciFolder)) throw new ArgumentException(folder ? "That is a folder" : "That is not a folder");
        try { OnEmulation(() => EXI.InsertMemoryCard(index, folder, path, readOnly, backend.running || backend.paused)); }
        catch (InvalidDataException error) { throw new ArgumentException(error.Message); }
        // Should the console start anew in this session, with the same card.
        Settings.ChangeForGame("GameCube", $"mc{index}_mode", folder ? "Folder Mode" : "Image Mode");
        Settings.ChangeForGame("GameCube", $"mc{index}_path", path);
    }

    public override void EjectStorage(string slot) => Written(() => EXI.EjectMemoryCard(CardSlot(slot)));
    public override void FlushStorage(string slot) => Written(() => EXI.FlushMemoryCard(CardSlot(slot)));

    private void Written(Action work)
    {
        try { OnEmulation(work); }
        catch (InvalidDataException error) { throw new InvalidOperationException(error.Message); }
    }

    // Work for the emulation thread, taken once by whichever thread runs it.
    internal sealed class Call(Action work)
    {
        private int taken;
        internal readonly ManualResetEventSlim Done = new();
        internal Exception? Error;
        internal bool Take() => Interlocked.Exchange(ref taken, 1) == 0;
        internal void Run()
        {
            try { work(); }
            catch (Exception error) { Error = error; }
            Done.Set();
        }
    }
    internal volatile Call? Waiting;

    private void OnEmulation(Action work)
    {
        if (!backend.running) { work(); return; }
        Call call = new(work);
        Waiting = call;
        long deadline = Environment.TickCount64 + 5000;
        while (!call.Done.Wait(10))
        {
            bool late = Environment.TickCount64 > deadline;
            if (backend.running && !late || !call.Take()) continue;
            // It paused or stopped without taking the work, or hangs.
            Waiting = null;
            if (late) throw new InvalidOperationException("The console does not answer");
            call.Run();
        }
        if (call.Error != null) ExceptionDispatchInfo.Throw(call.Error);
    }

    // Emulation thread, between slices.
    internal void ServeWaiting()
    {
        Call? call = Waiting;
        Waiting = null;
        if (call?.Take() == true) call.Run();
    }
}
