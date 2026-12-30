using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Json=System.Collections.Generic.Dictionary<string,object>;

namespace TOKENER
{
    internal enum ReadingState { Loading, Ok, Missing, Empty, Old, Failed, Cached }
    internal struct ClaudePoint
    {
        internal DateTime Time;
        internal double Five,Week;
    }

    internal sealed class ServiceReading
    {
        internal QuotaWindow Five, Week;
        internal DateTime At;
        internal bool FromPanel, FromTray, Snapshot, Reused;
        internal string Owner;
        internal ClaudePoint[] History=Array.Empty<ClaudePoint>();
        internal ReadingState State;
        internal static QuotaWindow Limiting(QuotaWindow first,QuotaWindow second)
        {
            if(QuotaRow.Expired(first))first=null;
            if(QuotaRow.Expired(second))second=null;
            if(first==null)return second;
            return second!=null && second.UsedPercent>first.UsedPercent ? second : first;
        }
        bool Readable => State==ReadingState.Ok || State==ReadingState.Cached;
        internal QuotaWindow ActiveFive => Readable && !QuotaRow.Expired(Five) ? Five : null;
        internal QuotaWindow ActiveWeek => Readable && !QuotaRow.Expired(Week) ? Week : null;
        internal bool Complete => ActiveFive!=null && ActiveWeek!=null;
        internal QuotaWindow Current => Readable ? Limiting(Five,Week) : null;
        internal string Status(bool claude)
        {
            switch(State)
            {
                case ReadingState.Cached: return Ui.T("上次同步","Last sync");
                case ReadingState.Loading: return Ui.T("同步中","Syncing");
                case ReadingState.Missing: return claude ? Ui.T("打开 Claude 桌面版","Open Claude Desktop") : Ui.T("缺少 agy 命令","Install agy");
                case ReadingState.Old: return Ui.T("读数已过期","Reading expired");
                case ReadingState.Empty: return Ui.T("未提供百分比","No percentage");
                case ReadingState.Failed: return claude ? Ui.T("暂时无法读取","Read failed") : Ui.T("检查网络或登录","Check connection or sign-in");
                default: return Ui.T("等待额度刷新","Awaiting refresh");
            }
        }
    }

    // Never treat a local hint as proof of a new quota. A match can only
    // defer a scheduled CLI call until the last online sample is 15 min old.
    internal sealed class GoogleRefresh
    {
        internal const int MaxAge=900;
        string stamp;
        ServiceReading confirmed;

        internal ServiceReading Check(DateTime now,bool manual,bool observe,
            Func<string> fingerprint,Func<ServiceReading> query)
        {
            string current=null;
            if(observe)
            {
                try { current=fingerprint(); }
                catch(Exception) { /* No hint: fall back to an official query. */ }
            }
            bool Valid(QuotaWindow q)=>q?.ResetUtc==null || q.ResetUtc>now;
            if(!manual && current!=null && stamp==current && confirmed!=null &&
                confirmed.At<=now && (now-confirmed.At).TotalSeconds<MaxAge &&
                Valid(confirmed.Five) && Valid(confirmed.Week))
                return new ServiceReading { State=ReadingState.Cached,At=confirmed.At,
                    Five=confirmed.Five,Week=confirmed.Week,Reused=true };

            stamp=null;
            confirmed=null;
            var live=query();
            if(live.State==ReadingState.Ok && current!=null && live.Complete)
            {
                stamp=current;
                confirmed=live;
            }
            return live;
        }

        internal static DateTime Next(DateTime now,int seconds,ServiceReading row)
        {
            var next=PollActivity.Due(now,seconds,row);
            var deadline=row.At.AddSeconds(MaxAge);
            return row.Reused && deadline<next ? deadline : next;
        }
    }

    internal static class OtherQuotas
    {
        const int MaxChars=4*1024*1024;
        static readonly string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        static object Field(Json map,string key) => map!=null && map.TryGetValue(key,out var result) ? result : null;
        static Json Block(Json map,string key) => Field(map,key) as Json;
        static IEnumerable<Json> Rows(Json map,string key) => (Field(map,key) as object[] ?? Array.Empty<object>()).OfType<Json>();
        static Json Parse(string raw) => new JavaScriptSerializer { MaxJsonLength=MaxChars,RecursionLimit=24 }.DeserializeObject(raw) as Json;
        static ServiceReading Result(ReadingState state) => new ServiceReading {State=state};
        static bool Number(object raw,double max,out double value)
        {
            value=0;
            if(!(raw is int || raw is long || raw is decimal || raw is double)) return false;
            value=Convert.ToDouble(raw);
            return value>=0 && value<=max;
        }
        internal static ServiceReading ParseGoogle(string raw,DateTime utc)
        {
            var doc=Parse(raw);
            if(Field(doc,"status") as string!="SUCCESS") return Result(ReadingState.Failed);
            var groups=Rows(Block(Block(doc,"command"),"data"),"groups");
            var group=groups.FirstOrDefault(g=>string.Equals(Field(g,"name") as string,"Gemini Models",StringComparison.OrdinalIgnoreCase));
            var result=Result(ReadingState.Empty);
            foreach(var b in Rows(group,"buckets"))
            {
                string id=Field(b,"id") as string, period=Field(b,"window") as string;
                bool week=id=="gemini-weekly" && period=="weekly";
                if(!week && !(id=="gemini-5h" && period=="5h")) continue;
                if(!Number(Field(b,"remaining_fraction"),1,out var left)) continue;
                var w=new QuotaWindow {Minutes=week?10080:300,UsedPercent=(1-left)*100};
                if(Field(b,"reset_time") is string reset && reset.Length>0)
                {
                    if(!DateTimeOffset.TryParse(reset,System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal,out var dt) || dt.UtcDateTime<=utc) continue;
                    w.ResetUtc=dt.UtcDateTime;
                }
                if(week) result.Week=w; else result.Five=w;
                result.State=ReadingState.Ok;
                result.At=utc;
            }
            return result;
        }

        internal static ServiceReading ReadGoogle(string path=null)
        {
            // Use the official CLI's quota-only subcommand. Never invoke a prompt.
            string dir=AppDomain.CurrentDomain.BaseDirectory;
            path=path ?? Path.Combine(dir,"tools","agy.exe");
            if(!File.Exists(path)) path=Path.Combine(Local,"agy","bin","agy.exe");
            if(!File.Exists(path)) return Result(ReadingState.Missing);
            try
            {
                var start=new ProcessStartInfo(path,"usage --json"){
                    UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=dir,
                    RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,
                    StandardOutputEncoding=Encoding.UTF8
                };
                // This is a short-lived, quota-only Go process. Leave user
                // overrides intact and never change the desktop environment.
                if(start.EnvironmentVariables["GOMAXPROCS"]==null)start.EnvironmentVariables["GOMAXPROCS"]="2";
                if(start.EnvironmentVariables["GOMEMLIMIT"]==null)start.EnvironmentVariables["GOMEMLIMIT"]="88MiB";
                if(start.EnvironmentVariables["GOGC"]==null)start.EnvironmentVariables["GOGC"]="45";
                using(var proc=Process.Start(start))
                {
                    proc.StandardInput.Close();
                    var output=proc.StandardOutput.ReadToEndAsync();
                    var drain=proc.StandardError.BaseStream.CopyToAsync(Stream.Null,4096);
                    if(!proc.WaitForExit(25000))
                    {
                        try{proc.Kill();}catch(InvalidOperationException){}
                        return Result(ReadingState.Failed);
                    }
                    if(proc.ExitCode!=0 || !Task.WaitAll(new Task[]{output,drain},2000) || output.Result.Length>MaxChars)
                        return Result(ReadingState.Failed);
                    return ParseGoogle(output.Result,DateTime.UtcNow);
                }
            }
            catch(Exception){return Result(ReadingState.Failed);}
        }
        internal static ServiceReading ParseClaude(string raw,DateTime utc)
        {
            var d=Parse(raw);
            if(!Equals(Field(d,"version"),2)) return Result(ReadingState.Failed);
            // Do not walk back to a previous account if the latest sample is empty.
            var last=Rows(d,"samples").LastOrDefault();
            if(last==null) return Result(ReadingState.Empty);
            if(!Number(Field(last,"t"),253402300799999d,out double ms)) return Result(ReadingState.Failed);
            var at=DateTimeOffset.FromUnixTimeMilliseconds((long)ms).UtcDateTime;
            if(at>utc.AddMinutes(2)) return Result(ReadingState.Failed);
            var usage=Block(last,"u");
            QuotaWindow Window(string key,int minutes) =>
                Number(Field(usage,key),100,out double used) ? new QuotaWindow {Minutes=minutes,UsedPercent=used} : null;
            var row=new ServiceReading { At=at,Five=Window("fh",300),Week=Window("sd",10080) };
            // Do not mix organizations or impute empty readings as zero.
            var org=Field(last,"org") as string;
            row.Owner=QuotaReader.OwnerTag(org);
            var points=new Dictionary<DateTime,ClaudePoint>();
            if(!string.IsNullOrEmpty(org))
            foreach(var sample in Rows(d,"samples"))
            {
                if(!string.Equals(Field(sample,"org") as string,org,StringComparison.Ordinal) ||
                    !Number(Field(sample,"t"),ms,out double time))continue;
                var u=Block(sample,"u");
                if(!Number(Field(u,"fh"),100,out double five) || !Number(Field(u,"sd"),100,out double week))continue;
                var date=DateTimeOffset.FromUnixTimeMilliseconds((long)time).UtcDateTime;
                if(date<utc.AddDays(-31))continue;
                var local=date.ToLocalTime();
                if(!points.TryGetValue(local.Date,out var lastPoint) || local>=lastPoint.Time)
                    points[local.Date]=new ClaudePoint{Time=local,Five=five,Week=week};
            }
            row.History=points.Values.OrderByDescending(point=>point.Time).ToArray();
            row.FromTray=true;
            if(row.Five==null && row.Week==null) row.State=ReadingState.Empty;
            else if(utc-at>TimeSpan.FromMinutes(35))
            {
                row.State=ReadingState.Old;
                row.Five=row.Week=null;
            }
            else row.State=ReadingState.Ok;
            return row;
        }
        internal static ServiceReading ReadClaude(bool automatic=false,bool manual=false,ServiceReading previous=null)
        {
            var history=ReadHistory(out var version);
            var now=DateTime.UtcNow;
            // The menu or open page can be ahead of the desktop history.
            // Leave the newer, already timed reading in place until the next
            // file sample instead of reopening the menu on every poll.
            if(!manual && previous?.Owner!=null && previous.Owner==history.Owner &&
                history.Current!=null && history.At<previous.At && !ClaudeTray.NeedsRefresh(previous,now,false))
            {
                if(ClaudeTray.HistoryAhead(history,previous,now))return ClaudeTray.CopyTimes(history,previous);
                return history;
            }
            ClaudeTray.RestoreTimes(history,previous,now);
            try
            {
                bool needsTime=history.ActiveFive?.ResetUtc==null || history.ActiveWeek?.ResetUtc==null;
                if(manual || needsTime)
                {
                    var screen=ClaudePanel.Read();
                    if(screen!=null)
                    {
                        screen=ClaudeTray.WithDetails(history,screen,now);
                        ClaudeTray.RestoreTimes(screen,previous,now);
                        if(screen.Five.ResetUtc.HasValue && screen.Week.ResetUtc.HasValue)return screen;
                        if(!history.Complete || screen.Five.ResetUtc.HasValue || screen.Week.ResetUtc.HasValue)
                            history=screen;
                    }
                }
                if(automatic && ClaudeTray.NeedsRefresh(history,now,manual))
                    history=ClaudeTray.Refresh(history,manual,version);
            }
            catch(Exception){/* A busy tray must not prevent use of the local file. */}
            return ClaudeTray.RestoreTimes(history,previous,DateTime.UtcNow);
        }
        // During a tray refresh the file often stays unchanged for several
        // seconds. Skip intermediate parses only. Always read the final sample.
        internal static ServiceReading ReadHistory(out string version,string unchanged=null)
        {
            version=null;
            try
            {
                const string name="plan-usage-history.json";
                var roots=new[]{
                    Path.Combine(Local,@"Claude-Data\claude_pzs8sxrjxfjjc"),
                    Path.Combine(Local,@"Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Claude")
                };
                var file=roots.Select(s=>new FileInfo(Path.Combine(s,name))).Where(f=>f.Exists)
                    .OrderByDescending(f=>f.LastWriteTimeUtc).FirstOrDefault();
                if(file==null) return Result(ReadingState.Missing);
                if(file.Length>MaxChars || (file.Attributes & FileAttributes.ReparsePoint)!=0) return Result(ReadingState.Failed);
                version=file.FullName+"|"+file.CreationTimeUtc.Ticks+"|"+file.LastWriteTimeUtc.Ticks+"|"+file.Length;
                if(version==unchanged)return null;
                using(var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                using(var input=new StreamReader(stream,Encoding.UTF8))
                    return ParseClaude(input.ReadToEnd(),DateTime.UtcNow);
            }
            catch(Exception){return Result(ReadingState.Failed);}
        }
    }
}
