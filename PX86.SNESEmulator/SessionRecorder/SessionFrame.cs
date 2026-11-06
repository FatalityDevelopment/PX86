using SCPUProcessor = PX86.SNESEmulator.SCPU.SCPU;
using SMPProcessor = PX86.SNESEmulator.SMP.SMP;
using GSUProcessor = PX86.SNESEmulator.GSU.GSUProcessor;
using System;
using System.IO;

namespace PX86.SNESEmulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameSCPU? scpuFrame;
        private readonly SessionFrameSMP? smpFrame;
        private readonly SessionFrameGSU? gsuFrame;

        public SessionFrame(SCPUProcessor processor)
        {
            scpuFrame = new SessionFrameSCPU(processor);
            processorIndex = 0;
        }

        public SessionFrame(SMPProcessor processor)
        {
            smpFrame = new SessionFrameSMP(processor);
            processorIndex = 1;
        }

        public SessionFrame(GSUProcessor processor)
        {
            gsuFrame = new SessionFrameGSU(processor);
            processorIndex = 2;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return scpuFrame!.CpuPosition;
                    case 1: return smpFrame!.CpuPosition;
                    case 2: return gsuFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => scpuFrame!.MemoryVal,
            1 => smpFrame!.MemoryVal,
            2 => gsuFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.CaptureFrame(address, word0, word1); return;
                case 1: smpFrame!.CaptureFrame(address, word0, word1); return;
                case 2: gsuFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return scpuFrame!.ToString();
                case 1: return smpFrame!.ToString();
                case 2: return gsuFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return scpuFrame!.ChangesString(((SessionFrame)previous).scpuFrame!);
                case 1: return smpFrame!.ChangesString(((SessionFrame)previous).smpFrame!);
                case 2: return gsuFrame!.ChangesString(((SessionFrame)previous).gsuFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.CopyFrame(((SessionFrame)source).scpuFrame!); return;
                case 1: smpFrame!.CopyFrame(((SessionFrame)source).smpFrame!); return;
                case 2: gsuFrame!.CopyFrame(((SessionFrame)source).gsuFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return scpuFrame!.ToBytes();
                case 1: return smpFrame!.ToBytes();
                case 2: return gsuFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return scpuFrame!.ChangedBytes(((SessionFrame)previous).scpuFrame!);
                case 1: return smpFrame!.ChangedBytes(((SessionFrame)previous).smpFrame!);
                case 2: return gsuFrame!.ChangedBytes(((SessionFrame)previous).gsuFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return scpuFrame!.PathBytes();
                case 1: return smpFrame!.PathBytes();
                case 2: return gsuFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.LoadFromString(source); return;
                case 1: smpFrame!.LoadFromString(source); return;
                case 2: gsuFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.ReadFull(reader); return;
                case 1: smpFrame!.ReadFull(reader); return;
                case 2: gsuFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.ReadPath(reader); return;
                case 1: smpFrame!.ReadPath(reader); return;
                case 2: gsuFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: scpuFrame!.ReadChanges(reader, ((SessionFrame)previous).scpuFrame!); return;
                case 1: smpFrame!.ReadChanges(reader, ((SessionFrame)previous).smpFrame!); return;
                case 2: gsuFrame!.ReadChanges(reader, ((SessionFrame)previous).gsuFrame!); return;
            }
        }

    }
}
