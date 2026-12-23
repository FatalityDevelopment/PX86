using System.Runtime.CompilerServices;

namespace PX86.NDSEmulator.ARM7
{
    // The execution trace. RunX's one test of BreakpointCount is what finds it, so a CPU that is
    // not traced runs exactly as before.
    public unsafe partial class ARM7
    {
        // In BreakpointCount while the CPU is traced: more than there can be breakpoints.
        private const int TraceBias = 1 << 24;
        private bool tracing;
        // The last instruction traced, and whether it only runs again now: a memory watch stopped it.
        private uint traced;
        private bool tracedAgain;

        internal void SetTracing(bool on)
        {
            lock (Debugger.Debugger.BreakPointLock)
            {
                if (tracing == on) return;
                traced = uint.MaxValue;
                tracedAgain = false;
                tracing = on;
                BreakpointCount += on ? TraceBias : -TraceBias;
            }
        }

        internal void RunsAgain() => tracedAgain = tracing && traced == Position;

        // Out of line: its code would only spread RunX's.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceInstruction(uint address)
        {
            bool again = tracedAgain && traced == address;
            tracedAgain = false;
            traced = address;
            if (!again) Program.instance?.Grpc.Executed(1, address);
        }
    }
}
