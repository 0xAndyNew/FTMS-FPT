namespace FTMS.Domain;

public enum SlaIssueSeverity
{
    None = 0,
    MissingInfo = 1,
    Warning = 2,
    Violated = 3
}

public sealed record SlaComplianceReport(
    string TicketCode,
    SlaIssueSeverity Severity,
    IReadOnlyList<string> MissingFields,
    IReadOnlyList<string> SlaIssues,
    int? ResponseDelayMinutes)
{
    public bool HasAnyIssue => MissingFields.Count > 0 || SlaIssues.Count > 0;
    public bool HasSlaTimeIssue => SlaIssues.Count > 0;
}

public static class SlaComplianceAnalyzer
{
    public const int ResponseSlaLimitMinutes = 30;
    public const int ResponseSlaWarningMinutes = 20;

    public static SlaComplianceReport Evaluate(TicketSnapshot ticket, DateTimeOffset? now = null, bool unprocessedIsTerminal = true)
    {
        if (ticket.Status.IsTerminal(unprocessedIsTerminal))
        {
            return new SlaComplianceReport(ticket.Code, SlaIssueSeverity.None, [], [], null);
        }

        var missing = new List<string>();
        var slaIssues = new List<string>();
        var severity = SlaIssueSeverity.None;

        var isCaseOrAlarm = ticket.Code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) ||
                            ticket.Code.StartsWith("AL", StringComparison.OrdinalIgnoreCase);

        if (ticket.HasComplianceMetadata && !isCaseOrAlarm)
        {
            if (IsMissing(ticket.ContractNumber))
                missing.Add("Hợp đồng");
            if (IsMissing(ticket.Title))
                missing.Add("Tiêu đề");
            if (IsMissing(ticket.RequestCatalogName))
                missing.Add("Mô tả lỗi tổng quan");
            if (IsMissing(ticket.RequestDetailCatalogName))
                missing.Add("Mô tả lỗi chi tiết");
            if (IsMissing(ticket.CustomerName))
                missing.Add("Tên khách hàng liên hệ");
            if (ticket.Source is null or <= 0)
                missing.Add("Nguồn yêu cầu");
            if (ticket.RequestLevel is null or <= 0)
                missing.Add("Mức độ quan trọng");
            if (ticket.DepartmentId is null or <= 0 && IsMissing(ticket.DepartmentName))
                missing.Add("Phòng ban xử lý");
        }

        var isSlaActive = ticket.Status is not (TicketStatus.Paused or TicketStatus.Completed);

        if (isSlaActive)
        {
            if (ticket.SlaType == 3)
            {
                severity = SlaIssueSeverity.Violated;
                var overdue = ticket.SlaDeviationMinutes is not null
                    ? $"quá hạn {Math.Abs(ticket.SlaDeviationMinutes.Value)} phút"
                    : "đã quá hạn";
                var limit = ticket.SlaTimeMinutes is > 0 ? $" (hạn mức {ticket.SlaTimeMinutes}p)" : string.Empty;
                slaIssues.Add($"Đã vi phạm SLA xử lý: {overdue}{limit}");
            }
            else if (ticket.SlaType == 2)
            {
                severity = MaxSeverity(severity, SlaIssueSeverity.Warning);
                var remaining = ticket.SlaDeviationMinutes is not null
                    ? $"còn {ticket.SlaDeviationMinutes.Value} phút"
                    : "sắp quá hạn";
                var limit = ticket.SlaTimeMinutes is > 0 ? $" (hạn mức {ticket.SlaTimeMinutes}p)" : string.Empty;
                slaIssues.Add($"Sắp vi phạm SLA xử lý: {remaining}{limit}");
            }
        }

        int? responseDelay = null;
        if (isSlaActive)
        {
            var apiResponseDelay = ticket.LastResponseMinutes is > 0 ? ticket.LastResponseMinutes : null;
            int? emailResponseDelay = null;
            if (ticket.Status == TicketStatus.InProgress && ticket.ResponseReminderSince is not null)
            {
                var currentVn = (now ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7));
                emailResponseDelay = Math.Max(0, (int)(currentVn - ticket.ResponseReminderSince.Value.ToOffset(TimeSpan.FromHours(7))).TotalMinutes);
            }

            responseDelay = (apiResponseDelay, emailResponseDelay) switch
            {
                (not null, not null) => Math.Max(apiResponseDelay.Value, emailResponseDelay.Value),
                (not null, null) => apiResponseDelay,
                (null, not null) => emailResponseDelay,
                _ => null
            };

            if (responseDelay >= ResponseSlaLimitMinutes)
            {
                severity = SlaIssueSeverity.Violated;
                slaIssues.Add($"Trễ SLA phản hồi/cập nhật {ResponseSlaLimitMinutes}p (đã {responseDelay} phút)");
            }
            else if (responseDelay >= ResponseSlaWarningMinutes)
            {
                severity = MaxSeverity(severity, SlaIssueSeverity.Warning);
                slaIssues.Add($"Sắp trễ SLA phản hồi {ResponseSlaLimitMinutes}p ({responseDelay}/{ResponseSlaLimitMinutes} phút)");
            }
        }

        if (missing.Count > 0)
        {
            severity = MaxSeverity(severity, SlaIssueSeverity.MissingInfo);
        }

        return new SlaComplianceReport(ticket.Code, severity, missing, slaIssues, responseDelay);
    }

    private static bool IsMissing(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() is "---" or "Chưa có" or "N/A";

    private static SlaIssueSeverity MaxSeverity(SlaIssueSeverity current, SlaIssueSeverity candidate) =>
        (int)candidate > (int)current ? candidate : current;
}
