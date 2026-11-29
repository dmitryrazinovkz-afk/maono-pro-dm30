using System;
namespace ZzzverDM30
{
    // Offline candidate: retry complete stopped sessions, never a failed write.
    internal sealed class HidRecoveryPolicy
    {
        static readonly int[] Delays={2,5,15,60};
        DateTime? due,stableSince;
        public int Attempts{get;private set;}
        internal static bool Recoverable(string error)
        {
            string value=error??"";
            return value.IndexOf("Invalid parameter response",StringComparison.OrdinalIgnoreCase)>=0||
                   value.IndexOf("Parameter reply deadline expired",StringComparison.OrdinalIgnoreCase)>=0||
                   value.IndexOf("Read response does not match the requested registers",StringComparison.OrdinalIgnoreCase)>=0||
                   string.Equals(value,"TimeoutError: ReadFile timed out; no automatic retry",StringComparison.OrdinalIgnoreCase);
        }
        public bool Tick(DateTime now,bool connected,string error,bool mayRestart)
        {
            if(connected)
            {
                due=null;
                if(!stableSince.HasValue)stableSince=now;
                if(now-stableSince.Value>=TimeSpan.FromSeconds(30))Attempts=0;
                return false;
            }
            stableSince=null;
            if(!Recoverable(error)){due=null;return false;}
            int index=Math.Min(Attempts,Delays.Length-1);
            if(!due.HasValue){due=now.AddSeconds(Delays[index]);return false;}
            if(!mayRestart||now<due.Value)return false;
            if(Attempts<Delays.Length)Attempts++;
            due=null;
            return true;
        }
    }
}
