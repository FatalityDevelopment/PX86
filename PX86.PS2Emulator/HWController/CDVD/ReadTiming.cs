using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        // Drive read timing, in IOP cycles on the monotonic IOP clock
        // (IOPTimers.IopCycleClock, the sum of COUNT deltas). Raw COUNT is not usable:
        // the guest writes r9 (BDAM), which moves it backwards.
        // A disc read takes time: a spin-up if the drive stood still, a move of the head
        // (SetSeekTime) and the rotational latency, one sector per sector-read time, and
        // the DMA of each block.
        //
        // The drive is rated 4x DVD / 24x CD at full spindle speed. 1x is 675 sectors/s
        // for DVD and 75 for CD. CAV holds the spindle speed constant, so the outer
        // edge reads at the rating and the inner track (~24 mm vs ~58 mm) at ~40% of
        // it. CLV holds the linear speed constant, so it is capped by the spindle's
        // top speed at the inner track: ~1.6x DVD, ~10.3x CD.
        //
        // Two timed events run off that clock, both evaluated only when the drive is
        // asked (nothing ticks them):
        //  - read-ahead: while the drive spins it buffers one sector per
        //    sectorReadTime, up to 16;
        //  - the read event: once the clock has reached it with a buffered sector, that
        //    sector is exposed to DMA3. DMA3 asks through HasNDataOut /
        //    CurrentDmaBlockSize, which bring the read event up to date first. The
        //    next read event is armed when DMA3 takes the sector.
        private const uint IopClockHz = 36_864_000u;
        private const uint CdSectorsPerSecond = 75u;
        private const uint DvdSectorsPerSecond = 675u;
        private const uint CdMaxRotationX1 = 497u;
        private const uint DvdMaxRotationX1 = 1515u;
        private const uint SpinUpCycles = IopClockHz / 3u;
        private const uint CdLongSeekDelta = 4371u;
        private const uint DvdLongSeekDelta = 14764u;
        private const uint MaxSeekMilliseconds = 1000u;
        private const uint CdContiguousSeekDelta = 8u;
        private const uint DvdContiguousSeekDelta = 16u;
        private const uint CdLayerSectors = 360_000u;
        private const uint DvdLayerSectors = 2_298_496u;
        private const int MaxReadAheadSectors = 16;
        private const byte SpindleCav = 0x80;

        // Host setting: the head's travel time, 0 for none. Not part of a save state.
        private uint longSeekCycles;
        private uint shortSeekCycles;

        internal void SetSeekTime(uint milliseconds)
        {
            longSeekCycles = (IopClockHz / 1000u) * Math.Min(milliseconds, MaxSeekMilliseconds);
            shortSeekCycles = (longSeekCycles / 10u) * 3u;
        }

        private uint headSector;
        // An engaged disc is already spinning; only a stopped drive pays the spin-up.
        private bool spinning = true;
        private byte spindleCtrl;
        private uint driveSpeed = 4u;
        private uint sectorReadTime = (uint)(IopClockHz / (DvdSectorsPerSecond * 1.6f));
        private uint rotationTime;

        private int readAheadSectors;
        private bool readAheadPending;
        private ulong readAheadDueCount;

        private bool readSeekPending;
        private uint seekTargetSector;
        private bool readEventPending;
        private ulong readEventDueCount;

        private ulong IopNow => hw.iopTimers.IopCycleClock;

        private static uint DmaBlockCycles(int blockSize) => (uint)(blockSize / 4) * 12u;

        // Read-ahead buffering up to time t: one sector per sectorReadTime until 16.
        private void SyncReadAhead(ulong t)
        {
            while (readAheadPending && t >= readAheadDueCount)
            {
                ulong firedAt = readAheadDueCount;
                readAheadPending = false;

                if (readAheadSectors < MaxReadAheadSectors)
                    readAheadSectors++;

                if (readAheadSectors < MaxReadAheadSectors)
                {
                    readAheadPending = true;
                    readAheadDueCount = firedAt + sectorReadTime;
                }
            }
        }

        // Starts the read-ahead clock unless it is already running.
        private void StartReadAhead(uint delay, ulong now)
        {
            if (readAheadPending)
                return;

            readAheadPending = true;
            readAheadDueCount = now + delay;
        }

        private void CancelReadAhead()
        {
            readAheadSectors = 0;
            readAheadPending = false;
        }

        private float ZoneSpeed(bool dvdMode, uint sector, bool outerIsFast)
        {
            uint layerSectors = dvdMode ? DvdLayerSectors : CdLayerSectors;
            float position = (float)sector / layerSectors;
            // CAV: inner track 40% of full speed, rising to 100% at the edge. CLV
            // spins the other way round: fastest rotation at the centre.
            return outerIsFast ? (position * 0.60f) + 0.40f : (1.0f - (position * 0.60f)) + 0.40f;
        }

        private uint BlockReadTime(bool dvdMode, uint sector)
        {
            float sectorsPerSecond = dvdMode ? DvdSectorsPerSecond : CdSectorsPerSecond;

            if ((spindleCtrl & SpindleCav) != 0)
                return (uint)(IopClockHz / (sectorsPerSecond * driveSpeed * ZoneSpeed(dvdMode, sector, true)));

            // CLV holds a constant linear read speed.
            return (uint)(IopClockHz / (sectorsPerSecond * Math.Min((float)driveSpeed, dvdMode ? 1.6f : 10.3f)));
        }

        private uint RotationTime(bool dvdMode, uint sector)
        {
            float maxRotation = dvdMode ? DvdMaxRotationX1 : CdMaxRotationX1;
            float rotationsPerSecond;

            if ((spindleCtrl & SpindleCav) != 0)
                rotationsPerSecond = (maxRotation * driveSpeed) / 60.0f;
            else
                rotationsPerSecond = (maxRotation * Math.Min((float)driveSpeed, dvdMode ? 1.6f : 10.3f) * ZoneSpeed(dvdMode, sector, false)) / 60.0f;

            float msPerRotation = 1000.0f / rotationsPerSecond;
            return (uint)((IopClockHz / 1000.0f) * msPerRotation);
        }

        // Latches the read command's spindle/speed byte (NCMD param 9). The value
        // was already validated by ValidateReadSpeed.
        private bool LatchReadSpindle(bool dvdSpeedDomain)
        {
            byte oldSpindle = spindleCtrl;
            byte param = GetReadParamByte(9);
            spindleCtrl = (param & 0x3F) != 0 ? param : (byte)((param & SpindleCav) | (dvdSpeedDomain ? 3 : 5));

            switch (spindleCtrl & 0x3F)
            {
                case 1: driveSpeed = 1u; break;
                case 2: driveSpeed = 2u; break;
                case 3: driveSpeed = 4u; break;
                case 4: driveSpeed = 12u; break;
                case 5: driveSpeed = 24u; break;
            }

            // Leaving CAV for CLV changes the spindle speed.
            return (spindleCtrl & SpindleCav) == 0 && (oldSpindle & SpindleCav) != 0;
        }

        // Head movement for a read starting at newSector. Returns the IOP cycles
        // until the first read event.
        private uint StartSeek(uint newSector, bool dvdMode, bool transitionToClv, int blockSize, ulong now)
        {
            SyncReadAhead(now);

            seekTargetSector = newSector;
            uint delta = (uint)Math.Abs(unchecked((int)(newSector - headSector)));
            uint seekTime = 0;
            bool isSeeking = false;
            uint dmaTime = DmaBlockCycles(blockSize);

            readSeekPending = true;

            uint driveSpeedChange = 0;
            uint oldRotation = rotationTime;
            rotationTime = RotationTime(dvdMode, newSector);
            sectorReadTime = BlockReadTime(dvdMode, newSector);

            if (spinning && transitionToClv && oldRotation != 0)
            {
                float oldRpm = ((float)IopClockHz / oldRotation) * 60.0f;
                float newRpm = ((float)IopClockHz / rotationTime) * 60.0f;
                // About 333 ms for a full spin-up.
                driveSpeedChange = (uint)((IopClockHz / 1000.0f) * (0.054950495049505f * Math.Abs(newRpm - oldRpm)));
                CancelReadAhead();
            }

            uint contiguousDelta = dvdMode ? DvdContiguousSeekDelta : CdContiguousSeekDelta;

            if (!spinning)
            {
                seekTime = SpinUpCycles;
                spinning = true;
                readAheadSectors = 0;
                StartReadAhead(seekTime + sectorReadTime, now);
            }
            else if (delta >= contiguousDelta)
            {
                CancelReadAhead();
                // Never less than half a turn to reach the sector, and the sector itself.
                uint longSeekDelta = dvdMode ? DvdLongSeekDelta : CdLongSeekDelta;
                seekTime = Math.Max(delta >= longSeekDelta ? longSeekCycles : shortSeekCycles,
                    (rotationTime / 2u) + sectorReadTime);
                isSeeking = true;
            }
            else if (driveSpeedChange == 0)
            {
                // Close enough to read on rather than seek.
                if (delta == 0)
                {
                    if (readAheadSectors == 0)
                    {
                        if (readAheadPending)
                            seekTime = (uint)(readAheadDueCount - now) + dmaTime;
                        else
                            delta = 1; // nothing buffered or buffering: pay the rotation
                    }
                    else
                    {
                        return dmaTime;
                    }
                }
                else if (delta >= (uint)readAheadSectors)
                {
                    CancelReadAhead();
                }
                else
                {
                    readAheadSectors -= (int)delta;
                }
            }

            seekTime += driveSpeedChange;

            if (delta != 0 && !isSeeking && readAheadSectors == 0)
            {
                // Average rotational latency: half a turn.
                seekTime += (RotationTime(discType == CDVD_DISC_PS2_DVD, newSector) / 2u) + sectorReadTime;
                StartReadAhead(seekTime, now);
                seekTime += dmaTime;
            }
            else if (!isSeeking)
            {
                if (!readAheadPending)
                {
                    seekTime += sectorReadTime;
                    StartReadAhead(seekTime, now);
                }
                seekTime += dmaTime;
            }
            else
            {
                // Buffering starts once the head arrives.
                StartReadAhead(seekTime, now);
            }

            return seekTime;
        }

        // Read command accepted: latch speed, move the head, and arm the first read event.
        private void StartReadTiming(uint lsn, bool dvdSpeedDomain, int blockSize)
        {
            bool transitionToClv = LatchReadSpindle(dvdSpeedDomain);
            ulong now = IopNow;
            ArmReadEvent(now + StartSeek(lsn, dvdSpeedDomain, transitionToClv, blockSize, now));
        }

        private void ArmReadEvent(ulong dueCount)
        {
            readDataReadyGeneration++;
            readDataReady = false;
            readEventPending = true;
            readEventDueCount = dueCount;
            ulong now = IopNow;
            readDataDelay = dueCount > now ? (int)Math.Min(dueCount - now, (ulong)int.MaxValue) : 0;
        }

        // Called when DMA3 asks for a sector: run every read event the clock has reached.
        private void SyncReadEvent()
        {
            ulong now = IopNow;

            while (readEventPending && now >= readEventDueCount)
            {
                ulong t = readEventDueCount;
                SyncReadAhead(t);

                if (readSeekPending)
                {
                    readSeekPending = false;
                    spinning = true;
                    headSector = seekTargetSector;
                }

                if (readAheadSectors > 0)
                {
                    // A buffered sector: hand it to DMA3.
                    readEventPending = false;
                    readDataDelay = 0;
                    ReadDataReadyEvent(readDataReadyGeneration);
                    return;
                }

                // Nothing buffered yet: come back when the next sector lands, plus its DMA.
                if (!readAheadPending)
                    StartReadAhead(sectorReadTime, t);
                readEventDueCount = readAheadDueCount + DmaBlockCycles(readBlockSize);
            }
        }

        // DMA3 took the current sector.
        private void ReadSectorTransferred(bool moreSectors)
        {
            ulong now = IopNow;
            SyncReadAhead(now);

            if (readAheadSectors > 0)
                readAheadSectors--;
            StartReadAhead(sectorReadTime, now);

            headSector = readLsn;

            if (!moreSectors)
                return;

            uint dmaTime = DmaBlockCycles(readBlockSize);
            ArmReadEvent(readAheadSectors > 0
                ? now + dmaTime
                : readAheadDueCount + dmaTime);
        }

        // Seek / standby / stop: the head and spindle state they leave behind.
        private void SetHeadAfterSeek(uint sector)
        {
            ulong now = IopNow;
            spinning = true;
            headSector = sector;
            CancelReadAhead();
            StartReadAhead(sectorReadTime, now);
        }

        private void StopSpindle()
        {
            spinning = false;
            headSector = 0;
            CancelReadAhead();
        }
    }
}
