using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class EETimers
    {
        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        public byte[] DumpState()
        {
            Settle();
            byte[] data = new byte[90];
            int offset = 0;

            WriteUInt32(data, ref offset, activeMask);
            data[offset++] = (byte)(hBlanking ? 1 : 0);
            data[offset++] = (byte)(vBlanking ? 1 : 0);

            for (int i = 0; i < timers.Length; i++)
                timers[i].WriteState(data, ref offset);
            WriteUInt32(data, ref offset, *LastEECount);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            activeMask = ReadUInt32(stateData, ref offset);
            deferredCycles = 0;
            deferLimit = 0;
            hBlanking = stateData[offset++] != 0;
            vBlanking = stateData[offset++] != 0;

            for (int i = 0; i < timers.Length; i++)
                timers[i].ReadState(stateData, ref offset);

            *LastEECount = ReadUInt32(stateData, ref offset);
        }
    }

    public unsafe partial class IOPTimers
    {
        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        public byte[] DumpState()
        {
            Settle();
            byte[] data = new byte[22 + (timers.Length * 19)];
            int offset = 0;

            WriteUInt32(data, ref offset, cycleActiveMask);
            data[offset++] = (byte)(hBlanking ? 1 : 0);
            data[offset++] = (byte)(vBlanking ? 1 : 0);
            WriteUInt32(data, ref offset, iopTimerCycleRemainder);

            for (int i = 0; i < timers.Length; i++)
            {
                ref TimerState timer = ref timers[i];

                WriteUInt32(data, ref offset, ReadRaw(timer.CountOff));
                WriteUInt32(data, ref offset, ReadRaw(timer.ModeOff));
                WriteUInt32(data, ref offset, ReadRaw(timer.TargetOff));
                WriteUInt32(data, ref offset, timer.DividerCounter);

                // Bit 7 marks the latched IRQ mode; saves without it held the old
                // one-shot/toggle state in these two bytes.
                data[offset++] = (byte)(0x80 | (timer.LatchedRepeat ? 1 : 0) | (timer.LatchedToggle ? 2 : 0));
                data[offset++] = 0;
                data[offset++] = (byte)(timer.Stopped ? 1 : 0);
            }

            WriteUInt32(data, ref offset, *LastIOPCount);
            WriteUInt32(data, ref offset, (uint)iopCycleClock);
            WriteUInt32(data, ref offset, (uint)(iopCycleClock >> 32));

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            cycleActiveMask = ReadUInt32(stateData, ref offset);
            hBlanking = stateData[offset++] != 0;
            vBlanking = stateData[offset++] != 0;
            iopTimerCycleRemainder = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < timers.Length; i++)
            {
                ref TimerState timer = ref timers[i];

                WriteRaw(timer.CountOff, ReadUInt32(stateData, ref offset));
                WriteRaw(timer.ModeOff, ReadUInt32(stateData, ref offset));
                WriteRaw(timer.TargetOff, ReadUInt32(stateData, ref offset));
                timer.DividerCounter = ReadUInt32(stateData, ref offset);

                byte latched = stateData[offset++];
                offset++;
                if ((latched & 0x80) == 0)
                {
                    // Older save: latch from the saved MODE bits.
                    uint mode = ReadRaw(timer.ModeOff);
                    latched = (byte)(((mode & MODE_IRQ_REPEAT) != 0 ? 1 : 0) | ((mode & MODE_IRQ_TOGGLE) != 0 ? 2 : 0));
                }
                timer.LatchedRepeat = (latched & 1) != 0;
                timer.LatchedToggle = (latched & 2) != 0;
                timer.Stopped = stateData[offset++] != 0;
            }

            *LastIOPCount = ReadUInt32(stateData, ref offset);
            deferredCycles = 0;
            deferLimit = 0;
            ulong lo = ReadUInt32(stateData, ref offset);
            iopCycleClock = lo | ((ulong)ReadUInt32(stateData, ref offset) << 32);
        }
    }
}
