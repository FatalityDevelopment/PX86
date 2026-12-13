using System.Security.Cryptography;
namespace PX86.XBOXEmulator.Memory;
public sealed unsafe partial class RAM
{
    internal void SaveIdentity(BinaryWriter w)
    {
        w.Write(SHA256.HashData(bios)); w.Write(SHA256.HashData(mcpx));
    }
    internal bool CheckIdentity(BinaryReader r) => r.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(bios)) &&
        r.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(mcpx));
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
