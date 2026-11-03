using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PINE;

namespace PX86.SNESEmulator.Debugger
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
                case Commands.MsgStatus:
                {
                    if (data.Length != 0)
                        break;
                    Program? backend = GameConsole.ActiveConsole as Program;
                    uint status = backend == null ? 2u : backend.paused ? 1u :
                        backend.running ? 0u : 2u;
                    byte[] response = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, status);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetProgramCounter:
                case Commands.MsgStep:
                case Commands.MsgStepInto:
                case Commands.MsgStepOver:
                {
                    // No argument selects the main CPU; PX86 also accepts [cpu:u8].
                    if (data.Length > 1 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    int cpu = data.Length == 0 ? 0 : data[0];
                    bool available = cpu switch
                    {
                        0 => Debugger.scpu != null && Debugger.scpu.runState != null,
                        1 => Debugger.smp != null && Debugger.smp.GPr != null,
                        2 => Debugger.gsu != null && Debugger.gsu.GPr != null,
                        _ => false
                    };
                    if (!available)
                        break;

                    if (command != Commands.MsgGetProgramCounter)
                    {
                        if (!backend.paused || CrossThreadCMD.UI_MSG_READY ||
                            CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                            break;
                        if (command == Commands.MsgStepOver)
                            Debugger.CpuStepOver(cpu);
                        else if (!Debugger.CpuStep(cpu))
                            break;
                    }

                    uint pc = cpu switch
                    {
                        0 => Debugger.scpu!.Position,
                        1 => Debugger.smp!.GPr[SMP.SMP.PC].u16,
                        2 => ((uint)Debugger.gsu!.programBank << 16) | (ushort)(Debugger.gsu.GPr[15].u16 - 1),
                        _ => 0u
                    };
                    byte[] response = command == Commands.MsgGetProgramCounter ? new byte[5] :
                        command == Commands.MsgStep ? new byte[4] : [];
                    if (response.Length >= 4)
                        BinaryPrimitives.WriteUInt32LittleEndian(response, pc);
                    if (response.Length == 5)
                        response[4] = backend.paused ? (byte)1 : (byte)0;
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgReset:
                {
                    if (data.Length != 0 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    // Restart enters RunEmulator, so use the same owner-thread route as the UI.
                    bool queued = backend.paused
                        ? CrossThreadCMD.SendUI("restart")
                        : CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
                    PINECallback?.Invoke(command, queued ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgSaveScreenshot:
                {
                    if (data.Length != 0 || GameConsole.ActiveConsole is not Program backend ||
                        backend.SidePanel == null)
                        break;
                    bool saved = backend.SidePanel.CaptureScreenshot();
                    PINECallback?.Invoke(command, saved ? Commands.IPC_OK : Commands.IPC_FAIL, []);
                    return;
                }
                case Commands.MsgTitle:
                {
                    if (data.Length != 0)
                        break;
                    byte[] title = Encoding.UTF8.GetBytes(Debugger.scpu?.bus.cartridge.Title ?? string.Empty);
                    byte[] response = new byte[4 + title.Length + 1];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)(title.Length + 1));
                    title.CopyTo(response, 4);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgPadGetState:
                case Commands.MsgPadGetType:
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetState:
                {
                    int length = command == Commands.MsgPadSetButton ? 6 :
                        command == Commands.MsgPadSetState ? 25 : command == Commands.MsgPadSetAnalog ? 5 : 1;
                    if (data.Length != length || data[0] >= 2 || Debugger.scpu == null)
                        break;
                    var pad = Debugger.scpu.bus.controllers;
                    ReadOnlySpan<ushort> mapping =
                    [
                        HWController.Controller.Up, HWController.Controller.Right, HWController.Controller.Down, HWController.Controller.Left,
                        HWController.Controller.X, HWController.Controller.A, HWController.Controller.B, HWController.Controller.Y,
                        HWController.Controller.Select, HWController.Controller.Start, HWController.Controller.L, 0,
                        HWController.Controller.R, 0, 0, 0
                    ];
                    int buttons = pad.Buttons[data[0]];
                    if (command == Commands.MsgPadGetType)
                    {
                        // CodeDesigner's standard-pad profile; controls are mapped below.
                        PINECallback?.Invoke(command, Commands.IPC_OK, [1]);
                        return;
                    }
                    if (command == Commands.MsgPadGetState)
                    {
                        byte[] response = new byte[24];
                        uint mask = uint.MaxValue;
                        ReadOnlySpan<byte> bits = [12, 13, 14, 15, 4, 5, 6, 7, 8, 11, 2, 0, 3, 1, 9, 10];
                        for (int i = 0; i < 16; i++)
                        {
                            if ((buttons & mapping[i]) == 0)
                                continue;
                            mask &= ~(1u << bits[i]);
                            response[8 + i] = 255;
                        }
                        BinaryPrimitives.WriteUInt32LittleEndian(response, mask);
                        response.AsSpan(4, 4).Fill(128);
                        PINECallback?.Invoke(command, Commands.IPC_OK, response);
                        return;
                    }
                    if (command == Commands.MsgPadSetButton)
                    {
                        int index = data[1];
                        float value = BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2)));
                        if (index >= 16 || mapping[index] == 0 || !float.IsFinite(value))
                            break;
                        if (value > 0) buttons |= mapping[index];
                        else buttons &= ~mapping[index];
                        pad.SetButtons(data[0], (ushort)buttons);
                    }
                    else if (command == Commands.MsgPadSetState)
                    {
                        buttons = 0;
                        bool unsupported = false;
                        for (int i = 0; i < 16; i++)
                        {
                            if (data[9 + i] == 0)
                                continue;
                            if (mapping[i] == 0) unsupported = true;
                            buttons |= mapping[i];
                        }
                        if (unsupported || (data[5] != 127 && data[5] != 128) || (data[6] != 127 && data[6] != 128) ||
                            (data[7] != 127 && data[7] != 128) || (data[8] != 127 && data[8] != 128))
                            break;
                        pad.SetButtons(data[0], (ushort)buttons);
                    }
                    PINECallback?.Invoke(command, Commands.IPC_OK, []);
                    return;
                }
                case Commands.MsgDisassemble:
                {
                    if (data.Length != 7 || data[0] != 1 || Debugger.smp == null)
                        break;
                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
                    int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
                    if (address > 0xFFFF || count == 0 || count > 1000)
                        break;

                    byte[] response = new byte[2 + count * 260];
                    byte[] instruction = new byte[3];
                    int position = 2, returned = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int available = 0;
                        for (int part = 0; part < instruction.Length; part++)
                        {
                            ushort current = (ushort)(address + (uint)part);
                            // SMP I/O reads can acknowledge timers; inspect only ARAM/IPL bytes.
                            if (current >= 0xF0 && current <= 0xFF)
                                break;
                            instruction[part] = Debugger.smp.bus.AudioIPL && current >= 0xFFC0
                                ? SMP.SMP.IPLROM[current & 63] : Memory.RAM.ARAM[current];
                            available++;
                        }
                        if (available == 0)
                            break;
                        int width = SPC700.DecodeTable[instruction[0]].Width;
                        if (width == 0 || width > available)
                            break;

                        byte[] text = Encoding.UTF8.GetBytes(SPC700.Disassemble(instruction, 0));
                        if (text.Length > 255)
                            break;
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(position), address);
                        response[position + 4] = (byte)text.Length;
                        text.CopyTo(response, position + 5);
                        position += 5 + text.Length;
                        returned++;
                        address = (ushort)(address + (uint)width);
                    }
                    if (returned == 0)
                        break;
                    BinaryPrimitives.WriteUInt16LittleEndian(response, (ushort)returned);
                    Array.Resize(ref response, position);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                {
                    bool writing = command == Commands.MsgSetRegister;
                    if (data.Length != (writing ? 19 : 3))
                        break;
                    if (writing && (GameConsole.ActiveConsole is not Program backend || !backend.paused ||
                        CrossThreadCMD.UI_MSG_READY || CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None))
                        break;
                    int category = data[1], index = data[2];
                    ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(3)) : 0;
                    bool valid = true;
                    byte[] response = new byte[16];
                    if (data[0] == 0 && Debugger.scpu != null && Debugger.scpu.runState != null)
                    {
                        var cpu = Debugger.scpu;
                        if (category == 0 && index <= 5)
                        {
                            if (writing)
                            {
                                cpu.GPr[index].u16 = (ushort)value;
                                if (index == SCPU.SCPU.S && cpu.runState->Emulation)
                                    cpu.GPr[index].u16 = (ushort)(0x100 | (byte)value);
                                if ((index == SCPU.SCPU.X || index == SCPU.SCPU.Y) && (*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                                    cpu.GPr[index].u8H = 0;
                                cpu.runState->GlobalIndex = uint.MaxValue;
                            }
                            else value = cpu.GPr[index].u16;
                        }
                        else if (category == 0 && index == 32)
                        {
                            if (writing) { cpu.Position = (uint)value; cpu.runState->GlobalIndex = uint.MaxValue; }
                            else value = cpu.Position;
                        }
                        else if (category == 1 && index <= 3)
                        {
                            if (writing)
                            {
                                switch (index)
                                {
                                    case 0:
                                        *cpu.P = (byte)value;
                                        if (cpu.runState->Emulation) *cpu.P |= SCPU.SCPU.FLAG_M | SCPU.SCPU.FLAG_X;
                                        if ((*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                                        {
                                            cpu.GPr[SCPU.SCPU.X].u8H = 0;
                                            cpu.GPr[SCPU.SCPU.Y].u8H = 0;
                                        }
                                        break;
                                    case 1: *cpu.PBR = (byte)value; break;
                                    case 2: *cpu.DBR = (byte)value; break;
                                    default: valid = false; break;
                                }
                                cpu.runState->GlobalIndex = uint.MaxValue;
                            }
                            else value = index switch { 0 => *cpu.P, 1 => *cpu.PBR, 2 => *cpu.DBR, _ => cpu.runState->Emulation ? 1u : 0u };
                        }
                        else valid = false;
                    }
                    else if (data[0] == 1 && Debugger.smp != null && Debugger.smp.runState != null)
                    {
                        var cpu = Debugger.smp;
                        if (category == 0 && (index <= 4 || index == 32))
                        {
                            int register = index == 32 ? SMP.SMP.PC : index;
                            if (writing)
                            {
                                if (register == SMP.SMP.PC) cpu.GPr[register].u16 = (ushort)value;
                                else cpu.GPr[register].u8 = (byte)value;
                                cpu.runState->GlobalIndex = cpu.GPr[SMP.SMP.PC].u16;
                            }
                            else value = register == SMP.SMP.PC ? cpu.GPr[register].u16 : cpu.GPr[register].u8;
                        }
                        else if (category == 1 && index == 0)
                        {
                            if (writing) *cpu.P = (byte)value;
                            else value = *cpu.P;
                        }
                        else valid = false;
                    }
                    else if (data[0] == 2 && Debugger.gsu != null && Debugger.gsu.GPr != null)
                    {
                        var cpu = Debugger.gsu;
                        if (category == 0 && index < 16)
                        {
                            if (writing && index < 14) cpu.GPr[index].u16 = (ushort)value;
                            else if (writing) valid = false; // R14/R15 alter the fetch pipelines.
                            else value = cpu.GPr[index].u16;
                        }
                        else if (category == 0 && index == 32 && !writing)
                            value = ((uint)cpu.programBank << 16) | (ushort)(cpu.GPr[15].u16 - 1);
                        else valid = false;
                    }
                    else valid = false;

                    if (!valid)
                        break;
                    BinaryPrimitives.WriteUInt64LittleEndian(response, value);
                    PINECallback?.Invoke(command, Commands.IPC_OK, writing ? [] : response);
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
                    byte flags = data.Length == 7 ? data[6] : (byte)0x08; // PINE callback.
                    bool stored = Debugger.SetBreakPoint(cpuIndex, address, type, flags);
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
                        cleared &= Debugger.ClearAllBreakPoints(1);
                        cleared &= Debugger.ClearAllBreakPoints(2);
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
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                {
                    // Legacy CodeDesigner commands select a slot; 0x22/0x23 carry paths.
                    if (data.Length != 1 || data[0] >= 10 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    string directory = SaveStates.SaveState.StateDirectory(backend.loadedGameFile);
                    if (directory.Length == 0)
                        break;
                    string path = System.IO.Path.Combine(directory, $"Slot{data[0]}.sav");
                    if (path.Length == 0 || (command == Commands.MsgLoadState && !System.IO.File.Exists(path)))
                        break;
                    bool queued = CrossThreadCMD.SendGame(
                        command == Commands.MsgSaveState ? CrossThreadCMD.CMD.SaveState : CrossThreadCMD.CMD.LoadState,
                        path);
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
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgGetRegisters:
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgGetStack:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgFrameAdvance:
                case Commands.MsgGetFPS:
                case Commands.MsgListFunctions:
                case Commands.MsgGetSymbolByName:
                case Commands.MsgListGlobals:
                case Commands.MsgGetLocals:
                case Commands.MsgAddWatch:
                case Commands.MsgRemoveWatch:
                case Commands.MsgListWatches:
                case Commands.MsgClearAllWatches:
                case Commands.MsgPadSetAnalog:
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
                    // Unsupported commands return IPC_FAIL until their adapter or subsystem is implemented.
                    break;
                default:
                    break;
            }

            PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
        }
    }
}
