using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class DPC
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Start); w.Write(End); w.Write(Current); w.Write(Status);
            w.Write(Clock); w.Write(BufferBusy); w.Write(PipeBusy); w.Write(TmemBusy);
            w.Write(ImageAddress); w.Write(ImageWidth); w.Write(ImageSize); w.Write(FillColor); w.Write(OtherModes);
            w.Write(ScissorLeft); w.Write(ScissorTop); w.Write(ScissorRight); w.Write(ScissorBottom);
            w.Write(DepthAddress); w.Write(TextureAddress); w.Write(TextureWidth);
            w.Write(TextureSize); w.Write(TextureFormat); w.Write(OtherModesLow);
            w.Write(PrimitiveColor); w.Write(EnvironmentColor); w.Write(CombineHigh); w.Write(CombineLow);
            for (int i = 0; i < Tiles.Length; i++)
            {
                ref TileDescriptor tile = ref Tiles[i];
                w.Write(tile.Format); w.Write(tile.Size); w.Write(tile.Line); w.Write(tile.Tmem); w.Write(tile.Palette);
                w.Write(tile.ClampT); w.Write(tile.MirrorT); w.Write(tile.MaskT); w.Write(tile.ShiftT);
                w.Write(tile.ClampS); w.Write(tile.MirrorS); w.Write(tile.MaskS); w.Write(tile.ShiftS);
                w.Write(tile.Uls); w.Write(tile.Ult); w.Write(tile.Lrs); w.Write(tile.Lrt);
            }
            w.Write(BlendColor);
            w.Write(PrimitiveDepth);
            w.Write(FogColor);
            w.Write(PrimitiveLodFraction);
            w.Write(KeyCenter); w.Write(KeyScale); w.Write(KeyWidthGB);
            w.Write(KeyWidthR); w.Write(ConvertK4); w.Write(ConvertK5);
            w.Write(PrimitiveDelta); w.Write(ConvertK0); w.Write(ConvertK1);
            w.Write(ConvertK2); w.Write(ConvertK3);
            // Format 18 preserves the DMA cursor separately from RDP packets.
            w.Write(activeEnd);
            w.Write(awaitingPacket);
            w.Write(pendingWordCount);
            w.Write(pendingCommandAddress);
            for (int i = 0; i < pendingWords.Length; i++)
                w.Write(pendingWords[i]);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            Start = r.ReadUInt32(); End = r.ReadUInt32(); Current = r.ReadUInt32(); Status = r.ReadUInt32();
            Clock = r.ReadUInt32(); BufferBusy = r.ReadUInt32(); PipeBusy = r.ReadUInt32(); TmemBusy = r.ReadUInt32();
            if (version >= 2)
            {
                ImageAddress = r.ReadUInt32(); ImageWidth = r.ReadUInt32(); ImageSize = r.ReadUInt32();
                FillColor = r.ReadUInt32(); OtherModes = r.ReadUInt32();
                ScissorLeft = r.ReadUInt32(); ScissorTop = r.ReadUInt32();
                ScissorRight = r.ReadUInt32(); ScissorBottom = r.ReadUInt32();
            }
            else
            {
                ImageAddress = ImageWidth = ImageSize = FillColor = OtherModes = 0;
                ScissorLeft = ScissorTop = 0;
                ScissorRight = ScissorBottom = 1024;
            }
            DepthAddress = TextureAddress = TextureWidth = TextureSize = TextureFormat = 0;
            OtherModesLow = PrimitiveColor = PrimitiveLodFraction = PrimitiveDepth = PrimitiveDelta = EnvironmentColor = BlendColor = FogColor = CombineHigh = CombineLow = 0;
            KeyCenter = KeyScale = KeyWidthGB = KeyWidthR = ConvertK0 = ConvertK1 = ConvertK2 = ConvertK3 = ConvertK4 = ConvertK5 = 0;
            Tiles.AsSpan().Clear();
            if (version >= 5)
            {
                DepthAddress = r.ReadUInt32(); TextureAddress = r.ReadUInt32(); TextureWidth = r.ReadUInt32();
                TextureSize = r.ReadUInt32(); TextureFormat = r.ReadUInt32(); OtherModesLow = r.ReadUInt32();
                PrimitiveColor = r.ReadUInt32(); EnvironmentColor = r.ReadUInt32();
                CombineHigh = r.ReadUInt32(); CombineLow = r.ReadUInt32();
                for (int i = 0; i < Tiles.Length; i++)
                {
                    ref TileDescriptor tile = ref Tiles[i];
                    tile.Format = r.ReadUInt32(); tile.Size = r.ReadUInt32();
                    tile.Line = r.ReadUInt32(); tile.Tmem = r.ReadUInt32(); tile.Palette = r.ReadUInt32();
                    tile.ClampT = r.ReadUInt32(); tile.MirrorT = r.ReadUInt32();
                    tile.MaskT = r.ReadUInt32(); tile.ShiftT = r.ReadUInt32();
                    tile.ClampS = r.ReadUInt32(); tile.MirrorS = r.ReadUInt32();
                    tile.MaskS = r.ReadUInt32(); tile.ShiftS = r.ReadUInt32();
                    tile.Uls = r.ReadUInt32(); tile.Ult = r.ReadUInt32();
                    tile.Lrs = r.ReadUInt32(); tile.Lrt = r.ReadUInt32();
                }
                if (version >= 7) BlendColor = r.ReadUInt32();
                if (version >= 8) PrimitiveDepth = r.ReadUInt32();
                if (version >= 9) FogColor = r.ReadUInt32();
                if (version >= 11) PrimitiveLodFraction = r.ReadUInt32();
                if (version >= 12)
                {
                    KeyCenter = r.ReadUInt32(); KeyScale = r.ReadUInt32(); KeyWidthGB = r.ReadUInt32();
                    KeyWidthR = r.ReadUInt32(); ConvertK4 = r.ReadUInt32(); ConvertK5 = r.ReadUInt32();
                }
                if (version >= 14)
                {
                    PrimitiveDelta = r.ReadUInt32(); ConvertK0 = r.ReadUInt32();
                    ConvertK1 = r.ReadUInt32(); ConvertK2 = r.ReadUInt32(); ConvertK3 = r.ReadUInt32();
                }
            }
            if (version >= 18)
            {
                activeEnd = r.ReadUInt32();
                awaitingPacket = r.ReadBoolean();
                pendingWordCount = r.ReadInt32();
                pendingCommandAddress = r.ReadUInt32();
                for (int i = 0; i < pendingWords.Length; i++)
                    pendingWords[i] = r.ReadUInt32();
                if (pendingWordCount < 0 || pendingWordCount > pendingWords.Length)
                    pendingWordCount = 0;
            }
            else if (version >= 17)
            {
                uint acceptedEnd = r.ReadUInt32();
                _ = r.ReadBoolean();
                if (Current < acceptedEnd)
                {
                    End = acceptedEnd;
                    Status &= ~0x600u;
                }
                else if ((Status & 0x400u) != 0 && (Status & 0x200u) != 0)
                {
                    Current = Start;
                    Status &= ~0x400u;
                }
                else if ((Status & 0x400u) != 0)
                {
                    End = Current;
                }
                else
                {
                    End = Current;
                    Status &= ~0x200u;
                }
                activeEnd = End;
                awaitingPacket = false;
                pendingWordCount = 0;
            }
            else
            {
                activeEnd = End;
                awaitingPacket = false;
                pendingWordCount = 0;
            }
            OperationCount = 0;
            RefreshSubmission();
            Error = string.Empty;
        }
    }
}
