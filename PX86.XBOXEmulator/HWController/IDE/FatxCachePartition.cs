using System.Collections;
using Microsoft.Win32.SafeHandles;
using PX86.XBOXEmulator.SaveStates;

namespace PX86.XBOXEmulator.HWController;

internal sealed partial class FatxFolderDisk
{
    // X, Y and Z: the titles' own caches. A title copies hundreds of megabytes there, replaces
    // them at will and makes them again when they are gone, so there is nothing in them for the
    // host: each is one sparse image, and the guest's sectors go straight to it. Closing the
    // disk then has nothing left to write.
    // A loaded save state detaches the partition: the image is no longer written, and the
    // session's writes go to a scratch file over the image or over the state's own clusters.
    private sealed class CachePartition : Volume
    {
        private readonly SafeFileHandle image;
        private bool detached;
        private bool based; // clusters nothing else holds are read from the image
        private bool used;  // the guest read or wrote file data here
        // Clusters written to the image in this session: the guest may not have
        // put them in the FAT yet.
        private BitArray written = new(0);
        // Clusters whose current content a save state's store holds: read from
        // there when detached, and not stored again by the next save.
        private readonly Dictionary<int, CacheStore.Chunk> stored = new();
        private readonly Dictionary<int, long> overlay = new();
        private SafeFileHandle? scratch;

        internal CachePartition(string root, string letter, long offset, long size) : base(letter, offset, size)
        {
            string path = Path.Combine(root, letter + ".img");
            if (File.Exists(path)) CheckLink(path);
            image = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.RandomAccess);
            try
            {
                if (RandomAccess.GetLength(image) != Size)
                {
                    DeviceIoControl(image, 0x000900C4, 0, 0, 0, 0, out _, 0); // FSCTL_SET_SPARSE; without it only slower
                    RandomAccess.SetLength(image, Size);
                }
                Mount();
            }
            catch { image.Dispose(); throw; }
        }

        // The image's contents, dropping anything a detached session had.
        internal void Mount()
        {
            ClearOverlay(); stored.Clear();
            detached = used = false; based = true;
            Span<byte> header = stackalloc byte[16];
            ReadExactly(image, header, 0);
            long cluster = U32(header[8..]) * 512L;
            if (header[..4].SequenceEqual("FATX"u8) && cluster <= int.MaxValue && ValidClusterSize((int)cluster))
            {
                LoadLayout((int)cluster);
                return;
            }
            Layout(DefaultClusterSize);
            written = new(clusterCount + 1);
            "FATX"u8.CopyTo(metadata);
            U32(metadata.AsSpan(4), 0x50583800u | (uint)letter[0]);
            U32(metadata.AsSpan(8), (uint)ClusterSize / 512);
            U32(metadata.AsSpan(12), 1);
            SetFat(0, endOfChain - 7);
            SetFat(1, endOfChain);
            RandomAccess.Write(image, metadata, 0);
            Array.Fill(clusterBuffer, (byte)0xFF); // an empty root directory
            RandomAccess.Write(image, clusterBuffer, Position(1));
        }
        internal void Detach() => detached = true;

        private void LoadLayout(int cluster)
        {
            Layout(cluster);
            written = new(clusterCount + 1);
            ReadExactly(image, metadata, 0);
            ReadExactly(image, tail, Position(clusterCount + 1));
        }
        private long Position(int cluster) => dataStart + (long)(cluster - 1) * ClusterSize;
        private void ClearOverlay()
        {
            overlay.Clear();
            if (scratch != null) RandomAccess.SetLength(scratch, 0);
        }
        private void ReadCluster(int cluster, int within, Span<byte> bytes)
        {
            if (!detached) ReadExactly(image, bytes, Position(cluster) + within);
            else if (overlay.TryGetValue(cluster, out long record)) ReadExactly(scratch!, bytes, record + within);
            else if (stored.TryGetValue(cluster, out CacheStore.Chunk? chunk)) chunk.Store.Read(chunk, within, bytes);
            else if (based) ReadExactly(image, bytes, Position(cluster) + within);
            else bytes.Clear();
        }
        internal override void Read(long offset, Span<byte> bytes)
        {
            if (offset < dataStart) { metadata.AsSpan((int)offset, bytes.Length).CopyTo(bytes); return; }
            int cluster = (int)((offset - dataStart) / ClusterSize) + 1, within = (int)((offset - dataStart) % ClusterSize);
            if (cluster > clusterCount) { tail.AsSpan(within, bytes.Length).CopyTo(bytes); return; }
            used = true;
            ReadCluster(cluster, within, bytes);
        }
        internal override void Write(long offset, ReadOnlySpan<byte> bytes)
        {
            Store(offset, bytes);
            // A FATX header with another cluster size is a format.
            if (offset != 0 || !metadata.AsSpan(0, 4).SequenceEqual("FATX"u8)) return;
            long cluster = U32(metadata.AsSpan(8)) * 512L;
            if (cluster != ClusterSize && cluster <= int.MaxValue && ValidClusterSize((int)cluster)) Reformat((int)cluster);
        }
        private void Store(long offset, ReadOnlySpan<byte> bytes)
        {
            if (!detached) RandomAccess.Write(image, bytes, offset);
            if (offset < dataStart) { bytes.CopyTo(metadata.AsSpan((int)offset)); return; }
            int cluster = (int)((offset - dataStart) / ClusterSize) + 1, within = (int)((offset - dataStart) % ClusterSize);
            if (cluster > clusterCount) { bytes.CopyTo(tail.AsSpan(within)); return; }
            used = true;
            if (!detached) written[cluster] = true;
            else
            {
                if (!overlay.TryGetValue(cluster, out long record))
                {
                    if (bytes.Length != ClusterSize) ReadCluster(cluster, 0, clusterBuffer);
                    scratch ??= File.OpenHandle(Path.Combine(Path.GetTempPath(), "PX86-FATX-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                    record = (long)overlay.Count * ClusterSize;
                    if (bytes.Length != ClusterSize) RandomAccess.Write(scratch, clusterBuffer, record);
                    overlay.Add(cluster, record);
                }
                RandomAccess.Write(scratch!, bytes, record + within);
            }
            stored.Remove(cluster);
        }
        // The guest formatted the partition with another cluster size. Adopt
        // that geometry; every byte it has written so far keeps its exact
        // partition offset (header, FAT and anything already written after it).
        private void Reformat(int cluster)
        {
            stored.Clear();
            if (!detached)
            {
                int oldStart = dataStart, oldSize = ClusterSize;
                BitArray old = written;
                LoadLayout(cluster);
                for (int n = 1; n < old.Length; n++)
                {
                    if (!old[n]) continue;
                    long at = oldStart + (long)(n - 1) * oldSize - dataStart;
                    for (long c = Math.Max(0, at / ClusterSize); c < clusterCount && c * ClusterSize < at + oldSize; c++) written[(int)c + 1] = true;
                }
                return;
            }
            // Over a state or an image whose old filesystem the guest has just declared gone.
            var kept = new List<(long Offset, byte[] Data)> { (0, metadata), (Position(clusterCount + 1), tail) };
            foreach (var (n, record) in overlay)
            {
                var data = new byte[ClusterSize];
                ReadExactly(scratch!, data, record);
                kept.Add((Position(n), data));
            }
            ClearOverlay();
            based = false;
            Layout(cluster);
            written = new(clusterCount + 1);
            foreach (var (at, data) in kept)
                for (int i = 0; i + 512 <= data.Length; i += 512) Store(at + i, data.AsSpan(i, 512));
        }

        internal void SaveCache(BinaryWriter w, CacheStore store)
        {
            w.Write(used);
            if (!used) return;
            w.Write(ClusterSize);
            w.Write(metadata.Length); w.Write(metadata);
            w.Write(tail.Length); w.Write(tail);
            var clusters = new List<int>();
            for (int n = 1; n <= clusterCount; n++)
                if (written[n] || overlay.ContainsKey(n) || stored.ContainsKey(n) || based && Fat(n) != 0) clusters.Add(n);
            Collect(clusters, store);
            w.Write(clusters.Count);
            foreach (int n in clusters)
            {
                UInt128 hash = stored[n].Hash;
                w.Write(n); w.Write((ulong)hash); w.Write((ulong)(hash >> 64));
            }
        }
        // Every cluster ends up in the store. Whole chains, in file order: a file copied from the
        // disc is found by its first cluster, and the others follow it there.
        private void Collect(List<int> clusters, CacheStore store)
        {
            var left = new BitArray(clusterCount + 1);
            var continued = new BitArray(clusterCount + 1);
            foreach (int n in clusters) left[n] = true;
            foreach (int n in clusters)
                if (Fat(n) is uint next && next > 0 && next <= clusterCount) continued[(int)next] = true;
            foreach (int n in clusters) if (!continued[n]) CollectChain(n, left, store);
            foreach (int n in clusters) if (left[n]) CollectChain(n, left, store);
        }
        private void CollectChain(int cluster, BitArray left, CacheStore store)
        {
            long file = -1; // where the disc file starts that this one follows
            int misses = 0;
            for (long offset = 0; left[cluster]; offset += ClusterSize)
            {
                left[cluster] = false;
                uint next = Fat(cluster);
                bool last = next == 0 || next > clusterCount || !left[(int)next];
                bool known = stored.TryGetValue(cluster, out CacheStore.Chunk? chunk) && chunk.Store == store;
                if (known && chunk!.OnDisc) { file = chunk.Position - offset; misses = 0; }
                else if (!known || !chunk!.Sought && store.Disc != null)
                {
                    ReadCluster(cluster, 0, clusterBuffer);
                    long position = -1;
                    if (store.Disc is DiscSource disc && clusterBuffer.AsSpan().ContainsAnyExcept((byte)0))
                    {
                        if (file >= 0 && disc.Holds(file + offset, clusterBuffer)) position = file + offset;
                        // Searched ever more rarely where a file is not a copy; the end of a copy differs by itself.
                        else if ((misses & misses - 1) == 0 && (offset == 0 || !last) && disc.FindFile(clusterBuffer, offset) is long start && start >= 0)
                        {
                            file = start; position = start + offset;
                        }
                        misses = position < 0 ? misses + 1 : 0;
                    }
                    if (known) store.Settle(chunk!, position);
                    else stored[cluster] = store.Add(clusterBuffer, position);
                }
                if (last) return;
                cluster = (int)next;
            }
        }
        // A title that had not touched the partition finds it as it is.
        internal Action ReadCache(BinaryReader r, CacheStore store)
        {
            if (!r.ReadBoolean()) return () => used = false;
            int cluster = r.ReadInt32();
            if (!ValidClusterSize(cluster)) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            byte[] savedMetadata = ReadBlock(r), savedTail = ReadBlock(r);
            int count = r.ReadInt32();
            if (count < 0 || count > Size / cluster) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            var clusters = new List<(int, CacheStore.Chunk)>(count);
            for (int i = 0; i < count; i++)
            {
                int n = r.ReadInt32();
                if (store.Find(ReadHash(r)) is not CacheStore.Chunk chunk || chunk.Length != cluster || n < 1 || n > Size / cluster)
                    throw new InvalidDataException("The save state's Xbox cache data (Cache files beside the slots) is missing or damaged.");
                clusters.Add((n, chunk));
            }
            return () =>
            {
                ClearOverlay(); stored.Clear();
                Layout(cluster);
                written = new(clusterCount + 1);
                savedMetadata.AsSpan(0, Math.Min(metadata.Length, savedMetadata.Length)).CopyTo(metadata);
                savedTail.AsSpan(0, Math.Min(tail.Length, savedTail.Length)).CopyTo(tail);
                foreach (var (n, chunk) in clusters) stored[n] = chunk;
                based = false; used = detached = true;
            };
        }
        private static byte[] ReadBlock(BinaryReader r)
        {
            int size = r.ReadInt32();
            if (size is < 0 or > 1 << 26) throw new InvalidDataException("Invalid Xbox cache partition in save state.");
            byte[] block = new byte[size];
            r.BaseStream.ReadExactly(block);
            return block;
        }
        internal void MountedCache(HashSet<UInt128> live) { foreach (CacheStore.Chunk chunk in stored.Values) live.Add(chunk.Hash); }
        public override void Dispose() { image.Dispose(); scratch?.Dispose(); }
    }
}
