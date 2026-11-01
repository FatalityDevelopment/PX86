using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Gif
    {
        //=================================================================================================================================================
        // Native GIF entry points, built once by GIFx86Builder when the GIF is
        // constructed. These are real x86 with the GIF's runtime-state address baked
        // in, so a caller -- today VU1's chain, later the EE/VU0 chains -- reaches
        // them with a direct CALL and no managed frame anywhere in between.
        //
        // Unlike the EE/IOP/VU recompilers nothing here is recompiled from guest
        // code: the functions are fixed, so they are built at init and never rebuilt.
        //=================================================================================================================================================

        // PATH1 admission. Returns 1 when an XGKICK may hand a qword to the GIF and 0
        // when it must wait, matching CanAcceptPath1Xgkick exactly.
        public delegate* unmanaged[SuppressGCTransition]<int> CanAcceptPath1X86;

        // PATH1 bulk enqueue: (sourceBase, wordOffset, qwordCount, qwordFlags).
        // Copies straight into the PATH1 ring, stamping the publication sequence and
        // the flag byte per qword and advancing the cursors, exactly as
        // QwordRing.EnqueueBulkFromWords does.
        public delegate* unmanaged[SuppressGCTransition]<ulong, int, int, int, void> EnqueuePath1X86;

        // The PATH1 publish (GIFx86Path1): NativeXgkickPublish's signature, so VU1's
        // routine table holds it in that slot. Null where the entries are not built.
        public void* PublishPath1X86;

        //=================================================================================================================================================
    }
}
