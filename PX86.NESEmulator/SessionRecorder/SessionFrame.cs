using CPUProcessor = PX86.NESEmulator.CPU.CPU;
using System;
using System.IO;

namespace PX86.NESEmulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameNES? nesFrame;

        public SessionFrame(CPUProcessor processor)
        {
            nesFrame = new SessionFrameNES(processor);
            processorIndex = 0;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return nesFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => nesFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return nesFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return nesFrame!.ChangesString(((SessionFrame)previous).nesFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.CopyFrame(((SessionFrame)source).nesFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return nesFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return nesFrame!.ChangedBytes(((SessionFrame)previous).nesFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return nesFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: nesFrame!.ReadChanges(reader, ((SessionFrame)previous).nesFrame!); return;
            }
        }

    }
}
