using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {
        private readonly Processor gekko;
        private uint? address;
        private uint? word0;
        private uint? word1;

        public SessionRecorder(Processor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.Gekko, "Gekko", frameLimit, sessionLimit, folder)
        {
            gekko = processor;
            for (int i = 0; i < Frames.Length; i++)
                Frames[i] = new SessionFrame(processor);
        }

        protected override unsafe bool InInterrupt() => gekko.runState->InException;

        protected override void CaptureFrame(int index)
        {
            ((SessionFrame)Frames[index]).CaptureFrame(address, word0, word1);
        }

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
