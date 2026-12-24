using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Diagnostics;

class PackFrames {
    [DllImport("cabinet.dll")] static extern bool CreateCompressor(uint algorithm, IntPtr allocator,out IntPtr handle);
    [DllImport("cabinet.dll")] static extern bool CreateDecompressor(uint algorithm,IntPtr allocator,out IntPtr handle);
    [DllImport("cabinet.dll")] static extern bool CloseCompressor(IntPtr handle);
    [DllImport("cabinet.dll")] static extern bool CloseDecompressor(IntPtr handle);
    [DllImport("cabinet.dll")] static extern bool Compress(IntPtr handle, byte[] input,UIntPtr length,byte[] output,UIntPtr capacity,out UIntPtr size);
    [DllImport("cabinet.dll")] static extern bool Decompress(IntPtr handle,byte[] input,UIntPtr length,byte[] output,UIntPtr capacity,out UIntPtr size);
    static int Main(string[] args){
        IntPtr c=IntPtr.Zero,d=IntPtr.Zero;
        long total=0;
        try{
            if(!CreateCompressor(4,IntPtr.Zero,out c)||!CreateDecompressor(4,IntPtr.Zero,out d))throw new IOException("XPRESS Huffman unavailable");
            using(var r=new BinaryReader(new GZipStream(File.OpenRead(args[0]),CompressionMode.Decompress)))
            using(var w=new BinaryWriter(File.Create(args[1]))){
                if(r.ReadInt32()!=0x464c4d32)throw new InvalidDataException();
                int count=r.ReadInt32();
                if(count<1||count>32768)throw new InvalidDataException();
                w.Write(0x464c4d33);w.Write(count);
                for(int i=0;i<count;i++)w.Write(r.ReadInt32());
                int n=r.ReadInt32();if(n!=390)throw new InvalidDataException();
                w.Write(n);
                var buffer=new byte[300000];var verify=new byte[960*144*2];
                var timer=new Stopwatch();
                for(int i=0;i<n;i++){
                    int length=r.ReadInt32();
                    if(length<=0||length>verify.Length||(length&1)!=0)throw new InvalidDataException();
                    var raw=r.ReadBytes(length);if(raw.Length!=length)throw new EndOfStreamException();
                    UIntPtr size,decoded;
                    if(!Compress(c,raw,(UIntPtr)length,buffer,(UIntPtr)buffer.Length,out size))throw new InvalidDataException();
                    w.Write(length);w.Write((int)size);w.Write(buffer,0,(int)size);total+=length;
                    timer.Start();
                    if(!Decompress(d,buffer,size,verify,(UIntPtr)length,out decoded)||(int)decoded!=length)throw new InvalidDataException();
                    timer.Stop();
                    for(int j=0;j<length;j++)if(raw[j]!=verify[j])throw new InvalidDataException("Frame "+i);
                }
                if(r.BaseStream.ReadByte()!=-1)throw new InvalidDataException();
                Console.WriteLine("{0} frames verified; {1} -> {2} bytes; mean decode {3:F3} ms/frame",n,total,w.BaseStream.Length,timer.Elapsed.TotalMilliseconds/n);
            }
        }finally{if(c!=IntPtr.Zero)CloseCompressor(c);if(d!=IntPtr.Zero)CloseDecompressor(d);}
        return 0;
    }
}
