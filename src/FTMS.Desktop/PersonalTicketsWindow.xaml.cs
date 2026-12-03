using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FTMS.Domain;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace FTMS.Desktop;

public enum PersonalTicketCategory
{
    Assigned,
    InProgress,
    Paused,
    ClosedToday
}

public partial class PersonalTicketsWindow : Window
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private readonly Func<PersonalTicketLists> _getPersonalTickets;
    private readonly Func<CurrentUserIdentity?> _getCurrentUser;
    private readonly Action<string> _openTicket;
    private readonly bool _initialized;
    private PersonalTicketCategory _selectedCategory;
    private bool _closed;

    public PersonalTicketsWindow(
        Func<PersonalTicketLists> getPersonalTickets,
        Func<CurrentUserIdentity?> getCurrentUser,
        Action<string> openTicket,
        PersonalTicketCategory initialCategory)
    {
        _getPersonalTickets = getPersonalTickets;
        _getCurrentUser = getCurrentUser;
        _openTicket = openTicket;
        _selectedCategory = initialCategory;

        InitializeComponent();
        _initialized = true;
        Closed += (_, _) => _closed = true;
        RefreshList();
    }

    public void SelectCategory(PersonalTicketCategory category)
    {
        if (!_initialized || _closed) return;
        _selectedCategory = category;
        RefreshList();
    }

    public void RefreshList()
    {
        if (!_initialized || _closed) return;

        var currentUser = _getCurrentUser();
        var userName = string.IsNullOrWhiteSpace(currentUser?.UserName) ? null : currentUser.UserName.Trim();
        HeaderTitleText.Text = userName is null ? "Công việc cá nhân" : $"Công việc cá nhân — {userName}";

        var lists = _getPersonalTickets();
        AssignedTabText.Text = $"Phân công ({lists.Assigned.Count})";
        InProgressTabText.Text = $"Đang làm ({lists.InProgress.Count})";
        PausedTabText.Text = $"Tạm ngưng ({lists.Paused.Count})";
        ClosedTodayTabText.Text = $"Đóng hôm nay ({lists.ClosedToday.Count})";

        UpdateTabStyles();

        var source = _selectedCategory switch
        {
            PersonalTicketCategory.Assigned => lists.Assigned,
            PersonalTicketCategory.InProgress => lists.InProgress,
            PersonalTicketCategory.Paused => lists.Paused,
            PersonalTicketCategory.ClosedToday => lists.ClosedToday,
            _ => []
        };

        var query = (SearchBox.Text ?? string.Empty).Trim();
        var filtered = source
            .Where(t => string.IsNullOrEmpty(query) || MatchesQuery(t, query))
            .Select(t => CreateItem(t, _selectedCategory))
            .ToList();

        TicketsList.ItemsSource = filtered;

        if (filtered.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(query))
            {
                EmptyTitleText.Text = "Không tìm thấy ticket phù hợp";
                EmptySubtitleText.Text = $"Không có kết quả nào khớp với từ khóa \"{query}\".";
            }
            else
            {
                (EmptyTitleText.Text, EmptySubtitleText.Text) = _selectedCategory switch
                {
                    PersonalTicketCategory.Assigned => (
                        "Không có ticket nào đang phân công",
                        "Các ticket được phân công cho bạn ở trạng thái Phân công sẽ hiển thị tại đây."),
                    PersonalTicketCategory.InProgress => (
                        "Không có ticket nào đang làm",
                        "Các ticket được phân công cho bạn ở trạng thái Đang thực hiện sẽ hiển thị tại đây."),
                    PersonalTicketCategory.Paused => (
                        "Không có ticket nào đang tạm ngưng",
                        "Các ticket được phân công cho bạn ở trạng thái Tạm ngưng sẽ hiển thị tại đây."),
                    PersonalTicketCategory.ClosedToday => (
                        "Chưa có ticket nào đóng hôm nay",
                        "Các ticket bạn đã đóng trong ngày hôm nay (giờ Việt Nam) sẽ hiển thị tại đây."),
                    _ => ("Không có ticket nào", string.Empty)
                };
            }
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }

        LastUpdatedText.Text =
            $"Cập nhật lúc: {DateTimeOffset.Now.ToOffset(VietnamOffset):HH:mm:ss dd/MM/yyyy} • Hiển thị {filtered.Count} / {source.Count} ticket";
    }

    private void UpdateTabStyles()
    {
        ApplyTabStyle(AssignedTabButton, _selectedCategory == PersonalTicketCategory.Assigned, "#EFF6FF", "#93C5FD", "#1D4ED8");
        ApplyTabStyle(InProgressTabButton, _selectedCategory == PersonalTicketCategory.InProgress, "#ECFDF5", "#6EE7B7", "#047857");
        ApplyTabStyle(PausedTabButton, _selectedCategory == PersonalTicketCategory.Paused, "#FFFBEB", "#FCD34D", "#B45309");
        ApplyTabStyle(ClosedTodayTabButton, _selectedCategory == PersonalTicketCategory.ClosedToday, "#F0FDF4", "#86EFAC", "#15803D");
    }

    private static void ApplyTabStyle(Button button, bool isActive, string activeBg, string activeBorder, string activeFg)
    {
        if (isActive)
        {
            button.Background = BrushOf(activeBg);
            button.BorderBrush = BrushOf(activeBorder);
            button.Foreground = BrushOf(activeFg);
        }
        else
        {
            button.Background = BrushOf("#FFFFFF");
            button.BorderBrush = BrushOf("#E5E7EB");
            button.Foreground = BrushOf("#374151");
        }
    }

    private static bool MatchesQuery(TicketSnapshot ticket, string query) =>
        ticket.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (ticket.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.CustomerName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.ContractNumber?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.RequestCatalogName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.RequestDetailCatalogName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.AssigneeName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (ticket.ClosedByName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);

    private static PersonalTicketViewItem CreateItem(TicketSnapshot t, PersonalTicketCategory category)
    {
        var (cardBorder, badgeBg, badgeBorder, badgeFg) = category switch
        {
            PersonalTicketCategory.Assigned => ("#BFDBFE", "#EFF6FF", "#93C5FD", "#1D4ED8"),
            PersonalTicketCategory.InProgress => ("#D1FAE5", "#ECFDF5", "#A7F3D0", "#047857"),
            PersonalTicketCategory.Paused => ("#FDE68A", "#FFFBEB", "#FCD34D", "#B45309"),
            PersonalTicketCategory.ClosedToday => ("#BBF7D0", "#F0FDF4", "#86EFAC", "#15803D"),
            _ => ("#E5E7EB", "#F3F4F6", "#D1D5DB", "#374151")
        };

        var created = t.CreatedAt is not null
            ? $"⏰ Tạo: {t.CreatedAt.Value.ToOffset(VietnamOffset):HH:mm dd/MM}"
            : string.Empty;

        string secondaryTime;
        if (category == PersonalTicketCategory.ClosedToday)
        {
            secondaryTime = t.ClosedAt is not null
                ? $"✅ Đóng lúc: {t.ClosedAt.Value.ToOffset(VietnamOffset):HH:mm dd/MM}"
                : string.Empty;
        }
        else
        {
            secondaryTime = t.UpdatedAt is not null
                ? $"🕒 Cập nhật: {t.UpdatedAt.Value.ToOffset(VietnamOffset):HH:mm dd/MM}"
                : string.Empty;
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(t.CustomerName))
            parts.Add($"Khách hàng: {t.CustomerName.Trim()}");
        if (!string.IsNullOrWhiteSpace(t.ContractNumber))
            parts.Add($"Hợp đồng: {t.ContractNumber.Trim()}");
        if (!string.IsNullOrWhiteSpace(t.RequestCatalogName))
            parts.Add($"Tổng quan: {t.RequestCatalogName.Trim()}");
        if (!string.IsNullOrWhiteSpace(t.RequestDetailCatalogName))
            parts.Add($"Chi tiết: {t.RequestDetailCatalogName.Trim()}");

        var metadataSummary = parts.Count > 0 ? string.Join(" | ", parts) : "Chưa có thông tin hợp đồng / danh mục";

        var slaSummary = string.Empty;
        var slaFg = "#4B5563";
        if (category is PersonalTicketCategory.Assigned or PersonalTicketCategory.InProgress)
        {
            if (t.SlaDeviationMinutes is int deviation)
            {
                if (deviation <= 0)
                {
                    slaSummary = $"🔴 Quá hạn SLA {Math.Abs(deviation)} phút";
                    slaFg = "#B91C1C";
                }
                else if (deviation <= 5)
                {
                    slaSummary = $"🟠 Sắp hết hạn SLA: còn {deviation} phút";
                    slaFg = "#B45309";
                }
                else
                {
                    slaSummary = $"⏱ SLA còn {deviation} phút";
                    slaFg = "#047857";
                }

                if (t.SlaTimeMinutes is > 0)
                    slaSummary += $" (Hạn mức: {t.SlaTimeMinutes}p)";
            }
            else if (t.SlaTimeMinutes is > 0)
            {
                slaSummary = $"⏱ Hạn mức SLA: {t.SlaTimeMinutes} phút";
            }
        }
        else if (category == PersonalTicketCategory.Paused)
        {
            slaSummary = t.SlaDeviationMinutes is > 0
                ? $"⏸ Đồng hồ SLA đang tạm dừng (còn {t.SlaDeviationMinutes} phút)"
                : "⏸ Đồng hồ SLA đang tạm dừng";
            slaFg = "#6B7280";
        }
        else if (!string.IsNullOrWhiteSpace(t.ClosedByName))
        {
            slaSummary = $"👤 Đóng bởi: {t.ClosedByName.Trim()}";
            slaFg = "#15803D";
        }

        return new PersonalTicketViewItem
        {
            Code = t.Code,
            StatusName = t.Status.DisplayName(),
            CreatedDisplay = created,
            SecondaryTimeDisplay = secondaryTime,
            SecondaryTimeVisibility = string.IsNullOrEmpty(secondaryTime) ? Visibility.Collapsed : Visibility.Visible,
            Title = string.IsNullOrWhiteSpace(t.Title) ? "(Không có tiêu đề)" : t.Title.Trim(),
            MetadataSummary = metadataSummary,
            SlaSummary = slaSummary,
            SlaVisibility = string.IsNullOrEmpty(slaSummary) ? Visibility.Collapsed : Visibility.Visible,
            SlaForeground = BrushOf(slaFg),
            CardBorder = BrushOf(cardBorder),
            BadgeBackground = BrushOf(badgeBg),
            BadgeBorder = BrushOf(badgeBorder),
            BadgeForeground = BrushOf(badgeFg)
        };
    }

    private static Brush BrushOf(string hex) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private void OnAssignedTabClick(object sender, RoutedEventArgs e) => SelectCategory(PersonalTicketCategory.Assigned);
    private void OnInProgressTabClick(object sender, RoutedEventArgs e) => SelectCategory(PersonalTicketCategory.InProgress);
    private void OnPausedTabClick(object sender, RoutedEventArgs e) => SelectCategory(PersonalTicketCategory.Paused);
    private void OnClosedTodayTabClick(object sender, RoutedEventArgs e) => SelectCategory(PersonalTicketCategory.ClosedToday);
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshList();
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshList();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenTicketClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code } && !string.IsNullOrWhiteSpace(code))
        {
            _openTicket(code);
        }
    }

    public sealed class PersonalTicketViewItem
    {
        public required string Code { get; init; }
        public required string StatusName { get; init; }
        public required string CreatedDisplay { get; init; }
        public required string SecondaryTimeDisplay { get; init; }
        public required Visibility SecondaryTimeVisibility { get; init; }
        public required string Title { get; init; }
        public required string MetadataSummary { get; init; }
        public required string SlaSummary { get; init; }
        public required Visibility SlaVisibility { get; init; }
        public required Brush SlaForeground { get; init; }
        public required Brush CardBorder { get; init; }
        public required Brush BadgeBackground { get; init; }
        public required Brush BadgeBorder { get; init; }
        public required Brush BadgeForeground { get; init; }
    }
}
