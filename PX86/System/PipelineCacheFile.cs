using System;
using System.IO;

namespace PX86
{
    // The files the renderers keep the driver's compiled pipelines in:
    // pipelines-<vendor>-<device>-<driver>-<cache id>.bin, in each console's folder.
    public static class PipelineCacheFile
    {
        private const int GpuNameLength = 28; // "pipelines-", vendor and device

        // Before the file is read: what no run reads again goes -- this GPU's files from other
        // drivers, and copies whose save never finished. The newest list of pipelines to build
        // (.draw) suits any driver, and moves to the current one.
        public static void Clean(string path)
        {
            string current = Path.GetFileNameWithoutExtension(path);
            string folder = Path.GetDirectoryName(path)!;
            if (current.Length <= GpuNameLength || !Directory.Exists(folder)) return;
            try
            {
                string[] files = Directory.GetFiles(folder, current[..GpuNameLength] + "*");
                Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                string list = Path.ChangeExtension(path, ".draw");
                foreach (string file in files)
                {
                    if (Path.GetFileNameWithoutExtension(file) == current) continue;
                    if (file.EndsWith(".draw", StringComparison.OrdinalIgnoreCase) && !File.Exists(list)) File.Move(file, list);
                    else Delete(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // A cache that cannot be written only costs the build again next time.
        public static void Save(string path, ReadOnlySpan<byte> data)
        {
            string temporary = path + "." + Environment.ProcessId + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var file = File.OpenHandle(temporary, FileMode.Create, FileAccess.Write))
                    RandomAccess.Write(file, data, 0);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Delete(temporary); }
        }

        // One in use stays: whoever comes after deletes it.
        public static void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
