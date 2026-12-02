using System.Net;
using FTMS.Application;
using FTMS.Domain;
using Xunit;

namespace FTMS.Companion.Tests;

public sealed class SlaComplianceTests
{
    [Fact]
    public void Evaluate_DetectsAllMissingRequiredFields_WhenMetadataPresent()
    {
        var ticket = new TicketSnapshot
        {
            Code = "RQ202612010001",
            Status = TicketStatus.InProgress,
            HasComplianceMetadata = true
        };

        var report = SlaComplianceAnalyzer.Evaluate(ticket);

        Assert.True(report.HasAnyIssue);
        Assert.Equal(SlaIssueSeverity.MissingInfo, report.Severity);
        Assert.Contains("Hợp đồng", report.MissingFields);
        Assert.Contains("Tiêu đề", report.MissingFields);
        Assert.Contains("Mô tả lỗi tổng quan", report.MissingFields);
        Assert.Contains("Mô tả lỗi chi tiết", report.MissingFields);
        Assert.Contains("Tên khách hàng liên hệ", report.MissingFields);
        Assert.Contains("Nguồn yêu cầu", report.MissingFields);
        Assert.Contains("Mức độ quan trọng", report.MissingFields);
        Assert.Contains("Phòng ban xử lý", report.MissingFields);
    }

    [Fact]
    public void Evaluate_ReturnsNoIssue_WhenAllRequiredFieldsAndSlaOk()
    {
        var ticket = CompleteTicket("RQ202612010002", TicketStatus.InProgress);

        var report = SlaComplianceAnalyzer.Evaluate(ticket);

        Assert.False(report.HasAnyIssue);
        Assert.Equal(SlaIssueSeverity.None, report.Severity);
        Assert.Empty(report.MissingFields);
        Assert.Empty(report.SlaIssues);
    }

    [Fact]
    public void Evaluate_IgnoresMissingFields_ForCaseAlarmAndTerminalTickets()
    {
        var caseTicket = new TicketSnapshot
        {
            Code = "CA202612010003",
            Status = TicketStatus.InProgress,
            HasComplianceMetadata = true
        };
        var closedTicket = new TicketSnapshot
        {
            Code = "RQ202612010004",
            Status = TicketStatus.Closed,
            SlaType = 3,
            HasComplianceMetadata = true
        };

        var caseReport = SlaComplianceAnalyzer.Evaluate(caseTicket);
        var closedReport = SlaComplianceAnalyzer.Evaluate(closedTicket);

        Assert.Empty(caseReport.MissingFields);
        Assert.False(closedReport.HasAnyIssue);
    }

    [Fact]
    public void Evaluate_DetectsResponseSla30Minutes_ExceptWhenPaused()
    {
        var now = new DateTimeOffset(2026, 12, 1, 10, 40, 0, TimeSpan.FromHours(7));
        var inProgress = CompleteTicket("RQ202612010005", TicketStatus.InProgress) with
        {
            ResponseReminderSince = now.AddMinutes(-32)
        };
        var paused = inProgress with { Status = TicketStatus.Paused };

        var inProgressReport = SlaComplianceAnalyzer.Evaluate(inProgress, now);
        var pausedReport = SlaComplianceAnalyzer.Evaluate(paused, now);

        Assert.Equal(SlaIssueSeverity.Violated, inProgressReport.Severity);
        Assert.Contains(inProgressReport.SlaIssues, x => x.Contains("30p") && x.Contains("32 phút"));
        Assert.False(pausedReport.HasAnyIssue);
    }

    [Fact]
    public void Evaluate_IgnoresProcessingSlaAlerts_WhenPausedOrCompleted()
    {
        var pausedWarning = CompleteTicket("RQ202612020058", TicketStatus.Paused) with
        {
            SlaType = 2,
            SlaDeviationMinutes = 22,
            SlaTimeMinutes = 40
        };
        var pausedOverdue = CompleteTicket("RQ202612020059", TicketStatus.Paused) with
        {
            SlaType = 3,
            SlaDeviationMinutes = -5,
            SlaTimeMinutes = 40
        };
        var completedWarning = CompleteTicket("RQ202612020060", TicketStatus.Completed) with
        {
            SlaType = 2,
            SlaDeviationMinutes = 3,
            SlaTimeMinutes = 40
        };
        var pausedMissingInfo = pausedWarning with { ContractNumber = null };

        var pausedWarningReport = SlaComplianceAnalyzer.Evaluate(pausedWarning);
        var pausedOverdueReport = SlaComplianceAnalyzer.Evaluate(pausedOverdue);
        var completedReport = SlaComplianceAnalyzer.Evaluate(completedWarning);
        var pausedMissingReport = SlaComplianceAnalyzer.Evaluate(pausedMissingInfo);

        Assert.False(pausedWarningReport.HasAnyIssue);
        Assert.False(pausedOverdueReport.HasAnyIssue);
        Assert.False(completedReport.HasAnyIssue);
        Assert.Equal(SlaIssueSeverity.MissingInfo, pausedMissingReport.Severity);
        Assert.Empty(pausedMissingReport.SlaIssues);
        Assert.Contains("Hợp đồng", pausedMissingReport.MissingFields);
    }

    [Fact]
    public void NotificationFormatter_IncludesMissingFieldsAndSlaLimit()
    {
        var ticket = new TicketSnapshot
        {
            Code = "RQ202612010006",
            Status = TicketStatus.InProgress,
            Title = "Hỗ trợ kiểm tra server",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            ContractNumber = "HNID49102",
            CustomerName = "client@fpt.com",
            Source = 2,
            RequestLevel = 1,
            SlaType = 2,
            SlaDeviationMinutes = 3,
            SlaTimeMinutes = 240,
            HasComplianceMetadata = true
        };
        var evt = new TicketEvent
        {
            EventKey = "k-sla-missing",
            TicketCode = ticket.Code,
            EventType = TicketEventType.SlaThresholdReached,
            CurrentStatus = ticket.Status,
            DetectedAt = DateTimeOffset.UtcNow,
            Reason = "Sắp vi phạm SLA: còn 3 phút",
            Snapshot = ticket
        };

        var formatted = NotificationFormatter.Format(evt, "https://ftms.fpt.net");
        var decoded = WebUtility.HtmlDecode(formatted);

        Assert.Contains("📏 <b>Hạn mức SLA:</b> 240 phút", formatted);
        Assert.Contains("⚠️ <b>Thiếu thông tin (dễ dính SLA):</b> Mô tả lỗi tổng quan, Mô tả lỗi chi tiết", decoded);
    }

    [Fact]
    public void SlaTelegramFormatter_ListsViolatedWarningAndMissingTicketsInSeverityOrder()
    {
        var missingOnly = CompleteTicket("RQ202612010010", TicketStatus.Assigned) with
        {
            ContractNumber = null,
            RequestCatalogName = null,
            AssigneeId = null,
            AssigneeName = "---"
        };
        var warning = CompleteTicket("RQ202612010011", TicketStatus.InProgress) with
        {
            SlaType = 2,
            SlaDeviationMinutes = 4,
            SlaTimeMinutes = 240
        };
        var violated = CompleteTicket("RQ202612010012", TicketStatus.InProgress) with
        {
            SlaType = 3,
            SlaDeviationMinutes = -12,
            SlaTimeMinutes = 60,
            RequestDetailCatalogName = null
        };

        var response = SlaTelegramFormatter.BuildSlaCommandResponse([missingOnly, warning, violated]);
        var decodedText = WebUtility.HtmlDecode(response.Text);

        var idxViolated = response.Text.IndexOf("RQ202612010012", StringComparison.Ordinal);
        var idxWarning = response.Text.IndexOf("RQ202612010011", StringComparison.Ordinal);
        var idxMissing = response.Text.IndexOf("RQ202612010010", StringComparison.Ordinal);

        Assert.True(idxViolated >= 0 && idxViolated < idxWarning && idxWarning < idxMissing);
        Assert.Contains("Thiếu: <b>Mô tả lỗi chi tiết</b>", decodedText);
        Assert.Contains("Thiếu: <b>Hợp đồng, Mô tả lỗi tổng quan</b>", decodedText);
        Assert.NotNull(response.InlineKeyboard);
        Assert.Contains(response.InlineKeyboard, row => row.Any(btn => btn.ToString()!.Contains("receive:RQ202612010010")));
    }

    [Fact]
    public void DetectCritical_RetainsComplianceMetadataWhenNextSnapshotLacksIt()
    {
        var previous = CompleteTicket("RQ202612010020", TicketStatus.InProgress);
        var partial = new TicketSnapshot
        {
            Code = "RQ202612010020",
            Status = TicketStatus.Paused,
            HasComplianceMetadata = false
        };

        var detector = new TicketChangeDetector();
        var events = detector.DetectCritical(
            new Dictionary<string, TicketSnapshot> { [previous.Code] = previous },
            [partial],
            new AppSettings());

        var evt = Assert.Single(events);
        Assert.True(evt.Snapshot.HasComplianceMetadata);
        Assert.Equal("HNID49102", evt.Snapshot.ContractNumber);
        Assert.Equal("New - Hỗ trợ dịch vụ", evt.Snapshot.RequestCatalogName);
        Assert.Equal("New - Nhu cầu khác", evt.Snapshot.RequestDetailCatalogName);
        Assert.Equal(240, evt.Snapshot.SlaTimeMinutes);
    }

    private static TicketSnapshot CompleteTicket(string code, TicketStatus status) => new()
    {
        Code = code,
        Status = status,
        Title = "Yêu cầu hỗ trợ kiểm tra thiết bị",
        ContractNumber = "HNID49102",
        RequestCatalogName = "New - Hỗ trợ dịch vụ",
        RequestDetailCatalogName = "New - Nhu cầu khác",
        CustomerName = "khachhang@fpt.com",
        Source = 2,
        RequestLevel = 1,
        DepartmentId = 86016,
        DepartmentName = "TOC - Phòng Dịch vụ Data Center",
        AssigneeId = 420381,
        AssigneeName = "ThongLQ3",
        SlaType = 1,
        SlaDeviationMinutes = 200,
        SlaTimeMinutes = 240,
        LastResponseMinutes = 0,
        HasComplianceMetadata = true
    };
}
