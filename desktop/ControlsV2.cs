using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace ZzzverDM30
{
    internal static class Theme
    {
        public static readonly Color Bg=Hex("#111111"), Card=Hex("#1F201D"), Input=Hex("#171815");
        public static readonly Color Text=Hex("#F5F2EA"), Muted=Hex("#A3A59E"), Line=Hex("#33352E");
        public static readonly Color Lime=Hex("#E5FF31"), Pink=Hex("#FF72C6"), Amber=Lime;
        public static Font Font(float size, FontStyle style=FontStyle.Regular){return new Font("Segoe UI",size,style);}
        public static Color Hex(string value){return ColorTranslator.FromHtml(value);}
        public static Label Label(string text,int height=28){return new Label{Text=text,ForeColor=Text,BackColor=Color.Transparent,AutoSize=false,Height=height,Dock=DockStyle.Top,TextAlign=ContentAlignment.MiddleLeft,Font=Font(10)};}
        public static FlatButton Button(string text){return new FlatButton{Text=text,Height=42,Width=150,Margin=new Padding(0,0,10,0)};}
        public static GraphicsPath Round(RectangleF rect,float radius)
        {
            var path=new GraphicsPath();float diameter=Math.Max(0,Math.Min(radius*2,Math.Min(rect.Width,rect.Height)));
            if(diameter<1){path.AddRectangle(rect);return path;}
            path.AddArc(rect.X,rect.Y,diameter,diameter,180,90);path.AddArc(rect.Right-diameter,rect.Y,diameter,diameter,270,90);
            path.AddArc(rect.Right-diameter,rect.Bottom-diameter,diameter,diameter,0,90);path.AddArc(rect.X,rect.Bottom-diameter,diameter,diameter,90,90);path.CloseFigure();return path;
        }
    }

    internal class RoundedPanel : Panel
    {
        public int Radius=22;
        public int CornerRadius{get{return Radius;}set{Radius=value;Invalidate();}}
        public Color? BorderColor;
        public RoundedPanel(){BackColor=Theme.Card;SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);}
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(Parent==null?Theme.Bg:Parent.BackColor);
            using(var path=Theme.Round(new RectangleF(0,0,Math.Max(1,Width-1),Math.Max(1,Height-1)),Radius))
            {using(var brush=new SolidBrush(BackColor))e.Graphics.FillPath(brush,path);if(BorderColor.HasValue)using(var pen=new Pen(BorderColor.Value))e.Graphics.DrawPath(pen,path);}
        }
    }

    internal sealed class FlatButton : Button
    {
        public bool Accent,Selected,Navigation,LeftAligned;
        public Color? Swatch;
        public int CornerRadius=12;
        bool hover;
        public FlatButton()
        {
            FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;Font=Theme.Font(9);ForeColor=Theme.Text;BackColor=Theme.Input;Cursor=Cursors.Hand;
            SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);
        }
        protected override void OnMouseEnter(EventArgs e){hover=true;Invalidate(true);base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hover=false;Invalidate(true);base.OnMouseLeave(e);}
        protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);Invalidate(true);}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(Parent==null?Theme.Bg:Parent.BackColor);
            bool bright=Enabled&&(Accent||Selected);Color fill=Swatch.HasValue?Swatch.Value:bright?Theme.Lime:Navigation&&!hover?Theme.Bg:hover&&Enabled?Color.FromArgb(42,44,37):BackColor;
            using(var path=Theme.Round(new RectangleF(0,0,Math.Max(1,Width-1),Math.Max(1,Height-1)),CornerRadius))
            {using(var brush=new SolidBrush(fill))e.Graphics.FillPath(brush,path);if(!Navigation&&!bright&&!Swatch.HasValue)using(var pen=new Pen(Theme.Line))e.Graphics.DrawPath(pen,path);}
            var textRect=new Rectangle(LeftAligned||Navigation?16:8,0,Math.Max(1,Width-(LeftAligned||Navigation?24:16)),Height);
            TextFormatFlags flags=TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|(LeftAligned||Navigation?TextFormatFlags.Left:TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(e.Graphics,Text,Font,textRect,Enabled?(bright?Theme.Bg:ForeColor):Theme.Muted,flags);
            if(Focused&&ShowFocusCues)using(var path=Theme.Round(new RectangleF(3,3,Math.Max(1,Width-7),Math.Max(1,Height-7)),Math.Max(3,CornerRadius-3)))using(var pen=new Pen(bright?Theme.Bg:Theme.Pink))e.Graphics.DrawPath(pen,path);
        }
    }

    internal sealed class ReadableCheckBox : CheckBox
    {
        public ReadableCheckBox(){SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);Cursor=Cursors.Hand;}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(BackColor);
            var rect=new RectangleF(1,(Height-17)/2f,17,17);
            using(var path=Theme.Round(rect,4)){using(var brush=new SolidBrush(Checked&&Enabled?Theme.Lime:Theme.Input))e.Graphics.FillPath(brush,path);using(var pen=new Pen(Enabled?Checked?Theme.Lime:Theme.Muted:Theme.Line))e.Graphics.DrawPath(pen,path);}
            if(Checked)using(var pen=new Pen(Enabled?Theme.Bg:Theme.Muted,1.8f)){float y=Height/2f;e.Graphics.DrawLines(pen,new[]{new PointF(5,y),new PointF(8,y+3),new PointF(14,y-4)});}
            TextRenderer.DrawText(e.Graphics,Text,Font,new Rectangle(28,0,Math.Max(0,Width-30),Height),Enabled?ForeColor:Theme.Muted,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
            if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(25,3,Math.Max(0,Width-29),Math.Max(1,Height-6)),Theme.Muted,BackColor);
        }
        protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);Invalidate();}
    }

    internal sealed class ColorButton : Button
    {
        public Color ColorValue;public bool Rainbow,Custom,Selected;
        public ColorButton(){Size=new Size(38,38);Margin=new Padding(0,0,5,0);FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;Cursor=Cursors.Hand;BackColor=Theme.Card;SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(Parent==null?BackColor:Parent.BackColor);var r=new Rectangle(6,6,Math.Max(1,Width-12),Math.Max(1,Height-12));
            if(Rainbow){Color[] colors={Color.Red,Color.Orange,Color.Yellow,Color.Lime,Color.Cyan,Color.Blue,Color.Magenta};for(int i=0;i<colors.Length;i++)using(var b=new SolidBrush(colors[i]))e.Graphics.FillPie(b,r,i*360f/colors.Length,360f/colors.Length+1);}
            else using(var b=new SolidBrush(Custom?Theme.Pink:ColorValue))e.Graphics.FillEllipse(b,r);
            if(Custom)using(var p=new Pen(Theme.Bg,1.8f)){e.Graphics.DrawLine(p,Width/2,11,Width/2,Height-11);e.Graphics.DrawLine(p,11,Height/2,Width-11,Height/2);}
            if(Selected||Focused)using(var p=new Pen(Selected?Theme.Text:Theme.Muted,1.5f))e.Graphics.DrawEllipse(p,2,2,Width-5,Height-5);
        }
    }

    internal sealed class ValueSlider : Control
    {
        int currentValue;Color accentColor=Theme.Lime;
        public int Minimum,Maximum=100,Step=1;public event EventHandler ValueChanged;
        public Color AccentColor{get{return accentColor;}set{accentColor=value;Invalidate();}}
        public ValueSlider(){Height=32;Dock=DockStyle.Top;Cursor=Cursors.Hand;TabStop=true;SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.Selectable|ControlStyles.ResizeRedraw,true);}
        public int Value{get{return currentValue;}set{int n=Math.Max(Minimum,Math.Min(Maximum,value));if(n==currentValue)return;currentValue=n;Invalidate();if(ValueChanged!=null)ValueChanged(this,EventArgs.Empty);}}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;int y=Height/2;float ratio=Maximum>Minimum?(currentValue-Minimum)/(float)(Maximum-Minimum):0;float x=9+Math.Max(0,Width-18)*ratio;
            using(var pen=new Pen(Theme.Line,5)){pen.StartCap=pen.EndCap=LineCap.Round;e.Graphics.DrawLine(pen,9,y,Math.Max(9,Width-9),y);}
            if(ratio>0)using(var pen=new Pen(Enabled?AccentColor:Theme.Muted,5)){pen.StartCap=pen.EndCap=LineCap.Round;e.Graphics.DrawLine(pen,9,y,x,y);}
            using(var brush=new SolidBrush(Enabled?AccentColor:Theme.Muted))e.Graphics.FillEllipse(brush,x-6.5f,y-6.5f,13,13);
            if(Focused&&ShowFocusCues)using(var pen=new Pen(Theme.Text))e.Graphics.DrawEllipse(pen,x-9,y-9,18,18);
        }
        void SetX(int x){double v=Minimum+(Maximum-Minimum)*Math.Max(0,Math.Min(1,(x-9)/(double)Math.Max(1,Width-18)));Value=Minimum+(int)Math.Round((v-Minimum)/Math.Max(1,Step))*Math.Max(1,Step);}
        protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(Enabled&&e.Button==MouseButtons.Left){Focus();Capture=true;SetX(e.X);}}
        protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);if(Enabled&&Capture)SetX(e.X);}
        protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);Capture=false;}
        protected override bool IsInputKey(Keys k){return k==Keys.Left||k==Keys.Right||k==Keys.Home||k==Keys.End||base.IsInputKey(k);}
        protected override void OnKeyDown(KeyEventArgs e){if(Enabled){if(e.KeyCode==Keys.Left)Value-=Step;if(e.KeyCode==Keys.Right)Value+=Step;if(e.KeyCode==Keys.Home)Value=Minimum;if(e.KeyCode==Keys.End)Value=Maximum;}base.OnKeyDown(e);}
        protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);Invalidate();}
    }

    internal sealed class RingPreview : Control
    {
        public Dictionary<string,object> Profile;public bool ShowCaption=true,UseCardBackground;
        readonly Stopwatch clock=Stopwatch.StartNew();
        public RingPreview(){Dock=DockStyle.Fill;MinimumSize=new Size(100,130);SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);}
        static double Fract(double value){return value-Math.Floor(value);}
        static int Channel(double value){return Math.Max(0,Math.Min(255,(int)Math.Round(value)));}
        static Color Mix(Color a,Color b,double weight){return Color.FromArgb(Channel(a.R+(b.R-a.R)*weight),Channel(a.G+(b.G-a.G)*weight),Channel(a.B+(b.B-a.B)*weight));}
        static Color Scale(Color color,double level){return Color.FromArgb(Channel(color.R*level),Channel(color.G*level),Channel(color.B*level));}
        static Color Hue(double hue)
        {
            // Preserve colorsys.hsv_to_rgb's operation order, including its
            // final truncation, so stock rainbow preview agrees byte for byte.
            double h=((hue%360)+360)%360/360;int sector=(int)(h*6);double f=h*6-sector,p=0,q=1-f,t=1-(1-f),r,g,b;
            switch(sector%6){case 0:r=1;g=t;b=p;break;case 1:r=q;g=1;b=p;break;case 2:r=p;g=1;b=t;break;case 3:r=p;g=q;b=1;break;case 4:r=t;g=p;b=1;break;default:r=1;g=p;b=q;break;}
            return Color.FromArgb((int)(r*255),(int)(g*255),(int)(b*255));
        }
        static double Number(Dictionary<string,object> p,string key,double fallback){try{return p.ContainsKey(key)?Convert.ToDouble(p[key]):fallback;}catch{return fallback;}}
        static Color ReadColor(object value,Color fallback){try{return Theme.Hex(Convert.ToString(value));}catch{return fallback;}}
        static double Phase(double seconds,double speed,double period){double duration=period/speed;return (seconds%duration)/duration;}
        static Color Sample(Color[] colors,double pos){int left=(int)Math.Floor(pos);return Mix(colors[(left%6+6)%6],colors[((left+1)%6+6)%6],pos-Math.Floor(pos));}
        static double Bell(double phase,double center,double radius){double d=Math.Abs(phase-center)/radius;return d<1?(1+Math.Cos(Math.PI*d))/2:0;}
        // Pure deterministic preview: mirrors host/effects.py and scales brightness once.
        internal static Color[] RenderColors(Dictionary<string,object> p,double seconds)
        {
            if(p==null)return Enumerable.Repeat(Theme.Line,6).ToArray();
            int mode=(int)Number(p,"mode",8);double speed=Math.Max(.25,Math.Min(3,Number(p,"speed",1.65))),brightness=Math.Max(0,Math.Min(100,Number(p,"brightness",100)));
            string effect=p.ContainsKey("effect")?Convert.ToString(p["effect"]):"wave";Color a=p.ContainsKey("color_a")?ReadColor(p["color_a"],Theme.Hex("#0088FF")):Theme.Hex("#0088FF"),b=p.ContainsKey("color_b")?ReadColor(p["color_b"],Theme.Hex("#7B2CFF")):Theme.Hex("#7B2CFF");
            Color[] palette={a,a,a,b,b,b};object raw;var values=new List<Color>();
            if(p.TryGetValue("led_colors",out raw)&&raw is IEnumerable&&!(raw is string)){foreach(object value in (IEnumerable)raw)values.Add(ReadColor(value,Theme.Line));if(values.Count==6)palette=values.ToArray();}
            Color[] result=new Color[6];double phase=Phase(Math.Max(0,seconds),speed,2.4);
            if(mode<7){int[] hues={0,18,45,120,180,240,300};result=Enumerable.Repeat(Hue(hues[Math.Max(0,mode)]),6).ToArray();}
            else if(mode==7){double period=1.2/speed;int step=Math.Min(59,(int)(((Math.Max(0,seconds)%period)/period)*60));for(int i=0;i<6;i++)result[i]=Hue(step*6+i*60);}
            else for(int i=0;i<6;i++)
            {
                double level=1;
                if(effect=="split"){result[i]=palette[i];continue;}
                if(effect=="gradient"){result[i]=Sample(palette,i+.5);continue;}
                if(effect=="wave"){result[i]=Sample(palette,i-phase*6);continue;}
                if(effect=="cycle"){result[i]=Sample(palette,Phase(Math.Max(0,seconds),speed,9)*6);continue;}
                if(effect=="pulse")level=.08+.92*(1+Math.Cos(Math.PI*2*phase))/2;
                else if(effect=="chase"){level=Math.Min(1,Math.Max(0,phase*7-i));level=level*level*(3-2*level);}
                else if(effect=="comet")level=Math.Pow(Math.Max(0,1-Fract((phase*6-i)/6)*6/4),2);
                else if(effect=="twinkle"){int[] frequency={5,7,4,6,8,9};double slow=Phase(Math.Max(0,seconds),speed,12);level=.05+.95*Math.Pow((1+Math.Cos(Math.PI*2*(slow*frequency[i]+i*.61803398875)))/2,2);}
                else level=.03+.97*Math.Max(Bell(phase,.12,.11),.75*Bell(phase,.32,.11));
                result[i]=Scale(palette[i],level);
            }
            // The firmware applies the global brightness register after the RGB frame.
            return result.Select(c=>Color.FromArgb((int)(c.R*brightness/100),(int)(c.G*brightness/100),(int)(c.B*brightness/100))).ToArray();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(UseCardBackground?Theme.Card:Parent==null?Theme.Bg:Parent.BackColor);
            float side=Math.Max(20,Math.Min(260,Math.Min(Width-34,Height-(ShowCaption?62:28)))),x=(Width-side)/2,y=(Height-side-(ShowCaption?26:0))/2;
            var rect=new RectangleF(x,y,side,side);Color[] colors=RenderColors(Profile,clock.Elapsed.TotalSeconds);float penWidth=Math.Max(6,side*.09f);
            for(int i=0;i<6;i++)using(var pen=new Pen(colors[i],penWidth)){pen.StartCap=pen.EndCap=LineCap.Round;e.Graphics.DrawArc(pen,rect,-106+i*60,43);}
            using(var font=Theme.Font(side<125?8:16,FontStyle.Bold))TextRenderer.DrawText(e.Graphics,"DM30",font,new Rectangle((int)x,(int)(y+side/2-18),(int)side,36),Theme.Text,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
            if(ShowCaption)using(var font=Theme.Font(8))TextRenderer.DrawText(e.Graphics,"Схема · 6 светодиодов",font,new Rectangle(0,(int)(y+side+18),Width,25),Theme.Muted,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
        }
    }

    internal sealed class MeterCaption : Label
    {
        string valueText="";
        public MeterCaption()
        {
            AutoSize=false;Height=26;Dock=DockStyle.Top;TextAlign=ContentAlignment.MiddleLeft;
            Font=Theme.Font(10);BackColor=Color.Transparent;ForeColor=Theme.Text;
            SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint,true);
        }
        public string ValueText
        {
            get{return valueText;}
            set{string next=value??"";if(next==valueText)return;valueText=next;Invalidate();}
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if(valueText.Length>0)TextRenderer.DrawText(e.Graphics,valueText,Font,ClientRectangle,Theme.Pink,
                TextFormatFlags.Right|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class LevelMeter : Control
    {
        public double Level;public bool HasValue;public int SegmentCount=24;
        public LevelMeter(){Height=25;Dock=DockStyle.Top;AccessibleName="Уровень микрофона";AccessibleRole=AccessibleRole.ProgressBar;SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);}
        internal int ActiveSegments{get{return !HasValue||double.IsNaN(Level)||double.IsInfinity(Level)?0:(int)Math.Ceiling(Math.Max(0,Math.Min(100,Level))*Math.Max(1,SegmentCount)/100);}}
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.Clear(Parent==null?Theme.Card:Parent.BackColor);
            int count=Math.Max(1,SegmentCount),active=ActiveSegments;float gap=3,width=Math.Max(1,(Width-gap*(count-1))/(float)count),height=Math.Min(12,Math.Max(4,Height-6)),y=(Height-height)/2;
            for(int i=0;i<count;i++)using(var path=Theme.Round(new RectangleF(i*(width+gap),y,width,height),2))using(var brush=new SolidBrush(i<active?Theme.Pink:Theme.Line))e.Graphics.FillPath(brush,path);
        }
    }
}
