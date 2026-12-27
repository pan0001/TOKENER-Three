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
        // The original week, budget, alerts and account revision belong to Codex.
        // Local sources are independent and scoped to this Windows profile.
        int tokenSource,localGeneration;
        readonly TokenSeries[] localSeries=new TokenSeries[3];
        readonly bool[] localBusy=new bool[3];
        readonly DateTime[] localChecked=new DateTime[3];
        TokenSeries Selected => localSeries[tokenSource];
        bool CanViewActive => tokenSource==0 ? CanShowStats : prefs.Shows("Tokens");
        long?[] ActiveDays => tokenSource==0 ? (CanShowStats ? week : null) : Selected?.Days;
        DateTime ActiveEnd => tokenSource==0 ? (weekEnd==default(DateTime) ? DateTime.Today : weekEnd) :
            Selected?.End ?? DateTime.Today;
        bool ActiveLoading => tokenSource==0 ? loadingWeek : localBusy[tokenSource];
        bool ActiveError => tokenSource==0 ? weekError : Selected!=null && Selected.Issues>0 && Selected.Records==0;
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

        void OpenService()
        {
            if(!dialogOpen && !prefs.Presenting && prefs.Shows("Tokens"))
            {
                int index=ServiceAt(Mouse.GetPosition(surface).X,surface.ActualWidth);
                if(!panel.IsVisible || index!=tokenSource)
                {
                    SelectSource(index);
                    Open(false);
                    return;
                }
            }
            Toggle(false);
        }

        void SelectSource(int index)
        {
            if(tokenSource==index)return;
            tokenSource=index;
            P<RadioButton>("UsageSource"+index).IsChecked=true;
            P<RadioButton>("ReportSource"+index).IsChecked=true;
            TokenChart.Clear(panel,true);
            TokenChart.Clear(panel,false);
            monthKey=selectedDay=0;
            DrawWeek();
            if(index!=0)FetchLocalTokens();
            else if(panel.IsVisible && readingStats)FetchWeek();
        }

        void ClearLocalTokens()
        {
            localGeneration++;
            Array.Clear(localSeries,0,3);
            Array.Clear(localChecked,0,3);
            if(tokenSource!=0)
            {
                TokenChart.Clear(panel,true);
                TokenChart.Clear(panel,false);
                P<TextBlock>("UsageSourceNote").Text=P<TextBlock>("ReportSourceNote").Text="";
                report=null;
            }
        }

        async void FetchLocalTokens(bool force=false)
        {
            int index=tokenSource;
            if(index==0 || localBusy[index] || !panel.IsVisible || (page!=View.Details && !analyzing) ||
                prefs.Presenting || !prefs.Shows("Tokens"))return;
            DateTime day=DateTime.Today;
            if(!force && localSeries[index]?.End==day && (DateTime.UtcNow-localChecked[index]).TotalSeconds<60)return;
            localBusy[index]=true;
            int generation=localGeneration;
            DrawWeek();
            TokenSeries value;
            try { value=await Task.Run(()=>index==1 ? GeminiUsage.Read(day) : ClaudeTokenUsage.Read(day)); }
            catch(Exception){value=new TokenSeries(day){Issues=1};}
            localBusy[index]=false;
            if(panel.Dispatcher.HasShutdownStarted || localGeneration!=generation || day!=DateTime.Today ||
                prefs.Presenting || !prefs.Shows("Tokens"))return;
            if(value.Records>0 || value.Issues==0 || localSeries[index]==null)
                localSeries[index]=value;
            else localSeries[index].Issues=value.Issues;
            localChecked[index]=DateTime.UtcNow;
            if(index==tokenSource)DrawWeek();
        }

        void DrawWeek()
        {
            if(prefs.Presenting || !prefs.Shows("Tokens"))return;
            P<Border>("UsageCard").ShowPart(true);
            P<Button>("AnalysisRefresh").IsEnabled=!ActiveLoading && (tokenSource!=0 || !busy);
            int length=OverviewSpan;
            var days=ActiveDays;
            P<TextBlock>("UsagePeriod").Text=Ui.T("近 "+length+" 天 Token 用量","Token usage · "+length+" days");
            System.Windows.Automation.AutomationProperties.SetName(P<Canvas>("Plot"),P<TextBlock>("UsagePeriod").Text);
            TokenChart.Draw(panel,days?.Skip(Math.Max(0,days.Length-length)).ToArray(),ActiveEnd,ActiveLoading,ActiveError,false,ActiveInk);
            SourceNote("Usage",length);
            DrawAnalysis();
        }

        void SourceNote(string pageName,int days)
        {
            var note=P<TextBlock>(pageName+"SourceNote");
            note.ToolTip=null;
            note.ShowPart(tokenSource!=0);
            if(tokenSource==0){note.Text="";return;}
            var dataSet=Selected;
            if(dataSet==null){note.Text=Ui.T("正在读取本机统计…","Loading local usage…");return;}
            string scope=tokenSource==1 ? Ui.T("本机 Gemini","Local Gemini") :
                Ui.T("本机 Claude Code 与 Cowork","Local Claude Code and Cowork");
            int first=TokenSeries.Length-days;
            if(!dataSet.Days.Skip(first).Any(n=>n.HasValue))
            {
                note.Text=ActiveError ? Ui.T("本地记录读取失败，请稍后刷新。","Couldn't read local records. Refresh to retry.") :
                    tokenSource==2 ? Ui.T("这段时间没有 Claude Code 或 Cowork 用量记录。普通桌面聊天的套餐百分比无法换算成 Token。",
                        "No Claude Code or Cowork records in this period. Desktop chat quota percentages do not give token counts.") :
                    Ui.T("这段时间没有本机 Gemini 记录。仅统计 Antigravity 中的 Gemini。","No local Gemini records in this period. Only Antigravity Gemini is counted.");
                return;
            }
            decimal Count(long[] series)=>series.Skip(first).Sum(n=>(decimal)n);
            decimal input=Count(dataSet.Input),output=Count(dataSet.Output),cache=Count(dataSet.Cache);
            string Parts(Func<decimal,string> format) =>
                Ui.T("输入 ","Input ")+format(input)+"  ·  "+Ui.T("输出 ","Output ")+format(output)+
                "  ·  "+Ui.T("缓存读取 ","Cache reads ")+format(cache);
            note.Text=scope+Ui.T(" · 合计含缓存读取"," · Total includes cache reads")+"\n"+Parts(TokenChart.Short);
            note.ToolTip=Parts(TokenChart.Exact);
            if(dataSet.Issues>0)note.Text+=Ui.T("\n部分记录无法读取，统计可能不完整。","\nSome records were unavailable. Totals may be incomplete.");
        }
    }
}
