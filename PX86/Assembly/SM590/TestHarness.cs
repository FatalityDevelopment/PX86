using System;
using System.Diagnostics;
namespace PX86 {public static unsafe partial class SM590 {
 public static string SelfTest() {
  byte[] code=new byte[2];int valid=0,errors=0,reversed=0;
  for(int op=0;op<256;op++) {int ix=Fetch((byte)op);if(ix<0)continue;
   valid++;code[0]=(byte)op;code[1]=0x42;ICacheEntry cache=default;
   if(FetchRegs(code,0,ix,&cache)<0||cache.Index!=ix||cache.Width!=WidthTable[op]){errors++;continue;}
   uint result=Assemble(Disassemble(code,0));
   uint target=(uint)op|(uint)(cache.Width==2?code[1]<<8:0);
   if(result==target)reversed++;else if(result==uint.MaxValue)errors++;
  }
  const int N=32768;byte[] samples=new byte[N*2];Random random=new Random(590);
  random.NextBytes(samples);ICacheEntry icache=default;Stopwatch watch=Stopwatch.StartNew();long sum=0,count=0;
  while(watch.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){sum+=Fetch(samples[i*2]);count++;}
  double first=count/watch.Elapsed.TotalSeconds;watch.Restart();count=0;
  while(watch.ElapsedTicks<Stopwatch.Frequency*5L)for(int i=0;i<N;i++){int offset=i*2;int ix=Fetch(samples[offset]);if(ix>=0)sum+=FetchRegs(samples,offset,ix,&icache);count++;}
  double second=count/watch.Elapsed.TotalSeconds;
  return $"SM590: {valid} legal opcodes, {reversed} exact text reversals, {errors} mismatches.\nFetch: {Rate(first)}\nFetch+FetchRegs: {Rate(second)}\nChecksum: {sum}";
 }
 private static string Rate(double n)=>n>=1e9?(n/1e9).ToString("F2")+"B/s":n>=1e6?(n/1e6).ToString("F2")+"M/s":(n/1e3).ToString("F2")+"K/s";
} }
