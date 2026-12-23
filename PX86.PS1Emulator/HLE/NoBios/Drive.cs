namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement BIOS's CD-ROM functions: reads that wait, commands that end in an event, and
    // the interrupt handler behind those.
    internal static class Drive
    {
        internal const string Rom = """
            ; (command, parameters, count)
            CdSend:
            lui v1, 0x1F80
            lui t1, 0x40
            CdSend1:
            lbu t0, 0x1800(v1)
            addiu t1, t1, -1
            andi t0, t0, 0x80
            beqz t0, CdSend2
            bnez t1, CdSend1
            CdSend2:
            sb zero, 0x1800(v1)
            CdSend3:
            blez a2, CdSend4
            lbu t0, 0(a1)
            addiu a1, a1, 1
            sb t0, 0x1802(v1)
            b CdSend3 | addiu a2, a2, -1
            CdSend4:
            jr ra | sb a0, 0x1801(v1)

            ; Takes the next interrupt: v0 = its number (0 = none came), the status byte kept
            CdTake:
            lui v1, 0x1F80
            li t0, 1
            sb t0, 0x1800(v1)
            lui t1, 0x80
            CdTake1:
            lbu v0, 0x1803(v1)
            addiu t1, t1, -1
            andi v0, v0, 7
            bnez v0, CdTake2
            bnez t1, CdTake1
            CdTake2:
            lbu t0, 0x1801(v1)
            li t1, 0x1F
            sb t1, 0x1803(v1)
            sb t0, cdStatus(zero)
            jr ra | sb zero, 0x1800(v1)

            ; A command answered at once: v0 = 1 when it was accepted
            CdCommand:
            enter 0
            call CdSend
            CdCommand1:
            call CdTake
            li t0, 1
            beq v0, t0, CdCommand1
            xori v0, v0, 3
            sltiu v0, v0, 1
            leave 0

            ; Waits for a command's end
            CdComplete:
            enter 1
            li s0, 8
            CdComplete1:
            call CdTake
            li t0, 2
            beq v0, t0, CdComplete9
            addiu s0, s0, -1
            bnez s0, CdComplete1
            CdComplete9:
            leave 1

            ; a0 = sector: v0 = its place as minute, second, frame
            CdPlace:
            addiu a0, a0, 150
            li t0, 75
            divu a0, t0
            mfhi t1
            mflo t2
            li t0, 60
            nop
            divu t2, t0
            mfhi t2
            mflo t3
            li t0, 10
            nop
            divu t1, t0
            mfhi t4
            mflo t1
            sll t1, t1, 4
            or t1, t1, t4
            divu t2, t0
            mfhi t4
            mflo t2
            sll t2, t2, 4
            or t2, t2, t4
            divu t3, t0
            mfhi t4
            mflo t3
            sll t3, t3, 4
            or v0, t3, t4
            sll t2, t2, 8
            or v0, v0, t2
            sll t1, t1, 16
            jr ra | or v0, v0, t1

            ; a0 = where the sector that is ready goes, a1 = words
            CdFetch:
            lui v1, 0x1F80
            sb zero, 0x1800(v1)
            li t0, 0x80
            sb t0, 0x1803(v1)
            lw t0, 0x10F0(v1)
            ori t0, t0, 0x8000
            sw t0, 0x10F0(v1)
            sw a0, 0x10B0(v1)
            lui t0, 1
            or t0, t0, a1
            sw t0, 0x10B4(v1)
            lui t0, 0x1100
            sw t0, 0x10B8(v1)
            CdFetch1:
            lw t0, 0x10B8(v1)
            lui t1, 0x0100
            and t0, t0, t1
            bnez t0, CdFetch1
            jr ra | sb zero, 0x1803(v1)

            ; (count, sector, buffer): v0 = count, or 0
            CdReadSectors:
            enter 6
            move s0, a0
            move s1, a1
            move s2, a2
            li s4, 5
            lui v1, 0x1F80
            lw s3, 0x1074(v1)
            li t0, -5
            and t0, t0, s3
            sw t0, 0x1074(v1)
            CdReadAgain:
            lui v1, 0x1F80
            li t0, 1
            sb t0, 0x1800(v1)
            li t0, 0x1F
            sb t0, 0x1803(v1)
            sb t0, 0x1802(v1)
            sb zero, 0x1800(v1)
            li t0, 0x80
            sb t0, cdParameters(zero)
            li a0, 0x0E
            li a1, cdParameters
            call CdCommand | li a2, 1
            beqz v0, CdReadRetry
            call CdPlace | move a0, s1
            sw v0, cdParameters(zero)
            li a0, 2
            li a1, cdParameters
            call CdCommand | li a2, 3
            beqz v0, CdReadRetry
            li a0, 6
            call CdCommand | li a2, 0
            beqz v0, CdReadRetry
            li s5, 0
            CdRead2:
            call CdTake
            li t0, 1
            bne v0, t0, CdReadRetry
            sll a0, s5, 11
            addu a0, a0, s2
            call CdFetch | li a1, 0x200
            addiu s5, s5, 1
            bne s5, s0, CdRead2
            li a0, 9
            call CdCommand | li a2, 0
            call CdComplete
            b CdReadEnd | move v0, s0
            CdReadRetry:
            li a0, 9
            call CdCommand | li a2, 0
            beqz v0, CdReadRetry1
            call CdComplete
            CdReadRetry1:
            addiu s4, s4, -1
            bnez s4, CdReadAgain
            li v0, 0
            CdReadEnd:
            lui v1, 0x1F80
            li t0, -5
            sw t0, 0x1070(v1)
            sw s3, 0x1074(v1)
            leave 6

            CdGetStatus:
            enter 1
            lui v1, 0x1F80
            lw s0, 0x1074(v1)
            li t0, -5
            and t0, t0, s0
            sw t0, 0x1074(v1)
            li a0, 1
            call CdCommand | li a2, 0
            lui v1, 0x1F80
            li t0, -5
            sw t0, 0x1070(v1)
            sw s0, 0x1074(v1)
            lbu v0, cdStatus(zero)
            leave 1

            CdInit:
            enter 1
            lui v1, 0x1F80
            lw s0, 0x1074(v1)
            li t0, -5
            and t0, t0, s0
            sw t0, 0x1074(v1)
            li t0, 1
            sb t0, 0x1800(v1)
            li t0, 0x1F
            sb t0, 0x1803(v1)
            sb t0, 0x1802(v1)
            sb zero, 0x1800(v1)
            li a0, 1
            call CdCommand | li a2, 0
            li a0, 0x0A
            call CdCommand | li a2, 0
            call CdComplete
            sw zero, cdState(zero)
            sw zero, currentSector(zero)
            lw t0, cdStarted(zero)
            bnez t0, CdInit1
            li t0, 1
            sw t0, cdStarted(zero)
            call CdAttach
            CdInit1:
            lui v1, 0x1F80
            li t0, -13
            sw t0, 0x1070(v1)
            ori s0, s0, 0xC
            sw s0, 0x1074(v1)
            li v0, 1
            leave 1

            ; Its events and its place in front of the interrupt chain
            CdAttach:
            enter 2
            li s0, 0
            CdAttach1:
            sll t0, s0, 1
            la t1, CdEvents
            addu t0, t0, t1
            lhu a1, 0(t0)
            la a0, 0xF0000003
            li a2, 0x2000
            call OpenEvent | li a3, 0
            sll t0, s0, 2
            sw v0, cdEvents(t0)
            call EnableEvent | move a0, v0
            addiu s0, s0, 1
            slti t0, s0, 5
            bnez t0, CdAttach1
            CdEnqueue:
            li a1, CdElement
            la t0, CdInterrupt
            sw zero, 4(a1)
            sw t0, 8(a1)
            call SysEnqIntRP | li a0, 0
            leave 2
            CdEvents:
            .half 0x10, 0x20, 0x40, 0x80, 0x8000

            CdEnqueueOnly:
            enter 2
            b CdEnqueue

            CdRemove:
            enter 1
            lw t0, cdStarted(zero)
            beqz t0, CdRemove9
            sw zero, cdStarted(zero)
            li s0, 0
            CdRemove1:
            sll t0, s0, 2
            lw a0, cdEvents(t0)
            call CloseEvent
            addiu s0, s0, 1
            slti t0, s0, 5
            bnez t0, CdRemove1
            call CdDequeue
            CdRemove9:
            li v0, 1
            leave 1

            CdDequeue:
            enter 1
            mfc0 s0, status
            mtc0 zero, status
            li a0, 0
            call SysDeqIntRP | li a1, CdElement
            mtc0 s0, status
            leave 1

            ;---------------------------------------------------------------- Commands that end in an event
            ; cdState: 1 = the answer ends it, 2 = position set, seek next, 3 = until complete,
            ; 4 = mode set, read next, 5 = reading
            CdAsyncStatus:
            sw a0, cdBuffer(zero)
            li a0, 1
            li a2, 0
            b CdStart | li t2, 1

            CdAsyncMode:
            sb a0, cdParameters(zero)
            sw zero, cdBuffer(zero)
            li a0, 0x0E
            li a1, cdParameters
            li a2, 1
            b CdStart | li t2, 1

            CdAsyncSeek:
            move a1, a0
            sw zero, cdBuffer(zero)
            li a0, 2
            li a2, 3
            b CdStart | li t2, 2

            CdAsyncRead:
            sb a2, cdParameters(zero)
            sw a0, cdCount(zero)
            sw a1, cdBuffer(zero)
            li a0, 0x0E
            li a1, cdParameters
            li a2, 1
            li t2, 4
            CdStart:
            enter 0
            lw v0, cdState(zero)
            li v1, 0
            bnez v0, CdStart9
            sw t2, cdState(zero)
            call CdSend
            li v1, 1
            CdStart9:
            move v0, v1
            leave 0

            CdInterrupt:
            enter 1
            lui v1, 0x1F80
            lw v0, 0x1070(v1)
            lw t0, 0x1074(v1)
            and v0, v0, t0
            andi v0, v0, 4
            beqz v0, CdInterrupt9
            call CdTake
            move s0, v0
            lui v1, 0x1F80
            li t0, -5
            sw t0, 0x1070(v1)
            lw t0, cdState(zero)
            li t1, 5
            beq s0, t1, CdFailed
            li t1, 4
            beq s0, t1, CdEnded
            beqz t0, CdInterrupt9
            li t1, 1
            beq s0, t1, CdSectorReady
            li t1, 2
            beq s0, t1, CdCompleted
            li t1, 3
            bne s0, t1, CdInterrupt9
            li t1, 1
            beq t0, t1, CdAnswered
            li t1, 2
            beq t0, t1, CdSeekNext
            li t1, 4
            bne t0, t1, CdInterrupt9
            li t0, 5
            sw t0, cdState(zero)
            li a0, 6
            call CdSend | li a2, 0
            b CdInterrupt9
            CdSeekNext:
            li t0, 3
            sw t0, cdState(zero)
            li a0, 0x15
            call CdSend | li a2, 0
            b CdInterrupt9
            CdAnswered:
            lw t0, cdBuffer(zero)
            beqz t0, CdCompleted
            lbu t1, cdStatus(zero)
            nop
            sb t1, 0(t0)
            CdCompleted:
            sw zero, cdState(zero)
            b CdDeliver | li a1, 0x20
            CdSectorReady:
            li t1, 5
            bne t0, t1, CdInterrupt9
            lw a0, cdBuffer(zero)
            lbu t0, cdParameters(zero)
            li a1, 0x200
            andi t0, t0, 0x20
            beqz t0, CdSectorReady1
            li a1, 0x249
            CdSectorReady1:
            sll t0, a1, 2
            addu t0, t0, a0
            call CdFetch | sw t0, cdBuffer(zero)
            lw t0, cdCount(zero)
            addiu t0, t0, -1
            sw t0, cdCount(zero)
            bgtz t0, CdSectorReady2
            li t0, 3
            sw t0, cdState(zero)
            li a0, 9
            call CdSend | li a2, 0
            CdSectorReady2:
            b CdDeliver | li a1, 0x10
            CdEnded:
            b CdDeliver | li a1, 0x80
            CdFailed:
            sw zero, cdState(zero)
            li a1, 0x8000
            CdDeliver:
            la a0, 0xF0000003
            call DeliverEvent
            CdInterrupt9:
            li v0, 0
            leave 1
            """;
    }
}
