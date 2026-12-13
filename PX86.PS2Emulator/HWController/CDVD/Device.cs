using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        public void Reset()
        {
            trayCloseCycles = 0;
            Array.Clear(RAM.CDVD_REGS, 0, RAM.CDVD_REGS.Length);
            ResetCommandState();
            headSector = 0;
            spinning = true;
            spindleCtrl = 0;
            driveSpeed = 4u;
            sectorReadTime = (uint)(36_864_000u / (675f * 1.6f));
            rotationTime = 0;
            readAheadSectors = 0;
            readAheadPending = false;
            readAheadDueCount = 0;
            readSeekPending = false;
            seekTargetSector = 0;
            readEventPending = false;
            readEventDueCount = 0;
            Array.Clear(key);
            keyXor = 0;
            decSet = 0;
            configOpen = false;
            configReadOffset = 0;
            configReadWrite = 0;
            configOffset = 0;
            configNumBlocks = 0;
            configBlockIndex = 0;
            InitializeRtcClock(DateTime.Now);
            InitializeDeviceRegisters();
        }

        private void SoftResetForDiscChange()
        {
            trayCloseCycles = 0;
            ResetCommandState();
            InitializeDeviceRegisters();
        }

        private void ResetCommandState()
        {
            CancelAbortEvent();
            nParam.Clear();
            sParam.Clear();
            nResult.Clear();
            sResult.Clear();

            activeNCommand = 0;
            activeSCommand = 0;
            nDelay = 0;
            sDelay = 0;
            pendingRead = false;
            pendingLsn = 0;
            pendingSectors = 0;
            pendingDest = 0;
            readCommandWaitingForDma3 = false;
            readCommandWaitingCommand = 0;
            readCommandParamError = false;
            CancelActiveRead();
            howTo = 0;
            remote2ActionMask = 0;
        }

        private void InitializeDeviceRegisters()
        {
            CDVD_REGS8[NCOMMAND] = 0x00;
            CDVD_REGS8[SCOMMAND] = 0x00;
            SetReady(READY_READY);
            CDVD_REGS8[SREADY] = SREADY_READY;
            CDVD_REGS8[ERROR] = 0x00;
            CDVD_REGS8[INTR_STAT] = 0x00;
            ResetStatus(driveOpen ? (byte)0x02 : (byte)0x01);
            CDVD_REGS8[DISC_TYPE] = discType;
            CDVD_REGS8[NDATAOUT] = 0x00;
            CDVD_REGS8[SDATAOUT] = 0x00;
        }

        private byte ApplyReadyDeviceBits(byte ready)
        {
            if (hw?.dev9?.PluggedIn == true)
                return (byte)(ready | READY_FLAG_DEV9CON);

            return (byte)(ready & unchecked((byte)~READY_FLAG_DEV9CON));
        }

        private void SetReady(byte ready)
        {
            CDVD_REGS8[READY] = ApplyReadyDeviceBits(ready);
        }

        private void SetStatus(byte status)
        {
            CDVD_REGS8[STATUS] = status;
            CDVD_REGS8[STATUS_STICKY] = (byte)(CDVD_REGS8[STATUS_STICKY] | status);
        }

        private void ResetStatus(byte status)
        {
            CDVD_REGS8[STATUS] = status;
            CDVD_REGS8[STATUS_STICKY] = status;
        }

        public void Dispose()
        {
            SaveNvramOverride();
            CloseDrive();

            if (regsHandle.IsAllocated)
                regsHandle.Free();
        }

    }
}
