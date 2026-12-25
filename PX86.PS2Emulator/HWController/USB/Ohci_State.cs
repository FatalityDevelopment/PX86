using PX86;
using System;
using System.IO;

namespace PX86.PS2Emulator.HWController
{
    internal static partial class Ohci
    {
        internal static byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(2);
            foreach (uint value in regs) writer.Write(value);
            writer.Write(eventGeneration); writer.Write(frameCycles); writer.Write(frameNumber);
            writer.Write(lastIopCount);
            writer.Write(doneDelay); writer.Write(portResetFrames[0]); writer.Write(frameScheduled);
            writer.Write(Usb.KeyboardInserted);
            Usb.Keyboard.Save(writer);
            writer.Write(portResetFrames[1]);
            Usb.SaveStorage(writer);
            return stream.ToArray();
        }

        internal static void LoadState(byte[] data)
        {
            if (data.Length == 0) { Initialize(); return; }
            try
            {
                using var stream = new MemoryStream(data, false);
                using var reader = new BinaryReader(stream);
                int version = reader.ReadInt32();
                if (version is not (1 or 2)) { Initialize(); return; }
                for (int i = 0; i < regs.Length; i++) regs[i] = reader.ReadUInt32();
                eventGeneration = reader.ReadUInt64(); frameCycles = reader.ReadUInt64(); frameNumber = reader.ReadUInt32();
                lastIopCount = reader.ReadUInt32();
                doneDelay = reader.ReadInt32(); portResetFrames[0] = reader.ReadInt32(); frameScheduled = reader.ReadBoolean();
                Usb.RestoreKeyboardAttachment(reader.ReadBoolean());
                if (!Usb.Keyboard.Load(reader) || doneDelay < 0 || doneDelay > 7 || portResetFrames[0] is < 0 or > 10)
                { Initialize(); return; }
                portResetFrames[1] = version == 1 ? 0 : reader.ReadInt32();
                if (!Usb.LoadStorage(version == 1 ? null : reader) || portResetFrames[1] is < 0 or > 10) { Initialize(); return; }
                SIO2.KeyboardPad.ClearPressed();
                for (uint off = 0; off < 0x90; off += 4) MirrorToIopHw(off);
                UpdateInterruptLine();
                RefreshRootHub();
            }
            catch (IOException) { Initialize(); }
        }
    }
}
