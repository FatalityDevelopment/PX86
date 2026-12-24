using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        public void ConfigureStorage(string path, bool inserted = true)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                SetInserted(false);
                backingPath = string.Empty;
                backingDirectoryPath = string.Empty;
                backingIsDirectory = false;

                McDirPath = string.Empty;
                McUseDir = false;

                return;
            }

            string fullPath = Path.GetFullPath(path.Trim('"'));

            if (Directory.Exists(fullPath) || !Path.HasExtension(fullPath))
            {
                SetMCDir(path);
                SetInserted(inserted && Inserted);
                return;
            }

            backingIsDirectory = false;
            backingDirectoryPath = string.Empty;
            backingPath = fullPath;

            McDirPath = string.Empty;
            McUseDir = false;

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? ".");

            if (File.Exists(backingPath))
            {
                LoadRawImage(backingPath);
            }
            else
            {
                card = CreateBlankFormatted8MbCard();
                SaveRawImage();
            }

            SetInserted(inserted);
            dirty = false;
        }

        // Directory mode: Inserted, directory-backed, with the given folder path.
        // The folder is imported into the live in-memory card on insert. Writes mutate
        // the resident image; the existing scheduler exports modified files later.
        public void SetMCDir(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                McDirPath = string.Empty;
                McUseDir = false;
                backingPath = string.Empty;
                backingDirectoryPath = string.Empty;
                backingIsDirectory = false;
                directorySnapshot.Clear();
                SetInserted(false);
                dirty = false;
                return;
            }

            string fullPath = Path.GetFullPath(path.Trim('"'));
            Directory.CreateDirectory(fullPath);

            McDirPath = fullPath;
            McUseDir = true;
            backingPath = string.Empty;
            backingDirectoryPath = fullPath;
            backingIsDirectory = true;

            if (!BuildDirectoryImageFromHost(fullPath)) { SetInserted(false); return; }
            directorySnapshot = BuildVirtualDirectorySnapshot();

            // Only publish a mount after the full image import succeeded.
            SetInserted(true);
            dirty = false;

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[SIO2 MC] SetMCDir card={cardIndex} dir=\"{path.Trim('\"')}\" inserted={Inserted} entries={CountImportedEntries(fullPath)}");

        }

        private bool BuildDirectoryImageFromHost(string fullPath)
        {
            try
            {
                if (!PlanDirectoryImport(fullPath))
                {
                    if (!importErrorLogged) ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, "[SIO2 MC] folder exceeds card capacity or contains an unsupported card filename.");
                    importErrorLogged = true;
                    return false;
                }
                directoryClusters.Clear();
                Array.Clear(directoryDirtyPages);
                directoryUsesFullImage = UseFullDirectoryImage;
                directoryWrites.Clear();
                directoryReadPageNumber = -1;
                filesystemPages.Clear();
                mountedAllocOffset = 41;
                directoryTraversalValid = true;
                // A new image is zero already, and takes RAM only where the folder's files are.
                bool newCard = card.Length == 0;
                if (newCard) card = GC.AllocateArray<byte>(RawCardSize, pinned: true);
                if (directoryUsesFullImage) Array.Fill(card, (byte)0xFF);
                else if (!newCard) Array.Clear(card);
                blankFormattedCard.CopyTo(card, 0);
                for (int page = 0; page < blankFormattedCard.Length / PageSizeWithEcc; page++) filesystemPages.Add(page);
                ImportDirectoryTree(fullPath);
                if (directoryUsesFullImage)
                {
                    foreach (var item in directoryClusters)
                    {
                        byte[] source = EnsureDirectoryFileLoaded(item.Value.File);
                        int bytes = Math.Min(1024, Math.Max(0, source.Length - item.Value.FileOffset));
                        int cluster = 41 + item.Key;
                        ClearClusterData(card, cluster);
                        for (int part = 0; part < bytes; part += PageDataSize)
                            source.AsSpan(item.Value.FileOffset + part, Math.Min(PageDataSize, bytes - part))
                                .CopyTo(card.AsSpan(ClusterLogicalDataOffset(cluster, part)));
                    }
                    foreach (var item in directoryClusters.Values) item.File.Data = null;
                    RecomputeAllEcc(card);
                }
                else foreach (int page in filesystemPages) RecomputePageEcc(card, page);
                importErrorLogged = false;
                return true;
            }
            catch (Exception ex)
            {
                if (!importErrorLogged) { ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] directory image import failed for \"{fullPath}\": {ex.Message}"); importErrorLogged = true; }
                return false;
            }
        }

        // Creates a standalone raw PS2 memory-card image from a host directory.
        // This conversion is synchronous and does not alter this card instance's
        // active backing mode, insertion state, or live in-memory contents.
        public bool CreateImageFromDIR(string srcDIR, string dstPath)
        {
            if (string.IsNullOrWhiteSpace(srcDIR) || string.IsNullOrWhiteSpace(dstPath))
                return false;

            try
            {
                string sourceDirectory = Path.GetFullPath(srcDIR.Trim('"'));
                string destinationPath = Path.GetFullPath(dstPath.Trim('"'));

                if (!Directory.Exists(sourceDirectory))
                    return false;

                string? destinationDirectory = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrWhiteSpace(destinationDirectory))
                    Directory.CreateDirectory(destinationDirectory);

                MemoryCard imageCard = new MemoryCard(cardIndex, false);
                imageCard.backingDirectoryPath = sourceDirectory;
                if (!imageCard.PlanDirectoryImport(sourceDirectory)) return false;
                byte[] fresh = CreateBlankFormatted8MbCard();
                NativeHelpers.CopyUnmanaged(fresh, 0u, imageCard.card, 0u, RawCardSize);
                imageCard.ImportDirectoryTree(sourceDirectory);
                foreach (var item in imageCard.directoryClusters)
                {
                    byte[] source = imageCard.EnsureDirectoryFileLoaded(item.Value.File);
                    int bytes = Math.Min(1024, Math.Max(0, source.Length - item.Value.FileOffset));
                    for (int i = 0; i < bytes; i++)
                        imageCard.card[ClusterLogicalDataOffset(41 + item.Key, i)] = source[item.Value.FileOffset + i];
                }
                RecomputeAllEcc(imageCard.card);
                File.WriteAllBytes(destinationPath, imageCard.card);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] CreateImageFromDIR failed src=\"{srcDIR}\" dst=\"{dstPath}\": {ex.Message}");
                return false;
            }
        }

        // Extracts a standalone raw PS2 memory-card image into a host directory.
        // The destination is synchronized to the image contents in one operation.
        // This conversion does not alter this card instance's active backing mode,
        // insertion state, or live in-memory contents.
        public bool ExtractImage(string srcImg, string dstDIR)
        {
            if (string.IsNullOrWhiteSpace(srcImg) || string.IsNullOrWhiteSpace(dstDIR))
                return false;

            try
            {
                string sourceImage = Path.GetFullPath(srcImg.Trim('"'));
                string destinationDirectory = Path.GetFullPath(dstDIR.Trim('"'));

                if (!File.Exists(sourceImage))
                    return false;

                byte[] image = File.ReadAllBytes(sourceImage);
                if (image.Length != RawCardSize ||
                    !HasPs2MemoryCardSignature(image))
                {
                    return false;
                }

                Directory.CreateDirectory(destinationDirectory);

                MemoryCard imageCard = new MemoryCard(cardIndex, false);
                NativeHelpers.CopyUnmanaged(image, 0u, imageCard.card, 0u, RawCardSize);
                imageCard.ExportDirectoryCluster(destinationDirectory, 0);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[SIO2 MC] ExtractImage failed src=\"{srcImg}\" dst=\"{dstDIR}\": {ex.Message}");
                return false;
            }
        }

        // Image mode: Inserted=true, backing = the designated (existing) image
        // file. If the file is missing or not a valid card size, the card is left
        // not inserted (use NewMCImage to create one).
        public void SetMCImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                SetInserted(false);
                return;
            }

            string fullPath = Path.GetFullPath(path.Trim('"'));

            McDirPath = string.Empty;
            McUseDir = false;
            backingDirectoryPath = string.Empty;
            backingIsDirectory = false;
            backingPath = fullPath;

            if (File.Exists(fullPath) && new FileInfo(fullPath).Length == RawCardSize)
            {
                LoadRawImage(fullPath);
                SetInserted(true);
            }
            else
            {
                SetInserted(false);
            }

            dirty = false;
        }

        // Create a fresh blank formatted image at the designated path, set the
        // card Inserted=true, and back it with that image. Writes persist to it.
        public void NewMCImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string fullPath = Path.GetFullPath(path.Trim('"'));

            McDirPath = string.Empty;
            McUseDir = false;
            backingDirectoryPath = string.Empty;
            backingIsDirectory = false;
            backingPath = fullPath;

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? ".");

            card = CreateBlankFormatted8MbCard();
            SaveRawImage();

            SetInserted(true);
            dirty = false;
        }

        // A new formatted image file, for no slot yet.
        internal static void CreateImage(string path)
        {
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(CreateBlankFormatted8MbCard());
        }

        private void LoadRawImage(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length != RawCardSize)
                throw new InvalidDataException($"Memory card image '{path}' is {data.Length} bytes; expected {RawCardSize} bytes.");

            card = data;
        }

        private void MarkDirty()
        {
            dirty = true;
        }

        private void SaveRawImage()
        {
            if (string.IsNullOrEmpty(backingPath))
                return;

            File.WriteAllBytes(backingPath, card);
            dirty = false;
        }

        internal void SaveIfDirty()
        {
            if (!dirty)
                return;

            if (backingIsDirectory)
            {
                SaveDirectoryBackedCard();
                return;
            }

            SaveRawImage();
        }

    }
}
