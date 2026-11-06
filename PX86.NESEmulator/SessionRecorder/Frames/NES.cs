using CPUProcessor = PX86.NESEmulator.CPU.CPU;
using System;
using System.IO;
using System.Text;

namespace PX86.NESEmulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameNES
        {
            private readonly CPUProcessor cpu;
            private uint Position;
            private uint MemoryValue;
            private byte A;
            private byte X;
            private byte Y;
            private byte SP;
            private byte P;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameNES(CPUProcessor processor) { cpu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(cpu.PC));
                MemoryValue = word0 ?? (uint)(0);
                A = (byte)(cpu.A);
                X = (byte)(cpu.X);
                Y = (byte)(cpu.Y);
                SP = (byte)(cpu.SP);
                P = (byte)(cpu.P);
            }

            public void CopyFrame(SessionFrameNES source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                A = source.A;
                X = source.X;
                Y = source.Y;
                SP = source.SP;
                P = source.P;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                ret.Append($"a={A:X2};");
                ret.Append($"x={X:X2};");
                ret.Append($"y={Y:X2};");
                ret.Append($"sp={SP:X2};");
                ret.Append($"p={P:X2};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameNES previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                if (A != previous.A) ret.Append($"a={A:X2};");
                if (X != previous.X) ret.Append($"x={X:X2};");
                if (Y != previous.Y) ret.Append($"y={Y:X2};");
                if (SP != previous.SP) ret.Append($"sp={SP:X2};");
                if (P != previous.P) ret.Append($"p={P:X2};");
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
                    if (name == "a") { A = Convert.ToByte(value, 16); continue; }
                    if (name == "x") { X = Convert.ToByte(value, 16); continue; }
                    if (name == "y") { Y = Convert.ToByte(value, 16); continue; }
                    if (name == "sp") { SP = Convert.ToByte(value, 16); continue; }
                    if (name == "p") { P = Convert.ToByte(value, 16); continue; }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[13];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, A);
                writeBytes(ret, 9, X);
                writeBytes(ret, 10, Y);
                writeBytes(ret, 11, SP);
                writeBytes(ret, 12, P);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameNES previous)
            {
                byte[] ret = new byte[14];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 9; int index = 0;
                if (A != previous.A)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, A); offset += 1;
                }
                index++;
                if (X != previous.X)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, X); offset += 1;
                }
                index++;
                if (Y != previous.Y)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, Y); offset += 1;
                }
                index++;
                if (SP != previous.SP)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SP); offset += 1;
                }
                index++;
                if (P != previous.P)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, P); offset += 1;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                A = reader.ReadByte();
                X = reader.ReadByte();
                Y = reader.ReadByte();
                SP = reader.ReadByte();
                P = reader.ReadByte();
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameNES previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(1);
                if (mask.Length != 1) throw new EndOfStreamException();
                int index = 0;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) A = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) X = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) Y = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SP = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) P = reader.ReadByte();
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
