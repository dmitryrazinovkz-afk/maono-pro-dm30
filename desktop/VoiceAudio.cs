using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ZzzverDM30
{
    internal sealed class AudioDeviceInfo
    {
        public int Id { get; private set; }
        public string Name { get; private set; }
        public bool IsVirtual { get; private set; }
        public AudioDeviceInfo(int id,string name,bool isVirtual){Id=id;Name=name??"";IsVirtual=isVirtual;}
        public override string ToString(){return Name;}
    }

    internal static class AudioDevices
    {
        public static bool IsVirtualOutputName(string name)
        {
            string n=(name??"").ToLowerInvariant();
            return n.Contains("cable input")||n.Contains("vb-audio")||n.Contains("voicemeeter")||
                n.Contains("virtual audio cable")||n.Contains("maono ai")||n.Contains("maono virtual");
        }
        public static bool IsVirtualInputName(string name)
        {
            string n=(name??"").ToLowerInvariant();
            return n.Contains("cable output")||n.Contains("vb-audio")||n.Contains("voicemeeter")||
                n.Contains("virtual audio cable")||n.Contains("maono ai")||n.Contains("maono virtual");
        }
        public static AudioDeviceInfo[] Inputs(){return new WinMmVoiceDriver().Inputs();}
        public static AudioDeviceInfo[] Outputs(){return new WinMmVoiceDriver().Outputs();}
    }

    // The injectable driver permits lifecycle/queue tests without opening a microphone.
    internal interface IVoiceWaveDriver
    {
        AudioDeviceInfo[] Inputs(); AudioDeviceInfo[] Outputs();
        IntPtr OpenInput(int id,AutoResetEvent signal); IntPtr OpenOutput(int id,AutoResetEvent signal);
        void PrepareInput(IntPtr handle,VoiceWaveBuffer buffer); void AddInput(IntPtr handle,VoiceWaveBuffer buffer);
        void StartInput(IntPtr handle); void ResetInput(IntPtr handle);
        void UnprepareInput(IntPtr handle,VoiceWaveBuffer buffer); void CloseInput(IntPtr handle);
        void PrepareOutput(IntPtr handle,VoiceWaveBuffer buffer); void WriteOutput(IntPtr handle,VoiceWaveBuffer buffer);
        void ResetOutput(IntPtr handle); void UnprepareOutput(IntPtr handle,VoiceWaveBuffer buffer); void CloseOutput(IntPtr handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VoiceWaveHeader
    {
        public IntPtr Data;
        public uint BufferLength,BytesRecorded;
        public IntPtr User;
        public uint Flags,Loops;
        public IntPtr Next,Reserved;
    }

    internal sealed class VoiceWaveBuffer : IDisposable
    {
        public static readonly int HeaderBytes=Marshal.SizeOf(typeof(VoiceWaveHeader));
        public readonly IntPtr Header,Data;
        public readonly int Capacity;
        public bool Prepared,InFlight;
        readonly byte[] bytes;
        bool disposed;
        public VoiceWaveBuffer(int samples)
        {
            if(samples<1||samples>48000)throw new ArgumentOutOfRangeException("samples");
            Capacity=samples;bytes=new byte[samples*2];Data=Marshal.AllocHGlobal(bytes.Length);
            try{Header=Marshal.AllocHGlobal(HeaderBytes);}catch{Marshal.FreeHGlobal(Data);throw;}
            Marshal.StructureToPtr(new VoiceWaveHeader{Data=Data,BufferLength=(uint)bytes.Length},Header,false);
        }
        public VoiceWaveHeader ReadHeader(){return (VoiceWaveHeader)Marshal.PtrToStructure(Header,typeof(VoiceWaveHeader));}
        public bool Done{get{return (ReadHeader().Flags&1)!=0;}}
        public int Read(float[] destination)
        {
            var header=ReadHeader();int count=(int)Math.Min((uint)(Capacity*2),header.BytesRecorded)/2;
            Marshal.Copy(Data,bytes,0,count*2);
            for(int i=0;i<count;i++)destination[i]=(short)(bytes[i*2]|bytes[i*2+1]<<8)/32768f;
            return count;
        }
        public void Write(float[] source,int offset,int count)
        {
            if(count<0||count>Capacity||offset<0||offset>source.Length-count)throw new ArgumentOutOfRangeException("count");
            for(int i=0;i<count;i++)
            {
                float value=source[offset+i];if(float.IsNaN(value)||float.IsInfinity(value))value=0;
                int sample=(int)Math.Round(Math.Max(-1,Math.Min(1,value))*32768);sample=Math.Max(-32768,Math.Min(32767,sample));
                bytes[i*2]=(byte)sample;bytes[i*2+1]=(byte)(sample>>8);
            }
            Marshal.Copy(bytes,0,Data,count*2);var header=ReadHeader();header.BufferLength=(uint)(count*2);header.BytesRecorded=0;
            Marshal.StructureToPtr(header,Header,false);
        }
        public void Dispose(){if(disposed)return;disposed=true;Marshal.FreeHGlobal(Header);Marshal.FreeHGlobal(Data);}
    }

    internal sealed class WinMmVoiceDriver : IVoiceWaveDriver
    {
        const uint CallbackEvent=0x50000;
        [StructLayout(LayoutKind.Sequential,Pack=2)]struct Format
        {public ushort Tag,Channels;public uint Rate,BytesPerSecond;public ushort Align,Bits,Extra;}
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]struct InCaps
        {public ushort Manufacturer,Product;public uint Version;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Name;public uint Formats;public ushort Channels,Reserved;}
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]struct OutCaps
        {public ushort Manufacturer,Product;public uint Version;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string Name;public uint Formats;public ushort Channels,Reserved;public uint Support;}
        [DllImport("winmm.dll")]static extern uint waveInGetNumDevs();
        [DllImport("winmm.dll")]static extern uint waveOutGetNumDevs();
        [DllImport("winmm.dll",CharSet=CharSet.Unicode)]static extern uint waveInGetDevCapsW(UIntPtr id,out InCaps caps,uint size);
        [DllImport("winmm.dll",CharSet=CharSet.Unicode)]static extern uint waveOutGetDevCapsW(UIntPtr id,out OutCaps caps,uint size);
        [DllImport("winmm.dll")]static extern uint waveInOpen(out IntPtr handle,uint id,ref Format format,IntPtr callback,IntPtr instance,uint flags);
        [DllImport("winmm.dll")]static extern uint waveOutOpen(out IntPtr handle,uint id,ref Format format,IntPtr callback,IntPtr instance,uint flags);
        [DllImport("winmm.dll")]static extern uint waveInPrepareHeader(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveInAddBuffer(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveInStart(IntPtr handle);
        [DllImport("winmm.dll")]static extern uint waveInReset(IntPtr handle);
        [DllImport("winmm.dll")]static extern uint waveInUnprepareHeader(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveInClose(IntPtr handle);
        [DllImport("winmm.dll")]static extern uint waveOutPrepareHeader(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveOutWrite(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveOutReset(IntPtr handle);
        [DllImport("winmm.dll")]static extern uint waveOutUnprepareHeader(IntPtr handle,IntPtr header,uint size);
        [DllImport("winmm.dll")]static extern uint waveOutClose(IntPtr handle);
        static Format Pcm(){return new Format{Tag=1,Channels=1,Rate=48000,BytesPerSecond=96000,Align=2,Bits=16,Extra=0};}
        static void Check(uint code,string operation){if(code!=0)throw new IOException(operation+" (WinMM "+code+"). Проверьте подключение устройства и доступ к микрофону.");}
        public AudioDeviceInfo[] Inputs()
        {
            var result=new List<AudioDeviceInfo>();uint count=waveInGetNumDevs();
            for(uint i=0;i<count;i++){InCaps caps;if(waveInGetDevCapsW(new UIntPtr(i),out caps,(uint)Marshal.SizeOf(typeof(InCaps)))==0)result.Add(new AudioDeviceInfo((int)i,caps.Name,AudioDevices.IsVirtualInputName(caps.Name)));}
            return result.ToArray();
        }
        public AudioDeviceInfo[] Outputs()
        {
            var result=new List<AudioDeviceInfo>();uint count=waveOutGetNumDevs();
            for(uint i=0;i<count;i++){OutCaps caps;if(waveOutGetDevCapsW(new UIntPtr(i),out caps,(uint)Marshal.SizeOf(typeof(OutCaps)))==0)result.Add(new AudioDeviceInfo((int)i,caps.Name,AudioDevices.IsVirtualOutputName(caps.Name)));}
            return result.ToArray();
        }
        public IntPtr OpenInput(int id,AutoResetEvent signal){var format=Pcm();IntPtr handle;Check(waveInOpen(out handle,(uint)id,ref format,signal.SafeWaitHandle.DangerousGetHandle(),IntPtr.Zero,CallbackEvent),"Не удалось открыть вход");return handle;}
        public IntPtr OpenOutput(int id,AutoResetEvent signal){var format=Pcm();IntPtr handle;Check(waveOutOpen(out handle,(uint)id,ref format,signal.SafeWaitHandle.DangerousGetHandle(),IntPtr.Zero,CallbackEvent),"Не удалось открыть выход");return handle;}
        public void PrepareInput(IntPtr handle,VoiceWaveBuffer b){Check(waveInPrepareHeader(handle,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Подготовка входного буфера");b.Prepared=true;}
        public void AddInput(IntPtr handle,VoiceWaveBuffer b){Check(waveInAddBuffer(handle,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Очередь входного буфера");}
        public void StartInput(IntPtr h){Check(waveInStart(h),"Не удалось начать запись");}
        public void ResetInput(IntPtr h){Check(waveInReset(h),"Остановка входа");}
        public void UnprepareInput(IntPtr h,VoiceWaveBuffer b){Check(waveInUnprepareHeader(h,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Освобождение входного буфера");b.Prepared=false;}
        public void CloseInput(IntPtr h){Check(waveInClose(h),"Закрытие входа");}
        public void PrepareOutput(IntPtr h,VoiceWaveBuffer b){Check(waveOutPrepareHeader(h,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Подготовка выходного буфера");b.Prepared=true;}
        public void WriteOutput(IntPtr h,VoiceWaveBuffer b){Check(waveOutWrite(h,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Передача обработанного звука");b.InFlight=true;}
        public void ResetOutput(IntPtr h){Check(waveOutReset(h),"Остановка выхода");}
        public void UnprepareOutput(IntPtr h,VoiceWaveBuffer b){Check(waveOutUnprepareHeader(h,b.Header,(uint)VoiceWaveBuffer.HeaderBytes),"Освобождение выходного буфера");b.Prepared=false;}
        public void CloseOutput(IntPtr h){Check(waveOutClose(h),"Закрытие выхода");}
    }

    internal sealed class VoiceAudio : IDisposable
    {
        public const int SampleRate=48000,BlockSamples=960,BufferCount=6;
        readonly object gate=new object();readonly IVoiceWaveDriver driver;
        static readonly List<object> retainedUnsafeResources=new List<object>();
        Thread worker;ManualResetEvent cancel;bool disposed,unsafeDriverState;
        string state="stopped",lastError;
        float[] recorded=new float[0],rawRecorded=new float[0];
        volatile float inputLevel,outputLevel;
        long blocks,dropped;
        public VoiceAudio():this(new WinMmVoiceDriver()){}
        internal VoiceAudio(IVoiceWaveDriver waveDriver){if(waveDriver==null)throw new ArgumentNullException("waveDriver");driver=waveDriver;}
        public string State{get{lock(gate)return state;}}
        public string LastError{get{lock(gate)return lastError;}}
        public bool IsRunning{get{lock(gate)return worker!=null&&worker.IsAlive;}}
        public float InputLevel{get{return inputLevel;}}
        public float OutputLevel{get{return outputLevel;}}
        public long BlocksProcessed{get{return Interlocked.Read(ref blocks);}}
        public long DroppedBlocks{get{return Interlocked.Read(ref dropped);}}
        public float[] RecordedSamples{get{lock(gate)return (float[])recorded.Clone();}}
        public float[] RawRecordedSamples{get{lock(gate)return (float[])rawRecorded.Clone();}}
        public AudioDeviceInfo[] InputDevices(){return driver.Inputs();}
        public AudioDeviceInfo[] OutputDevices(){return driver.Outputs();}
        static float Peak(float[] values,int count){float peak=0;for(int i=0;i<count;i++){float v=values[i];if(!float.IsNaN(v)&&!float.IsInfinity(v))peak=Math.Max(peak,Math.Abs(v));}return Math.Min(1,peak);}
        void SetState(string value){lock(gate)state=value;}
        AudioDeviceInfo CheckDevice(int id,bool input,bool virtualOnly)
        {
            if(id<0)throw new ArgumentOutOfRangeException("id","Выберите конкретное устройство.");
            var device=(input?driver.Inputs():driver.Outputs()).FirstOrDefault(d=>d.Id==id);
            if(device==null)throw new ArgumentException("Устройство больше не доступно. Обновите список.");
            if(virtualOnly&&!device.IsVirtual)throw new ArgumentException("Для передачи голоса в звонок выберите виртуальный выход. Колонки предназначены только для явного прослушивания теста.");
            return device;
        }
        void CheckRouteInput(int id)
        {
            var device=CheckDevice(id,true,false);
            if(device.IsVirtual||AudioDevices.IsVirtualInputName(device.Name))throw new ArgumentException("Для передачи выберите физический микрофон DM30. Виртуальный вход нельзя замыкать на виртуальный выход.");
        }
        public void Start(int inputId,int outputId,Action<float[],float[],int> process)
        {CheckRouteInput(inputId);CheckDevice(outputId,false,true);Launch(delegate(ManualResetEvent stop){Capture(inputId,outputId,process,0,stop);});}
        public void StartRecording(int inputId,Action<float[],float[],int> process,double seconds=6)
        {
            if(double.IsNaN(seconds)||double.IsInfinity(seconds)||seconds<0.1||seconds>30)throw new ArgumentOutOfRangeException("seconds");
            CheckDevice(inputId,true,false);int target=(int)Math.Round(seconds*SampleRate);
            Launch(delegate(ManualResetEvent stop){Capture(inputId,-1,process,target,stop);});
        }
        public void Play(float[] samples,int outputId)
        {
            if(samples==null||samples.Length==0||samples.Length>SampleRate*120)throw new ArgumentException("Для прослушивания нужна запись до двух минут.");
            CheckDevice(outputId,false,false);var snapshot=(float[])samples.Clone();Launch(delegate(ManualResetEvent stop){Playback(snapshot,outputId,stop);});
        }
        void Launch(Action<ManualResetEvent> action)
        {
            lock(gate)
            {
                if(disposed)throw new ObjectDisposedException("VoiceAudio");
                if(unsafeDriverState)throw new InvalidOperationException("Аудиодрайвер не освободил ресурсы. Полностью завершите Maono Pro и запустите снова.");
                if(worker!=null&&worker.IsAlive)throw new InvalidOperationException("Сначала остановите текущую запись или передачу.");
                cancel=new ManualResetEvent(false);var stop=cancel;state="starting";lastError=null;inputLevel=outputLevel=0;Interlocked.Exchange(ref blocks,0);Interlocked.Exchange(ref dropped,0);
                worker=new Thread(delegate()
                {
                    try{action(stop);}catch(Exception error){lock(gate){lastError=error.Message;state="error";}}
                    finally{inputLevel=outputLevel=0;lock(gate){if(state!="error")state="stopped";if(cancel==stop)cancel=null;}stop.Dispose();}
                });worker.IsBackground=true;worker.Name="Maono Pro audio";worker.Start();
            }
        }
        static VoiceWaveBuffer[] NewBuffers(){var list=new List<VoiceWaveBuffer>();try{for(int i=0;i<BufferCount;i++)list.Add(new VoiceWaveBuffer(BlockSamples));return list.ToArray();}catch{foreach(var b in list)b.Dispose();throw;}}
        static void RefreshOutput(VoiceWaveBuffer[] buffers){foreach(var b in buffers)if(b.InFlight&&b.Done)b.InFlight=false;}
        void Capture(int inputId,int outputId,Action<float[],float[],int> process,int target,ManualResetEvent stop)
        {
            IntPtr input=IntPtr.Zero,output=IntPtr.Zero;VoiceWaveBuffer[] ins=new VoiceWaveBuffer[0],outs=new VoiceWaveBuffer[0];
            var inputSignal=new AutoResetEvent(false);var outputSignal=new AutoResetEvent(false);
            float[] raw=new float[BlockSamples],processed=new float[BlockSamples],saved=target>0?new float[target]:null,savedRaw=target>0?new float[target]:null;int savedCount=0;
            try
            {
                if(stop.WaitOne(0))return;
                // Repeat enumeration on the worker immediately before opening:
                // a stale UI index may have changed after a device reconnect.
                if(outputId>=0){CheckRouteInput(inputId);CheckDevice(outputId,false,true);}
                input=driver.OpenInput(inputId,inputSignal);ins=NewBuffers();foreach(var b in ins){driver.PrepareInput(input,b);driver.AddInput(input,b);}
                if(stop.WaitOne(0))return;
                if(outputId>=0){output=driver.OpenOutput(outputId,outputSignal);outs=NewBuffers();foreach(var b in outs)driver.PrepareOutput(output,b);}
                if(target>0)lock(gate){recorded=new float[0];rawRecorded=new float[0];}
                if(stop.WaitOne(0))return;
                driver.StartInput(input);SetState(target>0?"recording":"routing");var clock=Stopwatch.StartNew();double lastInput=0,lastOutput=0;
                while(!stop.WaitOne(0)&&(target==0||savedCount<target))
                {
                    if(WaitHandle.WaitAny(new WaitHandle[]{stop,inputSignal},100)==0)break;
                    foreach(var b in ins)
                    {
                        if(!b.Done)continue;int count=b.Read(raw);if(count>0)
                        {
                            lastInput=clock.Elapsed.TotalSeconds;inputLevel=Peak(raw,count);Array.Clear(processed,0,count);
                            if(process==null)Array.Copy(raw,processed,count);else process(raw,processed,count);
                            for(int i=0;i<count;i++){float v=processed[i];processed[i]=float.IsNaN(v)||float.IsInfinity(v)?0:Math.Max(-1,Math.Min(1,v));}
                            outputLevel=Peak(processed,count);Interlocked.Increment(ref blocks);
                            if(target>0){int take=Math.Min(count,target-savedCount);Array.Copy(raw,0,savedRaw,savedCount,take);Array.Copy(processed,0,saved,savedCount,take);savedCount+=take;}
                            if(output!=IntPtr.Zero)
                            {
                                RefreshOutput(outs);var available=outs.FirstOrDefault(o=>!o.InFlight);
                                if(available==null)
                                {
                                    Interlocked.Increment(ref dropped);
                                    if(clock.Elapsed.TotalSeconds-lastOutput>3)throw new IOException("Виртуальный выход перестал принимать звук. Выберите доступное устройство и запустите передачу заново.");
                                }
                                else{available.Write(processed,0,count);driver.WriteOutput(output,available);lastOutput=clock.Elapsed.TotalSeconds;}
                            }
                        }
                        if(stop.WaitOne(0)||(target>0&&savedCount>=target))break;driver.AddInput(input,b);
                    }
                    if(clock.Elapsed.TotalSeconds-lastInput>3)throw new IOException("Микрофон перестал передавать звук. Проверьте USB и запустите обработку заново.");
                }
            }
            finally
            {
                if(target>0&&savedCount>0)lock(gate){recorded=saved.Take(savedCount).ToArray();rawRecorded=savedRaw.Take(savedCount).ToArray();}
                CloseStreams(input,output,ins,outs,inputSignal,outputSignal);
            }
        }
        void Playback(float[] samples,int outputId,ManualResetEvent stop)
        {
            IntPtr output=IntPtr.Zero;var outputSignal=new AutoResetEvent(false);var inputSignal=new AutoResetEvent(false);VoiceWaveBuffer[] outs=new VoiceWaveBuffer[0];
            try
            {
                if(stop.WaitOne(0))return;
                output=driver.OpenOutput(outputId,outputSignal);outs=NewBuffers();foreach(var b in outs)driver.PrepareOutput(output,b);SetState("playing");int position=0;
                var clock=Stopwatch.StartNew();double lastProgress=0;int previousPending=-1;
                while(!stop.WaitOne(0))
                {
                    RefreshOutput(outs);int pending=outs.Count(b=>b.InFlight);if(pending!=previousPending){lastProgress=clock.Elapsed.TotalSeconds;previousPending=pending;}
                    foreach(var b in outs)
                    {
                        if(position>=samples.Length||b.InFlight)continue;int count=Math.Min(BlockSamples,samples.Length-position);b.Write(samples,position,count);driver.WriteOutput(output,b);position+=count;outputLevel=Peak(samples.Skip(position-count).Take(count).ToArray(),count);Interlocked.Increment(ref blocks);lastProgress=clock.Elapsed.TotalSeconds;
                    }
                    if(position==samples.Length&&!outs.Any(b=>b.InFlight))break;
                    if(clock.Elapsed.TotalSeconds-lastProgress>3)throw new IOException("Выход звука перестал отвечать. Проверьте подключение и выберите устройство заново.");
                    if(WaitHandle.WaitAny(new WaitHandle[]{stop,outputSignal},100)==0)break;
                }
            }
            finally{CloseStreams(IntPtr.Zero,output,new VoiceWaveBuffer[0],outs,inputSignal,outputSignal);}
        }
        void CloseStreams(IntPtr input,IntPtr output,VoiceWaveBuffer[] ins,VoiceWaveBuffer[] outs,AutoResetEvent inputSignal,AutoResetEvent outputSignal)
        {
            // Headers/data are released only after reset and unprepare. On a broken
            // driver, retain uncertain native buffers rather than free in-use memory.
            var failures=new List<string>();bool inputReset=input==IntPtr.Zero,outputReset=output==IntPtr.Zero;
            if(input!=IntPtr.Zero)try{driver.ResetInput(input);inputReset=true;}catch(Exception e){failures.Add(e.Message);}
            if(output!=IntPtr.Zero)try{driver.ResetOutput(output);outputReset=true;}catch(Exception e){failures.Add(e.Message);}
            foreach(var b in ins){bool safe=!b.Prepared;if(b.Prepared&&inputReset)try{driver.UnprepareInput(input,b);safe=true;}catch(Exception e){failures.Add(e.Message);}if(safe)b.Dispose();}
            foreach(var b in outs){bool safe=!b.Prepared;if(b.Prepared&&outputReset)try{driver.UnprepareOutput(output,b);safe=true;}catch(Exception e){failures.Add(e.Message);}if(safe)b.Dispose();}
            bool inputClosed=input==IntPtr.Zero,outputClosed=output==IntPtr.Zero;
            if(input!=IntPtr.Zero)try{driver.CloseInput(input);inputClosed=true;}catch(Exception e){failures.Add(e.Message);}
            if(output!=IntPtr.Zero)try{driver.CloseOutput(output);outputClosed=true;}catch(Exception e){failures.Add(e.Message);}
            if(inputClosed)inputSignal.Dispose();if(outputClosed)outputSignal.Dispose();
            if(failures.Count>0)
            {
                // A live native handle must never outlast its managed event/header.
                // Retain uncertain allocations until process exit and refuse restart.
                lock(retainedUnsafeResources){if(!inputClosed)retainedUnsafeResources.Add(inputSignal);if(!outputClosed)retainedUnsafeResources.Add(outputSignal);foreach(var b in ins.Concat(outs))if(b.Prepared)retainedUnsafeResources.Add(b);}
                lock(gate){unsafeDriverState=true;if(lastError==null)lastError="Аудиодрайвер завершился с ошибкой: "+failures[0];state="error";}
            }
        }
        public bool Stop(int timeoutMilliseconds=2000)
        {
            Thread current;lock(gate){current=worker;if(current==null||!current.IsAlive)return true;if(cancel!=null)cancel.Set();if(state!="error")state="stopping";}
            if(current==Thread.CurrentThread)return true;bool done=current.Join(Math.Max(0,timeoutMilliseconds));
            if(!done)lock(gate){lastError="Аудиодрайвер долго завершает работу. Повторный запуск станет доступен после его остановки.";}
            return done;
        }
        public void Dispose(){lock(gate)disposed=true;Stop();}
    }

    internal static class VoiceWaveFile
    {
        static readonly Encoding Ascii=Encoding.ASCII;
        public static void WriteMono(string path,float[] samples,int sampleRate=48000)
        {
            if(samples==null||samples.Length>48000*120||sampleRate<8000||sampleRate>192000)throw new ArgumentException("Некорректная тестовая запись.");
            using(var writer=new BinaryWriter(File.Create(path)))
            {
                writer.Write(Ascii.GetBytes("RIFF"));writer.Write(36+samples.Length*2);writer.Write(Ascii.GetBytes("WAVEfmt "));writer.Write(16);writer.Write((ushort)1);writer.Write((ushort)1);writer.Write(sampleRate);writer.Write(sampleRate*2);writer.Write((ushort)2);writer.Write((ushort)16);writer.Write(Ascii.GetBytes("data"));writer.Write(samples.Length*2);
                foreach(float sample in samples){float v=float.IsNaN(sample)||float.IsInfinity(sample)?0:sample;writer.Write((short)Math.Max(-32768,Math.Min(32767,(int)Math.Round(Math.Max(-1,Math.Min(1,v))*32768))));}
            }
        }
        public static float[] ReadMono(string path,int targetSampleRate=48000)
        {
            if(targetSampleRate<8000||targetSampleRate>192000)throw new ArgumentOutOfRangeException("targetSampleRate");
            byte[] format=null,data=null;
            using(var reader=new BinaryReader(File.OpenRead(path)))
            {
                if(reader.BaseStream.Length<12||reader.BaseStream.Length>64*1024*1024||Ascii.GetString(reader.ReadBytes(4))!="RIFF")throw new InvalidDataException("Нужен обычный WAV-файл до 64 МБ.");
                uint riff=reader.ReadUInt32();if(riff<4||riff+8L>reader.BaseStream.Length||Ascii.GetString(reader.ReadBytes(4))!="WAVE")throw new InvalidDataException("Повреждённый WAV-заголовок.");
                long end=riff+8L;
                while(reader.BaseStream.Position+8<=end)
                {
                    string id=Ascii.GetString(reader.ReadBytes(4));uint length=reader.ReadUInt32();if(length>end-reader.BaseStream.Position)throw new InvalidDataException("Обрезанный блок WAV.");
                    if(id=="fmt "){if(length<16||length>4096)throw new InvalidDataException("Некорректный формат WAV.");format=reader.ReadBytes((int)length);}
                    else if(id=="data"){if(data!=null)throw new InvalidDataException("Несколько блоков data не поддерживаются.");data=reader.ReadBytes((int)length);}
                    else reader.BaseStream.Seek(length,SeekOrigin.Current);
                    if((length&1)!=0){if(reader.BaseStream.Position>=end)throw new InvalidDataException("Нет выравнивания WAV.");reader.ReadByte();}
                }
            }
            if(format==null||data==null)throw new InvalidDataException("В WAV отсутствует формат или звук.");
            int tag=BitConverter.ToUInt16(format,0),channels=BitConverter.ToUInt16(format,2),rate=BitConverter.ToInt32(format,4),align=BitConverter.ToUInt16(format,12),bits=BitConverter.ToUInt16(format,14);
            if(tag==65534)
            {
                if(format.Length<40)throw new InvalidDataException("Обрезанный расширенный формат WAV.");
                var subtype=new Guid(format.Skip(24).Take(16).ToArray());
                if(subtype==new Guid("00000001-0000-0010-8000-00aa00389b71"))tag=1;
                else if(subtype==new Guid("00000003-0000-0010-8000-00aa00389b71"))tag=3;
                else throw new InvalidDataException("Неподдерживаемый расширенный формат WAV.");
            }
            if(channels<1||channels>8||rate<8000||rate>192000||!((tag==1&&(bits==16||bits==24||bits==32))||(tag==3&&bits==32))||align!=channels*(bits/8)||data.Length%align!=0)throw new InvalidDataException("Поддерживаются WAV PCM 16/24/32 бит и float32.");
            int frames=data.Length/align;if(frames==0||frames/(double)rate>120)throw new InvalidDataException("Нужна запись длительностью до двух минут.");
            var mono=new float[frames];int bytes=bits/8;
            for(int i=0;i<frames;i++)
            {
                double sum=0;for(int c=0;c<channels;c++)
                {
                    int offset=i*align+c*bytes;double sample;
                    if(tag==3)sample=BitConverter.ToSingle(data,offset);
                    else if(bits==16)sample=BitConverter.ToInt16(data,offset)/32768.0;
                    else if(bits==24){int v=data[offset]|data[offset+1]<<8|data[offset+2]<<16;if((v&0x800000)!=0)v|=unchecked((int)0xFF000000);sample=v/8388608.0;}
                    else sample=BitConverter.ToInt32(data,offset)/2147483648.0;
                    if(double.IsNaN(sample)||double.IsInfinity(sample))sample=0;sum+=sample;
                }
                mono[i]=(float)Math.Max(-1,Math.Min(1,sum/channels));
            }
            if(rate==targetSampleRate)return mono;int count=(int)Math.Round(frames*(double)targetSampleRate/rate);var result=new float[count];
            for(int i=0;i<count;i++){double at=i*(double)rate/targetSampleRate;int left=Math.Min(frames-1,(int)at),right=Math.Min(frames-1,left+1);result[i]=(float)(mono[left]+(mono[right]-mono[left])*(at-left));}
            return result;
        }
    }
}
