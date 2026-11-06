using CPUProcessor = PX86.GBEmulator.CPU.CPU;
using System;
using System.IO;

namespace PX86.GBEmulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameGB? gbFrame;

        public SessionFrame(CPUProcessor processor)
        {
            gbFrame = new SessionFrameGB(processor);
            processorIndex = 0;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return gbFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => gbFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return gbFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return gbFrame!.ChangesString(((SessionFrame)previous).gbFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.CopyFrame(((SessionFrame)source).gbFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return gbFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return gbFrame!.ChangedBytes(((SessionFrame)previous).gbFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return gbFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: gbFrame!.ReadChanges(reader, ((SessionFrame)previous).gbFrame!); return;
            }
        }

    }
}
