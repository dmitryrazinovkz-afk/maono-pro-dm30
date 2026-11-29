using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ZzzverDM30
{
    // Software audio; the explicit system mode delegates capture-default ownership.
    internal sealed class VoicePanel : UserControl
    {
        readonly string profileFile;
        readonly bool designPreview;
        readonly object processorGate=new object();
        readonly VoiceEffects processor=new VoiceEffects(48000);
        readonly VoiceAudio routeAudio=new VoiceAudio(), testAudio=new VoiceAudio();
        readonly NeuralVoiceBridge neural;
        readonly ThinScrollPanel viewport=new ThinScrollPanel();
        readonly Panel content=new Panel();
        readonly ComboBox input=Choice("Микрофон"), output=Choice("Виртуальный выход"), audition=Choice("Устройство прослушивания");
        readonly Dictionary<VoicePreset,FlatButton> presets=new Dictionary<VoicePreset,FlatButton>();
        readonly ValueSlider strength=new ValueSlider{Minimum=0,Maximum=100,Step=1},volume=new ValueSlider{Minimum=0,Maximum=400,Step=1,AccentColor=Theme.Pink};
        readonly Label strengthValue=Theme.Label("70 %"),volumeValue=Theme.Label("100 %"),status=Theme.Label("Обработка выключена",42),routeHint=Theme.Label("",66),testStatus=Theme.Label("Запись хранится только в памяти до закрытия приложения.",46);
        readonly Label aiReadiness=Theme.Label("AI выключен",34);
        readonly LevelMeter inputMeter=new LevelMeter(),outputMeter=new LevelMeter();
        readonly FlatButton start=Theme.Button("Включить для звонков"),stop=Theme.Button("Остановить"),refresh=Theme.Button("Обновить устройства"),record=Theme.Button("Записать 6 секунд"),listen=Theme.Button("Слушать эффект"),listenRaw=Theme.Button("Слушать оригинал");
        readonly ToolTip tips=new ToolTip{InitialDelay=350,ReshowDelay=100,AutoPopDelay=20000};
        readonly Timer timer=new Timer{Interval=100};
        readonly CheckBox systemMicrophone=new CheckBox{Text="Использовать для всех приложений",Height=34,Dock=DockStyle.Top,AutoSize=false,ForeColor=Theme.Text};
        readonly string projectPath;
        VoiceSystemMicrophone systemController;
        readonly SystemVoiceMode systemMode;
        bool systemRequested,startupModeInitialized,shuttingDown;
        VoicePreset selected=VoicePreset.Normal, recordedPreset=VoicePreset.Normal,configuredPreset=VoicePreset.Normal;
        float[] recorded,rawRecorded;
        Dictionary<string,object> recordingStats=AnalyzeRecording(null);
        bool binding,disposed,recordingPending,auditionPending,aiRenderPending;
        int aiRenderGeneration;
        string inputName="",outputName="",auditionName="",preferenceNotice="";

        public VoicePanel(string projectPath):this(projectPath,false){}
        public VoicePanel(string projectPath,bool preview)
        {
            if(string.IsNullOrWhiteSpace(projectPath))throw new ArgumentException("Не задана папка приложения.");
            this.projectPath=Path.GetFullPath(projectPath);profileFile=Path.Combine(this.projectPath,"profiles","voice.json");designPreview=preview;neural=new NeuralVoiceBridge(this.projectPath,preview);
            systemMode=new SystemVoiceMode(()=>DateTime.UtcNow,PrepareSystemDevices,()=>routeAudio.IsRunning,()=>routeAudio.IsRunning&&routeAudio.State=="routing",StartGlobalRoute,ClaimSystemMicrophone,RestoreSystemMicrophone,StopGlobalRoute,OwnsSystemMicrophone);
            BackColor=Theme.Bg;ForeColor=Theme.Text;Font=Theme.Font(10);Dock=DockStyle.Fill;
            InfoTip.Style(tips);viewport.Dock=DockStyle.Fill;viewport.AutoScroll=true;Controls.Add(viewport);
            content.AutoSize=true;content.AutoSizeMode=AutoSizeMode.GrowAndShrink;content.BackColor=Theme.Bg;viewport.Controls.Add(content);
            Action fit=delegate{int width=Math.Max(1,Math.Min(840,viewport.ClientSize.Width));content.MinimumSize=Size.Empty;content.MaximumSize=new Size(width,0);content.MinimumSize=new Size(width,0);content.Width=width;};viewport.ClientSizeChanged+=delegate{fit();};fit();
            Build();LoadPreferences();RefreshDevices();ApplyParameters();UpdateButtons();
            timer.Tick+=delegate{PollAudio();};HandleCreated+=delegate{if(!designPreview)timer.Start();};
        }

        static ComboBox Choice(string accessibleName){return new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,FlatStyle=FlatStyle.Flat,BackColor=Theme.Input,ForeColor=Theme.Text,Font=Theme.Font(10),AccessibleName=accessibleName,Dock=DockStyle.Top};}
        static Label Note(string text,int height){var l=Theme.Label(text,height);l.ForeColor=Theme.Muted;l.Font=Theme.Font(9);return l;}
        static Label Title(string text,int height){var l=Theme.Label(text,height);l.Font=Theme.Font(18,FontStyle.Bold);return l;}
        static void Append(Panel parent,Control control){parent.Controls.Add(control);control.Dock=DockStyle.Top;control.BringToFront();}
        static Panel Card(){return new RoundedPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Padding=new Padding(24,20,24,20),BackColor=Theme.Card};}
        static Control Space(int height){return new Panel{Height=height};}
        internal static VoicePreset NormalizePreset(VoicePreset preset){return preset==VoicePreset.Radio?VoicePreset.Telephone:preset;}
        internal static bool IsNeuralPreset(VoicePreset preset){return preset==VoicePreset.Anime||preset==VoicePreset.Tokina||preset==VoicePreset.Sensei||preset==VoicePreset.Female;}
        internal static bool UsesWorker(VoicePreset preset){return IsNeuralPreset(preset)||preset==VoicePreset.Ghost||preset==VoicePreset.Telephone;}
        internal static string PresetName(VoicePreset preset){switch(NormalizePreset(preset)){case VoicePreset.Robot:return "Робовойс";case VoicePreset.Vader:return "Дарт Вейдер";case VoicePreset.Anime:return "Цукуёми-тян";case VoicePreset.Ghost:return "Призрак";case VoicePreset.Telephone:return "Рация";case VoicePreset.Tokina:return "Токина Сигурэ";case VoicePreset.Sensei:return "Сэнсэй";case VoicePreset.Female:return "Косноязычная";default:return "Обычный голос";}}
        static string PresetHelp(VoicePreset preset){switch(NormalizePreset(preset)){case VoicePreset.Robot:return "Роботизированный голос: модуляция и программная коррекция тембра. Сила эффекта определяет выраженность обработки.";case VoicePreset.Vader:return "Низкий механический голос в стиле Дарта Вейдера: понижение высоты, тёмный тембр и лёгкая пространственная окраска.";case VoicePreset.Anime:return "Цукуёми-тян AI: локальная нейросетевая смена тембра Beatrice. Тембр задан моделью; регулируется громкость после эффекта. Пока модель загружается или недоступна, в звонке передаётся обычный голос. Кнопка «Слушать эффект» обрабатывает сохранённую тестовую запись отдельно.";case VoicePreset.Tokina:return "Токина Сигурэ AI: отдельный высокий персонажный голос Beatrice. Регулируется громкость после эффекта.";case VoicePreset.Sensei:return "Сэнсэй AI: отдельный низкий нейросетевой тембр Beatrice. Регулируется громкость после эффекта.";case VoicePreset.Female:return "Косноязычная AI: отдельный нейросетевой голос Beatrice. Регулируется громкость после эффекта.";case VoicePreset.Ghost:return "Призрак: несколько голосовых слоёв разной высоты, эхо и реверберация. После фразы остаётся пространственный хвост; характер эффекта фиксирован, регулируется громкость.";case VoicePreset.Telephone:return "Рация: характерная окраска голоса по связи и автоматические «пш» при начале речи и после паузы. Регулируется громкость после эффекта.";default:return "Отключает программное изменение голоса. Ваш исходный звук проходит через приложение в виртуальный микрофон; настройки самого DM30 сохраняются.";}}

        internal static Label CreateAiBadge()
        {
            return new Label{Text="AI",AutoSize=true,Padding=new Padding(3,1,3,1),Margin=Padding.Empty,ForeColor=Theme.Pink,BackColor=Color.Transparent,Font=Theme.Font(8,FontStyle.Bold),TextAlign=ContentAlignment.MiddleCenter,UseMnemonic=false};
        }
        static int BadgeInset(Font font){return Math.Max(3,(int)Math.Ceiling(font.Height*.20));}
        internal static void PlaceAiBadge(Control button,Label badge)
        {
            int inset=BadgeInset(badge.Font);Size size=badge.PreferredSize;
            badge.Location=new Point(Math.Max(0,button.ClientSize.Width-size.Width-inset),inset);
        }
        internal static string AiReadinessText(bool selectedAi,string state,bool routing,bool recording,bool rendering)
        {
            if(!selectedAi)return "AI выключен";
            if(rendering)return "AI обрабатывает тестовую запись…";
            if(state=="failed")return routing||recording?"AI недоступен · передаётся обычный голос":"AI недоступен · выбери другой голос";
            if(state=="loading")return routing||recording?"AI загружается · пока обычный голос":"AI загружается…";
            if(state=="ready")return routing?"AI включён · голос обрабатывается":recording?"AI включён · идёт тестовая запись":"AI готов · можно записать тест или включить передачу";
            if(state=="buffering")return routing||recording?"AI готовит поток · пока обычный голос":"AI готов · можно записать тест или включить передачу";
            return "AI выключен";
        }
        internal static void SetLabelIfChanged(Label label,string text,Color color)
        {
            if(label.Text!=text)label.Text=text;
            if(label.ForeColor!=color)label.ForeColor=color;
        }
        void RefreshAiReadiness(){RefreshAiReadiness(neural.Snapshot());}
        void RefreshAiReadiness(Dictionary<string,object> snapshot)
        {
            string state=Convert.ToString(snapshot["state"]);
            bool selectedAi=UsesWorker(selected);
            string text=AiReadinessText(selectedAi,state,routeAudio.IsRunning,recordingPending,aiRenderPending);
            if(selectedAi&&!IsNeuralPreset(selected))text=text.Replace("AI","Эффект");
            Color color=!selectedAi?Theme.Muted:state=="failed"||aiRenderPending?Theme.Pink:state=="ready"||(state=="buffering"&&!routeAudio.IsRunning&&!recordingPending)?Theme.Lime:Theme.Muted;
            if(aiReadiness.Text!=text){aiReadiness.AccessibleDescription=text;tips.SetToolTip(aiReadiness,text);}
            SetLabelIfChanged(aiReadiness,text,color);
        }

        void Build()
        {
            var heading=Title("Эффекты голоса",46);InfoTip.Attach(heading,"Каждый голос включает собственный программный эквалайзер и эффекты. Аппаратный эквалайзер и усиление DM30 при выборе голоса не перезаписываются.");Append(content,heading);
            Append(content,Note("Выбери голос, проверь запись и передай его в приложение связи.",38));
            var effects=Card();var effectTitle=Theme.Label("Голос",30);effectTitle.Font=Theme.Font(11,FontStyle.Bold);InfoTip.Attach(effectTitle,"Переход между голосами меняет обработку в Maono Pro. «Обычный голос» возвращает исходное звучание. Для передачи нужен включённый аудиопоток.");Append(effects,effectTitle);
            VoicePreset[] choices={VoicePreset.Normal,VoicePreset.Robot,VoicePreset.Vader,VoicePreset.Telephone,VoicePreset.Ghost,VoicePreset.Anime,VoicePreset.Tokina,VoicePreset.Sensei,VoicePreset.Female};
            var grid=new TableLayoutPanel{Height=58,ColumnCount=choices.Length,RowCount=1,Margin=Padding.Empty};for(int i=0;i<choices.Length;i++)grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/choices.Length));grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            for(int i=0;i<choices.Length;i++)
            {
                VoicePreset key=choices[i];var button=Theme.Button(PresetName(key));button.Dock=DockStyle.None;button.Anchor=AnchorStyles.Top|AnchorStyles.Left;button.Margin=new Padding(0,0,7,10);button.AccessibleDescription=PresetHelp(key);tips.SetToolTip(button,PresetHelp(key));button.Click+=delegate{selected=key;ApplyParameters();SavePreferences();};
                if(IsNeuralPreset(key))
                {
                    button.AccessibleName=PresetName(key)+" AI";
                    // Let the actual scaled font determine both dimensions. A
                    // fixed 12-pixel label clipped the glyphs at 125% Windows DPI.
                    var badge=CreateAiBadge();button.Controls.Add(badge);
                    Action place=delegate{PlaceAiBadge(button,badge);};
                    button.Resize+=delegate{place();};badge.SizeChanged+=delegate{place();};
                    badge.Click+=delegate{button.PerformClick();};tips.SetToolTip(badge,PresetHelp(key));place();
                }
                presets.Add(key,button);grid.Controls.Add(button,i,0);
            }
            Action arrangePresets=delegate
            {
                int minimumWidth=140,rowHeight=58;
                foreach(var pair in presets)
                {
                    var button=pair.Value;int nameWidth=TextRenderer.MeasureText(button.Text,button.Font).Width;
                    int minimum=nameWidth+24+button.Margin.Horizontal;
                    if(IsNeuralPreset(pair.Key))
                    {
                        var badge=button.Controls[0];int inset=BadgeInset(badge.Font);
                        // The caption is centred by FlatButton, so reserve the
                        // badge's width on both sides rather than overlap text.
                        minimum=Math.Max(minimum,nameWidth+2*(badge.PreferredSize.Width+inset)+16+button.Margin.Horizontal);
                        rowHeight=Math.Max(rowHeight,badge.PreferredSize.Height+inset*2+button.Margin.Vertical+8);
                    }
                    minimumWidth=Math.Max(minimumWidth,minimum);rowHeight=Math.Max(rowHeight,button.Font.Height+30);
                }
                int columns=Math.Max(1,Math.Min(3,grid.ClientSize.Width/minimumWidth));
                // Append future voices to choices: each takes the next free
                // cell from left to right, then starts the following row.
                int rows=(choices.Length+columns-1)/columns;
                int cellWidth=Math.Max(1,grid.ClientSize.Width/columns);
                bool sameWidths=grid.ColumnStyles.Count==columns&&grid.ColumnStyles.Cast<ColumnStyle>().All(style=>style.SizeType==SizeType.Absolute&&(int)style.Width==cellWidth);
                if(grid.ColumnCount==columns&&grid.RowCount==rows&&grid.Height==rowHeight*rows&&sameWidths)return;
                grid.SuspendLayout();grid.Controls.Clear();grid.ColumnStyles.Clear();grid.RowStyles.Clear();grid.ColumnCount=columns;grid.RowCount=rows;
                for(int c=0;c<columns;c++)grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,cellWidth));for(int r=0;r<rows;r++)grid.RowStyles.Add(new RowStyle(SizeType.Absolute,rowHeight));
                // Fixed button sizes leave rounding remainders in the gutter,
                // rather than stretching the last column's buttons.
                for(int i=0;i<choices.Length;i++){var button=presets[choices[i]];button.Size=new Size(Math.Max(1,cellWidth-button.Margin.Horizontal),Math.Max(1,rowHeight-button.Margin.Vertical));grid.Controls.Add(button,i%columns,i/columns);}grid.Height=rowHeight*rows;grid.ResumeLayout();
            };
            grid.SizeChanged+=delegate{arrangePresets();};foreach(var button in presets.Values)button.FontChanged+=delegate{arrangePresets();};Append(effects,grid);arrangePresets();
            aiReadiness.Font=Theme.Font(9,FontStyle.Bold);aiReadiness.ForeColor=Theme.Muted;aiReadiness.AutoEllipsis=true;aiReadiness.UseMnemonic=false;aiReadiness.AccessibleName="Готовность обработки голоса";
            aiReadiness.FontChanged+=delegate{aiReadiness.Height=Math.Max(34,aiReadiness.Font.Height+10);};Append(effects,aiReadiness);
            Append(effects,Slider("Сила эффекта",strength,strengthValue,"Меньше — мягче изменение голоса; больше — сильнее выбранный характер. Некоторые голоса имеют фиксированный характер обработки: для них доступна громкость после эффекта. У обычного голоса этот регулятор не используется."));
            Append(effects,Slider("Громкость после эффекта",volume,volumeValue,"Регулирует громкость обработанного звука внутри приложения. 100 % — исходная громкость, до 400 % — программное усиление тихого сигнала. Усиление DM30 не меняет; вместе с голосом усиливается фон. Начните со 100 %. Выход ограничен от цифрового перегруза."));
            var meters=new TableLayoutPanel{Height=62,ColumnCount=2,RowCount=1};meters.RowStyles.Add(new RowStyle(SizeType.Percent,100));meters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));meters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));Panel before=new Panel{Dock=DockStyle.Fill,Padding=new Padding(0,0,12,0),Margin=Padding.Empty},after=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};var inTitle=Theme.Label("Вход DM30",25);InfoTip.Attach(inTitle,"Текущий уровень захваченного звука до программного эффекта. Уровень показывается только при записи или передаче.");var outTitle=Theme.Label("После эффекта",25);InfoTip.Attach(outTitle,"Текущий уровень программного выхода. Розовые секции показывают активный сигнал; это не акустический уровень в децибелах.");Append(before,inTitle);Append(before,inputMeter);Append(after,outTitle);Append(after,outputMeter);meters.Controls.Add(before,0,0);meters.Controls.Add(after,1,0);Append(effects,meters);
            Append(content,effects);Append(content,Space(16));
            var devices=Card();Append(devices,Title("Передача в звонки",34));
            string systemHelp="Включает Maono Pro как микрофон Windows по умолчанию для обычных приложений и связи. В них выберите «По умолчанию». Maono Pro должен работать; «Обычный голос» убирает эффект без смены устройства. При отключении или выходе прежний микрофон восстанавливается.";tips.SetToolTip(systemMicrophone,systemHelp);systemMicrophone.AccessibleDescription=systemHelp;Append(devices,systemMicrophone);
            Append(devices,ChoiceRow("Микрофон",input,"Выберите физический DM30. Его существующие настройки и аппаратный эквалайзер формируют вход для программных эффектов."));
            Append(devices,ChoiceRow("Виртуальный выход",output,"Выход виртуального аудиокабеля принимает обработанный звук. В Discord, игре или программе записи выберите парный виртуальный микрофон. Напрямую выбранный DM30 передаёт исходный голос."));
            routeHint.ForeColor=Theme.Muted;routeHint.Font=Theme.Font(9);Append(devices,routeHint);
            var routeButtons=new FlowLayoutPanel{Height=52,WrapContents=false};start.Accent=true;start.Width=220;stop.Width=135;refresh.Width=190;routeButtons.Controls.AddRange(new Control[]{start,stop,refresh});Append(devices,routeButtons);status.ForeColor=Theme.Muted;status.Font=Theme.Font(9);Append(devices,status);
            Append(content,devices);Append(content,Space(16));
            var test=Card();Append(test,Title("Проверка голоса",34));Append(test,ChoiceRow("Прослушать через",audition,"Только явное нажатие «Слушать» воспроизводит короткую запись через выбранное устройство. Непрерывное прослушивание через колонки не включается. Прямой мониторинг в разъёме DM30 находится до программных эффектов."));
            var testButtons=new FlowLayoutPanel{Height=52,WrapContents=false};record.Width=190;listen.Width=175;listenRaw.Width=175;record.Accent=true;testButtons.Controls.AddRange(new Control[]{record,listen,listenRaw});Append(test,testButtons);testStatus.ForeColor=Theme.Muted;testStatus.Font=Theme.Font(9);Append(test,testStatus);Append(content,test);Append(content,Space(16));
            strength.ValueChanged+=delegate{strengthValue.Text=strength.Value+" %";if(!binding){ApplyParameters();SavePreferences();}};volume.ValueChanged+=delegate{volumeValue.Text=volume.Value+" %";if(!binding){ApplyParameters();SavePreferences();}};
            foreach(var combo in new[]{input,output,audition})combo.SelectedIndexChanged+=delegate{if(!binding){SavePreferences();UpdateButtons();}};
            start.Click+=delegate{StartRoute();};stop.Click+=delegate{StopAudio();};refresh.Click+=delegate{RefreshDevices();};record.Click+=delegate{RecordTest();};listen.Click+=delegate{PlayTest(false);};listenRaw.Click+=delegate{PlayTest(true);};
            systemMicrophone.CheckedChanged+=delegate{if(binding||designPreview||disposed)return;if(systemMicrophone.Checked){systemRequested=true;BeginSystemMode();timer.Start();SavePreferences();}else if(systemMode.Disable(false)){systemRequested=false;SavePreferences();}UpdateButtons();};
        }

        Control ChoiceRow(string label,ComboBox combo,string explanation)
        {
            var row=new Panel{Height=74};var title=Theme.Label(label,28);InfoTip.Attach(title,explanation);combo.AccessibleDescription=explanation;row.Controls.Add(combo);row.Controls.Add(title);return row;
        }
        Control Slider(string text,ValueSlider slider,Label value,string explanation)
        {
            var row=new Panel{Height=78};var title=Theme.Label(text,30);title.Font=Theme.Font(11,FontStyle.Bold);title.Dock=DockStyle.None;title.SetBounds(0,0,Math.Max(100,row.Width-110),30);InfoTip.Attach(title,explanation);value.Dock=DockStyle.None;value.Font=Theme.Font(18);value.TextAlign=ContentAlignment.MiddleRight;value.SetBounds(row.Width-105,0,105,33);if(slider==volume)value.ForeColor=Theme.Pink;slider.Dock=DockStyle.None;slider.SetBounds(0,36,row.Width,28);slider.AccessibleName=text;slider.AccessibleDescription=explanation;row.Controls.AddRange(new Control[]{title,value,slider});row.Resize+=delegate{title.Width=Math.Max(100,row.Width-110);value.Left=row.Width-105;slider.Width=row.Width;};return row;
        }

        internal sealed class DeviceChoice
        {
            public readonly int Id;public readonly string Name;public readonly bool Virtual;
            public DeviceChoice(int id,string name,bool virtualDevice){Id=id;Name=name;Virtual=virtualDevice;}
            public override string ToString(){return Name;}
        }
        static DeviceChoice SelectedDevice(ComboBox combo){return combo.SelectedItem as DeviceChoice;}
        static void Bind(ComboBox combo,IEnumerable<DeviceChoice> list,string saved,Func<DeviceChoice,bool> preferred)
        {
            combo.Items.Clear();foreach(var item in list)combo.Items.Add(item);
            var items=combo.Items.Cast<DeviceChoice>().ToArray();var match=items.FirstOrDefault(x=>string.Equals(x.Name,saved,StringComparison.OrdinalIgnoreCase))??items.FirstOrDefault(preferred)??items.FirstOrDefault();combo.SelectedItem=match;
        }
        static int AuditionPriority(DeviceChoice device)
        {
            if(device.Virtual)return 40;
            string name=device.Name??"";
            if(name.IndexOf("DM30",StringComparison.OrdinalIgnoreCase)>=0)return 30;
            bool digital=new[]{"Digital","SPDIF","S/PDIF","цифров"}.Any(x=>name.IndexOf(x,StringComparison.OrdinalIgnoreCase)>=0);
            bool speaker=name.IndexOf("динамик",StringComparison.OrdinalIgnoreCase)>=0||name.IndexOf("speaker",StringComparison.OrdinalIgnoreCase)>=0;
            if(speaker&&!digital)return name.IndexOf("Realtek",StringComparison.OrdinalIgnoreCase)>=0?0:10;
            return 20;
        }
        internal static DeviceChoice SelectAuditionDevice(IEnumerable<DeviceChoice> choices,string saved)
        {
            var devices=choices.ToArray();
            return devices.FirstOrDefault(x=>string.Equals(x.Name,saved,StringComparison.OrdinalIgnoreCase))??devices.OrderBy(AuditionPriority).FirstOrDefault();
        }
        public void RefreshDevices()
        {
            if(disposed||routeAudio.IsRunning||testAudio.IsRunning)return;
            binding=true;
            try
            {
                if(designPreview)
                {
                    Bind(input,new[]{new DeviceChoice(0,"DM30 USB Microphone",false)},inputName,x=>true);
                    Bind(output,new[]{new DeviceChoice(1,"CABLE Input · пример виртуального выхода",true)},outputName,x=>true);
                    Bind(audition,new[]{new DeviceChoice(2,"Наушники / колонки · пример",false)},auditionName,x=>true);
                }
                else
                {
                    var ins=AudioDevices.Inputs().Select(x=>new DeviceChoice(x.Id,x.Name,x.IsVirtual)).ToArray();var outs=AudioDevices.Outputs().Select(x=>new DeviceChoice(x.Id,x.Name,x.IsVirtual)).ToArray();
                    Bind(input,ins.Where(x=>!x.Virtual),inputName,x=>x.Name.IndexOf("DM30",StringComparison.OrdinalIgnoreCase)>=0);
                    Bind(output,outs.Where(x=>x.Virtual),outputName,x=>true);
                    var preferredAudition=SelectAuditionDevice(outs,auditionName);
                    Bind(audition,outs,auditionName,x=>x==preferredAudition);
                }
                routeHint.Text=output.Items.Count==0?"Виртуальный выход пока не найден. Можно проверить эффекты на короткой записи; для передачи в звонки нужен виртуальный аудиокабель.":"В программе связи выбери парный виртуальный микрофон. Пока звук передаётся через него, Maono Pro должен оставаться запущенным.";
                if(!string.IsNullOrEmpty(preferenceNotice))status.Text=preferenceNotice;
            }
            catch(Exception error){status.Text="Не удалось прочитать аудиоустройства: "+error.Message;status.ForeColor=Theme.Pink;}
            finally{binding=false;UpdateButtons();}
        }
        void ApplyParameters()
        {
            selected=NormalizePreset(selected);
            bool external=UsesWorker(selected);
            if(configuredPreset!=selected||!external)CancelAiRendering();configuredPreset=selected;
            lock(processorGate){VoicePreset dsp=external?VoicePreset.Normal:selected;bool returnToNormal=processor.Preset!=dsp&&dsp==VoicePreset.Normal;processor.Preset=dsp;processor.Strength=strength.Value/100f;processor.OutputGain=volume.Value/100f;if(returnToNormal)processor.Reset();}
            if(external)neural.SelectPreset(selected.ToString());neural.SetEnabled(external);
            foreach(var entry in presets){entry.Value.Selected=entry.Key==selected;entry.Value.Invalidate(true);}strength.Enabled=selected!=VoicePreset.Normal&&!external;strengthValue.Text=IsNeuralPreset(selected)?"AI":external?"—":strength.Value+" %";volumeValue.Text=volume.Value+" %";
            RefreshAiReadiness();
        }
        void Process(float[] source,float[] target,int count){float gain;bool external;lock(processorGate){processor.Process(source,target,count);gain=processor.OutputGain;external=UsesWorker(selected);}if(external)neural.Process(source,target,count,gain);}
        void ResetProcessor(){lock(processorGate)processor.Reset();}
        void StartRoute()
        {
            if(systemMode.Active||systemMode.Pending)return;
            if(designPreview||disposed)return;var mic=SelectedDevice(input);var sink=SelectedDevice(output);if(mic==null||mic.Virtual||sink==null||!sink.Virtual)return;
            try{if(!StopEngines())return;ResetProcessor();routeAudio.Start(mic.Id,sink.Id,Process);status.Text="Передача включена · "+PresetName(selected);status.ForeColor=Theme.Muted;}
            catch(Exception error){status.Text="Не удалось включить передачу: "+error.Message;status.ForeColor=Theme.Pink;}
            UpdateButtons();
        }
        void RecordTest()
        {
            if(systemMode.Active||systemMode.Pending)return;
            if(designPreview||disposed)return;var mic=SelectedDevice(input);if(mic==null)return;
            try{if(!StopEngines())return;recorded=null;rawRecorded=null;recordingStats=AnalyzeRecording(null);recordedPreset=selected;ResetProcessor();recordingPending=true;testAudio.StartRecording(mic.Id,Process,6);testStatus.Text="Говори 6 секунд. Идёт запись: "+PresetName(recordedPreset)+"…";testStatus.ForeColor=Theme.Pink;}
            catch(Exception error){recordingPending=false;testStatus.Text="Не удалось записать: "+error.Message;testStatus.ForeColor=Theme.Pink;}
            UpdateButtons();
        }
        void PlayTest(bool original)
        {
            if(systemMode.Active||systemMode.Pending)return;
            if(designPreview||disposed)return;var device=SelectedDevice(audition);if(device==null||rawRecorded==null||rawRecorded.Length==0)return;
            try{if(!StopEngines())return;if(!original&&UsesWorker(selected)){RenderAiRecording(device.Id);return;}float[] samples=original?rawRecorded:RenderSelectedRecording();testAudio.Play(samples,device.Id);auditionPending=true;testStatus.Text=original?"Воспроизводится исходная запись…":"Воспроизводится запись: "+PresetName(recordedPreset)+"…";testStatus.ForeColor=Theme.Muted;}
            catch(Exception error){testStatus.Text="Не удалось воспроизвести: "+error.Message;testStatus.ForeColor=Theme.Pink;}
            UpdateButtons();
        }
        void CancelAiRendering(){aiRenderGeneration++;aiRenderPending=false;neural.CancelRecordings();}
        void RenderAiRecording(int outputId)
        {
            int token=++aiRenderGeneration;VoicePreset renderPreset=selected;aiRenderPending=true;testStatus.Text=PresetName(renderPreset)+" обрабатывает запись…";testStatus.ForeColor=Theme.Pink;UpdateButtons();
            try
            {
                neural.RenderRecordingAsync(rawRecorded,volume.Value/100f,delegate(float[] samples,string error)
                {
                    if(disposed||IsDisposed||!IsHandleCreated)return;
                    try{BeginInvoke((Action)delegate
                    {
                        if(disposed||token!=aiRenderGeneration||selected!=renderPreset)return;aiRenderPending=false;
                        if(error!=null){testStatus.Text=error;testStatus.ForeColor=Theme.Pink;}
                        else try{recorded=samples;recordedPreset=renderPreset;testAudio.Play(samples,outputId);auditionPending=true;testStatus.Text="Воспроизводится запись: "+PresetName(renderPreset)+"…";testStatus.ForeColor=Theme.Muted;}catch(Exception exception){testStatus.Text="Не удалось воспроизвести: "+exception.Message;testStatus.ForeColor=Theme.Pink;}
                        UpdateButtons();
                    });}catch(InvalidOperationException){}
                });
            }
            catch{aiRenderPending=false;UpdateButtons();throw;}
        }
        float[] RenderSelectedRecording()
        {
            if(rawRecorded==null)return null;
            if(UsesWorker(selected))throw new InvalidOperationException("Для выбранного голоса используется отдельная обработка записи.");
            var effect=new VoiceEffects(48000){Preset=selected,Strength=strength.Value/100f,OutputGain=volume.Value/100f};
            var result=new float[rawRecorded.Length];effect.Process(rawRecorded,result,result.Length);recorded=result;recordedPreset=selected;return result;
        }
        public void StopAudio()
        {
            if(disposed)return;
            if(systemMode.Active||systemMode.Pending||systemRequested){if(!systemMode.Disable(false)){UpdateButtons();return;}systemRequested=false;SavePreferences();}
            StopEngines();
        }
        public bool ShutdownAudio()
        {
            if(disposed)return true;shuttingDown=true;
            if(!systemMode.Disable(true)){shuttingDown=false;UpdateButtons();return false;}
            bool stopped=StopEngines();if(!stopped)shuttingDown=false;return stopped;
        }
        public void StartSystemModeOnStartup()
        {
            if(designPreview||disposed||startupModeInitialized)return;startupModeInitialized=true;timer.Start();
            if(systemRequested)BeginSystemMode();
            else if(File.Exists(Path.Combine(projectPath,"profiles","system-microphone.json"))){string error=RestoreSystemMicrophone();if(error!=null){status.Text=error;status.ForeColor=Theme.Pink;return;}}
            UpdateButtons();
        }
        void BeginSystemMode()
        {
            if(systemMode.Active||systemMode.Pending)return;
            var mic=SelectedDevice(input);var sink=SelectedDevice(output);
            bool correctRoute=routeAudio.IsRunning&&mic!=null&&!mic.Virtual&&mic.Name.IndexOf("DM30",StringComparison.OrdinalIgnoreCase)>=0&&OrdinaryCable(sink);
            if(correctRoute||StopEngines())systemMode.Begin();
        }
        VoiceSystemMicrophone SystemController{get{return systemController??(systemController=new VoiceSystemMicrophone(projectPath));}}
        static bool OrdinaryCable(DeviceChoice device){return device!=null&&device.Virtual&&device.Name.IndexOf("CABLE Input",StringComparison.OrdinalIgnoreCase)>=0&&device.Name.IndexOf("16ch",StringComparison.OrdinalIgnoreCase)<0;}
        internal static DeviceChoice SelectSystemInput(IEnumerable<DeviceChoice> devices){return devices.FirstOrDefault(x=>!x.Virtual&&x.Name.IndexOf("DM30",StringComparison.OrdinalIgnoreCase)>=0);}
        internal static DeviceChoice SelectSystemOutput(IEnumerable<DeviceChoice> devices){return devices.FirstOrDefault(OrdinaryCable);}
        bool PrepareSystemDevices()
        {
            if(designPreview||disposed)return false;
            if(!routeAudio.IsRunning&&!testAudio.IsRunning)RefreshDevices();
            var mic=SelectSystemInput(input.Items.Cast<DeviceChoice>());
            var sink=SelectSystemOutput(output.Items.Cast<DeviceChoice>());
            if(mic==null||sink==null)return false;
            binding=true;try{input.SelectedItem=mic;output.SelectedItem=sink;}finally{binding=false;}return true;
        }
        string StartGlobalRoute()
        {
            if(testAudio.IsRunning&&!testAudio.Stop())return "Дождитесь окончания проверки записи.";
            var mic=SelectedDevice(input);var sink=SelectedDevice(output);
            if(mic==null||mic.Virtual||mic.Name.IndexOf("DM30",StringComparison.OrdinalIgnoreCase)<0||!OrdinaryCable(sink))return "Ожидаем DM30 и виртуальный микрофон.";
            try{ResetProcessor();routeAudio.Start(mic.Id,sink.Id,Process);return null;}catch(Exception error){return error.Message;}
        }
        static string SystemResultError(VoiceSystemMicrophoneResult result){return result.Success?null:result.Message+(result.Details!=null&&result.Details.Length>0?" "+string.Join(" ",result.Details):"");}
        string ClaimSystemMicrophone(){return SystemResultError(SystemController.SetForVoiceCable(()=>routeAudio.IsRunning&&routeAudio.State=="routing"));}
        string RestoreSystemMicrophone(){return designPreview?null:SystemResultError(SystemController.Restore());}
        bool OwnsSystemMicrophone(){return !designPreview&&SystemController.Snapshot().OwnsAllDefaults;}
        string StopGlobalRoute(){return routeAudio.Stop()?null:"Поток ещё останавливается.";}
        bool StopEngines()
        {
            CancelAiRendering();
            bool routeStopped=routeAudio.Stop(),testStopped=testAudio.Stop();
            if(testStopped&&recordingPending)CollectRecording();
            if(testStopped&&auditionPending)CompleteAudition();
            if(!routeStopped||!testStopped){status.Text="Завершается остановка аудио. Дождитесь завершения перед новым запуском.";status.ForeColor=Theme.Pink;UpdateButtons();return false;}
            status.Text="Обработка выключена";status.ForeColor=Theme.Muted;inputMeter.HasValue=false;outputMeter.HasValue=false;inputMeter.Invalidate();outputMeter.Invalidate();UpdateButtons();return true;
        }
        void CollectRecording()
        {
            recordingPending=false;recorded=testAudio.RecordedSamples;rawRecorded=testAudio.RawRecordedSamples;recordingStats=AnalyzeRecording(rawRecorded);
            if(!string.IsNullOrEmpty(testAudio.LastError)){testStatus.Text="Запись завершилась с ошибкой: "+testAudio.LastError;testStatus.ForeColor=Theme.Pink;}
            else if((string)recordingStats["quality"]=="silence"){testStatus.Text="В записи тишина. Проверь выбранный микрофон и Mute, затем повтори запись.";testStatus.ForeColor=Theme.Pink;}
            else if((string)recordingStats["quality"]=="quiet"){testStatus.Text="Запись очень тихая. Поднеси микрофон ближе и повтори фразу во время записи.";testStatus.ForeColor=Theme.Pink;}
            else if(recorded!=null&&recorded.Length>0){testStatus.Text="Запись готова. Выбирай разные голоса и сравнивай с оригиналом — повторно говорить не нужно.";testStatus.ForeColor=Theme.Muted;}
            else{testStatus.Text="Запись пуста. Проверь подключение и Mute микрофона.";testStatus.ForeColor=Theme.Pink;}
        }
        void PollAudio()
        {
            if(disposed)return;
            if(!designPreview&&!shuttingDown)systemMode.Tick();
            if(recordingPending&&!testAudio.IsRunning)CollectRecording();
            if(auditionPending&&!testAudio.IsRunning)CompleteAudition();
            var active=routeAudio.IsRunning?routeAudio:testAudio;
            bool has=active.IsRunning;inputMeter.HasValue=has&&active.State!="playing";outputMeter.HasValue=has;inputMeter.Level=MeterPercent(active.InputLevel);outputMeter.Level=MeterPercent(active.OutputLevel);inputMeter.Invalidate();outputMeter.Invalidate();
            // Work out one final message before touching the label. Previously
            // the active global route wrote its caption and then the AI caption
            // on every 100 ms tick, causing two TextChanged/layout passes.
            string statusText="Обработка выключена";Color statusColor=Theme.Muted;
            if(!string.IsNullOrEmpty(systemMode.Error)){statusText=systemMode.Error;statusColor=Theme.Pink;}
            else if(systemMode.Pending){statusText="Подключаем микрофон для всех приложений…";statusColor=Theme.Muted;}
            else if(systemMode.Active){statusText="Для всех приложений · "+PresetName(selected);statusColor=Theme.Muted;}
            else if(!string.IsNullOrEmpty(routeAudio.LastError)){statusText="Передача остановлена: "+routeAudio.LastError;statusColor=Theme.Pink;}
            else if(routeAudio.IsRunning){statusText="Передача включена · "+PresetName(selected);statusColor=Theme.Muted;}
            var neuralState=neural.Snapshot();RefreshAiReadiness(neuralState);
            if(UsesWorker(selected)&&(routeAudio.IsRunning||recordingPending)&&string.IsNullOrEmpty(systemMode.Error)&&!systemMode.Pending&&string.IsNullOrEmpty(routeAudio.LastError))
            {
                statusText=Convert.ToString(neuralState["state"])=="failed"?neural.Status:PresetName(selected)+" · "+aiReadiness.Text;statusColor=aiReadiness.ForeColor;
            }
            SetLabelIfChanged(status,statusText,statusColor);
            if(!recordingPending&&!string.IsNullOrEmpty(testAudio.LastError)){testStatus.Text=testAudio.LastError;testStatus.ForeColor=Theme.Pink;}
            UpdateButtons();
        }
        void UpdateButtons()
        {
            bool global=systemMode.Active||systemMode.Pending;
            bool busy=routeAudio.IsRunning||testAudio.IsRunning||global||aiRenderPending;
            binding=true;try{systemMicrophone.Checked=systemMode.Active;}finally{binding=false;}systemMicrophone.Enabled=!designPreview&&!shuttingDown;
            input.Enabled=!busy;output.Enabled=!busy;audition.Enabled=!busy;refresh.Enabled=!busy&&!designPreview;
            start.Enabled=!designPreview&&!busy&&SelectedDevice(input)!=null&&!SelectedDevice(input).Virtual&&SelectedDevice(output)!=null;
            stop.Enabled=!designPreview&&(busy||systemRequested);record.Enabled=!designPreview&&!busy&&SelectedDevice(input)!=null;
            listen.Enabled=!designPreview&&!busy&&recorded!=null&&recorded.Length>0&&SelectedDevice(audition)!=null;listenRaw.Enabled=!designPreview&&!busy&&rawRecorded!=null&&rawRecorded.Length>0&&SelectedDevice(audition)!=null;
            foreach(var button in presets.Values)button.Enabled=!recordingPending;strength.Enabled=selected!=VoicePreset.Normal&&!UsesWorker(selected)&&!recordingPending&&!aiRenderPending;volume.Enabled=!recordingPending&&!aiRenderPending;
            if(global&&!recordingPending&&!auditionPending&&!aiRenderPending){testStatus.Text="Для проверки короткой записи сначала выключи «Использовать для всех приложений».";testStatus.ForeColor=Theme.Muted;}
        }
        void CompleteAudition()
        {
            auditionPending=false;
            if(string.IsNullOrEmpty(testAudio.LastError)){testStatus.Text="Прослушивание завершено. Можно выбрать другой голос и сравнить ту же запись.";testStatus.ForeColor=Theme.Muted;}
        }
        static double MeterPercent(float peak){return peak<=0||float.IsNaN(peak)||float.IsInfinity(peak)?0:Math.Max(0,Math.Min(100,(20*Math.Log10(peak)+60)/60*100));}
        internal static Dictionary<string,object> AnalyzeRecording(float[] samples)
        {
            double peak=0,energy=0;int count=samples==null?0:samples.Length;
            if(samples!=null)foreach(float value in samples){if(float.IsNaN(value)||float.IsInfinity(value))continue;double absolute=Math.Abs((double)value);peak=Math.Max(peak,absolute);energy+=absolute*absolute;}
            double rms=count>0?Math.Sqrt(energy/count):0;
            string quality=count==0?"empty":peak==0?"silence":peak<0.025||rms<0.001?"quiet":"normal";
            return new Dictionary<string,object>{{"samples",count},{"peak_dbfs",peak>0?(object)(20*Math.Log10(peak)):null},{"rms_dbfs",rms>0?(object)(20*Math.Log10(rms)):null},{"quality",quality}};
        }

        Dictionary<string,object> RadioSnapshot()
        {
            lock(processorGate)return new Dictionary<string,object>{{"openings",processor.RadioOpeningCount},{"closings",processor.RadioClosingCount},{"openings_completed",processor.RadioOpeningCompletedCount},{"closings_completed",processor.RadioClosingCompletedCount},{"quiet_ms",processor.RadioQuietMilliseconds},{"burst_rms_pre_gain",processor.RadioBurstRms},{"speech_open",processor.RadioSpeechOpen},{"detection_rms",processor.RadioDetectionRms},{"noise_floor",processor.RadioNoiseFloor},{"opening_threshold",processor.RadioOpeningThreshold},{"closing_threshold",processor.RadioClosingThreshold}};
        }
        public Dictionary<string,object> Snapshot()
        {
            var mic=SelectedDevice(input);var sink=SelectedDevice(output);var speaker=SelectedDevice(audition);
            return new Dictionary<string,object>{{"preset",selected.ToString()},{"strength",strength.Value},{"volume",volume.Value},{"routing",routeAudio.IsRunning},{"test_active",testAudio.IsRunning},{"recording_pending",recordingPending},{"state",routeAudio.State},{"test_state",testAudio.State},{"input_name",mic==null?null:mic.Name},{"output_name",sink==null?null:sink.Name},{"audition_name",speaker==null?null:speaker.Name},{"input_peak",routeAudio.IsRunning?routeAudio.InputLevel:testAudio.InputLevel},{"output_peak",routeAudio.IsRunning?routeAudio.OutputLevel:testAudio.OutputLevel},{"route_error",routeAudio.LastError},{"test_error",testAudio.LastError},{"status",status.Text},{"test_status",testStatus.Text},{"has_test_recording",recorded!=null&&recorded.Length>0},{"recording",recordingStats},{"audio_autostart",systemRequested},{"system_microphone",systemRequested},{"global_active",systemMode.Active},{"global_pending",systemMode.Pending},{"global_error",systemMode.Error},{"route_blocks",routeAudio.BlocksProcessed},{"route_dropped",routeAudio.DroppedBlocks},{"radio",RadioSnapshot()},{"neural",neural.Snapshot()},{"design_preview",designPreview}};
        }

        void LoadPreferences()
        {
            binding=true;try
            {
                strength.Value=70;volume.Value=100;
                if(designPreview||!File.Exists(profileFile))return;
                byte[] bytes;using(var stream=File.OpenRead(profileFile)){if(stream.Length>4096)throw new InvalidDataException("Файл слишком большой.");using(var reader=new BinaryReader(stream))bytes=reader.ReadBytes((int)stream.Length);}
                var data=ParseVoicePreferences(bytes);selected=(VoicePreset)Enum.Parse(typeof(VoicePreset),(string)data["preset"]);strength.Value=(int)data["strength"];volume.Value=(int)data["volume"];inputName=(string)data["input_name"];outputName=(string)data["output_name"];auditionName=(string)data["audition_name"];systemRequested=(int)data["schema_version"]==2&&(bool)data["system_microphone"];
            }
            catch(Exception error){preferenceNotice="Профиль голоса не загружен: "+error.Message;}
            finally{binding=false;}
        }
        internal static Dictionary<string,object> ParseVoicePreferences(byte[] bytes)
        {
            if(bytes==null||bytes.Length>4096)throw new InvalidDataException("Файл слишком большой.");
            var data=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(new UTF8Encoding(false,true).GetString(bytes));
            var keys=new[]{"schema_version","preset","strength","volume","input_name","output_name","audition_name"};
            if(data==null||keys.Any(k=>!data.ContainsKey(k))||!(data["schema_version"] is int))throw new InvalidDataException("Неизвестный формат профиля.");
            int schema=(int)data["schema_version"];if(schema==1){if(data.Count!=keys.Length)throw new InvalidDataException("Неизвестный формат профиля.");}else if(schema==2){if(data.Count!=keys.Length+1||!data.ContainsKey("system_microphone")||!(data["system_microphone"] is bool))throw new InvalidDataException("Неизвестный формат профиля.");}else throw new InvalidDataException("Неизвестный формат профиля.");
            VoicePreset value;if(!(data["preset"] is string)||!Enum.GetNames(typeof(VoicePreset)).Contains((string)data["preset"])||!Enum.TryParse<VoicePreset>((string)data["preset"],false,out value))throw new InvalidDataException("Неизвестный голос.");
            data["preset"]=NormalizePreset(value).ToString();
            foreach(string key in new[]{"strength","volume"})if(!(data[key] is int))throw new InvalidDataException("Неверное числовое значение.");
            int amount=(int)data["strength"],gain=(int)data["volume"];if(amount<0||amount>100||gain<0||gain>400)throw new InvalidDataException("Регулятор вне диапазона.");
            foreach(string key in new[]{"input_name","output_name","audition_name"})if(!(data[key] is string)||((string)data[key]).Length>256)throw new InvalidDataException("Неверное имя устройства.");
            return data;
        }
        void SavePreferences()
        {
            if(designPreview||binding||disposed)return;
            try
            {
                var mic=SelectedDevice(input);var sink=SelectedDevice(output);var speaker=SelectedDevice(audition);
                if(mic!=null)inputName=mic.Name;if(sink!=null)outputName=sink.Name;if(speaker!=null)auditionName=speaker.Name;
                var data=new Dictionary<string,object>{{"schema_version",2},{"preset",selected.ToString()},{"strength",strength.Value},{"volume",volume.Value},{"input_name",inputName},{"output_name",outputName},{"audition_name",auditionName},{"system_microphone",systemRequested}};
                Directory.CreateDirectory(Path.GetDirectoryName(profileFile));string temp=profileFile+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{File.WriteAllText(temp,new JavaScriptSerializer().Serialize(data),new UTF8Encoding(false));if(File.Exists(profileFile))File.Replace(temp,profileFile,profileFile+".bak");else File.Move(temp,profileFile);}
                finally{if(File.Exists(temp))File.Delete(temp);}
            }
            catch(Exception error){status.Text="Не удалось сохранить профиль голоса: "+error.Message;status.ForeColor=Theme.Pink;}
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing&&!disposed){timer.Stop();timer.Dispose();if(!designPreview&&(systemMode.Active||systemMode.Pending))systemMode.Disable(true);try{routeAudio.Dispose();}finally{testAudio.Dispose();neural.Dispose();tips.Dispose();}disposed=true;}
            base.Dispose(disposing);
        }

        // App-owned render-only checks use this control without creating any audio endpoint.
        internal bool IsDesignPreview{get{return designPreview;}}
        internal int TestPresetCount{get{return presets.Count;}}
        internal int TestContentWidth{get{return content.Width;}}
        internal Control TestContent{get{return content;}}
    }

    // Pure state machine: tests supply fake route/default operations, never devices.
    internal sealed class SystemVoiceMode
    {
        readonly Func<DateTime> now;
        readonly Func<bool> devicesReady,routeBusy,routeReady,ownsDefaults;
        readonly Func<string> start,claim,restore,stop;
        DateTime deadline,nextAttempt,nextOwnership;
        public bool Active{get;private set;}public bool Pending{get;private set;}public string Error{get;private set;}
        public SystemVoiceMode(Func<DateTime> clock,Func<bool> devices,Func<bool> busy,Func<bool> ready,Func<string> startRoute,Func<string> claimDefaults,Func<string> restoreDefaults,Func<string> stopRoute,Func<bool> owned)
        {now=clock;devicesReady=devices;routeBusy=busy;routeReady=ready;start=startRoute;claim=claimDefaults;restore=restoreDefaults;stop=stopRoute;ownsDefaults=owned;}
        public void Begin(){if(Active||Pending)return;Pending=true;Error=null;deadline=now().AddSeconds(25);nextAttempt=now();}
        static string Call(Func<string> action){try{return action();}catch(Exception error){return error.Message;}}
        bool Owned(){try{return ownsDefaults();}catch{return true;}}
        void Fail(string message)
        {
            Pending=false;string error=Call(restore);
            if(error!=null){Error=message+" Не удалось вернуть прежний микрофон: "+error;Active=routeReady()&&Owned();return;}
            Active=false;string stopError=Call(stop);Error=message+(stopError==null?"":" "+stopError);
        }
        public void Tick()
        {
            if(Active){if(!routeReady()){Fail("Передача прервалась.");return;}if(now()>=nextOwnership){nextOwnership=now().AddSeconds(2);if(!Owned())Fail("Микрофон по умолчанию был изменён. Глобальный режим остановлен.");}return;}
            if(!Pending)return;
            if(now()>=deadline){Fail("Не удалось включить микрофон для всех приложений. Проверь подключение DM30 и повтори включение.");return;}
            if(routeReady()){string error=Call(claim);if(error!=null){Fail("Не удалось включить микрофон для всех приложений: "+error);return;}Active=Owned();if(!Active){Fail("Windows не подтвердила выбор микрофона.");return;}Pending=false;Error=null;nextOwnership=now().AddSeconds(2);return;}
            if(routeBusy()||now()<nextAttempt)return;nextAttempt=now().AddSeconds(1);
            try{if(devicesReady()){string error=Call(start);if(error!=null)Error="Ожидаем подключение: "+error;}}catch(Exception error){Error="Ожидаем подключение: "+error.Message;}
        }
        public bool Disable(bool preservePreference)
        {
            string error=Call(restore);if(error!=null){Pending=false;Active=routeReady()&&Owned();Error="Не удалось вернуть прежний микрофон: "+error;return false;}
            Pending=false;Active=false;Error=Call(stop);return Error==null;
        }
    }
}
