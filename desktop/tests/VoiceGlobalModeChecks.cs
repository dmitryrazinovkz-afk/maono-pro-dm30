using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal static class VoiceGlobalModeChecks
    {
        static int checks;
        static void Check(bool value,string message){checks++;if(!value)throw new InvalidOperationException(message);}
        sealed class Fixture
        {
            public DateTime Clock=new DateTime(2026,11,28,12,0,0,DateTimeKind.Utc);
            public bool Devices,Busy,Ready,Owned;
            public string ClaimError,RestoreError;
            public List<string> Calls=new List<string>();
            public SystemVoiceMode Mode;
            public Fixture(){Mode=new SystemVoiceMode(()=>Clock,()=>Devices,()=>Busy,()=>Ready,()=>{Calls.Add("start");Busy=true;return null;},()=>{Calls.Add("claim");if(ClaimError==null)Owned=true;return ClaimError;},()=>{Calls.Add("restore");if(RestoreError==null)Owned=false;return RestoreError;},()=>{Calls.Add("stop");Busy=false;Ready=false;return null;},()=>Owned);}
            public void Start(){Devices=true;Mode.Begin();Mode.Tick();Ready=true;Mode.Tick();}
        }
        static int Main(string[] args)
        {
            try
            {
                var f=new Fixture();Check(!f.Mode.Active&&!f.Mode.Pending&&f.Calls.Count==0,"Construction never starts or claims");f.Mode.Begin();Check(f.Mode.Pending&&f.Calls.Count==0,"Enable schedules work without claiming before stream exists");f.Mode.Tick();Check(f.Calls.Count==0,"Absent DM30/cable waits without selecting other microphone");f.Devices=true;f.Clock=f.Clock.AddSeconds(1);f.Mode.Tick();Check(f.Calls.SequenceEqual(new[]{"start"}),"Start route first");f.Mode.Tick();Check(f.Calls.Count==1,"Starting route never claims or starts duplicate stream");f.Ready=true;f.Mode.Tick();Check(f.Mode.Active&&!f.Mode.Pending&&f.Owned,"Ready route claims defaults");Check(f.Calls.SequenceEqual(new[]{"start","claim"}),"Claim follows routing readiness");Check(f.Mode.Disable(false),"Explicit disable succeeds");Check(f.Calls.Skip(2).SequenceEqual(new[]{"restore","stop"}),"Restore defaults before stopping route");Check(!f.Mode.Active&&!f.Mode.Pending&&!f.Owned&&!f.Busy,"Disable clears active ownership");
                f=new Fixture();f.Start();f.RestoreError="fixture restore failure";Check(!f.Mode.Disable(false),"Restore failure blocks disabling");Check(f.Mode.Active&&f.Busy&&f.Owned,"Failed restore keeps feeding owned default");Check(!f.Calls.Contains("stop"),"Never stop audio with an owned default after restore failure");Check(f.Mode.Error.Contains("fixture restore failure"),"Restore failure is visible");f.RestoreError=null;Check(f.Mode.Disable(true),"Shutdown can retry restore");Check(f.Calls.TakeLastCompat(2).SequenceEqual(new[]{"restore","stop"}),"Shutdown also restores before stop");
                f=new Fixture();f.Start();f.Ready=false;f.Busy=false;f.Mode.Tick();Check(!f.Mode.Active&&!f.Owned,"Unexpected route failure returns former default");Check(f.Calls.TakeLastCompat(2).SequenceEqual(new[]{"restore","stop"}),"Route failure restores before cleanup");Check(!string.IsNullOrWhiteSpace(f.Mode.Error),"Route failure is explained");
                f=new Fixture{Devices=true,ClaimError="claim denied"};f.Mode.Begin();f.Mode.Tick();f.Ready=true;f.Mode.Tick();Check(!f.Mode.Active&&!f.Mode.Pending&&!f.Owned,"Failed claim cannot leave global active");Check(f.Calls.SequenceEqual(new[]{"start","claim","restore","stop"}),"Failed claim rolls defaults back before stream stops");
                f=new Fixture();f.Mode.Begin();f.Clock=f.Clock.AddSeconds(26);f.Mode.Tick();Check(!f.Mode.Pending&&!f.Mode.Active&&!f.Calls.Contains("start")&&!f.Calls.Contains("claim"),"Startup retry is bounded and never falls back to another input");Check(f.Calls.SequenceEqual(new[]{"restore","stop"}),"Startup timeout restores before stop");
                f=new Fixture();f.Start();f.Owned=false;f.Clock=f.Clock.AddSeconds(3);f.Mode.Tick();Check(!f.Mode.Active&&!f.Busy,"External default change relinquishes the global route");
                f=new Fixture();f.Start();f.Owned=false;f.RestoreError="partial ownership; missing former endpoint";f.Clock=f.Clock.AddSeconds(3);f.Mode.Tick();Check(!f.Mode.Active&&f.Busy,"Partial ownership is not global-active, but failed restore keeps the remaining default fed");Check(!f.Calls.Contains("stop")&&f.Mode.Error.Contains("partial ownership"),"Partial-restore failure never stops the stream and remains visible");
                var physicalOther=new VoicePanel.DeviceChoice(0,"HKGO + PLAY",false);var dm30=new VoicePanel.DeviceChoice(1,"Microphone (MAONO DM30)",false);var virtualDm30=new VoicePanel.DeviceChoice(2,"MAONO DM30 AI Virtual",true);var cable16=new VoicePanel.DeviceChoice(3,"CABLE Input 16ch (VB-Audio)",true);var ordinary=new VoicePanel.DeviceChoice(4,"CABLE Input (VB-Audio Virtual Cable)",true);var wrong=new VoicePanel.DeviceChoice(5,"MAONO AI Virtual Input",true);
                Check(VoicePanel.SelectSystemInput(new[]{physicalOther,virtualDm30})==null,"Global input never falls back to another microphone or virtual input");Check(VoicePanel.SelectSystemInput(new[]{physicalOther,virtualDm30,dm30})==dm30,"Physical DM30 selected for global route");Check(VoicePanel.SelectSystemOutput(new[]{cable16,wrong})==null,"Global output rejects 16ch and unrelated virtual outputs");Check(VoicePanel.SelectSystemOutput(new[]{cable16,wrong,ordinary})==ordinary,"Ordinary CABLE Input selected");
                var serializer=new JavaScriptSerializer();var prefs=new Dictionary<string,object>{{"schema_version",1},{"preset","Radio"},{"strength",100},{"volume",400},{"input_name","DM30"},{"output_name","CABLE Input"},{"audition_name","Realtek"}};
                int operationCount=f.Calls.Count;var parsed=VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(prefs)));Check((int)parsed["volume"]==400&&!parsed.ContainsKey("system_microphone"),"Legacy seven-field profile accepts 400 percent and does not enable global mode");prefs["schema_version"]=2;prefs["system_microphone"]=true;parsed=VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(prefs)));Check((bool)parsed["system_microphone"]&&(int)parsed["volume"]==400,"Schema2 preserves explicit global preference and volume400");Check(f.Calls.Count==operationCount,"Parsing preferences performs no route/default operation");
                for(int variant=0;variant<4;variant++)
                {var invalid=new Dictionary<string,object>(prefs);if(variant==0)invalid["system_microphone"]="true";else if(variant==1)invalid["volume"]=401;else if(variant==2)invalid["schema_version"]=1;else invalid["audio_autostart"]=true;bool rejected=false;try{VoicePanel.ParseVoicePreferences(Encoding.UTF8.GetBytes(serializer.Serialize(invalid)));}catch{rejected=true;}Check(rejected,"Invalid global preference schema/value is rejected");}
                var effect=new VoiceEffects(48000){Preset=VoicePreset.Robot,Strength=1,OutputGain=4};var signal=Enumerable.Range(0,1200).Select(n=>(float)(0.1*Math.Sin(n*2*Math.PI*220/48000))).ToArray();var rendered=new float[signal.Length];effect.Process(signal,rendered,signal.Length);effect.Preset=VoicePreset.Normal;effect.Reset();effect.Process(signal,rendered,signal.Length);Check(rendered.Select((sample,index)=>Math.Abs(sample-signal[index]*4)<0.000001).All(x=>x),"Normal immediately bypasses voice transformation while preserving chosen program gain");
                string report=new JavaScriptSerializer().Serialize(new{passed=true,assertions=checks,fake_only=true,audio_capture=false,audio_playback=false,defaults_changed=false,registry_access=false});if(args.Length>0){string path=Path.GetFullPath(args[0]);Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllText(path,report);}Console.WriteLine(report);return 0;
            }
            catch(Exception error){Console.Error.WriteLine(error);return 1;}
        }
        static IEnumerable<T> TakeLastCompat<T>(this IEnumerable<T> source,int count){return source.Skip(Math.Max(0,source.Count()-count));}
    }
}
