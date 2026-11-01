using PX86;
namespace PX86.PS2Emulator.HWController
{
    internal unsafe sealed partial class Vif
    {
        //=================================================================================================================================================
        // Native VIF entry points, built once by VIFx86Builder when the VUs are linked.
        // Real x86 with the VIF and VU state addresses baked in, so the EE's chain
        // reaches them with a direct CALL and no managed frame in between.
        //
        // Nothing here is recompiled from guest code: the functions are fixed, so they
        // are built at link time and never rebuilt.
        //=================================================================================================================================================

        // Does either VIF unit need its parser resumed? Returns 0 when both are idle,
        // which is the overwhelmingly common case and the whole point: the chain can
        // then skip the managed CheckQueue entirely.
        //
        // This answers exactly the question VifUnit.CheckQueue's own early-out asks, and
        // reads the same single copy of the state, so the two cannot disagree.
        public delegate* unmanaged[SuppressGCTransition]<int> CheckQueueNeededX86;

        //=================================================================================================================================================
    }
}
