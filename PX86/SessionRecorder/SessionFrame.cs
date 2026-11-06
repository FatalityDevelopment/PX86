using System.IO;

namespace PX86
{
    public abstract class SessionFrame
    {
        public abstract ulong Position { get; }
        public abstract ulong MemoryValue { get; }
        public abstract void CopyFrame(SessionFrame source);
        public abstract string ChangesString(SessionFrame previous);
        public abstract override string ToString();
        public abstract byte[] ToBytes();
        public abstract byte[] ChangedBytes(SessionFrame previous);
        public abstract byte[] PathBytes();
        public abstract void LoadFromString(string source);
        public abstract void ReadFull(BinaryReader reader);
        public abstract void ReadChanges(BinaryReader reader, SessionFrame previous);
        public abstract void ReadPath(BinaryReader reader);
    }
}
