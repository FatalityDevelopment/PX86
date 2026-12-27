using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

public sealed partial class IDE
{
    internal void SaveState(BinaryWriter w)
    {
        StateData.Write(w, buffer);
        StateData.WriteValue(w, dvdLength);
        StateData.WriteValue(w, dvdOffset);
        StateData.WriteValue(w, dvdIsXbox);
        StateData.WriteValue(w, dvdBootXbe);
        StateData.WriteValue(w, LogicalDVDCompatibility);
        StateData.WriteValue(w, dvdGameOffset);
        StateData.WriteValue(w, dvdGameLength);
        StateData.WriteValue(w, dvdVideoLength);
        StateData.WriteValue(w, selected);
        StateData.WriteValue(w, transferDrive);
        StateData.WriteValue(w, position);
        StateData.WriteValue(w, length);
        StateData.WriteValue(w, remaining);
        StateData.WriteValue(w, sectors);
        StateData.WriteValue(w, operation);
        StateData.WriteValue(w, lba);
        StateData.WriteValue(w, control);
        StateData.WriteValue(w, command);
        StateData.WriteValue(w, bmCommand);
        StateData.WriteValue(w, bmStatus);
        StateData.WriteValue(w, prdAddress);
        StateData.WriteValue(w, line);
        StateData.WriteValue(w, dma);
        StateData.WriteValue(w, writing);
        StateData.WriteValue(w, hddIdentifyCount);
        StateData.WriteValue(w, hddUnlockCount);
        StateData.WriteValue(w, firstHddSecurity);
        StateData.WriteValue(w, lastHddSecurity);
        StateData.WriteValue(w, unlockedFromLocked);
        StateData.WriteValue(w, packetLimit);
        StateData.WriteValue(w, packetOffset);
        StateData.WriteValue(w, packetLength);
        StateData.WriteValue(w, packetRead);
        StateData.Write(w, lastPacket);
        StateData.Write(w, failedPacket);
        StateData.WriteValue(w, packetCommands);
        StateData.WriteValue(w, packetFailures);
        StateData.Write(w, packetOpcodes);
        StateData.Write(w, rejectedOpcodes);
        StateData.Write(w, packetHistory);
        StateData.Write(w, packetHistorySense);
        StateData.WriteValue(w, failedSense);
        StateData.WriteValue(w, failedAsc);
        StateData.WriteValue(w, failedAscq);
        StateData.WriteValue(w, preventRemoval);
        StateData.WriteValue(w, dvdPartition);
        StateData.WriteValue(w, dvdAuth);
        StateData.WriteValue(w, dvdChallengeID);
        StateData.WriteValue(w, dvdVerified);
        StateData.WriteValue(w, dvdChallenge);
        StateData.WriteValue(w, dvdResponse);
        foreach (Drive d in drives) d.SaveState(w);
    }

    internal void LoadState(BinaryReader r, int version)
    {
        StateData.Read(r, buffer);
        dvdLength = StateData.ReadValue<long>(r);
        dvdOffset = StateData.ReadValue<long>(r);
        dvdIsXbox = StateData.ReadValue<bool>(r);
        dvdBootXbe = StateData.ReadValue<bool>(r);
        LogicalDVDCompatibility = StateData.ReadValue<bool>(r);
        dvdGameOffset = StateData.ReadValue<long>(r);
        dvdGameLength = StateData.ReadValue<long>(r);
        dvdVideoLength = StateData.ReadValue<long>(r);
        selected = StateData.ReadValue<int>(r);
        transferDrive = StateData.ReadValue<int>(r);
        position = StateData.ReadValue<int>(r);
        length = StateData.ReadValue<int>(r);
        remaining = StateData.ReadValue<int>(r);
        sectors = StateData.ReadValue<int>(r);
        operation = StateData.ReadValue<int>(r);
        lba = StateData.ReadValue<uint>(r);
        control = StateData.ReadValue<byte>(r);
        command = StateData.ReadValue<byte>(r);
        bmCommand = StateData.ReadValue<byte>(r);
        bmStatus = StateData.ReadValue<byte>(r);
        prdAddress = StateData.ReadValue<uint>(r);
        line = StateData.ReadValue<bool>(r);
        dma = StateData.ReadValue<bool>(r);
        writing = StateData.ReadValue<bool>(r);
        hddIdentifyCount = StateData.ReadValue<uint>(r);
        hddUnlockCount = StateData.ReadValue<uint>(r);
        firstHddSecurity = StateData.ReadValue<ushort>(r);
        lastHddSecurity = StateData.ReadValue<ushort>(r);
        unlockedFromLocked = StateData.ReadValue<bool>(r);
        packetLimit = StateData.ReadValue<int>(r);
        packetOffset = StateData.ReadValue<int>(r);
        packetLength = StateData.ReadValue<int>(r);
        packetRead = StateData.ReadValue<bool>(r);
        StateData.Read(r, lastPacket);
        StateData.Read(r, failedPacket);
        packetCommands = StateData.ReadValue<uint>(r);
        packetFailures = StateData.ReadValue<uint>(r);
        StateData.Read(r, packetOpcodes);
        StateData.Read(r, rejectedOpcodes);
        StateData.Read(r, packetHistory);
        StateData.Read(r, packetHistorySense);
        failedSense = StateData.ReadValue<byte>(r);
        failedAsc = StateData.ReadValue<byte>(r);
        failedAscq = StateData.ReadValue<byte>(r);
        preventRemoval = StateData.ReadValue<bool>(r);
        dvdPartition = StateData.ReadValue<byte>(r);
        dvdAuth = StateData.ReadValue<byte>(r);
        dvdChallengeID = StateData.ReadValue<byte>(r);
        dvdVerified = StateData.ReadValue<uint>(r);
        dvdChallenge = StateData.ReadValue<uint>(r);
        dvdResponse = StateData.ReadValue<uint>(r);
        foreach (Drive d in drives) d.LoadState(r);
        if (version < 7) folderDisk?.SkipLegacyState(r, version);
        folderDisk?.DetachCaches();
        LastError = string.Empty;
    }
    // The HDD cache partitions the title uses (FatxFolderDisk.SaveCaches), kept
    // in the store of its state folder. A raw disk image has no such record.
    internal bool SaveCaches(BinaryWriter w, string folder)
    {
        if (folderDisk == null) return false;
        folderDisk.SaveCaches(w, Store(folderDisk, folder));
        return true;
    }
    internal Action? ReadCaches(BinaryReader r, string folder) => folderDisk?.ReadCaches(r, Store(folderDisk, folder));
    private SaveStates.CacheStore Store(FatxFolderDisk disk, string folder)
    {
        SaveStates.CacheStore store = disk.Store(folder);
        if (dvd != null && dvdIsXbox)
            store.UseDisc(disk.Disc(dvd.Name, System.Runtime.InteropServices.MemoryMarshal.Read<UInt128>(DiscIdentity()), () => DiscFiles(dvd, dvdGameOffset)));
        return store;
    }
    internal void CompactCaches(string folder, HashSet<UInt128> live)
    {
        if (folderDisk == null) return;
        folderDisk.MountedCaches(live);
        folderDisk.Store(folder).Compact(live);
    }
    internal void SaveMediaIdentity(BinaryWriter w)
    {
        w.Write(folderDisk != null);
        w.Write(hddLength);
        w.Write(folderDisk?.RootPath ?? hdd?.Name ?? string.Empty);
        w.Write(dvd != null);
        if (dvd != null)
        {
            w.Write(Path.GetFileName(dvd.Name)); w.Write(dvd.Length);
            // Identify the disc by the partition descriptors, not by a full multi-GB read.
            w.Write(DiscIdentity());
        }
    }
    private byte[] DiscIdentity()
    {
        Span<byte> header = stackalloc byte[2048];
        long pos = dvd!.Position;
        try
        {
            dvd.Position = dvdGameOffset + 32L * 2048;
            dvd.ReadExactly(header);
            return System.Security.Cryptography.SHA256.HashData(header);
        }
        finally { dvd.Position = pos; }
    }
    internal bool CheckMediaIdentity(BinaryReader r)
    {
        if (r.ReadBoolean() != (folderDisk != null) || r.ReadInt64() != hddLength ||
            !string.Equals(r.ReadString(), folderDisk?.RootPath ?? hdd?.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            r.ReadBoolean() != (dvd != null)) return false;
        return dvd == null || (string.Equals(r.ReadString(), Path.GetFileName(dvd.Name), StringComparison.OrdinalIgnoreCase) &&
            r.ReadInt64() == dvd.Length && r.ReadBytes(32).AsSpan().SequenceEqual(DiscIdentity()));
    }
}
