using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal sealed class FakeVoiceDriver : IVoiceWaveDriver
    {
        readonly object gate=new object();readonly Queue<VoiceWaveBuffer> pending=new Queue<VoiceWaveBuffer>();
        AutoResetEvent signal,outputSignal;Timer timer;bool running;
        public bool FailOutputOpen,FailOutputWrite,HoldOutput,BlockReset,InputBecomesVirtual;
        public int InputEnumerations;
        public readonly ManualResetEvent ReleaseReset=new ManualResetEvent(false);
        public int OpenInputs,OpenOutputs,InputPrepares,OutputPrepares,InputUnprepares,OutputUnprepares,InputCloses,OutputCloses,Delivered,Writes,MaxInputQueued;
        public AudioDeviceInfo[] Inputs(){InputEnumerations++;bool changed=InputBecomesVirtual&&InputEnumerations>1;return new[]{new AudioDeviceInfo(0,changed?"CABLE Output (test)":"DM30 fake input",changed),new AudioDeviceInfo(1,"CABLE Output (test)",true)};}
        public AudioDeviceInfo[] Outputs(){return new[]{new AudioDeviceInfo(0,"CABLE Input (test)",true),new AudioDeviceInfo(1,"Realtek speakers (test)",false)};}
        public IntPtr OpenInput(int id,AutoResetEvent e){OpenInputs++;signal=e;return new IntPtr(1);}
        public IntPtr OpenOutput(int id,AutoResetEvent e){OpenOutputs++;if(FailOutputOpen)throw new IOException("fake output open error");outputSignal=e;return new IntPtr(2);}
        public void PrepareInput(IntPtr h,VoiceWaveBuffer b){InputPrepares++;b.Prepared=true;}
        public void AddInput(IntPtr h,VoiceWaveBuffer b){lock(gate){if(pending.Contains(b))throw new InvalidOperationException("duplicate input buffer");var header=b.ReadHeader();header.BytesRecorded=0;header.Flags=2|16;Marshal.StructureToPtr(header,b.Header,false);pending.Enqueue(b);MaxInputQueued=Math.Max(MaxInputQueued,pending.Count);}}
        public void StartInput(IntPtr h){lock(gate)running=true;timer=new Timer(Tick,null,1,1);}
        void Tick(object unused)
        {
            lock(gate)
            {
                if(!running||pending.Count==0)return;var b=pending.Dequeue();var values=new float[VoiceAudio.BlockSamples];
                for(int i=0;i<values.Length;i++)values[i]=(float)(0.25*Math.Sin((Delivered*values.Length+i)*2*Math.PI*300/48000));
                b.Write(values,0,values.Length);var header=b.ReadHeader();header.BytesRecorded=(uint)(values.Length*2);header.Flags=2|1;Marshal.StructureToPtr(header,b.Header,false);Delivered++;signal.Set();
            }
        }
        public void ResetInput(IntPtr h){if(BlockReset)ReleaseReset.WaitOne();lock(gate){running=false;pending.Clear();}if(timer!=null)timer.Dispose();}
        public void UnprepareInput(IntPtr h,VoiceWaveBuffer b){InputUnprepares++;b.Prepared=false;}
        public void CloseInput(IntPtr h){InputCloses++;}
        public void PrepareOutput(IntPtr h,VoiceWaveBuffer b){OutputPrepares++;b.Prepared=true;}
        public void WriteOutput(IntPtr h,VoiceWaveBuffer b){if(FailOutputWrite)throw new IOException("fake unplug");Writes++;b.InFlight=true;var header=b.ReadHeader();header.Flags=2|(HoldOutput?16u:1u);Marshal.StructureToPtr(header,b.Header,false);if(!HoldOutput)outputSignal.Set();}
        public void ResetOutput(IntPtr h){}
        public void UnprepareOutput(IntPtr h,VoiceWaveBuffer b){OutputUnprepares++;b.Prepared=false;}
        public void CloseOutput(IntPtr h){OutputCloses++;}
    }

    internal static class VoiceAudioTests
    {
        static int checks;static void Check(bool condition,string message){checks++;if(!condition)throw new InvalidOperationException(message);}
        static void Throws(Action action,string message){bool failed=false;try{action();}catch(ArgumentException){failed=true;}Check(failed,message);}
        static bool Until(Func<bool> condition,int ms=3000){var time=Stopwatch.StartNew();while(!condition()&&time.ElapsedMilliseconds<ms)Thread.Sleep(2);return condition();}
        static void LifeChecks(FakeVoiceDriver driver,bool output){Check(driver.InputPrepares==driver.InputUnprepares,"all input headers unprepared");Check(driver.InputCloses==1,"input handle closed");if(output){Check(driver.OutputPrepares==driver.OutputUnprepares,"all output headers unprepared");Check(driver.OutputCloses==1,"output handle closed");}}
        static void WriteStereo(string path)
        {
            using(var w=new BinaryWriter(File.Create(path))){w.Write(Encoding.ASCII.GetBytes("RIFF"));w.Write(36+400);w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));w.Write(16);w.Write((ushort)1);w.Write((ushort)2);w.Write(24000);w.Write(96000);w.Write((ushort)4);w.Write((ushort)16);w.Write(Encoding.ASCII.GetBytes("data"));w.Write(400);for(int i=0;i<100;i++){w.Write((short)16384);w.Write((short)-8192);}}
        }
        static void Tests(string directory)
        {
            Check(VoiceWaveBuffer.HeaderBytes==(IntPtr.Size==8?48:32),"native WAVEHDR ABI size");
            foreach(string name in new[]{"CABLE Input (VB-Audio Virtual Cable)","VoiceMeeter Input","Line 1 (Virtual Audio Cable)","MAONO AI Virtual"})Check(AudioDevices.IsVirtualOutputName(name),"known virtual route "+name);
            foreach(string name in new[]{"Realtek speakers","DM30 USB Microphone","Virtual Surround Headset",null})Check(!AudioDevices.IsVirtualOutputName(name),"physical output rejected "+name);
            using(var b=new VoiceWaveBuffer(8))
            {
                var values=new[]{-1f,-.5f,0f,.5f,1f,float.NaN,float.PositiveInfinity,float.NegativeInfinity};b.Write(values,0,values.Length);var header=b.ReadHeader();header.BytesRecorded=16;Marshal.StructureToPtr(header,b.Header,false);var read=new float[8];Check(b.Read(read)==8,"PCM buffer length");
                Check(read[0]==-1&&read[1]==-.5f&&read[2]==0&&read[3]==.5f,"PCM16 signed roundtrip");Check(read[4]<1&&read[4]>.9999,"positive PCM16 ceiling");Check(read.Skip(5).All(v=>v==0),"nonfinite PCM values sanitized");
            }
            var guard=new FakeVoiceDriver();using(var audio=new VoiceAudio(guard))
            {Throws(()=>audio.Start(0,1,null),"route cannot target speakers");Throws(()=>audio.Start(1,0,null),"route cannot capture a virtual cable");Check(guard.OpenInputs==0&&guard.OpenOutputs==0,"validation before device opens");Throws(()=>audio.StartRecording(-1,null),"negative mapper denied");Throws(()=>audio.StartRecording(0,null,double.NaN),"invalid duration");}
            var changedInput=new FakeVoiceDriver{InputBecomesVirtual=true};using(var audio=new VoiceAudio(changedInput))
            {audio.Start(0,0,null);Check(Until(()=>!audio.IsRunning),"fresh input enumeration rejects changed device");Check(audio.State=="error"&&audio.LastError.Contains("физический микрофон"),"changed virtual input reported");Check(changedInput.InputEnumerations>=2&&changedInput.OpenInputs==0&&changedInput.OpenOutputs==0,"fresh guard runs before native opens");}
            var record=new FakeVoiceDriver();using(var audio=new VoiceAudio(record))
            {
                audio.StartRecording(0,(input,output,count)=>{for(int i=0;i<count;i++)output[i]=input[i]*2;},.1);
                Check(Until(()=>!audio.IsRunning),"record completes");Check(audio.State=="stopped"&&audio.LastError==null,"record clean state");Check(audio.RecordedSamples.Length==4800&&audio.RawRecordedSamples.Length==4800,"record exact bounded sample count");
                var raw=audio.RawRecordedSamples;var processed=audio.RecordedSamples;Check(raw.Where((v,i)=>Math.Abs(processed[i]-v*2)>1e-7).Count()==0,"processor sees captured samples");var snapshot=audio.RecordedSamples;snapshot[0]=999;Check(audio.RecordedSamples[0]!=999,"record snapshot detached");Check(record.OpenOutputs==0,"test record never opens speakers");LifeChecks(record,false);
            }
            var route=new FakeVoiceDriver();using(var audio=new VoiceAudio(route))
            {
                audio.Start(0,0,null);Check(Until(()=>route.Writes>=10),"route produces blocks");Check(audio.State=="routing","route state");Check(audio.InputLevel>0&&audio.OutputLevel>0,"real levels from processed data");Check(audio.Stop(),"route stops bounded");Check(audio.LastError==null,"route clean stop");Check(route.MaxInputQueued<=VoiceAudio.BufferCount,"bounded capture queue");LifeChecks(route,true);
            }
            var slow=new FakeVoiceDriver{HoldOutput=true};using(var audio=new VoiceAudio(slow))
            {audio.Start(0,0,null);Check(Until(()=>audio.DroppedBlocks>3),"output backpressure drops instead of growing");Check(audio.Stop(),"backpressure stops");Check(slow.Writes==VoiceAudio.BufferCount,"bounded output queue");LifeChecks(slow,true);}
            var unplug=new FakeVoiceDriver{FailOutputWrite=true};using(var audio=new VoiceAudio(unplug))
            {audio.Start(0,0,null);Check(Until(()=>!audio.IsRunning),"unplug reports without hang");Check(audio.State=="error"&&audio.LastError.Contains("fake unplug"),"unplug error retained");LifeChecks(unplug,true);}
            var stalled=new FakeVoiceDriver{HoldOutput=true};using(var audio=new VoiceAudio(stalled))
            {audio.Start(0,0,null);Check(Until(()=>!audio.IsRunning,4500),"stalled output times out");Check(audio.State=="error"&&audio.LastError.Contains("Виртуальный выход"),"stalled output is reported");LifeChecks(stalled,true);}
            var failOpen=new FakeVoiceDriver{FailOutputOpen=true};using(var audio=new VoiceAudio(failOpen))
            {audio.Start(0,0,null);Check(Until(()=>!audio.IsRunning),"partial open exits");Check(audio.State=="error","partial open state");LifeChecks(failOpen,false);}
            var player=new FakeVoiceDriver();using(var audio=new VoiceAudio(player))
            {audio.Play(new float[1001],1);Check(Until(()=>!audio.IsRunning),"explicit audition completes");Check(player.OpenInputs==0&&player.Writes==2,"playback never captures and preserves partial block");Check(player.OutputPrepares==player.OutputUnprepares&&player.OutputCloses==1,"playback releases headers and device");}
            var blocked=new FakeVoiceDriver{BlockReset=true};using(var audio=new VoiceAudio(blocked))
            {
                audio.StartRecording(0,null,.1);Check(Until(()=>blocked.Delivered>=6),"record reaches blocked cleanup");var timer=Stopwatch.StartNew();Check(!audio.Stop(10),"blocked native cleanup returns false");Check(timer.ElapsedMilliseconds<200,"Stop does not hang UI");blocked.ReleaseReset.Set();Check(Until(()=>!audio.IsRunning),"cleanup completes when driver returns");LifeChecks(blocked,false);
            }
            string wave=Path.Combine(directory,"roundtrip.wav");var samples=Enumerable.Range(0,1000).Select(i=>(float)(.5*Math.Sin(i*.03))).ToArray();VoiceWaveFile.WriteMono(wave,samples);var decoded=VoiceWaveFile.ReadMono(wave);Check(decoded.Length==samples.Length,"WAV duration preserved");Check(samples.Where((v,i)=>Math.Abs(decoded[i]-v)>1f/32768).Count()==0,"WAV PCM error <=1LSB");
            string stereo=Path.Combine(directory,"stereo.wav");WriteStereo(stereo);var mixed=VoiceWaveFile.ReadMono(stereo);Check(mixed.Length==200,"24k stereo resampled to48k");Check(mixed.All(v=>Math.Abs(v-.125)<1e-7),"stereo averaged without doubling");
            string bad=Path.Combine(directory,"bad.wav");File.WriteAllBytes(bad,new byte[44]);bool rejected=false;try{VoiceWaveFile.ReadMono(bad);}catch(InvalidDataException){rejected=true;}Check(rejected,"malformed WAV rejected");
        }
        static int Main(string[] args)
        {
            string directory=Path.GetFullPath(args.Length>0?args[0]:".");Directory.CreateDirectory(directory);
            try
            {
                if(args.Contains("--enumerate")){Console.WriteLine(new JavaScriptSerializer().Serialize(new{inputs=AudioDevices.Inputs(),outputs=AudioDevices.Outputs(),device_capture=false,device_playback=false}));return 0;}
                Tests(directory);var result=new{passed=true,checks=checks,device_capture=false,device_playback=false,registry_access=false,native_audio_devices_opened=false};string json=new JavaScriptSerializer().Serialize(result);File.WriteAllText(Path.Combine(directory,"report.json"),json);Console.WriteLine(json);return 0;
            }
            catch(Exception error){File.WriteAllText(Path.Combine(directory,"error.txt"),error.ToString());Console.Error.WriteLine(error);return 1;}
        }
    }
}
