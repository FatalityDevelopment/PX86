using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class CDROM
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(sectorSize);
            writer.Write(sectors);
            writer.Write(lastSector);
            writer.Write(parameterCount);
            writer.Write(responseRead);
            writer.Write(responseCount);
            writer.Write(dataRead);
            writer.Write(dataEnd);
            writer.Write(sectorStart);
            writer.Write(sectorEnd);
            writer.Write(index);
            writer.Write(interruptEnable);
            writer.Write(interruptFlag);
            writer.Write(location);
            writer.Write(nextSector);
            writer.Write(discRegion);
            writer.Write(discType);
            writer.Write(mode);
            writer.Write(filterFile);
            writer.Write(filterChannel);
            writer.Write(command);
            writer.Write(completion);
            writer.Write(soundMapCodingInfo);
            writer.Write(muted);
            writer.Write(xaMuted);
            writer.Write(commandPending);
            writer.Write(reading);
            writer.Write(motor);
            writer.Write(locationPending);
            writer.Write(sectorReady);
            writer.Write(audioVolume);
            writer.Write(activeAudioVolume);
            writer.Write(commandCycles);
            writer.Write(sectorCycles);
            writer.Write(completionCycles);
            writer.Write(responseDelay);
            writer.Write(MemoryMarshal.AsBytes(sector.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(dataFIFO.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(parameters.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(response.AsSpan()));
            writer.Write(scanStep);
            writer.Write(qPoint);
            writer.Write(completionFailed);
            writer.Write(lidOpenCycles);
            writer.Write(shellOpened);
            writer.Write(lidInterruptPending);
        }

        internal void LoadState(BinaryReader reader, int version)
        {
            int savedSectorSize = reader.ReadInt32();
            int savedSectors = reader.ReadInt32();
            if (savedSectorSize != sectorSize || savedSectors != sectors)
                throw new InvalidDataException("CD-ROM state does not match the mounted disc geometry.");
            lastSector = reader.ReadInt32();
            parameterCount = reader.ReadInt32();
            responseRead = reader.ReadInt32();
            responseCount = reader.ReadInt32();
            dataRead = reader.ReadInt32();
            dataEnd = reader.ReadInt32();
            sectorStart = reader.ReadInt32();
            sectorEnd = reader.ReadInt32();
            index = reader.ReadInt32();
            interruptEnable = reader.ReadInt32();
            interruptFlag = reader.ReadInt32();
            location = reader.ReadInt32();
            nextSector = reader.ReadInt32();
            discRegion = reader.ReadByte();
            discType = reader.ReadByte();
            mode = reader.ReadByte();
            filterFile = reader.ReadByte();
            filterChannel = reader.ReadByte();
            command = reader.ReadByte();
            completion = reader.ReadByte();
            soundMapCodingInfo = reader.ReadByte();
            muted = reader.ReadBoolean();
            xaMuted = reader.ReadBoolean();
            commandPending = reader.ReadBoolean();
            reading = reader.ReadBoolean();
            motor = reader.ReadBoolean();
            locationPending = reader.ReadBoolean();
            sectorReady = reader.ReadBoolean();
            audioVolume = reader.ReadUInt32();
            activeAudioVolume = reader.ReadUInt32();
            commandCycles = reader.ReadInt64();
            sectorCycles = reader.ReadInt64();
            completionCycles = reader.ReadInt64();
            responseDelay = reader.ReadInt64();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(sector.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(dataFIFO.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(parameters.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(response.AsSpan()));
            scanStep = 0;
            qPoint = 0;
            completionFailed = false;
            if (version >= 8)
            {
                scanStep = reader.ReadInt32();
                qPoint = reader.ReadByte();
                completionFailed = reader.ReadBoolean();
                if (scanStep is < -32 or > 32 || (completion == 0x1D && !completionFailed && !ValidQPoint(qPoint)))
                    throw new InvalidDataException("Invalid CD-ROM scan/TOC state.");
            }
            lidOpenCycles = 0;
            shellOpened = lidInterruptPending = false;
            if (version >= 10)
            {
                lidOpenCycles = reader.ReadInt64();
                shellOpened = reader.ReadBoolean();
                lidInterruptPending = reader.ReadBoolean();
                if (lidOpenCycles < 0 || lidOpenCycles > HWController.Clock / 2)
                    throw new InvalidDataException("Invalid CD-ROM lid state.");
            }
            if (sectorSize is not (0 or 2048 or 2352) || sectors < 0 || parameterCount is < 0 or > 16 ||
                responseRead < 0 || responseRead > responseCount || responseCount > 16 ||
                dataRead < 0 || dataRead > dataEnd || dataEnd > dataFIFO.Length ||
                sectorStart < 0 || sectorStart > sectorEnd || sectorEnd > sector.Length || index is < 0 or > 3)
                throw new InvalidDataException("Invalid CD-ROM state.");
        }
        internal void DumpXAState(BinaryWriter writer)
        {
            writer.Write(incomingSector);
            writer.Write(xaPosition);
            writer.Write(xaSixStep);
            writer.Write(xaL1);
            writer.Write(xaL2);
            writer.Write(xaR1);
            writer.Write(xaR2);
            writer.Write(MemoryMarshal.AsBytes(xaRingLeft.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(xaRingRight.AsSpan()));
            writer.Write(xaCount);
            for (int i = 0; i < xaCount; i++)
            {
                int pos = (xaRead + i) & (XACapacity - 1);
                writer.Write(xaLeft[pos]);
                writer.Write(xaRight[pos]);
            }
            writer.Write(playing);
        }

        internal void LoadXAState(BinaryReader reader, int version)
        {
            ResetXA();
            playing = false;
            if (version == 1)
            {
                Array.Copy(sector, incomingSector, sector.Length);
                return;
            }
            reader.BaseStream.ReadExactly(incomingSector);
            xaPosition = reader.ReadInt32();
            xaSixStep = reader.ReadInt32();
            xaL1 = reader.ReadInt32();
            xaL2 = reader.ReadInt32();
            xaR1 = reader.ReadInt32();
            xaR2 = reader.ReadInt32();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(xaRingLeft.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(xaRingRight.AsSpan()));
            xaCount = reader.ReadInt32();
            if (xaPosition is < 0 or > 31 || xaSixStep is < 0 or > 5 || xaCount is < 0 or > XACapacity ||
                xaL1 is < short.MinValue or > short.MaxValue || xaL2 is < short.MinValue or > short.MaxValue ||
                xaR1 is < short.MinValue or > short.MaxValue || xaR2 is < short.MinValue or > short.MaxValue)
                throw new InvalidDataException("Invalid CD-ROM XA state.");
            for (int i = 0; i < xaCount; i++)
            {
                xaLeft[i] = reader.ReadInt16();
                xaRight[i] = reader.ReadInt16();
            }
            if (version >= 3) playing = reader.ReadBoolean();
        }
    }
}
