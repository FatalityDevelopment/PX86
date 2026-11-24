using System.Globalization;
using System.IO;
using System.Text;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed class SessionFrameGekko
        {
            private readonly Processor gekko;
            public uint CpuPosition;
            public uint MemoryVal;

            // Full architectural register contents, including both floating-point lanes.
            private readonly uint[] GPr = new uint[32];
            private readonly ulong[] FPr = new ulong[64];
            private readonly uint[] SPr = new uint[1024];
            private readonly uint[] SR = new uint[16];
            private readonly uint[] Control = new uint[3];

            public SessionFrameGekko(Processor processor)
            {
                gekko = processor;
            }

            public void CaptureFrame(uint? address = null, uint? word0 = null, uint? word1 = null)
            {
                CpuPosition = address ?? (gekko.runState->BaseAddress + (gekko.runState->GlobalIndex << 2));
                MemoryVal = word0 ?? gekko.execRAM[gekko.runState->GlobalIndex];
                for (int i = 0; i < 32; i++)
                    GPr[i] = gekko.GPr[i].u32;
                for (int i = 0; i < 64; i++)
                    FPr[i] = (i & 1) == 0 ? gekko.FPr[i >> 1].u64 : gekko.FPr[i >> 1].ps1Bits;
                for (int i = 0; i < 1024; i++)
                    SPr[i] = gekko.SPr[i];
                for (int i = 0; i < 16; i++)
                    SR[i] = gekko.SR[i];
                for (int i = 0; i < 3; i++)
                    Control[i] = i switch { 0 => *gekko.CR, 1 => *gekko.MSR, _ => *gekko.FPSCR };
            }

            public void CopyFrame(SessionFrameGekko source)
            {
                CpuPosition = source.CpuPosition;
                MemoryVal = source.MemoryVal;
                Array.Copy(source.GPr, GPr, 32);
                Array.Copy(source.FPr, FPr, 64);
                Array.Copy(source.SPr, SPr, 1024);
                Array.Copy(source.SR, SR, 16);
                Array.Copy(source.Control, Control, 3);
            }

            public override string ToString()
            {
                StringBuilder text = new($"pc={CpuPosition:X8};raw={MemoryVal:X8};");
                for (int i = 0; i < 32; i++)
                    text.Append($"r{i}").Append('=').Append(GPr[i].ToString("X8")).Append(';');
                for (int i = 0; i < 64; i++)
                    text.Append($"f{i >> 1}.ps{i & 1}").Append('=').Append(FPr[i].ToString("X16")).Append(';');
                for (int i = 0; i < 1024; i++)
                    text.Append($"spr{i}").Append('=').Append(SPr[i].ToString("X8")).Append(';');
                for (int i = 0; i < 16; i++)
                    text.Append($"sr{i}").Append('=').Append(SR[i].ToString("X8")).Append(';');
                for (int i = 0; i < 3; i++)
                    text.Append((i switch { 0 => "cr", 1 => "msr", _ => "fpscr" })).Append('=').Append(Control[i].ToString("X8")).Append(';');
                return text.ToString();
            }

            public string ChangesString(SessionFrameGekko previous)
            {
                StringBuilder text = new($"pc={CpuPosition:X8};raw={MemoryVal:X8};");
                for (int i = 0; i < 32; i++)
                    if (GPr[i] != previous.GPr[i])
                        text.Append($"r{i}").Append('=').Append(GPr[i].ToString("X8")).Append(';');
                for (int i = 0; i < 64; i++)
                    if (FPr[i] != previous.FPr[i])
                        text.Append($"f{i >> 1}.ps{i & 1}").Append('=').Append(FPr[i].ToString("X16")).Append(';');
                for (int i = 0; i < 1024; i++)
                    if (SPr[i] != previous.SPr[i])
                        text.Append($"spr{i}").Append('=').Append(SPr[i].ToString("X8")).Append(';');
                for (int i = 0; i < 16; i++)
                    if (SR[i] != previous.SR[i])
                        text.Append($"sr{i}").Append('=').Append(SR[i].ToString("X8")).Append(';');
                for (int i = 0; i < 3; i++)
                    if (Control[i] != previous.Control[i])
                        text.Append((i switch { 0 => "cr", 1 => "msr", _ => "fpscr" })).Append('=').Append(Control[i].ToString("X8")).Append(';');
                return text.ToString();
            }

            public void LoadFromString(string source)
            {
                foreach (string token in source.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = token.IndexOf('=');
                    if (equals < 0)
                        throw new InvalidDataException("Invalid Gekko frame field.");
                    string name = token[..equals];
                    string value = token[(equals + 1)..];
                    if (name == "pc") { CpuPosition = uint.Parse(value, NumberStyles.HexNumber); continue; }
                    if (name == "raw") { MemoryVal = uint.Parse(value, NumberStyles.HexNumber); continue; }
                    bool matched = false;
                    for (int i = 0; i < 32; i++)
                    {
                        if (name != $"r{i}")
                            continue;
                        GPr[i] = uint.Parse(value, NumberStyles.HexNumber);
                        matched = true;
                        break;
                    }
                    for (int i = 0; i < 64; i++)
                    {
                        if (name != $"f{i >> 1}.ps{i & 1}")
                            continue;
                        FPr[i] = ulong.Parse(value, NumberStyles.HexNumber);
                        matched = true;
                        break;
                    }
                    for (int i = 0; i < 1024; i++)
                    {
                        if (name != $"spr{i}")
                            continue;
                        SPr[i] = uint.Parse(value, NumberStyles.HexNumber);
                        matched = true;
                        break;
                    }
                    for (int i = 0; i < 16; i++)
                    {
                        if (name != $"sr{i}")
                            continue;
                        SR[i] = uint.Parse(value, NumberStyles.HexNumber);
                        matched = true;
                        break;
                    }
                    for (int i = 0; i < 3; i++)
                    {
                        if (name != (i switch { 0 => "cr", 1 => "msr", _ => "fpscr" }))
                            continue;
                        Control[i] = uint.Parse(value, NumberStyles.HexNumber);
                        matched = true;
                        break;
                    }
                    if (!matched)
                        throw new InvalidDataException("Unknown Gekko frame register: " + name);
                }
            }

            public byte[] ToBytes()
            {
                using MemoryStream stream = new();
                using BinaryWriter writer = new(stream);
                writer.Write(CpuPosition);
                writer.Write(MemoryVal);
                for (int i = 0; i < 32; i++)
                    writer.Write(GPr[i]);
                for (int i = 0; i < 64; i++)
                    writer.Write(FPr[i]);
                for (int i = 0; i < 1024; i++)
                    writer.Write(SPr[i]);
                for (int i = 0; i < 16; i++)
                    writer.Write(SR[i]);
                for (int i = 0; i < 3; i++)
                    writer.Write(Control[i]);
                return stream.ToArray();
            }

            public byte[] PathBytes()
            {
                byte[] data = new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data, CpuPosition);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), MemoryVal);
                return data;
            }

            public byte[] ChangedBytes(SessionFrameGekko previous)
            {
                // Match the existing frame format: PC, opcode, register-change bitmask,
                // then changed values in architectural register order.
                byte[] mask = new byte[143];
                using MemoryStream stream = new();
                using BinaryWriter writer = new(stream);
                writer.Write(CpuPosition);
                writer.Write(MemoryVal);
                writer.Write(mask);
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                {
                    if (GPr[i] == previous.GPr[i])
                        continue;
                    mask[index >> 3] |= (byte)(1 << (index & 7));
                    writer.Write(GPr[i]);
                }
                for (int i = 0; i < 64; i++, index++)
                {
                    if (FPr[i] == previous.FPr[i])
                        continue;
                    mask[index >> 3] |= (byte)(1 << (index & 7));
                    writer.Write(FPr[i]);
                }
                for (int i = 0; i < 1024; i++, index++)
                {
                    if (SPr[i] == previous.SPr[i])
                        continue;
                    mask[index >> 3] |= (byte)(1 << (index & 7));
                    writer.Write(SPr[i]);
                }
                for (int i = 0; i < 16; i++, index++)
                {
                    if (SR[i] == previous.SR[i])
                        continue;
                    mask[index >> 3] |= (byte)(1 << (index & 7));
                    writer.Write(SR[i]);
                }
                for (int i = 0; i < 3; i++, index++)
                {
                    if (Control[i] == previous.Control[i])
                        continue;
                    mask[index >> 3] |= (byte)(1 << (index & 7));
                    writer.Write(Control[i]);
                }
                stream.Position = 8;
                writer.Write(mask);
                return stream.ToArray();
            }

            public void ReadFull(BinaryReader reader)
            {
                CpuPosition = reader.ReadUInt32();
                MemoryVal = reader.ReadUInt32();
                for (int i = 0; i < 32; i++)
                    GPr[i] = reader.ReadUInt32();
                for (int i = 0; i < 64; i++)
                    FPr[i] = reader.ReadUInt64();
                for (int i = 0; i < 1024; i++)
                    SPr[i] = reader.ReadUInt32();
                for (int i = 0; i < 16; i++)
                    SR[i] = reader.ReadUInt32();
                for (int i = 0; i < 3; i++)
                    Control[i] = reader.ReadUInt32();
            }

            public void ReadPath(BinaryReader reader)
            {
                CpuPosition = reader.ReadUInt32();
                MemoryVal = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameGekko previous)
            {
                CopyFrame(previous);
                CpuPosition = reader.ReadUInt32();
                MemoryVal = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(143);
                if (mask.Length != 143)
                    throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < 32; i++, index++)
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        GPr[i] = reader.ReadUInt32();
                for (int i = 0; i < 64; i++, index++)
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        FPr[i] = reader.ReadUInt64();
                for (int i = 0; i < 1024; i++, index++)
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        SPr[i] = reader.ReadUInt32();
                for (int i = 0; i < 16; i++, index++)
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        SR[i] = reader.ReadUInt32();
                for (int i = 0; i < 3; i++, index++)
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        Control[i] = reader.ReadUInt32();
            }
        }
    }
}
