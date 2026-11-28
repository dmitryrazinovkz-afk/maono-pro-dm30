using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace ZzzverDM30
{
    // A small, keyboard-accessible help target; the explanation stays out of layout.
    internal sealed class InfoTip : Control
    {
        readonly ToolTip bubble;
        readonly Font bubbleFont=Theme.Font(9);
        string explanation="";
        bool hot;

        public InfoTip():this(""){}
        public InfoTip(string helpText)
        {
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.SupportsTransparentBackColor|ControlStyles.Selectable,true);
            Size=new Size(18,18);Margin=Padding.Empty;TabStop=true;Cursor=Cursors.Help;
            BackColor=Color.Transparent;ForeColor=Theme.Muted;Font=Theme.Font(8,FontStyle.Bold);
            AccessibleRole=AccessibleRole.PushButton;AccessibleName="Подсказка";
            AccessibleDefaultActionDescription="Показать подсказку";
            bubble=new ToolTip{OwnerDraw=true,ShowAlways=true,AutoPopDelay=20000,InitialDelay=300,ReshowDelay=100,BackColor=Theme.Input,ForeColor=Theme.Text};
            bubble.Popup+=delegate(object sender,PopupEventArgs e)
            {
                Size text=TextRenderer.MeasureText(explanation,bubbleFont,new Size(390,int.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.NoPadding);
                e.ToolTipSize=new Size(Math.Max(70,Math.Min(414,text.Width+24)),Math.Max(38,text.Height+22));
                ThinScrollPanel.RefreshFor(this);
            };
            bubble.Draw+=delegate(object sender,DrawToolTipEventArgs e)
            {
                using(var fill=new SolidBrush(Theme.Input))e.Graphics.FillRectangle(fill,e.Bounds);
                using(var border=new Pen(Theme.Line))e.Graphics.DrawRectangle(border,0,0,e.Bounds.Width-1,e.Bounds.Height-1);
                var text=new Rectangle(12,10,Math.Max(1,e.Bounds.Width-24),Math.Max(1,e.Bounds.Height-20));
                TextRenderer.DrawText(e.Graphics,explanation,bubbleFont,text,Theme.Text,TextFormatFlags.WordBreak|TextFormatFlags.NoPadding);
                ThinScrollPanel.RefreshFor(this);
            };
            HelpText=helpText;
        }

        public string HelpText
        {
            get{return explanation;}
            set{explanation=value??"";AccessibleDescription=explanation;bubble.SetToolTip(this,explanation);}
        }

        public static void Style(ToolTip toolTip)
        {
            if(toolTip==null)throw new ArgumentNullException("toolTip");
            var font=Theme.Font(9);toolTip.OwnerDraw=true;toolTip.BackColor=Theme.Input;toolTip.ForeColor=Theme.Text;
            toolTip.Popup+=delegate(object sender,PopupEventArgs e)
            {
                string value=e.AssociatedControl==null?"":toolTip.GetToolTip(e.AssociatedControl);
                Size text=TextRenderer.MeasureText(value,font,new Size(390,int.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.NoPadding);
                e.ToolTipSize=new Size(Math.Max(70,Math.Min(414,text.Width+24)),Math.Max(38,text.Height+22));
                ThinScrollPanel.RefreshFor(e.AssociatedControl);
            };
            toolTip.Draw+=delegate(object sender,DrawToolTipEventArgs e)
            {
                using(var fill=new SolidBrush(Theme.Input))e.Graphics.FillRectangle(fill,e.Bounds);
                using(var border=new Pen(Theme.Line))e.Graphics.DrawRectangle(border,0,0,e.Bounds.Width-1,e.Bounds.Height-1);
                TextRenderer.DrawText(e.Graphics,e.ToolTipText,font,new Rectangle(12,10,Math.Max(1,e.Bounds.Width-24),Math.Max(1,e.Bounds.Height-20)),Theme.Text,TextFormatFlags.WordBreak|TextFormatFlags.NoPadding);
                ThinScrollPanel.RefreshFor(e.AssociatedControl);
            };
            toolTip.Disposed+=delegate{font.Dispose();};
        }

        public static InfoTip Attach(Label title,string helpText)
        {
            var icon=new InfoTip(helpText);icon.AccessibleName="Подсказка: "+title.Text;
            title.Controls.Add(icon);
            Action position=delegate
            {
                int reserved=title.Controls.Cast<Control>().Where(c=>c!=icon&&c.Dock==DockStyle.Right).Sum(c=>c.Width);
                int text=TextRenderer.MeasureText(title.Text,title.Font,Size.Empty,TextFormatFlags.NoPadding|TextFormatFlags.SingleLine).Width;
                icon.Location=new Point(Math.Max(0,Math.Min(text+7,title.ClientSize.Width-reserved-icon.Width-3)),Math.Max(0,(title.ClientSize.Height-icon.Height)/2));
                icon.AccessibleName="Подсказка: "+title.Text;icon.BringToFront();
            };
            title.Resize+=delegate{position();};title.FontChanged+=delegate{position();};title.TextChanged+=delegate{position();};
            title.ControlAdded+=delegate{position();};title.ControlRemoved+=delegate{position();};position();
            return icon;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            Color color=hot||Focused?Theme.Pink:Theme.Muted;
            using(var pen=new Pen(color,1))e.Graphics.DrawEllipse(pen,2,2,Math.Max(1,Width-5),Math.Max(1,Height-5));
            TextRenderer.DrawText(e.Graphics,"i",Font,new Rectangle(1,0,Width-1,Height),color,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
        }
        void ShowHelp(){if(!string.IsNullOrEmpty(explanation))bubble.Show(explanation,this,0,Height+7,20000);}
        protected override void OnMouseEnter(EventArgs e){hot=true;Invalidate();base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hot=false;Invalidate();base.OnMouseLeave(e);}
        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();ShowHelp();}
        protected override void OnLostFocus(EventArgs e){bubble.Hide(this);Invalidate();base.OnLostFocus(e);}
        protected override void OnClick(EventArgs e){base.OnClick(e);Focus();ShowHelp();}
        protected override bool IsInputKey(Keys keyData){return keyData==Keys.Space||keyData==Keys.Enter||keyData==Keys.Escape||base.IsInputKey(keyData);}
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if(e.KeyCode==Keys.Space||e.KeyCode==Keys.Enter){ShowHelp();e.Handled=true;e.SuppressKeyPress=true;}
            else if(e.KeyCode==Keys.Escape){bubble.Hide(this);e.Handled=true;e.SuppressKeyPress=true;}
            base.OnKeyDown(e);
        }
        protected override void Dispose(bool disposing){if(disposing){bubble.Dispose();bubbleFont.Dispose();}base.Dispose(disposing);}
    }
}
