using System.IO;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly SessionFrameGekko gekkoFrame;

        public SessionFrame(Processor processor)
        {
            gekkoFrame = new SessionFrameGekko(processor);
        }

        // These two accessors implement the existing host recording contract.
        public override ulong Position => gekkoFrame.CpuPosition;
        public override ulong MemoryValue => gekkoFrame.MemoryVal;

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            gekkoFrame.CaptureFrame(address, word0, word1);
        }

        public override string ToString() => gekkoFrame.ToString();
        public override string ChangesString(PX86.SessionFrame previous) => gekkoFrame.ChangesString(((SessionFrame)previous).gekkoFrame);
        public override void CopyFrame(PX86.SessionFrame source) => gekkoFrame.CopyFrame(((SessionFrame)source).gekkoFrame);
        public override byte[] ToBytes() => gekkoFrame.ToBytes();
        public override byte[] ChangedBytes(PX86.SessionFrame previous) => gekkoFrame.ChangedBytes(((SessionFrame)previous).gekkoFrame);
        public override byte[] PathBytes() => gekkoFrame.PathBytes();
        public override void LoadFromString(string source) => gekkoFrame.LoadFromString(source);
        public override void ReadFull(BinaryReader reader) => gekkoFrame.ReadFull(reader);
        public override void ReadPath(BinaryReader reader) => gekkoFrame.ReadPath(reader);
        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous) => gekkoFrame.ReadChanges(reader, ((SessionFrame)previous).gekkoFrame);
    }
}
