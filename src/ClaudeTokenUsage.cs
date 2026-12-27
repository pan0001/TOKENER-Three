using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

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
        internal sealed class Sample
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

        static bool Has(byte[] bytes,int from,int n,string pattern)
        {
            int last=n-pattern.Length;
            for(int i=from;i<=last;i++)
            {
                if(bytes[i]!=34 || bytes[i+1]!=pattern[1])continue;
                int j=2;
                while(j<pattern.Length && bytes[i+j]==pattern[j])j++;
                if(j==pattern.Length)return true;
            }
            return false;
        }

        static Sample Project(MemoryStream line,DataContractJsonSerializer json,bool audit,bool requireDesktop)
        {
            // Work directly on the UTF-8 line, avoiding a second full-size copy
            // when deserializing a large message. Ignore unrelated JSONL rows.
            var bytes=line.GetBuffer();
            int n=(int)line.Length;
            if(!Has(bytes,0,n,"\"usage\"") || (!Has(bytes,0,n,"\"assistant\"") && !(audit && Has(bytes,0,n,"\"result\""))))return null;
            int offset=n>=3 && bytes[0]==239 && bytes[1]==187 && bytes[2]==191?3:0;
            Entry item;
            using(var input=new MemoryStream(bytes,offset,n-offset,false))item=json.ReadObject(input) as Entry;
            if(item==null || (item.Type!="assistant" && (!audit || item.Type!="result")))return null;
            // Desktop and the independently launched CLI share the projects
            // directory. An unmarked or CLI message does not prove Desktop usage.
            if(requireDesktop && item.EntryPoint!="claude-desktop")return null;
            bool summary=item.Type=="result";
            if(!summary && item.Message?.Model=="<synthetic>")return null;
            var u=summary?item.Usage:item.Message?.Usage;
            if(u==null || (u.Input==null && u.Output==null) || u.Input<0 || u.Output<0 || u.Read<0 || u.Write<0)return null;
            if(!DateTimeOffset.TryParse(item.Timestamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var stamp))return null;
            string key=summary ? item.Id : item.Message?.Id ?? item.Request ?? item.Id;
            if(string.IsNullOrWhiteSpace(key) || key.Length>256)return null;
            return new Sample{ Key=(summary?"r:":"m:")+key, Date=stamp.LocalDateTime.Date,
                Input=checked((u.Input??0)+(u.Write??0)),Output=u.Output??0,Cache=u.Read??0 };
        }

        // Only projected counters and file positions live in memory. Never retain
        // a line, prompt or response. A missing file disappears from the next index.
        internal sealed class LogIndex
        {
            internal long Length,Offset,Written,Created;
            internal bool DesktopOnly,HasMessages,Invalid;
            internal string Boundary;
            internal Dictionary<string,Sample> Rows=new Dictionary<string,Sample>(StringComparer.Ordinal);
            internal Sample Tail;
            internal void Put(Sample row)
            {
                if(row==null)return;
                bool summary=row.Key.StartsWith("r:",StringComparison.Ordinal);
                if(summary && HasMessages)return;
                if(!summary && !HasMessages){Rows.Clear();HasMessages=true;}
                if(summary || !Rows.TryGetValue(row.Key,out var old) || row.Output>=old.Output)
                    Rows[row.Key]=row;
            }
        }

        // Check both ends of the old prefix before trusting an append. On a
        // replacement, truncation or rewrite, rebuild just this file.
        static string Boundary(FileStream file,long offset)
        {
            int start=(int)Math.Min(1024,offset);
            int end=(int)Math.Min(1024,offset-start);
            var probe=new byte[start+end];
            file.Position=0;
            if(file.Read(probe,0,start)!=start)throw new EndOfStreamException();
            file.Position=offset-end;
            if(file.Read(probe,start,end)!=end)throw new EndOfStreamException();
            using(var hash=System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(probe));
        }

        static LogIndex Scan(FileInfo file,bool desktop,LogIndex prior,DataContractJsonSerializer json,
            byte[] chunk,MemoryStream line,ref int issues)
        {
            bool audit=file.Name=="audit.jsonl";
            using(var input=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete,4096,FileOptions.SequentialScan))
            {
                long size=input.Length;
                var log=new LogIndex{Length=size,Written=file.LastWriteTimeUtc.Ticks,
                    Created=file.CreationTimeUtc.Ticks,DesktopOnly=desktop};
                if(prior!=null && size>prior.Length && desktop==prior.DesktopOnly &&
                    prior.Created==log.Created && prior.Boundary==Boundary(input,prior.Offset))
                {
                    log.Offset=prior.Offset;
                    log.HasMessages=prior.HasMessages;
                    log.Rows=new Dictionary<string,Sample>(prior.Rows,StringComparer.Ordinal);
                }
                input.Position=log.Offset;
                line.SetLength(0);
                const int limit=8*1024*1024;
                bool overflow=false,hasType=false,hasUsage=false;
                // Preserve the original 8 MiB limit. Large tool output and
                // uploads without accounting fields are not parser errors.
                var join=new byte[22];
                int carry=0;
                void CheckLarge(byte[] bytes,int from,int count)
                {
                    void Check(byte[] part,int start,int end)
                    {
                        hasType=hasType || Has(part,start,end,"\"assistant\"") ||
                            (audit && Has(part,start,end,"\"result\""));
                        hasUsage=hasUsage || Has(part,start,end,"\"usage\"");
                    }
                    if(carry!=0)
                    {
                        int take=Math.Min(count,11);
                        Buffer.BlockCopy(bytes,from,join,carry,take);
                        Check(join,0,carry+take);
                    }
                    Check(bytes,from,from+count);
                    carry=Math.Min(count,11);
                    Buffer.BlockCopy(bytes,from+count-carry,join,0,carry);
                }
                int before=issues;
                while(input.Position<size)
                {
                    int n=input.Read(chunk,0,(int)Math.Min(size-input.Position,chunk.Length));
                    if(n==0)throw new EndOfStreamException();
                    for(int p=0;p<n;)
                    {
                        int nl=Array.IndexOf(chunk,(byte)10,p,n-p);
                        int len=(nl<0?n:nl)-p;
                        if(!overflow && line.Length+len>limit)
                        {
                            overflow=true;
                            CheckLarge(line.GetBuffer(),0,(int)line.Length);
                        }
                        if(overflow)CheckLarge(chunk,p,len);
                        else line.Write(chunk,p,len);
                        if(nl<0)break;
                        if(overflow){if(hasType && hasUsage)issues++;}
                        else try {log.Put(Project(line,json,audit,desktop));}
                        catch(Exception){issues++;}
                        p=nl+1;
                        log.Offset=input.Position-n+p;
                        line.SetLength(0);
                        carry=0;
                        overflow=hasType=hasUsage=false;
                    }
                }
                // A writer may stop in the middle of a JSON object or UTF-8
                // character. Count a valid final row provisionally, then replay
                // from its first byte when more data arrives.
                if(overflow){if(hasType && hasUsage)issues++;}
                else if(line.Length!=0)
                {
                    try {log.Tail=Project(line,json,audit,desktop);}
                    catch(System.Runtime.Serialization.SerializationException){/* incomplete tail */}
                    catch(System.Xml.XmlException){/* incomplete tail */}
                }
                log.Invalid=before!=issues;
                log.Boundary=Boundary(input,log.Offset);
                return log;
            }
        }

        internal static TokenSeries ReadFiles(DateTime today,IEnumerable<FileInfo> files,ISet<string> projects=null,
            TokenSeries previous=null)
        {
            var data=new TokenSeries(today);
            var logs=data.ClaudeFiles=new Dictionary<string,LogIndex>(StringComparer.OrdinalIgnoreCase);
            var old=previous?.ClaudeFiles;
            bool unchanged=old!=null && previous.End==today.Date && previous.Issues==0;
            var json=new DataContractJsonSerializer(typeof(Entry));
            byte[] chunk=null;
            using(var line=new MemoryStream())
            foreach(var file in files)
            try
            {
                file.Refresh();
                string key=file.FullName;
                if(!TokenSeries.Safe(file) || file.LastWriteTime.Date<today.AddDays(1-TokenSeries.Length) ||
                    logs.ContainsKey(key))continue;
                bool desktop=projects?.Contains(key)==true;
                LogIndex prior=null;
                old?.TryGetValue(key,out prior);
                if(prior!=null && prior.Invalid)prior=null;
                if(prior!=null && prior.DesktopOnly==desktop && prior.Length==file.Length &&
                    prior.Written==file.LastWriteTimeUtc.Ticks && prior.Created==file.CreationTimeUtc.Ticks)
                {
                    logs[key]=prior;
                    continue;
                }
                unchanged=false;
                if(chunk==null)chunk=new byte[65536];
                logs[key]=Scan(file,desktop,prior,json,chunk,line,ref data.Issues);
            }
            catch(Exception){data.Issues++;}
            if(unchanged && data.Issues==0 && old.Count==logs.Count)return previous;
            data.Files=logs.Count;
            var seen=new Dictionary<string,Sample>(StringComparer.Ordinal);
            void Add(Sample row)
            {
                if(row.Key.StartsWith("r:",StringComparison.Ordinal) ||
                    !seen.TryGetValue(row.Key,out var prior) || row.Output>=prior.Output)seen[row.Key]=row;
            }
            foreach(var log in logs.Values)
            {
                bool tailMessage=log.Tail?.Key.StartsWith("m:",StringComparison.Ordinal)==true;
                if(log.HasMessages || !tailMessage)foreach(var row in log.Rows.Values)Add(row);
                if(log.Tail!=null && (tailMessage || !log.HasMessages))Add(log.Tail);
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
            var data=ReadFiles(today,files.OrderBy(f=>f.FullName,StringComparer.OrdinalIgnoreCase),
                projects,errors==0?previous:null);
            data.Issues+=errors;
            return data;
        }
    }
}
