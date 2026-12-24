using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

partial class Arc {
    // A single cached lunar disc, composited at the same pigment as the original artwork.
    static int[] LunarDisc(){
        using(var image=new Bitmap(512,512,PixelFormat.Format32bppPArgb))
        using(var g=Graphics.FromImage(image)){
            g.SmoothingMode=SmoothingMode.AntiAlias;
            using(var disc=new GraphicsPath()){
                disc.AddEllipse(3,3,506,506);
                using(var light=new PathGradientBrush(disc)){
                    light.CenterPoint=new PointF(210,183);
                    light.CenterColor=Color.FromArgb(255,233,47,38);
                    light.SurroundColors=new[]{Color.FromArgb(255,120,4,14)};
                    g.FillPath(light,disc);
                }
            }
            // Soft crater fields and broken mineral rims, deterministic across launches.
            var rand=new Random(3701);
            using(var shade=new SolidBrush(Color.FromArgb(40,38,4,8)))
            using(var ridge=new Pen(Color.FromArgb(55,249,96,59),1.25f)){
                for(int i=0;i<540;i++){
                    double angle=rand.NextDouble()*Math.PI*2;
                    double radius=241*Math.Sqrt(rand.NextDouble());
                    float x=(float)(256+Math.Cos(angle)*radius),y=(float)(256+Math.Sin(angle)*radius);
                    float r=(float)Math.Min(248-radius,1+22*Math.Pow(rand.NextDouble(),6));
                    g.FillEllipse(shade,x-r,y-r,r*2,r*2);
                    if(r>4)g.DrawArc(ridge,x-r,y-r,r*2,r*2,25,110);
                }
            }
            g.TranslateTransform(256,256);
            // Only the stone, concentric tracks and pupil are fixed to the disc.
            using(var pen=new Pen(Color.FromArgb(221,15,1,6),5)){
                for(int ring=0;ring<3;ring++){
                    float r=84+65*ring;
                    g.DrawEllipse(pen,-r,-r,2*r,2*r);
                }
                g.FillEllipse(Brushes.Black,-36,-36,72,72);
            }
            g.Flush();
            var data=image.LockBits(new Rectangle(0,0,512,512),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
            var result=new int[512*512];
            try{Marshal.Copy(data.Scan0,result,0,result.Length);}finally{image.UnlockBits(data);}
            return result;
        }
    }

    // The disc is cached without hooks. Only nine small moving stamps need resampling.
    static class LunarOrbits {
        const int Side=96;
        static readonly byte[] coverage=MakeStamp();
        static byte[] MakeStamp(){
            using(var bmp=new Bitmap(Side,Side,PixelFormat.Format32bppPArgb))
            using(var g=Graphics.FromImage(bmp))
            using(var hook=new GraphicsPath()){
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.ScaleTransform(2,2);
                g.TranslateTransform(17,33);
                hook.AddBezier(-13,0,-14,-21,5,-31,26,-29);
                hook.AddBezier(26,-29,13,-25,8,-20,7,-11);
                hook.AddBezier(7,-11,19,-4,14,14,0,14);
                hook.AddBezier(0,14,-8,14,-13,8,-13,0);
                hook.CloseFigure();
                g.FillPath(Brushes.Black,hook);
                g.Flush();
                var bits=bmp.LockBits(new Rectangle(0,0,Side,Side),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
                var pixels=new int[Side*Side];var alpha=new byte[pixels.Length];
                try{Marshal.Copy(bits.Scan0,pixels,0,pixels.Length);}finally{bmp.UnlockBits(bits);}
                for(int i=0;i<alpha.Length;i++)alpha[i]=(byte)((uint)pixels[i]>>24);
                return alpha;
            }
        }

        public static void Draw(int[] dest,int span,int diameter,double phase){
            double scale=diameter/512.0;
            int half=(int)Math.Ceiling(34*scale)+1;
            for(int ring=0;ring<3;ring++){
                // Counter-rotation keeps the three distinct radii legible at low contrast.
                double angle=(ring*40-20+phase*(ring==0?32:ring==1?-21:13))*Math.PI/180;
                double radius=84+65*ring;
                for(int n=0;n<3;n++,angle+=Math.PI*2/3){
                    double c=Math.Cos(angle),s=Math.Sin(angle);
                    double cx=span*.5+scale*(7*c+(radius+9)*s);
                    double cy=span*.5+scale*(7*s-(radius+9)*c);
                    int x0=Math.Max(0,(int)cx-half),x1=Math.Min(span,(int)cx+half+1);
                    int y0=Math.Max(0,(int)cy-half),y1=Math.Min(span,(int)cy+half+1);
                    int du=(int)Math.Round(512*c/scale),dv=(int)Math.Round(512*s/scale);
                    for(int y=y0;y<y1;y++){
                        int u=(int)(47.5*256+(x0+.5-cx)*du+(y+.5-cy)*dv);
                        int v=(int)(47.5*256-(x0+.5-cx)*dv+(y+.5-cy)*du);
                        for(int x=x0,i=y*span+x0;x<x1;x++,i++,u+=du,v-=dv){
                            if((uint)u>=(Side-1)*256u||(uint)v>=(Side-1)*256u)continue;
                            int j=(v>>8)*Side+(u>>8),fx=u&255,fy=v&255;
                            int a=coverage[j]*(256-fx)+coverage[j+1]*fx;
                            int b=coverage[j+Side]*(256-fx)+coverage[j+Side+1]*fx;
                            int mask=(a*(256-fy)+b*fy+32768)>>16;
                            if(mask==0)continue;
                            int p=dest[i],inv=255-mask;
                            // Replace the lunar pigment with ink without darkening the chat itself.
                            dest[i]=(p&unchecked((int)0xff000000))|(((((p>>16)&255)*inv+127)/255)<<16)
                                |(((((p>>8)&255)*inv+127)/255)<<8)|(((p&255)*inv+127)/255);
                        }
                    }
                }
            }
        }
    }
}
