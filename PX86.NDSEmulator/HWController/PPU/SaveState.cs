using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class PPU
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(line);
            w.Write(dotCycles);
            w.Write(displayWrite);
            w.Write(displayRead);
            w.Write(displayPixels);
            w.Write(Frames);
            w.Write(captureActive);
            StateData.Write(w, displayFIFO);
            StateData.Write(w, FrameState);
            for (int i = 0; i < 8; i++) w.Write(affineReference[i]);
            for (int i = 0; i < 8; i++) w.Write(affineMosaicReference[i]);
        }
        internal void ReadState(BinaryReader r)
        {
            line = r.ReadInt32();
            dotCycles = r.ReadInt32();
            displayWrite = r.ReadInt32();
            displayRead = r.ReadInt32();
            displayPixels = r.ReadInt32();
            Frames = r.ReadUInt64();
            captureActive = r.ReadBoolean();
            StateData.Read(r, displayFIFO);
            StateData.Read(r, FrameState);
            if ((uint)line >= Scanlines || (uint)dotCycles >= ScanlineCycles || (uint)displayRead > 15 || (uint)displayWrite > 15 || (uint)displayPixels > ScreenWidth) throw new InvalidDataException("Invalid LCD state");
            if (r.BaseStream.Position == r.BaseStream.Length) RestoreLegacyAffineReferences();
            else
            {
                for (int i = 0; i < 8; i++) affineReference[i] = Sign28(r.ReadInt32());
                for (int i = 0; i < 8; i++) affineMosaicReference[i] = Sign28(r.ReadInt32());
            }
            // States saved before the render-start texture latch have no bank
            // assignment in the geometry header; latch the live banks instead.
            if (BitConverter.ToUInt64(FrameState, TextureBanksOffset) == 0) LatchTextureMemory();
            CaptureRenderer?.InvalidateCapture();
            CaptureError = string.Empty;
        }
    }
}
