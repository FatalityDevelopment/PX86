// VuDis <code.bin> <start byte hex> <end byte hex>: one line per pair, upper | lower.
byte[] code = File.ReadAllBytes(args[0]);
int start = Convert.ToInt32(args[1], 16) & ~7, end = Convert.ToInt32(args[2], 16);
for (int a = start; a <= end && a + 8 <= code.Length; a += 8)
{
    uint lower = BitConverter.ToUInt32(code, a), upper = BitConverter.ToUInt32(code, a + 4);
    string flags = ((upper >> 31) & 1) != 0 ? " I" : "";
    flags += ((upper >> 30) & 1) != 0 ? " E" : "";
    flags += ((upper >> 29) & 1) != 0 ? " M" : "";
    string lo = ((upper >> 31) & 1) != 0 ? $"(imm {lower:X8})" : PX86.MicroLowerAsm.Disassemble(lower);
    Console.WriteLine($"{a:X4}: {PX86.MicroUpperAsm.Disassemble(upper),-36} | {lo}{flags}");
}
