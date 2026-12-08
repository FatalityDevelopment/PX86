using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PINE;

namespace PX86.PS1Emulator.Debugger
{
    // Translates shared PINE operations into this console's Debugger calls.
    public sealed unsafe class PINE : IPINE
    {
        public Action<byte, byte, byte[]>? PINECallback { get; set; }

        public void ExecCall(byte command, byte[] data)
        {
            switch (command)
            {
                case Commands.MsgListBreakpoints:
                {
                    if (data.Length != 1 || (data[0] != 0xFF && data[0] >= Debugger.BreakPoints.Length))
                        break;

                    byte[] response;
                    lock (Debugger.BreakPointLock)
                    {
                        int count = 0;
                        for (int cpu = 0; cpu < Debugger.BreakPoints.Length; cpu++)
                            if (data[0] == 0xFF || data[0] == cpu)
                                count += Debugger.BreakPoints[cpu].Count;
                        if (count > 10000)
                            break;

                        response = new byte[4 + count * 6];
                        BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)count);
                        int offset = 4;
                        for (int cpu = 0; cpu < Debugger.BreakPoints.Length; cpu++)
                        {
                            if (data[0] != 0xFF && data[0] != cpu)
                                continue;
                            foreach (var breakpoint in Debugger.BreakPoints[cpu])
                            {
                                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(offset), breakpoint.Key);
                                response[offset + 4] = breakpoint.Value.Type != 0 ? (byte)1 : (byte)0;
                                // CodeDesigner replies number CPUs from 1; requests number them from 0.
                                response[offset + 5] = (byte)(cpu + 1);
                                offset += 6;
                            }
                        }
                    }
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgSetBreakpoint:
                {
                    // [address:u32 LE], [address][cpu:u8], or [address][cpu][type:u8][flags:u8].
                    if (data.Length != 4 && data.Length != 5 && data.Length != 7)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    int cpuIndex = data.Length >= 5 ? data[4] : 0;
                    byte type = data.Length == 7 ? data[5] : (byte)0x01; // Pause.
                    byte flags = data.Length == 7 ? data[6] : (byte)0x00;
                    bool stored = Debugger.SetBreakPoint(cpuIndex, address, type, flags);
                    // Only supported execution breakpoints are accepted.
                    PINECallback?.Invoke(command, stored ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgClearBreakpoint:
                {
                    // [address:u32 LE][optional cpu:u8].
                    if (data.Length != 4 && data.Length != 5)
                        break;

                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    int cpuIndex = data.Length == 5 ? data[4] : 0;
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
                    }

                    PINECallback?.Invoke(command, cleared ? Commands.IPC_OK : Commands.IPC_FAIL, []);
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
                case Commands.MsgStatus:
                {
                    if (data.Length != 0)
                        break;
                    Program? backend = GameConsole.ActiveConsole as Program;
                    uint status = backend == null ? 2u : backend.DebuggerWindow.Paused ? 1u : backend.running ? 0u : 2u;
                    byte[] response = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, status);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetProgramCounter:
                {
                    if (data.Length > 1 || (data.Length == 1 && data[0] != 0) || GameConsole.ActiveConsole is not Program backend)
                        break;
                    ulong pc = backend.DebuggerWindow.ExecutionPC(0);
                    if (pc > uint.MaxValue)
                        break;
                    byte[] response = new byte[5];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)pc);
                    response[4] = backend.DebuggerWindow.Paused ? (byte)1 : (byte)0;
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgPause:
                case Commands.MsgResume:
                {
                    if (data.Length != 0 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    bool queued = command == Commands.MsgPause
                        ? !backend.DebuggerWindow.Paused && CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause)
                        : backend.DebuggerWindow.Paused && CrossThreadCMD.SendUI("resume");
                    PINECallback?.Invoke(command, queued ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgStep:
                case Commands.MsgStepInto:
                {
                    if (data.Length > 1 || (data.Length == 1 && data[0] != 0) || GameConsole.ActiveConsole is not Program backend || !Debugger.CpuStep(0))
                        break;
                    byte[] response = command == Commands.MsgStep ? new byte[4] : [];
                    if (response.Length == 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)backend.DebuggerWindow.ExecutionPC(0));
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgRead8:
                case Commands.MsgRead16:
                case Commands.MsgRead32:
                case Commands.MsgRead64:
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
                case Commands.MsgGetRegisters:
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgGetStack:
                case Commands.MsgStepOver:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgSaveStateFile:
                case Commands.MsgLoadStateFile:
                case Commands.MsgReset:
                case Commands.MsgFrameAdvance:
                case Commands.MsgGetFPS:
                case Commands.MsgSetLimiterMode:
                case Commands.MsgDisassemble:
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
                    // Unsupported operations return IPC_FAIL.
                    break;
                default:
                    break;
            }

            PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
        }
    }
}
