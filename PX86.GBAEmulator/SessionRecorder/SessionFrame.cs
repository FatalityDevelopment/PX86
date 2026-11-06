using CPUProcessor = PX86.GBAEmulator.CPU.CPU;
using System;
using System.IO;

namespace PX86.GBAEmulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameGBA? gbaFrame;

        public SessionFrame(CPUProcessor processor)
        {
            gbaFrame = new SessionFrameGBA(processor);
            processorIndex = 0;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return gbaFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => gbaFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return gbaFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return gbaFrame!.ChangesString(((SessionFrame)previous).gbaFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.CopyFrame(((SessionFrame)source).gbaFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return gbaFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return gbaFrame!.ChangedBytes(((SessionFrame)previous).gbaFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return gbaFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: gbaFrame!.ReadChanges(reader, ((SessionFrame)previous).gbaFrame!); return;
            }
        }

    }
}
