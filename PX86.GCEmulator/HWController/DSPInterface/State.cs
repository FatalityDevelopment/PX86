using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        // ARAM (16 MiB), CPU ports (64 bytes), DSP ports (512 bytes), then
        // the pending ARAM burst, accelerator stop latch and audio DMA state.
        public const int ARAMStateOffset = (int)RAM.SIZE_ARAM + 0x40 + 0x200;
        public const int AudioStateOffset = ARAMStateOffset + 32;
        public const int SavedStateSize = AudioStateOffset + 24;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            new Span<byte>(RAM.ARAM, (int)RAM.SIZE_ARAM).CopyTo(data);
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(MAIL_TO_DSP, 0x40 / 4)).CopyTo(data.AsSpan((int)RAM.SIZE_ARAM));
            MemoryMarshal.AsBytes(RAM.DSP_HW_REGS.AsSpan()).CopyTo(data.AsSpan((int)RAM.SIZE_ARAM + 0x40));
            Span<byte> transfer = data.AsSpan(ARAMStateOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(transfer, ARAMRemainingCycles);
            BinaryPrimitives.WriteUInt32LittleEndian(transfer[8..], ARAMMainAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(transfer[12..], ARAMAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(transfer[16..], ARAMCount);
            BinaryPrimitives.WriteUInt32LittleEndian(transfer[20..], ARAMDirection);
            BinaryPrimitives.WriteUInt32LittleEndian(transfer[24..], ARAMMode);
            transfer[28] = AcceleratorStopped;
            Span<byte> audio = data.AsSpan(AudioStateOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(audio, AudioCycles);
            BinaryPrimitives.WriteUInt64LittleEndian(audio[8..], AudioStartCycles);
            BinaryPrimitives.WriteUInt32LittleEndian(audio[16..], AudioAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(audio[20..], AudioBlocks);
            return data;
        }

        public static void LoadState(byte[] data)
        {
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid DSP interface state size.");
            ReadOnlySpan<byte> transfer = data.AsSpan(ARAMStateOffset);
            ulong remaining = BinaryPrimitives.ReadUInt64LittleEndian(transfer);
            uint main = BinaryPrimitives.ReadUInt32LittleEndian(transfer[8..]);
            uint aram = BinaryPrimitives.ReadUInt32LittleEndian(transfer[12..]);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(transfer[16..]);
            uint direction = BinaryPrimitives.ReadUInt32LittleEndian(transfer[20..]);
            uint mode = BinaryPrimitives.ReadUInt32LittleEndian(transfer[24..]);
            uint savedControl = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)RAM.SIZE_ARAM + 8));
            if (remaining > 246 || (remaining != 0) != (count != 0) ||
                (remaining != 0) != ((savedControl & 0x200) != 0) ||
                ((main | aram | count) & ~0x03FFFFE0u) != 0 ||
                (ulong)main + count > RAM.SIZE_MAIN_RAM ||
                (direction & ~0x80000000u) != 0 || mode > 15)
                throw new InvalidDataException("Invalid ARAM DMA state.");
            ReadOnlySpan<ushort> ports = MemoryMarshal.Cast<byte, ushort>(data.AsSpan((int)RAM.SIZE_ARAM + 0x40, 0x200));
            if (transfer[28] > 1 || (ports[ACSAH] & 0xC000) != 0 || (ports[ACEAH] & 0xC000) != 0 ||
                (ports[ACCAH] & 0x4000) != 0 || ports[PRED_SCALE] > 0x7F || ports[AMDM] > 1)
                throw new InvalidDataException("Invalid DSP accelerator state.");
            ReadOnlySpan<byte> audio = data.AsSpan(AudioStateOffset);
            ulong audioCycles = BinaryPrimitives.ReadUInt64LittleEndian(audio);
            ulong audioStart = BinaryPrimitives.ReadUInt64LittleEndian(audio[8..]);
            uint audioAddress = BinaryPrimitives.ReadUInt32LittleEndian(audio[16..]);
            uint audioBlocks = BinaryPrimitives.ReadUInt32LittleEndian(audio[20..]);
            uint audioControl = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)RAM.SIZE_ARAM + 0x34));
            uint audioSource = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)RAM.SIZE_ARAM + 0x30));
            if (audioCycles >= 15174UL * 8 || audioStart > 200 ||
                ((audioAddress | audioSource) & ~0x03FFFFE0u) != 0 || audioBlocks > 0x7FFF || audioControl > 0xFFFF ||
                ((audioControl & 0x8000) == 0 && (audioCycles != 0 || audioStart != 0)))
                throw new InvalidDataException("Invalid DSP audio DMA state.");
            data.AsSpan(0, (int)RAM.SIZE_ARAM).CopyTo(new Span<byte>(RAM.ARAM, (int)RAM.SIZE_ARAM));
            data.AsSpan((int)RAM.SIZE_ARAM, 0x40).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(MAIL_TO_DSP, 0x40 / 4)));
            data.AsSpan((int)RAM.SIZE_ARAM + 0x40, 0x200).CopyTo(MemoryMarshal.AsBytes(RAM.DSP_HW_REGS.AsSpan()));
            ARAMRemainingCycles = remaining;
            ARAMMainAddress = main;
            ARAMAddress = aram;
            ARAMCount = count;
            ARAMDirection = direction;
            ARAMMode = mode;
            AcceleratorStopped = transfer[28];
            AudioCycles = audioCycles;
            AudioStartCycles = audioStart;
            AudioAddress = audioAddress;
            AudioBlocks = audioBlocks;
            LastError = string.Empty;
            uint control = RAM.HW_REGS[CONTROL];
            if (((control >> 1) & control & 0xA8) != 0)
                PI.SetInterrupt(PI.IRQ.DSP);
            else
                PI.ClearInterrupt(PI.IRQ.DSP);
        }
    }
}
