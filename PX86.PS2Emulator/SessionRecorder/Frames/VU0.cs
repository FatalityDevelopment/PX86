using VU0Processor = PX86.PS2Emulator.VU.VU0.VU0;
using System;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameVU0
        {
            private readonly VU0Processor vu0;
            private uint Position;
            private uint MemoryValue;
            private uint MemoryValueUpper;

            private struct VectorFloat { public uint X, Y, Z, W; }
            private readonly VectorFloat[] VF = new VectorFloat[32];
            private readonly ushort[] VI = new ushort[16];
            private uint ACCx;
            private uint ACCy;
            private uint ACCz;
            private uint ACCw;
            private uint I;
            private uint Q;
            private uint P;
            private uint R;
            private uint STATUS;
            private uint MAC;
            private uint CLIP;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return ( (ulong)MemoryValueUpper << 32) | MemoryValue; } }
            public SessionFrameVU0(VU0Processor processor) { vu0 = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(unchecked((uint)vu0.Position)));
                MemoryValue = word0 ?? (uint)(0);
                MemoryValueUpper = word1 ?? (uint)(0);

                for (int i = 0; i < 32; i++)
                {
                    VF[i].X = vu0.v0registers->VF[i].uiX; VF[i].Y = vu0.v0registers->VF[i].uiY; VF[i].Z = vu0.v0registers->VF[i].uiZ; VF[i].W = vu0.v0registers->VF[i].uiW;
                    if (i < 16) { VI[i] = (ushort)(unchecked((ushort)vu0.v0registers->VI[i])); }
                }
                ACCx = (uint)(vu0.v0registers->ACC.uiX);
                ACCy = (uint)(vu0.v0registers->ACC.uiY);
                ACCz = (uint)(vu0.v0registers->ACC.uiZ);
                ACCw = (uint)(vu0.v0registers->ACC.uiW);
                I = (uint)(vu0.v0registers->IRaw);
                Q = (uint)(BitConverter.SingleToUInt32Bits(vu0.v0registers->Q));
                P = (uint)(BitConverter.SingleToUInt32Bits(vu0.v0registers->P));
                R = (uint)(vu0.v0registers->R);
                STATUS = (uint)(vu0.v0registers->STATUS);
                MAC = (uint)(vu0.v0registers->MAC);
                CLIP = (uint)(vu0.v0registers->CLIP);
            }

            public void CopyFrame(SessionFrameVU0 source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                MemoryValueUpper = source.MemoryValueUpper;

                for (int i = 0; i < 32; i++)
                {
                    VF[i] = source.VF[i];
                    if (i < 16) VI[i] = source.VI[i];
                }
                ACCx = source.ACCx;
                ACCy = source.ACCy;
                ACCz = source.ACCz;
                ACCw = source.ACCw;
                I = source.I;
                Q = source.Q;
                P = source.P;
                R = source.R;
                STATUS = source.STATUS;
                MAC = source.MAC;
                CLIP = source.CLIP;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};upper={MemoryValueUpper:X8};mips={PX86.MicroUpperAsm.Disassemble(MemoryValueUpper)} | {PX86.MicroLowerAsm.Disassemble(MemoryValue)};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32) ret.Append($"{("vf" + i)}={VF[i].W:X8}{VF[i].Z:X8}{VF[i].Y:X8}{VF[i].X:X8};");
                    if (i < 16) ret.Append($"{("vi" + i)}={VI[i]:X4};");
                }
                ret.Append($"accx={ACCx:X8};");
                ret.Append($"accy={ACCy:X8};");
                ret.Append($"accz={ACCz:X8};");
                ret.Append($"accw={ACCw:X8};");
                ret.Append($"i={I:X8};");
                ret.Append($"q={Q:X8};");
                ret.Append($"p={P:X8};");
                ret.Append($"r={R:X8};");
                ret.Append($"status={STATUS:X8};");
                ret.Append($"mac={MAC:X8};");
                ret.Append($"clip={CLIP:X8};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameVU0 previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};upper={MemoryValueUpper:X8};");
                for (int i = 0; i < 32; i++)
                {
                    if (i < 32 && (VF[i].X != previous.VF[i].X || VF[i].Y != previous.VF[i].Y || VF[i].Z != previous.VF[i].Z || VF[i].W != previous.VF[i].W)) ret.Append($"{("vf" + i)}={VF[i].W:X8}{VF[i].Z:X8}{VF[i].Y:X8}{VF[i].X:X8};");
                    if (i < 16 && (VI[i] != previous.VI[i])) ret.Append($"{("vi" + i)}={VI[i]:X4};");
                }
                if (ACCx != previous.ACCx) ret.Append($"accx={ACCx:X8};");
                if (ACCy != previous.ACCy) ret.Append($"accy={ACCy:X8};");
                if (ACCz != previous.ACCz) ret.Append($"accz={ACCz:X8};");
                if (ACCw != previous.ACCw) ret.Append($"accw={ACCw:X8};");
                if (I != previous.I) ret.Append($"i={I:X8};");
                if (Q != previous.Q) ret.Append($"q={Q:X8};");
                if (P != previous.P) ret.Append($"p={P:X8};");
                if (R != previous.R) ret.Append($"r={R:X8};");
                if (STATUS != previous.STATUS) ret.Append($"status={STATUS:X8};");
                if (MAC != previous.MAC) ret.Append($"mac={MAC:X8};");
                if (CLIP != previous.CLIP) ret.Append($"clip={CLIP:X8};");
                return ret.ToString();
            }

            public void LoadFromString(string source)
            {
                foreach (string token in source.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = token.IndexOf('='); if (equals < 0) continue;
                    string name = token.Substring(0, equals); string value = token.Substring(equals + 1);
                    if (name == "pc") { Position = Convert.ToUInt32(value, 16); continue; }
                    if (name == "raw") { ulong raw = Convert.ToUInt64(value, 16); MemoryValue = (uint)raw; if (value.Length > 8) MemoryValueUpper = (uint)(raw >> 32); continue; }
                    if (name == "upper") { MemoryValueUpper = Convert.ToUInt32(value, 16); continue; }

                    if (name == "accx") { ACCx = Convert.ToUInt32(value, 16); continue; }
                    if (name == "accy") { ACCy = Convert.ToUInt32(value, 16); continue; }
                    if (name == "accz") { ACCz = Convert.ToUInt32(value, 16); continue; }
                    if (name == "accw") { ACCw = Convert.ToUInt32(value, 16); continue; }
                    if (name == "i") { I = Convert.ToUInt32(value, 16); continue; }
                    if (name == "q") { Q = Convert.ToUInt32(value, 16); continue; }
                    if (name == "p") { P = Convert.ToUInt32(value, 16); continue; }
                    if (name == "r") { R = Convert.ToUInt32(value, 16); continue; }
                    if (name == "status") { STATUS = Convert.ToUInt32(value, 16); continue; }
                    if (name == "mac") { MAC = Convert.ToUInt32(value, 16); continue; }
                    if (name == "clip") { CLIP = Convert.ToUInt32(value, 16); continue; }
                    for (int i = 0; i < 32; i++)
                    {
                        if (i < 32 && name == ("vf" + i)) { VF[i].X = Convert.ToUInt32(value.Substring(24, 8), 16); VF[i].Y = Convert.ToUInt32(value.Substring(16, 8), 16); VF[i].Z = Convert.ToUInt32(value.Substring(8, 8), 16); VF[i].W = Convert.ToUInt32(value.Substring(0, 8), 16); break; }
                        if (i < 16 && name == ("vi" + i)) { VI[i] = Convert.ToUInt16(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[600];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, MemoryValueUpper);
                for (int i = 0; i < 32; i++)
                {
                    writeBytes(ret, 12 + i * 16, VF[i].X); writeBytes(ret, 12 + i * 16 + 4, VF[i].Y); writeBytes(ret, 12 + i * 16 + 8, VF[i].Z); writeBytes(ret, 12 + i * 16 + 12, VF[i].W);
                    if (i < 16) { writeBytes(ret, 524 + i * 2, VI[i]); }
                }
                writeBytes(ret, 556, ACCx);
                writeBytes(ret, 560, ACCy);
                writeBytes(ret, 564, ACCz);
                writeBytes(ret, 568, ACCw);
                writeBytes(ret, 572, I);
                writeBytes(ret, 576, Q);
                writeBytes(ret, 580, P);
                writeBytes(ret, 584, R);
                writeBytes(ret, 588, STATUS);
                writeBytes(ret, 592, MAC);
                writeBytes(ret, 596, CLIP);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[12];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, MemoryValueUpper);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameVU0 previous)
            {
                byte[] ret = new byte[608];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, MemoryValueUpper);
                int offset = 20; int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (VF[i].X != previous.VF[i].X || VF[i].Y != previous.VF[i].Y || VF[i].Z != previous.VF[i].Z || VF[i].W != previous.VF[i].W)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, VF[i].X); writeBytes(ret, offset + 4, VF[i].Y); writeBytes(ret, offset + 8, VF[i].Z); writeBytes(ret, offset + 12, VF[i].W);
                        offset += 16;
                    }
                }
                for (int i = 0; i < 16; i++, index++)
                {
                    if (VI[i] != previous.VI[i])
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, VI[i]);
                        offset += 2;
                    }
                }
                if (ACCx != previous.ACCx)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, ACCx); offset += 4;
                }
                index++;
                if (ACCy != previous.ACCy)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, ACCy); offset += 4;
                }
                index++;
                if (ACCz != previous.ACCz)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, ACCz); offset += 4;
                }
                index++;
                if (ACCw != previous.ACCw)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, ACCw); offset += 4;
                }
                index++;
                if (I != previous.I)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, I); offset += 4;
                }
                index++;
                if (Q != previous.Q)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, Q); offset += 4;
                }
                index++;
                if (P != previous.P)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, P); offset += 4;
                }
                index++;
                if (R != previous.R)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, R); offset += 4;
                }
                index++;
                if (STATUS != previous.STATUS)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, STATUS); offset += 4;
                }
                index++;
                if (MAC != previous.MAC)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, MAC); offset += 4;
                }
                index++;
                if (CLIP != previous.CLIP)
                {
                    ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, CLIP); offset += 4;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();
                for (int i = 0; i < 32; i++) { VF[i].X = reader.ReadUInt32(); VF[i].Y = reader.ReadUInt32(); VF[i].Z = reader.ReadUInt32(); VF[i].W = reader.ReadUInt32(); }
                for (int i = 0; i < 16; i++) { VI[i] = reader.ReadUInt16(); }
                ACCx = reader.ReadUInt32();
                ACCy = reader.ReadUInt32();
                ACCz = reader.ReadUInt32();
                ACCw = reader.ReadUInt32();
                I = reader.ReadUInt32();
                Q = reader.ReadUInt32();
                P = reader.ReadUInt32();
                R = reader.ReadUInt32();
                STATUS = reader.ReadUInt32();
                MAC = reader.ReadUInt32();
                CLIP = reader.ReadUInt32();

            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();

            }

            public void ReadChanges(BinaryReader reader, SessionFrameVU0 previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(8);
                if (mask.Length != 8) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { VF[i].X = reader.ReadUInt32(); VF[i].Y = reader.ReadUInt32(); VF[i].Z = reader.ReadUInt32(); VF[i].W = reader.ReadUInt32(); }
                }
                for (int i = 0; i < 16; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { VI[i] = reader.ReadUInt16(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) ACCx = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) ACCy = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) ACCz = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) ACCw = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) I = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) Q = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) P = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) R = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) STATUS = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) MAC = reader.ReadUInt32();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) CLIP = reader.ReadUInt32();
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
