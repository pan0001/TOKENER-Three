using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TOKENER
{
    // Only period numbers, timestamps, an optional owner fingerprint and daily
    // aggregates. Never persist session scopes, raw replies, paths or messages.
    internal sealed class UsageCache
    {
        internal sealed class Period
        {
            public double Used;
            public int Minutes;
            public long Reset;
            internal static Period Copy(QuotaWindow w) => w==null ? null :
                new Period{Used=w.UsedPercent,Minutes=w.Minutes,Reset=w.ResetUtc?.Ticks??0};

            internal QuotaWindow Read(DateTime stamp,DateTime now)
            {
                if(!(Used>=0 && Used<=100) || Minutes<0 || Reset<0 || Reset>DateTime.MaxValue.Ticks)return null;
                var age=now-stamp;
                // Without a reset time a stale five-hour sample cannot outlive
                // five hours. Unknown and longer periods are capped at a day.
                if(Reset!=0 ? Reset<=now.Ticks || age.TotalDays>=7 :
                    age.TotalMinutes>=(Minutes==0 ? 1440 : Math.Min(1440,Minutes)))return null;
                return new QuotaWindow {UsedPercent=Used,Minutes=Minutes,
                    ResetUtc=Reset==0 ? (DateTime?)null : new DateTime(Reset,DateTimeKind.Utc)};
            }
        }

        internal sealed class Totals
        {
            public long At,End;
            public long?[] Days;
            public long[] Input,Output,Cache;

            // Align by the original local calendar date, including across midnight.
            internal TokenSeries Restore(int index,DateTime today)
            {
                int length=index==0 ? 60 : TokenSeries.Length;
                if(Days?.Length!=length || End<=0 || End>today.Ticks || End%TimeSpan.TicksPerDay!=0 ||
                    At<=0 || At>DateTime.UtcNow.AddMinutes(2).Ticks)return null;
                int shift=(today-new DateTime(End)).Days;
                if(shift>=length || (index!=0 && (Input?.Length!=length || Output?.Length!=length ||
                    Cache?.Length!=length)))return null;
                var series=new TokenSeries(today);
                for(int j=shift;j<length;j++)
                {
                    if(!Days[j].HasValue)continue;
                    if(Days[j]<0)return null;
                    int dest=TokenSeries.Length-length+j-shift;
                    if(index==0){series.Days[dest]=Days[j];series.Records++;continue;}
                    if(Input[j]<0 || Output[j]<0 || Cache[j]<0 ||
                        (decimal)Input[j]+Output[j]+Cache[j]!=Days[j].Value)return null;
                    series.Add(today.AddDays(dest-TokenSeries.Length+1),Input[j],Output[j],Cache[j]);
                }
                return series.Records>0 ? series : null;
            }
        }

        internal sealed class Slot
        {
            public string Owner;
            public long At;
            public Period First,Second;
            public Totals Tokens;

            internal ServiceReading Read(DateTime now,bool includeExpired=false)
            {
                if(At<=0 || At>now.AddMinutes(2).Ticks)return null;
                DateTime stamp=new DateTime(At,DateTimeKind.Utc);
                // Only the Claude history merger needs the deadlines as
                // observed, including a deadline that has just passed.
                var checkAt=includeExpired ? stamp : now;
                var a=First?.Read(stamp,checkAt);
                var b=Second?.Read(stamp,checkAt);
                if(a==null && b==null)return null;
                return new ServiceReading{State=ReadingState.Cached,At=stamp,Owner=Owner,Five=a,Week=b};
            }
        }

        readonly Slot[] slots={new Slot(),new Slot(),new Slot()};
        internal Slot this[int index]=>slots[index];
        readonly string file;
        readonly JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=64000,RecursionLimit=12};
        Task pending=Task.CompletedTask;
        internal bool Failed {get; private set;}
        internal static string FileName=>Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData),"TOKENER-Three","usage-v1.dat");
        internal UsageCache(string path)
        {
            file=path;
            try
            {
                var info=new FileInfo(path);
                if(!info.Exists || info.Length>128*1024 || (info.Attributes&FileAttributes.ReparsePoint)!=0)return;
                var bytes=ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(path)),null,
                    DataProtectionScope.CurrentUser);
                var saved=json.Deserialize<Slot[]>(Encoding.UTF8.GetString(bytes));
                if(saved?.Length!=3)return;
                for(int i=0;i<slots.Length;i++)slots[i]=saved[i]??new Slot();
            }
            catch(Exception){ /* An unreadable cache should never prevent startup. */ }
        }

        // Called on the UI thread. Serialize a stable snapshot, then encrypt
        // and replace the file on one ordered background queue.
        void Save()
        {
            string body;
            try {body=json.Serialize(slots);}
            catch(Exception){Failed=true;return;}
            pending=pending.ContinueWith(_=>{
                try
                {
                    var folder=Directory.CreateDirectory(Path.GetDirectoryName(file));
                    if((folder.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException();
                    var bytes=ProtectedData.Protect(Encoding.UTF8.GetBytes(body),null,DataProtectionScope.CurrentUser);
                    AtomicFile.Write(file,Convert.ToBase64String(bytes),false,true);
                    Failed=false;
                }
                catch(Exception){Failed=true;}
            },TaskScheduler.Default);
        }
        internal void Flush()=>pending.Wait(3000);

        internal void Clear(int index)
        {
            slots[index]=new Slot();
            Save();
        }
        internal void ClearTokens()
        {
            if(!slots.Any(s=>s.Tokens!=null))return;
            foreach(var s in slots)s.Tokens=null;
            Save();
        }
        internal void Store(int index,DateTime at,QuotaWindow first,QuotaWindow second,string owner=null)
        {
            var s=slots[index];
            bool Same(Period p,QuotaWindow q)=>p==null ? q==null : q!=null &&
                p.Used==q.UsedPercent && p.Minutes==q.Minutes && p.Reset==(q.ResetUtc?.Ticks??0);
            if(s.At==at.Ticks && s.Owner==owner && Same(s.First,first) && Same(s.Second,second))return;
            s.Owner=owner;
            s.At=at.Ticks;
            s.First=Period.Copy(first);
            s.Second=Period.Copy(second);
            Save();
        }
        internal void StoreDays(int index,DateTime at,DateTime day,long?[] days,TokenSeries local=null)
        {
            if(days==null || !days.Any(n=>n.HasValue) || (index!=0 && local?.Issues!=0))return;
            var slot=slots[index];
            slot.Tokens=new Totals{At=at.Ticks,End=day.Date.Ticks,Days=days,
                Input=local?.Input,Output=local?.Output,Cache=local?.Cache};
            Save();
        }
    }

    internal sealed partial class Meter
    {
        UsageCache savedUsage;
        bool verifyCache;
        readonly bool[] cachedDays=new bool[3];
        readonly DateTime[] dayStamps=new DateTime[3];
        bool CachedQuota(int i)=>i==0 ? data?.Cached==true :
            (i==1 ? google : claude).State==ReadingState.Cached;
        static string SavedAt(DateTime utc)
        {
            var local=utc.ToLocalTime();
            return Ui.T("缓存 · ","Saved · ")+local.ToString(local.Date==DateTime.Today?"HH:mm":"M/d HH:mm",Ui.Culture);
        }
        string TokenStamp=>SavedAt(dayStamps[tokenSource]);
        void LoadUsage(UsageCache cache)
        {
            savedUsage=cache;
            var now=DateTime.UtcNow;
            if(data==null)data=CachedCodex(now);
            google=cache[1].Read(now)??google;
            if(!claude.Snapshot)claude=cache[2].Read(now)??claude;
            RestoreDays();
            DrawWeek();
        }
        void RestoreDays()
        {
            if(savedUsage==null)return;
            if(!prefs.Shows("Tokens")){savedUsage.ClearTokens();return;}
            for(int i=0;i<3;i++)
            {
                var totals=savedUsage[i].Tokens;
                var series=totals?.Restore(i,DateTime.Today);
                if(series==null)continue;
                dayStamps[i]=new DateTime(totals.At,DateTimeKind.Utc);
                cachedDays[i]=true;
                if(i==0)
                {
                    weekEnd=series.End;
                    week=series.Days.Skip(TokenSeries.Length-60).ToArray();
                    statsSuccess=dayStamps[i];
                    weekError=true;
                }
                else localSeries[i]=series;
            }
        }

        QuotaSnapshot CachedCodex(DateTime now)
        {
            var row=savedUsage?[0].Read(now);
            if(row==null)return null;
            return new QuotaSnapshot{Cached=true,Source="缓存",UpdatedUtc=row.At,
                Scope=accountScope,Primary=row.Five,Secondary=row.Week};
        }

        QuotaSnapshot CodexFallback(QuotaSnapshot result)
        {
            if(result.NeedsLogin || result.Authoritative || requireOnline || savedUsage==null)return result;
            var cached=CachedCodex(DateTime.UtcNow);
            if(cached==null || (result.Source=="本地记录" && result.UpdatedUtc>=cached.UpdatedUtc))return result;
            return cached;
        }

        void StoreCodex(QuotaSnapshot value)
        {
            if(savedUsage==null || value?.Source!="Codex" || value.Cached || value.Error!=null)return;
            activity[0].Observe(DateTime.UtcNow,value.Primary,value.Secondary);
            var owner=value.CacheOwner??savedUsage[0].Owner;
            savedUsage.Store(0,value.UpdatedUtc,value.Primary,value.Secondary,owner);
        }

        ServiceReading ResolveQuota(int index,ServiceReading fresh,DateTime now)
        {
            if(savedUsage==null || fresh.Snapshot)return fresh;
            var slot=savedUsage[index];
            bool sameOrg=index==2 && fresh.Owner!=null && slot.Owner==fresh.Owner;
            if((fresh.State==ReadingState.Empty && !sameOrg) || (fresh.Owner!=null && slot.Owner!=null && fresh.Owner!=slot.Owner))
            {
                if(slot.At!=0 || slot.Owner!=null)
                {
                    savedUsage.Store(index,default(DateTime),null,null);
                    replays[index].Clear();
                    planners[index].Clear();
                    limitAlerts[index]=new Alerts();
                    petRings[index].Clear();
                }
                if(fresh.State==ReadingState.Empty)return fresh;
            }
            if(fresh.State==ReadingState.Ok && fresh.Current!=null)
            {
                savedUsage.Store(index,fresh.At,fresh.Five,fresh.Week,fresh.Owner??savedUsage[index].Owner);
                return fresh;
            }
            var row=savedUsage[index].Read(now);
            if(row==null)return fresh;
            row.History=fresh.History;
            return row;
        }

        // Re-evaluate cached periods even when a retry is still waiting or in flight.
        void ExpireSaved(DateTime now)
        {
            // Remove expired arcs immediately, even during a slow online poll.
            bool changed=now>=nextProviderReset;
            if(changed)nextProviderReset=DateTime.MaxValue;
            for(int i=0;i<3;i++)
            {
                if(!CachedQuota(i))continue;
                var previous=SnapshotFor(i);
                var row=savedUsage[i].Read(now);
                if((previous.Primary!=null)==(row?.Five!=null) && (previous.Secondary!=null)==(row?.Week!=null))continue;
                if(i==0)data=CachedCodex(now)??new QuotaSnapshot{Error=Ui.T("缓存已过期，等待同步。","Saved quota expired. Waiting to sync.")};
                else if(i==1)google=row??new ServiceReading{State=ReadingState.Old};
                else claude=row??new ServiceReading{State=ReadingState.Old};
                changed=true;
            }
            if(changed){Render();DrawWeek();}
        }

        void ApplyLocalDays(int index,TokenSeries value)
        {
            var previous=localSeries[index];
            bool good=value.Issues==0 && value.Records>0;
            // A partial scan can contain new usage. Show it with the partial
            // label, but save only complete totals for subsequent offline use.
            bool empty=value.Records==0;
            if(empty && previous?.Issues>0)
                previous=savedUsage?[index].Tokens?.Restore(index,DateTime.Today) ?? previous;
            bool keep=empty && previous?.Records>0;
            localSeries[index]=keep ? previous : value;
            cachedDays[index]=keep && previous.Issues==0 && dayStamps[index]!=default(DateTime);
            localChecked[index]=DateTime.UtcNow;
            if(!good)return;
            dayStamps[index]=localChecked[index];
            if(!ReferenceEquals(previous,value) || savedUsage?[index].Tokens==null)
                savedUsage?.StoreDays(index,dayStamps[index],value.End,value.Days,value);
            CheckBudget(index);
        }
    }
}
