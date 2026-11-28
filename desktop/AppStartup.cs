using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ZzzverDM30
{
    // Registry access is explicit; pure plan/matching helpers allow offline tests.
    internal static class AppStartup
    {
        public const string EntryName="Maono Pro";
        const string RunPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly string[] Names={EntryName,"DM30byZzzver","Zzzver DM30 RGB"};

        public static string Command(string executable)
        {
            return "\""+NormalizeExecutable(executable)+"\" --tray";
        }

        public static string NormalizeExecutable(string executable)
        {
            if(string.IsNullOrWhiteSpace(executable)||executable.IndexOfAny(new[]{'\"','\r','\n','\0'})>=0)
                throw new ArgumentException("Некорректный путь приложения.");
            string expanded=Environment.ExpandEnvironmentVariables(executable.Trim()).Replace('/','\\');
            if(!Path.IsPathRooted(expanded))throw new ArgumentException("Для автозапуска нужен полный путь приложения.");
            return Path.GetFullPath(expanded);
        }

        public static bool MatchesCommand(object value,string executable)
        {
            var command=value as string;if(string.IsNullOrWhiteSpace(command))return false;
            string path,args;command=command.Trim();
            if(command[0]=='\"')
            {
                int end=command.IndexOf('\"',1);if(end<2)return false;
                path=command.Substring(1,end-1);args=command.Substring(end+1).Trim();
            }
            else
            {
                var match=Regex.Match(command,@"^(\S+)\s+(.+)$");if(!match.Success)return false;
                path=match.Groups[1].Value;args=match.Groups[2].Value.Trim();
            }
            if(!string.Equals(args,"--tray",StringComparison.OrdinalIgnoreCase))return false;
            try{return string.Equals(NormalizeExecutable(path),NormalizeExecutable(executable),StringComparison.OrdinalIgnoreCase);}
            catch(ArgumentException){return false;}catch(NotSupportedException){return false;}catch(PathTooLongException){return false;}
        }

        // Returned keys are only changes: null means deletion. Unrelated entries stay untouched.
        public static Dictionary<string,object> PlanChanges(IDictionary<string,object> entries,string executable,bool enabled)
        {
            string command=Command(executable);object canonical;
            if(enabled&&entries.TryGetValue(EntryName,out canonical)&&canonical!=null&&!MatchesCommand(canonical,executable))
                throw new InvalidOperationException("В автозапуске Maono Pro указан другой файл. Сначала отключите автозапуск в той копии приложения, затем включите его здесь.");
            var result=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase);
            foreach(string name in Names)
            {
                object value;if(entries.TryGetValue(name,out value)&&MatchesCommand(value,executable))result[name]=null;
            }
            if(enabled)result[EntryName]=command;
            return result;
        }

        static Dictionary<string,object> ReadEntries(RegistryKey key)
        {
            var entries=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase);
            if(key!=null)foreach(string name in Names){object value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);if(value!=null)entries[name]=value;}
            return entries;
        }

        public static bool IsEnabled(string executable)
        {
            NormalizeExecutable(executable);
            using(var key=Registry.CurrentUser.OpenSubKey(RunPath))return ReadEntries(key).Any(pair=>MatchesCommand(pair.Value,executable));
        }

        public static void SetEnabled(string executable,bool enabled)
        {
            using(var key=Registry.CurrentUser.CreateSubKey(RunPath))
            {
                if(key==null)throw new IOException("Не удалось открыть автозапуск Windows.");
                var entries=ReadEntries(key);var changes=PlanChanges(entries,executable,enabled);
                var kinds=new Dictionary<string,RegistryValueKind>(StringComparer.OrdinalIgnoreCase);
                foreach(string name in changes.Keys)if(entries.ContainsKey(name))kinds[name]=key.GetValueKind(name);
                try
                {
                    foreach(var pair in changes)if(pair.Value==null)key.DeleteValue(pair.Key,false);else key.SetValue(pair.Key,pair.Value,RegistryValueKind.String);
                    key.Flush();var after=ReadEntries(key);
                    bool active=after.Any(pair=>MatchesCommand(pair.Value,executable));
                    if(active!=enabled||(enabled&&(!after.ContainsKey(EntryName)||!MatchesCommand(after[EntryName],executable))))
                        throw new IOException("Windows не подтвердил новое состояние автозапуска.");
                }
                catch(Exception failure)
                {
                    try
                    {
                        foreach(string name in changes.Keys)
                        {
                            object oldValue;if(entries.TryGetValue(name,out oldValue))key.SetValue(name,oldValue,kinds[name]);else key.DeleteValue(name,false);
                        }
                        key.Flush();
                    }
                    catch(Exception rollback){throw new IOException("Не удалось изменить автозапуск и полностью восстановить прежнюю запись. Повторно проверьте галочку. "+rollback.Message,failure);}
                    throw new IOException("Не удалось изменить автозапуск. Прежние записи восстановлены. "+failure.Message,failure);
                }
            }
        }
    }
}
