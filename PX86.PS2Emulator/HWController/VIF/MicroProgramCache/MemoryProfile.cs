using PX86;
using System;
using System.Text;

namespace PX86.PS2Emulator.HWController;

internal sealed partial class Vif
{
    internal static void AppendSmartVuMemoryProfile(StringBuilder sb)
    {
        sb.AppendLine("===== SmartVU retained program images");
        if (vu0MicroPrograms == null)
            sb.AppendLine("SmartVU0: catalog not created");
        else
            vu0MicroPrograms.AppendSmartVuMemoryProfile(sb);
        if (vu1MicroPrograms == null)
            sb.AppendLine("SmartVU1: catalog not created");
        else
            vu1MicroPrograms.AppendSmartVuMemoryProfile(sb);
    }
}

internal sealed unsafe partial class VifMicroProgramCache
{
    internal void AppendSmartVuMemoryProfile(StringBuilder sb)
    {
        long requestedBytes = 0, entryBytes = 0, snapshotBytes = 0;
        SmartVuState[] states = smartVuStates.ToArray();
        int retained = states.Length;
        for (int i = 0; i < retained; i++)
        {
            SmartVuState state = states[i];
            int pairs = state.Snapshot.Length / 2;
            if (state.Table != 0)
                entryBytes += (long)pairs * (vifId == 1
                    ? sizeof(PX86.PS2Emulator.VU.VU1.VU1.SmartVU_CacheEntry) : sizeof(nint));
            if (state.RequestedTable != 0)
                requestedBytes += (long)pairs * PX86.PS2Emulator.VU.VU1.VU1_JITx86.SmartRequestedSlotCount * sizeof(nint);
            snapshotBytes += (long)state.Snapshot.Length * sizeof(uint);
        }
        sb.AppendLine($"SmartVU{vifId}: {retained:N0} retained images; requested-budget tables={requestedBytes / 1048576.0:N2} MiB ({requestedBytes:N0} bytes); cache-entry tables={entryBytes / 1048576.0:N2} MiB; micro snapshots={snapshotBytes / 1048576.0:N2} MiB");
        sb.AppendLine($"SmartVU{vifId}: other catalog / transition / compiled-code allocations not included in the preceding table bytes");
    }
}
