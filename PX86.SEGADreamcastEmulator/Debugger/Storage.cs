using System;
using System.IO;
using System.Linq;
using PX86.Grpc;
using PX86.SEGADreamcastEmulator.HWController;

namespace PX86.SEGADreamcastEmulator.Debugger;

// Each controller's first expansion slot: it holds a VMU or nothing. The VMU is the card and its
// contents in one, so the storage slot and the expansion slot are two views of the same thing, and
// the Maple bus sees a card come and go while the game runs, as on the console.
public sealed unsafe partial class Grpc
{
    private static readonly StorageFormatInfo[] VmuFormats = [new("vmu-128k", "VMU (128 KB flash image)", [Maple.VmuBytes], [".bin", ".vmu"])];
    private static string VmuSlot(int port) => $"vmu-{(char)('a' + port)}1";

    private static int VmuPort(string slot)
    {
        for (int port = 0; port < 4; port++)
            if (slot == VmuSlot(port)) return port;
        throw new ArgumentException("Unknown slot");
    }

    // The cards of a game in session; the settings choose the ones a launch starts with.
    private Maple SessionCards()
    {
        if (backend.hw?.maple == null || !backend.Running && !backend.DebuggerWindow.Paused)
            throw new InvalidOperationException("No game is loaded: a launch puts in the cards of the settings");
        return backend.hw.maple;
    }

    public override StorageSlotInfo[] StorageSlots()
    {
        var maple = backend.hw?.maple;
        if (maple == null) return [];
        return Enumerable.Range(0, 4).Select(port => new StorageSlotInfo(VmuSlot(port), $"Controller {(char)('A' + port)} VMU",
            StorageMediumKind.MemoryCard, VmuFormats, true,
            maple.VmuFile(port) is { } card ? new StorageMediumInfo(card.Path, VmuFormats[0].Id, Maple.VmuBytes, card.ReadOnly) : null)).ToArray();
    }

    public override void CreateStorage(string slot, string format, ulong size, string path)
    {
        VmuPort(slot);
        byte[] image = new byte[Maple.VmuBytes];
        Maple.FormatVmu(image);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(image);
    }

    public override void InsertStorage(string slot, string path, string format, bool readOnly)
    {
        int port = VmuPort(slot);
        Maple maple = SessionCards();
        if (!File.Exists(path) || new FileInfo(path).Length != Maple.VmuBytes) throw new ArgumentException("A VMU image is a file of 131072 bytes");
        for (int other = 0; other < 4; other++)
            if (other != port && maple.VmuFile(other) is { } card && string.Equals(Path.GetFullPath(card.Path), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"That card is in controller {(char)('A' + other)}");
        if (!maple.InsertVmu(port, path, readOnly, true, out string error)) throw new InvalidOperationException(error);
    }

    public override void EjectStorage(string slot)
    {
        int port = VmuPort(slot);
        if (!SessionCards().EjectVmu(port, out string error)) throw new InvalidOperationException(error);
    }

    public override void FlushStorage(string slot)
    {
        int port = VmuPort(slot);
        if (backend.hw?.maple is { } maple && !maple.SaveVmu(port, out string error)) throw new InvalidOperationException(error);
    }

    private static readonly ExpansionOptionInfo[] ControllerOptions =
    [
        new("none", "Empty", "Nothing in the slot", false),
        new("vmu", "Visual Memory Unit", "Memory card with 200 blocks for saves, a clock and a screen", false)
    ];

    public override ExpansionSlotInfo[] ExpansionSlots()
    {
        var maple = backend.hw?.maple;
        if (maple == null) return [];
        return Enumerable.Range(0, 4).Select(port => new ExpansionSlotInfo($"controller-{(char)('a' + port)}-slot-1", $"Controller {(char)('A' + port)} Expansion Slot 1",
            $"port-{port + 1}", ControllerOptions, maple.VmuFile(port) != null ? "vmu" : "none")).ToArray();
    }

    // A VMU goes in with the port's own file, as the settings put it in.
    public override bool SetExpansion(string slot, string option)
    {
        int port = Array.FindIndex(ExpansionSlots(), s => s.Id == slot);
        if (port < 0) throw new ArgumentException("Unknown slot");
        if (option == "none") EjectStorage(VmuSlot(port));
        else
        {
            string path = Path.GetFullPath(Maple.StandardVmu(Program.DeviceDirectory("VMU"), port));
            for (int other = 0; other < 4; other++)
                if (backend.hw.maple.VmuFile(other) is { } card && string.Equals(Path.GetFullPath(card.Path), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"This controller's card is in controller {(char)('A' + other)}");
            if (!SessionCards().InsertVmu(port, path, false, true, out string error)) throw new InvalidOperationException(error);
        }
        return false;
    }
}
