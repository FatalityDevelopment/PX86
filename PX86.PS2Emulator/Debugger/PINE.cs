using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.SIO2;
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
                case Commands.MsgSetBreakpoint:
                {
                    // [address:u32 LE][optional cpu:u8][optional flags:u8].
                    if (data.Length < 4 || data.Length > 6)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    int cpuIndex;
                    if (data.Length >= 5)
                    {
                        cpuIndex = data[4];
                    }
                    else
                    {
                        uint physicalAddress = address >= 0x80000000u && address < 0xC0000000u
                            ? address & 0x1FFFFFFFu : address;
                        cpuIndex = physicalAddress >= 0x1C000000u && physicalAddress - 0x1C000000u < RAM.SIZE_IOP
                            ? 1 : 0;
                    }
                    byte flags = data.Length == 6 ? data[5] : (byte)0x09; // Pause + PINE callback.
                    bool stored = Debugger.SetBreakPoint(cpuIndex, address, flags);
                    // Forwarded to the selected CPU's breakpoint setter.
                    PINECallback?.Invoke(command, stored ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgClearBreakpoint:
                {
                    // [address:u32 LE][optional cpu:u8].
                    if (data.Length != 4 && data.Length != 5)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    int cpuIndex;
                    if (data.Length == 5)
                    {
                        cpuIndex = data[4];
                    }
                    else
                    {
                        uint physicalAddress = address >= 0x80000000u && address < 0xC0000000u
                            ? address & 0x1FFFFFFFu : address;
                        cpuIndex = physicalAddress >= 0x1C000000u && physicalAddress - 0x1C000000u < RAM.SIZE_IOP
                            ? 1 : 0;
                    }
                    bool removed = Debugger.ClearBreakPoint(cpuIndex, address);
                    PINECallback?.Invoke(command, removed ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgClearAllBreakpoints:
                {
                    // Legacy: no arguments clears every list. PX86: [cpu:u8] selects one.
                    if (data.Length > 1)
                        break;

                    bool cleared;
                    if (data.Length == 1)
                    {
                        cleared = Debugger.ClearAllBreakPoints(data[0]);
                    }
                    else
                    {
                        cleared = Debugger.ClearAllBreakPoints(0);
                        cleared &= Debugger.ClearAllBreakPoints(1);
                    }

                    PINECallback?.Invoke(command, cleared ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgPause:
                case Commands.MsgResume:
                {
                    if (data.Length != 0 || GameConsole.ActiveConsole is not Program)
                        break;

                    // These existing mailboxes acknowledge acceptance, not completion.
                    bool queued = command == Commands.MsgPause
                        ? CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause)
                        : CrossThreadCMD.SendUI("resume");
                    PINECallback?.Invoke(command, queued ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgSaveStateFile:
                case Commands.MsgLoadStateFile:
                {
                    if (data.Length < 3 || GameConsole.ActiveConsole is not Program)
                        break;

                    // CodeDesigner sends [UTF-8 byte count:u16 LE][path bytes].
                    ushort length = BinaryPrimitives.ReadUInt16LittleEndian(data);
                    if (length == 0 || length > 512 || data.Length != length + 2)
                        break;

                    string path;
                    try
                    {
                        path = new UTF8Encoding(false, true).GetString(data, 2, length);
                    }
                    catch (DecoderFallbackException)
                    {
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
                        break;

                    bool queued = CrossThreadCMD.SendGame(
                        command == Commands.MsgSaveStateFile ? CrossThreadCMD.CMD.SaveState : CrossThreadCMD.CMD.LoadState,
                        path);
                    PINECallback?.Invoke(command, queued ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgVersion:
                {
                    if (data.Length != 0)
                        break;

                    string version = "PX86 " + typeof(GameConsole).Assembly.GetName().Version;
                    byte[] text = Encoding.UTF8.GetBytes(version);
                    byte[] response = new byte[4 + text.Length + 1];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)(text.Length + 1));
                    text.CopyTo(response, 4);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgRead8:
                case Commands.MsgRead16:
                case Commands.MsgRead32:
                case Commands.MsgRead64:
                {
                    if (data.Length != 4)
                        break;

                    byte length = (byte)(1 << (command - Commands.MsgRead8));
                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    byte[] response = Debugger.Read(address, length);
                    if (response.Length != length)
                        break;

                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgWrite8:
                case Commands.MsgWrite16:
                case Commands.MsgWrite32:
                case Commands.MsgWrite64:
                {
                    byte length = (byte)(1 << (command - Commands.MsgWrite8));
                    if (data.Length != 4 + length)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    if (!Debugger.Write(address, data.AsSpan(4).ToArray(), length))
                        break;

                    PINECallback?.Invoke(command, Commands.IPC_OK, []);
                    return;
                }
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
                    // CodeDesigner: 0 = normal limiting, 3 = unlimited.
                    if (data.Length != 1 || (data[0] != 0 && data[0] != 3) ||
                        GameConsole.ActiveConsole is not Program backend)
                        break;

                    backend.SetFpsLimit(data[0] == 0);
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
                case Commands.MsgPadGetState:
                {
                    if (data.Length != 1 || data[0] >= 8 || Sio2.instance == null)
                        break;

                    int port = data[0] / 4;
                    int slot = data[0] % 4;
                    if (!Sio2.instance.controllers[port, slot].Inserted)
                        break;

                    PadSnapshot state = KeyboardPad.GetSnapshot();
                    byte[] response = new byte[24];
                    // CodeDesigner's raw button mask uses the opposite byte order
                    // to the serial pad response. Both masks are active-low.
                    uint buttons = 0xFFFF0000u | (uint)(state.ButtonBits >> 8) |
                        ((uint)(state.ButtonBits & 0xFF) << 8);
                    BinaryPrimitives.WriteUInt32LittleEndian(response, buttons);
                    response[4] = state.LeftX;
                    response[5] = state.LeftY;
                    response[6] = state.RightX;
                    response[7] = state.RightY;

                    ReadOnlySpan<PadButton> pressureOrder =
                    [
                        PadButton.Up, PadButton.Right, PadButton.Down, PadButton.Left,
                        PadButton.Triangle, PadButton.Circle, PadButton.Cross, PadButton.Square,
                        PadButton.Select, PadButton.Start, PadButton.L1, PadButton.L2,
                        PadButton.R1, PadButton.R2, PadButton.L3, PadButton.R3
                    ];
                    for (int i = 0; i < pressureOrder.Length; i++)
                        response[8 + i] = (state.ButtonBits & (ushort)pressureOrder[i]) == 0
                            ? (byte)255 : (byte)0;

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
                    PINECallback?.Invoke(command, Commands.IPC_OK, [GameConsole.Audio.Muted ? (byte)1 : (byte)0, 0]);
                    return;
                }
                case Commands.MsgGetAudioState:
                {
                    if (data.Length != 0)
                        break;

                    PINECallback?.Invoke(command, Commands.IPC_OK, [GameConsole.Audio.Muted ? (byte)1 : (byte)0, 0]);
                    return;
                }
                case Commands.MsgStep:
                    // Stepping requires an execution-boundary hook.
                    break;
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                    // KeyboardPad.SetKey cannot express raw analog/pressure values,
                    // independent pad slots, or an atomic replacement of pad state.
                    // These need a controller-owned input setter, not key emulation.
                    break;
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgStatus:
                case Commands.MsgGetProgramCounter:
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

    }
}
