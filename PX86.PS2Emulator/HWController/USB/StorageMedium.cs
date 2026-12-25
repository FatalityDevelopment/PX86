using System;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    // What a storage device keeps its sectors in. Reading and writing throw what the host's files
    // throw; the device reports that as an error of the medium.
    internal abstract class StorageMedium : IDisposable
    {
        internal const int SectorSize = 512;

        // Names this insertion of the medium and what was written since: equal only for equal contents.
        private readonly string session = Guid.NewGuid().ToString("N");
        private ulong revision;

        internal string Path { get; }
        internal bool ReadOnly { get; private protected init; }
        internal long Sectors { get; private protected init; }
        // Something written is not on the host yet.
        internal bool Dirty { get; private protected set; }
        private protected string UnwrittenStamp = "";
        internal string Stamp => revision == 0 ? UnwrittenStamp : session + revision;

        private protected StorageMedium(string path) => Path = System.IO.Path.GetFullPath(path);

        private protected void NoteWrite()
        {
            revision++;
            Dirty = true;
        }

        internal abstract void Read(long sector, Span<byte> data);

        // False: the medium does not take this change.
        internal abstract bool Write(long sector, ReadOnlySpan<byte> data);

        // Brings what was written to the host. last: nothing more follows, or not for a while, so
        // that contents in the middle of a change are stored as far as they go. False while some
        // of it still waits for the rest.
        internal abstract bool Flush(bool last);

        // After a last Flush that failed: keeps what it can some other way.
        internal virtual void Rescue() { }

        public abstract void Dispose();
    }

    // Image mode: the sectors of a file.
    internal sealed class ImageMedium : StorageMedium
    {
        private readonly FileStream file;

        internal ImageMedium(string path, bool readOnly) : base(path)
        {
            FileInfo info = new(Path);
            if (!info.Exists) throw new FileNotFoundException("Image not found: " + Path);
            ReadOnly = readOnly || info.IsReadOnly;
            Sectors = info.Length / SectorSize;
            if (Sectors == 0) throw new IOException("The image is empty: " + Path);
            file = new FileStream(Path, FileMode.Open, ReadOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read, 0);
            UnwrittenStamp = $"image {info.Length} {info.LastWriteTimeUtc.Ticks}";
        }

        internal override void Read(long sector, Span<byte> data)
        {
            file.Position = sector * SectorSize;
            file.ReadExactly(data);
        }

        internal override bool Write(long sector, ReadOnlySpan<byte> data)
        {
            NoteWrite();
            file.Position = sector * SectorSize;
            file.Write(data);
            return true;
        }

        internal override bool Flush(bool last)
        {
            if (Dirty) file.Flush(true);
            Dirty = false;
            return true;
        }

        public override void Dispose() => file.Dispose();
    }
}
