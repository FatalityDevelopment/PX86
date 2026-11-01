using PX86;
using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        private static readonly int LogicalStateBytes = IPUState.LogicalBytes;

        public int StateSize => LogicalStateBytes + 5;

        // One state image for both backends. There is no managed-state format and no
        // x86-state format: both execute against `state`, and this copies its logical
        // prefix verbatim. Host pointers / emitted-code addresses live after VlcMbAddr
        // and are deliberately excluded.
        public byte[] DumpState()
        {
            byte[] data = new byte[StateSize];
            fixed (byte* dst = data)
                Buffer.MemoryCopy(state, dst, data.Length, LogicalStateBytes);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(LogicalStateBytes), state->EventFlags);
            data[LogicalStateBytes + 4] = state->FromIpuReady;
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            if (stateData == null || stateData.Length != StateSize)
                throw new ArgumentException("Invalid IPU state image.", nameof(stateData));

            fixed (byte* src = stateData)
                Buffer.MemoryCopy(src, state, LogicalStateBytes, LogicalStateBytes);

            // Host call-stack state is not part of the snapshot and must not leak
            // backward from execution that happened after the save was taken.  Keep the
            // generated-code/table pointers intact, but clear transient host-only latches.
            inResume = false;
            resumeRequested = false;
            state->EventFlags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(stateData.AsSpan(LogicalStateBytes));
            state->FromIpuReady = stateData[LogicalStateBytes + 4];

            // VqNearest is an x86 host cache derived from the restored architectural
            // SETVQ state and is intentionally outside the serialized prefix.  Rebuild
            // it after rollback so execution after a load cannot retain a future CLUT.
            if (x86Ready)
                IPUx86RebuildVqLookupHost(state);

            // Do not call Commit() here.  The canonical IPU image above is already fully
            // restored, and Commit() writes RAM.HW_REGS (owned by the HW/RAM state) which
            // violates module-local LoadState ownership and can overwrite that module's
            // independently restored snapshot.
        }
    }
}
