using PX86.PS1Emulator.Memory;
using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SPU : IDisposable
    {
        private readonly ushort[] fifo = new ushort[32];
        private int fifoCount, transferAddress, captureAddress;
        private long sampleCycles, transferCycles;
        private uint keyOn, keyOff;
        internal ulong KeyOnCount, KeyOffCount;
        private readonly Voice[] voices = new Voice[24];
        // One sweep counter for each voice side and each main volume side.
        private readonly int[] volumeCounters = new int[50];
        private int noiseTimer;
        private ushort noiseLevel;

        private GCHandle regsHandle;
        private GCHandle ramHandle;
        private GCHandle voiceHandle;
        private uint* HW_REGS32;
        private ushort* SPU_RAM16;
        private Voice* VoiceStates;

        public void Init()
        {
            regsHandle = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
            ramHandle = GCHandle.Alloc(RAM.SPU_RAM, GCHandleType.Pinned);
            voiceHandle = GCHandle.Alloc(voices, GCHandleType.Pinned);
            HW_REGS32 = (uint*)regsHandle.AddrOfPinnedObject();
            SPU_RAM16 = (ushort*)ramHandle.AddrOfPinnedObject();
            VoiceStates = (Voice*)voiceHandle.AddrOfPinnedObject();
        }

        public void Dispose()
        {
            voiceHandle.Free();
            ramHandle.Free();
            regsHandle.Free();
            VoiceStates = null;
            SPU_RAM16 = null;
            HW_REGS32 = null;
        }

        public bool DMAWriteReady => (HW_REGS32[0xDA8 >> 2] & 0x00300000) == 0x00200000;
        public bool DMAReadReady => (HW_REGS32[0xDA8 >> 2] & 0x00300000) == 0x00300000;

        public void Reset()
        {
            Array.Clear(RAM.SPU_RAM);
            Array.Clear(voices);
            Array.Clear(volumeCounters);
            noiseTimer = 0;
            noiseLevel = 0;
            for (int i = 0; i < voices.Length; i++) voices[i].Sample = 28;
            Array.Clear(reverbHistory);
            reverbOffset = reverbPosition = reverbChannel = 0;
            Array.Clear(fifo);
            fifoCount = transferAddress = captureAddress = 0;
            sampleCycles = transferCycles = 0;
            keyOn = keyOff = 0;
            KeyOnCount = KeyOffCount = 0;
            HW_REGS32[0xD9C >> 2] = 0xFFFFFF;
        }

        public void Write(uint address, ushort value, ushort* regs)
        {
            switch (address)
            {
                case >= 0xC0E and <= 0xD7E when (address & 15) == 14:
                {
                    int index = (int)((address - 0xC00) >> 4);
                    Voice* voice = VoiceStates + index;
                    if (((voice->Flags & FirstBlock) == 0 ||
                        ((voice->Flags & BlockDecoded) != 0 && voice->Sample >= 28)) &&
                        (keyOn & (1u << index)) == 0)
                        voice->Flags |= RepeatLocked;
                    break;
                }
                case 0xD88:
                    keyOn |= value;
                    break;
                case 0xD8A:
                    keyOn |= (uint)(value & 0xFF) << 16;
                    break;
                case 0xD8C:
                    keyOff |= value;
                    break;
                case 0xD8E:
                    keyOff |= (uint)(value & 0xFF) << 16;
                    break;
                case 0xD9C:
                case 0xD9E:
                case 0xDAE:
                    return; // Read-only status registers.
                case 0xDA2:
                    reverbOffset = 0;
                    break;
                case 0xDA4:
                    regs[address >> 1] = value;
                    CheckAddressIRQ(regs);
                    return;
                case 0xDA6:
                    transferAddress = value << 3;
                    regs[address >> 1] = value;
                    if ((regs[0xDAA >> 1] & 0x8040) == 0x8040 &&
                        (regs[0xDAE >> 1] & 0x40) == 0 && value == regs[0xDA4 >> 1])
                    {
                        regs[0xDAE >> 1] |= 0x40;
                        HW_REGS32[0x70 >> 2] |= 0x200;
                    }
                    return;
                case 0xDA8:
                    if (fifoCount < 32)
                        fifo[fifoCount++] = value;
                    break;
                case 0xDAA:
                    ushort previous = regs[address >> 1];
                    regs[address >> 1] = value;
                    if ((value & 0x8040) != 0x8040)
                        regs[0xDAE >> 1] &= 0xFFBF;
                    else if ((previous & 0x8040) != 0x8040)
                        CheckAddressIRQ(regs);
                    return;
            }

            regs[address >> 1] = value;
        }

        // Programming IRQA or enabling IRQ while a block is already being
        // decoded must not lose the address match until the next ADPCM block.
        private void CheckAddressIRQ(ushort* regs)
        {
            if ((regs[0xDAA >> 1] & 0x8040) != 0x8040 || (regs[0xDAE >> 1] & 0x40) != 0)
                return;
            int target = regs[0xDA4 >> 1] << 3;
            bool match = transferAddress == target;
            for (int i = 0; i < 24 && !match; i++)
            {
                Voice* v = VoiceStates + i;
                if (v->Sample >= 28 || (keyOn & (1u << i)) != 0)
                    continue;
                // Address points to the next block, not the cached one.
                // Sample < 28 also identifies an in-flight block in old saves.
                int block = (v->Address - 16) & 0x7FFFF;
                match = target == block || target == ((block + 8) & 0x7FFFF);
            }
            if (match)
            {
                regs[0xDAE >> 1] |= 0x40;
                HW_REGS32[0x70 >> 2] |= 0x200;
            }
        }

        public void WriteDMA(uint value)
        {
            SPU_RAM16[transferAddress >> 1] = (ushort)value;
            SPU_RAM16[((transferAddress + 2) & 0x7FFFF) >> 1] = (ushort)(value >> 16);

            if ((HW_REGS32[0xDA8 >> 2] & 0x80400000) == 0x80400000 && (HW_REGS32[0xDAC >> 2] & 0x00400000) == 0 && (transferAddress >> 3) == (HW_REGS32[0xDA4 >> 2] & 0xFFFF))
            {
                HW_REGS32[0xDAC >> 2] |= 0x00400000;
                HW_REGS32[0x70 >> 2] |= 0x200;
            }
            transferAddress = (transferAddress + 4) & 0x7FFFF;
        }

        public uint ReadDMA()
        {
            uint value = (uint)SPU_RAM16[transferAddress >> 1] | ((uint)SPU_RAM16[((transferAddress + 2) & 0x7FFFF) >> 1] << 16);

            if ((HW_REGS32[0xDA8 >> 2] & 0x80400000) == 0x80400000 && (HW_REGS32[0xDAC >> 2] & 0x00400000) == 0 && (transferAddress >> 3) == (HW_REGS32[0xDA4 >> 2] & 0xFFFF))
            {
                HW_REGS32[0xDAC >> 2] |= 0x00400000;
                HW_REGS32[0x70 >> 2] |= 0x200;
            }
            transferAddress = (transferAddress + 4) & 0x7FFFF;
            return value;
        }

        public void Advance(long cycles, CDROM cdrom)
        {
            uint* hw = HW_REGS32;
            ushort* ram = SPU_RAM16;
            Voice* voice = VoiceStates;
            ushort* regs = (ushort*)hw;
            ushort control = regs[0xDAA >> 1];
            int mode = (control >> 4) & 3;

            //------------------------------------------------------------------- Manual sound RAM transfers
            if (mode == 1 && fifoCount != 0)
            {
                transferCycles += cycles;
                int transferred = Math.Min(fifoCount, (int)(transferCycles / 16));
                transferCycles -= transferred * 16;

                for (int i = 0; i < transferred; i++)
                {
                    ram[transferAddress >> 1] = fifo[i];
                    if ((control & 0x8040) == 0x8040 && (regs[0xDAE >> 1] & 0x40) == 0 && (transferAddress >> 3) == regs[0xDA4 >> 1])
                    {
                        regs[0xDAE >> 1] |= 0x40;
                        hw[0x70 >> 2] |= 0x200;
                    }
                    transferAddress = (transferAddress + 2) & 0x7FFFF;
                }

                fifoCount -= transferred;
                for (int i = 0; i < fifoCount; i++)
                    fifo[i] = fifo[i + transferred];
            }
            else
                transferCycles = 0;

            //------------------------------------------------------------------- Status register
            regs[0xDAE >> 1] = (ushort)((regs[0xDAE >> 1] & 0x40) | (control & 0x3F) |
                (mode == 2 ? 0x180 : mode == 3 ? 0x280 : 0) |
                (mode == 1 && fifoCount != 0 ? 0x400 : 0) | ((captureAddress & 0x200) << 2));

            //------------------------------------------------------------------- 44.1 kHz voice mixer
            sampleCycles += cycles;
            while (sampleCycles >= 768)
            {
                sampleCycles -= 768;
                cdrom.ReadXASample(out int cdLeft, out int cdRight);
                Mix(regs, ram, voice, cdLeft, cdRight);
            }
        }
    }
}
