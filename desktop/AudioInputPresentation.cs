using System;
using System.Collections.Generic;

namespace ZzzverDM30
{
    internal static class AudioInputPresentation
    {
        // The PCM capture is independent of the HID controller. Silence is a
        // valid zero reading; an absent capture must not be shown as silence.
        public static bool TryLevel(IDictionary<string,object> voice,out double percent)
        {
            percent=0;if(voice==null)return false;
            object mic,running,state,testRunning,testState,peak;
            if(!voice.TryGetValue("input_name",out mic)||!(mic is string)||((string)mic).IndexOf("DM30",StringComparison.OrdinalIgnoreCase)<0)return false;
            bool route=voice.TryGetValue("routing",out running)&&running is bool&&(bool)running&&voice.TryGetValue("state",out state)&&(string)state=="routing";
            bool record=voice.TryGetValue("test_active",out testRunning)&&testRunning is bool&&(bool)testRunning&&voice.TryGetValue("test_state",out testState)&&(string)testState=="recording";
            if((!route&&!record)||!voice.TryGetValue("input_peak",out peak)||!(peak is float||peak is double||peak is int))return false;
            double value=Convert.ToDouble(peak);if(double.IsNaN(value)||double.IsInfinity(value)||value<0)return false;
            percent=value==0?0:Math.Max(0,Math.Min(100,(20*Math.Log10(value)+60)/60*100));return true;
        }
    }
}
