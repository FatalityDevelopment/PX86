using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // The flash image's files: the selected image is never modified, writes persist in a copy.
    public sealed partial class Flash
    {
        private string copyPath = string.Empty;

        // Region and broadcast (-1: as the image has them) replace characters 2 and 4 of both copies
        // of the factory system block ('0' Japan, '1' USA, '2' Europe; '0' NTSC .. '3' PAL-N).
        public bool Load(string source, string copy, int region, int broadcast, out string error)
        {
            error = string.Empty;
            copyPath = string.Empty;
            try
            {
                byte[] image = File.ReadAllBytes(File.Exists(copy) && new FileInfo(copy).Length == RAM.SIZE_FLASH ? copy : source);
                if (image.Length != RAM.SIZE_FLASH)
                {
                    error = "Dreamcast flash ROM must be exactly 128 KiB.";
                    return false;
                }
                foreach (int block in new[] { 0x1A000, 0x1A0A0 })
                {
                    if (region >= 0) image[block + 2] = (byte)('0' + region);
                    if (broadcast >= 0) image[block + 4] = (byte)('0' + broadcast);
                }
                image.CopyTo(RAM.Bytes(RAM.FLASH));
                copyPath = copy;
                Dirty = false;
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
