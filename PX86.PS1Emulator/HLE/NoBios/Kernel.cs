namespace PX86.PS1Emulator.HLE.NoBios
{
    // The part of the replacement BIOS that stays in RAM: vectors, exception handler, interrupt
    // chains, events, threads, root counters and the memory allocator. Games read, rebuild and patch
    // some of it, so the tables, the handler's first words and a few other places have fixed addresses.
    internal static class Kernel
    {
        internal const string Vectors = """
            .org 0x00
            lui k0, 0
            addiu k0, k0, ExceptionHandler
            jr k0
            .org 0x60
            .word 2, 0, 0xFF                    ; RAM size in MB
            .org 0x80
            Vector:
            lui k0, 0
            addiu k0, k0, ExceptionHandler
            jr k0
            .org 0xA0
            addiu t0, zero, DispatchA
            jr t0
            .org 0xB0
            addiu t0, zero, DispatchB
            jr t0
            .org 0xC0
            addiu t0, zero, DispatchC
            jr t0
            """;

        internal const string Dispatchers = """
            .org 0x500
            DispatchA:
            li t0, TableA
            sll t1, t1, 2
            addu t0, t0, t1
            lw t1, 0(t0)
            jr t1
            DispatchB:
            li t0, TableB
            sll t1, t1, 2
            addu t0, t0, t1
            lw t1, 0(t0)
            jr t1
            DispatchC:
            li t0, TableC
            sll t1, t1, 2
            addu t0, t0, t1
            lw t1, 0(t0)
            jr t1
            """;

        internal static string Resident => """
            ; Some games write their own version of the first 14 words, then go on at the 15th with
            ; k0 = the thread's registers, v0 = cause and at, v0, v1, ra saved.
            .org 0xC80
            ExceptionHandler:
            nop
            nop
            lw k0, 0x108(zero)
            nop
            lw k0, 0(k0)
            nop
            nop
            addiu k0, k0, 8
            sw at, 0x04(k0)
            sw v0, 0x08(k0)
            sw v1, 0x0C(k0)
            sw ra, 0x7C(k0)
            mfc0 v0, cause
            nop
            mfc0 v1, epc
            sw v0, 0x90(k0)
            sw v1, 0x80(k0)
            sw a0, 0x10(k0)
            sw a1, 0x14(k0)
            sw a2, 0x18(k0)
            sw a3, 0x1C(k0)
            sw t0, 0x20(k0)
            sw t1, 0x24(k0)
            sw t2, 0x28(k0)
            sw t3, 0x2C(k0)
            sw t4, 0x30(k0)
            ; The card library takes the address from these two words.
            .org 0xCF0
            la v0, EarlyCard
            jalr v0
            sw t5, 0x34(k0)
            sw t6, 0x38(k0)
            sw t7, 0x3C(k0)
            sw s0, 0x40(k0)
            sw s1, 0x44(k0)
            sw s2, 0x48(k0)
            sw s3, 0x4C(k0)
            sw s4, 0x50(k0)
            sw s5, 0x54(k0)
            sw s6, 0x58(k0)
            sw s7, 0x5C(k0)
            sw t8, 0x60(k0)
            sw t9, 0x64(k0)
            sw k1, 0x6C(k0)
            sw gp, 0x70(k0)
            sw sp, 0x74(k0)
            sw fp, 0x78(k0)
            mfhi v0
            mflo v1
            sw v0, 0x84(k0)
            sw v1, 0x88(k0)
            mfc0 v0, status
            sw v0, 0x8C(k0)
            li sp, ExceptionStack
            ; A geometry command an interrupt lands on has run: it must not run again.
            lw v0, 0x90(k0)
            andi v0, v0, 0x7C
            bnez v0, ExChains
            lw v1, 0x80(k0)
            lw a0, 0(v1)
            li v0, 0x25
            srl a0, a0, 25
            bne a0, v0, ExChains
            addiu v1, v1, 4
            sw v1, 0x80(k0)
            ExChains:
            lw s2, 0x100(zero)
            li s0, 0
            ExPriority:
            addu v0, s2, s0
            lw s1, 0(v0)
            ExElement:
            beqz s1, ExNextPriority
            lw v0, 8(s1)
            lw s3, 4(s1)
            beqz v0, ExNextElement
            jalr v0
            beqz v0, ExNextElement
            beqz s3, ExNextElement
            jalr s3 | move a0, v0
            ExNextElement:
            lw s1, 0(s1)
            b ExElement
            ExNextPriority:
            addiu s0, s0, 8
            slti v0, s0, 0x20
            bnez v0, ExPriority
            lw a0, exitBuffer(zero)
            li a1, 1
            LongJmp:
            lw ra, 0x00(a0)
            lw sp, 0x04(a0)
            lw fp, 0x08(a0)
            lw s0, 0x0C(a0)
            lw s1, 0x10(a0)
            lw s2, 0x14(a0)
            lw s3, 0x18(a0)
            lw s4, 0x1C(a0)
            lw s5, 0x20(a0)
            lw s6, 0x24(a0)
            lw s7, 0x28(a0)
            lw gp, 0x2C(a0)
            jr ra | move v0, a1

            ReturnFromException:
            lw k0, 0x108(zero)
            nop
            lw k0, 0(k0)
            nop
            addiu k0, k0, 8
            lw v0, 0x84(k0)
            lw v1, 0x88(k0)
            mthi v0
            mtlo v1
            lw v0, 0x8C(k0)
            mtc0 v0, status
            lw at, 0x04(k0)
            lw v0, 0x08(k0)
            lw v1, 0x0C(k0)
            lw a0, 0x10(k0)
            lw a1, 0x14(k0)
            lw a2, 0x18(k0)
            lw a3, 0x1C(k0)
            lw t0, 0x20(k0)
            lw t1, 0x24(k0)
            lw t2, 0x28(k0)
            lw t3, 0x2C(k0)
            lw t4, 0x30(k0)
            lw t5, 0x34(k0)
            lw t6, 0x38(k0)
            lw t7, 0x3C(k0)
            lw s0, 0x40(k0)
            lw s1, 0x44(k0)
            lw s2, 0x48(k0)
            lw s3, 0x4C(k0)
            lw s4, 0x50(k0)
            lw s5, 0x54(k0)
            lw s6, 0x58(k0)
            lw s7, 0x5C(k0)
            lw t8, 0x60(k0)
            lw t9, 0x64(k0)
            lw k1, 0x6C(k0)
            lw gp, 0x70(k0)
            lw sp, 0x74(k0)
            lw fp, 0x78(k0)
            lw ra, 0x7C(k0)
            lw k0, 0x80(k0)
            nop
            jr k0 | rfe

            ; The card library replaces the five words at +0x28 with a jump to its own code, which
            ; relies on v1 and comes back at +0x3C or returns.
            EarlyCard:
            lw v0, cardActive(zero)
            nop
            beqz v0, EarlyDone | lui v1, 0x1F80
            lw v0, 0x1070(v1)
            nop
            andi v0, v0, 0x80
            beqz v0, EarlyDone
            nop
            lw v0, 0x1074(v1)
            nop
            andi v0, v0, 0x80
            beqz v0, EarlyDone
            EarlyDone:
            jr ra

            ;---------------------------------------------------------------- Interrupt chains
            ; (priority, element {next, second function, first function})
            SysEnqIntRP:
            lw t0, 0x100(zero)
            sll a0, a0, 3
            addu t0, t0, a0
            lw v0, 0(t0)
            sw a1, 0(t0)
            sw v0, 0(a1)
            jr ra | li v0, 0

            SysDeqIntRP:
            lw t0, 0x100(zero)
            sll a0, a0, 3
            addu t0, t0, a0
            Dequeue1:
            lw v0, 0(t0)
            beqz v0, Dequeue9
            beq v0, a1, Dequeue8
            b Dequeue1 | move t0, v0
            Dequeue8:
            lw t1, 0(a1)
            sw t1, 0(t0)
            Dequeue9:
            jr ra

            HookEntryInt:
            lw v0, exitBuffer(zero)
            jr ra | sw a0, exitBuffer(zero)

            ResetEntryInt:
            li v0, ExitBuffer
            jr ra | sw v0, exitBuffer(zero)

            ;---------------------------------------------------------------- System calls, other exceptions
            SystemCall:
            lw v1, 0x108(zero)
            nop
            lw v1, 0(v1)
            nop
            lw v0, 0x98(v1)
            li t0, 0x20
            andi v0, v0, 0x7C
            beqz v0, SystemNone
            bne v0, t0, SystemUnresolved
            lw t1, 0x88(v1)
            lw a0, 0x18(v1)
            addiu t1, t1, 4
            sw t1, 0x88(v1)
            lw t2, 0x94(v1)
            beqz a0, SystemReturn
            li t0, 1
            beq a0, t0, SystemEnter
            li t0, 2
            beq a0, t0, SystemExit
            li t0, 3
            beq a0, t0, SystemThread
            la a0, 0xF0000010
            call DeliverEvent | li a1, 0x4000
            SystemReturn:
            j ReturnFromException
            SystemEnter:
            andi t3, t2, 0x404
            xori t3, t3, 0x404
            sltiu v0, t3, 1
            sw v0, 0x10(v1)
            li t0, -0x405
            and t2, t2, t0
            j ReturnFromException | sw t2, 0x94(v1)
            SystemExit:
            ori t2, t2, 0x404
            j ReturnFromException | sw t2, 0x94(v1)
            SystemThread:
            lw t0, 0x1C(v1)
            lw t1, 0x108(zero)
            li v0, 1
            sw v0, 0x10(v1)
            j ReturnFromException | sw t0, 0(t1)
            SystemNone:
            jr ra | li v0, 0
            SystemUnresolved:
            la a0, 0xF0000010
            call DeliverEvent | li a1, 0x1000
            lw v0, TableA+0x100(zero)
            jr v0

            InitException:
            li a1, SystemElement
            la v0, SystemCall
            sw v0, 8(a1)
            j SysEnqIntRP | sw zero, 4(a1)

            InstallExceptionHandlers:
            la t0, Vector
            lw t1, 0(t0)
            lw t2, 4(t0)
            lw t3, 8(t0)
            sw t1, 0(zero)
            sw t2, 4(zero)
            sw t3, 8(zero)
            jr ra | sw zero, 12(zero)

            ;---------------------------------------------------------------- Interrupts nobody took
            InitDefInt:
            li a1, DefaultElement
            la v0, DefaultInterrupt
            sw v0, 8(a1)
            j SysEnqIntRP | sw zero, 4(a1)

            DefaultInterrupt:
            enter 2
            lui v1, 0x1F80
            lw s0, 0x1070(v1)
            lw v0, 0x1074(v1)
            li s1, 0
            and s0, s0, v0
            Default1:
            beqz s0, Default9
            andi v0, s0, 1
            beqz v0, Default2
            la v0, InterruptClasses
            addu v0, v0, s1
            lbu a0, 0(v0)
            lui v1, 0xF000
            or a0, a0, v1
            call DeliverEvent | li a1, 0x1000
            sll v0, s1, 2
            lw v0, interruptAck(v0)
            beqz v0, Default2
            li v0, 1
            sllv v0, v0, s1
            nor v0, v0, zero
            lui v1, 0x1F80
            sw v0, 0x1070(v1)
            Default2:
            srl s0, s0, 1
            b Default1 | addiu s1, s1, 1
            Default9:
            li v0, 0
            leave 2
            InterruptClasses:
            .word 0x04030201, 0x08060605, 0x000A090B, 0

            SetIrqAutoAck:
            sll a0, a0, 2
            sw a1, interruptAck(a0)
            jr ra | li v0, 0

            ;---------------------------------------------------------------- Events
            OpenEvent:
            lw t0, 0x120(zero)
            lw t1, 0x124(zero)
            li v0, 0
            addu t1, t1, t0
            Open1:
            sltu t2, t0, t1
            beqz t2, Open8
            lw t2, 4(t0)
            beqz t2, Open7
            addiu t0, t0, 0x1C
            b Open1 | addiu v0, v0, 1
            Open7:
            li t2, 0x1000
            sw a0, 0x00(t0)
            sw t2, 0x04(t0)
            sw a1, 0x08(t0)
            sw a2, 0x0C(t0)
            sw a3, 0x10(t0)
            lui t2, 0xF100
            jr ra | or v0, v0, t2
            Open8:
            jr ra | li v0, -1

            ; a0 = event, v1 = its block
            EventBlock:
            lw v1, 0x120(zero)
            andi t0, a0, 0xFFFF
            sll t1, t0, 5
            sll t0, t0, 2
            subu t1, t1, t0
            jr t9 | addu v1, v1, t1

            CloseEvent:
            la t9, Close1
            j EventBlock
            Close1:
            sw zero, 4(v1)
            jr ra | li v0, 1

            EnableEvent:
            la t9, Enable1
            j EventBlock
            Enable1:
            lw t0, 4(v1)
            li t1, 0x2000
            beqz t0, Enable2
            sw t1, 4(v1)
            Enable2:
            jr ra | li v0, 1

            DisableEvent:
            la t9, Disable1
            j EventBlock
            Disable1:
            lw t0, 4(v1)
            li t1, 0x1000
            beqz t0, Disable2
            sw t1, 4(v1)
            Disable2:
            jr ra | li v0, 1

            TestEvent:
            la t9, Test1
            j EventBlock
            Test1:
            lw t0, 4(v1)
            li t1, 0x4000
            bne t0, t1, Test2
            li t1, 0x2000
            sw t1, 4(v1)
            jr ra | li v0, 1
            Test2:
            jr ra | li v0, 0

            WaitEvent:
            la t9, Wait1
            j EventBlock
            Wait1:
            lw t0, 4(v1)
            li t1, 0x4000
            beq t0, t1, Wait2
            li t1, 0x2000
            beq t0, t1, Wait1
            jr ra | li v0, 0
            Wait2:
            li t1, 0x2000
            sw t1, 4(v1)
            jr ra | li v0, 1

            DeliverEvent:
            enter 4
            move s0, a0
            move s1, a1
            lw s2, 0x120(zero)
            lw s3, 0x124(zero)
            addu s3, s3, s2
            Deliver1:
            sltu v0, s2, s3
            beqz v0, Deliver9
            lw v0, 4(s2)
            li v1, 0x2000
            bne v0, v1, Deliver8
            lw v0, 0(s2)
            lw v1, 8(s2)
            bne v0, s0, Deliver8
            bne v1, s1, Deliver8
            lw v0, 12(s2)
            li v1, 0x1000
            beq v0, v1, Deliver3
            li v1, 0x2000
            bne v0, v1, Deliver8
            li v0, 0x4000
            b Deliver8 | sw v0, 4(s2)
            Deliver3:
            lw v0, 0x10(s2)
            beqz v0, Deliver8
            jalr v0
            Deliver8:
            b Deliver1 | addiu s2, s2, 0x1C
            Deliver9:
            leave 4

            UnDeliverEvent:
            lw t0, 0x120(zero)
            lw t1, 0x124(zero)
            addu t1, t1, t0
            Undeliver1:
            sltu v0, t0, t1
            beqz v0, Undeliver9
            lw v0, 4(t0)
            li v1, 0x4000
            bne v0, v1, Undeliver8
            lw v0, 0(t0)
            lw v1, 8(t0)
            bne v0, a0, Undeliver8
            bne v1, a1, Undeliver8
            li v0, 0x2000
            sw v0, 4(t0)
            Undeliver8:
            b Undeliver1 | addiu t0, t0, 0x1C
            Undeliver9:
            jr ra

            FreeEventSlot:
            lw t0, 0x120(zero)
            lw t1, 0x124(zero)
            li v0, 0
            addu t1, t1, t0
            FreeEvent1:
            sltu t2, t0, t1
            beqz t2, FreeEvent8
            lw t2, 4(t0)
            beqz t2, FreeEvent9
            addiu t0, t0, 0x1C
            b FreeEvent1 | addiu v0, v0, 1
            FreeEvent8:
            li v0, -1
            FreeEvent9:
            jr ra

            ;---------------------------------------------------------------- Threads
            FreeThreadSlot:
            lw t0, 0x110(zero)
            lw t1, 0x114(zero)
            li v0, 0
            addu t1, t1, t0
            li t3, 0x1000
            FreeThread1:
            sltu t2, t0, t1
            beqz t2, FreeThread8
            lw t2, 0(t0)
            beq t2, t3, FreeThread9
            addiu t0, t0, 0xC0
            b FreeThread1 | addiu v0, v0, 1
            FreeThread8:
            li v0, -1
            FreeThread9:
            jr ra

            OpenThread:
            enter 0
            call FreeThreadSlot
            bltz v0, OpenThread9
            li t1, 0x4000
            sw t1, 0x00(t0)
            sw a0, 0x88(t0)
            sw a1, 0x7C(t0)
            sw a1, 0x80(t0)
            sw a2, 0x78(t0)
            lui t1, 0xFF00
            or v0, v0, t1
            OpenThread9:
            leave 0

            CloseThread:
            andi a0, a0, 0xFFFF
            sll t0, a0, 7
            sll t1, a0, 6
            addu t0, t0, t1
            lw t1, 0x110(zero)
            li v0, 0x1000
            addu t0, t0, t1
            sw v0, 0(t0)
            jr ra | li v0, 1

            ChangeThread:
            andi a0, a0, 0xFFFF
            sll t0, a0, 7
            sll t1, a0, 6
            addu t0, t0, t1
            lw t1, 0x110(zero)
            li a0, 3
            addu a1, t0, t1
            syscall 0
            jr ra

            ;---------------------------------------------------------------- Root counters (3 = vertical blank)
            """ + string.Concat(Enumerable.Range(0, 4).Select(counter => $"""

            CounterCheck{counter}:
            enter 0
            lui v1, 0x1F80
            lw v0, 0x1070(v1)
            lw v1, 0x1074(v1)
            and v0, v0, v1
            andi v0, v0, {(counter == 3 ? 1 : 0x10 << counter)}
            beqz v0, CounterNone{counter}
            la a0, {0xF2000000u + (uint)counter}
            call DeliverEvent | li a1, 2
            li v0, 1
            CounterNone{counter}:
            leave 0
            CounterTaken{counter}:
            lw v0, counterAck+{counter * 4}(zero)
            beqz v0, CounterKept{counter}
            li v0, {~(counter == 3 ? 1 : 0x10 << counter)}
            lui v1, 0x1F80
            sw v0, 0x1070(v1)
            CounterKept{counter}:
            jr ra

            """)) + """

            InitRCnt:
            enter 2
            move s0, a0
            lui v1, 0x1F80
            sw zero, 0x1104(v1)
            sw zero, 0x1114(v1)
            sw zero, 0x1124(v1)
            li s1, 0
            InitRCnt1:
            sll v0, s1, 2
            li v1, 1
            sw v1, counterAck(v0)
            sll v0, s1, 3
            la v1, CounterFunctions
            addu v1, v1, v0
            lw t0, 0(v1)
            lw t1, 4(v1)
            sll v0, s1, 4
            addiu a1, v0, CounterElements
            sw t0, 8(a1)
            sw t1, 4(a1)
            call SysEnqIntRP | move a0, s0
            addiu s1, s1, 1
            slti v0, s1, 4
            bnez v0, InitRCnt1
            leave 2
            CounterFunctions:
            .word CounterCheck0, CounterTaken0, CounterCheck1, CounterTaken1
            .word CounterCheck2, CounterTaken2, CounterCheck3, CounterTaken3

            ChangeClearRCnt:
            sll a0, a0, 2
            lw v0, counterAck(a0)
            jr ra | sw a1, counterAck(a0)

            SetRCnt:
            andi a0, a0, 0xFFFF
            sltiu v0, a0, 3
            beqz v0, SetRCnt9
            li t0, 0x48
            andi t1, a2, 0x1000
            srl t1, t1, 8
            or t0, t0, t1
            andi t1, a2, 0x10
            srl t1, t1, 4
            or t0, t0, t1
            andi t1, a2, 1
            xori t1, t1, 1
            sll t1, t1, 8
            or t0, t0, t1
            sll a0, a0, 4
            lui v1, 0x1F80
            addu v1, v1, a0
            sh zero, 0x1104(v1)
            sh a1, 0x1108(v1)
            sh t0, 0x1104(v1)
            SetRCnt9:
            jr ra

            GetRCnt:
            andi a0, a0, 0xFFFF
            sltiu v0, a0, 3
            beqz v0, GetRCnt9
            sll a0, a0, 4
            lui v1, 0x1F80
            addu v1, v1, a0
            lhu v0, 0x1100(v1)
            GetRCnt9:
            jr ra

            ResetRCnt:
            andi a0, a0, 0xFFFF
            sltiu v0, a0, 3
            beqz v0, ResetRCnt9
            sll a0, a0, 4
            lui v1, 0x1F80
            addu v1, v1, a0
            sh zero, 0x1100(v1)
            ResetRCnt9:
            jr ra

            ; v1 = the counter's interrupt bit
            CounterBit:
            andi a0, a0, 0xFFFF
            li v1, 1
            li t0, 3
            beq a0, t0, CounterBit9
            sll v1, v1, 4
            sllv v1, v1, a0
            CounterBit9:
            jr t9 | andi v1, v1, 0x71

            StartRCnt:
            la t9, StartRCnt1
            j CounterBit
            StartRCnt1:
            lui t1, 0x1F80
            lw t0, 0x1074(t1)
            slti v0, a0, 3
            or t0, t0, v1
            jr ra | sw t0, 0x1074(t1)

            StopRCnt:
            la t9, StopRCnt1
            j CounterBit
            StopRCnt1:
            lui t1, 0x1F80
            lw t0, 0x1074(t1)
            nor v1, v1, zero
            and t0, t0, v1
            sw t0, 0x1074(t1)
            jr ra | li v0, 1

            ;---------------------------------------------------------------- Memory
            ; A block is a size word (bit 0: free) and its bytes; -2 ends the used part. InitHeap leaves
            ; the memory alone: some programs hand it memory they still use.
            SysInitMemory:
            sw a0, kernelHeap(zero)
            sw a0, kernelHeap+4(zero)
            addu v0, a0, a1
            sw v0, kernelHeap+8(zero)
            li v0, -2
            jr ra | sw v0, 0(a0)

            KernelAlloc:
            move a1, a0
            j HeapAlloc | li a0, kernelHeap

            UserAlloc:
            move a1, a0
            li a0, userHeap

            ; (heap {start, end, limit}, bytes): the address, or -1
            HeapAlloc:
            addiu a1, a1, 3
            srl a1, a1, 2
            sll a1, a1, 2
            lw t0, 0(a0)
            li v0, -2
            beqz t0, HeapNone
            lw t4, 4(a0)
            Heap1:
            beq t0, t4, HeapGrow
            lw t1, 0(t0)
            andi v1, t1, 1
            beqz v1, HeapNext
            addiu t1, t1, -1
            HeapMerge:
            addu t2, t0, t1
            addiu t3, t2, 4
            beq t3, t4, HeapTrim
            lw t3, 4(t2)
            andi v1, t3, 1
            beqz v1, HeapFit
            addu t1, t1, t3
            b HeapMerge | addiu t1, t1, 3
            HeapTrim:
            b HeapGrow | sw t0, 4(a0)
            HeapFit:
            sltu v1, t1, a1
            bnez v1, HeapSmall
            subu t3, t1, a1
            beqz t3, HeapTake
            addu t2, t0, a1
            addiu t3, t3, -3
            sw t3, 4(t2)
            HeapTake:
            sw a1, 0(t0)
            jr ra | addiu v0, t0, 4
            HeapSmall:
            ori v1, t1, 1
            sw v1, 0(t0)
            HeapNext:
            addu t0, t0, t1
            b Heap1 | addiu t0, t0, 4
            HeapGrow:
            addu t1, t0, a1
            sltu v1, t1, t0
            bnez v1, HeapNone
            addiu t2, t1, 8
            lw t3, 8(a0)
            nop
            sltu v1, t3, t2
            bnez v1, HeapNone
            sw a1, 0(t0)
            sw v0, 4(t1)
            addiu t1, t1, 4
            sw t1, 4(a0)
            jr ra | addiu v0, t0, 4
            HeapNone:
            jr ra | li v0, -1

            HeapFree:
            addiu v0, a0, 1
            sltiu v0, v0, 2
            bnez v0, HeapFree9
            lw v0, -4(a0)
            ori v0, v0, 1
            sw v0, -4(a0)
            HeapFree9:
            jr ra
            """;

        // Start-up and what sets the kernel up again; runs from the ROM.
        internal const string Rom = """
            .org 0xBFC00000
            b Reset
            .org 0xBFC00100
            .word 0x19951204, 3
            .ascii "PX86 replacement kernel"
            .org 0xBFC00180
            j Vector

            .org 0xBFC00200
            ; What SYSTEM.CNF asks for, filled in when the disc is started directly.
            BootConfig:
            .word 0x10, 4, 0x801FFF00

            Reset:
            la t0, Registers
            lui t1, 0x1F80
            Reset1:
            lhu t2, 0(t0)
            lw t3, 4(t0)
            beqz t2, Reset2
            addu t2, t2, t1
            sw t3, 0(t2)
            b Reset1 | addiu t0, t0, 8
            Reset2:
            mtc0 zero, status
            mtc0 zero, cause
            sw zero, 0x1810(t1)
            sw zero, 0x1814(t1)
            la sp, 0x801FFF00
            la fp, 0x801FFF00
            lui t0, 0xA000
            la t1, 0xA0010000
            Reset3:
            sw zero, 0(t0)
            addiu t0, t0, 4
            bne t0, t1, Reset3
            la t0, KernelImage
            lui t1, 0xA000
            la t2, 0xA0007200
            Reset4:
            lw t3, 0(t0)
            addiu t0, t0, 4
            sw t3, 0(t1)
            addiu t1, t1, 4
            bne t1, t2, Reset4
            call FlushCache
            la t0, BootConfig
            lw a0, 0(t0)
            lw a1, 4(t0)
            lw a2, 8(t0)
            call SetConf
            call InitFiles
            call CdInit
            li t0, 0x9099
            lui t1, 0x1F80
            sw t0, 0x10F0(t1)
            lui t0, 0x4000
            mtc0 t0, status
            lui t1, 0x1F80
            li t0, 7
            sb t0, 0x2041(t1)
            ; Reached when a program restarts the console: the disc's own way.
            BootDisc:
            li a0, 2
            syscall 0
            la a0, ConfigFile
            la a1, SECTOR
            call ReadWhole
            blez v0, BootDefault
            la t0, SECTOR
            addu t0, t0, v0
            sb zero, 0(t0)
            la a0, ConfigEvent
            call ConfigValue
            move s0, v0
            bnez v0, Boot1
            li s0, 0x10
            Boot1:
            la a0, ConfigThreads
            call ConfigValue
            move s1, v0
            bnez v0, Boot2
            li s1, 4
            Boot2:
            la a0, ConfigStack
            call ConfigValue
            move s2, v0
            bnez v0, Boot3
            la s2, 0x801FFF00
            Boot3:
            la a0, ConfigBoot
            call ConfigFind
            beqz v0, BootDefault
            la a0, PATH
            Boot4:
            lbu t0, 0(v0)
            addiu v0, v0, 1
            sltiu t1, t0, 0x21
            bnez t1, Boot5
            sb t0, 0(a0)
            b Boot4 | addiu a0, a0, 1
            Boot5:
            sb zero, 0(a0)
            move a0, s0
            move a1, s1
            move a2, s2
            call SetConf
            la a0, PATH
            move a1, s2
            li a2, 0
            call LoadExec
            BootDefault:
            la a0, DefaultFile
            la a1, 0x801FFF00
            li a2, 0
            call LoadExec
            b SystemError
            ConfigFile:
            .ascii "cdrom:\SYSTEM.CNF;1"
            DefaultFile:
            .ascii "cdrom:\PSX.EXE;1"
            ConfigBoot:
            .ascii "BOOT"
            ConfigEvent:
            .ascii "EVENT"
            ConfigThreads:
            .ascii "TCB"
            ConfigStack:
            .ascii "STACK"

            ; The text after "name =" at the start of a line of SYSTEM.CNF, or 0
            ConfigFind:
            la t0, SECTOR
            ConfigFind1:
            move t1, a0
            move t2, t0
            ConfigFind2:
            lbu t3, 0(t1)
            lbu t4, 0(t2)
            beqz t3, ConfigFind4
            addiu t1, t1, 1
            andi t4, t4, 0xDF
            beq t3, t4, ConfigFind2 | addiu t2, t2, 1
            ConfigFind3:
            lbu t4, 0(t0)
            li v0, 0
            beqz t4, ConfigFind9
            li t3, 10
            bne t4, t3, ConfigFind3 | addiu t0, t0, 1
            b ConfigFind1
            ConfigFind4:
            lbu t4, 0(t2)
            li t3, 0x20
            beq t4, t3, ConfigFind4 | addiu t2, t2, 1
            li t3, 9
            beq t4, t3, ConfigFind4
            li t3, '='
            bne t4, t3, ConfigFind3
            ConfigFind5:
            lbu t4, 0(t2)
            li t3, 0x20
            beq t4, t3, ConfigFind5 | addiu t2, t2, 1
            addiu v0, t2, -1
            ConfigFind9:
            jr ra

            ConfigValue:
            enter 0
            call ConfigFind
            beqz v0, ConfigValue9
            move a0, v0
            li a1, 0
            li a2, 16
            call StrToL
            ConfigValue9:
            leave 0

            ; Bus timing, interrupts and DMA off, SIO ready
            Registers:
            .word 0x1000, 0x1F000000, 0x1004, 0x1F802000, 0x1008, 0x0013243F, 0x100C, 0x00003022
            .word 0x1010, 0x0013243F, 0x1014, 0x200931E1, 0x1018, 0x00020943, 0x101C, 0x00070777
            .word 0x1020, 0x0000132C, 0x1060, 0x00000B88, 0x1074, 0, 0x1070, 0, 0x10F0, 0, 0x10F4, 0, 0, 0

            ;---------------------------------------------------------------- Kernel set-up
            ; Games look for the address of the settings in the first two words.
            GetConf:
            lui t0, 0xA001
            lw t1, -0x46B8(t0)
            lw t2, -0x46BC(t0)
            lw t3, -0x46C0(t0)
            sw t1, 0(a2)
            sw t2, 0(a0)
            jr ra | sw t3, 0(a1)

            ; (events, threads, stack): new tables; the CD-ROM's events and handlers come back
            SetConf:
            enter 2
            lui t0, 0xA001
            sw a2, -0x46B8(t0)
            sw a0, -0x46BC(t0)
            sw a1, -0x46C0(t0)
            mfc0 s1, status
            li v0, -0x402
            and v0, v0, s1
            mtc0 v0, status
            la a0, 0xA000E000
            call SysInitMemory | li a1, 0x2000
            li a0, 0x20
            call AllocClear
            sw v0, 0x100(zero)
            li v0, 0x20
            sw v0, 0x104(zero)
            lui t0, 0xA001
            lw v0, -0x46BC(t0)
            sll a0, v0, 5
            sll v0, v0, 2
            subu a0, a0, v0
            sw a0, 0x124(zero)
            call AllocClear
            sw v0, 0x120(zero)
            li a0, 4
            sw a0, 0x10C(zero)
            call AllocClear
            sw v0, 0x108(zero)
            lui t0, 0xA001
            lw v0, -0x46C0(t0)
            sll a0, v0, 7
            sll v0, v0, 6
            addu a0, a0, v0
            sw a0, 0x114(zero)
            call AllocClear
            sw v0, 0x110(zero)
            lw t0, 0x108(zero)
            lw t1, 0x114(zero)
            sw v0, 0(t0)
            addu t1, t1, v0
            li t2, 0x1000
            move t3, v0
            SetConf1:
            sw t2, 0(t3)
            addiu t3, t3, 0xC0
            bne t3, t1, SetConf1
            li t2, 0x4000
            sw t2, 0(v0)
            li a0, 0
            call InitException
            li a0, 3
            call InitDefInt
            li a0, 1
            call InitRCnt
            call InitExit
            lw v0, cdStarted(zero)
            beqz v0, SetConf2
            call CdAttach
            SetConf2:
            mtc0 s1, status
            leave 2

            InitExit:
            li t0, ExitBuffer
            la t1, ReturnFromException
            sw t1, 0(t0)
            li t1, ExceptionStack
            sw t1, 4(t0)
            jr ra | sw t0, exitBuffer(zero)

            AllocClear:
            enter 1
            move s0, a0
            call KernelAlloc
            move t0, v0
            addu t1, v0, s0
            AllocClear1:
            sw zero, 0(t0)
            addiu t0, t0, 4
            bne t0, t1, AllocClear1
            leave 1

            SetMem:
            li t0, 0xB88
            li t1, 8
            beq a0, t1, SetMem1
            li t1, 2
            bne a0, t1, SetMem9
            li t0, 0x888
            SetMem1:
            sw a0, 0x60(zero)
            lui t1, 0x1F80
            sw t0, 0x1060(t1)
            SetMem9:
            jr ra

            FlushCache:
            mfc0 t3, status
            lui t0, 0xFFFE
            li t1, 0x804
            mtc0 zero, status
            sw t1, 0x130(t0)
            lui t1, 1
            mtc0 t1, status
            li t2, 0x1000
            Flush1:
            addiu t2, t2, -16
            bnez t2, Flush1 | sw zero, 0(t2)
            mtc0 zero, status
            li t1, 0x800
            sw t1, 0x130(t0)
            lui t1, 1
            mtc0 t1, status
            li t2, 0x1000
            Flush2:
            addiu t2, t2, -4
            bnez t2, Flush2 | sw zero, 0(t2)
            mtc0 zero, status
            la t1, 0x1E988
            sw t1, 0x130(t0)
            mtc0 t3, status
            jr ra

            GetSystemInfo:
            beqz a0, SystemInfo0
            li v0, 1
            beq a0, v0, SystemInfo1
            li v0, 2
            beq a0, v0, SystemInfo2
            li v0, 5
            bne a0, v0, SystemInfo9
            jr ra | li v0, 0x800
            SystemInfo0:
            la v0, 0xBFC00100
            lw v0, 0(v0)
            jr ra
            SystemInfo1:
            jr ra | li v0, 3
            SystemInfo2:
            la v0, 0xBFC00108
            jr ra
            SystemInfo9:
            jr ra | li v0, 0

            Nothing:
            jr ra | li v0, 0

            SystemError:
            b SystemError

            WarmBoot:
            mtc0 zero, status
            la t0, 0xBFC00000
            jr t0

            ;---------------------------------------------------------------- Graphics
            GpuWord:
            enter 1
            move s0, a0
            call GpuSync
            lui v1, 0x1F80
            sw s0, 0x1810(v1)
            leave 1

            GpuWords:
            enter 2
            move s0, a0
            move s1, a1
            call GpuSync
            lui v1, 0x1F80
            GpuWords1:
            blez s1, GpuWords9
            lw v0, 0(s0)
            addiu s0, s0, 4
            sw v0, 0x1810(v1)
            b GpuWords1 | addiu s1, s1, -1
            GpuWords9:
            leave 2

            GpuControl:
            lui v1, 0x1F80
            jr ra | sw a0, 0x1814(v1)

            GpuStatus:
            lui v1, 0x1F80
            lw v0, 0x1814(v1)
            jr ra

            GpuList:
            enter 1
            move s0, a0
            call GpuSync
            lui v1, 0x1F80
            lw v0, 0x10F0(v1)
            ori v0, v0, 0x800
            sw v0, 0x10F0(v1)
            lui v0, 0x0400
            ori v0, v0, 2
            sw v0, 0x1814(v1)
            la v0, 0xFFFFFF
            and v0, v0, s0
            sw v0, 0x10A0(v1)
            sw zero, 0x10A4(v1)
            la v0, 0x01000401
            sw v0, 0x10A8(v1)
            leave 1

            GpuAbort:
            lui v1, 0x1F80
            lui v0, 0x0400
            sw v0, 0x1814(v1)
            li v0, 0x401
            sw v0, 0x10A8(v1)
            lui v0, 0x0100
            jr ra | sw v0, 0x1814(v1)

            ; 0, or -1 when the last transfer does not end
            GpuSync:
            lui v1, 0x1F80
            lui t0, 0x20
            GpuSync1:
            lw v0, 0x10A8(v1)
            lui t1, 0x0100
            and v0, v0, t1
            beqz v0, GpuSync2
            bnez t0, GpuSync1 | addiu t0, t0, -1
            jr ra | li v0, -1
            GpuSync2:
            lw v0, 0x1814(v1)
            lui t1, 0x1000
            and v0, v0, t1
            bnez v0, GpuSync3
            bnez t0, GpuSync2 | addiu t0, t0, -1
            jr ra | li v0, -1
            GpuSync3:
            lui v0, 0x0400
            sw v0, 0x1814(v1)
            jr ra | li v0, 0

            ; (x, y, width, height, pixels)
            GpuUpload:
            enter 5
            move s0, a0
            move s1, a1
            move s2, a2
            move s3, a3
            lw s4, 0x38(sp)
            call GpuSync
            lui v1, 0x1F80
            lui v0, 0xA000
            sw v0, 0x1810(v1)
            sll v0, s1, 16
            or v0, v0, s0
            sw v0, 0x1810(v1)
            sll v0, s3, 16
            or v0, v0, s2
            sw v0, 0x1810(v1)
            mult s2, s3
            mflo t0
            addiu t0, t0, 1
            srl t0, t0, 1
            GpuUpload1:
            blez t0, GpuUpload9
            lw v0, 0(s4)
            addiu s4, s4, 4
            sw v0, 0x1810(v1)
            b GpuUpload1 | addiu t0, t0, -1
            GpuUpload9:
            leave 5
            """;
    }
}
