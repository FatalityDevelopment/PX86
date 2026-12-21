using System.Buffers.Binary;

namespace PX86.XBOXEmulator.HWController
{
    // USB 1.1 device protocol; independent address/configuration and endpoint-zero state
    // per attached device. All requests arrive through OHCI transactions.
    internal sealed partial class USBDevice
    {
        internal const int Nak = -1, Stall = -2, NoResponse = -3, Overrun = -4;
        private readonly XidController? pad;
        private readonly USBDevice?[] children;
        private readonly uint[] ports;
        private readonly int[] resets;
        private readonly byte[] device, configuration, hubDescriptor;
        private readonly byte[] data = new byte[256];
        private readonly byte[] report = new byte[20];
        private readonly byte[] previousReport = new byte[20];
        private int dataLength, dataOffset, expectedOut, pendingAddress, pendingConfiguration;
        private bool inRequest, controlActive, previousValid, remoteWake;
        private byte endpointHalt;
        internal int Address { get; private set; }
        internal int Configured { get; private set; }
        internal ushort LeftMotor { get; private set; }
        internal ushort RightMotor { get; private set; }
        internal long InputReports { get; private set; }
        private long controlReports;
        private ulong lastSetup;
        private int lastSetupResult;
        internal string ReadDebugState() =>
            $"addr={Address} cfg={Configured} controlActive={controlActive} lastSetup(bytes LE)={lastSetup:X16} result={lastSetupResult} reports={InputReports} controlReports={controlReports}" +
            (ports.Length == 0 ? string.Empty : $" ports {string.Join(" ", ports.Select((p, i) => $"{i + 1}:{p:X8}"))}");
        internal USBDevice(XidController pad)
        {
            this.pad = pad; children = []; ports = []; resets = []; hubDescriptor = [];
            device = [18,1,0x10,1,0,0,0,8,0x5e,4,0x89,2,0x20,1,0,0,0,1];
            configuration = [9,2,32,0,1,1,0,0x80,50, 9,4,0,0,2,0x58,0x42,0,0,
                7,5,0x81,3,32,0,4, 7,5,2,3,32,0,4];
            Reset();
        }
        internal USBDevice(int count, bool daughterboard)
        {
            children = new USBDevice?[count]; ports = new uint[count]; resets = new int[count];
            // TUSB2046 family on the 1.0 daughterboard; generic compound hub
            // function of the Controller S for the three downstream ports.
            device = daughterboard ? [18,1,0x10,1,9,0,0,8,0x51,4,0x46,0x20,0,1,0,0,0,1]
                                  : [18,1,0x10,1,9,0,0,8,0x5e,4,0x88,2,0,1,0,0,0,1];
            configuration = [9,2,25,0,1,1,0,(byte)(daughterboard ? 0xC0 : 0x80),0,
                9,4,0,0,1,9,0,0,0, 7,5,0x81,3,1,0,12];
            hubDescriptor = [9,0x29,(byte)count,(byte)(daughterboard ? 0 : 0x0D),0,10,0,(byte)(daughterboard ? 0 : 2),0xFF];
            Reset();
        }
        internal void Attach(int port, USBDevice child)
        {
            children[port] = child; ports[port] |= 0x10001;
        }
        internal void Detach(int port)
        {
            children[port] = null; ports[port] = 0;
        }
        internal void Reset()
        {
            Address = Configured = 0; pendingAddress = pendingConfiguration = -1;
            dataLength = dataOffset = expectedOut = 0; controlActive = previousValid = remoteWake = false;
            endpointHalt = 0; LeftMotor = RightMotor = 0;
            InputReports = controlReports = 0; lastSetup = 0; lastSetupResult = 0;
            for (int i=0;i<ports.Length;i++)
            {
                ports[i] = children[i] != null ? 0x10001u : 0u;
                resets[i] = 0; children[i]?.Reset();
            }
        }
        internal void AdvanceFrame()
        {
            for (int i=0;i<ports.Length;i++)
            {
                if (resets[i] != 0 && --resets[i] == 0)
                {
                    ports[i] &= ~0x10u;
                    if ((ports[i] & 0x101) == 0x101)
                    { children[i]?.Reset(); ports[i] |= 0x100002; }
                }
                if ((ports[i] & 0x103) == 0x103) children[i]?.AdvanceFrame();
            }
        }
        internal USBDevice? Find(int address)
        {
            if (Address == address) return this;
            if (Configured == 0) return null;
            for (int i=0;i<ports.Length;i++)
                if ((ports[i] & 0x117) == 0x103 && children[i]?.Find(address) is USBDevice found) return found;
            return null;
        }
        private static ushort Word(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16LittleEndian(s);
        private int Reply(ReadOnlySpan<byte> source, int requested)
        { dataLength = Math.Min(source.Length,requested); source[..dataLength].CopyTo(data); return 0; }
        private int ReplyWord(uint value, int size, int requested)
        { BinaryPrimitives.WriteUInt32LittleEndian(data,value); dataLength = Math.Min(size,requested); return 0; }
        private int Setup(ReadOnlySpan<byte> setup)
        {
            if (setup.Length != 8) { lastSetupResult = Stall; return Stall; }
            lastSetup = BinaryPrimitives.ReadUInt64LittleEndian(setup);
            byte type=setup[0], request=setup[1]; ushort value=Word(setup[2..]), index=Word(setup[4..]), length=Word(setup[6..]);
            dataOffset=dataLength=expectedOut=0; pendingAddress=pendingConfiguration=-1; controlActive=true; inRequest=(type&0x80)!=0;
            int result = Stall;
            switch (type,request)
            {
                case (0x80,6):
                    if (value==0x0100) result=Reply(device,length);
                    else if (value==0x0200) result=Reply(configuration,length);
                    else if (value==0x0300) result=ReplyWord(0x04090304,4,length);
                    break;
                case (0,5) when value<128 && index==0 && length==0: pendingAddress=value; result=0; break;
                case (0,9) when value<=1 && index==0 && length==0: pendingConfiguration=value; result=0; break;
                case (0x80,8): result=ReplyWord((uint)Configured,1,length); break;
                case (0x80,0): result=ReplyWord((uint)((configuration[7]&0x40)!=0?1:0) | (remoteWake?2u:0),2,length); break;
                case (0x81,0) when index==0: result=ReplyWord(0,2,length); break;
                case (0x82,0) when index==0 || index==0x80 || EndpointMask(index)!=0:
                    result=ReplyWord((uint)((endpointHalt&EndpointMask(index))!=0?1:0),2,length); break;
                case (0,1) when value==1: remoteWake=false; result=0; break;
                case (0,3) when value==1: remoteWake=true; result=0; break;
                case (2,1) when value==0 && EndpointMask(index)!=0: endpointHalt &= (byte)~EndpointMask(index); result=0; break;
                case (2,3) when value==0 && EndpointMask(index)!=0: endpointHalt |= EndpointMask(index); result=0; break;
                case (0x81,10) when index==0: result=ReplyWord(0,1,length); break;
                case (1,11) when index==0 && value==0: result=0; break;
                case (0xC1,6) when pad!=null && value==0x4200 && index==0:
                    result=Reply([16,0x42,0,1,1,2,20,6,255,255,255,255,255,255,255,255],length); break;
                case (0xC1,1) when pad!=null && index==0:
                    if (value==0x0100) { report.AsSpan().Fill(255); report[0]=0; report[1]=20; report[3]=0; result=Reply(report,length); }
                    else if (value==0x0200) result=Reply([0,6,255,255,255,255],length);
                    break;
                case (0xA1,1) when pad!=null && value==0x0100 && index==0 && length<=20:
                    pad.ReadReport(report); controlReports++; result=Reply(report,length); break;
                case (0x21,9) when pad!=null && value==0x0200 && index==0 && length==6: expectedOut=6; result=0; break;
                case (0xA0,6) when pad==null && (value>>8)==0x29: result=Reply(hubDescriptor,length); break;
                case (0xA0,0) when pad==null: result=ReplyWord(0,4,length); break;
                case (0x20,1) when pad==null && value<=1: result=0; break;
                case (0xA3,0) when pad==null && index>0 && index<=ports.Length: result=ReplyWord(ports[index-1],4,length); break;
                case (0x23,3) when pad==null && index>0 && index<=ports.Length: result=SetPort(index-1,value); break;
                case (0x23,1) when pad==null && index>0 && index<=ports.Length: result=ClearPort(index-1,value); break;
            }
            lastSetupResult = result;
            if (result<0) { controlActive=false; return result; }
            return 8;
        }
        private byte EndpointMask(int address) => pad!=null ? address switch {2=>(byte)1,0x81=>(byte)2,_=>(byte)0} : address==0x81 ? (byte)2 : (byte)0;
        private int SetPort(int i,int feature)
        {
            switch (feature)
            {
                case 1: if ((ports[i]&0x101)==0x101) ports[i]|=2; break;
                case 2: if ((ports[i]&2)!=0) ports[i]|=4; break;
                case 4: if ((ports[i]&0x101)==0x101) { ports[i]=(ports[i]&~6u)|0x10; resets[i]=10; } break;
                case 8: if ((ports[i]&0x100)==0 && children[i]!=null) ports[i]|=0x10001; ports[i]|=0x100; break;
                default: return Stall;
            }
            return 0;
        }
        private int ClearPort(int i,int feature)
        {
            switch(feature)
            {
                case 1: ports[i]&=~2u; break;
                case 2: if ((ports[i]&4)!=0) ports[i]=(ports[i]&~4u)|0x40000; break;
                case 8: ports[i]&=~0x117u; resets[i]=0; children[i]?.Reset(); break;
                case >=16 and <=20: ports[i]&=~(1u<<feature); break;
                default: return Stall;
            }
            return 0;
        }
        private int Motors(ReadOnlySpan<byte> packet)
        {
            if (packet.Length!=6 || packet[0]!=0 || packet[1]!=6) return Stall;
            LeftMotor=Word(packet[2..]); RightMotor=Word(packet[4..]); return 6;
        }
        internal int Transfer(int endpoint,int direction,Span<byte> packet)
        {
            if (endpoint==0)
            {
                if (direction==0) return Setup(packet);
                if (!controlActive) return Stall;
                if (inRequest && direction==2)
                { int n=Math.Min(packet.Length,dataLength-dataOffset); data.AsSpan(dataOffset,n).CopyTo(packet); dataOffset+=n; return n; }
                if (!inRequest && direction==1 && expectedOut!=0)
                { if (dataOffset+packet.Length>expectedOut) return Stall; packet.CopyTo(data.AsSpan(dataOffset)); dataOffset+=packet.Length; return packet.Length; }
                if (packet.Length!=0 || direction!=(inRequest?1:2)) return Stall;
                if (expectedOut!=0 && (dataOffset!=expectedOut || Motors(data.AsSpan(0,expectedOut))<0)) return Stall;
                if (pendingAddress>=0) Address=pendingAddress;
                if (pendingConfiguration>=0) { Configured=pendingConfiguration; endpointHalt=0; previousValid=false; }
                controlActive=false; return 0;
            }
            if (Configured==0 || direction==0) return Stall;
            int mask=EndpointMask(endpoint | (direction==2?0x80:0));
            if (mask==0 || (endpointHalt&mask)!=0) return Stall;
            if (pad!=null)
            {
                if (direction==1) return Motors(packet);
                pad.ReadReport(report);
                if (previousValid && report.AsSpan().SequenceEqual(previousReport)) return Nak;
                if (packet.Length<20) return Overrun;
                report.AsSpan().CopyTo(packet); report.CopyTo(previousReport,0); previousValid=true; InputReports++; return 20;
            }
            if (direction!=2 || packet.Length==0) return Stall;
            byte changes=0;
            for(int i=0;i<ports.Length;i++) if ((ports[i]&0x1F0000)!=0) changes|=(byte)(1<<(i+1));
            if (changes==0) return Nak;
            packet[0]=changes; return 1;
        }
    }
}
