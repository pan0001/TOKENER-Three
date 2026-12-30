using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TOKENER;

namespace TOKENER
{
    partial class Meter
    {
        // In a separate process, exercise the real encrypted file without
        // starting a tray, opening a connection or writing back to the profile.
        internal void CheckSavedProfile()
        {
            LoadUsage(new UsageCache(UsageCache.FileName));
            for(int i=0;i<3;i++)
            {
                SelectSource(i);
                Render();
                bool visible=CachedQuota(i) && P<Border>("QuotaBox").Visibility==Visibility.Visible &&
                    B<TextBlock>("Value"+(i+1)).Text.EndsWith("*");
                bool stats=cachedDays[i] && ActiveDays?.Any(v=>v.HasValue)==true;
                Console.WriteLine("{0}: restored quota={1}, token history={2}",ShortName(i),visible,stats);
                if(!visible || !stats)throw new Exception("No saved data for "+ShortName(i));
            }
        }
        internal void TestCodexPolling(Action<bool,string> assert)
        {
            var now=DateTime.UtcNow;
            var week=new QuotaWindow{Minutes=10080,UsedPercent=0,ResetUtc=now.AddDays(7).AddMinutes(-10)};
            data=new QuotaSnapshot{Source="Codex",Primary=week,UpdatedUtc=now};
            pollStarted=now.AddSeconds(-7);
            lastPoll=now;
            assert(NextCodexPoll(now)==now.AddSeconds(8),"new full week uses a 15s start-to-start interval");
            Render();
            assert(B<TextBlock>("Value1").Text=="100%" &&
                readingTip.Note.Contains(now.ToLocalTime().ToString("HH:mm:ss")),"live full quota includes the actual check time");
            data.Primary=null;
            data.Secondary=week;
            assert(CodexSeconds(now)==15 && !CheckAfterReset(now.AddMinutes(5)),"either slot, bounded to first 15 minutes");
            week.UsedPercent=1;
            Render();
            assert(B<TextBlock>("Value1").Text=="99%" && NextCodexPoll(now)==now.AddSeconds(23),
                "first usage ends fast polling and does not add request latency");
            week.UsedPercent=0;
            data.Cached=true;
            Render();
            assert(!CheckAfterReset(now) && !readingTip.Note.Contains("上次核对"),"cached values never look freshly verified");
            data.Cached=false;
            week.ResetUtc=now.AddDays(8);
            assert(!CheckAfterReset(now),"future window cannot trigger fast polling");
            week.ResetUtc=null;
            assert(!CheckAfterReset(now),"unknown reset cannot trigger fast polling");
            week.ResetUtc=now.AddHours(5);
            week.Minutes=300;
            pollStarted=now.AddSeconds(-17);
            assert(NextCodexPoll(now)==now.AddSeconds(5),"slow requests leave a gap before the next poll");
            foreach(int delay in new[]{5,10,20,40,60,60})
            {
                ScheduleCodexRetry(now,true);
                assert(NextCodexPoll(now)==now.AddSeconds(delay),"transport retry bypasses normal cadence "+delay);
            }
            ScheduleCodexRetry(now,false);
            assert(NextCodexPoll(now)==now.AddSeconds(300),"server errors retain long backoff");
            assert(NextCodexPoll(now.AddMinutes(-1))==now.AddMinutes(-1),"clock rollback releases retry");
        }

        internal void TestCache(Action<bool,string> assert)
        {
            string dir=Path.Combine(".dev","cache-"+Guid.NewGuid().ToString("N"));
            string path=Path.Combine(dir,"saved.dat");
            var now=DateTime.UtcNow.AddMinutes(-1);
            var today=DateTime.Today;
            var store=new UsageCache(path);
            var a=new QuotaWindow{Minutes=300,UsedPercent=22,ResetUtc=now.AddHours(2)};
            var b=new QuotaWindow{Minutes=10080,UsedPercent=70,ResetUtc=now.AddDays(3)};
            var d=new QuotaWindow{Minutes=300,UsedPercent=0};
            var e=new QuotaWindow{Minutes=10080,UsedPercent=3};
            var totals=new long?[60];
            totals[59]=1000;totals[58]=0;
            store.Store(0,now,b,null,QuotaReader.OwnerTag("sample-owner"));
            store.StoreDays(0,now,today,totals);
            store.Store(1,now,a,b);
            store.Store(2,now,d,e,QuotaReader.OwnerTag("test-org"));
            for(int i=1;i<=2;i++)
            {
                var series=new TokenSeries(today);
                series.Add(today,111*i,5,4);
                store.StoreDays(i,now,today,series.Days,series);
            }
            store.Flush();
            assert(!store.Failed && File.Exists(path) && !File.ReadAllText(path).Contains("Days"),"encrypted usage file");
            var reload=new UsageCache(path);
            LoadUsage(reload);
            Render();
            lastGoogle=now;
            RequestGoogle(now.AddSeconds(2));
            RequestGoogle(now.AddSeconds(3));
            assert(manualGoogle && nextGoogle==now.AddSeconds(10),"Google clicks share one pending check");
            readingGoogle=true;
            manualGoogle=false;
            RequestGoogle(now.AddSeconds(12));
            readingGoogle=false;
            ScheduleGoogle(now.AddSeconds(13),180,true);
            assert(manualGoogle && nextGoogle==now.AddSeconds(13),"retry click during a local hint check");
            ScheduleGoogle(now.AddSeconds(14),180,false);
            assert(!manualGoogle && nextGoogle>now.AddSeconds(14),"online request satisfies queued clicks");
            RequestGoogle(now.AddMinutes(-1));
            assert(manualGoogle && nextGoogle==now.AddMinutes(-1),"clock rollback bypasses cooldown");
            manualGoogle=false;
            nextGoogle=lastGoogle=googleNormal=default(DateTime);
            var status=P<TextBlock>("Status");
            clock.Start();
            try
            {
                status.Text="deferred";
                Render();
                assert(DeferPanel && status.Text=="deferred","invisible panel defers detail updates");
                openingPanel=true;
                Render();
                assert(!DeferPanel && status.Text.Contains("重试"),"opening panel restores latest detail");
            }
            finally { openingPanel=false; clock.Stop(); }
            assert(data.Cached && !data.Verified && data.Primary.UsedPercent==70 && !CanShowStats &&
                CanViewActive && cachedDays.All(x=>x) && week.Last()==1000 && week[58]==0,"offline restart and reported zero");
            assert(CodexFallback(new QuotaSnapshot{Error="offline"}).Cached &&
                !CodexFallback(new QuotaSnapshot{NeedsLogin=true}).Cached &&
                !CodexFallback(new QuotaSnapshot{Authoritative=true}).Cached,"explicit sign-out and no entitlement override cache");
            for(int i=0;i<3;i++)
            {
                SelectSource(i);
                Render();
                var q=SnapshotFor(i);
                string amount=((FrameworkElement)P<ContentControl>("First").Content).Find<TextBlock>("Value").Text;
                assert(q.Cached && !q.Verified && !new Alerts().Observe(q,prefs.Alerts,DateTime.UtcNow).Any() &&
                    P<TextBlock>("Status").Text.Contains("重试") && P<TextBlock>("ProviderNote").Text.Contains("缓存") &&
                    B<TextBlock>("Value"+(i+1)).Text.EndsWith("*") && amount==QuotaRow.Percent(q.Primary,false) &&
                    P<TextBlock>("UsageSourceNote").Text.Contains("缓存") && BudgetFor(i).Today==null,"offline display, flags and inactive budgets "+i);
                EnterPage(View.AnalysisPage);
                assert(report.Total==(i==0?1000:111*i+9),"cached token series "+i);
                Back();
                var face=(FrameworkElement)panel.Content;
                var size=new Size(panel.Width,panel.Height);
                face.Measure(size);face.Arrange(new Rect(size));face.UpdateLayout();
                var bitmap=new RenderTargetBitmap((int)panel.Width,(int)panel.Height,96,96,PixelFormats.Pbgra32);
                bitmap.Render(face);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using(var image=File.Create(".dev/offline-"+i+".png"))png.Save(image);
            }
            var org=QuotaReader.OwnerTag("test-org");
            var withDates=new ServiceReading {Owner=org,Five=a,Week=b,State=ReadingState.Ok,At=now};
            ResolveQuota(2,withDates,now);
            reload.Flush();
            var recovered=new UsageCache(path)[2].Read(now,includeExpired:true);
            var fromFile=new ServiceReading {Owner=org,State=ReadingState.Ok,At=now.AddSeconds(12),
                Five=new QuotaWindow{Minutes=300,UsedPercent=24},Week=new QuotaWindow{Minutes=10080,UsedPercent=71}};
            claude=ClaudeTray.RestoreTimes(fromFile,recovered,now.AddSeconds(15));
            SelectSource(2);
            Render();
            var firstTime=((FrameworkElement)P<ContentControl>("First").Content).Find<TextBlock>("Time");
            var secondTime=((FrameworkElement)P<ContentControl>("Second").Content).Find<TextBlock>("Time");
            assert(firstTime.Text.Contains("恢复") && secondTime.Text.Contains("恢复") &&
                readingTip.Rows.Count(r=>r.Label.StartsWith("Claude") && r.Detail.Contains("恢复") && !string.IsNullOrEmpty(r.Countdown))==2,
                "Claude UI after restart has two reset times and countdowns");
            reload.Store(2,now,d,e,org);
            claude=reload[2].Read(DateTime.UtcNow);
            var tomorrow=reload[0].Tokens.Restore(0,today.AddDays(1));
            assert(tomorrow.Days.Last()==null && tomorrow.Days[60]==1000 && tomorrow.Days[59]==0,"midnight alignment");
            var liveService=new ServiceReading{At=now.AddSeconds(20),State=ReadingState.Ok,Five=d,Week=b};
            google=ResolveQuota(1,liveService,now.AddSeconds(25));
            assert(!CachedQuota(1) && google.Five.UsedPercent==0,"live recovery replaces cached quota");
            google=ResolveQuota(1,new ServiceReading{State=ReadingState.Failed},now.AddMinutes(1));
            assert(google.State==ReadingState.Cached && google.At==liveService.At && google.Five.UsedPercent==0,"failure never advances last success");
            assert(store[1].Read(now.AddHours(2)).Five==null && store[1].Read(now.AddHours(2)).Week!=null &&
                store[1].Read(now.AddDays(4))==null,"each quota expires independently");
            ExpireSaved(now.AddHours(6));
            assert(claude.Five==null && claude.Week!=null && google.Five==null && google.Week!=null,"missing reset times use bounded validity");
            ExpireSaved(now.AddDays(1));
            assert(claude.Current==null && google.Current!=null,"old Claude readings expire");
            var updated=new TokenSeries(today);
            updated.Add(today,23,7,3);
            ApplyLocalDays(1,updated);
            assert(!cachedDays[1] && BudgetFor(1).Today==33,"token sync recovers");
            var partial=new TokenSeries(today){Issues=1};
            partial.Add(today,47,7,3);
            ApplyLocalDays(1,partial);
            assert(!cachedDays[1] && localSeries[1].Days.Last()==57 && BudgetFor(1).Today==null &&
                reload[1].Tokens.Days.Last()==33,"partial scan updates the chart without replacing full totals");
            ApplyLocalDays(1,new TokenSeries(today){Issues=1});
            assert(cachedDays[1] && localSeries[1].Days.Last()==33 && BudgetFor(1).Today==null,"no data loss on local read error");
            assert(ResolveQuota(2,new ServiceReading{State=ReadingState.Empty,Owner=QuotaReader.OwnerTag("test-org")},now).State==ReadingState.Cached,"empty sample in same desktop organization");
            assert(ResolveQuota(2,new ServiceReading{State=ReadingState.Empty,Owner="other"},now).Current==null &&
                reload[2].Read(now)==null,"organization changes clear previous quota");
            ForgetAccount();
            reload.Flush();
            var signedOut=new UsageCache(path);
            assert(signedOut[0].Read(now)==null && signedOut[0].Tokens==null && signedOut[1].Read(now)!=null,"Codex sign-out discards only its cache");
            signedOut.ClearTokens();
            signedOut.Flush();
            assert(new UsageCache(path)[1].Tokens==null,"disabled tokens are removed");
            File.WriteAllText(path,"invalid");
            assert(new UsageCache(path)[1].Read(now)==null,"malformed cache ignored");
            File.Delete(path);
            Directory.Delete(dir);
        }
        internal ServiceReading Imported => claude;
        internal void CheckRender(QuotaSnapshot c,ServiceReading a,ServiceReading d,string prefix)
        {
            data=c;
            if(prefix==".dev/live")
            {
                weekEnd=DateTime.Today;
                week=System.Threading.Tasks.Task.Run(()=>QuotaReader.ReadWeek(weekEnd,60,c.Scope)).Result;
                Console.WriteLine("Codex token history available: "+(week!=null && week.Any(n=>n.HasValue)));
                DrawWeek();
            }
            google=a;claude=d;
            Render();
            var badgeFace=(FrameworkElement)badge.Content;
            var detailFace=(FrameworkElement)panel.Content;
            void Image(FrameworkElement target,double width,double height,int scale,string path,bool preview)
            {
                var size=new Size(width,height);
                target.Measure(size);
                target.Arrange(new Rect(size));
                target.UpdateLayout();
                var bitmap=new RenderTargetBitmap((int)(width*scale),(int)(height*scale),96*scale,96*scale,PixelFormats.Pbgra32);
                if(preview)
                {
                    var frame=new DrawingVisual();
                    using(var dc=frame.RenderOpen()){
                        dc.DrawRectangle(Visuals.Brush("PreviewBar"),null,new Rect(size));
                    }
                    bitmap.Render(frame);
                }
                bitmap.Render(target);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using(var file=File.Create(path)) png.Save(file);
            }
            Image(badgeFace,badge.Width,40,4,prefix+"-badge.png",true);
            Image(detailFace,panel.Width,panel.Height,1,prefix+"-panel.png",false);
            double Left(int i)=>B<Grid>("Disk"+i).TranslatePoint(new Point(),badgeFace).X;
            if(Left(2)-Left(1)<31 || Left(3)-Left(2)<31)throw new Exception("overlapping rings");
            void VerifyClicks()
            {
                for(int n=0;n<3;n++)
                    if(ServiceAt(Left(n+1)+15,badge.Width)!=n)throw new Exception("ring hit target");
            }
            VerifyClicks();
            FitRings(150);
            Image(badgeFace,badge.Width,40,4,prefix+"-compact.png",true);
            if(badge.Width>150 || Left(2)-Left(1)<34 || Left(3)-Left(2)<34 || !compactRings)
                throw new Exception("compact rings");
            VerifyClicks();
            FitRings(500);
            string Value(string name)=>((FrameworkElement)P<ContentControl>(name).Content).Find<TextBlock>("Value").Text;
            void CheckProvider(int index,ServiceReading source)
            {
                P<RadioButton>("UsageSource"+index).IsChecked=true;
                Render(); // A Codex background update must not replace these controls.
                if(!P<TextBlock>("ProviderTitle").Text.Contains(ShortName(index)) ||
                    !P<TextBlock>("UsageAction").Text.Contains(ShortName(index)) ||
                    P<Button>("ShowCards").Visibility==Visibility.Visible ||
                    P<Border>("CreditBox").Visibility==Visibility.Visible ||
                    P<StackPanel>("MonthBox").Visibility==Visibility.Visible)
                    throw new Exception("wrong detail header or extra Codex controls");
                if(source.Current==null)
                {
                    if(P<Border>("QuotaBox").Visibility==Visibility.Visible ||
                        !P<TextBlock>("Message").Text.Contains(ShortName(index)))
                        throw new Exception("unavailable source leaked Codex");
                    return;
                }
                if(P<ContentControl>("First").Visibility!=Visibility.Visible ||
                    P<ContentControl>("Second").Visibility!=Visibility.Visible ||
                    Value("First")!=QuotaRow.Percent(source.Five,false) ||
                    Value("Second")!=QuotaRow.Percent(source.Week,false))
                    throw new Exception("provider period display");
                EnterPage(View.SyncPage);
                if(!P<TextBlock>("SyncSource").Text.Contains(ShortName(index)) ||
                    P<Grid>("SyncSessionRow").Visibility==Visibility.Visible)throw new Exception("sync details");
                Back();
                var now=DateTime.UtcNow;
                var sample=SnapshotFor(index);
                planners[index].Observe(sample,now);
                planners[index].Begin(now,25,10);
                FocusBadge(now);
                if(planners[index].Active.Start.Count!=2 || B<System.Windows.Shapes.Path>("FocusArc").Visibility==Visibility.Visible ||
                    B<System.Windows.Shapes.Path>("FocusArc"+(index+1)).Visibility!=Visibility.Visible)
                    throw new Exception("focus on wrong ring");
                planners[index].Clear();
                replays[index].Observe(sample,now);
                if(replays[index].Count!=1 || replays[0].Count!=0)throw new Exception("replay isolation");
                EnterPage(View.ReplayPage);
                if(!P<TextBlock>("ReplayPageTitle").Text.Contains(ShortName(index)))throw new Exception("replay title");
                Back();
                replays[index].Clear();
                var low=new QuotaSnapshot{Source=sample.Source,Scope=sample.Scope,UpdatedUtc=now,Primary=new QuotaWindow{Minutes=300,UsedPercent=100}};
                var watch=new PetRings();
                var petPrefs=new Preferences{PetEnabled=true};
                watch.Observe(sample,sample.Primary,null,false,petPrefs,now,false);
                watch.Observe(low,low.Primary,null,false,petPrefs,now,false);
                if(watch.Take(now)?.StartsWith(ShortName(index)+" · ")!=true)throw new Exception("pet service");
                var alerts=new Alerts();
                if(alerts.Observe(low,prefs.Alerts,now).Count!=1 || alerts.Observe(sample,prefs.Alerts,now).Count!=1)
                    throw new Exception("provider alerts");
            }
            if(prefix==".dev/empty")
            {
                CheckProvider(2,d);
                SelectSource(0);
            }
            if(prefix==".dev/demo")
            {
                var geminiWeek=B<Canvas>("GoogleRing");
                var geminiFive=B<Canvas>("GoogleFiveRing");
                var claudeWeek=B<System.Windows.Shapes.Path>("Inner");
                var claudeFive=B<System.Windows.Shapes.Path>("ClaudeFive");
                var fiveTrack=B<System.Windows.Shapes.Ellipse>("ClaudeFiveTrack");
                double Fraction(Canvas arc)=>((Tuple<double,double,bool,Brush>)arc.Tag).Item1;
                if(Math.Abs(Fraction(geminiFive)-.84)>.001 || Math.Abs(Fraction(geminiWeek)-.62)>.001 ||
                    geminiFive.Children.Count!=8 || geminiWeek.Children.Count!=8 ||
                    claudeFive.Data==null || claudeWeek.Data==null || fiveTrack.Width>=B<System.Windows.Shapes.Ellipse>("InnerTrack").Width ||
                    !readingTip.Rows.Any(r=>r.Label.Contains("Gemini") && r.Label.Contains("内环") && r.Value=="84%") ||
                    !readingTip.Rows.Any(r=>r.Label.Contains("Claude") && r.Label.Contains("外环") && r.Value=="39%"))
                    throw new Exception("weekly outside and five hours inside");
                if(!System.Windows.Automation.AutomationProperties.GetName(surface).Contains("75%"))
                    throw new Exception("accessible five-hour reading");
                var geometry=geminiWeek.Children[0];
                Render();
                if(geminiWeek.Children[0]!=geometry)throw new Exception("reuse unchanged Google arc");
                google=new ServiceReading{State=ReadingState.Ok,At=a.At,Week=a.Week};
                claude=new ServiceReading{State=ReadingState.Ok,At=d.At,Five=d.Five};
                Render();
                if(Fraction(geminiFive)!=-1 || Fraction(geminiWeek)<=0 || fiveTrack.StrokeDashArray!=null ||
                    B<System.Windows.Shapes.Ellipse>("InnerTrack").StrokeDashArray==null)
                    throw new Exception("independent missing periods");
                Image(badgeFace,badge.Width,40,4,prefix+"-partial.png",true);
                google=a;claude=d;
                prefs.Antigravity.Mode=2;
                prefs.Claude.Mode=1;
                Render();
                if(geminiFive.Visibility==Visibility.Visible || claudeFive.Visibility==Visibility.Visible ||
                    fiveTrack.Visibility==Visibility.Visible || B<TextBlock>("Value3").Text!="75%" ||
                    B<TextBlock>("Value2").Text!="62%")throw new Exception("explicit single rings");
                prefs.Claude.Mode=prefs.Antigravity.Mode=0;
                var expired=new QuotaWindow{Minutes=300,UsedPercent=0,ResetUtc=DateTime.UtcNow.AddHours(1)};
                claude=new ServiceReading{State=ReadingState.Ok,At=d.At,Five=expired,Week=d.Week};
                google=new ServiceReading{State=ReadingState.Ok,At=a.At,Five=expired,Week=a.Week};
                prefs.Weight=2;
                prefs.Counterclockwise=true;
                Render();
                FitRings(140);
                Image(badgeFace,badge.Width,40,4,prefix+"-heavy.png",true);
                if(Fraction(geminiFive)!=1 || claudeFive.Data==null || B<Viewbox>("LabelBox2").Width>=20)
                    throw new Exception("full compact readings");
                expired.ResetUtc=DateTime.UtcNow.AddSeconds(-1);
                ExpireSaved(DateTime.UtcNow.AddHours(2));
                if(fiveTrack.StrokeDashArray==null || claudeFive.Data!=null || Fraction(geminiFive)!=-1 ||
                    claudeWeek.Data==null || Fraction(geminiWeek)<=0)throw new Exception("clear expired arc before poll finishes");
                expired.ResetUtc=null;
                expired.UsedPercent=100;
                prefs.Weight=0;
                Render();
                if(fiveTrack.StrokeDashArray!=null || Fraction(geminiFive)!=0 || B<TextBlock>("Value3").Text!="0%")
                    throw new Exception("depleted is distinct from missing");
                prefs.Weight=1;
                prefs.Counterclockwise=false;
                FitRings(500);
                google=a;claude=d;
                Render();
                prefs.Hidden.Add("Tokens");
                CheckProvider(1,a);
                prefs.Hidden.Remove("Tokens");
                CheckProvider(2,d);
                var savedClaude=claude;
                claude=new ServiceReading{State=ReadingState.Ok,At=d.At,Five=d.Five};
                Render();
                if(P<ContentControl>("Second").Visibility==Visibility.Visible || Value("First")!="75%")
                    throw new Exception("partial service cannot reuse a weekly reading");
                claude=savedClaude;
                prefs.Claude.Mode=1;
                if(RingValue(2,d)!=d.Five || RingValue(1,a)!=a.Week)throw new Exception("per-ring period");
                prefs.Claude.Mode=0;
                SelectSource(0);
                if(Value("First")!=QuotaRow.Percent(c.Primary,false) || P<ContentControl>("Second").Visibility==Visibility.Visible)
                    throw new Exception("restoring Codex single period");
                prefs.Antigravity.DailyGoal=800;
                prefs.Claude.MonthlyGoal=14000;
                prefs.Claude.Mode=2;
                prefs.Save();
                var saved=Preferences.ReadFrom(".dev/test-preferences.json",null);
                if(saved.For(0).DailyGoal!=0 || saved.For(1).DailyGoal!=800 || saved.For(2).MonthlyGoal!=14000 ||
                    saved.For(2).Mode!=2 || saved.For(0).Mode!=0)throw new Exception("saved independent preferences");
                prefs.Antigravity.DailyGoal=prefs.Claude.MonthlyGoal=0;
                prefs.Claude.Mode=0;
                prefs.Format=1;
                LayoutRings();
                if(badge.Width>120 || B<StackPanel>("Info1").Visibility==Visibility.Visible)throw new Exception("rings only");
                prefs.Format=2;
                LayoutRings();
                if(B<Grid>("Disk2").Visibility==Visibility.Visible)throw new Exception("numbers only");
                prefs.Format=0;
                LayoutRings();
                var day=DateTime.Today;
                localSeries[1]=new TokenSeries(day);
                localSeries[1].Add(day,30,8,2);
                if(BudgetFor(1).Today!=40 || BudgetFor(2).Today!=null)throw new Exception("independent Gemini budget");
                localSeries[2]=new TokenSeries(day);
                localSeries[2].Add(day,100,30,20);
                localSeries[2].Add(day.AddDays(-10),200,10,15);
                var original=week;
                SelectSource(2);
                EnterPage(View.AnalysisPage);
                if(report.Total!=150 || report.Known!=1 || report.Days.Length!=7)throw new Exception("Claude week");
                P<RadioButton>("Range14").IsChecked=true;
                if(report.Total!=375 || report.Known!=2 || report.Days.Length!=14)throw new Exception("Claude fortnight");
                if(week!=original || P<Button>("GoalFromAnalysis").Visibility!=Visibility.Visible || CurrentBudget().Today!=150)
                    throw new Exception("provider budget separation");
                P<RadioButton>("Range7").IsChecked=true;
                P<RadioButton>("ReportSource0").IsChecked=true;
                if(tokenSource!=0 || P<RadioButton>("UsageSource0").IsChecked!=true)throw new Exception("return to Codex");
                Back();
                ClearLocalTokens();
                Console.WriteLine("Provider switching, quota, sync, focus, replay, alerts, budgets and settings verified.");
            }
            if(prefix==".dev/live")
            {
                localSeries[1]=GeminiUsage.Read(DateTime.Today);
                localSeries[2]=ClaudeTokenUsage.Read(DateTime.Today);
                Render();
                foreach(int i in new[]{1,2})
                {
                    var t=localSeries[i];
                    Console.WriteLine("Token source {0}: files={1} issues={2} rows={3} input={4} output={5} cache={6}",
                        i,t.Files,t.Issues,t.Records,t.Input.Sum(),t.Output.Sum(),t.Cache.Sum());
                    P<RadioButton>("UsageSource"+i).IsChecked=true;
                    Image(detailFace,panel.Width,panel.Height,1,prefix+"-usage"+i+".png",false);
                    if(tokenSource!=i || P<RadioButton>("ReportSource"+i).IsChecked!=true)throw new Exception("provider selection");
                    EnterPage(View.AnalysisPage);
                    P<RadioButton>("Range30").IsChecked=true;
                    DrawAnalysis();
                    Image(detailFace,panel.Width,panel.Height,1,prefix+"-report"+i+".png",false);
                    Console.WriteLine("30 days: {0} known, {1} tokens",report.Known,report.Total);
                    if(report.Total!=t.Days.Skip(TokenSeries.Length-30).Sum(n=>(decimal)n.GetValueOrDefault()) ||
                        report.Known!=t.Days.Skip(TokenSeries.Length-30).Count(n=>n.HasValue))
                        throw new Exception("usage report");
                    P<RadioButton>("RangeMonth").IsChecked=true;
                    if(report.Days.Length!=DateTime.Today.Day)throw new Exception("monthly range");
                    P<RadioButton>("Range7").IsChecked=true;
                    Back();
                }
                SelectSource(0);
            }
            if(B<TextBlock>("Value2").Text!=Compact(a.Current) || B<TextBlock>("Value3").Text!=Compact(d.Current)+(d.Snapshot?"*":"") ||
                B<Canvas>("GoogleRing").Children.Count!=(a.ActiveWeek?.UsedPercent<100?8:4) ||
                B<Canvas>("GoogleFiveRing").Children.Count!=(a.ActiveFive?.UsedPercent<100?8:4))
                throw new Exception("rendered values");
            if(B<TextBlock>("Value3").Text=="—" && B<System.Windows.Shapes.Ellipse>("InnerTrack").StrokeDashArray==null)
                throw new Exception("missing data style");
            Console.WriteLine("Badge: "+ServiceSummary(ServiceReading.Limiting(c.Primary,c.Secondary))+"; tip rows="+readingTip.Rows.Count);
        }
    }
}

internal static class ThreeTests
{
    [System.Runtime.InteropServices.DllImport("winsqlite3.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] file,out IntPtr db,int flags,IntPtr vfs);
    [System.Runtime.InteropServices.DllImport("winsqlite3.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)]
    static extern int sqlite3_exec(IntPtr db,string sql,IntPtr callback,IntPtr data,IntPtr error);
    [System.Runtime.InteropServices.DllImport("winsqlite3.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);

    static void TestClaudeDeadlines(DateTime now)
    {
        ServiceReading Sample(int five,int week,DateTime at,string org="team") => new ServiceReading {
            Owner=org,At=at,State=ReadingState.Ok,FromTray=true,
            Five=new QuotaWindow{UsedPercent=five,Minutes=300},
            Week=new QuotaWindow{UsedPercent=week,Minutes=10080}
        };
        var menu=Sample(12,41,now.AddMinutes(-2));
        menu.Five.ResetUtc=now.AddHours(2);
        menu.Week.ResetUtc=now.AddDays(4);
        var file=Sample(12,41,now.AddMinutes(-1));
        var both=ClaudeTray.PreferComplete(file,menu);
        Check(both==file && both.Five.ResetUtc==menu.Five.ResetUtc && both.Week.ResetUtc==menu.Week.ResetUtc,
            "new percentages-only file keeps matching tray dates");
        var advanced=Sample(14,42,now.AddMinutes(-3));
        var chosen=ClaudeTray.WithDetails(advanced,menu,now);
        Check(chosen==advanced && chosen.Five.UsedPercent==14 && chosen.Week.UsedPercent==42 &&
            chosen.Five.ResetUtc==menu.Five.ResetUtc && chosen.Week.ResetUtc==menu.Week.ResetUtc &&
            chosen.At==now.AddMinutes(-3),"a lagging open page supplies dates without lowering the latest usage");
        Check(!ClaudeTray.HistoryAhead(Sample(14,42,now,"another"),menu,now),"different org cannot reuse dates");
        Check(!ClaudeTray.HistoryAhead(Sample(14,42,now.AddHours(-4)),menu,now),"previous cycle cannot raise current usage");
        var conflict=ClaudeTray.PreferComplete(Sample(4,41,now),menu);
        Check(conflict.Five.ResetUtc==null && conflict.Week.ResetUtc==menu.Week.ResetUtc,"contradictory tray window ignored");
        var next=ClaudeTray.RestoreTimes(Sample(13,43,now),file,now);
        Check(next.At==now && next.Five.UsedPercent==13 && next.Week.UsedPercent==43 &&
            next.Five.ResetUtc==menu.Five.ResetUtc && next.Week.ResetUtc==menu.Week.ResetUtc,"usage advances without losing dates");
        var rolled=ClaudeTray.RestoreTimes(Sample(1,49,now),file,now);
        Check(rolled.Five.ResetUtc==null && rolled.Week.ResetUtc!=null,"rolling one window leaves the other intact");
        var other=ClaudeTray.RestoreTimes(Sample(14,55,now,"other"),file,now);
        Check(other.Five.ResetUtc==null && other.Week.ResetUtc==null,"no cross-organization reset");
        var old=ClaudeTray.RestoreTimes(Sample(12,42,now),file,now.AddHours(3));
        Check(old.Five.ResetUtc==menu.Five.ResetUtc && old.Five.ResetUtc<=now.AddHours(3) && old.Week.ResetUtc>now.AddHours(3),
            "a pre-reset file retains its past deadline at the simulated time");
        var newPeriod=ClaudeTray.RestoreTimes(Sample(16,45,now.AddHours(3)),file,now.AddHours(3));
        Check(newPeriod.Five.ResetUtc==null && newPeriod.Week.ResetUtc!=null,"do not copy an elapsed deadline to a new window");
        var exact=Sample(13,43,now);
        exact.Five.ResetUtc=now.AddMinutes(9);
        Check(ClaudeTray.RestoreTimes(exact,file,now).Five.ResetUtc==now.AddMinutes(9),"current authoritative time wins");
    }

    static void TestGoogleRefresh()
    {
        var policy=new GoogleRefresh();
        var start=DateTime.UtcNow;
        var tick=start;
        int launches=0;
        string stamp="unchanged";
        var reset=start.AddHours(1);
        ServiceReading Read()
        {
            launches++;
            return new ServiceReading{At=tick,State=ReadingState.Ok,
                Week=new QuotaWindow{Minutes=10080,UsedPercent=44,ResetUtc=start.AddDays(1)},
                Five=new QuotaWindow{Minutes=300,UsedPercent=17,ResetUtc=reset}};
        }
        ServiceReading Poll(int minutes,bool force=false)
        {
            tick=start.AddMinutes(minutes);
            return policy.Check(tick,force,true,()=>stamp,Read);
        }
        Check(Poll(0).State==ReadingState.Ok,"Google cold start checks online");
        for(int m=3;m<=12;m+=3)
        {
            var row=Poll(m);
            Check(launches==1 && row.Reused && row.State==ReadingState.Cached && row.At==start &&
                row.Five.UsedPercent==17,"idle Google sample keeps original time "+m);
            if(m==12)Check(GoogleRefresh.Next(tick,600,row)==start.AddMinutes(15),"idle deadline bounded");
        }
        Check(!Poll(15).Reused && launches==2,"Google rechecks after 15 minutes");
        stamp="changed";
        Check(!Poll(18).Reused && launches==3,"local activity checks online");
        reset=start.AddMinutes(21);
        Check(!Poll(19,true).Reused && launches==4,"manual Google refresh");
        Check(GoogleRefresh.Next(start.AddMinutes(20),180,Poll(20))==reset.AddSeconds(2),"reset wakes scheduler");
        Check(!Poll(21).Reused && launches==5,"expired window requires online query");
        reset=start.AddHours(2);
        stamp=null;
        Check(!Poll(22).Reused && launches==6,"unknown activity checks online");
        stamp="stable";
        Poll(23);
        bool touched=false;
        Check(!policy.Check(tick,false,false,()=>{ touched=true; return stamp; },Read).Reused &&
            !touched && launches==8,"disabled statistics skip file activity");
        Poll(24);
        Check(!policy.Check(tick,false,true,()=>throw new IOException(),Read).Reused &&
            launches==10,"inaccessible activity checks online");
        Poll(25);
        policy.Check(tick,true,true,()=>stamp,()=>new ServiceReading{State=ReadingState.Failed});
        Check(!Poll(26).Reused && launches==12,"Google failures invalidate reuse");
        policy.Check(tick,true,true,()=>stamp,()=>new ServiceReading{At=tick,State=ReadingState.Ok,
            Week=new QuotaWindow{Minutes=10080,UsedPercent=40}});
        Check(!Poll(29).Reused && launches==13,"retry missing Google five-hour limit");
    }

    static void TestIncremental(DateTime today,string sample,string result)
    {
        string root=Path.GetFullPath(Path.Combine(".dev","incremental-"+Guid.NewGuid().ToString("N")));
        string dir=Path.Combine(root,"antigravity","conversations");
        Directory.CreateDirectory(dir);
        IntPtr db=IntPtr.Zero;
        try
        {
            var a=new FileInfo(Path.Combine(root,"audit.jsonl"));
            var b=new FileInfo(Path.Combine(root,"agent-test.jsonl"));
            var files=new[]{a,b};
            File.WriteAllText(a.FullName,result+"\n");
            File.WriteAllText(b.FullName,sample.Replace("sample","other")+"\n");
            var v=ClaudeTokenUsage.ReadFiles(today,files);
            Check(v.Days.Last()==242 && v.Records==2 && v.Issues==0,"initial audit and assistant");
            Check(v==ClaudeTokenUsage.ReadFiles(today,files,null,v),"reuse Claude");
            File.AppendAllText(a.FullName,sample.Substring(0,sample.Length-6));
            var partial=ClaudeTokenUsage.ReadFiles(today,files,null,v);
            Check(partial.Days.Last()==242 && partial.Issues==0,"partial final line");
            File.AppendAllText(a.FullName,sample.Substring(sample.Length-6));
            var next=ClaudeTokenUsage.ReadFiles(today,files,null,partial);
            Check(next.Records==2 && next.Days.Last()==242 && next.Output.Last()==14 &&
                next.ClaudeFiles[b.FullName]==v.ClaudeFiles[b.FullName],"valid tail replaces audit, reuse second file");
            File.AppendAllText(a.FullName,"\r\n"+sample.Replace("tokens\":7","tokens\":19")+"\r\n");
            next=ClaudeTokenUsage.ReadFiles(today,files,null,next);
            Check(next.Records==2 && next.Output.Last()==26,"streamed id max on append");
            File.AppendAllText(b.FullName,sample+"\n");
            next=ClaudeTokenUsage.ReadFiles(today,files,null,next);
            Check(next.Records==2 && next.Output.Last()==26,"deduplicate across files");
            File.WriteAllText(a.FullName,"{}\n");
            next=ClaudeTokenUsage.ReadFiles(today,files,null,next);
            Check(next.Records==2 && next.Output.Last()==14,"truncation removes stale rows");
            File.WriteAllText(a.FullName,sample.Replace("sample","replacement")+"\n");
            next=ClaudeTokenUsage.ReadFiles(today,files,null,next);
            Check(next.Records==3 && next.Output.Last()==21,"longer replacement detected");
            File.Delete(b.FullName);
            next=ClaudeTokenUsage.ReadFiles(today,files,null,next);
            Check(next.Records==1 && next.Output.Last()==7,"drop deleted file");
            var shifted=ClaudeTokenUsage.ReadFiles(today.AddDays(1),files,null,next);
            Check(shifted.Days.Last()==null && shifted.Days[TokenSeries.Length-2]==121,"midnight roll");

            // Force a field to straddle a 64 KiB boundary, then append a
            // normal line. Bounded reads must leave the next row intact.
            int marker=sample.IndexOf("\"usage\"",StringComparison.Ordinal);
            string boundary=new string(' ',65536-marker-3)+sample;
            File.WriteAllText(a.FullName,boundary+"\n"+sample.Replace("sample","after")+"\n");
            var large=ClaudeTokenUsage.ReadFiles(today,new[]{a});
            Check(large.Records==2 && large.Days.Last()==242 && large.Issues==0,"split usage and next row");
            string huge=sample.Replace("sample","long").Replace("not counted",new string('x',240000));
            File.AppendAllText(a.FullName,huge.Substring(0,huge.Length-5));
            var tail=ClaudeTokenUsage.ReadFiles(today,new[]{a},null,large);
            Check(tail.Records==2 && tail.Issues==0,"large partial tail");
            File.AppendAllText(a.FullName,huge.Substring(huge.Length-5)+"\r\n");
            tail=ClaudeTokenUsage.ReadFiles(today,new[]{a},null,tail);
            Check(tail.Records==3 && tail.Days.Last()==363 && tail.Issues==0,"large streamed completion");
            File.AppendAllText(a.FullName,new string(' ',8*1024*1024+1)+sample+"\n");
            var over=ClaudeTokenUsage.ReadFiles(today,new[]{a},null,tail);
            Check(over.Issues==1 && over.Records==3,"oversized usage rejected");
            string Dated(int shift)=>"{\"type\":\"assistant\",\"timestamp\":\""+
                new DateTimeOffset(today.AddDays(shift).AddHours(12)).ToString("o")+
                "\",\"message\":{\"id\":\"day"+shift+"\",\"usage\":{\"input_tokens\":1,\"output_tokens\":2}}}";
            File.WriteAllText(a.FullName,result+"\n"+Dated(-62));
            var oldTail=ClaudeTokenUsage.ReadFiles(today,new[]{a});
            Check(oldTail.Records==0 && oldTail.ClaudeFiles[a.FullName].Tail==null,
                "expired assistant tail still suppresses summary");
            File.AppendAllText(a.FullName,"\n"+Dated(-61)+"\n"+Dated(1)+"\n");
            var edge=ClaudeTokenUsage.ReadFiles(today,new[]{a},null,oldTail);
            Check(edge.Days.First()==3 && edge.Records==1 && edge.ClaudeFiles[a.FullName].Rows.Count==1,
                "bound Claude index after append");
            var tomorrow=ClaudeTokenUsage.ReadFiles(today.AddDays(1),new[]{a},null,edge);
            Check(tomorrow.Days.Last()==3 && tomorrow.Records==1 && tomorrow.ClaudeFiles[a.FullName].Rows.Count==1,
                "reindex unchanged log across midnight");

            Check(GeminiUsage.ActivityStamp(Path.Combine(root,"absent"))==null,"no Google activity source");
            string idle=GeminiUsage.ActivityStamp(root);
            Check(idle!=null && idle==GeminiUsage.ActivityStamp(root),"stable empty conversations");
            string path=Path.Combine(dir,Guid.NewGuid()+".db");
            int rc=sqlite3_open_v2(System.Text.Encoding.UTF8.GetBytes(path+"\0"),out db,6,IntPtr.Zero);
            Check(rc==0,"open test database");
            void Sql(string sql)
            {
                if(sqlite3_exec(db,sql,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero)!=0)throw new Exception("test SQL failed");
            }
            Sql("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE steps(metadata BLOB); CREATE TABLE gen_metadata(data BLOB);");
            var empty=GeminiUsage.Read(today,root);
            var stamp=GeminiUsage.ActivityStamp(root);
            Check(stamp!=null && stamp!=idle && stamp==GeminiUsage.ActivityStamp(root),"new Google activity source");
            Check(empty.Files==1 && empty.Issues==0 && empty.Records==0,"empty database");
            Check(empty==GeminiUsage.Read(today,root,empty),"reuse unchanged WAL");
            // A small protobuf fixture for a step and a Gemini generation.
            byte[] Var(long n)
            {
                var buf=new System.Collections.Generic.List<byte>();
                while(n>=128){buf.Add((byte)(128|(n&127)));n>>=7;}
                buf.Add((byte)n);
                return buf.ToArray();
            }
            byte[] Field(int id,byte[] value)=>Var(id*8+2).Concat(Var(value.Length)).Concat(value).ToArray();
            byte[] Num(int id,long value)=>Var(id*8).Concat(Var(value)).ToArray();
            string Hex(byte[] bytes)=>BitConverter.ToString(bytes).Replace("-","");
            byte[] key=Field(7,new byte[]{65});
            byte[] meta=Field(1,Num(1,DateTimeOffset.Now.ToUnixTimeSeconds())).Concat(Field(9,key)).ToArray();
            byte[] counters=key.Concat(Num(2,11)).Concat(Num(3,6)).Concat(Num(5,3)).ToArray();
            byte[] gen=Field(1,Field(19,System.Text.Encoding.ASCII.GetBytes("gemini-test")).Concat(Field(4,counters)).ToArray());
            Sql("BEGIN;INSERT INTO steps VALUES(X'"+Hex(meta)+"');INSERT INTO gen_metadata VALUES(X'"+Hex(gen)+"');COMMIT;");
            Check(stamp!=GeminiUsage.ActivityStamp(root),"WAL commit invalidates Google activity hint");
            var full=GeminiUsage.Read(today,root,empty);
            Check(full!=empty && full.Issues==0 && full.Days.Last()==20 && full.Records==1,"pending WAL commit detected");
            Check(GeminiUsage.Read(today,root,full)==full,"reuse populated database");
            var oldest=GeminiUsage.Read(today.AddDays(61),root,full);
            Check(oldest.Days.First()==20 && oldest.GoogleFiles[path].Rows.Count==1,"oldest visible Gemini generation");
            var aged=GeminiUsage.Read(today.AddDays(62),root,oldest);
            Check(aged.Records==0 && aged.GoogleFiles[path].Rows.Count==0 &&
                GeminiUsage.Read(today.AddDays(62),root,aged)==aged,"drop old Gemini rows, retain the file stamp");
            Check(GeminiUsage.Read(today,root,aged).Days.Last()==20,"rebuild after clock rollback");
            string latest=GeminiUsage.ActivityStamp(root);
            Sql("CREATE TABLE ui_state(n INTEGER);INSERT INTO ui_state VALUES(1);");
            Check(latest==GeminiUsage.ActivityStamp(root),"ignore unrelated desktop writes");
            byte[] changed=Field(1,Field(19,System.Text.Encoding.ASCII.GetBytes("gemini-test"))
                .Concat(Field(4,key.Concat(Num(2,11)).Concat(Num(3,9)).Concat(Num(5,3)).ToArray())).ToArray());
            Sql("UPDATE gen_metadata SET data=X'"+Hex(changed)+"';");
            Check(latest!=GeminiUsage.ActivityStamp(root),"same generation with changed usage");
            Sql("UPDATE gen_metadata SET data=X'"+Hex(gen)+"';");
            Check(latest==GeminiUsage.ActivityStamp(root),"identical generation after rewrite");
            byte[] legacy=Field(1,Field(4,Num(2,12)));
            Sql("INSERT INTO gen_metadata VALUES(X'"+Hex(legacy)+"');");
            string legacyStamp=GeminiUsage.ActivityStamp(root);
            Sql("UPDATE ui_state SET n=2;PRAGMA wal_checkpoint(TRUNCATE);");
            Check(legacyStamp!=latest && legacyStamp==GeminiUsage.ActivityStamp(root),
                "legacy generation survives database maintenance");
            Sql("INSERT INTO gen_metadata VALUES(X'"+Hex(legacy)+"');");
            Check(legacyStamp!=GeminiUsage.ActivityStamp(root),"legacy generation appended");
            Sql("DELETE FROM gen_metadata WHERE rowid>1;");
            // A truncated protobuf or oversized key must not read beyond a
            // SQLite blob, reuse a previous address or lose other valid rows.
            Sql("INSERT INTO gen_metadata VALUES(X'0AFF07');");
            var damaged=GeminiUsage.Read(today,root,full);
            Check(damaged.Issues>0,"malformed SQLite row");
            Sql("DELETE FROM gen_metadata;PRAGMA wal_checkpoint(TRUNCATE);");
            var cleared=GeminiUsage.Read(today,root,full);
            Check(cleared!=full && cleared.Records==0 && cleared.Issues==0,"checkpoint and deletion");
            Check(sqlite3_close(db)==0,"close writer");
            db=IntPtr.Zero;
            File.Delete(path);
            Check(GeminiUsage.Read(today,root,cleared).Files==0,"drop missing database");
        }
        finally
        {
            if(db!=IntPtr.Zero)sqlite3_close(db);
            Directory.Delete(root,true);
        }
        var now=DateTime.UtcNow;
        var clock=new PollActivity();
        var quota=new QuotaWindow{UsedPercent=18,ResetUtc=now.AddMinutes(1)};
        clock.Observe(now,quota,null);
        clock.Observe(now.AddMinutes(9),quota,null);
        Check(!clock.Quiet(now.AddMinutes(9)) && clock.Quiet(now.AddMinutes(10)),"stable percentage backs off");
        clock.Observe(now.AddMinutes(11),new QuotaWindow{UsedPercent=19},null);
        Check(!clock.Quiet(now.AddMinutes(11)),"changed usage wakes provider");
        Check(PollActivity.Seconds(1,true)==600 && PollActivity.Seconds(1,false)==180 &&
            PollActivity.Seconds(2,true)==120 && PollActivity.Seconds(2,false)==30 &&
            PollActivity.Seconds(0,true,30)==60 && PollActivity.Seconds(0,true,120)==120,"provider intervals");
        Check(PollActivity.Due(now,600,new ServiceReading{Five=quota})==now.AddSeconds(62),"wake on quota reset");
        Console.WriteLine("Incremental Claude, SQLite WAL, deduplication, rollover and idle polling verified.");
    }
    static int checks;
    static void Check(bool ok,string name){if(!ok) throw new Exception(name); checks++;}
    [STAThread]
    static int Main(string[] args)
    {
        Program.EnableLongPaths();
        try
        {
            var now=DateTime.UtcNow;
            if(args.Contains("--tokens"))
            {
                var totals=ClaudeTokenUsage.Read(DateTime.Today);
                Console.WriteLine("Claude files={0}, errors={1}, distinct={2}, in={3}, out={4}, cached={5}",
                    totals.Files,totals.Issues,totals.Records,totals.Input.Sum(),totals.Output.Sum(),totals.Cache.Sum());
                return totals.Issues==0 ? 0 : 1;
            }
            if(args.Contains("--tray"))
            {
                var tray=System.Threading.Tasks.Task.Run(()=>OtherQuotas.ReadClaude(true,true)).Result;
                Console.WriteLine("Claude Desktop menu: "+ClaudeTray.Status);
                if(tray.Five!=null && tray.Week!=null)Console.WriteLine("Used: "+tray.Five.UsedPercent+"% / "+tray.Week.UsedPercent+
                    "%; resets: "+tray.Five.ResetUtc?.ToLocalTime()+" / "+tray.Week.ResetUtc?.ToLocalTime());
                return tray.Current!=null && !ClaudeTray.Paused ? 0 : 1;
            }
            const string ag=@"{""status"":""SUCCESS"",""command"":{""data"":{""groups"":[{""name"":""Claude and GPT models"",""buckets"":[{""id"":""3p-5h"",""window"":""5h"",""remaining_fraction"":0}]},{""name"":""Gemini Models"",""buckets"":[{""id"":""gemini-5h"",""window"":""5h"",""remaining_fraction"":0.84},{""id"":""gemini-weekly"",""window"":""weekly"",""remaining_fraction"":0.62}]}]}}}";
            var a=OtherQuotas.ParseGoogle(ag,now);
            Check(a.Current==a.Week && Math.Abs(a.Current.UsedPercent-38)<.001,"Gemini fraction and minimum");
            Check(OtherQuotas.ParseGoogle(ag.Replace("Gemini Models","Claude and GPT models"),now).Current==null,"exclude shared group");
            Check(OtherQuotas.ParseGoogle(ag.Replace("0.84","0"),now).Current.UsedPercent==100,"empty versus unknown");
            Check(OtherQuotas.ParseGoogle(ag.Replace("0.84","-1").Replace("0.62","1.4"),now).Current==null,"bad data");
            string ts=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string cl="{\"version\":2,\"samples\":[{\"t\":"+ts+",\"u\":{\"fh\":25,\"sd\":61}}]}";
            var d=OtherQuotas.ParseClaude(cl,now);
            Check(d.Current.UsedPercent==61,"desktop units");
            Check(OtherQuotas.ParseClaude(cl,now.AddHours(1)).Current==null,"stale");
            Check(OtherQuotas.ParseClaude(cl.Replace("}]}","},{\"t\":"+ts+",\"u\":{}}]}"),now).Current==null,"no stale account fallback");
            var timedHistory=OtherQuotas.ParseClaude(cl,now);
            Check(ClaudeTray.NeedsRefresh(timedHistory,now,false),"percentages alone do not supply reset times");
            timedHistory.Five.ResetUtc=now.AddHours(2);
            Check(ClaudeTray.NeedsRefresh(timedHistory,now,false),"missing weekly deadline requests the tray");
            timedHistory.Week.ResetUtc=now.AddDays(3);
            Check(!ClaudeTray.NeedsRefresh(timedHistory,timedHistory.At.AddMinutes(19),false) && ClaudeTray.NeedsRefresh(timedHistory,timedHistory.At.AddMinutes(20),false),"wake only when stale");
            Check(!ClaudeTray.NeedsRefresh(timedHistory,timedHistory.At.AddMinutes(4),true) && ClaudeTray.NeedsRefresh(timedHistory,timedHistory.At.AddMinutes(5),true),"manual cooldown");
            var quotaRows=ClaudeTray.Parse(new[]{"5 小时限额：1%","每周 · 所有模型：0%","每周 · Fable：97%"},now);
            var partialClaude=new ServiceReading{At=now,State=ReadingState.Ok,Week=new QuotaWindow{Minutes=10080}};
            Check(ClaudeTray.NeedsRefresh(partialClaude,now,false) &&
                ClaudeTray.PreferComplete(partialClaude,quotaRows).Complete,"partial history can recover from tray");
            partialClaude.Week.UsedPercent=91;
            Check(ClaudeTray.PreferComplete(partialClaude,quotaRows)==partialClaude,"reject contradictory tray data");
            Check(quotaRows.FromTray && quotaRows.Five.UsedPercent==1 && quotaRows.Week.UsedPercent==0,"tray usage fields");
            Check(ClaudeTray.Parse(new[]{"5-hour limit: 10%","Weekly · Fable: 77%"},now)==null,"tray model is not weekly");
            var localDate=new DateTime(2026,12,31,22,30,0,DateTimeKind.Local);
            var chinese=ClaudeTray.Parse(new[]{"5 小时限额：12% · 1月1日 0:15 重置",
                "每周 · 所有模型：48% · 1月2日 6:00 重置","每周 · Fable：11% · 1月3日 8:00 重置"},localDate.ToUniversalTime());
            Check(chinese.Five.ResetUtc?.ToLocalTime()==localDate.Date.AddDays(1).AddMinutes(15) &&
                chinese.Week.ResetUtc?.ToLocalTime()==localDate.Date.AddDays(2).AddHours(6),"Chinese tray dates and all-model selection");
            var trayReset=ClaudeTray.Parse(new[]{"5-hour limit: 19% · resets Jan 1, 1:30 AM","Weekly · all models: 22% · resets Jan 3, 2:30 AM"},localDate.ToUniversalTime());
            Check(trayReset.Five.ResetUtc?.ToLocalTime().Year==2027 && trayReset.Week.UsedPercent==22,"English tray year boundary");
            string history="{\"version\":2,\"samples\":[{\"t\":"+ts+",\"org\":\"first\",\"u\":{\"fh\":99,\"sd\":81}},{\"t\":"+ts+",\"org\":\"second\",\"u\":{}},{\"t\":"+ts+",\"org\":\"second\",\"u\":{\"fh\":1,\"sd\":0}}]}";
            var desk=OtherQuotas.ParseClaude(history,now);
            string extra="{\"t\":"+ts+",\"org\":\"second\",\"u\":{\"fh\":98,\"sd\":39}},";
            var repeated=OtherQuotas.ParseClaude(history.Replace("\"samples\":[","\"samples\":["+extra),now);
            Check(repeated.History.Length==1 && repeated.History[0].Five==1,"last complete reading for each day");
            Check(desk.History.Length==1 && desk.History[0].Week==0 && desk.Current.UsedPercent==1,"user scope, absent fields, reported zero");
            var screen=new[]{"套餐使用限额","Ultra","当前会话","2 倍","22:30 重置","已使用 0%","每周限额","所有模型","2 倍","周四06:00 重置","已使用 0%","Fable","已使用 97%"};
            var empty=ClaudePanel.Parse(screen,now);
            Check(empty.Current.UsedPercent==0 && empty.Week.ResetUtc.HasValue,"0% used is full, Fable excluded");
            Check(ClaudePanel.Parse(screen.Where(s=>!s.Contains("0%")),now)==null,"no Fable fallback");
            Check(ClaudePanel.Parse(new[]{"Current session","12% used","Weekly limits","All models","75% used"},now).Current.UsedPercent==75,"English");
            Check(ServiceReading.Limiting(new QuotaWindow{ResetUtc=now.AddMinutes(-2), UsedPercent=100},a.Five)==a.Five,"reset");
            TestClaudeDeadlines(now);
            var today=DateTime.Today;
            string testTime=DateTimeOffset.Now.ToString("o");
            string sample="{\"type\":\"assistant\",\"timestamp\":\""+testTime+"\",\"message\":{\"id\":\"sample\",\"content\":[{\"text\":\"not counted\"}],\"usage\":{\"input_tokens\":10,\"output_tokens\":7,\"cache_creation_input_tokens\":4,\"cache_read_input_tokens\":100}}}";
            string result="{\"type\":\"result\",\"timestamp\":\""+testTime+"\",\"uuid\":\"total\",\"usage\":{\"input_tokens\":100,\"output_tokens\":21}}";
            TestGoogleRefresh();
            TestIncremental(today,sample,result);
            var file=new FileInfo(".dev/audit.jsonl");
            File.WriteAllLines(file.FullName,new[]{sample,sample.Replace("tokens\":7","tokens\":8"),sample,result,sample.Replace("assistant","user")});
            var token=ClaudeTokenUsage.ReadFiles(today,new[]{file,file});
            Check(token.Records==1 && token.Days.Last()==122 && token.Input.Last()==14 && token.Output.Last()==8 &&
                token.Cache.Last()==100 && !token.Days.First().HasValue && token.Issues==0,"stream ids, totals, cache, unknown days");
            File.WriteAllLines(file.FullName,new[]{result,result});
            token=ClaudeTokenUsage.ReadFiles(today,new[]{file});
            Check(token.Records==1 && token.Days.Last()==121,"audit result fallback");
            string desktopLine=sample.Replace("\"type\":\"assistant\"","\"entrypoint\":\"claude-desktop\",\"type\":\"assistant\"");
            File.WriteAllLines(file.FullName,new[]{desktopLine,desktopLine.Replace("claude-desktop","cli").Replace("sample","other"),sample.Replace("sample","unmarked")});
            var sourceSet=new System.Collections.Generic.HashSet<string>{file.FullName};
            token=ClaudeTokenUsage.ReadFiles(today,new[]{file},sourceSet);
            Check(token.Records==1 && token.Days.Last()==121,"shared projects folder only includes Claude Desktop");
            File.Delete(file.FullName);
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            Visuals.Initialize();
            var prefs=new Preferences {Animations=false,PetEnabled=false,StoragePath=".dev/test-preferences.json"};
            Visuals.ApplyAppearance(prefs);
            Motion.Enabled=false;
            if(args.Contains("--check-cache")){new Meter(prefs).CheckSavedProfile();return 0;}
            new Meter(prefs).TestCodexPolling(Check);
            new Meter(prefs).TestCache(Check);
            var meter=new Meter(prefs);
            var c=new QuotaSnapshot{Primary=new QuotaWindow{UsedPercent=16,Minutes=10080,ResetUtc=now.AddDays(4)},Source="Codex",UpdatedUtc=now};
            meter.CheckRender(c,a,d,".dev/demo");
            meter.CheckRender(c,a,new ServiceReading{State=ReadingState.Empty},".dev/empty");
            long captured=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-45;
            meter.ImportSnapshot(new[]{"/claude-snapshot="+(captured-4000)+",0,0,"+(captured+5000)+","+(captured+190000)});
            Check(!meter.Imported.Snapshot,"old screenshot ignored");
            meter.ImportSnapshot(new[]{"/claude-snapshot="+captured+",0,0,"+(captured+5000)+","+(captured+190000)});
            Check(meter.Imported.Snapshot && meter.Imported.Current.UsedPercent==0,"temporary screenshot reading");
            var snapshot=meter.Imported;
            if(args.Contains("--live"))
            {
                var g=OtherQuotas.ReadGoogle(Environment.GetEnvironmentVariable("TOKENER_TEST_AGY"));
                var r=System.Threading.Tasks.Task.Run(()=>OtherQuotas.ReadClaude()).Result;
                Console.WriteLine("Google: "+g.State+", Claude: "+r.State+"; source="+(r.FromPanel?"settings":"history"));
                // Keep the same online channel for account/usage/read as in Meter.Start.
                Action<QuotaSnapshot> listen=update=>{};
                QuotaReader.Updated+=listen;
                var live=System.Threading.Tasks.Task.Run(()=>QuotaReader.Read()).Result;
                Console.WriteLine("Codex connected: "+live.HasWindows+" "+live.Error);
                
                meter.CheckRender(live,g,r,".dev/live");
                if(r.Current==null) meter.CheckRender(live,g,snapshot,".dev/snapshot");
                QuotaReader.Updated-=listen;
                QuotaReader.Stop();
                Check(g.Current!=null && live.HasWindows,"online providers");
            }
            Console.WriteLine("Passed "+checks+" quota assertions and WPF renders.");
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally
        {
            // Finish WPF cleanup on this STA instead of during CLR teardown.
            var dispatcher=Application.Current?.Dispatcher;
            if(dispatcher!=null && !dispatcher.HasShutdownStarted)dispatcher.InvokeShutdown();
        }
    }
}
