using System;
using ZzzverDM30;
internal static class HidRecoveryChecks
{
    static int checks;
    const string ReadTimeout="TimeoutError: ReadFile timed out; no automatic retry";
    static readonly DateTime Start=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);

    static void Check(bool condition,string name)
    {
        checks++;
        if(!condition)throw new Exception("HID recovery check "+checks+": "+name);
    }

    static void BoundedRecovery(string error)
    {
        var p=new HidRecoveryPolicy();DateTime t=Start;
        Check(!p.Tick(t,false,error,true),"schedule initial recovery");
        Check(!p.Tick(t.AddSeconds(1),false,error,true),"wait before initial recovery");
        Check(p.Tick(t.AddSeconds(2),false,error,true),"recover after two seconds");
        Check(p.Attempts==1,"record first attempt");
        Check(!p.Tick(t.AddSeconds(3),false,error,true),"schedule second recovery");
        Check(!p.Tick(t.AddSeconds(7),false,error,true),"wait five seconds");
        Check(p.Tick(t.AddSeconds(8),false,error,true),"second recovery after five seconds");
        Check(!p.Tick(t.AddSeconds(9),false,error,true),"schedule third recovery");
        Check(!p.Tick(t.AddSeconds(23),false,error,true),"wait fifteen seconds");
        Check(p.Tick(t.AddSeconds(24),false,error,true),"third recovery after fifteen seconds");
        Check(p.Attempts==3,"record three attempts");
        Check(!p.Tick(t.AddMinutes(5),false,error,true),"stop after three attempts");
        Check(!p.Tick(t.AddMinutes(6),true,null,true),"connected does not restart");
        Check(p.Attempts==3,"short connection does not reset budget");
        Check(!p.Tick(t.AddMinutes(6).AddSeconds(29),true,null,true),"wait thirty stable seconds");
        Check(p.Attempts==3,"twenty-nine seconds keeps budget");
        Check(!p.Tick(t.AddMinutes(6).AddSeconds(30),true,null,true),"stable connection does not restart");
        Check(p.Attempts==0,"thirty stable seconds reset budget");
        Check(!p.Tick(t.AddMinutes(7),false,error,true),"new failure schedules recovery again");
        Check(p.Tick(t.AddMinutes(7).AddSeconds(2),false,error,true),"new failure recovers after two seconds");
    }

    static int Main()
    {
        foreach(string error in new[]{ReadTimeout,ReadTimeout.ToLowerInvariant(),
            "SettingsError: Invalid parameter response route/opcode/checksum",
            "Parameter reply deadline expired; no query retry",
            "Read response does not match the requested registers"})
            Check(HidRecoveryPolicy.Recoverable(error),"accept recoverable read failure: "+error);
        foreach(string error in new[]{null,"","TimeoutError: WriteFile timed out; no automatic retry",
            "TimeoutError: unrelated operation timed out","ReadFile timed out; no automatic retry",
            "HidError: ReadFile timed out; no automatic retry","Invalid write acknowledgement checksum",
            "Factory reset submitted","CAPS is not supported"})
            Check(!HidRecoveryPolicy.Recoverable(error),"reject unrelated or write failure: "+error);

        BoundedRecovery("SettingsError: Invalid parameter response route/opcode/checksum");
        BoundedRecovery(ReadTimeout);

        var p=new HidRecoveryPolicy();DateTime t=Start;
        Check(!p.Tick(t,false,ReadTimeout,true),"schedule read timeout");
        Check(!p.Tick(t.AddSeconds(3),false,ReadTimeout,false),"busy state defers recovery");
        Check(p.Attempts==0,"busy state does not consume attempt");
        Check(p.Tick(t.AddSeconds(4),false,ReadTimeout,true),"recover once idle");

        p=new HidRecoveryPolicy();
        Check(!p.Tick(t,false,ReadTimeout,true),"schedule before user stop");
        Check(!p.Tick(t.AddSeconds(1),false,null,true),"user stop clears scheduled recovery");
        Check(!p.Tick(t.AddMinutes(1),false,null,true),"stopped state stays stopped");
        Check(p.Attempts==0,"user stop consumes no attempts");
        Check(!p.Tick(t.AddMinutes(2),false,ReadTimeout,true),"later failure starts a new delay");
        Check(!p.Tick(t.AddMinutes(2).AddSeconds(1),false,ReadTimeout,true),"new delay is not stale");
        Check(p.Tick(t.AddMinutes(2).AddSeconds(2),false,ReadTimeout,true),"later failure recovers normally");
        Console.WriteLine("{\"passed\":true,\"checks\":"+checks+",\"device_io\":false}");return 0;
    }
}
