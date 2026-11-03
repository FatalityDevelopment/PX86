using System;
using System.Buffers.Binary;
using System.Text;
using PX86.PINE;

namespace PX86.N64Emulator.Debugger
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
                        0 => Debugger.cpu != null && Debugger.cpu.runState != null,
                        1 => Debugger.rsp != null && Debugger.rsp.State != null,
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
                        0 => (uint)(Debugger.cpu!.runState->GlobalIndex << 2),
                        1 => Debugger.rsp!.State->PC,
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
                    byte[] title = Encoding.UTF8.GetBytes(Debugger.cpu?.bus.cartridge.Title ?? string.Empty);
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
                case Commands.MsgPadSetAnalog:
                {
                    int length = command == Commands.MsgPadSetButton ? 6 :
                        command == Commands.MsgPadSetState ? 25 : command == Commands.MsgPadSetAnalog ? 5 : 1;
                    if (data.Length != length || data[0] >= 1 || Debugger.cpu == null)
                        break;
                    var pad = Debugger.cpu.bus.pif.controller;
                    ReadOnlySpan<ushort> mapping =
                    [
                        HWController.Controller.Up, HWController.Controller.Right, HWController.Controller.Down, HWController.Controller.Left,
                        HWController.Controller.CUp, HWController.Controller.B, HWController.Controller.A, HWController.Controller.CLeft,
                        0, HWController.Controller.Start, HWController.Controller.L, HWController.Controller.Z,
                        HWController.Controller.R, HWController.Controller.CDown, 0, HWController.Controller.CRight
                    ];
                    int state = pad.State;
                    int buttons = state & 0xFFFF;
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
                        response[4] = (byte)((sbyte)(state >> 16) + 128);
                        response[5] = (byte)Math.Clamp(128 - (sbyte)(state >> 24), 0, 255);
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
                        pad.SetState((ushort)buttons, (sbyte)(state >> 16), (sbyte)(state >> 24));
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
                        if (unsupported ||
                            (data[7] != 127 && data[7] != 128) || (data[8] != 127 && data[8] != 128))
                            break;
                        pad.SetState((ushort)buttons, (sbyte)(data[5] - 128), (sbyte)Math.Clamp(128 - data[6], -128, 127));
                    }
                    else
                    {
                        if ((data[3] != 127 && data[3] != 128) || (data[4] != 127 && data[4] != 128))
                            break;
                        pad.SetState((ushort)buttons, (sbyte)(data[1] - 128), (sbyte)Math.Clamp(128 - data[2], -128, 127));
                    }
                    PINECallback?.Invoke(command, Commands.IPC_OK, []);
                    return;
                }
                case Commands.MsgDisassemble:
                {
                    if (data.Length != 7 || data[0] > 1 || Debugger.cpu == null)
                        break;
                    const int width = 4;
                    uint address = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1));
                    int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
                    if (count == 0 || count > 1000 || (address & (uint)(width - 1)) != 0)
                        break;
                    byte[] response = new byte[2 + count * 260];
                    int position = 2, returned = 0;
                    for (int i = 0; i < count; i++)
                    {
                        uint current = address + (uint)(i * width);
                        if (current < address)
                            break;
                        uint readAddress = current;
                        if (data[0] == 1 && current < 0x1000)
                            readAddress = 0x04001000u + current;
                        uint physical = readAddress >= 0x80000000 && readAddress < 0xC0000000
                            ? readAddress & 0x1FFFFFFFu : readAddress;
                        uint word;
                        if (data[0] == 0 && physical >= 0x10000000 && physical < 0x14000000)
                        {
                            int offset = (int)(physical - 0x10000000);
                            var cartridge = Debugger.cpu.bus.cartridge;
                            if (offset > cartridge.ROMSize - 4)
                                break;
                            // Cartridge storage is already swapped into host words.
                            word = BinaryPrimitives.ReadUInt32LittleEndian(cartridge.ROM.AsSpan(offset));
                        }
                        else
                        {
                            byte[] instruction = Debugger.Read(readAddress, 4);
                            if (instruction.Length != 4)
                                break;
                            word = BinaryPrimitives.ReadUInt32BigEndian(instruction);
                        }
                        string assembly = data[0] == 0 ? VR4300.Disassemble(word) : PX86.RSP.Disassemble(word);
                        byte[] text = Encoding.UTF8.GetBytes(assembly);
                        if (text.Length > 255)
                            break;
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(position), current);
                        response[position + 4] = (byte)text.Length;
                        text.CopyTo(response, position + 5);
                        position += 5 + text.Length;
                        returned++;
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
                    if (data[0] == 0 && Debugger.cpu != null && Debugger.cpu.runState != null)
                    {
                        var cpu = Debugger.cpu;
                        if (category == 0 && index < 32 && cpu.GPr != null)
                        {
                            if (writing && index != 0) cpu.GPr[index].u64 = value;
                            else if (writing) valid = false;
                            else value = index == 0 ? 0 : cpu.GPr[index].u64;
                        }
                        else if (category == 0 && index == 32)
                        {
                            if (writing)
                            {
                                if ((value & 3) != 0) break;
                                cpu.runState->GlobalIndex = value >> 2;
                                cpu.runState->BranchPending = 0;
                                cpu.runState->SkipDelay = 0;
                                cpu.runState->ExecRAM = null;
                            }
                            else value = cpu.runState->GlobalIndex << 2;
                        }
                        else if (category == 0 && (index == 33 || index == 34) && cpu.HIlo != null)
                        {
                            if (writing) cpu.HIlo[index - 33].u64 = value;
                            else value = cpu.HIlo[index - 33].u64;
                        }
                        else if (category == 1 && index < 32 && !writing && cpu.CPr != null)
                            value = cpu.CPr[index];
                        else if (category == 2 && index < 32)
                        {
                            if (writing) cpu.FPU_REGISTERS[index] = value;
                            else value = cpu.FPU_REGISTERS[index];
                        }
                        else if (category == 3 && index == 31)
                        {
                            if (writing) cpu.runState->FCR31 = (uint)value & 0x0183FFFF;
                            else value = cpu.runState->FCR31;
                        }
                        else valid = false;
                    }
                    else if (data[0] == 1 && Debugger.rsp != null && Debugger.rsp.State != null)
                    {
                        var state = Debugger.rsp.State;
                        if (category == 0 && index < 32)
                        {
                            if (writing && index != 0) state->Gpr[index] = (uint)value;
                            else if (writing) valid = false;
                            else value = index == 0 ? 0 : state->Gpr[index];
                        }
                        else if (category == 0 && index == 32)
                        {
                            if (writing)
                            {
                                if ((value & 3) != 0 || value > 0xFFC) break;
                                state->PC = (uint)value;
                                state->IsBranching = 0;
                            }
                            else value = state->PC;
                        }
                        else if (category == 2 && index < 32)
                        {
                            if (writing) data.AsSpan(3, 16).CopyTo(new Span<byte>(state->Vector + index * 8, 16));
                            else new ReadOnlySpan<byte>(state->Vector + index * 8, 16).CopyTo(response);
                            PINECallback?.Invoke(command, Commands.IPC_OK, writing ? [] : response);
                            return;
                        }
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
                    // PINE numeric values are little-endian; N64 memory is big-endian.
                    Array.Reverse(response);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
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
