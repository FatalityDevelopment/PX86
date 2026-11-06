using EEProcessor = PX86.PS2Emulator.EE.EE;
using VU0Processor = PX86.PS2Emulator.VU.VU0.VU0;
using VU1Processor = PX86.PS2Emulator.VU.VU1.VU1;
using IOPProcessor = PX86.PS2Emulator.IOP.IOP;

namespace PX86.PS2Emulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {
        private readonly EEProcessor? ee;
        private readonly IOPProcessor? iop;

        public SessionRecorder(EEProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.EE, "EE", frameLimit, sessionLimit, folder)
        {
            ee = processor;
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(VU0Processor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.VU0, "VU0", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(VU1Processor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.VU1, "VU1", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(IOPProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.IOP, "IOP", frameLimit, sessionLimit, folder)
        {
            iop = processor;
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }


        protected override unsafe bool InInterrupt()
        {
            if (ee != null) return (ee.CPr[12] & 2) != 0;
            if (iop != null) return (iop.CPr[12] & 2) != 0;
            return false;
        }

        protected override void CaptureFrame(int index)
        {
            ((SessionFrame)Frames[index]).CaptureFrame(address, word0, word1);
        }

        private uint? address;
        private uint? word0;
        private uint? word1;

        public void Start(bool loop, bool allowInterrupts, uint? address, uint? word0, uint? word1 = null)
        {
            this.address = address;
            this.word0 = word0;
            this.word1 = word1;
            base.Start(loop, allowInterrupts);
        }

        public void Tick(int saveType, uint? address, uint? word0, uint? word1 = null)
        {
            this.address = address;
            this.word0 = word0;
            this.word1 = word1;
            base.Tick(saveType);
        }
    }
}
