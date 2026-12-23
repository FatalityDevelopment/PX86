namespace PX86.XBOXEmulator;

public sealed unsafe partial class Program
{
    private string pendingState = string.Empty;
    private bool stateLoadStarted;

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

    internal void ReadState(BinaryReader reader, int version)
    {
        if (!cpu.memory.ram.CheckIdentity(reader) || reader.ReadByte() != hw.pci.Revision || !hw.ide.CheckMediaIdentity(reader))
            throw new InvalidDataException("Save state requires the same Xbox firmware, MCPX revision, disc and HDD mode.");
        // All compatibility checks precede changes to the live console.
        stateLoadStarted = true;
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
