using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    // Behavioural view over the canonical blittable IPUState. This class owns no
    // architectural storage; managed and x86 paths therefore observe/mutate the same bits.
    internal sealed unsafe class Registers
    {
        public const uint CMD = 0x2000;
        public const uint CTRL = 0x2010;
        public const uint BP = 0x2020;
        public const uint TOP = 0x2030;

        private const uint CTRL_BUSY = 1u << 31;
        private const uint CTRL_RST = 1u << 30;
        private const uint CTRL_ECD = 1u << 14;
        private const uint CTRL_SCD = 1u << 15;
        private const uint CTRL_OPTION_MASK = 0x07F30000u;

        private readonly IPUState* s;

        public Registers(IPUState* state) => s = state;

        public uint Command => s->Command;
        public uint Control => s->Control;
        public uint BitPointer => s->BitPointer;
        public uint Top => s->Top;
        public bool Busy => s->Busy != 0;
        public bool Error => s->Error != 0;
        public bool CmdBusy => s->CmdBusy != 0;
        public bool TopBusy => s->TopBusy != 0;
        public byte LastCommandCode => (byte)(s->Command >> 28);

        public int PictureType => (int)((s->ControlOptions >> 24) & 0x7u);
        public int IntraDcPrecision => (int)((s->ControlOptions >> 16) & 0x3u);
        public bool AlternateScan => (s->ControlOptions & (1u << 20)) != 0;
        public bool IntraVlcFormat => (s->ControlOptions & (1u << 21)) != 0;
        public bool QScaleType => (s->ControlOptions & (1u << 22)) != 0;
        public bool Mpeg1 => (s->ControlOptions & (1u << 23)) != 0;

        public void SetTopBusy() => s->TopBusy = 1;

        public void SetDataBusy()
        {
            s->CmdBusy = 1;
            s->TopBusy = 1;
        }

        public void ClearDecodeBusy()
        {
            s->CmdBusy = 0;
            s->TopBusy = 0;
        }

        public void Reset() => Reset(preserveOptions: false);

        public void Reset(bool preserveOptions)
        {
            s->Command = 0;
            s->Control = 0;
            s->BitPointer = 0;
            s->Top = 0;
            if (!preserveOptions)
                s->ControlOptions = 0;
            s->CodedBlockPattern = 0;
            s->StartCodeDetected = 0;
            s->Busy = 0;
            s->Error = 0;
            s->CmdBusy = 0;
            s->TopBusy = 0;
            CommitControl(0, 0);
        }

        public uint Read(uint offset, int inputFifoCount, int outputFifoCount)
        {
            switch (offset & 0xFFFFu)
            {
                case CMD: return s->Command;
                case CTRL:
                    CommitControl(inputFifoCount, outputFifoCount);
                    return s->Control;
                case BP: return s->BitPointer;
                case TOP: return s->Top;
                default: return 0;
            }
        }

        public void WriteControl(uint value, int inputFifoCount, int outputFifoCount)
        {
            if ((value & CTRL_RST) != 0)
            {
                s->Error = 0;
                s->Busy = 0;
            }

            s->ControlOptions = value & CTRL_OPTION_MASK;
            if (((s->ControlOptions >> 16) & 0x3u) == 0x3u)
                s->ControlOptions = (s->ControlOptions & ~0x30000u) | 0x10000u;
            CommitControl(inputFifoCount, outputFifoCount);
        }

        public void LatchCommand(uint value)
        {
            s->Busy = 1;
            s->Error = 0;
            s->StartCodeDetected = 0;
        }

        public void SetCommandResult(uint data) => s->Command = data;

        public void SetPictureType(int pictureType)
        {
            s->ControlOptions = (s->ControlOptions & ~(7u << 24)) | (((uint)pictureType & 7u) << 24);
        }

        public void SetBusy(bool busy) => s->Busy = busy ? (byte)1 : (byte)0;

        public void SetError(bool error)
        {
            // ECD is decode status, not a command-complete signal. BUSY is owned by
            // command completion/reset paths only.
            s->Error = error ? (byte)1 : (byte)0;
        }

        public void SetBitPointer(uint bits) => s->BitPointer = bits & 0x7Fu;
        public void SetTop(uint top) => s->Top = top;
        public void SetCodedBlockPattern(uint cbp) => s->CodedBlockPattern = cbp & 0x3Fu;
        public void SetStartCodeDetected(bool detected) => s->StartCodeDetected = detected ? (byte)1 : (byte)0;

        public void SetDecodeOptions(int pictureType, int intraDcPrecision, bool alternateScan, bool intraVlcFormat, bool qScaleType, bool mpeg1)
        {
            uint opts = 0;
            opts |= ((uint)intraDcPrecision & 0x3u) << 16;
            if (alternateScan) opts |= 1u << 20;
            if (intraVlcFormat) opts |= 1u << 21;
            if (qScaleType) opts |= 1u << 22;
            if (mpeg1) opts |= 1u << 23;
            opts |= ((uint)pictureType & 0x7u) << 24;
            s->ControlOptions = opts;
        }

        public void CommitControl(int inputFifoCount, int outputFifoCount)
        {
            uint ifc = (uint)Math.Clamp(inputFifoCount, 0, 0xF) & 0xFu;
            uint ofc = (uint)Math.Clamp(outputFifoCount, 0, 0xF) & 0xFu;
            uint value = ifc | (ofc << 4) | ((s->CodedBlockPattern & 0x3Fu) << 8) | s->ControlOptions;
            if (s->StartCodeDetected != 0) value |= CTRL_SCD;
            if (s->Error != 0) value |= CTRL_ECD;
            if (s->Busy != 0) value |= CTRL_BUSY;
            s->Control = value;
        }
    }
}
