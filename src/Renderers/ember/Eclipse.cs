using System;
using System.Runtime.Serialization;
using System.Threading.Tasks;

partial class Arc
{
    // Fixed partitions, not one task per row. The outer worker is already
    // overlapping the desktop read with computation, so leave headroom for Codex.
    static readonly int HaloLanes=Math.Max(1,Math.Min(4,Environment.ProcessorCount/4));
    static readonly ParallelOptions HaloOptions=new ParallelOptions{MaxDegreeOfParallelism=HaloLanes};
    [DataContract]
    public sealed class EclipseOptions {
        [DataMember] public int Hz=120, Density=100, Sharpness=100, Warp=100, Sparks=100;
        [DataMember] public bool IgnoreEffort, IgnoreDuration;
        public EclipseOptions Copy(){return (EclipseOptions)MemberwiseClone();}
        public void Validate(){
            if(Hz!=30&&Hz!=60&&Hz!=120)Hz=60;
            Density=Math.Max(0,Math.Min(160,Density));
            Sharpness=Math.Max(50,Math.Min(160,Sharpness));
            Warp=Math.Max(0,Math.Min(160,Warp));
            Sparks=Math.Max(0,Math.Min(160,Sparks));
        }
    }

    // The opening clock follows the debounced eye, never the lifetime of a window or bitmap.
    sealed class EclipseClock {
        double last=-1,phase,opened=-1,release=-1,peak;
        bool fired;
        public double Light,Shock,Orbit;
        public double Phase {get{return phase;}}
        public void Step(double t,EyeMotion eye,int effort,FxConfig cfg,bool moon=false){
            double dt=last<0?0:Math.Min(.12,Math.Max(0,t-last));last=t;
            // Persistent tracks remain in motion even with the corona switched off.
            if(moon)Orbit+=dt*cfg.Eye.Speed;
            if(!eye.busy&&!fired){Light=0;Shock=1;return;}
            if(eye.busy&&eye.frame==56){
                if(!fired){opened=t;fired=true;}
                release=-1;
                var e=cfg.Eclipse;
                double depth=e.IgnoreEffort||effort<=0?1:.50+.145*Math.Min(5,effort);
                double age=e.IgnoreDuration?1:.82+.27*(1-Math.Exp(-Math.Max(0,t-eye.since)/36));
                double attack=Math.Min(1,(t-opened)/.22);
                peak=Light=depth*age*attack*attack*(3-2*attack);
            }else if(!eye.busy&&fired){
                if(release<0)release=t;
                double f=Math.Min(1,(t-release)/1.6);
                Light=peak*(1-f*f*(3-2*f));
                if(f>=1){fired=false;Light=0;}
            }
            Shock=fired&&release<0?Math.Min(1,(t-opened)/.52):1;
            if(Light>0&&cfg.Halo.On)phase+=dt*cfg.Halo.Speed;
        }
    }

    // Polar strips share a cached simplex flow field. No framebuffer-sized noise generation.
    sealed class EclipseField {
        const int A=2048, N=64, Mask=A-1;
        const double Tau=Math.PI*2;
        readonly int[] field=new int[A*N],ink=new int[256];
        readonly byte[] noise=new byte[256*256];
        readonly double[] seed=new double[A],group=new double[A],speed=new double[A];
        readonly int[] fall=new int[N],fog=new int[N];
        readonly Spark[] pool=new Spark[64];
        struct Spark {public double birth,life,theta,bend,travel;}
        int[] polar;
        int[] litStart,litEnd;
        readonly int[] radial=new int[5440];
        readonly double[] waveAt=new double[N],reach=new double[N];
        // A smooth, moving flow shared by eight neighbouring angular samples.
        struct Flow { public float fog,beam,light,warp,crest,tail; }
        readonly Flow[] current=new Flow[256*N];
        readonly int[] rimGain=new int[A];
        readonly double[] phase1=new double[256],phase2=new double[256];
        double lastExtent=-1,lastSharp=-1;
        int width,diam;
        uint rng=73819;
        double Random01(){rng^=rng<<13;rng^=rng>>17;rng^=rng<<5;return (rng&65535)/65536.0;}
        static double Sat(double n){return Math.Max(0,Math.Min(1,n));}
        static double Corner(int i,int j,double x,double y){
            double w=.5-x*x-y*y;if(w<=0)return 0;
            uint h=unchecked((uint)(i*1597334677+j*381201581));
            h=unchecked((h^(h>>16))*2246822519u);h^=h>>13;
            w*=w;
            return w*w*(((h&1)==0?x:-x)+((h&2)==0?y:-y));
        }
        static double Simplex(double x,double y){
            const double f=.3660254037844386,g=.211324865405187;
            double s=(x+y)*f;
            int i=(int)Math.Floor(x+s),j=(int)Math.Floor(y+s);
            x+=g*(i+j)-i;y+=g*(i+j)-j;
            int u=x>y?1:0,v=1-u;
            return 55*(Corner(i,j,x,y)+Corner(i+u,j+v,x-u+g,y-v+g)+Corner(i+1,j+1,x-1+2*g,y-1+2*g));
        }
        static double Fbm(double x,double y){
            return .58*Simplex(x,y)+.27*Simplex(2.13*x+17,2.13*y)+.15*Simplex(4.39*x,4.39*y+7);
        }
        public EclipseField(){
            // Blend opposite edges of the tile, avoiding a seam when the flow wraps.
            for(int y=0;y<256;y++)for(int x=0;x<256;x++){
                double u=x/256d,v=y/256d,a=u*16,b=v*16;
                double n=(1-v)*((1-u)*Fbm(a,b)+u*Fbm(a-16,b))+v*((1-u)*Fbm(a,b-16)+u*Fbm(a-16,b-16));
                noise[y*256+x]=(byte)(255*Sat(.5+n*.92));
            }
            for(int i=0;i<A;i++){
                double x=Math.Cos(i*Tau/A),y=Math.Sin(i*Tau/A);
                seed[i]=Sat(.46+Fbm(x*87,y*87)*.95+Random01()*.13);
                group[i]=Sat(.46+Fbm(x*4,y*4)*1.05);
                speed[i]=.65+.39*Simplex(3*x+41,3*y);
            }
            for(int i=0;i<256;i++){
                double x=Math.Cos(i*Tau/256),y=Math.Sin(i*Tau/256);
                phase1[i]=1.5*Fbm(2*x,2*y)+.17*Fbm(11*x,11*y);
                phase2[i]=1.3*Fbm(x*3+9,y*3);
            }
            for(int k=0;k<N;k++){
                double d=k/(N-1d);
                fall[k]=(int)(255*Math.Exp(-d*10)*Sat((.28-d)*20));
                fog[k]=(int)(255*Sat((d-.05)*9)*Sat((.9-d)*2.4)*(1-d));
            }
            for(int i=0;i<pool.Length;i++)pool[i].birth=-10;
        }
        int Tex(int a,int y){return noise[((y&255)<<8)|(a&255)];}
        double FlowNoise(int x,int y,double f){
            int a=Tex(x,y);
            return a+(Tex(x,y+1)-a)*f;
        }
        // Separate wave trains split and fade at different angles. Retard the time
        // coordinate by distance so bright crests travel outwards, never as a rigid ring.
        void Advance(double t,double warp,bool moon){
            for(int x=0;x<256;x++){
                double p=phase1[x],q=phase2[x];
                double bob=.13*Math.Sin(t*1.79+5*q);
                double front=t*.65+p+bob;
                double second=t*.443+q-.12*Math.Sin(t*2.03+3*p);
                front-=Math.Floor(front);second-=Math.Floor(second);
                double u=-t*53+q*5,v=-t*23+p*7;
                int ui=(int)Math.Floor(u),vi=(int)Math.Floor(v);
                double fu=u-ui,fv=v-vi;
                double wind=.7*Math.Sin(2.3*t+q*4)+.3*Math.Sin(4.1*t+p*7);
                double beam=Sat((FlowNoise(x,vi,fv)/255-.4+.24*group[x*8])*2.4);
                for(int k=0;k<N;k++){
                    double d=k/(N-1d);
                    int y=2*k+ui,z=k+vi;
                    double cx=FlowNoise(x,z+1,fv)-FlowNoise(x,z-1,fv);
                    double cy=FlowNoise(x-1,z,fv)-FlowNoise(x+1,z,fv);
                    double f=FlowNoise(x,y,fu)/255;
                    // Interpolate both warped coordinates. Truncating here made an
                    // entire angular sector jump when it crossed a texel boundary.
                    double wx=x+warp*cx*.04,wy=z+fv+warp*cy*.045;
                    int ix=(int)Math.Floor(wx),iy=(int)Math.Floor(wy);
                    double left=FlowNoise(ix,iy,wy-iy);
                    double haze=(left+(FlowNoise(ix+1,iy,wy-iy)-left)*(wx-ix))/255;
                    double head=front*1.48-.18-d;
                    double echo=second*1.7-.32-d;
                    double crest=Sat(1-Math.Abs(head)*8.5),tail=Sat(1-Math.Abs(head-.12)*4);
                    double release=Sat(1-Math.Abs(echo)*4.5);
                    int j=x*N+k;
                    current[j].fog=(float)(.58*haze+.42*f);
                    current[j].light=(float)(.16+.86*f+.33*haze);
                    current[j].crest=(float)(crest*crest+.62*release*release);
                    current[j].tail=(float)(tail+.5*release);
                    current[j].beam=(float)(beam*(.1+.62*haze+.62*release));
                    current[j].warp=(float)(warp*d*(wind*3.1+cx*.024)*(moon?1.3:1));
                }
            }
        }
        void Map(int w,int size){
            if(width==w&&diam==size)return;
            width=w;diam=size;polar=new int[w*w];
            litStart=null;
            double radius=size*253d/512;
            // Mirror the quadrant. A packed entry stores angle and 1/4096 R distance.
            for(int y=0;y<w/2;y++)for(int x=0;x<w/2;x++){
                double dx=x+.5,dy=y+.5;
                int d=(int)Math.Round((Math.Sqrt(dx*dx+dy*dy)/radius-.97)*4096);
                if(d<1||d>=radial.Length)continue;
                int a=(int)(Math.Atan2(dy,dx)*A/Tau);
                int lo=(w/2+y)*w,hi=(w/2-1-y)*w,l=w/2-1-x,r=w/2+x;
                d<<=11;
                polar[lo+r]=d+a;polar[lo+l]=d+A/2-1-a;
                polar[hi+l]=d+A/2+a;polar[hi+r]=d+Mask-a;
            }
        }
        public void Prepare(PaperJob job,int w){
            Map(w,job.Diameter);
            var h=job.Config.Halo;var p=job.Config.Eclipse;
            double t=job.Phase,warp=.01*p.Warp*(h.Style==2?1.45:1);
            double density=p.Density*.01*(h.Style==1?1.42:h.Style==2?.72:1);
            double amp=job.Light*h.Bright*(job.Moon?1.14:1),shock=job.Shock;
            double wave=shock<1?Math.Sin(Math.PI*shock)*1.35:0;
            double strength=h.Glow*(h.Style==0?1.14:.86);
            int tint=FxRgb(0xb80b18,h);
            // Keep room for the dim ends of the longest rays inside the available viewport.
            double room=(w*256.0/(job.Diameter*253)-1)/.9;
            double spread=Math.Min(job.Moon?1.35:1,Math.Max(.4,room));
            extent=1/(spread*Math.Max(.4,Math.Min(1,h.Size)));
            sharp=p.Sharpness/100.0;
            if(litStart==null||lastExtent!=extent||lastSharp!=sharp){
                lastExtent=extent;lastSharp=sharp;
                for(int i=1;i<radial.Length;i++){
                    double d=(i-123)/4096d;
                    int k=(int)(Math.Max(0,d)*extent*(N-1)*256+.5);
                    if(d<-.015||k>=(N-1)*256){radial[i]=0;continue;}
                    double q=Sat(1-Math.Abs(d)*67);
                    int rim=(int)(32*q/(1+Math.Abs(d)*170*sharp));
                    radial[i]=k|(rim<<16)|(d<0?1<<24:0)|(1<<25);
                }
                // Polar distance is monotonic along each half-row. Skip only
                // zero-valued radial entries, independent of animation phase.
                int half=w/2;
                if(litStart==null){litStart=new int[half];litEnd=new int[half];}
                for(int y=0;y<half;y++){
                    int mid=y*w+half,lo=0,hi=half;
                    while(lo<hi&&radial[polar[mid+lo]>>11]==0)lo++;
                    while(hi>lo&&radial[polar[mid+hi-1]>>11]==0)hi--;
                    litStart[y]=lo;litEnd[y]=hi;
                }
            }
            for(int k=0;k<N;k++){
                double d=k/(N-1d);
                waveAt[k]=wave*Sat(1-Math.Abs(d-.75*shock)*8);
                reach[k]=Sat((.75-d)*24);
            }
            for(int k=0;k<256;k++){
                int a=Math.Min(55,(int)(k*amp+.5));
                ink[k]=(a<<24)|(((tint>>16)*a/255)<<16)|((((tint>>8)&255)*a/255)<<8)|((tint&255)*a/255);
            }
            Advance(t,warp,job.Moon);
            double threadScale=job.Moon?34:29;
            if(HaloLanes==1)Fill(0,A,t,warp,density,amp,strength,threadScale);
            else Parallel.For(0,HaloLanes,HaloOptions,lane=>Fill(A*lane/HaloLanes,A*(lane+1)/HaloLanes,
                t,warp,density,amp,strength,threadScale));
        }
        void Fill(int start,int end,double t,double warp,double density,double amp,double strength,double threadScale){
            for(int a=start;a<end;a++){
                int lane=(a>>3)*N;
                double phase=t*2.75+phase2[a>>3]*7;
                double pulse=.5+.5*Math.Sin(phase+.85*Math.Sin(t*1.14+speed[a]*5));
                double gate=Sat((group[a]-.18)*1.48+.35*pulse);
                double len=.08+.67*Sat((seed[a]-.12)*(.37+.9*gate)*(.5+.66*pulse));
                rimGain[a]=(int)(128*(.24+gate*.62+.29*seed[a]+.72*current[lane].crest+.21*pulse));
                for(int k=0;k<N;k++){
                    var flow=current[lane+k];
                    double d=k/(N-1d),v=flow.fog;
                    int offset=(int)Math.Floor(flow.warp);
                    double frac=flow.warp-offset;
                    double fiber=seed[(a+offset)&Mask]*(1-frac)+seed[(a+offset+1)&Mask]*frac;
                    double strand=Sat((fiber-.72+.2*density)*4)*gate*Math.Min(1,density);
                    double corona=fall[k]*.08*strength*(.18+gate)*(.23+v+.99*flow.crest);
                    double reachNow=Sat((len+.17*flow.tail-d)*9);
                    double thread=k<2?0:threadScale*strand*reachNow*reach[k]*flow.light*(.18+1.24*flow.crest+.48*flow.tail);
                    double shafts=.06*fog[k]*flow.beam*(.26+gate);
                    double wisp=(fall[k]*.076+fog[k]*.083)*strength*flow.crest*gate;
                    double shadow=warp*gate*Sat((.45-v)*5)*Sat(d*18)*Sat((.66-d)*3);
                    double flash=waveAt[k]*(5+17*gate);
                    int light=(int)Math.Max(0,(corona+thread+shafts+wisp+flash)*(1-.52*shadow));
                    field[a*N+k]=Math.Min(195,light)|((int)Math.Min(25,shadow*13*amp)<<16);
                }
            }
        }
        double extent,sharp;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        int Sample(int i){
            int key=polar[i],r=radial[key>>11];
            if(r==0)return 0;
            int a=key&Mask,j=a*N+((r>>8)&255),f=r&255;
            // Interpolate both light and extinction along the radius.
            int value=unchecked(field[j]*(256-f)+field[j+1]*f);
            int power=(r&(1<<24))!=0?0:(value>>8)&255;
            power+=(((r>>16)&255)*rimGain[a])>>7;
            return ink[Math.Min(255,power)]+(value&unchecked((int)0xff000000));
        }
        public void Composite(int[] dest){
            int rows=width/2*2;
            if(dest.Length<256*256||HaloLanes==1){CompositeRows(dest,0,rows);return;}
            Parallel.For(0,HaloLanes,HaloOptions,lane=>
                CompositeRows(dest,rows*lane/HaloLanes,rows*(lane+1)/HaloLanes));
        }
        void CompositeRows(int[] dest,int start,int end){
            int half=width/2;
            for(int y=start;y<end;y++){
                int row=y<half?y:2*half-1-y,mid=y*width+half;
                int lo=litStart[row],hi=litEnd[row];
                CompositeRange(dest,mid-hi,mid-lo);
                CompositeRange(dest,mid+lo,mid+hi);
            }
        }
        void CompositeRange(int[] dest,int start,int end){
            for(int i=start;i<end;i++){
                int corona=Sample(i);
                if(corona!=0)dest[i]=Over(corona,dest[i]);
            }
        }
        public void Embers(PaperJob job,int[] dest,int w){
            double t=job.Phase,r=job.Diameter*253d/512;
            int count=job.Config.Eclipse.Sparks*(job.Moon?4:3)/10;
            for(int n=0;n<count;n++){
                var s=pool[n];
                if(t-s.birth>s.life){
                    s.birth=t+Random01()*.91;s.life=.4+Random01()*1.4;
                    s.theta=Tau*Random01();s.bend=(Random01()-.5)*.12;
                    s.travel=.14+.63*Random01();pool[n]=s;
                }
                double f=(t-s.birth)/s.life;
                if(f<0)continue;
                double angle=s.theta+s.bend*f,dist=r*(1+s.travel*f*extentInverse);
                int x=(int)(w*.5+dist*Math.Cos(angle)),y=(int)(w*.5+dist*Math.Sin(angle));
                if(x<1||y<1||x>=w-1||y>=w-1)continue;
                int a=(int)(36*Math.Min(1,f*9)*(1-f*f));
                for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++){
                    int i=(y+dy)*w+x+dx;
                    dest[i]=Over(ink[a/(1+3*(dx*dx+dy*dy))],dest[i]);
                }
            }
        }
        double extentInverse {get{return 1/extent;}}
        public static int Over(int front,int back){
            if(front==0)return back;if(back==0)return front;
            int inv=255-(int)((uint)front>>24);
            return front+((((int)((uint)back>>24)*inv/255)<<24)|((((back>>16)&255)*inv/255)<<16)|((((back>>8)&255)*inv/255)<<8)|((back&255)*inv/255));
        }
    }
}
