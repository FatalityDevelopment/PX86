using System.Text;

namespace PX86.SEGASaturnEmulator
{
    internal static unsafe class SystemMetrics
    {
        internal static string AudioQueueMetrics()
        {
            var q = GameConsole.Audio.NativeState;
            return $"AUDIO QUEUE={unchecked(q->WriteFrame - q->ReadFrame)} PUSH={q->PushedStereoFrames} PLAY={q->ConsumedStereoFrames} UNDERRUN={q->UnderrunStereoFrames} DROP={q->DroppedStereoFrames} DISCARD={q->DiscardedStereoFrames}";
        }

        private static bool ReadWorkRAM32(uint address, out uint value)
        {
            value = 0;
            if (address < 0x06000000 || address > 0x060FFFFC) return false;
            int a = (int)(address - 0x06000000);
            byte* ram = Memory.RAM.HIGH_RAM;
            value = (uint)ram[a] << 24 | (uint)ram[a + 1] << 16 | (uint)ram[a + 2] << 8 | ram[a + 3];
            return true;
        }

        internal static string Build(bool limited, double vbs, double presentRate, double swapRate, ulong frames,
            double masterMips, double slaveMips, double soundMips, HWController.HWController hw)
        {
            StringBuilder text = new();
            text.AppendLine($"FPS Limiter: {(limited ? "ON" : "OFF")}");
            text.AppendLine($"VBS {vbs,6:0.0}");
            text.AppendLine($"PRESENT/s {presentRate,6:0.0}");
            text.AppendLine($"VDP1 SWAP/s {swapRate,6:0.0}{MetricsOverlay.WindowLines}");
            text.AppendLine($"FRAME  {frames}");
            text.AppendLine();
            text.AppendLine($"SH2-M {(hw.sh2Master.runState->Sleeping ? "HLT" : "RUN")} {masterMips,7:0.00} MIPS");
            text.AppendLine($"SH2-S {(!hw.smpc.SlaveEnabled ? "OFF" : hw.sh2Slave.runState->Sleeping ? "HLT" : "RUN")} {slaveMips,7:0.00} MIPS");
            text.AppendLine($"M68K  {(hw.smpc.SoundEnabled ? "RUN" : "OFF")} {soundMips,7:0.00} MIPS");
            text.AppendLine();
            text.AppendLine($"Master PC={hw.sh2Master.Position:X8} SR={hw.sh2Master.GPr[SH2.SH2.SR].u32:X8}");
            text.AppendLine($"Slave  PC={hw.sh2Slave.Position:X8}");
            text.AppendLine($"BUS {hw.sh2Master.tlb.LastAccessAddress:X8} {(hw.sh2Master.tlb.LastAccessWrite ? "W" : "R")}{hw.sh2Master.tlb.LastAccessWidth}");
            text.AppendLine($"SCU IMS={hw.scu.InterruptMask:X8} IST={hw.scu.InterruptStatus:X8}");
            text.AppendLine($"VDP2 TVMD={hw.vdp2.TVMD:X4} BGON={hw.vdp2.BGON:X4}");
            text.AppendLine($"VDP1 PTMR={hw.vdp1.PTMR:X4} EDSR={hw.vdp1.EDSR:X4} {(hw.vdp1.Drawing ? "DRAW" : "IDLE")}");
            text.AppendLine($"SMPC COM={hw.smpc.Command:X2} SF={hw.smpc.StatusFlag:X2} SR={hw.smpc.StatusRegister:X2}");
            text.AppendLine($"CD HIRQ={hw.cdBlock.InterruptRequest:X4} MASK={hw.cdBlock.InterruptMask:X4}");
            text.AppendLine($"CD CR1={hw.cdBlock.CR1:X4} {(hw.cdBlock.CommandBusy ? "BUSY" : "IDLE")}");
            text.AppendLine($"CD CMD={hw.cdBlock.LastCommand:X4} RSP={hw.cdBlock.LastResponse:X4} COUNT={hw.cdBlock.CommandCount}");
            text.AppendLine($"CD FAD={hw.cdBlock.PositionFAD:X6} SECTORS={hw.cdBlock.BufferedSectors}");
            text.AppendLine($"M68K PC={hw.m68000.Position:X6} SR={*hw.m68000.SR:X4} SCSP={hw.scsp.MixerControl:X4}");
            text.AppendLine($"SCSP SCI={hw.scsp.SoundPending:X4}/{hw.scsp.SoundEnable:X4} MCI={hw.scsp.MainPending:X4}/{hw.scsp.MainEnable:X4}");
            uint pc = hw.sh2Master.Position & 0x1FFFFFFFu;
            if (pc < Memory.RAM.SIZE_BIOS)
            {
                text.AppendLine($"BIOS PR={hw.sh2Master.GPr[SH2.SH2.PR].u32:X8} GBR={hw.sh2Master.GPr[SH2.SH2.GBR].u32:X8}");
                for (int i = 0; i < 16; i += 4)
                {
                    for (int j = i; j < i + 4; j++) text.Append($"R{j:X}={hw.sh2Master.GPr[j].u32:X8} ");
                    text.AppendLine();
                }
                uint start = pc >= 12 ? pc - 12 : 0;
                text.Append($"ROM {start:X6}:");
                for (uint a = start; a < start + 28 && a + 1 < Memory.RAM.SIZE_BIOS; a += 2)
                    text.Append($" {(Memory.RAM.BIOS[a] << 8 | Memory.RAM.BIOS[a + 1]):X4}");
                text.AppendLine();
            }
            text.AppendLine(hw.cdBlock.BusMetrics);
            text.AppendLine(hw.scu.MaskMetrics);
            text.AppendLine(hw.masterOnChip.InterruptMetrics);
            text.AppendLine($"SH2 IRQ={hw.sh2Master.InterruptCount}/{hw.sh2Master.SCUInterruptCount} V={hw.sh2Master.LastInterruptVector:X2} PC={hw.sh2Master.LastInterruptPC:X8} TARGET={hw.sh2Master.LastInterruptTarget:X8}");
            text.AppendLine(hw.scsp.TimerMetrics);
            text.AppendLine(hw.scsp.AudioMetrics);
            if (pc < Memory.RAM.SIZE_BIOS)
            {
                uint r14 = hw.sh2Master.GPr[14].u32 & 0x1FFFFFFFu;
                if (r14 >= 0x06000000u && r14 <= 0x060FFFF0u)
                {
                    int offset = (int)(r14 - 0x06000000u);
                    text.Append($"WRAM {r14:X8}:");
                    for (int i = 0; i < 16; i += 4)
                    {
                        uint word = (uint)Memory.RAM.HIGH_RAM[offset + i] << 24 |
                            (uint)Memory.RAM.HIGH_RAM[offset + i + 1] << 16 |
                            (uint)Memory.RAM.HIGH_RAM[offset + i + 2] << 8 |
                            Memory.RAM.HIGH_RAM[offset + i + 3];
                        text.Append($" {word:X8}");
                    }
                    text.AppendLine();
                }
            }
            text.AppendLine($"SH2 CACHE CCR={hw.masterOnChip.CacheControl:X2}/{hw.slaveOnChip.CacheControl:X2} ADDRERR={hw.sh2Master.AddressErrors}/{hw.sh2Slave.AddressErrors}");
            text.AppendLine(AudioQueueMetrics());
            text.AppendLine($"BOOT CONFIG={(hw.DevelopmentSwitchPort ? "DEV" : "RETAIL")} FLAGS={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + 0x248, 4))} SCSI WORK={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + 0x360, 4))}");
            text.AppendLine(hw.smpc.CommandMetrics);
            text.AppendLine(hw.smpc.ReadMetrics);
            if (hw.sh2Master.GPr[SH2.SH2.VBR].u32 == 0x06000000 &&
                ReadWorkRAM32(0x06000A1C, out uint callback))
                text.AppendLine($"SMPC CALLBACK={callback:X8}");
            text.AppendLine(hw.expansionRAM.Metrics);
            // Read diagnostic work-area pointers directly, without disturbing bus/device state.
            for (int register = 4; register <= 8; register++)
            {
                uint addr = hw.sh2Master.GPr[register].u32 & 0x1FFFFFFF;
                if (addr < 0x06000000 || addr > 0x060FFFF0) continue;
                text.AppendLine($"WRAM R{register:X}={addr:X8}: {Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + (int)(addr - 0x06000000), 16))}");
            }
            if (pc >= 0x06000010u && pc <= 0x060FFFDFu)
            {
                text.AppendLine(hw.sh2Master.FaultRegisters());
                int offset = (int)(pc - 0x06000000u);
                int start = offset - 16;
                text.Append($"WRAM CODE {0x06000000 + start:X8}:");
                for (int i = start; i < offset + 32; i += 2)
                    text.Append($" {(Memory.RAM.HIGH_RAM[i] << 8 | Memory.RAM.HIGH_RAM[i + 1]):X4}");
                text.AppendLine();
                // Decode nearby PC-relative literal loads using the SH2 aligned PC rule.
                // This shows actual pointers and values rather than guessing from GPRs.
                for (int i = start; i < offset + 32; i += 2)
                {
                    int op = Memory.RAM.HIGH_RAM[i] << 8 | Memory.RAM.HIGH_RAM[i + 1];
                    if ((op & 0xF000) != 0xD000) continue;
                    uint insn = 0x06000000u + (uint)i;
                    uint literal = ((insn + 4) & ~3u) + (uint)((op & 255) * 4);
                    if (!ReadWorkRAM32(literal, out uint pointer)) continue;
                    text.Append($"LIT {insn:X8} R{(op >> 8) & 15:X}={pointer:X8}");
                    uint target = pointer & 0x1FFFFFFF;
                    if (target >= 0x06000000 && target <= 0x060FFFF0)
                        text.Append($" DATA={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + (int)(target - 0x06000000), 16))}");
                    text.AppendLine();
                }
            }
            if (hw.sh2Master.AddressErrors != 0)
            {
                text.AppendLine(hw.sh2Master.AddressErrorSnapshot);
                text.AppendLine(hw.cdBlock.BusMetrics);
                text.AppendLine(hw.cdBlock.FaultHistory());
                text.AppendLine($"IP HEADER={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + 0x2000, 0x10))} AREA={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + 0x2040, 0x10))} CALLBACK={Convert.ToHexString(new Span<byte>(Memory.RAM.HIGH_RAM + 0x2060, 8))} SMC AREA={hw.smpc.AreaCode:X2}");
            }
            return text.ToString();
        }
    }
}
