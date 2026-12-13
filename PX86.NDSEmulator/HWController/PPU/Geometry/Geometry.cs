namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Geometry
    {
        private readonly CPUIO cpuio;
        private readonly byte[] commands = new byte[256];
        private readonly uint[] words = new uint[256];
        private readonly uint[] parameters = new uint[32];
        private int head, count, parameterCount, remainingCycles, pendingTests, pendingStack;
        public string ErrorContext = string.Empty;
        // At most one ARM instruction's outstanding bus writes (STM: 16 words).
        // This is not additional FIFO capacity: GXSTAT counts accepted entries only.
        private readonly uint[] cpuWriteAddress = new uint[16], cpuWriteData = new uint[16];
        private int cpuWriteHead, cpuWriteCount;
        public bool CPUWritePending => cpuWriteCount != 0;
        public const int BusWait = 1;
        private uint packed;
        private int packedCount, packedParameters;
        private byte activeCommand;
        private uint irqMode;
        private bool swapPending, matrixError;
        public uint ErrorCommand;

        public Geometry(CPUIO cpuio)
        {
            this.cpuio = cpuio;
            Reset();
        }

        public void Reset()
        {
            head = count = parameterCount = remainingCycles = packedCount = packedParameters = 0;
            cpuWriteHead = cpuWriteCount = 0;
            packed = irqMode = ErrorCommand = 0;
            activeCommand = 0;
            pendingTests = pendingStack = 0;
            ErrorContext = string.Empty;
            swapPending = matrixError = false;
            ResetMatrices();
            ResetCommands();
        }

        public uint Status => (boxVisible ? 2u : 0) | (pendingTests != 0 ? 1u : 0) | (pendingStack != 0 ? 0x4000u : 0) | irqMode | (uint)(positionStackPointer << 8) | (uint)(projectionStackPointer << 13)
            | (matrixError ? 0x8000u : 0) | ((uint)count << 16)
            | (count < 128 ? 0x02000000u : 0) | (count == 0 ? 0x04000000u : 0)
            | (count != 0 || remainingCycles != 0 || swapPending || parameterCount != 0 ? 0x08000000u : 0);

        public void WriteStatus(uint data, uint mask)
        {
            irqMode = ((irqMode & ~mask) | data) & 0xC0000000;
            if ((data & mask & 0x8000) != 0)
            {
                matrixError = false;
                projectionStackPointer = textureStackPointer = 0;
            }
            UpdateIRQ();
        }

        public bool DMARequest => count < 128;
        public void UpdateIRQ()
        {
            if ((irqMode == 0x40000000 && count < 128) || (irqMode == 0x80000000 && count == 0))
                cpuio.Request(21);
        }

        private int Enqueue(byte command, uint word)
        {
            if (count == 256) return BusWait;
            int tail = (head + count) & 255;
            commands[tail] = command;
            words[tail] = word;
            count++;
            if (command is >= 0x70 and <= 0x72) pendingTests++;
            if (command is 0x11 or 0x12) pendingStack++;
            return 0;
        }

        private int CommandError(byte command, uint word, string reason)
        {
            ErrorCommand = command;
            ErrorContext = $"{reason}; command={command:X2} word={word:X8} GXSTAT={Status:X8} FIFO={count}/256 active={activeCommand:X2} parameters={parameterCount} packed={packed:X8} remainingCycles={remainingCycles}";
            return -2;
        }

        // Side-effectful DMA reads (e.g. card/IPC) must not occur until the
        // destination can accept any possible word. For memory sources the
        // exact word can be checked without consuming a device register.
        public bool DMAWriteReady(uint address) => count <= (address >= 0x440 ? 255 : 252);

        public int WriteCPUCommand(uint address, uint data)
        {
            if (cpuWriteCount == 0)
            {
                int result = WriteCommand(address, data);
                if (result != BusWait) return result;
            }
            if (cpuWriteCount == cpuWriteAddress.Length)
                return CommandError(0, data, "ARM9 outstanding geometry bus writes exceed one instruction");
            int tail = (cpuWriteHead + cpuWriteCount) & 15;
            cpuWriteAddress[tail] = address;
            cpuWriteData[tail] = data;
            cpuWriteCount++;
            return 0;
        }

        public int DrainCPUWrites()
        {
            while (cpuWriteCount != 0)
            {
                int result = WriteCommand(cpuWriteAddress[cpuWriteHead], cpuWriteData[cpuWriteHead]);
                if (result == BusWait) break;
                if (result != 0) return result;
                cpuWriteHead = (cpuWriteHead + 1) & 15;
                cpuWriteCount--;
            }
            return 0;
        }

        public int WriteCommand(uint address, uint data)
        {
            if (address >= 0x440)
            {
                byte command = (byte)((address - 0x400) >> 2);
                if (ParameterLength(command) < 0) return CommandError(command, data, "invalid direct command");
                return Enqueue(command, data);
            }

            if (packedCount == 0)
            {
                // Reserve entries for the leading parameterless commands only.
                // Invalid packed opcodes are ignored by the hardware, consuming no parameters.
                int emptyCommands = 0;
                for (int n = 0; n < 4; n++)
                {
                    byte command = (byte)(data >> (n * 8));
                    if (ParameterLength(command) < 0) data &= ~(0xFFu << (n * 8));
                }
                for (int n = 0; n < 4; n++)
                {
                    byte command = (byte)(data >> (n * 8));
                    if (ParameterLength(command) != 0) break;
                    if (command != 0) emptyCommands++;
                }
                if (count + emptyCommands > 256) return BusWait;
                packed = data;
                packedCount = 4;
                packedParameters = ParameterLength((byte)packed);
            }
            else
            {
                int required = 1;
                if (packedParameters == 1)
                {
                    for (int n = 1; n < packedCount; n++)
                    {
                        byte next = (byte)(packed >> (n * 8));
                        if (ParameterLength(next) != 0) break;
                        if (next != 0) required++;
                    }
                }
                if (count + required > 256) return BusWait;
                int result = Enqueue((byte)packed, data);
                if (result != 0) return result;
                packedParameters--;
                if (packedParameters != 0) return 0;
                packed >>= 8;
                packedCount--;
                if (packedCount != 0) packedParameters = ParameterLength((byte)packed);
            }

            while (packedCount != 0 && packedParameters == 0)
            {
                if ((byte)packed != 0)
                {
                    int result = Enqueue((byte)packed, 0);
                    if (result != 0) return result;
                }
                packed >>= 8;
                packedCount--;
                if (packedCount != 0) packedParameters = ParameterLength((byte)packed);
            }
            return 0;
        }

        public int Advance(int cycles, bool vblank)
        {
            if (swapPending)
            {
                if (!vblank) return 0;
                swapPending = false;
                SwapPolygons();
                remainingCycles = 392;
            }
            while (cycles > 0)
            {
                if (remainingCycles > 0)
                {
                    int elapsed = Math.Min(remainingCycles, cycles);
                    remainingCycles -= elapsed;
                    cycles -= elapsed;
                    if (remainingCycles == 0)
                    {
                        if (activeCommand is >= 0x70 and <= 0x72) pendingTests -= ParameterLength(activeCommand);
                        if (activeCommand is 0x11 or 0x12) pendingStack--;
                    }
                    if (cycles == 0) break;
                }
                if (count == 0) break;
                byte command = commands[head];
                uint word = words[head];
                head = (head + 1) & 255;
                count--;
                int length = ParameterLength(command);
                if (parameterCount == 0) activeCommand = command;
                if (activeCommand != command || length < 0)
                {
                    return CommandError(command, word, "command parameter sequence mismatch");
                }
                if (length != 0) parameters[parameterCount++] = word;
                if (parameterCount < length) continue;
                parameterCount = 0;
                int result = Execute(command);
                if (result < 0)
                {
                    return CommandError(command, word, "command execution failed");
                }
                if (swapPending) break;
                remainingCycles = result;
            }
            UpdateIRQ();
            return 0;
        }
    }
}
