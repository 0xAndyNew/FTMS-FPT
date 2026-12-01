using System.Net;
using System.Text;
using FTMS.Domain;

namespace FTMS.Application;

public static class SlaTelegramFormatter
{
    public static TelegramCommandResponse BuildSlaCommandResponse(IReadOnlyList<TicketSnapshot> active, DateTimeOffset? now = null)
    {
        var evaluated = active
            .Where(t => !t.Status.IsTerminal())
            .Select(t => (Ticket: t, Report: SlaComplianceAnalyzer.Evaluate(t, now)))
            .Where(x => x.Report.HasAnyIssue)
            .OrderByDescending(x => (int)x.Report.Severity)
            .ThenBy(x => x.Ticket.SlaDeviationMinutes ?? int.MaxValue)
            .ThenBy(x => x.Ticket.CreatedAt ?? DateTimeOffset.MaxValue)
            .ToList();

        if (evaluated.Count == 0)
        {
            return new TelegramCommandResponse(
                "✅ <b>Tuyệt vời! Hiện tại không có ticket nào vi phạm SLA, trễ 30p hoặc thiếu thông tin bắt buộc.</b>");
        }

        var violatedCount = evaluated.Count(x => x.Report.Severity == SlaIssueSeverity.Violated);
        var warningCount = evaluated.Count(x => x.Report.Severity == SlaIssueSeverity.Warning);
        var missingOnlyCount = evaluated.Count(x => x.Report.Severity == SlaIssueSeverity.MissingInfo);

        var sb = new StringBuilder();
        sb.AppendLine($"🚨 <b>CẢNH BÁO SLA &amp; THIẾU THÔNG TIN ({evaluated.Count}):</b>");
        sb.AppendLine($"🔴 Vi phạm: <b>{violatedCount}</b> | 🟠 Sắp hạn: <b>{warningCount}</b> | ⚠️ Thiếu TT: <b>{missingOnlyCount}</b>");
        sb.AppendLine();

        var buttons = new List<object[]>();
        var maxDisplay = Math.Min(evaluated.Count, 8);
        for (var i = 0; i < maxDisplay; i++)
        {
            var (t, report) = evaluated[i];
            var badge = report.Severity switch
            {
                SlaIssueSeverity.Violated => "🔴 VI PHẠM SLA",
                SlaIssueSeverity.Warning => "🟠 SẮP VI PHẠM",
                _ => "⚠️ THIẾU THÔNG TIN"
            };
            var assignee = WebUtility.HtmlEncode(
                string.IsNullOrWhiteSpace(t.AssigneeName) || t.AssigneeName.Trim() == "---"
                    ? "Chưa nhận"
                    : t.AssigneeName.Trim());

            sb.AppendLine($"{i + 1}. 🆔 <code>{WebUtility.HtmlEncode(t.Code)}</code> [{WebUtility.HtmlEncode(t.Status.DisplayName())}] — <b>{badge}</b>");
            sb.AppendLine($"   👨‍💼 Xử lý: {assignee}");
            foreach (var issue in report.SlaIssues)
                sb.AppendLine($"   ⏰ {WebUtility.HtmlEncode(issue)}");
            if (report.MissingFields.Count > 0)
                sb.AppendLine($"   📋 Thiếu: <b>{WebUtility.HtmlEncode(string.Join(", ", report.MissingFields))}</b>");

            var route = t.Code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) || t.Code.StartsWith("AL", StringComparison.OrdinalIgnoreCase) ? "case" : "request";
            var openUrl = $"https://ftms.fpt.net/ihub/{route}/edit/{Uri.EscapeDataString(t.Code)}";
            var isUnassigned = (t.Status is TicketStatus.New or TicketStatus.Assigned) &&
                               (t.AssigneeId is null or 0) &&
                               (string.IsNullOrWhiteSpace(t.AssigneeName) || t.AssigneeName.Trim() == "---" || t.AssigneeName.Trim().Equals("Chưa nhận", StringComparison.OrdinalIgnoreCase));
            if (isUnassigned)
            {
                buttons.Add([
                    new { text = $"🙋 Nhận {t.Code}", callback_data = $"receive:{t.Code}" },
                    new { text = $"🔎 Mở {t.Code}", url = openUrl }
                ]);
            }
            else
            {
                buttons.Add([new { text = $"🔎 Mở {t.Code}", url = openUrl }]);
            }
        }

        if (evaluated.Count > maxDisplay)
        {
            sb.AppendLine();
            sb.AppendLine($"<i>... và còn {evaluated.Count - maxDisplay} ticket khác (mở app để xem toàn bộ).</i>");
        }

        return new TelegramCommandResponse(sb.ToString().Trim(), buttons.ToArray());
    }
}
