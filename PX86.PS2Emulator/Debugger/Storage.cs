using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using PX86.Grpc;
using PX86.Menus.ConsoleSettings;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.SIO2;

namespace PX86.PS2Emulator.Debugger;

// The two memory card slots, the USB stick, the hard disk, and the hardware that can be added. A change is in the
// console's settings for this game's run alone, so a reset keeps it; the user's settings are not
// written. Cards and USB devices change at once; the expansion bay, which a console has to be
// switched off for, at the next reset.
public sealed unsafe partial class Grpc
{
    // ---- Work for the emulation thread -------------------------------------------------------
    // Done where it applies its settings, between two slices: what the work changes in them is
    // applied before the caller goes on.
    private sealed class Work(Action action)
    {
        internal readonly Action Action = action;
        internal readonly ManualResetEventSlim Done = new();
        internal Exception? Error;
    }
    private Work? queued, taken;

    internal void BeginWork()
    {
        taken = Interlocked.Exchange(ref queued, null);
        if (taken == null) return;
        try { taken.Action(); }
        catch (Exception error) { taken.Error = error; }
    }

    internal void EndWork()
    {
        taken?.Done.Set();
        taken = null;
    }

    private void OnEmulationThread(Action action)
    {
        Work work = new(action);
        long deadline = Environment.TickCount64 + 5000;
        queued = work;
        backend.settingsPending = true;
        while (!work.Done.IsSet)
        {
            Thread.SpinWait(16);
            bool late = Environment.TickCount64 > deadline;
            if (backend.running && !late || Interlocked.CompareExchange(ref queued, null, work) != work) continue;
            if (backend.running) throw new InvalidOperationException("The console did not answer in time");
            // Paused: nothing else touches the machine.
            queued = work;
            backend.LoadSettings();
        }
        if (work.Error != null) throw work.Error;
    }

    // ---- Slots -------------------------------------------------------------------------------
    private const string Image = "raw", Folder = "folder", Console = "Playstation 2";
    private const string FolderMode = "Folder Mode", ImageMode = "Image Mode";
    private const ulong GiB = 1UL << 30;
    private static readonly StorageFormatInfo[] CardFormats =
    [
        new(Image, "8 MB card image", [MemoryCard.RawCardSize], [".ps2", ".raw"]),
        new(Folder, "Folder of saves", [MemoryCard.RawCardSize], [])
    ];
    // A folder drive keeps its size with it.
    private static readonly StorageFormatInfo[] DiskFormats =
    [
        new(Image, "Hard disk image", [40 * GiB, 80 * GiB, 120 * GiB], [".raw", ".img", ".hdd"]),
        new(Folder, "Folder drive", FolderSizes(Playstation2.DiskSizes, "40 GB"), [])
    ];
    private static readonly StorageFormatInfo[] StickFormats =
    [
        new(Image, "FAT32 image", [GiB, 2 * GiB, 4 * GiB, 8 * GiB, 16 * GiB, 32 * GiB], [".img", ".raw", ".ima"]),
        new(Folder, "Folder of files", FolderSizes(Playstation2.StickSizes, "1 GB"), [])
    ];
    // What new folders were made to report, until they are put in: a folder of files does not
    // hold its size itself.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ulong> folderSizes = new(StringComparer.OrdinalIgnoreCase);

    // The usual size first: it is the one a request without a size gets.
    private static ulong[] FolderSizes(string[] names, string usual)
    {
        List<ulong> sizes = [Playstation2.SizeOf(usual, "")];
        foreach (string name in names) if (name != usual) sizes.Add(Playstation2.SizeOf(name, ""));
        return sizes.ToArray();
    }

    private static string SizeName(string[] names, ulong size) => Array.Find(names, name => Playstation2.SizeOf(name, "") == size) ?? "";
    private const string Stick = "usb0";

    private static MemoryCard Card(int slot) => Sio2.instance.memoryCards[slot, 0];

    // The medium a slot of the settings names, for between games: what the next one starts with.
    private static StorageMediumInfo? Stored(Dictionary<string, string> values, string key, ulong size)
    {
        string path = Program.AbsolutePath(values.GetValueOrDefault(key + "_path", ""));
        if (path.Length == 0) return null;
        bool folder = values.GetValueOrDefault(key + "_mode", FolderMode) == FolderMode;
        return new(path, folder ? Folder : Image, !folder && File.Exists(path) ? (ulong)new FileInfo(path).Length : size);
    }

    public override StorageSlotInfo[] StorageSlots()
    {
        List<StorageSlotInfo> slots = [];
        var values = Loaded ? null : Program.ReadConsoleSettings();
        for (int i = 0; i < 2; i++)
        {
            StorageMediumInfo? medium = values != null ? Stored(values, $"mc{i}", MemoryCard.RawCardSize)
                : Card(i).HasCard ? new(Card(i).GetMCPath(), Card(i).McUseDir ? Folder : Image, MemoryCard.RawCardSize) : null;
            slots.Add(new($"mc{i}", $"Memory card slot {i + 1}", StorageMediumKind.MemoryCard, CardFormats, HotSwap: true, medium));
        }
        StorageMediumInfo? stick = values == null ? null : Stored(values, "usb_storage", Playstation2.SizeOf(values.GetValueOrDefault("usb_storage_size", ""), "1 GB"));
        if (stick != null) stick = Path.Exists(stick.Path) ? stick with { ReadOnly = values!.GetValueOrDefault("usb_storage_read_only", "0") == "1" } : null;
        else if (values == null && Usb.Storage.Medium is { } inserted)
            stick = new(inserted.Path, inserted is FolderMedium ? Folder : Image, (ulong)inserted.Sectors * StorageMedium.SectorSize, inserted.ReadOnly);
        slots.Add(new(Stick, "USB storage", StorageMediumKind.Other, StickFormats, HotSwap: true, stick));
        if (Bay(values) == Adapter)
        {
            // Before the first game there is no drive yet, only its settings.
            var drive = values == null ? Dev9.instance.hardDrive : null;
            StorageMediumInfo? medium = values != null ? Stored(values, "dev9_hdd", Playstation2.SizeOf(values.GetValueOrDefault("dev9_hdd_size", ""), "40 GB"))
                : drive!.Present ? new(drive.StoragePath, drive.IsFolderDrive ? Folder : Image, drive.SectorCount * 512UL) : null;
            slots.Add(new("hdd", "Hard disk", StorageMediumKind.HardDisk, DiskFormats, HotSwap: false, medium, Adapter));
        }
        return slots.ToArray();
    }

    private void RequireGame()
    {
        // What a load brings replaces every change made for the game before it.
        if (!Loaded) throw new InvalidOperationException("Load a game first: hardware is changed for its run alone");
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        if (format == Folder)
        {
            Directory.CreateDirectory(path);
            folderSizes[Path.TrimEndingDirectorySeparator(path)] = size;
        }
        else if (slot == "hdd") Dev9.HardDrive.CreateImage(path, (long)size);
        else if (slot == Stick) FatVolume.CreateImage(path, (long)size);
        else MemoryCard.CreateImage(path);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        RequireGame();
        if (readOnly && slot != Stick) throw new ArgumentException("This console's media cannot be write-protected");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        bool folder = Directory.Exists(path);
        if (format.Length != 0 && folder != (format == Folder)) throw new ArgumentException(folder ? "That is a folder" : "That is not a folder");
        if (slot == Stick)
        {
            var before = Usb.Storage.Medium is { } old ? (old.Path, old is FolderMedium, old.ReadOnly) : ("", false, false);
            string sizeBefore = Program.ReadConsoleSettings().GetValueOrDefault("usb_storage_size", "");
            ChangeStick(path, folder, readOnly, folder && folderSizes.TryGetValue(path, out ulong size) ? SizeName(Playstation2.StickSizes, size) : "");
            if (Usb.Storage.Medium != null) return;
            ChangeStick(before.Item1, before.Item2, before.Item3, sizeBefore);
            throw new ArgumentException("That cannot be used as a USB stick");
        }
        // It has to be there for reading and writing: the console does both without asking.
        if (!folder) using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
        if (slot == "hdd")
        {
            if (folder ? !File.Exists(Path.Combine(path, ".part")) && Directory.GetFileSystemEntries(path).Length != 0
                : new FileInfo(path).Length is var length && (length % 512 != 0 || length < 1 << 20 || length > 128L << 30))
                throw new ArgumentException(folder ? "That folder is neither empty nor a folder drive" : "Not a hard disk image");
            AtReset(("dev9_hdd_path", path), ("dev9_hdd_mode", folder ? FolderMode : ImageMode));
            // The drive keeps the size it has, or gets the one it was made for.
            if (!folder) return;
            ulong own = HddShadow.SizeOf(Path.Combine(path, ".part")) * 512UL;
            if (own != 0 || folderSizes.TryGetValue(path, out own)) AtReset(("dev9_hdd_size", SizeName(Playstation2.DiskSizes, own)));
            return;
        }
        int index = slot[^1] - '0';
        MemoryCard card = Card(index), other = Card(1 - index);
        if (!folder && new FileInfo(path).Length != MemoryCard.RawCardSize) throw new ArgumentException("Not an 8 MB PlayStation 2 card image");
        if (other.HasCard && string.Equals(other.GetMCPath(), path, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("That card is in the other slot");
        var (was, wasFolder) = (card.HasCard ? card.GetMCPath() : "", card.McUseDir);
        ChangeCard(index, path, folder);
        if (card.HasCard) return;
        ChangeCard(index, was, wasFolder);
        throw new ArgumentException("That folder does not fit on a card");
    }

    public override void EjectStorage(string slot)
    {
        RequireGame();
        if (slot == "hdd") AtReset(("dev9_hdd_path", ""));
        else if (slot == Stick) ChangeStick("", false, false);
        else ChangeCard(slot[^1] - '0', "", false);
    }

    // The card that leaves is in its own file before the settings change; if it cannot be
    // written, it stays.
    private void ChangeCard(int slot, string path, bool folder) => OnEmulationThread(() =>
    {
        Card(slot).SaveIfDirty();
        Settings.ChangeForGame(Console, $"mc{slot}_mode", folder ? FolderMode : ImageMode);
        Settings.ChangeForGame(Console, $"mc{slot}_path", path);
    });

    // Out first: every change of a setting takes effect at once.
    private void ChangeStick(string path, bool folder, bool readOnly, string size = "") => OnEmulationThread(() =>
    {
        Settings.ChangeForGame(Console, "usb_storage_path", "");
        Settings.ChangeForGame(Console, "usb_storage_mode", folder ? FolderMode : ImageMode);
        Settings.ChangeForGame(Console, "usb_storage_read_only", readOnly ? "1" : "0");
        if (size.Length != 0) Settings.ChangeForGame(Console, "usb_storage_size", size);
        if (path.Length != 0) Settings.ChangeForGame(Console, "usb_storage_path", path);
    });

    public override void FlushStorage(string slot)
    {
        if (!Loaded) return;
        OnEmulationThread(() =>
        {
            if (slot == Stick)
            {
                if (!Usb.Storage.FlushMedium()) throw new IOException("The stick could not be written");
            }
            else if (slot != "hdd") Card(slot[^1] - '0').SaveIfDirty();
            else if (!Dev9.instance.hardDrive.FlushStorage()) throw new IOException("The drive could not be written");
        });
    }

    // ---- Added hardware ----------------------------------------------------------------------
    private const string BaySlot = "expansion-bay", Adapter = "network-adapter", UsbSlot = "usb", Keyboard = "keyboard", Nothing = "none";
    private static readonly ExpansionOptionInfo[] BayOptions =
    [
        new(Nothing, "Empty", "Nothing in the expansion bay.", true),
        new(Adapter, "Network Adaptor", "Ethernet, and the connector for a hard disk.", true, ["hdd"])
    ];
    private static readonly ExpansionOptionInfo[] UsbOptions =
    [
        new(Nothing, "Empty", "Nothing in the USB port.", false),
        new(Keyboard, "USB keyboard", "The host's keyboard as a USB keyboard.", false)
    ];

    private static string Bay(Dictionary<string, string>? values) => (values == null ? Dev9.instance.pluggedIn
        : values.GetValueOrDefault("dev9_network_enabled", "1") == "1" || values.GetValueOrDefault("dev9_hdd_path", "").Length != 0) ? Adapter : Nothing;

    public override ExpansionSlotInfo[] ExpansionSlots()
    {
        var values = Loaded ? null : Program.ReadConsoleSettings();
        bool keyboard = values == null ? Usb.KeyboardInserted : values.GetValueOrDefault("usb_keyboard_enabled", "1") == "1";
        return
        [
            new(BaySlot, "Expansion bay", "console", BayOptions, Bay(values)),
            new(UsbSlot, "USB port 1", "console", UsbOptions, keyboard ? Keyboard : Nothing)
        ];
    }

    public override bool SetExpansion(string slot, string option)
    {
        RequireGame();
        if (slot == UsbSlot)
        {
            OnEmulationThread(() => Settings.ChangeForGame(Console, "usb_keyboard_enabled", option == Keyboard ? "1" : "0"));
            return false;
        }
        if (option == Adapter) AtReset(("dev9_network_enabled", "1"));
        else AtReset(("dev9_network_enabled", "0"), ("dev9_hdd_path", ""));
        return true;
    }

    // Changes that wait for the console to be switched off, and the game they were made for.
    private readonly Dictionary<string, string> atReset = [];
    private string atResetGame = "";

    private void AtReset(params (string Key, string Value)[] changes)
    {
        lock (atReset)
        {
            if (atResetGame != GamePath) atReset.Clear();
            atResetGame = GamePath;
            foreach (var (key, value) in changes) atReset[key] = value;
        }
    }

    // A launch or a hard reset, before it reads the settings.
    internal void ApplyAtReset()
    {
        lock (atReset)
        {
            if (atResetGame == GamePath)
                foreach (var (key, value) in atReset) Settings.ChangeForGame(Console, key, value);
            atReset.Clear();
        }
    }
}
