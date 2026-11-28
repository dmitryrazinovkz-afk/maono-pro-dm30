using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal sealed class FakeCaptureDefaults : IVoiceSystemMicrophoneBackend
    {
        public const string A = "{0.0.1.00000000}.{11111111-1111-1111-1111-111111111111}";
        public const string B = "{0.0.1.00000000}.{22222222-2222-2222-2222-222222222222}";
        public const string C = "{0.0.1.00000000}.{33333333-3333-3333-3333-333333333333}";
        public const string Cable = "{0.0.1.00000000}.{44444444-4444-4444-4444-444444444444}";
        public const string Cable16 = "{0.0.1.00000000}.{55555555-5555-5555-5555-555555555555}";
        public readonly List<VoiceCaptureEndpoint> Devices = new List<VoiceCaptureEndpoint>
        {
            new VoiceCaptureEndpoint(A,"Микрофон DM30",false), new VoiceCaptureEndpoint(B,"Гарнитура",false),
            new VoiceCaptureEndpoint(C,"Другой микрофон",false),
            new VoiceCaptureEndpoint(Cable,VoiceSystemMicrophone.CableCaptureName,true),
            new VoiceCaptureEndpoint(Cable16,"CABLE Out 16ch (VB-Audio Virtual Cable)",true)
        };
        public readonly Dictionary<VoiceCaptureRole,string> Current = new Dictionary<VoiceCaptureRole,string>
        { {VoiceCaptureRole.Console,A}, {VoiceCaptureRole.Multimedia,A}, {VoiceCaptureRole.Communications,B} };
        public readonly List<string> Sets = new List<string>();
        public int Reads, Enumerations, ThrowClaimRole=-1, IgnoreClaimRole=-1, Coupling;
        public bool ThrowAfterMutation, BackupObservedBeforeEverySet=true;
        public string BackupPath;
        public Action<string,VoiceCaptureRole> BeforeSet;
        public VoiceCaptureEndpoint[] EnumerateActiveCapture() { Enumerations++; return Devices.ToArray(); }
        public string GetCaptureDefaultId(VoiceCaptureRole role) { Reads++; return Current[role]; }
        void Apply(string id,VoiceCaptureRole role)
        {
            Current[role]=id;
            if((Coupling==1||Coupling==2)&&role==VoiceCaptureRole.Console)Current[VoiceCaptureRole.Multimedia]=id;
            if((Coupling==2&&role==VoiceCaptureRole.Console)||Coupling==3)
                foreach(var item in new[]{VoiceCaptureRole.Console,VoiceCaptureRole.Multimedia,VoiceCaptureRole.Communications})Current[item]=id;
        }
        public void SetCaptureDefault(string id,VoiceCaptureRole role)
        {
            if (!VoiceSystemMicrophone.IsCaptureId(id)) throw new Exception("Noncapture setter attempted.");
            if (BackupPath!=null) BackupObservedBeforeEverySet &= File.Exists(BackupPath) && File.ReadAllText(BackupPath).Contains("Originals");
            if (BeforeSet!=null) BeforeSet(id,role);
            Sets.Add(role+":"+id);
            if (id==Cable && (int)role==ThrowClaimRole)
            {
                ThrowClaimRole=-1; if (ThrowAfterMutation) Apply(id,role);
                throw new IOException("Simulated setter failure.");
            }
            if (id==Cable && (int)role==IgnoreClaimRole) return;
            Apply(id,role);
        }
    }

    internal static class VoiceSystemMicrophoneTests
    {
        static int checks;
        static void Check(bool ok,string what) { checks++; if(!ok) throw new InvalidOperationException(what); }
        static VoiceSystemMicrophone Create(string directory,string name,out FakeCaptureDefaults backend,out string backup)
        {
            string project=Path.Combine(directory,name+"-"+Guid.NewGuid().ToString("N"));
            backend=new FakeCaptureDefaults(); backup=Path.Combine(project,"profiles","system-microphone.json"); backend.BackupPath=backup;
            return new VoiceSystemMicrophone(project,backend);
        }
        static bool Original(FakeCaptureDefaults fake) { return fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B; }
        static void Tests(string directory)
        {
            FakeCaptureDefaults fake; string file;
            var service=Create(directory,"normal",out fake,out file);
            Check(fake.Reads==0 && fake.Enumerations==0 && fake.Sets.Count==0 && !File.Exists(file),"constructor has no COM/file/device side effects");
            var snapshot=service.Snapshot();
            Check(snapshot.CableAvailable && !snapshot.HasBackup && !snapshot.OwnsAnyDefaults && snapshot.Error==null,"snapshot identifies exactly ordinary cable without ownership");
            Check(snapshot.Defaults.Length==3 && snapshot.Endpoints.Length==5 && fake.Sets.Count==0,"snapshot reads all full capture names/roles without changing defaults");
            var result=service.SetForVoiceCable(delegate{return false;});
            Check(!result.Success && fake.Sets.Count==0 && !File.Exists(file),"route guard precedes backup and any setter");
            result=service.SetForVoiceCable(delegate{return true;});
            Check(result.Success && result.Changed && !result.RequiresAttention && fake.Current.Values.All(id=>id==FakeCaptureDefaults.Cable),"claim readbacks all three capture roles");
            Check(fake.Sets.Count==3 && fake.BackupObservedBeforeEverySet,"validated durable backup precedes every setter");
            Check(!fake.Sets.Any(x=>x.Contains(FakeCaptureDefaults.Cable16)),"16ch device never selected");
            string json=File.ReadAllText(file);
            Check(json.Contains("Originals") && json.Contains("Микрофон DM30") && !json.Contains("Serial") && !json.Contains("audio"),"backup contains only roles/full friendly names/endpoint IDs/state");
            Check(Directory.GetFiles(Path.GetDirectoryName(file),"*.tmp").Length==0,"atomic write leaves no temporary file");
            snapshot=service.Snapshot(); Check(snapshot.HasBackup && snapshot.OwnsAllDefaults && snapshot.OwnsAnyDefaults,"owned backup reflected by snapshot");
            int count=fake.Sets.Count; result=service.SetForVoiceCable(delegate{return true;});
            Check(result.Success && !result.Changed && fake.Sets.Count==count,"repeated claim is idempotent and preserves originals");
            fake.Current[VoiceCaptureRole.Multimedia]=FakeCaptureDefaults.C;
            result=service.Restore();
            Check(result.Success && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.C && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B,"restore preserves newer external role selection");
            Check(!service.Snapshot().OwnsAnyDefaults,"successful restore releases ownership");
            count=fake.Sets.Count; Check(service.Restore().Success && fake.Sets.Count==count,"repeated restore makes no setter calls");
            var legacy=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(file));legacy.Remove("PendingReturns");File.WriteAllText(file,new JavaScriptSerializer().Serialize(legacy));
            Check(service.Snapshot().Error==null && service.Restore().Success && fake.Sets.Count==count,"existing Version1 inactive backup without pending metadata remains fully compatible");
            result=service.SetForVoiceCable(delegate{return true;}); Check(result.Success,"new explicit claim after restore uses current user defaults");
            result=service.Restore(); Check(result.Success && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.C,"new backup returns newly chosen physical role");

            service=Create(directory,"coupled-console-media",out fake,out file);fake.Coupling=1;fake.Current[VoiceCaptureRole.Multimedia]=FakeCaptureDefaults.B;
            result=service.SetForVoiceCable(delegate{return true;});
            Check(result.Success && fake.Sets.Count==2 && fake.Current.Values.All(id=>id==FakeCaptureDefaults.Cable),"Console implicitly changing Multimedia is accepted as already desired, not external drift");
            result=service.Restore();
            Check(result.Success && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.B && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B,"coupled restore returns mixed originals even when earlier setter changed the next role off Cable");
            service=Create(directory,"coupled-all-same",out fake,out file);fake.Coupling=2;fake.Current[VoiceCaptureRole.Communications]=FakeCaptureDefaults.A;
            result=service.SetForVoiceCable(delegate{return true;});
            Check(result.Success && fake.Sets.Count==1,"actual all-originals-DM30 case claims three linked roles with one native setter");
            result=service.Restore();
            Check(result.Success && fake.Current.Values.All(id=>id==FakeCaptureDefaults.A) && fake.Sets.Count==2,"same-original all-role coupling restores and readbacks all roles");
            service=Create(directory,"coupled-throw-rollback",out fake,out file);fake.Coupling=2;fake.ThrowClaimRole=0;fake.ThrowAfterMutation=true;
            result=service.SetForVoiceCable(delegate{return true;});
            Check(!result.Success && Original(fake) && !service.Snapshot().OwnsAnyDefaults,"rollback includes roles implicitly changed by a setter that threw after mutation");
            service=Create(directory,"coupled-preserve-external",out fake,out file);fake.Coupling=1;Check(service.SetForVoiceCable(delegate{return true;}).Success,"coupled external fixture claimed");
            fake.Current[VoiceCaptureRole.Multimedia]=FakeCaptureDefaults.C;result=service.Restore();
            Check(result.Success && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.C && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B,"an existing external choice is restored if Windows implicitly changes it during our owned-role restoration");
            service=Create(directory,"inseparable-mixed",out fake,out file);fake.Coupling=3;Check(service.SetForVoiceCable(delegate{return true;}).Success,"all-role provider fixture claimed");
            result=service.Restore();
            Check(!result.Success && result.RequiresAttention && !Original(fake) && File.ReadAllText(file).Contains("PendingReturns"),"an inseparable provider cannot falsely confirm mixed originals; pending physical-role repairs stay in backup");
            count=fake.Sets.Count;Check(!service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==count,"unresolved app-caused physical role changes cannot be overwritten by a new claim backup");
            Check(!service.Restore().Success,"a repeated restore still reports an unrepresentable mixed policy rather than a false no-op success");
            fake.Coupling=0;fake.Current[VoiceCaptureRole.Console]=FakeCaptureDefaults.C;result=service.Restore();
            Check(result.Success && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.C && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B,"pending repair survives retries and preserves a subsequent true external selection");

            foreach(bool mutate in new[]{false,true})
            {
                service=Create(directory,"rollback"+mutate,out fake,out file); fake.ThrowClaimRole=1; fake.ThrowAfterMutation=mutate;
                result=service.SetForVoiceCable(delegate{return true;});
                Check(!result.Success && Original(fake),"partial setter failure rolls back, including throw-after-mutation "+mutate);
                Check(!service.Snapshot().OwnsAnyDefaults && !service.Snapshot().OwnsAllDefaults,"rollback releases ownership "+mutate);
            }
            service=Create(directory,"readback",out fake,out file); fake.IgnoreClaimRole=2;
            result=service.SetForVoiceCable(delegate{return true;});
            Check(!result.Success && Original(fake),"silent setter/readback mismatch rolls back earlier roles");
            service=Create(directory,"route-stops",out fake,out file); int routeChecks=0;
            result=service.SetForVoiceCable(delegate{return ++routeChecks<3;});
            Check(!result.Success && Original(fake),"route failure between role changes triggers rollback");
            service=Create(directory,"route-final-readback",out fake,out file); routeChecks=0;
            result=service.SetForVoiceCable(delegate{return ++routeChecks<5;});
            Check(!result.Success && Original(fake),"route stopped after the final setter rolls back all roles");
            service=Create(directory,"external-change",out fake,out file); var changing=fake;
            fake.BeforeSet=delegate(string id,VoiceCaptureRole role){if(id==FakeCaptureDefaults.Cable && role==VoiceCaptureRole.Console)changing.Current[VoiceCaptureRole.Multimedia]=FakeCaptureDefaults.C;};
            result=service.SetForVoiceCable(delegate{return true;});
            Check(!result.Success && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.C && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.B,"external default change aborts claim and is preserved during rollback");
            service=Create(directory,"rollback-missing-original",out fake,out file); changing=fake; fake.ThrowClaimRole=1;
            fake.BeforeSet=delegate(string id,VoiceCaptureRole role){if(id==FakeCaptureDefaults.Cable && role==VoiceCaptureRole.Multimedia)changing.Devices.RemoveAll(x=>x.Id==FakeCaptureDefaults.A);};
            result=service.SetForVoiceCable(delegate{return true;});
            Check(!result.Success && result.RequiresAttention && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.Cable && service.Snapshot().OwnsAnyDefaults,"rollback never substitutes another mic when the exact original disappears, retaining recovery ownership");
            fake.Devices.Add(new VoiceCaptureEndpoint(FakeCaptureDefaults.A,"Микрофон DM30",false));
            Check(service.Restore().Success && Original(fake),"failed rollback can be retried after original reappears");
            service=Create(directory,"missing-original",out fake,out file); Check(service.SetForVoiceCable(delegate{return true;}).Success,"partial restore fixture claimed");
            fake.Devices.RemoveAll(x=>x.Id==FakeCaptureDefaults.B); count=fake.Sets.Count;
            result=service.SetForVoiceCable(delegate{return true;});
            Check(result.Success && !result.Changed && fake.Sets.Count==count && service.Snapshot().OwnsAllDefaults,"already owned cable resumes without requiring an offline former Bluetooth microphone, making no setters");
            result=service.Restore();
            Check(!result.Success && result.RequiresAttention && fake.Current[VoiceCaptureRole.Console]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Multimedia]==FakeCaptureDefaults.A && fake.Current[VoiceCaptureRole.Communications]==FakeCaptureDefaults.Cable,"restore skips missing exact original but restores available physical roles");
            Check(service.Snapshot().OwnsAnyDefaults && !service.Snapshot().OwnsAllDefaults,"partial restore retains ownership/recovery backup");
            fake.Devices.Add(new VoiceCaptureEndpoint(FakeCaptureDefaults.B,"Гарнитура",false)); Check(service.Restore().Success && Original(fake),"restore retries previously unavailable original without choosing fallback");
            service=Create(directory,"renamed-target",out fake,out file); Check(service.SetForVoiceCable(delegate{return true;}).Success,"identity fixture claimed");
            fake.Devices.RemoveAll(x=>x.Id==FakeCaptureDefaults.Cable); fake.Devices.Add(new VoiceCaptureEndpoint(FakeCaptureDefaults.Cable,"Другой виртуальный микрофон",true)); count=fake.Sets.Count;
            Check(!service.Restore().Success && fake.Sets.Count==count,"restore requires unchanged ordinary cable identity, not only a numeric/index match");
            service=Create(directory,"duplicate-cable",out fake,out file); fake.Devices.Add(new VoiceCaptureEndpoint("{0.0.1.00000000}.{66666666-6666-6666-6666-666666666666}",VoiceSystemMicrophone.CableCaptureName,true));
            Check(!service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==0,"ambiguous ordinary cable is rejected");
            service=Create(directory,"only-16",out fake,out file); fake.Devices.RemoveAll(x=>x.Id==FakeCaptureDefaults.Cable);
            Check(!service.Snapshot().CableAvailable && !service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==0,"16ch cable cannot replace the ordinary endpoint");
            service=Create(directory,"virtual-original",out fake,out file); fake.Current[VoiceCaptureRole.Console]=FakeCaptureDefaults.Cable16;
            Check(!service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==0,"nonphysical original rejected before claiming");
            service=Create(directory,"corrupt",out fake,out file); Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllText(file,"{bad");
            Check(service.Snapshot().Error!=null && !service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==0,"corrupt backup cannot be overwritten to hide recovery data");
            Check(!service.Restore().Success && fake.Sets.Count==0,"corrupt backup cannot write system defaults");
            service=Create(directory,"bad-backup",out fake,out file); Check(service.SetForVoiceCable(delegate{return true;}).Success,"tampering fixture claimed");
            json=File.ReadAllText(file); File.WriteAllText(file,json.Replace(FakeCaptureDefaults.A,"{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}")); count=fake.Sets.Count;
            Check(!service.Restore().Success && fake.Sets.Count==count,"render ID in tampered backup rejected before native setter");
            service=Create(directory,"save-fails",out fake,out file); Directory.CreateDirectory(file);
            Check(!service.SetForVoiceCable(delegate{return true;}).Success && fake.Sets.Count==0 && Original(fake),"failed atomic backup blocks every system change");
            Check(VoiceSystemMicrophone.IsCaptureId(FakeCaptureDefaults.A) && !VoiceSystemMicrophone.IsCaptureId("{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}") && !VoiceSystemMicrophone.IsCaptureId("0") && !VoiceSystemMicrophone.IsCaptureId(null),"capture endpoint identity is a validated GUID, never WinMM numeric/default/render");
            Check(VoiceSystemMicrophone.CleanName("  DM30\r\nName\0 ")=="DM30  Name","friendly names remove controls rather than exposing arbitrary JSON content");
        }
        public static int Main(string[] args)
        {
            string directory=Path.GetFullPath(args.Length>0?args[0]:"tmp/voice-system-microphone-tests"); Directory.CreateDirectory(directory);
            try
            {
                Tests(directory); string json=new JavaScriptSerializer().Serialize(new{passed=true,checks=checks,native_backend_used=false,audio_streams_opened=false,system_defaults_changed=false});
                File.WriteAllText(Path.Combine(directory,"report.json"),json);Console.WriteLine(json);return 0;
            }
            catch(Exception e){Console.WriteLine(e);return 1;}
        }
    }
}
