namespace PX86.PS1Emulator.HWController
{
    public sealed partial class CDROM
    {
        private bool SetCHD(string path, bool reset)
        {
            var image = new CHDImage();
            if (image.Open(path, false) < 0)
            {
                LastError = image.Error;
                image.Dispose();
                return false;
            }
            if (image.Tracks[0].Audio || image.Tracks.Any(t => !t.RawCompatible))
            {
                LastError = "PS1 CHD requires an initial data track and raw-compatible sector formats.";
                image.Dispose();
                return false;
            }
            byte region = 0;
            byte[] licence = new byte[2048];
            if (image.Tracks[0].FileEnd >= 5)
            {
                if (image.ReadSector(4, licence) < 0)
                {
                    LastError = image.Error;
                    image.Dispose();
                    return false;
                }
                string text = System.Text.Encoding.ASCII.GetString(licence, 0, 96);
                if (text.Contains("Sony Computer Entertainment Amer", StringComparison.Ordinal)) region = (byte)'A';
                else if (text.Contains("Sony Computer Entertainment Euro", StringComparison.Ordinal)) region = (byte)'E';
                else if (text.Contains("Sony Computer Entertainment Inc.", StringComparison.Ordinal)) region = (byte)'I';
            }
            Dispose();
            chd = image;
            cue = CueSheet.FromCHD(image);
            sectorSize = 2352;
            sectors = image.Sectors;
            discRegion = region;
            discType = image.Tracks[0].Mode1 ? (byte)0 : (byte)0x20;
            LastError = string.Empty;
            if (reset) Reset();
            return true;
        }
    }
}
