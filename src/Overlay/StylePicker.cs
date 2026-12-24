using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

partial class Arc
{
    sealed partial class FxDrawer
    {
        // Draw the selector last in the drawer's back buffer. The items are also
        // part of its accessible child list, with no secondary HWND or focus hop.
        EmberButton picker;
        Rectangle pickBounds;
        int pickStart;

        void PickStyle(EmberButton button,FxPart part,string[] choices)
        {
            if(finished)return;
            if(picker!=null){DismissStyles();return;}
            picker=button;
            pickStart=items.Count;
            int pad=D(5),line=D(35);
            var b=button.Bounds;
            pickBounds=new Rectangle(b.Left-D(6),b.Bottom+D(4),b.Width+D(9),2*pad+line*choices.Length);
            for(int i=0;i<choices.Length;i++){
                int n=i;
                var option=new EmberButton {
                    Text=choices[n],MenuIndex=n,Selected=n==part.Style,
                    Bounds=new Rectangle(pickBounds.Left+pad,pickBounds.Top+pad+line*n,pickBounds.Width-pad*2,line)
                };
                option.Redraw=delegate{Invalidate(option.Bounds);};
                option.Click=delegate{
                    if(picker!=button||!items.Contains(option))return;
                    bool changed=part.Style!=n;
                    part.Style=n;button.Text=choices[n];
                    DismissStyles();
                    if(changed)Preview();
                };
                items.Add(option);
                if(option.Selected)focus=option;
            }
            Highlight(null);button.Invalidate();Invalidate(Rectangle.Inflate(pickBounds,D(5),D(6)));
            AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
        }
        void DismissStyles()
        {
            if(picker==null)return;
            var button=picker;picker=null;
            items.RemoveRange(pickStart,items.Count-pickStart);
            pressed=null;focus=button;Highlight(null);
            Invalidate(Rectangle.Inflate(pickBounds,D(5),D(6)));button.Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
        }
        protected override void OnDeactivate(EventArgs e)
        {
            DismissStyles();
            base.OnDeactivate(e);
        }
        bool StyleKey(Keys key)
        {
            if(key==Keys.Escape||key==Keys.F4||key==(Keys.Alt|Keys.Up)){
                DismissStyles();return true;
            }
            if(key==Keys.Space||key==Keys.Enter){
                if(focus!=null&&focus.MenuIndex>=0)focus.Click();
                return true;
            }
            int n=focus==null?0:Math.Max(0,focus.MenuIndex);
            int count=items.Count-pickStart;
            if(key==Keys.Down)n=(n+1)%count;
            else if(key==Keys.Up)n=(n+count-1)%count;
            else if(key==Keys.Home)n=0;
            else if(key==Keys.End)n=count-1;
            else return false;
            keyboard=true;focus=items[pickStart+n];Highlight(null);
            Invalidate(pickBounds);AccessibilityNotifyClients(AccessibleEvents.Focus,pickStart+n+1);
            return true;
        }
        void DrawStyleButton(Graphics g,EmberButton button)
        {
            var b=button.Bounds;
            bool opened=picker==button,hot=opened||button==hover||keyboard&&focus==button;
            using(var shape=Rim(b.X+1,b.Y+1,b.Width-2,b.Height-2,D(8)))
            using(var fill=new LinearGradientBrush(b,hot?Color.FromArgb(53,40,40):Color.FromArgb(43,40,41),
                    Color.FromArgb(30,28,30),90f))
            using(var edge=new Pen(hot?Color.FromArgb(147,76,67):Color.FromArgb(74,63,62),Math.Max(1,zoom))){
                g.FillPath(fill,shape);g.DrawPath(edge,shape);
            }
            LabelStyle(g,button.Text,b,ForeColor);
            float mid=b.Top+b.Height*.5f,x=b.Right-D(16),s=D(3.6f),d=opened?-s:s;
            using(var pen=new Pen(hot?Color.FromArgb(243,162,140):muted,Math.Max(1,1.35f*zoom))){
                pen.StartCap=pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                g.DrawLines(pen,new[]{new PointF(x-s,mid-d*.45f),new PointF(x,mid+d*.48f),new PointF(x+s,mid-d*.45f)});
            }
        }
        void LabelStyle(Graphics g,string text,Rectangle b,Color color)
        {
            var bounds=new Rectangle(b.Left+D(12),b.Top,b.Width-D(39),b.Height);
            TextRenderer.DrawText(g,text,Font,bounds,color,TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|
                TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter);
        }
        void DrawStylePopup(Graphics g)
        {
            var b=pickBounds;
            using(var shadow=Rim(b.Left-D(2),b.Top,b.Width+D(4),b.Height+D(4),D(12)))
            using(var tint=new SolidBrush(Color.FromArgb(83,0,0,0)))g.FillPath(tint,shadow);
            using(var path=Rim(b.Left,b.Top,b.Width-1,b.Height-1,D(10)))
            using(var fill=new LinearGradientBrush(b,Color.FromArgb(38,33,34),Color.FromArgb(25,23,24),90f))
            using(var border=new Pen(Color.FromArgb(98,66,61),Math.Max(1,zoom))){
                g.FillPath(fill,path);g.DrawPath(border,path);
            }
            for(int i=pickStart;i<items.Count;i++){
                var item=items[i];var r=item.Bounds;
                bool hot=keyboard?item==focus:item==hover;
                if(item.Selected||hot){
                    var baseColor=item.Selected?Color.FromArgb(77,34,36):Color.FromArgb(53,44,44);
                    using(var shape=Rim(r.X,r.Y+1,r.Width,r.Height-2,D(7)))
                    using(var fill=new LinearGradientBrush(r,hot?ControlPaint.Light(baseColor,.11f):baseColor,
                            item.Selected?Color.FromArgb(51,30,31):Color.FromArgb(45,39,40),0f))
                        g.FillPath(fill,shape);
                }
                LabelStyle(g,item.Text,r,item.Selected?Color.FromArgb(255,216,203):hot?ForeColor:Color.FromArgb(214,205,202));
                if(!item.Selected)continue;
                float x=r.Right-D(14),y=r.Top+r.Height*.5f;
                using(var pen=new Pen(Color.FromArgb(243,145,124),Math.Max(1.3f,1.7f*zoom))){
                    pen.LineJoin=LineJoin.Round;pen.StartCap=pen.EndCap=LineCap.Round;
                    g.DrawLines(pen,new[]{new PointF(x-D(4.5f),y),new PointF(x-D(1.3f),y+D(3)),
                        new PointF(x+D(4.7f),y-D(3.4f))});
                }
            }
        }
    }
}
