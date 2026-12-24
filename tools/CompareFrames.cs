using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;

// Run beside each exact CodexGlass binary in a private copy. Does not run the
// application's entry point, acquire a host, access chats or measure DWM.
class CompareFrames {
    const BindingFlags Any=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static object Get(object o,string name){
        var t=o.GetType();var fld=t.GetField(name,Any);
        return fld!=null?fld.GetValue(o):t.GetProperty(name,Any).GetValue(o,null);
    }
    static object Call(object obj,string method,params object[] args){
        var type=obj as Type??obj.GetType();
        return type.GetMethod(method,Any).Invoke(obj is Type?null:obj,args);
    }
    [STAThread] static void Main(string[] args){
        var t=Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"CodexGlass.exe")).GetType("Arc",true);
        var sample=Call(t,"BuildMockScene",1.5f);
        var layer=t.GetNestedType("LayeredSurface",Any);
        var cache=t.GetNestedType("TopChromeCache",Any);
        var head=Activator.CreateInstance(cache,true);
        using(var top=(IDisposable)Activator.CreateInstance(layer,true))
        using(var side=(IDisposable)Activator.CreateInstance(layer,true))
        using(var comp=(IDisposable)Activator.CreateInstance(layer,true)){
            Rectangle chrome=(Rectangle)Get(sample,"TopChromeBounds"),clip=(Rectangle)Get(sample,"SidebarClip");
            Call(top,"Ensure",chrome.Width,chrome.Height);
            Call(side,"Ensure",clip.Width,clip.Height);
            var g=(Graphics)Get(side,"Graphics");var topG=Get(top,"Graphics");
            object rows=Get(sample,"Rows"),busy=Get(sample,"Busy"),dpi=Get(sample,"DpiScale");
            var key=t.GetField("lastKeyMs",Any);
            var ms=new double[720];var proc=Process.GetCurrentProcess();
            var cpu=proc.TotalProcessorTime;
            double total=0,ws=0,priv=0;int late=0;
            for(int i=-120;i<ms.Length;i++){
                if(i==0)cpu=proc.TotalProcessorTime;
                long start=Stopwatch.GetTimestamp();
                double at=2+i/120.0;
                if(i%20==0)key.SetValue(null,(long)(at*1000));
                Call(head,"EnsureStatic",top,sample);
                Call(cache,"DrawDynamic",topG,sample,at,1.05,777,false);
                Call(t,"RenderComposerInto",comp,sample,at);
                Call(side,"Clear");g.ResetClip();g.ResetTransform();g.TranslateTransform(-clip.X,-clip.Y);
                Call(t,"DrawLiveRows",g,rows,clip,busy,at,dpi);
                double dt=(Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency;
                if(i<0)continue;
                ms[i]=dt;total+=dt;if(dt>1000.0/120)late++;
                if(i%60==0){proc.Refresh();ws+=proc.WorkingSet64;priv+=proc.PrivateMemorySize64;}
            }
            double cpuMs=(proc.TotalProcessorTime-cpu).TotalMilliseconds;
            Array.Sort(ms);
            Console.WriteLine("render-only n={0} avg={1:F3} p95={2:F3} p99={3:F3} over8.33={4} cpuMs/frame={5:F3} WS={6:F2} private={7:F2} MiB",
                ms.Length,total/ms.Length,ms[683],ms[712],late,cpuMs/ms.Length,ws/12/1048576,priv/12/1048576);
        }
    }
}
