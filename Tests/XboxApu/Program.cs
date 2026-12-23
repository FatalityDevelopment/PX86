using System.Buffers.Binary;
using PX86.XBOXEmulator.CPU;
using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;

// Exercise the VP through its front-end methods and inspect the GP mix bins.
// No console firmware, game files or host audio device are needed.
using CPU cpu = new();
var ram = cpu.memory.ram;
ram.InitHeadless();
using var hw = new HWController(ram, cpu);
var apu = hw.apu;
if (cpu.Init() < 0) throw new InvalidOperationException(cpu.LastError);
apu.Reset();

void Check(bool ok, string operation)
{
    if (!ok) throw new InvalidOperationException($"{operation} failed. {apu.LastError}");
}

void Write(uint address, uint value) => Check(apu.Write(address, 32, value) == 0, $"write {address:X}");
uint Mix(uint bin, uint sample)
{
    Check(apu.Read(0x35000 + (bin * 32 + sample) * 4, 32, out uint word) == 0, "mix bin read");
    return word;
}

uint Position(int voice) =>
    BinaryPrimitives.ReadUInt32LittleEndian(ram.MainRAM[(0x20000 + voice * 128 + 0x58)..]) & 0xFFFFFF;
bool Completed(int voice, int list) => ram.MainRAM[0x30000 + 16 * (2 + voice * 4 + list) + 15] == 1;

Write(0x1100, 0);
Write(0x202C, 0x20000);
Write(0x115C, 0x30000);
Write(0x2034, 0x40000);
Write(0x20190, 0);

// Four interleaved 16-bit channels. List A contains 16 frames, list B has
// 12 at half the amplitude. Each pair reads its own offset in both lists.
for (int i = 0; i < 28; i++)
{
    int frame = 0xA000 + i * 8;
    ram.MainRAM[frame + 1] = (byte)(i < 16 ? 0x20 : 0x10);
    ram.MainRAM[frame + 5] = (byte)(i < 16 ? 0x60 : 0x30);
}
for (uint pair = 0; pair < 2; pair++)
{
    uint voice = 0x5E + pair, entry = 0x20600 + pair * 16;
    Write(entry, 0xA000 + pair * 4);
    Write(entry + 4, 0x008D0010);
    Write(entry + 8, 0xA080 + pair * 4);
    Write(entry + 12, 0x008D000C);
    Write(0x202F8, voice);
    Write(0x20300, 3 + pair);
    Write(0x20304, pair == 0 ? 0x5983E0E6u : 0x59C3E0E6u);
    Write(0x2030C, 0xFF000000);
    Write(0x20320, pair * 0x200 + 1);
    Write(0x2035C, pair * 0x200 + 0x101);
    Write(0x2037C, 0xEE0B0000);
    Write(0x20360, 0xFFFF000F); // Route only the first channel of each pair.
    Write(0x20364, 0xFFFFFFFF);
    Write(0x20368, 0xFFFFFFFF);
    Write(0x20120, pair == 0 ? 0x1FFFFu : 0x5Eu);
    Write(0x20124, 0x50000000 | voice);
    Check(apu.Advance(0) == 0, "voice configuration");
}

Write(0x2000, 8);
Check(apu.Advance(488889) == 0, "first streaming frame");
for (uint i = 0; i < 32; i++)
    Check(Mix(3, i) == 0x200000 && Mix(4, i) == 0x600000, "separate stereo pair offsets");
Check(Position(0x5E) == 14 && Position(0x5F) == 14, "fractional pitch");
Check(!Completed(0x5E, 0) && !Completed(0x5F, 0), "no premature notification");

// At pitch EE0B the second VP frame crosses both boundaries and ends
// one sample into A. Both voices must notify the guest for both lists.
Check(apu.Advance(488889) == 0, "second streaming frame");
Check(Mix(3, 4) == 0x100000 && Mix(4, 4) == 0x300000, "list B");
Check(Mix(3, 31) == 0x200000 && Mix(4, 31) == 0x600000, "return to list A");
Check(Position(0x5E) == 1 && Position(0x5F) == 1, "synchronized rollover");
foreach (int voice in new[] { 0x5E, 0x5F })
    Check(Completed(voice, 0) && Completed(voice, 1), "per-voice completion notifications");

// A mismatched clock must still fail before either channel advances.
Write(0x202F8, 0x5F);
Write(0x2037C, 0);
Check(apu.Advance(488889) < 0 && apu.LastError.Contains("unsupported linked voice") &&
      Position(0x5E) == 1 && Position(0x5F) == 1, "incompatible pitch rejection");
Console.WriteLine("Linked Xbox PCM stream tests passed.");
