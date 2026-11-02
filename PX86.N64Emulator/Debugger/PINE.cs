using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PINE;

namespace PX86.N64Emulator.Debugger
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
                        cpuIndex = physicalAddress >= 0x04001000u && physicalAddress < 0x04002000u
                            ? 1 : 0;
                    }
                    byte flags = data.Length == 6 ? data[5] : (byte)0x09; // Pause + PINE callback.
                    bool stored = Debugger.SetBreakPoint(cpuIndex, address, flags);
                    // Acceptance into the list only; CPU breakpoint handling is not wired.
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
                        cpuIndex = physicalAddress >= 0x04001000u && physicalAddress < 0x04002000u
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
                    // PINE numeric values are little-endian; N64 memory is big-endian.
                    Array.Reverse(response);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgDisassemble:
                {
                    // CPU 0 = VR4300, CPU 1 = RSP (IMEM-local addresses).
                    if (data.Length != 7 || data[0] > 1)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
                    ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
                    if (count == 0 || count > 1000 || (address & 3) != 0)
                        break;

                    byte[] response = new byte[2 + count * 260];
                    int position = 2;
                    ushort returned = 0;
                    for (uint i = 0; i < count; i++)
                    {
                        ulong next = (ulong)address + i * 4;
                        if (next > uint.MaxValue || (data[0] == 1 && next >= 0x1000))
                            break;

                        uint readAddress = data[0] == 0 ? (uint)next : 0x04001000u + (uint)next;
                        byte[] instruction = Debugger.Read(readAddress, 4);
                        if (instruction.Length != 4)
                            break;

                        uint word = BinaryPrimitives.ReadUInt32BigEndian(instruction);
                        string assembly = data[0] == 0 ? VR4300.Disassemble(word) : global::PX86.RSP.Disassemble(word);
                        byte[] text = Encoding.UTF8.GetBytes(assembly);
                        if (text.Length > 255)
                            break;

                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(position), (uint)next);
                        position += 4;
                        response[position++] = (byte)text.Length;
                        text.CopyTo(response, position);
                        position += text.Length;
                        returned++;
                    }
                    if (returned == 0)
                        break;

                    BinaryPrimitives.WriteUInt16LittleEndian(response, returned);
                    Array.Resize(ref response, position);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgWrite8:
                case Commands.MsgWrite16:
                case Commands.MsgWrite32:
                case Commands.MsgWrite64:
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                case Commands.MsgTitle:
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgStatus:
                case Commands.MsgGetProgramCounter:
                case Commands.MsgStep:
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
                case Commands.MsgGetFPS:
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
                case Commands.MsgPadGetState:
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                case Commands.MsgPadGetType:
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
                    // Requires console state/owner-thread hooks; see Debugger.cs TODOs.
                    break;
                default:
                    break;
            }

            PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
        }
    }
}
