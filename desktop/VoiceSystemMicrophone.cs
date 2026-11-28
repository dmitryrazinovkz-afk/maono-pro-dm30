using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace ZzzverDM30
{
    internal enum VoiceCaptureRole { Console = 0, Multimedia = 1, Communications = 2 }

    internal sealed class VoiceCaptureEndpoint
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public bool IsVirtual { get; private set; }
        public VoiceCaptureEndpoint(string id, string name, bool isVirtual) { Id = id; Name = name; IsVirtual = isVirtual; }
    }
    internal sealed class VoiceCaptureDefault
    {
        public VoiceCaptureRole Role { get; internal set; }
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        public bool IsCable { get; internal set; }
    }
    internal sealed class VoiceSystemMicrophoneSnapshot
    {
        public bool CableAvailable { get; internal set; }
        public bool HasBackup { get; internal set; }
        public bool OwnsAnyDefaults { get; internal set; }
        public bool OwnsAllDefaults { get; internal set; }
        public string Error { get; internal set; }
        public VoiceCaptureEndpoint[] Endpoints { get; internal set; }
        public VoiceCaptureDefault[] Defaults { get; internal set; }
    }
    internal sealed class VoiceSystemMicrophoneResult
    {
        public bool Success { get; internal set; }
        public bool Changed { get; internal set; }
        public bool RequiresAttention { get; internal set; }
        public string Message { get; internal set; }
        public string[] Details { get; internal set; }
    }
    internal interface IVoiceSystemMicrophoneBackend
    {
        VoiceCaptureEndpoint[] EnumerateActiveCapture();
        string GetCaptureDefaultId(VoiceCaptureRole role);
        void SetCaptureDefault(string id, VoiceCaptureRole role);
    }

    // This controller changes CAPTURE defaults only. Normal/Robot/Vader/Radio
    // share the same running virtual stream; preset selection never calls it.
    internal sealed class VoiceSystemMicrophone
    {
        public const string CableCaptureName = "CABLE Output (VB-Audio Virtual Cable)";
        const string CapturePrefix = "{0.0.1.00000000}.";
        static readonly object Gate = new object();
        static readonly VoiceCaptureRole[] Roles = { VoiceCaptureRole.Console, VoiceCaptureRole.Multimedia, VoiceCaptureRole.Communications };
        readonly string backupPath;
        readonly IVoiceSystemMicrophoneBackend backend;

        // Public DTOs to the serializer, containing only endpoint GUIDs/names,
        // roles and transaction state. Never USB serials, audio or secrets.
        public sealed class SavedRole { public int Role { get; set; } public string Id { get; set; } public string Name { get; set; } }
        public sealed class PendingReturn { public int Role { get; set; } public string ExpectedId { get; set; } public string TargetId { get; set; } public string TargetName { get; set; } }
        public sealed class SavedDefaults
        {
            public int Version { get; set; }
            public bool Active { get; set; }
            public string CableId { get; set; }
            public string CableName { get; set; }
            public string UpdatedUtc { get; set; }
            public SavedRole[] Originals { get; set; }
            public PendingReturn[] PendingReturns { get; set; }
        }

        public VoiceSystemMicrophone(string projectPath) : this(projectPath, new CoreAudioCaptureDefaults()) { }
        internal VoiceSystemMicrophone(string projectPath, IVoiceSystemMicrophoneBackend native)
        {
            if (string.IsNullOrWhiteSpace(projectPath)) throw new ArgumentException("Не задана папка приложения.");
            if (native == null) throw new ArgumentNullException("native");
            backupPath = Path.Combine(Path.GetFullPath(projectPath), "profiles", "system-microphone.json"); backend = native;
        }
        internal static bool IsCaptureId(string id)
        {
            Guid value;
            return id != null && id.Length == CapturePrefix.Length + 38 && id.StartsWith(CapturePrefix, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(id.Substring(CapturePrefix.Length), "B", out value);
        }
        static string Key(string id)
        {
            if (!IsCaptureId(id)) throw new InvalidDataException("Получен недопустимый идентификатор устройства записи.");
            return CapturePrefix + Guid.Parse(id.Substring(CapturePrefix.Length)).ToString("B");
        }
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        internal static string CleanName(string name)
        {
            if (name == null) return "";
            var text = new StringBuilder(); foreach (char c in name) text.Append(char.IsControl(c) ? ' ' : c);
            string result = text.ToString().Trim();
            if (result.Length > 1024) throw new InvalidDataException("Слишком длинное имя аудиоустройства.");
            return result;
        }
        internal static bool IsKnownVirtualName(string name)
        {
            string value = (name ?? "").ToLowerInvariant();
            return value.Contains("vb-audio") || value.Contains("cable output") || value.Contains("cable input") || value.Contains("voicemeeter")
                || value.Contains("virtual") || value.Contains("виртуаль") || value.Contains("maono ai");
        }
        static bool IsCable(VoiceCaptureEndpoint endpoint)
        { return endpoint != null && endpoint.IsVirtual && IsCaptureId(endpoint.Id) && Same(endpoint.Name, CableCaptureName); }
        VoiceCaptureEndpoint[] Endpoints()
        {
            var result = backend.EnumerateActiveCapture();
            if (result == null) throw new InvalidDataException("Не удалось получить устройства записи.");
            var safe = result.Select(x => new VoiceCaptureEndpoint(Key(x.Id), CleanName(x.Name), x.IsVirtual || IsKnownVirtualName(x.Name))).ToArray();
            if (safe.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1)) throw new InvalidDataException("Неоднозначные идентификаторы устройств записи.");
            return safe;
        }
        VoiceCaptureEndpoint RequirePhysical(string id)
        {
            var device = Endpoints().SingleOrDefault(x => Same(x.Id, id));
            if (device == null || device.IsVirtual) throw new InvalidOperationException("Исходный физический микрофон сейчас недоступен; автоматическую замену не выбираю.");
            return device;
        }
        VoiceCaptureEndpoint RequirePinnedCable(string id)
        {
            var device = Endpoints().SingleOrDefault(x => Same(x.Id, id));
            if (!IsCable(device)) throw new InvalidOperationException("Сохранённый обычный CABLE Output сейчас недоступен или изменился.");
            return device;
        }
        Dictionary<VoiceCaptureRole, string> Defaults()
        {
            var result = new Dictionary<VoiceCaptureRole, string>(); foreach (var role in Roles) result[role] = Key(backend.GetCaptureDefaultId(role)); return result;
        }
        static SavedDefaults Validate(SavedDefaults data)
        {
            if (data == null || data.Version != 1 || data.Originals == null || data.Originals.Length != 3 || !Same(data.CableName, CableCaptureName))
                throw new InvalidDataException("Файл возврата системного микрофона повреждён или имеет другую версию.");
            data.CableId = Key(data.CableId); data.CableName = CableCaptureName;
            foreach (var role in Roles)
            {
                var matches = data.Originals.Where(x => x != null && x.Role == (int)role).ToArray();
                if (matches.Length != 1) throw new InvalidDataException("В файле возврата должны быть три разные роли записи.");
                var saved = matches[0]; saved.Id = Key(saved.Id); saved.Name = CleanName(saved.Name);
                if (Same(saved.Id, data.CableId) || IsKnownVirtualName(saved.Name)) throw new InvalidDataException("Файл возврата не содержит исходный физический микрофон.");
            }
            if (data.PendingReturns != null)
            {
                if (data.PendingReturns.Length > 3 || data.PendingReturns.Any(x => x == null) || data.PendingReturns.GroupBy(x => x.Role).Any(x => x.Count() != 1))
                    throw new InvalidDataException("Неверные незавершённые роли возврата.");
                foreach (var pending in data.PendingReturns)
                {
                    if (pending.Role < 0 || pending.Role > 2) throw new InvalidDataException("Неверная роль возврата.");
                    pending.ExpectedId = Key(pending.ExpectedId); pending.TargetId = Key(pending.TargetId); pending.TargetName = CleanName(pending.TargetName);
                    if (Same(pending.TargetId, data.CableId) || IsKnownVirtualName(pending.TargetName)) throw new InvalidDataException("Неверный физический микрофон для незавершённого возврата.");
                }
            }
            return data;
        }
        SavedDefaults ReadBackup(string path)
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 32768) throw new InvalidDataException("Слишком большой файл возврата системного микрофона.");
            try { return Validate(new JavaScriptSerializer().Deserialize<SavedDefaults>(File.ReadAllText(path, Encoding.UTF8))); }
            catch (InvalidDataException) { throw; }
            catch (Exception e) { throw new InvalidDataException("Не удалось проверить файл возврата системного микрофона.", e); }
        }
        void WriteBackup(SavedDefaults data)
        {
            Validate(data); data.UpdatedUtc = DateTime.UtcNow.ToString("o"); string directory = Path.GetDirectoryName(backupPath); Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, ".system-microphone-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(data));
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
                ReadBackup(temporary);
                if (File.Exists(backupPath)) File.Replace(temporary, backupPath, null); else File.Move(temporary, backupPath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        static SavedRole Original(SavedDefaults data, VoiceCaptureRole role) { return data.Originals.Single(x => x.Role == (int)role); }
        static VoiceSystemMicrophoneResult Result(bool success, bool changed, string message, List<string> details)
        { return new VoiceSystemMicrophoneResult { Success = success, Changed = changed, RequiresAttention = !success, Message = message, Details = details.ToArray() }; }
        static void RequireRoute(Func<bool> routeIsRunning)
        { if (routeIsRunning == null || !routeIsRunning()) throw new InvalidOperationException("Сначала должен успешно заработать поток DM30 → обычный CABLE Input."); }

        static void PreserveExternalChoices(Dictionary<VoiceCaptureRole, string> current, Dictionary<VoiceCaptureRole, string> expected,
            Dictionary<VoiceCaptureRole, string> targets, HashSet<VoiceCaptureRole> managed, List<string> details)
        {
            foreach (var role in Roles)
            {
                if (Same(current[role], expected[role])) continue;
                if (!Same(current[role], targets[role]))
                {
                    targets[role] = current[role]; managed.Remove(role);
                    details.Add(role + ": новый внешний выбор устройства сохранён.");
                }
                expected[role] = current[role];
            }
        }

        // Windows may link Console/Multimedia (and some policy providers link
        // all roles). Attribute only changes to this setter's exact requested
        // ID to that setter; other new IDs are external choices to preserve.
        // Two bounded passes can repair earlier roles changed by a later call.
        // A provider that cannot represent mixed originals must fail readback.
        bool RestoreTargets(SavedDefaults saved, Dictionary<VoiceCaptureRole, string> initial,
            Dictionary<VoiceCaptureRole, string> targets, HashSet<VoiceCaptureRole> managed, List<string> details)
        {
            var expected = new Dictionary<VoiceCaptureRole, string>(initial); bool success = true;
            for (int pass = 0; pass < 2; pass++)
            {
                bool wrote = false;
                foreach (var role in Roles)
                {
                    var current = Defaults(); PreserveExternalChoices(current, expected, targets, managed, details);
                    if (!managed.Contains(role) || Same(current[role], targets[role])) continue;
                    try
                    {
                        RequirePinnedCable(saved.CableId);
                        if (Same(targets[role], saved.CableId)) RequirePinnedCable(targets[role]); else RequirePhysical(targets[role]);
                        var immediatelyBefore = Defaults(); PreserveExternalChoices(immediatelyBefore, expected, targets, managed, details);
                        if (!managed.Contains(role) || Same(immediatelyBefore[role], targets[role])) continue;
                        string requested = targets[role]; wrote = true;
                        try { backend.SetCaptureDefault(requested, role); }
                        catch (Exception e) { success = false; details.Add(role + ": возврат требует внимания — " + e.Message); }
                        var after = Defaults();
                        foreach (var affected in Roles)
                        {
                            if (!Same(after[affected], immediatelyBefore[affected]))
                            {
                                if (Same(after[affected], requested)) managed.Add(affected);
                                else
                                {
                                    targets[affected] = after[affected]; managed.Remove(affected);
                                    details.Add(affected + ": внешний выбор во время возврата сохранён.");
                                }
                            }
                            expected[affected] = after[affected];
                        }
                    }
                    catch (Exception e) { success = false; details.Add(role + ": " + e.Message); }
                }
                if (!wrote) break;
            }
            var final = Defaults(); PreserveExternalChoices(final, expected, targets, managed, details);
            var pendingReturns = new List<PendingReturn>();
            foreach (var role in managed)
            {
                if (!Same(final[role], targets[role]))
                {
                    success = false; details.Add(role + ": Windows не подтвердила исходное устройство после связанных изменений ролей.");
                    string target = Same(targets[role], saved.CableId) ? Original(saved, role).Id : targets[role];
                    string name = Same(target, Original(saved, role).Id) ? Original(saved, role).Name : "Физический микрофон";
                    pendingReturns.Add(new PendingReturn { Role = (int)role, ExpectedId = final[role], TargetId = target, TargetName = name });
                }
                else details.Add(role + ": возврат подтверждён.");
            }
            saved.PendingReturns = pendingReturns.ToArray();
            return success;
        }

        public VoiceSystemMicrophoneSnapshot Snapshot()
        {
            lock (Gate)
            {
                var result = new VoiceSystemMicrophoneSnapshot { Endpoints = new VoiceCaptureEndpoint[0], Defaults = new VoiceCaptureDefault[0], HasBackup = File.Exists(backupPath) };
                try
                {
                    var devices = Endpoints(); result.Endpoints = devices; result.CableAvailable = devices.Count(IsCable) == 1;
                    var saved = ReadBackup(backupPath); var defaults = Defaults();
                    result.Defaults = Roles.Select(role => { var device = devices.FirstOrDefault(x => Same(x.Id, defaults[role])); return new VoiceCaptureDefault { Role = role, Id = defaults[role], Name = device == null ? "Недоступное устройство" : device.Name, IsCable = IsCable(device) }; }).ToArray();
                    bool targetExists = saved != null && saved.Active && devices.Any(x => Same(x.Id, saved.CableId) && IsCable(x));
                    result.OwnsAnyDefaults = targetExists && defaults.Values.Any(id => Same(id, saved.CableId));
                    result.OwnsAllDefaults = targetExists && defaults.Values.All(id => Same(id, saved.CableId));
                }
                catch (Exception e) { result.Error = e.Message; }
                return result;
            }
        }

        public VoiceSystemMicrophoneResult SetForVoiceCable(Func<bool> routeIsRunning)
        {
            lock (Gate)
            {
                var details = new List<string>(); var attempted = new List<VoiceCaptureRole>();
                SavedDefaults saved = null; Dictionary<VoiceCaptureRole, string> before = null; bool changed = false, backupWritten = false;
                try
                {
                    RequireRoute(routeIsRunning); var devices = Endpoints(); var candidates = devices.Where(IsCable).ToArray();
                    if (candidates.Length != 1) throw new InvalidOperationException("Нужен ровно один обычный CABLE Output (не 16ch).");
                    var cable = candidates[0]; before = Defaults(); saved = ReadBackup(backupPath);
                    if (saved != null && saved.Active && saved.PendingReturns != null && saved.PendingReturns.Any(x => !Same(x.ExpectedId, saved.CableId) && Same(before[(VoiceCaptureRole)x.Role], x.ExpectedId)))
                        throw new InvalidOperationException("Не завершён возврат связанных ролей Windows. Сначала завершите отключение общего микрофона.");
                    bool resume = saved != null && saved.Active && before.Values.Any(id => Same(id, saved.CableId));
                    if (resume)
                    {
                        if (!Same(saved.CableId, cable.Id)) throw new InvalidOperationException("Виртуальный кабель сменил идентификатор. Сначала восстановите прежние системные настройки.");
                        foreach (var role in Roles)
                        {
                            var original = Original(saved, role);
                            if (!Same(before[role], saved.CableId))
                            {
                                if (!Same(before[role], original.Id)) throw new InvalidOperationException("Системный микрофон изменён вне Maono Pro. Сначала выключите общий режим, сохранив этот выбор.");
                                RequirePhysical(original.Id);
                            }
                        }
                    }
                    else
                    {
                        var originals = new List<SavedRole>();
                        foreach (var role in Roles) { var original = RequirePhysical(before[role]); originals.Add(new SavedRole { Role = (int)role, Id = original.Id, Name = original.Name }); }
                        saved = new SavedDefaults { Version = 1, Active = true, CableId = cable.Id, CableName = CableCaptureName, Originals = originals.ToArray() };
                    }
                    WriteBackup(saved); backupWritten = true;
                    foreach (var role in Roles)
                    {
                        RequireRoute(routeIsRunning); RequirePinnedCable(saved.CableId);
                        string current = Key(backend.GetCaptureDefaultId(role));
                        if (Same(current, saved.CableId)) continue;
                        if (!Same(current, before[role])) throw new InvalidOperationException("Системный микрофон изменился во время включения; отменяю переключение.");
                        attempted.Add(role); backend.SetCaptureDefault(saved.CableId, role); changed = true;
                        if (!Same(Key(backend.GetCaptureDefaultId(role)), saved.CableId)) throw new InvalidOperationException("Windows не подтвердила новую роль записи " + role + ".");
                    }
                    RequireRoute(routeIsRunning); var after = Defaults();
                    if (Roles.Any(role => !Same(after[role], saved.CableId))) throw new InvalidOperationException("Windows не подтвердила виртуальный микрофон для всех трёх ролей.");
                    details.Add("Обычный CABLE Output подтверждён для Console, Multimedia и Communications; устройства вывода не менялись.");
                    return Result(true, changed, "Общий микрофон Maono Pro включён.", details);
                }
                catch (Exception e)
                {
                    details.Add(e.Message);
                    if (saved != null && before != null && backupWritten)
                    {
                        try
                        {
                            var current = Defaults(); var targets = new Dictionary<VoiceCaptureRole, string>(current);
                            var managed = new HashSet<VoiceCaptureRole>();
                            foreach (var role in Roles)
                                if (!Same(before[role], saved.CableId) && Same(current[role], saved.CableId)) { managed.Add(role); targets[role] = before[role]; }
                            RestoreTargets(saved, current, targets, managed, details);
                        }
                        catch (Exception rollback) { details.Add("Возврат требует внимания — " + rollback.Message); }
                        try { saved.Active = Defaults().Values.Any(id => Same(id, saved.CableId)) || (saved.PendingReturns != null && saved.PendingReturns.Length > 0); WriteBackup(saved); }
                        catch (Exception backup) { details.Add("Файл возврата сохранён для повторной попытки: " + backup.Message); }
                    }
                    return Result(false, changed || attempted.Count > 0, "Не удалось включить общий микрофон; выполнен безопасный возврат доступных ролей.", details);
                }
            }
        }

        public VoiceSystemMicrophoneResult Restore()
        {
            lock (Gate)
            {
                var details = new List<string>(); bool changed = false, success = true;
                try
                {
                    var saved = ReadBackup(backupPath);
                    if (saved == null || !saved.Active) return Result(true, false, "Общий микрофон не назначен Maono Pro.", details);
                    var initial = Defaults(); var targets = new Dictionary<VoiceCaptureRole, string>(initial);
                    var managed = new HashSet<VoiceCaptureRole>();
                    foreach (var role in Roles)
                    {
                        if (Same(initial[role], saved.CableId)) { managed.Add(role); targets[role] = Original(saved, role).Id; }
                        else
                        {
                            var pending = saved.PendingReturns == null ? null : saved.PendingReturns.FirstOrDefault(x => x.Role == (int)role && Same(initial[role], x.ExpectedId));
                            if (pending != null) { managed.Add(role); targets[role] = pending.TargetId; }
                            else details.Add(role + ": текущий выбор пользователя сохранён.");
                        }
                    }
                    success = RestoreTargets(saved, initial, targets, managed, details);
                    changed = Roles.Any(role => !Same(initial[role], Key(backend.GetCaptureDefaultId(role))));
                    saved.Active = Defaults().Values.Any(id => Same(id, saved.CableId)) || (saved.PendingReturns != null && saved.PendingReturns.Length > 0);
                    if (saved.Active) success = false;
                    WriteBackup(saved);
                    return Result(success, changed, success ? "Исходные системные микрофоны восстановлены; ваш последующий выбор сохранён." : "Часть ролей ещё использует CABLE Output; подробности в диагностике.", details);
                }
                catch (Exception e) { details.Add(e.Message); return Result(false, changed, "Не удалось завершить возврат системного микрофона.", details); }
            }
        }
    }

    // Native implementation enumerates capture only and accepts capture-ID
    // syntax only. Setter ABI is the already verified PolicyConfig slot 13
    // used by hardware/set-realtek-speakers.ps1; no render setters are exposed.
    internal sealed class CoreAudioCaptureDefaults : IVoiceSystemMicrophoneBackend
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, uint states, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection { [PreserveSig] int GetCount(out uint count); [PreserveSig] int Item(uint index, out IMMDevice device); }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr result);
            [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
            [PreserveSig] int GetId(out IntPtr id);
            [PreserveSig] int GetState(out uint state);
        }
        [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format; public uint Id; }
        [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Value; }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count); [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value); [PreserveSig] int Commit();
        }
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
        [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved, uint flags);
        [DllImport("ole32.dll")] static extern void CoUninitialize();
        [DllImport("ole32.dll", ExactSpelling = true)] static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr instance);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)] delegate int SetEndpoint(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        static void Release(object value) { if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
        static string Id(IMMDevice device)
        {
            IntPtr id = IntPtr.Zero;
            try { Check(device.GetId(out id)); string value = Marshal.PtrToStringUni(id); if (!VoiceSystemMicrophone.IsCaptureId(value)) throw new InvalidDataException("Это не идентификатор устройства записи."); return value; }
            finally { if (id != IntPtr.Zero) Marshal.FreeCoTaskMem(id); }
        }
        static string Name(IMMDevice device)
        {
            IPropertyStore properties = null; PropVariant value = new PropVariant();
            try
            {
                Check(device.OpenPropertyStore(0, out properties)); var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
                Check(properties.GetValue(ref key, out value)); return VoiceSystemMicrophone.CleanName(value.Type == 31 ? Marshal.PtrToStringUni(value.Value) : "");
            }
            finally { PropVariantClear(ref value); Release(properties); }
        }
        public VoiceCaptureEndpoint[] EnumerateActiveCapture()
        {
            IMMDeviceEnumerator enumerator = null; IMMDeviceCollection devices = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator(); Check(enumerator.EnumAudioEndpoints(1, 1, out devices)); uint count; Check(devices.GetCount(out count)); var result = new List<VoiceCaptureEndpoint>();
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice device = null;
                    try { Check(devices.Item(i, out device)); string name = Name(device); result.Add(new VoiceCaptureEndpoint(Id(device), name, VoiceSystemMicrophone.IsKnownVirtualName(name))); }
                    finally { Release(device); }
                }
                return result.ToArray();
            }
            finally { Release(devices); Release(enumerator); }
        }
        public string GetCaptureDefaultId(VoiceCaptureRole role)
        {
            if ((int)role < 0 || (int)role > 2) throw new ArgumentOutOfRangeException("role"); IMMDeviceEnumerator enumerator = null; IMMDevice device = null;
            try { enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator(); Check(enumerator.GetDefaultAudioEndpoint(1, (int)role, out device)); return Id(device); }
            finally { Release(device); Release(enumerator); }
        }
        public void SetCaptureDefault(string id, VoiceCaptureRole role)
        {
            if (!VoiceSystemMicrophone.IsCaptureId(id) || (int)role < 0 || (int)role > 2) throw new ArgumentException("Допускаются только существующие устройства записи и три стандартные роли.");
            if (!EnumerateActiveCapture().Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Устройство записи больше не активно.");
            int initialized = CoInitializeEx(IntPtr.Zero, 0); IntPtr policy = IntPtr.Zero;
            try
            {
                if (initialized < 0 && initialized != unchecked((int)0x80010106)) Check(initialized);
                var clsid = new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"); var iid = new Guid("f8679f50-850a-41cf-9c72-430f290290c8");
                Check(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out policy)); IntPtr table = Marshal.ReadIntPtr(policy);
                var setter = (SetEndpoint)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, IntPtr.Size * 13), typeof(SetEndpoint)); Check(setter(policy, id, (int)role));
            }
            finally { if (policy != IntPtr.Zero) Marshal.Release(policy); if (initialized >= 0) CoUninitialize(); }
        }
    }
}
