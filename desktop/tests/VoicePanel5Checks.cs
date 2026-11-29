using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ZzzverDM30;

internal static class V5PanelChecks
{
    static int checks;
    static readonly VoicePreset[] choices={VoicePreset.Normal,VoicePreset.Robot,VoicePreset.Vader,VoicePreset.Telephone,VoicePreset.Ghost,VoicePreset.Anime,VoicePreset.Tokina,VoicePreset.Sensei,VoicePreset.Female};
    sealed class PreviewForm:Form
    {
        protected override bool ShowWithoutActivation {get{return true;}}
        protected override CreateParams CreateParams {get{var p=base.CreateParams;p.ExStyle|=0x08000000;return p;}}
    }
    static void Check(bool condition,string why){checks++;if(!condition)throw new InvalidOperationException(why);}
    static IEnumerable<Control> Descendants(Control c){foreach(Control child in c.Controls){yield return child;foreach(Control d in Descendants(child))yield return d;}}
    static object Field(object target,string name){return target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic).GetValue(target);}
    static void Poll(VoicePanel panel){typeof(VoicePanel).GetMethod("PollAudio",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(panel,null);}
    static Dictionary<string,object> Preferences(VoicePreset preset,int schema)
    {
        var p=new Dictionary<string,object>{{"schema_version",schema},{"preset",preset.ToString()},{"strength",70},{"volume",400},{"input_name","DM30 test"},{"output_name","CABLE test"},{"audition_name","Realtek test"}};
        if(schema==2)p.Add("system_microphone",true);return p;
    }
    static int MainBody(string output)
    {
        Directory.CreateDirectory(output);
        var serializer=new JavaScriptSerializer();var layouts=new List<object>();
        Check((int)VoicePreset.Female==9,"Female appended without changing legacy IDs");
        Check((int)VoicePreset.Normal==0&&(int)VoicePreset.Robot==1&&(int)VoicePreset.Vader==2&&(int)VoicePreset.Radio==3&&(int)VoicePreset.Anime==4,"Existing enum IDs must remain unchanged");
        Check(choices.Count(VoicePanel.UsesWorker)==6,"Six worker presets");
        Check(choices.Count(VoicePanel.IsNeuralPreset)==4,"Four neural presets");
        foreach(var key in choices)foreach(int schema in new[]{1,2})
        {
            var data=Preferences(key,schema);var first=VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(data)));
            var second=VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(first)));
            Check((string)second["preset"]==key.ToString(),"Profile name roundtrip: "+key);
            Check((int)second["volume"]==400&&(int)second["strength"]==70,"Profile controls preserved: "+key);
            Check(schema==1?!second.ContainsKey("system_microphone"):(bool)second["system_microphone"],"Global preference preserved: "+key);
        }
        foreach(int schema in new[]{1,2})
        {
            var legacy=Preferences(VoicePreset.Radio,schema);
            var migrated=VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(legacy)));
            Check((string)migrated["preset"]=="Telephone","Legacy Radio migrates to the current squelched engine");
            foreach(string key in legacy.Keys.Where(k=>k!="preset"))Check(Equals(legacy[key],migrated[key]),"Migration preserves "+key);
        }
        Check(VoicePanel.NormalizePreset(VoicePreset.Radio)==VoicePreset.Telephone,"Legacy enum normalizes to Telephone");
        Check(VoicePanel.PresetName(VoicePreset.Telephone)=="Рация","Current radio has requested caption");
        var invalid=Preferences(VoicePreset.Anime,2);invalid["preset"]="7";bool rejected=false;
        try{VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(invalid)));}catch(InvalidDataException){rejected=true;}
        Check(rejected,"Numeric preset strings rejected");
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        foreach(int width in new[]{669,860,1200,2100})foreach(float fontScale in new[]{1f,1.25f})
        using(var form=new PreviewForm{ClientSize=new Size(width,680),ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new Point(-32000,-32000),BackColor=Theme.Bg})
        using(var panel=new VoicePanel(Path.Combine(output,"inert-project"),true))
        {
            form.Controls.Add(panel);form.Show();Application.DoEvents();
            var buttons=choices.ToDictionary(key=>key,key=>Descendants(panel).OfType<FlatButton>().Single(b=>b.Text==VoicePanel.PresetName(key)));
            if(fontScale!=1)foreach(var button in buttons.Values)
            {
                button.Font=new Font(button.Font.FontFamily,button.Font.Size*fontScale,button.Font.Style);
                foreach(var badge in button.Controls.OfType<Label>())badge.Font=new Font(badge.Font.FontFamily,badge.Font.Size*fontScale,badge.Font.Style);
            }
            Application.DoEvents();panel.PerformLayout();Application.DoEvents();
            Check(panel.IsDesignPreview&&panel.TestPresetCount==9,"Nine inert preset buttons");
            Check(Descendants(panel).OfType<FlatButton>().Count(b=>b.Text=="Рация")==1,"Exactly one radio button");
            Check(!Descendants(panel).OfType<FlatButton>().Any(b=>b.Text=="Телефон"),"No old Telephone caption");
            var grid=(TableLayoutPanel)buttons[VoicePreset.Normal].Parent;
            Check(grid.Controls.Count==9,"No retired radio control in grid");
            var ordered=buttons.OrderBy(kv=>grid.GetRow(kv.Value)).ThenBy(kv=>grid.GetColumn(kv.Value)).Select(kv=>kv.Key).ToArray();
            Check(ordered.SequenceEqual(choices),"Visual order follows requested nine presets");
            Check(ordered.Skip(ordered.Length-4).All(VoicePanel.IsNeuralPreset)&&ordered.Take(ordered.Length-4).All(k=>!VoicePanel.IsNeuralPreset(k)),"Last four entries are AI without a forced group row");
            for(int i=0;i<choices.Length;i++)
            {
                var button=buttons[choices[i]];
                Check(grid.GetRow(button)==i/grid.ColumnCount&&grid.GetColumn(button)==i%grid.ColumnCount,"Row-major position has no group jump: "+choices[i]);
                Check(grid.GetControlFromPosition(i%grid.ColumnCount,i/grid.ColumnCount)==button,"No holes before last preset: "+choices[i]);
            }
            int minButtonWidth=buttons.Values.Min(b=>b.Width),maxButtonWidth=buttons.Values.Max(b=>b.Width);
            int minButtonHeight=buttons.Values.Min(b=>b.Height),maxButtonHeight=buttons.Values.Max(b=>b.Height);
            Check(maxButtonWidth-minButtonWidth<=1,"All buttons have equal width within one-pixel rounding: "+serializer.Serialize(new{width=width,fontScale=fontScale,gridWidth=grid.ClientSize.Width,columnWidths=grid.GetColumnWidths(),buttons=buttons.Select(kv=>new{key=kv.Key.ToString(),w=kv.Value.Width,h=kv.Value.Height,column=grid.GetColumn(kv.Value),row=grid.GetRow(kv.Value)}).ToArray()}));
            Check(maxButtonHeight-minButtonHeight<=1,"All buttons have equal height within one-pixel rounding");
            int originalGridWidth=grid.ClientSize.Width,originalColumns=grid.ColumnCount;
            form.ClientSize=new Size(width+9,680);Application.DoEvents();panel.PerformLayout();Application.DoEvents();
            int resizedCellWidth=Math.Max(1,grid.ClientSize.Width/grid.ColumnCount);
            Check(buttons.Values.All(b=>b.Width==Math.Max(1,resizedCellWidth-b.Margin.Horizontal)),"Sequential resize updates every fixed button width");
            Check(buttons.Values.Max(b=>b.Width)-buttons.Values.Min(b=>b.Width)<=1,"Sequential resize keeps equal widths");
            form.ClientSize=new Size(width,680);Application.DoEvents();panel.PerformLayout();Application.DoEvents();
            Check(grid.ClientSize.Width==originalGridWidth&&grid.ColumnCount==originalColumns,"Sequential resize returns original grid geometry");
            Check(buttons.Values.Min(b=>b.Width)==minButtonWidth&&buttons.Values.Max(b=>b.Width)==maxButtonWidth,"Sequential resize restores original button widths");
            if(grid.ColumnCount==3)
            {
                Check(grid.GetRow(buttons[VoicePreset.Anime])==1&&grid.GetColumn(buttons[VoicePreset.Anime])==2,"Tsukuyomi occupies row two column three");
                Check(grid.GetRow(buttons[VoicePreset.Tokina])==2&&grid.GetColumn(buttons[VoicePreset.Tokina])==0,"Tokina starts row three");
                Check(grid.GetRow(buttons[VoicePreset.Sensei])==2&&grid.GetColumn(buttons[VoicePreset.Sensei])==1,"Sensei follows Tokina in row three");
                Check(grid.GetControlFromPosition(2,2)==buttons[VoicePreset.Female],"Female fills row three column three");
                Check(grid.RowCount==3,"Nine voices fill exactly three rows");
            }
            var viewport=Descendants(panel).OfType<ThinScrollPanel>().Single();
            Check(!viewport.HorizontalScroll.Visible,"No horizontal scrollbar at width "+width);
            Check(panel.TestContentWidth<=840&&panel.TestContentWidth<=viewport.ClientSize.Width,"Content width bounded");
            foreach(var entry in buttons)
            {
                var key=entry.Key;var button=entry.Value;button.PerformClick();Application.DoEvents();
                var state=panel.Snapshot();
                Check((string)state["preset"]==key.ToString(),"Preset click selects "+key);
                Check(!(bool)state["routing"]&&!(bool)state["test_active"]&&!(bool)state["global_active"]&&!(bool)state["global_pending"],"Preview cannot start audio or global routing");
                var bridge=(Dictionary<string,object>)state["neural"];
                Check((string)bridge["state"]=="off"&&(long)Convert.ToInt64(bridge["sent_blocks"])==0,"Preview never starts a worker");
                if(VoicePanel.UsesWorker(key))Check((string)bridge["preset"]==key.ToString(),"Worker identity follows selection: "+key);
                var strength=(ValueSlider)Field(panel,"strength");var volume=(ValueSlider)Field(panel,"volume");
                Check(strength.Enabled==(key!=VoicePreset.Normal&&!VoicePanel.UsesWorker(key)),"Strength routing: "+key);
                Check(volume.Enabled,"Volume available: "+key);
                var badges=button.Controls.OfType<Label>().Where(b=>b.Text=="AI").ToArray();
                Check(badges.Length==(VoicePanel.IsNeuralPreset(key)?1:0),"Only neural buttons carry AI badge: "+key);
                var text=TextRenderer.MeasureText(button.Text,button.Font,Size.Empty,TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine);
                Check(text.Width<=button.Width-16,"Caption fits: "+key+" at "+width+" scale "+fontScale);
                foreach(var badge in badges)
                {
                    Check(badge.BackColor.A==0,"AI badge background is transparent: "+key);
                    Check(badge.ForeColor.ToArgb()==Theme.Pink.ToArgb(),"AI letters remain pink: "+key);
                    using(var bitmap=new Bitmap(button.Width,button.Height))
                    {
                        button.DrawToBitmap(bitmap,button.ClientRectangle);
                        Check(bitmap.GetPixel(badge.Left+2,badge.Top+2).ToArgb()==Theme.Lime.ToArgb(),"Selected AI badge shows lime parent, no plate: "+key);
                    }
                    buttons[VoicePreset.Normal].PerformClick();Application.DoEvents();
                    using(var bitmap=new Bitmap(button.Width,button.Height))
                    {
                        button.DrawToBitmap(bitmap,button.ClientRectangle);
                        Check(bitmap.GetPixel(badge.Left+2,badge.Top+2).ToArgb()==Theme.Input.ToArgb(),"Unselected AI badge shows dark parent, no plate: "+key);
                    }
                    typeof(FlatButton).GetMethod("OnMouseEnter",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(button,new object[]{EventArgs.Empty});Application.DoEvents();
                    using(var bitmap=new Bitmap(button.Width,button.Height))
                    {
                        button.DrawToBitmap(bitmap,button.ClientRectangle);
                        Check(bitmap.GetPixel(badge.Left+2,badge.Top+2).ToArgb()==Color.FromArgb(42,44,37).ToArgb(),"Hovered AI badge shows hover parent, no plate: "+key);
                    }
                    typeof(FlatButton).GetMethod("OnMouseLeave",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(button,new object[]{EventArgs.Empty});
                    button.PerformClick();button.Enabled=false;Application.DoEvents();
                    using(var bitmap=new Bitmap(button.Width,button.Height))
                    {
                        button.DrawToBitmap(bitmap,button.ClientRectangle);
                        Check(bitmap.GetPixel(badge.Left+2,badge.Top+2).ToArgb()==Theme.Input.ToArgb(),"Disabled selected AI badge has no stale lime plate: "+key);
                    }
                    button.Enabled=true;Application.DoEvents();
                    using(var bitmap=new Bitmap(button.Width,button.Height))
                    {
                        button.DrawToBitmap(bitmap,button.ClientRectangle);
                        Check(bitmap.GetPixel(badge.Left+2,badge.Top+2).ToArgb()==Theme.Lime.ToArgb(),"Reenabled selected AI badge shows lime again: "+key);
                    }
                    Check(button.ClientRectangle.Contains(badge.Bounds),"Badge lies inside button: "+key);
                    var caption=new Rectangle((button.Width-text.Width)/2,(button.Height-text.Height)/2,text.Width,text.Height);
                    Check(!caption.IntersectsWith(badge.Bounds),"Caption does not overlap badge: "+key);
                }
                viewport.ScrollControlIntoView(button);Application.DoEvents();
                Rectangle location=viewport.RectangleToClient(button.RectangleToScreen(button.ClientRectangle));
                Check(location.Left>=0&&location.Right<=viewport.ClientSize.Width,"Preset horizontally reachable: "+key);
                Check(location.Top>=0&&location.Bottom<=viewport.ClientSize.Height,"Preset vertically reachable: "+key);
            }
            var aiLabel=(Label)Field(panel,"aiReadiness");int textChanges=0,layoutPasses=0;
            aiLabel.TextChanged+=delegate{textChanges++;};viewport.Layout+=delegate{layoutPasses++;};
            Poll(panel);Application.DoEvents();int beforeText=textChanges,beforeLayout=layoutPasses,offset=viewport.TestOffset;
            for(int i=0;i<100;i++){Poll(panel);Application.DoEvents();}
            Check(textChanges==beforeText,"Stable readiness is not rewritten");
            Check(layoutPasses==beforeLayout,"Stable poll does not relayout scrollbar");
            Check(viewport.TestOffset==offset,"Stable poll preserves scroll offset");
            Check(!File.Exists(Path.Combine(output,"inert-project/profiles/voice.json")),"Preview does not write live preferences");
            viewport.TestSetOffset(viewport.TestMaximumOffset);Application.DoEvents();
            var last=Descendants(panel).OfType<FlatButton>().Single(b=>b.Text=="Слушать оригинал");
            var bounds=viewport.RectangleToClient(last.RectangleToScreen(last.ClientRectangle));
            Check(bounds.Bottom<=viewport.ClientSize.Height&&bounds.Top>=0,"Bottom test button reachable");
            if(width==860&&fontScale==1f||width==669&&fontScale==1.25f)
            {
                buttons[VoicePreset.Female].PerformClick();viewport.TestSetOffset(0);Application.DoEvents();
                using(var bitmap=new Bitmap(panel.Width,panel.Height)){panel.DrawToBitmap(bitmap,panel.ClientRectangle);bitmap.Save(Path.Combine(output,"preview-"+width+"-"+(fontScale==1?"100":"125")+".png"),ImageFormat.Png);}
            }
            layouts.Add(new{width=width,preset_font_scale=fontScale,content_width=panel.TestContentWidth,preset_buttons=buttons.Count,stable_poll_layouts=layoutPasses-beforeLayout,stable_poll_text_changes=textChanges-beforeText,columns=grid.ColumnCount,button_width_min=minButtonWidth,button_width_max=maxButtonWidth,button_height_min=minButtonHeight,button_height_max=maxButtonHeight,anime_row=grid.GetRow(buttons[VoicePreset.Anime]),anime_column=grid.GetColumn(buttons[VoicePreset.Anime])});
            form.Close();
        }
        var report=new{passed=true,assertions=checks,layouts=layouts,preview_only=true,audio_endpoints=false,hid=false,registry=false,network=false,live_profiles=false,transparent_badges=true,legacy_radio_migration=true,ai_last_four=true,contiguous_grid=true,equal_button_sizes=true,sequential_resize_checked=true,scale_scope="125% preset fonts and badges, not a system DPI change"};
        File.WriteAllText(Path.Combine(output,"report.json"),serializer.Serialize(report),Encoding.UTF8);Console.WriteLine(serializer.Serialize(report));return 0;
    }
    [STAThread] static int Main(string[] args)
    {
        string output=Path.GetFullPath(args[0]);Directory.CreateDirectory(output);
        try{return MainBody(output);}catch(Exception e){File.WriteAllText(Path.Combine(output,"error.txt"),e.ToString(),Encoding.UTF8);Console.Error.WriteLine(e);return 1;}
    }
}
