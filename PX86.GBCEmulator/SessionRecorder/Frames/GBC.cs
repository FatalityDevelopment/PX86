using CPUProcessor = PX86.GBCEmulator.CPU.CPU;
using System;
using System.IO;
using System.Text;

namespace PX86.GBCEmulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameGBC
        {
            private readonly CPUProcessor cpu;
            private uint Position;
            private uint MemoryValue;
            private readonly byte[] GPr = new byte[8];
            private ushort SP;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameGBC(CPUProcessor processor) { cpu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(cpu.Position));
                MemoryValue = word0 ?? (uint)(0);
                for (int i = 0; i < 8; i++)
                {
                    GPr[i] = (byte)(i == 0 ? cpu.GPr[CPUProcessor.A] : i == 1 ? cpu.GPr[CPUProcessor.F] : i == 2 ? cpu.GPr[CPUProcessor.B] : i == 3 ? cpu.GPr[CPUProcessor.C] : i == 4 ? cpu.GPr[CPUProcessor.D] : i == 5 ? cpu.GPr[CPUProcessor.E] : i == 6 ? cpu.GPr[CPUProcessor.H] : cpu.GPr[CPUProcessor.L]);
                }
                SP = (ushort)(cpu.SP);
            }

            public void CopyFrame(SessionFrameGBC source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                for (int i = 0; i < 8; i++)
                {
                    GPr[i] = source.GPr[i];
                }
                SP = source.SP;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 8; i++)
                {
                    if (i < 8) ret.Append($"{(i switch { 0 => "a", 1 => "f", 2 => "b", 3 => "c", 4 => "d", 5 => "e", 6 => "h", _ => "l" })}={GPr[i]:X2};");
                }
                ret.Append($"sp={SP:X4};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameGBC previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 8; i++)
                {
                    if (i < 8 && (GPr[i] != previous.GPr[i])) ret.Append($"{(i switch { 0 => "a", 1 => "f", 2 => "b", 3 => "c", 4 => "d", 5 => "e", 6 => "h", _ => "l" })}={GPr[i]:X2};");
                }
                if (SP != previous.SP) ret.Append($"sp={SP:X4};");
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
                    if (name == "sp") { SP = Convert.ToUInt16(value, 16); continue; }
                    for (int i = 0; i < 8; i++)
                    {
                        if (i < 8 && name == (i switch { 0 => "a", 1 => "f", 2 => "b", 3 => "c", 4 => "d", 5 => "e", 6 => "h", _ => "l" })) { GPr[i] = Convert.ToByte(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[18];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 8; i++)
                {
                    writeBytes(ret, 8 + i * 1, GPr[i]);
                }
                writeBytes(ret, 16, SP);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameGBC previous)
            {
                byte[] ret = new byte[20];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 10; int index = 0;
                for (int i = 0; i < 8; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 1;
                    }
                }
                if (SP != previous.SP)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SP); offset += 2;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 8; i++) { GPr[i] = reader.ReadByte(); }
                SP = reader.ReadUInt16();
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameGBC previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(2);
                if (mask.Length != 2) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 8; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadByte(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SP = reader.ReadUInt16();
                index++;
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
