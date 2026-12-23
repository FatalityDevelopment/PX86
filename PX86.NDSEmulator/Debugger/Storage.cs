using System;
using System.IO;
using PX86.Grpc;
using PX86.NDSEmulator.HWController;
using ConsoleSettings = PX86.Menus.ConsoleSettings.NintendoDS;

namespace PX86.NDSEmulator.Debugger;

// The save chip in the game card. It is soldered in: another one, or none, is there from the next
// reset on, in the console's settings for this game's run alone; the user's are not written.
// A NAND card's save is part of the card itself, so it is shown and never changed.
public sealed unsafe partial class Grpc
{
    private const string SaveSlot = "save";
    private static readonly StorageFormatInfo[] SaveFormats =
    [
        Chip("eeprom", "EEPROM", "EEPROM"), Chip("fram", "FRAM", "FRAM"), Chip("flash", "Flash memory", "FLASH")
    ];

    private static StorageFormatInfo Chip(string id, string name, string kind) =>
        new(id, name, Backup.Types.Where(t => t.StartsWith(kind, StringComparison.Ordinal)).Select(t => (ulong)Backup.Capacity(t)).ToArray(), [".bin", ".sav"]);

    private static string ChipType(string format, ulong size) => Array.Find(Backup.Types, t =>
        t.StartsWith(format, StringComparison.OrdinalIgnoreCase) && (ulong)Backup.Capacity(t) == size) ?? "";

    private bool Loaded => backend.running || backend.paused;

    public override StorageSlotInfo[] StorageSlots()
    {
        if (!Loaded || backend.hw == null || backend.hw.cartridge.ROMSize == 0) return [];
        var backup = backend.hw.cartridge.backup;
        ulong size = (ulong)backup.Data.Length;
        string format = backup.DeviceType.Split(' ')[0].ToLowerInvariant();
        return
        [
            new(SaveSlot, "Game card save", StorageMediumKind.CartridgeSave,
                backend.hw.cartridge.NANDBase != 0 ? [new(format, "NAND", [size], [".bin"])] : SaveFormats, HotSwap: false,
                size == 0 || backup.Path.Length == 0 ? null : new(backup.Path, format, size, backup.ReadOnly))
        ];
    }

    private void Changeable()
    {
        if (backend.hw.cartridge.NANDBase != 0) throw new InvalidOperationException("This card's save is part of its own NAND");
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        Changeable();
        byte[] blank = new byte[size];
        Array.Fill(blank, (byte)0xFF);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(blank);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        Changeable();
        if (Directory.Exists(path)) throw new ArgumentException("That is a folder");
        ulong size = (ulong)new FileInfo(path).Length;
        var fits = SaveFormats.Where(f => f.Sizes.Contains(size) && (format.Length == 0 || f.Id == format)).ToArray();
        // Two kinds of chip come in the same size: then the one the card has.
        string held = backend.hw.cartridge.backup.DeviceType;
        var chip = fits.Length > 1 ? Array.Find(fits, f => held.StartsWith(f.Id, StringComparison.OrdinalIgnoreCase)) : fits.FirstOrDefault();
        if (chip == null)
            throw new ArgumentException(fits.Length > 1 ? "Name the format: more than one chip has this size" : $"No save chip{(format.Length == 0 ? "" : " of this format")} holds {size} bytes");
        FlushStorage(slot);
        Remember(ChipType(chip.Id, size), path, readOnly);
    }

    public override void EjectStorage(string slot)
    {
        Changeable();
        FlushStorage(slot);
        Remember("None", "", false);
    }

    private static void Remember(string type, string path, bool readOnly)
    {
        Settings.ChangeForGame(ConsoleSettings.Console, "backup_type", type);
        Settings.ChangeForGame(ConsoleSettings.Console, "backup_path", path);
        Settings.ChangeForGame(ConsoleSettings.Console, "backup_read_only", readOnly ? "1" : "0");
    }

    public override void FlushStorage(string slot)
    {
        var backup = backend.hw.cartridge.backup;
        if (backup.Flush() < 0) throw new IOException(backup.Error);
    }
}
