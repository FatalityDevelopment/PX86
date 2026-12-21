using PX86;
using System;
using System.IO;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2 : IDisposable
    {
        public static SPU2 instance;

        // Discard output PCM accumulated while emulation was running uncapped.
        // SPU2 voices, registers, timing and the WASAPI device remain unchanged.
        public static void Flush()
        {
            instance?.audio.FlushPending();
            GameConsole.Audio.Clear();
        }

        private GCHandle regsHandle;
        private bool disposed;
        internal ushort* REGS16;
        internal byte* REGS8;

        private GCHandle iopHwRegsHandle;
        internal uint* IOP_HW_REGS32;

        // All 48 voices in one contiguous block, so the emitted voice loop walks them
        // with a base register and a fixed stride, and both core blocks beside it.
        // Process-lifetime, never moved.
        internal readonly Spu2VoiceState* VoiceStates =
            (Spu2VoiceState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(
                48, (nuint)sizeof(Spu2VoiceState));
        internal readonly Spu2CoreState* CoreStates =
            (Spu2CoreState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(
                2, (nuint)sizeof(Spu2CoreState));
        internal readonly Spu2RuntimeState* RuntimeState =
            (Spu2RuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(
                1, (nuint)sizeof(Spu2RuntimeState));
        internal byte* SPU_RAM8;

        private const uint SPU_RAM_MASK = 0x001FFFFF;
        private const uint SPU_ADDR_MASK = 0x000FFFFF;

        private const int CORE0_PMON = 0x0180;
        private const int CORE0_NON = 0x0184;
        private const int CORE0_VMIXL = 0x0188;
        private const int CORE0_VMIXEL = 0x018C;
        private const int CORE0_VMIXR = 0x0190;
        private const int CORE0_VMIXER = 0x0194;
        private const int CORE0_MMIX = 0x0198;
        private const int CORE0_ATTR = 0x019A;
        private const int CORE0_IRQ_ADDR = 0x019C;
        private const int CORE0_KEY_ON = 0x01A0;
        private const int CORE0_KEY_OFF = 0x01A4;
        private const int CORE0_TRANSFER_ADDR = 0x01A8;
        private const int CORE0_TRANSFER_FIFO = 0x01AC;
        private const int CORE0_AUTODMA_STAT = 0x01B0;
        private const int CORE0_ADDR_BASE = 0x01C0;
        private const int CORE0_ESA = 0x02E0;
        private const int CORE0_ENDX = 0x0340;
        private const int CORE0_STATUS = 0x0344;
        private const int CORE0_ENDS = 0x0346;

        private const int CORE1_PMON = 0x0580;
        private const int CORE1_NON = 0x0584;
        private const int CORE1_VMIXL = 0x0588;
        private const int CORE1_VMIXEL = 0x058C;
        private const int CORE1_VMIXR = 0x0590;
        private const int CORE1_VMIXER = 0x0594;
        private const int CORE1_MMIX = 0x0598;
        private const int CORE1_ATTR = 0x059A;
        private const int CORE1_IRQ_ADDR = 0x059C;
        private const int CORE1_KEY_ON = 0x05A0;
        private const int CORE1_KEY_OFF = 0x05A4;
        private const int CORE1_TRANSFER_ADDR = 0x05A8;
        private const int CORE1_TRANSFER_FIFO = 0x05AC;
        private const int CORE1_AUTODMA_STAT = 0x05B0;
        private const int CORE1_ADDR_BASE = 0x05C0;
        private const int CORE1_ESA = 0x06E0;
        private const int CORE1_ENDX = 0x0740;
        private const int CORE1_STATUS = 0x0744;
        private const int CORE1_ENDS = 0x0746;

        private const int REG_P_MVOLL = 0x0760;
        private const int REG_P_MVOLR = 0x0762;
        private const int REG_P_EVOLL = 0x0764;
        private const int REG_P_EVOLR = 0x0766;
        private const int REG_P_AVOLL = 0x0768;
        private const int REG_P_AVOLR = 0x076A;
        private const int REG_P_BVOLL = 0x076C;
        private const int REG_P_BVOLR = 0x076E;
        private const int REG_P_MVOLXL = 0x0770;
        private const int REG_P_MVOLXR = 0x0772;
        private const int CORE_EXT_STRIDE = 0x0028;

        private const int SPU2_IRQINFO = 0x07C2;
        private const int SPDIF_OUT = 0x07C0;
        private const int SPDIF_MODE = 0x07C6;
        private const int SPDIF_MEDIA = 0x07C8;
        private const int SPDIF_PROTECT = 0x07CC;
        private const ushort SPDIF_OUT_PCM = 0x0020;
        private const ushort SPDIF_OUT_BYPASS = 0x0100;
        private const ushort SPDIF_MODE_BYPASS_BITSTREAM = 0x0002;

        internal SPU2Core Core0;
        internal SPU2Core Core1;

        internal Mixer mixer = new Mixer();
        internal AudioBuffer audio = new AudioBuffer();

        private int _volume = 100;
        public int volume
        {
            get => _volume;
            set => _volume = value < 0 ? 0 : (value > 100 ? 100 : value);
        }

        internal short ApplyVolume(short sample)
        {
            int v = _volume;
            if (v >= 100) return sample;
            if (v <= 0) return 0;
            return (short)((sample * v) / 100);
        }

        // Scheduler/DMA/KON/internal state is authoritative in the unmanaged shared state block.  The
        // managed reference path sees it through these zero-copy properties; emitted x64
        // touches the exact same words directly.
        private uint keyOn0 { get => RuntimeState->KeyOn0; set => RuntimeState->KeyOn0 = value; }
        private uint keyOn1 { get => RuntimeState->KeyOn1; set => RuntimeState->KeyOn1 = value; }
        private uint keyOff0 { get => RuntimeState->KeyOff0; set => RuntimeState->KeyOff0 = value; }
        private uint keyOff1 { get => RuntimeState->KeyOff1; set => RuntimeState->KeyOff1 = value; }
        private bool admaInProgress0 { get => (RuntimeState->AdmaFlags & Spu2RuntimeState.AdmaInProgress0) != 0; set { if (value) RuntimeState->AdmaFlags |= Spu2RuntimeState.AdmaInProgress0; else RuntimeState->AdmaFlags &= ~Spu2RuntimeState.AdmaInProgress0; } }
        private bool admaInProgress1 { get => (RuntimeState->AdmaFlags & Spu2RuntimeState.AdmaInProgress1) != 0; set { if (value) RuntimeState->AdmaFlags |= Spu2RuntimeState.AdmaInProgress1; else RuntimeState->AdmaFlags &= ~Spu2RuntimeState.AdmaInProgress1; } }
        private bool dmaIrqPending0 { get => (RuntimeState->AdmaFlags & Spu2RuntimeState.DmaIrqPending0) != 0; set { if (value) RuntimeState->AdmaFlags |= Spu2RuntimeState.DmaIrqPending0; else RuntimeState->AdmaFlags &= ~Spu2RuntimeState.DmaIrqPending0; } }
        private bool dmaIrqPending1 { get => (RuntimeState->AdmaFlags & Spu2RuntimeState.DmaIrqPending1) != 0; set { if (value) RuntimeState->AdmaFlags |= Spu2RuntimeState.DmaIrqPending1; else RuntimeState->AdmaFlags &= ~Spu2RuntimeState.DmaIrqPending1; } }
        private int plainDmaCounter0 { get => RuntimeState->PlainDmaCounter0; set => RuntimeState->PlainDmaCounter0 = value; }
        private int plainDmaCounter1 { get => RuntimeState->PlainDmaCounter1; set => RuntimeState->PlainDmaCounter1 = value; }
        private uint admaPendingMadr0 { get => RuntimeState->AdmaPendingMadr0; set => RuntimeState->AdmaPendingMadr0 = value; }
        private uint admaPendingMadr1 { get => RuntimeState->AdmaPendingMadr1; set => RuntimeState->AdmaPendingMadr1 = value; }
        private uint admaPendingBytes0 { get => RuntimeState->AdmaPendingBytes0; set => RuntimeState->AdmaPendingBytes0 = value; }
        private uint admaPendingBytes1 { get => RuntimeState->AdmaPendingBytes1; set => RuntimeState->AdmaPendingBytes1 = value; }
        private uint admaInputPosWrite0 { get => RuntimeState->AdmaInputPosWrite0; set => RuntimeState->AdmaInputPosWrite0 = value; }
        private uint admaInputPosWrite1 { get => RuntimeState->AdmaInputPosWrite1; set => RuntimeState->AdmaInputPosWrite1 = value; }
        private uint admaDataTransferred0 { get => RuntimeState->AdmaDataTransferred0; set => RuntimeState->AdmaDataTransferred0 = value; }
        private uint admaDataTransferred1 { get => RuntimeState->AdmaDataTransferred1; set => RuntimeState->AdmaDataTransferred1 = value; }

        private uint spuClock { get => RuntimeState->SpuClock; set => RuntimeState->SpuClock = value; }
        private uint spuLastClock { get => RuntimeState->SpuLastClock; set => RuntimeState->SpuLastClock = value; }
        private float dcLastInL { get => RuntimeState->DcLastInL; set => RuntimeState->DcLastInL = value; }
        private float dcLastInR { get => RuntimeState->DcLastInR; set => RuntimeState->DcLastInR = value; }
        private float dcLastOutL { get => RuntimeState->DcLastOutL; set => RuntimeState->DcLastOutL = value; }
        private float dcLastOutR { get => RuntimeState->DcLastOutR; set => RuntimeState->DcLastOutR = value; }
        private uint spdifIrq { get => RuntimeState->SpdifIrq; set => RuntimeState->SpdifIrq = value; }
        private ushort spdifOut { get => RuntimeState->SpdifOut; set => RuntimeState->SpdifOut = value; }
        private ushort spdifMode { get => RuntimeState->SpdifMode; set => RuntimeState->SpdifMode = value; }
        private ushort spdifMedia { get => RuntimeState->SpdifMedia; set => RuntimeState->SpdifMedia = value; }
        private ushort spdifProtect { get => RuntimeState->SpdifProtect; set => RuntimeState->SpdifProtect = value; }
        private int playMode { get => RuntimeState->PlayMode; set => RuntimeState->PlayMode = value; }

        private const int SpuCyclesPerSample = 768;
        private const uint AdmaStartThresholdHalfwords = 0x100;
        private const int DmaCyclesPerWord = 24;

        private HWController hw;
        public SPU2(HWController HW)
        {
            hw = HW;

            instance = this;

            // Bind the managed reference mixer to the same unmanaged state consumed by x64.
            mixer.Bind(RuntimeState);

            // Pin every backing that emitted x64 addresses before building native code.
            // The native routines bake these stable process-lifetime addresses directly;
            // there is no managed pointer lookup or thunk in the hot path.
            SPU_RAM8 = (byte*)RAM.SPU2_RAM;

            regsHandle = GCHandle.Alloc(RAM.SPU2_REGS, GCHandleType.Pinned);
            REGS16 = (ushort*)regsHandle.AddrOfPinnedObject();
            REGS8 = (byte*)regsHandle.AddrOfPinnedObject();

            iopHwRegsHandle = GCHandle.Alloc(RAM.IOP_HW_REGS, GCHandleType.Pinned);
            IOP_HW_REGS32 = (uint*)iopHwRegsHandle.AddrOfPinnedObject();

            Core0 = new SPU2Core(0, this);
            Core1 = new SPU2Core(1, this);

            // Build after RAM/REGS/voice identities are stable so all native helpers can
            // use direct addresses and native->native CALLs only.
            SPU2x86.Initialize(this, SPU2Voice.GaussTable);
            InstallRegisterModule();


            Reset();
        }

        internal void SetSpu2Irq(int coreId)
        {
            int attrOff = coreId == 0 ? CORE0_ATTR : CORE1_ATTR;
            uint irqInfoBit = coreId == 0 ? 0x0004u : 0x0008u;

            if ((REGS16[attrOff >> 1] & 0x0040) == 0) return;
            if ((spdifIrq & irqInfoBit) != 0) return;

            spdifIrq |= irqInfoBit;
            REGS16[SPU2_IRQINFO >> 1] = (ushort)spdifIrq;

            if (coreId == 0) Core0.IrqPending = true;
            else Core1.IrqPending = true;

            IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.SPU2);
        }

        private void PublishPendingDmaIrqs()
        {
            bool irq0 = dmaIrqPending0;
            bool irq1 = dmaIrqPending1;
            dmaIrqPending0 = false;
            dmaIrqPending1 = false;

            if (irq0) SetSpu2Irq(0);
            if (irq1) SetSpu2Irq(1);
        }

        private void ClearPendingDmaIrq(int coreId)
        {
            if (coreId == 0) dmaIrqPending0 = false;
            else dmaIrqPending1 = false;
        }

        public void Reset()
        {
            Array.Clear(RAM.SPU2_REGS, 0, RAM.SPU2_REGS.Length);
            RAM.Bytes(RAM.SPU2_RAM, RAM.SIZE_SPU2_RAM).Clear();
            System.Runtime.InteropServices.NativeMemory.Clear(
                RuntimeState, (nuint)sizeof(Spu2RuntimeState));

            spdifIrq = 0;
            spdifOut = 0;
            spdifMode = 0;
            spdifMedia = 0;
            spdifProtect = 0;
            playMode = 0;
            spuClock = 0;
            spuLastClock = 0;
            dcLastInL = 0;
            dcLastInR = 0;
            dcLastOutL = 0;
            dcLastOutR = 0;

            keyOn0 = 0;
            keyOn1 = 0;
            keyOff0 = 0;
            keyOff1 = 0;
            admaInProgress0 = false;
            admaInProgress1 = false;
            plainDmaCounter0 = 0;
            plainDmaCounter1 = 0;
            admaPendingMadr0 = 0;
            admaPendingMadr1 = 0;
            admaPendingBytes0 = 0;
            admaPendingBytes1 = 0;
            admaDataTransferred0 = 0;
            admaDataTransferred1 = 0;
            admaInputPosWrite0 = 0x100;
            admaInputPosWrite1 = 0x100;

            for (uint i = 0; i < 0x10; i++)
            {
                WriteSpuRam8((0x2800u << 1) + i, 0x07);
                WriteSpuRam8((0xE870u << 1) + i, 0x07);
            }

            Core0.Reset();
            Core1.Reset();
            mixer.Reset();

            // Reset effects work areas occupy the final eight halfwords of each bank.
            REGS16[CORE0_ESA >> 1] = 0x000E;
            REGS16[(CORE0_ESA + 2) >> 1] = 0xFFF8;
            REGS16[0x33C >> 1] = 0x000E;
            REGS16[CORE1_ESA >> 1] = 0x000F;
            REGS16[(CORE1_ESA + 2) >> 1] = 0xFFF8;
            REGS16[0x73C >> 1] = 0x000F;

            REGS16[CORE0_VMIXL >> 1] = 0xFFFF;
            REGS16[(CORE0_VMIXL + 2) >> 1] = 0x00FF;
            REGS16[CORE0_VMIXR >> 1] = 0xFFFF;
            REGS16[(CORE0_VMIXR + 2) >> 1] = 0x00FF;
            REGS16[CORE0_VMIXEL >> 1] = 0xFFFF;
            REGS16[(CORE0_VMIXEL + 2) >> 1] = 0x00FF;
            REGS16[CORE0_VMIXER >> 1] = 0xFFFF;
            REGS16[(CORE0_VMIXER + 2) >> 1] = 0x00FF;
            REGS16[CORE0_MMIX >> 1] = 0x0FF0;
            REGS16[CORE0_STATUS >> 1] = 0x0080;
            Core0.WriteEndx(0x00FFFFFF);
            REGS16[CORE0_IRQ_ADDR >> 1] = 0x0000;
            REGS16[(CORE0_IRQ_ADDR + 2) >> 1] = 0x0800;

            REGS16[CORE1_VMIXL >> 1] = 0xFFFF;
            REGS16[(CORE1_VMIXL + 2) >> 1] = 0x00FF;
            REGS16[CORE1_VMIXR >> 1] = 0xFFFF;
            REGS16[(CORE1_VMIXR + 2) >> 1] = 0x00FF;
            REGS16[CORE1_VMIXEL >> 1] = 0xFFFF;
            REGS16[(CORE1_VMIXEL + 2) >> 1] = 0x00FF;
            REGS16[CORE1_VMIXER >> 1] = 0xFFFF;
            REGS16[(CORE1_VMIXER + 2) >> 1] = 0x00FF;
            REGS16[CORE1_MMIX >> 1] = 0x0FFC;
            REGS16[CORE1_STATUS >> 1] = 0x0080;
            Core1.WriteEndx(0x00FFFFFF);
            REGS16[CORE1_IRQ_ADDR >> 1] = 0x0000;
            REGS16[(CORE1_IRQ_ADDR + 2) >> 1] = 0x0800;

            for (int i = 0; i < 24; i++)
            {
                int b0 = CORE0_ADDR_BASE + i * 0x0C;
                int b1 = CORE1_ADDR_BASE + i * 0x0C;

                REGS16[(b0 + 0x00) >> 1] = 0x0000;
                REGS16[(b0 + 0x02) >> 1] = 0x2800;
                REGS16[(b0 + 0x04) >> 1] = 0x0000;
                REGS16[(b0 + 0x06) >> 1] = 0x2800;
                REGS16[(b0 + 0x08) >> 1] = 0x0000;
                REGS16[(b0 + 0x0A) >> 1] = 0x2801;

                REGS16[(b1 + 0x00) >> 1] = 0x0000;
                REGS16[(b1 + 0x02) >> 1] = 0x2800;
                REGS16[(b1 + 0x04) >> 1] = 0x0000;
                REGS16[(b1 + 0x06) >> 1] = 0x2800;
                REGS16[(b1 + 0x08) >> 1] = 0x0000;
                REGS16[(b1 + 0x0A) >> 1] = 0x2801;
            }

        }

        private int GetTransferAddrOffset(int coreId)
        {
            return coreId == 0 ? CORE0_TRANSFER_ADDR : CORE1_TRANSFER_ADDR;
        }

        private int GetIrqAddrOffset(int coreId)
        {
            return coreId == 0 ? CORE0_IRQ_ADDR : CORE1_IRQ_ADDR;
        }

        internal uint GetTransferAddress(int coreId)
        {
            int off = GetTransferAddrOffset(coreId);

            uint raw = ((uint)REGS16[off >> 1] << 16) |
                       REGS16[(off + 2) >> 1];

            return raw & SPU_ADDR_MASK;
        }

        internal void SetTransferAddress(int coreId, uint address)
        {
            int off = GetTransferAddrOffset(coreId);

            uint raw = address & SPU_ADDR_MASK;

            REGS16[off >> 1] = (ushort)(raw >> 16);
            REGS16[(off + 2) >> 1] = (ushort)(raw & 0xFFFF);
        }

        public void Advance(int cycles)
        {
            if (cycles == 0)
                return;

            runningNative = false;
            int newClock = (int)spuClock + cycles;
            TimeUpdate((uint)newClock);
            AdvancePlainDma((uint)cycles);
            PumpAudio();
        }

        /// <summary>
        /// The emitted side. Same sequence as Advance -- SPU2 is one processing core and
        /// the frame/mix structure does not change -- but the voice work runs through the
        /// routines built by SPU2x86 instead of the managed ones.
        /// </summary>
        public void AdvanceX86(int cycles)
        {
            if (cycles == 0)
                return;

            // One CLR -> native transition for the entire SPU2 update.  Scheduling, ADMA,
            // all generated frames, DSP/mixing, PCM queue production and plain-DMA timer
            // advancement remain in emitted x64 until RET.
            runningNative = true;
            // The register module's advance entry delivers the SPU IRQ events itself and
            // returns the DMA completions, which the IOP DMAC schedules.
            uint events = AdvanceFullX86(cycles);
            if ((events & Spu2RuntimeState.EventDma4Complete) != 0) ScheduleDmaComplete(4);
            if ((events & Spu2RuntimeState.EventDma7Complete) != 0) ScheduleDmaComplete(7);
            PumpAudio();
        }

        private void AdvancePlainDma(uint cycles)
        {
            if (plainDmaCounter0 > 0)
            {
                plainDmaCounter0 -= (int)Math.Min(cycles, (uint)plainDmaCounter0);
                if (plainDmaCounter0 <= 0)
                    FinishPlainDma(0);
            }

            if (plainDmaCounter1 > 0)
            {
                plainDmaCounter1 -= (int)Math.Min(cycles, (uint)plainDmaCounter1);
                if (plainDmaCounter1 <= 0)
                    FinishPlainDma(1);
            }
        }

        private void FinishPlainDma(int coreId)
        {
            uint dmaBase = coreId == 0 ? 0x0C0u : 0x500u;
            RAM.IOP_HW_REGS[dmaBase >> 2] = RAM.IOP_HW_REGS[(dmaBase + 0x0Cu) >> 2];
            PublishPendingDmaIrqs();
            EndSpuDma(coreId == 0 ? Core0 : Core1);
            ScheduleDmaComplete(coreId == 0 ? 4 : 7);
        }

        private void TimeUpdate(uint currentClock)
        {
            uint dClocks = currentClock - spuLastClock;

            if (dClocks > unchecked((uint)-15))
                return;

            const uint sanityInterval = 4800;
            const uint maxDelta = (uint)SpuCyclesPerSample * sanityInterval;
            if (dClocks > maxDelta)
            {
                dClocks = maxDelta;
                spuLastClock = currentClock - dClocks;
            }

            while (dClocks >= SpuCyclesPerSample)
            {
                dClocks -= SpuCyclesPerSample;
                spuLastClock += SpuCyclesPerSample;
                GenerateAudioFrame();
            }

            spuClock = currentClock;
        }

        private void ScheduleDmaComplete(int dmaChannel)
        {
            // SPU2 only announces completion. IOP DMAC owns the atomic delay,
            // CHCR clear, DICR/DICR2 latch, and IRQ delivery in one place.
            Dmac_IOP.ScheduleCompleteStatic(dmaChannel, dmaChannel == 4 ? Dmac_IOP.SPU2_CORE0_COMPLETION_DELAY_TICKS : Dmac_IOP.SPU2_CORE1_COMPLETION_DELAY_TICKS);
        }

        public void GenerateAudioFrame()
        {

            if (!runningNative)
            {
                if (keyOff0 != 0) { StopVoices(Core0, keyOff0); keyOff0 = 0; }
                if (keyOn0 != 0) { StartVoices(Core0, keyOn0); keyOn0 = 0; }
                if (keyOff1 != 0) { StopVoices(Core1, keyOff1); keyOff1 = 0; }
                if (keyOn1 != 0) { StartVoices(Core1, keyOn1); keyOn1 = 0; }
            }

            short adma0L, adma0R, adma1L, adma1R;
            short cddaL = 0;
            short cddaR = 0;

            GetAdmaSample(0, playMode, out adma0L, out adma0R);
            if ((playMode & 8) != 0)
            {
                adma1L = 0;
                adma1R = 0;
                GetAdmaSampleHiFi(1, out cddaL, out cddaR);
            }
            else
            {
                GetAdmaSample(1, playMode, out adma1L, out adma1R);
            }

            mixer.Mix(Core0, Core1, adma0L, adma0R, adma1L, adma1R, playMode, cddaL, cddaR);
            if (runningNative)
                ConsumeX86Events();

            audio.Push(mixer.Left, mixer.Right);
        }

        private void ConsumeX86Events() => ConsumeX86Events(RuntimeState->EventFlags);

        // Cold post-return boundary only. Native code never CALLs this method. IRQ/DMAC
        // delivery is intentionally kept outside the emitted slab because those owners are
        // managed subsystems; normal AdvanceX86 calls with no event execute zero helpers.
        private void ConsumeX86Events(uint events)
        {
            if (events == 0) return;
            RuntimeState->EventFlags &= ~events;
            if ((events & Spu2RuntimeState.EventSpuIrq0) != 0) SetSpu2Irq(0);
            if ((events & Spu2RuntimeState.EventSpuIrq1) != 0) SetSpu2Irq(1);
            uint dmaEvents = events & (Spu2RuntimeState.EventDma4Complete | Spu2RuntimeState.EventDma7Complete);
            if (dmaEvents != 0)
                PublishPendingDmaIrqs();
            if ((dmaEvents & Spu2RuntimeState.EventDma4Complete) != 0) ScheduleDmaComplete(4);
            if ((dmaEvents & Spu2RuntimeState.EventDma7Complete) != 0) ScheduleDmaComplete(7);
        }

        private static void StartVoices(SPU2Core core, uint value)
        {
            for (int v = 0; v < SPU2Core.VoiceCount; v++)
            {
                if ((value & (1u << v)) == 0)
                    continue;

                core.ClearEndxBit(v);
                core.Voices[v].KeyOnVoice();
            }
        }

        private static void StopVoices(SPU2Core core, uint value)
        {
            for (int v = 0; v < SPU2Core.VoiceCount; v++)
            {
                if ((value & (1u << v)) == 0)
                    continue;

                core.Voices[v].KeyOffVoice();
            }
        }

        private static short ApplyDcFilter(short sample, ref float lastIn, ref float lastOut)
        {
            float input = sample;
            float output = input - lastIn + (lastOut * 0.995f);
            lastIn = input;
            lastOut = output;

            if (output > short.MaxValue)
                return short.MaxValue;

            if (output < short.MinValue)
                return short.MinValue;

            return (short)output;
        }

        // Native SPU2 emitters write into the original pinned PCM ring. The host's
        // AudioSystem is the only WASAPI owner; no second output device is created.
        public void PumpAudio()
        {
            while (audio.TryPopStereo(out short left, out short right))
                GameConsole.Audio.Push(ApplyVolume(left), ApplyVolume(right));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;


            if (regsHandle.IsAllocated)
                regsHandle.Free();

            if (iopHwRegsHandle.IsAllocated)
                iopHwRegsHandle.Free();

            audio.Dispose();

            System.Runtime.InteropServices.NativeMemory.Free(VoiceStates);
            System.Runtime.InteropServices.NativeMemory.Free(CoreStates);
            System.Runtime.InteropServices.NativeMemory.Free(RuntimeState);
        }

    }
}
