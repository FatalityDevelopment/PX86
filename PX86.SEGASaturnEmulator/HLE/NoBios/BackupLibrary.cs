namespace PX86.SEGASaturnEmulator.HLE.NoBios
{
    // The library a game manages backup RAM with. Its memory is 510 blocks of 64 bytes behind two
    // header blocks. A file is a chain: its first block has the tag 80000000, the file's name,
    // language, comment, date and size, then the numbers of its other blocks up to a zero, then the
    // data, and all of it runs on in the other blocks behind their tags of zero.
    internal static class BackupLibrary
    {
        internal const uint Entry = 0x0007D600;

        // Registers of every service: r13 = the backup RAM's first byte (they are two apart), r12 = the
        // game's work memory for the library, r11 = a file's block list in it, r8 to r10 = a position in
        // a file. Work memory: the services' addresses, their arguments from 48, a map of the used
        // blocks from 512, the block list from 1024.
        private static string Enter(string ready) => $"""
            sts.l pr,@-r15
            mov.l r8,@-r15
            mov.l r9,@-r15
            mov.l r10,@-r15
            mov.l r11,@-r15
            mov.l r12,@-r15
            mov.l r13,@-r15
            mov.l r14,@-r15
            bsr begin
            nop
            tst r0,r0
            bt/s {ready}
        """;

        internal static readonly string Source = $"""
        ; r4: memory a library could be copied to, r5: work memory, r6: receives the three devices
        .org 0x0007D600
            mov.l =0x06000354,r1
            mov.l r5,@r1
            mov.l r4,@r5
            mov #1,r0               ; the console's own memory, one partition; no other device
            mov.w r0,@r6            ; halfwords: some games' memory for it is not on a longword
            mov.w r0,@(2,r6)
            mov #0,r0
            mov.w r0,@(4,r6)
            mov.w r0,@(6,r6)
            mov.w r0,@(8,r6)
            mov.w r0,@(10,r6)
            mov.l =services,r1
            mov #10,r2
        start1:
            add #4,r5
            mov.l @r1+,r0
            dt r2
            bf/s start1
            mov.l r0,@r5
            rts
            mov #0,r0
        .pool
        services:
        .word select
        .word format
        .word stat
        .word write
        .word read
        .word delete
        .word dir
        .word verify
        .word getdate
        .word setdate
        signature:
        .word 0x4261636B
        .word 0x55705261
        .word 0x6D20466F
        .word 0x726D6174

        ; r4: the device (the cartridge slot counts, empty or not), r5: a partition
        select:
            mov #2,r0
            cmp/hs r0,r4
            rts
            movt r0

        ; r4: the device. Sets the registers up. Returns 1 for no such device, 2 for not formatted.
        ; Keeps r5 to r7.
        begin:
            mov.l =0x20180001,r13
            mov.l =0x06000354,r12
            mov.l @r12,r12
            mov #4,r11
            shll8 r11
            add r12,r11
            tst r4,r4
            bt begin1
            rts
            mov #1,r0
        begin1:
            mov.l =signature,r1
            mov r13,r2
            mov #16,r3
        begin2:
            mov.b @r1+,r0
            mov.b @r2,r8
            cmp/eq r0,r8
            bf begin3
            dt r3
            bf/s begin2
            add #2,r2
            rts
            mov #0,r0
        begin3:
            rts
            mov #2,r0
        .pool

        ; r0 / r1: quotient in r0, remainder in r1. Uses r2, r3.
        divide:
            mov #32,r2
            mov #0,r3
        divide1:
            shll r0
            rotcl r3
            cmp/hs r1,r3
            bf divide2
            sub r1,r3
            add #1,r0
        divide2:
            dt r2
            bf divide1
            rts
            mov r3,r1

        ; r0: a file's size. Returns the blocks it takes: 58 bytes each next to the block numbers, less
        ; 30 for the file's description.
        blocks:
            add #87,r0
            bra divide
            mov #58,r1

        ; r0: a block. Returns its address.
        address:
            shll8 r0
            shlr r0
            rts
            add r13,r0

        ; r1: the address of four bytes. Returns the number they are. Uses r2, r3.
        long:
            mov #4,r3
            mov #0,r0
        long1:
            shll8 r0
            mov.b @r1,r2
            extu.b r2,r2
            or r2,r0
            dt r3
            bf/s long1
            add #2,r1
            rts
            nop

        ; Returns the address of a file's next byte in r1. Uses r0.
        next:
            cmp/eq r8,r9
            bf next1
            add #2,r10
            mov r10,r0
            mov.w @(r0,r11),r0
            shll8 r0
            shlr r0
            add r13,r0
            mov r0,r9
            add #8,r9
            mov r0,r8
            add #64,r8
            add #64,r8
        next1:
            mov r9,r1
            rts
            add #2,r9

        ; r4: a file's first block. Starts at its name.
        open:
            mov r4,r0
            mov.w r0,@r11
            shll8 r0
            shlr r0
            add r13,r0
            mov r0,r9
            add #8,r9
            mov r0,r8
            add #64,r8
            add #64,r8
            rts
            mov #0,r10

        ; r4: a file's first block. Lists its blocks (r7: twice their number) and goes to its data.
        ; Returns 8 for a chain that leads nowhere. Uses r5, r6.
        chain:
            sts.l pr,@-r15
            bsr open
            nop
            add #60,r9
            mov #2,r6
        chain1:
            bsr next
            nop
            mov.b @r1,r5
            bsr next
            shll8 r5
            mov.b @r1,r0
            extu.b r0,r0
            extu.w r5,r5
            or r0,r5
            tst r5,r5
            bt chain2
            mov r5,r0
            shlr8 r0
            shlr r0
            tst r0,r0
            bf chain3
            mov #4,r0
            shll8 r0
            cmp/hs r0,r6
            bt chain3
            mov r6,r0
            mov.w r5,@(r0,r11)
            bra chain1
            add #2,r6
        chain2:
            mov r6,r7
            lds.l @r15+,pr
            rts
            mov #0,r0
        chain3:
            mov r6,r7
            lds.l @r15+,pr
            rts
            mov #8,r0

        ; Finds the file with the name in the first argument: its block in r4, or 5 for none. Uses r5, r6.
        find:
            sts.l pr,@-r15
            mov #2,r4
        find1:
            bsr address
            mov r4,r0
            mov.b @r0,r1
            cmp/pz r1
            bt find3
            mov r0,r2
            add #8,r2
            mov.l @(48,r12),r1
            mov #11,r3
        find2:
            mov.b @r1+,r5
            mov.b @r2,r6
            cmp/eq r5,r6
            bf find3
            tst r5,r5
            bt find4
            dt r3
            bf/s find2
            add #2,r2
        find4:
            lds.l @r15+,pr
            rts
            mov #0,r0
        find3:
            add #1,r4
            mov #2,r0
            shll8 r0
            cmp/eq r0,r4
            bf find1
            lds.l @r15+,pr
            rts
            mov #5,r0

        ; Maps the used blocks. Returns the number of free ones in r14. Uses r4 to r7.
        scan:
            sts.l pr,@-r15
            mov #2,r1
            shll8 r1
            add r12,r1
            mov #64,r2
            shll r2
            mov #0,r0
        scan1:
            mov.l r0,@r1
            dt r2
            bf/s scan1
            add #4,r1
            mov.l =510,r14
            mov #2,r4
        scan2:
            bsr address
            mov r4,r0
            mov.b @r0,r0
            cmp/pz r0
            bt scan4
            bsr chain
            nop
            mov #2,r5
            shll8 r5
            add r12,r5
            mov #0,r6
        scan3:
            mov r6,r0
            mov.w @(r0,r11),r0
            mov #1,r1
            mov.b r1,@(r0,r5)
            add #-1,r14
            add #2,r6
            cmp/hs r7,r6
            bf scan3
        scan4:
            add #1,r4
            mov #2,r0
            shll8 r0
            cmp/eq r0,r4
            bf scan2
            lds.l @r15+,pr
            rts
            nop
        .pool

        ; r14: r5 bytes to add to the open file. Uses r0 to r2.
        put:
            sts.l pr,@-r15
            tst r5,r5
            bt put2
        put1:
            bsr next
            mov.b @r14+,r2
            dt r5
            bf/s put1
            mov.b r2,@r1
        put2:
            lds.l @r15+,pr
            rts
            nop

        ; r4: the device
        format:
        {Enter("formatopen")}
            cmp/eq #2,r0
            bf leave1
        formatopen:
            mov.l =signature,r1
            mov r13,r2
            mov #0,r3
        format1:
            mov r3,r0
            and #15,r0
            mov.b @(r0,r1),r0
            mov.b r0,@r2
            add #1,r3
            mov #64,r0
            cmp/eq r0,r3
            bf/s format1
            add #2,r2
            mov.l =0x00007FC0,r3
            mov #0,r0
        format2:
            mov.b r0,@r2
            dt r3
            bf/s format2
            add #2,r2
            mov #0,r0

        ; Every service ends here, with its result in r0.
        leave1:
            mov.l @r15+,r14
            mov.l @r15+,r13
            mov.l @r15+,r12
            mov.l @r15+,r11
            mov.l @r15+,r10
            mov.l @r15+,r9
            mov.l @r15+,r8
            lds.l @r15+,pr
            rts
            nop
        .pool

        ; r4: the device, r5: a file's size, r6: receives six numbers
        stat:
        {Enter("statopen")}
            cmp/eq #1,r0
            bt leave1
        statopen:
            mov.l =0x00008000,r1    ; bytes, blocks, bytes in a block
            mov.l r1,@r6
            mov.l =512,r1
            mov.l r1,@(4,r6)
            mov #64,r1
            mov.l r1,@(8,r6)
            tst r0,r0
            bf leave1
            mov.l r5,@(48,r12)
            mov.l r6,@(52,r12)
            bsr scan
            nop
            mov.l @(52,r12),r5
            mov.l r14,@(16,r5)      ; free blocks
            mov #58,r0
            mul.l r0,r14
            sts macl,r0
            add #-30,r0
            cmp/pz r0
            bt stat1
            mov #0,r0
        stat1:
            mov.l r0,@(12,r5)       ; free bytes
            bsr blocks
            mov.l @(48,r12),r0
            mov r0,r1
            bsr divide
            mov r14,r0
            mov.l r0,@(20,r5)       ; files of that size
            bra leave1
            mov #0,r0
        .pool

        ; r4: the device, r5: a directory entry, r6: the data, r7: not 0 to keep an existing file
        write:
        {Enter("writeopen")}
            mov.l r5,@(48,r12)
            bra leave1
            nop
        writeopen:
            mov.l r6,@(52,r12)
            mov.l r7,@(56,r12)
            bsr find
            nop
            tst r0,r0
            bf write1
            mov.l @(56,r12),r0
            tst r0,r0
            bt write1
            bra leave1
            mov #6,r0
        write1:
            mov.l r4,@(60,r12)
            bsr scan
            nop
            mov.l @(48,r12),r1
            bsr blocks
            mov.l @(28,r1),r0
            mov.l r0,@(44,r12)
            mov.l @(60,r12),r4
            mov #2,r0
            shll8 r0
            cmp/eq r0,r4
            bt write4
            ; the file's own blocks are free for its new contents
            bsr chain
            nop
            bsr address
            mov r4,r0
            mov.l r0,@(60,r12)
            mov #2,r5
            shll8 r5
            add r12,r5
            mov #0,r6
        write2:
            mov r6,r0
            mov.w @(r0,r11),r0
            mov #0,r1
            mov.b r1,@(r0,r5)
            add #1,r14
            add #2,r6
            cmp/hs r7,r6
            bf write2
            mov.l @(44,r12),r0
            cmp/hi r14,r0
            bt write3
            mov.l @(60,r12),r1
            mov #0,r0
            mov.b r0,@r1
        write4:
            mov.l @(44,r12),r0
            cmp/hi r14,r0
            bf write5
        write3:
            bra leave1
            mov #4,r0
        ; the first free blocks
        write5:
            mov r0,r7
            shll r7
            mov #2,r5
            shll8 r5
            add r12,r5
            mov #2,r4
            mov #0,r6
        write6:
            mov r4,r0
            mov.b @(r0,r5),r0
            tst r0,r0
            bf write7
            mov r6,r0
            mov.w r4,@(r0,r11)
            bsr address
            mov r4,r0
            mov #0,r1
            mov.b r1,@r0
            add #2,r0
            mov.b r1,@r0
            add #2,r0
            mov.b r1,@r0
            add #2,r0
            mov.b r1,@r0
            add #2,r6
        write7:
            cmp/hs r7,r6
            bf/s write6
            add #1,r4
            mov.w @r11,r4
            bsr open
            nop
            mov.l @(48,r12),r14     ; name, language, comment, date, size
            bsr put
            mov #11,r5
            add #12,r14
            bsr put
            mov #1,r5
            add #-12,r14
            bsr put
            mov #10,r5
            add #2,r14
            bsr put
            mov #8,r5
            mov r11,r14             ; the other blocks
            add #2,r14
            mov r7,r5
            bsr put
            add #-2,r5
            mov #2,r5
        write8:
            bsr next
            mov #0,r2
            dt r5
            bf/s write8
            mov.b r2,@r1
            mov.l @(48,r12),r1
            mov.l @(28,r1),r5
            bsr put
            mov.l @(52,r12),r14
            mov #0,r0               ; zeros to the end of the last block
        write9:
            cmp/eq r8,r9
            bt write10
            mov.b r0,@r9
            bra write9
            add #2,r9
        write10:
            mov.w @r11,r0
            bsr address
            nop
            mov #-128,r1
            mov.b r1,@r0
            bra leave1
            mov #0,r0

        ; r4: the device, r5: a name, r6: receives the data
        read:
        {Enter("readopen")}
            mov.l r5,@(48,r12)
        leave2:
            bra leave1
            nop
        readopen:
            bsr find
            mov.l r6,@(52,r12)
            tst r0,r0
            bf leave2
            bsr chain
            nop
            tst r0,r0
            bf leave2
            bsr size
            mov.l @(52,r12),r14
            tst r5,r5
            bt read2
        read1:
            bsr next
            nop
            mov.b @r1,r0
            mov.b r0,@r14
            dt r5
            bf/s read1
            add #1,r14
        read2:
            bra leave1
            mov #0,r0

        ; r4: a file's first block. Returns its size in r5. Uses r0 to r3.
        size:
            sts.l pr,@-r15
            bsr address
            mov r4,r0
            mov r0,r1
            bsr long
            add #60,r1
            lds.l @r15+,pr
            rts
            mov r0,r5

        ; r4: the device, r5: a name, r6: the data the file should have
        verify:
        {Enter("verifyopen")}
            mov.l r5,@(48,r12)
            bra leave2
            nop
        verifyopen:
            bsr find
            mov.l r6,@(52,r12)
            tst r0,r0
            bf leave2
            bsr chain
            nop
            tst r0,r0
            bf leave2
            bsr size
            mov.l @(52,r12),r14
            tst r5,r5
            bt read2
        verify1:
            bsr next
            mov.b @r14+,r2
            mov.b @r1,r0
            cmp/eq r0,r2
            bf verify2
            dt r5
            bf verify1
            bra leave2
            mov #0,r0
        verify2:
            bra leave2
            mov #7,r0

        ; r4: the device, r5: a name
        delete:
        {Enter("deleteopen")}
            mov.l r5,@(48,r12)
            bra leave2
            nop
        deleteopen:
            bsr find
            nop
            tst r0,r0
            bf leave2
            bsr address
            mov r4,r0
            mov #0,r1
            mov.b r1,@r0
            bra leave2
            mov #0,r0

        ; r4: the device, r5: how the names start, r6: the most entries, r7: receives them.
        ; Returns the number of files, negative when that is more than fit.
        dir:
        {Enter("diropen")}
            mov.l r5,@(48,r12)
            bra leave2
            mov #0,r0
        diropen:
            mov r6,r9
            mov r7,r8
            mov.l r6,@(52,r12)
            mov #2,r10
            mov #0,r14
        dir1:
            bsr address
            mov r10,r0
            mov.b @r0,r1
            cmp/pz r1
            bt dir9
            mov r0,r2
            add #8,r2
            mov.l @(48,r12),r1
            mov #11,r3
        dir2:
            mov.b @r1+,r5
            tst r5,r5
            bt dir3
            mov.b @r2,r6
            cmp/eq r5,r6
            bf dir9
            dt r3
            bf/s dir2
            add #2,r2
        dir3:
            add #1,r14
            cmp/hs r14,r9
            bf dir9
            mov r0,r1
            add #8,r1
            mov r8,r2
            mov #11,r3
        dir4:
            mov.b @r1,r0
            mov.b r0,@r2
            add #2,r1
            dt r3
            bf/s dir4
            add #1,r2
            mov #0,r0
            mov.b r0,@r2
            mov.b @r1,r0
            mov r8,r2
            add #23,r2
            mov.b r0,@r2
            add #2,r1
            add #-11,r2
            mov #10,r3
        dir5:
            mov.b @r1,r0
            mov.b r0,@r2
            add #2,r1
            dt r3
            bf/s dir5
            add #1,r2
            mov #0,r0
            bsr long
            mov.b r0,@r2
            bsr long
            mov.l r0,@(24,r8)
            bsr blocks
            mov.l r0,@(28,r8)
            add #32,r8
            mov.w r0,@r8
            add #4,r8
        dir9:
            add #1,r10
            mov #2,r0
            shll8 r0
            cmp/eq r0,r10
            bf dir1
            cmp/hs r14,r9
            bt/s dir10
            mov r14,r0
            neg r0,r0
        dir10:
            bra leave2
            nop

        ; r4: minutes since 1980, r5: receives year, month, day, hour, minute, day of the week
        getdate:
            sts.l pr,@-r15
            mov r4,r0
            mov.l =1440,r1
            bsr divide
            nop
            mov r0,r4               ; days
            mov r1,r0
            bsr divide
            mov #60,r1
            mov.b r0,@(3,r5)
            mov r1,r0
            mov.b r0,@(4,r5)
            mov r4,r0
            add #2,r0
            bsr divide
            mov #7,r1
            mov r1,r0
            mov.b r0,@(5,r5)
            mov r4,r0
            mov.l =1461,r1
            bsr divide
            nop
            mov r0,r6
            shll2 r6                ; year
            mov.l =366,r0
            cmp/hs r0,r1
            bf/s getdate2
            mov #1,r7               ; a leap year's first
            sub r0,r1
            mov r1,r0
            mov.l =365,r1
            bsr divide
            nop
            add #1,r0
            add r0,r6
            mov #0,r7
        getdate2:
            mov r6,r0
            mov.b r0,@r5
            mov.l =months,r2
            mov #1,r3
        getdate3:
            mov.b @r2+,r0
            mov r3,r4
            add #-2,r4
            tst r4,r4
            bf getdate4
            add r7,r0
        getdate4:
            cmp/hs r0,r1
            bf getdate5
            sub r0,r1
            bra getdate3
            add #1,r3
        getdate5:
            mov r3,r0
            mov.b r0,@(1,r5)
            mov r1,r0
            add #1,r0
            mov.b r0,@(2,r5)
            lds.l @r15+,pr
            rts
            mov #0,r0
        .pool

        ; r4: year, month, day, hour, minute. Returns the minutes since 1980.
        setdate:
            mov.b @r4+,r7
            extu.b r7,r7
            mov.l =365,r0
            mul.l r0,r7
            sts macl,r5             ; days
            mov r7,r0
            add #3,r0
            shlr2 r0
            add r0,r5
            mov r7,r0
            and #3,r0
            tst r0,r0
            movt r7                 ; a leap year
            mov.b @r4+,r3
            mov.l =months,r2
            mov #1,r6
        setdate1:
            cmp/hs r3,r6
            bt setdate3
            mov.b @r2+,r0
            add r0,r5
            mov r6,r0
            cmp/eq #2,r0
            bf setdate2
            add r7,r5
        setdate2:
            bra setdate1
            add #1,r6
        setdate3:
            mov.b @r4+,r0
            add r0,r5
            add #-1,r5
            mov.l =1440,r0
            mul.l r0,r5
            sts macl,r5
            mov.b @r4+,r0
            mov #60,r1
            mul.l r0,r1
            sts macl,r0
            add r0,r5
            mov.b @r4+,r0
            rts
            add r5,r0
        .pool
        months:
        .word 0x1F1C1F1E
        .word 0x1F1E1F1F
        .word 0x1E1F1E1F
        """;
    }
}
