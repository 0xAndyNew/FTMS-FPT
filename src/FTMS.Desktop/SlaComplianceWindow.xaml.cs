using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FTMS.Domain;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace FTMS.Desktop;

public partial class SlaComplianceWindow : Window
{
    private readonly Func<IReadOnlyList<TicketSnapshot>> _getSnapshots;
    private readonly Func<long?> _getCurrentUserId;
    private readonly Action<string> _openTicket;
    private readonly bool _initialized;
    private bool _closed;

    public SlaComplianceWindow(
        Func<IReadOnlyList<TicketSnapshot>> getSnapshots,
        Func<long?> getCurrentUserId,
        Action<string> openTicket,
        bool initialOnlyMyTickets = false)
    {
        _getSnapshots = getSnapshots;
        _getCurrentUserId = getCurrentUserId;
        _openTicket = openTicket;
        InitializeComponent();
        OnlyMyTicketsCheck.IsChecked = initialOnlyMyTickets;
        _initialized = true;
        Closed += (_, _) => _closed = true;
        RefreshList();
    }

    public void SetOnlyMyTickets(bool onlyMine)
    {
        if (!_initialized || _closed) return;
        OnlyMyTicketsCheck.IsChecked = onlyMine;
        RefreshList();
    }

    public void RefreshList()
    {
        if (!_initialized || _closed) return;

        var snapshots = _getSnapshots()
            .Where(t => !t.Status.IsTerminal())
            .ToList();

        var now = DateTimeOffset.UtcNow;
        var evaluated = snapshots
            .Select(t => (Ticket: t, Report: SlaComplianceAnalyzer.Evaluate(t, now)))
            .ToList();

        var violatedCount = evaluated.Count(x => x.Report.Severity == SlaIssueSeverity.Violated);
        var warningCount = evaluated.Count(x => x.Report.Severity == SlaIssueSeverity.Warning);
        var missingCount = evaluated.Count(x => x.Report.MissingFields.Count > 0);

        ViolatedCountText.Text = $"🔴 Vi phạm SLA: {violatedCount}";
        WarningCountText.Text = $"🟠 Sắp vi phạm: {warningCount}";
        MissingCountText.Text = $"⚠️ Thiếu thông tin: {missingCount}";
        TotalActiveText.Text = $"📋 Đang mở: {evaluated.Count}";

        var onlyMine = OnlyMyTicketsCheck.IsChecked == true;
        var onlyIssues = OnlyIssuesCheck.IsChecked == true;
        var query = (SearchBox.Text ?? string.Empty).Trim();
        var currentUserId = _getCurrentUserId();

        var filtered = evaluated
            .Where(x => !onlyMine || (currentUserId is long uid && x.Ticket.AssigneeId == uid))
            .Where(x => !onlyIssues || x.Report.HasAnyIssue)
            .Where(x => string.IsNullOrEmpty(query) || MatchesQuery(x.Ticket, x.Report, query))
            .OrderByDescending(x => (int)x.Report.Severity)
            .ThenBy(x => x.Ticket.SlaDeviationMinutes ?? int.MaxValue)
            .ThenBy(x => x.Ticket.CreatedAt ?? DateTimeOffset.MaxValue)
            .Select(x => CreateItem(x.Ticket, x.Report))
            .ToList();

        TicketsList.ItemsSource = filtered;
        EmptyStatePanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LastUpdatedText.Text = $"Cập nhật lúc: {DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(7)):HH:mm:ss dd/MM/yyyy} • Hiển thị {filtered.Count} ticket";
    }

    private static bool MatchesQuery(TicketSnapshot ticket, SlaComplianceReport report, string query) =>
        ticket.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (ticket.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.AssigneeName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.ContractNumber?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.RequestCatalogName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.RequestDetailCatalogName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        report.MissingFields.Any(f => f.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
        report.SlaIssues.Any(s => s.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static SlaTicketViewItem CreateItem(TicketSnapshot t, SlaComplianceReport report)
    {
        var (label, cardBg, cardBorder, badgeBg, badgeBorder, badgeFg) = report.Severity switch
        {
            SlaIssueSeverity.Violated => ("🔴 VI PHẠM SLA", "#FEF2F2", "#FECACA", "#FEE2E2", "#FCA5A5", "#B91C1C"),
            SlaIssueSeverity.Warning => ("🟠 SẮP VI PHẠM", "#FFFBEB", "#FDE68A", "#FEF3C7", "#FCD34D", "#B45309"),
            SlaIssueSeverity.MissingInfo => ("⚠️ THIẾU THÔNG TIN", "#FFF7ED", "#FED7AA", "#FFEDD5", "#FDBA74", "#C2410C"),
            _ => ("✅ ĐẠT", "#FFFFFF", "#E5E7EB", "#ECFDF5", "#A7F3D0", "#047857")
        };

        var assignee = string.IsNullOrWhiteSpace(t.AssigneeName) || t.AssigneeName.Trim() == "---"
            ? "👨‍💼 Chưa nhận"
            : $"👨‍💼 {t.AssigneeName.Trim()}";
        var created = t.CreatedAt is not null
            ? $"⏰ Tạo: {t.CreatedAt.Value.ToOffset(TimeSpan.FromHours(7)):HH:mm dd/MM}"
            : string.Empty;

        var contractText = string.IsNullOrWhiteSpace(t.ContractNumber) ? "Chưa có" : t.ContractNumber.Trim();
        var overviewText = string.IsNullOrWhiteSpace(t.RequestCatalogName) ? "Chưa chọn" : t.RequestCatalogName.Trim();
        var detailText = string.IsNullOrWhiteSpace(t.RequestDetailCatalogName) ? "Chưa chọn" : t.RequestDetailCatalogName.Trim();
        var slaLimitText = t.SlaTimeMinutes is > 0 ? $" | Hạn mức SLA: {t.SlaTimeMinutes}p" : string.Empty;
        var metadataSummary = $"Hợp đồng: {contractText} | Tổng quan: {overviewText} | Chi tiết: {detailText}{slaLimitText}";

        var slaIssuesText = report.SlaIssues.Count > 0
            ? $"⏰ Cảnh báo SLA: {string.Join(" • ", report.SlaIssues)}"
            : string.Empty;
        var missingFieldsText = report.MissingFields.Count > 0
            ? $"📋 Thiếu trường bắt buộc (*): {string.Join(", ", report.MissingFields)}"
            : string.Empty;

        return new SlaTicketViewItem
        {
            Code = t.Code,
            StatusName = t.Status.DisplayName(),
            SeverityLabel = label,
            AssigneeDisplay = assignee,
            CreatedDisplay = created,
            Title = string.IsNullOrWhiteSpace(t.Title) ? "(Không có tiêu đề)" : t.Title.Trim(),
            MetadataSummary = metadataSummary,
            SlaIssuesText = slaIssuesText,
            SlaIssuesVisibility = string.IsNullOrEmpty(slaIssuesText) ? Visibility.Collapsed : Visibility.Visible,
            MissingFieldsText = missingFieldsText,
            MissingFieldsVisibility = string.IsNullOrEmpty(missingFieldsText) ? Visibility.Collapsed : Visibility.Visible,
            CardBackground = BrushOf(cardBg),
            CardBorder = BrushOf(cardBorder),
            BadgeBackground = BrushOf(badgeBg),
            BadgeBorder = BrushOf(badgeBorder),
            BadgeForeground = BrushOf(badgeFg)
        };
    }

    private static Brush BrushOf(string hex) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshList();
    private void OnFilterChanged(object sender, RoutedEventArgs e) => RefreshList();
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshList();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenTicketClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string code } && !string.IsNullOrWhiteSpace(code))
        {
            _openTicket(code);
        }
    }

    public sealed class SlaTicketViewItem
    {
        public required string Code { get; init; }
        public required string StatusName { get; init; }
        public required string SeverityLabel { get; init; }
        public required string AssigneeDisplay { get; init; }
        public required string CreatedDisplay { get; init; }
        public required string Title { get; init; }
        public required string MetadataSummary { get; init; }
        public required string SlaIssuesText { get; init; }
        public required Visibility SlaIssuesVisibility { get; init; }
        public required string MissingFieldsText { get; init; }
        public required Visibility MissingFieldsVisibility { get; init; }
        public required Brush CardBackground { get; init; }
        public required Brush CardBorder { get; init; }
        public required Brush BadgeBackground { get; init; }
        public required Brush BadgeBorder { get; init; }
        public required Brush BadgeForeground { get; init; }
    }
}
