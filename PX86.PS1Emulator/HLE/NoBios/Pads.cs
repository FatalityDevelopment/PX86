namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement BIOS's vertical blank handler on the serial port: both controllers, then one
    // memory card sector, whose bytes follow by interrupt. Libraries patch it by distance from
    // ChangeClearPad, so what they replace stands where they look for it.
    internal static class Pads
    {
        internal const string Resident = """
            .org 0x43D0
            ChangeClearPad:
            lw v0, padClear(zero)
            jr ra | sw a0, padClear(zero)

            ; a0 = 0, or 0x2000 for the second port. Leaves v1 = 0x1F800000.
            SioSelect:
            lui v1, 0x1F80
            ori t0, a0, 2
            sh t0, 0x104A(v1)
            li t0, 0x0D
            sh t0, 0x1048(v1)
            li t0, 0x88
            sh t0, 0x104E(v1)
            lbu zero, 0x1040(v1)
            li t0, 60
            SioSelect1:
            bnez t0, SioSelect1 | addiu t0, t0, -1
            ori t0, a0, 0x1003
            sh t0, 0x104A(v1)
            li t0, -0x81
            jr ra | sw t0, 0x1070(v1)

            ; Sends a0; the answer in v0. Leaves v1 = 0x1F800000.
            SioByte:
            lui v1, 0x1F80
            sb a0, 0x1040(v1)
            SioWait:
            li t1, 0x800
            SioWait1:
            lhu t0, 0x1044(v1)
            addiu t1, t1, -1
            andi t0, t0, 2
            bnez t0, SioWait2
            bnez t1, SioWait1
            SioWait2:
            lbu v0, 0x1040(v1)
            jr ra

            ; Whether the device asks for the next byte (and takes the request).
            SioMore:
            lui v1, 0x1F80
            li t1, 0x200
            SioMore1:
            lw t0, 0x1070(v1)
            addiu t1, t1, -1
            andi t0, t0, 0x80
            bnez t0, SioAck
            bnez t1, SioMore1
            jr ra | li v0, 0

            ; a0 = port: status (0 or 0xFF), id, data
            PadRead:
            enter 5
            sll v0, a0, 2
            lw s1, padBuffer(v0)
            lw s2, padLength(v0)
            sll s0, a0, 13
            beqz s1, PadRead9
            li t0, 0xFF
            sb t0, 0(s1)
            call SioSelect | move a0, s0
            call SioByte | li a0, 1
            call SioMore
            beqz v0, PadFail
            call SioByte | li a0, 0x42
            sb v0, 1(s1)
            andi s3, v0, 15
            bnez s3, PadRead1
            li s3, 16
            PadRead1:
            sll s3, s3, 1
            call SioMore
            beqz v0, PadFail
            call SioByte | li a0, 0
            li s4, 2
            PadRead2:
            call SioMore
            beqz v0, PadFail
            call SioByte | li a0, 0
            sltu t0, s4, s2
            beqz t0, PadRead3
            addu t0, s1, s4
            sb v0, 0(t0)
            PadRead3:
            addiu s3, s3, -1
            bnez s3, PadRead2 | addiu s4, s4, 1
            b PadRelease | sb zero, 0(s1)

            ; No controller. Libraries blank the first 11 words.
            .org 0x4964
            PadFail:
            lui v1, 0x1F80
            ori t0, s0, 2
            sh t0, 0x104A(v1)
            nop
            nop
            nop
            nop
            nop
            nop
            nop
            nop
            PadRelease:
            lui v1, 0x1F80
            sh zero, 0x104A(v1)
            PadRead9:
            leave 5

            .org 0x49BC
            PadVBlank:
            enter 0
            call PadsAndCard
            b PadVBlank1
            ; Taking the interrupt. Libraries blank these 9 words to do it themselves.
            .org 0x49FC
            PadVBlank1:
            lw v0, padClear(zero)
            nop
            beqz v0, PadVBlank2
            li v0, -2
            lui v1, 0x1F80
            sw v0, 0x1070(v1)
            nop
            nop
            PadVBlank2:
            leave 0

            PadCheck:
            enter 1
            lui v1, 0x1F80
            lw v0, 0x1070(v1)
            lw v1, 0x1074(v1)
            and s0, v0, v1
            andi v0, s0, 0x80
            beqz v0, PadCheck1
            lw v0, cardActive(zero)
            beqz v0, PadCheck1
            call CardByte
            PadCheck1:
            andi v0, s0, 1
            leave 1

            PadsAndCard:
            enter 0
            lw v0, cardActive(zero)
            beqz v0, PadsAndCard1
            lw v0, cardWait(zero)
            addiu v0, v0, 1
            sw v0, cardWait(zero)
            slti v0, v0, 2
            bnez v0, PadsAndCard9
            call CardDone | li a0, 0x100
            b PadsAndCard9
            PadsAndCard1:
            lw v0, padOn(zero)
            beqz v0, PadsAndCard2
            call PadRead | li a0, 0
            call PadRead | li a0, 1
            lw v0, padWord(zero)
            beqz v0, PadsAndCard2
            call PadCombined
            PadsAndCard2:
            lw v0, cardBusy(zero)
            beqz v0, PadsAndCard9
            lw a0, cardChannel(zero)
            sw zero, cardWait(zero)
            andi a0, a0, 0x10
            call SioSelect | sll a0, a0, 9
            lw t0, 0x1074(v1)
            li t1, 1
            sw t1, cardActive(zero)
            sw t1, cardPosition(zero)
            ori t0, t0, 0x80
            sw t0, 0x1074(v1)
            li t0, 0x81
            sb t0, 0x1040(v1)
            PadsAndCard9:
            leave 0

            ; The buttons of both controllers in one word, as PAD_init's callers want them
            PadCombined:
            li t0, padInternal
            li v0, 0
            li t3, 2
            PadCombined1:
            lbu t1, 0(t0)
            li t2, 0xFFFF
            bnez t1, PadCombined2
            lbu t1, 2(t0)
            lbu t2, 3(t0)
            sll t1, t1, 8
            or t2, t2, t1
            PadCombined2:
            srl v0, v0, 16
            sll t2, t2, 16
            or v0, v0, t2
            addiu t3, t3, -1
            bnez t3, PadCombined1 | addiu t0, t0, 0x24
            lw t0, padWord(zero)
            beqz t0, PadCombined3
            sw v0, 0(t0)
            PadCombined3:
            jr ra

            ;---------------------------------------------------------------- Controller functions
            ; Two small functions libraries call at these distances: reading off and on.
            .org 0x4C54
            PadsOff:
            jr ra | sw zero, padOn(zero)
            .org 0x4C64
            PadsOn:
            li v0, 1
            jr ra | sw v0, padOn(zero)

            InitPad:
            sw a0, padBuffer(zero)
            sw a1, padLength(zero)
            sw a2, padBuffer+4(zero)
            sw a3, padLength+4(zero)
            sw zero, padWord(zero)
            InitPad1:
            blez a1, InitPad2
            addiu a1, a1, -1
            addu t0, a0, a1
            b InitPad1 | sb zero, 0(t0)
            InitPad2:
            blez a3, InitPad3
            addiu a3, a3, -1
            addu t0, a2, a3
            b InitPad2 | sb zero, 0(t0)
            InitPad3:
            jr ra | li v0, 1

            StartPad:
            li v0, 1
            j StartDriver | sw v0, padOn(zero)

            StopPad:
            sw zero, padOn(zero)
            StopDriver:
            enter 1
            mfc0 s0, status
            mtc0 zero, status
            li a0, 2
            call SysDeqIntRP | li a1, PadElement
            li t0, 1
            sw t0, counterAck+12(zero)
            mtc0 s0, status
            leave 1

            .org 0x4D88
            ; Takes the device's request. The five words after the third are replaced by libraries
            ; with a slower version (t0, t7-t9, ra lost).
            SioAck:
            move t1, ra
            lui v1, 0x1F80
            ori v1, v1, 0x1040
            li v0, 0
            lhu t7, 0xA(v1)
            nop
            or t8, t7, v0
            ori t9, t8, 0x12
            sh t9, 0xA(v1)
            li t0, -0x81
            sw t0, 0x30(v1)
            lui v1, 0x1F80
            jr t1 | li v0, 1

            StartDriver:
            enter 1
            mfc0 s0, status
            mtc0 zero, status
            li a0, 2
            call SysDeqIntRP | li a1, PadElement
            li a1, PadElement
            la t0, PadCheck
            la t1, PadVBlank
            sw t0, 8(a1)
            sw t1, 4(a1)
            call SysEnqIntRP | li a0, 2
            li t0, 1
            sw t0, padClear(zero)
            sw zero, counterAck+12(zero)
            lui v1, 0x1F80
            lw t0, 0x1074(v1)
            ori t0, t0, 1
            sw t0, 0x1074(v1)
            mtc0 s0, status
            li v0, 1
            leave 1

            PadInit:
            la t0, 0x20000001
            beq a0, t0, PadInit1
            la t0, 0x10000001
            beq a0, t0, PadInit1
            jr ra | li v0, 0
            PadInit1:
            enter 1
            move s0, a1
            li a0, padInternal
            li a1, 0x22
            li a2, padInternal+0x24
            call InitPad | li a3, 0x22
            sw s0, padWord(zero)
            li t0, 0xFF
            sb t0, padInternal(zero)
            sb t0, padInternal+0x24(zero)
            call StartPad
            li v0, 2
            leave 1

            ;---------------------------------------------------------------- Memory card sectors
            InitCard:
            sw a0, padOn(zero)
            jr ra | li v0, 0

            StartCard:
            j StartDriver

            StopCard:
            enter 0
            call StopDriver
            li v0, 1
            leave 0

            ; (channel, sector, buffer), t0 = command, t1 = kind, t2 = 1 when software waits too
            CardQueue:
            lw v0, cardBusy(zero)
            bnez v0, CardQueue9
            sw a0, cardChannel(zero)
            sw a1, cardSector(zero)
            sw a2, cardBuffer(zero)
            sw t0, cardCommand(zero)
            sw t1, cardKind(zero)
            sw t2, cardSoft(zero)
            sw zero, cardQuiet(zero)
            li v0, 1
            jr ra | sw v0, cardBusy(zero)
            CardQueue9:
            jr ra | li v0, 0

            CardInfo:
            li a1, 0
            li a2, cardTemp
            li t0, 0x52
            li t1, 1
            j CardQueue | li t2, 1

            CardLoad:
            li t0, 1
            sw t0, cardNewOk(zero)
            li a1, 0
            li a2, cardTemp
            li t0, 0x52
            li t1, 2
            j CardQueue | li t2, 1

            CardRead:
            b CardAccess | li t0, 0x52
            CardWrite:
            li t0, 0x57
            CardAccess:
            sltiu v0, a1, 0x400
            beqz v0, CardAccess9
            li t1, 0
            j CardQueue | li t2, 0
            CardAccess9:
            jr ra

            NewCard:
            li v0, 1
            sw v0, cardNewOk(zero)
            CardChannel:
            lw v0, cardChannel(zero)
            jr ra

            CardStatus:
            lw v0, cardBusy(zero)
            beqz v0, CardStatus2
            lw t0, cardKind(zero)
            li v1, 1
            beq t0, v1, CardStatus1 | li v0, 8
            lw t0, cardCommand(zero)
            li v1, 0x52
            beq t0, v1, CardStatus1 | li v0, 2
            li v0, 4
            CardStatus1:
            jr ra
            CardStatus2:
            andi a0, a0, 1
            sll a0, a0, 2
            lw v0, cardState(a0)
            jr ra

            CardWait:
            lw v0, cardBusy(zero)
            bnez v0, CardWait
            b CardStatus2

            ; One byte went out and was acknowledged: takes the answer, sends the next.
            CardByte:
            enter 4
            call SioAck
            lbu s0, 0x1040(v1)
            lw s1, cardPosition(zero)
            sw zero, cardWait(zero)
            li t0, 2
            bne s1, t0, CardByte2
            andi t0, s0, 8
            beqz t0, CardByte1
            lw t0, cardNewOk(zero)
            bnez t0, CardByte1
            call CardDone | li a0, 0x2000
            b CardByte9
            CardByte1:
            lw t0, cardKind(zero)
            li t1, 1
            bne t0, t1, CardByte2
            call CardDone | li a0, 4
            b CardByte9
            CardByte2:
            lw s2, cardBuffer(zero)
            li s3, 0
            li t0, 1
            bne s1, t0, CardByte2a
            lw s3, cardCommand(zero)
            b CardSend
            CardByte2a:
            li t0, 4
            bne s1, t0, CardByte3
            lw s3, cardSector(zero)
            srl s3, s3, 8
            b CardSend | sw s3, cardSum(zero)
            CardByte3:
            li t0, 5
            bne s1, t0, CardByte4
            lw s3, cardSector(zero)
            lw t0, cardSum(zero)
            andi s3, s3, 0xFF
            xor t0, t0, s3
            b CardSend | sw t0, cardSum(zero)
            CardByte4:
            slti t0, s1, 6
            bnez t0, CardSend
            lw t0, cardCommand(zero)
            li t1, 0x57
            beq t0, t1, CardByte6
            ; Read: the data comes with bytes 10-137, its checksum with 138, the verdict with 139
            addiu t0, s1, -11
            sltiu t1, t0, 128
            beqz t1, CardByte5
            addu t0, t0, s2
            sb s0, 0(t0)
            lw t0, cardSum(zero)
            xor t0, t0, s0
            b CardSend | sw t0, cardSum(zero)
            CardByte5:
            li t0, 139
            bne s1, t0, CardSend
            lw t0, cardSum(zero)
            beq t0, s0, CardLast
            call CardDone | li a0, 0x8000
            b CardByte9
            ; Write: the data goes with bytes 6-133, its checksum with 134, the verdict comes with 137
            CardByte6:
            addiu t0, s1, -6
            sltiu t1, t0, 128
            beqz t1, CardByte7
            beqz s2, CardSend
            addu t0, t0, s2
            lbu s3, 0(t0)
            lw t0, cardSum(zero)
            xor t0, t0, s3
            b CardSend | sw t0, cardSum(zero)
            CardByte7:
            li t0, 134
            bne s1, t0, CardByte8
            lw s3, cardSum(zero)
            b CardSend
            CardByte8:
            li t0, 137
            beq s1, t0, CardLast
            CardSend:
            lui v1, 0x1F80
            sb s3, 0x1040(v1)
            addiu s1, s1, 1
            b CardByte9 | sw s1, cardPosition(zero)
            CardLast:
            call SioByte | li a0, 0
            li t0, 0x47
            li a0, 4
            beq v0, t0, CardLast1
            li a0, 0x8000
            CardLast1:
            call CardDone
            CardByte9:
            leave 4

            .org 0x5D58
            nop                                 ; a word some libraries clear

            ; a0 = how the access ended: 4 done, 0x100 no card, 0x2000 new card, 0x8000 failed
            CardDone:
            enter 3
            move s0, a0
            sw zero, cardActive(zero)
            lui v1, 0x1F80
            sh zero, 0x104A(v1)
            lw t0, 0x1074(v1)
            li t1, -0x81
            and t0, t0, t1
            sw t0, 0x1074(v1)
            sw t1, 0x1070(v1)
            li t0, 4
            bne s0, t0, CardDone8
            lw t1, cardKind(zero)
            li t0, 2
            beq t1, t0, CardDone1
            li t0, 3
            beq t1, t0, CardDone4
            b CardDone8

            ; Directory: 15 sectors of the first block, kept in memory
            CardDone1:
            lw s1, cardSector(zero)
            lw s2, cardChannel(zero)
            andi s2, s2, 0x10
            bnez s1, CardDone2
            srl t0, s2, 2
            sw zero, cardKnown(t0)
            lhu t0, cardTemp(zero)
            li t1, 0x434D
            beq t0, t1, CardDone3
            b CardDone8 | li s0, 0x2000
            CardDone2:
            sll t0, s2, 5
            sll t1, s1, 5
            addu t0, t0, t1
            la t1, DIRECTORY-0x20
            addu t0, t0, t1
            li t1, cardTemp
            li t2, 8
            CardCopy:
            lw t3, 0(t1)
            addiu t1, t1, 4
            sw t3, 0(t0)
            addiu t2, t2, -1
            bnez t2, CardCopy | addiu t0, t0, 4
            CardDone3:
            addiu s1, s1, 1
            sw s1, cardSector(zero)
            slti t0, s1, 16
            bnez t0, CardDoneSector
            li t0, 1
            srl t1, s2, 2
            sw t0, cardKnown(t1)
            b CardDone8

            ; File: the next sector, in the next block of the chain when this one ends
            CardDone4:
            lw t0, cardFile(zero)
            lw t2, cardBuffer(zero)
            lw t1, 0x10(t0)
            addiu t2, t2, 128
            addiu t1, t1, 128
            sw t1, 0x10(t0)
            sw t2, cardBuffer(zero)
            lw s1, cardSector(zero)
            addiu s1, s1, 1
            andi t0, s1, 63
            bnez t0, CardDone5
            lw t0, cardChannel(zero)
            la t1, DIRECTORY-0x40
            andi t0, t0, 0x10
            sll t0, t0, 5
            addu t1, t1, t0
            srl t0, s1, 1
            addu t1, t1, t0
            lhu t0, 8(t1)
            li t1, 0xFFFF
            beq t0, t1, CardDone5
            addiu s1, t0, 1
            sll s1, s1, 6
            CardDone5:
            sw s1, cardSector(zero)
            lw t0, cardLeft(zero)
            addiu t0, t0, -1
            sw t0, cardLeft(zero)
            bnez t0, CardDoneSector

            CardDone8:
            lw t0, cardChannel(zero)
            li t1, 1
            andi t0, t0, 0x10
            srl t0, t0, 2
            li t2, 0x100
            bne s0, t2, CardState1
            li t1, 0x11
            sw zero, cardKnown(t0)
            CardState1:
            li t2, 0x8000
            bne s0, t2, CardState2
            li t1, 0x21
            CardState2:
            sw t1, cardState(t0)
            sw s0, cardResult(zero)
            sw zero, cardNewOk(zero)
            sw zero, cardBusy(zero)
            lw s1, cardSoft(zero)
            lw t0, cardQuiet(zero)
            beqz t0, CardState3
            li s1, 0                            ; the file call that waits answers itself
            CardState3:
            lw t0, cardKind(zero)
            li t1, 2
            bne t0, t1, CardState4 | move a1, s0
            li t1, 0x2000
            bne s0, t1, CardState4
            li a1, 4                            ; the sector was read, only the card has no directory
            CardState4:
            la a0, 0xF0000011
            call DeliverEvent
            beqz s1, CardDone9
            la a0, 0xF4000001
            call DeliverEvent | move a1, s0
            CardDone9:
            leave 3

            ; Every sector has its hardware event, also inside a longer access
            CardDoneSector:
            la a0, 0xF0000011
            call DeliverEvent | li a1, 4
            leave 3
            """;
    }
}
