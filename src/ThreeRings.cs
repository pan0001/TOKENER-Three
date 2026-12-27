using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TOKENER
{
    internal sealed partial class Meter
    {
        ServiceReading google=new ServiceReading(), claude=new ServiceReading();
        bool readingGoogle,readingClaude,manualClaude;
        DateTime nextGoogle,nextClaude,lastGoogle;
        static readonly Brush Orange=Ink("#F4804C");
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
            for(int i=0;i<18;i++)
            {
                await Task.Delay(2500);
                if(badge.Dispatcher.HasShutdownStarted) return;
                var state=new { Visible=badge.IsVisible, Compact=compactRings, RingCount=Enumerable.Range(1,3).Count(k=>B<Grid>("Disk"+k).IsVisible), BadgeWidth=badge.ActualWidth, BadgeHeight=badge.ActualHeight,
                    Codex=data?.HasWindows==true, Google=google.State.ToString(), Claude=claude.State.ToString(),
                    FromUsagePage=claude.FromPanel, FromDesktopTray=claude.FromTray && claude.Current!=null, AutoTray=prefs.Shows("ClaudeTray"), Snapshot=claude.Snapshot, GoogleSegments=B<Canvas>("GoogleRing").Children.Count,
                    ClaudeKnown=claude.Current!=null, ClaudeTokensChecked=localSeries[2]!=null, ClaudeTokensKnown=localSeries[2]?.Records>0, LocalSessions=QuotaReader.AllowSessions };
                try
                {
                    var folder=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TOKENER-Three");
                    System.IO.Directory.CreateDirectory(folder);
                    var file=System.IO.Path.Combine(folder,"startup.json");
                    AtomicFile.Write(file,new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(state),false,true);
                }
                catch(Exception) { return; }
                if(i>=3 && state.Visible && state.Codex && state.Google=="Ok" && state.ClaudeKnown && !state.Snapshot) return;
            }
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
            if((now-lastGoogle).TotalSeconds>=10) nextGoogle=now;
            manualClaude=true;
            nextClaude=now;
            PollOthers(now);
            Refresh();
        }
        void PollOthers(DateTime now)
        {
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
            var reading=await Task.Run(()=>ag ? OtherQuotas.ReadGoogle() : OtherQuotas.ReadClaude(automatic,request));
            if(badge.Dispatcher.HasShutdownStarted || badge.Dispatcher.HasShutdownFinished) return;
            if(ag)
            {
                readingGoogle=false;
                google=reading;
                nextGoogle=DateTime.UtcNow.AddMinutes(reading.State==ReadingState.Ok ? 3 : 5);
                foreach(var value in new[]{google.Five,google.Week})
                    if(value?.ResetUtc!=null && value.ResetUtc.Value.AddSeconds(2)<nextGoogle)
                        nextGoogle=value.ResetUtc.Value.AddSeconds(2);
            }
            else
            {
                readingClaude=false;
                nextClaude=manualClaude ? DateTime.UtcNow : DateTime.UtcNow.AddSeconds(30);
                FetchLocalTokens(request,true);
                if((claude.FromPanel || claude.Snapshot) && !reading.FromPanel && reading.At<=claude.At &&
                    DateTime.UtcNow-claude.At<TimeSpan.FromMinutes(35) && claude.Current!=null)
                    return;
                if(claude.At==reading.At && claude.State==reading.State) return;
                claude=reading;
                if(tokenSource==2) DrawWeek();
            }
            Render();
            placement.Update();
        }

        static string Compact(QuotaWindow window) => QuotaRow.Percent(window,true);
        string ServiceSummary(QuotaWindow codex) =>
            "Codex "+Compact(codex)+" · Gemini "+Compact(google.Current)+" · Claude "+Compact(claude.Current);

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
            compactRings=NeedCompact;
            bool rings=prefs.Format!=2, numbers=prefs.Format!=1;
            bool side=numbers && !compactRings;
            bool labels=prefs.Shows("Labels");
            int diameter=compactRings ? 32 : 31;
            for(int i=1;i<=3;i++)
            {
                B<Grid>("Disk"+i).ShowPart(rings);
                var box=B<Viewbox>(i==1?"RingBox":"RingBox"+i);
                box.Width=box.Height=diameter;
                B<Viewbox>("LabelBox"+i).ShowPart(compactRings);
                B<StackPanel>("Info"+i).ShowPart(side);
                B<StackPanel>("Info"+i).Margin=new Thickness(rings ? 4 : 0,0,0,0);
                B<TextBlock>("Tag"+i).ShowPart(labels);
            }
            var zoom=B<ScaleTransform>("BadgeZoom");
            zoom.ScaleX=zoom.ScaleY=Zoom;
            int group=6+(rings?diameter:0)+(side ? (rings ? 45 : 41) : 0);
            badge.Width=Math.Ceiling((6+3*group)*Zoom);
            UpdateBadgePreviews();
        }

        void RenderServices(QuotaWindow codex,bool local,bool show)
        {
            var values=new[]{codex,google.Current,claude.Current};
            DrawSolid("Outer",codex,14.2,Visuals.Brush("Outer"));
            DrawGoogle(values[1]);
            DrawSolid("Inner",values[2],14.2,Orange);
            B<Path>("Outer").Opacity=local ? .65 : 1;
            P<CheckBox>("OptLabels").IsEnabled=prefs.Format!=1;
            for(int i=0;i<3;i++)
            {
                var w=values[i];
                string text=Compact(w)+(i==2 && claude.Snapshot ? "*" : "");
                foreach(var key in new[]{"Value","Center"})
                {
                    var number=B<TextBlock>(key+(i+1));
                    number.Text=text;
                    number.Opacity=w==null ? .65 : i==0 && local ? .7 : 1;
                    number.Foreground=Visuals.Brush(w?.IsLow==true ? "BarAlert" : "BarText");
                }
            }
            LayoutRings();
            P<TextBlock>("PaletteName").Text=Visuals.PaletteName(prefs.Palette);
            P<TextBlock>("BarPreviewHint").Text=show ?
                Ui.T("从左到右为 Codex、Gemini、Claude。每项取剩余最少的周期。","Left to right · Codex, Gemini, Claude. Lowest remaining limit per service.") :
                Ui.T("已隐藏，可从系统托盘打开","Hidden · open from tray");
            P<Rectangle>("BarPreview").Opacity=show ? 1 : .45;
            P<TextBlock>("GroupCaption").Text=Ui.T("剩余额度","Remaining");
            void Row(string key,ServiceReading row)
            {
                void Cell(string suffix,QuotaWindow window)
                {
                    var label=P<TextBlock>(key+suffix);
                    label.Text=QuotaRow.Percent(window,false);
                    label.Foreground=Visuals.Brush(window==null ? "Muted" : window.IsLow ? "Danger" : "Text");
                    label.ToolTip=prefs.Shows("Time") && window?.ResetUtc!=null ? QuotaRow.ResetText(window.ResetUtc.Value,true) : null;
                }
                Cell("Five",row.Five);
                Cell("Week",row.Week);
            }
            var limits=new[]{data?.Primary,data?.Secondary};
            Row("Cx",new ServiceReading{
                Five=prefs.Shows("Short") ? limits.FirstOrDefault(w=>w?.Minutes==300) : null,
                Week=prefs.Shows("Week") ? limits.FirstOrDefault(w=>w?.Minutes==10080) : null
            });
            Row("Ag",google);
            Row("Cl",claude);
            string State(ServiceReading row,bool cl) => row.Current==null ? row.Status(cl) : row.At.ToLocalTime().ToString("HH:mm");
            string note="Gemini · "+State(google,false)+"     Claude · "+State(claude,true);
            if(claude.FromTray && claude.Current!=null)note+=Ui.T("（桌面版）"," (Desktop)");
            if(claude.Snapshot) note+=Ui.T("（截图，非实时）"," (screenshot, not live)");
            if(claude.Current==null && claude.State!=ReadingState.Loading)
                note+=prefs.Shows("ClaudeTray") && !ClaudeTray.Paused ?
                    Ui.T("\n保持 Claude 运行，空闲时自动同步。也可点顶部刷新。","\nKeep Claude open for idle sync or use Refresh.") :
                    Ui.T("\n托盘自动刷新已暂停，可从 Claude 用量页更新。","\nTray refresh paused. Open Claude Usage to update.");
            P<TextBlock>("ProviderNote").Text=note;
        }

        void DrawSolid(string name,QuotaWindow window,double radius,Brush color)
        {
            var path=B<Path>(name);
            var track=B<Ellipse>(name+"Track");
            track.StrokeThickness=path.StrokeThickness=RingStroke;
            track.Width=track.Height=2*radius+RingStroke;
            Canvas.SetLeft(track,16-track.Width/2);
            Canvas.SetTop(track,16-track.Height/2);
            path.Stroke=track.Stroke=color;
            track.StrokeDashArray=window==null ? PendingDashes : null;
            track.Opacity=window==null ? .62 : .22;
            Motion.Ring(path,radius,window==null ? 0 : 1-window.UsedPercent/100,window!=null,prefs.Counterclockwise);
        }

        Tuple<double,double,bool> googleShape;
        void DrawGoogle(QuotaWindow window)
        {
            double fraction=window==null ? -1 : 1-window.UsedPercent/100;
            var shape=Tuple.Create(fraction,RingStroke,prefs.Counterclockwise);
            if(shape.Equals(googleShape)) return;
            googleShape=shape;
            var ring=B<Canvas>("GoogleRing");
            ring.Children.Clear();
            const double radius=14.2;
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
                ring.Children.Add(new Path{Data=g,StrokeThickness=RingStroke,Stroke=GoogleColors[index],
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
