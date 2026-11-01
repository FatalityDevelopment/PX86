using PX86;
using System;

namespace PX86.PS2Emulator.HWController.Mpeg2
{
    // MPEG2 macroblock decoder used by the IPU BDEC/IDEC commands, plus the CSC/PACK
    // colour-space and packing commands that share its macroblock staging.
    // Decodes the 6 blocks of a 4:2:0 macroblock (Y0 Y1 Y2 Y3 Cb Cr) from the shared
    // bitstream reader, inverse-quantises, runs the IDCT, and packs the result as a
    // 16-bit macroblock (256 Y + 64 Cb + 64 Cr = 384 samples) into the output FIFO.
    //
    // Dequant/scan/VLC selection follow the picture options latched in IPU_CTRL
    // (picture type, intra-DC precision, intra-VLC format, q-scale-type, alt scan).
    internal sealed unsafe partial class Mpeg2Decoder
    {
        private readonly IPUState* s;
        private readonly Mpeg2BitReader r;
        private readonly Registers regs;
        private readonly System.Func<ulong, ulong, bool> pushOutput;

        private const int StagingCapacity = IPUState.StagingQwords;
        private int stagingHead { get => s->StagingHead; set => s->StagingHead = value; }
        private int stagingCount { get => s->StagingCount; set => s->StagingCount = value; }

        private bool commandEmitting { get => s->CommandEmitting != 0; set => s->CommandEmitting = value ? (byte)1 : (byte)0; }
        public bool OutputStalled { get => s->OutputStalled != 0; private set => s->OutputStalled = value ? (byte)1 : (byte)0; }
        public bool InputStalled { get => s->InputStalled != 0; private set => s->InputStalled = value ? (byte)1 : (byte)0; }
        public bool Stalled => OutputStalled || InputStalled;
        public int LastCodedBlockPattern { get => s->LastCodedBlockPattern; private set => s->LastCodedBlockPattern = value; }

        private Span<byte> intraMatrix => new Span<byte>(s->IntraMatrix, 64);
        private Span<byte> nonIntraMatrix => new Span<byte>(s->NonIntraMatrix, 64);

        private int cscM { get => s->CscM; set => s->CscM = value; }
        private int cscMbc { get => s->CscMbc; set => s->CscMbc = value; }
        private bool cscRgb16 { get => s->CscRgb16 != 0; set => s->CscRgb16 = value ? (byte)1 : (byte)0; }
        private bool cscDither { get => s->CscDither != 0; set => s->CscDither = value ? (byte)1 : (byte)0; }
        private bool cscActive { get => s->CscActive != 0; set => s->CscActive = value ? (byte)1 : (byte)0; }
        private int cscInputIndex { get => s->CscInputIndex; set => s->CscInputIndex = value; }

        private bool packActive { get => s->PackActive != 0; set => s->PackActive = value ? (byte)1 : (byte)0; }
        private int packM { get => s->PackM; set => s->PackM = value; }
        private int packMbc { get => s->PackMbc; set => s->PackMbc = value; }
        private int packInputIndex { get => s->PackInputIndex; set => s->PackInputIndex = value; }
        private Span<ushort> packPixels => new Span<ushort>(s->PackPixels, 256);

        private enum IdecPhase { Start, Macroblock, Output, AddressIncrement }
        private IdecPhase idecPhase { get => (IdecPhase)s->IdecPhase; set => s->IdecPhase = (int)value; }
        private int idecQscale { get => s->IdecQscale; set => s->IdecQscale = value; }

        private int th0 { get => s->Th0; set => s->Th0 = value; }
        private int th1 { get => s->Th1; set => s->Th1 = value; }
        private Span<int> dcPred => new Span<int>(s->DcPred, 3);
        private Span<int> block => new Span<int>(s->Block, 64);
        private Span<short> mb => new Span<short>(s->Macroblock, 384);
        private Span<uint> px => new Span<uint>(s->Pixels, 256);
        private Span<ushort> p16 => new Span<ushort>(s->Pixels16, 256);
        private Span<int> vqR => new Span<int>(s->VqR, 16);
        private Span<int> vqG => new Span<int>(s->VqG, 16);
        private Span<int> vqB => new Span<int>(s->VqB, 16);

        // q_scale_type == 1 non-linear quantiser-scale table (ISO Table 7-6).
        private static readonly int[] NonLinearQscale =
        {
             0,  1,  2,  3,  4,  5,  6,  7,
             8, 10, 12, 14, 16, 18, 20, 22,
            24, 28, 32, 36, 40, 44, 48, 52,
            56, 64, 72, 80, 88, 96, 104, 112
        };

        public bool FbConsumed { get => s->FbConsumed != 0; set => s->FbConsumed = value ? (byte)1 : (byte)0; }

        public Mpeg2Decoder(IPUState* state, Mpeg2BitReader reader, Registers registers, System.Func<ulong, ulong, bool> pushOutput)
        {
            s = state;
            r = reader;
            regs = registers;
            this.pushOutput = pushOutput;
            for (int i = 0; i < 64; i++) intraMatrix[i] = Mpeg2Tables.DefaultIntraQuant[Mpeg2Tables.ZigZagScan[i]];
            for (int i = 0; i < 64; i++) nonIntraMatrix[i] = 16;
        }

        // SETIQ delivers a matrix in zig-zag scan order; keep it exactly as transmitted.
        public void SetIntraMatrixScan(ReadOnlySpan<byte> scan64) => StoreMatrix(intraMatrix, scan64);
        public void SetNonIntraMatrixScan(ReadOnlySpan<byte> scan64) => StoreMatrix(nonIntraMatrix, scan64);

        // SETVQ's 16-entry colour lookup table, packed RGB16 (r:5 g:5 b:5 a:1) per entry.
        // Split components live in the canonical state so both backends reuse them.
        public void SetVqClut(ReadOnlySpan<uint> entries)
        {
            for (int i = 0; i < 16; i++)
            {
                // SETVQ's reader hands back each 16-bit entry MSB-first, i.e. the first
                // bitstream byte in the HIGH half. Hardware lays those two bytes down in
                // memory in stream order and then reads the entry little-endian, so the
                // first byte is the LOW half and carries r. Swap before unpacking.
                uint e = entries[i];
                e = ((e >> 8) & 0xFFu) | ((e & 0xFFu) << 8);
                vqR[i] = (int)(e & 0x1Fu);
                vqG[i] = (int)((e >> 5) & 0x1Fu);
                vqB[i] = (int)((e >> 10) & 0x1Fu);
            }
        }

        private static void StoreMatrix(Span<byte> matrix, ReadOnlySpan<byte> scan64)
        {
            for (int i = 0; i < 64; i++)
                matrix[i] = scan64[i];
        }

        // SETTH thresholds: TH0 = bits 0-8, TH1 = bits 16-24 of the command.
        public void SetThreshold(uint command)
        {
            th0 = (int)(command & 0x1FFu);
            th1 = (int)((command >> 16) & 0x1FFu);
        }

        // Output alpha per the IPU threshold rule: a pixel darker than TH0 on every
        // channel is fully transparent, between TH0 and TH1 is half (0x40), otherwise
        // opaque (0x80 = PS2 "1.0"). Defaults (TH0=TH1=0) make everything opaque.
        private int ThresholdAlpha(int r, int g, int b)
        {
            if (r < th0 && g < th0 && b < th0) return 0x00;
            if (r < th1 && g < th1 && b < th1) return 0x40;
            return 0x80;
        }

        public void ResetDcPredictors()
        {
            int reset = 1 << (7 + regs.IntraDcPrecision); // 128/256/512/1024
            dcPred[0] = dcPred[1] = dcPred[2] = reset;
        }

        private int QScale(int qsc) => regs.QScaleType ? NonLinearQscale[qsc & 0x1F] : ((qsc & 0x1F) << 1);

    }
}
