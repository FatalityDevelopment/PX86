using System;
using System.IO;
using PX86.Grpc;
using ConsoleSettings = PX86.Menus.ConsoleSettings.Playstation1;

namespace PX86.PS1Emulator.Debugger;

// The two memory card slots. A card changed here is in the console's settings for this game's run
// alone, so a reset keeps it; the user's settings are not written.
public sealed unsafe partial class Grpc
{
    private const string RawCard = "raw", FolderCard = "folder";
    private const ulong CardSize = HWController.MemoryCard.Size;
    private static readonly StorageFormatInfo[] CardFormats =
    [
        new(RawCard, "Card image", [CardSize], [".mcr", ".mcd", ".mc"]),
        new(FolderCard, "Folder of saves (.mcs)", [CardSize], [])
    ];

    public override StorageSlotInfo[] StorageSlots()
    {
        var sio = backend.hw?.sio;
        if (sio == null) return [];
        var slots = new StorageSlotInfo[2];
        for (int i = 0; i < slots.Length; i++)
        {
            // Between games: what the next one starts with.
            var (path, folder, readOnly) = Loaded ? sio.Card(i) : HWController.SIO.CardSetting(i);
            slots[i] = new($"mc{i}", $"Memory card slot {i + 1}", StorageMediumKind.MemoryCard, CardFormats, HotSwap: true,
                path.Length == 0 ? null : new(path, folder ? FolderCard : RawCard, CardSize, readOnly));
        }
        return slots;
    }

    private bool Loaded => backend.running || backend.DebuggerWindow.Paused;

    private int CardSlot(string slot)
    {
        // What a load brings replaces every change made for the game before it.
        if (!Loaded) throw new InvalidOperationException("Load a game first: a card is changed for its run alone");
        return slot[^1] - '0';
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        if (format == FolderCard) Directory.CreateDirectory(path);
        else HWController.MemoryCard.CreateImage(path);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        int index = CardSlot(slot);
        bool folder = Directory.Exists(path);
        if (format.Length != 0 && folder != (format == FolderCard)) throw new ArgumentException(folder ? "That is a folder" : "That is not a folder");
        backend.hw.sio.InsertCard(index, path, folder, readOnly);
        Remember(index, folder ? "Folder Mode" : "Image Mode", path, readOnly);
    }

    public override void EjectStorage(string slot)
    {
        int index = CardSlot(slot);
        backend.hw.sio.EjectCard(index);
        Remember(index, HWController.SIO.NoCard, "", false);
    }

    private static void Remember(int slot, string mode, string path, bool readOnly)
    {
        Settings.ChangeForGame(ConsoleSettings.Console, $"mc{slot}_mode", mode);
        Settings.ChangeForGame(ConsoleSettings.Console, $"mc{slot}_path", path);
        Settings.ChangeForGame(ConsoleSettings.Console, $"mc{slot}_read_only", readOnly ? "1" : "0");
    }

    public override void FlushStorage(string slot)
    {
        if (Loaded) backend.hw.sio.FlushCard(slot[^1] - '0');
    }
}
