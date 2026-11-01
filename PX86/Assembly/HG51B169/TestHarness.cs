using System;
using System.Diagnostics;
namespace PX86 {
public static unsafe partial class HG51B169 {
    public static string SelfTest() {
        int valid=0, errors=0, reversed=0; ICacheEntry cache=default;
        for(int w=0;w<65536;w++) {
            int ix=Fetch((ushort)w); if(ix<0) continue; valid++;
            if (FetchRegs((ushort)w,ix,&cache)!=2 || cache.Index!=ix || cache.Raw32!=(uint)w) { errors++;continue; }
            if (Assemble(Disassemble((ushort)w))==(uint)w) reversed++; else errors++;
        }
        const int N=32768; ushort[] data=new ushort[N]; Random r=new Random(5519);
        for(int i=0;i<N;i++)data[i]=(ushort)r.Next(65536);
        Stopwatch sw=Stopwatch.StartNew();long total=0,sum=0;
        while(sw.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){sum+=Fetch(data[i]);total++;}
        double first=total/sw.Elapsed.TotalSeconds;sw.Restart();total=0;
        while(sw.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){int ix=Fetch(data[i]);if(ix>=0)sum+=FetchRegs(data[i],ix,&cache);total++;}
        double second=total/sw.Elapsed.TotalSeconds;
        return $"HG51B169: {valid} legal opcode patterns, {reversed} exact text reversals, {errors} mismatches.\nFetch: {Rate(first)}\nFetch+FetchRegs: {Rate(second)}\nChecksum: {sum}";
    }
    private static string Rate(double v)=>v>=1e9?(v/1e9).ToString("F2")+"B/s":v>=1e6?(v/1e6).ToString("F2")+"M/s":(v/1e3).ToString("F2")+"K/s";
} }
