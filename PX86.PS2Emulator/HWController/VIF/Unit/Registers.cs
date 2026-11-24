using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        private sealed unsafe partial class VifUnit
        {
            public uint Read32(uint reg)
            {
                // The emitted routine answers every register except STAT while VIF1 is in
                // reverse-FIFO mode, where FQC belongs to a GS image download.
                uint native;
                if (readRegX86 != null && readRegX86(reg, &native) == 0)
                    return native;

                reg &= 0x1FFu;

                uint value = reg switch
                {
                    STAT => BuildStat(),
                    FBRST => 0u,
                    ERR => err,
                    MARK => mark & 0xFFFFu,
                    CYCLE => cycle & 0xFFFFu,
                    MODE => mode & 0x3u,
                    NUM => num & 0xFFu,
                    MASK => mask,
                    CODE => code,
                    ITOPS => itops & 0x3FFu,
                    BASE when id == 1 => baseReg & 0x3FFu,
                    OFST when id == 1 => ofst & 0x3FFu,
                    TOPS when id == 1 => tops & 0x3FFu,
                    ITOP => itop & 0x3FFu,
                    TOP when id == 1 => top & 0x3FFu,
                    R0 => row[0],
                    R1 => row[1],
                    R2 => row[2],
                    R3 => row[3],
                    C0 => col[0],
                    C1 => col[1],
                    C2 => col[2],
                    C3 => col[3],
                    _ => RAM.HW_REGS[(baseOffset + reg) >> 2]
                };
                return value;
            }

            public void Write32(uint reg, uint value)
            {
                // The emitted routine lands the value and commits. It declines FBRST, which
                // resets the engine, and STAT, which owns the FIFO direction.
                if (writeRegX86 != null && writeRegX86(reg, value) == 0)
                    return;

                reg &= 0x1FFu;
                switch (reg)
                {
                    case FBRST:
                        WriteFbrst(value);
                        return;

                    case ERR:
                        err = value & 0x7u;
                        Commit();
                        return;

                    case MARK:
                        mark = value & 0xFFFFu;
                        markDetected = false;
                        Commit();
                        return;

                    // Most VIF registers are command-owned, but BIOS/init code may poke them.
                    case CYCLE:
                        cycle = value & 0xFFFFu;
                        break;
                    case MODE:
                        mode = value & 0x3u;
                        break;
                    case MASK:
                        mask = value;
                        break;
                    case ITOPS:
                        itops = value & 0x3FFu;
                        break;
                    case BASE when id == 1:
                        baseReg = value & 0x3FFu;
                        break;
                    case OFST when id == 1:
                        ofst = value & 0x3FFu;
                        break;
                    case TOPS when id == 1:
                        tops = value & 0x3FFu;
                        break;
                    case ITOP:
                        itop = value & 0x3FFu;
                        break;
                    case TOP when id == 1:
                        top = value & 0x3FFu;
                        break;
                    case R0: row[0] = value; break;
                    case R1: row[1] = value; break;
                    case R2: row[2] = value; break;
                    case R3: row[3] = value; break;
                    case C0: col[0] = value; break;
                    case C1: col[1] = value; break;
                    case C2: col[2] = value; break;
                    case C3: col[3] = value; break;
                    case STAT:
                        WriteStat(value);
                        break;
                    case NUM:
                    case CODE:
                        // Read/status/command shadow registers.
                        break;
                    default:
                        RAM.HW_REGS[(baseOffset + reg) >> 2] = value;
                        break;
                }

                Commit();
            }

            private void WriteStat(uint value)
            {
                if (id != 1)
                    return;

                bool newDirectionRead = (value & STAT_FDR) != 0;
                if (newDirectionRead == fifoDirectionRead)
                    return;

                fifoDirectionRead = newDirectionRead;
                if (fifoDirectionRead)
                {
                    uint downloadQwords = PX86.PS2Emulator.GS.PS2Vulkan.instance?.PendingImageDownloadQwords() ?? 0u;
                    fqc = (int)Math.Min((uint)maxFqc, downloadQwords);
                }
                else
                {
                    fqc = 0;
                }

                // A direction change can unblock an already-started DMA1. Let DMAC
                // re-evaluate it immediately; ResumeVif1 is a no-op when channel 1
                // is not parked.
                Dmac.ResumeVif1();
            }

            private void WriteFbrst(uint value)
            {
                if ((value & 0x1u) != 0)
                {
                    uint savedCycle = cycle;
                    uint savedMode = mode;
                    uint savedNum = num;
                    uint savedMask = mask;
                    uint savedCode = code;
                    uint savedItops = itops;
                    uint savedBase = baseReg;
                    uint savedOfst = ofst;
                    uint savedTops = tops;
                    uint savedItop = itop;
                    uint savedTop = top;
                    uint savedMark = mark;

                    Span<uint> savedRow = stackalloc uint[4];
                    Span<uint> savedCol = stackalloc uint[4];
                    new System.Span<uint>(row, 4).CopyTo(savedRow);
                    new System.Span<uint>(col, 4).CopyTo(savedCol);
                    Reset();
                    cycle = savedCycle;
                    mode = savedMode;
                    num = savedNum;
                    mask = savedMask;
                    code = savedCode;
                    itops = savedItops;
                    baseReg = savedBase;
                    ofst = savedOfst;
                    tops = savedTops;
                    itop = savedItop;
                    top = savedTop;
                    mark = savedMark;
                    savedRow.CopyTo(new System.Span<uint>(row, 4));
                    savedCol.CopyTo(new System.Span<uint>(col, 4));
                    if (id == 1)
                        parent.SetPath3Masked(false);
                    Commit();
                    // Reset discards the VIF wait state, but DMA1 still owns its
                    // transfer. Revisit that request after the reset is visible.
                    if (id == 1)
                        Dmac.ScheduleVif1Resume();
                    return;
                }

                if ((value & 0x2u) != 0)
                {
                    stalledForceBreak = true;
                    vps = (int)STAT_VPS_IDLE;
                    pendingCommandWords = 0;
                    pendingDirect = false;
                    pendingDirectHl = false;
                    pendingDirectQwc = 0;
                    pendingInterruptStall = false;
                    directWordCount = 0;
                    payloadIndex = 0;
                    pendingMpg = false;
                    mpgWordsRemaining = 0;
                    pendingUnpack = false;
                    unpackWordsRemaining = 0;
                }

                if ((value & 0x4u) != 0)
                    stalledStop = true;

                if ((value & 0x8u) != 0)
                {
                    stalledInterruptSetTicks = 0;
                    stalledStop = false;
                    stalledForceBreak = false;
                    stalledInterrupt = false;
                    interruptDetected = false;
                    pendingInterruptStall = false;
                    statErr0 = false;
                    statErr1 = false;

                    // The stall retained queued input (drain loops stop before
                    // dequeuing while stalled). Ack must restart consumption or
                    // the retained words — and the DMA completion they gate —
                    // wait forever.
                    ScheduleDeferredResume();
                    Dmac.ResumeVif(id);
                    Dmac.ResumeMfifoDrain();
                }

                Commit();
            }

            // VIF command decode, MPG/DIRECT, and UNPACK live in VIF.Commands.cs.

            private uint BuildStat()
            {
                uint s = (uint)(vps & 0x3);

                if (vuExecuting) s |= STAT_VEW;
                if (id == 1 && gifWait) s |= STAT_VGW;
                if (markDetected) s |= STAT_MRK;
                if (id == 1 && doubleBufferFlag) s |= STAT_DBF;
                if (stalledStop) s |= STAT_VSS;
                if (stalledForceBreak) s |= STAT_VFS;
                if (stalledInterrupt) s |= STAT_VIS;
                if (interruptDetected) s |= STAT_INT;
                if (statErr0) s |= STAT_ER0;
                if (statErr1) s |= STAT_ER1;
                if (id == 1 && fifoDirectionRead) s |= STAT_FDR;

                int visibleFqc = fqc;

                // Reverse FIFO (FDR): FQC is the GS image download still waiting in the FIFO,
                // min(16, remaining) -- it empties as DMA1 (DIR=0) drains the image, and
                // reads 0 once the image is fully read. Taking the larger of this and the
                // count latched when FDR was set kept FQC at 16 after the drain; the EE spins
                // at a post-download "STAT & 0x1F000003 == 0" wait forever.
                if (id == 1 && fifoDirectionRead)
                {
                    uint downloadQwords = PX86.PS2Emulator.GS.PS2Vulkan.instance?.PendingImageDownloadQwords() ?? 0u;
                    visibleFqc = downloadQwords > int.MaxValue ? int.MaxValue : (int)downloadQwords;
                }

                int clippedFqc = visibleFqc < 0 ? 0 : (visibleFqc > maxFqc ? maxFqc : visibleFqc);
                s |= ((uint)clippedFqc & 0x1Fu) << STAT_FQC_SHIFT;
                return s;
            }

            // Runs on every parser tick: with the emitted routines it only marks STAT and
            // the RAM.HW_REGS mirror stale; FlushCommit brings them up to date where they
            // are read.
            private void Commit()
            {
                if (commitX86 != null)
                {
                    runState->CommitDirty = 1;
                    return;
                }
                CommitNow();
            }

            internal void FlushCommit()
            {
                if (runState->CommitDirty == 0)
                    return;
                runState->CommitDirty = 0;
                CommitNow();
            }

            private void CommitNow()
            {
                // The emitted version rebuilds STAT, answers the "nothing changed" case
                // without touching RAM.HW_REGS, and compares and copies ROW and COL sixteen
                // bytes at a time.
                if (commitX86 != null && !(id == 1 && fifoDirectionRead))
                {
                    commitX86();
                    return;
                }

                stat = BuildStat();
                if (lastCommitValid &&
                    stat == lastCommitStat && err == lastCommitErr && mark == lastCommitMark &&
                    cycle == lastCommitCycle && mode == lastCommitMode && num == lastCommitNum &&
                    mask == lastCommitMask && code == lastCommitCode && itops == lastCommitItops &&
                    itop == lastCommitItop &&
                    (id != 1 || (baseReg == lastCommitBaseReg && ofst == lastCommitOfst &&
                                  tops == lastCommitTops && top == lastCommitTop)) &&
                    row[0] == lastCommitRow[0] && row[1] == lastCommitRow[1] &&
                    row[2] == lastCommitRow[2] && row[3] == lastCommitRow[3] &&
                    col[0] == lastCommitCol[0] && col[1] == lastCommitCol[1] &&
                    col[2] == lastCommitCol[2] && col[3] == lastCommitCol[3])
                {
                    // Nothing changed since the last commit -- RAM.HW_REGS already
                    // holds these exact values, skip rewriting all ~20 slots.
                    return;
                }

                RAM.HW_REGS[(baseOffset + STAT) >> 2] = stat;
                RAM.HW_REGS[(baseOffset + ERR) >> 2] = err;
                RAM.HW_REGS[(baseOffset + MARK) >> 2] = mark;
                RAM.HW_REGS[(baseOffset + CYCLE) >> 2] = cycle;
                RAM.HW_REGS[(baseOffset + MODE) >> 2] = mode;
                RAM.HW_REGS[(baseOffset + NUM) >> 2] = num;
                RAM.HW_REGS[(baseOffset + MASK) >> 2] = mask;
                RAM.HW_REGS[(baseOffset + CODE) >> 2] = code;
                RAM.HW_REGS[(baseOffset + ITOPS) >> 2] = itops;
                RAM.HW_REGS[(baseOffset + ITOP) >> 2] = itop;

                if (id == 1)
                {
                    RAM.HW_REGS[(baseOffset + BASE) >> 2] = baseReg;
                    RAM.HW_REGS[(baseOffset + OFST) >> 2] = ofst;
                    RAM.HW_REGS[(baseOffset + TOPS) >> 2] = tops;
                    RAM.HW_REGS[(baseOffset + TOP) >> 2] = top;
                }

                RAM.HW_REGS[(baseOffset + R0) >> 2] = row[0];
                RAM.HW_REGS[(baseOffset + R1) >> 2] = row[1];
                RAM.HW_REGS[(baseOffset + R2) >> 2] = row[2];
                RAM.HW_REGS[(baseOffset + R3) >> 2] = row[3];
                RAM.HW_REGS[(baseOffset + C0) >> 2] = col[0];
                RAM.HW_REGS[(baseOffset + C1) >> 2] = col[1];
                RAM.HW_REGS[(baseOffset + C2) >> 2] = col[2];
                RAM.HW_REGS[(baseOffset + C3) >> 2] = col[3];

                lastCommitValid = true;
                lastCommitStat = stat; lastCommitErr = err; lastCommitMark = mark;
                lastCommitCycle = cycle; lastCommitMode = mode; lastCommitNum = num;
                lastCommitMask = mask; lastCommitCode = code; lastCommitItops = itops;
                lastCommitItop = itop;
                if (id == 1)
                {
                    lastCommitBaseReg = baseReg; lastCommitOfst = ofst;
                    lastCommitTops = tops; lastCommitTop = top;
                }
                lastCommitRow[0] = row[0]; lastCommitRow[1] = row[1];
                lastCommitRow[2] = row[2]; lastCommitRow[3] = row[3];
                lastCommitCol[0] = col[0]; lastCommitCol[1] = col[1];
                lastCommitCol[2] = col[2]; lastCommitCol[3] = col[3];
            }

            // lastCommit* is a runtime cache only. lastCommitValid=false on load
            // forces the next Commit() to rewrite every RAM.HW_REGS slot fresh
            // rather than trusting a stale "nothing changed" comparison.
            // deferredInputWords/Slots and unpackPayload are large fixed-capacity
            // buffers; only their live prefix (Count/Bytes) is dumped, not the
            // full backing array.
            // Save-state serialization lives in VIF.State.cs.
        }
    }
}
