using System.Runtime.InteropServices;
using static PX86.DSP56300;
using O = PX86.DSP56300.OpIndexes;
using ICacheEntry = PX86.DSP56300.ICacheEntry;

namespace PX86.XBOXEmulator.DSP;

public sealed unsafe partial class DSP
{
    private static partial class JITx86_DSP56300
    {
        internal enum InlineKind : byte { None, Jump, Call, Return, Branch }
        internal readonly record struct InlinePlan(InlineKind Kind, uint Target);
        // Next: the P address execution continues at after this instruction
        // in its trace (a branch's fallthrough, a jump or call target, the
        // predicted return address).
        internal readonly record struct DecodedOp(ICacheEntry Op, uint PC, uint End, bool ControlsPC, bool Hardware, InlinePlan Inline, uint Next);
        internal readonly record struct Exit(int Count, uint PC, uint End, int Jump, uint Next);
        private const int TraceLimit = 48, InlineDepth = 4;

        // Everything a compile needs, made once with the recompiler and reused.
        internal sealed class Compiler
        {
            internal readonly X64DSPEmitter Emitter = new(0);
            internal readonly OpEmitter Op;
            internal readonly RegionEmitter Regions;
            internal readonly List<DecodedOp> Decoded = new(TraceLimit);
            internal readonly List<Exit> Edges = new(TraceLimit * 4), SideExits = new(TraceLimit * 4);
            internal readonly Stack<uint> Returns = new(InlineDepth);
            internal readonly HashSet<uint> Seen = new(TraceLimit * 2);
            internal readonly List<int> SelfSites = new(4), Misses = new(16);
            internal Compiler(DSP dsp)
            {
                Op = new(dsp, Emitter);
                Regions = new(dsp, Emitter, Decoded, Edges, SideExits);
            }
        }

        // A trace follows static control flow: an unconditional direct jump
        // or call continues at its target (not one already in the trace, so
        // loops are never unrolled), a return whose caller is in the trace
        // continues at the predicted address after checking the popped PC,
        // and a direct conditional branch leaves through a side exit when
        // taken. Every instruction still retires exactly as it would alone.
        private static InlinePlan PlanInline(in ICacheEntry o, uint pc, Stack<uint> returns, HashSet<uint> seen)
        {
            uint target;
            switch (o.Index)
            {
                case O.ASM_BRA: case O.ASM_BSR: case O.ASM_BCC:
                    if (o.Form % 3 == 2) return default;
                    target = (pc + o.Reg0) & 0xffffff; break;
                case O.ASM_JMP: case O.ASM_JSR: case O.ASM_JCC:
                    if (o.Form == 1) return default;
                    target = o.Reg0; break;
                case O.ASM_BRCLR: case O.ASM_BRSET: case O.ASM_JCLR: case O.ASM_JSET:
                    if (o.Form >= 48 || (o.Form & 3) != 3 || o.Reg0 >= 24 || o.Reg1 is SSH or SSL) return default;
                    target = o.Index is O.ASM_BRCLR or O.ASM_BRSET ? (pc + o.Reg2) & 0xffffff : o.Reg2; break;
                case O.ASM_RTS:
                    return returns.Count != 0 ? new(InlineKind.Return, returns.Peek()) : default;
                default:
                    return default;
            }
            if (target >= 4096) return default;
            if (o.Index is not (O.ASM_BRA or O.ASM_BSR or O.ASM_JMP or O.ASM_JSR)) return new(InlineKind.Branch, target);
            if (seen.Contains(target)) return default;
            if (o.Index is O.ASM_BSR or O.ASM_JSR) return returns.Count < InlineDepth ? new(InlineKind.Call, target) : default;
            return new(InlineKind.Jump, target);
        }

        // One persistent CFG entry per P-memory address. Active REP/DO
        // endpoints are handled by native retirement, never by recompilation.
        [UnmanagedCallersOnly]
        private static int Recompile(int unit)
        {
            DSP dsp = unit == 0 ? gp! : ep!;
            uint head = dsp.GlobalIndex;
            if (head >= 4096) return ErrorAtPC(dsp, "P-memory address unavailable");
            // Between blocks nothing refers to compiled code but the entry table.
            if (dsp.used > CodeLimit - CommitSize || dsp.usedOwners > OwnerCount - TraceLimit * 2)
            { int requested=dsp.nativeContext->DMARequested; dsp.ResetNative(); dsp.nativeContext->DMARequested=requested; }
            if (AnalyzeProgram(dsp) && dsp.entries[head]!=0 && dsp.entryVersions[head]==dsp.nativeContext->ProgramVersion) return 0;
            // Entered for other modes than its block was built for: after a few
            // times this address gets a block that asks for the modes each time.
            long programVersion=dsp.nativeContext->ProgramVersion;
            if (dsp.entries[head]!=0 && dsp.entryVersions[head]==programVersion && dsp.modeMisses[head]<ModeMissLimit) dsp.modeMisses[head]++;
            bool anyMode=dsp.modeMisses[head]>=ModeMissLimit;
            Compiler compiler = dsp.compiler!;
            X64DSPEmitter e = compiler.Emitter;
            e.Restart(dsp.used);
            List<DecodedOp> decoded = compiler.Decoded;
            List<Exit> edges = compiler.Edges, sideExits = compiler.SideExits;
            decoded.Clear(); edges.Clear(); sideExits.Clear();
            uint pc=head;
            byte[] liveOut=dsp.ccrLiveOut;
            bool[] loopEnds=dsp.loopEnds;
            bool programFacts=false;
            Stack<uint> returns = compiler.Returns;
            HashSet<uint> seen = compiler.Seen;
            returns.Clear(); seen.Clear();
            // Prefer the live hardware loop endpoint when building its body.
            // This is a compile-time boundary only: the normal entry guard
            // remains authoritative when LA/REP changes on a later execution.
            uint repeat = dsp.runState.RepeatRemaining != 0 ? dsp.runState.RepeatAddress : uint.MaxValue;
            uint loopEnd = (dsp.Reg[SR] & 0x8000) != 0 ? dsp.Reg[LA] : uint.MaxValue;
            bool inlineRepeat = false;
            ulong written = 0;
            var start = e.Mark();
            while(pc<4096 && decoded.Count<TraceLimit)
            {
                // Each P address appears once in a trace (the entry guard
                // checks REP and DO endpoints against its address range).
                if(seen.Contains(pc))break;
                // A marked word is never compiled: the trace ends before it, and a head on one
                // leaves the chain so the scheduler runs it in the interpreter.
                if(dsp.BreakpointCount!=0 && dsp.Breakpoints[pc].OpType!=0)
                { if(decoded.Count==0)return BreakPointOperation; break; }
                ICacheEntry op=default;
                int decode=PX86.DSP56300.Decode(dsp.pp[pc],pc+1<4096?dsp.pp[pc+1]:0,ref op);
                if(decode<0 || op.Width<1 || pc+(uint)op.Width>4096)
                { if(decoded.Count==0)return ErrorAtPC(dsp, "decode unavailable"); break; }
                uint end=pc+(uint)op.Width-1;
                seen.Add(pc);
                InlinePlan plan=PlanInline(op,pc,returns,seen);
                var mark=e.Mark();
                e.DeadCCR=~liveOut[pc]&AllCCR;
                OpEmitter emit=compiler.Op.Start(op,pc,-10000-decoded.Count,decoded.Count==0,plan);
                if(!emit.Emit())
                {
                    e.Rollback(mark);
                    if(decoded.Count==0)return ErrorAtPC(dsp, $"unimplemented emitter index={op.Index} form={op.Form} extension={(op.Width==2?dsp.pp[pc+1]:0):X6}");
                    break;
                }
                uint next=end+1;
                if(plan.Kind is InlineKind.Jump or InlineKind.Call) next=plan.Target;
                if(plan.Kind==InlineKind.Call) returns.Push(end+1);
                if(plan.Kind==InlineKind.Return) next=returns.Pop();
                if(emit.SideExit>=0) sideExits.Add(new(decoded.Count+1,pc,end,emit.SideExit,plan.Kind==InlineKind.Branch?plan.Target:uint.MaxValue));
                written|=emit.Written;
                decoded.Add(new(op,pc,end,emit.ControlsPC,emit.MayTouchHardware,plan,next));
                inlineRepeat = decoded.Count == 1 && pc == repeat && !emit.Terminal &&
                    !emit.ControlsPC && !emit.MayTouchHardware;
                bool loopBoundary = pc == repeat || end == loopEnd;
                pc=next;
                if(emit.Terminal || loopBoundary || end==4095) break;
                if(emit.MayTouchHardware){e.CheckEvent();edges.Add(new(decoded.Count,decoded[^1].PC,end,e.Jcc(5),next));}
            }
            if(decoded.Count==0)return ErrorAtPC(dsp, "empty native block");
            DecodedOp last=decoded[^1]; int count=decoded.Count;
            bool hardware=false;
            foreach(DecodedOp d in decoded) hardware|=d.Hardware||d.Op.Index is O.ASM_STOP or O.ASM_WAIT;
            long entries=(long)(nint)dsp.entries;
            RegionEmitter regions=compiler.Regions;
            regions.Start(liveOut,written);
            if(!anyMode)
            {
                e.Rollback(start); edges.Clear(); sideExits.Clear();
                bool loop=last.End==loopEnd && (dsp.Reg[SR]&0x10000)==0 && !last.ControlsPC &&
                    dsp.stackPC[dsp.runState.StackDepth]==head && dsp.runState.RepeatRemaining==0;
                int emitted=0;
                while(emitted<count)
                {
                    int next=regions.Emit(emitted,inlineRepeat?2:loop?1:0,count,(int)last.PC);
                    if(next!=emitted){emitted=next;continue;}
                    DecodedOp current=decoded[emitted];
                    e.DeadCCR=~liveOut[current.PC]&AllCCR;
                    OpEmitter emit=compiler.Op.Start(current.Op,current.PC,-10000-emitted,emitted==0,current.Inline);
                    if(!emit.Emit())return Error(dsp, "inconsistent emitter");
                    emitted++;
                    if(emit.SideExit>=0) sideExits.Add(new(emitted,current.PC,current.End,emit.SideExit,current.Inline.Kind==InlineKind.Branch?current.Inline.Target:uint.MaxValue));
                    if(current.Hardware && !(emitted==count && current.ControlsPC)){e.CheckEvent();edges.Add(new(emitted,current.PC,current.End,e.Jcc(5),current.Next));}
                }
                programFacts|=regions.UsesDeadFlags;
                // Every access that can raise an event has its own way out.
                hardware=last.Hardware && last.ControlsPC || last.Op.Index is O.ASM_STOP or O.ASM_WAIT;
            }
            if(inlineRepeat && !last.ControlsPC)e.SetPC((int)pc);
            List<int> selfSites=compiler.SelfSites;
            selfSites.Clear();
            if (inlineRepeat)
                e.RetireRepeat((int)last.PC, (int)last.End, dsp.used, dsp.tail, dsp.dispatch);
            else
            {
                // A guarded trace (count > 1) is never entered with an active REP.
                programFacts|=!loopEnds[last.End];
                selfSites.Add(e.RetireLinked(count,(int)last.PC,(int)last.End,dsp.tail,dsp.dispatch,hardware,last.ControlsPC?-1:(int)pc,entries,(int)head,
                    repeatPossible:count==1,loopPossible:loopEnds[last.End]));
            }
            regions.EmitStubs();
            programFacts|=EmitEdges(dsp,e,decoded,edges,sideExits,hardware,-10000,loopEnds,repeatPossible:count==1);

            // Native precise path handles an early loop endpoint or short budget.
            // Constant prefix counts are
            // charged on exits, never by incrementing a counter per opcode.
            int precise=e.Here;
            if(count>1)
            {
                e.InvalidateAccumulators();
                edges.Clear(); sideExits.Clear();
                for(int i=0;i<count;i++)
                {
                    if(i!=0)
                    {
                        e.Budget(i); DecodedOp previous=decoded[i-1];
                        edges.Add(new(i,previous.PC,previous.End,e.Jcc(14),decoded[i].PC)); // JLE
                    }
                    DecodedOp current=decoded[i];
                    e.DeadCCR=~liveOut[current.PC]&AllCCR;
                    OpEmitter emit=compiler.Op.Start(current.Op,current.PC,-20000-i,i==0,current.Inline);
                    if(!emit.Emit())return Error(dsp, "inconsistent precise emitter");
                    if(emit.SideExit>=0) sideExits.Add(new(i+1,current.PC,current.End,emit.SideExit,current.Inline.Kind==InlineKind.Branch?current.Inline.Target:uint.MaxValue));
                    if(i!=count-1)
                    {
                        if(current.Hardware) {e.CheckEvent();edges.Add(new(i+1,current.PC,current.End,e.Jcc(5),current.Next));}
                        e.LoopBoundary((int)current.PC,(int)current.End);
                        edges.Add(new(i+1,current.PC,current.End,e.Jcc(5),current.Next));
                    }
                }
                hardware|=last.Hardware;
                programFacts|=!loopEnds[last.End];
                selfSites.Add(e.RetireLinked(count,(int)last.PC,(int)last.End,dsp.tail,dsp.dispatch,hardware,last.ControlsPC?-1:(int)pc,entries,(int)head,
                    loopPossible:loopEnds[last.End]));
                programFacts|=EmitEdges(dsp,e,decoded,edges,sideExits,hardware,-20000,loopEnds,repeatPossible:true);
            }
            int entry=e.Here;
            foreach(int site in selfSites) if(site>=0) e.Patch(site,entry);
            // Dead condition codes and possible loop ends: this program version.
            List<int> misses=compiler.Misses;
            misses.Clear();
            if(e.DeadFlagsUsed||programFacts)misses.Add(e.ProgramVersion(programVersion));
            if(!anyMode)regions.EmitGuard(head,last.End,misses);
            if(count>1)
            {
                // An active REP target or DO endpoint inside the trace's address
                // range takes the precise path; one at the last instruction's
                // end is retired by its exit, as for a straight block.
                uint low=uint.MaxValue, high=0;
                foreach(DecodedOp d in decoded){low=Math.Min(low,d.PC);high=Math.Max(high,d.End);}
                uint earlyEnd=last.End==high?last.PC:high+1;
                e.Guard((int)low,(int)earlyEnd,precise);
                e.Budget(count); e.Patch(e.Jcc(12),precise); // JL
            }
            e.Jump(dsp.used);
            if(misses.Count!=0)
            {
                foreach(int site in misses) e.Patch(site);
                e.SetPC((int)head); e.Jump(dsp.miss);
            }
            if(!Publish(dsp, e)) return Error(dsp, "block publication or arena exhaustion");
            // Every decoded word owns the actual native entry. Writes unpublish
            // the entry itself; normal dispatch has no extra validity guard.
            HashSet<uint> owned=seen;
            owned.Clear();
            foreach(DecodedOp d in decoded)
                for(uint word=d.PC;word<=d.End;word++)
                {
                    if(owned.Add(word))dsp.AddOwner(word,dsp.entries+head,dsp.arena+entry);
                }
            dsp.entries[head]=dsp.arena+entry;
            dsp.entryVersions[head]=programVersion;
            return 0;
        }
        // Edges leave after Count instructions at the trace's next PC; side
        // exits leave a taken branch (at its static target, linked) or a
        // mispredicted return (PC already popped).
        // Returns whether a side exit relied on the possible loop ends.
        private static bool EmitEdges(DSP dsp, X64DSPEmitter e,List<DecodedOp> decoded,List<Exit> edges,List<Exit> sideExits,bool hardware,int faultBase,bool[] loopEnds,bool repeatPossible)
        {
            bool facts=false;
            foreach(var edge in edges)
            {e.Patch(edge.Jump);e.SetPC((int)edge.Next);e.Retire(edge.Count,(int)edge.PC,(int)edge.End,dsp.tail);}
            foreach(var exit in sideExits)
            {
                e.Patch(exit.Jump);
                int target=exit.Next==uint.MaxValue?-1:(int)exit.Next;
                facts|=!loopEnds[exit.End];
                e.RetireLinked(exit.Count,(int)exit.PC,(int)exit.End,dsp.tail,dsp.dispatch,hardware,target,(long)(nint)dsp.entries,
                    repeatPossible:repeatPossible,loopPossible:loopEnds[exit.End]);
            }
            for(int i=0;i<decoded.Count;i++)
                if(e.Resolve(faultBase-i,e.Here))e.Fault(i,(int)decoded[i].PC,dsp.exit);
            return facts;
        }

        internal sealed class OpEmitter
        {
            private readonly DSP dsp;
            private readonly X64DSPEmitter e;
            private ICacheEntry o;
            private uint pc;
            private int fault;
            private bool first;
            private int Next => (int)(pc+(uint)o.Width);
            public bool Terminal, ControlsPC, MayTouchHardware;
            public InlinePlan Inline;
            public int SideExit=-1;
            // Writes LA, SP or the stack directly: loops the static flow does not show.
            public bool Hazard;
            public ulong Written;
            private int Dest => (int)(o.Reg0&1);
            private bool Parallel => (o.Form&128)!=0;
            private static readonly uint[] XRegs=[X0,X1,A,B],YRegs=[Y0,Y1,A,B];
            private static readonly int[] ProductRegs=[X0,Y0,X1,Y1], ConstRegs=[Y1,X0,Y0,X1];
            private static readonly int[] ShiftRegs=[0,0,A1,B1,X0,Y0,X1,Y1];
            internal OpEmitter(DSP dsp,X64DSPEmitter e){this.dsp=dsp;this.e=e;}
            internal OpEmitter Start(in ICacheEntry o,uint pc,int fault,bool first,InlinePlan inline)
            {
                this.o=o;this.pc=pc;this.fault=fault;this.first=first;Inline=inline;
                Terminal=ControlsPC=MayTouchHardware=Hazard=false;SideExit=-1;Written=0;
                return this;
            }
            private void Acc(int n)=>e.ReadAcc((A0+n)*4,(A1+n)*4,(A2+n)*4);
            private void SetAcc(int n)=>e.WriteAcc((A0+n)*4,(A1+n)*4,(A2+n)*4);
            private bool ReadReg(uint r)
            {
                if(!IsRegister(r))return false;
                if(r is A or B)e.ReadAccWord((A0+(int)r-A)*4,(A1+(int)r-A)*4,(A2+(int)r-A)*4);
                else if(r is SSH or SSL){e.ReadStack(r==SSH?1:0,fault);Terminal=true;}
                else { e.ReadReg((int)r*4); if (r is A2 or B2) e.SignExtendByteWord(); }
                return true;
            }
            private bool WriteReg(uint r)
            {
                if(!IsRegister(r))return false;
                if(r is LA or SP or SSH or SSL)Hazard=true;
                Written|=1UL<<(int)r;
                if(r is A or B){e.WordToAcc();SetAcc((int)r-A);}
                else if(r is SSH or SSL){e.WriteStack(r==SSH?1:0,fault);Terminal=true;}
                else if(r==SP){e.WriteSP();Terminal=true;}
                else {e.WriteReg((int)r*4,r is A2 or B2?255:0xffffff); if(r is SR or LA or LC or SC)Terminal=true;}
                return true;
            }
            // Address result in EAX. No managed address-generation path.
            private int Address(uint field)
            {
                int r=(int)(field&7),mode=(int)(field>>3);
                if(mode==6)
                {
                    if(r is not (0 or 4)||o.Width!=2)return -1;
                    e.Imm((int)dsp.pp[pc+1]);return r==4?1:0;
                }
                e.ReadReg((R0+r)*4);
                if(mode==4)return 0;
                if(mode is 0 or 1 or 5){if(mode==0)e.StepReg1((N0+r)*4);else e.StepReg0((N0+r)*4);}
                else if(mode is 2 or 3 or 7)e.StepImm(mode==3?1:-1);
                else return -1;
                e.Offset((M0+r)*4);
                if(mode!=5)e.WriteReg((R0+r)*4,0xffffff);
                if(mode is 0 or 1 or 2 or 3)e.OldAddress();
                return 0;
            }
            private bool ReadLong(uint reg)
            {
                if(reg<4)
                {
                    int hi=reg==0?A1:reg==1?B1:reg==2?X1:Y1;
                    int lo=reg==0?A0:reg==1?B0:reg==2?X0:Y0;
                    e.ReadPair(lo*4,hi*4);return true;
                }
                if(reg<6){int n=(int)reg-4;e.ReadAccLong((A0+n)*4,(A1+n)*4,(A2+n)*4);return true;}
                if(reg>7)return false;
                if(!ReadReg(reg==6?(uint)A:B))return false;e.Save(72);
                if(!ReadReg(reg==6?(uint)B:A))return false;e.Save(56);
                e.Load(72);e.PackXY(56);return true;
            }
            private bool WriteLong(uint reg)
            {
                if(reg<4)
                {
                    int hi=reg==0?A1:reg==1?B1:reg==2?X1:Y1;
                    int lo=reg==0?A0:reg==1?B0:reg==2?X0:Y0;
                    e.WritePair(lo*4,hi*4);return true;
                }
                if(reg<6){e.Sign48();SetAcc((int)reg-4);return true;}
                if(reg>7)return false;
                e.Save(72);e.PairHigh();if(!WriteReg(reg==6?(uint)A:B))return false;
                e.Load(72);e.Mask24();return WriteReg(reg==6?(uint)B:A);
            }
            private bool MemoryRead(int space, uint? fixedAddress = null)
            {
                if (fixedAddress is uint address)
                {
                    if (space == 0 && address == 0xffffc5) { e.ReadFrameStatus(); return true; }
                    if (space == 0 && address == 0xffffb3) { e.Imm(0); return true; }
                    if (space == 0 && address < dsp.x.Length) { e.ReadFixedMemX((int)address * 4); return true; }
                    if (space == 0 && address - 0x1400 < (uint)dsp.mixLength) { e.ReadFixedMem(40,(int)(address - 0x1400) * 4); return true; }
                    if (space == 1 && address < dsp.y.Length) { e.ReadFixedMemY((int)address * 4); return true; }
                    if (space == 2 && address < 4096) { e.ReadFixedMemP((int)address * 4); return true; }
                }
                // ReadX either returns a value or exits directly to its fault edge.
                // Only writes can request DMA, stop a frame or set a normal event.
                if(space==0)e.ReadX(dsp.x.Length,dsp.mixLength,Next,fault);
                else if(space==1)e.ReadMemY(dsp.y.Length,fault);
                else if(space==2)e.ReadMemP(4096,fault);
                else return false;
                return true;
            }
            private bool MemoryWrite(int space,int slot)
            {
                if(space==0){e.WriteX(dsp.x.Length,dsp.mixLength,slot,Next,fault);MayTouchHardware=true;}
                else if(space==1)e.WriteMemY(dsp.y.Length,slot,fault);
                else if(space==2){e.WriteP(slot,fault);Terminal=true;}
                else return false;
                return true;
            }
            private bool Move(int space,uint reg,bool read,int addressMode,uint address)
            {
                uint? fixedAddress = addressMode == 0 ? address :
                    addressMode == 1 && address == 0x30 && o.Width == 2 ? dsp.pp[pc+1] : null;
                if (fixedAddress is uint absolute)
                {
                    if (read)
                    {
                        // MemoryRead emits the direct fixed access when possible;
                        // its dynamic path still needs EAX for peripherals.
                        if ((space == 0 && (absolute < dsp.x.Length || absolute - 0x1400 < (uint)dsp.mixLength || absolute is 0xffffc5 or 0xffffb3)) ||
                            (space == 1 && absolute < dsp.y.Length) || (space == 2 && absolute < 4096))
                            return MemoryRead(space, absolute) && WriteReg(reg);
                    }
                    else
                    {
                        if (space == 0 && absolute < dsp.x.Length)
                        { if (!ReadReg(reg)) return false; e.WriteFixedMemX((int)absolute * 4); return true; }
                        if (space == 0 && absolute - 0x1400 < (uint)dsp.mixLength)
                        { if (!ReadReg(reg)) return false; e.WriteFixedMix((int)(absolute - 0x1400) * 4); return true; }
                        if (space == 1 && absolute < dsp.y.Length)
                        { if (!ReadReg(reg)) return false; e.WriteFixedMemY((int)absolute * 4); return true; }
                    }
                }
                int immediate=0;
                if(addressMode==1)immediate=Address(address);
                else if(addressMode==2){e.ReadReg((R0+(int)o.Reg1)*4);e.AddImm((int)o.Reg2);e.Mask24();}
                else e.Imm((int)address);
                if(immediate<0)return false;
                if(read){if(immediate==0&&!MemoryRead(space,fixedAddress))return false;return WriteReg(reg);}
                if(immediate!=0)return false;
                e.Save(32);if(!ReadReg(reg))return false;e.Save(40);e.Load(32);return MemoryWrite(space,40);
            }
            private bool Source()
            {
                if(!Parallel && o.Index is (O.ASM_ADD or O.ASM_SUB or O.ASM_CMP or O.ASM_AND or O.ASM_OR or O.ASM_EOR))
                {e.Imm((int)o.Reg1);e.WordToAcc();return true;}
                uint r=(o.Reg0>>8)&255;
                if((o.Reg0&4)!=0){if(!IsRegister(r))return false;e.ReadReg((int)r*4);e.WordToAcc();}
                else if((o.Reg0&2)!=0)e.Data48((r==0?X0:Y0)*4,(r==0?X1:Y1)*4);
                else {if(r>1)return false;Acc((int)r);}
                return true;
            }
            private bool Arithmetic()
            {
                Acc(Dest);
                if(o.Index is O.ASM_ADDL or O.ASM_SUBL)e.ShiftL(1);
                if(o.Index is O.ASM_ADDR or O.ASM_SUBR)e.ShiftR(1);
                if(o.Index==O.ASM_CMPM)e.Abs();
                e.Save(64);if(!Source())return false;
                if(o.Index==O.ASM_CMPM)e.Abs();
                bool sub=o.Index is O.ASM_SUB or O.ASM_SUBL or O.ASM_SUBR or O.ASM_CMP or O.ASM_CMPM or O.ASM_SBC;
                if(sub){if(o.Index==O.ASM_SBC)e.Arithmetic11();else e.Arithmetic10();}else{if(o.Index==O.ASM_ADC)e.Arithmetic01();else e.Arithmetic00();}
                if(o.Index is O.ASM_CMP or O.ASM_CMPM)e.Flags11();
                else { e.SaturatingFlags11(); SetAcc(Dest); }
                return true;
            }
            private bool Product()
            {
                bool immediate=o.Index is O.ASM_MACI or O.ASM_MACRI or O.ASM_MPYI or O.ASM_MPYRI, mixed=o.Form==2||o.Index==O.ASM_DMAC;
                if(immediate)
                {e.ReadReg(ProductRegs[o.Reg2&3]*4);e.SignedWord();e.Scale(((long)((int)(o.Reg1<<8)>>8))*2);if((o.Reg2&4)!=0)e.Neg();}
                else if(Parallel)
                {
                    e.ProductSS((int)((o.Reg0>>8)&255)*4,(int)((o.Reg0>>16)&255)*4);if((o.Reg0&0x1000000)!=0)e.Neg();
                }
                else if(mixed)
                {
                    if(o.Reg1>=PairFirst.Length)return false;
                    uint mode=o.Reg2&3;
                    bool dmac=o.Index==O.ASM_DMAC;
                    if(dmac&&mode==1)return false;
                    int first=(int)PairFirst[o.Reg1]*4, second=(int)PairSecond[o.Reg1]*4;
                    if(dmac&&mode==0)e.ProductSS(first,second);
                    else if(dmac?mode!=3:mode==0)e.ProductSU(first,second);
                    else e.ProductUU(first,second);if((o.Reg2&4)!=0)e.Neg();
                }
                else
                {e.ReadReg(ConstRegs[o.Reg2&3]*4);e.SignedWord();e.Scale(o.Reg1 is >=1 and <=23?1L<<(24-(int)o.Reg1):0);if((o.Reg2&4)!=0)e.Neg();}
                if(o.Index is O.ASM_MAC or O.ASM_MACI or O.ASM_MACR or O.ASM_MACRI or O.ASM_DMAC)
                {
                    int lo=(A0+Dest)*4,mid=(A1+Dest)*4,hi=(A2+Dest)*4;
                    if(o.Index==O.ASM_DMAC)e.AccumulateProductShifted(lo,mid,hi);else e.AccumulateProduct(lo,mid,hi);
                }
                bool rounded=o.Index is O.ASM_MACR or O.ASM_MACRI or O.ASM_MPYR or O.ASM_MPYRI;
                if(rounded)e.Round();
                bool signed=immediate||Parallel||!mixed||(o.Index==O.ASM_DMAC&&(o.Reg2&3)==0);
                if(!signed)e.Flags01();else if(rounded)e.SaturatingRoundedFlags01();else e.SaturatingFlags01();
                SetAcc(Dest);return true;
            }
            private void Condition(uint cc)
            {
                switch(cc&7)
                {
                    case 0:e.CondBit(1);break;case 1:e.CondNV();break;case 2:e.CondBit(4);break;case 3:e.CondBit(8);break;
                    case 4:e.CondNR();break;case 5:e.CondBit(32);break;case 6:e.CondBit(64);break;case 7:e.CondNNZ();break;
                }
                if(cc<8)e.Invert();e.TestA();
            }
            private bool Jump(bool relative,bool conditional,bool call)
            {
                // JCC evaluates indirect EA before its condition, matching the ISA.
                if(relative)
                {
                    if(o.Form%3==2){e.ReadReg((R0+(int)o.Reg0)*4);e.AddImm((int)pc);e.Mask24();}
                    else e.Imm((int)((pc+o.Reg0)&0xffffff));
                }
                else if(o.Form==1){if(Address(o.Reg0)!=0)return false;}
                else e.Imm((int)o.Reg0);
                if(Inline.Kind==InlineKind.Jump)return true;
                if(Inline.Kind==InlineKind.Call){e.Push(Next,fault);return true;}
                if(Inline.Kind==InlineKind.Branch){Condition(o.Reg1);SideExit=e.Jcc(5);return true;}
                e.Save(32);e.SetPC(Next);
                int skip=-1;if(conditional){Condition(o.Reg1);skip=e.Jcc(4);}
                if(call)e.Push(Next,fault);e.Load(32);e.PCFromA();if(skip>=0)e.Patch(skip);
                Terminal=ControlsPC=true;return true;
            }
            private bool Bits()
            {
                int mode=o.Form>=48?4:o.Form&3,space=(int)((o.Reg3>>6)&1);
                if(o.Reg0>=24)return false;
                bool plainBranch=o.Index is O.ASM_BRSET or O.ASM_BRCLR or O.ASM_JSET or O.ASM_JCLR;
                bool relativeBranch=o.Index is O.ASM_BRSET or O.ASM_BRCLR;
                bool branchSet=o.Index is O.ASM_BRSET or O.ASM_JSET;
                uint target=relativeBranch?(pc+o.Reg2)&0xffffff:o.Reg2;
                if(first && plainBranch && target==pc && space==0 && mode==2 && o.Reg1==5)
                {
                    if(branchSet)e.PollBitSet(1<<(int)o.Reg0,dsp.exit);
                    else e.PollBitClear(1<<(int)o.Reg0,dsp.exit);
                }
                if(mode==3){if(!ReadReg(o.Reg1))return false;}
                else
                {
                    if(mode==1){if(Address(o.Reg1)!=0)return false;}
                    else e.Imm((int)(o.Reg1+(mode==2?0xffffc0u:mode==4?0xffff80u:0)));
                    e.Save(32);if(!MemoryRead(space, mode==1?null:o.Reg1+(mode==2?0xffffc0u:mode==4?0xffff80u:0)))return false;
                }
                int bit=1<<(int)o.Reg0;
                if(o.Index is O.ASM_BCLR or O.ASM_BCHG or O.ASM_BSET or O.ASM_BTST)
                {
                    e.CarryBit(bit);
                    if(o.Index==O.ASM_BTST)return true;
                    if(o.Index==O.ASM_BCLR)e.BitChange0(~bit);else if(o.Index==O.ASM_BSET)e.BitChange1(bit);else e.BitChange2(bit);
                    if(mode==3)return WriteReg(o.Reg1);
                    e.Save(40);e.Load(32);return MemoryWrite(space,40);
                }
                bool set=o.Index is O.ASM_BRSET or O.ASM_BSSET or O.ASM_JSET or O.ASM_JSSET;
                bool rel=o.Index is O.ASM_BRSET or O.ASM_BRCLR or O.ASM_BSSET or O.ASM_BSCLR;
                bool call=o.Index is O.ASM_BSSET or O.ASM_BSCLR or O.ASM_JSSET or O.ASM_JSCLR;
                if (Inline.Kind==InlineKind.Branch) {e.BitTest(bit);e.TestA();SideExit=e.Jcc(set?5:4);return true;}
                if (!call)
                {
                    int taken=(int)(rel?(pc+o.Reg2)&0xffffff:o.Reg2);
                    if(set)e.SelectBitSetPC(bit,Next,taken);else e.SelectBitClearPC(bit,Next,taken);
                    Terminal=ControlsPC=true;return true;
                }
                e.BitTest(bit);e.TestA();int skip=e.Jcc(set?4:5);e.SetPC(Next);
                if(call)e.Push(Next,fault);e.SetPC((int)(rel?(pc+o.Reg2)&0xffffff:o.Reg2));int done=e.Jmp();
                e.Patch(skip);e.SetPC(Next);e.Patch(done);Terminal=ControlsPC=true;return true;
            }
            private bool LoopCount()
            {
                if(o.Form==1)return ReadReg(o.Reg0);
                if(o.Form is 2 or 3)
                {if(o.Form==3){if(Address(o.Reg0)!=0)return false;}else e.Imm((int)o.Reg0);return MemoryRead((int)o.Reg2,o.Form==2?o.Reg0:null);}
                e.Imm((int)o.Reg0);return true;
            }
            private bool Peripheral()
            {
                uint op=o.Reg3,peripheral=0xffffc0+(op&63);
                int ps=(int)((op>>16)&1),space=(int)((op>>6)&1);bool to=(op&0x8000)!=0;
                if(o.Form is 3 or 4){peripheral=0xffff80+(op&63);ps=o.Form-3;}
                if(o.Form is 5 or 6){peripheral=0xffff80+((op>>1)&32)+(op&31);ps=o.Form-5;}
                if(o.Form is 0 or 5 or 6)return Move(ps,o.Reg0,!to,0,peripheral);
                if(o.Form==1)space=2;
                if(o.Form==7){space=2;peripheral=0xffff80+(op&63);ps=(int)((op>>6)&1);to=(op&0x4000)!=0;}
                int immediate=Address(o.Reg0);if(immediate<0)return false;
                if(to)
                {if(immediate==0&&!MemoryRead(space))return false;e.Save(40);e.Imm((int)peripheral);return MemoryWrite(ps,40);}
                if(immediate!=0)return false;
                e.Save(32);e.Imm((int)peripheral);if(!MemoryRead(ps,peripheral))return false;e.Save(40);e.Load(32);return MemoryWrite(space,40);
            }
            private bool Primary()
            {
                switch(o.Index)
                {
                    case O.ASM_NOP:return true;
                    case O.ASM_MOVE:return Parallel||Move((o.Form-1)>>1,o.Reg0,(o.Form&1)==0,2,0);
                    case O.ASM_MOVEC:
                        if(o.Form<2){e.Imm((int)o.Reg1);return WriteReg(o.Reg0);}
                        bool to=(o.Reg3&0x8000)!=0;
                        if(o.Form==4)return ReadReg(to?o.Reg1:o.Reg0)&&WriteReg(to?o.Reg0:o.Reg1);
                        return Move((int)((o.Reg3>>6)&1),o.Reg0,to,o.Form==2?1:0,o.Reg1);
                    case O.ASM_MOVEM:return Move(2,o.Reg0,(o.Reg3&0x8000)!=0,o.Form==1?1:0,o.Reg1);
                    case O.ASM_MOVEP:return Peripheral();
                    case O.ASM_ADD:
                    case O.ASM_ADC:case O.ASM_ADDL:case O.ASM_ADDR:case O.ASM_SUB:case O.ASM_SUBL:case O.ASM_SUBR:
                    case O.ASM_SBC:case O.ASM_CMP:case O.ASM_CMPM:return Arithmetic();
                    case O.ASM_MPY:case O.ASM_MPYR:case O.ASM_MPYI:case O.ASM_MPYRI:
                    case O.ASM_MAC:case O.ASM_MACR:case O.ASM_MACI:case O.ASM_MACRI:case O.ASM_DMAC:return Product();
                    case O.ASM_CLR:e.Imm(0);e.Flags01();SetAcc(Dest);return true;
                    case O.ASM_TST:Acc(Dest);e.Flags01();return true;
                    case O.ASM_TFR:if(!Source())return false;e.Flags00();SetAcc(Dest);return true;
                    case O.ASM_ABS:case O.ASM_NEG:case O.ASM_RND:case O.ASM_INC:case O.ASM_DEC:
                        Acc(Dest);if(o.Index==O.ASM_ABS)e.Abs();else if(o.Index==O.ASM_NEG)e.Neg();else if(o.Index==O.ASM_RND)e.Round();
                        else {e.Save(64);e.Imm64(o.Index==O.ASM_INC?1:-1);e.AddOld();}
                        if(o.Index==O.ASM_RND)e.SaturatingRoundedFlags01();else e.SaturatingFlags01();SetAcc(Dest);return true;
                    case O.ASM_AND:case O.ASM_OR:case O.ASM_EOR:case O.ASM_NOT:
                        if(o.Index==O.ASM_NOT)e.ReadReg((A1+Dest)*4);else if(!Parallel)e.Imm((int)o.Reg1);else {if(!Source())return false;e.MidToA();}
                        switch(o.Index){case O.ASM_AND:e.MidLogic0((A1+Dest)*4);break;case O.ASM_OR:e.MidLogic1((A1+Dest)*4);break;case O.ASM_EOR:e.MidLogic2((A1+Dest)*4);break;default:e.MidLogic3((A1+Dest)*4);break;}return true;
                    case O.ASM_ANDI:
                        e.AndReg((o.Reg0<2?SR:OMR)*4,(int)(o.Reg0==0?0xff00ff|(o.Reg1<<8):0xffff00|o.Reg1));Terminal=true;return true;
                    case O.ASM_ORI:e.OrReg((o.Reg0<2?SR:OMR)*4,(int)(o.Reg0==0?o.Reg1<<8:o.Reg1));Terminal=true;return true;
                    case O.ASM_ASL:case O.ASM_ASR:case O.ASM_LSL:case O.ASM_LSR:
                        int shift=Parallel?1:(int)o.Reg1,src=Parallel?Dest:(int)o.Reg2;
                        bool variable=!Parallel&&o.Form!=1;
                        if(shift<0||shift>63||src>1||variable&&shift>=ShiftRegs.Length)return false;
                        bool left=o.Index is O.ASM_ASL or O.ASM_LSL;
                        if(o.Index is O.ASM_ASL or O.ASM_ASR)
                        {Acc(src);if(variable)e.ShiftArithmeticReg(ShiftRegs[shift]*4,left?1:0);else e.ShiftArithmetic(shift,left?1:0);e.SaveOverflow();e.Flags10();e.LoadOverflow();e.ExplicitOverflow();SetAcc(Dest);}
                        else {if(src!=Dest){Acc(src);SetAcc(Dest);}e.ReadReg((A1+src)*4);if(variable)e.ShiftLogicalReg((A1+Dest)*4,ShiftRegs[shift]*4,left?1:0);else e.ShiftLogical((A1+Dest)*4,shift,left?1:0);}
                        return true;
                    case O.ASM_BRA:case O.ASM_BCC:case O.ASM_BSR:case O.ASM_BSCC:
                        return Jump(true,o.Index is O.ASM_BCC or O.ASM_BSCC,o.Index is O.ASM_BSR or O.ASM_BSCC);
                    case O.ASM_JMP:case O.ASM_JCC:case O.ASM_JSR:case O.ASM_JSCC:
                        return Jump(false,o.Index is O.ASM_JCC or O.ASM_JSCC,o.Index is O.ASM_JSR or O.ASM_JSCC);
                    case O.ASM_BCHG:case O.ASM_BCLR:case O.ASM_BSET:case O.ASM_BTST:
                    case O.ASM_BRCLR:case O.ASM_BRSET:case O.ASM_BSCLR:case O.ASM_BSSET:
                    case O.ASM_JCLR:case O.ASM_JSET:case O.ASM_JSCLR:case O.ASM_JSSET:return Bits();
                    case O.ASM_RTS:case O.ASM_RTI:
                        e.Pop(o.Index==O.ASM_RTI?1:0,fault);
                        if(Inline.Kind==InlineKind.Return){e.ComparePC((int)Inline.Target);SideExit=e.Jcc(5);return true;}
                        Terminal=ControlsPC=true;return true;
                    case O.ASM_DO:case O.ASM_DOR:
                        if(o.Form==4)e.ReadReg(LC*4);else if(!LoopCount())return false;
                        e.SetPC(Next);e.LoopCount(o.Form==4?0x10000:0,(int)(o.Index==O.ASM_DOR?(pc+o.Reg1)&0xffffff:o.Reg1),Next,fault);Terminal=ControlsPC=true;return true;
                    case O.ASM_ENDDO:e.EndLoop(fault);Terminal=true;return true;
                    case O.ASM_REP:if(!LoopCount())return false;e.Repeat(Next);Terminal=true;return true;
                    case O.ASM_LRA:
                        if(o.Form==0){e.ReadReg((R0+(int)o.Reg1)*4);e.AddImm((int)pc);}else e.Imm((int)(pc+o.Reg1));e.Mask24();return WriteReg(o.Reg0);
                    case O.ASM_LUA:
                        int r=(int)(o.Reg1&7);e.ReadReg((R0+r)*4);
                        if(o.Form==0){e.AddImm((int)o.Reg2);e.Mask24();}
                        else {int m=(int)(o.Reg1>>3);if(m<2){if(m==0)e.StepReg1((N0+r)*4);else e.StepReg0((N0+r)*4);}else e.StepImm(m==2?-1:m==3?1:0);e.Offset((M0+r)*4);}
                        return WriteReg(o.Reg0);
                    case O.ASM_BRKCC:
                        e.SetPC(Next);Condition(o.Reg0);int skipBreak=e.Jcc(4);e.CheckLoop();e.Patch(e.Jcc(4),fault);
                        e.ReadReg(LA*4);e.AddImm(1);e.Mask24();e.Save(32);e.EndLoop(fault);e.Load(32);e.PCFromA();e.Patch(skipBreak);Terminal=ControlsPC=true;return true;
                    case O.ASM_CLB:Acc((int)o.Reg1);e.CLB();e.ZNFlags();e.ShiftL(24);SetAcc((int)o.Reg0);return true;
                    case O.ASM_CMPU:
                        Acc((int)o.Reg0);e.Mask48();e.Save(64);
                        if(o.Reg1==0){Acc((int)o.Reg0^1);e.Mask48();}
                        else {if(o.Reg1<4||o.Reg1>7)return false;e.ReadReg(ProductRegs[o.Reg1-4]*4);e.UnsignedWordToAcc();}
                        e.Arithmetic10();e.Flags11();return true;
                    case O.ASM_DIV:
                        if(o.Reg1>=ProductRegs.Length)return false;
                        Acc((int)o.Reg0);e.Save(64);e.ReadReg(ProductRegs[o.Reg1]*4);e.WordToAcc();e.Divide();SetAcc((int)o.Reg0);return true;
                    case O.ASM_EXTRACT:case O.ASM_EXTRACTU:case O.ASM_INSERT:
                        if(o.Form==0){if(o.Reg1>=ShiftRegs.Length)return false;e.ReadReg(ShiftRegs[o.Reg1]*4);}else e.Imm((int)o.Reg1);
                        e.Save(64);
                        if(o.Index==O.ASM_INSERT)
                        {if(o.Reg2>=FieldRegisters.Length)return false;Acc((int)o.Reg0);e.Save(72);e.ReadReg(FieldRegisters[o.Reg2]*4);e.SignedWord();e.InsertField();}
                        else {Acc((int)o.Reg2);e.ExtractField(o.Index==O.ASM_EXTRACT?1:0);}
                        e.ZNFlags();SetAcc((int)o.Reg0);return true;
                    case O.ASM_MAX:case O.ASM_MAXM:
                        Acc(0);e.Save(64);Acc(1);e.CompareMaximum(o.Index==O.ASM_MAXM?1:0);int skipMax=e.Jcc(4);e.Load(64);SetAcc(1);e.Patch(skipMax);return true;
                    case O.ASM_MERGE:
                        if(o.Reg1>=ShiftRegs.Length)return false;e.ReadReg(ShiftRegs[o.Reg1]*4);e.MergeMid((A1+(int)o.Reg0)*4);return true;
                    case O.ASM_NORM:Acc((int)o.Reg0);e.Norm((R0+(int)o.Reg1)*4);e.Flags01();SetAcc((int)o.Reg0);return true;
                    case O.ASM_NORMF:
                        if(o.Reg1>=ShiftRegs.Length)return false;Acc((int)o.Reg0);e.NormF(ShiftRegs[o.Reg1]*4);e.SaveOverflow();e.Flags00();e.LoadOverflow();e.ExplicitOverflow();SetAcc((int)o.Reg0);return true;
                    case O.ASM_ROL:case O.ASM_ROR:e.RotateMid((A1+Dest)*4,o.Index==O.ASM_ROL?1:0);return true;
                    case O.ASM_TCC:
                        Condition(o.Reg0);int skipTcc=e.Jcc(4);
                        if(o.Form!=2){int dest=(int)(o.Reg1&1),source=(int)(o.Reg1>>1);if(source==0)Acc(dest^1);else {if(source<4||source>7)return false;e.ReadReg(ProductRegs[source-4]*4);e.WordToAcc();}SetAcc(dest);}
                        if(o.Form!=0){e.ReadReg((R0+(int)(o.Reg2&7))*4);e.WriteReg((R0+(int)(o.Reg2>>3))*4,0xffffff);}e.Patch(skipTcc);return true;
                    case O.ASM_VSL:
                        if(Address(o.Reg1)!=0)return false;e.Save(32);e.ReadReg((A1+(int)o.Reg0)*4);e.Save(40);e.Load(32);if(!MemoryWrite(0,40))return false;
                        e.ReadReg((A0+(int)o.Reg0)*4);e.VSLWord((int)o.Reg2);e.Save(40);e.Load(32);return MemoryWrite(1,40);
                    case O.ASM_STOP:e.Stop();Terminal=true;return true;
                    case O.ASM_WAIT:e.Wait();Terminal=true;return true;
                    default:return false;
                }
            }
            // Each parallel source is captured before its ALU, and destinations
            // commit only after it. Stack slots are native scratch, not RAM snapshots.
            private bool Capture(int space,uint field,uint reg,bool read,int addressSlot,int valueSlot,bool indirect)
            {
                int immediate=0;if(indirect)immediate=Address(field);else e.Imm((int)field);
                if(immediate<0||(!read&&immediate!=0))return false;
                e.Save(addressSlot);
                if(read){if(immediate==0&&!MemoryRead(space,indirect?null:field))return false;}
                else if(!ReadReg(reg))return false;
                e.Save(valueSlot);return true;
            }
            private bool Commit(int space,uint reg,bool read,int addressSlot,int valueSlot)
            {
                if(read){e.Load(valueSlot);return WriteReg(reg);}
                e.Load(addressSlot);return MemoryWrite(space,valueSlot);
            }
            // An instruction that executes part of itself conditionally (Tcc,
            // MAX, IFcc) leaves the accumulator copies unknown at its end.
            public bool Emit()
            {
                bool ok=EmitBody();
                if(o.Index is O.ASM_TCC or O.ASM_MAX or O.ASM_MAXM||Parallel&&(o.Form&127) is 11 or 12)e.InvalidateAccumulators();
                return ok;
            }
            private bool EmitBody()
            {
                if(!Parallel||o.Form==128)return Primary();
                uint move=o.Reg1;
                switch(o.Form&127)
                {
                    case 1:if(!ReadReg(o.Reg1))return false;e.Save(40);if(!Primary())return false;e.Load(40);return WriteReg(o.Reg2);
                    case 2:if(!Primary())return false;e.Imm((int)(o.Reg1 is >=4 and <=7 or 14 or 15?o.Reg2<<16:o.Reg2));return WriteReg(o.Reg1);
                    case 3:
                        int space=(int)((o.Reg3>>19)&1);bool read=(o.Reg3&0x8000)!=0;
                        return Capture(space,o.Reg2,o.Reg1,read,32,40,(o.Reg3&0x4000)!=0)&&Primary()&&Commit(space,o.Reg1,read,32,40);
                    case 4:return Address((o.Reg3>>8)&31)>=0&&Primary();
                    case 5:
                        uint xr=move&7,yr=((move>>5)&3)|((xr^4)&4),xm=(move>>3)&3,ym=(move>>12)&3;
                        uint xreg=XRegs[(move>>10)&3],yreg=YRegs[(move>>8)&3];bool xread=(move&128)!=0,yread=(move&0x4000)!=0;
                        // Both effective addresses are calculated before either read.
                        if(Address(((xm==0?4:xm)<<3)|xr)!=0)return false;e.Save(32);
                        if(Address(((ym==0?4:ym)<<3)|yr)!=0)return false;e.Save(48);
                        if(xread){e.Load(32);if(!MemoryRead(0))return false;}else if(!ReadReg(xreg))return false;e.Save(40);
                        if(yread){e.Load(48);if(!MemoryRead(1))return false;}else if(!ReadReg(yreg))return false;e.Save(56);
                        return Primary()&&Commit(0,xreg,xread,32,40)&&Commit(1,yreg,yread,48,56);
                    case 6:case 7:
                        int sp=(o.Form&127)==6?0:1;
                        uint reg=sp==0?XRegs[(move>>10)&3]:YRegs[(move>>8)&3];
                        uint acc=(uint)A+(sp==0?(move>>9)&1:(move>>11)&1);
                        uint second=(uint)(sp==0?Y0:X0)+(sp==0?(move>>8)&1:(move>>10)&1);bool rd=(move&128)!=0;
                        if(!ReadReg(acc))return false;e.Save(56);
                        if(!Capture(sp,move&63,reg,rd,32,40,true)||!Primary()||!Commit(sp,reg,rd,32,40))return false;
                        e.Load(56);return WriteReg(second);
                    case 8:case 9:
                        int s=(o.Form&127)==8?0:1;uint a=(uint)A+((move>>8)&1);
                        if(Address(move&63)!=0)return false;e.Save(32);if(!ReadReg(a))return false;e.Save(40);
                        e.ReadReg((s==0?X0:Y0)*4);e.Save(56);if(!Primary())return false;
                        e.Load(32);if(!MemoryWrite(s,40))return false;e.Load(56);return WriteReg(a);
                    case 10:
                        uint lr=((move>>9)&4)|((move>>8)&3);bool lread=(move&128)!=0;
                        if((move&64)!=0){if(Address(move&63)!=0)return false;}else e.Imm((int)(move&63));e.Save(32);
                        if(lread)
                        {if(!MemoryRead(0))return false;e.Save(40);e.Load(32);if(!MemoryRead(1))return false;e.Save(56);e.Load(40);e.PackXY(56);}
                        else if(!ReadLong(lr))return false;
                        e.Save(40);if(!Primary())return false;
                        e.Load(40);if(lread)return WriteLong(lr);
                        e.PairHigh();e.Save(56);e.Load(32);if(!MemoryWrite(0,56))return false;
                        e.Load(40);e.Mask24();e.Save(56);e.Load(32);return MemoryWrite(1,56);
                    case 11:case 12:
                        if((o.Form&127)==11)e.SaveCCR();Condition(o.Reg1&15);int skip=e.Jcc(4);
                        if(!Primary())return false;if((o.Form&127)==11)e.RestoreCCR();e.Patch(skip);return true;
                    default:return false;
                }
            }
        }
    }
}
