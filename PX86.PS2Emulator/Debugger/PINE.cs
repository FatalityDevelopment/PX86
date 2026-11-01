using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using PX86.PINE;

namespace PX86.PS2Emulator.Debugger
{
    // Translates shared PINE operations into this console's Debugger calls.
    public sealed class PINE : IPINE
    {
        public Action<byte, byte, byte[]>? PINECallback { get; set; }

        public void ExecCall(byte command, byte[] data)
        {
            switch (command)
            {
                case Commands.MsgRead8:
                    ReadMemory(command, data, 1);
                    return;
                case Commands.MsgRead16:
                    ReadMemory(command, data, 2);
                    return;
                case Commands.MsgRead32:
                    ReadMemory(command, data, 4);
                    return;
                case Commands.MsgRead64:
                    ReadMemory(command, data, 8);
                    return;
                case Commands.MsgWrite8:
                    WriteMemory(command, data, 1);
                    return;
                case Commands.MsgWrite16:
                    WriteMemory(command, data, 2);
                    return;
                case Commands.MsgWrite32:
                    WriteMemory(command, data, 4);
                    return;
                case Commands.MsgWrite64:
                    WriteMemory(command, data, 8);
                    return;
                case Commands.MsgTitle:
                {
                    if (data.Length != 0)
                        break;

                    string title = CrossThreadCMD.UI_GAME_TITLE;
                    byte[] titleBytes = Encoding.UTF8.GetBytes(title);
                    byte[] response = new byte[4 + titleBytes.Length + 1];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)(titleBytes.Length + 1));
                    titleBytes.CopyTo(response, 4);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetFPS:
                {
                    if (data.Length != 0 || PS2Vulkan.instance == null)
                        break;

                    byte[] response = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(response,
                        BitConverter.SingleToUInt32Bits((float)PS2Vulkan.instance.CurrentGeneratedFps));
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgSetLimiterMode:
                {
                    // CodeDesigner: 0 = limiter on, 3 = limiter off.
                    // PX86 only supports the FPS limiter toggle.
                    if (data.Length != 1 || (data[0] != 0 && data[0] != 3))
                        break;

                    GameConsole.ActiveConsole.SetFpsLimit(data[0] == 0);
                    PINECallback?.Invoke(command, Commands.IPC_OK, []);
                    return;
                }
                case Commands.MsgDisassemble:
                {
                    if (data.Length != 7 || data[0] > 1)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
                    ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
                    if (count == 0 || count > 1000 || (address & 3u) != 0)
                        break;

                    byte[] response = new byte[2 + count * 260];
                    int position = 2;
                    int returned = 0;
                    for (int i = 0; i < count; i++)
                    {
                        uint virtualAddress = address + (uint)(i * 4);
                        if (virtualAddress < address)
                            break;

                        uint readAddress = virtualAddress;
                        if (data[0] == 1)
                        {
                            uint physicalAddress = virtualAddress & 0x1FFFFFFFu;
                            if (physicalAddress < RAM.SIZE_IOP)
                                readAddress = 0x1C000000u + physicalAddress;
                            else
                                readAddress = physicalAddress;
                        }

                        byte[] instruction = Debugger.Read(readAddress, 4);
                        if (instruction.Length != 4)
                            break;

                        uint word = BinaryPrimitives.ReadUInt32LittleEndian(instruction);
                        string assembly = data[0] == 0 ? R5900.Disassemble(word) : R3000A.Disassemble(word);
                        byte[] text = Encoding.UTF8.GetBytes(assembly);
                        if (text.Length > 255)
                            break;

                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(position), virtualAddress);
                        position += 4;
                        response[position++] = (byte)text.Length;
                        text.CopyTo(response, position);
                        position += text.Length;
                        returned++;
                    }

                    if (returned == 0)
                        break;
                    BinaryPrimitives.WriteUInt16LittleEndian(response, (ushort)returned);
                    Array.Resize(ref response, position);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgPadGetType:
                {
                    if (data.Length != 1 || data[0] >= 8 || Sio2.instance == null)
                        break;

                    int port = data[0] / 4;
                    int slot = data[0] % 4;
                    byte controllerType = Sio2.instance.controllers[port, slot].Inserted ? (byte)1 : (byte)0;
                    PINECallback?.Invoke(command, Commands.IPC_OK, [controllerType]);
                    return;
                }
                case Commands.MsgSetAudioMuted:
                {
                    if (data.Length != 1 || data[0] > 1)
                        break;

                    GameConsole.Audio.Muted = data[0] != 0;
                    PINECallback?.Invoke(command, Commands.IPC_OK,
                        [GameConsole.Audio.Muted ? (byte)1 : (byte)0, 0]);
                    return;
                }
                case Commands.MsgGetAudioState:
                {
                    if (data.Length != 0)
                        break;

                    PINECallback?.Invoke(command, Commands.IPC_OK,
                        [GameConsole.Audio.Muted ? (byte)1 : (byte)0, 0]);
                    return;
                }
                case Commands.MsgPause:
                case Commands.MsgResume:
                case Commands.MsgStep:
                    // Execution control must complete at the emulation-thread boundary.
                    break;
                case Commands.MsgPadGetState:
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                    // Controller injection must use the controller's persistent input state.
                    break;
                case Commands.MsgVersion:
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgStatus:
                case Commands.MsgGetProgramCounter:
                case Commands.MsgSetBreakpoint:
                case Commands.MsgClearBreakpoint:
                case Commands.MsgClearAllBreakpoints:
                case Commands.MsgGetRegisters:
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgGetStack:
                case Commands.MsgStepInto:
                case Commands.MsgStepOver:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgSaveStateFile:
                case Commands.MsgLoadStateFile:
                case Commands.MsgReset:
                case Commands.MsgFrameAdvance:
                case Commands.MsgListBreakpoints:
                case Commands.MsgListFunctions:
                case Commands.MsgGetSymbolByName:
                case Commands.MsgListGlobals:
                case Commands.MsgGetLocals:
                case Commands.MsgAddWatch:
                case Commands.MsgRemoveWatch:
                case Commands.MsgListWatches:
                case Commands.MsgClearAllWatches:
                case Commands.MsgSaveScreenshot:
                case Commands.MsgNetGetStatus:
                case Commands.MsgNetCapture:
                case Commands.MsgNetRecvCapture:
                case Commands.MsgNetInject:
                case Commands.MsgNetInjectTx:
                case Commands.MsgNetDisassemble:
                case Commands.MsgNetSetFilter:
                case Commands.MsgNetGetStats:
                case Commands.MsgGSStreamGetPort:
                case Commands.MsgGSStreamGetStatus:
                case Commands.MsgGSStreamPing:
                    // Not implemented; retain the opcode for future debugger dispatch.
                    break;
                default:
                    break;
            }

            PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
        }

        private void ReadMemory(byte command, byte[] data, byte length)
        {
            if (data.Length != 4)
            {
                PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
                return;
            }

            uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
            byte[] result = Debugger.Read(address, length);
            bool success = result.Length == length;
            PINECallback?.Invoke(command, success ? Commands.IPC_OK : Commands.IPC_FAIL, success ? result : []);
        }

        private void WriteMemory(byte command, byte[] data, byte length)
        {
            if (data.Length != 4 + length)
            {
                PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
                return;
            }

            uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
            bool success = Debugger.Write(address, data.AsSpan(4).ToArray(), length);
            PINECallback?.Invoke(command, success ? Commands.IPC_OK : Commands.IPC_FAIL, []);
        }
    }
}
