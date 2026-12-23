namespace PX86.SEGADreamcastEmulator.HLE.NoBios
{
    // The replacement BIOS's GD-ROM functions. A program queues one request, then calls the server
    // until the request is complete; the server runs the request on a stack of its own and returns
    // to the caller whenever the drive has nothing for it yet.
    internal static class Drive
    {
        // The request block (R8, R3 in the functions a program calls) and the block after it (R10, R2):
        //   0 server running    4 last number given    8 current number    12 state
        //   16-28 the four result words    32 command    36-48 parameters
        //   52 the request's stack (0: none)    56 the caller's stack    60 abandon the request
        //   64 bytes left to stream    68 transfer requested    72 its size    76 its address
        //   80 bytes left in the drive's data block    84 callback    88 its argument
        //   92-104 sector mode    108 packet    120 reply
        // States: 0 none, 1 working, 2 complete, 3 waiting for the program's transfers, -1 failed.
        internal const string Source = """
        gd:
            mov #14,r1
            cmp/hs r1,r7
            bt none
            mov r7,r0
            shll2 r0
            mov.l =functions,r1
            mov.l @(r0,r1),r1
            mov.l =request,r3
            mov r3,r2
            jmp @r1
            add #64,r2
        none:
            rts
            mov #-1,r0
        .pool
        functions:
            .word send
            .word check
            .word server
            .word initialize
            .word drive
            .word dmaend
            .word dmarequest
            .word dmacheck
            .word abort
            .word reset
            .word sectormode
            .word callback
            .word piorequest
            .word piocheck
        ; How many parameters each command (16-40) reads.
        counts:
            .word 0x02020404
            .word 0x00000303
            .word 0x01000000
            .word 0x04010002
            .word 0x03030001
            .word 0x03030204
            .word 0x00000001

        initialize:
            mov r3,r1
            mov #0,r0
            mov #32,r4
        ini1:
            mov.l r0,@r1
            dt r4
            bf/s ini1
            add #4,r1
            mov #1,r0
            mov.l r0,@(4,r3)
            mov.l =0x2000,r0
            mov.l r0,@(32,r2)
            mov.l =0x400,r0
            mov.l r0,@(36,r2)
            mov.l =0x800,r0
            mov.l r0,@(40,r2)
            mov.l =0xA05F7414,r1    ; no transfer
            mov #0,r0
            rts
            mov.l r0,@r1

        reset:
            mov.l =0xA05F709C,r1
            mov #8,r0
            bra initialize
            mov.l r0,@r1

        ; r4 command, r5 parameters. Returns the request's number, 0 when one is running.
        send:
            tas.b @r3
            bf busy
            mov.l @(12,r3),r0
            cmp/eq #1,r0
            bt free
            cmp/eq #3,r0
            bt free
            mov.l r4,@(32,r3)
            mov #0,r0
            mov.l r0,@(16,r3)
            mov.l r0,@(20,r3)
            mov.l r0,@(24,r3)
            mov.l r0,@(28,r3)
            mov.l r0,@(36,r3)
            mov.l r0,@(40,r3)
            mov.l r0,@(44,r3)
            mov.l r0,@(48,r3)
            mov.l r0,@(60,r3)
            mov.l r0,@r2
            mov.l r0,@(4,r2)
            mov.l r0,@(8,r2)
            mov.l r0,@(16,r2)
            mov r4,r0
            add #-16,r0
            mov #25,r1
            cmp/hs r1,r0
            bt sen2
            mov.l =counts,r1
            mov.b @(r0,r1),r6
            tst r6,r6
            bt sen2
            mov r3,r1
            add #36,r1
        sen1:
            mov.l @r5+,r0
            mov.l r0,@r1
            dt r6
            bf/s sen1
            add #4,r1
        sen2:
            mov.l =stack,r1         ; the server resumes it at its beginning
            mov.l =begin,r0
            mov.l r0,@(28,r1)
            mov.l r1,@(52,r3)
            mov.l @(4,r3),r0
            add #1,r0
            tst r0,r0
            bf sen3
            mov #1,r0
        sen3:
            mov.l r0,@(4,r3)
            mov.l r0,@(8,r3)
            mov #1,r1
            mov.l r1,@(12,r3)
            mov #0,r1
            rts
            mov.l r1,@r3
        free:
            mov #0,r1
            mov.l r1,@r3
        busy:
            rts
            mov #0,r0

        ; r4 number, r5 where the four result words go. Returns the state; a finished request is
        ; reported once.
        check:
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf che2
            tst r0,r0
            bt che2
            mov.l @(12,r3),r1
            mov.l @(16,r3),r0
            mov.l r0,@r5
            mov.l @(20,r3),r0
            mov.l r0,@(4,r5)
            mov.l @(24,r3),r0
            mov.l r0,@(8,r5)
            mov.l @(28,r3),r0
            mov.l r0,@(12,r5)
            mov r1,r0
            cmp/eq #1,r0
            bt che1
            cmp/eq #3,r0
            bt che1
            mov #0,r1
            mov.l r1,@(8,r3)
            mov.l r1,@(12,r3)
        che1:
            rts
            nop
        che2:
            mov #0,r1
            mov.l r1,@(4,r5)
            mov.l r1,@(8,r5)
            mov.l r1,@(12,r5)
            mov.l @(8,r3),r0
            tst r0,r0
            bf che3
            mov.l @(4,r3),r0
            cmp/eq r4,r0
            bf che3
            mov.l r1,@r5
            rts
            mov #0,r0
        che3:
            mov #5,r0
            mov.l r0,@r5
            rts
            mov #-1,r0

        ; r4: the drive's state and the kind of disc. Returns 1 while the drive is busy.
        drive:
            mov.l =0xA05F7018,r1
            mov.l @r1,r0
            tst #0x80,r0
            bf dri1
            add #0x74,r1
            mov.l @r1,r0
            mov r0,r2
            and #15,r0
            mov.l r0,@r4
            mov r2,r0
            and #0xF0,r0
            mov.l r0,@(4,r4)
            rts
            mov #0,r0
        dri1:
            rts
            mov #1,r0

        ; The end of a DMA transfer, from the program's interrupt handler: r4 callback, r5 argument.
        dmaend:
            mov.l =0xA05F6900,r1
            mov.l =0x4000,r0
            mov.l r0,@r1
            tst r4,r4
            bt den1
            mov r4,r1
            jmp @r1
            mov r5,r4
        den1:
            rts
            mov #0,r0
        .pool

        ; Books a finished transfer. Changes R0, R1, R6 and R7.
        settle:
            stc sr,r7
            mov r7,r0
            or #0xF0,r0
            ldc r0,sr
            mov.l @(4,r2),r0
            tst r0,r0
            bt set1
            mov.l =0xA05F7418,r1
            mov.l @r1,r0
            tst #1,r0
            bf set1
            mov #0,r0
            mov.l r0,@(4,r2)
            mov.l @(8,r2),r6
            mov.l r6,@(24,r3)
            mov.l @r2,r0
            sub r6,r0
            mov.l r0,@r2
        set1:
            ldc r7,sr
            rts
            nop

        ; r4 number, r5 address and size: the next part of a DMA stream.
        dmarequest:
            sts.l pr,@-r15
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf refuse
            mov.l @(12,r3),r0
            cmp/eq #3,r0
            bf refuse
            bsr settle
            nop
            mov.l @(4,r2),r0
            tst r0,r0
            bf refuse
            mov.l @(4,r5),r1
            tst r1,r1
            bt refuse
            mov.l @r2,r0
            cmp/hi r0,r1
            bt refuse
            mov.l r1,@(8,r2)
            mov.l @r5,r4
            mov r1,r5
            bsr transfer
            nop
            mov #1,r0
            mov.l r0,@(4,r2)
            lds.l @r15+,pr
            rts
            mov #0,r0
        refuse:
            lds.l @r15+,pr
            rts
            mov #-1,r0

        ; r4 number, r5 a word: what the running transfer has done (returns 1), or what is left of
        ; the stream (returns 0).
        dmacheck:
            sts.l pr,@-r15
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf refuse
            mov.l @(12,r3),r0
            cmp/eq #3,r0
            bf refuse
            bsr settle
            nop
            lds.l @r15+,pr
            mov.l @(4,r2),r0
            tst r0,r0
            bt dch1
            mov.l =0xA05F74F8,r1
            mov.l @r1,r0
            mov.l r0,@r5
            rts
            mov #1,r0
        dch1:
            mov.l @r2,r0
            mov.l r0,@r5
            rts
            mov #0,r0

        ; r4 system memory, r5 bytes: starts the drive's DMA. Changes R0, R1 and R4.
        transfer:
            mov.l =0xA05F7400,r1
            mov.l =0x1FFFFFE0,r0
            and r0,r4
            mov.l r4,@(4,r1)
            mov.l r5,@(8,r1)
            mov #1,r0
            mov.l r0,@(12,r1)
            mov.l r0,@(20,r1)
            rts
            mov.l r0,@(24,r1)

        ; r4 number, r5 address and size: the next part of a stream the server copies.
        piorequest:
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf no
            mov.l @(12,r3),r0
            cmp/eq #3,r0
            bf no
            mov.l @(4,r2),r0
            tst r0,r0
            bf no
            mov.l @(4,r5),r1
            tst r1,r1
            bt no
            mov.l @r2,r0
            cmp/hi r0,r1
            bt no
            mov.l r1,@(8,r2)
            mov.l @r5,r0
            mov.l r0,@(12,r2)
            mov #1,r0
            mov.l r0,@(4,r2)
            rts
            mov #0,r0
        piocheck:
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf no
            mov.l @(12,r3),r0
            cmp/eq #3,r0
            bf no
            mov.l @(4,r2),r0
            tst r0,r0
            bt pch1
            mov #0,r1
            mov.l r1,@r5
            rts
            mov #1,r0
        pch1:
            mov.l @r2,r1
            mov.l r1,@r5
            rts
            mov #0,r0
        no:
            rts
            mov #-1,r0

        ; r4 number.
        abort:
            mov.l @(8,r3),r0
            cmp/eq r4,r0
            bf no
            mov.l @(12,r3),r0
            cmp/eq #1,r0
            bt abo1
            cmp/eq #3,r0
            bf no
        abo1:
            mov #1,r0
            mov.l r0,@(60,r3)
            rts
            mov #0,r0

        ; r4: 0 to set or 1 to read, then the three words of the sector mode.
        sectormode:
            mov.l @r4,r0
            tst r0,r0
            bt mod1
            mov.l @(32,r2),r0
            mov.l r0,@(4,r4)
            mov.l @(36,r2),r0
            mov.l r0,@(8,r4)
            mov.l @(40,r2),r0
            mov.l r0,@(12,r4)
            rts
            mov #0,r0
        mod1:
            mov.l @(4,r4),r0
            mov.l r0,@(32,r2)
            mov.l @(8,r4),r0
            mov.l r0,@(36,r2)
            mov.l @(12,r4),r0
            mov.l r0,@(40,r2)
            rts
            mov #0,r0

        callback:
            mov.l r4,@(20,r2)
            mov.l r5,@(24,r2)
            rts
            mov #0,r0
        .pool

        ; Runs the request up to its next wait.
        server:
            mov.l @(52,r3),r0
            tst r0,r0
            bt ser1
            tas.b @r3
            bf ser1
            sts.l pr,@-r15
            mov.l r14,@-r15
            mov.l r13,@-r15
            mov.l r12,@-r15
            mov.l r11,@-r15
            mov.l r10,@-r15
            mov.l r9,@-r15
            mov.l r8,@-r15
            mov.l r15,@(56,r3)
            mov.l @(52,r3),r15
            bra resume
            nop
        ser1:
            rts
            mov #0,r0

        ; Back to the program; returns when the server runs again.
        yield:
            sts.l pr,@-r15
            mov.l r14,@-r15
            mov.l r13,@-r15
            mov.l r12,@-r15
            mov.l r11,@-r15
            mov.l r10,@-r15
            mov.l r9,@-r15
            mov.l r8,@-r15
            mov.l r15,@(52,r8)
        leave:
            mov r8,r3
            mov.l @(56,r3),r15
            mov.l @r15+,r8
            mov.l @r15+,r9
            mov.l @r15+,r10
            mov.l @r15+,r11
            mov.l @r15+,r12
            mov.l @r15+,r13
            mov.l @r15+,r14
            lds.l @r15+,pr
            mov #0,r0
            rts
            mov.l r0,@r3
        resume:
            mov.l @(60,r3),r0
            tst r0,r0
            bf res1
            mov.l @r15+,r8
            mov.l @r15+,r9
            mov.l @r15+,r10
            mov.l @r15+,r11
            mov.l @r15+,r12
            mov.l @r15+,r13
            mov.l @r15+,r14
            lds.l @r15+,pr
            rts
            nop
        res1:
            mov #0,r0
            mov.l r0,@(60,r3)
            mov.l =stack,r15
            bsr registers
            nop
        ; A request the program gave up: the drive finishes what it is doing.
        abandoned:
            mov.l =0xA05F7418,r1
            mov.l @r1,r1
            mov.l @r11,r0
            and #0x80,r0
            or r1,r0
            tst r0,r0
            bt aba1
            bsr yield
            nop
            bra abandoned
            nop
        aba1:
            mov.l @(28,r9),r0
            mov #0,r0
            mov.l r0,@(16,r8)
            mov.l r0,@(20,r8)
            mov.l r0,@(24,r8)
            bra done
            nop

        ; The registers a request works with: R9 drive, R10 second block, R11 the drive's status
        ; without acknowledging its interrupt, R12 external interrupts.
        registers:
            mov.l =request,r8
            mov r8,r10
            add #64,r10
            mov.l =0xA05F7080,r9
            mov r9,r11
            add #-0x68,r11
            mov.l =0xA05F6904,r12
            rts
            nop

        begin:
            bsr registers
            nop
            mov #1,r0
            mov.l r0,@(28,r8)
            mov.l @(32,r8),r0
            add #-16,r0
            mov #25,r1
            cmp/hs r1,r0
            bt invalid
            shll2 r0
            mov.l =commands,r1
            mov.l @(r0,r1),r1
            jmp @r1
            nop
        .pool
        commands:
            .word pioread           ; 16
            .word dmaread
            .word tracks
            .word contents
            .word play              ; 20
            .word playsectors
            .word pause
            .word release
            .word start             ; 24
            .word invalid
            .word invalid
            .word seek
            .word dmastream         ; 28
            .word nothing
            .word getmode
            .word setmode
            .word scan              ; 32
            .word stop
            .word subcode
            .word session
            .word status            ; 36
            .word piostream
            .word dmastream
            .word piostream
            .word version           ; 40

        ; Results: an instant command, a complete one, a wrong one, one the drive refused.
        nothing:
            mov.l =0x80,r0
            bra don1
            nop
        done:
            mov #0,r0
        don1:
            mov.l r0,@(28,r8)
            mov #2,r0
        finish:
            mov #0,r1
            mov.l r1,@(52,r8)
            mov.l r0,@(12,r8)
            bra leave
            nop
        invalid:
            mov #5,r0
            mov.l r0,@(16,r8)
            mov.l =0x80,r0
            mov.l r0,@(28,r8)
            bra finish
            mov #-1,r0
        refused:
            bsr sense
            nop
            mov #0,r0
            mov.l r0,@(28,r8)
            bra finish
            mov #-1,r0

        ; Asks the drive what failed: the sense key and code become the first results.
        sense:
            sts.l pr,@-r15
            bsr packet
            nop
            mov #0x13,r0
            mov.b r0,@r14
            mov #10,r0
            mov.b r0,@(4,r14)
            mov #0,r4
            bsr command
            mov #10,r5
            mov r10,r4
            bsr receive
            add #56,r4
            mov r10,r1
            add #56,r1
            mov.b @(2,r1),r0
            and #15,r0
            mov.l r0,@(16,r8)
            mov.b @(8,r1),r0
            extu.b r0,r0
            mov.l r0,@(20,r8)
            lds.l @r15+,pr
            rts
            nop

        ; An empty packet, at R14.
        packet:
            mov r10,r14
            add #44,r14
            mov #0,r0
            mov.l r0,@r14
            mov.l r0,@(4,r14)
            rts
            mov.l r0,@(8,r14)

        ; r4 into the three bytes at r1, high byte first.
        three:
            mov r4,r0
            mov.b r0,@(2,r1)
            shlr8 r0
            mov.b r0,@(1,r1)
            shlr8 r0
            rts
            mov.b r0,@r1

        ; Sends the packet: r4 features (1: DMA), r5 the size of a data block.
        command:
            sts.l pr,@-r15
            mov.l r4,@-r15
            bra com2
            mov.l r5,@-r15
        com1:
            bsr yield
            nop
        com2:
            mov.l @r11,r0
            tst #0x80,r0
            bf com1
            tst #8,r0
            bt com3
            mov #0,r0               ; data nobody wants any more
            mov.l r0,@(28,r9)
            mov.l @(28,r9),r0
            bra com2
            nop
        com3:
            mov #0,r0
            mov.l r0,@(24,r8)
            mov.l @r15+,r0
            mov.l r0,@(16,r9)
            shlr8 r0
            mov.l r0,@(20,r9)
            mov.l @r15+,r0
            mov.l r0,@(4,r9)
            mov.l =0xA0,r0
            mov.l r0,@(28,r9)
        com4:
            mov.l @r11,r0
            tst #8,r0
            bt com4
            mov r10,r1
            add #44,r1
            mov #6,r2
        com5:
            mov.w @r1+,r0
            dt r2
            bf/s com5
            mov.w r0,@r9
            lds.l @r15+,pr
            rts
            nop

        ; Waits for the drive's interrupt and acknowledges it: its status in R0, T clear on an error.
        answer:
            sts.l pr,@-r15
            bra ans2
            nop
        ans1:
            bsr yield
            nop
        ans2:
            mov.l @r12,r0
            tst #1,r0
            bt ans1
            mov.l @(28,r9),r0
            lds.l @r15+,pr
            rts
            tst #1,r0

        ; Copies all the data of the command to r4. T clear on an error.
        receive:
            sts.l pr,@-r15
            mov.l r13,@-r15
            mov r4,r13
        rec1:
            bsr answer
            nop
            bf rec3
            tst #8,r0
            bt rec3
            bsr block
            nop
            mov.l @(24,r8),r0
            add r1,r0
            mov.l r0,@(24,r8)
            shlr r1
        rec2:
            mov.w @r9,r0
            mov.w r0,@r13
            dt r1
            bf/s rec2
            add #2,r13
            bra rec1
            nop
        rec3:
            mov.l @r15+,r13
            lds.l @r15+,pr
            rts
            tst #1,r0

        ; The size of the drive's data block, in R1.
        block:
            mov.l @(20,r9),r0
            extu.b r0,r1
            shll8 r1
            mov.l @(16,r9),r0
            extu.b r0,r0
            rts
            or r0,r1
        .pool

        ; The packet of a read: parameters are the first sector, the count and (the fourth) the
        ; sector the next read will want.
        read:
            sts.l pr,@-r15
            bsr packet
            nop
            mov.l @(32,r10),r0
            mov.l @(36,r10),r1
            or r1,r0
            shlr8 r0
            mov.b r0,@(1,r14)
            mov.l @(36,r8),r4
            mov r14,r1
            bsr three
            add #2,r1
            mov.l @(48,r8),r4
            tst r4,r4
            bf rea1
            mov #0x30,r0
            mov.b r0,@r14
            mov.l @(40,r8),r4
            bra rea2
            nop
        rea1:
            mov #0x31,r0
            mov.b r0,@r14
            mov.l @(40,r8),r0
            mov.b r0,@(7,r14)
            shlr8 r0
            mov.b r0,@(6,r14)
        rea2:
            mov r14,r1
            bsr three
            add #8,r1
            lds.l @r15+,pr
            rts
            nop

        ; Bytes the read asks for, in R0.
        bytes:
            mov.l @(40,r8),r0
            mov.l @(40,r10),r1
            mul.l r0,r1
            rts
            sts macl,r0

        pioread:
            mov.l @(40,r8),r0
            tst r0,r0
            bt complete
            bsr read
            nop
            mov.l =0x2000,r5
            bsr command
            mov #0,r4
            mov.l @(44,r8),r4
        fetch:
            bsr receive
            nop
            bf failed
        complete:
            bra done
            nop
        failed:
            bra refused
            nop

        dmaread:
            bsr bytes
            nop
            tst r0,r0
            bt complete
            mov r0,r13
            bsr read
            nop
            mov.l =0x2000,r5
            bsr command
            mov #1,r4
            mov.l @(44,r8),r4
            mov.l =transfer,r1
            jsr @r1
            mov r13,r5
            bsr answer
            nop
            bf dre1
            bra done
            mov.l r13,@(24,r8)
        dre1:
            mov.l =0xA05F7414,r1
            mov #0,r0
            bra refused
            mov.l r0,@r1

        ; The program names the memory for each part of the data (dmarequest).
        dmastream:
            mov.l @(44,r8),r0
            mov.l r0,@(48,r8)
            bsr bytes
            nop
            tst r0,r0
            bt complete
            mov.l r0,@r10
            bsr read
            nop
            mov.l =0x2000,r5
            bsr command
            mov #1,r4
            mov #3,r0
            mov.l r0,@(12,r8)
        dst1:
            mov r8,r3
            mov.l =settle,r1
            jsr @r1
            mov r10,r2
            mov.l @r12,r0
            tst #1,r0
            bf dst2
            bsr yield
            nop
            bra dst1
            nop
        dst2:
            bsr answer
            nop
            bf dre1
            bra done
            nop

        ; The same for data the server copies (piorequest).
        piostream:
            mov.l @(44,r8),r0
            mov.l r0,@(48,r8)
            bsr bytes
            nop
            tst r0,r0
            bt complete
            mov.l r0,@r10
            bsr read
            nop
            mov.l =0x2000,r5
            bsr command
            mov #0,r4
            mov #3,r0
            mov.l r0,@(12,r8)
        pst1:
            mov.l @(4,r10),r0
            tst r0,r0
            bf pst2
            bsr yield
            nop
            bra pst1
            nop
        pst2:
            mov.l @(8,r10),r13
            mov.l @(12,r10),r14
        pst3:
            mov.l @(16,r10),r0
            tst r0,r0
            bf pst4
            bsr answer
            nop
            bf failed
            bsr block
            nop
            mov.l r1,@(16,r10)
        pst4:
            mov.w @r9,r0
            mov.w r0,@r14
            add #2,r14
            mov.l @(16,r10),r0
            add #-2,r0
            mov.l r0,@(16,r10)
            add #-2,r13
            cmp/pl r13
            bt pst3
            mov.l @(8,r10),r1
            mov.l r1,@(24,r8)
            mov.l @r10,r0
            sub r1,r0
            mov.l r0,@r10
            mov #0,r1
            mov.l r1,@(4,r10)
            mov.l @(20,r10),r1
            tst r1,r1
            bt pst5
            jsr @r1
            mov.l @(24,r10),r4
        pst5:
            mov.l @r10,r0
            tst r0,r0
            bf pst1
            bsr answer
            nop
            bra done
            nop
        .pool

        ; Readies the drive and reads the disc's tables of contents.
        start:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0,r4
            mov.l =command,r1
            jsr @r1
            mov #0,r5
            mov.l =answer,r1
            jsr @r1
            nop
            bt sta1
            mov.l =sense,r1
            jsr @r1
            nop
            mov.l @(16,r8),r0
            cmp/eq #6,r0            ; a new disc: once more
            bt start
            mov #0,r0
            mov.l r0,@(28,r8)
            mov.l =finish,r1
            jmp @r1
            mov #-1,r0
        sta1:
            mov #0,r0
            mov.l r0,@(16,r8)
            mov.l r0,@(20,r8)
            mov.l =lowcontents,r4
            bsr table
            mov #0,r5
            mov.l =highcontents,r4
            bsr table
            mov #1,r5
            mov.l =nothing,r1
            jmp @r1
            nop

        ; r5: area 0 or 1, to r4.
        table:
            sts.l pr,@-r15
            mov.l r5,@-r15
            mov.l r4,@-r15
            mov r4,r1               ; no tracks
            mov #102,r2
            mov #-1,r0
        tab1:
            mov.l r0,@r1
            dt r2
            bf/s tab1
            add #4,r1
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x14,r0
            mov.b r0,@r14
            mov.l @(4,r15),r0
            mov.b r0,@(1,r14)
            mov #1,r0
            mov.b r0,@(3,r14)
            mov #-0x68,r0
            mov.b r0,@(4,r14)
            mov.l =408,r5
            mov.l =command,r1
            jsr @r1
            mov #0,r4
            mov.l =receive,r1
            jsr @r1
            mov.l @r15+,r4
            bt tab2
            mov.l =sense,r1
            jsr @r1
            nop
            mov #0,r0
            mov.l r0,@(16,r8)
            mov.l r0,@(20,r8)
        tab2:
            add #4,r15
            lds.l @r15+,pr
            rts
            nop

        ; Parameters: area, 408 bytes.
        contents:
            mov.l =lowcontents,r4
            mov.l @(36,r8),r0
            tst r0,r0
            bt con1
            mov.l =highcontents,r4
        con1:
            mov.l =404,r0
            mov.l @(r0,r4),r0
            cmp/eq #-1,r0
            bt con3
            mov.l @(40,r8),r5
            mov #102,r2
        con2:
            mov.l @r4+,r0
            swap.b r0,r0
            swap.w r0,r0
            swap.b r0,r0
            mov.l r0,@r5
            dt r2
            bf/s con2
            add #4,r5
            mov.l =done,r1
            jmp @r1
            nop
        con3:
            mov.l =invalid,r1
            jmp @r1
            nop

        ; Parameters: area, memory for the last track's number and each track's control byte.
        tracks:
            mov.l =lowcontents,r4
            mov.l @(36,r8),r0
            tst r0,r0
            bt tra1
            mov.l =highcontents,r4
        tra1:
            mov.l =401,r0
            mov.b @(r0,r4),r2
            mov r2,r0
            cmp/eq #-1,r0
            bt con3
            mov.l @(40,r8),r5
            mov.b r2,@r5
        tra2:
            add #1,r5
            mov.b @r4,r0
            mov.b r0,@r5
            dt r2
            bf/s tra2
            add #4,r4
            mov.l =done,r1
            jmp @r1
            nop

        ; The table of contents that has the audio track r4, in R0 (0: none).
        find:
            mov #99,r1
            cmp/hi r1,r4
            bt fin2
            tst r4,r4
            bt fin2
            mov r4,r1
            shll2 r1
            add #-4,r1
            mov.l =lowcontents,r0
            mov.b @(r0,r1),r2
            mov #0x40,r5            ; data, or no track
            tst r5,r2
            bt fin1
            mov.l =highcontents,r0
            mov.b @(r0,r1),r2
            tst r5,r2
            bf fin2
        fin1:
            rts
            nop
        fin2:
            rts
            mov #0,r0

        ; The first sector of entry r1 (track - 1, 101: the end) in the table r0, in R0; -1: none.
        first:
            shll2 r1
            mov.l @(r0,r1),r0
            cmp/eq #-1,r0
            bt fir1
            swap.b r0,r0
            swap.w r0,r0
            swap.b r0,r0
            shll8 r0
            shlr8 r0
        fir1:
            rts
            nop

        ; Parameters: first and last track, repetitions. The two seconds before the track that
        ; follows are not part of the last one.
        play:
            mov.l @(36,r8),r4
            bsr find
            nop
            tst r0,r0
            bt pla2
            mov r0,r13
            mov.l @(36,r8),r1
            bsr first
            add #-1,r1
            mov.l r0,@(36,r8)
            mov.l @(40,r8),r4
            bsr find
            nop
            cmp/eq r0,r13
            bf pla2
            mov.l @(40,r8),r1
            bsr first
            nop
            cmp/eq #-1,r0
            bf pla1
            mov r13,r0
            bsr first
            mov #101,r1
        pla1:
            mov.l =-150,r1
            add r1,r0
            bra playsectors
            mov.l r0,@(40,r8)
        pla2:
            bra con3
            nop
        ; Parameters: first sector, end, repetitions.
        playsectors:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x20,r0
            mov.b r0,@r14
            mov #1,r0
            mov.b r0,@(1,r14)
            mov.l @(36,r8),r4
            mov.l =three,r2
            mov r14,r1
            jsr @r2
            add #2,r1
            mov.l @(44,r8),r0
            and #15,r0
            mov.b r0,@(6,r14)
            mov.l @(40,r8),r4
            mov.l =three,r2
            mov r14,r1
            jsr @r2
            add #8,r1
        ; Sends the packet; nothing but the drive's answer follows.
        simple:
            mov #0,r4
            mov.l =command,r1
            jsr @r1
            mov #0,r5
            mov.l =answer,r1
            jsr @r1
            nop
            bf sim1
            mov.l =done,r1
            jmp @r1
            nop
        sim1:
            mov.l =refused,r1
            jmp @r1
            nop
        .pool

        pause:
            bra short
            mov #0x04,r13
        stop:
            bra short
            mov #0x03,r13
        ; A seek command (0x21) of the kind R13.
        short:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x21,r0
            mov.b r0,@r14
            mov r13,r0
            bra simple
            mov.b r0,@(1,r14)
        release:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x20,r0
            mov.b r0,@r14
            mov #7,r0
            bra simple
            mov.b r0,@(1,r14)
        seek:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x21,r0
            mov.b r0,@r14
            mov #1,r0
            mov.b r0,@(1,r14)
            mov.l @(36,r8),r4
            mov.l =three,r2
            mov r14,r1
            jsr @r2
            add #2,r1
            bra simple
            nop
        scan:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x22,r0
            mov.b r0,@r14
            mov.l @(36,r8),r1
            tst r1,r1
            movt r0
            xor #1,r0
            bra simple
            mov.b r0,@(2,r14)

        ; Parameters: format, bytes, memory.
        subcode:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x40,r0
            mov.b r0,@r14
            mov.l @(36,r8),r0
            mov.b r0,@(1,r14)
            mov.l @(40,r8),r0
            mov.b r0,@(4,r14)
            shlr8 r0
            mov.b r0,@(3,r14)
            mov.l @(40,r8),r5
            mov.l =command,r1
            jsr @r1
            mov #0,r4
            mov.l =fetch,r1
            jmp @r1
            mov.l @(44,r8),r4

        ; r4 command byte, r5 bytes: a short reply, at R14. T clear on an error.
        reply:
            sts.l pr,@-r15
            mov.l r4,@-r15
            mov.l r5,@-r15
            mov.l =packet,r1
            jsr @r1
            nop
            mov.l @r15+,r5
            mov.l @r15+,r0
            mov.b r0,@r14
            mov r5,r0
            mov.b r0,@(4,r14)
            mov r13,r0
            mov.b r0,@(2,r14)
            mov.l =command,r1
            jsr @r1
            mov #0,r4
            mov r10,r14
            add #56,r14
            mov.l =receive,r1
            jsr @r1
            mov r14,r4
            lds.l @r15+,pr
            rts
            nop

        ; Parameters: session, where its first track and first sector go.
        session:
            mov.l @(36,r8),r13
            mov #0x15,r4
            bsr reply
            mov #6,r5
            bf rep1
            mov.l @(40,r8),r1
            mov.b @(2,r14),r0
            extu.b r0,r0
            mov.l r0,@r1
            mov.l @(44,r8),r2
            tst r2,r2
            bt rep2
            mov.b @(3,r14),r0
            extu.b r0,r1
            shll8 r1
            mov.b @(4,r14),r0
            extu.b r0,r0
            or r0,r1
            shll8 r1
            mov.b @(5,r14),r0
            extu.b r0,r0
            or r0,r1
            bra rep2
            mov.l r1,@r2
        rep1:
            mov.l =refused,r1
            jmp @r1
            nop
        rep2:
            mov.l =done,r1
            jmp @r1
            nop

        ; Parameters: where the state, the track, its sector and control, and the index go.
        status:
            mov #0,r13
            mov #0x10,r4
            bsr reply
            mov #10,r5
            bf rep1
            mov.b @r14,r0
            mov.l @(36,r8),r1
            bsr store
            extu.b r0,r0
            mov.b @(3,r14),r0
            mov.l @(40,r8),r1
            bsr store
            extu.b r0,r0
            mov.b @(2,r14),r0
            extu.b r0,r2
            shll8 r2
            mov.b @(5,r14),r0
            extu.b r0,r0
            or r0,r2
            shll8 r2
            mov.b @(6,r14),r0
            extu.b r0,r0
            or r0,r2
            shll8 r2
            mov.b @(7,r14),r0
            extu.b r0,r0
            or r2,r0
            bsr store
            mov.l @(44,r8),r1
            mov.b @(4,r14),r0
            mov.l @(48,r8),r1
            bsr store
            extu.b r0,r0
            bra rep2
            nop
        store:
            tst r1,r1
            bt sto1
            mov.l r0,@r1
        sto1:
            rts
            nop

        ; Parameter: four words, speed, standby time, read flags, read retries.
        getmode:
            mov #0,r13
            mov #0x11,r4
            bsr reply
            mov #10,r5
            bf rep1
            mov.l @(36,r8),r1
            mov.b @(2,r14),r0
            extu.b r0,r0
            mov.l r0,@r1
            mov.b @(4,r14),r0
            extu.b r0,r2
            shll8 r2
            mov.b @(5,r14),r0
            extu.b r0,r0
            or r2,r0
            mov.l r0,@(4,r1)
            mov.b @(6,r14),r0
            extu.b r0,r0
            mov.l r0,@(8,r1)
            mov.b @(9,r14),r0
            extu.b r0,r0
            bra rep2
            mov.l r0,@(12,r1)
        setmode:
            mov.l =packet,r1
            jsr @r1
            nop
            mov #0x12,r0
            mov.b r0,@r14
            mov #10,r0
            mov.b r0,@(4,r14)
            mov #0,r4
            mov.l =command,r1
            jsr @r1
            mov #10,r5
            mov.l =answer,r1
            jsr @r1
            nop
            bf rep1
            mov r10,r14
            add #56,r14
            mov #0,r0
            mov.l r0,@r14
            mov.l r0,@(4,r14)
            mov.l r0,@(8,r14)
            mov.l @(36,r8),r0
            mov.b r0,@(2,r14)
            mov.l @(40,r8),r0
            mov.b r0,@(5,r14)
            shlr8 r0
            mov.b r0,@(4,r14)
            mov.l @(44,r8),r0
            mov.b r0,@(6,r14)
            mov.l @(48,r8),r0
            mov.b r0,@(9,r14)
            mov #5,r2
        smo1:
            mov.w @r14+,r0
            dt r2
            bf/s smo1
            mov.w r0,@r9
            mov.l =answer,r1
            jsr @r1
            nop
            bf rep1
            mov #10,r0
            bra rep2
            mov.l r0,@(24,r8)

        ; Parameter: 28 bytes.
        version:
            mov.l @(36,r8),r1
            mov.l =versiontext,r2
            mov #28,r3
        ver1:
            mov.b @r2+,r0
            mov.b r0,@r1
            dt r3
            bf/s ver1
            add #1,r1
            mov.l =nothing,r1
            jmp @r1
            nop
        .pool
        """;
    }
}
