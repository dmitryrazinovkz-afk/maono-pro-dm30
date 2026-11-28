using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ZzzverDM30
{
    // Changes only the non-client colours of this application's own windows.
    // The OS continues to own the caption, system menu, sizing and caption buttons.
    internal static class WindowChrome
    {
        const int UseImmersiveDarkMode=20, LegacyImmersiveDarkMode=19;
        const int BorderColor=34, CaptionColor=35, TextColor=36;
        static readonly ConditionalWeakTable<Form,ChromeHook> Hooks=new ConditionalWeakTable<Form,ChromeHook>();

        [DllImport("dwmapi.dll",PreserveSig=true)]
        static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int valueSize);

        internal sealed class Result
        {
            public bool HandleAvailable,NativeApiAvailable,HighContrast;
            public bool DarkModeApplied,CaptionColorApplied,TextColorApplied,BorderColorApplied;
            public readonly Dictionary<string,int> HResults=new Dictionary<string,int>();
            public string Error;
        }

        public static void Install(Form form)
        {
            if(form==null)throw new ArgumentNullException("form");
            if(form.IsDisposed)return;
            // The weak association avoids duplicate event handlers without retaining a closed form.
            Hooks.GetValue(form,delegate(Form value){return new ChromeHook(value);});
        }

        public static Result Apply(Form form)
        {
            if(form==null)throw new ArgumentNullException("form");
            var result=new Result{HandleAvailable=form.IsHandleCreated&&!form.IsDisposed,HighContrast=SystemInformation.HighContrast};
            if(!result.HandleAvailable||result.HighContrast)return result;
            if(form.InvokeRequired)throw new InvalidOperationException("Window colours must be applied on their UI thread.");
            try
            {
                int dark=1;
                int status=DwmSetWindowAttribute(form.Handle,UseImmersiveDarkMode,ref dark,sizeof(int));
                result.NativeApiAvailable=true;result.HResults["dark_mode"]=status;result.DarkModeApplied=status>=0;
                if(status<0)
                {
                    status=DwmSetWindowAttribute(form.Handle,LegacyImmersiveDarkMode,ref dark,sizeof(int));
                    result.HResults["legacy_dark_mode"]=status;result.DarkModeApplied=status>=0;
                }
                // Newer Windows builds expose explicit caption/text/border colours.
                // Unsupported attributes simply return an HRESULT; the native frame remains intact.
                result.CaptionColorApplied=SetColour(form.Handle,CaptionColor,Color.FromArgb(17,17,17),"caption_colour",result);
                result.TextColorApplied=SetColour(form.Handle,TextColor,Color.FromArgb(245,242,234),"text_colour",result);
                result.BorderColorApplied=SetColour(form.Handle,BorderColor,Color.FromArgb(51,53,46),"border_colour",result);
            }
            catch(DllNotFoundException ex){result.Error=ex.GetType().Name;}
            catch(EntryPointNotFoundException ex){result.Error=ex.GetType().Name;}
            catch(BadImageFormatException ex){result.Error=ex.GetType().Name;}
            return result;
        }

        static bool SetColour(IntPtr handle,int attribute,Color colour,string name,Result result)
        {
            int nativeColour=colour.R|(colour.G<<8)|(colour.B<<16);
            int status=DwmSetWindowAttribute(handle,attribute,ref nativeColour,sizeof(int));
            result.HResults[name]=status;return status>=0;
        }

        sealed class ChromeHook
        {
            readonly Form form;
            bool applying;
            public ChromeHook(Form value)
            {
                form=value;
                form.HandleCreated+=Reapply;
                form.Shown+=Reapply;
                form.Activated+=Reapply;
                form.SystemColorsChanged+=Reapply;
                form.Disposed+=OnDisposed;
                if(form.IsHandleCreated)Reapply(form,EventArgs.Empty);
            }
            void Reapply(object sender,EventArgs e)
            {
                if(applying||form.IsDisposed||!form.IsHandleCreated)return;
                applying=true;try{Apply(form);}finally{applying=false;}
            }
            void OnDisposed(object sender,EventArgs e)
            {
                form.HandleCreated-=Reapply;form.Shown-=Reapply;form.Activated-=Reapply;
                form.SystemColorsChanged-=Reapply;form.Disposed-=OnDisposed;Hooks.Remove(form);
            }
        }
    }
}
