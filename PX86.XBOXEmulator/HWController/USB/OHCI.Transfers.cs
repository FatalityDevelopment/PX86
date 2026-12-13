using System.Buffers.Binary;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class OHCI
    {
        // The PS2 OHCI ED/TD scheduling pattern, with Xbox physical DMA and
        // USB device routing through the enabled root and downstream ports.
        private readonly byte[] packetBuffer = new byte[1024];
        private int RunFrame()
        {
            if (hcca == 0) return 0;
            if (!ValidMemory(hcca,256)) return -2;
            uint number = frame;
            if (cpu.memory.Load(hcca+0x80,(byte*)&number,4)<0) return -2;
            // One frame's USB bit budget, including token/handshake overhead.
            // It limits only USB transactions, not processor scheduling.
            int budget = (int)((interval&0x3FFF)+1);
            if ((control&4)!=0)
            {
                uint head=0;
                if (cpu.memory.ReadDMA(hcca+((uint)frame&31)*4,(byte*)&head,4)<0) return -2;
                periodicCurrent=head&~15u;
                int result=ServiceList(ref periodicCurrent,true,ref budget);
                if(result<0)return result;
                periodicCurrent=0;
            }
            if ((control&0x10)!=0 && ((command&2)!=0 || controlCurrent!=0))
            {
                if(controlCurrent==0)controlCurrent=controlHead;
                int result=ServiceList(ref controlCurrent,false,ref budget);
                if(result<0)return result;
                if(result==0)command&=~2u; else command|=2;
            }
            if ((control&0x20)!=0 && ((command&4)!=0 || bulkCurrent!=0))
            {
                if(bulkCurrent==0)bulkCurrent=bulkHead;
                int result=ServiceList(ref bulkCurrent,false,ref budget);
                if(result<0)return result;
                if(result==0)command&=~4u; else command|=4;
            }
            if (doneDelay==0 && doneHead!=0 && (interrupts&2)==0)
            {
                uint done=doneHead;
                if((interrupts&enabled&~2u&0x4000007F)!=0)done|=1;
                if(cpu.memory.Load(hcca+132,(byte*)&done,4)<0)return -2;
                doneHead=0; doneDelay=7; interrupts|=2;
            }
            if(doneDelay>0 && doneDelay<7)doneDelay--;
            return 0;
        }
        // 0: list empty, 1: work remains, negative: malformed DMA schedule.
        private int ServiceList(ref uint address,bool periodic,ref int budget)
        {
            bool active=false;
            uint* ed=stackalloc uint[4];
            for(int n=0;(address&=~15u)!=0;n++)
            {
                if(n>=4096 || !ValidMemory(address,16) || cpu.memory.ReadDMA(address,(byte*)ed,16)<0)return -2;
                uint flags=ed[0],tail=ed[1]&~15u,head=ed[2],next=ed[3]&~15u;
                if((flags&0x4000)==0 && (head&1)==0 && (head&~15u)!=tail)
                {
                    // Isochronous endpoints are separate from general TDs. No
                    // isochronous device is attached to these buses.
                    if((flags&0x8000)!=0) { LastError=$"Xbox {irq} OHCI isochronous ED unavailable: {address:X8}";return -2; }
                    while((head&~15u)!=tail && (head&1)==0)
                    {
                        if(budget<=0)return 1;
                        int result=ServiceTd(address,flags,ref head,ref budget);
                        if(result<0)return result;
                        if(result==0 || periodic)break;
                    }
                    if((head&~15u)!=tail && (head&1)==0)active=true;
                }
                if(next==address)return -2;
                address=next;
            }
            return active?1:0;
        }
        // 0: endpoint yielded (NAK/retry/budget), 1: transaction advanced.
        private int ServiceTd(uint ed,uint edFlags,ref uint head,ref int budget)
        {
            uint td=head&~15u;
            uint* words=stackalloc uint[4];
            if(td==0 || !ValidMemory(td,16) || cpu.memory.ReadDMA(td,(byte*)words,16)<0)return -2;
            uint flags=words[0],cbp=words[1],next=words[2]&~15u,end=words[3];
            uint originalFlags=flags, originalCbp=cbp;
            int direction=(int)((edFlags>>11)&3);
            if(direction==0)direction=(int)((flags>>19)&3);
            int length=0;
            if(cbp!=0)
            {
                if((cbp&~4095u)==(end&~4095u))
                { if(end<cbp)return -2; length=(int)(end-cbp+1); }
                else length=(int)(4096-(cbp&4095)+(end&4095)+1);
            }
            int maxPacket=(int)((edFlags>>16)&0x7FF);
            if(maxPacket==0 || maxPacket>packetBuffer.Length || direction>2)return -2;
            int requested=Math.Min(length,maxPacket);
            int cost=(requested+13)*8;
            if((edFlags&0x2000)!=0)cost*=8;
            if(cost>budget){budget=0;return 0;}
            budget-=cost;
            Span<byte> packet=packetBuffer.AsSpan(0,requested);
            if(!TransferMemory(cbp,end,packet,false,direction!=2))return -2;
            USBDevice? device=null;
            for(int i=0;i<ports.Length;i++)
                if((ports[i]&0x117)==0x103 && rootDevices[i]?.Find((int)(edFlags&127)) is USBDevice found)
                { device=found;break; }
            int result=device==null?USBDevice.NoResponse:device.Transfer((int)((edFlags>>7)&15),direction,packet);
            if(result==USBDevice.Nak)return 0;
            int cc=0;
            if(result==USBDevice.Stall)cc=4;
            else if(result==USBDevice.Overrun)cc=8;
            else if(result<0)
            {
                uint errors=((flags>>26)&3)+1;
                if(errors<3)
                { uint retry=(flags&~0x0C000000u)|(errors<<26);return WriteWord(td,retry)<0?-2:0; }
                cc=5;
            }
            else if(result>requested)cc=8;
            else
            {
                if(direction==2 && !TransferMemory(cbp,end,packet[..result],true,true))return -2;
                int toggle=(flags&0x02000000)==0?(int)((head>>1)&1):(int)((flags>>24)&1);
                head=(head&~2u)|(uint)((toggle^1)<<1);
                flags=(flags&~0x0F000000u)|0x02000000u|(uint)((toggle^1)<<24);
                cbp=result==length?0:AdvanceBuffer(cbp,end,result);
                if(WriteWord(td+4,cbp)<0)return -2;
                if(result==requested && result<length)
                {
                    if(WriteWord(td,flags)<0 || WriteWord(ed+8,head)<0)return -2;
                    return 1;
                }
                if(result<length && (flags&0x40000)==0)cc=9;
            }
            head=next|(head&2)|(cc!=0?1u:0u);
            // A terminal device error retires with EC=3 for exhausted retries.
            // OHCI error retirement forces the done delay to zero even for a DI=7 TD.
            // Otherwise a halted ED can leave its only completion unreported.
            uint retiredFlags=(flags&0x03FFFFFFu)|((uint)cc<<28);
            if(cc==5)retiredFlags|=0x0C000000u;
            if(WriteWord(td,retiredFlags)<0 || WriteWord(ed+8,head)<0 || WriteWord(td+8,doneHead)<0)return -2;
            doneHead=td; doneDelay=cc!=0?0:Math.Min(doneDelay,(int)((flags>>21)&7));
            if(cc!=0)
            {
                FailedTransfers++;
                failedEd=ed; failedTd=td; failedEdFlags=edFlags; failedTdFlags=originalFlags;
                failedCbp=originalCbp; failedEnd=end; failedCondition=cc;
                failedSetupValid=direction==0 && packet.Length==8;
                failedSetup=failedSetupValid?BinaryPrimitives.ReadUInt64LittleEndian(packet):0;
            }
            CompletedTransfers++;
            return 1;
        }
        private static uint AdvanceBuffer(uint cbp,uint end,int count) =>
            (cbp&4095)+count>=4096?(end&~4095u)+((cbp+(uint)count)&4095):cbp+(uint)count;
        private bool TransferMemory(uint cbp,uint end,Span<byte> packet,bool write,bool copy)
        {
            if(packet.Length==0)return true;
            int first=Math.Min(packet.Length,4096-(int)(cbp&4095));
            uint second=end&~4095u;
            if(!ValidMemory(cbp,first) || (first<packet.Length && !ValidMemory(second,packet.Length-first)))return false;
            if(!copy)return true;
            fixed(byte* p=packet)
            {
                if(write)
                {
                    if(cpu.memory.Load(cbp,p,first)<0)return false;
                    if(first<packet.Length && cpu.memory.Load(second,p+first,packet.Length-first)<0)return false;
                }
                else
                {
                    if(cpu.memory.ReadDMA(cbp,p,first)<0)return false;
                    if(first<packet.Length && cpu.memory.ReadDMA(second,p+first,packet.Length-first)<0)return false;
                }
            }
            return true;
        }
        private static bool ValidMemory(uint address,int bytes)=>(ulong)address+(uint)bytes<=RAM.SIZE_RAM;
        private int WriteWord(uint address,uint value)=>cpu.memory.Load(address,(byte*)&value,4);
    }
}
