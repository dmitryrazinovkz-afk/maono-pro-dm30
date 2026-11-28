using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal static class VoiceEffectsChecks
    {
        static int checks;const int Rate=48000;
        static void Check(bool condition,string message){checks++;if(!condition)throw new InvalidOperationException(message);}
        static float[] Tone(double frequency,double seconds,float amplitude)
        {
            var samples=new float[(int)(Rate*seconds)];for(int i=0;i<samples.Length;i++)samples[i]=(float)(amplitude*Math.Sin(2*Math.PI*frequency*i/Rate));return samples;
        }
        static float[] Render(float[] input,VoicePreset preset,int block=960,float strength=1)
        {
            var effect=new VoiceEffects(Rate){Preset=preset,Strength=strength};effect.Reset();var result=new float[input.Length];
            for(int offset=0;offset<input.Length;offset+=block){int count=Math.Min(block,input.Length-offset);var source=new float[count];var target=new float[count];Array.Copy(input,offset,source,0,count);effect.Process(source,target,count);Array.Copy(target,0,result,offset,count);}
            return result;
        }
        static double Rms(float[] data,int skip){double sum=0;for(int i=skip;i<data.Length;i++)sum+=data[i]*data[i];return Math.Sqrt(sum/(data.Length-skip));}
        static double Power(float[] data,int offset,int length,double frequency)
        {
            double real=0,imaginary=0;for(int i=0;i<length;i++){double x=data[offset+i]*(0.5-0.5*Math.Cos(2*Math.PI*i/(length-1)));double phase=2*Math.PI*frequency*i/Rate;real+=x*Math.Cos(phase);imaginary+=x*Math.Sin(phase);}return real*real+imaginary*imaginary;
        }
        static double PeakFrequency(float[] data,double low,double high)
        {
            int offset=Rate,length=Math.Min(Rate,data.Length-offset);double best=-1,frequency=0;
            for(double f=low;f<=high;f+=0.5){double value=Power(data,offset,length,f);if(value>best){best=value;frequency=f;}}
            return frequency;
        }
        static int Main(string[] args)
        {
            string directory=Path.GetFullPath(args.Length==0?".":args[0]);Directory.CreateDirectory(directory);
            var report=new Dictionary<string,object>();
            try
            {
                var random=new Random(738);var source=new float[Rate*2+127];for(int i=0;i<source.Length;i++)source[i]=(float)(random.NextDouble()*1.6-0.8);
                var normal=Render(source,VoicePreset.Normal,513);Check(source.SequenceEqual(normal),"Normal voice is not exact unity");
                foreach(VoicePreset preset in Enum.GetValues(typeof(VoicePreset)))
                {
                    var silence=Render(new float[Rate*2],preset);Check(silence.All(x=>x==0),"Nonzero output on silence: "+preset);
                    var a=Render(source,preset,137);var b=Render(source,preset,1024);Check(a.Length==source.Length,"Duration changed: "+preset);Check(a.SequenceEqual(b),"Block boundaries change waveform: "+preset);
                    Check(a.All(x=>!float.IsNaN(x)&&!float.IsInfinity(x)&&Math.Abs(x)<=1),"Nonfinite/unlimited output: "+preset);
                    var adversarial=new float[]{float.NaN,float.PositiveInfinity,float.NegativeInfinity,float.MaxValue,-float.MaxValue,1,-1,0};var effect=new VoiceEffects(Rate){Preset=preset,Strength=1,OutputGain=4};effect.Reset();var target=new float[adversarial.Length];effect.Process(adversarial,target,target.Length);Check(target.All(x=>!float.IsNaN(x)&&!float.IsInfinity(x)&&Math.Abs(x)<=1),"Invalid input contamination: "+preset);
                    effect.Reset();var output=new float[256];effect.Process(new float[256],output,output.Length);Check(output.All(x=>x==0),"Reset did not clear processor: "+preset);
                }
                var vader=Render(Tone(220,3,0.1f),VoicePreset.Vader);double pitch=PeakFrequency(vader,120,260);report["vader_220hz_peak_hz"]=pitch;Check(pitch>146&&pitch<166,"Vader did not lower fundamental: "+pitch);
                report["vader_expected_ratio"]=Math.Pow(2,-6.0/12);Check(vader.Length==Rate*3,"Vader changed duration");
                double mid=Rms(Render(Tone(1000,2,0.02f),VoicePreset.Radio),Rate),low=Rms(Render(Tone(40,2,0.02f),VoicePreset.Radio),Rate),high=Rms(Render(Tone(12000,2,0.02f),VoicePreset.Radio),Rate);
                report["radio_1khz_to_40hz_ratio"]=mid/low;report["radio_1khz_to_12khz_ratio"]=mid/high;Check(mid/low>20,"Radio bass rejection failed");Check(mid/high>8,"Radio treble rejection failed");
                var dc=Render(Enumerable.Repeat(0.2f,Rate*3).ToArray(),VoicePreset.Radio);Check(Math.Abs(dc.Skip(Rate*2).Average(x=>(double)x))<0.00001,"Radio has DC after settling");
                var robot=Render(Tone(220,2,0.1f),VoicePreset.Robot);double carrierSideband=Power(robot,Rate,Rate,293),original=Power(robot,Rate,Rate,220);report["robot_sideband_to_original_power"]=carrierSideband/original;Check(carrierSideband>original,"Robot sideband is not audible in waveform");
                var switching=new VoiceEffects(Rate){Strength=1};var constant=Enumerable.Repeat(0.15f,Rate/2).ToArray();var switched=new float[constant.Length];switching.Process(constant,switched,switched.Length);switching.Preset=VoicePreset.Robot;switching.Process(constant,switched,switched.Length);Check(Math.Abs(switched[0]-0.15)<0.002,"Abrupt preset change click");
                bool invalid=false;try{new VoiceEffects(0);}catch(ArgumentOutOfRangeException){invalid=true;}Check(invalid,"Invalid sample rate accepted");invalid=false;try{switching.Strength=float.NaN;}catch(ArgumentOutOfRangeException){invalid=true;}Check(invalid,"Invalid strength accepted");
                var benchmark=new VoiceEffects(Rate){Preset=VoicePreset.Vader,Strength=1};benchmark.Reset();var input=Tone(220,0.02,0.1f);var processed=new float[input.Length];benchmark.Process(input,processed,input.Length);var clock=Stopwatch.StartNew();for(int i=0;i<500;i++)benchmark.Process(input,processed,input.Length);clock.Stop();report["ten_audio_seconds_processing_ms"]=clock.Elapsed.TotalMilliseconds;Check(clock.Elapsed.TotalSeconds<5,"DSP too slow for real-time");
                report["passed"]=true;report["checks"]=checks;report["device_io"]=false;report["audio_capture"]=false;report["network_io"]=false;File.WriteAllText(Path.Combine(directory,"report.json"),new JavaScriptSerializer().Serialize(report));Console.WriteLine(new JavaScriptSerializer().Serialize(report));return 0;
            }
            catch(Exception error){report["passed"]=false;report["checks"]=checks;report["error"]=error.ToString();File.WriteAllText(Path.Combine(directory,"report.json"),new JavaScriptSerializer().Serialize(report));Console.Error.WriteLine(error);return 1;}
        }
    }
}
