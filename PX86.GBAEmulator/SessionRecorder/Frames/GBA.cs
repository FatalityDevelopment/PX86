using CPUProcessor = PX86.GBAEmulator.CPU.CPU;
using System;
using System.IO;
using System.Text;

namespace PX86.GBAEmulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameGBA
        {
            private readonly CPUProcessor cpu;
            private uint Position;
            private uint MemoryValue;
            private readonly uint[] GPr = new uint[16];
            private uint CPSR;
            private uint SPSR;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameGBA(CPUProcessor processor) { cpu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(cpu.Position));
                MemoryValue = word0 ?? (uint)(cpu.runState->Opcode);
                for (int i = 0; i < 16; i++)
                {
                    GPr[i] = (uint)(cpu.GPr[i].u32);
                }
                CPSR = (uint)(*cpu.CPSR);
                SPSR = (uint)(cpu.SPSR == null ? 0U : *cpu.SPSR);
            }

            public void CopyFrame(SessionFrameGBA source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                for (int i = 0; i < 16; i++)
                {
                    GPr[i] = source.GPr[i];
                }
                CPSR = source.CPSR;
                SPSR = source.SPSR;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 16; i++)
                {
                    if (i < 16) ret.Append($"{("r" + i)}={GPr[i]:X8};");
                }
                ret.Append($"cpsr={CPSR:X8};");
                ret.Append($"spsr={SPSR:X8};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameGBA previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 16; i++)
                {
                    if (i < 16 && (GPr[i] != previous.GPr[i])) ret.Append($"{("r" + i)}={GPr[i]:X8};");
                }
                if (CPSR != previous.CPSR) ret.Append($"cpsr={CPSR:X8};");
                if (SPSR != previous.SPSR) ret.Append($"spsr={SPSR:X8};");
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
                    if (name == "cpsr") { CPSR = Convert.ToUInt32(value, 16); continue; }
                    if (name == "spsr") { SPSR = Convert.ToUInt32(value, 16); continue; }
                    for (int i = 0; i < 16; i++)
                    {
                        if (i < 16 && name == ("r" + i)) { GPr[i] = Convert.ToUInt32(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[80];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 16; i++)
                {
                    writeBytes(ret, 8 + i * 4, GPr[i]);
                }
                writeBytes(ret, 72, CPSR);
                writeBytes(ret, 76, SPSR);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameGBA previous)
            {
                byte[] ret = new byte[83];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 11; int index = 0;
                for (int i = 0; i < 16; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 4;
                    }
                }
                if (CPSR != previous.CPSR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, CPSR); offset += 4;
                }
                index++;
                if (SPSR != previous.SPSR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SPSR); offset += 4;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 16; i++) { GPr[i] = reader.ReadUInt32(); }
                CPSR = reader.ReadUInt32();
                SPSR = reader.ReadUInt32();
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameGBA previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(3);
                if (mask.Length != 3) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 16; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt32(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) CPSR = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SPSR = reader.ReadUInt32();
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
