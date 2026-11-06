using SCPUProcessor = PX86.SNESEmulator.SCPU.SCPU;
using SMPProcessor = PX86.SNESEmulator.SMP.SMP;
using GSUProcessor = PX86.SNESEmulator.GSU.GSUProcessor;

namespace PX86.SNESEmulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {

        public SessionRecorder(SCPUProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.SCPU, "SCPU", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(SMPProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.SMP, "SMP", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(GSUProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.GSU, "GSU", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }


        protected override bool InInterrupt() => false;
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
