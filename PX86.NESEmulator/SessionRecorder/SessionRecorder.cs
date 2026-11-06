using CPUProcessor = PX86.NESEmulator.CPU.CPU;

namespace PX86.NESEmulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {

        public SessionRecorder(CPUProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.NES, "NES", frameLimit, sessionLimit, folder)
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
