namespace PX86.XBOXEmulator;

public sealed unsafe partial class Program
{
    private string pendingState = string.Empty;
    private bool stateLoadStarted;

    // The defaults that the settings show, with the saved values on top. Defaults are not
    // written into the user's file.
    private static Dictionary<string, string> ReadConsoleSettings()
    {
        Dictionary<string, string> values = Settings.GetAllValuesFromString(PX86.Menus.ConsoleSettings.Xbox.DefaultSettings);
        foreach ((string key, string value) in Settings.GetAllValues(ConsoleName)) values[key] = value;
        return values;
    }

    internal void SetStateError(string message) => error = message;

    internal void WriteState(BinaryWriter writer)
    {
        cpu.memory.ram.SaveIdentity(writer);
        writer.Write(hw.pci.Revision);
        hw.ide.SaveMediaIdentity(writer);
        cpu.SaveState(writer);
        hw.pci.SaveState(writer);
        cpu.memory.ram.SaveState(writer);
        hw.lpc.SaveState(writer); hw.pit.SaveState(writer); hw.rtc.SaveState(writer);
        hw.smbus.SaveState(writer); hw.ide.SaveState(writer);
        hw.apu.SaveState(writer); hw.ac97.SaveState(writer);
        hw.usb0.SaveState(writer); hw.usb1.SaveState(writer); hw.nic.SaveState(writer);
        hw.gpu.SaveState(writer); hw.pic.SaveState(writer);
    }

    internal bool SaveCaches(BinaryWriter writer, string folder) => hw.ide.SaveCaches(writer, folder);
    internal Action? ReadCaches(BinaryReader reader, string folder) => hw.ide.ReadCaches(reader, folder);
    internal void CompactCaches(string folder, HashSet<UInt128> live) => hw.ide.CompactCaches(folder, live);

    internal void SaveFirmware(BinaryWriter writer) => cpu.memory.ram.SaveFirmware(writer);
    // Where the BIOS and the MCPX boot ROM are selected from.
    private static string[] FirmwareFolders() => new[] { "bios_file", "mcpx_rom_file" }
        .Select(ReadConsoleSettings().GetValueOrDefault).Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => Path.GetDirectoryName(Path.GetFullPath(path!, AppContext.BaseDirectory))!)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal void ReadState(BinaryReader reader, int version, byte[]? firmware)
    {
        var roms = cpu.memory.ram.FindFirmware(reader, firmware, FirmwareFolders());
        if (reader.ReadByte() != hw.pci.Revision || !hw.ide.CheckMediaIdentity(reader))
            throw new InvalidDataException("Save state requires the same disc, hard disk and Xbox version (1.0, or 1.1 and later).");
        if (roms is not (byte[] bios, byte[] mcpx))
            throw new InvalidDataException("This save state was made on another Xbox BIOS or MCPX boot ROM and does not contain it. Put those files in the folder of the selected BIOS.");
        // All compatibility checks precede changes to the live console.
        stateLoadStarted = true;
        // Loading the CPU drops everything decoded or compiled from the previous ROMs.
        if (cpu.memory.ram.LoadROM(bios, mcpx) < 0) throw new InvalidDataException("The save state's Xbox BIOS is damaged.");
        cpu.LoadState(reader);
        hw.pci.LoadState(reader);
        cpu.memory.ram.LoadState(reader, hw.pci.ROMDisabled);
        hw.lpc.LoadState(reader); hw.pit.LoadState(reader); hw.rtc.LoadState(reader);
        hw.smbus.LoadState(reader); hw.ide.LoadState(reader, version);
        hw.apu.LoadState(reader, version); hw.ac97.LoadState(reader);
        hw.usb0.LoadState(reader); hw.usb1.LoadState(reader); hw.nic.LoadState(reader);
        hw.gpu.LoadState(reader, version); hw.pic.LoadState(reader);
        hw.pic.Bind(cpu.runState);
        Debugger.MemoryWatches.ResetStop(cpu);
    }

    private bool SaveCurrentState(string path)
    {
        if (renderer.SuspendForState() < 0) { error = renderer.ErrorContext; return false; }
        bool saved = SaveStates.SaveState.Save(path, this);
        if (renderer.StartPresentation() < 0) { error = renderer.ErrorContext; return false; }
        return saved;
    }

    // Called at the normal command boundary, or before starting Quick Play.
    private int LoadCurrentState(string path, bool resumePresentation)
    {
        stateLoadStarted = false;
        if (renderer.SuspendForState() < 0) { error = renderer.ErrorContext; return HardwareUnavailable; }
        bool loaded = SaveStates.SaveState.Load(path, this);
        if (!loaded && stateLoadStarted) return HardwareUnavailable;
        if (loaded)
        {
            ResetDirectLaunch(false);
            GameConsole.Audio.Clear();
            renderer.StateRestored();
        }
        if (resumePresentation)
        {
            if (renderer.StartPresentation() < 0) { error = renderer.ErrorContext; return HardwareUnavailable; }
        }
        stateLoadStarted = false;
        return loaded ? 0 : 1;
    }
}
