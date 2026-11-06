using System;
using System.IO;
using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class SessionFrame : PX86.SessionFrame
    {
        private readonly int processorIndex;
        private readonly SessionFrameVR4300? vr4300Frame;
        private readonly SessionFrameRSP? rspFrame;
        private readonly SessionFrameRDP? rdpFrame;

        public SessionFrame(CPU processor)
        {
            vr4300Frame = new SessionFrameVR4300(processor);
            processorIndex = 0;
        }

        public SessionFrame(RSP processor)
        {
            rspFrame = new SessionFrameRSP(processor);
            processorIndex = 1;
        }

        public SessionFrame(DPC processor)
        {
            rdpFrame = new SessionFrameRDP(processor);
            processorIndex = 2;
        }

        public override ulong Position
        {
            get
            {
                switch (processorIndex)
                {
                    case 0: return vr4300Frame!.CpuPosition;
                    case 1: return rspFrame!.CpuPosition;
                    case 2: return rdpFrame!.CpuPosition;
                    default: return 0;
                }
            }
        }

        public override ulong MemoryValue => processorIndex switch
        {
            0 => vr4300Frame!.MemoryVal,
            1 => rspFrame!.MemoryVal,
            2 => rdpFrame!.MemoryVal,
            _ => 0
        };

        public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.CaptureFrame(address, word0, word1); return;
                case 1: rspFrame!.CaptureFrame(address, word0, word1); return;
                case 2: rdpFrame!.CaptureFrame(address, word0, word1); return;
            }
        }

        public override string ToString()
        {
            switch (processorIndex)
            {
                case 0: return vr4300Frame!.ToString();
                case 1: return rspFrame!.ToString();
                case 2: return rdpFrame!.ToString();
            }
            return string.Empty;
        }


        public override string ChangesString(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return vr4300Frame!.ChangesString(((SessionFrame)previous).vr4300Frame!);
                case 1: return rspFrame!.ChangesString(((SessionFrame)previous).rspFrame!);
                case 2: return rdpFrame!.ChangesString(((SessionFrame)previous).rdpFrame!);
            }
            return string.Empty;
        }

        public override void CopyFrame(PX86.SessionFrame source)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.CopyFrame(((SessionFrame)source).vr4300Frame!); return;
                case 1: rspFrame!.CopyFrame(((SessionFrame)source).rspFrame!); return;
                case 2: rdpFrame!.CopyFrame(((SessionFrame)source).rdpFrame!); return;
            }
        }

        public override byte[] ToBytes()
        {
            switch (processorIndex)
            {
                case 0: return vr4300Frame!.ToBytes();
                case 1: return rspFrame!.ToBytes();
                case 2: return rdpFrame!.ToBytes();
            }
            return Array.Empty<byte>();
        }

        public override byte[] ChangedBytes(PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: return vr4300Frame!.ChangedBytes(((SessionFrame)previous).vr4300Frame!);
                case 1: return rspFrame!.ChangedBytes(((SessionFrame)previous).rspFrame!);
                case 2: return rdpFrame!.ChangedBytes(((SessionFrame)previous).rdpFrame!);
            }
            return Array.Empty<byte>();
        }

        public override byte[] PathBytes()
        {
            switch (processorIndex)
            {
                case 0: return vr4300Frame!.PathBytes();
                case 1: return rspFrame!.PathBytes();
                case 2: return rdpFrame!.PathBytes();
            }
            return Array.Empty<byte>();
        }

        public override void LoadFromString(string source)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.LoadFromString(source); return;
                case 1: rspFrame!.LoadFromString(source); return;
                case 2: rdpFrame!.LoadFromString(source); return;
            }
        }

        public override void ReadFull(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.ReadFull(reader); return;
                case 1: rspFrame!.ReadFull(reader); return;
                case 2: rdpFrame!.ReadFull(reader); return;
            }
        }

        public override void ReadPath(BinaryReader reader)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.ReadPath(reader); return;
                case 1: rspFrame!.ReadPath(reader); return;
                case 2: rdpFrame!.ReadPath(reader); return;
            }
        }

        public override void ReadChanges(BinaryReader reader, PX86.SessionFrame previous)
        {
            switch (processorIndex)
            {
                case 0: vr4300Frame!.ReadChanges(reader, ((SessionFrame)previous).vr4300Frame!); return;
                case 1: rspFrame!.ReadChanges(reader, ((SessionFrame)previous).rspFrame!); return;
                case 2: rdpFrame!.ReadChanges(reader, ((SessionFrame)previous).rdpFrame!); return;
            }
        }

    }
}
