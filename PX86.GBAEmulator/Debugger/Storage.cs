using System.IO;
using PX86.Grpc;

namespace PX86.GBAEmulator.Debugger;

// The cartridge's save memory (SRAM, flash or EEPROM) and the file it is kept in.
public sealed unsafe partial class Grpc
{
    private const string SaveSlot = "cartridge-save";

    // Soldered in: another file takes its place at the next reset, as a cartridge is changed with
    // the console off.
    public override StorageSlotInfo[] StorageSlots()
    {
        if (!backend.running && !backend.paused || Debugger.cpu?.bus.cartridge is not { SaveType.Length: > 0 } cartridge) return [];
        ulong[] sizes = Array.ConvertAll(cartridge.SaveSizes, size => (ulong)size);
        // An EEPROM the game has not addressed yet: as large as its file says, else unknown (0).
        ulong size = sizes.Length == 1 ? sizes[0] : File.Exists(cartridge.SavePath) ? (ulong)new FileInfo(cartridge.SavePath).Length : 0;
        string format = cartridge.SaveType.ToLowerInvariant();
        return [new(SaveSlot, "Cartridge save", StorageMediumKind.CartridgeSave, [new(format, cartridge.SaveType, sizes, [".bin", ".sav"])],
            false, new(cartridge.SavePath, format, size, cartridge.SaveReadOnly))];
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        byte[] blank = new byte[size];
        Array.Fill(blank, (byte)0xFF);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(blank);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        var cartridge = Debugger.cpu!.bus.cartridge;
        using (FileStream file = new(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.ReadWrite))
            if (Array.IndexOf(cartridge.SaveSizes, (int)file.Length) < 0)
                throw new ArgumentException($"This cartridge's save is {string.Join(" or ", cartridge.SaveSizes)} bytes");
        cartridge.InsertSave(path, readOnly);
    }

    public override void EjectStorage(string slot) =>
        throw new InvalidOperationException("The save memory is part of the cartridge: insert another file in its place");

    public override void FlushStorage(string slot) => Debugger.FlushSave();
}
