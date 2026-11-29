using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    // No device APIs. The capture callback only copies bounded PCM queues.
    // One background pump owns each child process and its binary pipe protocol.
    internal sealed class NeuralVoiceBridge : IDisposable
    {
        const int Rate=48000, Block=960, Capacity=Block*8;
        readonly object gate=new object();
        readonly string configPath;
        readonly bool preview;
        readonly PcmRing input=new PcmRing(Capacity),output=new PcmRing(Capacity);
        readonly float[] wetBlock=new float[Block];
        readonly List<Session> recordings=new List<Session>();
        // Retired streams remain owned until their pump closes them. A rapid
        // sequence of preset changes must not hide a child from Dispose().
        readonly List<Session> sessions=new List<Session>();
        Session current;
        int generation;
        bool disposed,streaming;
        string state="off",error="",selectedPreset="Anime";
        long sent,received,underruns;
        float blend,smoothGain=1;

        sealed class Session
        {
            public readonly int Generation;
            public readonly string Preset;
            public readonly AutoResetEvent Wake=new AutoResetEvent(false);
            public volatile bool Stop,Ready;
            public bool Closed;
            public string Failure;
            public Process Child;
            public Thread PumpThread;
            public long DeadlineTicks;
            public Session(int generation):this(generation,"Anime"){}
            public Session(int generation,string preset){Generation=generation;Preset=preset;}
        }
        internal sealed class PcmRing
        {
            readonly float[] samples;int head,count;
            public PcmRing(int capacity){samples=new float[capacity];}
            public int Count{get{return count;}}
            public int Space{get{return samples.Length-count;}}
            public void Clear(){head=count=0;}
            public bool Write(float[] source,int length)
            {
                if(length<0||length>source.Length||length>Space)return false;
                int at=(head+count)%samples.Length,first=Math.Min(length,samples.Length-at);
                Buffer.BlockCopy(source,0,samples,at*4,first*4);
                if(first<length)Buffer.BlockCopy(source,first*4,samples,0,(length-first)*4);
                count+=length;return true;
            }
            public bool Read(float[] destination,int length)
            {
                if(length<0||length>destination.Length||length>count)return false;
                int first=Math.Min(length,samples.Length-head);
                Buffer.BlockCopy(samples,head*4,destination,0,first*4);
                if(first<length)Buffer.BlockCopy(samples,0,destination,first*4,(length-first)*4);
                head=(head+length)%samples.Length;count-=length;return true;
            }
        }
        public NeuralVoiceBridge(string projectPath,bool designPreview=false)
        {configPath=Path.Combine(Path.GetFullPath(projectPath),"profiles","neural-tyan.json");preview=designPreview;}
        static string ValidatePreset(string key)
        {
            switch(key){case "Anime":case "Ghost":case "Telephone":case "Tokina":case "Sensei":case "Female":return key;default:throw new ArgumentException("Неизвестный голос.","key");}
        }
        internal static string PresetName(string key)
        {
            switch(ValidatePreset(key)){case "Ghost":return "Призрак";case "Telephone":return "Рация";case "Tokina":return "Токина Сигурэ AI";case "Sensei":return "Сэнсэй AI";case "Female":return "Косноязычная AI";default:return "Цукуёми-тян AI";}
        }
        internal static string PresetArguments(string key)
        {
            key=ValidatePreset(key);
            // Preserve the exact legacy launch command for Tsukuyomi.
            return key=="Anime"?"":" --preset "+key;
        }
        internal static int RecordingTailBlocks(string key)
        {
            switch(ValidatePreset(key)){case "Ghost":return 130;case "Telephone":return 40;default:return 3;}
        }
        public void SelectPreset(string key)
        {
            key=ValidatePreset(key);
            lock(gate)
            {
                if(disposed||selectedPreset==key)return;
                selectedPreset=key;
                var previous=current;current=null;generation++;
                if(previous!=null){previous.Stop=true;if(!previous.Closed)previous.Wake.Set();}
                foreach(var job in recordings)if(!job.Closed){job.Stop=true;job.Wake.Set();}
                input.Clear();output.Clear();streaming=false;blend=0;
                error="";state="off";sent=received=underruns=0;
            }
        }
        public string Status
        {
            get{lock(gate){string name=PresetName(selectedPreset);bool neural=selectedPreset!="Ghost"&&selectedPreset!="Telephone";switch(state){case "loading":return name+" · загружаем "+(neural?"модель":"эффект")+", пока обычный голос";case "buffering":return name+" · готовим поток, пока обычный голос";case "ready":return name+" · "+(neural?"нейросетевая обработка":"обработка звука");case "failed":return name+" недоступен · обычный голос. "+error;default:return name+" выключен";}}}
        }
        public bool Failed{get{lock(gate)return state=="failed";}}
        public void SetEnabled(bool enabled)
        {
            Session previous=null,next=null;
            lock(gate)
            {
                if(disposed||preview)return;
                if(enabled&&current!=null&&!current.Stop)return;
                previous=current;current=null;generation++;input.Clear();output.Clear();streaming=false;blend=0;
                if(previous!=null){previous.Stop=true;if(!previous.Closed)previous.Wake.Set();}
                error="";state=enabled?"loading":"off";
                if(enabled){next=new Session(generation,selectedPreset);sessions.Add(next);current=next;sent=received=underruns=0;}
            }
            if(next!=null)
            {
                var session=next;
                var pump=new Thread(()=>Pump(session)){IsBackground=true,Name="Maono Pro AI pipe"};
                var watchdog=new Thread(()=>Watch(session)){IsBackground=true,Name="Maono Pro AI watchdog"};
                lock(gate)
                {
                    if(disposed||session.Stop){session.Closed=true;session.Wake.Dispose();sessions.Remove(session);return;}
                    session.PumpThread=pump;
                    Interlocked.Exchange(ref session.DeadlineTicks,Stopwatch.GetTimestamp()+10*Stopwatch.Frequency);
                    watchdog.Start();pump.Start();
                }
            }
        }
        void Fail(Session session,string reason)
        {
            lock(gate){if(session.Closed)return;session.Failure=reason;if(current==session){state="failed";error=reason;input.Clear();output.Clear();streaming=false;}session.Stop=true;session.Wake.Set();}
        }
        public void Process(float[] source,float[] target,int count,float gain)
        {
            if(count<=0||count>Block)return;
            Session session;bool has=false;
            lock(gate)
            {
                session=current;
                if(session==null||session.Stop||!session.Ready)return;
                if(!input.Write(source,count)){Fail(session,"Очередь обработки переполнена.");return;}
                if(!streaming&&output.Count>=Block*2)streaming=true;
                if(streaming)
                {
                    has=output.Read(wetBlock,count);
                    if(!has){underruns++;streaming=false;state="buffering";}
                    else state="ready";
                }
                session.Wake.Set();
            }
            if(!has){blend=0;return;}
            const float smoothing=0.00260078f; // 8 ms at 48 kHz
            lock(gate)
            {
                if(current!=session||session.Stop)return;
                for(int i=0;i<count;i++)
                {
                    blend+=smoothing*(1-blend);smoothGain+=smoothing*(gain-smoothGain);
                    float wet=wetBlock[i]*smoothGain;
                    if(float.IsNaN(wet)||float.IsInfinity(wet))wet=0;
                    double absolute=Math.Abs(wet);
                    if(absolute>.90)wet=(float)(Math.Sign(wet)*(.90+.10*Math.Tanh((absolute-.90)/.10)));
                    target[i]=Math.Max(-1,Math.Min(1,target[i]+blend*(wet-target[i])));
                }
            }
        }
        static string Arg(string text)
        {
            if(text.IndexOf('"')>=0||text.IndexOf('\r')>=0||text.IndexOf('\n')>=0)throw new InvalidDataException("Некорректный путь AI.");
            return "\""+text+"\"";
        }
        static string RequiredPath(Dictionary<string,object> data,string key)
        {
            object value;if(!data.TryGetValue(key,out value)||!(value is string)||!Path.IsPathRooted((string)value)||!File.Exists((string)value))throw new FileNotFoundException("Не найден компонент AI: "+key);
            return Path.GetFullPath((string)value);
        }
        static void ReadExact(Stream stream,byte[] buffer,int count)
        {int at=0;while(at<count){int got=stream.Read(buffer,at,count-at);if(got==0)throw new EndOfStreamException("AI завершил поток.");at+=got;}}
        Process StartWorker(Session session)
        {
            if(!File.Exists(configPath)||new FileInfo(configPath).Length>8192)throw new InvalidDataException("Не найден профиль нейросетевой модели.");
            var data=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(configPath,Encoding.UTF8));
            string python=RequiredPath(data,"python_path"),worker=RequiredPath(data,"worker_path");RequiredPath(data,"plugin_path");RequiredPath(data,"model_path");
            if(session.Stop)throw new OperationCanceledException();
            var child=new Process{StartInfo=new ProcessStartInfo{FileName=python,Arguments="-X utf8 -u "+Arg(worker)+" --config "+Arg(configPath)+PresetArguments(session.Preset),WorkingDirectory=Path.GetDirectoryName(worker),UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true}};
            session.Child=child;child.ErrorDataReceived+=delegate{};
            if(!child.Start())throw new IOException("Не удалось запустить AI.");child.BeginErrorReadLine();
            if(session.Stop)throw new OperationCanceledException();
            var header=new byte[16];ReadExact(child.StandardOutput.BaseStream,header,header.Length);
            if(Encoding.ASCII.GetString(header,0,4)!="MPTN"||BitConverter.ToUInt32(header,4)!=1||BitConverter.ToUInt32(header,8)!=Rate||BitConverter.ToUInt32(header,12)!=Block)throw new InvalidDataException("Неподдерживаемый формат AI-потока.");
            Interlocked.Exchange(ref session.DeadlineTicks,0);session.Ready=true;return child;
        }
        static void Exchange(Session session,Stream reader,Stream writer,float[] work,byte[] pcm,byte[] size)
        {
            if(session.Stop)throw new OperationCanceledException();
            Buffer.BlockCopy(work,0,pcm,0,pcm.Length);Interlocked.Exchange(ref session.DeadlineTicks,Stopwatch.GetTimestamp()+Stopwatch.Frequency);
            byte[] blockSize=BitConverter.GetBytes((uint)Block);writer.Write(blockSize,0,4);writer.Write(pcm,0,pcm.Length);writer.Flush();
            ReadExact(reader,size,4);if(BitConverter.ToUInt32(size,0)!=Block)throw new InvalidDataException("Повреждённый блок AI.");
            ReadExact(reader,pcm,pcm.Length);Buffer.BlockCopy(pcm,0,work,0,pcm.Length);
            for(int i=0;i<Block;i++)if(float.IsNaN(work[i])||float.IsInfinity(work[i])||Math.Abs(work[i])>8)throw new InvalidDataException("Некорректный уровень AI.");
            Interlocked.Exchange(ref session.DeadlineTicks,0);
        }
        void Release(Session session)
        {
            session.Stop=true;var child=session.Child;
            if(child!=null){try{child.StandardInput.Close();}catch{}try{if(!child.WaitForExit(250)){child.Kill();child.WaitForExit(500);}}catch{}child.Dispose();}
            lock(gate){session.Closed=true;session.Wake.Dispose();recordings.Remove(session);sessions.Remove(session);}
        }
        void Pump(Session session)
        {
            try
            {
                var child=StartWorker(session);
                var reader=child.StandardOutput.BaseStream;var writer=child.StandardInput.BaseStream;
                lock(gate){if(current!=session||session.Stop)return;state="buffering";}
                var pcm=new byte[Block*4];var size=new byte[4];var work=new float[Block];
                while(!session.Stop)
                {
                    bool available;lock(gate){available=current==session&&input.Read(work,Block);}
                    if(!available){session.Wake.WaitOne(50);continue;}
                    Exchange(session,reader,writer,work,pcm,size);
                    lock(gate){if(current!=session||session.Stop)break;sent++;if(!output.Write(work,Block)){Fail(session,"Выходная очередь AI переполнена.");break;}received++;}
                }
            }
            catch(Exception exception){if(!session.Stop)Fail(session,exception is FileNotFoundException||exception is InvalidDataException?exception.Message:"Ошибка нейросетевого процесса.");}
            finally{Release(session);}
        }
        public void CancelRecordings()
        {lock(gate)foreach(var session in recordings)if(!session.Closed){session.Stop=true;session.Wake.Set();}}
        public void RenderRecordingAsync(float[] samples,float gain,Action<float[],string> completed)
        {
            if(samples==null||samples.Length==0||samples.Length>Rate*30)throw new ArgumentException("Нужна запись до 30 секунд.");
            var raw=(float[])samples.Clone();Session session;
            lock(gate){if(disposed)throw new ObjectDisposedException("NeuralVoiceBridge");if(recordings.Count!=0)throw new InvalidOperationException("Дождитесь обработки записи.");session=new Session(-1,selectedPreset);recordings.Add(session);sessions.Add(session);}
            Interlocked.Exchange(ref session.DeadlineTicks,Stopwatch.GetTimestamp()+10*Stopwatch.Frequency);
            session.PumpThread=new Thread(delegate()
            {
                float[] result=null;string failure=null;
                try
                {
                    var child=StartWorker(session);int blocks=(raw.Length+Block-1)/Block+RecordingTailBlocks(session.Preset);result=new float[blocks*Block];var work=new float[Block];var pcm=new byte[Block*4];var size=new byte[4];
                    for(int block=0;block<blocks;block++)
                    {
                        for(int i=0;i<Block;i++){int at=block*Block+i;work[i]=at<raw.Length?raw[at]:1e-7f;}
                        Exchange(session,child.StandardOutput.BaseStream,child.StandardInput.BaseStream,work,pcm,size);
                        for(int i=0;i<Block;i++){double value=work[i]*gain,absolute=Math.Abs(value);if(absolute>.90)value=Math.Sign(value)*(.90+.10*Math.Tanh((absolute-.90)/.10));result[block*Block+i]=(float)Math.Max(-1,Math.Min(1,value));}
                    }
                }
                catch(Exception exception){failure=session.Failure??(exception is FileNotFoundException||exception is InvalidDataException?exception.Message:"Не удалось обработать запись AI.");result=null;}
                finally{Release(session);}
                completed(result,failure);
            }){IsBackground=true,Name="Maono Pro AI recording"};
            lock(gate)
            {
                if(disposed||session.Stop)
                {
                    session.Closed=true;session.Wake.Dispose();recordings.Remove(session);sessions.Remove(session);
                    ThreadPool.QueueUserWorkItem(delegate{completed(null,"Обработка записи отменена.");});return;
                }
                new Thread(()=>Watch(session)){IsBackground=true,Name="Maono Pro AI recording watchdog"}.Start();session.PumpThread.Start();
            }
        }
        void Watch(Session session)
        {
            while(!session.Stop)
            {
                long deadline=Interlocked.Read(ref session.DeadlineTicks);
                if(deadline!=0&&Stopwatch.GetTimestamp()>deadline){Fail(session,session.Ready?"AI перестал отвечать.":"Модель не загрузилась за 10 секунд.");break;}
                Thread.Sleep(50);
            }
            // Only the exact process object created for this session is terminated.
            var child=session.Child;if(child!=null)try{if(!child.HasExited)child.Kill();}catch{}
        }
        public Dictionary<string,object> Snapshot()
        {lock(gate)return new Dictionary<string,object>{{"state",state},{"error",error},{"preset",selectedPreset},{"generation",generation},{"input_samples",input.Count},{"output_samples",output.Count},{"queue_capacity_samples",Capacity},{"sent_blocks",sent},{"received_blocks",received},{"underruns",underruns},{"fixed_strength",100}};}
        public void Dispose()
        {
            Session[] jobs;
            lock(gate)
            {
                if(disposed)return;disposed=true;current=null;generation++;
                jobs=sessions.ToArray();
                foreach(var job in jobs)if(!job.Closed){job.Stop=true;job.Wake.Set();}
                input.Clear();output.Clear();streaming=false;blend=0;state="off";
            }
            // Only application teardown waits; Process() and preset changes never join.
            foreach(var job in jobs)if(job.PumpThread!=null&&job.PumpThread!=Thread.CurrentThread)
            {
                // A cancelled recording can still be between allocating its
                // thread and the start gate; that caller will retire it there.
                if((job.PumpThread.ThreadState&System.Threading.ThreadState.Unstarted)!=0)continue;
                if(!job.PumpThread.Join(1500)){var child=job.Child;if(child!=null)try{if(!child.HasExited)child.Kill();}catch{}job.PumpThread.Join(500);}
            }
        }
    }
}
