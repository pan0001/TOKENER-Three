using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace TOKENER
{
    // Claude Desktop for Windows displays its current all-model limits in the
    // Electron status-icon menu. Only inspect this menu, never invoke an item.
    internal static class ClaudeTray
    {
        internal static string Status="Waiting";
        internal static volatile bool Paused;
        static DateTime retryAfter;
        internal static bool NeedsRefresh(ServiceReading history,DateTime now,bool manual)
        {
            return !history.Complete || !history.Five.ResetUtc.HasValue || !history.Week.ResetUtc.HasValue ||
                now-history.At>=TimeSpan.FromMinutes(manual?5:20);
        }

        // The right-click notification also asks Claude to refresh its own cache.
        // The menu can be suppressed by Windows or still contain a previous sample.
        // Prefer the fresh file even when the menu was never put on screen.
        internal static ServiceReading Refresh(ServiceReading prior,bool manual,string version)
        {
            var now=DateTime.UtcNow;
            if(!NeedsRefresh(prior,now,manual) || (!manual && now<retryAfter) || !Available(manual))
                return prior;
            var menu=Read(manual);
            if(Status=="Waiting" || Status=="Open")return prior;
            if(Status=="NoHost" || Status=="NoIcon" || Status=="Ambiguous")
            {
                retryAfter=now.AddMinutes(2);
                return prior;
            }
            retryAfter=now.AddMinutes(Status=="NoMenu" ? 1 : 10);
            for(int i=0;i<10;i++)
            {
                Thread.Sleep(400);
                var sample=OtherQuotas.ReadHistory(out var next,i==9 ? null : version);
                if(sample==null)continue;
                version=next;
                if(sample.At>prior.At)
                {
                    if(sample.Current!=null)Status="Updated";
                    if(prior.Owner!=null && sample.Owner==prior.Owner)
                        return PreferComplete(sample,menu);
                    return sample;
                }
            }
            if(menu?.Complete==true)
            {
                if(!prior.Complete && prior.Current!=null)return PreferComplete(prior,menu);
                return WithDetails(prior,menu,DateTime.UtcNow);
            }
            return prior;
        }
        // An open usage page can lag behind the desktop history. A pair of
        // explicit deadlines lets us check that both readings belong to the
        // same windows before using an earlier timestamp with higher usage.
        internal static bool HistoryAhead(ServiceReading file,ServiceReading details,DateTime now)
        {
            if(file?.Complete!=true || details?.Complete!=true || file.Owner==null ||
                file.Owner!=details.Owner || file.At<now.AddMinutes(-20))return false;
            bool SamePeriod(QuotaWindow row,QuotaWindow shown) =>
                row.Minutes==shown.Minutes && row.UsedPercent>=shown.UsedPercent &&
                shown.ResetUtc is DateTime end && end>file.At && end>now &&
                (end-file.At).TotalMinutes<=row.Minutes+2 &&
                (!row.ResetUtc.HasValue || row.ResetUtc==end);
            return SamePeriod(file.Five,details.Five) && SamePeriod(file.Week,details.Week) &&
                (file.Five.UsedPercent>details.Five.UsedPercent || file.Week.UsedPercent>details.Week.UsedPercent);
        }

        internal static ServiceReading WithDetails(ServiceReading file,ServiceReading details,DateTime now)
        {
            if(details.Owner!=null && details.Owner!=file.Owner)return file;
            details.Owner=file.Owner;
            details.History=file.History;
            return HistoryAhead(file,details,now) ? CopyTimes(file,details) : details;
        }

        internal static ServiceReading CopyTimes(ServiceReading file,ServiceReading details)
        {
            file.Five.ResetUtc=details.Five.ResetUtc;
            file.Week.ResetUtc=details.Week.ResetUtc;
            return file;
        }

        // Never splice percentages from different samples. A complete tray
        // reading can supersede a partial file only when the overlap agrees.
        internal static ServiceReading PreferComplete(ServiceReading sample,ServiceReading menu)
        {
            if(sample.Current==null || menu?.Complete!=true || (menu.Owner!=null && menu.Owner!=sample.Owner))
                return sample;
            if(sample.Complete)
            {
                menu.Owner=sample.Owner;
                if(HistoryAhead(sample,menu,DateTime.UtcNow))return CopyTimes(sample,menu);
                // An updated file owns the percentages. Only take matching
                // deadlines from the menu opened during this same check.
                if(sample.Five.UsedPercent==menu.Five.UsedPercent)sample.Five.ResetUtc=sample.Five.ResetUtc??menu.Five.ResetUtc;
                if(sample.Week.UsedPercent==menu.Week.UsedPercent)sample.Week.ResetUtc=sample.Week.ResetUtc??menu.Week.ResetUtc;
                return sample;
            }
            if(sample.ActiveFive!=null && sample.Five.UsedPercent!=menu.Five.UsedPercent)return sample;
            if(sample.ActiveWeek!=null && sample.Week.UsedPercent!=menu.Week.UsedPercent)return sample;
            menu.Owner=sample.Owner;
            menu.History=sample.History;
            return menu;
        }

        // The desktop history contains usage only. A newer reading can
        // inherit a deadline from the same organization and cycle, never a
        // percentage or a new observation time. Keep expired deadlines on
        // pre-reset samples so those samples cannot reappear as live data.
        internal static ServiceReading RestoreTimes(ServiceReading fresh,ServiceReading previous,DateTime now)
        {
            if(fresh.State!=ReadingState.Ok || fresh.Owner==null || previous?.Owner!=fresh.Owner ||
                previous.Snapshot || previous.At>now.AddMinutes(2))return fresh;
            void Restore(QuotaWindow current,QuotaWindow saved)
            {
                if(current==null || current.ResetUtc.HasValue || !(saved?.ResetUtc is DateTime reset) ||
                    saved.Minutes!=current.Minutes || reset<=previous.At ||
                    (reset-previous.At).TotalMinutes>current.Minutes+2)return;
                if(reset<=now)
                {
                    if(fresh.At<reset)current.ResetUtc=reset;
                    return;
                }
                if(fresh.At>=previous.At && current.UsedPercent>=saved.UsedPercent)
                    current.ResetUtc=reset;
            }
            Restore(fresh.Five,previous.Five);
            Restore(fresh.Week,previous.Week);
            return fresh;
        }

        // Electron shell/browser/ui/win/notify_icon_host.cc handles the
        // status icon's right-click. Validate both owner and GUID-less icon
        // with the shell before notifying it. Do not send global input.
        const string HostClass="Electron_NotifyIconHostWindow";
        const uint CancelMode=0x001F, TrayCallback=0x8001, RightDown=0x0204;
        [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint Size,Tick; }
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left,Top,Right,Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct Icon { public int Size; public IntPtr Window; public uint Id; public Guid Guid; }
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref Icon icon,out Rect rect);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string name,string title);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder name,int size);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr w,uint msg,IntPtr wp,IntPtr lp);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread,WindowCallback callback,IntPtr arg);
        delegate bool WindowCallback(IntPtr w,IntPtr arg);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        static string Class(IntPtr w)
        {
            var text=new StringBuilder(128);
            GetClassName(w,text,text.Capacity);
            return text.ToString();
        }
        static int Owner(IntPtr w){GetWindowThreadProcessId(w,out var pid);return pid;}
        static uint Last()
        {
            var info=new LastInput{Size=8};
            return GetLastInputInfo(ref info)?info.Tick:(uint)Environment.TickCount;
        }
        internal static bool Available(bool manual)
        {
            if(Paused || !Environment.UserInteractive || GetForegroundWindow()==IntPtr.Zero)return false;
            if(!manual && unchecked((uint)Environment.TickCount-Last())<12000)return false;
            if(SHQueryUserNotificationState(out var state)!=0 || state==1 || state==2 || state==3 || state==4 || state==7)return false;
            foreach(int code in new[]{1,2,4,16,17,18,91,92})if(GetAsyncKeyState(code)<0)return false;
            return true;
        }

        static IntPtr TrayHost(out uint id)
        {
            id=0;
            var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string apps=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps")+@"\Claude_";
            var hosts=new List<IntPtr>();
            for(IntPtr h=FindWindowEx(IntPtr.Zero,IntPtr.Zero,HostClass,null); h!=IntPtr.Zero;
                h=FindWindowEx(IntPtr.Zero,h,HostClass,null))
            try
            {
                using(var proc=Process.GetProcessById(Owner(h)))
                {
                    if(!proc.ProcessName.Equals("Claude",StringComparison.OrdinalIgnoreCase))continue;
                    var path=proc.MainModule.FileName;
                    bool packaged=path.StartsWith(apps,StringComparison.OrdinalIgnoreCase) &&
                        path.EndsWith(@"__pzs8sxrjxfjjc\app\Claude.exe",StringComparison.OrdinalIgnoreCase);
                    bool plain=path.StartsWith(Path.Combine(local,"AnthropicClaude")+@"\",StringComparison.OrdinalIgnoreCase) &&
                        path.EndsWith(@"\Claude.exe",StringComparison.OrdinalIgnoreCase);
                    if(packaged || plain)hosts.Add(h);
                }
            }
            catch(Exception){}
            if(hosts.Count!=1){Status="NoHost";return IntPtr.Zero;}
            // Electron's first tray icon is normally 3. Confirm the current icon
            // with the shell, including when Explorer has moved it to overflow.
            var icon=new Icon{Size=Marshal.SizeOf(typeof(Icon)),Window=hosts[0]};
            for(uint n=3;n<=12;n++)
            {
                icon.Id=n;
                if(Shell_NotifyIconGetRect(ref icon,out var rect)<0 || rect.Right<=rect.Left || rect.Bottom<=rect.Top)continue;
                if(id!=0){Status="Ambiguous";return IntPtr.Zero;}
                id=n;
            }
            if(id==0){Status="NoIcon";return IntPtr.Zero;}
            return hosts[0];
        }

        static readonly Regex Session=new Regex(@"^(?:5\s*(?:小时限额|小時限制|小时限制|小時限額)|5[- ]hour limit)\s*[:：]",RegexOptions.IgnoreCase);
        static readonly Regex Weekly=new Regex(@"^(?:(?:每周|每週)\s*[·•・\-]\s*所有模型|weekly\s*[·•\-]\s*all models)\s*[:：]",RegexOptions.IgnoreCase);
        static readonly Regex Percent=new Regex(@"(?<![\d.])(?<n>\d{1,3}(?:\.\d+)?)\s*[%％]");
        static DateTime? Reset(string line,int minutes,DateTime now)
        {
            var local=now.ToLocalTime();
            var m=Regex.Match(line,@"(?<m>\d{1,2})月\s*(?<d>\d{1,2})日?\s*(?<ap>上午|下午|晚上|中午)?\s*(?<h>\d{1,2})[:：](?<i>\d\d)");
            DateTime value;
            if(m.Success)
            {
                int Number(string key)=>int.Parse(m.Groups[key].Value,CultureInfo.InvariantCulture);
                int hour=Number("h");
                if(m.Groups["ap"].Success)hour=hour%12+(m.Groups["ap"].Value=="上午"?0:12);
                try{value=new DateTime(local.Year,Number("m"),Number("d"),hour,Number("i"),0,DateTimeKind.Local);}
                catch(ArgumentOutOfRangeException){return null;}
            }
            else
            {
                m=Regex.Match(line,@"(?i)\b(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\w*\s+\d{1,2}(?:,|\s|at)+\d{1,2}:\d\d(?:\s*[AP]M)?");
                if(!m.Success || !DateTime.TryParseExact(m.Value.Replace(",","").Replace(" at "," "),
                    new[]{"MMM d h:mm tt","MMM d H:mm","MMMM d h:mm tt","MMMM d H:mm"},
                    CultureInfo.GetCultureInfo("en-US"),DateTimeStyles.AssumeLocal|DateTimeStyles.AllowWhiteSpaces,out value))return null;
                value=value.AddYears(local.Year-value.Year);
            }
            if(value.Month==1 && local.Month==12)value=value.AddYears(1);
            if(value>local.AddMinutes(minutes+2) || value<local.AddDays(-8))return null;
            return value.ToUniversalTime();
        }
        internal static ServiceReading Parse(IEnumerable<string> lines,DateTime now)
        {
            var result=new ServiceReading{At=now,FromTray=true,State=ReadingState.Ok};
            foreach(var raw in lines)
            {
                if(string.IsNullOrWhiteSpace(raw) || raw.Length>150)continue;
                string line=raw.Replace("&","").Replace('\u202f',' ').Replace('\u00a0',' ').Trim();
                bool five=Session.IsMatch(line);
                if(!five && !Weekly.IsMatch(line))continue;
                var m=Percent.Match(line);
                if(!m.Success || !double.TryParse(m.Groups["n"].Value,NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,out var used) || used<0 || used>100)continue;
                int length=five?300:10080;
                var w=new QuotaWindow{UsedPercent=used,Minutes=length,ResetUtc=Reset(line,length,now)};
                if(five)result.Five=w;
                else result.Week=w;
            }
            return result.Five!=null && result.Week!=null ? result : null;
        }

        static IntPtr[] Visible(uint thread)
        {
            var windows=new List<IntPtr>();
            EnumThreadWindows(thread,(h,a)=>{if(IsWindowVisible(h))windows.Add(h);return true;},IntPtr.Zero);
            return windows.ToArray();
        }
        static bool IsMenu(IntPtr h)
        {
            string name=Class(h);
            return name=="#32768" || name=="Chrome_WidgetWin_2" || name=="Chrome_WidgetWin_1" || name=="Chrome_WidgetWin_0";
        }
        static ServiceReading ReadMenu(IntPtr h)
        {
            var root=AutomationElement.FromHandle(h);
            var items=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.MenuItem));
            if(items.Count>50 || items.Count<2){Status="NoRows";return null;}
            var labels=new List<string>();
            foreach(AutomationElement item in items)
            {
                string name=item.Current.Name;
                if(name!=null && name.Length<150 && name.IndexOfAny(new[]{'%','％'})>=0)labels.Add(name);
            }
            Status=labels.Count==0?"NoPercent":"NoLimits";
            return Parse(labels,DateTime.UtcNow);
        }

        static ServiceReading Read(bool manual)
        {
            IntPtr popup=IntPtr.Zero,host=IntPtr.Zero,previous=IntPtr.Zero;
            uint tick=0;
            int pid=0;
            try
            {
                Status="Waiting";
                if(!Available(manual))return null;
                host=TrayHost(out uint id);
                if(host==IntPtr.Zero)return null;
                uint thread=GetWindowThreadProcessId(host,out pid);
                var before=Visible(thread);
                if(before.Any(w=>Class(w)=="#32768" || Class(w)=="Chrome_WidgetWin_2")){Status="Open";return null;}
                tick=Last();
                previous=GetForegroundWindow();
                if(previous==host || previous==IntPtr.Zero || Class(previous)=="#32768" || !Available(manual))return null;
                if(thread==0 || Class(host)!=HostClass || Owner(host)!=pid)return null;
                Status="NoMenu";
                // Electron needs foreground permission to display the menu.
                // Only pass it to the validated Claude host on a user refresh.
                if(manual)
                {
                    using(var self=Process.GetCurrentProcess())
                        if(Owner(previous)==self.Id)AllowSetForegroundWindow(pid);
                }
                if(!PostMessage(host,TrayCallback,(IntPtr)id,(IntPtr)RightDown))return null;
                for(int attempt=0;attempt<20;attempt++)
                {
                    Thread.Sleep(55);
                    var candidates=Visible(thread).Where(x=>x!=host && !before.Contains(x) && IsMenu(x)).ToArray();
                    if(candidates.Length!=1)continue;
                    var w=candidates[0];
                    if(Owner(w)!=pid)continue;
                    // Recent Claude builds wrap an accessible Menu in a Pane.
                    // Only claim that window after recognizing both quota rows.
                    bool native=Class(w)=="Chrome_WidgetWin_2" || Class(w)=="#32768";
                    if(!native)
                    {
                        var root=AutomationElement.FromHandle(w);
                        if(root.Current.ControlType!=ControlType.Menu && root.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Menu))==null)continue;
                    }
                    if(native)popup=w;
                    var sample=ReadMenu(w);
                    if(sample!=null){popup=w;Status="OK";return sample;}
                    if(attempt>4)break;
                }
                return null;
            }
            catch(Exception e){Status="Error:"+e.GetType().Name;return null;}
            finally
            {
                // No global clicks, cursor movements or keyboard input. Cancel only
                // our own temporary menu and leave any pre-existing window alone.
                if(popup!=IntPtr.Zero && IsWindowVisible(popup) && Owner(popup)==pid && IsMenu(popup))
                {
                    PostMessage(popup,CancelMode,IntPtr.Zero,IntPtr.Zero);
                    if(GetForegroundWindow()==host)PostMessage(host,CancelMode,IntPtr.Zero,IntPtr.Zero);
                    Thread.Sleep(85);
                    var foreground=GetForegroundWindow();
                    if(IsWindowVisible(popup) && Owner(popup)==pid && IsMenu(popup) && tick==Last() &&
                        Owner(foreground)==pid)
                        PostMessage(foreground==host ? host : popup,0x100,(IntPtr)0x1B,(IntPtr)1);
                    Thread.Sleep(85);
                }
                if(popup==IntPtr.Zero && host!=IntPtr.Zero && GetForegroundWindow()==host && Owner(host)==pid)
                    PostMessage(host,CancelMode,IntPtr.Zero,IntPtr.Zero);
                if(host!=IntPtr.Zero && previous!=IntPtr.Zero && GetForegroundWindow()==host && tick==Last() &&
                    IsWindowVisible(previous) && !IsIconic(previous))SetForegroundWindow(previous);
                if(popup!=IntPtr.Zero && IsWindowVisible(popup) && Owner(popup)==pid)
                {Paused=true;Status="MenuStillOpen";}
            }
        }
    }
}
