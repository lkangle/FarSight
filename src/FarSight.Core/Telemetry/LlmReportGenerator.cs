using System.Text;
using FarSight.Core.Models;

namespace FarSight.Core.Telemetry;

/// <summary>
/// Formats local structured eye-usage telemetry into a compact, high-signal Markdown prompt
/// ready to paste into any LLM for weekly/monthly eye-health habit analysis.
/// </summary>
public static class LlmReportGenerator
{
    public static string GeneratePromptMarkdown(
        IReadOnlyList<DailySummary> summaries,
        AppSettings settings,
        int requestedDays,
        DateTime generatedAt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 程序员用眼习惯分析请求（FarSight 数据导出）");
        sb.AppendLine();
        sb.AppendLine("请你作为一名熟悉**成人近视防控与办公人机工学**的专业顾问，根据以下由护眼工具 FarSight 自动记录的真实用眼行为数据，为我生成一份**简洁、具体、可执行**的用眼复盘报告。");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(settings.LlmUserProfileNote))
        {
            sb.AppendLine("## 一、个人背景");
            sb.AppendLine(settings.LlmUserProfileNote.Trim());
            sb.AppendLine();
        }

        sb.AppendLine($"## 二、统计周期概览（近 {requestedDays} 天，有效记录 {summaries.Count} 天，导出时间 {generatedAt:yyyy-MM-dd HH:mm}）");

        if (summaries.Count == 0)
        {
            sb.AppendLine("- 当前周期暂无活跃用眼记录。请在我正常使用电脑记录几天后再导出分析。");
            return sb.ToString();
        }

        double totalActiveHours = Math.Round(summaries.Sum(s => s.ActiveSeconds) / 3600.0, 2);
        double avgDailyHours = Math.Round(totalActiveHours / summaries.Count, 2);
        double totalLateNightHours = Math.Round(summaries.Sum(s => s.LateNightActiveSeconds) / 3600.0, 2);
        int totalReminders = summaries.Sum(s => s.RemindersShown);
        int totalGuidedBreaks = summaries.Sum(s => s.BreaksCompleted);
        int totalAutoRests = summaries.Sum(s => s.AutoRestsCompleted + s.LockRestsCompleted);
        int totalSnoozes = summaries.Sum(s => s.RemindersSnoozed);
        int totalSkips = summaries.Sum(s => s.RemindersSkipped);
        int totalDndDeferred = summaries.Sum(s => s.DndDeferredCount);
        int totalOver30 = summaries.Sum(s => s.StreaksOver30Min);
        int totalOver45 = summaries.Sum(s => s.StreaksOver45Min);
        double nightHighBrightMin = Math.Round(summaries.Sum(s => s.NightHighBrightnessSeconds) / 60.0, 1);

        var worstStreakDay = summaries.OrderByDescending(s => s.LongestStreakSeconds).First();
        int effectiveRests = totalGuidedBreaks + totalAutoRests;
        int totalRestOpportunities = totalReminders + totalAutoRests;
        double adherenceRate = totalRestOpportunities > 0
            ? Math.Round(100.0 * effectiveRests / totalRestOpportunities, 1)
            : 100.0;

        long nightBSum = summaries.Sum(s => s.NightBrightnessSum);
        long nightKSum = summaries.Sum(s => s.NightKelvinSum);
        int nightSamples = summaries.Sum(s => s.NightOpticalSamples);
        string nightOpticalDesc = nightSamples > 0
            ? $"平均亮度 {Math.Round((double)nightBSum / nightSamples, 1)}%，平均色温 {(int)Math.Round((double)nightKSum / nightSamples)}K"
            : "暂无夜间采样";

        sb.AppendLine($"- **累计活跃盯屏**：{totalActiveHours} 小时（日均 {avgDailyHours} 小时）");
        sb.AppendLine($"- **深夜用眼（22:00 后）**：累计 {totalLateNightHours} 小时");
        sb.AppendLine($"- **最长单次连续盯屏**：{worstStreakDay.LongestStreakMinutes} 分钟（{worstStreakDay.Date} {worstStreakDay.LongestStreakWindow ?? "-"}）");
        sb.AppendLine($"- **高强度连续盯屏次数**：超过 30 分钟共 {totalOver30} 次，超过 45 分钟共 {totalOver45} 次");
        sb.AppendLine($"- **20-20-20 执行情况**：综合休息达成率约 **{adherenceRate}%**（主动远眺 {totalGuidedBreaks} 次 + 自然离座/锁屏休息 {totalAutoRests} 次；推迟 {totalSnoozes} 次，跳过 {totalSkips} 次，会议/全屏免打扰延后 {totalDndDeferred} 次）");
        sb.AppendLine($"- **夜间光学暴露（19:30 后）**：{nightOpticalDesc}；夜间过亮(>70%) 累计 {nightHighBrightMin} 分钟");
        sb.AppendLine();

        // Daily compact table
        sb.AppendLine("## 三、每日明细");
        sb.AppendLine("| 日期 | 时段 | 活跃(h) | 深夜(m) | 最长连盯(m) | >30m/>45m | 远眺/自动休 | 推迟/跳过 | 夜间均亮/色温 |");
        sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | :---: | :---: | :---: | :---: |");
        foreach (var d in summaries)
        {
            string span = (d.FirstActiveTime != null && d.LastActiveTime != null)
                ? $"{d.FirstActiveTime}-{d.LastActiveTime}"
                : "-";
            double activeH = Math.Round(d.ActiveSeconds / 3600.0, 1);
            string streakInfo = d.LongestStreakWindow != null
                ? $"{d.LongestStreakMinutes} ({d.LongestStreakWindow})"
                : $"{d.LongestStreakMinutes}";
            string nightOpt = d.AvgNightBrightness.HasValue
                ? $"{d.AvgNightBrightness}% / {d.AvgNightKelvin}K"
                : "-";

            sb.AppendLine($"| {d.Date} | {span} | {activeH} | {d.LateNightMinutes} | {streakInfo} | {d.StreaksOver30Min}/{d.StreaksOver45Min} | {d.BreaksCompleted}/{d.AutoRestsCompleted + d.LockRestsCompleted} | {d.RemindersSnoozed}/{d.RemindersSkipped} | {nightOpt} |");
        }
        sb.AppendLine();

        // Category breakdown
        var catTotals = new Dictionary<string, int>();
        foreach (var d in summaries)
        {
            foreach (var kv in d.CategorySeconds)
            {
                catTotals[kv.Key] = catTotals.GetValueOrDefault(kv.Key) + kv.Value;
            }
        }
        int totalCatSec = catTotals.Values.Sum();
        if (totalCatSec > 0)
        {
            sb.AppendLine("## 四、粗粒度用眼场景占比（仅进程分类，无隐私内容）");
            foreach (var kv in catTotals.OrderByDescending(k => k.Value))
            {
                double hrs = Math.Round(kv.Value / 3600.0, 2);
                double pct = Math.Round(100.0 * kv.Value / totalCatSec, 1);
                sb.AppendLine($"- **{TranslateCategory(kv.Key)}**：{hrs} 小时（{pct}%）");
            }
            sb.AppendLine();
        }

        // Peak hourly distribution
        var hourlyTotals = new int[24];
        foreach (var d in summaries)
        {
            for (int h = 0; h < Math.Min(24, d.HourlyActiveSeconds.Length); h++)
            {
                hourlyTotals[h] += d.HourlyActiveSeconds[h];
            }
        }
        var topHours = hourlyTotals
            .Select((sec, hour) => (hour, min: Math.Round(sec / 60.0, 0)))
            .Where(x => x.min > 0)
            .OrderByDescending(x => x.min)
            .Take(5)
            .ToList();
        if (topHours.Count > 0)
        {
            sb.AppendLine("## 五、高强度用眼高峰时段（Top 5）");
            sb.AppendLine(string.Join("、", topHours.Select(x => $"{x.hour:D2}:00({x.min}m)")));
            sb.AppendLine();
        }

        sb.AppendLine("## 六、请你帮我分析并输出");
        sb.AppendLine("1. **用眼健康综合评分（0–100）与核心亮点/隐患**：重点指出最容易诱发睫状肌疲劳或近视加深的 2–3 个具体时段/行为。");
        sb.AppendLine("2. **20-20-20 节奏调优建议**：结合我的推迟/跳过和连盯习惯，当前 20 分钟间隔和自动空闲阈值是否需要微调？");
        sb.AppendLine("3. **夜间亮度与色温评估**：结合夜间亮度和深夜用眼时长，给出更合适的亮度/色温曲线建议。");
        sb.AppendLine("4. **下周 3 条极简可执行行动清单**（每条不超过一句话，方便我坚持）。");

        return sb.ToString();
    }

    private static string TranslateCategory(string key) => key switch
    {
        nameof(ActivityCategory.Coding) => "编码 / IDE 与终端",
        nameof(ActivityCategory.BrowserAndDocs) => "浏览器 / 文档阅读",
        nameof(ActivityCategory.MeetingAndMedia) => "会议 / 音视频",
        nameof(ActivityCategory.Communication) => "即时通讯",
        nameof(ActivityCategory.Other) => "其他应用",
        _ => "未分类"
    };
}
