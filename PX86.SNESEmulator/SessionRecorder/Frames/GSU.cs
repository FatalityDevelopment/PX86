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
        public sealed unsafe class SessionFrameGSU
        {
            private readonly GSUProcessor gsu;
            private uint Position;
            private uint MemoryValue;
            private readonly ushort[] GPr = new ushort[16];
            private ushort SFR;
            private byte PBR;
            private byte ROMBR;
            private byte RAMBR;
            private ushort CBR;
            private byte SCBR;
            private byte SCMR;
            private byte COLR;
            private byte POR;
            private byte CFGR;
            private byte CLSR;

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return MemoryValue; } }
            public SessionFrameGSU(GSUProcessor processor) { gsu = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(((uint)gsu.programBank << 16) | gsu.GPr[15].u16));
                MemoryValue = word0 ?? (uint)(gsu.pipeline);
                for (int i = 0; i < 16; i++)
                {
                    GPr[i] = (ushort)(gsu.GPr[i].u16);
                }
                SFR = (ushort)(gsu.status);
                PBR = (byte)(gsu.programBank);
                ROMBR = (byte)(gsu.romBank);
                RAMBR = (byte)(gsu.ramBank);
                CBR = (ushort)(gsu.cacheBase);
                SCBR = (byte)(gsu.screenBase);
                SCMR = (byte)(gsu.screenMode);
                COLR = (byte)(gsu.color);
                POR = (byte)(gsu.plotOptions);
                CFGR = (byte)(gsu.config);
                CLSR = (byte)(gsu.clockSelect);
            }

            public void CopyFrame(SessionFrameGSU source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                for (int i = 0; i < 16; i++)
                {
                    GPr[i] = source.GPr[i];
                }
                SFR = source.SFR;
                PBR = source.PBR;
                ROMBR = source.ROMBR;
                RAMBR = source.RAMBR;
                CBR = source.CBR;
                SCBR = source.SCBR;
                SCMR = source.SCMR;
                COLR = source.COLR;
                POR = source.POR;
                CFGR = source.CFGR;
                CLSR = source.CLSR;
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 16; i++)
                {
                    if (i < 16) ret.Append($"{("r" + i)}={GPr[i]:X4};");
                }
                ret.Append($"sfr={SFR:X4};");
                ret.Append($"pbr={PBR:X2};");
                ret.Append($"rombr={ROMBR:X2};");
                ret.Append($"rambr={RAMBR:X2};");
                ret.Append($"cbr={CBR:X4};");
                ret.Append($"scbr={SCBR:X2};");
                ret.Append($"scmr={SCMR:X2};");
                ret.Append($"colr={COLR:X2};");
                ret.Append($"por={POR:X2};");
                ret.Append($"cfgr={CFGR:X2};");
                ret.Append($"clsr={CLSR:X2};");
                return ret.ToString();
            }

            public string ChangesString(SessionFrameGSU previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};");
                for (int i = 0; i < 16; i++)
                {
                    if (i < 16 && (GPr[i] != previous.GPr[i])) ret.Append($"{("r" + i)}={GPr[i]:X4};");
                }
                if (SFR != previous.SFR) ret.Append($"sfr={SFR:X4};");
                if (PBR != previous.PBR) ret.Append($"pbr={PBR:X2};");
                if (ROMBR != previous.ROMBR) ret.Append($"rombr={ROMBR:X2};");
                if (RAMBR != previous.RAMBR) ret.Append($"rambr={RAMBR:X2};");
                if (CBR != previous.CBR) ret.Append($"cbr={CBR:X4};");
                if (SCBR != previous.SCBR) ret.Append($"scbr={SCBR:X2};");
                if (SCMR != previous.SCMR) ret.Append($"scmr={SCMR:X2};");
                if (COLR != previous.COLR) ret.Append($"colr={COLR:X2};");
                if (POR != previous.POR) ret.Append($"por={POR:X2};");
                if (CFGR != previous.CFGR) ret.Append($"cfgr={CFGR:X2};");
                if (CLSR != previous.CLSR) ret.Append($"clsr={CLSR:X2};");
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
                    if (name == "sfr") { SFR = Convert.ToUInt16(value, 16); continue; }
                    if (name == "pbr") { PBR = Convert.ToByte(value, 16); continue; }
                    if (name == "rombr") { ROMBR = Convert.ToByte(value, 16); continue; }
                    if (name == "rambr") { RAMBR = Convert.ToByte(value, 16); continue; }
                    if (name == "cbr") { CBR = Convert.ToUInt16(value, 16); continue; }
                    if (name == "scbr") { SCBR = Convert.ToByte(value, 16); continue; }
                    if (name == "scmr") { SCMR = Convert.ToByte(value, 16); continue; }
                    if (name == "colr") { COLR = Convert.ToByte(value, 16); continue; }
                    if (name == "por") { POR = Convert.ToByte(value, 16); continue; }
                    if (name == "cfgr") { CFGR = Convert.ToByte(value, 16); continue; }
                    if (name == "clsr") { CLSR = Convert.ToByte(value, 16); continue; }
                    for (int i = 0; i < 16; i++)
                    {
                        if (i < 16 && name == ("r" + i)) { GPr[i] = Convert.ToUInt16(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[53];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                for (int i = 0; i < 16; i++)
                {
                    writeBytes(ret, 8 + i * 2, GPr[i]);
                }
                writeBytes(ret, 40, SFR);
                writeBytes(ret, 42, PBR);
                writeBytes(ret, 43, ROMBR);
                writeBytes(ret, 44, RAMBR);
                writeBytes(ret, 45, CBR);
                writeBytes(ret, 47, SCBR);
                writeBytes(ret, 48, SCMR);
                writeBytes(ret, 49, COLR);
                writeBytes(ret, 50, POR);
                writeBytes(ret, 51, CFGR);
                writeBytes(ret, 52, CLSR);
                return ret;
            }

            public byte[] PathBytes()
            {
                byte[] ret = new byte[8];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                return ret;
            }

            public byte[] ChangedBytes(SessionFrameGSU previous)
            {
                byte[] ret = new byte[57];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                int offset = 12; int index = 0;
                for (int i = 0; i < 16; i++, index++)
                {
                    if (GPr[i] != previous.GPr[i])
                    {
                        ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, GPr[i]);
                        offset += 2;
                    }
                }
                if (SFR != previous.SFR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SFR); offset += 2;
                }
                index++;
                if (PBR != previous.PBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, PBR); offset += 1;
                }
                index++;
                if (ROMBR != previous.ROMBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, ROMBR); offset += 1;
                }
                index++;
                if (RAMBR != previous.RAMBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, RAMBR); offset += 1;
                }
                index++;
                if (CBR != previous.CBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, CBR); offset += 2;
                }
                index++;
                if (SCBR != previous.SCBR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SCBR); offset += 1;
                }
                index++;
                if (SCMR != previous.SCMR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, SCMR); offset += 1;
                }
                index++;
                if (COLR != previous.COLR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, COLR); offset += 1;
                }
                index++;
                if (POR != previous.POR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, POR); offset += 1;
                }
                index++;
                if (CFGR != previous.CFGR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, CFGR); offset += 1;
                }
                index++;
                if (CLSR != previous.CLSR)
                {
                    ret[8 + (index >> 3)] |= (byte)(1 << (index & 7));
                    writeBytes(ret, offset, CLSR); offset += 1;
                }
                index++;
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                for (int i = 0; i < 16; i++) { GPr[i] = reader.ReadUInt16(); }
                SFR = reader.ReadUInt16();
                PBR = reader.ReadByte();
                ROMBR = reader.ReadByte();
                RAMBR = reader.ReadByte();
                CBR = reader.ReadUInt16();
                SCBR = reader.ReadByte();
                SCMR = reader.ReadByte();
                COLR = reader.ReadByte();
                POR = reader.ReadByte();
                CFGR = reader.ReadByte();
                CLSR = reader.ReadByte();
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameGSU previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(4);
                if (mask.Length != 4) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 16; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) { GPr[i] = reader.ReadUInt16(); }
                }
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SFR = reader.ReadUInt16();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) PBR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) ROMBR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) RAMBR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) CBR = reader.ReadUInt16();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SCBR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) SCMR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) COLR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) POR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) CFGR = reader.ReadByte();
                index++;
                if ((mask[index >> 3] & (1 << (index & 7))) != 0) CLSR = reader.ReadByte();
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
