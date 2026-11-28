using System;

namespace ZzzverDM30
{
    internal enum VoicePreset { Normal, Robot, Vader, Radio, Anime }

    // Local, streaming mono DSP only. This class cannot access a device or its EQ.
    internal sealed class VoiceEffects
    {
        readonly int sampleRate;
        readonly Biquad robotHigh,robotLow,vaderHigh,vaderLow,radioHigh,radioLow;
        readonly Biquad animeHigh,animeLow,animePresence;
        readonly PitchShifter pitch,animePitch;
        readonly RadioSquelch radioSquelch;
        readonly double[] weights=new double[5];
        readonly double[] echo;
        readonly double smoothing,bodyCoefficient,attack,release;
        int echoPosition;
        double robotPhase,mechanicalPhase,body,radioEnvelope;
        double smoothStrength=0.85,smoothGain=1;
        bool radioActive;
        volatile int requestedPreset;
        volatile float requestedStrength=0.85f,requestedGain=1;

        public VoiceEffects(int sampleRate)
        {
            if(sampleRate<8000||sampleRate>192000)throw new ArgumentOutOfRangeException("sampleRate");
            this.sampleRate=sampleRate;
            robotHigh=new Biquad(sampleRate,100,true);robotLow=new Biquad(sampleRate,6200,false);
            vaderHigh=new Biquad(sampleRate,75,true);vaderLow=new Biquad(sampleRate,3400,false);
            radioHigh=new Biquad(sampleRate,350,true);radioLow=new Biquad(sampleRate,2900,false);
            pitch=new PitchShifter(sampleRate,Math.Pow(2,-6.0/12));
            animePitch=new PitchShifter(sampleRate,Math.Pow(2,7.0/12));
            animeHigh=new Biquad(sampleRate,100,true);animeLow=new Biquad(sampleRate,6500,false);animePresence=new Biquad(sampleRate,1700,true);
            radioSquelch=new RadioSquelch(sampleRate);
            echo=new double[Math.Max(1,(int)Math.Round(sampleRate*0.034))];
            smoothing=1-Math.Exp(-1.0/(sampleRate*0.008));
            bodyCoefficient=1-Math.Exp(-2*Math.PI*180/sampleRate);
            attack=1-Math.Exp(-1.0/(sampleRate*0.004));release=1-Math.Exp(-1.0/(sampleRate*0.080));
            Reset();
        }

        public VoicePreset Preset
        {
            get{return (VoicePreset)requestedPreset;}
            set{if((int)value<0||(int)value>4)throw new ArgumentOutOfRangeException("value");requestedPreset=(int)value;}
        }
        public float Strength
        {
            get{return requestedStrength;}
            set{if(float.IsNaN(value)||float.IsInfinity(value)||value<0||value>1)throw new ArgumentOutOfRangeException("value");requestedStrength=value;}
        }
        public float OutputGain
        {
            get{return requestedGain;}
            set{if(float.IsNaN(value)||float.IsInfinity(value)||value<0||value>4)throw new ArgumentOutOfRangeException("value");requestedGain=value;}
        }
        // Radio lookahead leaves room for the opening squelch before the first
        // buffered syllable. Both pitch effects use a 1024-sample phase vocoder.
        public int LatencySamples{get{return requestedPreset==(int)VoicePreset.Vader?pitch.BufferingSamples:requestedPreset==(int)VoicePreset.Anime?animePitch.BufferingSamples:requestedPreset==(int)VoicePreset.Radio?radioSquelch.DelaySamples:0;}}
        public int SampleRate{get{return sampleRate;}}
        internal int RadioOpeningCount{get{return radioSquelch.OpeningCount;}}
        internal int RadioClosingCount{get{return radioSquelch.ClosingCount;}}
        internal bool RadioSpeechOpen{get{return radioSquelch.SpeechOpen;}}
        internal double RadioDetectionRms{get{return radioSquelch.DetectionRms;}}
        internal double RadioNoiseFloor{get{return radioSquelch.NoiseFloor;}}
        internal double RadioOpeningThreshold{get{return radioSquelch.OpeningThreshold;}}
        internal double RadioClosingThreshold{get{return radioSquelch.ClosingThreshold;}}
        internal int RadioOpeningCompletedCount{get{return radioSquelch.OpeningCompletedCount;}}
        internal int RadioClosingCompletedCount{get{return radioSquelch.ClosingCompletedCount;}}
        internal double RadioQuietMilliseconds{get{return radioSquelch.QuietMilliseconds;}}
        internal double RadioBurstRms{get{return radioSquelch.BurstRms;}}

        public void Reset()
        {
            robotHigh.Reset();robotLow.Reset();vaderHigh.Reset();vaderLow.Reset();radioHigh.Reset();radioLow.Reset();pitch.Reset();
            animeHigh.Reset();animeLow.Reset();animePresence.Reset();animePitch.Reset();radioSquelch.Reset();radioActive=false;
            Array.Clear(echo,0,echo.Length);echoPosition=0;robotPhase=mechanicalPhase=body=radioEnvelope=0;
            for(int i=0;i<weights.Length;i++)weights[i]=i==requestedPreset?1:0;
            smoothStrength=requestedStrength;smoothGain=requestedGain;
        }

        public void Process(float[] input,float[] output,int count)
        {
            if(input==null)throw new ArgumentNullException("input");if(output==null)throw new ArgumentNullException("output");
            if(count<0||count>input.Length||count>output.Length)throw new ArgumentOutOfRangeException("count");
            for(int n=0;n<count;n++)
            {
                double dry=input[n];if(double.IsNaN(dry)||double.IsInfinity(dry))dry=0;dry=Math.Max(-4,Math.Min(4,dry));
                // Keep all three small processors warm, making preset changes a crossfade
                // rather than a reset of delay/filter history. No allocation in this loop.
                double band=robotLow.Tick(robotHigh.Tick(dry));
                double carrier=Math.Sin(robotPhase)+0.20*Math.Sin(2*robotPhase);
                double robot=1.1*(0.30*band+0.90*band*carrier);
                robotPhase+=2*Math.PI*73/sampleRate;if(robotPhase>=2*Math.PI)robotPhase-=2*Math.PI;

                double lowered=pitch.Tick(dry);
                body+=bodyCoefficient*(lowered-body);
                double dark=vaderLow.Tick(vaderHigh.Tick(lowered+0.30*body));
                double echoed=echo[echoPosition];echo[echoPosition]=dark;echoPosition=(echoPosition+1)%echo.Length;
                double vader=1.2*(dark*(0.96+0.04*Math.Cos(mechanicalPhase))+0.11*echoed);
                mechanicalPhase+=2*Math.PI*39/sampleRate;if(mechanicalPhase>=2*Math.PI)mechanicalPhase-=2*Math.PI;

                double radioBand=radioLow.Tick(radioHigh.Tick(dry));double magnitude=Math.Abs(radioBand);
                radioEnvelope+=(magnitude>radioEnvelope?attack:release)*(magnitude-radioEnvelope);
                double compression=radioEnvelope>0.10?Math.Pow(0.10/radioEnvelope,0.65):1;
                double radio=0.60*Math.Tanh(radioBand*compression*3.0);

                double raised=animeHigh.Tick(animePitch.Tick(dry));
                double anime=1.05*Math.Tanh(animeLow.Tick(raised+0.15*animePresence.Tick(raised))*1.05);
                int preset=requestedPreset;double mixed=0,radioDry=dry;
                if(preset==(int)VoicePreset.Radio)
                {
                    if(!radioActive){radioSquelch.Activate();radioActive=true;}
                    radio=radioSquelch.Tick(dry,radio,radioBand);radioDry=radioSquelch.DelayedDry;
                }
                else
                {
                    if(radioActive){radioSquelch.Deactivate();radioActive=false;}
                    radioSquelch.Observe(radioBand);
                }
                for(int i=0;i<weights.Length;i++)weights[i]+=smoothing*((i==preset?1.0:0)-weights[i]);
                mixed=weights[0]*dry+weights[1]*robot+weights[2]*vader+weights[3]*radio+weights[4]*anime;
                smoothStrength+=smoothing*(requestedStrength-smoothStrength);smoothGain+=smoothing*(requestedGain-smoothGain);
                // Delay Radio's dry blend too: partial strength must not send
                // an undelayed consonant ahead of the opening sound.
                double dryBlend=weights[3]==0?dry:dry*(1-weights[3])+radioDry*weights[3];
                double value=(dryBlend+smoothStrength*(mixed-dryBlend))*smoothGain;
                // Preserve a true normal-voice unity path; use a soft knee for effects.
                if(weights[0]<0.999999&&smoothStrength>0.000001)
                {
                    double absolute=Math.Abs(value);if(absolute>0.90)value=Math.Sign(value)*(0.90+0.10*Math.Tanh((absolute-0.90)/0.10));
                }
                if(double.IsNaN(value)||double.IsInfinity(value))value=0;
                output[n]=(float)Math.Max(-1,Math.Min(1,value));
            }
        }

        // Energy VAD schedules noise only; it never gates or discards speech.
        // Frames/time are counted in samples, independent of Process blocks.
        internal sealed class RadioSquelch
        {
            readonly int rate,frameLength,hangoverLength;
            readonly double[] dryDelay,voiceDelay,openingNoise,closingNoise;
            readonly double[] background=new double[200],backgroundSorted=new double[200];
            int position,frameCount,onsetEvidence,quietSamples,resumeMask,observedFrames,signalFrames;
            int backgroundPosition,backgroundCount,burstPosition,pendingBurst;
            double frameEnergy,noiseFloor,startupMinimum,phrasePeak,quietRmsSum,backgroundCandidate;
            int quietRmsCount;
            bool active,open,burstOpening;
            double[] burst;
            public int DelaySamples{get{return dryDelay.Length;}}
            public int OpeningCount{get;private set;}
            public int ClosingCount{get;private set;}
            public int OpeningCompletedCount{get;private set;}
            public int ClosingCompletedCount{get;private set;}
            public double DelayedDry{get;private set;}
            public double LastNoise{get;private set;}
            public bool SpeechOpen{get{return open;}}
            public double DetectionRms{get;private set;}
            public double NoiseFloor{get{return noiseFloor;}}
            public double OpeningThreshold{get{return Math.Max(.00055,noiseFloor*1.9);}}
            public double ClosingThreshold{get{return Math.Max(Math.Max(.00035,noiseFloor*1.55),open?phrasePeak*.08:0);}}
            public double QuietMilliseconds{get{return quietSamples*1000.0/rate;}}
            // RMS of each complete deterministic burst before Strength/OutputGain.
            public double BurstRms{get{return .0075;}}

            public RadioSquelch(int sampleRate)
            {
                rate=sampleRate;frameLength=Math.Max(1,(int)Math.Round(rate*.010));
                hangoverLength=Math.Max(1,(int)Math.Round(rate*.500));
                dryDelay=new double[Math.Max(1,(int)Math.Round(rate*.120))];voiceDelay=new double[dryDelay.Length];
                openingNoise=CreateNoise(Math.Max(1,(int)Math.Round(rate*.060)));
                closingNoise=CreateNoise(Math.Max(1,(int)Math.Round(rate*.100)));
                Reset();
            }
            double[] CreateNoise(int length)
            {
                var result=new double[length];var high=new Biquad(rate,500,true);var low=new Biquad(rate,3100,false);
                uint random=0x6D2B79F5;double energy=0;
                for(int i=0;i<length;i++)
                {
                    random^=random<<13;random^=random>>17;random^=random<<5;
                    double envelope=Math.Sin(Math.PI*(i+.5)/length);envelope*=envelope;
                    double sample=low.Tick(high.Tick((random/(double)uint.MaxValue)*2-1))*envelope;
                    result[i]=sample;energy+=sample*sample;
                }
                double scale=BurstRms/Math.Sqrt(energy/length);
                for(int i=0;i<length;i++)result[i]*=scale;
                return result;
            }
            void ClearEvents()
            {
                Array.Clear(dryDelay,0,dryDelay.Length);Array.Clear(voiceDelay,0,voiceDelay.Length);
                position=onsetEvidence=quietSamples=resumeMask=burstPosition=pendingBurst=0;
                DelayedDry=LastNoise=0;open=false;burst=null;
                phrasePeak=quietRmsSum=0;quietRmsCount=0;
                OpeningCount=ClosingCount=OpeningCompletedCount=ClosingCompletedCount=0;
            }
            public void Reset()
            {
                ClearEvents();active=false;frameCount=observedFrames=signalFrames=backgroundPosition=backgroundCount=0;
                frameEnergy=DetectionRms=0;noiseFloor=.00035;startupMinimum=double.MaxValue;
                backgroundCandidate=.00035;
                Array.Clear(background,0,background.Length);Array.Clear(backgroundSorted,0,backgroundSorted.Length);
            }
            // Entering/leaving Radio clears only its phrase/audio state, preserving
            // the background already measured while another preset was selected.
            public void Activate(){ClearEvents();active=true;}
            public void Deactivate(){ClearEvents();active=false;}
            void StartBurst(bool opening)
            {
                burst=opening?openingNoise:closingNoise;burstOpening=opening;burstPosition=0;
                if(opening)OpeningCount++;else ClosingCount++;
            }
            void BeginBurst(bool opening)
            {
                // Complete a closing burst even if the next phrase starts during
                // its100ms tail. The queue is bounded to one following burst.
                if(burst!=null){pendingBurst=opening?1:2;return;}
                StartBurst(opening);
            }
            static int Votes(int value){int count=0;for(;value!=0;value>>=1)count+=value&1;return count;}
            void LearnBackground(double rms)
            {
                // USB/WinMM can initially deliver digital zeros. They are not a
                // measurement of the acoustic background and must not poison it.
                if(rms<.00001)return;
                background[backgroundPosition]=rms;backgroundPosition=(backgroundPosition+1)%background.Length;
                if(backgroundCount<background.Length)backgroundCount++;
                if(observedFrames%10!=0)return;
                Array.Copy(background,backgroundSorted,backgroundCount);Array.Sort(backgroundSorted,0,backgroundCount);
                double candidate=Math.Max(.00005,Math.Min(.02,backgroundSorted[(backgroundCount-1)/5]));
                backgroundCandidate=candidate;
                double high=backgroundSorted[(backgroundCount-1)*4/5];
                bool quietContext=!active||(!open&&onsetEvidence==0)||quietSamples>=rate/10;
                // The low quantile resists syllables/clicks; do not train a new
                // high floor on continuous speech. Downward corrections are fast.
                if(candidate<noiseFloor)noiseFloor+=(candidate-noiseFloor)*.45;
                else if(quietContext&&candidate<=noiseFloor*2.5)noiseFloor+=(candidate-noiseFloor)*.15;
                // A settled new background can rise above an old near-zero
                // floor while Radio is already open. A stable low-energy
                // quantile may catch up even then, instead of freezing forever.
                else if(backgroundCount>=50&&high<.003&&high<=candidate*1.8)
                    noiseFloor+=(candidate*1.10-noiseFloor)*.30;
                noiseFloor=Math.Max(.00005,Math.Min(.02,noiseFloor));
            }
            void Frame()
            {
                double rms=Math.Sqrt(frameEnergy/frameCount);DetectionRms=rms;observedFrames++;
                bool realSignal=rms>=.00001;if(realSignal){signalFrames++;startupMinimum=Math.Min(startupMinimum,rms);}
                bool risingStart=realSignal&&signalFrames<=3&&rms>=.00055&&rms>Math.Max(.00005,startupMinimum)*1.6;
                // After a long zero prefix a clearly audible onset is likely a
                // first syllable; only the lower acoustic background is learned.
                double bootstrapLimit=observedFrames>=10?.0009:.003;
                bool bootstrap=realSignal&&signalFrames<=3&&rms<=bootstrapLimit&&!risingStart;
                if(bootstrap)noiseFloor=Math.Max(noiseFloor,rms);
                else if(risingStart)noiseFloor=Math.Max(.00005,Math.Min(noiseFloor,startupMinimum));
                if(active&&!bootstrap)
                {
                    if(!open)
                    {
                        onsetEvidence=rms>=OpeningThreshold?Math.Min(3,onsetEvidence+1):Math.Max(0,onsetEvidence-1);
                        if(onsetEvidence>=3){open=true;quietSamples=0;quietRmsSum=0;quietRmsCount=0;phrasePeak=rms;resumeMask=15;onsetEvidence=0;BeginBurst(true);}
                    }
                    else
                    {
                        resumeMask=((resumeMask<<1)|(rms>=ClosingThreshold?1:0))&15;
                        // At least30ms of renewed speech in40ms is required to
                        // reset a pause. A10–20ms click cannot postpone closing.
                        if(Votes(resumeMask)>=3){quietSamples=0;quietRmsSum=0;quietRmsCount=0;phrasePeak=Math.Max(phrasePeak,rms);}
                        else
                        {
                            quietSamples+=frameCount;
                            if(rms<ClosingThreshold){quietRmsSum+=rms;quietRmsCount++;}
                        }
                        if(quietSamples>=hangoverLength)
                        {
                            if(quietRmsCount>0&&quietRmsSum/quietRmsCount>=.00001)
                            {
                                noiseFloor=Math.Max(.00005,Math.Min(.02,Math.Min(quietRmsSum/quietRmsCount,backgroundCandidate)));
                            }
                            open=false;onsetEvidence=quietSamples=resumeMask=0;BeginBurst(false);
                        }
                    }
                }
                LearnBackground(rms);frameCount=0;frameEnergy=0;
            }
            public void Observe(double detectionBand)
            {
                frameEnergy+=detectionBand*detectionBand;frameCount++;
                if(frameCount>=frameLength)Frame();
            }
            public double Tick(double raw,double radioVoice,double detectionBand)
            {
                if(!active)Activate();
                DelayedDry=dryDelay[position];double delayedVoice=voiceDelay[position];dryDelay[position]=raw;voiceDelay[position]=radioVoice;
                position++;if(position==dryDelay.Length)position=0;
                Observe(detectionBand);double noise=0;
                if(burst!=null)
                {
                    noise=burst[burstPosition++];
                    if(burstPosition==burst.Length)
                    {
                        if(burstOpening)OpeningCompletedCount++;else ClosingCompletedCount++;
                        burst=null;burstPosition=0;
                        if(pendingBurst!=0){bool opening=pendingBurst==1;pendingBurst=0;StartBurst(opening);}
                    }
                }
                LastNoise=noise;return delayedVoice+noise;
            }
        }
        sealed class Biquad
        {
            readonly double b0,b1,b2,a1,a2;double z1,z2;
            public Biquad(int rate,double frequency,bool highPass)
            {
                frequency=Math.Min(frequency,rate*0.42);double w=2*Math.PI*frequency/rate,c=Math.Cos(w),alpha=Math.Sin(w)/(2*Math.Sqrt(0.5)),a0=1+alpha;
                b0=(highPass?(1+c)/2:(1-c)/2)/a0;b1=(highPass?-(1+c):1-c)/a0;b2=b0;a1=-2*c/a0;a2=(1-alpha)/a0;
            }
            public double Tick(double x){double y=b0*x+z1;z1=b1*x-a1*y+z2;z2=b2*x-a2*y;return y;}
            public void Reset(){z1=z2=0;}
        }

        sealed class PitchShifter
        {
            const int Size=1024,Step=128,Half=Size/2;
            readonly int rate;readonly double ratio;
            readonly double[] input=new double[Size],output=new double[Step],accumulation=new double[Size+Step];
            readonly double[] real=new double[Size],imaginary=new double[Size],window=new double[Size];
            readonly double[] lastPhase=new double[Half+1],synthesisPhase=new double[Half+1],magnitude=new double[Half+1],frequencySum=new double[Half+1];
            int rover=Size-Step;
            public PitchShifter(int rate,double ratio)
            {
                this.rate=rate;this.ratio=ratio;
                for(int i=0;i<Size;i++)window[i]=0.5-0.5*Math.Cos(2*Math.PI*i/Size);
            }
            public int BufferingSamples{get{return Size;}}
            public double Tick(double sample)
            {
                input[rover]=sample;double result=output[rover-(Size-Step)];rover++;
                if(rover==Size){rover=Size-Step;Transform();}
                return result;
            }
            void Transform()
            {
                for(int i=0;i<Size;i++){real[i]=input[i]*window[i];imaginary[i]=0;}
                Fft(real,imaginary,false);Array.Clear(magnitude,0,magnitude.Length);Array.Clear(frequencySum,0,frequencySum.Length);
                double expected=2*Math.PI*Step/Size,binFrequency=rate/(double)Size;
                for(int k=0;k<=Half;k++)
                {
                    double amplitude=Math.Sqrt(real[k]*real[k]+imaginary[k]*imaginary[k]),phase=Math.Atan2(imaginary[k],real[k]);
                    double difference=phase-lastPhase[k]-k*expected;lastPhase[k]=phase;
                    difference-=2*Math.PI*Math.Round(difference/(2*Math.PI));
                    double frequency=(k+difference*Size/(2*Math.PI*Step))*binFrequency;
                    int destination=(int)(k*ratio);
                    if(destination<=Half){magnitude[destination]+=amplitude;frequencySum[destination]+=frequency*ratio*amplitude;}
                }
                Array.Clear(real,0,real.Length);Array.Clear(imaginary,0,imaginary.Length);
                for(int k=0;k<=Half;k++)
                {
                    double frequency=magnitude[k]>1e-20?frequencySum[k]/magnitude[k]:k*binFrequency;
                    synthesisPhase[k]=(synthesisPhase[k]+2*Math.PI*frequency*Step/rate)%(2*Math.PI);
                    real[k]=magnitude[k]*Math.Cos(synthesisPhase[k]);imaginary[k]=(k==0||k==Half)?0:magnitude[k]*Math.Sin(synthesisPhase[k]);
                    if(k>0&&k<Half){real[Size-k]=real[k];imaginary[Size-k]=-imaginary[k];}
                }
                Fft(real,imaginary,true);
                // Periodic Hann squared sums to 3*overlap/8; overlap here is eight.
                for(int i=0;i<Size;i++)accumulation[i]+=real[i]*window[i]/3;
                Array.Copy(accumulation,0,output,0,Step);Array.Copy(accumulation,Step,accumulation,0,Size);Array.Clear(accumulation,Size,Step);
                Array.Copy(input,Step,input,0,Size-Step);
            }
            static void Fft(double[] re,double[] im,bool inverse)
            {
                int length=re.Length,j=0;
                for(int i=1;i<length;i++)
                {
                    int bit=length>>1;while((j&bit)!=0){j^=bit;bit>>=1;}j^=bit;
                    if(i<j){double value=re[i];re[i]=re[j];re[j]=value;value=im[i];im[i]=im[j];im[j]=value;}
                }
                for(int size=2;size<=length;size<<=1)
                {
                    double angle=(inverse?2:-2)*Math.PI/size,stepRe=Math.Cos(angle),stepIm=Math.Sin(angle);int half=size>>1;
                    for(int start=0;start<length;start+=size)
                    {
                        double wr=1,wi=0;
                        for(int k=0;k<half;k++)
                        {
                            int a=start+k,b=a+half;double tr=wr*re[b]-wi*im[b],ti=wr*im[b]+wi*re[b];
                            re[b]=re[a]-tr;im[b]=im[a]-ti;re[a]+=tr;im[a]+=ti;
                            double next=wr*stepRe-wi*stepIm;wi=wr*stepIm+wi*stepRe;wr=next;
                        }
                    }
                }
                if(inverse)for(int i=0;i<length;i++){re[i]/=length;im[i]/=length;}
            }
            public void Reset()
            {
                foreach(var values in new[]{input,output,accumulation,real,imaginary,lastPhase,synthesisPhase,magnitude,frequencySum})Array.Clear(values,0,values.Length);
                rover=Size-Step;
            }
        }
    }
}
