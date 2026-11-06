using PX86.N64Emulator.Memory;
using PX86.N64Emulator.HWController;
using System;
using System.IO;
using System.Text;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameRSP
        {
            private readonly RSP rsp;
            private uint Position;
            private uint MemoryValue;

            private readonly uint[] GPr = new uint[32];
            private readonly ushort[] Vector = new ushort[256];
            private readonly ulong[] ACC = new ulong[8];
            private ushort VCO;
            private ushort VCC;
            private byte VCE;
            private uint DivIn;
            private uint DivOut;
            private byte DivHigh;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameRSP(RSP processor) { rsp = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(rsp.State->PC & 0xffc));
                MemoryValue = word0 ?? (uint)(*(uint*)(RAM.SPIMEMPtr + (rsp.State->PC & 0xffc)));

                for (int i = 0; i < 32; i++)
                {
                    GPr[i] = rsp.State->Gpr[i];
                    for (int lane = 0; lane < 8; lane++) Vector[i * 8 + lane] = rsp.State->Vector[i * 8 + lane];
                    if (i < 8) ACC[i] = unchecked((ulong)RSP.AccumulatorValue(rsp.State, i));
                }
                VCO = (ushort)(rsp.State->Vco);
                VCC = (ushort)(rsp.State->Vcc);
                VCE = (byte)(rsp.State->Vce);
                DivIn = (uint)(unchecked((uint)rsp.State->DividerInput));
                DivOut = (uint)(unchecked((uint)rsp.State->DividerResult));
                DivHigh = (byte)(rsp.State->DividerHigh);
            }

            public void CopyFrame(SessionFrameRSP source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;

                for (int i = 0; i < 256; i++)
                {
                    if (i < 32) GPr[i] = source.GPr[i];
                    Vector[i] = source.Vector[i];
                    if (i < 8) ACC[i] = source.ACC[i];
                }
                VCO = source.VCO;
                VCC = source.VCC;
                VCE = source.VCE;
                DivIn = source.DivIn;
                DivOut = source.DivOut;
                DivHigh = source.DivHigh;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};mips={PX86.RSP.Disassemble(MemoryValue)};");
                for (int i = 0; i < 256; i++)
                {
                    if (i < 32) ret.Append($"{("r" + i)}={GPr[i]:X8};");
                    if (i < 256) ret.Append($"{("v" + (i / 8) + "[" + (i % 8) + "]")}={Vector[i]:X4};");
                    if (i < 8) ret.Append($"{("acc" + i)}={ACC[i]:X16};");
                }
                ret.Append($"vco={VCO:X4};");
                ret.Append($"vcc={VCC:X4};");
                ret.Append($"vce={VCE:X2};");
                ret.Append($"divin={DivIn:X8};");
                ret.Append($"divout={DivOut:X8};");
                ret.Append($"divhigh={DivHigh:X2};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameRSP previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 256; i++)
                {
                    if (i < 32 && (GPr[i] != previous.GPr[i])) ret.Append($"{("r" + i)}={GPr[i]:X8};");
                    if (i < 256 && (Vector[i] != previous.Vector[i])) ret.Append($"{("v" + (i / 8) + "[" + (i % 8) + "]")}={Vector[i]:X4};");
                    if (i < 8 && (ACC[i] != previous.ACC[i])) ret.Append($"{("acc" + i)}={ACC[i]:X16};");
                }
                if (VCO != previous.VCO) ret.Append($"vco={VCO:X4};");
                if (VCC != previous.VCC) ret.Append($"vcc={VCC:X4};");
                if (VCE != previous.VCE) ret.Append($"vce={VCE:X2};");
                if (DivIn != previous.DivIn) ret.Append($"divin={DivIn:X8};");
                if (DivOut != previous.DivOut) ret.Append($"divout={DivOut:X8};");
                if (DivHigh != previous.DivHigh) ret.Append($"divhigh={DivHigh:X2};");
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

                    if (name == "vco") { VCO = Convert.ToUInt16(value, 16); continue; }
                    if (name == "vcc") { VCC = Convert.ToUInt16(value, 16); continue; }
                    if (name == "vce") { VCE = Convert.ToByte(value, 16); continue; }
                    if (name == "divin") { DivIn = Convert.ToUInt32(value, 16); continue; }
                    if (name == "divout") { DivOut = Convert.ToUInt32(value, 16); continue; }
                    if (name == "divhigh") { DivHigh = Convert.ToByte(value, 16); continue; }
                    for (int i = 0; i < 256; i++)
                    {
                        if (i < 32 && name == ("r" + i)) { GPr[i] = Convert.ToUInt32(value, 16); break; }
                        if (i < 256 && name == ("v" + (i / 8) + "[" + (i % 8) + "]")) { Vector[i] = Convert.ToUInt16(value, 16); break; }
                        if (i < 8 && name == ("acc" + i)) { ACC[i] = Convert.ToUInt64(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[726];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 256; i++)
                {
                    if (i < 32) { writeBytes(ret, 8 + i * 4, GPr[i]); }
                    writeBytes(ret, 136 + i * 2, Vector[i]);
                    if (i < 8) { writeBytes(ret, 648 + i * 8, ACC[i]); }
                }
                writeBytes(ret, 712, VCO);
                writeBytes(ret, 714, VCC);
                writeBytes(ret, 716, VCE);
                writeBytes(ret, 717, DivIn);
                writeBytes(ret, 721, DivOut);
                writeBytes(ret, 725, DivHigh);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameRSP previous)
            {
                byte[] ret = new byte[764];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 46; int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 4;
                    }
                }
                for (int i = 0; i < 256; i++, index++)
                {
                    if (Vector[i] != previous.Vector[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Vector[i]);
                        offset += 2;
                    }
                }
                for (int i = 0; i < 8; i++, index++)
                {
                    if (ACC[i] != previous.ACC[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, ACC[i]);
                        offset += 8;
                    }
                }
                if (VCO != previous.VCO)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, VCO); offset += 2;
                }
                index++;
                if (VCC != previous.VCC)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, VCC); offset += 2;
                }
                index++;
                if (VCE != previous.VCE)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, VCE); offset += 1;
                }
                index++;
                if (DivIn != previous.DivIn)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, DivIn); offset += 4;
                }
                index++;
                if (DivOut != previous.DivOut)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, DivOut); offset += 4;
                }
                index++;
                if (DivHigh != previous.DivHigh)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, DivHigh); offset += 1;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 32; i++) { GPr[i] = reader.ReadUInt32(); }
                for (int i = 0; i < 256; i++) { Vector[i] = reader.ReadUInt16(); }
                for (int i = 0; i < 8; i++) { ACC[i] = reader.ReadUInt64(); }
                VCO = reader.ReadUInt16();
                VCC = reader.ReadUInt16();
                VCE = reader.ReadByte();
                DivIn = reader.ReadUInt32();
                DivOut = reader.ReadUInt32();
                DivHigh = reader.ReadByte();

            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();

            }

            public void ReadChanges(BinaryReader reader, SessionFrameRSP previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(38);
                if (mask.Length != 38) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 256; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { Vector[i] = reader.ReadUInt16(); }
                }
                for (int i = 0; i < 8; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { ACC[i] = reader.ReadUInt64(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) VCO = reader.ReadUInt16();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) VCC = reader.ReadUInt16();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) VCE = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) DivIn = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) DivOut = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) DivHigh = reader.ReadByte();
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
