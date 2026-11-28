using System;
namespace ZzzverDM30
{
    internal sealed class HidRecoveryPolicy
    {
        static readonly int[] Delays={2,5,15};
        DateTime? due,stableSince;public int Attempts{get;private set;}
        internal static bool Recoverable(string error)
        {
            string value=error??"";
            return value.IndexOf("Invalid parameter response",StringComparison.OrdinalIgnoreCase)>=0||
                   value.IndexOf("Parameter reply deadline expired",StringComparison.OrdinalIgnoreCase)>=0||
                   value.IndexOf("Read response does not match the requested registers",StringComparison.OrdinalIgnoreCase)>=0;
        }
        public bool Tick(DateTime now,bool connected,string error,bool mayRestart)
        {
            if(connected){due=null;if(!stableSince.HasValue)stableSince=now;if(now-stableSince.Value>=TimeSpan.FromSeconds(30))Attempts=0;return false;}
            stableSince=null;
            if(!Recoverable(error)){due=null;return false;}
            if(Attempts>=Delays.Length)return false;
            if(!due.HasValue){due=now.AddSeconds(Delays[Attempts]);return false;}
            if(!mayRestart||now<due.Value)return false;
            Attempts++;due=null;return true;
        }
    }
}
