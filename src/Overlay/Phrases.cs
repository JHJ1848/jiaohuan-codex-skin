using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

partial class Arc
{
    // Quick phrases are user-local data. Never include them in a theme archive.
    static readonly string PhrasePath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex","obsidian","phrases.json");
    static string[] LoadPhrases(string file){
        if(!File.Exists(file)){
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using(var f=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                f.WriteByte(91);f.WriteByte(93);
            }
        }
        using(var f=File.OpenRead(file)){
            if(f.Length>1048576)throw new InvalidDataException();
            var j=new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(string[]));
            var rows=j.ReadObject(f) as string[];
            if(rows==null)throw new InvalidDataException();
            foreach(var row in rows)if(!ValidPhrase(row))throw new InvalidDataException();
            return rows;
        }
    }
    static bool ValidPhrase(string row){
        if(String.IsNullOrWhiteSpace(row)||row.Length>1000)return false;
        foreach(char c in row)if(char.IsControl(c)||c==0x2028||c==0x2029)return false;
        return true;
    }
    static void SavePhrases(string file,string[] before,string[] after){
        foreach(var row in after)if(!ValidPhrase(row))throw new InvalidDataException();
        if(!System.Linq.Enumerable.SequenceEqual(LoadPhrases(file),before))throw new IOException("列表已更新，请重新打开。");
        string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(string[])).WriteObject(f,after);
                if(f.Length>1048576)throw new InvalidDataException();
                f.Flush(true);
            }
            File.Replace(tmp,file,null);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    sealed class PhraseMenu:Form{
        readonly Arc owner;
        Bitmap plate;
        Rectangle tab;
        Point savedInset;
        IntPtr savedHost;
        Rectangle CompactTab(Rectangle client,bool reuse){
            int w=D(66),h=D(32);
            int right=client.Right-(reuse?savedInset.X:D(18));
            int bottom=client.Bottom-(reuse?savedInset.Y:D(154));
            right=Math.Max(client.Left+w,Math.Min(client.Right,right));
            bottom=Math.Max(client.Top+client.Height/2+h,Math.Min(client.Bottom,bottom));
            return new Rectangle(right-w,bottom-h,w,h);
        }
        static readonly Color panel=Color.FromArgb(21,20,21),ink=Color.FromArgb(236,231,230),dim=Color.FromArgb(180,168,169),accent=Color.FromArgb(Skin.Accent);
        const int PageSize=6;
        string[] rows=new string[0];
        int start,hover=-1,pressed=-1;
        float scale=1,lastFontDpi;Font uiFont;
        string note="";
        bool open,editing,sending,broken,controlsOnly;
        public void Warn(string message){
            MessageBox.Show(message,Skin.Name,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        long noticeUntil,acceptAt;
        int edge,bottom,available;
        IntPtr host;
        Rectangle lastEditor;
        string currentTitle;
        public PhraseMenu(Arc parent){
            owner=parent;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;
            StartPosition=FormStartPosition.Manual;DoubleBuffered=true;BackColor=panel;
            AccessibleName="常用语";Cursor=Cursors.Hand;
            try{rows=LoadPhrases(PhrasePath);}catch{broken=true;}
        }
        protected override bool ShowWithoutActivation{get{return true;}}
        bool passthrough;
        protected override CreateParams CreateParams{get{
            var p=base.CreateParams;
            p.ExStyle|=WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW;
            if(passthrough)p.ExStyle|=WS_EX_LAYERED|WS_EX_TRANSPARENT;
            return p;
        }}
        public void FadeAway(){
            if(!Visible||controlsOnly)return;
            // An expanded list must stop accepting sends as soon as chat is gone.
            if(open||editing){Hide();CloseList();return;}
            double alpha=Math.Min(254,owner.composerFade.Alpha)/255.0;
            if(Opacity!=alpha)Opacity=alpha;
            if(!passthrough){passthrough=true;UpdateStyles();}
        }
        protected override void WndProc(ref Message m){
            if(m.Msg==0x21){m.Result=(IntPtr)3;return;}
            base.WndProc(ref m);
        }
        protected override void Dispose(bool disposing){if(disposing){if(plate!=null)plate.Dispose();if(uiFont!=null)uiFont.Dispose();}base.Dispose(disposing);}
        int D(float px){return (int)Math.Round(px*scale);}
        int capacity=PageSize;
        int Count{get{return Math.Min(capacity,Math.Max(0,rows.Length-start));}}
        void Place(){
            if(scale!=lastFontDpi){
                lastFontDpi=scale;var prev=uiFont;
                uiFont=new Font("Microsoft YaHei UI",13.5f*scale,FontStyle.Regular,GraphicsUnit.Pixel);
                Font=uiFont;if(prev!=null)prev.Dispose();
            }
            int w=open?Math.Min(D(320),available):tab.Width;
            int h=open?D(44+Math.Max(1,Count)*37+33):D(32);
            var dest=open?new Rectangle(edge-w,bottom-h,w,h):tab;
            if(Bounds==dest)return;
            if(Size==dest.Size){Location=dest.Location;stackDirty=true;return;}
            Bounds=dest;
            using(var path=Rim(0,0,w,h,D(10))){
                var old=Region;Region=new Region(path);if(old!=null)old.Dispose();
            }
            Invalidate();stackDirty=true;
        }
        public void CloseList(){
            if(!open)return;
            open=false;hover=pressed=-1;note="";Place();Invalidate();
        }
        public void Sync(Scene sc,IntPtr h){
            var settings=owner.drawer;
            var front=GetForegroundWindow();
            bool inSettings=settings!=null&&settings.IsHandleCreated&&front==settings.Handle;
            if(editing||h==IntPtr.Zero||(h!=front&&!inSettings)||isMoveSizing||!HostVisible(h)){
                if(Visible)Hide();if(!editing)CloseList();return;
            }
            bool compact=sc==null||sc.EditorRect.IsEmpty;
            if(compact||h!=host||currentTitle!=sc.Title)CloseList();
            host=h;
            if(!compact){
                float dpi=Math.Min(3f,Math.Max(.8f,sc.DpiScale));
                bool changed=controlsOnly||sc.EditorRect!=lastEditor||scale!=dpi||currentTitle!=sc.Title;
                lastEditor=sc.EditorRect;scale=dpi;currentTitle=sc.Title;
                compact=!LayoutMenu(sc,changed);
                if(!compact){
                    savedHost=h;
                    savedInset=new Point(sc.ClientRect.Right-tab.Right,sc.ClientRect.Bottom-tab.Bottom);
                }
            }
            if(compact){
                CloseList();
                scale=GetWindowDpiScale(h);
                var client=GetClientScreenRect(h,GetWindowScreenRect(h));
                tab=CompactTab(client,h==savedHost);
                if(!client.Contains(tab)){Hide();return;}
                Place();
            }
            if(compact!=controlsOnly){
                controlsOnly=compact;hover=pressed=-1;
                AccessibleName=compact?"皮肤设置与动画开关":"常用语";
                Invalidate();
            }
            foreach(var cut in cutouts)if(Bounds.IntersectsWith(cut)){if(Visible)Hide();return;}
            // This is a normal WinForms window, unlike the per-pixel layered panes.
            double opacity=controlsOnly?1:owner.composerFade.Alpha/255.0;
            if(passthrough){passthrough=false;UpdateStyles();}
            if(Opacity!=opacity)Opacity=opacity;
            if(!Visible){Show();stackDirty=true;}
            if(note.Length>0 && Clock.ElapsedMilliseconds>=noticeUntil && !broken){note="";Invalidate();}
        }
        bool LayoutMenu(Scene sc,bool changed){
            var r=sc.EditorRect;
            var panelBox=Rectangle.Intersect(sc.ClientRect,sc.ChatPanelRect);
            if(sc.ChatPanelRect.IsEmpty)panelBox=sc.ClientRect;
            if(!panelBox.Contains(r))return false;
            int right=Math.Min(panelBox.Right-D(12),r.Right-D(4));
            int y=r.Top-D(48);
            int width=right-Math.Max(panelBox.Left+D(8),r.Left);
            int tw=D(146),th=D(32);
            // During a split transition the panel can temporarily span the whole client.
            bool beside=Math.Min(r.Left-panelBox.Left,panelBox.Right-r.Right)>=tw+D(21);
            var nextTab=beside?new Rectangle(r.Right+D(9),r.Top+D(8),tw,th)
                              :new Rectangle(right-tw,y-th,tw,th);
            if(tab!=nextTab){tab=nextTab;changed=true;}
            int cap=Math.Min(PageSize,(y-panelBox.Top-D(84))/D(37));
            if(cap<1||width<D(180)||y-panelBox.Top<D(160)){return false;}
            if(right!=edge||bottom!=y||width!=available||cap!=capacity||changed){
                edge=right;bottom=y;available=width;capacity=cap;
                if(open)start=Math.Min(start,Math.Max(0,rows.Length-1));
                Place();
            }

            return true;
        }
        public static void CheckLayout(List<string> failures){
            using(var menu=new PhraseMenu(null)){
                menu.rows=new string[]{"继续","评估一下方案","较长的常用语用于检查窄窗口和编辑区域"};
                foreach(float dpi in new[]{1f,1.5f,2f}){
                    menu.scale=dpi;
                    var moved=new Rectangle(300,140,1250,850);
                    menu.savedInset=new Point(130,158);
                    var compactTab=menu.CompactTab(moved,true);
                    if(compactTab.Right!=moved.Right-130||compactTab.Bottom!=moved.Bottom-158||
                       !moved.Contains(menu.CompactTab(moved,false)))
                        failures.Add("Compact buttons did not follow the host");
                    menu.controlsOnly=true;menu.open=false;
                    menu.tab=new Rectangle(100,100,menu.D(66),menu.D(32));
                    menu.Place();
                    if(menu.Hit(new Point(menu.D(17),menu.D(16)))!=4 ||
                       menu.Hit(new Point(menu.D(50),menu.D(16)))!=5 ||
                       menu.Hit(new Point(0,menu.D(16)))!=-1)
                        failures.Add("Compact controls must only expose settings and animation toggle");
                    menu.controlsOnly=false;
                    foreach(int right in new[]{2560,1800,2559}){
                        var sc=new Scene{ClientRect=new Rectangle(0,0,2560,1528),
                            ChatPanelRect=new Rectangle(540,54,(right==2559?2560:right)-540,1474),
                            EditorRect=new Rectangle(right==2560?999:620,1358,1105,147)};
                        foreach(bool expand in new[]{false,true}){
                            menu.open=expand;
                            if(!menu.LayoutMenu(sc,true)||!sc.ChatPanelRect.Contains(menu.Bounds)||
                                menu.Bounds.IntersectsWith(sc.EditorRect)||
                                (!expand && (menu.Left>sc.EditorRect.Right)!=(right==2560)))
                                failures.Add("Phrase menu bounds "+menu.Bounds+" @"+dpi+" right="+right);
                            using(var bitmap=new Bitmap(menu.Width,menu.Height))
                                menu.DrawToBitmap(bitmap,menu.ClientRectangle);
                            int tail=expand?menu.D(85):0;
                            if(menu.Hit(new Point(menu.Width-tail-menu.D(16),menu.D(16)))!=5||
                               menu.Hit(new Point(menu.Width-tail-menu.D(49),menu.D(16)))!=4)
                                failures.Add("Animation and settings hit areas overlap");
                        }
                    }
                }
            }
        }
        void Reload(){
            try{rows=LoadPhrases(PhrasePath);broken=false;note="";}
            catch{broken=true;rows=new string[0];note="请检查 phrases.json";}
            start=0;
        }
        int Hit(Point p){
            if(!ClientRectangle.Contains(p))return -1;
            int tail=open?D(85):0;
            if((!open||p.Y<D(43))&&p.X<Width-tail){
                if(p.X>=Width-tail-D(32))return 5;
                if(p.X>=Width-tail-D(65))return 4;
            }
            if(controlsOnly)return -1;
            if(!open)return 0;
            if(p.Y<D(43))return p.X>=Width-D(40)?0:p.X>=Width-D(85)?1:-1;
            int at=(p.Y-D(43))/D(37);
            if(at<Count)return 10+2*(start+at)+(p.X>=Width-D(43)?1:0);
            if(Count==0&&!broken&&p.Y<Height-D(33))return 1;
            if(p.Y>=Height-D(34)&&rows.Length>capacity)return p.X>=Width-D(38)?3:p.X>=Width-D(74)?2:-1;
            return -1;
        }
        protected override void OnMouseMove(MouseEventArgs e){
            int k=Hit(e.Location);if(k==hover)return;
            hover=k;Cursor=k<0?Cursors.Default:Cursors.Hand;
            Invalidate();
        }
        protected override void OnMouseLeave(EventArgs e){hover=-1;Invalidate();base.OnMouseLeave(e);}
        protected override void OnMouseDown(MouseEventArgs e){pressed=Hit(e.Location);base.OnMouseDown(e);}
        protected override void OnMouseUp(MouseEventArgs e){
            int k=Hit(e.Location);bool match=k==pressed;pressed=-1;
            if(!match||k<0||editing||sending)return;
            if(GetForegroundWindow()!=host){
                var settings=owner.drawer;
                if(k==5&&e.Button==MouseButtons.Left&&settings!=null&&settings.IsHandleCreated&&GetForegroundWindow()==settings.Handle)owner.ToggleAnimations();
                if(k==4&&e.Button==MouseButtons.Left&&settings!=null&&settings.IsHandleCreated&&GetForegroundWindow()==settings.Handle)settings.Close();
                return;
            }
            if(e.Button==MouseButtons.Right && k>=10)k|=1;
            else if(e.Button!=MouseButtons.Left)return;
            if(k==5){owner.ToggleAnimations();return;}
            if(k==4){if(!sending)owner.ShowSettings(true);return;}
            if(controlsOnly)return;
            if(k==0){if(open)CloseList();else{Reload();open=true;hover=-1;Place();Invalidate();}return;}
            if(broken)return;
            if(k==2||k==3){int n=start+(k==2?-capacity:capacity);if(n>=0&&n<rows.Length){start=n;hover=-1;Place();Invalidate();}return;}
            if(k==1||k%2==1){int idx=k==1?-1:(k-10)/2;BeginInvoke(new Action(delegate{EditOne(idx);}));return;}
            if(Clock.ElapsedMilliseconds<acceptAt)return;
            string phrase=rows[(k-10)/2];acceptAt=Clock.ElapsedMilliseconds+800;
            sending=true;note="正在发送…";noticeUntil=long.MaxValue;Invalidate();
            var target=host;var editor=watchedEdit;var body=cachedComposer;var title=currentTitle;
            ThreadPool.QueueUserWorkItem(delegate{
                string error;
                try{error=owner.SendPhrase(target,editor,body,title,phrase);}catch{error="请检查会话和输入框";}
                try{BeginInvoke(new Action(delegate{
                    sending=false;note=error;noticeUntil=Clock.ElapsedMilliseconds+4500;
                    if(error.Length==0)CloseList();else Invalidate();
                }));}catch(InvalidOperationException){}
            });
        }
        void Write(Graphics g,string s,Rectangle r,Color c,bool center=false){
            TextRenderer.DrawText(g,s,Font,r,c,TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|
                TextFormatFlags.EndEllipsis|(center?TextFormatFlags.HorizontalCenter:TextFormatFlags.Left));
        }
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            if(plate==null||plate.Size!=ClientSize){
                if(plate!=null)plate.Dispose();
                plate=BuildComposerPlateBitmap(Width,Height,true,42,true);
            }
            g.DrawImageUnscaled(plate,0,0);
            using(var border=new Pen(hover==0?Color.FromArgb(158,91,77):Color.FromArgb(86,61,56),1.2f))
            using(var path=Rim(.8f,.8f,Width-1.7f,Height-1.7f,D(10)))g.DrawPath(border,path);
            float powerX=Width-D(open?101:16);
            float cx=Width-D(open?133.5f:48.5f),cy=open?D(21):Height*.5f;
            using(var pen=new Pen(hover==4?accent:dim,Math.Max(1,scale*1.4f))){
                var hold=g.Save();g.TranslateTransform(cx,cy);
                float radius=scale*6;
                g.DrawEllipse(pen,-radius,-radius,2*radius,2*radius);
                g.DrawEllipse(pen,-scale*2,-scale*2,4*scale,4*scale);
                pen.Width=scale*2.4f;
                for(int j=0;j<8;j++){g.DrawLine(pen,0,-radius,0,-scale*8);g.RotateTransform(45);}
                g.Restore(hold);
                if(!open&&!controlsOnly){pen.Width=1;pen.Color=Color.FromArgb(76,63,60);g.DrawLine(pen,Width-D(65),D(7),Width-D(65),Height-D(7));}
            }
            var state=g.Save();
            g.TranslateTransform(powerX,cy);g.ScaleTransform(scale,scale);
            if(hover==5)using(var fill=new SolidBrush(Color.FromArgb(82,131,67,60)))g.FillEllipse(fill,-12,-12,24,24);
            using(var pen=new Pen(hover==5?ink:animationsPaused?accent:dim,1.35f))
            using(var brush=new SolidBrush(pen.Color)){
                g.DrawEllipse(pen,-8,-8,16,16);
                if(animationsPaused)g.FillPolygon(brush,new[]{new PointF(-2,-4),new PointF(4,0),new PointF(-2,4)});
                else {g.FillRectangle(brush,-3,-3.4f,2,6.8f);g.FillRectangle(brush,1,-3.4f,2,6.8f);}
            }
            g.Restore(state);
            if(controlsOnly)return;
            if(!open){Write(g,"‹",new Rectangle(0,0,D(21),Height),accent,true);Write(g,"常用语",new Rectangle(D(19),0,Width-D(86),Height),ink,true);return;}
            if(Width>=D(218))Write(g,"常用语",new Rectangle(D(12),0,Width-D(166),D(43)),ink);
            Write(g,"＋",new Rectangle(Width-D(83),0,D(43),D(43)),hover==1?ink:accent,true);
            Write(g,"›",new Rectangle(Width-D(40),0,D(40),D(43)),hover==0?ink:dim,true);
            if(Count==0)Write(g,broken?"读取失败":"＋  添加第一条常用语",new Rectangle(0,D(43),Width,D(37)),accent,true);
            for(int j=0;j<Count;j++){
                int i=start+j,k=10+2*i;int y=D(43)+j*D(37);
                if(hover==k||hover==k+1)using(var br=new SolidBrush(Color.FromArgb(154,65,39,39)))using(var box=Rim(D(6),y,Width-D(12),D(36),D(6)))g.FillPath(br,box);
                Write(g,rows[i],new Rectangle(D(12),y,Width-D(60),D(37)),ink);
                Write(g,"编辑",new Rectangle(Width-D(43),y,D(38),D(37)),hover==k+1?accent:dim,true);
            }
            bool pages=rows.Length>capacity;
            Write(g,note!=""?note:Count==0?"":"点击即发送",new Rectangle(D(12),Height-D(35),Width-D(pages?88:23),D(30)),note!=""?accent:dim);
            if(pages){Write(g,"‹",new Rectangle(Width-D(74),Height-D(34),D(36),D(31)),start>0?ink:dim,true);
                Write(g,"›",new Rectangle(Width-D(38),Height-D(34),D(36),D(31)),start+Count<rows.Length?ink:dim,true);}
        }
        Button Btn(string label,int x,Color color){
            var b=new Button{Text=label,Bounds=new Rectangle(D(x),D(105),D(72),D(32)),FlatStyle=FlatStyle.Flat,ForeColor=ink,BackColor=color};
            b.FlatAppearance.BorderSize=0;return b;
        }
        void EditOne(int i){
            if(editing||sending||i>=rows.Length)return;
            editing=true;Hide();
            try{
                using(var f=new Form{Text=i<0?"新增常用语":"编辑常用语",ShowInTaskbar=false,AutoScaleMode=AutoScaleMode.None,
                    StartPosition=FormStartPosition.Manual,FormBorderStyle=FormBorderStyle.None,MaximizeBox=false,MinimizeBox=false,
                    BackColor=panel,ForeColor=ink,ClientSize=new Size(Math.Min(D(386),available),D(154)),Font=Font})
                using(var surface=BuildComposerPlateBitmap(f.Width,f.Height,true,42,true)){
                    f.Location=new Point(edge-f.Width,bottom-f.Height);
                    f.BackgroundImage=surface;f.BackgroundImageLayout=ImageLayout.None;
                    using(var path=Rim(0,0,f.Width,f.Height,D(10)))f.Region=new Region(path);
                    f.Paint+=delegate(object sender,PaintEventArgs ev){
                        ev.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
                        using(var pen=new Pen(Color.FromArgb(99,69,61),1.3f))
                        using(var path=Rim(.8f,.8f,f.Width-1.7f,f.Height-1.7f,D(10)))ev.Graphics.DrawPath(pen,path);
                    };
                    var label=new Label{Text=f.Text,BackColor=Color.Transparent,ForeColor=ink,Bounds=new Rectangle(D(16),D(14),f.Width-D(32),D(24))};
                    var box=new TextBox{MaxLength=1000,Text=i<0?"":rows[i],BackColor=Color.FromArgb(36,33,33),ForeColor=ink,BorderStyle=BorderStyle.FixedSingle,Bounds=new Rectangle(D(16),D(48),f.Width-D(32),D(30))};
                    var save=Btn("保存",298,Color.FromArgb(113,41,48));var cancel=Btn("取消",216,Color.FromArgb(54,49,52));var remove=Btn("删除",16,Color.FromArgb(64,38,40));
                    int bw=Math.Min(D(72),(f.Width-D(44))/3);
                    save.Width=cancel.Width=remove.Width=bw;
                    save.Left=f.Width-D(16)-bw;cancel.Left=save.Left-bw-D(6);
                    remove.Visible=i>=0;cancel.DialogResult=DialogResult.Cancel;f.CancelButton=cancel;f.AcceptButton=save;
                    f.Controls.AddRange(new Control[]{box,label,save,cancel,remove});
                    Action<bool> commit=delegate(bool delete){
                        var next=new List<string>(rows);var text=box.Text.Trim();
                        if(delete){
                            if(i<0||MessageBox.Show(f,"删除这条常用语？","常用语",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                            next.RemoveAt(i);
                        }else{
                            if(!ValidPhrase(text)){label.Text="请输入非空的单行内容";return;}
                            if(i<0)next.Add(text);else next[i]=text;
                        }
                        try{var copy=next.ToArray();SavePhrases(PhrasePath,rows,copy);rows=copy;
                            start=(i<0?Math.Max(0,rows.Length-1):Math.Min(i,Math.Max(0,rows.Length-1)))/capacity*capacity;
                            f.DialogResult=DialogResult.OK;}
                        catch{label.Text="保存失败，请检查文件后重新打开列表";label.ForeColor=accent;}
                    };
                    save.Click+=delegate{commit(false);};remove.Click+=delegate{commit(true);};
                    f.Shown+=delegate{f.Activate();box.Focus();box.SelectAll();};
                    f.ShowDialog();
                }
            }finally{editing=false;hover=-1;note="";Place();Invalidate();uiWake.Set();}
        }
    }
    PhraseMenu quickMenu;
    [StructLayout(LayoutKind.Sequential)]struct FxKey{public ushort Key,Scan;public uint Flags,Time;public IntPtr Extra;}
    [StructLayout(LayoutKind.Sequential)]struct FxMouse{public int X,Y;public uint Data,Flags,Time;public IntPtr Extra;}
    [StructLayout(LayoutKind.Explicit)]struct FxUnion{[FieldOffset(0)]public FxKey Key;[FieldOffset(0)]public FxMouse Mouse;}
    [StructLayout(LayoutKind.Sequential)]struct FxInput{public uint Type;public FxUnion Event;}
    [DllImport("user32.dll")]static extern uint SendInput(uint n,FxInput[] buffer,int size);
    [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
    static bool NoModifiers(){
        return GetAsyncKeyState(16)>=0 && GetAsyncKeyState(17)>=0 && GetAsyncKeyState(18)>=0 && GetAsyncKeyState(91)>=0 && GetAsyncKeyState(92)>=0;
    }
    static FxInput[] PhraseKeys(string text){
        bool enter=text==null;
        var buffer=new FxInput[enter?2:text.Length*2];
        for(int i=0;i<buffer.Length;i++){
            buffer[i].Type=1;
            buffer[i].Event.Key.Key=(ushort)(enter?13:0);
            buffer[i].Event.Key.Scan=(ushort)(enter?0:text[i/2]);
            buffer[i].Event.Key.Flags=(uint)((enter?0:4)|((i%2)*2));
        }
        return buffer;
    }
    static bool SendToEditor(FxInput[] input){
        return SendInput((uint)input.Length,input,Marshal.SizeOf(typeof(FxInput)))==(uint)input.Length;
    }
    static string ComposerText(AutomationElement ed){
        object value;
        if(ed.TryGetCurrentPattern(ValuePattern.Pattern,out value))
            return ((ValuePattern)value).Current.Value.TrimEnd('\r','\n');
        if(ed.TryGetCurrentPattern(TextPattern.Pattern,out value))
            return ((TextPattern)value).DocumentRange.GetText(1004).TrimEnd('\r','\n');
        throw new InvalidOperationException();
    }
    static bool SafeButtons(AutomationElement body,AutomationElement editor,out AutomationElement submit,out bool working){
        submit=null;working=false;
        Rectangle frame=ReadBox(body),text=ReadBox(editor);
        if(frame.IsEmpty||text.IsEmpty||!frame.IntersectsWith(text))return false;
        foreach(AutomationElement b in ReadRail(body)){
            if(b.Cached.ControlType!=ControlType.Button||b.Cached.IsOffscreen)continue;
            string n=(b.Cached.Name??"").ToLowerInvariant().Trim();
            Rectangle r=Box(b.Cached.BoundingRectangle);
            if(r.IsEmpty)continue;
            if(n.StartsWith("移除")||n.StartsWith("删除")||n.StartsWith("remove")||n.StartsWith("detach")||
               n.StartsWith("取消附加")||r.Bottom<=text.Top+2)return false;
            if(r.Right<frame.Right-54||r.Bottom<frame.Bottom-65)continue;
            if(n.StartsWith("停止")||n=="stop"||n.StartsWith("stop "))working=true;
            if(n.StartsWith("发送")||n=="send"||n.StartsWith("send ")||n=="提交"||n=="submit"||
               n.StartsWith("排队")||n.StartsWith("加入队列")||n=="queue"||n.StartsWith("queue ")||
               n=="引导"||n=="steer"||n=="steer turn")submit=b;
        }
        return true;
    }
    bool SameComposer(IntPtr h,AutomationElement ed,AutomationElement body,string title,bool focus){
        if(!running||h==IntPtr.Zero||activeTargetHwnd!=h||cachedComposer!=body||ed!=watchedEdit||GetForegroundWindow()!=h||!NoModifiers())return false;
        if(live==null||live.Title!=title||ed.Current.IsOffscreen||!ed.Current.IsEnabled)return false;
        if(focus&&!ed.Current.HasKeyboardFocus && !Automation.Compare(AutomationElement.FocusedElement,ed))return false;
        return GetForegroundWindow()==h;
    }
    string SendPhrase(IntPtr h,AutomationElement ed,AutomationElement body,string title,string phrase){
        if(ed==null||body==null||!ValidPhrase(phrase)||!SameComposer(h,ed,body,title,false))return "会话已切换，未发送";
        AutomationElement primary;
        if(!MainComposer(body,out primary)||!ReadBox(primary).Contains(ReadBox(body)))return "主对话位置已变化，未发送";
        uint pid;GetWindowThreadProcessId(h,out pid);
        using(var p=Process.GetProcessById((int)pid)){
            if(p.MainModule.FileName.IndexOf("OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)<0 || ed.Current.ProcessId!=(int)pid)
                return "请在 Codex 会话中使用";
        }
        AutomationElement send;bool working;
        if(!String.IsNullOrWhiteSpace(ComposerText(ed)))return "有未发送的草稿，已保留";
        if(!SafeButtons(body,ed,out send,out working))return "请先处理附件或引用";
        ed.SetFocus();
        for(int i=0;i<10&&!ed.Current.HasKeyboardFocus;i++)Thread.Sleep(20);
        var typed=PhraseKeys(phrase);
        if(!String.IsNullOrWhiteSpace(ComposerText(ed))||!SameComposer(h,ed,body,title,true))return "未定位到空输入框";
        if(!SendToEditor(typed))return "输入未完成，未发送";
        for(int i=0;i<30;i++){
            Thread.Sleep(27);
            if(!SameComposer(h,ed,body,title,true))return "焦点已改变，未发送";
            if(ComposerText(ed)!=phrase)continue;
            if(!SafeButtons(body,ed,out send,out working))return "请检查附件，未发送";
            if(send==null&&!working)continue;
            if(send!=null&&!send.Current.IsEnabled)continue;
            object action=null;
            bool canInvoke=send!=null&&send.TryGetCurrentPattern(InvokePattern.Pattern,out action);
            if(ComposerText(ed)!=phrase || !SameComposer(h,ed,body,title,true))return "内容已变化，未发送";
            // Use Codex's own submit action. Never click Stop or retry submission.
            if(canInvoke)((InvokePattern)action).Invoke();
            else if(!SendToEditor(PhraseKeys(null)))return "未发送，请检查输入框";
            scanWake.Set();
            for(int k=0;k<16;k++){
                Thread.Sleep(45);
                if(watchedEdit!=ed||GetForegroundWindow()!=h||String.IsNullOrWhiteSpace(ComposerText(ed)))return "";
            }
            return "未确认发送，请检查输入框";
        }
        return "未发送，请检查输入框";
    }
}
