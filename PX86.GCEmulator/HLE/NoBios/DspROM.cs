using System.Globalization;

namespace PX86.GCEmulator.HLE.NoBios
{
    // The replacement for the DSP's instruction ROM and coefficient ROM. Game programs jump and
    // call to fixed addresses in the instruction ROM, so the routines sit at those addresses:
    //   8000  start: take a program from the CPU by mail, load it and run it
    //   80B5  load a program (and its data) from main memory and run it
    //   80E7  mix 32 samples into two buffers at a fixed volume
    //   81F9  the same into one buffer
    //   8282  mix 32 samples into two buffers with a volume ramp
    //   845D  the same into one buffer
    // Every other address returns to its caller.
    internal static class DspROM
    {
        private const ushort Origin = 0x8000;

        private const string Program = """
            .org 0x8000
                SET16
                CLR15
                M2
                LRI CR, 0xFF
                LRI WR0, 0xFFFF
                LRI WR1, 0xFFFF
                LRI WR2, 0xFFFF
                LRI WR3, 0xFFFF
                LRI AX0L, 0
                LRI AX0H, 0
                LRI AX1L, 0
                LRI AX1H, 0
            ready:
                LR AC0M, 0xFFFC
                ANDF AC0, 0x8000
                JMP LNZ, ready
                SI 0xFFFC, 0x8071
                SI 0xFFFD, 0xFEED
            command:                            ; a command mail, then its value
                CALL mail
                MRR AC1M, AC0L
                CALL mail
                XORI AC1, 0xA001
                ANDF AC1, 0xFFFF
                JMP LZ, program_source
                XORI AC1, 0x6003                ; C002
                ANDF AC1, 0xFFFF
                JMP LZ, program_target
                XORI AC1, 0x6000                ; A002
                ANDF AC1, 0xFFFF
                JMP LZ, program_length
                XORI AC1, 0x1000                ; B002
                ANDF AC1, 0xFFFF
                JMP LZ, data_length
                XORI AC1, 0x0003                ; B001
                ANDF AC1, 0xFFFF
                JMP LZ, data_source
                XORI AC1, 0x7000                ; C001
                ANDF AC1, 0xFFFF
                JMP LZ, data_target
                XORI AC1, 0x1000                ; D001
                ANDF AC1, 0xFFFF
                JMP LNZ, command
                MRR AR0, AC0L
                JMP load
            program_source:
                MRR IX0, AC0M
                MRR IX1, AC0L
                JMP command
            program_target:
                MRR IX2, AC0L
                JMP command
            program_length:
                MRR IX3, AC0L
                JMP command
            data_source:
                MRR AX0H, AC0M
                MRR AX0L, AC0L
                JMP command
            data_target:
                MRR AX1H, AC0L
                JMP command
            data_length:
                MRR AX1L, AC0L
                JMP command

            ; IX0:IX1 -> program memory IX2, IX3 bytes; AX0H:AX0L -> data memory AX1H, AX1L bytes;
            ; run at AR0.
            .org 0x80B5
            load:
                CALL transferred
                MRR AC0M, AX1L
                ANDF AC0, 0xFFFF
                JMP LZ, load_program
                SI 0xFFC9, 0
                SR 0xFFCE, AX0H
                SR 0xFFCF, AX0L
                SR 0xFFCD, AX1H
                SR 0xFFCB, AX1L
                CALL transferred
            load_program:
                JMP load_rest

            ; AR0 samples, AR1 volume and step pairs, AR2 output, IX0 samples and IX1 output for
            ; the second buffer. Returns the last sample added to each buffer in AX0L and AX1H.
            .org 0x80E7
                LRRI AX0L, @AR1
                IAR AR1
                MRR AR3, AR2
                CALL mix
                MRR AX1L, AX0L
                LRRI AX0L, @AR1
                IAR AR1
                MRR AR0, IX0
                MRR AR2, IX1
                MRR AR3, IX1
                CALL mix
                MRR AX1H, AX0L
                MRR AX0L, AX1L
                RET

            .org 0x81F9
                LRRI AX0L, @AR1
                IAR AR1
                MRR AR3, AR2
                JMP mix

            ; The same with the ramped volumes written to AR3 first.
            .org 0x8282
                MRR IX3, AR3
                CALL ramp
                CALL ramp
                MRR AR1, IX3
                MRR AR3, AR2
                CALL mix_ramp
                MRR AX1L, AX0L
                MRR AR0, IX0
                MRR AR2, IX1
                MRR AR3, IX1
                CALL mix_ramp
                MRR AX1H, AX0L
                MRR AX0L, AX1L
                RET

            .org 0x845D
                MRR IX3, AR3
                CALL ramp
                MRR AR1, IX3
                MRR AR3, AR2
                JMP mix_ramp

            .org 0x8900
            mail:
                LR AC0M, 0xFFFE
                ANDCF AC0, 0x8000
                JMP LNZ, mail
                LR AC0L, 0xFFFF
                RET

            transferred:
                LR AC0M, 0xFFC9
                ANDF AC0, 4
                JMP LNZ, transferred
                RET

            load_rest:
                SI 0xFFC9, 2
                SR 0xFFCE, IX0
                SR 0xFFCF, IX1
                SR 0xFFCD, IX2
                SR 0xFFCB, IX3
                CALL transferred
                JR AR0

            ; 32 volumes to AR3 from the pair at AR1, which keeps the volume reached.
            ramp:
                LRR AC0M, @AR1
                IAR AR1
                LRRD AX1H, @AR1
                LOOPI 32
                ADDR AC0, AX1H : S AC0M, @AR3
                SRRI @AR1, AC0M
                IAR AR1
                RET

            ; Four instructions a sample: each one is multiplied while the one before is added to
            ; the output and the one before that is stored.
            mix:
                LRRI AX1H, @AR0
                LRRI AC0M, @AR2
                MULX AX0L, AX1H : L AX1H, @AR0
                MULXMV AX0L, AX1H, AC1 : L AC0L, @AR2
                ASR16 AC1
                ADD AC1 : L AC0M, @AR2
                NX : LS AX1H, AC1M
                BLOOPI 30, mix_last
                MULXMV AX0L, AX1H, AC1 : S AC1L, @AR3
                ASR16 AC1 : L AC0L, @AR2
                ADD AC1 : L AC0M, @AR2
            mix_last:
                NX : LS AX1H, AC1M
            mix_end:
                MOVP AC1 : S AC1L, @AR3
                MRR AX0L, AC1M
                ASR16 AC1 : L AC0L, @AR2
                ADD AC1
                SRRI @AR3, AC1M
                SRRI @AR3, AC1L
                RET

            mix_ramp:
                LRRI AX0L, @AR1
                LRRI AX1H, @AR0
                LRRI AC0M, @AR2
                MULX AX0L, AX1H : L AX1H, @AR0
                LRRI AX0L, @AR1
                MULXMV AX0L, AX1H, AC1 : L AC0L, @AR2
                ASR16 AC1 : L AX0L, @AR1
                ADD AC1 : L AC0M, @AR2
                NX : LS AX1H, AC1M
                BLOOPI 30, mix_ramp_last
                MULXMV AX0L, AX1H, AC1 : S AC1L, @AR3
                ASR16 AC1 : L AC0L, @AR2
                ADD AC1 : L AC0M, @AR2
                NX : L AX0L, @AR1
            mix_ramp_last:
                NX : LS AX1H, AC1M
                DAR AR1
                JMP mix_end
            """;

        internal static void Load(ushort[] instructions, ushort[] coefficients)
        {
            Assemble(instructions);
            Coefficients(coefficients);
        }

        // Two passes: the first gives every label its address, the second writes the words.
        private static void Assemble(ushort[] image)
        {
            Array.Fill(image, (ushort)Word("RET"));
            Dictionary<string, int> labels = [];
            for (int pass = 0; pass < 2; pass++)
            {
                int address = Origin;
                foreach (string raw in Program.Split('\n'))
                {
                    int comment = raw.IndexOf(';');
                    string line = (comment >= 0 ? raw[..comment] : raw).Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith(".org", StringComparison.Ordinal))
                    {
                        int next = int.Parse(line.AsSpan(line.IndexOf('x') + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        if (next < address) throw new InvalidOperationException("DSP ROM code runs into " + line);
                        address = next;
                        continue;
                    }
                    if (line.EndsWith(':'))
                    {
                        labels[line[..^1]] = address;
                        continue;
                    }
                    // A label is always the last operand.
                    int last = line.LastIndexOf(' ') + 1;
                    if (last > 0 && char.IsAsciiLetterLower(line[last]))
                        line = line[..last] + (pass == 0 ? "0" : "0x" + labels[line[last..]].ToString("X"));
                    uint word = Word(line);
                    int width = DSP16.WidthTable[(ushort)word];
                    image[address - Origin] = (ushort)word;
                    if (width == 2) image[address - Origin + 1] = (ushort)(word >> 16);
                    address += width;
                }
            }
        }

        private static uint Word(string line)
        {
            uint word = DSP16.Assemble(line);
            return word != uint.MaxValue ? word : throw new InvalidOperationException("Not a DSP instruction: " + line);
        }

        // 1000, 1200, 1400: 128 positions of a four-sample interpolation filter each, passing a
        // quarter, three eighths and half of the sample rate.
        // 16B4: the 128-sample filter that prepares the surround channel of a matrix mix: a
        // quarter-turn phase shift of the band from 200 Hz to 7 kHz at 32 kHz.
        private static void Coefficients(ushort[] image)
        {
            Array.Clear(image);
            Span<double> taps = stackalloc double[4];
            for (int bank = 0; bank < 3; bank++)
            {
                double cutoff = (bank + 2) / 8.0;
                for (int step = 0; step < 128; step++)
                {
                    double position = 1 + (step + 0.5) / 128, sum = 0;
                    for (int tap = 0; tap < 4; tap++)
                    {
                        double distance = tap - position;
                        taps[tap] = Math.Sin(2 * Math.PI * cutoff * distance) / distance * Window(distance / 2);
                        sum += taps[tap];
                    }
                    for (int tap = 0; tap < 4; tap++)
                        image[bank * 0x200 + step * 4 + tap] = (ushort)(short)Math.Round(taps[tap] / sum * 32760);
                }
            }

            const int Center = 16;
            for (int tap = 0; tap < 128; tap++)
            {
                double distance = tap - Center;
                if (distance == 0) continue;
                double shifted = (Math.Cos(2 * Math.PI * 200 / 32000 * distance) - Math.Cos(2 * Math.PI * 7000 / 32000 * distance))
                    / (Math.PI * distance);
                double edge = distance < 0 ? distance / (Center + 1) : distance / (128 - Center);
                image[0x6B4 + tap] = (ushort)(short)Math.Round(shifted * Window(edge) * 32767);
            }
        }

        // A Kaiser window (beta 6) over -1..1.
        private static double Window(double position) => Bessel(6 * Math.Sqrt(1 - position * position)) / Bessel(6);

        private static double Bessel(double value)
        {
            double sum = 1, term = 1;
            for (int k = 1; term > sum * 1e-12; k++)
            {
                term *= value / 2 / k * (value / 2 / k);
                sum += term;
            }
            return sum;
        }
    }
}
