using EEProcessor = PX86.PS2Emulator.EE.EE;
using PX86.PS2Emulator.Memory;
using System;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameEE
        {
            private readonly EEProcessor ee;
            private uint Position;
            private uint MemoryValue;

            private struct Register128 { public ulong u64_1, u64_3; }
            private readonly Register128[] GPr = new Register128[32];
            private readonly uint[] CPr = new uint[32];
            private readonly uint[] FPr = new uint[32];
            private readonly Register128[] HIloSA = new Register128[3];
            private readonly Register128[] HIloSA1 = new Register128[3];

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameEE(EEProcessor processor) { ee = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(unchecked((uint)ee.Position)));
                MemoryValue = word0 ?? (uint)(ee.execRAM[ee.runState->GlobalIndex]);

                for (int i = 0; i < 32; i++)
                {
                    GPr[i].u64_1 = ee.GPr[i].u64_1; GPr[i].u64_3 = ee.GPr[i].u64_3;
                    CPr[i] = (uint)(ee.CPr[i]);
                    FPr[i] = (uint)(ee.FPr[i].u32);
                    if (i < 3) { HIloSA[i].u64_1 = ee.HIloSA[i].u64_1; HIloSA[i].u64_3 = ee.HIloSA[i].u64_3; }
                    if (i < 3) { HIloSA1[i].u64_1 = ee.HIloSA1[i].u64_1; HIloSA1[i].u64_3 = ee.HIloSA1[i].u64_3; }
                }
            }

            public void CopyFrame(SessionFrameEE source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = source.GPr[i];
                    CPr[i] = source.CPr[i];
                    FPr[i] = source.FPr[i];
                    if (i < 3) HIloSA[i] = source.HIloSA[i];
                    if (i < 3) HIloSA1[i] = source.HIloSA1[i];
                }
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};mips={PX86.R5900.Disassemble(MemoryValue)};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32) ret.Append($"{(PX86.R5900.GetEERegStr(i))}={GPr[i].u64_3:X16}{GPr[i].u64_1:X16};");
                    if (i < 32) ret.Append($"{(PX86.R5900.GetCOP0RegStr(i))}={CPr[i]:X8};");
                    if (i < 32) ret.Append($"{(PX86.R5900.GetCOP1RegStr(i))}={FPr[i]:X8};");
                    if (i < 3) ret.Append($"{(i switch { 0 => "hi", 1 => "lo", _ => "sa" })}={HIloSA[i].u64_3:X16}{HIloSA[i].u64_1:X16};");
                    if (i < 3) ret.Append($"{(i switch { 0 => "hi1", 1 => "lo1", _ => "sa1" })}={HIloSA1[i].u64_3:X16}{HIloSA1[i].u64_1:X16};");
                }
                return ret.ToString();
            }

            public string ChangesString(SessionFrameEE previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32 && (GPr[i].u64_1 != previous.GPr[i].u64_1 || GPr[i].u64_3 != previous.GPr[i].u64_3)) ret.Append($"{(PX86.R5900.GetEERegStr(i))}={GPr[i].u64_3:X16}{GPr[i].u64_1:X16};");
                    if (i < 32 && (CPr[i] != previous.CPr[i])) ret.Append($"{(PX86.R5900.GetCOP0RegStr(i))}={CPr[i]:X8};");
                    if (i < 32 && (FPr[i] != previous.FPr[i])) ret.Append($"{(PX86.R5900.GetCOP1RegStr(i))}={FPr[i]:X8};");
                    if (i < 3 && (HIloSA[i].u64_1 != previous.HIloSA[i].u64_1 || HIloSA[i].u64_3 != previous.HIloSA[i].u64_3)) ret.Append($"{(i switch { 0 => "hi", 1 => "lo", _ => "sa" })}={HIloSA[i].u64_3:X16}{HIloSA[i].u64_1:X16};");
                    if (i < 3 && (HIloSA1[i].u64_1 != previous.HIloSA1[i].u64_1 || HIloSA1[i].u64_3 != previous.HIloSA1[i].u64_3)) ret.Append($"{(i switch { 0 => "hi1", 1 => "lo1", _ => "sa1" })}={HIloSA1[i].u64_3:X16}{HIloSA1[i].u64_1:X16};");
                }
                return ret.ToString();
            }

            public void LoadFromString(string source)
            {
                foreach (string token in source.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = token.IndexOf('='); if (equals < 0) continue;
                    string name = token.Substring(0, equals); string value = token.Substring(equals + 1);
                    if (name == "pc") { Position = Convert.ToUInt32(value, 16); continue; }
                    if (name == "raw") { MemoryValue = (uint)Convert.ToUInt64(value, 16); continue; }

                    for (int i = 0; i < 32; i++)
                    {
                        if (i < 32 && name == (PX86.R5900.GetEERegStr(i))) { GPr[i].u64_3 = Convert.ToUInt64(value[..16], 16); GPr[i].u64_1 = Convert.ToUInt64(value.Substring(16, 16), 16); break; }
                        if (i < 32 && name == (PX86.R5900.GetCOP0RegStr(i))) { CPr[i] = Convert.ToUInt32(value, 16); break; }
                        if (i < 32 && name == (PX86.R5900.GetCOP1RegStr(i))) { FPr[i] = Convert.ToUInt32(value, 16); break; }
                        if (i < 3 && name == (i switch { 0 => "hi", 1 => "lo", _ => "sa" })) { HIloSA[i].u64_3 = Convert.ToUInt64(value[..16], 16); HIloSA[i].u64_1 = Convert.ToUInt64(value.Substring(16, 16), 16); break; }
                        if (i < 3 && name == (i switch { 0 => "hi1", 1 => "lo1", _ => "sa1" })) { HIloSA1[i].u64_3 = Convert.ToUInt64(value[..16], 16); HIloSA1[i].u64_1 = Convert.ToUInt64(value.Substring(16, 16), 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[872];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 32; i++)
                {
                    writeBytes(ret, 8 + i * 16, GPr[i].u64_1); writeBytes(ret, 8 + i * 16 + 8, GPr[i].u64_3);
                    writeBytes(ret, 520 + i * 4, CPr[i]);
                    writeBytes(ret, 648 + i * 4, FPr[i]);
                    if (i < 3) { writeBytes(ret, 776 + i * 16, HIloSA[i].u64_1); writeBytes(ret, 776 + i * 16 + 8, HIloSA[i].u64_3); }
                    if (i < 3) { writeBytes(ret, 824 + i * 16, HIloSA1[i].u64_1); writeBytes(ret, 824 + i * 16 + 8, HIloSA1[i].u64_3); }
                }
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameEE previous)
            {
                byte[] ret = new byte[885];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 21; int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (GPr[i].u64_1 != previous.GPr[i].u64_1 || GPr[i].u64_3 != previous.GPr[i].u64_3)
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i].u64_1); writeBytes(ret, offset + 8, GPr[i].u64_3);
                        offset += 16;
                    }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if (CPr[i] != previous.CPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, CPr[i]);
                        offset += 4;
                    }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if (FPr[i] != previous.FPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, FPr[i]);
                        offset += 4;
                    }
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if (HIloSA[i].u64_1 != previous.HIloSA[i].u64_1 || HIloSA[i].u64_3 != previous.HIloSA[i].u64_3)
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, HIloSA[i].u64_1); writeBytes(ret, offset + 8, HIloSA[i].u64_3);
                        offset += 16;
                    }
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if (HIloSA1[i].u64_1 != previous.HIloSA1[i].u64_1 || HIloSA1[i].u64_3 != previous.HIloSA1[i].u64_3)
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, HIloSA1[i].u64_1); writeBytes(ret, offset + 8, HIloSA1[i].u64_3);
                        offset += 16;
                    }
                }
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 32; i++) { GPr[i].u64_1 = reader.ReadUInt64(); GPr[i].u64_3 = reader.ReadUInt64(); }
                for (int i = 0; i < 32; i++) { CPr[i] = reader.ReadUInt32(); }
                for (int i = 0; i < 32; i++) { FPr[i] = reader.ReadUInt32(); }
                for (int i = 0; i < 3; i++) { HIloSA[i].u64_1 = reader.ReadUInt64(); HIloSA[i].u64_3 = reader.ReadUInt64(); }
                for (int i = 0; i < 3; i++) { HIloSA1[i].u64_1 = reader.ReadUInt64(); HIloSA1[i].u64_3 = reader.ReadUInt64(); }

            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();

            }

            public void ReadChanges(BinaryReader reader, SessionFrameEE previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(13);
                if (mask.Length != 13) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i].u64_1 = reader.ReadUInt64(); GPr[i].u64_3 = reader.ReadUInt64(); }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { CPr[i] = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { FPr[i] = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { HIloSA[i].u64_1 = reader.ReadUInt64(); HIloSA[i].u64_3 = reader.ReadUInt64(); }
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { HIloSA1[i].u64_1 = reader.ReadUInt64(); HIloSA1[i].u64_3 = reader.ReadUInt64(); }
                }
            }

            private void writeBytes(byte[] arr, int ind, byte val)
            {
                arr[ind + 0] = (byte)(val >> 0);
            }
            private void writeBytes(byte[] arr, int ind, ushort val)
            {
                arr[ind + 0] = (byte)(val >> 0);
                arr[ind + 1] = (byte)(val >> 8);
            }
            private void writeBytes(byte[] arr, int ind, uint val)
            {
                arr[ind + 0] = (byte)(val >> 0);
                arr[ind + 1] = (byte)(val >> 8);
                arr[ind + 2] = (byte)(val >> 16);
                arr[ind + 3] = (byte)(val >> 24);
            }
            private void writeBytes(byte[] arr, int ind, ulong val)
            {
                arr[ind + 0] = (byte)(val >> 0);
                arr[ind + 1] = (byte)(val >> 8);
                arr[ind + 2] = (byte)(val >> 16);
                arr[ind + 3] = (byte)(val >> 24);
                arr[ind + 4] = (byte)(val >> 32);
                arr[ind + 5] = (byte)(val >> 40);
                arr[ind + 6] = (byte)(val >> 48);
                arr[ind + 7] = (byte)(val >> 56);
            }
        }
    }
}
