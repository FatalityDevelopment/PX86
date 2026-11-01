using PX86;
using System;
using PX86.PS2Emulator.Memory;
using System.Collections.Generic;
using System.Runtime.Intrinsics;
using System.Text;
using static PX86.PS2Emulator.VU.VU0.VU0;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        public static void LOWER_B(VU0 vu0, ref VU_ICacheEntry ic) //B
        {
            // b B Imm11
            // 1-> Imm11

            if (true)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- b

        public static void LOWER_BAL(VU0 vu0, ref VU_ICacheEntry ic) //BAL
        {
            // bal BAL VI[it], Imm11
            // 2-> it,Imm11

            if (ic.L_IT != 0)
            {
                vu0.v0registers->VI[ic.L_IT] =
                    (short)(vu0.BranchDelaySlotActive
                        ? ((vu0.BranchDelaySlotTarget + 8u) >> 3)
                        : ((uint)(vu0.CurrentInstructionPosition + 16) >> 3));
            }

            uint branchTarget =
                (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;

            if (vu0.BranchDelaySlotActive)
            {
                vu0.DelayBranchPending = true;
                vu0.DelayBranchTarget = branchTarget;
            }
            else
            {
                vu0.BranchPending = true;
                vu0.BranchTarget = branchTarget;
            }
        }  //---------- bal

        public static void LOWER_IBEQ(VU0 vu0, ref VU_ICacheEntry ic) //IBEQ
        {
            // ibeq IBEQ VI[it], VI[is], Imm11
            // 3-> it,is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            short _it = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IT & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IT & 0xF]);
            if (_is == _it)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibeq

        public static void LOWER_IBNE(VU0 vu0, ref VU_ICacheEntry ic) //IBNE
        {
            // ibne IBNE VI[it], VI[is], Imm11
            // 3-> it,is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            short _it = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IT & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IT & 0xF]);
            if (_is != _it)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibne

        public static void LOWER_IBGEZ(VU0 vu0, ref VU_ICacheEntry ic) //IBGEZ
        {
            // ibgez IBGEZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            if (_is >= 0)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibgez

        public static void LOWER_IBGTZ(VU0 vu0, ref VU_ICacheEntry ic) //IBGTZ
        {
            // ibgtz IBGTZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            if (_is > 0)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibgtz

        public static void LOWER_IBLEZ(VU0 vu0, ref VU_ICacheEntry ic) //IBLEZ
        {
            // iblez IBLEZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            if (_is <= 0)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- iblez

        public static void LOWER_IBLTZ(VU0 vu0, ref VU_ICacheEntry ic) //IBLTZ
        {
            // ibltz IBLTZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu0.VIBackupCycles > 0 && vu0.VIRegNumber == (ic.L_IS & 0xF)) ? vu0.VIOldValue : vu0.v0registers->VI[ic.L_IS & 0xF]);
            if (_is < 0)
            {
                uint branchTarget = (uint)(vu0.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x0FFFu;
                if (vu0.BranchDelaySlotActive)
                {
                    vu0.DelayBranchPending = true;
                    vu0.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu0.BranchPending = true;
                    vu0.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibltz

        public static void LOWER_JALR(VU0 vu0, ref VU_ICacheEntry ic) //JALR
        {
            // jalr JALR VI[it], VI[is]
            // 2-> it,is

            uint jalrTarget =
                ((uint)(ushort)vu0.v0registers->VI[ic.L_IS & 0xF] << 3)
                & 0x0FFFu;

            if (ic.L_IT != 0)
            {
                vu0.v0registers->VI[ic.L_IT] =
                    (short)(vu0.BranchDelaySlotActive
                        ? ((vu0.BranchDelaySlotTarget + 8u) >> 3)
                        : ((uint)(vu0.CurrentInstructionPosition + 16) >> 3));
            }

            if (vu0.BranchDelaySlotActive)
            {
                vu0.DelayBranchPending = true;
                vu0.DelayBranchTarget = jalrTarget;
            }
            else
            {
                vu0.BranchPending = true;
                vu0.BranchTarget = jalrTarget;
            }
        }  //---------- jalr

        public static void LOWER_JR(VU0 vu0, ref VU_ICacheEntry ic) //JR
        {
            // jr JR VI[is]
            // 1-> is

            uint branchTarget =
                ((uint)(ushort)vu0.v0registers->VI[ic.L_IS & 0xF] << 3)
                & 0x0FFFu;

            if (vu0.BranchDelaySlotActive)
            {
                vu0.DelayBranchPending = true;
                vu0.DelayBranchTarget = branchTarget;
            }
            else
            {
                vu0.BranchPending = true;
                vu0.BranchTarget = branchTarget;
            }
        }  //---------- jr

        public static void LOWER_DIV(VU0 vu0, ref VU_ICacheEntry ic) //DIV
        {
            // div DIV Q, VF[fs]fsf, VF[ft]ftf
            float fs = (ic.L_FSF == 0 ? vu0.v0registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu0.v0registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu0.v0registers->VF[ic.L_FS].z :
                          vu0.v0registers->VF[ic.L_FS].w);
            float ft = (ic.L_FTF == 0 ? vu0.v0registers->VF[ic.L_FT].x :
             ic.L_FTF == 1 ? vu0.v0registers->VF[ic.L_FT].y :
             ic.L_FTF == 2 ? vu0.v0registers->VF[ic.L_FT].z :
                          vu0.v0registers->VF[ic.L_FT].w);
            vu0.FConvert.f = fs;
            uint _fsRaw = vu0.FConvert.ui;
            vu0.FConvert.f = ft;
            uint _ftRaw = vu0.FConvert.ui;
            float _fs = fs;
            vu0.FConvert.f = _fs;
            uint _fsBits = vu0.FConvert.ui;
            uint _fsExp = _fsBits & 0x7F800000u;
            if (_fsExp == 0u)
            {
                vu0.FConvert.ui = _fsBits & 0x80000000u;
                _fs = vu0.FConvert.f;
            }
            else if (_fsExp == 0x7F800000u)
            {
                vu0.FConvert.ui = (_fsBits & 0x80000000u) | 0x7F7FFFFFu;
                _fs = vu0.FConvert.f;
            }
            float _ft = ft;
            vu0.FConvert.f = _ft;
            uint _ftBits = vu0.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;
            if (_ftExp == 0u)
            {
                vu0.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu0.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu0.FConvert.ui = (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu0.FConvert.f;
            }
            uint pendingStatus = vu0.v0registers->STATUS & ~0x30u;
            float pendingQ;
            if (_ft == 0.0f)
            {
                pendingStatus |= (_fs == 0.0f) ? 0x410u : 0x820u; // I/D plus their sticky IS/DS (microVU divI/divD)
                vu0.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0xFF7FFFFFu : 0x7F7FFFFFu;
                pendingQ = vu0.FConvert.f;
            }
            else
            {
                float _q = _fs / _ft;
                vu0.FConvert.f = _q;
                uint _qBits = vu0.FConvert.ui;
                uint _qExp = _qBits & 0x7F800000u;
                if (_qExp == 0u)
                {
                    vu0.FConvert.ui = _qBits & 0x80000000u;
                    _q = vu0.FConvert.f;
                }
                else if (_qExp == 0x7F800000u)
                {
                    vu0.FConvert.ui = (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                    _q = vu0.FConvert.f;
                }
                pendingQ = _q;
            }
            vu0.PendingQ = pendingQ;
            vu0.PendingQStatus = pendingStatus;
            vu0.PendingQValid = true;
            vu0.QBusyCycles = 7;
        }  //---------- div

        public static void LOWER_EATAN(VU0 vu0, ref VU_ICacheEntry ic) //EATAN
        {
        }  //---------- eatan

        public static void LOWER_EATANxy(VU0 vu0, ref VU_ICacheEntry ic) //EATANxy
        {
        }  //---------- eatanxy

        public static void LOWER_EATANxz(VU0 vu0, ref VU_ICacheEntry ic) //EATANxz
        {
        }  //---------- eatanxz

        public static void LOWER_EEXP(VU0 vu0, ref VU_ICacheEntry ic) //EEXP
        {
        }  //---------- eexp

        public static void LOWER_ELENG(VU0 vu0, ref VU_ICacheEntry ic) //ELENG
        {
        }  //---------- eleng

        public static void LOWER_ERCPR(VU0 vu0, ref VU_ICacheEntry ic) //ERCPR
        {
        }  //---------- ercpr

        public static void LOWER_ERLENG(VU0 vu0, ref VU_ICacheEntry ic) //ERLENG
        {
        }  //---------- erleng

        public static void LOWER_ERSADD(VU0 vu0, ref VU_ICacheEntry ic) //ERSADD
        {
        }  //---------- ersadd

        public static void LOWER_ERSQRT(VU0 vu0, ref VU_ICacheEntry ic) //ERSQRT
        {
        }  //---------- ersqrt

        public static void LOWER_ESADD(VU0 vu0, ref VU_ICacheEntry ic) //ESADD
        {
        }  //---------- esadd

        public static void LOWER_ESIN(VU0 vu0, ref VU_ICacheEntry ic) //ESIN
        {
        }  //---------- esin

        public static void LOWER_ESQRT(VU0 vu0, ref VU_ICacheEntry ic) //ESQRT
        {
        }  //---------- esqrt

        public static void LOWER_ESUM(VU0 vu0, ref VU_ICacheEntry ic) //ESUM
        {
        }  //---------- esum

        public static void LOWER_FCAND(VU0 vu0, ref VU_ICacheEntry ic) //FCAND
        {
            // fcand FCAND VI01, Imm24
            // 2-> Imm24,

            vu0.v0registers->VI[1] = (short)(((vu0.ClipFlag & 0xFFFFFFu) & (uint)ic.L_IMM24) != 0 ? 1 : 0);
        }  //---------- fcand

        public static void LOWER_FCEQ(VU0 vu0, ref VU_ICacheEntry ic) //FCEQ
        {
            // fceq FCEQ VI01, Imm24
            // 2-> Imm24,

            vu0.v0registers->VI[1] = (short)((vu0.ClipFlag & 0xFFFFFFu) == (uint)ic.L_IMM24 ? 1 : 0);
        }  //---------- fceq

        public static void LOWER_FCGET(VU0 vu0, ref VU_ICacheEntry ic) //FCGET
        {
            // fcget FCGET VI[it]
            // 1-> it

            if (ic.L_IT != 0)
                vu0.v0registers->VI[ic.L_IT] = (short)(vu0.ClipFlag & 0x0FFFu);

        }  //---------- fcget

        public static void LOWER_FCOR(VU0 vu0, ref VU_ICacheEntry ic) //FCOR
        {
            // fcor FCOR VI01, Imm24
            // 2-> Imm24,

            vu0.v0registers->VI[1] = (short)((((vu0.ClipFlag & 0xFFFFFFu) | (uint)ic.L_IMM24) & 0xFFFFFFu) == 0xFFFFFFu ? 1 : 0);
        }  //---------- fcor

        public static void LOWER_FCSET(VU0 vu0, ref VU_ICacheEntry ic) //FCSET
        {
            // fcset FCSET Imm24
            // 1-> Imm24

            vu0.v0registers->CLIP = (uint)ic.L_IMM24;
            {
                int _clipIndex = vu0.v0registers->nextClipWrite & 3;
                vu0.v0registers->clipFlagPipe[_clipIndex] = vu0.v0registers->CLIP;
                vu0.v0registers->clipReadyCycle[_clipIndex] = vu0.v0registers->flagCycle + 4;
                vu0.v0registers->nextClipWrite = (_clipIndex + 1) & 3;
            }
        }  //---------- fcset

        public static void LOWER_FMAND(VU0 vu0, ref VU_ICacheEntry ic) //FMAND
        {
            // fmand FMAND VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu0.v0registers->VI[ic.L_IT] =
                    (short)((ushort)vu0.MACFlag &
                            (ushort)vu0.v0registers->VI[ic.L_IS]);
        }  //---------- fmand

        public static void LOWER_FMEQ(VU0 vu0, ref VU_ICacheEntry ic) //FMEQ
        {
            // fmeq FMEQ VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu0.v0registers->VI[ic.L_IT] =
                    (short)(((ushort)vu0.MACFlag ==
                             (ushort)vu0.v0registers->VI[ic.L_IS]) ? 1 : 0);
        }  //---------- fmeq

        public static void LOWER_FMOR(VU0 vu0, ref VU_ICacheEntry ic) //FMOR
        {
            // fmor FMOR VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu0.v0registers->VI[ic.L_IT] =
                    (short)((ushort)vu0.MACFlag |
                            (ushort)vu0.v0registers->VI[ic.L_IS]);
        }  //---------- fmor

        public static void LOWER_FSAND(VU0 vu0, ref VU_ICacheEntry ic) //FSAND
        {
            // fsand FSAND VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu0.v0registers->VI[ic.L_IT] =
                    (short)((vu0.StatusFlag & 0xFFFu) & imm);
            }
        }  //---------- fsand

        public static void LOWER_FSEQ(VU0 vu0, ref VU_ICacheEntry ic) //FSEQ
        {
            // fseq FSEQ VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu0.v0registers->VI[ic.L_IT] =
                    (short)(((vu0.StatusFlag & 0xFFFu) == imm) ? 1 : 0);
            }
        }  //---------- fseq

        public static void LOWER_FSOR(VU0 vu0, ref VU_ICacheEntry ic) //FSOR
        {
            // fsor FSOR VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu0.v0registers->VI[ic.L_IT] =
                    (short)((vu0.StatusFlag & 0xFFFu) | imm);
            }
        }  //---------- fsor

        public static void LOWER_FSSET(VU0 vu0, ref VU_ICacheEntry ic) //FSSET
        {
            // fsset FSSET Imm12

            uint imm = (uint)(ic.L_IMM12 & 0xFFF);

            // FSSET replaces sticky Z/S/U/O while preserving current Z/S/U/O/D/I.
            // Use the working STATUS from this pair, not the delayed StatusFlag view,
            // because an upper FMAC instruction in the same pair has already executed.
            uint status =
                (imm & 0xFC0u) |
                (vu0.v0registers->STATUS & 0x3Fu);

            vu0.QueueStatusFlagWrite(status);
        }  //---------- fsset

        public static void LOWER_IADD(VU0 vu0, ref VU_ICacheEntry ic) //IADD
        {
            // iadd IADD VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_ID] = (short)(vu0.v0registers->VI[ic.L_IS] + vu0.v0registers->VI[ic.L_IT]);
            }
        }  //---------- iadd

        public static void LOWER_IADDI(VU0 vu0, ref VU_ICacheEntry ic) //IADDI
        {
            // iaddi IADDI VI[it], VI[is], Imm5
            // 3-> it,is,Imm5

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_IT] = (short)(vu0.v0registers->VI[ic.L_IS] + ic.L_IMM5);
            }
        }  //---------- iaddi

        public static void LOWER_IADDIU(VU0 vu0, ref VU_ICacheEntry ic) //IADDIU
        {
            // iaddiu IADDIU VI[it], VI[is], Imm15
            // 3-> it,is,

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_IT] = (short)(vu0.v0registers->VI[ic.L_IS] + ic.L_IMM15);
            }
        }  //---------- iaddiu

        public static void LOWER_IAND(VU0 vu0, ref VU_ICacheEntry ic) //IAND
        {
            // iand IAND VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_ID] = (short)(vu0.v0registers->VI[ic.L_IS] & vu0.v0registers->VI[ic.L_IT]);
            }
        }  //---------- iand

        public static void LOWER_ILW(VU0 vu0, ref VU_ICacheEntry ic) //ILW
        {
            // ilw ILW.dest VI[it], Imm11(VI[is])dest
            int rawAddr = (vu0.v0registers->VI[ic.L_IS] + ic.L_IMM11) & 0x7FF;
            int addr = rawAddr & 0xFF;

            if (ic.L_IT == 0)
                return;


            int baseWord = addr << 2;
            if (ic.L_DEST == 0)
                return;
            int lane = (ic.L_DEST & 0x1) != 0 ? 3 : (ic.L_DEST & 0x2) != 0 ? 2 : (ic.L_DEST & 0x4) != 0 ? 1 : 0;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                uint v = 0u;
                if (wq < 0x20)
                    v = r1[(wq << 2) + lane];
                else if (wq < 0x30 && lane == 0)
                {
                    int n = wq - 0x20;
                    v = (r1[128 + (n >> 1)] >> ((n & 1) << 4)) & 0xFFFFu;
                }
                vu0.v0registers->VI[ic.L_IT] = (short)v;
            }
            else
                vu0.v0registers->VI[ic.L_IT] = (short)vu0.DataMem[baseWord + lane];
        }  //---------- ilw

        public static void LOWER_ILWR(VU0 vu0, ref VU_ICacheEntry ic) //ILWR
        {
            // ilwr ILWR.dest VI[it], (VI[is])dest
            int rawAddr = vu0.v0registers->VI[ic.L_IS] & 0x7FF;
            int addr = rawAddr & 0xFF;

            if (ic.L_IT == 0)
                return;


            int baseWord = addr << 2;
            if (ic.L_DEST == 0)
                return;
            int lane = (ic.L_DEST & 0x1) != 0 ? 3 : (ic.L_DEST & 0x2) != 0 ? 2 : (ic.L_DEST & 0x4) != 0 ? 1 : 0;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                uint v = 0u;
                if (wq < 0x20)
                    v = r1[(wq << 2) + lane];
                else if (wq < 0x30 && lane == 0)
                {
                    int n = wq - 0x20;
                    v = (r1[128 + (n >> 1)] >> ((n & 1) << 4)) & 0xFFFFu;
                }
                vu0.v0registers->VI[ic.L_IT] = (short)v;
            }
            else
                vu0.v0registers->VI[ic.L_IT] = (short)vu0.DataMem[baseWord + lane];
        }  //---------- ilwr

        public static void LOWER_IOR(VU0 vu0, ref VU_ICacheEntry ic) //IOR
        {
            // ior IOR VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_ID] = (short)(vu0.v0registers->VI[ic.L_IS] | vu0.v0registers->VI[ic.L_IT]);
            }
        }  //---------- ior

        public static void LOWER_ISUB(VU0 vu0, ref VU_ICacheEntry ic) //ISUB
        {
            // isub ISUB VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_ID] = (short)(vu0.v0registers->VI[ic.L_IS] - vu0.v0registers->VI[ic.L_IT]);
            }
        }  //---------- isub

        public static void LOWER_ISUBIU(VU0 vu0, ref VU_ICacheEntry ic) //ISUBIU
        {
            // isubiu ISUBIU VI[it], VI[is], Imm15
            // 3-> it,is,

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_IT] = (short)(vu0.v0registers->VI[ic.L_IS] - ic.L_IMM15);
            }
        }  //---------- isubiu

        public static void LOWER_ISW(VU0 vu0, ref VU_ICacheEntry ic) //ISW
        {
            // isw ISW.dest VI[it], Imm11(VI[is])dest
            int rawAddr = (vu0.v0registers->VI[ic.L_IS] + ic.L_IMM11) & 0x7FF;
            int addr = rawAddr & 0xFF;
            uint value = (uint)(ushort)vu0.v0registers->VI[ic.L_IT];
            int baseWord = addr << 2;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (wq < 0x20)
                {
                    int b = wq << 2;
                    if ((ic.L_DEST & 0x8) != 0) r1[b + 0] = value;
                    if ((ic.L_DEST & 0x4) != 0) r1[b + 1] = value;
                    if ((ic.L_DEST & 0x2) != 0) r1[b + 2] = value;
                    if ((ic.L_DEST & 0x1) != 0) r1[b + 3] = value;
                }
                else if (wq < 0x30 && wq != 0x20 && (ic.L_DEST & 0x8) != 0)
                {
                    int n = wq - 0x20;
                    int i = 128 + (n >> 1);
                    int sh = (n & 1) << 4;
                    r1[i] = (r1[i] & ~(0xFFFFu << sh)) | ((value & 0xFFFFu) << sh);
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0) vu0.DataMem[baseWord + 0] = value;
                if ((ic.L_DEST & 0x4) != 0) vu0.DataMem[baseWord + 1] = value;
                if ((ic.L_DEST & 0x2) != 0) vu0.DataMem[baseWord + 2] = value;
                if ((ic.L_DEST & 0x1) != 0) vu0.DataMem[baseWord + 3] = value;
            }
        }  //---------- isw

        public static void LOWER_ISWR(VU0 vu0, ref VU_ICacheEntry ic) //ISWR
        {
            // iswr ISWR.dest VI[it], (VI[is])dest
            int rawAddr = vu0.v0registers->VI[ic.L_IS] & 0x7FF;
            int addr = rawAddr & 0xFF;
            uint value = (uint)(ushort)vu0.v0registers->VI[ic.L_IT];
            int baseWord = addr << 2;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (wq < 0x20)
                {
                    int b = wq << 2;
                    if ((ic.L_DEST & 0x8) != 0) r1[b + 0] = value;
                    if ((ic.L_DEST & 0x4) != 0) r1[b + 1] = value;
                    if ((ic.L_DEST & 0x2) != 0) r1[b + 2] = value;
                    if ((ic.L_DEST & 0x1) != 0) r1[b + 3] = value;
                }
                else if (wq < 0x30 && wq != 0x20 && (ic.L_DEST & 0x8) != 0)
                {
                    int n = wq - 0x20;
                    int i = 128 + (n >> 1);
                    int sh = (n & 1) << 4;
                    r1[i] = (r1[i] & ~(0xFFFFu << sh)) | ((value & 0xFFFFu) << sh);
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0) vu0.DataMem[baseWord + 0] = value;
                if ((ic.L_DEST & 0x4) != 0) vu0.DataMem[baseWord + 1] = value;
                if ((ic.L_DEST & 0x2) != 0) vu0.DataMem[baseWord + 2] = value;
                if ((ic.L_DEST & 0x1) != 0) vu0.DataMem[baseWord + 3] = value;
            }
        }  //---------- iswr
public static void LOWER_LQ(VU0 vu0, ref VU_ICacheEntry ic) //LQ
        {
            // lq LQ.dest VF[ft]dest, Imm11(VI[is])
            // 5-> dest,dest,ft,is,Imm11

            int rawAddr = (vu0.v0registers->VI[ic.L_IS] + ic.L_IMM11) & 0x7FF;
            int addr = rawAddr & 0xFF;

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (ic.L_FT != 0)
                {
                    if (wq < 0x20)
                    {
                        int b = wq << 2;
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = r1[b + 0];
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = r1[b + 1];
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = r1[b + 2];
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = r1[b + 3];
                    }
                    else
                    {
                        uint v = 0u;
                        if (wq < 0x30)
                        {
                            int n = wq - 0x20;
                            v = (r1[128 + (n >> 1)] >> ((n & 1) << 4)) & 0xFFFFu;
                        }
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = v;
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = 0u;
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = 0u;
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = 0u;
                    }
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiX = vu0.DataMem[(addr << 2) + 0];
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiY = vu0.DataMem[(addr << 2) + 1];
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiZ = vu0.DataMem[(addr << 2) + 2];
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiW = vu0.DataMem[(addr << 2) + 3];
            }
        }  //---------- lq

        public static void LOWER_LQD(VU0 vu0, ref VU_ICacheEntry ic) //LQD
        {
            // lqd LQD.dest VF[ft]dest, (--VI[is])
            // 4-> dest,dest,ft,

            if (ic.L_IS != 0)
            {
                {
                    int _bvr = ic.L_IS & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                        {
                            vu0.VIRegNumber = _bvr;
                            vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                        }
                        vu0.VIBackupCycles = 2;
                    }
                }
                vu0.v0registers->VI[ic.L_IS]--;
            }

            int rawAddr = vu0.v0registers->VI[ic.L_IS] & 0x7FF;
            int addr = rawAddr & 0xFF;

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (ic.L_FT != 0)
                {
                    if (wq < 0x20)
                    {
                        int b = wq << 2;
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = r1[b + 0];
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = r1[b + 1];
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = r1[b + 2];
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = r1[b + 3];
                    }
                    else
                    {
                        uint v = 0u;
                        if (wq < 0x30)
                        {
                            int n = wq - 0x20;
                            v = (r1[128 + (n >> 1)] >> ((n & 1) << 4)) & 0xFFFFu;
                        }
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = v;
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = 0u;
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = 0u;
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = 0u;
                    }
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiX = vu0.DataMem[(addr << 2) + 0];
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiY = vu0.DataMem[(addr << 2) + 1];
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiZ = vu0.DataMem[(addr << 2) + 2];
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiW = vu0.DataMem[(addr << 2) + 3];
            }
        }  //---------- lqd

        public static void LOWER_LQI(VU0 vu0, ref VU_ICacheEntry ic) //LQI
        {
            // lqi LQI.dest VF[ft]dest, (VI[is]++)
            // 4-> dest,dest,ft,

            int rawAddr = vu0.v0registers->VI[ic.L_IS] & 0x7FF;
            int addr = rawAddr & 0xFF;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (ic.L_FT != 0 && !vu0.SuppressLowerVectorWrite)
                {
                    if (wq < 0x20)
                    {
                        int b = wq << 2;
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = r1[b + 0];
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = r1[b + 1];
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = r1[b + 2];
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = r1[b + 3];
                    }
                    else
                    {
                        uint v = 0u;
                        if (wq < 0x30)
                        {
                            int n = wq - 0x20;
                            v = (r1[128 + (n >> 1)] >> ((n & 1) << 4)) & 0xFFFFu;
                        }
                        if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].uiX = v;
                        if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].uiY = 0u;
                        if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].uiZ = 0u;
                        if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].uiW = 0u;
                    }
                }
            }
            else
            if (ic.L_FT != 0 && !vu0.SuppressLowerVectorWrite)
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiX = vu0.DataMem[(addr << 2) + 0];
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiY = vu0.DataMem[(addr << 2) + 1];
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiZ = vu0.DataMem[(addr << 2) + 2];
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.v0registers->VF[ic.L_FT].uiW = vu0.DataMem[(addr << 2) + 3];
            }
            if (ic.L_IS != 0)
            {
                int _bvr = ic.L_IS & 0xF;

                if (_bvr != 0)
                {
                    if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                    {
                        vu0.VIRegNumber = _bvr;
                        vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                    }

                    vu0.VIBackupCycles = 2;
                }

                vu0.v0registers->VI[ic.L_IS]++;
            }
        }  //---------- lqi

        public static void LOWER_MFIR(VU0 vu0, ref VU_ICacheEntry ic) //MFIR
        {
            // mfir MFIR.dest VF[ft]dest, VI[is]
            // 4-> dest,dest,ft,is

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            // MFIR moves the 16-bit VI register, sign-extended to 32 bits, into the
            // VF register's INTEGER (bit-pattern) view -- not a numeric conversion.
            if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].iX = vu0.v0registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].iY = vu0.v0registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].iZ = vu0.v0registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].iW = vu0.v0registers->VI[ic.L_IS];
        }  //---------- mfir

        public static void LOWER_MFP(VU0 vu0, ref VU_ICacheEntry ic) //MFP
        {
        }  //---------- mfp

        public static void LOWER_MOVE(VU0 vu0, ref VU_ICacheEntry ic) //MOVE
        {
            // move MOVE.dest VF[ft]dest, VF[fs]dest
            // 5-> dest,dest,dest,ft,fs

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].x = vu0.v0registers->VF[ic.L_FS].x;
            if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].y = vu0.v0registers->VF[ic.L_FS].y;
            if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].z = vu0.v0registers->VF[ic.L_FS].z;
            if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].w = vu0.v0registers->VF[ic.L_FS].w;
        }  //---------- move

        public static void LOWER_MR32(VU0 vu0, ref VU_ICacheEntry ic) //MR32
        {
            // mr32 MR32.dest VF[ft]dest, VF[fs]dest
            // 5-> dest,dest,dest,ft,fs

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            float x = vu0.v0registers->VF[ic.L_FS].y;
            float y = vu0.v0registers->VF[ic.L_FS].z;
            float z = vu0.v0registers->VF[ic.L_FS].w;
            float w = vu0.v0registers->VF[ic.L_FS].x;

            if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].x = x;
            if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].y = y;
            if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].z = z;
            if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].w = w;
        }  //---------- mr32

        public static void LOWER_MTIR(VU0 vu0, ref VU_ICacheEntry ic) //MTIR
        {
            // mtir MTIR VI[it], VF[fs]fsf
            // 3-> fsf,it,fs

            if (ic.L_IT == 0)
                return;

            int _bvr = ic.L_IT & 0xF;

            if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
            {
                vu0.VIRegNumber = _bvr;
                vu0.VIOldValue = vu0.v0registers->VI[_bvr];
            }

            vu0.VIBackupCycles = 2;

            vu0.v0registers->VI[ic.L_IT] = (short)(
                ic.L_FSF == 0 ? vu0.v0registers->VF[ic.L_FS].uiX :
                ic.L_FSF == 1 ? vu0.v0registers->VF[ic.L_FS].uiY :
                ic.L_FSF == 2 ? vu0.v0registers->VF[ic.L_FS].uiZ :
                                vu0.v0registers->VF[ic.L_FS].uiW);
        }  //---------- mtir

        public static void LOWER_RGET(VU0 vu0, ref VU_ICacheEntry ic) //RGET
        {
            // rget RGET.dest VF[ft]dest, R
            // 3-> dest,dest,ft

            if (ic.L_FT == 0 || vu0.SuppressLowerVectorWrite)
                return;

            vu0.FConvert.ui = vu0.v0registers->R;
            float r = vu0.FConvert.f;

            if ((ic.L_DEST & 0x8) != 0) vu0.v0registers->VF[ic.L_FT].x = r;
            if ((ic.L_DEST & 0x4) != 0) vu0.v0registers->VF[ic.L_FT].y = r;
            if ((ic.L_DEST & 0x2) != 0) vu0.v0registers->VF[ic.L_FT].z = r;
            if ((ic.L_DEST & 0x1) != 0) vu0.v0registers->VF[ic.L_FT].w = r;
        }  //---------- rget

        public static void LOWER_RINIT(VU0 vu0, ref VU_ICacheEntry ic) //RINIT
        {
            // R is always a normalized 1.x float; only the 23-bit mantissa is seeded.
            uint seed = (ic.L_FSF == 0 ? vu0.v0registers->VF[ic.L_FS].uiX :
             ic.L_FSF == 1 ? vu0.v0registers->VF[ic.L_FS].uiY :
             ic.L_FSF == 2 ? vu0.v0registers->VF[ic.L_FS].uiZ :
                          vu0.v0registers->VF[ic.L_FS].uiW);
            vu0.v0registers->R = 0x3F800000u | (seed & 0x007FFFFFu);
        }  //---------- rinit

        public static void LOWER_RNEXT(VU0 vu0, ref VU_ICacheEntry ic) //RNEXT
        {
            // 23-bit VU LFSR. Feedback is bit 4 XOR bit 22 of the current R value.
            if (ic.L_FT == 0)
                return;

            uint mantissa = vu0.v0registers->R & 0x007FFFFFu;
            uint feedback = ((mantissa >> 4) ^ (mantissa >> 22)) & 1u;
            mantissa = ((mantissa << 1) | feedback) & 0x007FFFFFu;
            vu0.v0registers->R = 0x3F800000u | mantissa;

            if (vu0.SuppressLowerVectorWrite)
                return;

            uint r = vu0.v0registers->R;

            if ((ic.L_DEST & 0x8) != 0)
                vu0.v0registers->VF[ic.L_FT].uiX = r;

            if ((ic.L_DEST & 0x4) != 0)
                vu0.v0registers->VF[ic.L_FT].uiY = r;

            if ((ic.L_DEST & 0x2) != 0)
                vu0.v0registers->VF[ic.L_FT].uiZ = r;

            if ((ic.L_DEST & 0x1) != 0)
                vu0.v0registers->VF[ic.L_FT].uiW = r;
        }  //---------- rnext

        public static void LOWER_RSQRT(VU0 vu0, ref VU_ICacheEntry ic) //RSQRT
        {
            // rsqrt RSQRT Q, VF[fs]fsf, VF[ft]ftf
float fs = (ic.L_FSF == 0 ? vu0.v0registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu0.v0registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu0.v0registers->VF[ic.L_FS].z :
                          vu0.v0registers->VF[ic.L_FS].w);
            float ft = (ic.L_FTF == 0 ? vu0.v0registers->VF[ic.L_FT].x :
             ic.L_FTF == 1 ? vu0.v0registers->VF[ic.L_FT].y :
             ic.L_FTF == 2 ? vu0.v0registers->VF[ic.L_FT].z :
                          vu0.v0registers->VF[ic.L_FT].w);
            vu0.FConvert.f = fs;
            uint _fsRaw = vu0.FConvert.ui;
            vu0.FConvert.f = ft;
            uint _ftRaw = vu0.FConvert.ui;
            float _fs = fs;
            vu0.FConvert.f = _fs;
            uint _fsBits = vu0.FConvert.ui;
            uint _fsExp = _fsBits & 0x7F800000u;
            if (_fsExp == 0u)
            {
                vu0.FConvert.ui = _fsBits & 0x80000000u;
                _fs = vu0.FConvert.f;
            }
            else if (_fsExp == 0x7F800000u)
            {
                vu0.FConvert.ui = (_fsBits & 0x80000000u) | 0x7F7FFFFFu;
                _fs = vu0.FConvert.f;
            }
            float _ft = ft;
            vu0.FConvert.f = _ft;
            uint _ftBits = vu0.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;
            if (_ftExp == 0u)
            {
                vu0.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu0.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu0.FConvert.ui = (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu0.FConvert.f;
            }
            uint pendingStatus = vu0.v0registers->STATUS & ~0x30u;
            float pendingQ;
            if (_ft == 0.0f)
            {
                pendingStatus |= 0x820u; // D + sticky DS
                if (_fs != 0.0f)
                {
                    vu0.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0xFF7FFFFFu : 0x7F7FFFFFu;
                    pendingQ = vu0.FConvert.f;
                }
                else
                {
                    vu0.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0x80000000u : 0u;
                    pendingQ = vu0.FConvert.f;
                    pendingStatus |= 0x410u; // I + sticky IS
                }
            }
            else
            {
                if (_ft < 0.0f)
                    pendingStatus |= 0x410u; // I + sticky IS
                float _root = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_ft < 0.0f ? -_ft : _ft)).GetElement(0);
                float _q = _fs / _root;
                vu0.FConvert.f = _q;
                uint _qBits = vu0.FConvert.ui;
                uint _qExp = _qBits & 0x7F800000u;
                if (_qExp == 0u)
                {
                    vu0.FConvert.ui = _qBits & 0x80000000u;
                    _q = vu0.FConvert.f;
                }
                else if (_qExp == 0x7F800000u)
                {
                    vu0.FConvert.ui = (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                    _q = vu0.FConvert.f;
                }
                pendingQ = _q;
            }
            vu0.PendingQ = pendingQ;
            vu0.PendingQStatus = pendingStatus;
            vu0.PendingQValid = true;
            vu0.QBusyCycles = 13;
        }  //---------- rsqrt

        public static void LOWER_RXOR(VU0 vu0, ref VU_ICacheEntry ic) //RXOR
        {
            uint source = (ic.L_FSF == 0 ? vu0.v0registers->VF[ic.L_FS].uiX :
             ic.L_FSF == 1 ? vu0.v0registers->VF[ic.L_FS].uiY :
             ic.L_FSF == 2 ? vu0.v0registers->VF[ic.L_FS].uiZ :
                          vu0.v0registers->VF[ic.L_FS].uiW);
            uint mantissa = (vu0.v0registers->R ^ source) & 0x007FFFFFu;
            vu0.v0registers->R = 0x3F800000u | mantissa;
        }  //---------- rxor

        public static void LOWER_SQ(VU0 vu0, ref VU_ICacheEntry ic) //SQ
        {
            // sq SQ.dest VF[fs]dest, Imm11(VI[it])
            // 5-> dest,dest,it,fs,Imm11

            int rawAddr = (vu0.v0registers->VI[ic.L_IT] + ic.L_IMM11) & 0x7FF;
            int addr = rawAddr & 0xFF;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (wq < 0x20)
                {
                    int b = wq << 2;
                    if ((ic.L_DEST & 0x8) != 0) r1[b + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                    if ((ic.L_DEST & 0x4) != 0) r1[b + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                    if ((ic.L_DEST & 0x2) != 0) r1[b + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                    if ((ic.L_DEST & 0x1) != 0) r1[b + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
                }
                else if (wq < 0x30 && wq != 0x20 && (ic.L_DEST & 0x8) != 0)
                {
                    // VI00 is hardwired zero; the register takes the low halfword of lane x.
                    int n = wq - 0x20;
                    int i = 128 + (n >> 1);
                    int sh = (n & 1) << 4;
                    r1[i] = (r1[i] & ~(0xFFFFu << sh)) | ((vu0.v0registers->VF[ic.L_FS].uiX & 0xFFFFu) << sh);
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.DataMem[(addr << 2) + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.DataMem[(addr << 2) + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.DataMem[(addr << 2) + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.DataMem[(addr << 2) + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
            }
        }  //---------- sq

        public static void LOWER_SQD(VU0 vu0, ref VU_ICacheEntry ic) //SQD
        {
            // sqd SQD.dest VF[fs]dest, (--VI[it])
            // 4-> dest,dest,fs,

            if (ic.L_IT != 0)
            {
                int _bvr = ic.L_IT & 0xF;

                if (_bvr != 0)
                {
                    if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                    {
                        vu0.VIRegNumber = _bvr;
                        vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                    }

                    vu0.VIBackupCycles = 2;
                }

                vu0.v0registers->VI[ic.L_IT]--;
            }

            int rawAddr = vu0.v0registers->VI[ic.L_IT] & 0x7FF;
            int addr = rawAddr & 0xFF;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (wq < 0x20)
                {
                    int b = wq << 2;
                    if ((ic.L_DEST & 0x8) != 0) r1[b + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                    if ((ic.L_DEST & 0x4) != 0) r1[b + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                    if ((ic.L_DEST & 0x2) != 0) r1[b + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                    if ((ic.L_DEST & 0x1) != 0) r1[b + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
                }
                else if (wq < 0x30 && wq != 0x20 && (ic.L_DEST & 0x8) != 0)
                {
                    // VI00 is hardwired zero; the register takes the low halfword of lane x.
                    int n = wq - 0x20;
                    int i = 128 + (n >> 1);
                    int sh = (n & 1) << 4;
                    r1[i] = (r1[i] & ~(0xFFFFu << sh)) | ((vu0.v0registers->VF[ic.L_FS].uiX & 0xFFFFu) << sh);
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.DataMem[(addr << 2) + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.DataMem[(addr << 2) + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.DataMem[(addr << 2) + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.DataMem[(addr << 2) + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
            }
        }  //---------- sqd

        public static void LOWER_SQI(VU0 vu0, ref VU_ICacheEntry ic) //SQI
        {
            // sqi SQI.dest VF[fs]dest, (VI[it]++)
            // 4-> dest,dest,fs,

            int rawAddr = vu0.v0registers->VI[ic.L_IT] & 0x7FF;
            int addr = rawAddr & 0xFF;

            if ((rawAddr & 0x400) != 0)
            {
                int wq = rawAddr & 0x3F;
                uint[] r1 = RAM.CPU_REGISTERS_VU1;
                if (wq < 0x20)
                {
                    int b = wq << 2;
                    if ((ic.L_DEST & 0x8) != 0) r1[b + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                    if ((ic.L_DEST & 0x4) != 0) r1[b + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                    if ((ic.L_DEST & 0x2) != 0) r1[b + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                    if ((ic.L_DEST & 0x1) != 0) r1[b + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
                }
                else if (wq < 0x30 && wq != 0x20 && (ic.L_DEST & 0x8) != 0)
                {
                    // VI00 is hardwired zero; the register takes the low halfword of lane x.
                    int n = wq - 0x20;
                    int i = 128 + (n >> 1);
                    int sh = (n & 1) << 4;
                    r1[i] = (r1[i] & ~(0xFFFFu << sh)) | ((vu0.v0registers->VF[ic.L_FS].uiX & 0xFFFFu) << sh);
                }
            }
            else
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu0.DataMem[(addr << 2) + 0] = vu0.v0registers->VF[ic.L_FS].uiX;
                if ((ic.L_DEST & 0x4) != 0)
                    vu0.DataMem[(addr << 2) + 1] = vu0.v0registers->VF[ic.L_FS].uiY;
                if ((ic.L_DEST & 0x2) != 0)
                    vu0.DataMem[(addr << 2) + 2] = vu0.v0registers->VF[ic.L_FS].uiZ;
                if ((ic.L_DEST & 0x1) != 0)
                    vu0.DataMem[(addr << 2) + 3] = vu0.v0registers->VF[ic.L_FS].uiW;
            }
            if (ic.L_IT != 0)
            {
                int _bvr = ic.L_IT & 0xF;

                if (_bvr != 0)
                {
                    if (!(vu0.VIBackupCycles > 0 && vu0.VIRegNumber == _bvr))
                    {
                        vu0.VIRegNumber = _bvr;
                        vu0.VIOldValue = vu0.v0registers->VI[_bvr];
                    }

                    vu0.VIBackupCycles = 2;
                }

                vu0.v0registers->VI[ic.L_IT]++;
            }
        }  //---------- sqi

        public static void LOWER_SQRT(VU0 vu0, ref VU_ICacheEntry ic) //SQRT
        {
            // sqrt SQRT Q, VF[ft]ftf
            float ft =
                    ic.L_FTF == 0 ? vu0.v0registers->VF[ic.L_FT].x :
                    ic.L_FTF == 1 ? vu0.v0registers->VF[ic.L_FT].y :
                    ic.L_FTF == 2 ? vu0.v0registers->VF[ic.L_FT].z :
                                    vu0.v0registers->VF[ic.L_FT].w;

            float _ft = ft;

            vu0.FConvert.f = _ft;
            uint _ftBits = vu0.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;

            if (_ftExp == 0u)
            {
                vu0.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu0.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu0.FConvert.ui =
                    (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu0.FConvert.f;
            }

            uint pendingStatus =
                vu0.v0registers->STATUS & ~0x30u;

            if (_ft < 0.0f)
                pendingStatus |= 0x410u; // I + sticky IS

            vu0.FConvert.f = _ft;
            vu0.FConvert.ui &= 0x7FFFFFFFu;
            float _sqrtInput = vu0.FConvert.f;

            float _q =
                System.Runtime.Intrinsics.X86.Sse
                    .SqrtScalar(
                        System.Runtime.Intrinsics.Vector128.CreateScalar(_sqrtInput))
                    .GetElement(0);

            vu0.FConvert.f = _q;
            uint _qBits = vu0.FConvert.ui;
            uint _qExp = _qBits & 0x7F800000u;

            if (_qExp == 0u)
            {
                vu0.FConvert.ui = _qBits & 0x80000000u;
                _q = vu0.FConvert.f;
            }
            else if (_qExp == 0x7F800000u)
            {
                vu0.FConvert.ui =
                    (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                _q = vu0.FConvert.f;
            }

            vu0.PendingQ = _q;
            vu0.PendingQStatus = pendingStatus;
            vu0.PendingQValid = true;
            vu0.QBusyCycles = 7;
        }  //---------- sqrt

        public static void LOWER_WAITP(VU0 vu0, ref VU_ICacheEntry ic) //WAITP
        {
        }  //---------- waitp

        public static void LOWER_WAITQ(VU0 vu0, ref VU_ICacheEntry ic) //WAITQ
        {
            // waitq WAITQ
            // 1->

            vu0.WaitForQ = true;
        }  //---------- waitq

        public static void LOWER_XGKICK(VU0 vu0, ref VU_ICacheEntry ic) //XGKICK
        {
        }  //---------- xgkick

        public static void LOWER_XITOP(VU0 vu0, ref VU_ICacheEntry ic) //XITOP
        {
            // xitop XITOP VI[it]
            // 1-> it

            if (ic.L_IT != 0)
                vu0.v0registers->VI[ic.L_IT] = (short)vu0.v0registers->ITOP;
        }  //---------- xitop

        public static void LOWER_XTOP(VU0 vu0, ref VU_ICacheEntry ic) //XTOP
        {
            // XTOP is VU1-only. VU0 decodes the opcode but performs no register write.
        }

    }
}
