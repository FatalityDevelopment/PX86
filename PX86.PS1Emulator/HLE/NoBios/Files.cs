namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement BIOS's file functions and its devices tty, cdrom and bu (memory cards).
    // Open files: {mode, unit, buffer, count, position, device flags, error, device, size, start, number}.
    internal static class Files
    {
        internal const string Rom = """
            ;---------------------------------------------------------------- Device and file tables
            InitFiles:
            enter 0
            li v0, FILES
            sw v0, 0x140(zero)
            li v0, 0x2C0
            sw v0, 0x144(zero)
            li v0, DEVICES
            sw v0, 0x150(zero)
            li v0, 0x320
            sw v0, 0x154(zero)
            la a0, TtyDevice
            call AddDevice
            la a0, CdDevice
            call AddDevice
            la a0, CardDevice
            call AddDevice
            la t0, FILES
            li t1, 1
            li t2, DEVICES
            sw t1, 0x00(t0)
            sw t1, 0x14(t0)
            sw t2, 0x1C(t0)
            li t3, 2
            sw t3, 0x2C(t0)
            sw t1, 0x40(t0)
            sw t2, 0x48(t0)
            sw t1, 0x54(t0)
            leave 0

            AddDevice:
            li t0, DEVICES
            li t1, 10
            AddDevice1:
            lw t2, 0(t0)
            beqz t2, AddDevice2
            addiu t1, t1, -1
            bnez t1, AddDevice1 | addiu t0, t0, 0x50
            jr ra | li v0, 0
            AddDevice2:
            enter 0
            li t1, 20
            AddDevice3:
            lw t2, 0(a0)
            addiu a0, a0, 4
            sw t2, 0(t0)
            addiu t1, t1, -1
            bnez t1, AddDevice3 | addiu t0, t0, 4
            lw v0, -0x40(t0)
            beqz v0, AddDevice4
            jalr v0
            AddDevice4:
            li v0, 1
            leave 0

            RemoveDevice:
            enter 2
            move s1, a0
            li s0, DEVICES
            RemoveDevice1:
            lw a0, 0(s0)
            beqz a0, RemoveDevice2
            call StrCmp | move a1, s1
            bnez v0, RemoveDevice2
            sw zero, 0(s0)
            b RemoveDevice3 | li v0, 1
            RemoveDevice2:
            addiu s0, s0, 0x50
            li t0, DEVICES+0x320
            bne s0, t0, RemoveDevice1
            li v0, 0
            RemoveDevice3:
            leave 2

            ; a0 = "name00:path": v0 = device or 0, v1 = unit, a0 = path
            FindDevice:
            li v0, DEVICES
            FindDevice1:
            lw t0, 0(v0)
            move t1, a0
            beqz t0, FindDevice4
            FindDevice2:
            lbu t2, 0(t0)
            lbu t3, 0(t1)
            beqz t2, FindDevice3
            addiu t0, t0, 1
            beq t2, t3, FindDevice2 | addiu t1, t1, 1
            b FindDevice4
            FindDevice3:
            li v1, 0
            FindDigit:
            lbu t3, 0(t1)
            addiu t1, t1, 1
            li t2, ':'
            beq t3, t2, FindDevice9
            addiu t3, t3, -0x30
            sltiu t2, t3, 10
            beqz t2, FindDevice4
            sll v1, v1, 4
            b FindDigit | or v1, v1, t3
            FindDevice4:
            addiu v0, v0, 0x50
            li t0, DEVICES+0x320
            bne v0, t0, FindDevice1
            li v0, 0x13
            sw v0, lastError(zero)
            jr ra | li v0, 0
            FindDevice9:
            jr ra | move a0, t1

            ; a0 = number: v0 = the open file or 0
            GetFile:
            sltiu v0, a0, 16
            beqz v0, GetFile8
            sll v0, a0, 5
            sll t0, a0, 3
            addu v0, v0, t0
            sll t0, a0, 2
            addu v0, v0, t0
            la t0, FILES
            addu v0, v0, t0
            lw t0, 0(v0)
            beqz t0, GetFile8
            jr ra
            GetFile8:
            li v0, 9
            sw v0, lastError(zero)
            jr ra | li v0, 0

            ;---------------------------------------------------------------- Files
            Open:
            enter 4
            move s1, a1
            call FindDevice
            beqz v0, OpenFail
            move s2, a0
            la s0, FILES
            li s3, 0
            Open2:
            lw t0, 0(s0)
            beqz t0, Open3
            addiu s3, s3, 1
            sltiu t0, s3, 16
            bnez t0, Open2 | addiu s0, s0, 0x2C
            li t0, 0x18
            b OpenFail | sw t0, lastError(zero)
            Open3:
            sw s1, 0x00(s0)
            sw v1, 0x04(s0)
            sw zero, 0x08(s0)
            sw zero, 0x0C(s0)
            sw zero, 0x10(s0)
            lw t0, 4(v0)
            sw zero, 0x18(s0)
            sw t0, 0x14(s0)
            sw v0, 0x1C(s0)
            sw s3, 0x28(s0)
            lw t0, 0x14(v0)
            move a0, s0
            move a1, s2
            jalr t0 | move a2, s1
            beqz v0, Open4
            lw t0, 0x18(s0)
            sw zero, 0(s0)
            sw t0, lastError(zero)
            OpenFail:
            b Open9 | li v0, -1
            Open4:
            move v0, s3
            Open9:
            leave 4

            Close:
            enter 2
            move s1, a0
            call GetFile
            beqz v0, CloseFail
            move s0, v0
            lw t0, 0x1C(s0)
            nop
            lw t0, 0x1C(t0)
            jalr t0 | move a0, s0
            sw zero, 0(s0)
            b Close9 | move v0, s1
            CloseFail:
            li v0, -1
            Close9:
            leave 2

            Read:
            li a3, 0x24
            b Transfer
            Write:
            li a3, 0x28
            Transfer:
            enter 4
            move s1, a1
            move s2, a2
            move s3, a3
            call GetFile
            beqz v0, TransferFail
            move s0, v0
            sw s1, 0x08(s0)
            sw s2, 0x0C(s0)
            lw t0, 0x14(s0)
            lw t1, 0x1C(s0)
            andi t0, t0, 0x10
            beqz t0, Transfer1
            addu t1, t1, s3
            lw t1, 0(t1)
            move a0, s0
            move a1, s1
            jalr t1 | move a2, s2
            b Transfer2
            Transfer1:
            lw t1, 0x18(t1)
            srl a1, s3, 3
            addiu a1, a1, -3
            jalr t1 | move a0, s0
            Transfer2:
            bgez v0, Transfer9
            lw t0, 0x18(s0)
            sw t0, lastError(zero)
            b Transfer9
            TransferFail:
            li v0, -1
            Transfer9:
            leave 4

            Seek:
            enter 2
            move s0, a1
            move s1, a2
            call GetFile
            beqz v0, SeekFail
            li t0, 1
            lw t1, 0x10(v0)
            beqz s1, Seek1
            bne s1, t0, Seek2
            addu s0, s0, t1
            Seek1:
            move t1, s0
            Seek2:
            sw t1, 0x10(v0)
            b Seek9 | move v0, t1
            SeekFail:
            li v0, -1
            Seek9:
            leave 2

            Control:
            enter 2
            move s0, a1
            move s1, a2
            call GetFile
            beqz v0, ControlFail
            lw t0, 0x1C(v0)
            move a0, v0
            lw t0, 0x20(t0)
            move a1, s0
            jalr t0 | move a2, s1
            b Control9
            ControlFail:
            li v0, -1
            Control9:
            leave 2

            IsTerminal:
            enter 0
            call GetFile
            beqz v0, IsTerminal9
            lw v0, 0x14(v0)
            andi v0, v0, 2
            IsTerminal9:
            leave 0

            GetChar:
            jr ra | li v0, -1
            PutC:
            PutChar:
            jr ra | move v0, a0
            GetS:
            sb zero, 0(a0)
            jr ra | li v0, 0

            GetError:
            lw v0, lastError(zero)
            jr ra
            GetFileError:
            enter 0
            call GetFile
            beqz v0, GetFileError9
            lw v0, 0x18(v0)
            GetFileError9:
            leave 0

            ; Functions that take a path. a3 = the device function; a1, a2 go along.
            FirstFile:
            b PathCall | li a3, 0x34
            Erase:
            b PathCall | li a3, 0x2C
            Undelete:
            b PathCall | li a3, 0x30
            Format:
            b PathCall | li a3, 0x3C
            ChangeDir:
            li a3, 0x40
            PathCall:
            enter 3
            move s0, a1
            move s1, a3
            call FindDevice
            beqz v0, PathCall9
            sw v1, findFile+4(zero)
            lw t0, 4(v0)
            sw zero, findFile+0x18(zero)
            sw t0, findFile+0x14(zero)
            sw v0, findFile+0x1C(zero)
            addu t0, v0, s1
            lw t0, 0(t0)
            move a1, a0
            li a0, findFile
            jalr t0 | move a2, s0
            bnez v0, PathCall9
            lw t0, findFile+0x18(zero)
            beqz t0, PathCall9
            sw t0, lastError(zero)
            PathCall9:
            leave 3

            NextFile:
            lw t0, findFile+0x1C(zero)
            beqz t0, NextFile9
            lw t0, 0x38(t0)
            move a1, a0
            jr t0 | li a0, findFile
            NextFile9:
            jr ra | li v0, 0

            Rename:
            enter 2
            move s0, a0
            move a0, a1
            call FindDevice
            beqz v0, Rename9
            move s1, a0
            call FindDevice | move a0, s0
            beqz v0, Rename9
            sw v1, findFile+4(zero)
            sw zero, findFile+0x18(zero)
            sw v0, findFile+0x1C(zero)
            lw t0, 0x44(v0)
            move a1, a0
            li a0, findFile
            move a2, a0
            jalr t0 | move a3, s1
            lw t0, findFile+0x18(zero)
            beqz t0, Rename9
            sw t0, lastError(zero)
            Rename9:
            leave 2

            TestDevice:
            enter 0
            call FindDevice
            sltu v0, zero, v0
            leave 0

            ;---------------------------------------------------------------- Devices
            TtyDevice:
            .word TtyName, 1, 1, TtyName
            .word Nothing, Nothing, Nothing, Nothing, Nothing, Nothing, Nothing, Nothing
            .word Nothing, Nothing, Nothing, Nothing, Nothing, Nothing, Nothing, Nothing
            TtyName:
            .ascii "tty"
            CdDevice:
            .word CdName, 0x14, 0x800, CdText
            .word Nothing, CdOpen, Nothing, Nothing, Nothing, CdRead, ReadOnly, Nothing
            .word Nothing, CdFirst, CdNext, Nothing, CdChangeDir, Nothing, Nothing, Nothing
            CdName:
            .ascii "cdrom"
            CdText:
            .ascii "CD-ROM"
            CardDevice:
            .word CardName, 0x14, 0x80, CardText
            .word Nothing, CardOpen, Nothing, Nothing, Nothing, CardReadFile, CardWriteFile, CardErase
            .word CardUndelete, CardFirst, CardNext, CardFormat, Nothing, CardRename, Nothing, Nothing
            CardName:
            .ascii "bu"
            CardText:
            .ascii "MEMORY CARD"
            ReadOnly:
            jr ra | li v0, -1

            ;---------------------------------------------------------------- Memory card files
            ; Waits for the access just queued; v0 = how it ended
            CardFinish:
            li v0, 1
            sw v0, cardQuiet(zero)
            la t0, 0x800000
            CardFinish1:
            lw v0, cardBusy(zero)
            beqz v0, CardFinish2
            addiu t0, t0, -1
            bnez t0, CardFinish1
            sw zero, cardBusy(zero)
            sw zero, cardActive(zero)
            jr ra | li v0, 0x100
            CardFinish2:
            lw v0, cardResult(zero)
            jr ra

            ; a0 = file: 0 when its card is there and its directory known; else the error is set
            CardCheck:
            enter 2
            move s0, a0
            call CardWait | li a0, 0
            lw s1, 4(s0)
            call CardInfo | move a0, s1
            call CardFinish
            li t0, 0x2000
            beq v0, t0, CardCheck1
            li t0, 4
            bne v0, t0, CardCheck8
            andi t0, s1, 0x10
            srl t0, t0, 2
            lw t0, cardKnown(t0)
            li v0, 0
            bnez t0, CardCheck9
            CardCheck1:
            call CardLoad | move a0, s1
            call CardFinish
            li t0, 4
            li v0, 0
            lw t1, cardResult(zero)
            nop
            beq t1, t0, CardCheck9
            CardCheck8:
            li t0, 0x10
            sw t0, 0x18(s0)
            li v0, -1
            CardCheck9:
            leave 2

            ; (channel, entry): v0 = its address
            CardEntry:
            andi t0, a0, 0x10
            sll t0, t0, 5
            sll t1, a1, 5
            addu t0, t0, t1
            la v0, DIRECTORY
            jr ra | addu v0, v0, t0

            ; (channel, name, state): v0 = the entry or 0, v1 = its number
            CardFind:
            enter 5
            move s0, a0
            move s1, a1
            move s2, a2
            li s3, 0
            CardFind1:
            move a0, s0
            call CardEntry | move a1, s3
            move s4, v0
            lw t0, 0(s4)
            nop
            bne t0, s2, CardFind2
            move a0, s1
            call StrCmp | addiu a1, s4, 10
            move v1, s3
            beqz v0, CardFind9 | move v0, s4
            CardFind2:
            addiu s3, s3, 1
            slti t0, s3, 15
            bnez t0, CardFind1
            li v0, 0
            CardFind9:
            leave 5

            ; (channel, entry): writes it to the card; 0 or -1
            CardStore:
            enter 2
            move s0, a0
            move s1, a1
            call CardEntry
            la t0, FRAME
            li t1, 32
            li t3, 0
            CardStore1:
            slti t4, t1, 1
            bnez t4, CardStore2 | li t2, 0
            lbu t2, 0(v0)
            addiu v0, v0, 1
            CardStore2:
            xor t3, t3, t2
            sb t2, 0(t0)
            addiu t1, t1, -1
            li t4, -95
            bne t1, t4, CardStore1 | addiu t0, t0, 1
            sb t3, 0(t0)
            move a0, s0
            call CardFrame | addiu a1, s1, 1
            leave 2

            ; (channel, sector): writes FRAME there; 0 or -1
            CardFrame:
            enter 0
            la a2, FRAME
            li t0, 1
            sw t0, cardNewOk(zero)
            call CardWrite
            call CardFinish
            li t0, 4
            bne v0, t0, CardWritten9 | li v0, -1

            ; A write of the caller's is announced to software as well
            CardWritten:
            la a0, 0xF4000001
            call DeliverEvent | li a1, 4
            li v0, 0
            CardWritten9:
            leave 0

            ; _bu_init: writes the test sector of both cards, which marks them as seen, and reads
            ; their directories. Programs call it with interrupts still off, and the sectors need them.
            CardStartUp:
            enter 2
            mfc0 s1, status
            nop
            ori t0, s1, 0x401
            mtc0 t0, status
            li s0, 0
            CardStartUp1:
            call NewCard
            move a0, s0
            li a1, 0x3F
            call CardWrite | li a2, 0
            call CardFinish
            li t0, 4
            bne v0, t0, CardStartUp2
            call CardLoad | move a0, s0
            call CardFinish
            CardStartUp2:
            addiu s0, s0, 0x10
            slti t0, s0, 0x20
            bnez t0, CardStartUp1
            mtc0 s1, status
            leave 2

            CardOpen:
            enter 8
            move s0, a0
            move s1, a1
            move s2, a2
            ; Opened for access behind the caller's back: from the directory as it is known, since
            ; the caller may be an interrupt handler, where the card does not move
            andi t0, s2, 0x8000
            beqz t0, CardOpen0
            lw t0, 4(s0)
            nop
            andi t0, t0, 0x10
            srl t0, t0, 2
            lw t0, cardKnown(t0)
            nop
            bnez t0, CardOpen2
            li t0, 0x10
            sw t0, 0x18(s0)
            b CardOpen9 | li v0, -1
            CardOpen0:
            call CardCheck
            bnez v0, CardOpen9
            CardOpen2:
            lw s6, 4(s0)
            move a1, s1
            li a2, 0x51
            call CardFind | move a0, s6
            andi t0, s2, 0x200
            bnez t0, CardCreate
            li t0, 2
            beqz v0, CardOpen8
            CardOpen1:
            lw t0, 4(v0)
            sw v1, 0x24(s0)
            sw t0, 0x20(s0)
            b CardOpen9 | li v0, 0
            CardCreate:
            li t0, 0x11
            bnez v0, CardOpen8
            srl s2, s2, 16
            beqz s2, CardCreateFull
            li s3, 0
            li s4, 0
            CardCount:
            move a0, s6
            call CardEntry | move a1, s3
            lw t0, 0(v0)
            li t1, 0xA0
            andi t0, t0, 0xF0
            bne t0, t1, CardCount1
            addiu s4, s4, 1
            CardCount1:
            addiu s3, s3, 1
            slti t0, s3, 15
            bnez t0, CardCount
            slt t0, s4, s2
            beqz t0, CardCreate1
            CardCreateFull:
            b CardOpen8 | li t0, 0x1C
            ; s2 = blocks left, s3 = entry, s4 = the entry before, s5 = the first, s7 = state
            CardCreate1:
            li s3, 0
            li s4, 0
            li s5, -1
            CardCreate2:
            move a0, s6
            call CardEntry | move a1, s3
            lw t0, 0(v0)
            li t1, 0xA0
            andi t0, t0, 0xF0
            bne t0, t1, CardCreate6
            li t0, 8
            move t1, v0
            CardCreate3:
            sw zero, 0(t1)
            addiu t0, t0, -1
            bnez t0, CardCreate3 | addiu t1, t1, 4
            li t0, -1
            sh t0, 8(v0)
            bne s5, t0, CardCreate4
            move s5, s3
            li t0, 0x51
            sll t1, s2, 13
            sw t0, 0(v0)
            sw t1, 4(v0)
            move s7, v0
            addiu a0, v0, 10
            move a1, s1
            call StrNCpy | li a2, 20
            b CardCreate5 | move v0, s7
            CardCreate4:
            li t0, 0x52
            li t1, 1
            bne s2, t1, CardCreate7
            li t0, 0x53
            CardCreate7:
            sw t0, 0(v0)
            sh s3, 8(s4)
            CardCreate5:
            addiu s2, s2, -1
            beqz s2, CardCreate8 | move s4, v0
            CardCreate6:
            addiu s3, s3, 1
            slti t0, s3, 15
            bnez t0, CardCreate2
            CardCreate8:
            move a0, s6
            call CardStoreChain | move a1, s5
            li t0, 0x10
            bnez v0, CardOpen8
            move a0, s6
            call CardEntry | move a1, s5
            b CardOpen1 | move v1, s5
            CardOpen8:
            sw t0, 0x18(s0)
            li v0, -1
            CardOpen9:
            leave 8

            ; (channel, first entry): writes a file's entries; 0 or -1
            CardStoreChain:
            enter 2
            move s0, a0
            move s1, a1
            CardStoreChain1:
            move a0, s0
            call CardStore | move a1, s1
            bnez v0, CardStoreChain9
            move a0, s0
            call CardEntry | move a1, s1
            lhu s1, 8(v0)
            nop
            sltiu t0, s1, 15
            bnez t0, CardStoreChain1 | li v0, 0
            CardStoreChain9:
            leave 2

            ; Read and write: (file, buffer, bytes); whole sectors, at once or behind the caller's back
            CardReadFile:
            b CardTransfer | li a3, 0x52
            CardWriteFile:
            li a3, 0x57
            CardTransfer:
            enter 5
            andi v0, a2, 0x7F
            bnez v0, CardTransfer0
            blez a2, CardTransfer0
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            lw t0, 0x10(s0)
            lw t1, 0x20(s0)
            li v0, -1
            slt t1, t0, t1
            beqz t1, CardTransfer9
            lw t0, 0(s0)
            nop
            andi t0, t0, 0x8000
            beqz t0, CardTransferWait
            lw t0, cardBusy(zero)
            nop
            beqz t0, CardTransferNow
            li t0, 0x10
            sw t0, 0x18(s0)
            b CardTransfer9 | li v0, -1
            CardTransferWait:
            call CardWait | li a0, 0
            CardTransferNow:
            lw s4, 0x24(s0)
            lw t2, 0x10(s0)
            srl t2, t2, 13
            CardTransfer1:
            beqz t2, CardTransfer2
            lw a0, 4(s0)
            call CardEntry | move a1, s4
            lhu t0, 8(v0)
            addiu s4, s4, 1
            sltiu t1, t0, 15
            beqz t1, CardTransfer3
            move s4, t0
            CardTransfer3:
            b CardTransfer1 | addiu t2, t2, -1
            CardTransfer2:
            addiu s4, s4, 1
            sll s4, s4, 6
            lw t0, 0x10(s0)
            srl t0, t0, 7
            andi t0, t0, 63
            addu a1, s4, t0
            srl t0, s2, 7
            sw t0, cardLeft(zero)
            sw s0, cardFile(zero)
            lw a0, 4(s0)
            move a2, s1
            move t0, s3
            li t1, 3
            li t2, 1
            call CardQueue
            lw t0, 0(s0)
            nop
            andi t0, t0, 0x8000
            bnez t0, CardTransfer0
            call CardFinish
            li t0, 4
            bne v0, t0, CardTransfer4
            li t0, 0x57
            bne s3, t0, CardTransfer9 | move v0, s2
            la a0, 0xF4000001
            call DeliverEvent | li a1, 4
            b CardTransfer9 | move v0, s2
            CardTransfer4:
            li t0, 0x10
            sw t0, 0x18(s0)
            b CardTransfer9 | li v0, -1
            CardTransfer0:
            li v0, 0
            CardTransfer9:
            leave 5

            CardFirst:
            enter 2
            move s0, a1
            move s1, a2
            call CardCheck
            li v1, 0
            bnez v0, CardFirst9
            sw zero, findIndex(zero)
            li a0, findPattern
            move a1, s0
            call StrNCpy | li a2, 24
            li a0, findFile
            call CardNext | move a1, s1
            move v1, v0
            CardFirst9:
            move v0, v1
            leave 2

            CardNext:
            enter 4
            move s0, a0
            move s1, a1
            CardNext1:
            lw s2, findIndex(zero)
            nop
            sltiu t0, s2, 15
            beqz t0, CardNext9 | li v0, 0
            addiu t0, s2, 1
            sw t0, findIndex(zero)
            lw a0, 4(s0)
            call CardEntry | move a1, s2
            move s3, v0
            lw t0, 0(s3)
            li t1, 0x51
            bne t0, t1, CardNext1
            lbu t0, findPattern(zero)
            beqz t0, CardNext2
            call StrLen | addiu a0, s3, 10
            move a2, v0
            addiu a1, s3, 10
            li a0, findPattern
            call Match | li a3, 0
            beqz v0, CardNext1
            CardNext2:
            move a0, s1
            addiu a1, s3, 10
            call StrNCpy | li a2, 20
            li t0, 0x50
            sw t0, 0x14(s1)
            lw t0, 4(s3)
            sw zero, 0x1C(s1)
            sw t0, 0x18(s1)
            addiu t0, s2, 1
            sll t0, t0, 6
            sw t0, 0x20(s1)
            sw zero, 0x24(s1)
            move v0, s1
            CardNext9:
            leave 4

            CardErase:
            li a2, 0x51
            b CardMark | li a3, 0xA0
            CardUndelete:
            li a2, 0xA1
            li a3, 0x50
            CardMark:
            enter 5
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            call CardCheck
            bnez v0, CardMark8
            lw a0, 4(s0)
            move a1, s1
            call CardFind | move a2, s2
            li t0, 2
            beqz v0, CardMark7
            move s1, v1
            move s4, v1
            CardMark1:
            lw a0, 4(s0)
            call CardEntry | move a1, s4
            lw t0, 0(v0)
            lhu s4, 8(v0)
            andi t0, t0, 15
            or t0, t0, s3
            sw t0, 0(v0)
            sltiu t0, s4, 15
            bnez t0, CardMark1
            lw a0, 4(s0)
            call CardStoreChain | move a1, s1
            li t0, 0x10
            bnez v0, CardMark7
            b CardMark9 | li v0, 1
            CardMark7:
            sw t0, 0x18(s0)
            CardMark8:
            li v0, 0
            CardMark9:
            leave 5

            CardRename:
            enter 3
            move s0, a0
            move s1, a1
            move s2, a3
            call CardCheck
            bnez v0, CardRename8
            lw a0, 4(s0)
            move a1, s2
            call CardFind | li a2, 0x51
            li t0, 0x11
            bnez v0, CardRename7
            lw a0, 4(s0)
            move a1, s1
            call CardFind | li a2, 0x51
            li t0, 2
            beqz v0, CardRename7
            move s1, v1
            addiu a0, v0, 10
            move a1, s2
            call StrNCpy | li a2, 20
            lw a0, 4(s0)
            call CardStore | move a1, s1
            li t0, 0x10
            bnez v0, CardRename7
            b CardRename9 | li v0, 1
            CardRename7:
            sw t0, 0x18(s0)
            CardRename8:
            li v0, 0
            CardRename9:
            leave 3

            CardFormat:
            enter 3
            move s0, a0
            call CardWait | li a0, 0
            lw s1, 4(s0)
            call FrameClear | li a0, 0
            li t1, 0x434D
            sw t1, 0(t0)
            li t1, 0x0E
            sb t1, 127(t0)
            move a0, s1
            call CardFrame | li a1, 63
            bnez v0, CardFormat8
            move a0, s1
            call CardFrame | li a1, 0
            bnez v0, CardFormat8
            li s2, 0
            CardFormat1:
            move a0, s1
            call CardEntry | move a1, s2
            li t0, 8
            move t1, v0
            CardFormat2:
            sw zero, 0(t1)
            addiu t0, t0, -1
            bnez t0, CardFormat2 | addiu t1, t1, 4
            li t0, 0xA0
            sw t0, 0(v0)
            li t0, -1
            sh t0, 8(v0)
            move a0, s1
            call CardStore | move a1, s2
            bnez v0, CardFormat8
            addiu s2, s2, 1
            slti t0, s2, 15
            bnez t0, CardFormat1
            call FrameClear
            li t1, -1
            sw t1, 0(t0)
            sh t1, 8(t0)
            li s2, 16
            CardFormat3:
            move a0, s1
            call CardFrame | move a1, s2
            bnez v0, CardFormat8
            addiu s2, s2, 1
            slti t0, s2, 36
            bnez t0, CardFormat3
            andi t0, s1, 0x10
            srl t0, t0, 2
            li v0, 1
            b CardFormat9 | sw v0, cardKnown(t0)
            CardFormat8:
            li t0, 0x10
            sw t0, 0x18(s0)
            li v0, 0
            CardFormat9:
            leave 3

            FrameClear:
            la t0, FRAME
            li t1, 32
            move t2, t0
            FrameClear1:
            sw zero, 0(t2)
            addiu t1, t1, -1
            bnez t1, FrameClear1 | addiu t2, t2, 4
            jr ra

            ; (pattern, name, length, 1 = as on discs): whether the name fits. A disc pattern ends at
            ; a backslash, its case does not count and the version may be left out.
            Match:
            lbu t0, 0(a0)
            li t2, 0x5C
            beqz t0, Match7
            beqz a3, Match1
            beq t0, t2, Match7
            Match1:
            li t2, '*'
            beq t0, t2, Match5
            blez a2, Match8
            lbu t1, 0(a1)
            li t2, '?'
            beq t0, t2, Match4
            beq t0, t1, Match4
            beqz a3, Match8
            xor t2, t0, t1
            li t3, 0x20
            bne t2, t3, Match8
            or t0, t0, t3
            addiu t0, t0, -0x61
            sltiu t0, t0, 26
            beqz t0, Match8
            Match4:
            addiu a0, a0, 1
            addiu a1, a1, 1
            b Match | addiu a2, a2, -1
            Match5:
            lbu t0, 1(a0)
            addiu a0, a0, 1
            beqz t0, Match9
            Match6:
            blez a2, Match8
            lbu t1, 0(a1)
            nop
            beq t0, t1, Match4
            addiu a1, a1, 1
            b Match6 | addiu a2, a2, -1
            Match7:
            blez a2, Match9
            beqz a3, Match8
            lbu t1, 0(a1)
            li t2, 0x3B
            beq t1, t2, Match9
            Match8:
            jr ra | li v0, 0
            Match9:
            jr ra | li v0, 1

            ;---------------------------------------------------------------- Files of the disc
            ; a0 = path: v0 = 1 and foundSector, foundSize; or 0
            CdFind:
            enter 2
            move s0, a0
            lbu t0, 0(s0)
            li t1, 0x5C
            beq t0, t1, CdFind1
            lw t0, currentSector(zero)
            lw t1, currentSize(zero)
            sw t0, foundSector(zero)
            sw t1, foundSize(zero)
            bnez t0, CdFind2
            addiu s0, s0, -1
            CdFind1:
            addiu s0, s0, 1
            li a0, 1
            li a1, 16
            la a2, SECTOR
            call CdReadSectors
            beqz v0, CdFind9
            la a0, SECTOR+0x9C
            call CdRecord
            CdFind2:
            lbu t0, 0(s0)
            li v0, 1
            beqz t0, CdFind9
            lw t0, foundSize(zero)
            lw t1, foundSector(zero)
            addiu t0, t0, 0x7FF
            srl t0, t0, 11
            sw t1, scanSector(zero)
            sw t0, scanLeft(zero)
            sw zero, scanAt(zero)
            CdFind3:
            call CdScan
            beqz v0, CdFind9
            move s1, v0
            move a0, s0
            lbu a2, 32(s1)
            addiu a1, s1, 33
            call Match | li a3, 1
            beqz v0, CdFind3
            call CdRecord | move a0, s1
            li t1, 0x5C
            CdFind4:
            lbu t0, 0(s0)
            li v0, 1
            beqz t0, CdFind9
            bne t0, t1, CdFind4 | addiu s0, s0, 1
            b CdFind2
            CdFind9:
            leave 2

            CdRecord:
            lwr t0, 2(a0)
            lwl t0, 5(a0)
            lwr t1, 10(a0)
            lwl t1, 13(a0)
            nop
            sw t0, foundSector(zero)
            jr ra | sw t1, foundSize(zero)

            ; The next entry of the directory being read, or 0
            CdScan:
            enter 0
            lw v0, scanAt(zero)
            la t1, SECTOR+0x800
            beqz v0, CdScan1
            sltu t0, v0, t1
            beqz t0, CdScan1
            lbu t0, 0(v0)
            nop
            bnez t0, CdScan2
            CdScan1:
            lw t0, scanLeft(zero)
            li v0, 0
            blez t0, CdScan9
            addiu t0, t0, -1
            sw t0, scanLeft(zero)
            lw a1, scanSector(zero)
            li a0, 1
            addiu t0, a1, 1
            sw t0, scanSector(zero)
            la a2, SECTOR
            call CdReadSectors
            beqz v0, CdScan9
            la v0, SECTOR
            lbu t0, 0(v0)
            nop
            beqz t0, CdScan1
            CdScan2:
            addu t0, t0, v0
            sw t0, scanAt(zero)
            CdScan9:
            leave 0

            CdOpen:
            enter 1
            move s0, a0
            call CdFind | move a0, a1
            beqz v0, CdOpen8
            lw t0, foundSize(zero)
            lw t1, foundSector(zero)
            sw t0, 0x20(s0)
            sw t1, 0x24(s0)
            b CdOpen9 | li v0, 0
            CdOpen8:
            li t0, 2
            sw t0, 0x18(s0)
            li v0, -1
            CdOpen9:
            leave 1

            CdRead:
            enter 2
            move s0, a0
            lw t0, 0x10(s0)
            lw t1, 0x20(s0)
            or t2, t0, a2
            andi t2, t2, 0x7FF
            bnez t2, CdRead8
            subu t1, t1, t0
            blez t1, CdRead8
            sltu t2, a2, t1
            beqz t2, CdRead1 | move s1, t1
            move s1, a2
            CdRead1:
            lw t1, 0x24(s0)
            srl t0, t0, 11
            move a2, a1
            addu a1, t0, t1
            addiu a0, s1, 0x7FF
            call CdReadSectors | srl a0, a0, 11
            li t0, 0x10
            beqz v0, CdRead7
            lw t0, 0x10(s0)
            addu t0, t0, s1
            sw t0, 0x10(s0)
            b CdRead9 | move v0, s1
            CdRead8:
            li t0, 0x16
            CdRead7:
            sw t0, 0x18(s0)
            li v0, -1
            CdRead9:
            leave 2

            CdFirst:
            enter 4
            move s0, a0
            move s1, a1
            move s2, a2
            ; The pattern is what follows the last backslash
            move s3, s1
            move t0, s1
            li t2, 0x5C
            CdFirst1:
            lbu t1, 0(t0)
            addiu t0, t0, 1
            beqz t1, CdFirst2
            bne t1, t2, CdFirst1
            b CdFirst1 | move s3, t0
            CdFirst2:
            li a0, findPattern
            move a1, s3
            call StrNCpy | li a2, 24
            la a0, PATH
            subu s3, s3, s1
            move a1, s1
            call StrNCpy | move a2, s3
            la a0, PATH
            addu t0, a0, s3
            call CdFind | sb zero, 0(t0)
            beqz v0, CdFirst8
            lw t0, foundSize(zero)
            lw t1, foundSector(zero)
            addiu t0, t0, 0x7FF
            srl t0, t0, 11
            sw t0, findLeft(zero)
            sw t1, findSector(zero)
            sw zero, findIndex(zero)
            move a0, s0
            call CdNext | move a1, s2
            b CdFirst9
            CdFirst8:
            li t0, 2
            sw t0, 0x18(s0)
            li v0, 0
            CdFirst9:
            leave 4

            ; Other reads may have used the sector buffer since: the directory is read again. Its own
            ; entry comes first, without a name; the one of the directory above is left out.
            CdNext:
            enter 3
            move s1, a1
            lw t0, findLeft(zero)
            lw t1, findSector(zero)
            lw s2, findIndex(zero)
            sw t0, scanLeft(zero)
            sw t1, scanSector(zero)
            sw zero, scanAt(zero)
            CdNext1:
            call CdScan
            beqz v0, CdNext9
            move s0, v0
            addiu s2, s2, -1
            bgez s2, CdNext1
            lw t0, findIndex(zero)
            addiu t0, t0, 1
            sw t0, findIndex(zero)
            lbu a2, 32(s0)
            lbu t0, 33(s0)
            li t1, 1
            beq t0, t1, CdNext2
            li a0, findPattern
            lbu t0, 0(a0)
            addiu a1, s0, 33
            beqz t0, CdNext3
            call Match | li a3, 1
            bnez v0, CdNext3
            CdNext2:
            b CdNext1 | li s2, 0
            CdNext3:
            call CdRecord | move a0, s0
            lbu a2, 32(s0)
            addiu a1, s0, 33
            slti t0, a2, 20
            bnez t0, CdNext4
            li a2, 20
            CdNext4:
            addu t0, s1, a2
            sltiu t1, a2, 20
            beqz t1, CdNext5
            sb zero, 0(t0)
            CdNext5:
            call MemCpy | move a0, s1
            lw t0, foundSize(zero)
            lw t1, foundSector(zero)
            sw zero, 0x14(s1)
            sw t0, 0x18(s1)
            sw zero, 0x1C(s1)
            sw t1, 0x20(s1)
            sw zero, 0x24(s1)
            move v0, s1
            CdNext9:
            leave 3

            CdChangeDir:
            enter 1
            move s0, a0
            call CdFind | move a0, a1
            beqz v0, CdChangeDir8
            lw t0, foundSize(zero)
            lw t1, foundSector(zero)
            sw t0, currentSize(zero)
            sw t1, currentSector(zero)
            b CdChangeDir9
            CdChangeDir8:
            li t0, 2
            sw t0, 0x18(s0)
            CdChangeDir9:
            leave 1

            CdGetSector:
            enter 0
            call CdFind
            beqz v0, CdGetSector9
            lw v0, foundSector(zero)
            CdGetSector9:
            leave 0

            ; (path, buffer): the first 2 KB of a file; v0 = its size or 0
            ReadWhole:
            enter 1
            move s0, a1
            call FindDevice
            beqz v0, ReadWhole9
            call CdFind
            beqz v0, ReadWhole9
            lw a1, foundSector(zero)
            move a2, s0
            call CdReadSectors | li a0, 1
            beqz v0, ReadWhole9
            lw v0, foundSize(zero)
            nop
            sltiu t0, v0, 0x7FF
            bnez t0, ReadWhole9
            li v0, 0x7FF
            ReadWhole9:
            leave 1

            ;---------------------------------------------------------------- Programs
            ; (path, header): the header of a program, then with Load the program
            LoadTest:
            b LoadAny | li a2, 0
            Load:
            li a2, 1
            LoadAny:
            enter 4
            move s0, a1
            move s2, a2
            call Open | li a1, 1
            bltz v0, LoadFail
            move s1, v0
            move a0, s1
            la a1, SECTOR
            call Read | li a2, 0x800
            li t0, 0x800
            bne v0, t0, LoadClose
            la a1, SECTOR+0x10
            move a0, s0
            call MemCpy | li a2, 0x3C
            beqz s2, LoadDone
            lw a1, 8(s0)
            lw a2, 12(s0)
            move a0, s1
            addiu a2, a2, 0x7FF
            srl a2, a2, 11
            call Read | sll a2, a2, 11
            blez v0, LoadClose
            call FlushCache
            LoadDone:
            call Close | move a0, s1
            b Load9 | li v0, 1
            LoadClose:
            call Close | move a0, s1
            LoadFail:
            li v0, 0
            Load9:
            leave 4

            ; (header, two arguments): runs a loaded program and comes back when it returns
            Exec:
            sw sp, 0x28(a0)
            sw fp, 0x2C(a0)
            sw gp, 0x30(a0)
            sw ra, 0x34(a0)
            sw s0, 0x38(a0)
            move s0, a0
            lw t0, 0x18(s0)
            lw t1, 0x1C(s0)
            Exec1:
            blez t1, Exec2
            sw zero, 0(t0)
            addiu t0, t0, 4
            b Exec1 | addiu t1, t1, -4
            Exec2:
            lw t0, 0x20(s0)
            lw t1, 0x24(s0)
            beqz t0, Exec3
            addu sp, t0, t1
            move fp, sp
            Exec3:
            lw t0, 0(s0)
            lw gp, 4(s0)
            move a0, a1
            jalr t0 | move a1, a2
            lw ra, 0x34(s0)
            lw gp, 0x30(s0)
            lw fp, 0x2C(s0)
            lw sp, 0x28(s0)
            lw s0, 0x38(s0)
            jr ra | li v0, 1

            ; (path, stack, stack size)
            LoadExec:
            enter 3
            move s0, a0
            move s1, a1
            move s2, a2
            la a0, PATH
            move a1, s0
            call StrNCpy | li a2, 0x7F
            la a0, PATH
            la a1, PROGRAM
            call Load
            beqz v0, LoadExec9
            la a0, PROGRAM
            sw s1, 0x20(a0)
            sw s2, 0x24(a0)
            li a1, 1
            call Exec | li a2, 0
            LoadExec9:
            leave 3
            """;
    }
}
