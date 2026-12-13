using Processor = PX86.XBOXEmulator.DSP.DSP;
namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class APU
    {
        public readonly Processor gp, ep;
        private readonly uint[,] dspControl = new uint[2,6];
        private uint epFrame;
        private bool epFramePending;
        private void ResetDSP()
        {
            Array.Clear(dspControl); epFrame=0; epFramePending=false;
            gp.Reset(); ep.Reset();
        }
        // Start EP only after the associated GP frame has finished. Both
        // processors retain their normal scheduler clock budgets.
        internal void StartPendingEP()
        {
            if (!epFramePending || (gp.Running && gp.runState.FrameActive)) return;
            epFramePending = false;
            ep.StartFrame();
        }
        private static int ControlIndex(Processor dsp, uint address) => address switch
        {
            0xFF00 => 0, 0xFF04 => 1, 0xFF10 => 2, 0xFF14 => 3, 0xFFFC => 4,
            // EP host register observed during guest initialization. Retain
            // readback; no additional hardware effect has been established.
            0xFF5C when !dsp.Global => 5,
            _ => -1
        };
        private int ReadDSP(Processor dsp,uint address,out uint value)
        {
            int index=ControlIndex(dsp, address);
            if(index<0)return dsp.ReadMemory(address,out value);
            value=dspControl[dsp.Global?0:1,index];return 0;
        }
        private int WriteDSP(Processor dsp,uint address,uint value)
        {
            int index=ControlIndex(dsp, address);
            if(index<0)return dsp.WriteMemory(address,value);
            int unit=dsp.Global?0:1;
            if(index==4)
            {
                bool held = (value & 3) != 3;
                // Both reset signals must be released before the bootstrap ROM
                // copies the scratch program into P RAM. Do not start a core
                // with stale or uninitialized instructions.
                if (!held && (dspControl[unit, index] & 3) != 3)
                {
                    int result = BootstrapDSP(dsp);
                    if (result < 0) return result;
                }
                dsp.SetReset(held);
                if(!dsp.Global && (dspControl[unit,index]&3)!=(value&3))
                { epFrame=0; epFramePending=false; }
                if((value&8)!=0)
                {
                    dsp.AbortFrame();
                    if (!dsp.Global) epFramePending=false;
                }
                value&=15;
            }
            dspControl[unit,index]=value;return 0;
        }
    }
}
