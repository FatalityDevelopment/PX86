namespace PX86;
public static partial class DSP56300
{
    public const int X0=4, X1=5, Y0=6, Y1=7, A0=8, B0=9, A2=10, B2=11, A1=12, B1=13, A=14, B=15;
    public const int R0=16, N0=24, M0=32, EP=42, VBA=48, SC=49, SZ=56, SR=57, OMR=58, SP=59, SSH=60, SSL=61, LA=62, LC=63;
    public static bool IsRegister(uint r) => r is >= 4 and <= 39 or 42 or 48 or 49 or >= 56 and <= 63;
    public static string RegisterName(uint r) => r switch
    {
        4=>"X0",5=>"X1",6=>"Y0",7=>"Y1",8=>"A0",9=>"B0",10=>"A2",11=>"B2",12=>"A1",13=>"B1",14=>"A",15=>"B",
        >=16 and <24 => $"R{r-16}", >=24 and <32 => $"N{r-24}", >=32 and <40 => $"M{r-32}",
        42=>"EP",48=>"VBA",49=>"SC",56=>"SZ",57=>"SR",58=>"OMR",59=>"SP",60=>"SSH",61=>"SSL",62=>"LA",63=>"LC",_=>"?"
    };
}
