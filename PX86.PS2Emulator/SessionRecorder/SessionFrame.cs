using EEProcessor = PX86.PS2Emulator.EE.EE;
using VU0Processor = PX86.PS2Emulator.VU.VU0.VU0;
using VU1Processor = PX86.PS2Emulator.VU.VU1.VU1;
using IOPProcessor = PX86.PS2Emulator.IOP.IOP;
using System;
using System.IO;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameEE? eeFrame;
        private readonly SessionFrameVU0? vu0Frame;
        private readonly SessionFrameVU1? vu1Frame;
        private readonly SessionFrameIOP? iopFrame;

        public SessionFrame(EEProcessor processor)
        {
            eeFrame = new SessionFrameEE(processor);
            processorIndex = 0;
        }

        public SessionFrame(VU0Processor processor)
        {
            vu0Frame = new SessionFrameVU0(processor);
            processorIndex = 1;
        }

        public SessionFrame(VU1Processor processor)
        {
            vu1Frame = new SessionFrameVU1(processor);
            processorIndex = 2;
        }

        public SessionFrame(IOPProcessor processor)
        {
            iopFrame = new SessionFrameIOP(processor);
            processorIndex = 3;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return eeFrame!.CpuPosition;
                    case 1: return vu0Frame!.CpuPosition;
                    case 2: return vu1Frame!.CpuPosition;
                    case 3: return iopFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => eeFrame!.MemoryVal,
            1 => vu0Frame!.MemoryVal,
            2 => vu1Frame!.MemoryVal,
            3 => iopFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.CaptureFrame(address, word0, word1); return;
                case 1: vu0Frame!.CaptureFrame(address, word0, word1); return;
                case 2: vu1Frame!.CaptureFrame(address, word0, word1); return;
                case 3: iopFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return eeFrame!.ToString();
                case 1: return vu0Frame!.ToString();
                case 2: return vu1Frame!.ToString();
                case 3: return iopFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return eeFrame!.ChangesString(((SessionFrame)previous).eeFrame!);
                case 1: return vu0Frame!.ChangesString(((SessionFrame)previous).vu0Frame!);
                case 2: return vu1Frame!.ChangesString(((SessionFrame)previous).vu1Frame!);
                case 3: return iopFrame!.ChangesString(((SessionFrame)previous).iopFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.CopyFrame(((SessionFrame)source).eeFrame!); return;
                case 1: vu0Frame!.CopyFrame(((SessionFrame)source).vu0Frame!); return;
                case 2: vu1Frame!.CopyFrame(((SessionFrame)source).vu1Frame!); return;
                case 3: iopFrame!.CopyFrame(((SessionFrame)source).iopFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return eeFrame!.ToBytes();
                case 1: return vu0Frame!.ToBytes();
                case 2: return vu1Frame!.ToBytes();
                case 3: return iopFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return eeFrame!.ChangedBytes(((SessionFrame)previous).eeFrame!);
                case 1: return vu0Frame!.ChangedBytes(((SessionFrame)previous).vu0Frame!);
                case 2: return vu1Frame!.ChangedBytes(((SessionFrame)previous).vu1Frame!);
                case 3: return iopFrame!.ChangedBytes(((SessionFrame)previous).iopFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return eeFrame!.PathBytes();
                case 1: return vu0Frame!.PathBytes();
                case 2: return vu1Frame!.PathBytes();
                case 3: return iopFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.LoadFromString(source); return;
                case 1: vu0Frame!.LoadFromString(source); return;
                case 2: vu1Frame!.LoadFromString(source); return;
                case 3: iopFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.ReadFull(reader); return;
                case 1: vu0Frame!.ReadFull(reader); return;
                case 2: vu1Frame!.ReadFull(reader); return;
                case 3: iopFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.ReadPath(reader); return;
                case 1: vu0Frame!.ReadPath(reader); return;
                case 2: vu1Frame!.ReadPath(reader); return;
                case 3: iopFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: eeFrame!.ReadChanges(reader, ((SessionFrame)previous).eeFrame!); return;
                case 1: vu0Frame!.ReadChanges(reader, ((SessionFrame)previous).vu0Frame!); return;
                case 2: vu1Frame!.ReadChanges(reader, ((SessionFrame)previous).vu1Frame!); return;
                case 3: iopFrame!.ReadChanges(reader, ((SessionFrame)previous).iopFrame!); return;
            }
        }

    }
}
