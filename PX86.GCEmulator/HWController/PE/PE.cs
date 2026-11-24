using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class PE
    {
        public static byte PendingInterrupts;
        public static byte BoundingBoxEnabled;
        public static bool EfbReadPending;
        public static bool EfbReadReady;
        public static uint EfbReadAddress;
        public static uint EfbReadValue;
        public static string LastError = string.Empty;
        // Texture revisions track BP state and TMEM writes independently.
        public static ulong RenderStateRevision = 1;
        public static ulong TextureStateRevision = 1;
        public static ulong TextureSourceRevision = 1;
        public static void Reset()
        {
            HWController.gx?.Reset();
            Array.Clear(RAM.HW_REGS, BASE, 0x40 / 4);
            Array.Clear(RAM.GX_BP_REGS);
            Array.Clear(RAM.GX_TEV_REGS);
            Array.Clear(RAM.GX_TMEM);
            Array.Clear(RAM.EFB_COLOR);
            Array.Clear(RAM.EFB_DEPTH);
            RAM.GX_BP_REGS[0xFE] = 0x00FFFFFF;
            RenderStateRevision++;
            TextureStateRevision++;
            TextureSourceRevision++;
            PendingInterrupts = 0;
            BoundingBoxEnabled = 0;
            EfbReadPending = false;
            EfbReadReady = false;
            LastError = string.Empty;
            PI.ClearInterrupt(PI.IRQ.PEToken);
            PI.ClearInterrupt(PI.IRQ.PEFinish);
        }

        public static void WriteControl(ushort value)
        {
            PendingInterrupts &= (byte)~((value >> 2) & 3);
            RAM.HW_REGS[CONTROL] = (RAM.HW_REGS[CONTROL] & 0xFFFF0000) | (uint)(value & 3);
            if ((PendingInterrupts & value & 1) != 0) PI.SetInterrupt(PI.IRQ.PEToken);
            else PI.ClearInterrupt(PI.IRQ.PEToken);
            if ((PendingInterrupts & value & 2) != 0) PI.SetInterrupt(PI.IRQ.PEFinish);
            else PI.ClearInterrupt(PI.IRQ.PEFinish);
        }
    }
}
