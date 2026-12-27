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
                        dc.DrawRectangle(new VisualBrush(target),null,new Rect(size));
                    }
                    bitmap.Render(frame);
                }
                else bitmap.Render(target);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using(var file=File.Create(path)) png.Save(file);
            }
            Image(badgeFace,badge.Width,40,4,prefix+"-badge.png",true);
            Image(detailFace,panel.Width,panel.Height,1,prefix+"-panel.png",false);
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
            var screen=new[]{"套餐使用限额","Ultra","当前会话","2 倍","22:30 重置","已使用 0%","每周限额","所有模型","2 倍","周四06:00 重置","已使用 0%","Fable","已使用 97%"};
            var empty=ClaudePanel.Parse(screen,now);
            Check(empty.Current.UsedPercent==0 && empty.Week.ResetUtc.HasValue,"0% used is full, Fable excluded");
            Check(ClaudePanel.Parse(screen.Where(s=>!s.Contains("0%")),now)==null,"no Fable fallback");
            Check(ClaudePanel.Parse(new[]{"Current session","12% used","Weekly limits","All models","75% used"},now).Current.UsedPercent==75,"English");
            Check(ServiceReading.Limiting(new QuotaWindow{ResetUtc=now.AddMinutes(-2), UsedPercent=100},a.Five)==a.Five,"reset");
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
                var live=System.Threading.Tasks.Task.Run(()=>QuotaReader.Read()).Result;
                Console.WriteLine("Codex connected: "+live.HasWindows+" "+live.Error);
                
                meter.CheckRender(live,g,r,".dev/live");
                if(r.Current==null) meter.CheckRender(live,g,snapshot,".dev/snapshot");
                QuotaReader.Stop();
                Check(g.Current!=null && live.HasWindows,"online providers");
            }
            Console.WriteLine("Passed "+checks+" quota assertions and WPF renders.");
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
