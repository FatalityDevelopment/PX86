using System.Security.Cryptography;
namespace PX86.XBOXEmulator.Memory;
public sealed unsafe partial class RAM
{
    internal void SaveIdentity(BinaryWriter w)
    {
        w.Write(SHA256.HashData(bios)); w.Write(SHA256.HashData(mcpx));
    }
    // The ROMs the machine runs on are part of its state: the MCPX boot ROM, then the BIOS.
    internal void SaveFirmware(BinaryWriter w) { w.Write(mcpx); w.Write(bios); }
    // The ROMs a state was made on: those in use, the state's own, or, for a state that has
    // only their checksums, files beside the selected ones. Null when there are none.
    internal (byte[] Bios, byte[] Mcpx)? FindFirmware(BinaryReader r, byte[]? saved, string[] folders)
    {
        byte[] biosHash = r.ReadBytes(32), mcpxHash = r.ReadBytes(32);
        if (saved != null)
        {
            if (saved.Length <= 512 || !Matches(saved.AsSpan(512), biosHash) || !Matches(saved.AsSpan(0, 512), mcpxHash))
                throw new InvalidDataException("The save state's Xbox BIOS is damaged.");
            return (saved[512..], saved[..512]);
        }
        byte[]? stateBios = Matches(bios, biosHash) ? bios : FindFile(folders, biosHash, 0x40000, 0x80000, 0x100000);
        byte[]? stateMcpx = Matches(mcpx, mcpxHash) ? mcpx : FindFile(folders, mcpxHash, 512);
        return stateBios == null || stateMcpx == null ? null : (stateBios, stateMcpx);
    }
    private static bool Matches(ReadOnlySpan<byte> rom, byte[] hash) => SHA256.HashData(rom).AsSpan().SequenceEqual(hash);
    private static byte[]? FindFile(string[] folders, byte[] hash, params long[] sizes)
    {
        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (Array.IndexOf(sizes, file.Length) < 0) continue;
                try
                {
                    byte[] rom = File.ReadAllBytes(file.FullName);
                    if (Matches(rom, hash)) return rom;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } // not this one then
            }
        }
        return null;
    }
    internal void SaveState(BinaryWriter w)
    {
        w.Write(logicalDVDActive); w.Write(MainRAM);
    }
    internal void LoadState(BinaryReader r, bool romDisabled)
    {
        logicalDVDActive = r.ReadBoolean();
        r.BaseStream.ReadExactly(MainRAM);
        if (romDisabled) HideOverlay(); else RestoreOverlay();
    }
}
