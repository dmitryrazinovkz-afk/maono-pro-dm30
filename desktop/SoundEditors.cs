using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ZzzverDM30
{
    internal sealed class SettingEditor
    {
        public string Name; public Control Control; public Action<object> Set; public Label ValueLabel;
    }

    internal sealed class EqualizerDialog : Form
    {
        public readonly Dictionary<string,object> Values=new Dictionary<string,object>();
        readonly Dictionary<string,ValueSlider> bands=new Dictionary<string,ValueSlider>();
        readonly Dictionary<string,Label> bandLabels=new Dictionary<string,Label>();readonly Dictionary<string,double> bandDivisors=new Dictionary<string,double>();
        readonly Dictionary<string,object> current; readonly HashSet<string> supported;
        readonly CheckBox enabled=new ReadableCheckBox{Text="Включить пользовательский EQ",Dock=DockStyle.Top,Height=42,ForeColor=Theme.Text};
        readonly ToolTip help=new ToolTip{AutoPopDelay=20000,InitialDelay=350,ReshowDelay=100,ShowAlways=true};
        int mode;
        public EqualizerDialog(Dictionary<string,object> settings,Dictionary<string,object> ranges,HashSet<string> supportedKeys)
        {
            current=settings;supported=supportedKeys;Text="Эквалайзер · Maono Pro";ClientSize=new Size(760,800);MinimumSize=new Size(680,650);BackColor=Theme.Bg;ForeColor=Theme.Text;Font=Theme.Font(10);StartPosition=FormStartPosition.CenterParent;AutoScaleMode=AutoScaleMode.Dpi;
            WindowChrome.Install(this);try{Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);}catch{}
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty,Padding=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,74));Controls.Add(layout);
            var host=new ThinScrollPanel{Dock=DockStyle.Fill,Padding=new Padding(24,20,24,16),AutoScroll=true,Margin=Padding.Empty};layout.Controls.Add(host,0,0);
            Panel standard=new Panel{Dock=DockStyle.Top,Height=210},advanced=new Panel{Dock=DockStyle.Top,Height=490};
            string[] keys3={"eq3_100","eq3_1000","eq3_10000"},names3={"100 Гц","1 кГц","10 кГц"},keys7={"eq7_63","eq7_160","eq7_400","eq7_1000","eq7_2500","eq7_6300","eq7_16000"},names7={"63 Гц","160 Гц","400 Гц","1 кГц","2,5 кГц","6,3 кГц","16 кГц"};
            AddBands(standard,keys3,names3,ranges);AddBands(advanced,keys7,names7,ranges);bool baseReady=keys3.Concat(keys7).All(k=>supported.Contains(k)&&ranges.ContainsKey(k))&&new[]{"eq_mode","eq_custom_enabled"}.All(k=>supported.Contains(k)&&current.ContainsKey(k)&&current[k]!=null);bool allReady=baseReady&&keys3.Concat(keys7).All(k=>current.ContainsKey(k)&&current[k]!=null);
            var buttons=new FlowLayoutPanel{Height=74,Dock=DockStyle.Fill,Margin=Padding.Empty,Padding=new Padding(18,16,18,12),FlowDirection=FlowDirection.RightToLeft,WrapContents=false,BackColor=Theme.Bg};FlatButton confirm=Theme.Button("Применить"),cancel=Theme.Button("Отмена"),reset=Theme.Button("Обнулить все полосы");confirm.Width=135;cancel.Width=110;reset.Width=185;confirm.Accent=true;buttons.Controls.Add(confirm);buttons.Controls.Add(cancel);buttons.Controls.Add(reset);layout.Controls.Add(buttons,0,1);AcceptButton=confirm;CancelButton=cancel;
            var tabs=new FlowLayoutPanel{Dock=DockStyle.Top,Height=52,WrapContents=false};FlatButton basic=Theme.Button("3 полосы"),pro=Theme.Button("7 полос");tabs.Controls.Add(basic);tabs.Controls.Add(pro);tabs.Controls.Add(new InfoTip(SettingHelp.Get("eq_mode")){Margin=new Padding(3,12,0,0),AccessibleName="Подсказка: режим эквалайзера"});Action<int> choose=delegate(int n){mode=n==1?1:0;standard.Visible=mode==0;advanced.Visible=mode==1;basic.Selected=mode==0;pro.Selected=mode==1;basic.Invalidate();pro.Invalidate();};basic.Click+=delegate{choose(0);};pro.Click+=delegate{choose(1);};
            enabled.Enabled=baseReady;enabled.Checked=current.ContainsKey("eq_custom_enabled")&&current["eq_custom_enabled"]!=null&&Convert.ToBoolean(current["eq_custom_enabled"]);confirm.Enabled=allReady;reset.Enabled=baseReady;basic.Enabled=baseReady;pro.Enabled=baseReady;
            var recovery=Theme.Label(baseReady?"Некоторые полосы не прочитаны. «Обнулить все полосы» задаст 0,0 дБ только в этом окне.":"Не все данные эквалайзера прочитаны. Закройте окно и повторите подключение.",62);recovery.ForeColor=Theme.Pink;recovery.Visible=!allReady;
            var heading=Theme.Label("Ваш тембр",54);heading.Font=Theme.Font(21,FontStyle.Bold);InfoTip.Attach(heading,"Настройте отдельные частоты голоса. 0,0 дБ оставляет полосу без изменений. Начинайте с небольших изменений: обычно достаточно 1–3 дБ.");
            var enabledRow=new Panel{Dock=DockStyle.Top,Height=42};enabled.Dock=DockStyle.None;enabled.Font=Theme.Font(10);enabled.Width=TextRenderer.MeasureText(enabled.Text,enabled.Font).Width+35;enabled.Location=Point.Empty;enabledRow.Controls.Add(enabled);enabledRow.Controls.Add(new InfoTip(SettingHelp.Get("eq_custom_enabled")){Location=new Point(enabled.Right+4,12),AccessibleName="Подсказка: пользовательский EQ"});
            enabled.AccessibleDescription=SettingHelp.Get("eq_custom_enabled");
            Control[] content={heading,enabledRow,recovery,tabs,standard,advanced};foreach(Control control in content.Reverse()){host.Controls.Add(control);control.Dock=DockStyle.Top;}
            choose(current.ContainsKey("eq_mode")&&current["eq_mode"]!=null?Convert.ToInt32(current["eq_mode"]):0);
            reset.Click+=delegate{if(!baseReady)return;foreach(var pair in bands){pair.Value.Value=0;pair.Value.Enabled=true;bandLabels[pair.Key].Text=(pair.Value.Value/bandDivisors[pair.Key]).ToString("0.0",CultureInfo.GetCultureInfo("ru-RU"))+" дБ";}allReady=true;confirm.Enabled=true;recovery.Text="Все полосы заданы 0,0 дБ в этом окне. Для записи нажмите «Применить».";recovery.Visible=true;};cancel.Click+=delegate{DialogResult=DialogResult.Cancel;Close();};confirm.Click+=delegate{if(!allReady)return;foreach(var pair in bands)Values[pair.Key]=pair.Value.Value;Values["eq_custom_enabled"]=enabled.Checked;Values["eq_mode"]=mode;DialogResult=DialogResult.OK;Close();};
        }
        void AddBands(Panel page,string[] keys,string[] names,Dictionary<string,object> ranges)
        {
            for(int i=keys.Length-1;i>=0;i--){string key=keys[i];var range=ranges.ContainsKey(key)?ranges[key] as Dictionary<string,object>:null;int min=range!=null&&range.ContainsKey("min")?Convert.ToInt32(range["min"]):-120,max=range!=null&&range.ContainsKey("max")?Convert.ToInt32(range["max"]):120;double divisor=range!=null&&range.ContainsKey("display_divisor")?Convert.ToDouble(range["display_divisor"]):10;
                var slider=new ValueSlider{Minimum=min,Maximum=max,Step=1,AccessibleName=names[i]+" · эквалайзер",AccessibleRole=AccessibleRole.Slider,Enabled=supported.Contains(key)&&current.ContainsKey(key)&&current[key]!=null};var label=Theme.Label("—");Func<string> display=delegate{return (slider.Value/divisor).ToString("0.0",CultureInfo.GetCultureInfo("ru-RU"))+" дБ";};if(slider.Enabled)slider.Value=Convert.ToInt32(current[key]);label.Text=slider.Enabled?display():"—";slider.ValueChanged+=delegate{label.Text=display();};
                var row=new Panel{Dock=DockStyle.Top,Height=70,Padding=new Padding(14,5,14,5),BackColor=Theme.Card};var title=Theme.Label(names[i],26);title.Font=Theme.Font(10,FontStyle.Bold);label.TextAlign=ContentAlignment.MiddleRight;label.ForeColor=Theme.Pink;label.Dock=DockStyle.Right;label.Width=85;title.Controls.Add(label);InfoTip.Attach(title,SettingHelp.Get(key));
                Control[] content={title,slider};foreach(Control control in content.Reverse()){row.Controls.Add(control);control.Dock=DockStyle.Top;}
                slider.AccessibleDescription=SettingHelp.Get(key);title.AccessibleDescription=SettingHelp.Get(key);page.Controls.Add(row);row.SendToBack();bands.Add(key,slider);bandLabels.Add(key,label);bandDivisors.Add(key,divisor);
            }
        }

        protected override void Dispose(bool disposing){if(disposing)help.Dispose();base.Dispose(disposing);}
    }

}
