using System;
using System.IO;
using PX86.Grpc;
using PX86.SEGASaturnEmulator.HWController;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.Debugger;

// The internal backup RAM, and what the cartridge slot holds. Neither changes on a console that is
// on: a choice is for this session and goes in at the next reset.
public sealed unsafe partial class Grpc
{
    private const string BackupSlot = "backup-ram", CartridgeSlot = "cartridge";
    private const string Console = PX86.Menus.ConsoleSettings.SEGASaturn.Console;
    private static readonly StorageFormatInfo[] BackupFormats = [new("backup-32k", "Internal backup RAM (32 KB)", [RAM.SIZE_BACKUP_RAM], [".bin"])];

    private static void CheckSlot(string slot)
    {
        if (slot != BackupSlot) throw new ArgumentException("Unknown slot");
    }

    public override StorageSlotInfo[] StorageSlots()
    {
        if (backend.hw?.backupRAM is not { } backup) return [];
        return [new(BackupSlot, "Internal Backup RAM", StorageMediumKind.Other, BackupFormats, false,
            backup.Loaded ? new StorageMediumInfo(backup.FileName, BackupFormats[0].Id, RAM.SIZE_BACKUP_RAM, backup.ReadOnly) : null)];
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        CheckSlot(slot);
        byte[] image = new byte[RAM.SIZE_BACKUP_RAM];
        BackupRAM.Format(image);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(image);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        CheckSlot(slot);
        if (!File.Exists(path) || new FileInfo(path).Length != RAM.SIZE_BACKUP_RAM) throw new ArgumentException("A backup RAM image is a file of 32768 bytes");
        Settings.ChangeForGame(Console, "backup_ram_file", path);
        Settings.ChangeForGame(Console, "backup_ram_read_only", readOnly ? "1" : "0");
    }

    public override void EjectStorage(string slot)
    {
        CheckSlot(slot);
        throw new InvalidOperationException("The backup RAM is built into the console: insert another image instead");
    }

    public override void FlushStorage(string slot)
    {
        CheckSlot(slot);
        if (backend.hw?.backupRAM is { } backup && backup.Save() < 0) throw new InvalidOperationException(backup.Error);
    }

    private static readonly ExpansionOptionInfo[] CartridgeOptions =
    [
        new("none", "Empty", "Nothing in the cartridge slot", true),
        new("ram-1mb", "1 MB RAM Cartridge", "Expansion RAM some games need or use", true),
        new("ram-4mb", "4 MB RAM Cartridge", "Expansion RAM some games need or use", true)
    ];

    public override ExpansionSlotInfo[] ExpansionSlots()
    {
        if (backend.hw?.expansionRAM is not { } cartridge) return [];
        return [new(CartridgeSlot, "Cartridge Slot", "top", CartridgeOptions, cartridge.SizeMB switch { 1 => "ram-1mb", 4 => "ram-4mb", _ => "none" })];
    }

    public override bool SetExpansion(string slot, string option)
    {
        if (slot != CartridgeSlot) throw new ArgumentException("Unknown slot");
        Settings.ChangeForGame(Console, "expansion_ram", option switch { "ram-1mb" => "1 MB", "ram-4mb" => "4 MB", _ => "None" });
        return true;
    }
}
