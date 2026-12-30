using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TOKENER
{
    // This is a physical working-set budget, not a managed heap limit.
    // Set it once on this process only. Never purge pages on a timer.
    internal static class ResidentBudget
    {
        const uint HardMax=4;
        internal const int Bytes=88*1024*1024;

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetProcessWorkingSetSizeEx(IntPtr process,out UIntPtr min,out UIntPtr max,out uint flags);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool SetProcessWorkingSetSizeEx(IntPtr process,UIntPtr min,UIntPtr max,uint flags);

        internal static bool Apply()
        {
            if(Environment.GetEnvironmentVariable("TOKENER_WORKING_SET")=="off")return false;
            IntPtr self=GetCurrentProcess();
            if(!GetProcessWorkingSetSizeEx(self,out var min,out var max,out var flags) ||
                min.ToUInt64()>=Bytes)return false;
            if((flags&HardMax)!=0 && max.ToUInt64()<=Bytes)return true;
            // Preserve an existing minimum policy. If the host/job refuses a
            // custom quota, keep running with its original defaults.
            return SetProcessWorkingSetSizeEx(self,min,new UIntPtr(Bytes),(flags&3)|HardMax);
        }
    }

    // Each service slows down independently. A manual request, changed
    // reading, open panel, budget alert or focus session restores its cadence.
    internal sealed class PollActivity
    {
        DateTime lastActive;
        double? first,second;
        internal void Touch(DateTime now){lastActive=now;}
        internal void Observe(DateTime now,QuotaWindow primary,QuotaWindow weekly)
        {
            if(first!=primary?.UsedPercent || second!=weekly?.UsedPercent)Touch(now);
            first=primary?.UsedPercent;
            second=weekly?.UsedPercent;
        }
        internal bool Quiet(DateTime now)
        {
            if(lastActive==default(DateTime) || lastActive>now)Touch(now);
            return (now-lastActive).TotalMinutes>=10;
        }
        internal static int Seconds(int index,bool idle,int interval=30)
        {
            if(index==1)return idle?600:180;
            if(index==2)return idle?120:30;
            return idle?Math.Min(interval*2,120):interval;
        }
        internal static DateTime Due(DateTime now,int seconds,ServiceReading row)
        {
            var next=now.AddSeconds(seconds);
            foreach(var q in new[]{row.Five,row.Week})
                if(q?.ResetUtc>now && q.ResetUtc.Value.AddSeconds(2)<next)
                    next=q.ResetUtc.Value.AddSeconds(2);
            return next;
        }
    }

    internal sealed partial class Meter
    {
        ServiceReading google=new ServiceReading(), claude=new ServiceReading();
        readonly GoogleRefresh googleRefresh=new GoogleRefresh();
        bool readingGoogle,readingClaude,manualClaude,manualGoogle;
        bool openingPanel;
        bool DeferPanel => clock.IsEnabled && !openingPanel && !panel.IsVisible;
        void RequestGoogle(DateTime now)
        {
            manualGoogle=true;
            if(readingGoogle)return;
            // Coalesce repeated clicks without losing a request in the cooldown.
            nextGoogle=lastGoogle<=now && (now-lastGoogle).TotalSeconds<10 ?
                lastGoogle.AddSeconds(10) : now;
        }
        void ScheduleGoogle(DateTime now,int seconds,bool reused)
        {
            // A real query already in progress satisfies a click. A hint
            // check does not, so immediately schedule one forced online read.
            manualGoogle=manualGoogle && reused;
            googleNormal=now.AddSeconds(seconds==300?300:180);
            nextGoogle=manualGoogle ? now : GoogleRefresh.Next(now,seconds,google);
        }
        DateTime nextGoogle,nextClaude,lastGoogle;
        readonly PollActivity[] activity={new PollActivity(),new PollActivity(),new PollActivity()};
        DateTime googleNormal,claudeNormal;
        bool Quiet(int index,DateTime now)
        {
            if((panel.IsVisible && !prefs.Presenting && tokenSource==index) || planners[index].Active!=null ||
                (HasGoals(index) && prefs.For(index).GoalAlerts))
                activity[index].Touch(now);
            return activity[index].Quiet(now);
        }
        static bool JustReset(QuotaWindow window,DateTime now)
        {
            if(window?.UsedPercent!=0 || window.Minutes<=0 || !(window.ResetUtc is DateTime reset) || reset<=now)
                return false;
            double elapsed=window.Minutes-(reset-now).TotalMinutes;
            return elapsed>=0 && elapsed<15;
        }

        bool CheckAfterReset(DateTime now) => data?.Source=="Codex" && !data.Cached &&
            (JustReset(data.Primary,now) || JustReset(data.Secondary,now));

        int CodexSeconds(DateTime now)
        {
            bool idle=Quiet(0,now);
            bool viewing=panel.IsVisible && tokenSource==0 && !settings && page!=View.CoffeePage && !prefs.Presenting;
            // A single weekly window can occupy either slot. Bound faster polling
            // to the start of the actual period, even across application restarts.
            if(viewing || CheckAfterReset(now))
                return Math.Min(15,Interval);
            return PollActivity.Seconds(0,idle && data?.HasWindows==true && !data.Cached,Interval);
        }

        DateTime NextCodexPoll(DateTime now)
        {
            if(lastPoll==DateTime.MinValue || lastPoll>now.AddSeconds(1) || pollStarted>lastPoll)
                return now;
            if(retryAt!=DateTime.MinValue)return retryAt;
            if(verifyAccount)return lastPoll.AddSeconds(3);
            if(resetSeen)return lastPoll.AddSeconds(10);
            // Measure the interval between starts. Leave breathing room after
            // a slow check, and never queue a second check while busy.
            var due=pollStarted.AddSeconds(CodexSeconds(now));
            var earliest=lastPoll.AddSeconds(5);
            return due<earliest ? earliest : due;
        }

        void ScheduleCodexRetry(DateTime now,bool retrySoon)
        {
            failures=Math.Min(failures+1,5);
            int delay=retrySoon ? Math.Min(60,5<<(failures-1)) :
                Math.Max(Interval,Math.Min(300,10<<failures));
            retryAt=now.AddSeconds(delay);
        }

        DateTime checkActivity;
        internal static readonly Brush Orange=Ink("#F4804C");
        internal static readonly Brush[] GoogleColors={Ink("#4285F4"),Ink("#EA4335"),Ink("#FBBC05"),Ink("#34A853")};
        static Brush Ink(string hex)
        {
            var ink=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            ink.Freeze();
            return ink;
        }

        // Explicit startup check for this local build. Only states, no account data.
        internal async void VerifyStartup()
        {
            verifyCache=true;
            FetchLocalTokens(false,false,1);
            FetchWeek();
            for(int i=0;i<18;i++)
            {
                await Task.Delay(2500);
                if(badge.Dispatcher.HasShutdownStarted) return;
                var state=new { Visible=badge.IsVisible, Compact=compactRings, RingCount=Enumerable.Range(1,3).Count(k=>B<Grid>("Disk"+k).IsVisible), BadgeWidth=badge.ActualWidth, BadgeHeight=badge.ActualHeight,
                    CachedQuotas=Enumerable.Range(0,3).Count(CachedQuota),
                    QuotaEntries=Enumerable.Range(0,3).Count(k=>savedUsage[k].Read(DateTime.UtcNow)!=null),
                    TokenEntries=Enumerable.Range(0,3).Count(k=>savedUsage[k].Tokens!=null),
                    CacheWriteFailed=savedUsage.Failed,
                    Codex=data?.HasWindows==true && !data.Cached, Google=google.State.ToString(), Claude=claude.State.ToString(),
                    ClaudeFiveReset=claude.ActiveFive?.ResetUtc!=null, ClaudeWeekReset=claude.ActiveWeek?.ResetUtc!=null,
                    FromUsagePage=claude.FromPanel, FromDesktopTray=claude.FromTray && claude.Current!=null, AutoTray=prefs.Shows("ClaudeTray"), Snapshot=claude.Snapshot, GoogleSegments=B<Canvas>("GoogleRing").Children.Count,
                    GeminiInner=B<Canvas>("GoogleFiveRing").IsVisible && google.ActiveFive!=null,
                    GeminiOuter=google.ActiveWeek!=null && prefs.Antigravity.Mode==0,
                    ClaudeInner=B<Ellipse>("ClaudeFiveTrack").IsVisible && claude.ActiveFive!=null,
                    ClaudeOuter=claude.ActiveWeek!=null && prefs.Claude.Mode==0,
                    ClaudeKnown=claude.Current!=null, ClaudeTokensChecked=localSeries[2]!=null, ClaudeTokensKnown=localSeries[2]?.Records>0, LocalSessions=QuotaReader.AllowSessions };
                try
                {
                    var folder=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TOKENER-Three");
                    System.IO.Directory.CreateDirectory(folder);
                    var file=System.IO.Path.Combine(folder,"startup.json");
                    AtomicFile.Write(file,new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(state),false,true);
                }
                catch(Exception) { break; }
                if(i>=3 && state.Visible && state.Codex && state.Google=="Ok" && state.ClaudeKnown &&
                    !state.Snapshot && state.CachedQuotas==0 && !localBusy[1] && !localBusy[2] && !loadingWeek)break;
            }
            verifyCache=false;
        }

        // Optional, time-limited reading transcribed by the user from a visible
        // usage page. Never save it to disk or let it replace a newer sample.
        internal void ImportSnapshot(string[] args)
        {
            var entry=args.FirstOrDefault(arg=>arg.StartsWith("/claude-snapshot=",StringComparison.Ordinal));
            if(entry==null) return;
            var values=entry.Substring(entry.IndexOf('=')+1).Split(',');
            if(values.Length!=5 || !long.TryParse(values[0],out long time) || time<=0 || time>253402300799 ||
                !int.TryParse(values[1],out int five) || !int.TryParse(values[2],out int week) ||
                five<0 || five>100 || week<0 || week>100 ||
                !long.TryParse(values[3],out long fiveReset) || !long.TryParse(values[4],out long weekReset) ||
                fiveReset<=time || fiveReset>time+6*3600 || weekReset<=time || weekReset>time+8*86400 || weekReset>253402300799) return;
            var stamp=DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime;
            if(stamp>DateTime.UtcNow || DateTime.UtcNow-stamp>TimeSpan.FromMinutes(35)) return;
            claude=new ServiceReading{At=stamp,State=ReadingState.Ok,Snapshot=true,
                Five=new QuotaWindow{Minutes=300,UsedPercent=five,ResetUtc=DateTimeOffset.FromUnixTimeSeconds(fiveReset).UtcDateTime},
                Week=new QuotaWindow{Minutes=10080,UsedPercent=week,ResetUtc=DateTimeOffset.FromUnixTimeSeconds(weekReset).UtcDateTime}};
        }

        void RefreshAll()
        {
            FetchLocalTokens(true);
            var now=DateTime.UtcNow;
            foreach(var service in activity)service.Touch(now);
            RequestGoogle(now);
            manualClaude=true;
            nextClaude=now;
            PollOthers(now);
            Refresh();
        }
        void PollOthers(DateTime now)
        {
            if(now>=checkActivity || checkActivity>now.AddSeconds(2))
            {
                checkActivity=now.AddSeconds(1);
                if(!manualGoogle && !Quiet(1,now) && googleNormal!=default(DateTime) && googleNormal<nextGoogle)nextGoogle=googleNormal;
                if(!Quiet(2,now) && claudeNormal!=default(DateTime) && claudeNormal<nextClaude)nextClaude=claudeNormal;
            }
            if(!readingGoogle && lastGoogle>now)RequestGoogle(now);
            if(now>=nextGoogle && !readingGoogle) FetchOther(true,now);
            if(now>=nextClaude && !readingClaude) FetchOther(false,now);
        }
        async void FetchOther(bool ag,DateTime now)
        {
            if(ag) { readingGoogle=true; lastGoogle=now; }
            else readingClaude=true;
            bool request=!ag && manualClaude;
            if(!ag)manualClaude=false;
            bool automatic=!ag && prefs.Shows("ClaudeTray") && !prefs.Presenting && !placement.Fullscreen &&
                !dialogOpen && (request || (!panel.IsVisible && !popup.IsVisible));
            bool force=ag && manualGoogle;
            if(ag)manualGoogle=false;
            bool observe=ag && prefs.Shows("Tokens") && !prefs.Presenting;
            var savedClaude=ag ? null : savedUsage?[2].Read(now,includeExpired:true);
            var reading=await Task.Run(()=>ag ?
                googleRefresh.Check(now,force,observe,()=>GeminiUsage.ActivityStamp(),()=>OtherQuotas.ReadGoogle()) :
                OtherQuotas.ReadClaude(automatic,request,savedClaude));
            if(badge.Dispatcher.HasShutdownStarted || badge.Dispatcher.HasShutdownFinished) return;
            now=DateTime.UtcNow;
            int service=ag?1:2;
            bool valid=reading.State==ReadingState.Ok;
            if(valid)activity[service].Observe(now,reading.Five,reading.Week);
            int seconds=PollActivity.Seconds(service,Quiet(service,now));
            if(ag)
            {
                readingGoogle=false;
                // Keep the original timestamp and cache marker. Never store
                // a deferred check as a successful sync or trigger quota alerts.
                google=reading.Reused?reading:ResolveQuota(1,reading,now);
                if(reading.Reused)lastGoogle=reading.At;
                bool healthy=valid || reading.Reused;
                ScheduleGoogle(now,healthy?seconds:300,reading.Reused);
            }
            else
            {
                readingClaude=false;
                claudeNormal=now.AddSeconds(30);
                nextClaude=manualClaude?now:PollActivity.Due(now,seconds,claude);
                FetchLocalTokens(request,true);
                bool sameOwner=claude.Owner!=null && claude.Owner==reading.Owner;
                bool older=sameOwner && reading.Current!=null &&
                    (reading.At<claude.At || (claude.Complete && !reading.Complete));
                if((claude.Snapshot || (sameOwner && claude.FromPanel) || older) && !reading.FromPanel && reading.At<=claude.At &&
                    now-claude.At<TimeSpan.FromMinutes(35) && claude.Current!=null && !ClaudeTray.HistoryAhead(reading,claude,now))
                {
                    if(tokenSource==2)Render();
                    return;
                }
                reading=ResolveQuota(2,reading,now);
                nextClaude=manualClaude?now:PollActivity.Due(now,seconds,reading);
                if(claude.At==reading.At && claude.State==reading.State && claude.FromTray==reading.FromTray &&
                    claude.FromPanel==reading.FromPanel && claude.Week?.ResetUtc==reading.Week?.ResetUtc &&
                    claude.Five?.ResetUtc==reading.Five?.ResetUtc && claude.Week?.UsedPercent==reading.Week?.UsedPercent &&
                    claude.Five?.UsedPercent==reading.Five?.UsedPercent)
                {
                    if(tokenSource==2)Render();
                    return;
                }
                claude=reading;
                if(tokenSource==2) DrawWeek();
            }
            if(ag && tokenSource==1 && analyzing)DrawWeek();
            ObserveProvider(ag?1:2);
            if(ag && HasGoals(1) && prefs.Antigravity.GoalAlerts)FetchLocalTokens(false,false,1);
            Render();
            placement.Update();
        }

        static string Compact(QuotaWindow window) => QuotaRow.Percent(window,true);
        string ServiceSummary(QuotaWindow codex) =>
            "Codex "+Compact(codex)+(CachedQuota(0)?"*":"")+" · Gemini "+Compact(RingValue(1,google))+
            (CachedQuota(1)?"*":"")+" · Claude "+Compact(RingValue(2,claude))+(CachedQuota(2)?"*":"");

        double availableWidth=double.PositiveInfinity;
        bool compactRings;
        bool NeedCompact => prefs.Format==0 && availableWidth<Math.Ceiling(252*Zoom);
        void FitRings(double space)
        {
            availableWidth=space;
            if(compactRings!=NeedCompact) LayoutRings();
        }

        void LayoutRings()
        {
            bool compactChanged=compactRings!=NeedCompact;
            compactRings=NeedCompact;
            if(compactChanged)FocusBadge(DateTime.UtcNow);
            bool rings=prefs.Format!=2, numbers=prefs.Format!=1;
            bool side=numbers && !compactRings;
            bool labels=prefs.Shows("Labels");
            int diameter=compactRings ? 32 : 31;
            for(int i=1;i<=3;i++)
            {
                B<Grid>("Disk"+i).ShowPart(rings);
                var box=B<Viewbox>(i==1?"RingBox":"RingBox"+i);
                box.Width=box.Height=diameter;
                var center=B<Viewbox>("LabelBox"+i);
                center.Width=i>1 && prefs.For(i-1).Mode==0 ? 16 : 23;
                center.ShowPart(compactRings);
                B<StackPanel>("Info"+i).ShowPart(side);
                B<StackPanel>("Info"+i).Margin=new Thickness(rings ? 4 : 0,0,0,0);
                B<TextBlock>("Tag"+i).ShowPart(labels);
            }
            var zoom=B<ScaleTransform>("BadgeZoom");
            zoom.ScaleX=zoom.ScaleY=Zoom;
            int group=6+(rings?diameter:0)+(side ? (rings ? 45 : 41) : 0);
            badge.Width=Math.Ceiling((6+3*group)*Zoom);
            if(!DeferPanel)UpdateBadgePreviews();
        }

        DateTime nextProviderReset=DateTime.MaxValue;
        void TrackReset(QuotaWindow window)
        {
            if(window?.ResetUtc is DateTime reset && reset<nextProviderReset)
                nextProviderReset=reset;
        }

        void RenderServices(QuotaWindow codex,bool local,bool show)
        {
            var values=new[]{codex,RingValue(1,google),RingValue(2,claude)};
            const double outerRadius=14.2, innerRadius=10.25;
            double innerStroke=RingStroke*.82;
            bool geminiDual=prefs.Antigravity.Mode==0;
            bool claudeDual=prefs.Claude.Mode==0;
            nextProviderReset=DateTime.MaxValue;
            TrackReset(google.ActiveFive);
            TrackReset(google.ActiveWeek);
            TrackReset(claude.ActiveFive);
            TrackReset(claude.ActiveWeek);

            DrawSolid("Outer",codex,outerRadius,RingStroke,Visuals.Brush("Outer"));
            // A missing period keeps its own dashed track, never the other period's value.
            DrawGoogle("GoogleRing",geminiDual ? google.ActiveWeek : values[1],outerRadius,RingStroke);
            B<Canvas>("GoogleFiveRing").ShowPart(geminiDual);
            if(geminiDual)DrawGoogle("GoogleFiveRing",google.ActiveFive,innerRadius,innerStroke);

            Brush claudeInk=SystemParameters.HighContrast ? Visuals.Brush("BarText") : Orange;
            DrawSolid("Inner",claudeDual ? claude.ActiveWeek : values[2],outerRadius,RingStroke,claudeInk);
            B<Ellipse>("ClaudeFiveTrack").ShowPart(claudeDual);
            B<Path>("ClaudeFive").ShowPart(claudeDual);
            if(claudeDual)DrawSolid("ClaudeFive",claude.ActiveFive,innerRadius,innerStroke,claudeInk);
            B<Path>("Outer").Opacity=local ? .65 : 1;
            P<CheckBox>("OptLabels").IsEnabled=prefs.Format!=1;
            for(int i=0;i<3;i++)
            {
                var w=values[i];
                bool cached=CachedQuota(i);
                B<Grid>("Disk"+(i+1)).Opacity=cached ? .68 : 1;
                string text=Compact(w)+(cached || (i==2 && claude.Snapshot) ? "*" : "");
                foreach(var key in new[]{"Value","Center"})
                {
                    var number=B<TextBlock>(key+(i+1));
                    number.Text=text;
                    number.Opacity=w==null ? .65 : cached || (i==0 && local) ? .76 : 1;
                    number.Foreground=Visuals.Brush(w?.IsLow==true ? "BarAlert" : "BarText");
                }
            }
            LayoutRings();
            if(DeferPanel)return;
            P<TextBlock>("PaletteName").Text=Visuals.PaletteName(prefs.Palette);
            string hint=Ui.T("Gemini 和 Claude 双周期显示时，内环为 5 小时，外环为每周。",
                "Gemini and Claude show 5h inside and weekly outside when both limits are selected.");
            string numberHint=Ui.T("数字显示剩余较少的一项。","Numbers show the lower remaining percentage.");
            P<TextBlock>("BarPreviewHint").Text=!show ? Ui.T("已隐藏，可从系统托盘打开","Hidden · open from tray") :
                prefs.Format==2 ? numberHint : prefs.Format==1 ? hint : hint+(Ui.En?" ":"")+numberHint;
            P<Rectangle>("BarPreview").Opacity=show ? 1 : .45;
        }

        void DrawSolid(string name,QuotaWindow window,double radius,double stroke,Brush color)
        {
            var path=B<Path>(name);
            var track=B<Ellipse>(name+"Track");
            track.StrokeThickness=path.StrokeThickness=stroke;
            track.Width=track.Height=2*radius+stroke;
            Canvas.SetLeft(track,16-track.Width/2);
            Canvas.SetTop(track,16-track.Height/2);
            path.Stroke=track.Stroke=color;
            track.StrokeDashArray=window==null ? PendingDashes : null;
            track.Opacity=window==null ? .62 : .22;
            Motion.Ring(path,radius,window==null ? 0 : 1-window.UsedPercent/100,window!=null,prefs.Counterclockwise);
        }

        void DrawGoogle(string name,QuotaWindow window,double radius,double stroke)
        {
            var ring=B<Canvas>(name);
            double fraction=window==null ? -1 : 1-window.UsedPercent/100;
            Brush contrast=SystemParameters.HighContrast ? Visuals.Brush("BarText") : null;
            var shape=Tuple.Create(fraction,stroke,prefs.Counterclockwise,contrast);
            if(shape.Equals(ring.Tag))return;
            ring.Tag=shape;
            ring.Children.Clear();
            bool reverse=prefs.Counterclockwise;
            Point At(double t) => new Point(16+(reverse?-1:1)*radius*Math.Sin(t*2*Math.PI),16-radius*Math.Cos(t*2*Math.PI));
            void Segment(double from,double to,int index,bool background)
            {
                var g=new StreamGeometry();
                using(var ctx=g.Open())
                {
                    ctx.BeginFigure(At(from),false,false);
                    ctx.ArcTo(At(to),new Size(radius,radius),0,false,
                        reverse?SweepDirection.Counterclockwise:SweepDirection.Clockwise,true,false);
                }
                g.Freeze();
                ring.Children.Add(new Path{Data=g,StrokeThickness=stroke,Stroke=contrast??GoogleColors[index],
                    Opacity=background ? (window==null ? .62 : .24) : 1,
                    StrokeDashArray=window==null ? PendingDashes : null});
            }
            for(int i=0;i<4;i++) Segment(i*.25,(i+1)*.25,i,true);
            // Divide the actual remaining arc into four equal brand colors.
            if(fraction>0)
                for(int i=0;i<4;i++) Segment(i*fraction/4,(i+1)*fraction/4,i,false);
        }
    }
}
