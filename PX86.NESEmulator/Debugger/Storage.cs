using System.IO;
using PX86.Grpc;

namespace PX86.NESEmulator.Debugger;

// The cartridge's battery-backed PRG RAM and the file it is kept in, and the Zapper.
public sealed unsafe partial class Grpc
{
    private const string SaveSlot = "cartridge-save";

    // Soldered in: another file takes its place at the next reset, as a cartridge is changed with
    // the console off.
    public override StorageSlotInfo[] StorageSlots()
    {
        if (!backend.running && !backend.paused || Debugger.cpu?.bus.cartridge is not { Battery: true, SaveRAMSize: > 0 } cartridge) return [];
        ulong size = (ulong)cartridge.SaveRAMSize;
        return [new(SaveSlot, "Cartridge save", StorageMediumKind.CartridgeSave, [new("sram", "Battery PRG RAM", [size], [".bin", ".sav"])],
            false, new(cartridge.SavePath, "sram", size, cartridge.SaveReadOnly))];
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        // The emulated RAM is clear until a game writes it.
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(new byte[size]);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        var cartridge = Debugger.cpu!.bus.cartridge;
        using (FileStream file = new(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.ReadWrite))
            if (file.Length != cartridge.SaveRAMSize) throw new ArgumentException($"This cartridge's save is {cartridge.SaveRAMSize} bytes");
        cartridge.InsertSave(path, readOnly);
    }

    public override void EjectStorage(string slot) =>
        throw new InvalidOperationException("The save memory is part of the cartridge: insert another file in its place");

    public override void FlushStorage(string slot) => Debugger.FlushSave();

    public override ExpansionSlotInfo[] ExpansionSlots() => Debugger.cpu?.bus.controllers is not { } controllers ? [] :
        [new("light-gun", "Light gun", "port-2", [new("none", "None", "Control pads alone", false),
            new("zapper", "Zapper", "Light gun aimed with the pointer, read on both ports", false)], controllers.ZapperEnabled ? "zapper" : "none")];

    public override bool SetExpansion(string slot, string option)
    {
        Settings.ChangeForGame("Nintendo", "zapper_enabled", option == "zapper" ? "1" : "0");
        backend.SetZapper(option == "zapper", persist: false);
        return false;
    }
}
