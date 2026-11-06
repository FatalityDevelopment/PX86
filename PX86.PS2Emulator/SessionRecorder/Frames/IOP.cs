using IOPProcessor = PX86.PS2Emulator.IOP.IOP;
using System;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameIOP
        {
            private readonly IOPProcessor iop;
            private uint Position;
            private uint MemoryValue;

            private readonly uint[] GPr = new uint[32];
            private readonly uint[] CPr = new uint[32];
            private readonly uint[] HIloSA = new uint[3];

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameIOP(IOPProcessor processor) { iop = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(unchecked((uint)iop.Position)));
                MemoryValue = word0 ?? (uint)(iop.execRAM[iop.runState->GlobalIndex]);

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = (uint)(iop.GPr[i].u32);
                    CPr[i] = (uint)(iop.CPr[i]);
                    if (i < 3) { HIloSA[i] = (uint)(iop.HIloSA[i].u32); }
                }
            }

            public void CopyFrame(SessionFrameIOP source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = source.GPr[i];
                    CPr[i] = source.CPr[i];
                    if (i < 3) HIloSA[i] = source.HIloSA[i];
                }
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};mips={PX86.R3000A.Disassemble(MemoryValue)};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32) ret.Append($"{(PX86.R3000A.GetIOPRegStr(i))}={GPr[i]:X8};");
                    if (i < 32) ret.Append($"{(PX86.R3000A.GetCOP0RegStr(i))}={CPr[i]:X8};");
                    if (i < 3) ret.Append($"{(i switch { 0 => "hi", 1 => "lo", _ => "sa" })}={HIloSA[i]:X8};");
                }
                return ret.ToString();
            }

            public string ChangesString(SessionFrameIOP previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32 && (GPr[i] != previous.GPr[i])) ret.Append($"{(PX86.R3000A.GetIOPRegStr(i))}={GPr[i]:X8};");
                    if (i < 32 && (CPr[i] != previous.CPr[i])) ret.Append($"{(PX86.R3000A.GetCOP0RegStr(i))}={CPr[i]:X8};");
                    if (i < 3 && (HIloSA[i] != previous.HIloSA[i])) ret.Append($"{(i switch { 0 => "hi", 1 => "lo", _ => "sa" })}={HIloSA[i]:X8};");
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
                        if (i < 32 && name == (PX86.R3000A.GetIOPRegStr(i))) { GPr[i] = Convert.ToUInt32(value, 16); break; }
                        if (i < 32 && name == (PX86.R3000A.GetCOP0RegStr(i))) { CPr[i] = Convert.ToUInt32(value, 16); break; }
                        if (i < 3 && name == (i switch { 0 => "hi", 1 => "lo", _ => "sa" })) { HIloSA[i] = Convert.ToUInt32(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[276];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 32; i++)
                {
                    writeBytes(ret, 8 + i * 4, GPr[i]);
                    writeBytes(ret, 136 + i * 4, CPr[i]);
                    if (i < 3) { writeBytes(ret, 264 + i * 4, HIloSA[i]); }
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

            public byte[] ChangedBytes(SessionFrameIOP previous)
            {
                byte[] ret = new byte[285];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 17; int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 4;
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
                for (int i = 0; i < 3; i++, index++)
                {
                    if (HIloSA[i] != previous.HIloSA[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, HIloSA[i]);
                        offset += 4;
                    }
                }
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 32; i++) { GPr[i] = reader.ReadUInt32(); }
                for (int i = 0; i < 32; i++) { CPr[i] = reader.ReadUInt32(); }
                for (int i = 0; i < 3; i++) { HIloSA[i] = reader.ReadUInt32(); }

            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();

            }

            public void ReadChanges(BinaryReader reader, SessionFrameIOP previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(9);
                if (mask.Length != 9) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { CPr[i] = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { HIloSA[i] = reader.ReadUInt32(); }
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
