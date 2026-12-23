using System.Buffers.Binary;
using System.IO;
using PX86.Grpc;
using PX86.N64Emulator.HWController;
using PX86.N64Emulator.Memory;
using SaveKind = PX86.N64Emulator.HWController.Cartridge.SaveKind;

namespace PX86.N64Emulator.Debugger;

// The cartridge's save memory, the Controller Pak in controller 1, and what can be plugged in:
// the memory expansion and the controller's accessory.
public sealed unsafe partial class Grpc
{
    private const string Console = "Nintendo 64", CartridgeSlot = "cartridge", PakSlot = "controller-1-pak", PakFormat = "n64-mempak";

    private static readonly (SaveKind Kind, StorageFormatInfo Format)[] saveFormats =
    [
        (SaveKind.EEPROM4K, new("eeprom-4k", "EEPROM (4 Kbit)", [512], [".eep", ".bin"])),
        (SaveKind.EEPROM16K, new("eeprom-16k", "EEPROM (16 Kbit)", [2048], [".eep", ".bin"])),
        (SaveKind.SRAM, new("sram", "SRAM (256 Kbit)", [0x8000], [".sra", ".bin"])),
        (SaveKind.FlashRAM, new("flashram", "FlashRAM (1 Mbit)", [0x20000], [".fla", ".bin"]))
    ];

    private static Bus? Hardware => Debugger.cpu?.bus;

    // What the save memory of this cartridge can be: the kind it showed to be, or, before the game
    // first uses it, its size of EEPROM and the two others.
    private static bool Fits(Cartridge cartridge, SaveKind kind) => cartridge.SaveType != SaveKind.None ? kind == cartridge.SaveType
        : kind is SaveKind.SRAM or SaveKind.FlashRAM || kind == cartridge.EepromKind;

    public override StorageSlotInfo[] StorageSlots()
    {
        if (Hardware is not { } bus) return [];
        List<StorageSlotInfo> slots = new();
        var cartridge = bus.cartridge;
        if (cartridge.ROMSize != 0)
        {
            // Soldered to the cartridge: another save goes in with a reset.
            StorageMediumInfo? save = cartridge.SaveType == SaveKind.None || cartridge.SavePath.Length == 0 ? null
                : new(cartridge.SavePath, Array.Find(saveFormats, f => f.Kind == cartridge.SaveType).Format.Id,
                    (ulong)Cartridge.SaveLength(cartridge.SaveType), cartridge.SaveReadOnly);
            slots.Add(new(CartridgeSlot, "Cartridge Save", StorageMediumKind.CartridgeSave,
                saveFormats.Where(f => Fits(cartridge, f.Kind)).Select(f => f.Format).ToArray(), false, save));
        }
        if (PakChosen(bus))
            slots.Add(new(PakSlot, "Controller 1 Pak", StorageMediumKind.ControllerPak,
                [new(PakFormat, "Controller Pak", [PIF.ControllerPakSize], [".mpk"])], true,
                bus.pif.Pak is { } pak ? new(pak.Path, PakFormat, PIF.ControllerPakSize, pak.ReadOnly) : null, "controller-pak"));
        return slots.ToArray();
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        byte[] data = new byte[size];
        if (slot == PakSlot) FormatPak(data);
        else Array.Fill(data, (byte)0xFF); // erased
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
    }

    // An empty pak as the system library formats one: its identification block (four copies), and
    // the page table (two copies) with every page after the first five free. The notes are zeros.
    private static void FormatPak(Span<byte> pak)
    {
        Span<byte> id = stackalloc byte[32];
        id.Clear();
        Random.Shared.NextBytes(id[4..16]); // the serial number that tells paks apart
        id[25] = 1; // device
        id[26] = 1; // banks of 32 KiB
        ushort sum = 0;
        for (int i = 0; i < 28; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(id[i..]);
        BinaryPrimitives.WriteUInt16BigEndian(id[28..], sum);
        BinaryPrimitives.WriteUInt16BigEndian(id[30..], (ushort)(0xFFF2 - sum));
        foreach (int copy in (ReadOnlySpan<int>)[0x20, 0x60, 0x80, 0xC0]) id.CopyTo(pak[copy..]);

        Span<byte> pages = pak.Slice(0x100, 0x100);
        byte check = 0;
        for (int page = 5; page < 128; page++) check += pages[page * 2 + 1] = 3;
        pages[1] = check;
        pages.CopyTo(pak[0x200..]);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        Bus bus = Hardware ?? throw new InvalidOperationException("The console is not running");
        if (!File.Exists(path)) throw new ArgumentException("Not a file");
        long length = new FileInfo(path).Length;
        if (slot == PakSlot)
        {
            if (length != PIF.ControllerPakSize) throw new ArgumentException($"A Controller Pak is {PIF.ControllerPakSize} bytes");
            if (!bus.pif.InsertControllerPak(path, readOnly)) throw new InvalidOperationException(bus.pif.Error);
            return;
        }
        // The size tells the kinds apart.
        var (kind, info) = Array.Find(saveFormats, f => (long)f.Format.Sizes[0] == length);
        if (kind == SaveKind.None || format.Length != 0 && format != info.Id) throw new ArgumentException("Not the size of that kind of save");
        if (!Fits(bus.cartridge, kind)) throw new ArgumentException($"This cartridge does not save to {info.Name}");
        bus.cartridge.NextSave = (path, kind, readOnly);
    }

    public override void EjectStorage(string slot)
    {
        if (Hardware is not { } bus) return;
        if (slot != PakSlot)
        {
            bus.cartridge.NextSave = ("", SaveKind.None, false);
            return;
        }
        if (!bus.pif.FlushControllerPak()) throw new InvalidOperationException(bus.pif.Error);
        bus.pif.Pak = null;
    }

    public override void FlushStorage(string slot)
    {
        if (Hardware is not { } bus) return;
        if (slot == PakSlot ? !bus.pif.FlushControllerPak() : !bus.cartridge.Flush())
            throw new InvalidOperationException(slot == PakSlot ? bus.pif.Error : bus.cartridge.Error);
    }

    // The accessory: the one in the running console, or the one it will start with.
    private static bool PakChosen(Bus bus) => bus.cartridge.ROMSize != 0 ? bus.pif.ControllerPakEnabled
        : Settings.GetString("controller_1_pak", Console) == "Controller Pak";

    public override ExpansionSlotInfo[] ExpansionSlots() => Hardware is not { } bus ? [] :
    [
        new("memory-expansion", "Memory Expansion", "console",
        [
            new("jumper-pak", "Jumper Pak", "4 MB of RDRAM", true),
            new("expansion-pak", "Expansion Pak", "8 MB of RDRAM", true)
        ], Settings.GetString("expansion_pak_enabled", Console) == "0" ? "jumper-pak" : "expansion-pak"),
        new("controller-1", "Controller 1 Accessory", "port-1",
        [
            new("none", "None", "", false),
            new("controller-pak", "Controller Pak", "32 KB of save memory", false, [PakSlot])
        ], PakChosen(bus) ? "controller-pak" : "none")
    ];

    public override bool SetExpansion(string slot, string option)
    {
        Bus bus = Hardware ?? throw new InvalidOperationException("The console is not running");
        if (slot == "memory-expansion")
        {
            Settings.ChangeForGame(Console, "expansion_pak_enabled", option == "jumper-pak" ? "0" : "1");
            return true;
        }
        bool pak = option == "controller-pak";
        if (!bus.pif.FlushControllerPak() ||
            pak && bus.pif.Pak == null && File.Exists(PIF.DefaultControllerPak) && !bus.pif.InsertControllerPak(PIF.DefaultControllerPak, false))
            throw new InvalidOperationException(bus.pif.Error);
        if (pak) bus.pif.Pak ??= new(PIF.DefaultControllerPak, false);
        Settings.ChangeForGame(Console, "controller_1_pak", pak ? "Controller Pak" : "None");
        if (bus.cartridge.ROMSize != 0)
        {
            bus.pif.ControllerPakChanged = pak;
            bus.pif.ControllerPakEnabled = pak;
        }
        return false;
    }
}
