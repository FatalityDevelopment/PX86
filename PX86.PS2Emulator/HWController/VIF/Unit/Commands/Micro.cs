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
            private void PrepareMicroStart(out ushort launchTop, out ushort launchItop)
            {
                uint itopMask = id == 0 ? 0xFFu : 0x3FFu;
                itop = itops & itopMask;
                launchItop = (ushort)itop;
                launchTop = 0;

                if (id == 1)
                {
                    top = tops & 0x3FFu;
                    launchTop = (ushort)top;

                    if (doubleBufferFlag)
                    {
                        tops = baseReg & 0x3FFu;
                        doubleBufferFlag = false;
                    }
                    else
                    {
                        tops = (baseReg + ofst) & 0x3FFu;
                        doubleBufferFlag = true;
                    }
                }

                Commit();
            }

            private void EnqueueVuStart(bool resume, uint byteAddress, ushort launchTop, ushort launchItop)
            {
                if (queuedVuCount == VuStartQueueCapacity)
                    throw new InvalidOperationException($"VIF{id} VU start queue overflow");

                int slot = queuedVuTail;

                queuedVuResumeQueue[slot] = resume ? (byte)1 : (byte)0;
                queuedVuAddressQueue[slot] = byteAddress;
                queuedVuTopQueue[slot] = launchTop;
                queuedVuItopQueue[slot] = launchItop;
                queuedVuTail = (queuedVuTail + 1) & (VuStartQueueCapacity - 1);
                queuedVuCount++;
                queuedVuUnpackCalls = 0;

                ExecuteQueuedVu();
            }

            private void ExecuteQueuedVu()
            {
                if (queuedVuCount == 0 || parent.IsVuMicroRunning(id))
                    return;

                bool resume = queuedVuResumeQueue[queuedVuHead] != 0;
                uint address = queuedVuAddressQueue[queuedVuHead];
                ushort launchTop = queuedVuTopQueue[queuedVuHead];
                ushort launchItop = queuedVuItopQueue[queuedVuHead];

                queuedVuResumeQueue[queuedVuHead] = 0;
                queuedVuAddressQueue[queuedVuHead] = 0;
                queuedVuTopQueue[queuedVuHead] = 0;
                queuedVuItopQueue[queuedVuHead] = 0;
                queuedVuHead = (queuedVuHead + 1) & (VuStartQueueCapacity - 1);
                queuedVuCount--;
                queuedVuUnpackCalls = 0;
                // The start itself, straight into the core. TOP/ITOP become visible to
                // VU1 only as its program actually starts.
                bool finishedHere = false;
                if (id == 1)
                {
                    if (linkedVu1 != null)
                    {
                        linkedVu1.v1registers->TOP = (ushort)(launchTop & 0x3FFu);
                        linkedVu1.v1registers->ITOP = (ushort)(launchItop & 0x3FFu);
                        if (resume)
                            linkedVu1.ResumeMicro();
                        else
                            linkedVu1.StartMicro(address);

                        // A program this VIF had waiting on VU1 starts when VU1 stopped, not
                        // when the main loop's hardware pass got round to VIF -- on hardware
                        // the launch follows the stop by a few cycles. VU1 then owes the EE
                        // the rest of the slice, and runs it here, before VIF goes on: a
                        // program that finishes inside it lets VIF parse straight on to the
                        // next launch, the next does the same, and the VU1 pipeline is no
                        // longer held to one program per EE slice. Only in the hardware pass
                        // under CheckQueue's processing (queueProcessing refuses any DMA the
                        // run's GIF traffic tries to nest, and resumes it afterwards), and
                        // never before the slice began -- what VIF parses there was in hand
                        // by then. Thread mode's worker paces VU1 itself.
                        //
                        // The same holds for a launch the VIF1 DMA handler's walk reaches in the
                        // hardware pass (the resume at the end of CheckQueue): the DMAC refuses to
                        // re-enter that walk while it runs (HandlerExecuting), so the program's GIF
                        // traffic cannot nest a transfer, and no GIF wake it refuses is owed -- VIF1
                        // is the caller, not parked on the GIF. A program that stops inside the
                        // slice lets the walk go on to the next tag instead of pausing the channel
                        // until the next pass.
                        bool catchUp = (queueProcessing || Dmac.Vif1HandlerExecuting) && Vif.InScheduler &&
                            linkedVu1.StopCountValid && !parent.vu1Threaded && linkedVu1.Running;
                        linkedVu1.StopCountValid = false;
                        if (catchUp)
                        {
                            uint start = linkedVu1.StopCount;
                            if (unchecked((int)(start - Vif.SchedulerSliceStart)) < 0)
                                start = Vif.SchedulerSliceStart;
                            uint eeCount = Vif.instance.hw.ee.CPr[9];
                            if (unchecked((int)(eeCount - start)) > 0)
                            {
                                linkedVu1.runState->Count = start;
                                if (parent.vu1CdMode)
                                    linkedVu1.RunX86Chain();
                                else if (parent.vu1SmartVuMode)
                                    linkedVu1.SmartRunX86Chain();
                                else if (parent.vu1SmartV2Mode)
                                    linkedVu1.SmartV2RunX86Chain();
                                else
                                {
                                    linkedVu1.Run(unchecked(eeCount - start));
                                    if (!linkedVu1.Running)
                                        linkedVu1.runState->Count = eeCount;
                                }
                                finishedHere = !linkedVu1.Running;
                                Diagnostics.VuCatchUps[queueProcessing ? 0 : 1]++; // DIAG
                                if (finishedHere) Diagnostics.VuCatchUpsFinished[queueProcessing ? 0 : 1]++; // DIAG
                            }
                        }
                    }
                }
                else if (linkedVu0 != null)
                {
                    // StartMicro levels VU0's clock with the EE itself.
                    if (resume)
                        linkedVu0.ResumeMicro();
                    else
                        linkedVu0.StartMicro(address);
                }

                // The launch's one-boundary yield keeps VIF from parsing on over data the
                // new program has yet to read. A program that already ran to its stop has
                // read it.
                microLaunchJustStarted = !finishedHere;
            }
            private int cmdMisalignDumpCount { get => runState->CmdMisalignDumpCount; set => runState->CmdMisalignDumpCount = value; }


            private int payloadIndex { get => runState->PayloadIndex; set => runState->PayloadIndex = value; }

        }
    }
}
