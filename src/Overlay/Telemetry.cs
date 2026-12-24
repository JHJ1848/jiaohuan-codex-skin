using System;
using System.Globalization;
using System.IO;
using System.Threading;

partial class Arc {
    // Owned by the overlay UI thread. Values represent layer submissions, not scan-out.
    sealed class Durations {
        readonly double[] values=new double[600],ordered=new double[600];
        int count,next;
        public void Add(double ms){
            if(ms<0)return;
            values[next]=ms;
            if(++next==values.Length)next=0;
            if(count<values.Length)count++;
        }
        public string Report(string name,bool frames){
            if(count==0)return " "+name+"Count=0";
            Array.Copy(values,ordered,count);
            Array.Sort(ordered,0,count);
            int slow=0;
            if(frames)for(int i=count-1;i>=0&&ordered[i]>12.5;i--)slow++;
            return String.Format(CultureInfo.InvariantCulture," {0}Count={1} {0}95={2:F3} {0}99={3:F3}",name,count,
                ordered[(int)Math.Ceiling(count*.95)-1],ordered[(int)Math.Ceiling(count*.99)-1])+
                (frames?" miss120="+slow:"");
        }
    }
    readonly Durations presentations=new Durations(),pins=new Durations(),sidePresents=new Durations();
    readonly Durations pinReads=new Durations(),pinApplies=new Durations();
    readonly FrameHistogram intervals=new FrameHistogram();
    // Cumulative histogram in 0.1 ms buckets. Excludes periods with no active foreground target.
    sealed class FrameHistogram {
        readonly long[] bins=new long[2002];
        long intervals,slow;
        double total;
        public void Add(double ms){
            int idx=(int)Math.Min(bins.Length-1,Math.Max(0,Math.Round(ms*10)));
            bins[idx]++;intervals++;total+=ms;if(ms>12.5)slow++;
        }
        string Percentile(double ratio){
            long rank=(long)Math.Ceiling(intervals*ratio);
            for(int i=0;i<bins.Length;i++){
                rank-=bins[i];
                if(rank<=0)return (i/10.0).ToString("F1",CultureInfo.InvariantCulture);
            }
            return "0";
        }
        public string Report(){
            if(intervals==0||total<=0)return "";
            return " totalFrames="+intervals+" meanActiveHz="+(intervals*1000/total).ToString("F2",CultureInfo.InvariantCulture)
                +" total95="+Percentile(.95)+" total99="+Percentile(.99)+" totalLate="+slow;
        }
    }
    double previousSubmission;
    volatile int animationHz=120;
    void MarkSubmission(bool active){
        double now=Clock.Elapsed.TotalMilliseconds;
        if(active&&previousSubmission>0){
            double dt=now-previousSubmission;
            presentations.Add(dt);
            intervals.Add(dt);
        }
        previousSubmission=active?now:0;
    }
    int writingStatus;
    void WriteStatus(string line){
        if(Interlocked.Exchange(ref writingStatus,1)!=0)return;
        ThreadPool.QueueUserWorkItem(delegate(object state){
            try{File.WriteAllText(LogPath,(string)state);}
            catch(IOException){}
            catch(UnauthorizedAccessException){}
            finally{Interlocked.Exchange(ref writingStatus,0);}
        },line);
    }
    // Separate animation pacing from the position tracker. Drop one tier only on
    // sustained overload and require a longer period of headroom before recovery.
    sealed class FrameBudget {
        public int Hz=120;
        int over,under;
        double avg;
        public double Next(double elapsed){
            avg+=.12*(Math.Min(elapsed,40)-avg);
            over=avg>1000.0/Hz?over+1:0;
            under=avg<(.83*1000.0/(Hz*2))?under+1:0;
            if(Hz>30 && over>=24){Hz/=2;over=under=0;}
            if(Hz<120 && under>=90){Hz*=2;over=under=0;}
            return 1000.0/Hz;
        }
    }
}
