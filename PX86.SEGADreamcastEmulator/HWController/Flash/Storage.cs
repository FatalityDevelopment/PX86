using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // The flash ROM's file: generated the first time (HLE.NoBios.SystemFlash), then kept with what programs
    // and the Dreamcast menu write.
    public sealed partial class Flash
    {
        private string copyPath = string.Empty;

        // Region and broadcast (-1: as the image has them) replace characters 2 and 4 of both copies
        // of the factory system block ('0' Japan, '1' USA, '2' Europe; '0' NTSC .. '3' PAL-N).
        public bool Load(string file, int region, int broadcast, out string error)
        {
            error = string.Empty;
            copyPath = string.Empty;
            try
            {
                bool persisted = File.Exists(file) && new FileInfo(file).Length == RAM.SIZE_FLASH;
                byte[] image = persisted ? File.ReadAllBytes(file) : HLE.NoBios.SystemFlash.Create();
                HLE.NoBios.SystemFlash.SetRegion(image, region, broadcast);
                image.CopyTo(RAM.Bytes(RAM.FLASH));
                copyPath = file;
                Dirty = !persisted;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = e.Message;
                return false;
            }
        }

        // Writes what changed since the last time.
        public bool Save(out string error)
        {
            error = string.Empty;
            if (!Dirty || copyPath.Length == 0) return true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
                File.WriteAllBytes(copyPath + ".tmp", RAM.Bytes(RAM.FLASH));
                File.Move(copyPath + ".tmp", copyPath, true);
                Dirty = false;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error = "Dreamcast flash save failed: " + e.Message;
                return false;
            }
        }
    }
}
