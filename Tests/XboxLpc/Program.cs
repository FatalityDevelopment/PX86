using PX86.XBOXEmulator.HWController;

SMBus smb = new();
LPC lpc = new(smb);
smb.Reset();
lpc.Reset();
int failures = 0;
void Check(bool success, string name)
{
    Console.WriteLine($"{(success ? "PASS" : "FAIL")} {name}");
    if (!success) failures++;
}
void Read(uint offset, int width, uint expected)
{
    int result = lpc.Read(offset, width, out uint actual);
    Check(result == 0 && actual == expected, $"read {offset:X2}/{width}: {actual:X8} expected {expected:X8} (rc {result})");
}
void Write(uint offset, int width, uint value)
{
    Check(lpc.Write(offset, width, value) == 0, $"write {offset:X2}/{width}={value:X8}");
}
Read(0x28, 16, 0);
Read(0x28, 8, 0);
Read(0x29, 8, 0);
Write(0x2A, 16, 0x84);
Read(0x28, 32, 0x00840000);
Write(2, 16, 1);
lpc.RunX(2_000_000_000);
Read(0x28, 16, 4);
Write(0x28, 16, 0xFFFF);
Read(0x28, 16, 4); // live summary cannot be cleared at PM28
Write(0, 16, 1);
Read(0x28, 16, 0);
Write(0x2F, 8, 0x56);
Read(0x1E, 8, 0x56);
Read(0x28, 16, 0x80);
Check(!lpc.SMI, "SMI disabled");
Write(0x2C, 16, 1);
Check(lpc.SMI, "software SMI pending");
Write(0x28, 8, 0x80);
Check(!lpc.SMI, "software SMI cleared");
Write(4, 16, 4);
Read(0x28, 16, 0x40);
Read(4, 16, 4);
Write(0x28, 16, 0x40);
Read(4, 16, 0);
Write(0x26, 16, 0x1234);
Read(0x26, 8, 0x34);
Read(0x27, 8, 0x12);
Check(smb.Write(4, 8, 0x20) == 0, "SMBus target");
Check(smb.Write(8, 8, 1) == 0, "SMBus command");
Check(smb.Write(2, 8, 0x1A) == 0, "SMBus start with interrupt enabled");
smb.RunX(198000);
Read(0x28, 16, 0x0800);
Check(smb.Write(0, 16, 0x10) == 0, "SMBus completion W1C");
Read(0x28, 16, 0);
Check(lpc.Read(0x50, 16, out _) == -2, "unimplemented port still errors");
lpc.Reset();
Read(0x28, 32, 0);
Read(0x2C, 16, 0);
return failures == 0 ? 0 : 1;
