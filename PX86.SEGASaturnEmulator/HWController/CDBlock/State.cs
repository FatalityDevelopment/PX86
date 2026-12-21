using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public partial class CDBlock
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(copyError);
            writer.Write(getLength);
            writer.Write(putLength);
            writer.Write(transferBlock);
            writer.Write(transferByte);
            writer.Write(searchPart);
            writer.Write(searchIndex);
            writer.Write(searchFad);
            writer.Write(delay);
            writer.Write(free);
            writer.Write(position);
            writer.Write(end);
            writer.Write(playStart);
            writer.Write(playRepeat);
            writer.Write(repeatCount);
            writer.Write(connection);
            writer.Write(lastPartition);
            writer.Write(actualWords);
            writer.Write(transferPartition);
            writer.Write(transferStart);
            writer.Write(transferCount);
            writer.Write(transferOffset);
            writer.Write(transferLength);
            writer.Write(scanDirection);
            writer.Write(dataSpeed);
            writer.Write(fileFirst);
            writer.Write(fileCount);
            writer.Write(fileUnit);
            writer.Write(fileGap);
            writer.Write(fileUnitPosition);
            writer.Write(volumeStart);
            writer.Write(cddaRead);
            writer.Write(cddaWrite);
            writer.Write(cddaCount);
            writer.Write(hirq);
            writer.Write(mask);
            writer.Write(discType);
            writer.Write(transferTOC);
            writer.Write(transferDelete);
            writer.Write(playing);
            writer.Write(trayOpen);
            writer.Write(transferMetadata);
            writer.Write(transferPut);
            writer.Write(fileReading);
            writer.Write(responsePending);
            writer.Write(startupSignature);
            writer.Write(AuthenticationComplete);
            writer.Write(InitializationComplete);
            writer.Write(starting);
            writer.Write(driveStarting);
            writer.Write(swapClosing);
            writer.Write(sectorPhase);
            writer.Write(reportPhase);
            writer.Write(startupPhase);
            writer.Write(drivePhase);
            writer.Write(trayPhase);
            writer.Write(status);
            writer.Write(MemoryMarshal.AsBytes(cr.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(command.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(counts.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(fad.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(occupied.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(rangeStart.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(rangeLength.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(mode.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(yes.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(no.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(toc.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(sectorData.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(filterFile.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(filterChannel.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(filterMask.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(filterValue.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(transferBlocks.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(moveDestinations.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(metadata.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(cdda.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(directorySector.AsSpan()));
            for (int i = 0; i < SelectorCount; i++)
                for (int j = 0; j < BlockCount; j++) writer.Write(partitions[i, j]);
            writer.Write(directory.Count);
            foreach (FileEntry entry in directory) DumpFileEntry(writer, entry);
            DumpFileEntry(writer, currentDirectory);
        }

        internal void LoadState(BinaryReader reader)
        {
            copyError = reader.ReadInt32();
            getLength = reader.ReadInt32();
            putLength = reader.ReadInt32();
            transferBlock = reader.ReadInt32();
            transferByte = reader.ReadInt32();
            searchPart = reader.ReadInt32();
            searchIndex = reader.ReadInt32();
            searchFad = reader.ReadInt32();
            delay = reader.ReadInt32();
            free = reader.ReadInt32();
            position = reader.ReadInt32();
            end = reader.ReadInt32();
            playStart = reader.ReadInt32();
            playRepeat = reader.ReadInt32();
            repeatCount = reader.ReadInt32();
            connection = reader.ReadInt32();
            lastPartition = reader.ReadInt32();
            actualWords = reader.ReadInt32();
            transferPartition = reader.ReadInt32();
            transferStart = reader.ReadInt32();
            transferCount = reader.ReadInt32();
            transferOffset = reader.ReadInt32();
            transferLength = reader.ReadInt32();
            scanDirection = reader.ReadInt32();
            dataSpeed = reader.ReadInt32();
            fileFirst = reader.ReadInt32();
            fileCount = reader.ReadInt32();
            fileUnit = reader.ReadInt32();
            fileGap = reader.ReadInt32();
            fileUnitPosition = reader.ReadInt32();
            volumeStart = reader.ReadInt32();
            cddaRead = reader.ReadInt32();
            cddaWrite = reader.ReadInt32();
            cddaCount = reader.ReadInt32();
            hirq = reader.ReadUInt16();
            mask = reader.ReadUInt16();
            discType = reader.ReadUInt16();
            transferTOC = reader.ReadBoolean();
            transferDelete = reader.ReadBoolean();
            playing = reader.ReadBoolean();
            trayOpen = reader.ReadBoolean();
            transferMetadata = reader.ReadBoolean();
            transferPut = reader.ReadBoolean();
            fileReading = reader.ReadBoolean();
            responsePending = reader.ReadBoolean();
            startupSignature = reader.ReadBoolean();
            AuthenticationComplete = reader.ReadBoolean();
            InitializationComplete = reader.ReadBoolean();
            starting = reader.ReadBoolean();
            driveStarting = reader.ReadBoolean();
            swapClosing = reader.ReadBoolean();
            sectorPhase = reader.ReadInt64();
            reportPhase = reader.ReadInt64();
            startupPhase = reader.ReadInt64();
            drivePhase = reader.ReadInt64();
            trayPhase = reader.ReadInt64();
            status = reader.ReadByte();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(cr.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(command.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(counts.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(fad.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(occupied.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(rangeStart.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(rangeLength.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(mode.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(yes.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(no.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(toc.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(sectorData.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(filterFile.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(filterChannel.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(filterMask.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(filterValue.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(transferBlocks.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(moveDestinations.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(metadata.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(cdda.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(directorySector.AsSpan()));
            for (int i = 0; i < SelectorCount; i++)
                for (int j = 0; j < BlockCount; j++) partitions[i, j] = reader.ReadInt32();
            int count = reader.ReadInt32();
            if (count < 0 || count > 65536) throw new InvalidDataException("Invalid Saturn CD directory count.");
            directory.Clear();
            directoryScratch.Clear();
            for (int i = 0; i < count; i++) directory.Add(LoadFileEntry(reader));
            currentDirectory = LoadFileEntry(reader);
            Error = string.Empty;

        }
        private static void DumpFileEntry(BinaryWriter writer, FileEntry entry)
        {
            writer.Write(entry.Lba); writer.Write(entry.Size); writer.Write(entry.Unit);
            writer.Write(entry.Gap); writer.Write(entry.Number); writer.Write(entry.Attributes);
        }
        private static FileEntry LoadFileEntry(BinaryReader reader) => new(reader.ReadInt32(), reader.ReadInt32(),
            reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
    }
}
