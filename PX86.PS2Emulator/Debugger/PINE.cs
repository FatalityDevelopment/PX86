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
                        0 => EE.EE.instance != null && EE.EE.instance.runState != null,
                        1 => IOP.IOP.instance != null && IOP.IOP.instance.runState != null,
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
                        0 => (uint)EE.EE.instance.Position,
                        1 => (uint)IOP.IOP.instance.Position,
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
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                {
                    if (data.Length != 0 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    string value = string.Empty;
                    var cdvd = Cdvd.instance;
                    if (command == Commands.MsgID)
                    {
                        value = cdvd?.GetDiscSerialForKey() ?? string.Empty;
                    }
                    else if (command == Commands.MsgGameVersion)
                    {
                        if (cdvd != null && cdvd.TryReadIsoFile("SYSTEM.CNF;1", out byte[] configuration))
                        {
                            foreach (string line in Encoding.ASCII.GetString(configuration).Split('\n'))
                            {
                                int equals = line.IndexOf('=');
                                if (equals >= 0 && line[..equals].Trim().Equals("VER", StringComparison.OrdinalIgnoreCase))
                                {
                                    value = line[(equals + 1)..].Trim();
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        byte[] executable = [];
                        if (cdvd != null && cdvd.TryGetDiscBootPath(out string bootPath))
                        {
                            if (!cdvd.TryReadIsoFile(bootPath, out executable))
                                break;
                        }
                        else if (System.IO.Path.GetExtension(backend.gameFile).Equals(".elf", StringComparison.OrdinalIgnoreCase))
                        {
                            try { executable = System.IO.File.ReadAllBytes(backend.gameFile); }
                            catch (System.IO.IOException) { break; }
                            catch (UnauthorizedAccessException) { break; }
                        }
                        // PINE's PS2 UUID is the executable's XOR-of-words identity.
                        uint crc = 0;
                        for (int i = 0; i <= executable.Length - 4; i += 4)
                            crc ^= BinaryPrimitives.ReadUInt32LittleEndian(executable.AsSpan(i));
                        value = crc.ToString("x8");
                    }
                    byte[] text = Encoding.UTF8.GetBytes(value);
                    byte[] response = new byte[text.Length + 5];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)(text.Length + 1));
                    text.CopyTo(response, 4);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgNetDisassemble:
                {
                    // This opcode describes Ethernet frames, not CPU instructions.
                    if (data.Length < 16 || BinaryPrimitives.ReadUInt16LittleEndian(data) != data.Length - 2)
                        break;
                    byte[] frame = data.AsSpan(2).ToArray();
                    ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(12));
                    StringBuilder description = new();
                    description.Append($"Ethernet {Convert.ToHexString(frame.AsSpan(6, 6))} -> " +
                        $"{Convert.ToHexString(frame.AsSpan(0, 6))}, type=0x{etherType:X4}, length={frame.Length}");
                    if (etherType == IPv4.EtherTypeIPv4)
                    {
                        if (!IPv4.TryParse(frame, frame.Length, out var ip))
                            break;
                        description.Append($"\nIPv4 {IPv4.ReadAddress(frame, 26)} -> {IPv4.ReadAddress(frame, 30)}, " +
                            $"protocol={ip.Protocol}, length={ip.TotalLength}");
                        ushort fragment = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(20));
                        if ((fragment & 0x1FFF) != 0)
                            description.Append($", fragment offset={(fragment & 0x1FFF) * 8}");
                        else if (ip.Protocol == IPv4.ProtocolTcp || ip.Protocol == IPv4.ProtocolUdp)
                        {
                            int minimum = ip.Protocol == IPv4.ProtocolTcp ? 20 : 8;
                            if (ip.PayloadLength < minimum)
                                break;
                            int offset = ip.PayloadOffset;
                            ushort source = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset));
                            ushort destination = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset + 2));
                            description.Append($"\n{(ip.Protocol == IPv4.ProtocolTcp ? "TCP" : "UDP")} {source} -> {destination}");
                            if (ip.Protocol == IPv4.ProtocolTcp)
                                description.Append($", seq={BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(offset + 4))}, flags=0x{frame[offset + 13]:X2}");
                            else
                                description.Append($", length={BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(offset + 4))}");
                        }
                        else if (ip.Protocol == IPv4.ProtocolIcmp)
                        {
                            if (ip.PayloadLength < 4)
                                break;
                            description.Append($"\nICMP type={frame[ip.PayloadOffset]}, code={frame[ip.PayloadOffset + 1]}");
                        }
                    }
                    else if (etherType == IPv4.EtherTypeArp)
                    {
                        if (frame.Length < 22 || frame.Length < 22 + 2 * (frame[18] + frame[19]))
                            break;
                        description.Append($"\nARP operation={BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(20))}");
                        if (frame[18] == 6 && frame[19] == 4)
                            description.Append($", {IPv4.ReadAddress(frame, 28)} -> {IPv4.ReadAddress(frame, 38)}");
                    }
                    byte[] text = Encoding.UTF8.GetBytes(description.ToString());
                    byte[] response = new byte[text.Length + 2];
                    BinaryPrimitives.WriteUInt16LittleEndian(response, (ushort)text.Length);
                    text.CopyTo(response, 2);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetStack:
                {
                    if (data.Length > 1 || GameConsole.ActiveConsole is not Program backend ||
                        !backend.paused || CrossThreadCMD.UI_MSG_READY ||
                        CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None)
                        break;
                    int cpu = data.Length == 0 ? 0 : data[0];
                    var frames = new System.Collections.Generic.List<(uint Entry, uint PC, uint SP, uint Size)>();
                    if (cpu == 0 && EE.EE.instance != null)
                        EE.EE.instance.StackTrace(frames);
                    else if (cpu == 1 && IOP.IOP.instance != null)
                        IOP.IOP.instance.StackTrace(frames);
                    else
                        break;

                    byte[] response = new byte[4 + frames.Count * 16];
                    BinaryPrimitives.WriteUInt32LittleEndian(response, (uint)frames.Count);
                    int offset = 4;
                    foreach (var frame in frames)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(offset), frame.Entry);
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(offset + 4), frame.PC);
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(offset + 8), frame.SP);
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(offset + 12), frame.Size);
                        offset += 16;
                    }
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetRegisters:
                {
                    var ee = EE.EE.instance;
                    if (data.Length != 0 || ee == null || ee.runState == null ||
                        ee.GPr == null || ee.HIloSA == null)
                        break;
                    byte[] response = new byte[140];
                    for (int i = 0; i < 32; i++)
                        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(i * 4), ee.GPr[i].u32_1);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(128), (uint)ee.Position);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(132), ee.HIloSA[0].u32_1);
                    BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(136), ee.HIloSA[1].u32_1);
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                {
                    bool writing = command == Commands.MsgSetRegister;
                    if (data.Length != (writing ? 19 : 3) || data[0] > 1)
                        break;
                    if (writing && (GameConsole.ActiveConsole is not Program backend ||
                        !backend.paused || CrossThreadCMD.UI_MSG_READY ||
                        CrossThreadCMD.GameCMD != (int)CrossThreadCMD.CMD.None))
                        break;

                    int category = data[1], index = data[2];
                    var ee = EE.EE.instance;
                    var iop = IOP.IOP.instance;
                    if (data[0] == 0 ? ee == null || ee.runState == null : iop == null || iop.runState == null)
                        break;
                    byte[] response = new byte[16];

                    if (category == 0 && index == 32)
                    {
                        uint pc = data[0] == 0 ? (uint)ee.Position : (uint)iop.Position;
                        if (writing)
                        {
                            pc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(3));
                            if ((pc & 3) != 0)
                                break;
                            uint baseAddress = 0, offset = 0;
                            uint[] backing = null!;
                            uint* memory = null;
                            var tlb = data[0] == 0 ? ee.tlb : iop.tlb;
                            if (tlb.TranslateAddress(pc, ref baseAddress, ref offset, ref backing, ref memory) != 0 ||
                                backing == null || offset / 4 >= backing.Length)
                                break;
                            if (data[0] == 0)
                            {
                                ee.Position = (int)pc;
                                ee.runState->isBranching = 0;
                            }
                            else
                            {
                                iop.Position = (int)pc;
                                iop.runState->isBranching = 0;
                            }
                        }
                        BinaryPrimitives.WriteUInt32LittleEndian(response, pc);
                    }
                    else if (data[0] == 0 && category == 0 && (index == 33 || index == 34))
                    {
                        if (ee.HIloSA == null || ee.HIloSA1 == null)
                            break;
                        int accumulator = index - 33;
                        if (writing)
                        {
                            ee.HIloSA[accumulator].u64_1 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(3));
                            ee.HIloSA1[accumulator].u64_1 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(11));
                        }
                        else
                        {
                            BinaryPrimitives.WriteUInt64LittleEndian(response, ee.HIloSA[accumulator].u64_1);
                            BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(8), ee.HIloSA1[accumulator].u64_1);
                        }
                    }
                    else if (data[0] == 0 && category == 6)
                    {
                        var renderer = PS2Vulkan.instance;
                        if (renderer == null || index >= 19)
                            break;
                        ReadOnlySpan<uint> addresses =
                        [
                            0x00, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90,
                            0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0x1000, 0x1010, 0x1040, 0x1080
                        ];
                        if (writing)
                            renderer.Write64(0x12000000u | addresses[index],
                                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(3)));
                        else
                        {
                            var gs = renderer.state;
                            ulong value = index switch
                            {
                                0 => gs.PMODE, 1 => gs.SMODE1, 2 => gs.SMODE2,
                                3 => gs.SRFSH, 4 => gs.SYNCH1, 5 => gs.SYNCH2, 6 => gs.SYNCV,
                                7 => gs.Display[0].DISPFB, 8 => gs.Display[0].DISPLAY,
                                9 => gs.Display[1].DISPFB, 10 => gs.Display[1].DISPLAY,
                                11 => gs.EXTBUF, 12 => gs.EXTDATA, 13 => gs.EXTWRITE,
                                14 => gs.BGCOLOR, 15 => renderer.CSR, 16 => gs.IMR,
                                17 => gs.BUSDIR, _ => gs.SIGLBLID
                            };
                            BinaryPrimitives.WriteUInt64LittleEndian(response, value);
                        }
                    }
                    else
                    {
                        void* register = null;
                        int width = 4;
                        bool readOnly = false;
                        if (data[0] == 1)
                        {
                            if (category != 0 || index > 34)
                                break;
                            if (index < 32 && iop.GPr != null)
                                register = &iop.GPr[index];
                            else if (index >= 33 && iop.HIloSA != null)
                                register = &iop.HIloSA[index - 33];
                            readOnly = index == 0;
                        }
                        else
                        {
                            var vu = ee.VectorUnit0;
                            switch (category)
                            {
                                case 0 when index < 32 && ee.GPr != null:
                                    register = &ee.GPr[index]; width = 16; readOnly = index == 0; break;
                                case 1 when index < 32 && ee.CPr != null:
                                    register = &ee.CPr[index]; break;
                                case 2 when index < 32 && ee.FPr != null:
                                    register = &ee.FPr[index]; break;
                                case 2 when index == 32 && ee.FAcc != null:
                                    register = ee.FAcc; break;
                                case 3 when index < 32 && ee.FCr != null:
                                    register = &ee.FCr[index]; break;
                                case 4 when index <= 32 && vu != null && vu.v0registers != null:
                                    register = index == 32 ? &vu.v0registers->ACC : &vu.v0registers->VF[index];
                                    width = 16; readOnly = index == 0; break;
                                case 5 when index < 32 && vu != null && vu.v0registers != null:
                                    if (index < 16)
                                    {
                                        register = &vu.v0registers->VI[index];
                                        width = 2; readOnly = index == 0;
                                        break;
                                    }
                                    switch (index)
                                    {
                                        case 16: register = &vu.v0registers->STATUS; break;
                                        case 17: register = &vu.v0registers->MAC; break;
                                        case 18: register = &vu.v0registers->CLIP; break;
                                        case 20: register = &vu.v0registers->R; break;
                                        case 21: register = &vu.v0registers->IRaw; break;
                                        case 22: register = &vu.v0registers->Q; break;
                                        case 23: register = &vu.v0registers->P; break;
                                        case 26: register = &vu.v0registers->TPC; break;
                                        case 27: register = &vu.v0registers->CMSAR0; break;
                                        case 28: register = &vu.v0registers->FBRST; break;
                                        case 29: register = &vu.v0registers->VPU_STAT; break;
                                        case 31: register = &vu.v0registers->CMSAR1; break;
                                        default:
                                            if (writing) break;
                                            PINECallback?.Invoke(command, Commands.IPC_OK, response);
                                            return;
                                    }
                                    break;
                            }
                        }
                        if (register == null || (writing && readOnly))
                            break;
                        if (writing)
                        {
                            data.AsSpan(3, width).CopyTo(new Span<byte>(register, width));
                            if (data[0] == 0 && category == 5)
                            {
                                var vu = ee.VectorUnit0;
                                if (index == 16) vu.StatusFlag = vu.v0registers->STATUS;
                                if (index == 17) vu.MACFlag = vu.v0registers->MAC;
                                if (index == 21) vu.v0registers->I = BitConverter.UInt32BitsToSingle(vu.v0registers->IRaw);
                            }
                        }
                        else
                            new ReadOnlySpan<byte>(register, width).CopyTo(response);
                    }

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
                        cpuIndex = physicalAddress >= 0x1C000000u && physicalAddress - 0x1C000000u < RAM.SIZE_IOP
                            ? 1 : 0;
                    }
                    byte type = data.Length == 7 ? data[5] : (byte)0x01; // Pause.
                    byte flags = data.Length == 7 ? data[6] : (byte)0x08; // PINE callback.
                    bool stored = Debugger.SetBreakPoint(cpuIndex, address, type, flags);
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
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                {
                    // Legacy CodeDesigner commands select a slot; 0x22/0x23 carry paths.
                    if (data.Length != 1 || data[0] >= 10 || GameConsole.ActiveConsole is not Program backend)
                        break;
                    string path = Program.StatePath(backend.gameFile, data[0]);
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

                    string title = Program.instance?.gameTitle ?? string.Empty;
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
                    var pad = Sio2.instance.controllers[data[0] / 4, data[0] % 4];
                    if (!pad.Inserted)
                        break;

                    byte[] response = new byte[24];
                    PadSnapshot state = pad.GetInput(response.AsSpan(8));
                    uint buttons = 0xFFFF0000u | (uint)(state.ButtonBits >> 8) |
                        ((uint)(state.ButtonBits & 0xFF) << 8);
                    BinaryPrimitives.WriteUInt32LittleEndian(response, buttons);
                    response[4] = state.LeftX;
                    response[5] = state.LeftY;
                    response[6] = state.RightX;
                    response[7] = state.RightY;
                    PINECallback?.Invoke(command, Commands.IPC_OK, response);
                    return;
                }
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                {
                    int length = command == Commands.MsgPadSetButton ? 6 :
                        command == Commands.MsgPadSetAnalog ? 5 : 25;
                    if (data.Length != length || data[0] >= 8 || Sio2.instance == null)
                        break;
                    var pad = Sio2.instance.controllers[data[0] / 4, data[0] % 4];
                    if (!pad.Inserted)
                        break;

                    bool accepted = true;
                    if (command == Commands.MsgPadSetButton)
                        accepted = pad.SetInputButton(data[1],
                            BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2))));
                    else if (command == Commands.MsgPadSetAnalog)
                        pad.SetInputAnalog(data[1], data[2], data[3], data[4]);
                    else
                        // CodeDesigner reserves the button mask; pressures define the digital state.
                        accepted = pad.SetInputState(data[5], data[6], data[7], data[8], data.AsSpan(9));
                    PINECallback?.Invoke(command, accepted ? Commands.IPC_OK : Commands.IPC_FAIL, []);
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
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgFrameAdvance:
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
