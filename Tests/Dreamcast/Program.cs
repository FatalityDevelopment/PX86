using PX86.SEGADreamcastEmulator.ARM7;
using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;
using PX86.SEGADreamcastEmulator.SH4;

// Run with dotnet run --project Tests/Dreamcast. No BIOS, game or audio device required.
PX86.UnifiedMemory.Require(MemoryLayout.TOTAL);
PX86.UnifiedMemory.Allocate();
using SH4 sh4 = new();
using ARM7 arm = new();
sh4.Init();
arm.Init();
var chip = new HWController(sh4, arm).aica;
List<short> samples = [];
chip.AudioOutput = (left, right) =>
{
    if (left != right) throw new Exception("Expected centered audio.");
    samples.Add(left);
};

void Write(int at, int value) => chip.Write((uint)at, 16, (ushort)value);

void Reset()
{
    chip.Reset();
    samples.Clear();
    Write(0x2800, 15);
}

void Voice(int slot, int mode, int end, int pitch = 0, int loopStart = 0, int send = 0)
{
    int b = slot * 0x80;
    Write(b + 8, loopStart);
    Write(b + 12, end);
    Write(b + 0x10, 31);
    Write(b + 0x14, 3 << 10); // Immediate attack even at half rate.
    Write(b + 0x18, pitch);
    Write(b + 0x20, send);
    Write(b + 0x24, send == 0 ? 0xF00 : 0);
    Write(b + 0x28, 0x20); // Filter bypass.
    Write(b, 0xC000 | mode);
}

void Expect(string test, params short[] expected)
{
    samples.Clear();
    chip.Advance(4536 * expected.Length); // One sample per 200 MHz / 44100 clocks.
    if (!samples.SequenceEqual(expected))
        throw new Exception($"{test} expected [{string.Join(", ", expected)}], got [{string.Join(", ", samples)}]");
}

// Half-rate 7,7,F decodes to 238, 808, -558 before the 127/128 slot gain.
// The fractional samples must not consume extra nibbles or advance the loop state.
unsafe { RAM.AICA_RAM[0] = 0xFF77; }
Reset();
Voice(0, 0x300, 3, 0x7800, 1);
Expect("ADPCM half rate", 236, 518, 801, 124, -554);
byte[] state = chip.DumpState();
Expect("ADPCM loop", 124, 801, 124, -554, 124);
chip.LoadState(state);
Expect("Restored loop", 124, 801, 124, -554, 124);
Reset();
Voice(0, 0x300, 2, 0x7800);
Expect("Loop to zero", 236, 518, 801, 518, 236);
Reset();
Voice(0, 0x380, 2, 0x7800);
Expect("Streaming predictor", 236, 518, 801, 1479, 2157);
Reset();
Voice(0, 0x100, 2, 0x7800);
Expect("One-shot boundary", 236, 518, 801, 400, 0);
// A neighboring sample in the sound bank must not bleed into the last frame.
unsafe { RAM.AICA_RAM[0] = 0x80002000; }
Reset();
Voice(0, 0, 1, 0x7800);
Expect("16-bit PCM boundary", 8128, 4064, 0);
unsafe { RAM.AICA_RAM[0] = 0x8020; }
Reset();
Voice(0, 0x80, 1, 0x7800);
Expect("8-bit PCM boundary", 8128, 4064, 0);

foreach (int polarity in new[] { 1, -1 })
{
    unsafe { RAM.AICA_RAM[0] = (ushort)(polarity * 30000); }
    Reset();
    for (int i = 0; i < 5; i++) Voice(i, 0, 2);
    Expect("Master saturation", polarity > 0 ? short.MaxValue : short.MinValue);

    // Two multiplies by -1 with TEMP[3] between them pass MIXS[0] to EFREG[0].
    Reset();
    Voice(0, 0, 2, send: 0xF0);
    Write(0x2000, 0xF00);
    Write(0x3000, 0x8000);
    Write(0x3008, 0x8000);
    Write(0x3404, 0xB000);
    Write(0x3408, 2);
    Write(0x3410, 0x0106);
    Write(0x3420, 0x0600);
    Write(0x3424, 0x2000);
    Write(0x3428, 2);
    Write(0x3438, 0x1000);
    Expect("Full-level DSP send", 0, (short)(polarity * 30000 * 127 >> 7));
}

// Read MADRS[33] + ADRS (2 from MEMS[1]) + NXADR into MEMS[0] two steps later.
Reset();
unsafe { ((short*)RAM.AICA_RAM)[103] = -12345; }
Write(0x2000, 0xF00);
Write(0x3200 + 33 * 4, 100);
Write(0x440C, 0x0200);
Write(0x3404, 0x0080);
Write(0x3408, 0x0080);
Write(0x3418, 0xA000);
Write(0x341C, 0xC380);
Write(0x3434, 0x0040);
Write(0x3010, 0x8000);
Write(0x3444, 0xA000);
Write(0x3448, 2);
Write(0x3458, 0x1000);
Expect("DSP delay address", 12345);
Console.WriteLine("Dreamcast AICA audio tests passed.");
