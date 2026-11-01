using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal sealed partial class Controller
    {
        private byte SendCommandByte(byte value)
        {
            if (commandBytesReceived == 1)
            {
                // Capture input before returning the ID so mode and payload agree.
                cachedPollSnapshot = KeyboardPad.GetSnapshot();
                ulong toggles = unchecked(cachedPollSnapshot.AnalogToggleSequence - lastAnalogToggleSequence);
                lastAnalogToggleSequence = cachedPollSnapshot.AnalogToggleSequence;
                if (!configMode && !analogLocked && (toggles & 1) != 0)
                {
                    analogMode = !analogMode;
                    pressureMode = false;
                }
                currentCommand = value;
                commandBytesReceived++;
                return GetPadId();
            }

            if (commandBytesReceived == 2)
            {
                commandBytesReceived++;
                return 0x5A;
            }

            byte response = currentCommand switch
            {
                0x40 => SetButtonInfo(value),
                0x41 => QueryButtonMask(value),
                0x42 => Poll(value),
                0x43 => EnterConfig(value),
                0x44 => SetMode(value),
                0x45 => QueryModel(),
                0x46 => QueryAct(value),
                0x47 => QueryComb(value),
                0x4C => QueryMode(value),
                0x4D => SetMotorMap(value),
                0x4F => SetPressureMode(value),
                _ => 0x00
            };

            commandBytesReceived++;
            return response;
        }

        private byte GetPadId()
        {
            // While the pad is in config/escape mode (entered with command 0x43 0x01),
            // a DualShock/DualShock2 reports the config-mode ID 0xF3 for *every*
            // command until config mode is exited. padman's auto-config state machine
            // keys on seeing 0xF3 to confirm config mode is active; without it, padman
            // concludes config-entry failed and loops QUERY_MODEL forever, so the pad
            // never reaches PAD_STATE_STABLE and scePadGetState() never returns 6.
            if (configMode)
                return 0xF3;

            if (!analogMode)
                return 0x41;
            return pressureMode ? (byte)0x79 : (byte)0x73;
        }

        private byte Poll(byte value)
        {
            int index = commandBytesReceived - 3;
            PadSnapshot p = cachedPollSnapshot;
            ushort buttons = p.ButtonBits;

            // Diagnostic: log only when the polled button state changes, so we can
            // confirm the game is actually polling the pad and seeing presses
            // (buttons are active-low: 0xFFFF = nothing held).
            if (index == 0 && buttons != lastPolledButtons)
            {
                lastPolledButtons = buttons;
                //ConsoleOutput.PrintLine(ConsoleColor.Green, $"[PAD] port{portIndex} poll buttons=0x{buttons:X4} analog={analogMode}");
            }

            if (index < 6)
            {
                return index switch
                {
                    0 => (byte)(buttons & 0xFF),
                    1 => (byte)(buttons >> 8),
                    2 => analogMode ? p.RightX : (byte)0x00,
                    3 => analogMode ? p.RightY : (byte)0x00,
                    4 => analogMode ? p.LeftX : (byte)0x00,
                    _ => analogMode ? p.LeftY : (byte)0x00
                };
            }

            // DualShock2 pressure bytes (ID 0x79 only), wire order Right, Left, Up, Down,
            // Triangle, Circle, Cross, Square, L1, R1, L2, R2. The keyboard has no analog
            // pressure: full 0xFF while the (active-low) button bit is held, 0 otherwise.
            if (!pressureMode)
                return 0x00;

            int mask = index switch
            {
                6 => (int)PadButton.Right,
                7 => (int)PadButton.Left,
                8 => (int)PadButton.Up,
                9 => (int)PadButton.Down,
                10 => (int)PadButton.Triangle,
                11 => (int)PadButton.Circle,
                12 => (int)PadButton.Cross,
                13 => (int)PadButton.Square,
                14 => (int)PadButton.L1,
                15 => (int)PadButton.R1,
                16 => (int)PadButton.L2,
                17 => (int)PadButton.R2,
                _ => 0
            };

            return mask != 0 && (buttons & mask) == 0 ? (byte)0xFF : (byte)0x00;
        }

        private byte EnterConfig(byte value)
        {
            int index = commandBytesReceived - 3;

            if (index == 0)
                configMode = value != 0;

            return 0x00;
        }

        private byte SetMode(byte value)
        {
            int index = commandBytesReceived - 3;

            if (index == 0)
                lastModeByte = value;
            else if (index == 1)
            {
                if (configMode || !analogLocked)
                {
                    analogMode = lastModeByte == 0x01;
                    pressureMode = false;
                }

                analogLocked = value == 0x03;
            }

            return 0x00;
        }

        private byte QueryModel()
        {
            int index = commandBytesReceived - 3;

            return index switch
            {
                0 => 0x03,
                1 => 0x02,
                2 => analogMode ? (byte)0x01 : (byte)0x00,
                3 => 0x02,
                4 => 0x01,
                _ => 0x00
            };
        }

        private byte QueryAct(byte value)
        {
            int index = commandBytesReceived - 3;
            byte offset = index == 0 ? value : lastModeByte;

            if (index == 0)
                lastModeByte = value;

            // Byte-exact DualShock2 0x46 capability response (data bytes after ID+0x5A):
            //   param 0 -> 00 00 01 02 00 0A ; param 1 -> 00 00 01 01 01 14
            if (offset == 0)
            {
                return index switch
                {
                    0 => 0x00,
                    1 => 0x00,
                    2 => 0x01,
                    3 => 0x02,
                    4 => 0x00,
                    5 => 0x0A,
                    _ => 0x00
                };
            }

            return index switch
            {
                0 => 0x00,
                1 => 0x00,
                2 => 0x01,
                3 => 0x01,
                4 => 0x01,
                5 => 0x14,
                _ => 0x00
            };
        }

        private byte QueryComb(byte value)
        {
            int index = commandBytesReceived - 3;

            // Byte-exact DualShock2 0x47 response: 00 00 02 00 01 00
            return index switch
            {
                0 => 0x00,
                1 => 0x00,
                2 => 0x02,
                3 => 0x00,
                4 => 0x01,
                _ => 0x00
            };
        }

        // 0x41: report which buttons can return analog/pressure values. A DualShock2 in analog
        // mode returns the pressure-capable button bitmask (FF FF 03 ...); digital returns 0.
        // padman queries this before configuring per-button pressure with 0x40.
        private byte QueryButtonMask(byte value)
        {
            int index = commandBytesReceived - 3;
            if (!analogMode)
                return 0x00;
            return index switch
            {
                0 => 0xFF,
                1 => 0xFF,
                2 => 0x03,
                5 => 0x5A,
                _ => 0x00
            };
        }

        // 0x40: per-button pressure/response setup. padman sends one per button and expects an
        // acknowledging response ending in 0x5A; returning 0 made it retry and never finish
        // config (so it never exited config mode and the pad stayed stuck reporting 0xF3).
        private byte SetButtonInfo(byte value)
        {
            int index = commandBytesReceived - 3;
            return index switch
            {
                2 => 0x02,
                5 => 0x5A,
                _ => 0x00
            };
        }

        private byte QueryMode(byte value)
        {
            int index = commandBytesReceived - 3;
            byte offset = index == 0 ? value : lastModeByte;

            if (index == 0)
                lastModeByte = value;

            // Byte-exact DualShock2 0x4C response: param 0 -> 00 00 00 04 00 00 ;
            //                                       param 1 -> 00 00 00 07 00 00
            if (offset == 0)
            {
                return index switch
                {
                    0 => 0x00,
                    1 => 0x00,
                    2 => 0x00,
                    3 => 0x04,
                    _ => 0x00
                };
            }

            return index switch
            {
                0 => 0x00,
                1 => 0x00,
                2 => 0x00,
                3 => 0x07,
                _ => 0x00
            };
        }

        private byte SetMotorMap(byte value)
        {
            int index = commandBytesReceived - 3;

            if (index >= 0 && index < motorMap.Length)
            {
                byte old = motorMap[index];
                motorMap[index] = value;
                return old;
            }

            return 0x00;
        }

        // 0x4F: select which poll response bytes the pad returns, as a 24-bit little-endian
        // mask over the 18 data bytes. 0x03FFFF (all 18) puts a DualShock2 into pressure mode
        // (ID 0x79), 0x00003F (buttons + sticks) is plain analog (0x73), anything else digital.
        private byte SetPressureMode(byte value)
        {
            int index = commandBytesReceived - 3;
            switch (index)
            {
                case 0:
                    responseBytes = value;
                    break;
                case 1:
                    responseBytes |= (uint)value << 8;
                    break;
                case 2:
                    responseBytes |= (uint)value << 16;
                    if (responseBytes == 0x03FFFF)
                    {
                        analogMode = true;
                        pressureMode = true;
                    }
                    else if (responseBytes == 0x00003F)
                    {
                        analogMode = true;
                        pressureMode = false;
                    }
                    else
                    {
                        analogMode = false;
                        pressureMode = false;
                    }
                    break;
            }
            return index == 5 ? (byte)0x5A : (byte)0x00;
        }

    }
}
