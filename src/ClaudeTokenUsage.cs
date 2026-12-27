using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace TOKENER
{
    internal static class ClaudeTokenUsage
    {
        // A projection of the local log. No contracts for prompt, tool or response
        // content. Only the daily count totals can be exported by the user.
        [DataContract] sealed class Counts
        {
            [DataMember(Name="input_tokens")] public long? Input { get; set; }
            [DataMember(Name="output_tokens")] public long? Output { get; set; }
            [DataMember(Name="cache_creation_input_tokens")] public long? Write { get; set; }
            [DataMember(Name="cache_read_input_tokens")] public long? Read { get; set; }
        }
        [DataContract] sealed class Message
        {
            [DataMember(Name="id")] public string Id { get; set; }
            [DataMember(Name="model")] public string Model { get; set; }
            [DataMember(Name="usage")] public Counts Usage { get; set; }
        }
        [DataContract] sealed class Entry
        {
            [DataMember(Name="entrypoint")] public string EntryPoint { get; set; }
            [DataMember(Name="type")] public string Type { get; set; }
            [DataMember(Name="timestamp")] public string Timestamp { get; set; }
            [DataMember(Name="uuid")] public string Id { get; set; }
            [DataMember(Name="requestId")] public string Request { get; set; }
            [DataMember(Name="message")] public Message Message { get; set; }
            [DataMember(Name="usage")] public Counts Usage { get; set; }
        }
        sealed class Sample
        {
            public string Key;
            public DateTime Date;
            public long Input,Output,Cache;
        }

        // Isolate inaccessible subdirectories. A long subagent path in one
        // project must never prevent discovery of the remaining projects.
        static void Sources(DirectoryInfo dir,int depth,bool desktop,List<FileInfo> files,ref int errors)
        {
            if(!TokenSeries.Safe(dir))return;
            try
            {
                foreach(var file in TokenSeries.Under(dir,"*.jsonl"))
                {
                    string name=Path.GetFileNameWithoutExtension(file.Name);
                    if(name=="audit" || Guid.TryParse(name,out _) ||
                        name.StartsWith("agent-",StringComparison.Ordinal) ||
                        (desktop && name.StartsWith("local_",StringComparison.Ordinal)))
                        files.Add(file);
                }
                if(depth<=0)return;
                foreach(var child in dir.EnumerateDirectories())
                {
                    if(!TokenSeries.Safe(child) || child.Name=="skills-plugin" || child.Name=="outputs" ||
                        child.Name=="uploads" || child.Name=="tool-results" || child.Name=="artifacts")continue;
                    if(!desktop && depth<3 && child.Name!="subagents" && !Guid.TryParse(child.Name,out _)) continue;
                    if(desktop && depth<=2 && !child.Name.StartsWith("local_",StringComparison.Ordinal)
                        && !Guid.TryParse(child.Name,out _) && child.Name!="subagents")continue;
                    Sources(child,depth-1,desktop,files,ref errors);
                }
            }
            catch(Exception){errors++;}
        }

        static Sample Project(string line,DataContractJsonSerializer json,bool audit,bool requireDesktop,out bool summary)
        {
            summary=false;
            if(!line.Contains("\"usage\"") || (!line.Contains("\"assistant\"") && !(audit && line.Contains("\"result\""))))return null;
            Entry item;
            using(var bytes=new MemoryStream(Encoding.UTF8.GetBytes(line)))
                item=json.ReadObject(bytes) as Entry;
            if(item==null || (item.Type!="assistant" && (!audit || item.Type!="result")))return null;
            // Desktop and the independently launched CLI share the projects
            // directory. An unmarked or CLI message does not prove Desktop usage.
            if(requireDesktop && item.EntryPoint!="claude-desktop")return null;
            summary=item.Type=="result";
            if(!summary && item.Message?.Model=="<synthetic>")return null;
            var u=summary?item.Usage:item.Message?.Usage;
            if(u==null || (u.Input==null && u.Output==null) || u.Input<0 || u.Output<0 || u.Read<0 || u.Write<0)return null;
            if(!DateTimeOffset.TryParse(item.Timestamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var stamp))return null;
            string key=summary ? item.Id : item.Message?.Id ?? item.Request ?? item.Id;
            if(string.IsNullOrWhiteSpace(key) || key.Length>256)return null;
            return new Sample{ Key=(summary?"r:":"m:")+key, Date=stamp.LocalDateTime.Date,
                Input=checked((u.Input??0)+(u.Write??0)),Output=u.Output??0,Cache=u.Read??0 };
        }

        internal static TokenSeries ReadFiles(DateTime today,IEnumerable<FileInfo> files,ISet<string> projects=null)
        {
            var data=new TokenSeries(today);
            var seen=new Dictionary<string,Sample>(StringComparer.Ordinal);
            var json=new DataContractJsonSerializer(typeof(Entry));
            foreach(var file in files)
            {
                if(!TokenSeries.Safe(file) || file.LastWriteTime.Date<today.AddDays(1-TokenSeries.Length))continue;
                try
                {
                    bool audit=file.Name=="audit.jsonl",hasRows=false;
                    bool requireDesktop=projects?.Contains(file.FullName)==true;
                    var summaries=new List<Sample>();
                    data.Files++;
                    using(var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,
                        32768,FileOptions.SequentialScan))
                    using(var reader=new StreamReader(stream,Encoding.UTF8))
                    {
                        string line;
                        while((line=reader.ReadLine())!=null)
                        {
                            if(line.Length>8*1024*1024)
                            {
                                if(line.Contains("\"usage\"") && (line.Contains("\"assistant\"") ||
                                    (audit && line.Contains("\"result\""))))data.Issues++;
                                continue;
                            }
                            try
                            {
                                var row=Project(line,json,audit,requireDesktop,out bool summary);
                                if(row==null)continue;
                                if(summary){summaries.Add(row);continue;}
                                hasRows=true;
                                // A streamed reply can have multiple fragments with one message id.
                                if(!seen.TryGetValue(row.Key,out var prior) || prior.Output<=row.Output)
                                    seen[row.Key]=row;
                            }
                            catch(Exception){data.Issues++;}
                        }
                    }
                    // A result can contain the same assistant steps already counted.
                    if(!hasRows)foreach(var s in summaries)seen[s.Key]=s;
                }
                catch(Exception){data.Issues++;}
            }
            foreach(var row in seen.Values)data.Add(row.Date,row.Input,row.Output,row.Cache);
            return data;
        }

        internal static TokenSeries Read(DateTime today,TokenSeries previous=null)
        {
            string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string config=Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if(string.IsNullOrWhiteSpace(config))config=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".claude");
            var files=new List<FileInfo>();
            int errors=0;
            void Append(string folder,int depth,bool desktop)
            {
                if(!Path.IsPathRooted(folder) || folder.StartsWith(@"\\",StringComparison.Ordinal))return;
                try{Sources(new DirectoryInfo(@"\\?\"+Path.GetFullPath(folder)),depth,desktop,files,ref errors);}
                catch(Exception){errors++;}
            }
            Append(Path.Combine(config,"projects"),3,false);
            var projects=new HashSet<string>(files.Select(f=>f.FullName),StringComparer.OrdinalIgnoreCase);
            foreach(var root in new[]{
                Path.Combine(local,@"Claude-Data\claude_pzs8sxrjxfjjc"),
                Path.Combine(local,@"Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Claude")})
            foreach(var source in new[]{"claude-code-sessions","local-agent-mode-sessions"})
                Append(Path.Combine(root,source),4,true);
            // Reuse unchanged aggregates without repeatedly decoding all log lines.
            // Keep the signature in memory only. No paths or transcript content.
            files=files.Where(f=>f.LastWriteTime.Date>=today.Date.AddDays(1-TokenSeries.Length))
                .OrderBy(f=>f.FullName,StringComparer.OrdinalIgnoreCase).ToList();
            string stamp=string.Join("|",files.Select(f=>f.FullName.GetHashCode()+":"+f.Length+":"+f.LastWriteTimeUtc.Ticks));
            if(errors==0 && previous?.End==today.Date && previous.Issues==0 && previous.FileStamp==stamp)
                return previous;
            var data=ReadFiles(today,files,projects);
            data.FileStamp=stamp;
            data.Issues+=errors;
            return data;
        }
    }
}
