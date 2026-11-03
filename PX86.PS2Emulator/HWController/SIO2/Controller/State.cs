using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal sealed partial class Controller
    {
        private static void StateWriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint StateReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void StateWriteUInt64(byte[] data, ref int offset, ulong value)
        {
            StateWriteUInt32(data, ref offset, (uint)value);
            StateWriteUInt32(data, ref offset, (uint)(value >> 32));
        }

        private static ulong StateReadUInt64(byte[] data, ref int offset)
        {
            ulong lo = StateReadUInt32(data, ref offset);
            ulong hi = StateReadUInt32(data, ref offset);
            return lo | (hi << 32);
        }

        public byte[] DumpState()
        {
            // Inserted/defaultInserted/portIndex are host/device configuration.
            // Everything below is Controller-owned protocol state or a Controller-
            // owned in-flight/cache latch and is restored without consulting KeyboardPad.
            byte[] data = new byte[76];
            int offset = 0;

            data[offset++] = (byte)(configMode ? 1 : 0);
            data[offset++] = (byte)(analogMode ? 1 : 0);
            data[offset++] = (byte)(pressureMode ? 1 : 0);
            StateWriteUInt32(data, ref offset, responseBytes);
            data[offset++] = (byte)(analogLocked ? 1 : 0);
            StateWriteUInt64(data, ref offset, lastAnalogToggleSequence);
            data[offset++] = currentCommand;
            StateWriteUInt32(data, ref offset, unchecked((uint)commandBytesReceived));
            data[offset++] = lastModeByte;

            data[offset++] = (byte)lastPolledButtons;
            data[offset++] = (byte)(lastPolledButtons >> 8);

            for (int i = 0; i < motorMap.Length; i++)
                data[offset++] = motorMap[i];

            StateWriteUInt32(data, ref offset, unchecked((uint)pendingPollFifoOffset));
            StateWriteUInt32(data, ref offset, LastPollAddress);
            data[offset++] = (byte)LastPollButtons;
            data[offset++] = (byte)(LastPollButtons >> 8);
            StateWriteUInt32(data, ref offset, reportedPollAddress);
            data[offset++] = (byte)reportedPollButtons;
            data[offset++] = (byte)(reportedPollButtons >> 8);

            data[offset++] = (byte)cachedPollSnapshot.ButtonBits;
            data[offset++] = (byte)(cachedPollSnapshot.ButtonBits >> 8);
            data[offset++] = cachedPollSnapshot.LeftX;
            data[offset++] = cachedPollSnapshot.LeftY;
            data[offset++] = cachedPollSnapshot.RightX;
            data[offset++] = cachedPollSnapshot.RightY;
            StateWriteUInt64(data, ref offset, cachedPollSnapshot.AnalogToggleSequence);
            pollPressures.CopyTo(data, offset);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            configMode = stateData[offset++] != 0;
            analogMode = stateData[offset++] != 0;
            pressureMode = stateData[offset++] != 0;
            responseBytes = StateReadUInt32(stateData, ref offset);
            analogLocked = stateData[offset++] != 0;
            lastAnalogToggleSequence = StateReadUInt64(stateData, ref offset);
            currentCommand = stateData[offset++];
            commandBytesReceived = unchecked((int)StateReadUInt32(stateData, ref offset));
            lastModeByte = stateData[offset++];

            lastPolledButtons = (ushort)(stateData[offset] | (stateData[offset + 1] << 8));
            offset += 2;

            for (int i = 0; i < motorMap.Length; i++)
                motorMap[i] = stateData[offset++];

            pendingPollFifoOffset = unchecked((int)StateReadUInt32(stateData, ref offset));
            LastPollAddress = StateReadUInt32(stateData, ref offset);
            LastPollButtons = (ushort)(stateData[offset] | (stateData[offset + 1] << 8));
            offset += 2;
            reportedPollAddress = StateReadUInt32(stateData, ref offset);
            reportedPollButtons = (ushort)(stateData[offset] | (stateData[offset + 1] << 8));
            offset += 2;

            ushort buttons = (ushort)(stateData[offset] | (stateData[offset + 1] << 8));
            offset += 2;
            byte leftX = stateData[offset++];
            byte leftY = stateData[offset++];
            byte rightX = stateData[offset++];
            byte rightY = stateData[offset++];
            ulong toggleSequence = StateReadUInt64(stateData, ref offset);
            cachedPollSnapshot = new PadSnapshot(buttons, leftX, leftY, rightX, rightY, toggleSequence);
            if (stateData.Length >= offset + pollPressures.Length)
                stateData.AsSpan(offset, pollPressures.Length).CopyTo(pollPressures);
            else
            {
                // Older states only retained digital button pressure.
                for (int i = 0; i < pollPressures.Length; i++)
                    pollPressures[i] = (buttons & (ushort)InputButtons[i]) == 0 ? (byte)255 : (byte)0;
            }
        }
    }
}
