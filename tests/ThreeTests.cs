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
            if(prefix==".dev/demo")
            {
                prefs.Format=1;
                LayoutRings();
                if(badge.Width>120 || B<StackPanel>("Info1").Visibility==Visibility.Visible)throw new Exception("rings only");
                prefs.Format=2;
                LayoutRings();
                if(B<Grid>("Disk2").Visibility==Visibility.Visible)throw new Exception("numbers only");
                prefs.Format=0;
                LayoutRings();
                var day=DateTime.Today;
                localSeries[2]=new TokenSeries(day);
                localSeries[2].Add(day,100,30,20);
                localSeries[2].Add(day.AddDays(-10),200,10,15);
                var original=week;
                SelectSource(2);
                EnterPage(View.AnalysisPage);
                if(report.Total!=150 || report.Known!=1 || report.Days.Length!=7)throw new Exception("Claude week");
                P<RadioButton>("Range14").IsChecked=true;
                if(report.Total!=375 || report.Known!=2 || report.Days.Length!=14)throw new Exception("Claude fortnight");
                if(week!=original || P<Button>("GoalFromAnalysis").Visibility==Visibility.Visible)
                    throw new Exception("provider budget separation");
                P<RadioButton>("Range7").IsChecked=true;
                P<RadioButton>("ReportSource0").IsChecked=true;
                if(tokenSource!=0 || P<RadioButton>("UsageSource0").IsChecked!=true)throw new Exception("return to Codex");
                Back();
                ClearLocalTokens();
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
                B<Canvas>("GoogleRing").Children.Count!=(a.Current!=null && a.Current.UsedPercent<100?8:4))
                throw new Exception("rendered values");
            if(B<TextBlock>("Value3").Text=="—" && B<System.Windows.Shapes.Ellipse>("InnerTrack").StrokeDashArray==null)
                throw new Exception("missing data style");
            Console.WriteLine("Badge: "+ServiceSummary(ServiceReading.Limiting(c.Primary,c.Secondary))+"; tip rows="+readingTip.Rows.Count);
        }
    }
}

internal static class ThreeTests
{
    static int checks;
    static void Check(bool ok,string name){if(!ok) throw new Exception(name); checks++;}
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            var now=DateTime.UtcNow;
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
            Check(!ClaudeTray.NeedsRefresh(d,d.At.AddMinutes(19),false) && ClaudeTray.NeedsRefresh(d,d.At.AddMinutes(20),false),"wake only when stale");
            Check(!ClaudeTray.NeedsRefresh(d,d.At.AddMinutes(4),true) && ClaudeTray.NeedsRefresh(d,d.At.AddMinutes(5),true),"manual cooldown");
            var quotaRows=ClaudeTray.Parse(new[]{"5 小时限额：1%","每周 · 所有模型：0%","每周 · Fable：97%"},now);
            Check(quotaRows.FromTray && quotaRows.Five.UsedPercent==1 && quotaRows.Week.UsedPercent==0,"tray usage fields");
            Check(ClaudeTray.Parse(new[]{"5-hour limit: 10%","Weekly · Fable: 77%"},now)==null,"tray model is not weekly");
            var localDate=new DateTime(2026,12,31,22,30,0,DateTimeKind.Local);
            var trayReset=ClaudeTray.Parse(new[]{"5-hour limit: 19% · resets Jan 1, 1:30 AM","Weekly · all models: 22% · resets Jan 3, 2:30 AM"},localDate.ToUniversalTime());
            Check(trayReset.Five.ResetUtc?.ToLocalTime().Year==2027 && trayReset.Week.UsedPercent==22,"English tray year boundary");
            string history="{\"version\":2,\"samples\":[{\"t\":"+ts+",\"org\":\"first\",\"u\":{\"fh\":99,\"sd\":81}},{\"t\":"+ts+",\"org\":\"second\",\"u\":{}},{\"t\":"+ts+",\"org\":\"second\",\"u\":{\"fh\":1,\"sd\":0}}]}";
            var desk=OtherQuotas.ParseClaude(history,now);
            Check(desk.History.Length==1 && desk.History[0].Week==0 && desk.Current.UsedPercent==1,"user scope, absent fields, reported zero");
            var screen=new[]{"套餐使用限额","Ultra","当前会话","2 倍","22:30 重置","已使用 0%","每周限额","所有模型","2 倍","周四06:00 重置","已使用 0%","Fable","已使用 97%"};
            var empty=ClaudePanel.Parse(screen,now);
            Check(empty.Current.UsedPercent==0 && empty.Week.ResetUtc.HasValue,"0% used is full, Fable excluded");
            Check(ClaudePanel.Parse(screen.Where(s=>!s.Contains("0%")),now)==null,"no Fable fallback");
            Check(ClaudePanel.Parse(new[]{"Current session","12% used","Weekly limits","All models","75% used"},now).Current.UsedPercent==75,"English");
            Check(ServiceReading.Limiting(new QuotaWindow{ResetUtc=now.AddMinutes(-2), UsedPercent=100},a.Five)==a.Five,"reset");
            var today=DateTime.Today;
            string testTime=DateTimeOffset.Now.ToString("o");
            string sample="{\"type\":\"assistant\",\"timestamp\":\""+testTime+"\",\"message\":{\"id\":\"sample\",\"content\":[{\"text\":\"not counted\"}],\"usage\":{\"input_tokens\":10,\"output_tokens\":7,\"cache_creation_input_tokens\":4,\"cache_read_input_tokens\":100}}}";
            string result="{\"type\":\"result\",\"timestamp\":\""+testTime+"\",\"uuid\":\"total\",\"usage\":{\"input_tokens\":100,\"output_tokens\":21}}";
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
            var prefs=new Preferences {Animations=false,PetEnabled=false};
            Visuals.ApplyAppearance(prefs);
            Motion.Enabled=false;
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
    }
}
