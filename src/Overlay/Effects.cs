using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Runtime.Serialization;
using System.Windows.Forms;

partial class Arc
{
    [DataContract]
    public sealed class FxPart {
        [DataMember] public bool On=true;
        [DataMember] public int Style,Palette,Count=8;
        [DataMember] public float Bright=1,Glow=1,Size=1,Speed=1;
        public bool Same(FxPart p){
            return On==p.On&&Style==p.Style&&Palette==p.Palette&&Count==p.Count&&Bright==p.Bright&&Glow==p.Glow&&Size==p.Size&&Speed==p.Speed;
        }
        public FxPart Copy(){return (FxPart)MemberwiseClone();}
    }
    [DataContract]
    public sealed class FxConfig {
        internal static readonly int[] Rates={60,120,144,165,240,260,520};
        [DataMember] public EclipseOptions Eclipse=new EclipseOptions();
        [DataMember] public int RailHz=260;
        [DataMember] public bool FixedRail,KeepRailWarm;
        [DataMember] public FxPart Ring=new FxPart{Style=2},Fire=new FxPart{Palette=3},Bolt=new FxPart(),Side=new FxPart(),
            Account=new FxPart{Palette=3},Top=new FxPart(),Eye=new FxPart(),Halo=new FxPart(),
            Glass=new FxPart{Bright=.45f};
        public FxPart[] Parts(){return new[]{Ring,Fire,Bolt,Side,Account,Top,Eye,Halo,Glass};}
        public FxConfig Copy(){
            return new FxConfig{Eclipse=Eclipse.Copy(),RailHz=RailHz,FixedRail=FixedRail,KeepRailWarm=KeepRailWarm,Ring=Ring.Copy(),Fire=Fire.Copy(),Bolt=Bolt.Copy(),Side=Side.Copy(),Account=Account.Copy(),
                Top=Top.Copy(),Eye=Eye.Copy(),Halo=Halo.Copy(),Glass=Glass.Copy()};
        }
        static float Limit(float v,float lo,float hi){return float.IsNaN(v)?lo:Math.Max(lo,Math.Min(hi,v));}
        public void Validate(){
            if(Eclipse==null)Eclipse=new EclipseOptions();
            Eclipse.Validate();
            if(Array.IndexOf(Rates,RailHz)<0)RailHz=260;
            int i=0;
            foreach(var p in Parts()){
                if(p==null)throw new InvalidDataException();
                p.Style=(int)Limit(p.Style,0,i==0?4:(i==3||i==6||i==7)?2:0);
                p.Palette=(int)Limit(p.Palette,0,i==7?1:3);
                p.Count=(int)Limit(p.Count,5,10);
                p.Bright=Limit(p.Bright,minB[i]*.01f,maxB[i]*.01f);
                p.Size=Limit(p.Size,minS[i]*.01f,maxS[i]*.01f);
                p.Speed=Limit(p.Speed,.5f,1.5f);
                p.Glow=Limit(p.Glow,0,i==8?1:1.5f);
                i++;
            }
        }
        public int Score(bool peak,bool busy,bool typing){
            float total=0;int i=-1;
            foreach(var p in Parts()){
                i++;
                if(!p.On || ((i==6||i==7)&&!Skin.LocalArt) || (i==7&&(!Eye.On||!(busy||peak))) || (i==2&&!typing&&!peak))continue;
                float area=i==3?p.Count/8f:i==8?1:p.Size*(i==6||i==7?p.Size:1);
                float rate=i==8?1:peak||busy?1:.55f;
                if(i==2||i==7) rate*=p.Speed;
                float glow=i==6||i==8?1:p.Glow;
                float complexity=i==0?new[]{.82f,1f,1f,1.07f,1.25f}[p.Style]:1;
                if(i==7)complexity*=.6f+.4f*Eclipse.Hz/60f+.1f*Eclipse.Density/100f;
                total+=weights[i]*complexity*(.35f+.25f*area+.2f*glow+.2f*rate);
            }
            return Math.Min(100,(int)Math.Round(total));
        }
    }
    static readonly int[] weights={7,12,5,8,5,4,8,5,1},
        minB={15,30,30,20,30,15,30,0,0},maxB={100,100,100,100,100,100,140,200,65},
        minS={50,60,60,60,50,50,60,45,100},maxS={150,125,120,150,100,150,110,100,100};
    static volatile FxConfig Fx=new FxConfig();
    static readonly string EffectsFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex","obsidian","effects.json");
    static FxConfig LoadFx(string path){
        if(!File.Exists(path))return new FxConfig();
        using(var f=File.OpenRead(path)){
            var cfg=(FxConfig)new DataContractJsonSerializer(typeof(FxConfig)).ReadObject(f);
            cfg.Validate();return cfg;
        }
    }
    static void SaveFx(string path,FxConfig cfg){
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var f=File.Create(tmp))new DataContractJsonSerializer(typeof(FxConfig)).WriteObject(f,cfg);
            if(File.Exists(path))File.Replace(tmp,path,path+".bak");else File.Move(tmp,path);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    static int FxRgb(int rgb,FxPart p){
        if(p.Palette==0)return rgb;
        int r=(rgb>>16)&255;
        return p.Palette==1?(r*84/100<<16)|(r/12<<8)|r*36/100:
               p.Palette==2?(r<<16)|(r*48/100<<8)|r/5:(r*78/100<<16)|(r*88/100<<8)|r;
    }
    FxDrawer drawer;
    static long testArcMs=-5000;
    static long LastArcMs(){return Math.Max(testArcMs,System.Threading.Interlocked.Read(ref lastKeyMs));}
    ToolStripMenuItem eyeItem;
    void ApplyFx(FxConfig cfg){
        var old=Fx;
        Fx=cfg;
        if(old.RailHz!=cfg.RailHz||old.FixedRail!=cfg.FixedRail||old.KeepRailWarm!=cfg.KeepRailWarm)sideTrackWake.Set();
        composerGlassEnabled=cfg.Glass.On&&cfg.Glass.Bright>0;
        composerPlatePercent=(int)Math.Round(cfg.Glass.Bright*100);
        composerOxideEnabled=cfg.Glass.On&&cfg.Glass.Glow>0;
        topChromeEnabled=cfg.Top.On;
        irisEnabled=Skin.LocalArt&&cfg.Eye.On;
        if(eyeItem!=null)eyeItem.Checked=irisEnabled;
        if(live!=null && (old.Glass.Glow!=cfg.Glass.Glow||old.Glass.On!=cfg.Glass.On||old.Glass.Bright!=cfg.Glass.Bright))
            RequestPlate(live.EditorRect.Width,live.EditorRect.Height);
        if(railTiles!=null&&(old.Side.Bright!=cfg.Side.Bright||old.Side.Size!=cfg.Side.Size||old.Side.Palette!=cfg.Side.Palette)){
            foreach(var tile in railTiles)if(tile!=null&&tile.Image!=null)tile.Image.Dispose();
            railTiles=null;
        }
        if(old.Side.Count!=cfg.Side.Count||old.Side.On!=cfg.Side.On){
            // Settings owns focus during preview, so the passive scroll tracker may be parked.
            System.Threading.Interlocked.Exchange(ref refreshAfterScroll,1);
            sideTrackWake.Set();scanWake.Set();
        }
        if(!old.Side.Same(cfg.Side))lastSideVersion=-1;
        if(!old.Top.Same(cfg.Top))lastTopDrawSec=-1;
        if(!old.Account.Same(cfg.Account))lastSideFire=-1;
        if(!old.Eye.Same(cfg.Eye)||!old.Halo.Same(cfg.Halo)||old.Eclipse!=cfg.Eclipse)lastPaperDispatch=-1;
        SyncTrayChecks(false);uiWake.Set();
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);

    void ShowSettings(bool fromGear=false){
        if(drawer!=null&&!drawer.IsDisposed){
            if(fromGear&&drawer.Visible){drawer.Close();return;}
            if(drawer.WindowState==FormWindowState.Minimized)drawer.WindowState=FormWindowState.Normal;
            if(!drawer.Visible)drawer.Show();
            drawer.BringToFront();drawer.Activate();return;
        }
        if(quickMenu!=null)quickMenu.CloseList();
        var menu=tray==null?null:tray.ContextMenuStrip;
        var form=new FxDrawer(this);
        form.PassiveOpen=fromGear&&GetForegroundWindow()==activeTargetHwnd;
        drawer=form;
        IntPtr target=activeTargetHwnd;
        Action release=delegate{
            if(!ReferenceEquals(drawer,form))return;
            drawer=null;
            if(menu!=null&&!menu.IsDisposed)menu.Enabled=true;
            stackDirty=true;uiWake.Set();
        };
        form.FormClosing+=delegate(object sender,FormClosingEventArgs args){
            if(!args.Cancel && args.CloseReason==CloseReason.UserClosing &&
               GetForegroundWindow()==form.Handle && target!=IntPtr.Zero &&
               target==activeTargetHwnd && HostVisible(target)){
                SetForegroundWindow(target);
                stackDirty=true;ArrangePanes(target);
            }
        };
        form.FormClosed+=delegate{release();};
        form.Disposed+=delegate{release();};
        try{
            if(menu!=null)menu.Enabled=false;
            form.Show();
            if(!form.PassiveOpen)form.Activate();
        }catch{form.Dispose();throw;}
    }
    class EmberButton {
        public int Icon=-1;
        public bool Selected;
        public Color Swatch;
        public bool Toggle,Quiet,Primary,Picker;
        public int MenuIndex=-1;
        public string Text="",AccessibleName;
        public Color ForeColor;
        public Font Font;
        public Rectangle Bounds;
        public bool Right,Range;
        public int Min,Max,Value;
        public Action Click,Redraw;
        public Action<int> Changed;
        public bool Interactive{get{return Click!=null||Range;}}
        public void Invalidate(){if(Redraw!=null)Redraw();}
        public void Set(int v){
            v=Math.Max(Min,Math.Min(Max,v));if(v==Value)return;
            Value=v;Invalidate();Changed(v);
        }
        void Glyph(Graphics g,Pen p){
            switch(Icon){
                case 0:g.DrawEllipse(p,1,1,14,14);g.DrawArc(p,4,4,8,8,15,230);break;
                case 1:g.DrawBezier(p,8,1,9,6,1,7,4,13);g.DrawBezier(p,4,13,10,19,17,11,11,5);
                    g.DrawLines(p,new[]{new Point(11,5),new Point(10,8),new Point(8,1)});break;
                case 2:g.DrawPolygon(p,new[]{new Point(10,1),new Point(2,9),new Point(7,9),new Point(6,15),new Point(14,6),new Point(9,6)});break;
                case 3:case 5:g.DrawRectangle(p,1,2,14,12);if(Icon==3)g.DrawLine(p,6,2,6,14);else g.DrawLine(p,1,6,15,6);break;
                case 4:g.DrawEllipse(p,5,1,6,6);g.DrawArc(p,2,9,12,11,180,180);break;
                case 6:g.DrawBezier(p,0,8,5,0,11,0,16,8);g.DrawBezier(p,0,8,5,16,11,16,16,8);g.DrawEllipse(p,6,6,4,4);break;
                case 7:g.DrawEllipse(p,5,5,6,6);for(int n=0;n<8;n++){g.DrawLine(p,8,0,8,2);g.TranslateTransform(8,8);g.RotateTransform(45);g.TranslateTransform(-8,-8);}break;
                case 8:g.DrawPolygon(p,new[]{new Point(1,5),new Point(8,1),new Point(15,5),new Point(8,9)});
                    for(int y=8;y<12;y+=3)g.DrawLines(p,new[]{new Point(1,y),new Point(8,y+4),new Point(15,y)});break;
                case 9:g.DrawLine(p,3,3,13,13);g.DrawLine(p,3,13,13,3);break;
            }
        }
        public void Draw(Graphics g,Font Font,bool hot){
            int Height=Bounds.Height,Width=Bounds.Width;
            var ClientRectangle=new Rectangle(0,0,Width,Height);
            float z=Height/(Toggle?32f:34f);
            var rect=ClientRectangle;
            bool nav=Icon>=0&&Icon<9,chip=!Swatch.IsEmpty;
            Color ink=Selected||hot||Primary?Color.FromArgb(255,238,230):Color.FromArgb(191,185,183);
            if(Toggle){
                float size=Height*.62f,w=size*1.83f,x=Width-w-2,y=(Height-size)/2;
                using(var pill=Rim(x,y,w,size,size*.49f))
                using(var fill=new SolidBrush(Selected?Color.FromArgb(169,60,55):Color.FromArgb(76,73,74)))g.FillPath(fill,pill);
                g.FillEllipse(Brushes.WhiteSmoke,Selected?x+w-size+3:x+3,y+3,size-6,size-6);
                rect.Width=(int)x;
            }else{
                using(var path=Rim(1,1,Width-2,Height-2,chip?Height*.46f:Height*.25f)){
                    if(Primary||Selected||hot||(!nav&&!Quiet)){
                        var c=Primary?Color.FromArgb(143,47,47):Selected?Color.FromArgb(76,36,37):hot?Color.FromArgb(54,46,46):Color.FromArgb(34,33,35);
                        using(var b=new LinearGradientBrush(rect,ControlPaint.Light(c,hot?.14f:.04f),c,90f))g.FillPath(b,path);
                        if(!nav||Selected)using(var pen=new Pen(Selected?Color.FromArgb(156,79,70):Primary?Color.FromArgb(169,79,69):Color.FromArgb(61,56,58),1))g.DrawPath(pen,path);
                    }
                }
                if(Icon>=0){
                    var hold=g.Save();
                    g.TranslateTransform(nav?10*z:(Width-16*z)/2,(Height-16*z)/2);
                    g.ScaleTransform(z,z);
                    using(var p=new Pen(Selected?Color.FromArgb(242,162,138):ink,1.35f)){p.LineJoin=LineJoin.Round;Glyph(g,p);}
                    g.Restore(hold);
                    if(nav)rect.X=(int)(32*z);else rect.Width=0;
                }
                if(chip){
                    float size=Height*.39f,x=10*z,y=(Height-size)/2;
                    using(var br=new SolidBrush(Swatch))g.FillEllipse(br,x,y,size,size);
                    if(Selected)using(var p=new Pen(Color.White,1.5f*z))g.DrawLines(p,new[]{new PointF(x+size*.2f,y+size*.51f),new PointF(x+size*.43f,y+size*.71f),new PointF(x+size*.82f,y+size*.31f)});
                    rect.X=(int)(28*z);
                }
            }
            if(rect.Width>0)TextRenderer.DrawText(g,Text,Font,rect,ink,TextFormatFlags.PreserveGraphicsTranslateTransform|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|((nav||chip)?TextFormatFlags.Left:TextFormatFlags.HorizontalCenter));
        }
    }
    sealed partial class FxDrawer:Form {
        // A quick peek from the non-activating gear leaves Codex in front.
        // A click inside the drawer still gives it normal keyboard focus.
        public bool PassiveOpen;
        protected override bool ShowWithoutActivation{get{return PassiveOpen;}}
        readonly Arc host;
        readonly FxConfig original;
        FxConfig draft;
        int page;
        readonly float zoom;
        bool keep;
        readonly Timer tick=new Timer{Interval=200};
        readonly EmberButton[] tabs=new EmberButton[9];
        readonly Color bg=Color.FromArgb(24,22,23),soft=Color.FromArgb(42,38,39),muted=Color.FromArgb(192,181,179),red=Color.FromArgb(103,35,42);
        static readonly string[] names={"环绕光","黑炎","闪电","侧边栏","账号栏","顶部双线","会话背景","放射光","锈铁玻璃"};
        int D(float n){return (int)Math.Round(zoom*n);}
        // One buffered HWND. A tab switch replaces a short list of draw commands, not child windows.
        readonly System.Collections.Generic.List<EmberButton> items=new System.Collections.Generic.List<EmberButton>();
        int fixedCount;
        EmberButton hover,pressed,focus;
        bool keyboard,dragging;
        Point dragStart;
        Bitmap texture;
        readonly LabelStub cost=new LabelStub(),error=new LabelStub();
        class LabelStub:EmberButton {}
        Rectangle R(int x,int y,int w,int h){return new Rectangle(D(x),D(y),D(w),D(h));}
        EmberButton Add(EmberButton c,bool inner,int x,int y,int w,int h){
            c.Bounds=R(x+(inner?144:0),y+(inner?68:0),w,h);items.Add(c);
            c.Redraw=delegate{Invalidate(c.Bounds);};return c;
        }
        EmberButton LabelAt(bool inner,string text,int x,int y,int w,int h){
            return Add(new EmberButton{Text=text,ForeColor=muted},inner,x,y,w,h);
        }
        EmberButton ActionAt(bool inner,string text,int x,int y,int w,int h,Action run){
            return Add(new EmberButton{Text=text,Click=run},inner,x,y,w,h);
        }
        void DrawItem(Graphics g,EmberButton c){
            if(c.Picker){DrawStyleButton(g,c);return;}
            if(c.Range){
                var b=c.Bounds;int pad=D(8),y=b.Top+b.Height/2;
                int x=b.Left+pad+(b.Width-2*pad)*(c.Value-c.Min)/(c.Max-c.Min);
                using(var pen=new Pen(Color.FromArgb(64,55,55),Math.Max(2,D(4)))){
                    pen.StartCap=pen.EndCap=LineCap.Round;
                    g.DrawLine(pen,b.Left+pad,y,b.Right-pad,y);pen.Color=Color.FromArgb(183,78,65);
                    g.DrawLine(pen,b.Left+pad,y,x,y);
                }
                int r=pad-2;g.FillEllipse(Brushes.Maroon,x-r,y-r,r*2,r*2);r-=2;g.FillEllipse(Brushes.MistyRose,x-r,y-r,r*2,r*2);
            }else if(c.Click==null){
                var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|
                    (c.Right?TextFormatFlags.Right:TextFormatFlags.Left);
                TextRenderer.DrawText(g,c.Text,c.Font??Font,c.Bounds,c.ForeColor,flags);
            }else{
                var state=g.Save();g.TranslateTransform(c.Bounds.Left,c.Bounds.Top);
                c.Draw(g,Font,c==hover);g.Restore(state);
            }
            if(keyboard&&c==focus){
                var b=c.Bounds;
                using(var p=new Pen(Color.FromArgb(239,168,147),2))
                using(var outline=Rim(b.Left+2,b.Top+2,b.Width-4,b.Height-4,D(6)))g.DrawPath(p,outline);
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e){
            using(var fill=new SolidBrush(bg))e.Graphics.FillRectangle(fill,e.ClipRectangle);
            if(texture!=null)e.Graphics.DrawImage(texture,e.ClipRectangle,e.ClipRectangle,GraphicsUnit.Pixel);
        }
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            foreach(var c in items)if(c.MenuIndex<0&&c.Bounds.IntersectsWith(e.ClipRectangle))DrawItem(g,c);
            if(picker!=null)DrawStylePopup(g);
        }
        EmberButton Hit(Point pt){
            if(picker!=null&&pickBounds.Contains(pt)){
                for(int i=pickStart;i<items.Count;i++)if(items[i].Bounds.Contains(pt))return items[i];
                return null;
            }
            foreach(var c in items)if(c.MenuIndex<0&&c.Interactive&&c.Bounds.Contains(pt))return c;
            return null;
        }
        void Highlight(EmberButton next){
            if(hover==next)return;
            if(hover!=null)hover.Invalidate();hover=next;
            if(hover!=null)hover.Invalidate();
            Cursor=hover==null?Cursors.Default:Cursors.Hand;
        }
        void DragSlider(EmberButton item,int x){
            int pad=D(8);
            item.Set(item.Min+(int)Math.Round((item.Max-item.Min)*(x-item.Bounds.Left-pad)/(double)Math.Max(1,item.Bounds.Width-2*pad)));
        }
        protected override void OnMouseDown(MouseEventArgs e){
            if(picker!=null && (e.Button!=MouseButtons.Left||!pickBounds.Contains(e.Location))){
                bool toggle=picker.Bounds.Contains(e.Location);
                DismissStyles();
                if(toggle||e.Button!=MouseButtons.Left)return;
                var other=Hit(e.Location);
                if(other==null||other.Range||other.Icon<0&&!other.Primary&&other.Text!="取消")return;
            }
            if(e.Button!=MouseButtons.Left)return;
            if(focus!=null)focus.Invalidate();
            keyboard=false;focus=pressed=Hit(e.Location);dragging=pressed==null&&e.Y<D(52);
            dragStart=e.Location;Capture=true;
            if(pressed!=null&&pressed.Range)DragSlider(pressed,e.X);
        }
        protected override void OnMouseMove(MouseEventArgs e){
            if(Capture&&dragging){
                if(Cursor!=Cursors.SizeAll&&Math.Abs(e.X-dragStart.X)<3&&Math.Abs(e.Y-dragStart.Y)<3)return;
                Cursor=Cursors.SizeAll;
                Point p=Cursor.Position;var a=Screen.FromPoint(p).WorkingArea;
                Location=new Point(Math.Max(a.Left,Math.Min(a.Right-Width,p.X-dragStart.X)),Math.Max(a.Top,Math.Min(a.Bottom-Height,p.Y-dragStart.Y)));
            }else if(Capture&&pressed!=null&&pressed.Range)DragSlider(pressed,e.X);
            else {
                var next=Hit(e.Location);
                if(keyboard&&picker!=null&&next!=null&&next.MenuIndex>=0){
                    keyboard=false;Invalidate(pickBounds);
                }
                Highlight(next);
            }
        }
        protected override void OnMouseLeave(EventArgs e){if(!Capture)Highlight(null);}
        protected override void OnMouseCaptureChanged(EventArgs e){
            base.OnMouseCaptureChanged(e);
            if(!Capture){if(dragging)Cursor=Cursors.Default;dragging=false;pressed=null;}
        }
        protected override void OnMouseUp(MouseEventArgs e){
            var hit=Hit(e.Location);var start=pressed;pressed=null;Capture=false;
            if(e.Button==MouseButtons.Left&&start!=null&&start==hit&&hit.Click!=null)hit.Click();
        }
        protected override bool ProcessCmdKey(ref Message m,Keys keys){
            if(picker!=null){
                if(StyleKey(keys))return true;
                if(keys==Keys.Tab||keys==(Keys.Shift|Keys.Tab))DismissStyles();
            }
            if(keys==Keys.Escape){Close();return true;}
            if(keys==Keys.Tab||keys==(Keys.Shift|Keys.Tab)){
                int dir=keys==Keys.Tab?1:-1;
                int index=focus==null?(dir==1?-1:0):items.IndexOf(focus);
                if(focus!=null)focus.Invalidate();
                do{index=(index+dir+items.Count)%items.Count;}while(!items[index].Interactive);
                focus=items[index];keyboard=true;focus.Invalidate();
                AccessibilityNotifyClients(AccessibleEvents.Focus,index+1);
                return true;
            }
            if(focus!=null){
                if((keys==Keys.Space||keys==Keys.Enter||(focus.Picker&&keys==Keys.Down))&&focus.Click!=null){
                    keyboard=true;focus.Click();return true;
                }
                if(focus.Range){
                    if(keys==Keys.Right||keys==Keys.Up)focus.Set(focus.Value+1);
                    else if(keys==Keys.Left||keys==Keys.Down)focus.Set(focus.Value-1);
                    else if(keys==Keys.Home)focus.Set(focus.Min);
                    else if(keys==Keys.End)focus.Set(focus.Max);
                    else return base.ProcessCmdKey(ref m,keys);
                    return true;
                }
            }
            return base.ProcessCmdKey(ref m,keys);
        }
        sealed class DrawerAccess:ControlAccessibleObject{
            readonly FxDrawer owner;
            public DrawerAccess(FxDrawer f):base(f){owner=f;}
            public override int GetChildCount(){return owner.items.Count;}
            public override AccessibleObject GetChild(int n){return n<0||n>=owner.items.Count?null:new ItemAccess(owner,owner.items[n]);}
        }
        sealed class ItemAccess:AccessibleObject{
            readonly FxDrawer host;readonly EmberButton item;
            public ItemAccess(FxDrawer f,EmberButton c){host=f;item=c;}
            public override string Name{get{return item.AccessibleName??item.Text;}}
            public override Rectangle Bounds{get{return host.RectangleToScreen(item.Bounds);}}
            public override AccessibleRole Role{get{return item.MenuIndex>=0?AccessibleRole.ListItem:item.Picker?AccessibleRole.ComboBox:item.Range?AccessibleRole.Slider:item.Interactive?AccessibleRole.PushButton:AccessibleRole.StaticText;}}
            public override AccessibleStates State{get{
                if(item.Picker)return host.picker==item?AccessibleStates.Expanded:AccessibleStates.Collapsed;
                return item.MenuIndex>=0&&item.Selected?AccessibleStates.Selected:AccessibleStates.None;
            }}
            public override string Value{get{return item.Range?item.Value.ToString():item.Text;}}
            public override void DoDefaultAction(){if(item.Click!=null&&!host.IsDisposed&&host.items.Contains(item))item.Click();}
        }
        protected override AccessibleObject CreateAccessibilityInstance(){return new DrawerAccess(this);}
        public void SwitchPage(int n){
            if(n==page&&!railPage&&!eclipsePage)return;
            eclipsePage=false;
            railPage=false;
            page=n;Render();
        }
        static readonly string[] detail={"沿输入框边缘循环，工作时逐渐加速","高度和节奏跟随推理档位与任务时长","输入时短暂放电，试放不会发送消息","为运行中的会话显示流光","保留账号栏上方的黑炎","沿主会话顶部两条纹理线流动","主会话运行时，背景切换为动态效果","仅在主会话运行且背景动画展开后显示","调整输入框底板，不改变聊天背景"};
        bool changed,finished;
        readonly string path;
        readonly Font heading;
        void Finish(){
            if(finished)return;
            finished=true;tick.Stop();testArcMs=-5000;
            if(!keep&&changed&&host.running&&!host.IsDisposed)host.ApplyFx(original.Copy());
        }
        void Save(){
            try{draft.Validate();SaveFx(path,draft);}
            catch(Exception ex){
                if(!(ex is IOException)&&!(ex is UnauthorizedAccessException)&&!(ex is System.Runtime.Serialization.SerializationException))throw;
                error.Text="未保存，请检查目录";error.ForeColor=Color.Salmon;error.Invalidate();return;
            }
            keep=true;Close();
        }
        public FxDrawer(Arc owner,string settingsPath=null){
            host=owner;path=settingsPath??EffectsFile;original=Fx.Copy();draft=original.Copy();
            var sc=owner.live;
            var area=sc.ChatPanelRect;
            if(area.IsEmpty)area=Screen.FromHandle(owner.Handle).WorkingArea;
            var work=Screen.FromRectangle(area).WorkingArea;
            area=Rectangle.Intersect(area,work);
            zoom=Math.Max(.75f,Math.Min(Math.Max(1,sc.DpiScale),Math.Min((area.Width-14)/482f,(work.Height-16)/510f)));
            FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;
            AutoScaleMode=AutoScaleMode.None;DoubleBuffered=true;KeyPreview=true;
            Font=new Font("Microsoft YaHei UI",D(13),FontStyle.Regular,GraphicsUnit.Pixel);
            heading=new Font(Font.FontFamily,D(16),FontStyle.Bold,GraphicsUnit.Pixel);
            Text="暗红余烬 · 特效设置";BackColor=bg;ForeColor=Color.FromArgb(243,236,235);
            ClientSize=new Size(D(482),D(510));
            int right=Math.Min(work.Right,area.Right)-D(10);
            int bottom=Math.Min(work.Bottom-6,sc.EditorRect.Top-D(64));
            Location=new Point(Math.Max(work.Left,right-Width),Math.Max(work.Top+6,bottom-Height));
            using(var shape=Rim(0,0,Width,Height,D(16)))Region=new Region(shape);
            int tw=Width,th=Height;
            Shown+=delegate{
                System.Threading.ThreadPool.QueueUserWorkItem(delegate{
                    Bitmap result=null;
                    try{
                        result=BuildComposerPlateBitmap(tw,th,true,22,true);
                        var ready=result;
                        lock(this){
                            if(finished)return;
                            texture=ready;result=null;
                        }
                        BeginInvoke(new Action(delegate{if(!finished)Invalidate();}));
                    }catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex.Message);}
                    finally{if(result!=null)result.Dispose();}
                });
            };
            Disposed+=delegate{lock(this){if(texture!=null)texture.Dispose();}heading.Dispose();Font.Dispose();};
            Paint+=delegate(object sender,PaintEventArgs ev){
                var g=ev.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
                using(var frame=Rim(1,1,Width-2,Height-2,D(16)))
                using(var pen=new Pen(Color.FromArgb(96,63,56),1.5f))g.DrawPath(pen,frame);
                using(var line=new Pen(Color.FromArgb(54,48,48))){
                    g.DrawLine(line,D(16),D(55),Width-D(16),D(55));
                    g.DrawLine(line,D(16),D(446),Width-D(16),D(446));
                    g.DrawLine(line,D(127),D(70),D(127),D(431));
                }
                using(var pen=new Pen(Color.FromArgb(204,100,79),D(2.7f))){
                    pen.StartCap=pen.EndCap=LineCap.Round;
                    for(int i=0;i<3;i++)g.DrawLine(pen,D(20+6*i),D(34),D(26+6*i),D(21));
                }
            };
            var title=LabelAt(false,"特效设置",48,9,128,37);title.ForeColor=ForeColor;title.Font=heading;

            Add(cost,false,184,12,238,31);cost.Right=true;
            var close=ActionAt(false,"",434,11,34,34,Close);
            close.Icon=9;close.Quiet=true;close.AccessibleName="关闭并放弃更改";
            for(int i=0,row=0;i<names.Length;i++){
                int n=i;if(!Skin.LocalArt&&(i==6||i==7))continue;
                var tab=ActionAt(false,names[i],12,70+row++*40,104,35,delegate{SwitchPage(n);});
                tab.Icon=i;tabs[i]=tab;
            }

            ActionAt(false,"恢复默认",13,460,90,35,delegate{draft=new FxConfig();Preview();Render();}).Quiet=true;
            Add(error,false,111,460,175,35);error.ForeColor=muted;
            ActionAt(false,"取消",292,460,79,35,Close);
            ActionAt(false,"保存",381,460,84,35,Save).Primary=true;
            FormClosed+=delegate{Finish();};
            tick.Tick+=delegate{UpdateScore();};tick.Start();fixedCount=items.Count;Render();UpdateScore();
        }
        protected override void Dispose(bool disposing){if(disposing){Finish();tick.Dispose();}base.Dispose(disposing);}
        bool eclipsePage;
        void EclipseSettings(FxPart p){
            var e=draft.Eclipse;
            ActionAt(true,eclipsePage?"‹  光影样式":"动态与性能  ›",187,35,126,30,delegate{eclipsePage=!eclipsePage;Render();});
            LabelAt(true,draft.Eye.On?"开眼时释放，结束回收":"请先开启会话背景",4,35,181,30);
            if(!eclipsePage){
                string[] labels={"暗蚀  ·  破碎日冕","血丝  ·  密集纤维","幽烬  ·  暗流烟尘"};
                LabelAt(true,"光影风格",4,76,75,31);
                EmberButton select=null;
                select=ActionAt(true,labels[p.Style],84,76,224,32,delegate{PickStyle(select,p,labels);});
                select.Picker=true;
                for(int i=0;i<2;i++){
                    int k=i;
                    var chip=ActionAt(true,k==0?"暗红":"酒红",4+k*155,115,149,30,delegate{p.Palette=k;Preview();Render();});
                    chip.Swatch=Color.FromArgb(k==0?157:140,k==0?33:23,k==0?39:65);chip.Selected=p.Palette==k;
                }
                Slider("透明度",149,0,200,100*p.Bright,v=>p.Bright=v/100,"%");
                Slider("放射半径",184,45,100,100*p.Size,v=>p.Size=v/100,"%");
                Slider("纤维密度",219,0,160,e.Density,v=>e.Density=(int)v,"%");
                Slider("光晕强度",254,0,150,100*p.Glow,v=>p.Glow=v/100,"%");
                Slider("边缘锐度",289,50,160,e.Sharpness,v=>e.Sharpness=(int)v,"%");
                Slider("扰动强度",324,0,160,e.Warp,v=>e.Warp=(int)v,"%");
            }else{
                Slider("粒子密度",78,0,160,e.Sparks,v=>e.Sparks=(int)v,"%");
                Slider("动画速度",120,50,150,100*p.Speed,v=>p.Speed=v/100,"×");
                LabelAt(true,"思考档位联动",4,166,190,32);
                var effort=ActionAt(true,e.IgnoreEffort?"关闭":"开启",231,166,86,32,delegate{e.IgnoreEffort=!e.IgnoreEffort;Preview();Render();});
                effort.Selected=!e.IgnoreEffort;effort.Toggle=true;effort.AccessibleName="思考档位联动";
                LabelAt(true,"执行时长联动",4,208,190,32);
                var duration=ActionAt(true,e.IgnoreDuration?"关闭":"开启",231,208,86,32,delegate{e.IgnoreDuration=!e.IgnoreDuration;Preview();Render();});
                duration.Selected=!e.IgnoreDuration;duration.Toggle=true;duration.AccessibleName="执行时长联动";
                LabelAt(true,"独立刷新率上限",4,255,307,30);
                for(int i=0;i<3;i++){
                    int hz=30<<i;
                    ActionAt(true,hz+" Hz",4+104*i,292,98,32,delegate{e.Hz=hz;Preview();Render();}).Selected=e.Hz==hz;
                }
                LabelAt(true,"仅使用界面可见的档位，待机休眠",4,329,310,28);
            }
        }
        bool railPage;
        EmberButton railStats,cpuStats;
        long statTime,statSamples;
        double cpuTime;
        static double CpuMs(){
            using(var process=System.Diagnostics.Process.GetCurrentProcess())return process.TotalProcessorTime.TotalMilliseconds;
        }
        void ReadRailStats(){
            long now=Clock.ElapsedMilliseconds,elapsed=now-statTime;
            if(elapsed<600||railStats==null)return;
            long samples=System.Threading.Interlocked.Read(ref barGood);
            double cpu=CpuMs();
            railStats.Text=String.Format("有效采样  {0:F0} Hz     最近读取  {1:F2} ms",
                (samples-statSamples)*1000.0/elapsed,System.Threading.Interlocked.Read(ref barSampleUs)/1000.0);
            cpuStats.Text=String.Format("皮肤进程 CPU  {0:F2}%  ·  整机口径",100*(cpu-cpuTime)/elapsed/Environment.ProcessorCount);
            statTime=now;statSamples=samples;cpuTime=cpu;
            railStats.Invalidate();cpuStats.Invalidate();
        }
        void RenderRailSettings(){
            ActionAt(true,"‹  返回样式",4,38,100,30,delegate{railPage=false;Render();});
            LabelAt(true,"定位采样上限  ·  Hz",4,75,304,26);
            var choices=new EmberButton[FxConfig.Rates.Length];
            for(int i=0;i<choices.Length;i++){
                int hz=FxConfig.Rates[i];
                var button=choices[i]=ActionAt(true,hz.ToString(),4+i%4*78,106+i/4*36,71,31,delegate{
                    draft.RailHz=hz;
                    for(int k=0;k<choices.Length;k++){
                        choices[k].Selected=FxConfig.Rates[k]==hz;choices[k].Invalidate();
                    }
                    Preview();
                });
                button.Selected=draft.RailHz==hz;
                button.AccessibleName=hz+" Hz";
            }
            LabelAt(true,"动态刷新",4,184,180,32);
            EmberButton auto=null,rest=null;
            Action sync=delegate{
                auto.Selected=!draft.FixedRail;auto.Text=auto.Selected?"开启":"关闭";auto.Invalidate();
                if(rest!=null){rest.Selected=!draft.KeepRailWarm;rest.Text=rest.Selected?"开启":"关闭";rest.Invalidate();}
            };
            auto=ActionAt(true,"",231,184,86,32,delegate{draft.FixedRail=!draft.FixedRail;Preview();Render();});
            auto.Toggle=true;auto.AccessibleName="动态刷新";
            if(!draft.FixedRail){
                LabelAt(true,"滚动结束降频",4,220,199,32);
                rest=ActionAt(true,"",231,220,86,32,delegate{draft.KeepRailWarm=!draft.KeepRailWarm;sync();Preview();Render();});
                rest.Toggle=true;rest.AccessibleName="滚动结束降频";
                LabelAt(true,draft.KeepRailWarm?"非滚动时最高 120 Hz":"悬停最高 120 Hz，移出后 15 Hz",4,252,312,29);
            }else LabelAt(true,"可见时持续按所选档位采样",4,222,312,30);
            sync();
            railStats=LabelAt(true,"正在采样…",4,291,314,30);
            cpuStats=LabelAt(true,"",4,322,314,30);
            statTime=Clock.ElapsedMilliseconds;statSamples=System.Threading.Interlocked.Read(ref barGood);cpuTime=CpuMs();
        }
        void UpdateScore(){
            if(railPage)ReadRailStats();
            if(animationsPaused){
                if(cost.Text!="全局动画已暂停"){
                    cost.ForeColor=muted;cost.Text="全局动画已暂停";cost.Invalidate();
                }
                return;
            }
            bool work=host.live!=null&&host.live.Busy;
            int value=draft.Score(false,work,Clock.ElapsedMilliseconds-LastArcMs()<860);
            string next=String.Format("预估 {0} {1}   /   峰值 {2}",value<30?"低":value<60?"中":"高",value,draft.Score(true,true,true));
            if(cost.Text==next)return;cost.Text=next;cost.Invalidate();
            cost.ForeColor=value<30?Color.DarkSeaGreen:value<60?Color.BurlyWood:Color.Salmon;
        }
        void Preview(){
            if(finished)return;
            changed=true;draft.Validate();host.ApplyFx(draft.Copy());
            error.ForeColor=muted;error.Text="预览中 · 尚未保存";error.Invalidate();UpdateScore();
        }
        void Slider(string title,int y,int lo,int hi,float initial,Action<float> change,string unit){
            LabelAt(true,title,4,y,69,35);
            var val=LabelAt(true,"",253,y,57,35);val.Right=true;
            var bar=new EmberButton{Min=lo,Max=hi,Value=(int)Math.Round(initial),Range=true,AccessibleName=title};
            Add(bar,true,76,y,174,35);
            Action<int> show=delegate(int v){val.Text=unit=="×"?(v/100f).ToString("0.00")+"×":v+unit;};
            bar.Changed=delegate(int v){show(v);val.Invalidate();change(v);Preview();};show(bar.Value);
        }
        void Render(){
            DismissStyles();
            if(focus!=null&&items.IndexOf(focus)>=fixedCount)focus=tabs[page];
            items.RemoveRange(fixedCount,items.Count-fixedCount);
            hover=null;pressed=null;
            for(int i=0;i<tabs.Length;i++)if(tabs[i]!=null){tabs[i].Selected=i==page;tabs[i].Invalidate();}
            var p=draft.Parts()[page];
            EmberButton enable=null;
            Action repaint=delegate{
                enable.Selected=p.On;enable.Text=p.On?"开启":"关闭";
                enable.AccessibleName=names[page]+enable.Text;
                enable.Invalidate();
            };
            enable=ActionAt(true,"",231,0,86,32,delegate{p.On=!p.On;repaint();Preview();});
            enable.Toggle=true;repaint();
            var caption=LabelAt(true,names[page],4,0,178,32);caption.ForeColor=ForeColor;caption.Font=heading;
            if(page==7){EclipseSettings(p);Invalidate(R(10,65,460,370));return;}
            if(page==3){
                if(railPage){RenderRailSettings();Invalidate(R(10,65,460,370));return;}
                LabelAt(true,detail[page],4,34,200,26);
                ActionAt(true,"刷新设置  ›",210,34,100,29,delegate{railPage=true;Render();});
            }else LabelAt(true,detail[page],4,32,312,26);
            int y=69;
            if(page==0||page==3){
                LabelAt(true,"流光样式",4,y,72,30);
                var choices=page==0?new[]{"余烬  ·  单点追尾","双弧  ·  逆向交汇","暗潮  ·  宽雾漫流","血脉  ·  双拍长弧","熔环  ·  三段脉冲"}:new[]{"底部扫光","内发光脉冲","外光晕脉动"};
                EmberButton list=null;
                list=ActionAt(true,choices[p.Style],84,y,224,32,delegate{PickStyle(list,p,choices);});
                list.Picker=true;y+=42;
            }
            if(page!=8){
                var swatches=new[]{"暗红","酒红","锈铜","冷灰"};
                int count=page==7?2:4;
                var chips=new EmberButton[count];
                for(int i=0;i<count;i++){
                    int k=i;
                    var chip=chips[i]=ActionAt(true,swatches[i],4+i*77,y,72,31,delegate{
                        chips[p.Palette].Selected=false;chips[p.Palette].Invalidate();p.Palette=k;chips[k].Selected=true;chips[k].Invalidate();Preview();
                    });
                    chip.Swatch=Color.FromArgb(unchecked((int)0xff000000)|FxRgb(0xbf3739,new FxPart{Palette=i}));
                    chip.Selected=p.Palette==i;
                }
                y+=40;
            }
            Slider(page==8?"烟玻璃":page==6?"底纹亮度":"亮度",y,minB[page],maxB[page],100*p.Bright,v=>p.Bright=v/100,"%");y+=37;
            if(page!=6&&page!=7){
                Slider(page==8?"锈迹":"光晕",y,0,page==8?100:150,p.Glow*100,v=>p.Glow=v/100,"%");y+=37;
            }
            if(page!=8){
                Slider(page==3?"线宽":page==7?"半径":"尺寸",y,minS[page],maxS[page],p.Size*100,v=>p.Size=v/100,"%");y+=37;
                Slider("速度",y,50,150,p.Speed*100,v=>p.Speed=v/100,"×");y+=37;
            }
            if(page==6){
                LabelAt(true,"持续模式",4,y,92,30);
                string[] modes={"自动识别","始终月读","始终原图"};
                for(int i=0;i<3;i++){
                    int k=i;
                    ActionAt(true,modes[i],4+104*i,y+34,98,33,delegate{p.Style=k;Preview();Render();}).Selected=p.Style==k;
                }
            }
            if(page==2)ActionAt(true,"试放闪电",4,y+6,108,34,delegate{testArcMs=Clock.ElapsedMilliseconds;uiWake.Set();});
            if(page==3)Slider("近期会话",y,5,10,p.Count,v=>p.Count=(int)v," 条");
            Invalidate(R(10,65,460,370));
        }
    }
}
