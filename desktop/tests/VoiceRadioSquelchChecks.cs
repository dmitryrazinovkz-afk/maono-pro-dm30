using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal static class VoiceRadioSquelchChecks
    {
        const int Rate=48000;
        static int checks;
        static void Check(bool condition,string message){checks++;if(!condition)throw new InvalidOperationException(message);}
        static bool Voiced(double t){return (t>=.50&&t<.90)||(t>=1.15&&t<1.50)||(t>=3.00&&t<3.50);}
        static float[] Phrase(double seconds)
        {
            var result=new float[(int)(seconds*Rate)];
            for(int i=0;i<result.Length;i++)
            {
                double t=i/(double)Rate;
                result[i]=Voiced(t)?(float)(.018*Math.Sin(2*Math.PI*181*t)+.010*Math.Sin(2*Math.PI*724*t)+.008*Math.Sin(2*Math.PI*1267*t)):0;
            }
            return result;
        }
        static float[] Render(float[] source,VoicePreset preset,int block,float strength,float gain,out VoiceEffects effect)
        {
            effect=new VoiceEffects(Rate){Preset=preset,Strength=strength,OutputGain=gain};effect.Reset();var result=new float[source.Length];
            for(int p=0;p<source.Length;p+=block)
            {
                int n=Math.Min(block,source.Length-p);var input=new float[n];var output=new float[n];Array.Copy(source,p,input,0,n);
                effect.Process(input,output,n);Array.Copy(output,0,result,p,n);
            }
            return result;
        }
        static double Rms(double[] source,int start,int end){double sum=0;for(int i=start;i<end;i++)sum+=source[i]*source[i];return Math.Sqrt(sum/(end-start));}
        static double Power(float[] source,double frequency,int start,int length)
        {
            double real=0,imaginary=0;
            for(int i=0;i<length;i++){double value=source[start+i]*(.5-.5*Math.Cos(2*Math.PI*i/(length-1)));double phase=2*Math.PI*frequency*i/Rate;real+=value*Math.Cos(phase);imaginary+=value*Math.Sin(phase);}return real*real+imaginary*imaginary;
        }
        static void Tests(Dictionary<string,object> report)
        {
            Check((int)VoicePreset.Normal==0&&(int)VoicePreset.Robot==1&&(int)VoicePreset.Vader==2&&(int)VoicePreset.Radio==3&&(int)VoicePreset.Anime==4,"preset IDs stay compatible with saved profiles");
            var stage=new VoiceEffects.RadioSquelch(Rate);int length=Rate*5;
            var noises=new double[length];var raw=new double[length];var voice=new double[length];var output=new double[length];
            double maxDryError=0,maxVoiceError=0;
            for(int i=0;i<length;i++)
            {
                double t=i/(double)Rate;bool speech=Voiced(t);
                raw[i]=speech?.03*Math.Sin(2*Math.PI*211*t+.31):0;
                voice[i]=speech?.04*Math.Sin(2*Math.PI*800*t+.47):0;
                double detection=speech?.015*Math.Sin(2*Math.PI*800*t):0;
                output[i]=stage.Tick(raw[i],voice[i],detection);noises[i]=stage.LastNoise;
                double expectedDry=i>=stage.DelaySamples?raw[i-stage.DelaySamples]:0;
                double expectedVoice=i>=stage.DelaySamples?voice[i-stage.DelaySamples]:0;
                maxDryError=Math.Max(maxDryError,Math.Abs(stage.DelayedDry-expectedDry));
                maxVoiceError=Math.Max(maxVoiceError,Math.Abs(output[i]-noises[i]-expectedVoice));
            }
            Check(stage.OpeningCount==2&&stage.ClosingCount==2,"two utterances get exactly two opening and closing bursts; 250ms word pause stays inside one phrase");
            Check(maxDryError==0&&maxVoiceError<1e-14,"lookahead preserves every dry/processed sample including the very first consonant, without a speech gate");
            int firstNoise=Array.FindIndex(noises,x=>x!=0),firstSpeech=Array.FindIndex(voice,x=>x!=0)+stage.DelaySamples;
            int openingEnd=-1;for(int i=0;i<(int)(.65*Rate);i++)if(noises[i]!=0)openingEnd=i;
            Check(firstNoise>(int)(.51*Rate)&&firstNoise<firstSpeech&&openingEnd<firstSpeech,"60ms opening hiss is completely before the first buffered syllable");
            Check(noises.Skip((int)(.85*Rate)).Take((int)(.55*Rate)).All(x=>x==0),"no artificial hiss inside a short word pause or the middle of a phrase");
            int firstClose=-1;for(int i=(int)(1.6*Rate);i<(int)(2.5*Rate);i++)if(noises[i]!=0){firstClose=i;break;}
            Check(firstClose>=(int)(1.99*Rate)&&firstClose<=(int)(2.03*Rate),"closing squelch waits roughly500ms after speech, not after a Process block");
            Check(noises.Skip((int)(4.5*Rate)).All(x=>x==0),"no idle periodic noise after the closing burst");
            double noisePeak=noises.Max(x=>Math.Abs(x)),voicePeak=voice.Max(x=>Math.Abs(x));
            Check(noisePeak*4<voicePeak*4*1.5&&noisePeak*4<.22,"doubled hiss stays bounded near the fixture voice and below0.22peak at400percent gain");
            double openingRms=Rms(noises,firstNoise,firstNoise+(int)(.060*Rate));
            Check(openingRms>.04/Math.Sqrt(2)*.12,"opening hiss RMS is audible next to the phrase after its bandpass/envelope, not only a nonzero counter");
            report["radio_opening_noise_rms_dbfs"]=20*Math.Log10(openingRms);
            report["radio_opening_count"]=stage.OpeningCount;report["radio_closing_count"]=stage.ClosingCount;report["radio_lookahead_ms"]=stage.DelaySamples*1000.0/Rate;
            report["radio_noise_peak_at_gain4"]=noisePeak*4;report["radio_first_opening_ms"]=firstNoise*1000.0/Rate;report["radio_first_closing_ms"]=firstClose*1000.0/Rate;
            stage.Reset();var repeated=new double[length];for(int i=0;i<length;i++){double t=i/(double)Rate;stage.Tick(raw[i],voice[i],Voiced(t)?.015*Math.Sin(2*Math.PI*800*t):0);repeated[i]=stage.LastNoise;}
            Check(noises.SequenceEqual(repeated),"deterministic noise and Reset reproduce exact event timing and waveform");
            stage.Reset();for(int i=0;i<Rate*8;i++){double ambient=.0007*Math.Sin(2*Math.PI*863*i/Rate)+.0003*Math.Sin(2*Math.PI*1147*i/Rate);stage.Tick(ambient,ambient,ambient);}
            Check(stage.OpeningCount==0&&stage.ClosingCount==0&&stage.LastNoise==0,"quiet stationary ambient never produces opening/closing bursts");
            stage.Reset();for(int i=0;i<Rate*4;i++){double ambient=.004*Math.Sin(2*Math.PI*800*i/Rate);stage.Tick(ambient,ambient,ambient);}
            Check(stage.OpeningCount==0&&stage.ClosingCount==0,"startup background bootstrap also rejects an existing stationary minus51dBFS tone");
            stage.Reset();for(int i=0;i<Rate*3;i++){double value=i%(Rate/5)<Rate/200?.005:0;stage.Tick(value,value,value);}
            Check(stage.OpeningCount==0&&stage.ClosingCount==0,"isolated5ms clicks cannot trigger the30ms speech confirmation");
            stage.Reset();for(int i=0;i<Rate*2;i++){double t=i/(double)Rate;double quiet=t>=.3&&t<.8?.0035*Math.Sin(2*Math.PI*800*t):0;stage.Tick(quiet,quiet*1.8,quiet);}
            Check(stage.OpeningCount==1&&stage.ClosingCount==1,"quiet speech below the user's measured speech RMS still opens and closes correctly");

            // Regression: a quiet but usable input was below the original
            // fixed .0018 RMS onset threshold, so neither burst was generated.
            stage.Reset();double quietNoisePeak=0;
            for(int i=0;i<Rate*3;i++)
            {
                double t=i/(double)Rate;bool talk=t>=.3&&t<.9;
                double quiet=talk?.0018*Math.Sin(2*Math.PI*800*t):0;
                stage.Tick(quiet,quiet*1.8,quiet);quietNoisePeak=Math.Max(quietNoisePeak,Math.Abs(stage.LastNoise));
            }
            Check(stage.OpeningCount==1&&stage.ClosingCount==1,"minus58dBFS quiet phrase after a pause gets both squelches");
            Check(quietNoisePeak>.001&&quietNoisePeak*4<.22,"quiet phrase hiss has an audible minimum with a bounded400percent peak");
            report["quiet_phrase_opening_count"]=stage.OpeningCount;report["quiet_phrase_closing_count"]=stage.ClosingCount;

            // Selecting Radio during speech leaves no initial background to
            // calibrate. Previously a modest baseline then held the gate open
            // forever: the first closing and all later opening bursts vanished.
            stage.Reset();double loudToQuietVoiceError=0;
            var liveVoice=new double[Rate*5];
            for(int i=0;i<liveVoice.Length;i++)
            {
                double t=i/(double)Rate;bool talk=t<.8||(t>=2.0&&t<2.7);
                double rawNow=.0015*Math.Sin(2*Math.PI*1000*t)+(talk?.020*Math.Sin(2*Math.PI*700*t):0);
                liveVoice[i]=1.8*rawNow;double actual=stage.Tick(rawNow,liveVoice[i],rawNow);
                double expected=i>=stage.DelaySamples?liveVoice[i-stage.DelaySamples]:0;
                loudToQuietVoiceError=Math.Max(loudToQuietVoiceError,Math.Abs(actual-stage.LastNoise-expected));
            }
            Check(stage.OpeningCount==2&&stage.ClosingCount==2&&!stage.SpeechOpen,"selection during speech closes overminus59dBFS background and detects the next phrase without repeated idle noise");
            Check(loudToQuietVoiceError<1e-14,"stuck-open repair still preserves every processed voice sample exactly");
            Check(stage.DetectionRms>0&&stage.NoiseFloor>0&&stage.OpeningThreshold>stage.DetectionRms,"diagnostic snapshot exposes learned ambient and threshold after a complete phrase");
            report["mid_phrase_opening_count"]=stage.OpeningCount;report["mid_phrase_closing_count"]=stage.ClosingCount;

            stage.Reset();
            for(int i=0;i<Rate*3;i++)
            {
                double t=i/(double)Rate;
                double amplitude=t<.04?.0028*t/.04:(t<.8?.0028:0);
                double quiet=amplitude*Math.Sin(2*Math.PI*800*t);stage.Tick(quiet,quiet*1.8,quiet);
            }
            Check(stage.OpeningCount==1&&stage.ClosingCount==1,"a quiet syllable rising during startup is speech rather than its own background calibration");

            stage.Reset();
            for(int i=0;i<Rate*4;i++)
            {
                double t=i/(double)Rate;double level=t>=.4&&t<.7?.020:(t>=.7&&t<2?.004:0);
                double dynamicSpeech=level*(Math.Sin(2*Math.PI*710*t)+.15*Math.Sin(2*Math.PI*1220*t));
                stage.Tick(dynamicSpeech,dynamicSpeech*1.8,dynamicSpeech);
            }
            Check(stage.OpeningCount==1&&stage.ClosingCount==1,"a14dB quieter continuous phrase tail does not cause an extra closing/opening burst");

            stage.Reset();for(int i=0;i<Rate*15;i++)stage.Tick(0,0,0);
            Check(stage.OpeningCount==0&&stage.ClosingCount==0&&stage.LastNoise==0,"audible hiss minimum cannot generate noise in prolonged digital silence");

            Check(Math.Abs(Rms(noises,firstNoise,firstNoise+(int)(.060*Rate))-Rms(noises,firstClose,firstClose+(int)(.100*Rate)))<1e-14,"opening and closing templates have exactly the same pre-gain RMS despite different durations");
            report["radio_fixed_burst_rms"]=stage.BurstRms;
            double[] referenceNoise=null;
            foreach(double level in new[]{.0015,.008,.060})
            {
                stage.Reset();var fixedNoise=new double[Rate*3];
                for(int i=0;i<fixedNoise.Length;i++)
                {
                    double t=i/(double)Rate;double value=t>=.5&&t<1?level*Math.Sin(2*Math.PI*800*t):0;
                    stage.Tick(value,value*1.8,value);fixedNoise[i]=stage.LastNoise;
                }
                Check(stage.OpeningCount==1&&stage.ClosingCount==1&&stage.OpeningCompletedCount==1&&stage.ClosingCompletedCount==1,"quiet/loud phrase completes both fixed bursts at input amplitude"+level);
                if(referenceNoise==null)referenceNoise=fixedNoise;
                else Check(referenceNoise.SequenceEqual(fixedNoise),"burst waveform and RMS are independent of quiet/loud onset, phrase peak, RNG history");
            }

            foreach(double ambient in new[]{.0003,.0005,.0007})
            {
                stage.Reset();
                for(int i=0;i<Rate*5;i++)
                {
                    double t=i/(double)Rate;double value=ambient*(Math.Sin(2*Math.PI*863*t)+.3*Math.Sin(2*Math.PI*1147*t));
                    stage.Tick(value,value,value);
                }
                Check(stage.OpeningCount==0&&stage.ClosingCount==0,"stationary microphone background must not trigger fixed hiss at ambient"+ambient);
            }

            stage.Reset();int clickClose=-1;
            for(int i=0;i<Rate*3;i++)
            {
                double t=i/(double)Rate;double value=.0004*Math.Sin(2*Math.PI*1000*t);
                if(t>=.5&&t<.9)value+=.004*Math.Sin(2*Math.PI*700*t);
                foreach(double click in new[]{.98,1.12,1.28,1.40})if(t>=click&&t<click+.020)value+=.02*Math.Sin(2*Math.PI*1100*t);
                int closed=stage.ClosingCount;stage.Tick(value,value*1.8,value);
                if(stage.ClosingCount!=closed)clickClose=i;
            }
            Check(stage.OpeningCompletedCount==1&&stage.ClosingCompletedCount==1,"isolated20ms clicks during a pause cannot suppress closing or create new phrases");
            Check(clickClose>=(int)(1.39*Rate)&&clickClose<(int)(1.46*Rate),"closing stays near500ms after speech despite repeated clicks during the pause");
            report["radio_click_pause_close_ms"]=clickClose*1000.0/Rate;

            // Warm the detector while another voice is selected, then choose
            // Radio in the middle of low-SNR speech. No extra device or capture.
            var warmed=new VoiceEffects(Rate){Preset=VoicePreset.Normal,Strength=1,OutputGain=4};warmed.Reset();
            var warmIn=new float[960];var warmOut=new float[960];
            for(int blockIndex=0;blockIndex<50;blockIndex++)
            {
                for(int n=0;n<warmIn.Length;n++){double t=(blockIndex*960+n)/(double)Rate;warmIn[n]=(float)(.0015*Math.Sin(2*Math.PI*1000*t));}
                warmed.Process(warmIn,warmOut,warmIn.Length);
            }
            double warmedFloor=warmed.RadioNoiseFloor;
            Check(warmed.RadioOpeningCount==0&&warmed.RadioClosingCount==0&&warmedFloor>.00035,"other presets learn the real background without producing radio events");
            warmed.Preset=VoicePreset.Radio;
            for(int blockIndex=0;blockIndex<140;blockIndex++)
            {
                for(int n=0;n<warmIn.Length;n++){double t=(blockIndex*960+n)/(double)Rate;warmIn[n]=(float)(.0015*Math.Sin(2*Math.PI*1000*t)+(t<.8?.006*Math.Sin(2*Math.PI*700*t):0));}
                warmed.Process(warmIn,warmOut,warmIn.Length);
            }
            Check(warmed.RadioOpeningCount==1&&warmed.RadioClosingCount==1&&warmed.RadioOpeningCompletedCount==1&&warmed.RadioClosingCompletedCount==1&&!warmed.RadioSpeechOpen,"warm background survives Radio entry during low-SNR speech and both bursts finish");
            report["radio_warm_midphrase_completed_openings"]=warmed.RadioOpeningCompletedCount;report["radio_warm_midphrase_completed_closings"]=warmed.RadioClosingCompletedCount;

            // Regression from the physical DM30: WinMM emitted digital zeros
            // before the real room floor. The old estimator learnt near zero,
            // opened on ambience, then froze that floor and never closed.
            stage.Reset();int beforePhrase=0;
            for(int i=0;i<Rate*4;i++)
            {
                double t=i/(double)Rate;double value=t<.5?0:.001*Math.Sin(2*Math.PI*1000*t);
                if(t>=1&&t<1.8)value+=.006*Math.Sin(2*Math.PI*700*t);
                stage.Tick(value,value*1.8,value);if(t<.95)beforePhrase=stage.OpeningCount;
            }
            Check(beforePhrase==0,"digital startup zeros cannot poison the floor and open Radio on the real room background");
            Check(stage.OpeningCompletedCount==1&&stage.ClosingCompletedCount==1&&!stage.SpeechOpen,"a real phrase after startup zeros completes both bursts over nonzero ambient");

            stage.Reset();
            for(int i=0;i<Rate*12;i++)
            {
                double t=i/(double)Rate;double ambient=t<1?.0001:.0008;
                double value=ambient*Math.Sin(2*Math.PI*1000*t);stage.Tick(value,value,value);
            }
            Check(stage.OpeningCount<=1&&stage.OpeningCompletedCount==stage.ClosingCompletedCount&&!stage.SpeechOpen,"a settled background jump catches up instead of staying open or repeatedly hissing without speech");
            report["background_jump_openings"]=stage.OpeningCount;report["background_jump_closings"]=stage.ClosingCount;

            var phrase=Phrase(5);VoiceEffects effect,aEffect,bEffect;
            var a=Render(phrase,VoicePreset.Radio,137,1,4,out aEffect);var b=Render(phrase,VoicePreset.Radio,1024,1,4,out bEffect);
            Check(a.SequenceEqual(b)&&aEffect.RadioOpeningCount==2&&aEffect.RadioClosingCount==2,"full Radio DSP is block invariant with phrase events");
            Check(a.All(x=>!float.IsNaN(x)&&!float.IsInfinity(x)&&Math.Abs(x)<=1),"Radio including400percent gain remains finite and clip limited");
            var bypass=Render(phrase,VoicePreset.Radio,513,0,1,out effect);
            Check(bypass.Take(effect.LatencySamples).All(x=>x==0)&&bypass.Skip(effect.LatencySamples).SequenceEqual(phrase.Take(phrase.Length-effect.LatencySamples)),"Radio dry blend shares the same lookahead instead of sending an early consonant");
            foreach(VoicePreset preset in new[]{VoicePreset.Normal,VoicePreset.Robot,VoicePreset.Vader,VoicePreset.Anime})
            {
                Render(phrase,preset,960,1,4,out effect);
                Check(effect.RadioOpeningCount==0&&effect.RadioClosingCount==0,"Radio VAD does not run in "+preset);
            }
            effect=new VoiceEffects(Rate){Preset=VoicePreset.Radio,Strength=1};effect.Reset();var voiced=new float[Rate/2];for(int i=0;i<voiced.Length;i++)voiced[i]=(float)(.03*Math.Sin(2*Math.PI*800*i/Rate));var outBlock=new float[voiced.Length];effect.Process(voiced,outBlock,voiced.Length);
            Check(effect.RadioOpeningCount==1,"entry/reset fixture triggered radio");effect.Preset=VoicePreset.Normal;effect.Process(new float[Rate],new float[Rate],Rate);
            Check(effect.RadioOpeningCount==0&&effect.RadioClosingCount==0,"leaving Radio discards pending squelch events");effect.Preset=VoicePreset.Radio;effect.Process(new float[Rate],outBlock=new float[Rate],Rate);
            Check(outBlock.All(x=>x==0)&&effect.RadioOpeningCount==0&&effect.RadioClosingCount==0,"re-entering Radio cannot leak an old preroll or closing hiss");
            effect.Reset();effect.Process(new float[Rate],outBlock,Rate);Check(outBlock.All(x=>x==0),"Reset clears Radio delay and noise state completely");

            var tone=new float[Rate*3];for(int i=0;i<tone.Length;i++)tone[i]=(float)(.07*Math.Sin(2*Math.PI*220*i/Rate));
            var anime=Render(tone,VoicePreset.Anime,137,1,1,out effect);double best=-1,frequency=0;
            for(double hz=300;hz<=360;hz+=.5){double p=Power(anime,hz,Rate,Rate);if(p>best){best=p;frequency=hz;}}
            report["anime_220hz_peak_hz"]=frequency;report["anime_semitones"]=7;report["anime_latency_samples"]=effect.LatencySamples;
            Check(frequency>325&&frequency<334,"Anime raises220Hz by seven semitones to about330Hz");
            Check(Power(anime,frequency,Rate,Rate)>20*Power(anime,220,Rate,Rate),"Anime100percent is wet rather than a prominent unshifted dry voice");
            Check(effect.LatencySamples==1024,"Anime reports its vocoder latency");
            var animeBlocked=Render(tone,VoicePreset.Anime,1024,1,1,out effect);Check(anime.SequenceEqual(animeBlocked),"Anime is exactly invariant to streaming block boundaries");
            var animeDry=Render(tone,VoicePreset.Anime,960,0,1,out effect);Check(tone.SequenceEqual(animeDry),"Anime0percent retains the original dry voice");
            var tailSource=new float[Rate*2];Array.Copy(tone,0,tailSource,0,Rate);var tail=Render(tailSource,VoicePreset.Anime,960,1,4,out effect);
            Check(tail.Skip((int)(1.2*Rate)).All(x=>Math.Abs(x)<.000001),"Anime has no long added echo after a phrase");
            var adversarial=new float[Rate];for(int i=0;i<adversarial.Length;i++)adversarial[i]=i%3==0?float.NaN:i%3==1?float.MaxValue:-float.MaxValue;
            foreach(VoicePreset preset in new[]{VoicePreset.Radio,VoicePreset.Anime})
            {
                var safe=Render(adversarial,preset,137,1,4,out effect);Check(safe.All(x=>!float.IsNaN(x)&&!float.IsInfinity(x)&&Math.Abs(x)<=1),"invalid/extreme inputs are contained in "+preset);
            }
            effect=new VoiceEffects(Rate){Preset=VoicePreset.Radio,Strength=1,OutputGain=4};effect.Reset();var block=new float[960];Array.Copy(phrase,Rate/2,block,0,block.Length);var target=new float[block.Length];
            var clock=Stopwatch.StartNew();for(int i=0;i<500;i++)effect.Process(block,target,block.Length);clock.Stop();report["ten_audio_seconds_radio_ms"]=clock.Elapsed.TotalMilliseconds;
            Check(clock.Elapsed.TotalSeconds<5,"Radio plus both warm pitch engines retains realtime headroom");
        }
        public static int Main(string[] args)
        {
            string directory=Path.GetFullPath(args.Length>0?args[0]:"tmp/maono-pro-v31/radio-anime-checks");Directory.CreateDirectory(directory);var report=new Dictionary<string,object>();
            try{Tests(report);report["passed"]=true;report["checks"]=checks;report["audio_capture"]=false;report["audio_playback"]=false;report["device_io"]=false;File.WriteAllText(Path.Combine(directory,"report.json"),new JavaScriptSerializer().Serialize(report));Console.WriteLine(new JavaScriptSerializer().Serialize(report));return 0;}
            catch(Exception e){report["passed"]=false;report["checks"]=checks;report["error"]=e.ToString();File.WriteAllText(Path.Combine(directory,"report.json"),new JavaScriptSerializer().Serialize(report));Console.WriteLine(e);return 1;}
        }
    }
}
