using PX86.N64Emulator.Memory;
using System;
using System.IO;
using System.Text;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameVR4300
        {
            private readonly CPU cpu;
            private ulong Position;
            private uint MemoryValue;

            private readonly ulong[] GPr = new ulong[32];
            private readonly ulong[] CPr = new ulong[32];
            private readonly ulong[] FPr = new ulong[32];
            private ulong HI;
            private ulong LO;
            private uint FCR31;

            public ulong CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameVR4300(CPU processor) { cpu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (ulong)(recordAddress.HasValue ? recordAddress.Value : (ulong)(cpu.runState->GlobalIndex << 2));
                MemoryValue = word0 ?? (uint)(0);
                ulong index = cpu.runState->GlobalIndex;
                ulong guestAddress = index << 2;
                if (cpu.runState->ExecRAM != null && cpu.runState->ExecPage == (index >> 10))
                    MemoryValue = cpu.runState->ExecRAM[(uint)index & 1023];
                else if ((guestAddress & 0xFFFFFFFFE0000000UL) == 0xFFFFFFFF80000000UL || (guestAddress & 0xFFFFFFFFE0000000UL) == 0xFFFFFFFFA0000000UL)
                {
                    uint phys = (uint)guestAddress & 0x1FFFFFFF;
                    if (phys < RAM.InstalledRDRAMSize && RAM.InstalledRDRAMSize - phys >= 4)
                        MemoryValue = *(uint*)(RAM.RDRAMPtr + phys);
                    else if (phys >= CPU.SPPhysicalBase && phys < CPU.SPPhysicalBase + 0x2000)
                        MemoryValue = *(uint*)(((phys & 0x1000) != 0 ? RAM.SPIMEMPtr : RAM.SPDMEMPtr) + (phys & 0xfff));
                }
                if (word0.HasValue) MemoryValue = word0.Value;

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = (ulong)(cpu.GPr[i].u64);
                    CPr[i] = (ulong)(cpu.CPr[i]);
                    FPr[i] = (ulong)(cpu.FPU_REGISTERS[i]);
                }
                HI = (ulong)(cpu.HIlo[0].u64);
                LO = (ulong)(cpu.HIlo[1].u64);
                FCR31 = (uint)(cpu.runState->FCR31);
            }

            public void CopyFrame(SessionFrameVR4300 source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = source.GPr[i];
                    CPr[i] = source.CPr[i];
                    FPr[i] = source.FPr[i];
                }
                HI = source.HI;
                LO = source.LO;
                FCR31 = source.FCR31;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X16};raw={MemoryValue:X8};mips={PX86.VR4300.Disassemble(MemoryValue)};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32) ret.Append($"{("r" + i)}={GPr[i]:X16};");
                    if (i < 32) ret.Append($"{("cp0." + i)}={CPr[i]:X16};");
                    if (i < 32) ret.Append($"{("f" + i)}={FPr[i]:X16};");
                }
                ret.Append($"hi={HI:X16};");
                ret.Append($"lo={LO:X16};");
                ret.Append($"fcr31={FCR31:X8};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameVR4300 previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X16};raw={MemoryValue:X8};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32 && (GPr[i] != previous.GPr[i])) ret.Append($"{("r" + i)}={GPr[i]:X16};");
                    if (i < 32 && (CPr[i] != previous.CPr[i])) ret.Append($"{("cp0." + i)}={CPr[i]:X16};");
                    if (i < 32 && (FPr[i] != previous.FPr[i])) ret.Append($"{("f" + i)}={FPr[i]:X16};");
                }
                if (HI != previous.HI) ret.Append($"hi={HI:X16};");
                if (LO != previous.LO) ret.Append($"lo={LO:X16};");
                if (FCR31 != previous.FCR31) ret.Append($"fcr31={FCR31:X8};");
                return ret.ToString();
            }

            public void LoadFromString(string source)
            {
                foreach (string token in source.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = token.IndexOf('='); if (equals < 0) continue;
                    string name = token.Substring(0, equals); string value = token.Substring(equals + 1);
                    if (name == "pc") { Position = Convert.ToUInt64(value, 16); continue; }
                    if (name == "raw") { MemoryValue = (uint)Convert.ToUInt64(value, 16); continue; }

                    if (name == "hi") { HI = Convert.ToUInt64(value, 16); continue; }
                    if (name == "lo") { LO = Convert.ToUInt64(value, 16); continue; }
                    if (name == "fcr31") { FCR31 = Convert.ToUInt32(value, 16); continue; }
                    for (int i = 0; i < 32; i++)
                    {
                        if (i < 32 && name == ("r" + i)) { GPr[i] = Convert.ToUInt64(value, 16); break; }
                        if (i < 32 && name == ("cp0." + i)) { CPr[i] = Convert.ToUInt64(value, 16); break; }
                        if (i < 32 && name == ("f" + i)) { FPr[i] = Convert.ToUInt64(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[800];
                writeBytes(ret, 0, (ulong)Position);
                writeBytes(ret, 8, MemoryValue);
                for (int i = 0; i < 32; i++)
                {
                    writeBytes(ret, 12 + i * 8, GPr[i]);
                    writeBytes(ret, 268 + i * 8, CPr[i]);
                    writeBytes(ret, 524 + i * 8, FPr[i]);
                }
                writeBytes(ret, 780, HI);
                writeBytes(ret, 788, LO);
                writeBytes(ret, 796, FCR31);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[12];
                writeBytes(ret, 0, (ulong)Position);
                writeBytes(ret, 8, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameVR4300 previous)
            {
                byte[] ret = new byte[813];
                writeBytes(ret, 0, (ulong)Position);
                writeBytes(ret, 8, MemoryValue);
                int offset = 25; int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 8;
                    }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if (CPr[i] != previous.CPr[i])
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, CPr[i]);
                        offset += 8;
                    }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if (FPr[i] != previous.FPr[i])
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, FPr[i]);
                        offset += 8;
                    }
                }
                if (HI != previous.HI)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, HI); offset += 8;
                }
                index++;
                if (LO != previous.LO)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, LO); offset += 8;
                }
                index++;
                if (FCR31 != previous.FCR31)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, FCR31); offset += 4;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt64(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 32; i++) { GPr[i] = reader.ReadUInt64(); }
                for (int i = 0; i < 32; i++) { CPr[i] = reader.ReadUInt64(); }
                for (int i = 0; i < 32; i++) { FPr[i] = reader.ReadUInt64(); }
                HI = reader.ReadUInt64();
                LO = reader.ReadUInt64();
                FCR31 = reader.ReadUInt32();

            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt64(); MemoryValue = reader.ReadUInt32();

            }

            public void ReadChanges(BinaryReader reader, SessionFrameVR4300 previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt64(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(13);
                if (mask.Length != 13) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt64(); }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { CPr[i] = reader.ReadUInt64(); }
                }
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { FPr[i] = reader.ReadUInt64(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) HI = reader.ReadUInt64();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) LO = reader.ReadUInt64();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) FCR31 = reader.ReadUInt32();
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
