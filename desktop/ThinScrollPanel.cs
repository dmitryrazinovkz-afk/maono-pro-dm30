using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ZzzverDM30
{
    // Keep WinForms' scroll range, wheel routing and scroll-to-control behavior.
    // Only the native gutter's presentation and pointer interaction are replaced.
    internal sealed class ThinScrollPanel : Panel
    {
        const int WM_NCPAINT=0x85, WM_NCMOUSEMOVE=0xA0, WM_NCMOUSELEAVE=0x2A2;
        const int WM_NCLBUTTONDOWN=0xA1, WM_NCLBUTTONDBLCLK=0xA3, WM_MOUSEMOVE=0x200;
        const int WM_LBUTTONUP=0x202, WM_PRINT=0x317, WM_PRINTCLIENT=0x318, WM_PAINT=0xF;
        const int WM_DPICHANGED_AFTERPARENT=0x2E3, PRF_NONCLIENT=2;
        const int HTVSCROLL=7;
        bool drawing, dragging, hovered, barPaintQueued;
        int dragOffset;
        float dpiScale=1;
        int completedDeferredPaints;
        readonly HashSet<Control> watchedChildren=new HashSet<Control>();
        Form watchedForm;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left,Top,Right,Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct TRACKMOUSEEVENT { public int Size,Flags; public IntPtr Window; public int HoverTime; }
        [DllImport("user32.dll")] static extern IntPtr GetWindowDC(IntPtr window);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window,IntPtr dc);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out RECT rect);
        [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tracking);

        public ThinScrollPanel()
        {
            BackColor=Theme.Bg; BorderStyle=BorderStyle.None;
            SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw|ControlStyles.Selectable,true);
            TabStop=false;
            AccessibleDescription="Прокручиваемая область. Колесо мыши или тонкий серый бегунок справа.";
        }

        int MaximumOffset { get { return Math.Max(0,VerticalScroll.Maximum-VerticalScroll.LargeChange+1); } }
        int Offset { get { return Math.Max(0,Math.Min(MaximumOffset,-AutoScrollPosition.Y)); } }

        Rectangle ScrollArea
        {
            get
            {
                if(!IsHandleCreated||!VerticalScroll.Visible)return Rectangle.Empty;
                RECT window;if(!GetWindowRect(Handle,out window))return Rectangle.Empty;
                int width=window.Right-window.Left, height=window.Bottom-window.Top;
                // All app viewports are borderless; retain native borders as fallback.
                if(BorderStyle!=BorderStyle.None)return Rectangle.Empty;
                int gutter=width-ClientSize.Width;
                if(gutter<=0)return Rectangle.Empty;
                return new Rectangle(ClientSize.Width,0,gutter,Math.Min(height,ClientSize.Height));
            }
        }

        Rectangle ThumbBounds
        {
            get
            {
                Rectangle area=ScrollArea;int maximum=MaximumOffset;
                if(area.IsEmpty||maximum==0)return Rectangle.Empty;
                int inset=Math.Max(3,(int)Math.Round(4*dpiScale));
                area.Inflate(0,-Math.Min(inset,Math.Max(0,area.Height/4)));
                int minimum=Math.Max(22,(int)Math.Round(26*dpiScale));
                int height=Math.Min(area.Height,Math.Max(minimum,(int)Math.Round(area.Height*VerticalScroll.LargeChange/(double)(maximum+VerticalScroll.LargeChange))));
                int top=area.Top+(int)Math.Round((area.Height-height)*Offset/(double)maximum);
                int thickness=Math.Max(3,(int)Math.Round(4*dpiScale));
                return new Rectangle(area.Left+(area.Width-thickness)/2,top,Math.Min(thickness,area.Width),height);
            }
        }

        void DrawBar(Graphics graphics)
        {
            Rectangle area=ScrollArea;if(area.IsEmpty)return;
            var saved=graphics.Save();
            try
            {
                graphics.SetClip(area);using(var background=new SolidBrush(BackColor))graphics.FillRectangle(background,area);
                Rectangle thumb=ThumbBounds;if(thumb.IsEmpty)return;
                graphics.SmoothingMode=SmoothingMode.AntiAlias;
                Color color=hovered||dragging?Color.FromArgb(153,155,150):Color.FromArgb(112,114,109);
                float x=thumb.Left+thumb.Width/2f;
                using(var pen=new Pen(color,thumb.Width))
                {
                    pen.StartCap=pen.EndCap=LineCap.Round;
                    float radius=thumb.Width/2f;
                    graphics.DrawLine(pen,x,thumb.Top+radius,x,thumb.Bottom-radius);
                }
            }
            finally{graphics.Restore(saved);}
        }

        void PaintBar()
        {
            if(drawing||!IsHandleCreated||IsDisposed)return;
            IntPtr dc=GetWindowDC(Handle);if(dc==IntPtr.Zero)return;drawing=true;
            try{using(var graphics=Graphics.FromHdc(dc))DrawBar(graphics);}
            finally{drawing=false;ReleaseDC(Handle,dc);}
        }

        // ScrollableControl can call SetScrollInfo after focus/tooltip handling has
        // returned from OnLayout. That native API redraws the standard gutter
        // directly, without a subsequent WM_NCPAINT. Paint once after the whole
        // current message chain, rather than fighting those nested native draws.
        void QueueBarPaint()
        {
            if(barPaintQueued||!IsHandleCreated||IsDisposed||Disposing||!Visible)return;
            barPaintQueued=true;
            try
            {
                BeginInvoke((Action)delegate
                {
                    barPaintQueued=false;
                    if(!IsDisposed&&!Disposing&&IsHandleCreated&&Visible){PaintBar();completedDeferredPaints++;}
                });
            }
            catch(InvalidOperationException){barPaintQueued=false;}
        }

        // Tooltip owners call this after their Popup/Draw callbacks, so the
        // final native tooltip/focus redraw cannot leave a standard white track.
        internal static void RefreshFor(Control source)
        {
            for(Control current=source;current!=null;current=current.Parent)
            {
                var panel=current as ThinScrollPanel;
                if(panel!=null){panel.QueueBarPaint();return;}
            }
        }

        internal void RefreshChrome(){QueueBarPaint();}
        void DescendantInteraction(object sender,EventArgs e){QueueBarPaint();}

        void Watch(Control control)
        {
            if(control==this||!watchedChildren.Add(control))return;
            control.ControlAdded+=DescendantAdded;control.ControlRemoved+=DescendantRemoved;
            control.GotFocus+=DescendantInteraction;control.LostFocus+=DescendantInteraction;
            control.Enter+=DescendantInteraction;control.Leave+=DescendantInteraction;control.Click+=DescendantInteraction;
            foreach(Control child in control.Controls)Watch(child);
        }

        void Unwatch(Control control)
        {
            foreach(Control child in control.Controls)Unwatch(child);
            if(!watchedChildren.Remove(control))return;
            control.ControlAdded-=DescendantAdded;control.ControlRemoved-=DescendantRemoved;
            control.GotFocus-=DescendantInteraction;control.LostFocus-=DescendantInteraction;
            control.Enter-=DescendantInteraction;control.Leave-=DescendantInteraction;control.Click-=DescendantInteraction;
        }

        void DescendantAdded(object sender,ControlEventArgs e){Watch(e.Control);QueueBarPaint();}
        void DescendantRemoved(object sender,ControlEventArgs e){Unwatch(e.Control);QueueBarPaint();}

        void WatchForm()
        {
            Form form=FindForm();if(watchedForm==form)return;
            if(watchedForm!=null)
            {
                watchedForm.Activated-=DescendantInteraction;watchedForm.Deactivate-=DescendantInteraction;
                watchedForm.Shown-=DescendantInteraction;watchedForm.Resize-=DescendantInteraction;
            }
            watchedForm=form;
            if(form!=null)
            {
                form.Activated+=DescendantInteraction;form.Deactivate+=DescendantInteraction;
                form.Shown+=DescendantInteraction;form.Resize+=DescendantInteraction;
            }
        }

        Point WindowPoint(IntPtr packedScreenPosition)
        {
            long value=packedScreenPosition.ToInt64();int x=(short)(value&0xFFFF),y=(short)((value>>16)&0xFFFF);
            RECT window;return GetWindowRect(Handle,out window)?new Point(x-window.Left,y-window.Top):Point.Empty;
        }

        void SetOffset(int value)
        {
            value=Math.Max(0,Math.Min(MaximumOffset,value));
            AutoScrollPosition=new Point(-AutoScrollPosition.X,value);PaintBar();
        }

        void DragTo(int pointerY)
        {
            Rectangle area=ScrollArea,thumb=ThumbBounds;if(area.IsEmpty||thumb.IsEmpty)return;
            int inset=Math.Max(3,(int)Math.Round(4*dpiScale));int top=area.Top+inset;
            int travel=Math.Max(0,area.Height-2*inset-thumb.Height);
            if(travel==0)return;
            SetOffset((int)Math.Round(Math.Max(0,Math.Min(travel,pointerY-dragOffset-top))*MaximumOffset/(double)travel));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);using(var graphics=CreateGraphics())dpiScale=Math.Max(1,graphics.DpiX/96f);WatchForm();PaintBar();QueueBarPaint();
        }
        protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);PaintBar();QueueBarPaint();}
        protected override void OnScroll(ScrollEventArgs e){base.OnScroll(e);PaintBar();QueueBarPaint();}
        protected override void OnVisibleChanged(EventArgs e){base.OnVisibleChanged(e);PaintBar();QueueBarPaint();}
        protected override void OnParentChanged(EventArgs e){base.OnParentChanged(e);WatchForm();QueueBarPaint();}
        protected override void OnControlAdded(ControlEventArgs e){base.OnControlAdded(e);Watch(e.Control);QueueBarPaint();}
        protected override void OnControlRemoved(ControlEventArgs e){base.OnControlRemoved(e);Unwatch(e.Control);QueueBarPaint();}
        protected override void OnMouseCaptureChanged(EventArgs e){base.OnMouseCaptureChanged(e);if(!Capture){dragging=false;PaintBar();}}

        protected override bool ProcessCmdKey(ref Message message,Keys keyData)
        {
            if(Focused&&MaximumOffset>0)
            {
                if(keyData==Keys.PageDown){SetOffset(Offset+ClientSize.Height);return true;}
                if(keyData==Keys.PageUp){SetOffset(Offset-ClientSize.Height);return true;}
                if(keyData==Keys.Home){SetOffset(0);return true;}
                if(keyData==Keys.End){SetOffset(MaximumOffset);return true;}
                if(keyData==Keys.Down){SetOffset(Offset+Math.Max(VerticalScroll.SmallChange,(int)Math.Round(16*dpiScale)));return true;}
                if(keyData==Keys.Up){SetOffset(Offset-Math.Max(VerticalScroll.SmallChange,(int)Math.Round(16*dpiScale)));return true;}
            }
            return base.ProcessCmdKey(ref message,keyData);
        }

        protected override void WndProc(ref Message message)
        {
            if(message.Msg==WM_NCPAINT&&BorderStyle==BorderStyle.None&&VerticalScroll.Visible&&!HorizontalScroll.Visible)
            {
                PaintBar();message.Result=IntPtr.Zero;return;
            }
            if((message.Msg==WM_NCLBUTTONDOWN||message.Msg==WM_NCLBUTTONDBLCLK)&&message.WParam.ToInt32()==HTVSCROLL)
            {
                Rectangle thumb=ThumbBounds;Point pointer=WindowPoint(message.LParam);
                if(!thumb.IsEmpty)
                {
                    Focus();dragOffset=thumb.Contains(new Point(thumb.Left,pointer.Y))?pointer.Y-thumb.Top:thumb.Height/2;
                    dragging=true;Capture=true;DragTo(pointer.Y);message.Result=IntPtr.Zero;return;
                }
            }
            if(message.Msg==WM_MOUSEMOVE&&dragging)
            {
                int y=(short)((message.LParam.ToInt64()>>16)&0xFFFF);DragTo(y);message.Result=IntPtr.Zero;return;
            }
            if(message.Msg==WM_LBUTTONUP&&dragging)
            {
                dragging=false;Capture=false;PaintBar();message.Result=IntPtr.Zero;return;
            }
            if(message.Msg==WM_NCMOUSEMOVE&&message.WParam.ToInt32()==HTVSCROLL)
            {
                if(!hovered)
                {
                    var tracking=new TRACKMOUSEEVENT{Size=Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),Flags=0x12,Window=Handle,HoverTime=0};
                    TrackMouseEvent(ref tracking);
                }
                hovered=true;PaintBar();message.Result=IntPtr.Zero;return;
            }
            if(message.Msg==WM_NCMOUSELEAVE){hovered=false;PaintBar();message.Result=IntPtr.Zero;return;}
            if(message.Msg==WM_PRINT)
            {
                IntPtr flags=message.LParam;message.LParam=new IntPtr(flags.ToInt64()&~PRF_NONCLIENT);base.WndProc(ref message);message.LParam=flags;
                if(message.WParam!=IntPtr.Zero)using(var graphics=Graphics.FromHdc(message.WParam))DrawBar(graphics);
                return;
            }
            base.WndProc(ref message);
            if(message.Msg==WM_DPICHANGED_AFTERPARENT)using(var graphics=CreateGraphics())dpiScale=Math.Max(1,graphics.DpiX/96f);
            if(message.Msg==WM_PAINT||message.Msg==WM_PRINTCLIENT||message.Msg==WM_NCMOUSEMOVE||message.Msg==WM_NCMOUSELEAVE||message.Msg==0x115||message.Msg==0x20A||message.Msg==WM_DPICHANGED_AFTERPARENT)PaintBar();
            if(message.Msg==0x5||message.Msg==0x47||message.Msg==0x7D||message.Msg==0x4E||message.Msg==0x7||message.Msg==0x8||message.Msg==0x210||message.Msg==0x128||message.Msg==0x31A||message.Msg==0x115||message.Msg==0x20A)QueueBarPaint();
        }

        protected override void Dispose(bool disposing)
        {
            if(disposing)
            {
                if(watchedForm!=null)
                {
                    watchedForm.Activated-=DescendantInteraction;watchedForm.Deactivate-=DescendantInteraction;
                    watchedForm.Shown-=DescendantInteraction;watchedForm.Resize-=DescendantInteraction;watchedForm=null;
                }
                var controls=new Control[watchedChildren.Count];watchedChildren.CopyTo(controls);
                foreach(var control in controls)Unwatch(control);

            }
            base.Dispose(disposing);
        }

        // App-owned offline checks inspect the same range and geometry as drawing/dragging.
        internal Rectangle TestThumbBounds { get{return ThumbBounds;} }
        internal Rectangle TestScrollArea { get{return ScrollArea;} }
        internal int TestMaximumOffset { get{return MaximumOffset;} }
        internal int TestOffset { get{return Offset;} }
        internal int TestDeferredPaints { get{return completedDeferredPaints;} }
        internal void TestSetOffset(int offset){SetOffset(offset);}
        internal void TestDragTo(int pointerY,int thumbOffset){dragOffset=thumbOffset;DragTo(pointerY);}
    }
}
