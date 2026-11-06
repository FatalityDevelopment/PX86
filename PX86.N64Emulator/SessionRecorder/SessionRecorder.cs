using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    public sealed class SessionRecorder : PX86.SessionRecorder
    {
        private readonly CPU? cpu;
        private uint? address;
        private uint? word0;
        private uint? word1;

        public SessionRecorder(CPU processor, int frameLimit, int sessionLimit, string folder) : base(ProcessorID.VR4300, "VR4300", frameLimit, sessionLimit, folder)
        {
            cpu = processor;
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(RSP processor, int frameLimit, int sessionLimit, string folder) : base(ProcessorID.RSP, "RSP", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        public SessionRecorder(DPC processor, int frameLimit, int sessionLimit, string folder) : base(ProcessorID.RDP, "RDP", frameLimit, sessionLimit, folder)
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i] = new SessionFrame(processor);
        }

        protected override unsafe bool InInterrupt() => cpu != null && cpu.CPr != null && (cpu.CPr[CPU.Status] & 0x2UL) != 0;

        protected override void CaptureFrame(int index)
        {
            ((SessionFrame)Frames[index]).CaptureFrame(address, word0, word1);
        }

        public void Start(bool loop, bool allowInterrupts, uint? address, uint? word0, uint? word1)
        {
            this.address = address;
            this.word0 = word0;
            this.word1 = word1;
            base.Start(loop, allowInterrupts);
        }

        public void Tick(int saveType, uint? address, uint? word0, uint? word1)
        {
            this.address = address;
            this.word0 = word0;
            this.word1 = word1;
            base.Tick(saveType);
        }
    }
}
