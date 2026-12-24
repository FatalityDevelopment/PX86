using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.PVR
{
    public sealed unsafe partial class PVR
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Write(RAM.Bytes(RAM.PVR_VRAM));
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            reader.BaseStream.ReadExactly(RAM.Bytes(RAM.PVR_VRAM));
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid PVR state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put(registers);
            writer.Write(line); writer.Write(scanField);
            writer.Write(lineStart); writer.Write(nextLineAt); writer.Write(linePhase); writer.Write(renderDue);
            // Tile accelerator input state.
            writer.Put(pendingUnit);
            writer.Write(blockWords); writer.Write(expectedWords); writer.Write(currentList);
            writer.Put(listDone);
            writer.Put<uint>([gIsp, gTsp, gTcw, gPcw, spriteBase, spriteOffset, gTsp2, gTcw2]);
            writer.Write(gFlags);
            writer.Write(userClip); writer.Write(gClip);
            writer.Put<float>([faceA2, faceR2, faceG2, faceB2]);
            writer.Write(vertexType); writer.Write(stripOpen);
            writer.Put<float>([faceA, faceR, faceG, faceB, faceOA, faceOR, faceOG, faceOB]);
            writer.Write(contextStamp);
            writer.Write(ParameterCount);
            writer.Write(yuvBlock); writer.Write(yuvBytes); writer.Write(yuvX); writer.Write(yuvY);
            writer.Write(Array.IndexOf(contexts, ta));
            foreach (RenderContext c in contexts)
            {
                writer.Write(c.IspBase); writer.Write(c.Stamp); writer.Write(c.Overflow);
                writer.Write(c.VertexCount); writer.Put(new ReadOnlySpan<Vertex>(c.Vertices, c.VertexCount)); writer.Put(new ReadOnlySpan<VertexAlt>(c.Alternate, c.VertexCount));
                writer.Write(c.PolyCount); writer.Put(new ReadOnlySpan<Poly>(c.Polys, c.PolyCount));
                writer.Write(c.ModifierCount); writer.Put(new ReadOnlySpan<ModifierTriangle>(c.Modifiers, c.ModifierCount));
            }
        }

        internal void ReadState(BinaryReader reader)
        {
            reader.Get(registers);
            line = reader.ReadInt32(); scanField = reader.ReadInt32();
            lineStart = reader.ReadUInt64(); nextLineAt = reader.ReadUInt64(); linePhase = reader.ReadUInt64(); renderDue = reader.ReadUInt64();
            reader.Get(pendingUnit);
            blockWords = reader.ReadInt32(); expectedWords = reader.ReadInt32(); currentList = reader.ReadInt32();
            reader.Get(listDone);
            Span<uint> u = stackalloc uint[8];
            reader.Get(u);
            gIsp = u[0]; gTsp = u[1]; gTcw = u[2]; gPcw = u[3]; spriteBase = u[4]; spriteOffset = u[5]; gTsp2 = u[6]; gTcw2 = u[7];
            gFlags = reader.ReadByte();
            userClip = reader.ReadUInt32(); gClip = reader.ReadUInt32();
            Span<float> f2 = stackalloc float[4];
            reader.Get(f2);
            faceA2 = f2[0]; faceR2 = f2[1]; faceG2 = f2[2]; faceB2 = f2[3];
            vertexType = reader.ReadInt32(); stripOpen = reader.ReadBoolean();
            Span<float> f = stackalloc float[8];
            reader.Get(f);
            faceA = f[0]; faceR = f[1]; faceG = f[2]; faceB = f[3]; faceOA = f[4]; faceOR = f[5]; faceOG = f[6]; faceOB = f[7];
            contextStamp = reader.ReadUInt64();
            ParameterCount = reader.ReadInt32();
            reader.BaseStream.ReadExactly(yuvBlock);
            yuvBytes = reader.Count(yuvBlock.Length - 4); yuvX = reader.Count(1024); yuvY = reader.Count(1024);
            int active = reader.ReadInt32();
            if ((uint)active >= (uint)contexts.Length) throw new InvalidDataException("Invalid TA context.");
            ta = contexts[active];
            foreach (RenderContext c in contexts)
            {
                c.IspBase = reader.ReadUInt32(); c.Stamp = reader.ReadUInt64(); c.Overflow = reader.ReadBoolean();
                c.VertexCount = reader.Count(RenderContext.MaxVertices); reader.Get(new Span<Vertex>(c.Vertices, c.VertexCount)); reader.Get(new Span<VertexAlt>(c.Alternate, c.VertexCount));
                c.PolyCount = reader.Count(RenderContext.MaxPolys); reader.Get(new Span<Poly>(c.Polys, c.PolyCount));
                c.ModifierCount = reader.Count(RenderContext.MaxModifiers); reader.Get(new Span<ModifierTriangle>(c.Modifiers, c.ModifierCount));
            }
            // The GPU copy of texture memory and the register file is rebuilt in full.
            changes.MarkAll();
        }
    }
}
