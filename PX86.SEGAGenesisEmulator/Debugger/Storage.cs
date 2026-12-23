using System.IO;
using PX86.Grpc;

namespace PX86.SEGAGenesisEmulator.Debugger;

// The cartridge's battery-backed RAM and the file it is kept in.
public sealed unsafe partial class Grpc
{
    private const string SaveSlot = "cartridge-save";

    // Soldered in: another file takes its place at the next reset, as a cartridge is changed with
    // the console off.
    public override StorageSlotInfo[] StorageSlots()
    {
        if (!backend.running && !backend.paused || backend.hw?.cartridge is not { Battery: true, SRAMSize: > 0 } cartridge) return [];
        ulong size = (ulong)cartridge.SRAMSize;
        return [new(SaveSlot, "Cartridge save", StorageMediumKind.CartridgeSave, [new("sram", "Battery RAM", [size], [".bin", ".srm", ".sav"])],
            false, new(cartridge.SavePath, "sram", size, cartridge.SaveReadOnly))];
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        // The emulated RAM reads FF until a game writes it.
        byte[] blank = new byte[size];
        Array.Fill(blank, (byte)0xFF);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(blank);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        var cartridge = backend.hw.cartridge;
        using (FileStream file = new(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.ReadWrite))
            if (file.Length != cartridge.SRAMSize) throw new ArgumentException($"This cartridge's save is {cartridge.SRAMSize} bytes");
        cartridge.InsertSave(path, readOnly);
    }

    public override void EjectStorage(string slot) =>
        throw new InvalidOperationException("The save memory is part of the cartridge: insert another file in its place");

    public override void FlushStorage(string slot) => Debugger.FlushSave();
}
