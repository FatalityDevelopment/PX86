using CPUProcessor = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {
        private readonly CPUProcessor? cpu;

        public SessionRecorder(CPUProcessor processor, int frameLimit, int sessionLimit, string folder)
            : base(ProcessorID.GBA, "GBA", frameLimit, sessionLimit, folder)
        {
            cpu = processor;
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }


        protected override unsafe bool InInterrupt() => (cpu != null && cpu.CPSR != null && ((*cpu.CPSR & 0x1f) == 0x12));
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
