using System;
using ZzzverDM30;
internal static class HidRecoveryChecks
{
    static int Main()
    {
        int checks=0;Action<bool> check=x=>{checks++;if(!x)throw new Exception("HID recovery check "+checks);};
        DateTime t=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);string error="SettingsError: Invalid parameter response route/opcode/checksum";var p=new HidRecoveryPolicy();
        check(!p.Tick(t,false,error,true));check(!p.Tick(t.AddSeconds(1),false,error,true));check(p.Tick(t.AddSeconds(2),false,error,true));check(p.Attempts==1);
        check(!p.Tick(t.AddSeconds(3),false,error,true));check(!p.Tick(t.AddSeconds(7),false,error,true));check(p.Tick(t.AddSeconds(8),false,error,true));
        check(!p.Tick(t.AddSeconds(9),false,error,true));check(p.Tick(t.AddSeconds(24),false,error,true));check(p.Attempts==3);check(!p.Tick(t.AddMinutes(5),false,error,true));
        check(!p.Tick(t.AddMinutes(6),true,null,true));check(p.Attempts==3);check(!p.Tick(t.AddMinutes(6).AddSeconds(30),true,null,true));check(p.Attempts==0);
        p=new HidRecoveryPolicy();check(!p.Tick(t,false,error,true));check(!p.Tick(t.AddSeconds(3),false,error,false));check(p.Attempts==0);check(p.Tick(t.AddSeconds(4),false,error,true));
        foreach(string text in new[]{"Invalid write acknowledgement checksum","Factory reset submitted","CAPS is not supported",""})check(!HidRecoveryPolicy.Recoverable(text));
        check(HidRecoveryPolicy.Recoverable("Parameter reply deadline expired; no query retry"));
        Console.WriteLine("{\"passed\":true,\"checks\":"+checks+",\"device_io\":false}");return 0;
    }
}
