using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TOKENER
{
    internal sealed partial class Meter
    {
        // The original week and account revision belong to Codex.
        // Local sources are independent and scoped to this Windows profile.
        int tokenSource,localGeneration;
        readonly TokenSeries[] localSeries=new TokenSeries[3];
        readonly bool[] localBusy=new bool[3];
        readonly DateTime[] localChecked=new DateTime[3];
        TokenSeries Selected => localSeries[tokenSource];
        bool CanViewActive => prefs.Shows("Tokens") && (tokenSource!=0 || CanShowStats || (data?.NeedsLogin!=true && week!=null));
        long?[] ActiveDays => tokenSource==0 ? (CanViewActive ? week : null) : Selected?.Days;
        DateTime ActiveEnd => tokenSource==0 ? (weekEnd==default(DateTime) ? DateTime.Today : weekEnd) :
            Selected?.End ?? DateTime.Today;
        bool ActiveLoading => tokenSource==0 ? loadingWeek : localBusy[tokenSource];
        bool ActiveError => cachedDays[tokenSource] || (tokenSource==0 ? weekError : Selected!=null && Selected.Issues>0 && Selected.Records==0);
        SolidColorBrush ActiveInk => tokenSource==0 || SystemParameters.HighContrast ? Visuals.Brush("Short") :
            (SolidColorBrush)(tokenSource==1 ? GoogleColors[0] : Orange);
        int OverviewSpan => tokenSource!=0 && Selected!=null &&
            !Selected.Days.Skip(TokenSeries.Length-7).Any(n=>n.HasValue) &&
            Selected.Days.Skip(TokenSeries.Length-30).Any(n=>n.HasValue) ? 30 : 7;

        void SetupSources()
        {
            foreach(string pageName in new[]{"Usage","Report"})
            foreach(int index in new[]{0,1,2})
                P<RadioButton>(pageName+"Source"+index).Checked+=(s,e)=>SelectSource(index);
        }
        static int ServiceAt(double x,double width) =>
            width>0 ? Math.Max(0,Math.Min(2,(int)(3*x/width))) : 0;

        void OpenService(bool preferences=false)
        {
            if(!dialogOpen && !prefs.Presenting)
            {
                int index=ServiceAt(Mouse.GetPosition(surface).X,surface.ActualWidth);
                if(!panel.IsVisible || index!=tokenSource || (preferences && !settings))
                {
                    SelectSource(index);
                    Open(preferences);
                    return;
                }
            }
            Toggle(preferences);
        }

        void SelectSource(int index)
        {
            if(tokenSource==index)return;
            tokenSource=index;
            selectingMode=true;
            try { ((RadioButton)P<System.Windows.Controls.Primitives.UniformGrid>("Mode").Children[Options.Mode]).IsChecked=true; }
            finally { selectingMode=false; }
            ResetReplayView();
            ClearRecent();
            foreach(var strip in strips)strip.Reset();
            Motion.Top(P<ScrollViewer>("DetailScroll"));
            Motion.Top(P<ScrollViewer>("DayScroll"));
            P<RadioButton>("UsageSource"+index).IsChecked=true;
            P<RadioButton>("ReportSource"+index).IsChecked=true;
            TokenChart.Clear(panel,true);
            TokenChart.Clear(panel,false);
            monthKey=selectedDay=0;
            Render();
            DrawWeek();
            if(index!=0)FetchLocalTokens();
            else if(panel.IsVisible && readingStats)FetchWeek();
        }

        void ClearLocalTokens()
        {
            localGeneration++;
            Array.Clear(localSeries,0,3);
            Array.Clear(localChecked,0,3);
            Array.Clear(cachedDays,1,2);
            Array.Clear(dayStamps,1,2);
            if(tokenSource!=0)
            {
                TokenChart.Clear(panel,true);
                TokenChart.Clear(panel,false);
                P<TextBlock>("UsageSourceNote").Text=P<TextBlock>("ReportSourceNote").Text="";
                report=null;
            }
        }

        async void FetchLocalTokens(bool force=false,bool desktopBackground=false,int backgroundIndex=0)
        {
            int index=backgroundIndex!=0 ? backgroundIndex : desktopBackground ? 2 : tokenSource;
            if(index==0 || localBusy[index] || prefs.Presenting || !prefs.Shows("Tokens"))return;
            if(backgroundIndex!=0)
            {
                if(!verifyCache && (!HasGoals(index) || !prefs.For(index).GoalAlerts))return;
            }
            else if(desktopBackground)
            {
                if(!prefs.Shows("ClaudeTray") && !(HasGoals(2) && prefs.Claude.GoalAlerts))return;
            }
            else if(!panel.IsVisible || (!readingStats && page!=View.SyncPage))return;
            DateTime day=DateTime.Today;
            if(!force && localSeries[index]?.End==day && (DateTime.UtcNow-localChecked[index]).TotalSeconds<60)return;
            localBusy[index]=true;
            int generation=localGeneration;
            var prior=localSeries[index];
            if(index==tokenSource)DrawWeek();
            TokenSeries value;
            try { value=await Task.Run(()=>index==1 ? GeminiUsage.Read(day,null,prior) : ClaudeTokenUsage.Read(day,prior)); }
            catch(Exception){value=new TokenSeries(day){Issues=1};}
            localBusy[index]=false;
            if(panel.Dispatcher.HasShutdownStarted || localGeneration!=generation || day!=DateTime.Today ||
                prefs.Presenting || !prefs.Shows("Tokens"))return;
            if(value.Issues==0 && value.Records>0 && prior?.Days.Last()!=value.Days.Last())
                activity[index].Touch(DateTime.UtcNow);
            ApplyLocalDays(index,value);
            if(index==tokenSource)DrawWeek();
            if(!ReferenceEquals(value,prior) && (index==2 || index==tokenSource))Render();
        }

        long? ClaudeToday => prefs.Shows("Tokens") && localSeries[2]?.End==DateTime.Today ?
            localSeries[2].Days.Last() : null;

        void DrawWeek()
        {
            if(DeferPanel || prefs.Presenting || !prefs.Shows("Tokens"))return;
            P<Border>("UsageCard").ShowPart(true);
            P<Button>("AnalysisRefresh").IsEnabled=!ActiveLoading && (tokenSource!=0 || !busy);
            int length=OverviewSpan;
            var days=ActiveDays;
            P<TextBlock>("UsagePeriod").Text=Ui.T("近 "+length+" 天 Token 用量","Token usage · "+length+" days");
            System.Windows.Automation.AutomationProperties.SetName(P<Canvas>("Plot"),P<TextBlock>("UsagePeriod").Text);
            TokenChart.Draw(panel,days?.Skip(Math.Max(0,days.Length-length)).ToArray(),ActiveEnd,ActiveLoading,ActiveError,false,ActiveInk);
            SourceNote("Usage",length);
            if(tokenSource==2)
            {
                P<TextBlock>("UsagePeriod").Text=Ui.T("Claude 用量 · 近 "+length+" 天","Claude usage · "+length+" days");
                var hint=P<TextBlock>("WeekHint");
                if(!ActiveLoading && !ActiveError && !((days?.Skip(days.Length-length).Any(n=>n.HasValue))??false))
                    hint.Text=Ui.T("Token 用量  ·  暂无记录","Tokens · No data");
            }
            DrawAnalysis();
        }

        // Quota percentages are separate from the token series and never
        // participate in totals, averages, CSV exports or budget alerts.
        void ReportLimits(int length)
        {
            var box=P<StackPanel>("DesktopHistory");
            box.Children.Clear();
            box.ShowPart(tokenSource!=0);
            if(tokenSource==0)return;
            var muted=Visuals.Brush("Muted");
            var fg=Visuals.Brush("Text");
            var ink=ActiveInk;
            TextBlock Label(string title,bool strong=false) => new TextBlock {
                Text=title,FontSize=strong?13:12,Foreground=strong?fg:muted,
                FontWeight=strong?FontWeights.SemiBold:FontWeights.Normal,VerticalAlignment=VerticalAlignment.Center
            };
            string Percent(double value)=>value.ToString("0.#",Ui.Numbers)+"%";
            Grid Line(string left,string right)
            {
                var container=new Grid{Height=25};
                container.Children.Add(Label(left,true));
                var end=Label(right);
                end.HorizontalAlignment=HorizontalAlignment.Right;
                container.Children.Add(end);
                return container;
            }
            var service=ActiveReading;
            var last=service.State==ReadingState.Cached ? SavedAt(service.At) : service.Current==null ? Ui.T("等待同步","Pending") :
                service.At.ToLocalTime().ToString("HH:mm")+(service.Snapshot?Ui.T(" · 截图"," · screenshot"):
                service.FromPanel?Ui.T(" · 用量页"," · Usage page"):Ui.T(" · 已同步"," · synced"));
            box.Children.Add(Line(ActiveName+Ui.T(" · 已用额度"," · quota used"),last));
            void Bar(string label,QuotaWindow value)
            {
                bool known=value!=null && !QuotaRow.Expired(value);
                var line=Line(label,known?Percent(value.UsedPercent):"—");
                var track=new Grid{Height=5,Margin=new Thickness(Ui.En?116:87,0,48,0)};
                var color=SystemParameters.HighContrast?fg:ink;
                track.Children.Add(new Border{CornerRadius=new CornerRadius(3),Background=color,Opacity=.17});
                if(known)
                {
                    double fraction=Math.Max(0,Math.Min(1,value.UsedPercent/100d));
                    var fill=new Border{CornerRadius=new CornerRadius(3),Background=color,HorizontalAlignment=HorizontalAlignment.Left};
                    track.SizeChanged+=(sender,e)=>fill.Width=fraction*e.NewSize.Width;
                    track.Children.Add(fill);
                    if(value.ResetUtc.HasValue && prefs.Shows("Time"))line.ToolTip=QuotaRow.ResetText(value.ResetUtc.Value,true);
                }
                line.Children.Add(track);
                box.Children.Add(line);
            }
            Bar(Ui.T("5 小时","5-hour limit"),service.Five);
            Bar(Ui.T("每周总额","Weekly total"),service.Week);
            if(tokenSource!=2)return;
            var rows=claude.History.Where(t=>t.Time.Date>=ActiveEnd.Date.AddDays(1-length) && t.Time.Date<=ActiveEnd.Date)
                .GroupBy(t=>t.Time.Date).Select(g=>g.Last()).OrderByDescending(t=>t.Time).ToArray();
            if(rows.Length==0)return;
            var heading=Line(Ui.T("每日最后一次读数","Last reading each day"),Ui.T("会话   /   每周","Session   /   Week"));
            heading.Margin=new Thickness(0,11,0,3);
            box.Children.Add(heading);
            var viewer=new ScrollViewer{MaxHeight=131,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Padding=new Thickness(0,0,4,0)};
            var list=new StackPanel();
            foreach(var item in rows)
            {
                var row=Line(item.Time.ToString("MM/dd  HH:mm"),Percent(item.Five)+"    /    "+Percent(item.Week));
                list.Children.Add(row);
            }
            viewer.Content=list;
            box.Children.Add(viewer);
        }

        void SourceNote(string pageName,int days)
        {
            var note=P<TextBlock>(pageName+"SourceNote");
            note.ToolTip=null;
            bool cached=cachedDays[tokenSource];
            note.ShowPart(tokenSource!=0 || cached);
            if(tokenSource==0){note.Text=cached ? TokenStamp : "";return;}
            var dataSet=Selected;
            if(dataSet==null){note.Text=Ui.T("正在读取本机统计…","Loading local usage…");return;}
            string scope=tokenSource==1 ? Ui.T("本机 Gemini","Local Gemini") :
                Ui.T("Claude 桌面版记录","Claude Desktop records");
            int first=TokenSeries.Length-days;
            if(!dataSet.Days.Skip(first).Any(n=>n.HasValue))
            {
                note.Text=ActiveError ? Ui.T("本地记录读取失败，请稍后刷新。","Couldn't read local records. Refresh to retry.") :
                    tokenSource==2 ? Ui.T("本机未找到这段时间的 Claude 桌面版 Token 记录。仅统计带实际计数的会话。",
                        "No Claude Desktop token records in this period. Only sessions reporting actual token counts are included.") :
                    Ui.T("这段时间没有本机 Gemini 记录。仅统计 Antigravity 中的 Gemini。","No local Gemini records in this period. Only Antigravity Gemini is counted.");
                return;
            }
            decimal Count(long[] series)=>series.Skip(first).Sum(n=>(decimal)n);
            decimal input=Count(dataSet.Input),output=Count(dataSet.Output),cache=Count(dataSet.Cache);
            string Parts(Func<decimal,string> format) =>
                Ui.T("输入 ","Input ")+format(input)+"  ·  "+Ui.T("输出 ","Output ")+format(output)+
                "  ·  "+Ui.T("缓存读取 ","Cache reads ")+format(cache);
            note.Text=(cached ? TokenStamp+" · " : "")+scope+Ui.T(" · 合计含缓存读取"," · Total includes cache reads")+"\n"+Parts(TokenChart.Short);
            note.ToolTip=Parts(TokenChart.Exact);
            if(tokenSource==2)
                note.Text+=Ui.T("\n仅统计本机有 Token 记录的桌面会话。","\nOnly local Desktop sessions that report token counts are included.");
            if(dataSet.Issues>0)note.Text+=Ui.T("\n部分记录无法读取，统计可能不完整。","\nSome records were unavailable. Totals may be incomplete.");
        }
    }
}
