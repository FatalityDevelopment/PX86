namespace PX86.PS1Emulator.HWController
{
    public sealed partial class CDROM
    {
        private static byte Bcd(int value) => (byte)((value / 10 << 4) | value % 10);
        private static int FromBcd(byte value) => (value >> 4) * 10 + (value & 15);

        private bool SetCue(string path, bool reset)
        {
            var opened = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            try
            {
                CueSheet sheet = CueSheet.Open(path);
                foreach (var track in sheet.Tracks)
                    if (!opened.ContainsKey(track.Path)) opened.Add(track.Path, new FileStream(track.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
                var first = sheet.Tracks[0];
                var data = opened[first.Path];
                byte region = 0;
                if (!first.Audio && first.FileEnd - first.Start >= 5)
                {
                    data.Position = (first.Index1 + 4L) * 2352 + (first.Mode == "MODE2/2352" ? 24 : 16);
                    byte[] licence = new byte[96];
                    data.ReadExactly(licence);
                    string text = System.Text.Encoding.ASCII.GetString(licence);
                    if (text.Contains("Sony Computer Entertainment Amer", StringComparison.Ordinal)) region = (byte)'A';
                    else if (text.Contains("Sony Computer Entertainment Euro", StringComparison.Ordinal)) region = (byte)'E';
                    else if (text.Contains("Sony Computer Entertainment Inc.", StringComparison.Ordinal)) region = (byte)'I';
                }
                Dispose();
                foreach (var entry in opened) trackFiles.Add(entry.Key, entry.Value);
                cue = sheet;
                disc = data;
                sectorSize = 2352;
                sectors = sheet.Sectors;
                discRegion = region;
                discType = first.Mode == "MODE2/2352" ? (byte)0x20 : (byte)0;
                if (reset) Reset();
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or OverflowException or InvalidDataException)
            {
                foreach (var file in opened.Values) file.Dispose();
                LastError = e.Message;
                return false;
            }
        }

        private int ReadDiscSector(int lba)
        {
            if (chd != null)
            {
                int result = chd.ReadRawSector(lba, incomingSector);
                if (result < 0) LastError = chd.Error;
                return result;
            }
            if (cue == null)
            {
                disc!.Position = (long)lba * sectorSize;
                disc.ReadExactly(incomingSector, 0, sectorSize);
                return 0;
            }
            var track = cue.TrackAt(lba);
            if (lba < track.FileStart || lba >= track.FileEnd)
            {
                Array.Clear(incomingSector);
                if (!track.Audio) incomingSector[15] = track.Mode == "MODE2/2352" ? (byte)2 : (byte)1;
                return 0;
            }
            var stream = trackFiles[track.Path];
            stream.Position = (long)(track.Index0 + lba - track.FileStart) * 2352;
            stream.ReadExactly(incomingSector);
            return 0;
        }

        private void QueueCDDA()
        {
            for (int i = 0; i < 2352; i += 4)
            {
                if (xaCount == XACapacity) { xaRead = (xaRead + 1) & (XACapacity - 1); xaCount--; }
                int write = (xaRead + xaCount++) & (XACapacity - 1);
                xaLeft[write] = (short)(incomingSector[i] | incomingSector[i + 1] << 8);
                xaRight[write] = (short)(incomingSector[i + 2] | incomingSector[i + 3] << 8);
            }
        }
    }
}
