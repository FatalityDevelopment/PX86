using System;
using System.IO;
using System.IO.Compression;

namespace PX86.PS2Emulator.SaveStates
{
    // Save state file = a .zip. One entry per state owner, named "<module>.sbin",
    // holding exactly that owner's state. No shared offset table, no fixed total
    // size, and no generic/reflection/object serializer -- each module owns its
    // own raw binary layout through DumpState()/LoadState().
    //
    // format.sbin holds the archive version; each entry is SHA256(state) + state.
    // Version 2 had no BIOS entry: those states continue on the BIOS in use.
    //
    // Recompiled code is never saved. EE and IOP blocks recompile on their own from
    // the restored RAM. VU0 CDI pairs are republished by VIF0's catalog restore and
    // smartVU resolves its image table from the restored micro memory.
    //
    // VU0/VU1 are obtained from EE's linked vector units, not the standalone Program.
    // The caller supplies the selected game's slot path; this layer owns only its archive.
    // Save()/Load() must be called with emulation paused. The state blobs are
    // captured before ZIP compression so file I/O does not stretch the snapshot
    // window across the entire archive write.
    public static class SaveState
    {
        private const int FormatVersion = 3;

        public static bool Save(string path)
        {
            var ee = EE.EE.instance;
            var iop = IOP.IOP.instance;
            var vu0 = ee?.VectorUnit0;
            var vu1 = ee?.VectorUnit1;
            var gs = global::PX86.PS2Emulator.GS.PS2Vulkan.instance;
            if (ee == null || iop == null || vu0 == null || vu1 == null || gs == null ||
                HWController.Gif.instance == null || PX86.PS2Emulator.HWController.HWController.instance == null ||
                string.IsNullOrWhiteSpace(path))
                return false;

            byte[] eeData;
            byte[] iopData;
            byte[] vu0Data;
            byte[] vu1Data;
            byte[] eeTimersData;
            byte[] iopTimersData;
            byte[] intcData;
            byte[] iopIntcData;
            byte[] dmacData;
            byte[] dmacIopData;
            byte[] sifData;
            byte[] gifData;
            byte[] vifData;
            byte[] sprData;
            byte[] ipuData;
            byte[] sio2Data;
            byte[] cdvdData;
            byte[] dev9Data;
            byte[] usbData;
            byte[] spu2Data;
            byte[] gsData;
            byte[] hwControllerData;
            byte[] biosData;

            try
            {
                vu1.PauseVuThreadForState();
                HWController.Gif.instance.WaitForWorkerIdle();
                gs.WaitForStateBoundary();

                // Capture the complete machine snapshot first. Do not interleave module
                // DumpState() calls with ZIP compression/file I/O.
                HWController.Vif.FlushMirror();
                HWController.Gif.FlushMirror();
                // Cycles the timers hold back belong in the counters saved below.
                HWController.EETimers.instance?.Settle();
                HWController.IOPTimers.instance?.Settle();
                biosData = Program.instance.DumpBios();
                eeData = ee.DumpState();
                iopData = iop.DumpState();

                vu0Data = vu0.DumpState();
                vu1Data = vu1.DumpState();

                eeTimersData = HWController.EETimers.instance.DumpState();
                iopTimersData = HWController.IOPTimers.instance.DumpState();

                intcData = HWController.Intc.instance.DumpState();
                iopIntcData = HWController.IOP_Intc.instance.DumpState();

                dmacData = HWController.Dmac.instance.DumpState();
                dmacIopData = HWController.Dmac_IOP.instance.DumpState();

                sifData = HWController.Sif.instance.DumpState();
                gifData = HWController.Gif.instance.DumpState();
                vifData = HWController.Vif.instance.DumpState();
                sprData = HWController.Spr.instance.DumpState();
                ipuData = HWController.IPU.instance.DumpState();
                sio2Data = HWController.Sio2.instance.DumpState();
                cdvdData = HWController.Cdvd.instance.DumpState();
                dev9Data = HWController.Dev9.instance.DumpState();
                usbData = HWController.Ohci.DumpState();
                spu2Data = HWController.SPU2.instance.DumpState();
                gsData = gs.DumpState();

                // HWController owns the hardware event scheduler. Capture it after the
                // individual hardware modules so its pending-event heap represents the
                // final scheduler state of this paused snapshot.
                hwControllerData = PX86.PS2Emulator.HWController.HWController.instance.DumpState();

                // The machine is captured; it can run again while the archive is written.

            }
            finally
            {
                HWController.CycleClock.RebaseHostTime();
                vu1.ResumeVuThreadAfterState();
            }

            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(path));
                Directory.CreateDirectory(directory);

                // Written beside the target and moved over it only once the archive has
                // closed, so the previous save survives a failed write.
                string tmpPath = path + ".tmp";
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    using (var version = new BinaryWriter(zip.CreateEntry("format.sbin").Open()))
                        version.Write(FormatVersion);
                    WriteEntry(zip, "bios", biosData, CompressionLevel.Fastest);
                    WriteEntry(zip, "ee", eeData);
                    WriteEntry(zip, "iop", iopData);

                    WriteEntry(zip, "vu0", vu0Data);
                    WriteEntry(zip, "vu1", vu1Data);

                    WriteEntry(zip, "eetimers", eeTimersData);
                    WriteEntry(zip, "ioptimers", iopTimersData);

                    WriteEntry(zip, "intc", intcData);
                    WriteEntry(zip, "iop_intc", iopIntcData);

                    WriteEntry(zip, "dmac", dmacData);
                    WriteEntry(zip, "dmac_iop", dmacIopData);

                    WriteEntry(zip, "sif", sifData);
                    WriteEntry(zip, "gif", gifData);
                    WriteEntry(zip, "vif", vifData);
                    WriteEntry(zip, "spr", sprData);
                    WriteEntry(zip, "ipu", ipuData);
                    WriteEntry(zip, "sio2", sio2Data);
                    WriteEntry(zip, "cdvd", cdvdData);
                    WriteEntry(zip, "dev9", dev9Data);
                    WriteEntry(zip, "usb", usbData);
                    WriteEntry(zip, "spu2", spu2Data);
                    WriteEntry(zip, "gs", gsData);

                    WriteEntry(zip, "hwcontroller", hwControllerData);
                }
                File.Move(tmpPath, path, true);

                PX86.ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[SaveState] Saved {path}");
                return true;
            }
            catch (IOException)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] Could not save {path}: I/O failure.");
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] Could not save {path}: access denied.");
                return false;
            }
        }

        public static bool Load(string path)
        {
            var ee = EE.EE.instance;
            var iop = IOP.IOP.instance;
            var vu0 = ee?.VectorUnit0;
            var vu1 = ee?.VectorUnit1;
            var gs = global::PX86.PS2Emulator.GS.PS2Vulkan.instance;
            if (ee == null || iop == null || vu0 == null || vu1 == null || gs == null ||
                HWController.Gif.instance == null || PX86.PS2Emulator.HWController.HWController.instance == null ||
                string.IsNullOrWhiteSpace(path))
                return false;

            if (!File.Exists(path))
                return false;

            byte[] eeData;
            byte[] iopData;
            byte[] vu0Data;
            byte[] vu1Data;
            byte[] eeTimersData;
            byte[] iopTimersData;
            byte[] intcData;
            byte[] iopIntcData;
            byte[] dmacData;
            byte[] dmacIopData;
            byte[] sifData;
            byte[] gifData;
            byte[] vifData;
            byte[] sprData;
            byte[] ipuData;
            byte[] sio2Data;
            byte[] cdvdData;
            byte[] dev9Data;
            byte[] usbData;
            byte[] spu2Data;
            byte[] gsData;
            byte[] hwControllerData;
            byte[] biosData = null;

            try
            {
                // Validate/read the entire archive before changing any emulator state.
                // A missing/truncated late entry must not leave a half-loaded machine.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    ZipArchiveEntry format = zip.GetEntry("format.sbin");
                    int version = -1;
                    if (format != null && format.Length == sizeof(int))
                    {
                        using var reader = new BinaryReader(format.Open());
                        version = reader.ReadInt32();
                    }
                    if (version is not (2 or FormatVersion))
                    {
                        PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: archive format {version} is not {FormatVersion}; state was not loaded.");
                        return false;
                    }

                    if (version == FormatVersion)
                    {
                        biosData = ReadEntry(zip, "bios");
                        if (biosData == null || biosData.Length != Program.BiosStateSize)
                        {
                            PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: missing or damaged BIOS data; state was not loaded.");
                            return false;
                        }
                    }
                    eeData = ReadEntry(zip, "ee");
                    iopData = ReadEntry(zip, "iop");

                    vu0Data = ReadEntry(zip, "vu0");
                    vu1Data = ReadEntry(zip, "vu1");

                    eeTimersData = ReadEntry(zip, "eetimers");
                    iopTimersData = ReadEntry(zip, "ioptimers");

                    intcData = ReadEntry(zip, "intc");
                    iopIntcData = ReadEntry(zip, "iop_intc");

                    dmacData = ReadEntry(zip, "dmac");
                    dmacIopData = ReadEntry(zip, "dmac_iop");

                    sifData = ReadEntry(zip, "sif");
                    gifData = ReadEntry(zip, "gif");
                    vifData = ReadEntry(zip, "vif");
                    sprData = ReadEntry(zip, "spr");
                    ipuData = ReadEntry(zip, "ipu");
                    sio2Data = ReadEntry(zip, "sio2");
                    cdvdData = ReadEntry(zip, "cdvd");
                    dev9Data = ReadEntry(zip, "dev9");
                    usbData = ReadEntry(zip, "usb");
                    spu2Data = ReadEntry(zip, "spu2");
                    gsData = ReadEntry(zip, "gs");

                    hwControllerData = ReadEntry(zip, "hwcontroller");
                }

            }
            catch (IOException)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: could not read state archive.");
                return false;
            }
            catch (InvalidDataException)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: damaged state archive.");
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: access denied.");
                return false;
            }

            if (eeData == null || iopData == null || vu0Data == null || vu1Data == null ||
                eeTimersData == null || iopTimersData == null || intcData == null || iopIntcData == null ||
                dmacData == null || dmacIopData == null || sifData == null || gifData == null || vifData == null ||
                sprData == null || ipuData == null || sio2Data == null || cdvdData == null || dev9Data == null ||
                usbData == null || spu2Data == null || gsData == null || hwControllerData == null)
            {
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[SaveState] {path}: missing or damaged module data; state was not loaded.");
                return false;
            }

            try
            {
                vu1.PauseVuThreadForState();
                HWController.Gif.instance.WaitForWorkerIdle();
                gs.WaitForStateBoundary();

                // Restore architectural/core memory state first.
                HWController.Sio2.instance.FlushDirectoryWritesForStateLoad();
                if (biosData != null) Program.instance.RestoreBios(biosData);
                ee.LoadState(eeData);
                iop.LoadState(iopData);

                vu0.LoadState(vu0Data);
                vu1.LoadState(vu1Data);

                HWController.EETimers.instance.LoadState(eeTimersData);
                HWController.IOPTimers.instance.LoadState(iopTimersData);

                HWController.Intc.instance.LoadState(intcData);
                HWController.IOP_Intc.instance.LoadState(iopIntcData);

                HWController.Dmac.instance.LoadState(dmacData);
                HWController.Dmac_IOP.instance.LoadState(dmacIopData);

                HWController.Sif.instance.LoadState(sifData);
                HWController.Gif.instance.LoadState(gifData);
                // VIF after VU0/VU1: it republishes VU0 CDI pairs and selects the smartVU
                // image table against the micro memory those just restored.
                HWController.Vif.instance.LoadState(vifData);
                HWController.Spr.instance.LoadState(sprData);
                HWController.IPU.instance.LoadState(ipuData);
                HWController.Sio2.instance.LoadState(sio2Data);
                HWController.Cdvd.instance.LoadState(cdvdData);
                HWController.Dev9.instance.LoadState(dev9Data);
                HWController.Ohci.LoadState(usbData);
                HWController.SPU2.instance.LoadState(spu2Data);
                gs.LoadState(gsData);

                // Scheduler last. Its callbacks are rebuilt here but not executed; loading
                // it only after every callback target has restored its own state prevents
                // the event queue from representing a partially restored machine.
                PX86.PS2Emulator.HWController.HWController.instance.LoadState(hwControllerData);

            }
            finally
            {
                HWController.CycleClock.RebaseHostTime();
                vu1.ResumeVuThreadAfterState();
            }

            PX86.ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[SaveState] Loaded {path}");
            return true;
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] data, CompressionLevel level = CompressionLevel.Optimal)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name + ".sbin", level);
            using Stream es = entry.Open();
            es.Write(System.Security.Cryptography.SHA256.HashData(data));
            es.Write(data, 0, data.Length);
        }

        // Returns null for a missing, truncated or hash-mismatched entry.
        private static byte[] ReadEntry(ZipArchive zip, string name)
        {
            ZipArchiveEntry entry = zip.GetEntry(name + ".sbin");
            if (entry == null || entry.Length < 32 || entry.Length > int.MaxValue)
                return null;

            using Stream es = entry.Open();
            Span<byte> expectedHash = stackalloc byte[32];
            es.ReadExactly(expectedHash);

            byte[] data = new byte[(int)entry.Length - 32];
            int totalRead = 0;
            while (totalRead < data.Length)
            {
                int read = es.Read(data, totalRead, data.Length - totalRead);
                if (read <= 0)
                    return null;
                totalRead += read;
            }

            return System.Security.Cryptography.SHA256.HashData(data).AsSpan().SequenceEqual(expectedHash) ? data : null;
        }
    }
}
