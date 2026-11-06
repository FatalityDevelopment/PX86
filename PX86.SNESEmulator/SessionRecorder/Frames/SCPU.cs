using SCPUProcessor = PX86.SNESEmulator.SCPU.SCPU;
using SMPProcessor = PX86.SNESEmulator.SMP.SMP;
using GSUProcessor = PX86.SNESEmulator.GSU.GSUProcessor;
using System;
using System.IO;
using System.Text;

namespace PX86.SNESEmulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameSCPU
        {
            private readonly SCPUProcessor scpu;
            private uint Position;
            private uint MemoryValue;
            private readonly ushort[] GPr = new ushort[5];
            private byte P;
            private byte PBR;
            private byte DBR;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameSCPU(SCPUProcessor processor) { scpu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(scpu.Position));
                MemoryValue = word0 ?? (uint)(scpu.runState->Opcode);
                for (int i = 0; i < 5; i++)
                {
                    GPr[i] = (ushort)(i == 0 ? scpu.GPr[SCPUProcessor.A].u16 : i == 1 ? scpu.GPr[SCPUProcessor.X].u16 : i == 2 ? scpu.GPr[SCPUProcessor.Y].u16 : i == 3 ? scpu.GPr[SCPUProcessor.S].u16 : scpu.GPr[SCPUProcessor.D].u16);
                }
                P = (byte)(*scpu.P);
                PBR = (byte)(*scpu.PBR);
                DBR = (byte)(*scpu.DBR);
            }

            public void CopyFrame(SessionFrameSCPU source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                for (int i = 0; i < 5; i++)
                {
                    GPr[i] = source.GPr[i];
                }
                P = source.P;
                PBR = source.PBR;
                DBR = source.DBR;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 5; i++)
                {
                    if (i < 5) ret.Append($"{(i switch { 0 => "a", 1 => "x", 2 => "y", 3 => "s", _ => "d" })}={GPr[i]:X4};");
                }
                ret.Append($"p={P:X2};");
                ret.Append($"pbr={PBR:X2};");
                ret.Append($"dbr={DBR:X2};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameSCPU previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 5; i++)
                {
                    if (i < 5 && (GPr[i] != previous.GPr[i])) ret.Append($"{(i switch { 0 => "a", 1 => "x", 2 => "y", 3 => "s", _ => "d" })}={GPr[i]:X4};");
                }
                if (P != previous.P) ret.Append($"p={P:X2};");
                if (PBR != previous.PBR) ret.Append($"pbr={PBR:X2};");
                if (DBR != previous.DBR) ret.Append($"dbr={DBR:X2};");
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
                    if (name == "p") { P = Convert.ToByte(value, 16); continue; }
                    if (name == "pbr") { PBR = Convert.ToByte(value, 16); continue; }
                    if (name == "dbr") { DBR = Convert.ToByte(value, 16); continue; }
                    for (int i = 0; i < 5; i++)
                    {
                        if (i < 5 && name == (i switch { 0 => "a", 1 => "x", 2 => "y", 3 => "s", _ => "d" })) { GPr[i] = Convert.ToUInt16(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[21];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 5; i++)
                {
                    writeBytes(ret, 8 + i * 2, GPr[i]);
                }
                writeBytes(ret, 18, P);
                writeBytes(ret, 19, PBR);
                writeBytes(ret, 20, DBR);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameSCPU previous)
            {
                byte[] ret = new byte[22];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 9; int index = 0;
                for (int i = 0; i < 5; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 2;
                    }
                }
                if (P != previous.P)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, P); offset += 1;
                }
                index++;
                if (PBR != previous.PBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, PBR); offset += 1;
                }
                index++;
                if (DBR != previous.DBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, DBR); offset += 1;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 5; i++) { GPr[i] = reader.ReadUInt16(); }
                P = reader.ReadByte();
                PBR = reader.ReadByte();
                DBR = reader.ReadByte();
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameSCPU previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(1);
                if (mask.Length != 1) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 5; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt16(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) P = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) PBR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) DBR = reader.ReadByte();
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
