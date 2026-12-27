using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TOKENER
{
    internal sealed partial class Meter
    {
        // Selection only controls the panel. Incoming updates have an explicit
        // owner so switching tabs cannot reassign a background sample or alert.
        static string Provider(int index) => index==1 ? "Antigravity" : index==2 ? "Claude" : "Codex";
        static string ShortName(int index) => index==1 ? "Gemini" : Provider(index);
        string ActiveName => ShortName(tokenSource);
        string ActiveTitle => tokenSource==1 ? "Antigravity · Gemini" : tokenSource==2 ? "Claude Desktop" : "Codex";
        ProviderOptions Options => prefs.For(tokenSource);
        bool selectingMode;
        ServiceReading ActiveReading => tokenSource==1 ? google : claude;
        bool ActiveBusy => tokenSource==0 ? busy || signingIn : tokenSource==1 ? readingGoogle : readingClaude;
        QuotaSnapshot DetailQuota => SnapshotFor(tokenSource);

        QuotaSnapshot SnapshotFor(int index)
        {
            if(index==0)return data;
            var row=index==1 ? google : claude;
            bool valid=(row.State==ReadingState.Ok || row.State==ReadingState.Cached) && !row.Snapshot;
            return new QuotaSnapshot {
                Source=Provider(index), Scope=Provider(index), UpdatedUtc=row.At,Cached=row.State==ReadingState.Cached,
                Primary=valid ? row.Five : null, Secondary=valid ? row.Week : null,
                Error=valid ? null : row.Status(index==2)
            };
        }

        QuotaWindow RingValue(int index,ServiceReading row)
        {
            int mode=prefs.For(index).Mode;
            if(mode==1)return row.ActiveFive;
            if(mode==2)return row.ActiveWeek;
            return row.Current;
        }

        void DrawProviderName()
        {
            P<TextBlock>("ProviderTitle").Text=ActiveTitle;
            P<System.Windows.Shapes.Ellipse>("ProviderDot").Fill=ActiveInk;
            string note="";
            if(tokenSource!=0 && ActiveReading.Current!=null)
                note=tokenSource==1 ? Ui.T("仅 Gemini 模型","Gemini models only") :
                    ActiveReading.FromPanel ? Ui.T("用量页","Usage page") : Ui.T("所有模型","All models");
            if(CachedQuota(tokenSource))note=SavedAt(DetailQuota.UpdatedUtc);
            P<TextBlock>("ProviderNote").Text=note;
            P<TextBlock>("BudgetPageTitle").Text=ActiveName+Ui.T(" 预算"," budget");
            P<TextBlock>("ReplayPageTitle").Text=ActiveName+Ui.T(" 额度回放"," quota replay");
            P<Button>("GoalFromSettings").Content=ActiveName+Ui.T(" Token 预算与提醒"," token budget and alerts");
            var button=P<Button>("Usage");
            var label=ActiveName+Ui.T(" 用量"," usage");
            P<TextBlock>("UsageAction").Text=label;
            P<System.Windows.Shapes.Path>("UsageArrow").ShowPart(tokenSource==0);
            button.ToolTip=tokenSource==0 ? Ui.T("在浏览器中查看 Codex 用量","View Codex usage in your browser") :
                Ui.T("查看 "+ActiveName+" 的用量分析","View "+ActiveName+" analytics");
            AutomationProperties.SetName(button,(string)button.ToolTip);
            P<Button>("Refresh").IsEnabled=!ActiveBusy;
            P<TextBlock>("ModeTitle").Text=ActiveName+Ui.T(" 显示周期"," quota windows");
            foreach(string option in new[]{"OptCards","OptCredits","OptPlan","AlertNew","AlertExpiry"})
                P<CheckBox>(option).ShowPart(tokenSource==0);
        }

        void RefreshActive()
        {
            activity[tokenSource].Touch(DateTime.UtcNow);
            if(tokenSource==0){Refresh();return;}
            var now=DateTime.UtcNow;
            if(tokenSource==1)
            {
                RequestGoogle(now);
            }
            else {manualClaude=true;nextClaude=now;}
            PollOthers(now);
            FetchLocalTokens(true);
            Render();
        }

        void DrawProviderSync()
        {
            var row=ActiveReading;
            bool ag=tokenSource==1;
            string Stamp(DateTime value)=>value==default(DateTime) ? Ui.T("暂无","Not yet") :
                value.ToLocalTime().ToString(Ui.T("M 月 d 日 HH:mm:ss","MMM d, HH:mm:ss"),Ui.Culture);
            string off=Ui.T("已关闭","Off");
            P<Button>("SyncNow").IsEnabled=!ActiveBusy;
            P<TextBlock>("SyncSource").Text=ag ? "Antigravity · Gemini" : row.FromPanel ?
                Ui.T("Claude 用量页","Claude usage page") : "Claude Desktop";
            P<TextBlock>("SyncTitle").Text=ActiveName+" · "+(row.State==ReadingState.Cached ? SavedAt(row.At) : row.Current==null ? row.Status(!ag) : Ui.T("额度已同步","Quota synced"));
            P<TextBlock>("SyncHint").Text=ag ?
                Ui.T("仅查询 Gemini 的五小时和每周额度。Token 统计仅包含本机 Gemini 记录。","Only Gemini limits and locally recorded Gemini tokens are shown.") :
                Ui.T("读取独立 Claude 桌面版套餐。仅统计本机有 Token 记录的桌面会话。","Claude Desktop plan limits and local sessions reporting token counts.");
            if(ag && row.Reused)
                P<TextBlock>("SyncHint").Text=Ui.T("本机记录未变化，沿用上次额度。手动刷新可立即联网核对。",
                    "No change in local records. Showing the last quota. Refresh to check online.");
            P<TextBlock>("SyncAt").Text=Stamp(row.At);
            double seconds=Math.Ceiling(((ag?nextGoogle:nextClaude)-DateTime.UtcNow).TotalSeconds);
            P<TextBlock>("SyncNext").Text=ActiveBusy ? Ui.T("正在核对","Syncing…") : seconds<=0 ? Ui.T("即将核对","Soon") :
                Ui.T(seconds+" 秒后","In "+seconds+"s");
            P<TextBlock>("SyncStats").Text=!prefs.Shows("Tokens") ? off : ActiveLoading ? Ui.T("正在读取","Loading…") :
                cachedDays[tokenSource] ? TokenStamp : ActiveError ? Ui.T("读取失败","Unavailable") : Selected==null ? Ui.T("等待统计","Pending") :
                Selected.Issues>0 ? Ui.T("部分记录","Partial data") :
                Selected.Records==0 ? Ui.T("暂无记录","No data") : Stamp(localChecked[tokenSource]);
            P<Grid>("SyncSessionRow").ShowPart(false);
            P<TextBlock>("SyncBadge").Text=!prefs.Shows("Badge") ? off :
                badge.IsVisible ? Ui.T("显示中","Visible") : Ui.T("已收起，可从托盘打开","Hidden · Open from tray");
        }

        readonly FocusPlanner[] planners={new FocusPlanner(),new FocusPlanner(),new FocusPlanner()};
        readonly ReplayHistory[] replays={new ReplayHistory(),new ReplayHistory(),new ReplayHistory()};
        readonly bool[] recaps=new bool[3];
        readonly Alerts[] limitAlerts={new Alerts(),new Alerts(),new Alerts()};
        readonly GoalAlerts[] budgetAlerts={new GoalAlerts(),new GoalAlerts(),new GoalAlerts()};
        FocusPlanner planner => planners[tokenSource];
        ReplayHistory replay => replays[tokenSource];
        bool recap { get=>recaps[tokenSource]; set=>recaps[tokenSource]=value; }

        void NotifyFor(int index,List<string> lines)
        {
            if(lines.Count>0)Notify(lines.Select(line=>ShortName(index)+" · "+line).ToList(),index);
        }

        void ObserveProvider(int index)
        {
            if(!clock.IsEnabled || CachedQuota(index))return;
            var sample=SnapshotFor(index);
            var now=DateTime.UtcNow;
            bool selected=tokenSource==index;
            if(prefs.Shows("Replay"))replays[index].Observe(sample,now,
                selected?replayPin:null,selected?replayAnchor:null);
            bool timing=planners[index].Active!=null;
            var lines=selected ? ObservePlanner(sample,now) : planners[index].Observe(sample,now);
            if(timing && planners[index].Active==null)recaps[index]=planners[index].History.Count>0;
            if(sample?.NeedsLogin==true){limitAlerts[index]=new Alerts();return;}
            lines.AddRange(limitAlerts[index].Observe(sample,prefs.Alerts,now));
            NotifyFor(index,lines);
        }

        bool HasGoals(int index)
        {
            var limits=prefs.For(index);
            return prefs.Shows("Tokens") && (limits.DailyGoal>0 || limits.MonthlyGoal>0);
        }
        Budget BudgetFor(int index)
        {
            var today=DateTime.Today;
            var series=localSeries[index];
            var values=cachedDays[index] ? null : index==0 ? (CanShowStats && weekEnd==today && !weekError ? week : null) :
                (prefs.Shows("Tokens") && series?.End==today && series.Issues==0 ? series.Days : null);
            var limits=prefs.For(index);
            return new Budget(values,today,limits.DailyGoal,limits.MonthlyGoal);
        }
        void CheckBudget(int index)
        {
            if(!cachedDays[index] && clock.IsEnabled && prefs.For(index).GoalAlerts && HasGoals(index))
                NotifyFor(index,budgetAlerts[index].Observe(BudgetFor(index)));
        }
    }
}
