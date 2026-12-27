# TOKENER 三环版

这是为 Windows 11 定制的 TOKENER 版本。基于 [Pengluxin/TOKENER](https://github.com/Pengluxin/TOKENER/tree/e4a2f8013244400ae9e4ba058f3bc709922134104974ee63afcbbc3c59760af7/01-Repository) 的 MIT 源码，保留其许可。原版安装可以保留。两个版本使用相同的本机偏好设置、隐私选择和单实例机制。切换时先从托盘菜单退出正在运行的版本。

## 使用

从开始菜单打开「TOKENER 三环版」。悬停显示各周期的剩余额度和可用的重置时间。三个独立圆环横向排列。单击某个环打开该服务的用量，右键打开设置。任务栏空间较小时，默认样式自动切换为环内显示百分比。

| 圆环 | 数据 | 读取方式 |
| --- | --- | --- |
| 青色左环 | Codex | 原版 Codex App Server 接口 |
| Google 四色中环 | Antigravity 中的 Gemini Models | 官方 agy usage --json，每 3 分钟更新，跳过 Claude 和 GPT 共享组 |
| 橙色右环 | 独立 Claude 桌面版 | 每 30 秒检查桌面用量页和本机套餐额度统计 |

每个环使用该服务各有效周期中剩余百分比最低的一项。Codex 可在原有设置里单选周期。实心进度表示剩余，底色表示已用。虚线和「—」表示没有有效数据。已用 0% 会显示剩余 100%。估算值只在详情显示。

## Token 用量

详情页和数据分析页均可切换 Codex、Antigravity 和 Claude。概览显示近 7 天的记录。如果本地来源近 7 天没有记录，但近 30 天有记录，概览自动显示近 30 天。分析页可选 7 天、14 天、30 天和本月日历，支持复制和导出当前服务的每日合计。没有记录的日期不计入合计或日均。

- Codex 沿用在线用量查询。本月预算、个人目标和提醒仅使用 Codex 数据。
- Antigravity 通过 Windows 自带的 SQLite 只读打开本机 Antigravity 和 CLI 的会话数据库，从 gen_metadata 取 Gemini 计数，通过 steps.metadata 匹配时间。按响应 ID 去重。跳过共享组和无时间的记录。输出已含思考 Token。
- Claude 只统计本机 Claude Code 的 projects 日志和桌面版 Claude Code、Cowork 的会话日志。按消息 ID 去重，流式片段只取最大输出的记录。audit.jsonl 缺失可用的 assistant 记录时尝试 result 汇总。仅保留计数所需字段。无法从普通桌面聊天的套餐百分比还原 Token 数。
- 两项本地统计以当前 Windows 用户的记录为范围，可包含多个已登录过的账户。按本地日期汇总输入（含缓存写入）、输出和缓存读取。统计包含缓存读取，不能当作计费用量。界面显示三项拆分，悬停可看精确值。仅在打开对应服务的面板时查询，最多每分钟自动刷新一次，也可手动刷新。关闭「Token 曲线与数据分析」会关闭这些统计。
- 本地格式可能随客户端版本变化。本机缺失的文件、其他设备的会话或无法识别的记录可能导致统计不完整。程序不会把日志、聊天内容或统计发送到第三方，导出只包含日期和每日合计。

## Claude 读数

在 Claude 桌面版中打开「设置 → 用量」，保留页面约 30 秒，或单击 TOKENER 详情中的刷新。程序通过 Windows 辅助功能接口识别用量面板的「当前会话」和「所有模型」。Fable 等单模型额度不计入环形读数。中文页面显示的当天时刻和星期时刻按本地时区解析。系统未提供用量页时会检查 Claude 桌面版的 plan-usage-history.json，仅使用最新一条的时间和 fh、sd 两个百分比。桌面版可能不提供这两个字段。过期、未上报或未登录时不假设剩余额度。

星号仅用于启动时可选的截图读数。此数据只在内存中保存，服务提供最新读数后自动替换。离开用量页后，最近的页面或截图读数最长保留 35 分钟，重启清除。不能以截图作为实时额度。若看见虚线，可以重新打开 Claude 用量页。

## 本地数据

上述两个新增来源没有单独的后端。Google 查询使用已登录的官方命令行组件，不提交提示词。Claude 读取无需导出 Cookie、密钥或对话记录，不会操作 Claude 窗口。三环功能不要求开启 Codex 本地会话读取。退出程序停止更新。可选启动参数 /verify 在本机 TOKENER-Three 目录中写入一次启动检查结果，只有显示状态、尺寸和可用性，没有额度值或账户。原版自述与协议保留在 docs 下，新增功能和本机部署方式以本文为准。

## 构建

私有仓库只保留三环改动、构建文件、许可和测试。已有完整工作目录时跳过第一步。

1. 在新目录取回此仓库后，使用 PowerShell 7 运行 prepare.ps1。它从上面固定的提交取回源文件、核对归档摘要并应用补丁，需要 Git。
2. 在默认目录安装 TOKENER v3.5.3。构建脚本核对原版程序的 SHA-256 并从本机副本准备既有桌宠资源。编译使用 .NET Framework 4.8 和 Roslyn C# 编译器，可用 Microsoft.Net.Compilers.Toolset 4.12.0 的 tasks/net472/csc.exe。
3. 在 PowerShell 中运行下列命令。-Test 只运行离线测试。-Live 还会只读查询服务。可通过环境变量 TOKENER_TEST_AGY 指定测试用的官方 agy.exe。

~~~powershell
.\build.ps1 -Compiler 'C:\path\to\csc.exe' -Test
~~~

把 dist 下的 TOKENER.exe 与 LICENSE 放在独立目录。将经过签名与校验和验证的 Google 官方 agy.exe 放入该目录下的 tools 子目录，或使用本机默认的 LocalAppData\agy\bin\agy.exe。可参考 [Google 官方额度命令](https://antigravity.google/docs/cli/commands/usage/)。

## 恢复原版

在托盘菜单退出三环版，然后打开开始菜单中的 TOKENER。三环版未替换官方安装文件，不会自动随原版更新。
