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

[assembly: System.Reflection.AssemblyTitle("Maono Pro")]
[assembly: System.Reflection.AssemblyProduct("Maono Pro")]
[assembly: System.Reflection.AssemblyVersion("4.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("4.1.0.0")]

namespace ZzzverDM30
{
    internal sealed class StdioClient : IDisposable
    {
        readonly JavaScriptSerializer json=new JavaScriptSerializer(); readonly object gate=new object(); readonly SemaphoreSlim serial=new SemaphoreSlim(1,1);
        readonly Dictionary<int,TaskCompletionSource<Dictionary<string,object>>> pending=new Dictionary<int,TaskCompletionSource<Dictionary<string,object>>>();
        readonly Process child; readonly StreamWriter input; int nextId; bool disposed;
        public string LastStderr="";
        public StdioClient(string project,string python)
        {
            string script=Path.Combine(project,"host","device_stdio.py");if(!File.Exists(script))throw new FileNotFoundException("Не найден контроллер приложения.",script);
            if(!File.Exists(python))throw new FileNotFoundException("Не найден Python для контроллера.",python);
            var start=new ProcessStartInfo(python,"-X utf8 -u \""+script+"\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=project,StandardOutputEncoding=new UTF8Encoding(false),StandardErrorEncoding=new UTF8Encoding(false)};
            child=Process.Start(start);if(child==null)throw new InvalidOperationException("Контроллер не запустился.");
            input=new StreamWriter(child.StandardInput.BaseStream,new UTF8Encoding(false)){AutoFlush=true};
            Task.Run((Func<Task>)ReadLoop);Task.Run(async delegate {string line;try{while((line=await child.StandardError.ReadLineAsync())!=null){lock(gate){LastStderr=(LastStderr+line+"\n");if(LastStderr.Length>4000)LastStderr=LastStderr.Substring(LastStderr.Length-4000);}}}catch(ObjectDisposedException){} });
        }
        async Task ReadLoop()
        {
            Exception failure=new IOException("Контроллер завершил работу.");
            try {string line;while((line=await child.StandardOutput.ReadLineAsync())!=null){Dictionary<string,object> response;try{lock(json)response=json.Deserialize<Dictionary<string,object>>(line);}catch{throw new IOException("Контроллер вернул некорректный ответ.");} if(!response.ContainsKey("id"))continue;int id=Convert.ToInt32(response["id"]);TaskCompletionSource<Dictionary<string,object>> p;lock(gate){if(!pending.TryGetValue(id,out p))continue;pending.Remove(id);}p.TrySetResult(response);}}
            catch(Exception ex){failure=ex;}finally{lock(gate){foreach(var p in pending.Values)p.TrySetException(failure);pending.Clear();}}
        }
        public async Task<Dictionary<string,object>> Call(string method,object parameters,int timeout=10000)
        {
            var deadline=Stopwatch.StartNew();if(!await serial.WaitAsync(timeout))throw new TimeoutException("Контроллер занят и не ответил вовремя.");int id=0;
            try {
                if(disposed||child.HasExited)throw new IOException("Контроллер не запущен.");id=Interlocked.Increment(ref nextId);var source=new TaskCompletionSource<Dictionary<string,object>>();lock(gate)pending.Add(id,source);
                var request=new Dictionary<string,object>{{"id",id},{"method",method},{"params",parameters??new Dictionary<string,object>()}};
                string line;lock(json)line=json.Serialize(request);input.WriteLine(line);int remaining=Math.Max(1,timeout-(int)deadline.ElapsedMilliseconds);if(await Task.WhenAny(source.Task,Task.Delay(remaining))!=source.Task)throw new TimeoutException("Контроллер не ответил вовремя.");
                var response=await source.Task;if(!response.ContainsKey("ok")||!Convert.ToBoolean(response["ok"]))throw new InvalidOperationException(response.ContainsKey("error")?ErrorText(response["error"]):"Команда не выполнена.");
                return response.ContainsKey("result")&&response["result"] is Dictionary<string,object>?(Dictionary<string,object>)response["result"]:new Dictionary<string,object>();
            } finally {if(id!=0)lock(gate)pending.Remove(id);serial.Release();}
        }
        static string ErrorText(object value){var map=value as Dictionary<string,object>;return map!=null&&map.ContainsKey("message")?Convert.ToString(map["message"]):Convert.ToString(value);}
        public async Task Shutdown()
        {
            if(disposed)return;
            try{await Call("shutdown",new Dictionary<string,object>(),3000);}catch{}
            await Task.Run(delegate {try{if(!child.WaitForExit(5000)){child.Kill();child.WaitForExit(2000);}}catch(InvalidOperationException){} });Dispose();
        }
        public void Dispose(){if(disposed)return;disposed=true;try{input.Dispose();}catch{}child.Dispose();}
    }

    internal sealed class MainForm : Form
    {
        readonly string project,python,qaStatePath; readonly bool startInTray,designPreview,renderOnly; readonly NotifyIcon tray;
        readonly List<FlatButton> navigation=new List<FlatButton>();
        readonly List<Panel> navigationPages=new List<Panel>();
        readonly Dictionary<string,SettingEditor> editors=new Dictionary<string,SettingEditor>();
        readonly Dictionary<string,object> settingsPending=new Dictionary<string,object>();
        readonly Dictionary<string,object> profile=new Dictionary<string,object>{{"schema_version",2},{"mode",8},{"color_a","#0088FF"},{"color_b","#7B2CFF"},{"effect","wave"},{"speed",1.65},{"brightness",100},{"led_colors",new[]{"#0088FF","#0088FF","#0088FF","#7B2CFF","#7B2CFF","#7B2CFF"}}};
        readonly System.Windows.Forms.Timer poll=new System.Windows.Forms.Timer(), previewDebounce=new System.Windows.Forms.Timer(), settingsDebounce=new System.Windows.Forms.Timer(), animation=new System.Windows.Forms.Timer();
        readonly Label connection=Theme.Label("Подключение к DM30…"),message=Theme.Label(""),pageTitle=Theme.Label("Подсветка кольца",44),saveStatus=Theme.Label("Загрузка профиля…");
        readonly FlatButton connect=Theme.Button("Остановить управление"),save=Theme.Button("Сохранить профиль"),reset=Theme.Button("Сбросить"),retry=Theme.Button("Повторить подключение");
        readonly Panel pages=new Panel(),microphonePage=new ThinScrollPanel(),advancedPage=new ThinScrollPanel(),lightingPage=new ThinScrollPanel(),applicationPage=new ThinScrollPanel(),voicePage=new ThinScrollPanel(),custom=new Panel();
        readonly VoicePanel voiceEffectsPage;
        readonly Label identity=Theme.Label("DM30byZzzver\nMAONO DM30 · сведения об устройстве загружаются",104),normalStatus=Theme.Label("Чтение настроек микрофона…",32);
        readonly LevelMeter meter=new LevelMeter();
        readonly FlatButton customEq=Theme.Button("Пользовательский EQ"),factoryReset=Theme.Button("Заводские настройки");
        readonly CheckBox startupCheck=new ReadableCheckBox{Text="Запускать вместе с Windows",ForeColor=Theme.Text,BackColor=Theme.Card,Height=48,Dock=DockStyle.Top};
        Dictionary<string,object> latestSettings=new Dictionary<string,object>(),latestRanges=new Dictionary<string,object>();HashSet<string> latestSupported=new HashSet<string>();
        readonly TextBox[] ledInputs=Enumerable.Range(0,6).Select(i=>new TextBox()).ToArray(); readonly FlatButton[] ledPickers=Enumerable.Range(0,6).Select(i=>Theme.Button("")).ToArray(); readonly ToolTip tips=new ToolTip{AutoPopDelay=16000,InitialDelay=450,ReshowDelay=100};
        readonly RingPreview homeRing=new RingPreview(); readonly Label levelCaption=Theme.Label("Уровень микрофона",26); bool startupBinding;
        readonly ValueSlider speed=new ValueSlider{Minimum=25,Maximum=300,Step=5},brightness=new ValueSlider();
        readonly Label speedValue=Theme.Label("1,65×"),brightnessValue=Theme.Label("100%");readonly RingPreview ring=new RingPreview();
        readonly List<ColorButton> modes=new List<ColorButton>();readonly Dictionary<string,FlatButton> effectButtons=new Dictionary<string,FlatButton>();
        StdioClient client;bool binding,dirty,pollBusy,previewBusy,previewAgain,closing,exitAllowed,settingsBusy,resetBusy,modeBusy,settingsReadReady,initialModeAligned,loaded,sessionStarting;int revision,currentPageIndex;int? processingMode;string liveState="connecting",persistentNotice="";
        string controlError="",meterSource="none";bool deviceMeterHasValue,deviceMeterEnabled=true;double deviceMeterLevel;
        readonly HidRecoveryPolicy hidRecovery=new HidRecoveryPolicy();bool hidRecoveryQueued;

        public MainForm(string projectPath,string interpreter,bool background,bool preview,bool render=false,string qaOutput=null)
        {
            project=projectPath;python=interpreter;qaStatePath=qaOutput;startInTray=background;designPreview=preview;renderOnly=render;Text="Maono Pro";BackColor=Theme.Bg;ForeColor=Theme.Text;Font=Theme.Font(10);ClientSize=new Size(1120,790);MinimumSize=new Size(950,680);StartPosition=FormStartPosition.CenterScreen;AutoScaleMode=AutoScaleMode.Dpi;
            WindowChrome.Install(this);InfoTip.Style(tips);try{Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);}catch{}
            var root=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,ColumnCount=1,Margin=Padding.Empty,Padding=Padding.Empty,BackColor=Theme.Bg};root.RowStyles.Add(new RowStyle(SizeType.Absolute,84));root.RowStyles.Add(new RowStyle(SizeType.Percent,100));Controls.Add(root);
            var header=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};header.Paint+=delegate(object sender,PaintEventArgs e){using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,0,header.Height-1,header.Width,header.Height-1);};
            var brand=Theme.Label("maono",44);brand.Font=Theme.Font(18,FontStyle.Bold);brand.SetBounds(28,20,TextRenderer.MeasureText("maono",brand.Font).Width+3,44);brand.Dock=DockStyle.None;header.Controls.Add(brand);
            var pro=Theme.Label("Pro",44);pro.Font=Theme.Font(18);pro.ForeColor=Theme.Pink;pro.SetBounds(brand.Right,20,TextRenderer.MeasureText("Pro",pro.Font).Width+5,44);pro.Dock=DockStyle.None;header.Controls.Add(pro);
            connection.Dock=DockStyle.None;connection.Font=Theme.Font(9);connection.ForeColor=Theme.Muted;connection.TextAlign=ContentAlignment.MiddleRight;header.Controls.Add(connection);header.Resize+=delegate{connection.SetBounds(218,24,Math.Max(200,header.Width-246),36);};root.Controls.Add(header,0,0);
            var body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty,Padding=Padding.Empty};body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,204));body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));root.Controls.Add(body,0,1);
            var side=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};side.Paint+=delegate(object sender,PaintEventArgs e){using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,side.Width-1,0,side.Width-1,side.Height);};body.Controls.Add(side,0,0);
            var nav=new FlowLayoutPanel{Dock=DockStyle.Top,Height=340,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(13,23,0,0),Margin=Padding.Empty};side.Controls.Add(nav);
            Action<string,Panel> addNav=delegate(string name,Panel page){int index=navigation.Count;var button=Theme.Button(name);button.Navigation=true;button.LeftAligned=true;button.Width=178;button.Height=47;button.Margin=new Padding(0,0,0,6);button.Click+=async delegate{await Navigate(index);};nav.Controls.Add(button);navigation.Add(button);navigationPages.Add(page);};
            addNav("Звук",microphonePage);addNav("Расширенные",advancedPage);addNav("Подсветка",lightingPage);addNav("Приложение",applicationPage);
            addNav("Эффекты голоса",voicePage);
            var credit=Theme.Label("by Zzzver · 4.1",19);credit.ForeColor=Color.FromArgb(213,94,165);credit.Font=Theme.Font(8);credit.Dock=DockStyle.None;credit.SetBounds(26,side.Height-42,160,19);credit.Anchor=AnchorStyles.Left|AnchorStyles.Bottom;side.Controls.Add(credit);side.Resize+=delegate{credit.Top=side.ClientSize.Height-credit.Height-23;};
            pages.Dock=DockStyle.Fill;pages.Margin=Padding.Empty;pages.Padding=new Padding(30,25,26,24);body.Controls.Add(pages,1,0);
            foreach(var page in new[]{microphonePage,advancedPage,lightingPage,applicationPage,voicePage}){page.Dock=DockStyle.Fill;page.AutoScroll=true;page.BackColor=Theme.Bg;pages.Controls.Add(page);}
            BuildMicrophone();BuildAdvanced();BuildLighting();BuildApplication();voiceEffectsPage=new VoicePanel(project,designPreview||renderOnly);voiceEffectsPage.Dock=DockStyle.Fill;voicePage.AutoScroll=false;voicePage.Controls.Add(voiceEffectsPage);SelectPageView(0);
            if(!renderOnly){var menu=new ContextMenuStrip();menu.Items.Add("Открыть Maono Pro",null,delegate{ShowApp();});menu.Items.Add("Выйти",null,async delegate{await ExitApp();});tray=new NotifyIcon{Text="Maono Pro",Icon=Icon??SystemIcons.Application,ContextMenuStrip=menu,Visible=true};tray.DoubleClick+=delegate{ShowApp();};}
            poll.Interval=100;poll.Tick+=async delegate{await Poll();};previewDebounce.Interval=130;previewDebounce.Tick+=async delegate{previewDebounce.Stop();await Preview();};settingsDebounce.Interval=300;settingsDebounce.Tick+=async delegate{settingsDebounce.Stop();await FlushSettings();};animation.Interval=50;animation.Tick+=delegate{RefreshAudioPresentation();if(lightingPage.Visible)ring.Invalidate();if(microphonePage.Visible)homeRing.Invalidate();};
            Shown+=async delegate{if(renderOnly)return;if(startInTray)Hide();if(designPreview){PrepareRenderData();connection.Text="Предпросмотр · без управления микрофоном";connect.Enabled=false;save.Enabled=false;reset.Enabled=false;startupCheck.Enabled=false;animation.Start();}else{voiceEffectsPage.StartSystemModeOnStartup();await StartSession();}};Activated+=delegate{RefreshStartup();};FormClosing+=OnClosing;
        }

        void ShowApp(){Show();WindowState=FormWindowState.Normal;Activate();}
        void SelectPageView(int index)
        {
            currentPageIndex=index;
            for(int i=0;i<navigationPages.Count;i++){navigationPages[i].Visible=i==index;navigation[i].Selected=i==index;navigation[i].Invalidate();}
            navigationPages[index].BringToFront();pageTitle.Text=navigation[index].Text;
        }
        Task Navigate(int index){SelectPageView(index);return Task.FromResult(0);}
        async Task ChangeProcessingMode(int mode)
        {
            if(designPreview||renderOnly)return;
            if(client==null||settingsBusy||resetBusy||modeBusy||!settingsReadReady||!processingMode.HasValue||!latestSupported.Contains("processing_mode"))return;
            if(processingMode.Value==mode)return;if(settingsPending.Count>0)await FlushSettings();
            if(settingsBusy||resetBusy||!settingsReadReady||!processingMode.HasValue)return;
            settingsBusy=true;modeBusy=true;navigation[0].Enabled=false;navigation[1].Enabled=false;foreach(var editor in editors.Values)editor.Control.Enabled=false;customEq.Enabled=false;factoryReset.Enabled=false;normalStatus.Text="Переключение режима обработки…";
            try{var result=await client.Call("set_setting",new Dictionary<string,object>{{"name","processing_mode"},{"value",mode}});await AwaitAppliedJob(result);}
            catch(Exception ex){SetError(ex.Message);}finally{settingsBusy=false;modeBusy=false;if(settingsPending.Count>0)settingsDebounce.Start();}
            await Poll();
        }
        Label Hint(string text,int height=36){var label=Theme.Label(text,height);label.ForeColor=Theme.Muted;label.Font=Theme.Font(9);return label;}
        Label ProcessingModeHint(){return Hint("Режим обработки меняется отдельным переключателем. При его смене лимитер, компрессор и шумоподавление сбрасываются.",58);}
        Panel Stack(Panel page)
        {
            var panel=new Panel{Dock=DockStyle.None,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Padding=Padding.Empty,BackColor=Theme.Bg};page.Controls.Add(panel);
            Action fit=delegate{int width=Math.Max(1,Math.Min(840,page.ClientSize.Width));panel.MinimumSize=Size.Empty;panel.MaximumSize=new Size(width,0);panel.MinimumSize=new Size(width,0);panel.Width=width;};page.ClientSizeChanged+=delegate{fit();};fit();return panel;
        }
        Panel Card(){return new RoundedPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Padding=new Padding(24,20,24,20),BackColor=Theme.Card,CornerRadius=22};}
        Label Heading(string text){var label=Theme.Label(text,46);label.Font=Theme.Font(18,FontStyle.Bold);return label;}
        void Append(Panel target,Control control){target.Controls.Add(control);control.Dock=DockStyle.Top;control.BringToFront();}
        void AddInOrder(Panel target,IEnumerable<Control> controls){foreach(var control in controls)Append(target,control);}
        Panel SliderRow(string label,ValueSlider slider,Label value,string help="")
        {
            slider.AccessibleName=label;slider.AccessibleRole=AccessibleRole.Slider;
            var row=new Panel{Height=76,Dock=DockStyle.Top};var caption=Theme.Label(label,32);caption.Font=Theme.Font(11,FontStyle.Bold);caption.Dock=DockStyle.None;caption.SetBounds(0,0,Math.Max(100,row.Width-120),32);caption.Anchor=AnchorStyles.Left|AnchorStyles.Top|AnchorStyles.Right;InfoTip.Attach(caption,help);
            value.Font=Theme.Font(18);value.Dock=DockStyle.None;value.TextAlign=ContentAlignment.MiddleRight;value.SetBounds(row.Width-115,0,115,35);value.Anchor=AnchorStyles.Top|AnchorStyles.Right;
            slider.Dock=DockStyle.None;slider.SetBounds(0,37,row.Width,28);slider.Anchor=AnchorStyles.Left|AnchorStyles.Top|AnchorStyles.Right;
            row.Controls.AddRange(new Control[]{caption,value,slider});row.Resize+=delegate{caption.Width=Math.Max(80,row.Width-120);value.Left=row.Width-115;slider.Width=row.Width;};return row;
        }
        void AddSettingSlider(Panel target,string name,string label,int min,int max,int step)
        {
            var slider=new ValueSlider{Minimum=min,Maximum=max,Step=step,Enabled=false};var value=Theme.Label("—");if(name=="headphone_volume"||name=="noise_amount"||name=="rgb_brightness"){slider.AccentColor=Theme.Pink;value.ForeColor=Theme.Pink;}
            var row=SliderRow(label,slider,value,SettingHelp.Get(name));Append(target,row);slider.AccessibleDescription=SettingHelp.Get(name);
            editors[name]=new SettingEditor{Name=name,Control=slider,ValueLabel=value,Set=delegate(object v){slider.Value=Convert.ToInt32(v);value.Text=Convert.ToString(v,CultureInfo.InvariantCulture)+(min==0&&max==100?" %":"");}};
            slider.ValueChanged+=delegate{value.Text=slider.Value.ToString(CultureInfo.InvariantCulture)+(min==0&&max==100?" %":"");if(!binding)QueueSetting(name,slider.Value);};
        }
        void AddSettingCheck(Panel target,string name,string label)
        {
            var check=new ReadableCheckBox{Text=label,ForeColor=Theme.Text,BackColor=Theme.Card,Height=34,Enabled=false,AutoSize=false};Append(target,CheckRow(check,SettingHelp.Get(name)));check.AccessibleDescription=SettingHelp.Get(name);
            editors[name]=new SettingEditor{Name=name,Control=check,Set=delegate(object v){check.Checked=Convert.ToBoolean(v);}};check.CheckedChanged+=delegate{if(!binding)QueueSetting(name,check.Checked);};
        }
        Panel CheckRow(CheckBox check,string explanation)
        {
            var row=new Panel{Height=42};check.Dock=DockStyle.None;check.Font=Theme.Font(10);check.SetBounds(0,0,Math.Max(1,row.Width-28),34);
            var info=new InfoTip(explanation){AccessibleName="Подсказка: "+check.Text};row.Controls.Add(check);row.Controls.Add(info);
            Action place=delegate{int desired=TextRenderer.MeasureText(check.Text,check.Font,Size.Empty,TextFormatFlags.NoPadding|TextFormatFlags.SingleLine).Width+32;check.Width=Math.Max(1,Math.Min(desired,row.Width-28));info.Location=new Point(check.Right+5,8);};row.Resize+=delegate{place();};place();return row;
        }
        Panel ButtonRow(FlatButton button,string explanation)
        {
            var row=new Panel{Height=54};button.Dock=DockStyle.None;button.SetBounds(0,0,Math.Max(1,row.Width-28),44);var info=new InfoTip(explanation){AccessibleName="Подсказка: "+button.Text};row.Controls.Add(button);row.Controls.Add(info);
            Action place=delegate{button.Width=Math.Max(1,row.Width-28);info.Location=new Point(button.Right+7,13);};row.Resize+=delegate{place();};place();return row;
        }
        void AddSettingChoice(Panel target,string name,string label,string[] choices)
        {
            var row=new Panel{Height=76};var combo=new ComboBox{Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList,BackColor=Theme.Input,ForeColor=Theme.Text,FlatStyle=FlatStyle.Flat,Enabled=false,AccessibleName=label};combo.Items.AddRange(choices);var caption=Theme.Label(label,30);InfoTip.Attach(caption,SettingHelp.Get(name));row.Controls.Add(combo);row.Controls.Add(caption);Append(target,row);combo.AccessibleDescription=SettingHelp.Get(name);
            editors[name]=new SettingEditor{Name=name,Control=combo,ValueLabel=caption,Set=delegate(object v){int n=Convert.ToInt32(v);if(n>=0&&n<combo.Items.Count)combo.SelectedIndex=n;}};combo.SelectedIndexChanged+=delegate{if(!binding&&combo.SelectedIndex>=0)QueueSetting(name,combo.SelectedIndex);};
        }
        void BuildMicrophone()
        {
            var root=Stack(microphonePage);Append(root,Heading("Ваш звук"));Append(root,Hint("Основные настройки микрофона и наушников",41));
            var primary=new TableLayoutPanel{Dock=DockStyle.Top,Height=280,ColumnCount=2,Margin=Padding.Empty};primary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,72));primary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,28));
            var card=Card();card.Dock=DockStyle.Fill;card.AutoSize=false;card.Margin=new Padding(0,0,20,0);AddSettingSlider(card,"gain","Усиление микрофона",0,100,1);AddSettingSlider(card,"headphone_volume","Громкость наушников",0,100,1);InfoTip.Attach(levelCaption,SettingHelp.Get("meter"));Append(card,levelCaption);Append(card,meter);meter.AccessibleDescription=SettingHelp.Get("meter");
            var aside=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};var title=Theme.Label("Подсветка",34);title.Font=Theme.Font(12,FontStyle.Bold);homeRing.Dock=DockStyle.Top;homeRing.Height=145;homeRing.ShowCaption=false;var desc=Hint("Ваши 6 светодиодов",36);desc.TextAlign=ContentAlignment.MiddleCenter;var open=Theme.Button("Настроить");open.Dock=DockStyle.Top;open.Click+=async delegate{await Navigate(2);};AddInOrder(aside,new Control[]{title,homeRing,desc,open});primary.Controls.Add(card,0,0);primary.Controls.Add(aside,1,0);Append(root,primary);
            Append(root,Hint("Настройки применяются автоматически и считываются обратно с микрофона.",53));
            var more=Card();Append(more,Theme.Label("Дополнительно",38));AddSettingCheck(more,"mute","Выключить микрофон (Mute)");AddSettingCheck(more,"monitor","Слышать себя в наушниках");AddSettingChoice(more,"tone","Тембр",new[]{"Глубокий","Естественный","Яркий","Legacy · исходный"});AddSettingCheck(more,"lighting_linkage","Связать подсветку с Mute");Append(more,ProcessingModeHint());normalStatus.ForeColor=Theme.Muted;Append(more,normalStatus);Append(root,more);
        }
        void BuildAdvanced()
        {
            var root=Stack(advancedPage);Append(root,Heading("Расширенные"));Append(root,Hint("Эквалайзер и обработка голоса",41));var card=Card();
            AddSettingChoice(card,"processing_mode","Режим обработки микрофона",new[]{"Стандартный","Расширенный"});AddSettingChoice(card,"eq_preset","Эквалайзер",new[]{"Flat · без обработки","Срез низких частот","Присутствие","Срез НЧ и присутствие"});customEq.Enabled=false;customEq.Height=43;customEq.Click+=async delegate{await ShowEqualizer();};Append(card,customEq);Append(card,new Panel{Height=10});
            AddSettingCheck(card,"limiter_enabled","Включить лимитер");AddSettingSlider(card,"limiter_threshold","Порог лимитера, дБ",-40,0,1);AddSettingCheck(card,"compressor_enabled","Включить компрессор");AddSettingSlider(card,"compressor_threshold","Порог компрессора, дБ",-80,0,1);AddSettingCheck(card,"noise_enabled","Включить шумоподавление");AddSettingSlider(card,"noise_amount","Подавление шума",0,40,1);Append(card,ProcessingModeHint());Append(root,card);
        }
        void RefreshStartup(){if(designPreview||renderOnly||startupBinding)return;startupBinding=true;try{startupCheck.Checked=AppStartup.IsEnabled(Application.ExecutablePath);}catch(Exception ex){startupCheck.Checked=false;tips.SetToolTip(startupCheck,ex.Message);}finally{startupBinding=false;}}
        void BuildApplication()
        {
            var root=Stack(applicationPage);Append(root,Heading("Приложение"));Append(root,Hint("Maono Pro 4.1 · настройки запуска и устройство",41));var card=Card();identity.Text="MAONO DM30 · сведения об устройстве загружаются";identity.ForeColor=Theme.Pink;Append(card,identity);
            startupCheck.Height=34;startupCheck.CheckedChanged+=delegate{if(designPreview||renderOnly||startupBinding)return;try{AppStartup.SetEnabled(Application.ExecutablePath,startupCheck.Checked);}catch(Exception ex){MessageBox.Show(this,ex.Message,"Не удалось изменить автозапуск",MessageBoxButtons.OK,MessageBoxIcon.Error);}finally{RefreshStartup();}};RefreshStartup();Append(card,CheckRow(startupCheck,SettingHelp.Get("startup")));
            AddSettingCheck(card,"level_show","Показывать уровень сигнала");
            var folder=Theme.Button("Открыть папку приложения");folder.Click+=delegate{Process.Start(new ProcessStartInfo("explorer.exe","\""+project+"\""){UseShellExecute=true});};Append(card,ButtonRow(folder,"Откроет переносной комплект: приложение, профиль, Firmware и Backup. Эти файлы не являются полным дампом памяти микрофона."));
            factoryReset.Enabled=false;factoryReset.Click+=async delegate{await FactoryReset();};Append(card,ButtonRow(factoryReset,SettingHelp.Get("factory_reset")));Append(card,Hint("Крестик скрывает окно в трей. Для завершения выберите «Выйти» в меню значка.",44));Append(root,card);
        }

        async Task ShowEqualizer()
        {
            if(client==null||settingsBusy||resetBusy)return;if(settingsPending.Count>0)await FlushSettings();if(settingsBusy||resetBusy)return;
            using(var dialog=new EqualizerDialog(latestSettings,latestRanges,latestSupported))if(dialog.ShowDialog(this)==DialogResult.OK)
            {
                settingsBusy=true;customEq.Enabled=false;
                try{var result=await client.Call("set_equalizer",dialog.Values);await AwaitAppliedJob(result);}
                catch(Exception ex){SetError(ex.Message);}finally{settingsBusy=false;if(settingsPending.Count>0)settingsDebounce.Start();}
                await Poll();
            }
        }
        async Task FactoryReset()
        {
            if(client==null||settingsBusy||resetBusy)return;
            if(MessageBox.Show(this,"Отправить команду заводского сброса микрофона? Текущие настройки звука будут сброшены; затем потребуется переподключить USB.","Заводские настройки",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
            resetBusy=true;factoryReset.Enabled=false;settingsDebounce.Stop();settingsPending.Clear();
            try
            {
                var result=await client.Call("factory_reset",new Dictionary<string,object>{{"confirmed",true}});if(!result.ContainsKey("job_id"))throw new InvalidOperationException("Контроллер не подтвердил постановку команды сброса.");
                bool submitted=false;for(int i=0;i<60;i++){await Task.Delay(100);var job=await client.Call("job",new Dictionary<string,object>{{"id",result["job_id"]}});if(job.ContainsKey("done")&&Convert.ToBoolean(job["done"])){if(job.ContainsKey("error")&&job["error"]!=null)throw new InvalidOperationException(Convert.ToString(job["error"]));submitted=job.ContainsKey("status")&&Convert.ToString(job["status"])=="submitted";break;}}
                if(!submitted)throw new InvalidOperationException("Отправка команды сброса не подтверждена.");
                persistentNotice="Команда сброса отправлена. Переподключите USB и подключитесь заново.";message.Text=persistentNotice;await Poll();
            }
            catch(Exception ex){SetError(ex.Message);}finally{resetBusy=false;}
        }

        void BuildLighting()
        {
            var root=Stack(lightingPage);Append(root,Heading("Подсветка кольца"));Append(root,Hint("Штатные цвета и шесть ваших собственных",41));var card=Card();
            var content=new TableLayoutPanel{Dock=DockStyle.Top,Height=220,ColumnCount=2};content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,62));content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,38));var basic=new Panel{Dock=DockStyle.Fill,Padding=new Padding(0,0,18,0)};
            var swatches=new FlowLayoutPanel{Height=58,Dock=DockStyle.Top,WrapContents=false};Color[] colors={Color.FromArgb(255,36,45),Color.FromArgb(255,119,0),Color.FromArgb(255,204,32),Color.FromArgb(53,223,112),Color.FromArgb(32,202,221),Color.FromArgb(55,109,255),Color.FromArgb(172,77,249)};string[] names={"Красный","Оранжевый","Жёлтый","Зелёный","Голубой","Синий","Фиолетовый","Радуга","Пользовательский"};
            for(int i=0;i<9;i++){int mode=i;var button=new ColorButton{ColorValue=i<7?colors[i]:Color.Transparent,Rainbow=i==7,Custom=i==8,AccessibleName=names[i]};button.Size=new Size(31,34);button.Margin=new Padding(0,0,3,0);tips.SetToolTip(button,names[i]);button.Click+=delegate{profile["mode"]=mode;EditProfile();};modes.Add(button);swatches.Controls.Add(button);}
            Append(basic,swatches);Append(basic,SliderRow("Яркость профиля",brightness,brightnessValue,SettingHelp.Get("brightness")));content.Controls.Add(basic,0,0);content.Controls.Add(ring,1,0);Append(card,content);
            custom.Height=520;custom.AutoSize=true;custom.AutoSizeMode=AutoSizeMode.GrowAndShrink;custom.BackColor=Theme.Card;
            var paletteTitle=Theme.Label("Каждому светодиоду — свой цвет",36);InfoTip.Attach(paletteTitle,SettingHelp.Get("led_colors"));Append(custom,paletteTitle);var palette=new TableLayoutPanel{Height=175,Dock=DockStyle.Top,ColumnCount=3,RowCount=2};for(int i=0;i<3;i++)palette.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));palette.RowStyles.Add(new RowStyle(SizeType.Percent,50));palette.RowStyles.Add(new RowStyle(SizeType.Percent,50));
            for(int i=0;i<6;i++)palette.Controls.Add(ColorField(i),i%3,i/3);Append(custom,palette);
            var effectTitle=Theme.Label("Эффект",33);InfoTip.Attach(effectTitle,"Выберите один из девяти эффектов. Описание каждого появляется при наведении на его кнопку.");Append(custom,effectTitle);var effects=new TableLayoutPanel{Dock=DockStyle.Top,Height=145,ColumnCount=3,RowCount=3};for(int i=0;i<3;i++){effects.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));effects.RowStyles.Add(new RowStyle(SizeType.Percent,100f/3));}
            string[] keys={"split","gradient","wave","pulse","chase","comet","twinkle","cycle","heartbeat"},labels={"Статично","Градиент","Волна","Пульсация","Бегущие огни","Комета","Мерцание","Смена цветов","Сердцебиение"};
            for(int i=0;i<keys.Length;i++){string key=keys[i];var button=Theme.Button(labels[i]);button.Dock=DockStyle.Fill;button.Width=120;button.Margin=new Padding(0,0,8,8);button.Click+=delegate{profile["effect"]=key;EditProfile();};tips.SetToolTip(button,EffectHelp(key));button.AccessibleDescription=EffectHelp(key);effectButtons.Add(key,button);effects.Controls.Add(button,i%3,i/3);}Append(custom,effects);Append(custom,SliderRow("Скорость",speed,speedValue,SettingHelp.Get("speed")));Append(card,custom);
            AddSettingSlider(card,"rgb_brightness","Общая яркость кольца",0,100,1);AddSettingCheck(card,"rgb_enabled","Включить подсветку кольца");
            var buttons=new FlowLayoutPanel{Height=53,Dock=DockStyle.Top,WrapContents=false};save.Accent=true;save.Text="Сохранить подсветку";save.Width=210;save.Height=43;reset.Width=130;reset.Height=43;buttons.Controls.Add(save);buttons.Controls.Add(reset);Append(card,buttons);saveStatus.Font=Theme.Font(9);saveStatus.ForeColor=Theme.Muted;Append(card,saveStatus);
            connect.Width=240;connect.Height=42;Append(card,connect);message.ForeColor=Theme.Pink;message.Height=58;Append(card,message);retry.Width=240;retry.Height=42;retry.Visible=false;Append(card,retry);Append(root,card);
            speed.ValueChanged+=delegate{if(!binding){profile["speed"]=speed.Value/100.0;EditProfile();}};brightness.ValueChanged+=delegate{if(!binding){profile["brightness"]=brightness.Value;EditProfile();}};save.Click+=async delegate{await SaveProfile();};reset.Click+=async delegate{await ResetProfile();};connect.Click+=async delegate{await ToggleDevice();};retry.Click+=async delegate{await StartSession();};SyncProfile();
        }
        static string EffectHelp(string key){switch(key){case "split":return "Шесть выбранных цветов без движения.";case "gradient":return "Мягко смешивает цвета соседних светодиодов.";case "wave":return "Плавно перемещает вашу палитру по кольцу.";case "pulse":return "Все шесть цветов вместе плавно загораются и затухают.";case "chase":return "Цветные огни по очереди заполняют кольцо.";case "comet":return "Яркая точка движется по кольцу с затухающим хвостом.";case "twinkle":return "Каждый светодиод независимо плавно мерцает своим цветом.";case "cycle":return "Всё кольцо плавно перебирает шесть выбранных цветов.";default:return "Два мягких импульса и пауза, как биение сердца.";}}
        Control ColorField(int index)
        {
            TextBox hex=ledInputs[index];FlatButton picker=ledPickers[index];string label="Светодиод "+(index+1);hex.AccessibleName=label+" HEX";picker.AccessibleName=label+" — выбрать цвет";
            var field=new Panel{Dock=DockStyle.Fill,Padding=new Padding(0,0,12,8)};var row=new TableLayoutPanel{Dock=DockStyle.Top,Height=44,ColumnCount=2,RowCount=1};row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,39));row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));row.RowStyles.Add(new RowStyle(SizeType.Percent,100));picker.Dock=DockStyle.Fill;picker.Height=36;picker.Margin=new Padding(0,0,6,0);hex.Dock=DockStyle.Fill;hex.BackColor=Theme.Input;hex.ForeColor=Theme.Text;hex.BorderStyle=BorderStyle.FixedSingle;hex.Font=Theme.Font(10);hex.MaxLength=7;row.Controls.Add(picker,0,0);row.Controls.Add(hex,1,0);field.Controls.Add(row);var ledTitle=Theme.Label(label,28);InfoTip.Attach(ledTitle,"Цвет отдельного светодиода. Нажмите цветной квадрат или введите код цвета #RRGGBB.");field.Controls.Add(ledTitle);
            picker.Click+=delegate{using(var dialog=new ColorDialog{FullOpen=true,Color=Theme.Hex(LedColors()[index])})if(dialog.ShowDialog(this)==DialogResult.OK){var palette=LedColors();palette[index]="#"+dialog.Color.R.ToString("X2")+dialog.Color.G.ToString("X2")+dialog.Color.B.ToString("X2");SetLedColors(palette);EditProfile();}};
            hex.TextChanged+=delegate{if(binding)return;string value=hex.Text.Trim().ToUpperInvariant();bool valid=System.Text.RegularExpressions.Regex.IsMatch(value,"^#[0-9A-F]{6}$");hex.ForeColor=valid?Theme.Text:Color.FromArgb(244,118,128);if(valid){var palette=LedColors();palette[index]=value;SetLedColors(palette);EditProfile();}else{save.Enabled=false;previewDebounce.Stop();}};return field;
        }
        string[] LedColors(){object raw;var values=profile.TryGetValue("led_colors",out raw)?raw as IEnumerable:null;if(values!=null){var palette=values.Cast<object>().Select(v=>Convert.ToString(v).ToUpperInvariant()).ToArray();if(palette.Length==6)return palette;}return new[]{Convert.ToString(profile["color_a"]),Convert.ToString(profile["color_a"]),Convert.ToString(profile["color_a"]),Convert.ToString(profile["color_b"]),Convert.ToString(profile["color_b"]),Convert.ToString(profile["color_b"])};}
        void SetLedColors(string[] colors){profile["schema_version"]=2;profile["led_colors"]=colors.ToArray();profile["color_a"]=colors[0];profile["color_b"]=colors[5];}
        void LoadProfile(object value){var incoming=Map(value);profile.Clear();foreach(var pair in incoming)profile[pair.Key]=pair.Value;SetLedColors(LedColors());}
        Dictionary<string,object> CloneProfile(){var snapshot=new Dictionary<string,object>(profile);snapshot["schema_version"]=2;snapshot["led_colors"]=LedColors().ToArray();return snapshot;}
        bool ColorsValid(){return ledInputs.All(input=>System.Text.RegularExpressions.Regex.IsMatch(input.Text,"^#[0-9A-Fa-f]{6}$"));}
        void SyncProfile()
        {
            binding=true;try{int mode=Convert.ToInt32(profile["mode"]);for(int i=0;i<modes.Count;i++){modes[i].Selected=i==mode;modes[i].Invalidate();}custom.Visible=mode==8;var palette=LedColors();for(int i=0;i<6;i++){if(!ledInputs[i].Focused)ledInputs[i].Text=palette[i];ledPickers[i].Swatch=Theme.Hex(palette[i]);ledPickers[i].Invalidate();}
                string effect=Convert.ToString(profile["effect"]);foreach(var pair in effectButtons){pair.Value.Selected=pair.Key==effect;pair.Value.Invalidate();}speed.Value=(int)Math.Round(Convert.ToDouble(profile["speed"])*100);speed.Enabled=effect!="split"&&effect!="gradient";speedValue.Text=Convert.ToDouble(profile["speed"]).ToString("0.##",CultureInfo.GetCultureInfo("ru-RU"))+"×";brightness.Value=Convert.ToInt32(profile["brightness"]);brightnessValue.Text=brightness.Value+" %";ring.Profile=CloneProfile();homeRing.Profile=CloneProfile();ring.Invalidate();homeRing.Invalidate();save.Enabled=client!=null&&ColorsValid();saveStatus.Text=dirty?"Есть несохранённые изменения":"Профиль сохранён на этом ПК";
            }finally{binding=false;}
        }
        void EditProfile(){dirty=true;revision++;SyncProfile();if(!designPreview&&!renderOnly){previewDebounce.Stop();previewDebounce.Start();}}
        void PrepareRenderData()
        {
            if(!designPreview&&!renderOnly)return;binding=true;try{foreach(var pair in editors){pair.Value.Control.Enabled=true;object value=pair.Value.Control is ValueSlider?(object)(pair.Key=="gain"?80:pair.Key=="headphone_volume"?64:0):pair.Value.Control is ComboBox?(object)0:false;pair.Value.Set(value);}meter.HasValue=true;meter.Level=58;normalStatus.Text="Пример интерфейса · без управления устройством";identity.Text="MAONO DM30\nMCU: 1.2.9     DSP: 7.2.0\nПредпросмотр интерфейса";startupCheck.Checked=true;}finally{binding=false;}SyncProfile();
        }

        async Task StartSession()
        {
            if(sessionStarting||closing||IsDisposed||Disposing||designPreview||renderOnly)return;
            sessionStarting=true;connect.Enabled=false;retry.Enabled=false;
            retry.Visible=false;persistentNotice="";message.Text="";connection.Text="Подключение к DM30…";poll.Stop();processingMode=null;settingsReadReady=false;initialModeAligned=false;
            try
            {
                var previous=client;client=null;if(previous!=null)await previous.Shutdown();
                if(closing||IsDisposed||Disposing)return;
                client=new StdioClient(project,python);loaded=false;await Poll();
                if(!closing&&!IsDisposed&&!Disposing){poll.Start();animation.Start();}
            }
            catch(Exception ex){if(!closing&&!IsDisposed&&!Disposing)SetError(ex.Message);}
            finally
            {
                sessionStarting=false;
                if(!IsDisposed&&!Disposing){connect.Enabled=!closing&&client!=null&&liveState!="stopping";retry.Enabled=!closing;}
            }
        }
        void SetError(string text){controlError=text;deviceMeterHasValue=false;message.Text="Не удалось прочитать настройки DM30. Нажмите «Повторить подключение».";tips.SetToolTip(message,text);tips.SetToolTip(connection,text);retry.Visible=true;save.Enabled=false;RefreshAudioPresentation();}
        void RefreshAudioPresentation()
        {
            if(designPreview||renderOnly||voiceEffectsPage==null)return;
            double pcmLevel;bool pcm=AudioInputPresentation.TryLevel(voiceEffectsPage.Snapshot(),out pcmLevel);
            bool control=liveState=="connected"&&string.IsNullOrEmpty(controlError);
            if(control){connection.Text="DM30 подключён · управление активно";connection.ForeColor=Theme.Muted;}
            else if(pcm){connection.Text=liveState=="connecting"&&string.IsNullOrEmpty(controlError)?"Звук работает · подключение управления…":"Звук работает · управление DM30 недоступно";connection.ForeColor=string.IsNullOrEmpty(controlError)?Theme.Muted:Theme.Pink;}
            else{connection.Text=liveState=="stopped"?"Управление остановлено":liveState=="error"||!string.IsNullOrEmpty(controlError)?"Управление DM30 недоступно":"Подключение к DM30…";connection.ForeColor=string.IsNullOrEmpty(controlError)?Theme.Muted:Theme.Pink;}
            meter.Visible=deviceMeterEnabled;meter.HasValue=deviceMeterEnabled&&(pcm||control&&deviceMeterHasValue);
            meter.Level=pcm?pcmLevel:deviceMeterLevel;meterSource=meter.HasValue?(pcm?"pcm_input":"device_level"):"none";
            levelCaption.Text="Уровень микрофона"+(!deviceMeterEnabled?" · показ отключён":meter.HasValue?" · "+Math.Round(meter.Level)+" %":" · нет данных");meter.Invalidate();
        }
        async Task Poll()
        {
            if(pollBusy||client==null||closing)return;pollBusy=true;
            try{var state=await client.Call("state",new Dictionary<string,object>(),5000);UpdateState(state);}
            catch(Exception ex){SetError(ex.Message);}finally{pollBusy=false;}
        }
        static Dictionary<string,object> Map(object value){return value as Dictionary<string,object>??new Dictionary<string,object>();}
        void UpdateState(Dictionary<string,object> state)
        {
            var live=state.ContainsKey("live")?Map(state["live"]):new Dictionary<string,object>();liveState=live.ContainsKey("state")?Convert.ToString(live["state"]):live.ContainsKey("status")?Convert.ToString(live["status"]):"connecting";
            controlError=live.ContainsKey("error")&&live["error"]!=null?Convert.ToString(live["error"]):"";
            string label=liveState=="connected"?"DM30 подключён · управление активно":liveState=="stopped"?"Управление остановлено":liveState=="error"?"Ошибка подключения":"Подключение к DM30…";connection.Text=label;
            connect.Text=liveState=="connected"||liveState=="connecting"?"Остановить управление":"Подключиться к DM30";connect.Enabled=!sessionStarting&&!closing&&client!=null&&liveState!="stopping";
            if(!string.IsNullOrEmpty(controlError)){message.Text="Не удалось прочитать настройки DM30. Нажмите «Повторить подключение».";tips.SetToolTip(message,controlError);retry.Visible=true;}else{message.Text=persistentNotice;retry.Visible=false;}
            if(!loaded&&state.ContainsKey("profile")){LoadProfile(state["profile"]);loaded=true;dirty=!(state.ContainsKey("saved")&&Convert.ToBoolean(state["saved"]));SyncProfile();}
            if(state.ContainsKey("settings"))UpdateSettings(state);
            if(state.ContainsKey("meter")){try{object value=state["meter"];var data=value as Dictionary<string,object>;if(data!=null){deviceMeterEnabled=!data.ContainsKey("enabled")||data["enabled"]==null||Convert.ToBoolean(data["enabled"]);value=data.ContainsKey("percent")?data["percent"]:null;}deviceMeterHasValue=value!=null&&liveState=="connected";if(value!=null)deviceMeterLevel=Convert.ToDouble(value);}catch{deviceMeterHasValue=false;}}
            if(state.ContainsKey("settings_error")&&state["settings_error"]!=null){normalStatus.Text="Настройки DM30 недоступны — повторите подключение.";tips.SetToolTip(normalStatus,Convert.ToString(state["settings_error"]));}
            if(state.ContainsKey("identity")){var data=Map(state["identity"]);identity.Text="MAONO DM30\nMCU: "+(data.ContainsKey("mcu_version")?VersionText(data["mcu_version"]):"—")+"     DSP: "+(data.ContainsKey("dsp_version")?VersionText(data["dsp_version"]):"—")+"\nСерийный номер: "+(data.ContainsKey("serial_number")?Convert.ToString(data["serial_number"]):"—");}
            RefreshAudioPresentation();WriteQaState(state,live);ScheduleHidRecovery();
        }
        void ScheduleHidRecovery()
        {
            if(designPreview||renderOnly||closing||IsDisposed||!IsHandleCreated)return;
            bool available=!sessionStarting&&!hidRecoveryQueued&&!settingsBusy&&!modeBusy&&!resetBusy&&settingsPending.Count==0;
            if(!hidRecovery.Tick(DateTime.UtcNow,liveState=="connected",controlError,available))return;
            hidRecoveryQueued=true;
            // Reuse the owned bridge and its live profile. This starts a fresh
            // HID controller without replaying settings or losing unsaved RGB.
            BeginInvoke((Action)(async delegate{try{if(!closing&&!IsDisposed&&liveState=="error"&&HidRecoveryPolicy.Recoverable(controlError))await ToggleDevice();}finally{hidRecoveryQueued=false;}}));
        }
        void WriteQaState(Dictionary<string,object> state,Dictionary<string,object> live)
        {
            if(string.IsNullOrEmpty(qaStatePath)||designPreview||renderOnly)return;
            try
            {
                string[] ordinary={"gain","headphone_volume","mute","monitor","tone","lighting_linkage","processing_mode","eq_preset","limiter_enabled","limiter_threshold","compressor_enabled","compressor_threshold","noise_enabled","noise_amount","rgb_enabled","rgb_brightness","rgb_mode","level_show"};
                var values=new Dictionary<string,object>();foreach(string key in ordinary)if(latestSettings.ContainsKey(key))values[key]=latestSettings[key];
                var result=new Dictionary<string,object>{{"app","Maono Pro"},{"version","4.1"},{"pid",Process.GetCurrentProcess().Id},{"utc",DateTime.UtcNow.ToString("o")},{"state",liveState},{"settings_ready",settingsReadReady},{"profile",CloneProfile()},{"meter",state.ContainsKey("meter")?state["meter"]:null},{"meter_displayed",meter.HasValue},{"meter_level",meter.HasValue?(object)meter.Level:null},{"meter_source",meterSource},{"ordinary_settings",values},{"supported",latestSupported.ToArray()},{"startup_checked",startupCheck.Checked},{"frames_submitted",live.ContainsKey("frames_submitted")?live["frames_submitted"]:null},{"error",live.ContainsKey("error")?live["error"]:null},{"voice",voiceEffectsPage==null?null:voiceEffectsPage.Snapshot()}};
                var parent=Path.GetDirectoryName(qaStatePath);if(!Directory.Exists(parent))Directory.CreateDirectory(parent);File.WriteAllText(qaStatePath,new JavaScriptSerializer().Serialize(result),new UTF8Encoding(false));
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
        static string VersionText(object value){if(value is string)return (string)value;if(value is IEnumerable)return string.Join(".",((IEnumerable)value).Cast<object>().Select(x=>Convert.ToString(x,CultureInfo.InvariantCulture)).ToArray());return value==null?"—":Convert.ToString(value);}
        static bool EqualizerReady(Dictionary<string,object> values,HashSet<string> supported,Dictionary<string,object> ranges)
        {
            string[] gains={"eq3_100","eq3_1000","eq3_10000","eq7_63","eq7_160","eq7_400","eq7_1000","eq7_2500","eq7_6300","eq7_16000"};
            return gains.All(k=>supported.Contains(k)&&ranges.ContainsKey(k))&&new[]{"eq_mode","eq_custom_enabled"}.All(k=>supported.Contains(k)&&values.ContainsKey(k)&&values[k]!=null);
        }
        void UpdateSettings(Dictionary<string,object> state)
        {
            var values=Map(state["settings"]);var supported=new HashSet<string>();if(state.ContainsKey("supported")&&state["supported"] is IEnumerable)foreach(object x in (IEnumerable)state["supported"])supported.Add(Convert.ToString(x));else foreach(var name in values.Keys)supported.Add(name);
            latestSettings=values;latestSupported=supported;latestRanges=state.ContainsKey("ranges")?Map(state["ranges"]):new Dictionary<string,object>();
            bool settingsReady=state.ContainsKey("settings_ready")&&Convert.ToBoolean(state["settings_ready"]);settingsReadReady=settingsReady&&liveState=="connected";
            processingMode=null;if(settingsReadReady&&values.ContainsKey("processing_mode")&&values["processing_mode"]!=null){int stored=Convert.ToInt32(values["processing_mode"]);if(stored==0||stored==1)processingMode=stored;}
            if(!initialModeAligned&&processingMode.HasValue&&!modeBusy)initialModeAligned=true;
            if(navigation.Count>=2){navigation[0].Enabled=!settingsBusy&&!resetBusy;navigation[1].Enabled=!settingsBusy&&!resetBusy;}
            string[] advancedKeys={"eq_preset","limiter_enabled","limiter_threshold","compressor_enabled","compressor_threshold","noise_enabled","noise_amount"};
            binding=true;try{foreach(var pair in editors){var editor=pair.Value;bool known=values.ContainsKey(pair.Key)&&values[pair.Key]!=null;bool customPreset=pair.Key=="eq_preset"&&values.ContainsKey(pair.Key)&&values[pair.Key]==null&&values.ContainsKey("eq_custom_enabled")&&values["eq_custom_enabled"]!=null&&Convert.ToBoolean(values["eq_custom_enabled"]);bool modeAllows=pair.Key=="tone"?processingMode==0:advancedKeys.Contains(pair.Key)?processingMode==1:true;bool available=settingsReady&&liveState=="connected"&&modeAllows&&supported.Contains(pair.Key)&&(known||customPreset);editor.Control.Enabled=available&&!settingsBusy&&!resetBusy;
                    if(latestRanges.ContainsKey(pair.Key)){var range=Map(latestRanges[pair.Key]);var slider=editor.Control as ValueSlider;if(slider!=null){if(range.ContainsKey("min"))slider.Minimum=Convert.ToInt32(range["min"]);if(range.ContainsKey("max"))slider.Maximum=Convert.ToInt32(range["max"]);if(range.ContainsKey("step"))slider.Step=Math.Max(1,Convert.ToInt32(range["step"]));}}
                    var valueSlider=editor.Control as ValueSlider;var valueChoice=editor.Control as ComboBox;bool editing=(valueSlider!=null&&valueSlider.Capture)||(valueChoice!=null&&valueChoice.DroppedDown);
                    if(available&&!settingsBusy&&!editing&&!settingsPending.ContainsKey(pair.Key)){if(customPreset){if(valueChoice!=null)valueChoice.SelectedIndex=-1;}else editor.Set(values[pair.Key]);}
                    if(pair.Key=="eq_preset"&&editor.ValueLabel!=null)editor.ValueLabel.Text=customPreset?"Эквалайзер · пользовательский":"Эквалайзер";}
                customEq.Enabled=settingsReady&&liveState=="connected"&&processingMode==1&&!settingsBusy&&!resetBusy&&EqualizerReady(values,supported,latestRanges);factoryReset.Enabled=settingsReady&&liveState=="connected"&&!settingsBusy&&!resetBusy&&supported.Contains("factory_reset");
                normalStatus.Text=settingsReady&&values.ContainsKey("gain")&&values["gain"]!=null?"Настройки прочитаны с DM30":liveState=="stopped"?"Подключитесь к DM30, чтобы изменить настройки":"Чтение настроек микрофона…";
                if(values.ContainsKey("level_show")&&values["level_show"]!=null)deviceMeterEnabled=Convert.ToBoolean(values["level_show"]);
                string firmware=values.ContainsKey("mcu_version")?Convert.ToString(values["mcu_version"]):"—",dsp=values.ContainsKey("dsp_version")?Convert.ToString(values["dsp_version"]):"—",sn=values.ContainsKey("serial_number")?Convert.ToString(values["serial_number"]):"—";identity.Text="MAONO DM30\nMCU: "+firmware+"     DSP: "+dsp+"\nСерийный номер: "+sn;
            }finally{binding=false;}
        }
        async Task Preview()
        {
            if(client==null||!ColorsValid()||closing)return;if(previewBusy){previewAgain=true;return;}previewBusy=true;
            try{do{previewAgain=false;var snapshot=CloneProfile();await client.Call("preview",snapshot);}while(previewAgain);}catch(Exception ex){SetError(ex.Message);}finally{previewBusy=false;}
        }
        async Task SaveProfile()
        {
            if(client==null||!ColorsValid())return;int before=revision;save.Enabled=false;
            try{await client.Call("save",CloneProfile());if(before==revision){dirty=false;saveStatus.Text="Профиль сохранён на этом ПК";}}catch(Exception ex){SetError(ex.Message);}finally{save.Enabled=ColorsValid();}
        }
        async Task ResetProfile()
        {
            if(client==null)return;int before=++revision;previewDebounce.Stop();
            try{var result=await client.Call("reset",new Dictionary<string,object>());if(before==revision&&result.ContainsKey("profile")){LoadProfile(result["profile"]);dirty=false;SyncProfile();}}catch(Exception ex){SetError(ex.Message);}
        }
        async Task ToggleDevice()
        {
            if(client==null||sessionStarting||closing)return;connect.Enabled=false;try{bool active=liveState=="connected"||liveState=="connecting";if(!active){persistentNotice="";await client.Call("preview",CloneProfile());}await client.Call(active?"stop":"start",new Dictionary<string,object>());await Poll();}catch(Exception ex){SetError(ex.Message);}finally{connect.Enabled=!sessionStarting&&!closing&&client!=null&&liveState!="stopping";}
        }
        void QueueSetting(string name,object value){if(name=="processing_mode"){var ignored=ChangeProcessingMode(Convert.ToInt32(value));return;}settingsPending[name]=value;settingsDebounce.Stop();settingsDebounce.Start();}
        async Task AwaitAppliedJob(Dictionary<string,object> result)
        {
            if(!result.ContainsKey("job_id"))throw new InvalidOperationException("Контроллер не подтвердил постановку изменения.");
            for(int i=0;i<80;i++){await Task.Delay(100);var job=await client.Call("job",new Dictionary<string,object>{{"id",result["job_id"]}});if(job.ContainsKey("done")&&Convert.ToBoolean(job["done"])){if(job.ContainsKey("error")&&job["error"]!=null)throw new InvalidOperationException(Convert.ToString(job["error"]));if(!job.ContainsKey("status")||Convert.ToString(job["status"])!="applied")throw new InvalidOperationException("Микрофон не подтвердил выбранное значение.");return;}}
            throw new TimeoutException("Микрофон не подтвердил изменение настройки.");
        }
        async Task FlushSettings()
        {
            if(client==null||settingsBusy||settingsPending.Count==0)return;settingsBusy=true;var batch=new Dictionary<string,object>(settingsPending);settingsPending.Clear();
            try{foreach(var pair in batch){var result=await client.Call("set_setting",new Dictionary<string,object>{{"name",pair.Key},{"value",pair.Value}});await AwaitAppliedJob(result);}}
            catch(Exception ex){SetError(ex.Message);}finally{settingsBusy=false;if(settingsPending.Count>0)settingsDebounce.Start();}
            await Poll();
        }
        void OnClosing(object sender,FormClosingEventArgs e){if(exitAllowed||renderOnly)return;e.Cancel=true;if(e.CloseReason==CloseReason.WindowsShutDown||e.CloseReason==CloseReason.TaskManagerClosing){var ignored=ExitApp();}else Hide();}
        async Task ExitApp()
        {
            if(closing)return;
            if(voiceEffectsPage!=null&&!voiceEffectsPage.ShutdownAudio())
            {
                ShowApp();SelectPageView(4);object detail;var snapshot=voiceEffectsPage.Snapshot();
                string reason=snapshot.TryGetValue("global_error",out detail)?Convert.ToString(detail):"Не удалось вернуть прежний системный микрофон.";
                MessageBox.Show(this,"Не удалось безопасно отключить системный микрофон. Maono Pro продолжает передавать звук.\n\n"+reason,"Maono Pro",MessageBoxButtons.OK,MessageBoxIcon.Warning);return;
            }
            closing=true;poll.Stop();animation.Stop();previewDebounce.Stop();settingsDebounce.Stop();if(tray!=null)tray.Visible=false;if(client!=null)await client.Shutdown();exitAllowed=true;Close();if(tray!=null)tray.Dispose();
        }
        public void ShowFromSignal(){if(!IsDisposed&&IsHandleCreated)BeginInvoke((Action)ShowApp);}
        public void ExitFromSignal(){if(!IsDisposed&&IsHandleCreated)BeginInvoke((Action)(async delegate{await ExitApp();}));}
        static object BoundsValue(Rectangle r){return new Dictionary<string,object>{{"x",r.X},{"y",r.Y},{"width",r.Width},{"height",r.Height}};}
        static void CollectLayout(Control parent,List<object> controls,List<object> horizontal,List<object> vertical)
        {
            foreach(Control child in parent.Controls)
            {
                if(!child.Visible)continue;string name=string.IsNullOrEmpty(child.AccessibleName)?child.Text:child.AccessibleName;if(name!=null&&name.Length>90)name=name.Substring(0,90);
                var item=new Dictionary<string,object>{{"type",child.GetType().Name},{"name",name??""},{"bounds",BoundsValue(child.Bounds)},{"parent_type",parent.GetType().Name},{"parent_client",BoundsValue(parent.ClientRectangle)}};controls.Add(item);
                if(child.Right>parent.ClientSize.Width+2||child.Left< -2)horizontal.Add(item);
                if(child.Bottom>parent.ClientSize.Height+2||child.Top< -2)vertical.Add(item);
                CollectLayout(child,controls,horizontal,vertical);
            }
        }
        public void RenderDesign(string directory)
        {
            if(!renderOnly||!designPreview)throw new InvalidOperationException("Render mode was not enabled.");
            if(!Path.IsPathRooted(directory))throw new ArgumentException("An absolute output folder is required.");
            directory=Path.GetFullPath(directory);Directory.CreateDirectory(directory);ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;Location=new Point(-32000,-32000);Opacity=0;
            PrepareRenderData();connection.Text="Предпросмотр интерфейса · микрофон не изменяется";connect.Enabled=false;save.Enabled=false;reset.Enabled=false;startupCheck.Enabled=false;
            var results=new List<object>();string[] names={"microphone","advanced","lighting","application","voice"};Panel[] allPages={microphonePage,advancedPage,lightingPage,applicationPage,voicePage};
            try
            {
                Show();Application.DoEvents();
                foreach(Size viewport in new[]{new Size(1120,790),new Size(1024,760),new Size(950,680),new Size(2560,1080)})
                {
                    ClientSize=viewport;PerformLayout();Application.DoEvents();
                    for(int i=0;i<navigation.Count;i++)
                    {
                        navigation[i].PerformClick();allPages[i].AutoScrollPosition=Point.Empty;PerformLayout();allPages[i].PerformLayout();Application.DoEvents();
                        string stem=names[i]+"-"+viewport.Width+"x"+viewport.Height,windowPath=Path.Combine(directory,stem+"-viewport.png");
                        using(var bitmap=new Bitmap(Width,Height)){DrawToBitmap(bitmap,new Rectangle(Point.Empty,Size));bitmap.Save(windowPath,System.Drawing.Imaging.ImageFormat.Png);}
                        var controls=new List<object>();var horizontal=new List<object>();var vertical=new List<object>();CollectLayout(allPages[i],controls,horizontal,vertical);
                        var card=allPages[i].Controls.OfType<Panel>().FirstOrDefault();string contentPath=null;
                        if(card!=null&&card.Width>0&&card.Height>0){contentPath=Path.Combine(directory,stem+"-full-content.png");using(var bitmap=new Bitmap(card.Width,card.Height)){card.DrawToBitmap(bitmap,new Rectangle(Point.Empty,card.Size));bitmap.Save(contentPath,System.Drawing.Imaging.ImageFormat.Png);}}
                        results.Add(new Dictionary<string,object>{{"page",names[i]},{"client_width",ClientSize.Width},{"client_height",ClientSize.Height},{"viewport_png",windowPath},{"full_content_png",contentPath},{"content_size",card==null?null:BoundsValue(card.ClientRectangle)},{"horizontal_overflow",horizontal},{"vertical_clipping",vertical},{"vertical_scroll_allowed",true},{"controls",controls}});
                    }
                }
                var report=new Dictionary<string,object>{{"app_name","Maono Pro"},{"scope","App-owned WinForms design rendering; no device controller, registry or tray"},{"device_io",false},{"child_spawned",false},{"registry_access",false},{"tray_created",false},{"results",results}};
                File.WriteAllText(Path.Combine(directory,"layout.json"),new JavaScriptSerializer().Serialize(report),new UTF8Encoding(false));
            }
            finally{poll.Stop();animation.Stop();previewDebounce.Stop();settingsDebounce.Stop();exitAllowed=true;Close();Dispose();}
        }
    }

    internal static class Program
    {
        static string ResolvePython(string project)
        {
            string configured=null,config=Path.Combine(project,"desktop","appsettings.json");
            if(File.Exists(config))
            {
                var settings=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(config,Encoding.UTF8));
                if(settings==null)throw new InvalidDataException("Некорректный файл настроек приложения.");
                if(settings.ContainsKey("python"))
                {
                    configured=settings["python"] as string;
                    if(string.IsNullOrWhiteSpace(configured))throw new InvalidDataException("В настройках нужен непустой путь python.");
                    configured=Path.GetFullPath(Path.IsPathRooted(configured)?configured:Path.Combine(project,configured));
                    if(!File.Exists(configured))throw new FileNotFoundException("Не найден Python-контроллер по пути из настроек.",configured);
                    return configured;
                }
            }
            string bundled=Path.Combine(project,"runtime","python.exe");
            if(File.Exists(bundled))return bundled;
            throw new FileNotFoundException("Не настроен Python-контроллер. Соберите приложение через scripts/build.ps1 -PythonPath с путём к своему Python или задайте desktop/appsettings.json.");
        }
        static string FindProject(){var folder=new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);for(int i=0;folder!=null&&i<6;i++,folder=folder.Parent)if(File.Exists(Path.Combine(folder.FullName,"host","device_stdio.py")))return folder.FullName;throw new DirectoryNotFoundException("Рядом с приложением не найден контроллер DM30.");}
        [STAThread] public static int Main(string[] args)
        {
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            if(args.Contains("--exit")){try{using(var signal=EventWaitHandle.OpenExisting("Local\\MaonoProExit"))signal.Set();return 0;}catch(WaitHandleCannotBeOpenedException){return 1;}}
            int renderIndex=Array.IndexOf(args,"--render-design");
            if(renderIndex>=0)
            {
                try{if(renderIndex+1>=args.Length)throw new ArgumentException("--render-design requires an absolute output folder.");using(var form=new MainForm(FindProject(),"",false,true,true))form.RenderDesign(args[renderIndex+1]);return 0;}
                catch(Exception ex){try{string error=renderIndex+1<args.Length?Path.Combine(args[renderIndex+1],"render-error.txt"):null;if(error!=null&&Path.IsPathRooted(error)){Directory.CreateDirectory(Path.GetDirectoryName(error));File.WriteAllText(error,ex.ToString(),new UTF8Encoding(false));}}catch{}return 2;}
            }
            int qaIndex=Array.IndexOf(args,"--qa-state");string qaOutput=qaIndex>=0&&qaIndex+1<args.Length?args[qaIndex+1]:null;if(qaIndex>=0&&(qaOutput==null||!Path.IsPathRooted(qaOutput)))return 2;
            bool background=args.Contains("--tray"),preview=args.Contains("--design-preview"),created;string suffix=preview?"Preview":"";using(var mutex=new Mutex(true,"Local\\ZzzverDM30Application"+suffix,out created))using(var show=new EventWaitHandle(false,EventResetMode.AutoReset,"Local\\ZzzverDM30Show"+suffix))using(var quit=new EventWaitHandle(false,EventResetMode.AutoReset,"Local\\MaonoProExit"+suffix))
            {
                if(!created){if(!background)show.Set();return 0;}
                try{string project=FindProject();string python=ResolvePython(project);
                    var form=new MainForm(project,python,background,preview,false,qaOutput);var registration=ThreadPool.RegisterWaitForSingleObject(show,delegate{form.ShowFromSignal();},null,Timeout.Infinite,false);var exitRegistration=ThreadPool.RegisterWaitForSingleObject(quit,delegate{form.ExitFromSignal();},null,Timeout.Infinite,false);Application.Run(form);registration.Unregister(null);exitRegistration.Unregister(null);return 0;
                }catch(Exception ex){MessageBox.Show(ex.Message,"Maono Pro",MessageBoxButtons.OK,MessageBoxIcon.Error);return 2;}
                finally{mutex.ReleaseMutex();}
            }
        }
    }
}
