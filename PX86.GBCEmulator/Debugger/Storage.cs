using System.IO;
using PX86.Grpc;

namespace PX86.GBCEmulator.Debugger;

// The cartridge's battery-backed save memory (and clock) and the file it is kept in, and what is on
// the link port.
public sealed unsafe partial class Grpc
{
    private const string SaveSlot = "cartridge-save";

    // Soldered in: another file takes its place at the next reset, as a cartridge is changed with
    // the console off.
    public override StorageSlotInfo[] StorageSlots()
    {
        if (!backend.running && !backend.paused || Debugger.cpu?.bus.cartridge is not { SaveFileSize: > 0 } cartridge) return [];
        ulong size = (ulong)cartridge.SaveFileSize;
        return [new(SaveSlot, "Cartridge save", StorageMediumKind.CartridgeSave,
            [new("sram", size > (ulong)cartridge.SaveSize ? "Save RAM and clock" : "Save RAM", [size], [".bin", ".sav"])],
            false, new(cartridge.SavePath, "sram", size, cartridge.SaveReadOnly))];
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Debugger.cpu!.bus.cartridge.WriteBlankSave(file);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        var cartridge = Debugger.cpu!.bus.cartridge;
        using (FileStream file = new(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.ReadWrite))
            // A save without the clock's part leaves the clock at zero.
            if (file.Length != cartridge.SaveFileSize && (file.Length == 0 || file.Length != cartridge.SaveSize))
                throw new ArgumentException($"This cartridge's save is {cartridge.SaveFileSize} bytes");
        cartridge.InsertSave(path, readOnly);
    }

    public override void EjectStorage(string slot) =>
        throw new InvalidOperationException("The save memory is part of the cartridge: insert another file in its place");

    public override void FlushStorage(string slot) => Debugger.FlushSave();

    public override ExpansionSlotInfo[] ExpansionSlots() =>
        [new("link-port", "Link port", "link-port", [new("link-cable", "Link cable", "To another PX86, connected in its link panel", false),
            new("printer", "Game Boy Printer", "Prints into image files", false)],
            GameConsole.Link.Mode == GameLink.LinkMode.Printer ? "printer" : "link-cable")];

    public override bool SetExpansion(string slot, string option)
    {
        GameConsole.Link.SelectMode(option == "printer" ? GameLink.LinkMode.Printer : GameLink.LinkMode.GameLink);
        return false;
    }
}
