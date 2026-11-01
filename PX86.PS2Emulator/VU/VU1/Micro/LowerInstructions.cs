using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics;
using System.Text;
using static PX86.PS2Emulator.VU.VU1.VU1;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        public static void LOWER_B(VU1 vu1, ref VU_ICacheEntry ic) //B
        {
            // b B Imm11
            // 1-> Imm11

            if (true)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- b

        public static void LOWER_BAL(VU1 vu1, ref VU_ICacheEntry ic) //BAL
        {
            // bal BAL VI[it], Imm11
            // 2-> it,Imm11

            if (ic.L_IT != 0)
            {
                vu1.v1registers->VI[ic.L_IT] =
                    (short)(vu1.BranchDelaySlotActive
                        ? ((vu1.BranchDelaySlotTarget + 8u) >> 3)
                        : ((uint)(vu1.CurrentInstructionPosition + 16) >> 3));
            }

            uint branchTarget =
                (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;

            if (vu1.BranchDelaySlotActive)
            {
                vu1.DelayBranchPending = true;
                vu1.DelayBranchTarget = branchTarget;
            }
            else
            {
                vu1.BranchPending = true;
                vu1.BranchTarget = branchTarget;
            }
        }  //---------- bal

        public static void LOWER_IBEQ(VU1 vu1, ref VU_ICacheEntry ic) //IBEQ
        {
            // ibeq IBEQ VI[it], VI[is], Imm11
            // 3-> it,is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            short _it = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IT & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IT & 0xF]);
            if (_is == _it)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibeq

        public static void LOWER_IBNE(VU1 vu1, ref VU_ICacheEntry ic) //IBNE
        {
            // ibne IBNE VI[it], VI[is], Imm11
            // 3-> it,is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            short _it = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IT & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IT & 0xF]);
            if (_is != _it)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibne

        public static void LOWER_IBGEZ(VU1 vu1, ref VU_ICacheEntry ic) //IBGEZ
        {
            // ibgez IBGEZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            if (_is >= 0)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibgez

        public static void LOWER_IBGTZ(VU1 vu1, ref VU_ICacheEntry ic) //IBGTZ
        {
            // ibgtz IBGTZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            if (_is > 0)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibgtz

        public static void LOWER_IBLEZ(VU1 vu1, ref VU_ICacheEntry ic) //IBLEZ
        {
            // iblez IBLEZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            if (_is <= 0)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- iblez

        public static void LOWER_IBLTZ(VU1 vu1, ref VU_ICacheEntry ic) //IBLTZ
        {
            // ibltz IBLTZ VI[is], Imm11
            // 2-> is,Imm11

            short _is = ((vu1.VIBackupCycles > 0 && vu1.VIRegNumber == (ic.L_IS & 0xF)) ? vu1.VIOldValue : vu1.v1registers->VI[ic.L_IS & 0xF]);
            if (_is < 0)
            {
                uint branchTarget = (uint)(vu1.CurrentInstructionPosition + 8 + (ic.L_IMM11 * 8)) & 0x3FFFu;
                if (vu1.BranchDelaySlotActive)
                {
                    vu1.DelayBranchPending = true;
                    vu1.DelayBranchTarget = branchTarget;
                }
                else
                {
                    vu1.BranchPending = true;
                    vu1.BranchTarget = branchTarget;
                }
            }
        }  //---------- ibltz

        public static void LOWER_JALR(VU1 vu1, ref VU_ICacheEntry ic) //JALR
        {
            // jalr JALR VI[it], VI[is]
            // 2-> it,is

            int jalrSource = ic.L_IS & 0xF;
            // Computed jumps consume the live VI value.  The delayed VI backup is
            // branch-visible only for IBxx comparisons, not for JR/JALR targets.
            uint jalrTarget = ((uint)(ushort)vu1.v1registers->VI[jalrSource] << 3) & 0x3FFFu;

            if (ic.L_IT != 0)
            {
                vu1.v1registers->VI[ic.L_IT] =
                    (short)(vu1.BranchDelaySlotActive
                        ? ((vu1.BranchDelaySlotTarget + 8u) >> 3)
                        : ((uint)(vu1.CurrentInstructionPosition + 16) >> 3));
            }

            if (vu1.BranchDelaySlotActive)
            {
                vu1.DelayBranchPending = true;
                vu1.DelayBranchTarget = jalrTarget;
            }
            else
            {
                vu1.BranchPending = true;
                vu1.BranchTarget = jalrTarget;
            }
        }  //---------- jalr

        public static void LOWER_JR(VU1 vu1, ref VU_ICacheEntry ic) //JR
        {
            // jr JR VI[is]
            // 1-> is

            int jrSource = ic.L_IS & 0xF;
            // JR observes the live VI register; only conditional IBxx branches use
            // the delayed branch-visible VI backup.
            uint branchTarget = ((uint)(ushort)vu1.v1registers->VI[jrSource] << 3) & 0x3FFFu;

            if (vu1.BranchDelaySlotActive)
            {
                vu1.DelayBranchPending = true;
                vu1.DelayBranchTarget = branchTarget;
            }
            else
            {
                vu1.BranchPending = true;
                vu1.BranchTarget = branchTarget;
            }
        }  //---------- jr

        public static void LOWER_DIV(VU1 vu1, ref VU_ICacheEntry ic) //DIV
        {
            // div DIV Q, VF[fs]fsf, VF[ft]ftf
float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float ft = (ic.L_FTF == 0 ? vu1.v1registers->VF[ic.L_FT].x :
             ic.L_FTF == 1 ? vu1.v1registers->VF[ic.L_FT].y :
             ic.L_FTF == 2 ? vu1.v1registers->VF[ic.L_FT].z :
                          vu1.v1registers->VF[ic.L_FT].w);
            vu1.FConvert.f = fs;
            uint _fsRaw = vu1.FConvert.ui;
            vu1.FConvert.f = ft;
            uint _ftRaw = vu1.FConvert.ui;
            float _fs = fs;
            vu1.FConvert.f = _fs;
            uint _fsBits = vu1.FConvert.ui;
            uint _fsExp = _fsBits & 0x7F800000u;
            if (_fsExp == 0u)
            {
                vu1.FConvert.ui = _fsBits & 0x80000000u;
                _fs = vu1.FConvert.f;
            }
            else if (_fsExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_fsBits & 0x80000000u) | 0x7F7FFFFFu;
                _fs = vu1.FConvert.f;
            }
            float _ft = ft;
            vu1.FConvert.f = _ft;
            uint _ftBits = vu1.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;
            if (_ftExp == 0u)
            {
                vu1.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu1.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu1.FConvert.f;
            }
            uint pendingStatus = vu1.v1registers->STATUS & ~0x30u;
            float pendingQ;
            if (_ft == 0.0f)
            {
                pendingStatus |= (_fs == 0.0f) ? 0x410u : 0x820u; // I/D plus their sticky IS/DS (microVU divI/divD)
                vu1.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0xFF7FFFFFu : 0x7F7FFFFFu;
                pendingQ = vu1.FConvert.f;
            }
            else
            {
                float _q = _fs / _ft;
                vu1.FConvert.f = _q;
                uint _qBits = vu1.FConvert.ui;
                uint _qExp = _qBits & 0x7F800000u;
                if (_qExp == 0u)
                {
                    vu1.FConvert.ui = _qBits & 0x80000000u;
                    _q = vu1.FConvert.f;
                }
                else if (_qExp == 0x7F800000u)
                {
                    vu1.FConvert.ui = (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                    _q = vu1.FConvert.f;
                }
                pendingQ = _q;
            }
            vu1.PendingQ = pendingQ;
            vu1.PendingQStatus = pendingStatus;
            vu1.PendingQValid = true;
            vu1.QBusyCycles = 7;
        }  //---------- div

        public static void LOWER_EATAN(VU1 vu1, ref VU_ICacheEntry ic) //EATAN
        {
            // eatan EATAN P, VF[fs]fsf

            float fs =
        ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
        ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
        ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                        vu1.v1registers->VF[ic.L_FS].w;

            float _v = fs;

            vu1.FConvert.f = _v;
            uint _vBits = vu1.FConvert.ui;
            uint _vExp = _vBits & 0x7F800000u;

            if (_vExp == 0u)
            {
                vu1.FConvert.ui = _vBits & 0x80000000u;
                _v = vu1.FConvert.f;
            }
            else if (_vExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_vBits & 0x80000000u) | 0x7F7FFFFFu;
                _v = vu1.FConvert.f;
            }

            float _atanT = (_v - 1.0f) / (_v + 1.0f);
            float _atanPq = _atanT * 0.999999344f; // mVUglob.T1 0x3F7FFFF5
            float _atanT2 = _atanT;
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.199465364f);   // mVUglob.T2 0x3E4C40A6
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.139085338f);  // mVUglob.T3 0xBE0E6C63
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0964200422f);  // mVUglob.T4 0x3DC577DF
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.333298564f);  // mVUglob.T5 0xBEAAA61C
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.055909887f);  // mVUglob.T6 0xBD6501C4
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0218612291f);  // mVUglob.T7 0x3CB31652
            _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.00405405788f); // mVUglob.T8 0xBB84D7E7
            float _atanResult = _atanPq + 0.785398185f; // mVUglob.Pi4 0x3F490FDB

            vu1.FConvert.f = _atanResult;
            uint _atanResultBits = vu1.FConvert.ui;
            uint _atanResultExp =
                _atanResultBits & 0x7F800000u;

            if (_atanResultExp == 0u)
            {
                vu1.FConvert.ui =
                    _atanResultBits & 0x80000000u;
                _atanResult = vu1.FConvert.f;
            }
            else if (_atanResultExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_atanResultBits & 0x80000000u) |
                    0x7F7FFFFFu;

                _atanResult = vu1.FConvert.f;
            }

            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _atanResult;
            vu1.PBusyCycles = 54;
        }  //---------- eatan

        public static void LOWER_EATANxy(VU1 vu1, ref VU_ICacheEntry ic) //EATANxy
        {
            // eatanxy EATANxy P, VF[fs]

            float _x = vu1.v1registers->VF[ic.L_FS].x;

            vu1.FConvert.f = _x;
            uint _xBits = vu1.FConvert.ui;
            uint _xExp = _xBits & 0x7F800000u;

            if (_xExp == 0u)
            {
                vu1.FConvert.ui = _xBits & 0x80000000u;
                _x = vu1.FConvert.f;
            }
            else if (_xExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_xBits & 0x80000000u) | 0x7F7FFFFFu;
                _x = vu1.FConvert.f;
            }

            if (_x != 0.0f)
            {
                float _y = vu1.v1registers->VF[ic.L_FS].y;

                vu1.FConvert.f = _y;
                uint _yBits = vu1.FConvert.ui;
                uint _yExp = _yBits & 0x7F800000u;

                if (_yExp == 0u)
                {
                    vu1.FConvert.ui =
                        _yBits & 0x80000000u;
                    _y = vu1.FConvert.f;
                }
                else if (_yExp == 0x7F800000u)
                {
                    vu1.FConvert.ui =
                        (_yBits & 0x80000000u) |
                        0x7F7FFFFFu;

                    _y = vu1.FConvert.f;
                }

                // Single-precision step order (microVU mVU_EATANxy/xz -> mVU_EATAN_):
                // t = (y-x)/(y+x), then the same series as EATAN.
                float _atanT = (_y - _x) / (_y + _x);
                float _atanPq = _atanT * 0.999999344f; // mVUglob.T1 0x3F7FFFF5
                float _atanT2 = _atanT;
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.199465364f);   // mVUglob.T2 0x3E4C40A6
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.139085338f);  // mVUglob.T3 0xBE0E6C63
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0964200422f);  // mVUglob.T4 0x3DC577DF
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.333298564f);  // mVUglob.T5 0xBEAAA61C
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.055909887f);  // mVUglob.T6 0xBD6501C4
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0218612291f);  // mVUglob.T7 0x3CB31652
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.00405405788f); // mVUglob.T8 0xBB84D7E7
                float _atanResult = _atanPq + 0.785398185f; // mVUglob.Pi4 0x3F490FDB

                vu1.FConvert.f = _atanResult;
                uint _atanResultBits = vu1.FConvert.ui;
                uint _atanResultExp =
                    _atanResultBits & 0x7F800000u;

                if (_atanResultExp == 0u)
                {
                    vu1.FConvert.ui =
                        _atanResultBits & 0x80000000u;

                    _atanResult = vu1.FConvert.f;
                }
                else if (_atanResultExp == 0x7F800000u)
                {
                    vu1.FConvert.ui =
                        (_atanResultBits & 0x80000000u) |
                        0x7F7FFFFFu;

                    _atanResult = vu1.FConvert.f;
                }

                vu1.PreviousP = vu1.v1registers->P;
                vu1.v1registers->P = _atanResult;
            }
            else
            {
                vu1.PreviousP = vu1.v1registers->P;
                vu1.v1registers->P = 0.0f;
            }

            vu1.PBusyCycles = 54;
        }  //---------- eatanxy

        public static void LOWER_EATANxz(VU1 vu1, ref VU_ICacheEntry ic) //EATANxz
        {
            // eatanxz EATANxz P, VF[fs]

            float _x = vu1.v1registers->VF[ic.L_FS].x;

            vu1.FConvert.f = _x;
            uint _xBits = vu1.FConvert.ui;
            uint _xExp = _xBits & 0x7F800000u;

            if (_xExp == 0u)
            {
                vu1.FConvert.ui = _xBits & 0x80000000u;
                _x = vu1.FConvert.f;
            }
            else if (_xExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_xBits & 0x80000000u) | 0x7F7FFFFFu;
                _x = vu1.FConvert.f;
            }

            if (_x != 0.0f)
            {
                float _z = vu1.v1registers->VF[ic.L_FS].z;

                vu1.FConvert.f = _z;
                uint _zBits = vu1.FConvert.ui;
                uint _zExp = _zBits & 0x7F800000u;

                if (_zExp == 0u)
                {
                    vu1.FConvert.ui =
                        _zBits & 0x80000000u;
                    _z = vu1.FConvert.f;
                }
                else if (_zExp == 0x7F800000u)
                {
                    vu1.FConvert.ui =
                        (_zBits & 0x80000000u) |
                        0x7F7FFFFFu;

                    _z = vu1.FConvert.f;
                }

                // Single-precision step order (microVU mVU_EATANxy/xz -> mVU_EATAN_):
                // t = (z-x)/(z+x), then the same series as EATAN.
                float _atanT = (_z - _x) / (_z + _x);
                float _atanPq = _atanT * 0.999999344f; // mVUglob.T1 0x3F7FFFF5
                float _atanT2 = _atanT;
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.199465364f);   // mVUglob.T2 0x3E4C40A6
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.139085338f);  // mVUglob.T3 0xBE0E6C63
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0964200422f);  // mVUglob.T4 0x3DC577DF
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.333298564f);  // mVUglob.T5 0xBEAAA61C
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.055909887f);  // mVUglob.T6 0xBD6501C4
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * 0.0218612291f);  // mVUglob.T7 0x3CB31652
                _atanT2 = _atanT2 * _atanT; _atanT2 = _atanT2 * _atanT; _atanPq = _atanPq + (_atanT2 * -0.00405405788f); // mVUglob.T8 0xBB84D7E7
                float _atanResult = _atanPq + 0.785398185f; // mVUglob.Pi4 0x3F490FDB

                vu1.FConvert.f = _atanResult;
                uint _atanResultBits = vu1.FConvert.ui;
                uint _atanResultExp =
                    _atanResultBits & 0x7F800000u;

                if (_atanResultExp == 0u)
                {
                    vu1.FConvert.ui =
                        _atanResultBits & 0x80000000u;

                    _atanResult = vu1.FConvert.f;
                }
                else if (_atanResultExp == 0x7F800000u)
                {
                    vu1.FConvert.ui =
                        (_atanResultBits & 0x80000000u) |
                        0x7F7FFFFFu;

                    _atanResult = vu1.FConvert.f;
                }

                vu1.PreviousP = vu1.v1registers->P;
                vu1.v1registers->P = _atanResult;
            }
            else
            {
                vu1.PreviousP = vu1.v1registers->P;
                vu1.v1registers->P = 0.0f;
            }

            vu1.PBusyCycles = 54;
        }  //---------- eatanxz

        public static void LOWER_EEXP(VU1 vu1, ref VU_ICacheEntry ic) //EEXP
        {
            // eexp EEXP P, VF[fs]fsf

            float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float _v = fs;
            vu1.FConvert.f = _v;
            uint _vBits = vu1.FConvert.ui;
            uint _vExp = _vBits & 0x7F800000u;
            if (_vExp == 0u)
            {
                vu1.FConvert.ui = _vBits & 0x80000000u;
                _v = vu1.FConvert.f;
            }
            else if (_vExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_vBits & 0x80000000u) | 0x7F7FFFFFu;
                _v = vu1.FConvert.f;
            }
            // Single-precision step order (microVU mVU_EEXP): pq = 1 + E1*x; then powers
            // of x accumulate E2..E6 one term at a time; pq^4 by two squarings; P = 1/pq.
            float _eexpPq = (_v * 0.249998688697815f) + 1.0f;
            float _eexpT1 = _v * _v;
            float _eexpT2 = _eexpT1;
            _eexpPq = _eexpPq + (_eexpT1 * 0.031257584691048f);
            _eexpT2 = _eexpT2 * _v; _eexpPq = _eexpPq + (_eexpT2 * 0.002591371303424f);
            _eexpT2 = _eexpT2 * _v; _eexpPq = _eexpPq + (_eexpT2 * 0.000171562001924f);
            _eexpT2 = _eexpT2 * _v; _eexpPq = _eexpPq + (_eexpT2 * 0.000005430199963f);
            _eexpT2 = _eexpT2 * _v; _eexpPq = _eexpPq + (_eexpT2 * 0.000000690600018f);
            _eexpPq = _eexpPq * _eexpPq;
            float _pow4 = _eexpPq * _eexpPq;
            vu1.FConvert.f = _pow4;
            uint _pow4Bits = vu1.FConvert.ui;
            uint _pow4Exp = _pow4Bits & 0x7F800000u;
            if (_pow4Exp == 0u)
            {
                vu1.FConvert.ui = _pow4Bits & 0x80000000u;
                _pow4 = vu1.FConvert.f;
            }
            else if (_pow4Exp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_pow4Bits & 0x80000000u) | 0x7F7FFFFFu;
                _pow4 = vu1.FConvert.f;
            }
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = 1.0f / _pow4;
            vu1.PBusyCycles = 44;
        }  //---------- eexp

        public static void LOWER_ELENG(VU1 vu1, ref VU_ICacheEntry ic) //ELENG
        {
            // eleng ELENG P, VF[fs]

            float _ex = vu1.v1registers->VF[ic.L_FS].x;
            vu1.FConvert.f = _ex;
            uint _exBits = vu1.FConvert.ui;
            uint _exExp = _exBits & 0x7F800000u;
            if (_exExp == 0u)
            {
                vu1.FConvert.ui = _exBits & 0x80000000u;
                _ex = vu1.FConvert.f;
            }
            else if (_exExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_exBits & 0x80000000u) | 0x7F7FFFFFu;
                _ex = vu1.FConvert.f;
            }
            float _ey = vu1.v1registers->VF[ic.L_FS].y;
            vu1.FConvert.f = _ey;
            uint _eyBits = vu1.FConvert.ui;
            uint _eyExp = _eyBits & 0x7F800000u;
            if (_eyExp == 0u)
            {
                vu1.FConvert.ui = _eyBits & 0x80000000u;
                _ey = vu1.FConvert.f;
            }
            else if (_eyExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_eyBits & 0x80000000u) | 0x7F7FFFFFu;
                _ey = vu1.FConvert.f;
            }
            float _ez = vu1.v1registers->VF[ic.L_FS].z;
            vu1.FConvert.f = _ez;
            uint _ezBits = vu1.FConvert.ui;
            uint _ezExp = _ezBits & 0x7F800000u;
            if (_ezExp == 0u)
            {
                vu1.FConvert.ui = _ezBits & 0x80000000u;
                _ez = vu1.FConvert.f;
            }
            else if (_ezExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ezBits & 0x80000000u) | 0x7F7FFFFFu;
                _ez = vu1.FConvert.f;
            }
            float _sum = (_ex * _ex) + (_ey * _ey) + (_ez * _ez);
            if (_sum >= 0.0f)
                _sum = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_sum)).GetElement(0);
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _sum;
            vu1.PBusyCycles = 18;
        }  //---------- eleng

        public static void LOWER_ERCPR(VU1 vu1, ref VU_ICacheEntry ic) //ERCPR
        {
            // ercpr ERCPR P, VF[fs]fsf

            float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float _p = fs;
            vu1.FConvert.f = _p;
            uint _pBits = vu1.FConvert.ui;
            uint _pExp = _pBits & 0x7F800000u;
            if (_pExp == 0u)
            {
                vu1.FConvert.ui = _pBits & 0x80000000u;
                _p = vu1.FConvert.f;
            }
            else if (_pExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_pBits & 0x80000000u) | 0x7F7FFFFFu;
                _p = vu1.FConvert.f;
            }
            if (_p != 0.0f)
                _p = 1.0f / _p;
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _p;
            vu1.PBusyCycles = 12;
        }  //---------- ercpr

        public static void LOWER_ERLENG(VU1 vu1, ref VU_ICacheEntry ic) //ERLENG
        {
            // erleng ERLENG P, VF[fs]

            float _ex = vu1.v1registers->VF[ic.L_FS].x;
            vu1.FConvert.f = _ex;
            uint _exBits = vu1.FConvert.ui;
            uint _exExp = _exBits & 0x7F800000u;
            if (_exExp == 0u)
            {
                vu1.FConvert.ui = _exBits & 0x80000000u;
                _ex = vu1.FConvert.f;
            }
            else if (_exExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_exBits & 0x80000000u) | 0x7F7FFFFFu;
                _ex = vu1.FConvert.f;
            }
            float _ey = vu1.v1registers->VF[ic.L_FS].y;
            vu1.FConvert.f = _ey;
            uint _eyBits = vu1.FConvert.ui;
            uint _eyExp = _eyBits & 0x7F800000u;
            if (_eyExp == 0u)
            {
                vu1.FConvert.ui = _eyBits & 0x80000000u;
                _ey = vu1.FConvert.f;
            }
            else if (_eyExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_eyBits & 0x80000000u) | 0x7F7FFFFFu;
                _ey = vu1.FConvert.f;
            }
            float _ez = vu1.v1registers->VF[ic.L_FS].z;
            vu1.FConvert.f = _ez;
            uint _ezBits = vu1.FConvert.ui;
            uint _ezExp = _ezBits & 0x7F800000u;
            if (_ezExp == 0u)
            {
                vu1.FConvert.ui = _ezBits & 0x80000000u;
                _ez = vu1.FConvert.f;
            }
            else if (_ezExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ezBits & 0x80000000u) | 0x7F7FFFFFu;
                _ez = vu1.FConvert.f;
            }
            float _sum = (_ex * _ex) + (_ey * _ey) + (_ez * _ez);
            if (_sum >= 0.0f)
            {
                _sum = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_sum)).GetElement(0);
                if (_sum != 0.0f)
                    _sum = 1.0f / _sum;
            }
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _sum;
            vu1.PBusyCycles = 24;
        }  //---------- erleng

        public static void LOWER_ERSADD(VU1 vu1, ref VU_ICacheEntry ic) //ERSADD
        {
            // ersadd ERSADD P, VF[fs]

            float _ex = vu1.v1registers->VF[ic.L_FS].x;
            vu1.FConvert.f = _ex;
            uint _exBits = vu1.FConvert.ui;
            uint _exExp = _exBits & 0x7F800000u;
            if (_exExp == 0u)
            {
                vu1.FConvert.ui = _exBits & 0x80000000u;
                _ex = vu1.FConvert.f;
            }
            else if (_exExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_exBits & 0x80000000u) | 0x7F7FFFFFu;
                _ex = vu1.FConvert.f;
            }
            float _ey = vu1.v1registers->VF[ic.L_FS].y;
            vu1.FConvert.f = _ey;
            uint _eyBits = vu1.FConvert.ui;
            uint _eyExp = _eyBits & 0x7F800000u;
            if (_eyExp == 0u)
            {
                vu1.FConvert.ui = _eyBits & 0x80000000u;
                _ey = vu1.FConvert.f;
            }
            else if (_eyExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_eyBits & 0x80000000u) | 0x7F7FFFFFu;
                _ey = vu1.FConvert.f;
            }
            float _ez = vu1.v1registers->VF[ic.L_FS].z;
            vu1.FConvert.f = _ez;
            uint _ezBits = vu1.FConvert.ui;
            uint _ezExp = _ezBits & 0x7F800000u;
            if (_ezExp == 0u)
            {
                vu1.FConvert.ui = _ezBits & 0x80000000u;
                _ez = vu1.FConvert.f;
            }
            else if (_ezExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ezBits & 0x80000000u) | 0x7F7FFFFFu;
                _ez = vu1.FConvert.f;
            }
            float _sum = (_ex * _ex) + (_ey * _ey) + (_ez * _ez);
            if (_sum != 0.0f)
                _sum = 1.0f / _sum;
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _sum;
            vu1.PBusyCycles = 18;
        }  //---------- ersadd

        public static void LOWER_ERSQRT(VU1 vu1, ref VU_ICacheEntry ic) //ERSQRT
        {
            // ersqrt ERSQRT P, VF[fs]fsf

            float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float _p = fs;
            vu1.FConvert.f = _p;
            uint _pBits = vu1.FConvert.ui;
            uint _pExp = _pBits & 0x7F800000u;
            if (_pExp == 0u)
            {
                vu1.FConvert.ui = _pBits & 0x80000000u;
                _p = vu1.FConvert.f;
            }
            else if (_pExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_pBits & 0x80000000u) | 0x7F7FFFFFu;
                _p = vu1.FConvert.f;
            }
            if (_p >= 0.0f)
            {
                _p = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_p)).GetElement(0);
                if (_p != 0.0f)
                    _p = 1.0f / _p;
            }
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _p;
            vu1.PBusyCycles = 18;
        }  //---------- ersqrt

        public static void LOWER_ESADD(VU1 vu1, ref VU_ICacheEntry ic) //ESADD
        {
            // esadd ESADD P, VF[fs]

            float _ex = vu1.v1registers->VF[ic.L_FS].x;
            vu1.FConvert.f = _ex;
            uint _exBits = vu1.FConvert.ui;
            uint _exExp = _exBits & 0x7F800000u;
            if (_exExp == 0u)
            {
                vu1.FConvert.ui = _exBits & 0x80000000u;
                _ex = vu1.FConvert.f;
            }
            else if (_exExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_exBits & 0x80000000u) | 0x7F7FFFFFu;
                _ex = vu1.FConvert.f;
            }
            float _ey = vu1.v1registers->VF[ic.L_FS].y;
            vu1.FConvert.f = _ey;
            uint _eyBits = vu1.FConvert.ui;
            uint _eyExp = _eyBits & 0x7F800000u;
            if (_eyExp == 0u)
            {
                vu1.FConvert.ui = _eyBits & 0x80000000u;
                _ey = vu1.FConvert.f;
            }
            else if (_eyExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_eyBits & 0x80000000u) | 0x7F7FFFFFu;
                _ey = vu1.FConvert.f;
            }
            float _ez = vu1.v1registers->VF[ic.L_FS].z;
            vu1.FConvert.f = _ez;
            uint _ezBits = vu1.FConvert.ui;
            uint _ezExp = _ezBits & 0x7F800000u;
            if (_ezExp == 0u)
            {
                vu1.FConvert.ui = _ezBits & 0x80000000u;
                _ez = vu1.FConvert.f;
            }
            else if (_ezExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ezBits & 0x80000000u) | 0x7F7FFFFFu;
                _ez = vu1.FConvert.f;
            }
            float _sum = (_ex * _ex) + (_ey * _ey) + (_ez * _ez);
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _sum;
            vu1.PBusyCycles = 11;
        }  //---------- esadd

        public static void LOWER_ESIN(VU1 vu1, ref VU_ICacheEntry ic) //ESIN
        {
            // esin ESIN P, VF[fs]fsf

            float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float _v = fs;
            vu1.FConvert.f = _v;
            uint _vBits = vu1.FConvert.ui;
            uint _vExp = _vBits & 0x7F800000u;
            if (_vExp == 0u)
            {
                vu1.FConvert.ui = _vBits & 0x80000000u;
                _v = vu1.FConvert.f;
            }
            else if (_vExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_vBits & 0x80000000u) | 0x7F7FFFFFu;
                _v = vu1.FConvert.f;
            }
            // Single-precision step order (microVU mVU_ESIN): pq = x; t1 = x^2; t2 = x^3;
            // pq += S2*x^3; t2 *= t1 each step for x^5, x^7, x^9 with S3..S5.
            float _sinPq = _v;
            float _sinT1 = _v * _v;
            float _sinT2 = _sinT1 * _v;
            _sinPq = _sinPq + (_sinT2 * -0.166666567325592f);
            _sinT2 = _sinT2 * _sinT1; _sinPq = _sinPq + (_sinT2 * 0.008333025500178f);
            _sinT2 = _sinT2 * _sinT1; _sinPq = _sinPq + (_sinT2 * -0.000198074136279f);
            _sinT2 = _sinT2 * _sinT1; _sinPq = _sinPq + (_sinT2 * 0.000002601886990f);
            float _sinResult = _sinPq;
            vu1.FConvert.f = _sinResult;
            uint _sinResultBits = vu1.FConvert.ui;
            uint _sinResultExp = _sinResultBits & 0x7F800000u;
            if (_sinResultExp == 0u)
            {
                vu1.FConvert.ui = _sinResultBits & 0x80000000u;
                _sinResult = vu1.FConvert.f;
            }
            else if (_sinResultExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_sinResultBits & 0x80000000u) | 0x7F7FFFFFu;
                _sinResult = vu1.FConvert.f;
            }
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _sinResult;
            vu1.PBusyCycles = 29;
        }  //---------- esin

        public static void LOWER_ESQRT(VU1 vu1, ref VU_ICacheEntry ic) //ESQRT
        {
            // esqrt ESQRT P, VF[fs]fsf

            float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float _p = fs;
            vu1.FConvert.f = _p;
            uint _pBits = vu1.FConvert.ui;
            uint _pExp = _pBits & 0x7F800000u;
            if (_pExp == 0u)
            {
                vu1.FConvert.ui = _pBits & 0x80000000u;
                _p = vu1.FConvert.f;
            }
            else if (_pExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_pBits & 0x80000000u) | 0x7F7FFFFFu;
                _p = vu1.FConvert.f;
            }
            if (_p >= 0.0f)
                _p = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_p)).GetElement(0);
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _p;
            vu1.PBusyCycles = 12;
        }  //---------- esqrt

        public static void LOWER_ESUM(VU1 vu1, ref VU_ICacheEntry ic) //ESUM
        {
            // esum ESUM P, VF[fs]

            float _x = vu1.v1registers->VF[ic.L_FS].x;
            vu1.FConvert.f = _x;
            uint _xBits = vu1.FConvert.ui;
            uint _xExp = _xBits & 0x7F800000u;
            if (_xExp == 0u)
            {
                vu1.FConvert.ui = _xBits & 0x80000000u;
                _x = vu1.FConvert.f;
            }
            else if (_xExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_xBits & 0x80000000u) | 0x7F7FFFFFu;
                _x = vu1.FConvert.f;
            }
            float _y = vu1.v1registers->VF[ic.L_FS].y;
            vu1.FConvert.f = _y;
            uint _yBits = vu1.FConvert.ui;
            uint _yExp = _yBits & 0x7F800000u;
            if (_yExp == 0u)
            {
                vu1.FConvert.ui = _yBits & 0x80000000u;
                _y = vu1.FConvert.f;
            }
            else if (_yExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_yBits & 0x80000000u) | 0x7F7FFFFFu;
                _y = vu1.FConvert.f;
            }
            float _z = vu1.v1registers->VF[ic.L_FS].z;
            vu1.FConvert.f = _z;
            uint _zBits = vu1.FConvert.ui;
            uint _zExp = _zBits & 0x7F800000u;
            if (_zExp == 0u)
            {
                vu1.FConvert.ui = _zBits & 0x80000000u;
                _z = vu1.FConvert.f;
            }
            else if (_zExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_zBits & 0x80000000u) | 0x7F7FFFFFu;
                _z = vu1.FConvert.f;
            }
            float _w = vu1.v1registers->VF[ic.L_FS].w;
            vu1.FConvert.f = _w;
            uint _wBits = vu1.FConvert.ui;
            uint _wExp = _wBits & 0x7F800000u;
            if (_wExp == 0u)
            {
                vu1.FConvert.ui = _wBits & 0x80000000u;
                _w = vu1.FConvert.f;
            }
            else if (_wExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_wBits & 0x80000000u) | 0x7F7FFFFFu;
                _w = vu1.FConvert.f;
            }
            vu1.PreviousP = vu1.v1registers->P;
            vu1.v1registers->P = _x + _y + _z + _w;
            vu1.PBusyCycles = 12;
        }  //---------- esum

        public static void LOWER_FCAND(VU1 vu1, ref VU_ICacheEntry ic) //FCAND
        {
            // fcand FCAND VI01, Imm24
            // 2-> Imm24,

            vu1.v1registers->VI[1] = (short)(((vu1.ClipFlag & 0xFFFFFFu) & (uint)ic.L_IMM24) != 0 ? 1 : 0);
        }  //---------- fcand

        public static void LOWER_FCEQ(VU1 vu1, ref VU_ICacheEntry ic) //FCEQ
        {
            // fceq FCEQ VI01, Imm24
            // 2-> Imm24,

            vu1.v1registers->VI[1] = (short)((vu1.ClipFlag & 0xFFFFFFu) == (uint)ic.L_IMM24 ? 1 : 0);
        }  //---------- fceq

        public static void LOWER_FCGET(VU1 vu1, ref VU_ICacheEntry ic) //FCGET
        {
            // fcget FCGET VI[it]
            // 1-> it

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] =
                    (short)(vu1.ClipFlag & 0x0FFFu);
        }  //---------- fcget

        public static void LOWER_FCOR(VU1 vu1, ref VU_ICacheEntry ic) //FCOR
        {
            // fcor FCOR VI01, Imm24
            // 2-> Imm24,

            vu1.v1registers->VI[1] = (short)((((vu1.ClipFlag & 0xFFFFFFu) | (uint)ic.L_IMM24) & 0xFFFFFFu) == 0xFFFFFFu ? 1 : 0);
        }  //---------- fcor

        public static void LOWER_FCSET(VU1 vu1, ref VU_ICacheEntry ic) //FCSET
        {
            // fcset FCSET Imm24
            // 1-> Imm24

            vu1.v1registers->CLIP = (uint)ic.L_IMM24;
            {
                int _clipIndex = vu1.v1registers->nextClipWrite & 3;
                vu1.v1registers->clipFlagPipe[_clipIndex] = vu1.v1registers->CLIP;
                vu1.v1registers->clipReadyCycle[_clipIndex] = vu1.v1registers->flagCycle + 4;
                vu1.v1registers->nextClipWrite = (_clipIndex + 1) & 3;
            }
        }  //---------- fcset

        public static void LOWER_FMAND(VU1 vu1, ref VU_ICacheEntry ic) //FMAND
        {
            // fmand FMAND VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] =
                    (short)((ushort)vu1.MACFlag &
                            (ushort)vu1.v1registers->VI[ic.L_IS]);
        }  //---------- fmand

        public static void LOWER_FMEQ(VU1 vu1, ref VU_ICacheEntry ic) //FMEQ
        {
            // fmeq FMEQ VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] =
                    (short)(((ushort)vu1.MACFlag ==
                             (ushort)vu1.v1registers->VI[ic.L_IS]) ? 1 : 0);
        }  //---------- fmeq

        public static void LOWER_FMOR(VU1 vu1, ref VU_ICacheEntry ic) //FMOR
        {
            // fmor FMOR VI[it], VI[is]
            // 2-> it,is

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] =
                    (short)((ushort)vu1.MACFlag |
                            (ushort)vu1.v1registers->VI[ic.L_IS]);
        }  //---------- fmor

        public static void LOWER_FSAND(VU1 vu1, ref VU_ICacheEntry ic) //FSAND
        {
            // fsand FSAND VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu1.v1registers->VI[ic.L_IT] =
                    (short)((vu1.StatusFlag & 0xFFFu) & imm);
            }
        }  //---------- fsand

        public static void LOWER_FSEQ(VU1 vu1, ref VU_ICacheEntry ic) //FSEQ
        {
            // fseq FSEQ VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu1.v1registers->VI[ic.L_IT] =
                    (short)(((vu1.StatusFlag & 0xFFFu) == imm) ? 1 : 0);
            }
        }  //---------- fseq

        public static void LOWER_FSOR(VU1 vu1, ref VU_ICacheEntry ic) //FSOR
        {
            // fsor FSOR VI[it], Imm12

            if (ic.L_IT != 0)
            {
                uint imm = (uint)(ic.L_IMM12 & 0xFFF);

                vu1.v1registers->VI[ic.L_IT] =
                    (short)((vu1.StatusFlag & 0xFFFu) | imm);
            }
        }  //---------- fsor

        public static void LOWER_FSSET(VU1 vu1, ref VU_ICacheEntry ic) //FSSET
        {
            // fsset FSSET Imm12

            uint imm = (uint)(ic.L_IMM12 & 0xFFF);

            uint status =
                (imm & 0xFC0u) |
                (vu1.v1registers->STATUS & 0x3Fu);

            vu1.QueueStatusFlagWrite(status);

        }  //---------- fsset

        public static void LOWER_IADD(VU1 vu1, ref VU_ICacheEntry ic) //IADD
        {
            // iadd IADD VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_ID] = (short)(vu1.v1registers->VI[ic.L_IS] + vu1.v1registers->VI[ic.L_IT]);
            }
        }  //---------- iadd

        public static void LOWER_IADDI(VU1 vu1, ref VU_ICacheEntry ic) //IADDI
        {
            // iaddi IADDI VI[it], VI[is], Imm5
            // 3-> it,is,Imm5

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_IT] = (short)(vu1.v1registers->VI[ic.L_IS] + ic.L_IMM5);
            }
        }  //---------- iaddi

        public static void LOWER_IADDIU(VU1 vu1, ref VU_ICacheEntry ic) //IADDIU
        {
            // iaddiu IADDIU VI[it], VI[is], Imm15
            // 3-> it,is,

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_IT] = (short)(vu1.v1registers->VI[ic.L_IS] + ic.L_IMM15);
            }
        }  //---------- iaddiu

        public static void LOWER_IAND(VU1 vu1, ref VU_ICacheEntry ic) //IAND
        {
            // iand IAND VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_ID] = (short)(vu1.v1registers->VI[ic.L_IS] & vu1.v1registers->VI[ic.L_IT]);
            }
        }  //---------- iand

        public static void LOWER_ILW(VU1 vu1, ref VU_ICacheEntry ic) //ILW
        {
            // ilw ILW.dest VI[it], Imm11(VI[is])dest
            int addr = (vu1.v1registers->VI[ic.L_IS] + ic.L_IMM11) & 0x3FF;

            if (ic.L_IT == 0)
                return;


            int baseWord = addr << 2;
            // ILW/ILWR's 4-bit dest field does NOT behave as a vector write mask.
            // Hardware turns it into a two-bit lane code: Y drives bit 0, Z drives bit 1;
            // X drives neither and W is not wired to the code.  W-only and dest=0 both
            // select lane W.  This also gives the hardware multi-bit cases (xy->y,
            // yz->w, xyz->w, xw->x, etc.).
            int lane = ((ic.L_DEST & 0xE) == 0)
                ? 3
                : ((ic.L_DEST & 0x4) != 0 ? 1 : 0) | ((ic.L_DEST & 0x2) != 0 ? 2 : 0);

            vu1.v1registers->VI[ic.L_IT] = (short)vu1.DataMem[baseWord + lane];
        }  //---------- ilw

        public static void LOWER_ILWR(VU1 vu1, ref VU_ICacheEntry ic) //ILWR
        {
            // ilwr ILWR.dest VI[it], (VI[is])dest
            int addr = vu1.v1registers->VI[ic.L_IS] & 0x3FF;

            if (ic.L_IT == 0)
                return;


            int baseWord = addr << 2;
            // ILW/ILWR's 4-bit dest field does NOT behave as a vector write mask.
            // Hardware turns it into a two-bit lane code: Y drives bit 0, Z drives bit 1;
            // X drives neither and W is not wired to the code.  W-only and dest=0 both
            // select lane W.  This also gives the hardware multi-bit cases (xy->y,
            // yz->w, xyz->w, xw->x, etc.).
            int lane = ((ic.L_DEST & 0xE) == 0)
                ? 3
                : ((ic.L_DEST & 0x4) != 0 ? 1 : 0) | ((ic.L_DEST & 0x2) != 0 ? 2 : 0);

            vu1.v1registers->VI[ic.L_IT] = (short)vu1.DataMem[baseWord + lane];
        }  //---------- ilwr

        public static void LOWER_IOR(VU1 vu1, ref VU_ICacheEntry ic) //IOR
        {
            // ior IOR VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_ID] = (short)(vu1.v1registers->VI[ic.L_IS] | vu1.v1registers->VI[ic.L_IT]);
            }
        }  //---------- ior

        public static void LOWER_ISUB(VU1 vu1, ref VU_ICacheEntry ic) //ISUB
        {
            // isub ISUB VI[id], VI[is], VI[it]
            // 3-> it,is,id

            if (ic.L_ID != 0)
            {
                {
                    int _bvr = ic.L_ID & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_ID] = (short)(vu1.v1registers->VI[ic.L_IS] - vu1.v1registers->VI[ic.L_IT]);
            }
        }  //---------- isub

        public static void LOWER_ISUBIU(VU1 vu1, ref VU_ICacheEntry ic) //ISUBIU
        {
            // isubiu ISUBIU VI[it], VI[is], Imm15
            // 3-> it,is,

            if (ic.L_IT != 0)
            {
                {
                    int _bvr = ic.L_IT & 0xF;
                    if (_bvr != 0)
                    {
                        if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                        {
                            vu1.VIRegNumber = _bvr;
                            vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                        }
                        vu1.VIBackupCycles = 2;
                    }
                }
                vu1.v1registers->VI[ic.L_IT] = (short)(vu1.v1registers->VI[ic.L_IS] - ic.L_IMM15);
            }
        }  //---------- isubiu

        public static void LOWER_ISW(VU1 vu1, ref VU_ICacheEntry ic) //ISW
        {
            // isw ISW.dest VI[it], Imm11(VI[is])dest
            int addr = (vu1.v1registers->VI[ic.L_IS] + ic.L_IMM11) & 0x3FF;
            uint value = (uint)(ushort)vu1.v1registers->VI[ic.L_IT];
            int baseWord = addr << 2;

            // Every enabled lane is written. Storing the zero-extended 16-bit VI
            // value also clears that lane's upper halfword, matching the VU store.

            if ((ic.L_DEST & 0x8) != 0) vu1.DataMem[baseWord + 0] = value;
            if ((ic.L_DEST & 0x4) != 0) vu1.DataMem[baseWord + 1] = value;
            if ((ic.L_DEST & 0x2) != 0) vu1.DataMem[baseWord + 2] = value;
            if ((ic.L_DEST & 0x1) != 0) vu1.DataMem[baseWord + 3] = value;

        }  //---------- isw

        public static void LOWER_ISWR(VU1 vu1, ref VU_ICacheEntry ic) //ISWR
        {
            // iswr ISWR.dest VI[it], (VI[is])dest
            int addr = vu1.v1registers->VI[ic.L_IS] & 0x3FF;
            uint value = (uint)(ushort)vu1.v1registers->VI[ic.L_IT];
            int baseWord = addr << 2;

            // Every enabled lane is written. Storing the zero-extended 16-bit VI
            // value also clears that lane's upper halfword, matching the VU store.

            if ((ic.L_DEST & 0x8) != 0) vu1.DataMem[baseWord + 0] = value;
            if ((ic.L_DEST & 0x4) != 0) vu1.DataMem[baseWord + 1] = value;
            if ((ic.L_DEST & 0x2) != 0) vu1.DataMem[baseWord + 2] = value;
            if ((ic.L_DEST & 0x1) != 0) vu1.DataMem[baseWord + 3] = value;

        }  //---------- iswr
public static void LOWER_LQ(VU1 vu1, ref VU_ICacheEntry ic) //LQ
        {
            // lq LQ.dest VF[ft]dest, Imm11(VI[is])
            // 5-> dest,dest,ft,is,Imm11

            int addr = (vu1.v1registers->VI[ic.L_IS] + ic.L_IMM11) & 0x3FF;

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            if ((ic.L_DEST & 0x8) != 0)
                vu1.v1registers->VF[ic.L_FT].uiX = vu1.DataMem[(addr << 2) + 0];

            if ((ic.L_DEST & 0x4) != 0)
                vu1.v1registers->VF[ic.L_FT].uiY = vu1.DataMem[(addr << 2) + 1];

            if ((ic.L_DEST & 0x2) != 0)
                vu1.v1registers->VF[ic.L_FT].uiZ = vu1.DataMem[(addr << 2) + 2];

            if ((ic.L_DEST & 0x1) != 0)
                vu1.v1registers->VF[ic.L_FT].uiW = vu1.DataMem[(addr << 2) + 3];
        }  //---------- lq

        public static void LOWER_LQD(VU1 vu1, ref VU_ICacheEntry ic) //LQD
        {
            // lqd LQD.dest VF[ft]dest, (--VI[is])
            // 4-> dest,dest,ft,

            int addr;

            if (ic.L_IS != 0)
            {
                int _bvr = ic.L_IS;

                if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                {
                    vu1.VIRegNumber = _bvr;
                    vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                }

                vu1.VIBackupCycles = 2;
                vu1.v1registers->VI[_bvr]--;

                addr = vu1.v1registers->VI[_bvr] & 0x3FF;
            }
            else
            {
                // VI0 is hardwired zero only for write-back.  The predecrement still
                // participates in effective-address formation: 0 - 1 wraps to 0xFFFF,
                // then VU1's 10-bit qword address mask selects qword 0x3FF.
                addr = 0x3FF;
            }

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            if ((ic.L_DEST & 0x8) != 0)
                vu1.v1registers->VF[ic.L_FT].uiX = vu1.DataMem[(addr << 2) + 0];

            if ((ic.L_DEST & 0x4) != 0)
                vu1.v1registers->VF[ic.L_FT].uiY = vu1.DataMem[(addr << 2) + 1];

            if ((ic.L_DEST & 0x2) != 0)
                vu1.v1registers->VF[ic.L_FT].uiZ = vu1.DataMem[(addr << 2) + 2];

            if ((ic.L_DEST & 0x1) != 0)
                vu1.v1registers->VF[ic.L_FT].uiW = vu1.DataMem[(addr << 2) + 3];
        }  //---------- lqd

        public static void LOWER_LQI(VU1 vu1, ref VU_ICacheEntry ic) //LQI
        {
            // lqi LQI.dest VF[ft]dest, (VI[is]++)
            // 4-> dest,dest,ft,

            int addr = vu1.v1registers->VI[ic.L_IS] & 0x3FF;

            if (ic.L_FT != 0 && !vu1.SuppressLowerVectorWrite)
            {
                if ((ic.L_DEST & 0x8) != 0)
                    vu1.v1registers->VF[ic.L_FT].uiX = vu1.DataMem[(addr << 2) + 0];

                if ((ic.L_DEST & 0x4) != 0)
                    vu1.v1registers->VF[ic.L_FT].uiY = vu1.DataMem[(addr << 2) + 1];

                if ((ic.L_DEST & 0x2) != 0)
                    vu1.v1registers->VF[ic.L_FT].uiZ = vu1.DataMem[(addr << 2) + 2];

                if ((ic.L_DEST & 0x1) != 0)
                    vu1.v1registers->VF[ic.L_FT].uiW = vu1.DataMem[(addr << 2) + 3];
            }

            if (ic.L_IS != 0)
            {
                int _bvr = ic.L_IS & 0xF;

                if (_bvr != 0)
                {
                    if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                    {
                        vu1.VIRegNumber = _bvr;
                        vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                    }

                    vu1.VIBackupCycles = 2;
                }

                vu1.v1registers->VI[ic.L_IS]++;
            }
        }  //---------- lqi

        public static void LOWER_MFIR(VU1 vu1, ref VU_ICacheEntry ic) //MFIR
        {
            // mfir MFIR.dest VF[ft]dest, VI[is]
            // 4-> dest,dest,ft,is

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            if ((ic.L_DEST & 0x8) != 0) vu1.v1registers->VF[ic.L_FT].iX = vu1.v1registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x4) != 0) vu1.v1registers->VF[ic.L_FT].iY = vu1.v1registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x2) != 0) vu1.v1registers->VF[ic.L_FT].iZ = vu1.v1registers->VI[ic.L_IS];
            if ((ic.L_DEST & 0x1) != 0) vu1.v1registers->VF[ic.L_FT].iW = vu1.v1registers->VI[ic.L_IS];
        }  //---------- mfir

        public static void LOWER_MFP(VU1 vu1, ref VU_ICacheEntry ic) //MFP
        {
            // mfp MFP.dest VF[ft]dest, P
            // 3-> dest,dest,ft

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            float p = vu1.PBusyCycles > 0 ? vu1.PreviousP : vu1.v1registers->P;

            if ((ic.L_DEST & 0x8) != 0) vu1.v1registers->VF[ic.L_FT].x = p;
            if ((ic.L_DEST & 0x4) != 0) vu1.v1registers->VF[ic.L_FT].y = p;
            if ((ic.L_DEST & 0x2) != 0) vu1.v1registers->VF[ic.L_FT].z = p;
            if ((ic.L_DEST & 0x1) != 0) vu1.v1registers->VF[ic.L_FT].w = p;
        }  //---------- mfp

        public static void LOWER_MOVE(VU1 vu1, ref VU_ICacheEntry ic) //MOVE
        {
            // move MOVE.dest VF[ft]dest, VF[fs]dest
            // 5-> dest,dest,dest,ft,fs

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            if ((ic.L_DEST & 0x8) != 0) vu1.v1registers->VF[ic.L_FT].x = vu1.v1registers->VF[ic.L_FS].x;
            if ((ic.L_DEST & 0x4) != 0) vu1.v1registers->VF[ic.L_FT].y = vu1.v1registers->VF[ic.L_FS].y;
            if ((ic.L_DEST & 0x2) != 0) vu1.v1registers->VF[ic.L_FT].z = vu1.v1registers->VF[ic.L_FS].z;
            if ((ic.L_DEST & 0x1) != 0) vu1.v1registers->VF[ic.L_FT].w = vu1.v1registers->VF[ic.L_FS].w;
        }  //---------- move

        public static void LOWER_MR32(VU1 vu1, ref VU_ICacheEntry ic) //MR32
        {
            // mr32 MR32.dest VF[ft]dest, VF[fs]dest
            // 5-> dest,dest,dest,ft,fs

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            float x = vu1.v1registers->VF[ic.L_FS].y;
            float y = vu1.v1registers->VF[ic.L_FS].z;
            float z = vu1.v1registers->VF[ic.L_FS].w;
            float w = vu1.v1registers->VF[ic.L_FS].x;

            if ((ic.L_DEST & 0x8) != 0) vu1.v1registers->VF[ic.L_FT].x = x;
            if ((ic.L_DEST & 0x4) != 0) vu1.v1registers->VF[ic.L_FT].y = y;
            if ((ic.L_DEST & 0x2) != 0) vu1.v1registers->VF[ic.L_FT].z = z;
            if ((ic.L_DEST & 0x1) != 0) vu1.v1registers->VF[ic.L_FT].w = w;
        }  //---------- mr32

        public static void LOWER_MTIR(VU1 vu1, ref VU_ICacheEntry ic) //MTIR
        {
            // mtir MTIR VI[it], VF[fs]fsf
            // 3-> fsf,it,fs

            if (ic.L_IT == 0)
                return;

            int _bvr = ic.L_IT & 0xF;

            if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
            {
                vu1.VIRegNumber = _bvr;
                vu1.VIOldValue = vu1.v1registers->VI[_bvr];
            }

            vu1.VIBackupCycles = 2;

            vu1.v1registers->VI[ic.L_IT] = (short)(
                ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].uiX :
                ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].uiY :
                ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].uiZ :
                                vu1.v1registers->VF[ic.L_FS].uiW);
        }  //---------- mtir

        public static void LOWER_RGET(VU1 vu1, ref VU_ICacheEntry ic) //RGET
        {
            // rget RGET.dest VF[ft]dest, R
            // 3-> dest,dest,ft

            if (ic.L_FT == 0 || vu1.SuppressLowerVectorWrite)
                return;

            vu1.FConvert.ui = vu1.v1registers->R;
            float r = vu1.FConvert.f;

            if ((ic.L_DEST & 0x8) != 0) vu1.v1registers->VF[ic.L_FT].x = r;
            if ((ic.L_DEST & 0x4) != 0) vu1.v1registers->VF[ic.L_FT].y = r;
            if ((ic.L_DEST & 0x2) != 0) vu1.v1registers->VF[ic.L_FT].z = r;
            if ((ic.L_DEST & 0x1) != 0) vu1.v1registers->VF[ic.L_FT].w = r;
        }  //---------- rget

        public static void LOWER_RINIT(VU1 vu1, ref VU_ICacheEntry ic) //RINIT
        {
            // R is always a normalized 1.x float; only the 23-bit mantissa is seeded.
            uint seed = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].uiX :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].uiY :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].uiZ :
                          vu1.v1registers->VF[ic.L_FS].uiW);
            vu1.v1registers->R = 0x3F800000u | (seed & 0x007FFFFFu);
        }  //---------- rinit

        public static void LOWER_RNEXT(VU1 vu1, ref VU_ICacheEntry ic) //RNEXT
        {
            // 23-bit VU LFSR. Feedback is bit 4 XOR bit 22 of the current R value.
            if (ic.L_FT == 0)
                return;

            uint mantissa = vu1.v1registers->R & 0x007FFFFFu;
            uint feedback = ((mantissa >> 4) ^ (mantissa >> 22)) & 1u;
            mantissa = ((mantissa << 1) | feedback) & 0x007FFFFFu;
            vu1.v1registers->R = 0x3F800000u | mantissa;

            if (vu1.SuppressLowerVectorWrite)
                return;

            uint r = vu1.v1registers->R;

            if ((ic.L_DEST & 0x8) != 0)
                vu1.v1registers->VF[ic.L_FT].uiX = r;

            if ((ic.L_DEST & 0x4) != 0)
                vu1.v1registers->VF[ic.L_FT].uiY = r;

            if ((ic.L_DEST & 0x2) != 0)
                vu1.v1registers->VF[ic.L_FT].uiZ = r;

            if ((ic.L_DEST & 0x1) != 0)
                vu1.v1registers->VF[ic.L_FT].uiW = r;
        }  //---------- rnext

        public static void LOWER_RSQRT(VU1 vu1, ref VU_ICacheEntry ic) //RSQRT
        {
            // rsqrt RSQRT Q, VF[fs]fsf, VF[ft]ftf
float fs = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].x :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].y :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].z :
                          vu1.v1registers->VF[ic.L_FS].w);
            float ft = (ic.L_FTF == 0 ? vu1.v1registers->VF[ic.L_FT].x :
             ic.L_FTF == 1 ? vu1.v1registers->VF[ic.L_FT].y :
             ic.L_FTF == 2 ? vu1.v1registers->VF[ic.L_FT].z :
                          vu1.v1registers->VF[ic.L_FT].w);
            vu1.FConvert.f = fs;
            uint _fsRaw = vu1.FConvert.ui;
            vu1.FConvert.f = ft;
            uint _ftRaw = vu1.FConvert.ui;
            float _fs = fs;
            vu1.FConvert.f = _fs;
            uint _fsBits = vu1.FConvert.ui;
            uint _fsExp = _fsBits & 0x7F800000u;
            if (_fsExp == 0u)
            {
                vu1.FConvert.ui = _fsBits & 0x80000000u;
                _fs = vu1.FConvert.f;
            }
            else if (_fsExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_fsBits & 0x80000000u) | 0x7F7FFFFFu;
                _fs = vu1.FConvert.f;
            }
            float _ft = ft;
            vu1.FConvert.f = _ft;
            uint _ftBits = vu1.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;
            if (_ftExp == 0u)
            {
                vu1.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu1.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu1.FConvert.ui = (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu1.FConvert.f;
            }
            uint pendingStatus = vu1.v1registers->STATUS & ~0x30u;
            float pendingQ;
            if (_ft == 0.0f)
            {
                pendingStatus |= 0x820u; // D + sticky DS
                if (_fs != 0.0f)
                {
                    vu1.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0xFF7FFFFFu : 0x7F7FFFFFu;
                    pendingQ = vu1.FConvert.f;
                }
                else
                {
                    vu1.FConvert.ui = (((_ftRaw ^ _fsRaw) & 0x80000000u) != 0u) ? 0x80000000u : 0u;
                    pendingQ = vu1.FConvert.f;
                    pendingStatus |= 0x410u; // I + sticky IS
                }
            }
            else
            {
                if (_ft < 0.0f)
                    pendingStatus |= 0x410u; // I + sticky IS
                float _root = System.Runtime.Intrinsics.X86.Sse.SqrtScalar(System.Runtime.Intrinsics.Vector128.CreateScalar(_ft < 0.0f ? -_ft : _ft)).GetElement(0);
                float _q = _fs / _root;
                vu1.FConvert.f = _q;
                uint _qBits = vu1.FConvert.ui;
                uint _qExp = _qBits & 0x7F800000u;
                if (_qExp == 0u)
                {
                    vu1.FConvert.ui = _qBits & 0x80000000u;
                    _q = vu1.FConvert.f;
                }
                else if (_qExp == 0x7F800000u)
                {
                    vu1.FConvert.ui = (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                    _q = vu1.FConvert.f;
                }
                pendingQ = _q;
            }
            vu1.PendingQ = pendingQ;
            vu1.PendingQStatus = pendingStatus;
            vu1.PendingQValid = true;
            vu1.QBusyCycles = 13;
        }  //---------- rsqrt

        public static void LOWER_RXOR(VU1 vu1, ref VU_ICacheEntry ic) //RXOR
        {
            uint source = (ic.L_FSF == 0 ? vu1.v1registers->VF[ic.L_FS].uiX :
             ic.L_FSF == 1 ? vu1.v1registers->VF[ic.L_FS].uiY :
             ic.L_FSF == 2 ? vu1.v1registers->VF[ic.L_FS].uiZ :
                          vu1.v1registers->VF[ic.L_FS].uiW);
            uint mantissa = (vu1.v1registers->R ^ source) & 0x007FFFFFu;
            vu1.v1registers->R = 0x3F800000u | mantissa;
        }  //---------- rxor

        public static void LOWER_SQ(VU1 vu1, ref VU_ICacheEntry ic) //SQ
        {
            // sq SQ.dest VF[fs]dest, Imm11(VI[it])
            // 5-> dest,dest,it,fs,Imm11

            int addr = (vu1.v1registers->VI[ic.L_IT] + ic.L_IMM11) & 0x3FF;

            if ((ic.L_DEST & 0x8) != 0)
                vu1.DataMem[(addr << 2) + 0] = vu1.v1registers->VF[ic.L_FS].uiX;

            if ((ic.L_DEST & 0x4) != 0)
                vu1.DataMem[(addr << 2) + 1] = vu1.v1registers->VF[ic.L_FS].uiY;

            if ((ic.L_DEST & 0x2) != 0)
                vu1.DataMem[(addr << 2) + 2] = vu1.v1registers->VF[ic.L_FS].uiZ;

            if ((ic.L_DEST & 0x1) != 0)
                vu1.DataMem[(addr << 2) + 3] = vu1.v1registers->VF[ic.L_FS].uiW;

        }  //---------- sq

        public static void LOWER_SQD(VU1 vu1, ref VU_ICacheEntry ic) //SQD
        {
            // sqd SQD.dest VF[fs]dest, (--VI[it])
            // 4-> dest,dest,fs,

            int addr;

            if (ic.L_IT != 0)
            {
                int _bvr = ic.L_IT;

                if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                {
                    vu1.VIRegNumber = _bvr;
                    vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                }

                vu1.VIBackupCycles = 2;
                vu1.v1registers->VI[_bvr]--;

                addr = vu1.v1registers->VI[_bvr] & 0x3FF;
            }
            else
            {
                // As with LQD, VI0 suppresses write-back but not the address decrement.
                // (--VI0) therefore addresses VU1 qword 0x3FF while VI0 itself remains 0.
                addr = 0x3FF;
            }

            if ((ic.L_DEST & 0x8) != 0)
                vu1.DataMem[(addr << 2) + 0] = vu1.v1registers->VF[ic.L_FS].uiX;

            if ((ic.L_DEST & 0x4) != 0)
                vu1.DataMem[(addr << 2) + 1] = vu1.v1registers->VF[ic.L_FS].uiY;

            if ((ic.L_DEST & 0x2) != 0)
                vu1.DataMem[(addr << 2) + 2] = vu1.v1registers->VF[ic.L_FS].uiZ;

            if ((ic.L_DEST & 0x1) != 0)
                vu1.DataMem[(addr << 2) + 3] = vu1.v1registers->VF[ic.L_FS].uiW;

        }  //---------- sqd

        public static void LOWER_SQI(VU1 vu1, ref VU_ICacheEntry ic) //SQI
        {
            // sqi SQI.dest VF[fs]dest, (VI[it]++)
            // 4-> dest,dest,fs,


            int addr = vu1.v1registers->VI[ic.L_IT] & 0x3FF;

            if ((ic.L_DEST & 0x8) != 0)
                vu1.DataMem[(addr << 2) + 0] = vu1.v1registers->VF[ic.L_FS].uiX;

            if ((ic.L_DEST & 0x4) != 0)
                vu1.DataMem[(addr << 2) + 1] = vu1.v1registers->VF[ic.L_FS].uiY;

            if ((ic.L_DEST & 0x2) != 0)
                vu1.DataMem[(addr << 2) + 2] = vu1.v1registers->VF[ic.L_FS].uiZ;

            if ((ic.L_DEST & 0x1) != 0)
                vu1.DataMem[(addr << 2) + 3] = vu1.v1registers->VF[ic.L_FS].uiW;

            if (ic.L_IT != 0)
            {
                int _bvr = ic.L_IT & 0xF;

                if (_bvr != 0)
                {
                    if (!(vu1.VIBackupCycles > 0 && vu1.VIRegNumber == _bvr))
                    {
                        vu1.VIRegNumber = _bvr;
                        vu1.VIOldValue = vu1.v1registers->VI[_bvr];
                    }

                    vu1.VIBackupCycles = 2;
                }

                vu1.v1registers->VI[ic.L_IT]++;
            }
        }  //---------- sqi

        public static void LOWER_SQRT(VU1 vu1, ref VU_ICacheEntry ic) //SQRT
        {
            // sqrt SQRT Q, VF[ft]ftf
            float ft =
                    ic.L_FTF == 0 ? vu1.v1registers->VF[ic.L_FT].x :
                    ic.L_FTF == 1 ? vu1.v1registers->VF[ic.L_FT].y :
                    ic.L_FTF == 2 ? vu1.v1registers->VF[ic.L_FT].z :
                                    vu1.v1registers->VF[ic.L_FT].w;

            float _ft = ft;

            vu1.FConvert.f = _ft;
            uint _ftBits = vu1.FConvert.ui;
            uint _ftExp = _ftBits & 0x7F800000u;

            if (_ftExp == 0u)
            {
                vu1.FConvert.ui = _ftBits & 0x80000000u;
                _ft = vu1.FConvert.f;
            }
            else if (_ftExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_ftBits & 0x80000000u) | 0x7F7FFFFFu;
                _ft = vu1.FConvert.f;
            }

            uint pendingStatus =
                vu1.v1registers->STATUS & ~0x30u;

            if (_ft < 0.0f)
                pendingStatus |= 0x410u; // I + sticky IS

            vu1.FConvert.f = _ft;
            vu1.FConvert.ui &= 0x7FFFFFFFu;
            float _sqrtInput = vu1.FConvert.f;

            float _q =
                System.Runtime.Intrinsics.X86.Sse
                    .SqrtScalar(
                        System.Runtime.Intrinsics.Vector128.CreateScalar(_sqrtInput))
                    .GetElement(0);

            vu1.FConvert.f = _q;
            uint _qBits = vu1.FConvert.ui;
            uint _qExp = _qBits & 0x7F800000u;

            if (_qExp == 0u)
            {
                vu1.FConvert.ui = _qBits & 0x80000000u;
                _q = vu1.FConvert.f;
            }
            else if (_qExp == 0x7F800000u)
            {
                vu1.FConvert.ui =
                    (_qBits & 0x80000000u) | 0x7F7FFFFFu;
                _q = vu1.FConvert.f;
            }

            vu1.PendingQ = _q;
            vu1.PendingQStatus = pendingStatus;
            vu1.PendingQValid = true;
            vu1.QBusyCycles = 7;
        }  //---------- sqrt

        public static void LOWER_WAITP(VU1 vu1, ref VU_ICacheEntry ic) //WAITP
        {
            // waitp WAITP
            // 1->

            vu1.WaitForP = true;
        }  //---------- waitp

        public static void LOWER_WAITQ(VU1 vu1, ref VU_ICacheEntry ic) //WAITQ
        {
            // waitq WAITQ
            // 1->

            vu1.WaitForQ = true;
        }  //---------- waitq

        public static void LOWER_XGKICK(VU1 vu1, ref VU_ICacheEntry ic) //XGKICK
        {
            // xgkick XGKICK VI[is]
            // 1-> is
            // VI contains a VU1 data-memory qword address. Queue the transfer rather
            // than reading memory immediately: the existing VU1 delay model gives
            // following microinstructions time to finish the GIF packet before PATH1
            // consumes it.
            ushort liveVi = (ushort)vu1.v1registers->VI[ic.L_IS];
            uint qwordAddress = (uint)liveVi & 0x3FFu;

            vu1.QueueXgkick(qwordAddress);
        }  //---------- xgkick

        public static void LOWER_XITOP(VU1 vu1, ref VU_ICacheEntry ic) //XITOP
        {
            // xitop XITOP VI[it]
            // 1-> it

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] = (short)vu1.v1registers->ITOP;
        }  //---------- xitop

        public static void LOWER_XTOP(VU1 vu1, ref VU_ICacheEntry ic) //XTOP
        {
            // xtop XTOP VI[it]
            // 1-> it

            if (ic.L_IT != 0)
                vu1.v1registers->VI[ic.L_IT] = (short)vu1.v1registers->TOP;
        }

    }
}
