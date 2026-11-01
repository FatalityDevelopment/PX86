using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        public RSP(SP controller)
        {
            sp = controller;
            gpr = State->Gpr;
            vector = State->Vector;
            InitializeExecTable();
            JITx86_RSP.InitializeRSP(this);
            Reset();
        }
    }
}
