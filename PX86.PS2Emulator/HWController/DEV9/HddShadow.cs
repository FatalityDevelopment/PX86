using PX86;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PX86.PS2Emulator.HWController
{
    // Indexed 512-byte records, not an allocated disk image. Deleted slots are reused.
    internal sealed class HddShadow : System.IDisposable
    {
        private const uint Magic = 0x31444850; // PHD1
        private const int HeaderSize = 16;
        private const int RecordSize = 516;
        // Keep small shadow files resident. Large game partitions stay disk-backed.
        private const int ResidentLimit = 32 * 1024 * 1024;
        private byte[]? resident;
        private bool dirty;
        // Open-handle-close: the file is opened when an operation first touches it and
        // released when that operation ends (Release), never held between operations.
        private readonly string path;
        private FileStream? opened;
        private FileStream stream => opened ??= new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        private readonly Dictionary<uint, long> records = new();
        private readonly Stack<long> free = new();
        public IEnumerable<uint> Keys => records.Keys;
        public bool Valid { get; private set; }
        public uint TotalSectors { get; private set; }
        // Header bytes 8..15: the drive's guest record count at the previous start, with
        // a marker, so startup can report what the guest wrote since then. Kept only in
        // the drive table's shadow.
        private const uint GuestCountMarker = 0x31435247; // GRC1
        public bool HasStoredGuestRecords { get; private set; }
        public uint StoredGuestRecords { get; private set; }

        // Guest sectors held here. Keys at or above the drive's sector count are the
        // emulator's own catalog/slack bookkeeping, which the guest never sees.
        public int CountGuestSectors(uint driveSectors, System.Func<uint, bool> exclude)
        {
            int n = 0;
            foreach (uint key in records.Keys)
                if (key < driveSectors && !exclude(key))
                    n++;
            return n;
        }

        public void StoreGuestRecords(uint count)
        {
            // Startup should not rewrite/fsync the same counter on every launch.
            if (HasStoredGuestRecords && StoredGuestRecords == count)
            {
                Release();
                return;
            }
            System.Span<byte> word = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(word, count);
            BinaryPrimitives.WriteUInt32LittleEndian(word[4..], GuestCountMarker);
            stream.Position = 8;
            stream.Write(word);
            UpdateResident(8, word);
            stream.Flush(true);
            dirty = false;
            HasStoredGuestRecords = true;
            StoredGuestRecords = count;
            Release();
        }

        public HddShadow(string path, uint totalSectors)
        {
            this.path = path;
            Load(totalSectors);
            Release();
        }

        private void Load(uint totalSectors)
        {
            System.Span<byte> header = stackalloc byte[HeaderSize];
            if (stream.Length == 0)
            {
                header.Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
                BinaryPrimitives.WriteUInt32LittleEndian(header[4..], totalSectors);
                stream.Write(header);
                dirty = true;
            }
            stream.Position = 0;
            if (stream.Read(header) != HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
                return;
            TotalSectors = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if ((stream.Length - HeaderSize) % RecordSize != 0)
                return;
            long fileLength = stream.Length;
            long recordCount = (fileLength - HeaderSize) / RecordSize;
            records.EnsureCapacity((int)System.Math.Min(recordCount, int.MaxValue));

            // The usual .part/.fs is small: retain all its records so startup's APA
            // and PFS metadata reads do not reopen/seek the same shadow repeatedly.
            if (fileLength <= ResidentLimit)
            {
                resident = new byte[(int)fileLength];
                stream.Position = 0;
                stream.ReadExactly(resident);
                for (long offset = HeaderSize; offset < fileLength; offset += RecordSize)
                {
                    uint sector = BinaryPrimitives.ReadUInt32LittleEndian(resident.AsSpan((int)offset, 4));
                    if (sector == uint.MaxValue) free.Push(offset);
                    else records[sector] = offset;
                }
            }
            else
            {
                // A raw game partition can be multiple GiB. Index sequentially
                // without retaining its sector payloads in host RAM.
                byte[] chunk = new byte[RecordSize * 8192];
                stream.Position = HeaderSize;
                long offset = HeaderSize;
                while (offset < fileLength)
                {
                    int want = (int)System.Math.Min(chunk.Length, fileLength - offset);
                    stream.ReadExactly(chunk.AsSpan(0, want));
                    for (int pos = 0; pos < want; pos += RecordSize, offset += RecordSize)
                    {
                        uint sector = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(pos, 4));
                        if (sector == uint.MaxValue) free.Push(offset);
                        else records[sector] = offset;
                    }
                }
            }
            HasStoredGuestRecords = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == GuestCountMarker;
            StoredGuestRecords = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            Valid = true;
        }

        public void Resize(uint totalSectors)
        {
            System.Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(word, totalSectors);
            stream.Position = 4;
            stream.Write(word);
            UpdateResident(4, word);
            stream.Flush(true);
            TotalSectors = totalSectors;
            Release();
        }

        // The size of the drive in a folder, 0 when there is none.
        internal static uint SizeOf(string path)
        {
            if (!File.Exists(path)) return 0;
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            System.Span<byte> header = stackalloc byte[8];
            return file.ReadAtLeast(header, 8, throwOnEndOfStream: false) == 8 && BinaryPrimitives.ReadUInt32LittleEndian(header) == Magic
                ? BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) : 0;
        }

        public bool Read(uint sector, System.Span<byte> data)
        {
            if (!records.TryGetValue(sector, out long offset)) return false;
            if (resident != null)
            {
                int start = (int)offset + 4;
                int count = System.Math.Min(data.Length, System.Math.Max(0, resident.Length - start));
                resident.AsSpan(start, count).CopyTo(data);
                data[count..].Clear();
                return true;
            }
            stream.Position = offset + 4;
            int done = 0;
            while (done < data.Length)
            {
                int read = stream.Read(data[done..]);
                if (read == 0) break;
                done += read;
            }
            data[done..].Clear();
            return true;
        }

        public void Write(uint sector, System.ReadOnlySpan<byte> data)
        {
            if (!records.TryGetValue(sector, out long offset))
            {
                offset = free.Count != 0 ? free.Pop() : stream.Length;
                records.Add(sector, offset);
            }
            System.Span<byte> record = stackalloc byte[RecordSize];
            BinaryPrimitives.WriteUInt32LittleEndian(record, sector);
            data.CopyTo(record[4..]);
            stream.Position = offset;
            stream.Write(record);
            UpdateResident(offset, record);
            dirty = true;
        }

        public void Remove(uint sector)
        {
            if (!records.Remove(sector, out long offset)) return;
            System.Span<byte> key = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(key, uint.MaxValue);
            stream.Position = offset;
            stream.Write(key);
            UpdateResident(offset, key);
            free.Push(offset);
            dirty = true;
        }

        public void Flush()
        {
            // No shadow mutation means no flush-to-device or compaction is needed.
            // Host-file import/reconciliation is independent of this operation.
            if (!dirty)
            {
                Release();
                return;
            }
            // Payload staging must not leave a permanently inflated .fs after
            // those sectors have moved to their ordinary files.
            if (free.Count >= 64 && free.Count > records.Count / 4)
            {
                long[] holes = free.OrderBy(offset => offset).ToArray();
                var occupied = records.OrderByDescending(record => record.Value).ToArray();
                System.Span<byte> data = stackalloc byte[512];
                System.Span<byte> key = stackalloc byte[4];
                int next = 0;
                foreach (long hole in holes)
                {
                    if (next == occupied.Length || hole >= occupied[next].Value) break;
                    var record = occupied[next++];
                    Read(record.Key, data);
                    BinaryPrimitives.WriteUInt32LittleEndian(key, record.Key);
                    stream.Position = hole;
                    stream.Write(key);
                    stream.Write(data);
                    records[record.Key] = hole;
                }
                stream.SetLength(HeaderSize + (long)records.Count * RecordSize);
                free.Clear();
                // Compaction changes offsets in the resident copy. Rebuild it from
                // the committed file once, rather than keeping stale record bytes.
                if (resident != null)
                {
                    int length = checked((int)stream.Length);
                    resident = length <= ResidentLimit ? new byte[length] : null;
                    if (resident != null)
                    {
                        stream.Position = 0;
                        stream.ReadExactly(resident);
                    }
                }
            }
            stream.Flush(true);
            dirty = false;
            Release();
        }

        private void UpdateResident(long offset, System.ReadOnlySpan<byte> value)
        {
            if (resident == null) return;
            long end = offset + value.Length;
            if (end > ResidentLimit)
            {
                resident = null;
                return;
            }
            if (end > resident.Length)
            {
                int capacity = System.Math.Min(ResidentLimit,
                    System.Math.Max((int)end, System.Math.Max(HeaderSize, resident.Length * 2)));
                System.Array.Resize(ref resident, capacity);
            }
            value.CopyTo(resident.AsSpan((int)offset));
        }

        public void Release()
        {
            opened?.Dispose();
            opened = null;
        }

        public void Dispose() => Release();
    }
}
