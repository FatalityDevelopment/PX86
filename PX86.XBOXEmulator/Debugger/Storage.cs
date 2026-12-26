using System.IO;
using PX86.Grpc;
using PX86.XBOXEmulator.HWController;

namespace PX86.XBOXEmulator.Debugger;

// The hard disk, the console's one save medium: a folder (its C and E partitions as subfolders,
// the cache partitions X, Y and Z as images) or a raw image of the whole ATA disk. The console finds it at power-on only, so
// another one is taken at the next reset, and it does not start without one.
internal sealed class Storage(Program backend)
{
    private const string Slot = "hdd", Folder = "folder", Raw = "raw", ConsoleName = PX86.Menus.ConsoleSettings.Xbox.Console;
    private static readonly StorageFormatInfo[] formats =
    [
        new(Folder, "FATX folder", [(ulong)FatxFolderDisk.Length], []),
        new(Raw, "Raw disk image", [(ulong)FatxFolderDisk.Length], ["img", "bin", "hdd"])
    ];

    internal StorageSlotInfo[] Slots()
    {
        StorageMediumInfo? current = null;
        if (backend.initialized && backend.hw.ide.HardDisk is { Path: { } attached } disk)
            current = new(attached, disk.Folder ? Folder : Raw, (ulong)disk.Size);
        else
        {
            // Stopped: the one the settings name.
            bool folder = Settings.GetString("hdd_mode", ConsoleName) != "Image Mode";
            string? path = Settings.GetString("hdd_path", ConsoleName);
            if (string.IsNullOrWhiteSpace(path) && folder) path = Path.Combine("Devices", "Consoles", ConsoleName, "HDD");
            if (!string.IsNullOrWhiteSpace(path))
            {
                path = Path.GetFullPath(path, AppContext.BaseDirectory);
                if (folder) current = new(path, Folder, (ulong)FatxFolderDisk.Length);
                else if (File.Exists(path)) current = new(path, Raw, (ulong)new FileInfo(path).Length);
            }
        }
        return [new(Slot, "Hard Disk", StorageMediumKind.HardDisk, formats, false, current)];
    }

    internal void Create(string format, string path)
    {
        if (format == Raw) { FatxFolderDisk.CreateImage(path); return; }
        new FatxFolderDisk(path).Dispose(); // makes its partitions
    }

    internal void Insert(string path, string format, bool readOnly)
    {
        if (readOnly) throw new ArgumentException("The Xbox writes to its hard disk: it cannot be read-only.");
        bool folder = Directory.Exists(path);
        if (format.Length != 0 && format != (folder ? Folder : Raw))
            throw new ArgumentException(folder ? "That is a folder, not a disk image." : "That is a file, not a FATX folder.");
        if (folder)
        {
            // Any other folder would be taken over: partitions are made in it.
            if (!Directory.Exists(Path.Combine(path, "C")) && !Directory.Exists(Path.Combine(path, "E")) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new ArgumentException("Not an Xbox hard disk folder: it has no C or E partition.");
        }
        else if (FatxFolderDisk.ImageError(path) is { } error) throw new ArgumentException(error);
        Settings.ChangeForGame(ConsoleName, "hdd_mode", folder ? "Folder Mode" : "Image Mode");
        Settings.ChangeForGame(ConsoleName, "hdd_path", path);
    }

    internal void Flush()
    {
        if (!backend.initialized || backend.hw.ide.HardDisk.Path == null) return; // nothing attached, nothing unwritten
        if (!backend.hw.ide.RequestFlush(() => backend.running)) throw new InvalidOperationException(backend.hw.ide.LastError);
    }
}
