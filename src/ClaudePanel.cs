using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace TOKENER
{
    // Read-only bridge to Claude Desktop's Usage page. No clicks, focus changes,
    // credential store, debugging port, web requests, or conversation history.
    internal static class ClaudePanel
    {
        [Conditional("RING_TEST")]
        static void Trace(string msg) => Console.WriteLine("Claude settings: "+msg);
        static readonly string[] Session={"当前会话","目前的工作階段","Current session"};
        static readonly string[] Weekly={"所有模型","所有模型用量","All models"};
        static readonly string[] Headings={"套餐使用限额","方案使用限制","Plan usage limits","Plan usage","每周限额","Weekly limits"};
        static readonly Regex Percent=new Regex(@"(?:已使用|已用|用量)\s*(?<pct>[0-9]{1,3}(?:\.[0-9]+)?)\s*[%％]|(?<pct>[0-9]{1,3}(?:\.[0-9]+)?)\s*[%％]\s*(?:used|已使用|已用)",RegexOptions.IgnoreCase);
        static readonly Regex Clock=new Regex(@"(?:(?:周|星期)(?<weekday>[一二三四五六日天])\s*)?(?<hour>\d{1,2}):(?<minute>\d{2})\s*重置");
        static DateTime? Reset(string text,bool weekly,DateTime now)
        {
            var match=Clock.Match(text);
            if(!match.Success || weekly!=match.Groups["weekday"].Success) return null;
            int h=int.Parse(match.Groups["hour"].Value), m=int.Parse(match.Groups["minute"].Value);
            if(h>23 || m>59) return null;
            var local=now.ToLocalTime();
            var when=local.Date.AddHours(h).AddMinutes(m);
            if(weekly)
            {
                int day="日一二三四五六天".IndexOf(match.Groups["weekday"].Value,StringComparison.Ordinal)%7;
                when=when.AddDays((7+day-(int)local.DayOfWeek)%7);
            }
            if(when<=local) when=when.AddDays(weekly ? 7 : 1);
            if(!weekly && (when-local).TotalHours>5.2) return null;
            return when.ToUniversalTime();
        }
        static QuotaWindow ReadRow(string text,bool weekly,DateTime utc)
        {
            var m=Percent.Match(text);
            if(!m.Success || !double.TryParse(m.Groups["pct"].Value,NumberStyles.AllowDecimalPoint,
                 CultureInfo.InvariantCulture,out double used) || used<0 || used>100) return null;
            return new QuotaWindow{UsedPercent=used,Minutes=weekly?10080:300,ResetUtc=Reset(text,weekly,utc)};
        }
        internal static ServiceReading Parse(IEnumerable<string> fields,DateTime utc)
        {
            var parts=fields.Select(s=>s.Trim()).Where(s=>s.Length>0 && s.Length<100).ToArray();
            int start=Array.FindIndex(parts,v=>Session.Contains(v,StringComparer.OrdinalIgnoreCase));
            int all=Array.FindIndex(parts,v=>Weekly.Contains(v,StringComparer.OrdinalIgnoreCase));
            if(start<0 || all<=start || !parts.Any(v=>Headings.Contains(v,StringComparer.OrdinalIgnoreCase))) return null;
            int end=Array.FindIndex(parts,all+1,v=>Regex.IsMatch(v,@"^(?:Fable|Opus|Sonnet|Haiku|额外用量|Extra usage|其他模型|Additional usage)",RegexOptions.IgnoreCase));
            if(end<0) end=parts.Length;
            var five=ReadRow(string.Join(" ",parts.Skip(start+1).Take(all-start-1)),false,utc);
            var week=ReadRow(string.Join(" ",parts.Skip(all+1).Take(Math.Min(10,end-all-1))),true,utc);
            if(five==null || week==null) return null;
            return new ServiceReading{Five=five,Week=week,At=utc,State=ReadingState.Ok,FromPanel=true};
        }
        static Condition Named(IEnumerable<string> labels) => new OrCondition(labels.Select(s=>
            (Condition)new PropertyCondition(AutomationElement.NameProperty,s,PropertyConditionFlags.IgnoreCase)).ToArray());

        static ServiceReading Inspect(AutomationElement root)
        {
            Trace("Checking usage heading");
            var anchor=root.FindFirst(TreeScope.Descendants,Named(Session));
            var heading=root.FindFirst(TreeScope.Descendants,Named(Headings));
            if(heading==null) {Trace("Usage page not found; session marker: "+(anchor!=null)); return null;}
            if(anchor==null) {Trace("session unavailable"); return null;}
            // Restrict further reads to the common quota pane, never the entire app.
            var walker=TreeWalker.ControlViewWalker;
            var scope=walker.GetParent(anchor);
            for(int depth=0;depth<8 && scope!=null && !Automation.Compare(scope,root);depth++,scope=walker.GetParent(scope))
            {
                if(scope.FindFirst(TreeScope.Descendants,Named(Weekly))==null) continue;
                var cache=new CacheRequest {TreeScope=TreeScope.Element,AutomationElementMode=AutomationElementMode.None};
                cache.Add(AutomationElement.NameProperty);
                var fields=new List<string>{heading.Current.Name};
                using(cache.Activate())
                {
                    var items=scope.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text));
                    if(items.Count>180) {Trace("Scope too broad");return null;}
                    foreach(AutomationElement node in items)
                    {
                        string label=node.Cached.Name?.Trim();
                        if(string.IsNullOrEmpty(label) || label.Length>96) continue;
                        fields.Add(label);
                        if(fields.Count>2 && Regex.IsMatch(label,@"^(Fable|Sonnet|Opus|额外用量|Extra usage)",RegexOptions.IgnoreCase)) break;
                    }
                }
                Trace("Usage markers="+fields.Count+"; percentages="+fields.Count(x=>Percent.IsMatch(x)));
                var snapshot=Parse(fields,DateTime.UtcNow);
                if(snapshot!=null) return snapshot;
                break;
            }
            Trace("No usable quota rows");
            return null;
        }
        internal static ServiceReading Read()
        {
            foreach(var process in Process.GetProcessesByName("Claude"))
            using(process)
            try
            {
                var h=process.MainWindowHandle;
                if(h==IntPtr.Zero) continue;
                string path=process.MainModule.FileName;
                if(!path.EndsWith(@"\app\Claude.exe",StringComparison.OrdinalIgnoreCase) &&
                   !path.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"AnthropicClaude")+@"\",StringComparison.OrdinalIgnoreCase)) continue;
                var windows=AutomationElement.RootElement.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ProcessIdProperty,process.Id));
                foreach(AutomationElement window in windows)
                {
                    if(window.Current.IsOffscreen) continue;
                    var read=Inspect(window);
                    if(read!=null) return read;
                }
            }
            catch(Exception e) { Trace(e.GetType().Name); }
            return null;
        }
    }
}
