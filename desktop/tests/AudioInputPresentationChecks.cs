using System;
using System.Collections.Generic;
using ZzzverDM30;
internal static class AudioInputPresentationChecks
{
    static int Main()
    {
        int checks=0;double percent;
        Action<bool> check=value=>{checks++;if(!value)throw new Exception("Input presentation check "+checks);};
        var state=new Dictionary<string,object>{{"input_name","Микрофон (2- DM30 USB Microphon"},{"routing",true},{"state","routing"},{"input_peak",.01f}};
        check(AudioInputPresentation.TryLevel(state,out percent)&&Math.Abs(percent-100.0/3)<.001);
        state["input_peak"]=0f;check(AudioInputPresentation.TryLevel(state,out percent)&&percent==0);
        state["input_peak"]=.1f;check(AudioInputPresentation.TryLevel(state,out percent)&&percent>60&&percent<70);
        state["routing"]=false;check(!AudioInputPresentation.TryLevel(state,out percent));
        state["test_active"]=true;state["test_state"]="playing";check(!AudioInputPresentation.TryLevel(state,out percent));
        state["test_state"]="recording";check(AudioInputPresentation.TryLevel(state,out percent));
        state["input_name"]="Headset";check(!AudioInputPresentation.TryLevel(state,out percent));
        state["input_name"]="DM30 USB";state["input_peak"]=float.NaN;check(!AudioInputPresentation.TryLevel(state,out percent));
        state["input_peak"]=float.PositiveInfinity;check(!AudioInputPresentation.TryLevel(state,out percent));
        state["input_peak"]=-1f;check(!AudioInputPresentation.TryLevel(state,out percent));
        state["input_peak"]=1f;check(AudioInputPresentation.TryLevel(state,out percent)&&percent==100);
        check(!AudioInputPresentation.TryLevel(null,out percent));
        Console.WriteLine("{\"passed\":true,\"checks\":"+checks+",\"audio_io\":false}");return 0;
    }
}
