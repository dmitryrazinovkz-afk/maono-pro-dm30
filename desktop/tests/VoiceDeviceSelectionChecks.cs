using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal static class VoiceDeviceSelectionChecks
    {
        static int checks;
        static void Check(bool value,string message){checks++;if(!value)throw new InvalidOperationException(message);}
        static VoicePanel.DeviceChoice Device(int id,string name,bool virtualDevice=false){return new VoicePanel.DeviceChoice(id,name,virtualDevice);}
        static int Main(string[] args)
        {
            try
            {
                var digital=Device(0,"Realtek Digital Output (Realtek(R) Audio)");
                var speakers=Device(1,"Динамики (Realtek(R) Audio)");
                var dm30=Device(2,"Динамики (2- MAONO DM30)");
                var cable=Device(3,"CABLE Input (VB-Audio Virtual Cable)",true);
                var choices=new[]{digital,dm30,cable,speakers};
                Check(VoicePanel.SelectAuditionDevice(choices,"")==speakers,"Clean preferences select analog Realtek speakers before Digital Output");
                Check(VoicePanel.SelectAuditionDevice(choices,"Disconnected speakers")==speakers,"Missing saved endpoint gets useful analog default");
                Check(VoicePanel.SelectAuditionDevice(choices,digital.Name)==digital,"Explicit saved digital choice is preserved");
                Check(VoicePanel.SelectAuditionDevice(choices,dm30.Name.ToLowerInvariant())==dm30,"Saved DM30 choice takes priority, case-insensitive");
                Check(VoicePanel.SelectAuditionDevice(choices,cable.Name)==cable,"Explicit saved endpoint is not silently replaced");
                var english=Device(4,"Speakers (Realtek High Definition Audio)");
                Check(VoicePanel.SelectAuditionDevice(new[]{digital,english},"")==english,"English analog speaker label is preferred");
                var headphones=Device(5,"Наушники USB Audio");
                Check(VoicePanel.SelectAuditionDevice(new[]{dm30,cable,headphones},"")==headphones,"Other physical endpoint precedes DM30 and virtual output");
                foreach(string label in new[]{"Speakers Realtek Digital", "Динамики Realtek SPDIF", "Speakers Realtek S/PDIF", "Динамики Realtek цифровой"})
                {
                    var namedDigital=Device(6,label);
                    Check(VoicePanel.SelectAuditionDevice(new[]{headphones,namedDigital},"")==headphones,"Digital label must not be mistaken for analog speakers: "+label);
                }
                Check(VoicePanel.SelectAuditionDevice(new VoicePanel.DeviceChoice[0],"")==null,"Empty list has no default");
                Check(VoicePanel.SelectAuditionDevice(choices.Reverse(),"")==speakers,"Analog default does not depend on endpoint ordering");
                Check((string)VoicePanel.AnalyzeRecording(null)["quality"]=="empty","No recording is empty");
                var silence=VoicePanel.AnalyzeRecording(new float[48000]);
                Check((string)silence["quality"]=="silence"&&silence["peak_dbfs"]==null,"Digital silence has no finite dB level");
                Check((string)VoicePanel.AnalyzeRecording(new[]{float.NaN,float.PositiveInfinity})["quality"]=="silence","Nonfinite values cannot become a valid signal");
                var quiet=VoicePanel.AnalyzeRecording(new[]{.001f,-.001f});
                Check((string)quiet["quality"]=="quiet","Low amplitude recording is explained");
                Check(Math.Abs((double)quiet["rms_dbfs"]+60)<.001,"RMS is measured in dBFS");
                var normal=VoicePanel.AnalyzeRecording(new[]{.1f,-.1f});
                Check((string)normal["quality"]=="normal"&&(int)normal["samples"]==2,"Audible signal is ready");
                Check(Math.Abs((double)normal["peak_dbfs"]+20)<.001,"Peak is measured in dBFS");
                Check((string)VoicePanel.AnalyzeRecording(new[]{.3f,0f,0f})["quality"]=="normal","Short speech-like burst is retained");
                string report=new JavaScriptSerializer().Serialize(new{passed=true,assertions=checks,fixture_only=true,device_enumeration=false,audio_capture=false,audio_playback=false,profile_writes=false,registry_access=false});
                if(args.Length>0){var path=Path.GetFullPath(args[0]);Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllText(path,report);}Console.WriteLine(report);return 0;
            }
            catch(Exception error){Console.Error.WriteLine(error);return 1;}
        }
    }
}
