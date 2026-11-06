using PX86.N64Emulator.Memory;
using PX86.N64Emulator.HWController;
using System;
using System.IO;
using System.Text;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class SessionFrame
    {
        public sealed unsafe class SessionFrameRDP
        {
            private readonly DPC rdp;
            private uint Position;
            private uint MemoryValue;
            private uint MemoryValueUpper;
            private readonly uint[] Registers = new uint[42];

            private readonly DPC.TileDescriptor[] Tiles = new DPC.TileDescriptor[8];

            public uint CpuPosition { get { return Position; } }
            public ulong MemoryVal { get { return ( (ulong)MemoryValue << 32) | MemoryValueUpper; } }
            public SessionFrameRDP(DPC processor) { rdp = processor; }

            public void CaptureFrame(uint? recordAddress = null, uint? word0 = null, uint? word1 = null)
            {
                Position = (uint)(recordAddress.HasValue ? recordAddress.Value : (uint)(rdp.Current));
                MemoryValue = word0 ?? (uint)(0);
                MemoryValueUpper = word1 ?? (uint)(0);
                uint address = recordAddress ?? rdp.Current;
                if ((rdp.Status & 1) != 0)
                {
                    MemoryValue = *(uint*)(RAM.SPDMEMPtr + (address & 0xfff));
                    MemoryValueUpper = *(uint*)(RAM.SPDMEMPtr + ((address + 4) & 0xfff));
                }
                else if (address < RAM.InstalledRDRAMSize && RAM.InstalledRDRAMSize - address >= 8)
                {
                    MemoryValue = *(uint*)(RAM.RDRAMPtr + address);
                    MemoryValueUpper = *(uint*)(RAM.RDRAMPtr + address + 4);
                }
                if (word0.HasValue) MemoryValue = word0.Value;
                if (word1.HasValue) MemoryValueUpper = word1.Value;
                Array.Copy(rdp.Registers.u32, Registers, Registers.Length);
                Array.Copy(rdp.Tiles, Tiles, Tiles.Length);
            }

            public void CopyFrame(SessionFrameRDP source)
            {
                Position = source.Position; MemoryValue = source.MemoryValue;
                MemoryValueUpper = source.MemoryValueUpper;
                Array.Copy(source.Registers, Registers, Registers.Length);
                Array.Copy(source.Tiles, Tiles, Tiles.Length);
            }


            public override string ToString()
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};upper={MemoryValueUpper:X8};");
                ret.Append($"start={Registers[0]:X8};");
                ret.Append($"end={Registers[1]:X8};");
                ret.Append($"current={Registers[2]:X8};");
                ret.Append($"status={Registers[3]:X8};");
                ret.Append($"clock={Registers[4]:X8};");
                ret.Append($"bufferbusy={Registers[5]:X8};");
                ret.Append($"pipebusy={Registers[6]:X8};");
                ret.Append($"tmembusy={Registers[7]:X8};");
                ret.Append($"imageaddress={Registers[8]:X8};");
                ret.Append($"imagewidth={Registers[9]:X8};");
                ret.Append($"imagesize={Registers[10]:X8};");
                ret.Append($"depthaddress={Registers[11]:X8};");
                ret.Append($"textureaddress={Registers[12]:X8};");
                ret.Append($"texturewidth={Registers[13]:X8};");
                ret.Append($"texturesize={Registers[14]:X8};");
                ret.Append($"textureformat={Registers[15]:X8};");
                ret.Append($"fillcolor={Registers[16]:X8};");
                ret.Append($"primitivecolor={Registers[17]:X8};");
                ret.Append($"primitivelodfraction={Registers[18]:X8};");
                ret.Append($"primitivedepth={Registers[19]:X8};");
                ret.Append($"primitivedelta={Registers[20]:X8};");
                ret.Append($"environmentcolor={Registers[21]:X8};");
                ret.Append($"blendcolor={Registers[22]:X8};");
                ret.Append($"fogcolor={Registers[23]:X8};");
                ret.Append($"keycenter={Registers[24]:X8};");
                ret.Append($"keyscale={Registers[25]:X8};");
                ret.Append($"keywidthgb={Registers[26]:X8};");
                ret.Append($"keywidthr={Registers[27]:X8};");
                ret.Append($"convertk0={Registers[28]:X8};");
                ret.Append($"convertk1={Registers[29]:X8};");
                ret.Append($"convertk2={Registers[30]:X8};");
                ret.Append($"convertk3={Registers[31]:X8};");
                ret.Append($"convertk4={Registers[32]:X8};");
                ret.Append($"convertk5={Registers[33]:X8};");
                ret.Append($"combinehigh={Registers[34]:X8};");
                ret.Append($"combinelow={Registers[35]:X8};");
                ret.Append($"othermodeshigh={Registers[36]:X8};");
                ret.Append($"othermodeslow={Registers[37]:X8};");
                ret.Append($"scissorleft={Registers[38]:X8};");
                ret.Append($"scissortop={Registers[39]:X8};");
                ret.Append($"scissorright={Registers[40]:X8};");
                ret.Append($"scissorbottom={Registers[41]:X8};");
                for (int i = 0; i < 8; i++)
                {
                    ret.Append($"tile{i}.Format={Tiles[i].Format:X8};");
                    ret.Append($"tile{i}.Size={Tiles[i].Size:X8};");
                    ret.Append($"tile{i}.Line={Tiles[i].Line:X8};");
                    ret.Append($"tile{i}.Tmem={Tiles[i].Tmem:X8};");
                    ret.Append($"tile{i}.Palette={Tiles[i].Palette:X8};");
                    ret.Append($"tile{i}.ClampT={Tiles[i].ClampT:X8};");
                    ret.Append($"tile{i}.MirrorT={Tiles[i].MirrorT:X8};");
                    ret.Append($"tile{i}.MaskT={Tiles[i].MaskT:X8};");
                    ret.Append($"tile{i}.ShiftT={Tiles[i].ShiftT:X8};");
                    ret.Append($"tile{i}.ClampS={Tiles[i].ClampS:X8};");
                    ret.Append($"tile{i}.MirrorS={Tiles[i].MirrorS:X8};");
                    ret.Append($"tile{i}.MaskS={Tiles[i].MaskS:X8};");
                    ret.Append($"tile{i}.ShiftS={Tiles[i].ShiftS:X8};");
                    ret.Append($"tile{i}.Uls={Tiles[i].Uls:X8};");
                    ret.Append($"tile{i}.Ult={Tiles[i].Ult:X8};");
                    ret.Append($"tile{i}.Lrs={Tiles[i].Lrs:X8};");
                    ret.Append($"tile{i}.Lrt={Tiles[i].Lrt:X8};");
                }
                return ret.ToString();
            }

            public string ChangesString(SessionFrameRDP previous)
            {
                StringBuilder ret = new StringBuilder($"pc={Position:X8};raw={MemoryValue:X8};upper={MemoryValueUpper:X8};");
                if (Registers[0] != previous.Registers[0]) ret.Append($"start={Registers[0]:X8};");
                if (Registers[1] != previous.Registers[1]) ret.Append($"end={Registers[1]:X8};");
                if (Registers[2] != previous.Registers[2]) ret.Append($"current={Registers[2]:X8};");
                if (Registers[3] != previous.Registers[3]) ret.Append($"status={Registers[3]:X8};");
                if (Registers[4] != previous.Registers[4]) ret.Append($"clock={Registers[4]:X8};");
                if (Registers[5] != previous.Registers[5]) ret.Append($"bufferbusy={Registers[5]:X8};");
                if (Registers[6] != previous.Registers[6]) ret.Append($"pipebusy={Registers[6]:X8};");
                if (Registers[7] != previous.Registers[7]) ret.Append($"tmembusy={Registers[7]:X8};");
                if (Registers[8] != previous.Registers[8]) ret.Append($"imageaddress={Registers[8]:X8};");
                if (Registers[9] != previous.Registers[9]) ret.Append($"imagewidth={Registers[9]:X8};");
                if (Registers[10] != previous.Registers[10]) ret.Append($"imagesize={Registers[10]:X8};");
                if (Registers[11] != previous.Registers[11]) ret.Append($"depthaddress={Registers[11]:X8};");
                if (Registers[12] != previous.Registers[12]) ret.Append($"textureaddress={Registers[12]:X8};");
                if (Registers[13] != previous.Registers[13]) ret.Append($"texturewidth={Registers[13]:X8};");
                if (Registers[14] != previous.Registers[14]) ret.Append($"texturesize={Registers[14]:X8};");
                if (Registers[15] != previous.Registers[15]) ret.Append($"textureformat={Registers[15]:X8};");
                if (Registers[16] != previous.Registers[16]) ret.Append($"fillcolor={Registers[16]:X8};");
                if (Registers[17] != previous.Registers[17]) ret.Append($"primitivecolor={Registers[17]:X8};");
                if (Registers[18] != previous.Registers[18]) ret.Append($"primitivelodfraction={Registers[18]:X8};");
                if (Registers[19] != previous.Registers[19]) ret.Append($"primitivedepth={Registers[19]:X8};");
                if (Registers[20] != previous.Registers[20]) ret.Append($"primitivedelta={Registers[20]:X8};");
                if (Registers[21] != previous.Registers[21]) ret.Append($"environmentcolor={Registers[21]:X8};");
                if (Registers[22] != previous.Registers[22]) ret.Append($"blendcolor={Registers[22]:X8};");
                if (Registers[23] != previous.Registers[23]) ret.Append($"fogcolor={Registers[23]:X8};");
                if (Registers[24] != previous.Registers[24]) ret.Append($"keycenter={Registers[24]:X8};");
                if (Registers[25] != previous.Registers[25]) ret.Append($"keyscale={Registers[25]:X8};");
                if (Registers[26] != previous.Registers[26]) ret.Append($"keywidthgb={Registers[26]:X8};");
                if (Registers[27] != previous.Registers[27]) ret.Append($"keywidthr={Registers[27]:X8};");
                if (Registers[28] != previous.Registers[28]) ret.Append($"convertk0={Registers[28]:X8};");
                if (Registers[29] != previous.Registers[29]) ret.Append($"convertk1={Registers[29]:X8};");
                if (Registers[30] != previous.Registers[30]) ret.Append($"convertk2={Registers[30]:X8};");
                if (Registers[31] != previous.Registers[31]) ret.Append($"convertk3={Registers[31]:X8};");
                if (Registers[32] != previous.Registers[32]) ret.Append($"convertk4={Registers[32]:X8};");
                if (Registers[33] != previous.Registers[33]) ret.Append($"convertk5={Registers[33]:X8};");
                if (Registers[34] != previous.Registers[34]) ret.Append($"combinehigh={Registers[34]:X8};");
                if (Registers[35] != previous.Registers[35]) ret.Append($"combinelow={Registers[35]:X8};");
                if (Registers[36] != previous.Registers[36]) ret.Append($"othermodeshigh={Registers[36]:X8};");
                if (Registers[37] != previous.Registers[37]) ret.Append($"othermodeslow={Registers[37]:X8};");
                if (Registers[38] != previous.Registers[38]) ret.Append($"scissorleft={Registers[38]:X8};");
                if (Registers[39] != previous.Registers[39]) ret.Append($"scissortop={Registers[39]:X8};");
                if (Registers[40] != previous.Registers[40]) ret.Append($"scissorright={Registers[40]:X8};");
                if (Registers[41] != previous.Registers[41]) ret.Append($"scissorbottom={Registers[41]:X8};");
                for (int i = 0; i < 8; i++)
                {
                    if (Tiles[i].Format != previous.Tiles[i].Format) ret.Append($"tile{i}.Format={Tiles[i].Format:X8};");
                    if (Tiles[i].Size != previous.Tiles[i].Size) ret.Append($"tile{i}.Size={Tiles[i].Size:X8};");
                    if (Tiles[i].Line != previous.Tiles[i].Line) ret.Append($"tile{i}.Line={Tiles[i].Line:X8};");
                    if (Tiles[i].Tmem != previous.Tiles[i].Tmem) ret.Append($"tile{i}.Tmem={Tiles[i].Tmem:X8};");
                    if (Tiles[i].Palette != previous.Tiles[i].Palette) ret.Append($"tile{i}.Palette={Tiles[i].Palette:X8};");
                    if (Tiles[i].ClampT != previous.Tiles[i].ClampT) ret.Append($"tile{i}.ClampT={Tiles[i].ClampT:X8};");
                    if (Tiles[i].MirrorT != previous.Tiles[i].MirrorT) ret.Append($"tile{i}.MirrorT={Tiles[i].MirrorT:X8};");
                    if (Tiles[i].MaskT != previous.Tiles[i].MaskT) ret.Append($"tile{i}.MaskT={Tiles[i].MaskT:X8};");
                    if (Tiles[i].ShiftT != previous.Tiles[i].ShiftT) ret.Append($"tile{i}.ShiftT={Tiles[i].ShiftT:X8};");
                    if (Tiles[i].ClampS != previous.Tiles[i].ClampS) ret.Append($"tile{i}.ClampS={Tiles[i].ClampS:X8};");
                    if (Tiles[i].MirrorS != previous.Tiles[i].MirrorS) ret.Append($"tile{i}.MirrorS={Tiles[i].MirrorS:X8};");
                    if (Tiles[i].MaskS != previous.Tiles[i].MaskS) ret.Append($"tile{i}.MaskS={Tiles[i].MaskS:X8};");
                    if (Tiles[i].ShiftS != previous.Tiles[i].ShiftS) ret.Append($"tile{i}.ShiftS={Tiles[i].ShiftS:X8};");
                    if (Tiles[i].Uls != previous.Tiles[i].Uls) ret.Append($"tile{i}.Uls={Tiles[i].Uls:X8};");
                    if (Tiles[i].Ult != previous.Tiles[i].Ult) ret.Append($"tile{i}.Ult={Tiles[i].Ult:X8};");
                    if (Tiles[i].Lrs != previous.Tiles[i].Lrs) ret.Append($"tile{i}.Lrs={Tiles[i].Lrs:X8};");
                    if (Tiles[i].Lrt != previous.Tiles[i].Lrt) ret.Append($"tile{i}.Lrt={Tiles[i].Lrt:X8};");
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
                    if (name == "raw") { ulong raw = Convert.ToUInt64(value, 16); MemoryValue = value.Length > 8 ? (uint)(raw >> 32) : (uint)raw; if (value.Length > 8) MemoryValueUpper = (uint)raw; continue; }
                    if (name == "upper") { MemoryValueUpper = Convert.ToUInt32(value, 16); continue; }
                    if (name == "start") { Registers[0] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "end") { Registers[1] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "current") { Registers[2] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "status") { Registers[3] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "clock") { Registers[4] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "bufferbusy") { Registers[5] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "pipebusy") { Registers[6] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "tmembusy") { Registers[7] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "imageaddress") { Registers[8] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "imagewidth") { Registers[9] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "imagesize") { Registers[10] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "depthaddress") { Registers[11] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "textureaddress") { Registers[12] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "texturewidth") { Registers[13] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "texturesize") { Registers[14] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "textureformat") { Registers[15] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "fillcolor") { Registers[16] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "primitivecolor") { Registers[17] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "primitivelodfraction") { Registers[18] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "primitivedepth") { Registers[19] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "primitivedelta") { Registers[20] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "environmentcolor") { Registers[21] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "blendcolor") { Registers[22] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "fogcolor") { Registers[23] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "keycenter") { Registers[24] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "keyscale") { Registers[25] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "keywidthgb") { Registers[26] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "keywidthr") { Registers[27] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk0") { Registers[28] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk1") { Registers[29] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk2") { Registers[30] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk3") { Registers[31] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk4") { Registers[32] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "convertk5") { Registers[33] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "combinehigh") { Registers[34] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "combinelow") { Registers[35] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "othermodeshigh") { Registers[36] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "othermodeslow") { Registers[37] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "scissorleft") { Registers[38] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "scissortop") { Registers[39] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "scissorright") { Registers[40] = Convert.ToUInt32(value, 16); continue; }
                    if (name == "scissorbottom") { Registers[41] = Convert.ToUInt32(value, 16); continue; }
                    for (int i = 0; i < 8; i++)
                    {
                        if (name == $"tile{i}.Format") { Tiles[i].Format = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Size") { Tiles[i].Size = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Line") { Tiles[i].Line = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Tmem") { Tiles[i].Tmem = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Palette") { Tiles[i].Palette = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.ClampT") { Tiles[i].ClampT = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.MirrorT") { Tiles[i].MirrorT = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.MaskT") { Tiles[i].MaskT = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.ShiftT") { Tiles[i].ShiftT = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.ClampS") { Tiles[i].ClampS = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.MirrorS") { Tiles[i].MirrorS = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.MaskS") { Tiles[i].MaskS = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.ShiftS") { Tiles[i].ShiftS = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Uls") { Tiles[i].Uls = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Ult") { Tiles[i].Ult = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Lrs") { Tiles[i].Lrs = Convert.ToUInt32(value, 16); break; }
                        if (name == $"tile{i}.Lrt") { Tiles[i].Lrt = Convert.ToUInt32(value, 16); break; }
                    }
                }
            }

            public byte[] ToBytes()
            {
                byte[] ret = new byte[724];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, MemoryValueUpper);
                for (int i = 0; i < Registers.Length; i++)
                    writeBytes(ret, 12 + i * 4, Registers[i]);
                for (int i = 0; i < 8; i++)
                {
                    writeBytes(ret, 180 + i * 68 + 0, Tiles[i].Format);
                    writeBytes(ret, 180 + i * 68 + 4, Tiles[i].Size);
                    writeBytes(ret, 180 + i * 68 + 8, Tiles[i].Line);
                    writeBytes(ret, 180 + i * 68 + 12, Tiles[i].Tmem);
                    writeBytes(ret, 180 + i * 68 + 16, Tiles[i].Palette);
                    writeBytes(ret, 180 + i * 68 + 20, Tiles[i].ClampT);
                    writeBytes(ret, 180 + i * 68 + 24, Tiles[i].MirrorT);
                    writeBytes(ret, 180 + i * 68 + 28, Tiles[i].MaskT);
                    writeBytes(ret, 180 + i * 68 + 32, Tiles[i].ShiftT);
                    writeBytes(ret, 180 + i * 68 + 36, Tiles[i].ClampS);
                    writeBytes(ret, 180 + i * 68 + 40, Tiles[i].MirrorS);
                    writeBytes(ret, 180 + i * 68 + 44, Tiles[i].MaskS);
                    writeBytes(ret, 180 + i * 68 + 48, Tiles[i].ShiftS);
                    writeBytes(ret, 180 + i * 68 + 52, Tiles[i].Uls);
                    writeBytes(ret, 180 + i * 68 + 56, Tiles[i].Ult);
                    writeBytes(ret, 180 + i * 68 + 60, Tiles[i].Lrs);
                    writeBytes(ret, 180 + i * 68 + 64, Tiles[i].Lrt);
                }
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

            public byte[] ChangedBytes(SessionFrameRDP previous)
            {
                byte[] ret = new byte[747];
                writeBytes(ret, 0, (uint)Position);
                writeBytes(ret, 4, MemoryValue);
                writeBytes(ret, 8, MemoryValueUpper);
                int offset = 35; int index = 0;
                for (int i = 0; i < Registers.Length; i++, index++)
                {
                    if (Registers[i] != previous.Registers[i])
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Registers[i]);
                        offset += 4;
                    }
                }
                for (int i = 0; i < 8; i++)
                {
                    if (Tiles[i].Format != previous.Tiles[i].Format)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Format); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Size != previous.Tiles[i].Size)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Size); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Line != previous.Tiles[i].Line)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Line); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Tmem != previous.Tiles[i].Tmem)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Tmem); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Palette != previous.Tiles[i].Palette)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Palette); offset += 4;
                    }
                    index++;
                    if (Tiles[i].ClampT != previous.Tiles[i].ClampT)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].ClampT); offset += 4;
                    }
                    index++;
                    if (Tiles[i].MirrorT != previous.Tiles[i].MirrorT)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].MirrorT); offset += 4;
                    }
                    index++;
                    if (Tiles[i].MaskT != previous.Tiles[i].MaskT)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].MaskT); offset += 4;
                    }
                    index++;
                    if (Tiles[i].ShiftT != previous.Tiles[i].ShiftT)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].ShiftT); offset += 4;
                    }
                    index++;
                    if (Tiles[i].ClampS != previous.Tiles[i].ClampS)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].ClampS); offset += 4;
                    }
                    index++;
                    if (Tiles[i].MirrorS != previous.Tiles[i].MirrorS)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].MirrorS); offset += 4;
                    }
                    index++;
                    if (Tiles[i].MaskS != previous.Tiles[i].MaskS)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].MaskS); offset += 4;
                    }
                    index++;
                    if (Tiles[i].ShiftS != previous.Tiles[i].ShiftS)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].ShiftS); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Uls != previous.Tiles[i].Uls)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Uls); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Ult != previous.Tiles[i].Ult)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Ult); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Lrs != previous.Tiles[i].Lrs)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Lrs); offset += 4;
                    }
                    index++;
                    if (Tiles[i].Lrt != previous.Tiles[i].Lrt)
                    {
                        ret[12 + (index >> 3)] |= (byte)(1 << (index & 7));
                        writeBytes(ret, offset, Tiles[i].Lrt); offset += 4;
                    }
                    index++;
                }
                Array.Resize(ref ret, offset);
                return ret;
            }

            public void ReadFull(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();
                for (int i = 0; i < Registers.Length; i++)
                    Registers[i] = reader.ReadUInt32();
                for (int i = 0; i < 8; i++)
                {
                    Tiles[i].Format = reader.ReadUInt32();
                    Tiles[i].Size = reader.ReadUInt32();
                    Tiles[i].Line = reader.ReadUInt32();
                    Tiles[i].Tmem = reader.ReadUInt32();
                    Tiles[i].Palette = reader.ReadUInt32();
                    Tiles[i].ClampT = reader.ReadUInt32();
                    Tiles[i].MirrorT = reader.ReadUInt32();
                    Tiles[i].MaskT = reader.ReadUInt32();
                    Tiles[i].ShiftT = reader.ReadUInt32();
                    Tiles[i].ClampS = reader.ReadUInt32();
                    Tiles[i].MirrorS = reader.ReadUInt32();
                    Tiles[i].MaskS = reader.ReadUInt32();
                    Tiles[i].ShiftS = reader.ReadUInt32();
                    Tiles[i].Uls = reader.ReadUInt32();
                    Tiles[i].Ult = reader.ReadUInt32();
                    Tiles[i].Lrs = reader.ReadUInt32();
                    Tiles[i].Lrt = reader.ReadUInt32();
                }
            }

            public void ReadPath(BinaryReader reader)
            {
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();
            }

            public void ReadChanges(BinaryReader reader, SessionFrameRDP previous)
            {
                CopyFrame(previous);
                Position = reader.ReadUInt32(); MemoryValue = reader.ReadUInt32();
                MemoryValueUpper = reader.ReadUInt32();
                byte[] mask = reader.ReadBytes(23);
                if (mask.Length != 23) throw new EndOfStreamException();
                int index = 0;
                for (int i = 0; i < Registers.Length; i++, index++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0)
                        Registers[i] = reader.ReadUInt32();
                }
                for (int i = 0; i < 8; i++)
                {
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Format = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Size = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Line = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Tmem = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Palette = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].ClampT = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].MirrorT = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].MaskT = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].ShiftT = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].ClampS = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].MirrorS = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].MaskS = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].ShiftS = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Uls = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Ult = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Lrs = reader.ReadUInt32();
                    index++;
                    if ((mask[index >> 3] & (1 << (index & 7))) != 0) Tiles[i].Lrt = reader.ReadUInt32();
                    index++;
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
