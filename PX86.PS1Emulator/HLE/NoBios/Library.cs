namespace PX86.PS1Emulator.HLE.NoBios
{
    // The C functions of the replacement BIOS, with the console's own results for odd arguments
    // (null pointers, counts of zero) that programs may have come to rely on.
    internal static class Library
    {
        internal const string Rom = """
            StrLen:
            li v0, 0
            beqz a0, StrLen9
            StrLen1:
            lbu t0, 0(a0)
            addiu a0, a0, 1
            bnez t0, StrLen1 | addiu v0, v0, 1
            addiu v0, v0, -1
            StrLen9:
            jr ra

            StrCpy:
            li a2, 0x7FFFFFFF
            beqz a0, StrNone
            beqz a1, StrNone
            move v0, a0
            StrCpy1:
            lbu t0, 0(a1)
            addiu a1, a1, 1
            sb t0, 0(a0)
            bnez t0, StrCpy1 | addiu a0, a0, 1
            jr ra
            StrNone:
            jr ra | li v0, 0

            StrNCpy:
            beqz a0, StrNone
            beqz a1, StrNone
            move v0, a0
            StrNCpy1:
            blez a2, StrNCpy9
            lbu t0, 0(a1)
            addiu a2, a2, -1
            sb t0, 0(a0)
            addiu a0, a0, 1
            beqz t0, StrNCpy1
            b StrNCpy1 | addiu a1, a1, 1
            StrNCpy9:
            jr ra

            StrCat:
            li a2, 0x7FFFFFFF
            StrNCat:
            beqz a0, StrNone
            beqz a1, StrNone
            move v0, a0
            StrNCat1:
            lbu t0, 0(a0)
            nop
            bnez t0, StrNCat1 | addiu a0, a0, 1
            addiu a0, a0, -1
            StrNCat2:
            blez a2, StrNCat3
            lbu t0, 0(a1)
            addiu a1, a1, 1
            beqz t0, StrNCat3
            sb t0, 0(a0)
            addiu a0, a0, 1
            b StrNCat2 | addiu a2, a2, -1
            StrNCat3:
            jr ra | sb zero, 0(a0)

            StrCmp:
            li a2, 0x7FFFFFFF
            StrNCmp:
            beqz a0, StrNCmp6
            beqz a1, StrNCmp7
            StrNCmp1:
            blez a2, StrNone
            lb t0, 0(a0)
            lb t1, 0(a1)
            addiu a0, a0, 1
            bne t0, t1, StrNCmp5
            addiu a1, a1, 1
            bnez t0, StrNCmp1 | addiu a2, a2, -1
            b StrNone
            StrNCmp5:
            jr ra | subu v0, t0, t1
            StrNCmp6:
            beqz a1, StrNone
            jr ra | li v0, -1
            StrNCmp7:
            jr ra | li v0, 1

            StrChr:
            li v0, 0
            beqz a0, StrChr9
            andi a1, a1, 0xFF
            StrChr1:
            lbu t0, 0(a0)
            nop
            beq t0, a1, StrChr8
            bnez t0, StrChr1 | addiu a0, a0, 1
            StrChr9:
            jr ra
            StrChr8:
            jr ra | move v0, a0

            StrRChr:
            li v0, 0
            beqz a0, StrChr9
            andi a1, a1, 0xFF
            StrRChr1:
            lbu t0, 0(a0)
            nop
            bne t0, a1, StrRChr2
            move v0, a0
            StrRChr2:
            bnez t0, StrRChr1 | addiu a0, a0, 1
            jr ra

            ; Whether t0 is in the text at a1 (t2); t1, t3 lost
            InSet:
            move t1, a1
            InSet1:
            lbu t3, 0(t1)
            li t2, 0
            beqz t3, InSet9
            bne t3, t0, InSet1 | addiu t1, t1, 1
            li t2, 1
            InSet9:
            jr t9

            ; Without a match the console returns the text itself.
            StrPBrk:
            move v0, a0
            beqz a0, StrChr9
            StrPBrk1:
            lbu t0, 0(a0)
            nop
            beqz t0, StrChr9
            la t9, StrPBrk2
            j InSet
            StrPBrk2:
            bnez t2, StrChr8
            b StrPBrk1 | addiu a0, a0, 1

            StrSpn:
            li t4, 1
            b StrSpan
            StrCSpn:
            li t4, 0
            StrSpan:
            li v0, 0
            beqz a0, StrChr9
            StrSpan1:
            lbu t0, 0(a0)
            nop
            beqz t0, StrChr9
            la t9, StrSpan2
            j InSet
            StrSpan2:
            bne t2, t4, StrChr9
            addiu v0, v0, 1
            b StrSpan1 | addiu a0, a0, 1

            ; Works on its own copy; two delimiters in a row give an empty text.
            StrTok:
            enter 1
            move s0, a1
            beqz a0, StrTok1
            move a1, a0
            la a0, TOKENS
            sw a0, tokenNext(zero)
            call StrNCpy | li a2, 255
            StrTok1:
            lw v0, tokenNext(zero)
            move a1, s0
            beqz v0, StrTok9
            move t5, v0
            StrTok2:
            lbu t0, 0(t5)
            nop
            beqz t0, StrTok4
            la t9, StrTok3
            j InSet
            StrTok3:
            beqz t2, StrTok2 | addiu t5, t5, 1
            sb zero, -1(t5)
            b StrTok9 | sw t5, tokenNext(zero)
            StrTok4:
            sw zero, tokenNext(zero)
            lbu t0, 0(v0)
            nop
            bnez t0, StrTok9
            li v0, 0
            StrTok9:
            leave 1

            StrStr:
            beqz a0, StrNone
            beqz a1, StrNone
            lbu t0, 0(a1)
            nop
            beqz t0, StrNone
            StrStr1:
            lbu t0, 0(a0)
            move t1, a0
            beqz t0, StrNone
            move t2, a1
            StrStr2:
            lbu t4, 0(t2)
            lbu t3, 0(t1)
            beqz t4, StrChr8
            addiu t2, t2, 1
            beq t3, t4, StrStr2 | addiu t1, t1, 1
            b StrStr1 | addiu a0, a0, 1

            ToUpper:
            sll v0, a0, 24
            sra v0, v0, 24
            addiu t0, v0, -0x61
            sltiu t0, t0, 26
            beqz t0, ToUpper9
            addiu v0, v0, -0x20
            ToUpper9:
            jr ra
            ToLower:
            sll v0, a0, 24
            sra v0, v0, 24
            addiu t0, v0, -0x41
            sltiu t0, t0, 26
            beqz t0, ToUpper9
            jr ra | addiu v0, v0, 0x20

            ; 0-9, a-z; 9999999 for anything else
            ToDigit:
            andi a0, a0, 0xFF
            addiu v0, a0, -0x30
            sltiu t0, v0, 10
            bnez t0, ToDigit9
            ori a0, a0, 0x20
            addiu v0, a0, -0x57
            addiu t0, a0, -0x61
            sltiu t0, t0, 26
            bnez t0, ToDigit9
            la v0, 9999999
            ToDigit9:
            jr ra

            Abs:
            bgez a0, Abs9 | move v0, a0
            subu v0, zero, a0
            Abs9:
            jr ra

            ; (text, end or 0, base): prefixes 0x, 0b and o set the base
            StrToUL:
            b StrToNumber | li a3, 0
            StrToL:
            li a3, 1
            StrToNumber:
            enter 0
            beqz a0, StrTo8
            bnez a2, StrTo1
            li a2, 10
            StrTo1:
            lbu t0, 0(a0)
            li t2, 0x20
            beq t0, t2, StrTo1 | addiu a0, a0, 1
            addiu t1, t0, -9
            sltiu t1, t1, 5
            bnez t1, StrTo1
            li t3, 0
            li t2, '-'
            bne t0, t2, StrTo2
            beqz a3, StrTo2
            lbu t0, 0(a0)
            li t3, 1
            addiu a0, a0, 1
            StrTo2:
            addiu a0, a0, -1
            li t2, '0'
            bne t0, t2, StrTo4
            lbu t0, 1(a0)
            li t2, 0x78
            ori t0, t0, 0x20
            beq t0, t2, StrTo3 | li t1, 16
            li t2, 0x62
            beq t0, t2, StrTo3 | li t1, 2
            b StrTo5
            StrTo4:
            li t2, 0x6F
            ori t0, t0, 0x20
            bne t0, t2, StrTo5
            li a2, 8
            b StrTo5 | addiu a0, a0, 1
            StrTo3:
            move a2, t1
            addiu a0, a0, 2
            StrTo5:
            li t4, 0
            move t5, a0
            StrTo6:
            lbu a0, 0(t5)
            call ToDigit
            sltu t0, v0, a2
            beqz t0, StrTo7
            mult t4, a2
            mflo t4
            addiu t5, t5, 1
            b StrTo6 | addu t4, t4, v0
            StrTo7:
            move v0, t4
            beqz a1, StrTo9a
            sw t5, 0(a1)
            StrTo9a:
            beqz t3, StrTo9
            b StrTo9 | subu v0, zero, v0
            StrTo8:
            li v0, 0
            StrTo9:
            leave 0

            ; A leading 0 means octal here
            AToI:
            beqz a0, StrNone
            move t0, a0
            AToI1:
            lbu t1, 0(t0)
            li t2, 0x20
            beq t1, t2, AToI1 | addiu t0, t0, 1
            addiu t2, t1, -9
            sltiu t2, t2, 5
            bnez t2, AToI1
            li t2, '-'
            bne t1, t2, AToI2
            lbu t1, 0(t0)
            addiu t0, t0, 1
            AToI2:
            li t2, 0x6F
            beq t1, t2, StrNone
            li t2, '0'
            li a1, 0
            bne t1, t2, StrToL | li a2, 10
            lbu t1, 0(t0)
            nop
            addiu t1, t1, -0x30
            sltiu t1, t1, 8
            beqz t1, StrToL
            b StrToL | li a2, 8

            ; (text, value): the value stored, the end returned
            AToB:
            enter 1, 8
            move s0, a1
            addiu a1, sp, 16
            call StrToL | li a2, 10
            sw v0, 0(s0)
            lw v0, 16(sp)
            leave 1, 8

            ;---------------------------------------------------------------- Memory
            BCopy:
            beqz a0, StrNone
            move v0, a0
            move t0, a0
            move a0, a1
            move a1, t0
            beqz a0, MemDone
            b MemCopy
            MemCpy:
            beqz a0, StrNone
            move v0, a0
            MemCopy:
            blez a2, MemDone
            lbu t0, 0(a1)
            addiu a1, a1, 1
            sb t0, 0(a0)
            addiu a0, a0, 1
            b MemCopy | addiu a2, a2, -1
            MemDone:
            jr ra

            MemMove:
            beqz a0, StrNone
            move v0, a0
            sltu t0, a1, a0
            beqz t0, MemCopy
            addu a1, a1, a2
            addu a0, a0, a2
            MemMove1:
            blez a2, MemDone
            addiu a1, a1, -1
            lbu t0, 0(a1)
            addiu a0, a0, -1
            sb t0, 0(a0)
            b MemMove1 | addiu a2, a2, -1

            BZero:
            move a2, a1
            li a1, 0
            MemSet:
            beqz a0, StrNone
            blez a2, StrNone
            move v0, a0
            MemSet1:
            sb a1, 0(a0)
            addiu a2, a2, -1
            bnez a2, MemSet1 | addiu a0, a0, 1
            jr ra

            ; The console finds any two pieces of memory equal.
            MemCmp:
            jr ra | li v0, 0

            MemChr:
            beqz a0, StrNone
            andi a1, a1, 0xFF
            MemChr1:
            blez a2, StrNone
            lbu t0, 0(a0)
            nop
            beq t0, a1, StrChr8
            addiu a0, a0, 1
            b MemChr1 | addiu a2, a2, -1

            Random:
            lw t0, randomSeed(zero)
            la t1, 0x41C64E6D
            mult t0, t1
            mflo v0
            addiu v0, v0, 0x3039
            sw v0, randomSeed(zero)
            srl v0, v0, 16
            jr ra | andi v0, v0, 0x7FFF
            RandomSeed:
            jr ra | sw a0, randomSeed(zero)

            SetJmp:
            sw ra, 0x00(a0)
            sw sp, 0x04(a0)
            sw fp, 0x08(a0)
            sw s0, 0x0C(a0)
            sw s1, 0x10(a0)
            sw s2, 0x14(a0)
            sw s3, 0x18(a0)
            sw s4, 0x1C(a0)
            sw s5, 0x20(a0)
            sw s6, 0x24(a0)
            sw s7, 0x28(a0)
            sw gp, 0x2C(a0)
            jr ra | li v0, 0

            InitHeap:
            addiu t0, a0, 3
            srl t0, t0, 2
            sll t0, t0, 2
            addu t1, a0, a1
            sw t0, userHeap(zero)
            sw t0, userHeap+4(zero)
            jr ra | sw t1, userHeap+8(zero)

            CAlloc:
            enter 1
            mult a0, a1
            mflo s0
            call UserAlloc | move a0, s0
            addiu t0, v0, 1
            beqz t0, CAlloc9
            move a0, v0
            move a1, s0
            move s0, v0
            call BZero
            move v0, s0
            CAlloc9:
            leave 1

            ReAlloc:
            beqz a0, ReAlloc0
            beqz a1, ReAllocFree
            enter 3
            move s0, a0
            addiu s1, a1, 3
            srl s1, s1, 2
            sll s1, s1, 2
            lw s2, -4(s0)
            nop
            sltu t0, s2, s1
            beqz t0, ReAllocShrink
            ; The last block grows where it is
            addu t0, s0, s2
            lw t1, userHeap+4(zero)
            li t2, -2
            bne t0, t1, ReAlloc1
            lw t1, userHeap+8(zero)
            addu t0, s0, s1
            addiu t3, t0, 4
            sltu t3, t1, t3
            bnez t3, ReAlloc1
            sw t2, 0(t0)
            sw t0, userHeap+4(zero)
            sw s1, -4(s0)
            b ReAlloc8
            ReAlloc1:
            call UserAlloc | move a0, s1
            addiu t0, v0, 1
            beqz t0, ReAlloc9
            move s1, v0
            move a0, v0
            move a1, s0
            call MemCpy | move a2, s2
            call HeapFree | move a0, s0
            move s0, s1
            ReAlloc8:
            move v0, s0
            ReAlloc9:
            leave 3
            ; What is no longer needed becomes a free block, or goes back to the rest
            ReAllocShrink:
            beq s2, s1, ReAlloc8
            addu t0, s0, s1
            sw s1, -4(s0)
            addu t1, s0, s2
            lw t3, userHeap+4(zero)
            li t2, -2
            bne t1, t3, ReAllocShrink1
            sw t2, 0(t0)
            b ReAlloc8 | sw t0, userHeap+4(zero)
            ReAllocShrink1:
            subu t1, s2, s1
            addiu t1, t1, -3
            b ReAlloc8 | sw t1, 0(t0)
            ReAlloc0:
            move a0, a1
            la t9, UserAlloc
            jr t9
            ReAllocFree:
            enter 1
            move s0, a0
            call HeapFree
            move v0, s0
            leave 1

            ; (key, table, entries, bytes each, compare)
            LSearch:
            enter 5
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            lw s4, 0x38(sp)
            LSearch1:
            blez s2, LSearch8
            move a0, s0
            jalr s4 | move a1, s1
            beqz v0, LSearch9 | move v0, s1
            addu s1, s1, s3
            b LSearch1 | addiu s2, s2, -1
            LSearch8:
            li v0, 0
            LSearch9:
            leave 5

            BSearch:
            enter 6
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            lw s4, 0x40(sp)
            BSearch1:
            blez s2, BSearch8
            srl t0, s2, 1
            mult t0, s3
            mflo t1
            addu s5, s1, t1
            move a0, s0
            jalr s4 | move a1, s5
            srl t0, s2, 1
            beqz v0, BSearch9
            bltz v0, BSearch2
            addu s1, s5, s3
            subu s2, s2, t0
            b BSearch1 | addiu s2, s2, -1
            BSearch2:
            b BSearch1 | move s2, t0
            BSearch8:
            li s5, 0
            BSearch9:
            move v0, s5
            leave 6

            ; (table, entries, bytes each, compare)
            QSort:
            enter 7
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            srl s4, s1, 1
            QSort1:
            blez s4, QSort9
            move s5, s4
            QSort2:
            slt t0, s5, s1
            beqz t0, QSort8
            move s6, s5
            QSort3:
            subu t0, s6, s4
            bltz t0, QSort7
            mult t0, s2
            mflo a0
            addu a0, a0, s0
            mult s6, s2
            mflo a1
            jalr s3 | addu a1, a1, s0
            blez v0, QSort7
            subu t0, s6, s4
            mult t0, s2
            mflo t1
            addu t1, t1, s0
            mult s6, s2
            mflo t2
            addu t2, t2, s0
            move t3, s2
            QSort4:
            lbu t4, 0(t1)
            lbu t5, 0(t2)
            addiu t3, t3, -1
            sb t4, 0(t2)
            sb t5, 0(t1)
            addiu t1, t1, 1
            bgtz t3, QSort4 | addiu t2, t2, 1
            b QSort3 | subu s6, s6, s4
            QSort7:
            b QSort2 | addiu s5, s5, 1
            QSort8:
            b QSort1 | srl s4, s4, 1
            QSort9:
            leave 7

            ;---------------------------------------------------------------- Text output
            PutS:
            enter 1
            move s0, a0
            beqz s0, PutS9
            PutS1:
            lbu a0, 0(s0)
            addiu s0, s0, 1
            beqz a0, PutS9
            call PutChar
            b PutS1
            PutS9:
            li v0, 0
            leave 1

            ; Letters go through table B, where programs put their own output.
            PrintLetter:
            li t1, 0x3D
            li t0, 0xB0
            jr t0

            ; s0 = format, s1 = next argument, s2 = flags (1 '-', 2 '0', 4 '+', 8 ' ', 0x10 '#',
            ; 0x20 precision, 0x40 half), s3 = width, s4 = precision, s5 = text, s6 = length,
            ; s7 = sign or prefix (up to 2 letters)
            Printf:
            sw a1, 4(sp)
            sw a2, 8(sp)
            sw a3, 12(sp)
            enter 8, 40
            move s0, a0
            addiu s1, sp, 100
            Printf1:
            lbu a0, 0(s0)
            addiu s0, s0, 1
            beqz a0, Printf99
            li t0, '%'
            beq a0, t0, Printf2
            call PrintLetter
            b Printf1
            Printf2:
            li s2, 0
            li s3, 0
            li s4, 0
            li s7, 0
            PrintfFlag:
            lbu t0, 0(s0)
            addiu s0, s0, 1
            li t1, '-'
            beq t0, t1, PrintfSet | li t2, 1
            li t1, '0'
            beq t0, t1, PrintfSet | li t2, 2
            li t1, '+'
            beq t0, t1, PrintfSet | li t2, 4
            li t1, 0x20
            beq t0, t1, PrintfSet | li t2, 8
            li t1, '#'
            beq t0, t1, PrintfSet | li t2, 16
            b PrintfWidth
            PrintfSet:
            b PrintfFlag | or s2, s2, t2
            PrintfWidth:
            li t1, '*'
            bne t0, t1, PrintfWidth1
            lw s3, 0(s1)
            addiu s1, s1, 4
            bgez s3, PrintfWidth0
            ori s2, s2, 1
            subu s3, zero, s3
            PrintfWidth0:
            lbu t0, 0(s0)
            b PrintfDot | addiu s0, s0, 1
            PrintfWidth1:
            addiu t2, t0, -0x30
            sltiu t1, t2, 10
            beqz t1, PrintfDot
            sll t1, s3, 3
            sll s3, s3, 1
            addu s3, s3, t1
            addu s3, s3, t2
            lbu t0, 0(s0)
            b PrintfWidth1 | addiu s0, s0, 1
            PrintfDot:
            li t1, '.'
            bne t0, t1, PrintfSize
            ori s2, s2, 0x20
            lbu t0, 0(s0)
            addiu s0, s0, 1
            li t1, '*'
            bne t0, t1, PrintfDot1
            lw s4, 0(s1)
            addiu s1, s1, 4
            lbu t0, 0(s0)
            b PrintfSize | addiu s0, s0, 1
            PrintfDot1:
            addiu t2, t0, -0x30
            sltiu t1, t2, 10
            beqz t1, PrintfSize
            sll t1, s4, 3
            sll s4, s4, 1
            addu s4, s4, t1
            addu s4, s4, t2
            lbu t0, 0(s0)
            b PrintfDot1 | addiu s0, s0, 1
            PrintfSize:
            li t1, 'l'
            beq t0, t1, PrintfSkip
            li t1, 'L'
            beq t0, t1, PrintfSkip
            li t1, 'h'
            bne t0, t1, PrintfKind
            ori s2, s2, 0x40
            PrintfSkip:
            lbu t0, 0(s0)
            b PrintfSize | addiu s0, s0, 1
            PrintfKind:
            beqz t0, Printf99
            addiu s5, sp, 16
            li s6, 1
            li t1, 'c'
            beq t0, t1, PrintfC
            li t1, 's'
            beq t0, t1, PrintfS
            li t4, 10
            li t5, 0x57
            li t1, 'd'
            beq t0, t1, PrintfD
            li t1, 'i'
            beq t0, t1, PrintfD
            li t1, 'D'
            beq t0, t1, PrintfD
            li t1, 'u'
            beq t0, t1, PrintfU
            li t1, 'U'
            beq t0, t1, PrintfU
            li t4, 8
            li t1, 'o'
            beq t0, t1, PrintfO
            li t1, 'O'
            beq t0, t1, PrintfO
            li t4, 16
            li t1, 'x'
            beq t0, t1, PrintfX
            li t1, 'p'
            beq t0, t1, PrintfU
            li t5, 0x37
            li t1, 'X'
            beq t0, t1, PrintfX
            b PrintfText | sb t0, 16(sp)
            PrintfC:
            lw t0, 0(s1)
            addiu s1, s1, 4
            b PrintfText | sb t0, 16(sp)
            PrintfS:
            lw s5, 0(s1)
            addiu s1, s1, 4
            bnez s5, PrintfS1
            la s5, NullText
            PrintfS1:
            li s6, 0
            PrintfS2:
            addu t0, s5, s6
            lbu t0, 0(t0)
            andi t1, s2, 0x20
            beqz t0, PrintfText
            beqz t1, PrintfS3
            slt t1, s6, s4
            beqz t1, PrintfText
            PrintfS3:
            b PrintfS2 | addiu s6, s6, 1

            PrintfD:
            lw t0, 0(s1)
            addiu s1, s1, 4
            andi t1, s2, 0x40
            beqz t1, PrintfD1
            sll t0, t0, 16
            sra t0, t0, 16
            PrintfD1:
            bgez t0, PrintfD2
            subu t0, zero, t0
            b PrintfDigits | li s7, '-'
            PrintfD2:
            andi t1, s2, 4
            bnez t1, PrintfDigits | li s7, '+'
            andi t1, s2, 8
            bnez t1, PrintfDigits | li s7, 0x20
            b PrintfDigits | li s7, 0
            PrintfO:
            li s7, '0'
            b PrintfPrefix
            PrintfX:
            sll s7, t0, 8
            ori s7, s7, 0x30
            PrintfPrefix:
            andi t1, s2, 16
            bnez t1, PrintfU
            li s7, 0
            PrintfU:
            lw t0, 0(s1)
            addiu s1, s1, 4
            andi t1, s2, 0x40
            beqz t1, PrintfDigits
            andi t0, t0, 0xFFFF
            PrintfDigits:
            addiu s5, sp, 56
            li s6, 0
            PrintfDigits1:
            divu t0, t4
            mfhi t1
            mflo t0
            slti t3, t1, 10
            addiu t2, t1, 0x30
            bnez t3, PrintfDigits2
            addu t2, t1, t5
            PrintfDigits2:
            addiu s5, s5, -1
            sb t2, 0(s5)
            bnez t0, PrintfDigits1 | addiu s6, s6, 1
            andi t1, s2, 0x20
            beqz t1, PrintfText
            li t1, -3
            and s2, s2, t1
            li t2, '0'
            PrintfDigits3:
            slt t0, s6, s4
            slti t1, s6, 36
            and t0, t0, t1
            beqz t0, PrintfText
            addiu s5, s5, -1
            sb t2, 0(s5)
            b PrintfDigits3 | addiu s6, s6, 1

            PrintfText:
            subu s3, s3, s6
            beqz s7, PrintfText1
            addiu s3, s3, -1
            srl t0, s7, 8
            beqz t0, PrintfText1
            addiu s3, s3, -1
            PrintfText1:
            andi t0, s2, 3
            bnez t0, PrintfText2
            li a0, 0x20
            call PrintRepeat | move a1, s3
            PrintfText2:
            beqz s7, PrintfText3
            call PrintLetter | andi a0, s7, 0xFF
            b PrintfText2 | srl s7, s7, 8
            PrintfText3:
            andi t0, s2, 3
            li t1, 2
            bne t0, t1, PrintfText4
            li a0, '0'
            call PrintRepeat | move a1, s3
            PrintfText4:
            blez s6, PrintfText5
            lbu a0, 0(s5)
            addiu s6, s6, -1
            call PrintLetter | addiu s5, s5, 1
            b PrintfText4
            PrintfText5:
            andi t0, s2, 1
            beqz t0, Printf1
            li a0, 0x20
            call PrintRepeat | move a1, s3
            b Printf1
            Printf99:
            leave 8, 40
            NullText:
            .ascii "(null)"

            PrintRepeat:
            enter 2
            move s0, a0
            move s1, a1
            PrintRepeat1:
            blez s1, PrintRepeat9
            call PrintLetter | move a0, s0
            b PrintRepeat1 | addiu s1, s1, -1
            PrintRepeat9:
            leave 2

            ;---------------------------------------------------------------- Font
            ; a0 = a Shift-JIS code: the address of its 16x15 picture. -1 outside the ranges the font
            ; covers, the blank picture for the codes missing within them.
            FontAddress:
            la t0, FontRanges
            FontAddress1:
            lhu t1, 0(t0)
            lhu t2, 2(t0)
            beqz t2, FontAddress5
            sltu t3, a0, t1
            bnez t3, FontAddress2
            sltu t3, t2, a0
            beqz t3, FontAddress3
            FontAddress2:
            b FontAddress1 | addiu t0, t0, 8
            FontAddress3:
            lhu t3, 4(t0)
            subu t1, a0, t1
            addu t3, t3, t1
            FontAddress4:
            sll v0, t3, 5
            sll t3, t3, 1
            subu v0, v0, t3
            la t0, 0xBFC66000
            jr ra | addu v0, v0, t0
            FontAddress5:
            ; Kanji 0x889F-0x9872: 188 to a first byte
            li t0, 0x889F
            sltu t1, a0, t0
            bnez t1, FontAddress6
            li t0, 0x9873
            sltu t1, a0, t0
            beqz t1, FontAddress8
            andi t1, a0, 0xFF
            li t0, 0x7F
            beq t1, t0, FontBlank
            sltiu t0, t1, 0xFD
            beqz t0, FontBlank
            sltiu t0, t1, 0x80
            xori t0, t0, 1
            subu t1, t1, t0
            srl t2, a0, 8
            addiu t2, t2, -0x88
            li t0, 188
            mult t2, t0
            mflo t2
            addu t3, t2, t1
            b FontAddress4 | addiu t3, t3, 366
            FontAddress6:
            li t0, 0x8140
            sltu t1, a0, t0
            bnez t1, FontAddress8
            li t0, 0x84BF
            sltu t1, a0, t0
            beqz t1, FontAddress8
            FontBlank:
            b FontAddress4 | li t3, 0
            FontAddress8:
            jr ra | li v0, -1

            ; The number of a code's picture, counted from 0x8140 or 0x889F
            FontNumber:
            enter 1
            move s0, a0
            call FontAddress
            addiu t0, v0, 1
            beqz t0, FontNumber9 | li v1, -1
            addiu t0, t0, -1
            la t1, 0xBFC66000
            li t2, 0x889F
            sltu t2, s0, t2
            bnez t2, FontNumber1
            la t1, 0xBFC69D68
            FontNumber1:
            subu t0, t0, t1
            li t1, 30
            divu t0, t1
            mflo v1
            FontNumber9:
            move v0, v1
            leave 1
            """;
    }
}
