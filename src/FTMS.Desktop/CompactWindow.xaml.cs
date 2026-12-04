using System.IO;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FTMS.Application;
using FTMS.Domain;
using FTMS.Infrastructure;
using Microsoft.Web.WebView2.Core;

namespace FTMS.Desktop;

public partial class CompactWindow : Window
{
    private const string FtmsReactUrl = "https://ftms.fpt.net/ihub/react/list?referrer=menu";
    private const string FtmsLegacyUrl = "https://ftms.fpt.net/ihub/list?tab=2";
    private readonly SettingsStore _settingsStore = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _refreshTimer = new();
    private Task? _telegramLoopTask;
    private readonly HttpClient _http;
    private readonly string _stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTMS.Companion");
    private TelegramCallbackReceiver? _telegramReceiver;
    private TicketMonitor? _monitor;
    private WebViewFtmsClient? _ftmsClient;
    private WebViewLoginRecovery? _displayLoginRecovery;
    private WebViewFtmsClient? _visibleIdentityClient;
    private CancellationTokenSource? _accountLifetime;
    private long? _expectedAccountId;
    private long? _activeAccountId;
    private CurrentUserIdentity? _activeUser;
    private int _visibleNavigationGeneration;
    private int _hiddenNavigationGeneration;
    private int _hiddenReloadAttempts;
    private bool _monitorStarting;
    private bool _monitorStarted;
    private bool _isListPage;
    private bool _settingsOpen;
    private bool _visibleNavigationInProgress;
    private bool _manualLoginNotificationShown;
    private readonly DispatcherTimer _visibleRetryTimer = new();
    private readonly DispatcherTimer _monitorRetryTimer = new();
    private int _visibleRetryAttempts;
    private int _monitorRetryAttempts;
    private bool _checkingTelegram;
    private bool _wasLoggingIn;
    private Task _statusMutationSync = Task.CompletedTask;
    private DateTimeOffset _lastUserActivity = DateTimeOffset.MinValue;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private SlaComplianceWindow? _slaComplianceWindow;
    private PersonalTicketsWindow? _personalTicketsWindow;
    private bool _allowClose;

    public CompactWindow()
    {
        InitializeComponent(); _settingsStore.Load(); _http = TelegramHttpClientFactory.Create(() => _settingsStore.Current); Loaded += InitializeAsync;
        Closed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _lifetime.Cancel();
            _accountLifetime?.Cancel();
            _refreshTimer.Stop();
            _visibleRetryTimer.Stop();
            _monitorRetryTimer.Stop();
            _http.Dispose();
            _trayIcon?.Dispose();
        };
        Closing += OnWindowClosing;
        StateChanged += OnWindowStateChanged;
        _refreshTimer.Tick += (_, _) => RunAutoRefresh();
        _visibleRetryTimer.Tick += (_, _) => RetryVisibleNavigation();
        _monitorRetryTimer.Tick += (_, _) => RetryMonitorNavigation();
        InitializeTrayIcon();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private static void BlockFtmsBot(CoreWebView2 webView, CoreWebView2Environment environment)
    {
        webView.AddWebResourceRequestedFilter(FtmsBotBlockerScript.Source, CoreWebView2WebResourceContext.Script);
        webView.WebResourceRequested += (_, args) =>
        {
            if (!args.Request.Uri.StartsWith(FtmsBotBlockerScript.Source, StringComparison.OrdinalIgnoreCase)) return;
            args.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "Content-Type: application/javascript");
        };
    }

    private void InitializeTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Mở FTMS Companion", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Thoát", null, (_, _) =>
        {
            _allowClose = true;
            Dispatcher.Invoke(Close);
        });
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Text = "FTMS Companion",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        SetWebViewMemoryLevel(CoreWebView2MemoryUsageTargetLevel.Low);
        if (_trayIcon is not null)
        {
            _trayIcon.BalloonTipTitle = "FTMS Companion vẫn đang chạy";
            _trayIcon.BalloonTipText = "Ứng dụng tiếp tục theo dõi ticket và gửi thông báo Telegram.";
            _trayIcon.ShowBalloonTip(2000);
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        SetWebViewMemoryLevel(CoreWebView2MemoryUsageTargetLevel.Normal);
        Activate();
        if (FtmsWebView.CoreWebView2 is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FtmsWebView.Focus());
        }
    }

    private void SetWebViewMemoryLevel(CoreWebView2MemoryUsageTargetLevel level)
    {
        try
        {
            if (FtmsWebView.CoreWebView2 is not null)
                FtmsWebView.CoreWebView2.MemoryUsageTargetLevel = level;
            // MonitorWebView runs background polling 24/7; never throttle or suspend its JS execution
            if (MonitorWebView.CoreWebView2 is not null)
                MonitorWebView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch { }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var isMinimized = WindowState == WindowState.Minimized;
        SetWebViewMemoryLevel(isMinimized
            ? CoreWebView2MemoryUsageTargetLevel.Low
            : CoreWebView2MemoryUsageTargetLevel.Normal);
        if (!isMinimized && IsActive && FtmsWebView.CoreWebView2 is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FtmsWebView.Focus());
        }
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume || _lifetime.IsCancellationRequested) return;
        _ = Dispatcher.BeginInvoke(async () =>
        {
            if (_lifetime.IsCancellationRequested) return;
            MonitorText.Text = "Hệ thống vừa hoạt động trở lại, đang kiểm tra kết nối FTMS…";
            await Task.Delay(3000, _lifetime.Token).ConfigureAwait(true);
            if (_lifetime.IsCancellationRequested) return;

            if (!_isListPage && FtmsWebView.CoreWebView2 is not null)
            {
                _visibleRetryTimer.Stop();
                _visibleRetryAttempts = 0;
                RetryVisibleNavigation();
            }

            var monitor = _monitor;
            var accountLifetime = _accountLifetime;
            if (monitor is not null && accountLifetime is not null && !accountLifetime.IsCancellationRequested)
            {
                _ = Task.Run(() => monitor.SyncNowAsync(forceHistory: true, accountLifetime.Token));
            }

            if (MonitorWebView.CoreWebView2 is not null)
            {
                var uri = MonitorWebView.Source;
                if (uri is null || !WebViewLoginRecovery.IsFtmsIhubUri(uri))
                {
                    _monitorRetryTimer.Stop();
                    _monitorRetryAttempts = 0;
                    MonitorWebView.Source = new Uri(FtmsLegacyUrl);
                }
            }
        });
    }

    private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || _lifetime.IsCancellationRequested) return;
        _ = Dispatcher.BeginInvoke(async () =>
        {
            if (_lifetime.IsCancellationRequested) return;
            MonitorText.Text = "Mạng đã kết nối lại, đang kiểm tra đồng bộ…";
            await Task.Delay(2000, _lifetime.Token).ConfigureAwait(true);
            if (_lifetime.IsCancellationRequested) return;

            if (!_isListPage && FtmsWebView.CoreWebView2 is not null)
            {
                _visibleRetryTimer.Stop();
                _visibleRetryAttempts = 0;
                RetryVisibleNavigation();
            }

            var monitor = _monitor;
            var accountLifetime = _accountLifetime;
            if (monitor is not null && accountLifetime is not null && !accountLifetime.IsCancellationRequested)
            {
                _ = Task.Run(() => monitor.SyncNowAsync(forceHistory: true, accountLifetime.Token));
            }
            else if (MonitorWebView.CoreWebView2 is not null)
            {
                _monitorRetryTimer.Stop();
                _monitorRetryAttempts = 0;
                RetryMonitorNavigation();
            }
        });
    }

    private async void InitializeAsync(object sender, RoutedEventArgs e)
    {
        var root = _stateDirectory;
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-features=CalculateNativeWinOcclusion"
        };
        var environment = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(root, "WebView2"),
            options: options);
        await FtmsWebView.EnsureCoreWebView2Async(environment);
        await MonitorWebView.EnsureCoreWebView2Async(environment);
        MonitorWebView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        BlockFtmsBot(FtmsWebView.CoreWebView2, environment);
        BlockFtmsBot(MonitorWebView.CoreWebView2, environment);
        FtmsWebView.CoreWebView2.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (!string.IsNullOrWhiteSpace(args.Uri) && args.Uri != "about:blank")
            {
                FtmsWebView.CoreWebView2.Navigate(args.Uri);
            }
        };
        MonitorWebView.CoreWebView2.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
        };
        FtmsWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        FtmsWebView.CoreWebView2.AddWebResourceRequestedFilter("https://ftms.fpt.net/*", CoreWebView2WebResourceContext.All);
        FtmsWebView.CoreWebView2.WebResourceResponseReceived += OnVisibleFtmsResponseReceived;
        FtmsWebView.CoreWebView2.NavigationStarting += (_, args) =>
        {
            _visibleNavigationInProgress = true;
            _isListPage = false;
            MarkUserActivity();
            _visibleNavigationGeneration++;
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) ||
                !WebViewLoginRecovery.IsFtmsIhubUri(next))
            {
                _visibleIdentityClient?.NotifyTargetReached();
                DeactivateAccount();
            }
        };
        FtmsWebView.CoreWebView2.SourceChanged += (_, _) => UpdateCurrentPage();
        MonitorWebView.CoreWebView2.NavigationStarting += (_, _) => _hiddenNavigationGeneration++;
        MonitorWebView.NavigationCompleted += OnMonitorNavigationCompleted;
        MonitorWebView.CoreWebView2.ProcessFailed += (_, args) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_lifetime.IsCancellationRequested) return;
                MonitorText.Text = $"WebView giám sát gặp sự cố ({args.ProcessFailedKind}); đang tải lại…";
                _hiddenReloadAttempts = 0;
                try
                {
                    MonitorWebView.Reload();
                }
                catch (Exception ex)
                {
                    MonitorText.Text = $"Không thể tải lại WebView giám sát: {ex.Message}";
                }
            });
        };
        FtmsWebView.CoreWebView2.ProcessFailed += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_lifetime.IsCancellationRequested) return;
                try
                {
                    FtmsWebView.Reload();
                }
                catch { }
            });
        };
        await FtmsWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(FtmsUserActivityScript.Value);
        await FtmsWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(FtmsStatusMutationScript.Value);
        _displayLoginRecovery = new WebViewLoginRecovery(FtmsWebView, new Uri(FtmsReactUrl));
        _displayLoginRecovery.StatusChanged += OnLoginRecoveryStatusChanged;
        _ftmsClient = new WebViewFtmsClient(MonitorWebView, FtmsLegacyUrl);
        _visibleIdentityClient = new WebViewFtmsClient(FtmsWebView, FtmsReactUrl);
        _telegramReceiver = new TelegramCallbackReceiver(_stateDirectory,
            () => (_settingsStore.Current.TelegramToken, _settingsStore.Current.TelegramChatId),
            _http, ClaimTicketFromTelegramAsync,
            PauseTicketFromTelegramAsync,
            HandleTelegramCommandAsync,
            message => Dispatcher.BeginInvoke(() => MonitorText.Text = TelegramErrorSanitizer.Sanitize(
                message, _settingsStore.Current.TelegramToken)));
        _ftmsClient.LoginRecoveryStatusChanged += OnMonitorLoginRecoveryStatusChanged;
        ApplyRefreshSettings();
        _telegramLoopTask = Task.Run(() => RunTelegramLoopAsync(_lifetime.Token));
        FtmsWebView.Source = new Uri(FtmsReactUrl);
        MonitorWebView.Source = new Uri(FtmsLegacyUrl);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var payload = JsonDocument.Parse(e.WebMessageAsJson);
            if (payload.RootElement.ValueKind == JsonValueKind.String)
            {
                if (payload.RootElement.GetString() == "ftms-user-activity") MarkUserActivity();
                return;
            }
            if (payload.RootElement.ValueKind != JsonValueKind.Object ||
                !payload.RootElement.TryGetProperty("type", out var type)) return;
            var mutationType = type.GetString();
            if (mutationType == "ftms-general-mutation")
            {
                _monitor?.TriggerSync();
                return;
            }
            if (mutationType is not ("ftms-status-mutation" or "ftms-assignment-mutation")) return;
            var code = payload.RootElement.TryGetProperty("code", out var codeValue) ? codeValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(code)) return;
            var detectedAt = payload.RootElement.TryGetProperty("detectedAt", out var detectedValue) && detectedValue.TryGetInt64(out var parsedAt)
                ? parsedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var actor = payload.RootElement.TryGetProperty("actor", out var actorValue) ? actorValue.GetString() : null;
            var note = payload.RootElement.TryGetProperty("note", out var noteVal) ? noteVal.GetString() : null;
            if (mutationType == "ftms-assignment-mutation")
            {
                if (!payload.RootElement.TryGetProperty("assigneeId", out var assigneeValue) ||
                    !assigneeValue.TryGetInt64(out var assigneeId) || assigneeId < 0) return;
                var assigneeName = payload.RootElement.TryGetProperty("assigneeName", out var nameVal) &&
                    !string.IsNullOrWhiteSpace(nameVal.GetString()) ? nameVal.GetString() : null;
                TicketStatus? assignmentStatus = null;
                if (payload.RootElement.TryGetProperty("status", out var stVal) && stVal.TryGetInt32(out var parsedSt) && Enum.IsDefined(typeof(TicketStatus), parsedSt))
                    assignmentStatus = (TicketStatus)parsedSt;
                QueueAssignmentMutationSync(code, assigneeId, assigneeName, actor, assignmentStatus, detectedAt);
                return;
            }
            if (!payload.RootElement.TryGetProperty("status", out var statusValue) ||
                !statusValue.TryGetInt32(out var status) || !Enum.IsDefined(typeof(TicketStatus), status)) return;
            TicketStatus? prevStatus = null;
            if (payload.RootElement.TryGetProperty("previousStatus", out var prevVal) && prevVal.TryGetInt32(out var parsedPrev) && Enum.IsDefined(typeof(TicketStatus), parsedPrev))
                prevStatus = (TicketStatus)parsedPrev;
            QueueStatusMutationSync(code, (TicketStatus)status, prevStatus, actor, note, detectedAt);
        }
        catch (Exception ex) { MonitorText.Text = $"L\u1ed7i \u0111\u1ed3ng b\u1ed9 th\u1eddi gian th\u1ef1c: {ex.Message}"; }
    }

    private void QueueStatusMutationSync(string code, TicketStatus expectedStatus, TicketStatus? previousStatus, string? actor, string? note, long detectedAt)
    {
        QueueMutationSync(async (monitor, cancellationToken) =>
        {
            var mutationTime = DateTimeOffset.FromUnixTimeMilliseconds(detectedAt)
                .ToOffset(TimeSpan.FromHours(7));
            await monitor.ApplyConfirmedStatusMutationAsync(code, expectedStatus, previousStatus,
                actor, cancellationToken, mutationTime, note);
            if (monitor.TryGetTrackedStatus(code, out var status) && status == expectedStatus) return;
            await monitor.SyncUntilStatusAsync(code, expectedStatus, cancellationToken);
            if (monitor.TryGetTrackedStatus(code, out status) && status == expectedStatus) return;
            await Dispatcher.InvokeAsync(() => MonitorText.Text =
                $"\u0110ang ch\u1edd FTMS x\u00e1c nh\u1eadn {code} \u2192 {expectedStatus.DisplayName()} ({mutationTime:HH:mm:ss}).");
        });
    }

    private void QueueAssignmentMutationSync(string code, long expectedAssigneeId, string? expectedAssigneeName, string? actor, TicketStatus? status, long detectedAt)
    {
        QueueMutationSync(async (monitor, cancellationToken) =>
        {
            var mutationTime = DateTimeOffset.FromUnixTimeMilliseconds(detectedAt)
                .ToOffset(TimeSpan.FromHours(7));
            await monitor.ApplyConfirmedAssignmentMutationAsync(code, expectedAssigneeId,
                expectedAssigneeName, actor, status, cancellationToken, mutationTime);
            await monitor.SyncUntilAssignmentAsync(code, expectedAssigneeId, cancellationToken);
        });
    }

    private void QueueMutationSync(Func<TicketMonitor, CancellationToken, Task> sync)
    {
        _statusMutationSync = _statusMutationSync.ContinueWith(async _ =>
        {
            var monitor = _monitor;
            var accountLifetime = _accountLifetime;
            if (monitor is null || accountLifetime?.IsCancellationRequested != false) return;
            await sync(monitor, accountLifetime.Token);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private void OnVisibleFtmsResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        var monitor = _monitor;
        var accountLifetime = _accountLifetime;
        var accountId = _activeAccountId;
        if (!_monitorStarted || monitor is null || accountLifetime is null ||
            accountId is null || accountLifetime.IsCancellationRequested) return;
        if (e.Response.StatusCode is < 200 or >= 300) return;
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, "ftms.fpt.net", StringComparison.OrdinalIgnoreCase)) return;
        var path = uri.AbsolutePath;
        var isListResponse = path.Contains("GetListRequestV12", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("GetListCasesV12", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("GetListAlarm", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("GetListCasesRequest", StringComparison.OrdinalIgnoreCase);
        var isMutationResponse = path.Contains("ChangeStatus", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("UpdateStatus", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("CloseTicket", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("TakeAndAssignment", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("SendMail", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("SendEmail", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("Reply", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("Save", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/Assign", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/Assignment", StringComparison.OrdinalIgnoreCase);
        if (!isListResponse && !isMutationResponse) return;

        if (_activeAccountId != accountId) return;
        monitor.TriggerSync();
    }

    private async void OnMonitorNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_lifetime.IsCancellationRequested || _ftmsClient is null) return;
        if (!e.IsSuccess)
        {
            if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            ScheduleMonitorNavigationRetry(e.WebErrorStatus);
            return;
        }

        _monitorRetryTimer.Stop();
        _monitorRetryAttempts = 0;

        var uri = MonitorWebView.Source;
        if (uri is null) return;
        if (WebViewLoginRecovery.IsFtmsIhubUri(uri))
        {
            var navigationGeneration = _hiddenNavigationGeneration;
            _ftmsClient.NotifyTargetReached();
            CurrentUserIdentity? hiddenIdentity;
            try
            {
                if (await _ftmsClient.IsLoginDocumentAsync(_lifetime.Token))
                {
                    SetSessionStatus("Đang khôi phục phiên", "#D9A441");
                    await _ftmsClient.BeginLoginRecoveryAsync(_lifetime.Token);
                    return;
                }

                hiddenIdentity = await _ftmsClient.GetCurrentUserAsync(_lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                MonitorText.Text = $"Giám sát FTMS cần đăng nhập: {ex.Message}";
                return;
            }
            if (navigationGeneration != _hiddenNavigationGeneration) return;

            if (hiddenIdentity is not null && hiddenIdentity.UserId > 0)
            {
                if (_expectedAccountId is null)
                {
                    _expectedAccountId = hiddenIdentity.UserId;
                    UpdateDashboard(new DashboardSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, hiddenIdentity));
                }

                if (_expectedAccountId == hiddenIdentity.UserId)
                {
                    _hiddenReloadAttempts = 0;
                    SetSessionStatus("Đã kết nối", "#4AA47B");
                    await StartMonitorOnceAsync(hiddenIdentity.UserId);
                    return;
                }
            }

            await RecoverMonitorSessionAsync(hiddenIdentity is not null);
            return;
        }
        if (WebViewLoginRecovery.IsLoginUri(uri) || WebViewLoginRecovery.IsAdfsUri(uri))
        {
            SetSessionStatus("Đang khôi phục phiên", "#D9A441");
            try { await _ftmsClient.BeginLoginRecoveryAsync(_lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) { MonitorText.Text = $"Giám sát FTMS cần đăng nhập: {ex.Message}"; }
        }
    }

    private async Task CheckAndStartMonitorFromVisibleIdentityAsync(long expectedAccountId)
    {
        if (_lifetime.IsCancellationRequested || _ftmsClient is null) return;
        var uri = MonitorWebView.Source;
        if (uri is null || !WebViewLoginRecovery.IsFtmsIhubUri(uri))
        {
            await RecoverMonitorSessionAsync(identityMismatch: false);
            return;
        }

        var navigationGeneration = _hiddenNavigationGeneration;
        CurrentUserIdentity? hiddenIdentity;
        try
        {
            if (await _ftmsClient.IsLoginDocumentAsync(_lifetime.Token))
            {
                SetSessionStatus("Đang khôi phục phiên", "#D9A441");
                await _ftmsClient.BeginLoginRecoveryAsync(_lifetime.Token);
                return;
            }

            _ftmsClient.NotifyTargetReached();
            hiddenIdentity = await _ftmsClient.GetCurrentUserAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch
        {
            await RecoverMonitorSessionAsync(identityMismatch: false);
            return;
        }

        if (navigationGeneration != _hiddenNavigationGeneration ||
            _expectedAccountId != expectedAccountId) return;
        if (hiddenIdentity?.UserId == expectedAccountId)
        {
            _hiddenReloadAttempts = 0;
            SetSessionStatus("Đã kết nối", "#4AA47B");
            await StartMonitorOnceAsync(expectedAccountId);
            return;
        }

        await RecoverMonitorSessionAsync(hiddenIdentity is not null);
    }

    private async Task RecoverMonitorSessionAsync(bool identityMismatch)
    {
        SetSessionStatus("Đang khôi phục phiên", "#D9A441");
        if (_hiddenReloadAttempts++ < 3)
        {
            MonitorText.Text = "Đang khôi phục phiên giám sát FTMS…";
            MonitorWebView.Source = new Uri(FtmsLegacyUrl);
            return;
        }

        MonitorText.Text = identityMismatch
            ? "Tài khoản WebView giám sát không khớp; đã tạm dừng để tránh lẫn dữ liệu."
            : "Giám sát cần xác thực FTMS; hãy đăng nhập ở trang FTMS đang hiển thị.";
        if (identityMismatch || _ftmsClient is null) return;

        try { await _ftmsClient.BeginLoginRecoveryAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { MonitorText.Text = $"Giám sát FTMS cần đăng nhập: {ex.Message}"; }
    }

    private async void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        _visibleNavigationInProgress = false;
        if (_lifetime.IsCancellationRequested || _displayLoginRecovery is null) return;
        if (!e.IsSuccess)
        {
            if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            SetSessionStatus("L\u1ed7i k\u1ebft n\u1ed1i", "#D03B3B");
            ScheduleVisibleNavigationRetry(e.WebErrorStatus);
            return;
        }

        _visibleRetryTimer.Stop();
        _visibleRetryAttempts = 0;

        try
        {
            var uri = FtmsWebView.Source;
            if (uri is null) return;
            var navigationGeneration = _visibleNavigationGeneration;

            if (WebViewLoginRecovery.IsFtmsIhubUri(uri))
            {
                _visibleIdentityClient!.NotifyTargetReached();
                var authenticated = await _visibleIdentityClient.IsAuthenticatedAsync(_lifetime.Token);
                if (navigationGeneration != _visibleNavigationGeneration) return;
                if (!authenticated)
                {
                    _wasLoggingIn = true;
                    SetSessionStatus("Đang đăng nhập", "#D9A441");
                    await _displayLoginRecovery.BeginAsync(_lifetime.Token);
                    return;
                }

                var wasLoggingIn = _wasLoggingIn ||
                    _displayLoginRecovery.State is LoginRecoveryState.FindingLoginMethod
                        or LoginRecoveryState.FollowingSso
                        or LoginRecoveryState.WaitingForUser;
                _wasLoggingIn = false;

                if (wasLoggingIn && (!string.Equals(uri.AbsolutePath.TrimEnd('/'), "/ihub/react/list", StringComparison.OrdinalIgnoreCase) || !uri.Query.Contains("referrer=menu", StringComparison.OrdinalIgnoreCase)))
                {
                    FtmsWebView.Source = new Uri(FtmsReactUrl);
                    return;
                }

                UpdateCurrentPage();
                _manualLoginNotificationShown = false;
                _displayLoginRecovery.NotifyTargetReached();
                CurrentUserIdentity? visibleIdentity = null;
                for (var attempt = 0; attempt < 3 && visibleIdentity is null; attempt++)
                {
                    visibleIdentity = await _visibleIdentityClient.GetCurrentUserAsync(_lifetime.Token);
                    if (visibleIdentity is null && _ftmsClient is not null)
                        visibleIdentity = await _ftmsClient.GetCurrentUserAsync(_lifetime.Token);
                    if (visibleIdentity is null) await Task.Delay(1000, _lifetime.Token);
                }
                if (navigationGeneration != _visibleNavigationGeneration) return;
                if (visibleIdentity is null)
                {
                    // A ticket detail can omit the list page's identity globals. Keep an already
                    // verified session; logout/navigation away from iHUB cancels it separately.
                    if (_expectedAccountId is null)
                    {
                        SetSessionStatus("Chưa xác định tài khoản", "#D9A441");
                        MonitorText.Text = "Chưa xác định được tài khoản FTMS; giám sát đang tạm dừng.";
                    }
                    return;
                }
                SetSessionStatus(_monitorStarted && _activeAccountId == visibleIdentity.UserId
                    ? "Đã kết nối"
                    : "Đang khôi phục phiên",
                    _monitorStarted && _activeAccountId == visibleIdentity.UserId ? "#4AA47B" : "#D9A441");
                if (_expectedAccountId != visibleIdentity.UserId)
                {
                    DeactivateAccount();
                    UpdateDashboard(new DashboardSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, visibleIdentity));
                    _expectedAccountId = visibleIdentity.UserId;
                    _hiddenReloadAttempts = 0;
                }

                var monitorNeedsRecovery = MonitorWebView.Source is null ||
                    !WebViewLoginRecovery.IsFtmsIhubUri(MonitorWebView.Source);

                if (!_monitorStarted || _activeAccountId != visibleIdentity.UserId || monitorNeedsRecovery)
                {
                    if (monitorNeedsRecovery)
                    {
                        _ftmsClient?.NotifyTargetReached();
                        MonitorWebView.Source = new Uri(FtmsLegacyUrl);
                    }
                    else
                        _ = CheckAndStartMonitorFromVisibleIdentityAsync(visibleIdentity.UserId);
                }
                return;
            }

            if (WebViewLoginRecovery.IsLoginUri(uri) || WebViewLoginRecovery.IsAdfsUri(uri))
            {
                _wasLoggingIn = true;
                SetSessionStatus("\u0110ang \u0111\u0103ng nh\u1eadp", "#D9A441");
                await _displayLoginRecovery.BeginAsync(_lifetime.Token);
                return;
            }

            SetSessionStatus("\u0110ang k\u1ebft n\u1ed1i", "#D9A441");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { MonitorText.Text = $"Kh\u00f4ng th\u1ec3 t\u1ef1 \u0111\u1ed9ng \u0111\u0103ng nh\u1eadp: {ex.Message}"; }
    }

    private void OnLoginRecoveryStatusChanged(LoginRecoveryStatus status)
    {
        Dispatcher.Invoke(() =>
        {
            MonitorText.Text = status.Message;
            SetSessionStatus(status.RequiresUserAction ? "C\u1ea7n \u0111\u0103ng nh\u1eadp" : "\u0110ang \u0111\u0103ng nh\u1eadp", "#D9A441");
            if (!status.RequiresUserAction || _manualLoginNotificationShown || _trayIcon is null) return;
            _manualLoginNotificationShown = true;
            _trayIcon.BalloonTipTitle = "FTMS c\u1ea7n x\u00e1c th\u1ef1c";
            _trayIcon.BalloonTipText = "Vui l\u00f2ng ho\u00e0n t\u1ea5t \u0111\u0103ng nh\u1eadp ho\u1eb7c MFA trong c\u1eeda s\u1ed5 FTMS Companion.";
            _trayIcon.ShowBalloonTip(4000);
        });
    }

    private void OnMonitorLoginRecoveryStatusChanged(LoginRecoveryStatus status)
    {
        Dispatcher.Invoke(() =>
        {
            MonitorText.Text = status.RequiresUserAction
                ? "Giám sát cần xác thực FTMS; hãy đăng nhập ở trang FTMS đang hiển thị."
                : status.Message;
            if (status.RequiresUserAction)
            {
                SetSessionStatus("Cần đăng nhập", "#D9A441");
                if (FtmsWebView.Source is not null && WebViewLoginRecovery.IsFtmsIhubUri(FtmsWebView.Source))
                {
                    FtmsWebView.Reload();
                }
            }
        });
    }

    private void SetSessionStatus(string text, string color)
    {
        SessionText.Text = text;
        StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
    }

    private void DeactivateAccount()
    {
        _accountLifetime?.Cancel();
        _accountLifetime = null;
        _expectedAccountId = null;
        _activeAccountId = null;
        _activeUser = null;
        _monitor = null;
        _monitorStarted = false;
        _monitorStarting = false;
        UpdateDashboard(new DashboardSummary(0, 0, 0, 0, 0, 0, 0, 0, 0));
    }

    private async Task StartMonitorOnceAsync(long accountId)
    {
        if (_monitorStarted || _monitorStarting || _expectedAccountId != accountId || _ftmsClient is null) return;
        _monitorStarting = true;
        var accountLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _accountLifetime = accountLifetime;
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTMS.Companion");
            var databasePath = Path.Combine(root, $"ftms-user-{accountId}.db");
            var settings = new AppSettings { FtmsUrl = FtmsLegacyUrl, PollIntervalSeconds = 1, IdleDelaySeconds = 0, HistoryIntervalSeconds = 60 };
            var telegram = new TelegramOutboxSender(databasePath,
                () => (_settingsStore.Current.TelegramToken, _settingsStore.Current.TelegramChatId), _http,
                getCurrentUserId: () => _activeAccountId);
            var monitor = new TicketMonitor(_ftmsClient, new SqliteTicketStore(databasePath),
                telegram, new TicketChangeDetector(), settings);
            monitor.StatusChanged += message => Dispatcher.BeginInvoke(() =>
            {
                if (_activeAccountId == accountId) MonitorText.Text = message;
            });
            monitor.SummaryChanged += summary => Dispatcher.BeginInvoke(() =>
            {
                if (_activeAccountId == accountId) UpdateDashboard(summary);
            });
            monitor.DailyCleanupCompleted += () => DailyLogCleaner.Clean(root);
            await Task.Run(() => monitor.InitializeAsync(accountLifetime.Token));
            if (accountLifetime.IsCancellationRequested || _expectedAccountId != accountId) return;
            _monitor = monitor;
            _activeAccountId = accountId;
            _monitorStarted = true;
            MonitorText.Text = "Bắt đầu theo dõi ticket";
            _ = Task.Run(() => monitor.RunAsync(accountLifetime.Token));
        }
        catch (OperationCanceledException) when (accountLifetime.IsCancellationRequested) { }
        catch (Exception ex) { MonitorText.Text = $"Không thể khởi tạo giám sát: {ex.Message}"; }
        finally
        {
            if (ReferenceEquals(_accountLifetime, accountLifetime)) _monitorStarting = false;
        }
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        MarkUserActivity();
        _settingsOpen = true;
        try
        {
            if (new CompactSettingsWindow(_settingsStore) { Owner = this }.ShowDialog() == true)
                ApplyRefreshSettings();
        }
        finally { _settingsOpen = false; MarkUserActivity(); }
    }

    private void OpenAbout(object sender, RoutedEventArgs e)
    {
        MarkUserActivity();
        new AboutWindow { Owner = this }.ShowDialog();
    }

    private void OpenSlaCompliance(object sender, RoutedEventArgs e)
    {
        MarkUserActivity();
        ShowSlaComplianceWindow(onlyMyTickets: false);
    }

    private void OnSlaSectionClick(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();
        ShowSlaComplianceWindow(onlyMyTickets: true);
    }

    private void OnPersonalAssignedClick(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();
        ShowPersonalTicketsWindow(PersonalTicketCategory.Assigned);
    }

    private void OnPersonalInProgressClick(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();
        ShowPersonalTicketsWindow(PersonalTicketCategory.InProgress);
    }

    private void OnPersonalPausedClick(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();
        ShowPersonalTicketsWindow(PersonalTicketCategory.Paused);
    }

    private void OnPersonalClosedTodayClick(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();
        ShowPersonalTicketsWindow(PersonalTicketCategory.ClosedToday);
    }

    private void ShowPersonalTicketsWindow(PersonalTicketCategory category)
    {
        if (_personalTicketsWindow is not null)
        {
            _personalTicketsWindow.SelectCategory(category);
            if (_personalTicketsWindow.WindowState == WindowState.Minimized)
                _personalTicketsWindow.WindowState = WindowState.Normal;
            _personalTicketsWindow.Activate();
            return;
        }

        var window = new PersonalTicketsWindow(
            () => _monitor?.GetPersonalTickets(_activeUser) ?? PersonalTicketLists.Empty,
            () => _activeUser,
            OpenTicketInBrowser,
            category)
        {
            Owner = this
        };
        window.Closed += (_, _) => _personalTicketsWindow = null;
        _personalTicketsWindow = window;
        window.Show();
    }

    private void ShowSlaComplianceWindow(bool onlyMyTickets)
    {
        if (_slaComplianceWindow is not null)
        {
            _slaComplianceWindow.SetOnlyMyTickets(onlyMyTickets);
            if (_slaComplianceWindow.WindowState == WindowState.Minimized)
                _slaComplianceWindow.WindowState = WindowState.Normal;
            _slaComplianceWindow.Activate();
            return;
        }

        var window = new SlaComplianceWindow(
            () => _monitor?.GetActiveSnapshots() ?? [],
            () => _activeAccountId,
            OpenTicketInBrowser,
            onlyMyTickets)
        {
            Owner = this
        };
        window.Closed += (_, _) => _slaComplianceWindow = null;
        _slaComplianceWindow = window;
        window.Show();
    }

    private void OpenTicketInBrowser(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || FtmsWebView.CoreWebView2 is null) return;
        var isCase = code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) ||
                     code.StartsWith("AL", StringComparison.OrdinalIgnoreCase);
        var url = isCase
            ? $"https://ftms.fpt.net/ihub/case/edit/{Uri.EscapeDataString(code)}"
            : $"https://ftms.fpt.net/ihub/react/request/edit/{Uri.EscapeDataString(code)}";
        RestoreFromTray();
        FtmsWebView.Source = new Uri(url);
        MonitorText.Text = $"Đang mở {code} trên FTMS lúc {DateTime.Now:HH:mm:ss}";
    }

    private void OnMonitorTextClick(object sender, MouseButtonEventArgs e)
    {
        CopyCurrentLog();
    }

    private void CopyLogToClipboard(object sender, RoutedEventArgs e)
    {
        CopyCurrentLog();
    }

    private void CopyCurrentLog()
    {
        var text = MonitorText.Text;
        if (string.IsNullOrWhiteSpace(text) || text == "Đang khởi tạo…") return;
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch { }
    }
    private void ScheduleVisibleNavigationRetry(CoreWebView2WebErrorStatus errorStatus)
    {
        _visibleRetryAttempts++;
        var delaySeconds = _visibleRetryAttempts switch
        {
            1 => 3,
            2 => 5,
            3 => 8,
            _ => 12
        };

        MonitorText.Text = $"Mất kết nối FTMS ({errorStatus}); tự động thử lại sau {delaySeconds} giây (lần {_visibleRetryAttempts})…";
        _visibleRetryTimer.Stop();
        _visibleRetryTimer.Interval = TimeSpan.FromSeconds(delaySeconds);
        _visibleRetryTimer.Start();
    }

    private void RetryVisibleNavigation()
    {
        _visibleRetryTimer.Stop();
        if (_lifetime.IsCancellationRequested || FtmsWebView.CoreWebView2 is null) return;
        MonitorText.Text = $"Đang thử kết nối lại FTMS (lần {_visibleRetryAttempts})…";
        SetSessionStatus("Đang kết nối lại", "#D9A441");
        if (FtmsWebView.Source is null || !WebViewLoginRecovery.IsFtmsHost(FtmsWebView.Source))
        {
            FtmsWebView.Source = new Uri(FtmsReactUrl);
        }
        else
        {
            FtmsWebView.Reload();
        }
    }

    private void ScheduleMonitorNavigationRetry(CoreWebView2WebErrorStatus errorStatus)
    {
        _monitorRetryAttempts++;
        var delaySeconds = _monitorRetryAttempts switch
        {
            1 => 3,
            2 => 5,
            3 => 8,
            _ => 12
        };

        MonitorText.Text = $"WebView giám sát gặp sự cố ({errorStatus}); đang thử lại sau {delaySeconds} giây…";
        _monitorRetryTimer.Stop();
        _monitorRetryTimer.Interval = TimeSpan.FromSeconds(delaySeconds);
        _monitorRetryTimer.Start();
    }

    private void RetryMonitorNavigation()
    {
        _monitorRetryTimer.Stop();
        if (_lifetime.IsCancellationRequested || MonitorWebView.CoreWebView2 is null) return;
        if (MonitorWebView.Source is null || !WebViewLoginRecovery.IsFtmsHost(MonitorWebView.Source))
        {
            MonitorWebView.Source = new Uri(FtmsLegacyUrl);
        }
        else
        {
            MonitorWebView.Reload();
        }
    }

    private void OpenFtms(object sender, RoutedEventArgs e)
    {
        MarkUserActivity();
        _visibleRetryTimer.Stop();
        _visibleRetryAttempts = 0;
        if (FtmsWebView.CoreWebView2 is null) return;
        var uri = FtmsWebView.Source;
        if (uri is not null && string.Equals(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
                new Uri(FtmsReactUrl).GetLeftPart(UriPartial.Path).TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase))
        {
            MonitorText.Text = $"Tải lại Danh sách hỗ trợ lúc {DateTime.Now:HH:mm:ss}";
            FtmsWebView.Reload();
        }
        else
        {
            MonitorText.Text = $"Quay về Danh sách hỗ trợ lúc {DateTime.Now:HH:mm:ss}";
            FtmsWebView.Source = new Uri(FtmsReactUrl);
        }
    }
    private void ReloadFtms(object sender, RoutedEventArgs e)
    {
        MarkUserActivity();
        _visibleRetryTimer.Stop();
        _visibleRetryAttempts = 0;
        var monitor = _monitor;
        var accountLifetime = _accountLifetime;
        if (monitor is not null && accountLifetime is not null && !accountLifetime.IsCancellationRequested)
            _ = Task.Run(() => monitor.SyncNowAsync(forceHistory: true, accountLifetime.Token));

        if (FtmsWebView.CoreWebView2 is null) return;
        MonitorText.Text = $"Tải lại trang hiện tại lúc {DateTime.Now:HH:mm:ss}";
        if (FtmsWebView.Source is null || !WebViewLoginRecovery.IsFtmsHost(FtmsWebView.Source))
        {
            FtmsWebView.Source = new Uri(FtmsReactUrl);
        }
        else
        {
            FtmsWebView.Reload();
        }
    }
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        MarkUserActivity();
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            ReloadFtms(sender, e);
        }
    }
    private void OnUserActivity(object sender, InputEventArgs e) => MarkUserActivity();
    private void MarkUserActivity() => _lastUserActivity = DateTimeOffset.UtcNow;
    private bool IsUserBusy() => _settingsOpen || _visibleNavigationInProgress || !_isListPage ||
        DateTimeOffset.UtcNow - _lastUserActivity < TimeSpan.FromSeconds(15);

    private void UpdateCurrentPage()
    {
        if (Uri.TryCreate(FtmsWebView.CoreWebView2?.Source, UriKind.Absolute, out var uri) &&
            WebViewLoginRecovery.IsFtmsIhubUri(uri))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            _isListPage = string.Equals(path, "/ihub/react/list", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(path, "/ihub/list", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            _isListPage = false;
        }
    }

    private void ApplyRefreshSettings()
    {
        _refreshTimer.Stop(); if (!_settingsStore.Current.AutoRefreshEnabled) return;
        _refreshTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settingsStore.Current.AutoRefreshSeconds, 1, 3600)); _refreshTimer.Start();
    }

    private async void RunAutoRefresh()
    {
        if (!IsVisible || IsUserBusy() || FtmsWebView.CoreWebView2 is null) return;
        const string script = """
            (() => {
              if (location.hostname.toLowerCase() !== 'ftms.fpt.net') return 'invalid-host';
              if (Date.now() - (window.__ftmsCompanionLastInputAt || 0) < 15000) return 'busy';
              const activeEl = document.activeElement;
              if (activeEl && (activeEl.tagName === 'INPUT' || activeEl.tagName === 'TEXTAREA' || activeEl.isContentEditable))
                return 'editing';

              // 1. Kendo Grid refresh (trên trang /ihub/list)
              const kendoRefresh = document.querySelector('a.k-pager-refresh.k-link');
              if (kendoRefresh && kendoRefresh.offsetParent !== null) {
                kendoRefresh.click();
                return 'kendo-btn';
              }
              const kendoGrid = globalThis.jQuery?.('#list-grid').data('kendoGrid');
              if (kendoGrid?.dataSource) {
                kendoGrid.dataSource.read();
                return 'kendo-ds';
              }

              // 2. React Ca vụ/YCHT refresh (trên trang /ihub/react/list)
              const listSearchBtn = document.querySelector('button.absolute.right-1, input[placeholder*="Tìm kiếm" i] ~ button, input[placeholder*="Tìm kiếm" i] + button');
              if (listSearchBtn && listSearchBtn.offsetParent !== null) {
                listSearchBtn.click();
                return 'react-search-btn';
              }

              return 'none';
            })()
            """;
        try
        {
            var raw = await FtmsWebView.ExecuteScriptAsync(script);
            var result = raw?.Trim('"');
            if (result is "kendo-btn" or "kendo-ds" or "react-search-btn")
            {
                MonitorText.Text = $"Tự động làm mới dữ liệu Ca vụ/YCHT lúc {DateTime.Now:HH:mm:ss}";
            }
        }
        catch (Exception ex)
        {
            MonitorText.Text = $"Không thể tự động làm mới: {ex.Message}";
        }
    }

    private async Task RunTelegramLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var receiver = _telegramReceiver;
            if (receiver is null || string.IsNullOrWhiteSpace(_settingsStore.Current.TelegramToken))
            {
                try { await Task.Delay(1000, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                continue;
            }

            try
            {
                await receiver.CheckAsync(cancellationToken, timeoutSeconds: 25);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    MonitorText.Text = "Lỗi thao tác Telegram: " +
                        TelegramErrorSanitizer.Sanitize(ex.Message, _settingsStore.Current.TelegramToken);
                });
                try { await Task.Delay(3000, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task CheckTelegramActionsAsync()
    {
        if (_checkingTelegram || _telegramReceiver is null) return;
        _checkingTelegram = true;
        try { await _telegramReceiver.CheckAsync(_lifetime.Token, timeoutSeconds: 0); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MonitorText.Text = $"Lỗi thao tác Telegram: " +
                TelegramErrorSanitizer.Sanitize(ex.Message, _settingsStore.Current.TelegramToken);
        }
        finally { _checkingTelegram = false; }
    }

    private async Task<TicketClaimResult> ClaimTicketFromTelegramAsync(string code, CancellationToken cancellationToken)
    {
        var primaryClient = _ftmsClient ?? _visibleIdentityClient;
        if (primaryClient is null)
            return new TicketClaimResult(TicketClaimStatus.RetryableFailure, "FTMS Companion chưa sẵn sàng.");

        var expectedAccountId = _activeAccountId ?? 0;
        var effectiveClient = primaryClient;
        var result = await effectiveClient.ClaimTicketAsync(code, expectedAccountId, cancellationToken);
        if (result.Status == TicketClaimStatus.AuthenticationRequired &&
            _visibleIdentityClient is not null &&
            !ReferenceEquals(effectiveClient, _visibleIdentityClient))
        {
            effectiveClient = _visibleIdentityClient;
            result = await effectiveClient.ClaimTicketAsync(code, expectedAccountId, cancellationToken);
        }

        if (result.IsSuccess && _monitor is { } monitor)
        {
            var accountLifetime = _accountLifetime;
            var syncToken = accountLifetime is { IsCancellationRequested: false }
                ? accountLifetime.Token
                : _lifetime.Token;
            try
            {
                var claimedAccountId = _activeAccountId ?? (await effectiveClient.GetCurrentUserAsync(syncToken))?.UserId;
                if (claimedAccountId is long targetAccountId && targetAccountId > 0)
                {
                    await monitor.ApplyConfirmedAssignmentMutationAsync(code, targetAccountId, null, null, null, syncToken);
                    await Task.Run(() => monitor.SyncUntilAssignmentAsync(code, targetAccountId, syncToken), syncToken);
                }
                else
                {
                    monitor.TriggerSync();
                }
            }
            catch (OperationCanceledException) when (syncToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(() => MonitorText.Text = $"Đã nhận {code}, nhưng chưa đồng bộ được: {ex.Message}");
            }
        }
        return result;
    }

    private async Task<TicketActionResult> PauseTicketFromTelegramAsync(string code, CancellationToken cancellationToken)
    {
        var accountId = _activeAccountId;
        var accountLifetime = _accountLifetime;
        var client = _ftmsClient;
        if (accountId is not long activeAccountId || accountLifetime?.IsCancellationRequested != false || client is null)
            return new TicketActionResult(TicketActionStatus.RetryableFailure, "FTMS Companion chưa sẵn sàng.");

        var result = await client.PauseTicketAsync(code, activeAccountId, cancellationToken);
        if (result.IsSuccess && _activeAccountId == activeAccountId && _monitor is not null)
        {
            try
            {
                var userName = _activeUser?.UserName;
                await _monitor.ApplyConfirmedStatusMutationAsync(code, TicketStatus.Paused, TicketStatus.InProgress,
                    userName, accountLifetime.Token, DateTimeOffset.UtcNow, "Hỗ trợ KH");
                await Task.Run(() => _monitor.SyncUntilStatusAsync(code, TicketStatus.Paused, accountLifetime.Token), accountLifetime.Token);
            }
            catch (OperationCanceledException) when (accountLifetime.IsCancellationRequested) { }
            catch (Exception ex) { MonitorText.Text = $"Đã tạm ngưng {code}, nhưng chưa đồng bộ được: {ex.Message}"; }
        }
        return result;
    }

    private Task<TelegramCommandResponse?> HandleTelegramCommandAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith('/'))
            return Task.FromResult<TelegramCommandResponse?>(null);

        var cmd = text.Trim().Split(' ', 2)[0].Split('@', 2)[0].ToLowerInvariant();
        var monitor = _monitor;

        switch (cmd)
        {
            case "/start" or "/help":
            {
                var helpText = new StringBuilder();
                helpText.AppendLine("🤖 <b>TRỢ LÝ BOT FTMS (TOC DATA CENTER)</b>");
                helpText.AppendLine();
                helpText.AppendLine("• <code>/new</code> hoặc <code>/chuanhan</code>: Tra cứu ticket chưa nhận (kèm nút nhận nhanh).");
                helpText.AppendLine("• <code>/my</code> hoặc <code>/cuatoi</code>: Tra cứu ticket đang xử lý của bạn.");
                helpText.AppendLine("• <code>/sla</code> hoặc <code>/check</code>: Tra cứu ticket vi phạm SLA, trễ 30p hoặc thiếu thông tin.");
                helpText.AppendLine("• <code>/help</code>: Hướng dẫn các lệnh bot.");
                return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse(helpText.ToString().Trim()));
            }

            case "/new" or "/chuanhan":
            {
                if (monitor is null)
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse("⚠️ <i>Hệ thống giám sát đang khởi động, vui lòng thử lại sau giây lát...</i>"));

                var active = monitor.GetActiveSnapshots();
                var unassigned = active.Where(x => (x.Status is TicketStatus.New or TicketStatus.Assigned) &&
                    (x.AssigneeId is null or 0) &&
                    (string.IsNullOrWhiteSpace(x.AssigneeName) || x.AssigneeName.Trim() == "---" || x.AssigneeName.Trim().Equals("Chưa nhận", StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(x => x.CreatedAt)
                    .ToList();

                if (unassigned.Count == 0)
                {
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse(
                        "✅ <b>Hiện tại không có ticket nào chưa nhận!</b>\nToàn bộ ticket phòng TOC DC đã được phân công/tiếp nhận."));
                }

                var sb = new StringBuilder();
                sb.AppendLine($"📋 <b>DANH SÁCH TICKET CHƯA NHẬN ({unassigned.Count}):</b>");
                sb.AppendLine();

                var buttons = new List<object[]>();
                var maxDisplay = Math.Min(unassigned.Count, 5);
                for (var i = 0; i < maxDisplay; i++)
                {
                    var t = unassigned[i];
                    var waitMinutes = t.CreatedAt is null ? 0 : Math.Max(0, (int)(DateTimeOffset.UtcNow - t.CreatedAt.Value).TotalMinutes);
                    var timeStr = t.CreatedAt is not null
                        ? t.CreatedAt.Value.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm")
                        : "---";
                    var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(t.Title) ? "Không có tiêu đề" : t.Title.Trim());
                    if (title.Length > 45) title = title[..45] + "...";

                    sb.AppendLine($"{i + 1}. 🆔 <code>{t.Code}</code> - <b>{title}</b>");
                    sb.AppendLine($"   ⏰ Tạo: {timeStr} | ⏱ Chờ: {waitMinutes} phút");

                    var route = t.Code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) || t.Code.StartsWith("AL", StringComparison.OrdinalIgnoreCase) ? "case" : "request";
                    var openUrl = $"https://ftms.fpt.net/ihub/{route}/edit/{Uri.EscapeDataString(t.Code)}";
                    buttons.Add([
                        new { text = $"🙋 Nhận {t.Code}", callback_data = $"receive:{t.Code}" },
                        new { text = $"🔎 Mở {t.Code}", url = openUrl }
                    ]);
                }

                if (unassigned.Count > maxDisplay)
                {
                    sb.AppendLine();
                    sb.AppendLine($"<i>... và còn {unassigned.Count - maxDisplay} ticket khác.</i>");
                }

                return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse(sb.ToString().Trim(), buttons.ToArray()));
            }

            case "/my" or "/cuatoi":
            {
                if (monitor is null)
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse("⚠️ <i>Hệ thống giám sát đang khởi động, vui lòng thử lại sau giây lát...</i>"));

                var currentUser = _activeUser;
                if (currentUser is null)
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse("⚠️ <i>Chưa xác định được tài khoản FTMS đăng nhập hiện tại.</i>"));

                var active = monitor.GetActiveSnapshots();
                var personal = active.Where(x => x.AssigneeId == currentUser.UserId)
                    .OrderBy(x => x.Status)
                    .ThenBy(x => x.CreatedAt)
                    .ToList();

                if (personal.Count == 0)
                {
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse(
                        $"✅ <b>Kỹ thuật viên {WebUtility.HtmlEncode(currentUser.UserName ?? "")} hiện không có ticket nào đang xử lý!</b>"));
                }

                var sb = new StringBuilder();
                sb.AppendLine($"👨‍💼 <b>TICKET ĐANG XỬ LÝ - {WebUtility.HtmlEncode(currentUser.UserName ?? "")} ({personal.Count}):</b>");
                sb.AppendLine();

                var buttons = new List<object[]>();
                var maxDisplay = Math.Min(personal.Count, 5);
                for (var i = 0; i < maxDisplay; i++)
                {
                    var t = personal[i];
                    var statusName = t.Status.DisplayName();
                    var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(t.Title) ? "Không có tiêu đề" : t.Title.Trim());
                    if (title.Length > 45) title = title[..45] + "...";

                    sb.AppendLine($"{i + 1}. 🆔 <code>{t.Code}</code> [{statusName}]");
                    sb.AppendLine($"   📝 {title}");

                    var route = t.Code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) || t.Code.StartsWith("AL", StringComparison.OrdinalIgnoreCase) ? "case" : "request";
                    var openUrl = $"https://ftms.fpt.net/ihub/{route}/edit/{Uri.EscapeDataString(t.Code)}";
                    var isRq = !t.Code.StartsWith("CA", StringComparison.OrdinalIgnoreCase) && !t.Code.StartsWith("AL", StringComparison.OrdinalIgnoreCase);
                    if (isRq && t.Status == TicketStatus.InProgress)
                    {
                        buttons.Add([new { text = $"🔎 Mở {t.Code}", url = openUrl }, new { text = $"⏸️ Tạm ngưng {t.Code}", callback_data = $"pause:{t.Code}" }]);
                    }
                    else
                    {
                        buttons.Add([new { text = $"🔎 Mở {t.Code}", url = openUrl }]);
                    }
                }

                if (personal.Count > maxDisplay)
                {
                    sb.AppendLine();
                    sb.AppendLine($"<i>... và còn {personal.Count - maxDisplay} ticket khác.</i>");
                }

                return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse(sb.ToString().Trim(), buttons.ToArray()));
            }

            case "/sla" or "/check" or "/thieu":
            {
                if (monitor is null)
                    return Task.FromResult<TelegramCommandResponse?>(new TelegramCommandResponse("⚠️ <i>Hệ thống giám sát đang khởi động, vui lòng thử lại sau giây lát...</i>"));

                return Task.FromResult<TelegramCommandResponse?>(SlaTelegramFormatter.BuildSlaCommandResponse(monitor.GetActiveSnapshots()));
            }

            default:
                return Task.FromResult<TelegramCommandResponse?>(null);
        }
    }

    private void UpdateDashboard(DashboardSummary s)
    {
        _activeUser = s.CurrentUser;
        GlobalNewValue.Text = s.New.ToString("N0");

        if (!s.HasCurrentUser)
        {
            CurrentUserName.Text = "Đang nhận diện người dùng…";
            CurrentUserName.ToolTip = null;
            PersonalTotalValue.Text = "—";
            PersonalAssignedValue.Text = "—";
            PersonalInProgressValue.Text = "—";
            PersonalPausedValue.Text = "—";
            PersonalClosedTodayValue.Text = "—";
            SlaRiskValue.Text = "—";
            SlaViolatedValue.Text = "—";
            PersonalMissingValue.Text = "—";
            RefreshSlaComplianceSummary();
            System.Windows.Automation.AutomationProperties.SetName(DashboardCard,
                $"Ticket mới tất cả: {s.New}. Đang nhận diện người dùng. Chưa có dữ liệu SLA cá nhân.");
            return;
        }

        var userName = string.IsNullOrWhiteSpace(s.CurrentUser!.UserName) ? "Người dùng hiện tại" : s.CurrentUser.UserName;
        CurrentUserName.Text = userName;
        CurrentUserName.ToolTip = userName;
        PersonalTotalValue.Text = s.PersonalWorkloadTotal.ToString("N0");
        PersonalAssignedValue.Text = s.PersonalAssigned.ToString("N0");
        PersonalInProgressValue.Text = s.PersonalInProgress.ToString("N0");
        PersonalPausedValue.Text = s.PersonalPaused.ToString("N0");
        PersonalClosedTodayValue.Text = s.PersonalClosedToday.ToString("N0");
        SlaRiskValue.Text = s.SlaRisk.ToString("N0");
        SlaViolatedValue.Text = s.SlaViolated.ToString("N0");
        PersonalMissingValue.Text = s.PersonalMissingInfo.ToString("N0");
        RefreshSlaComplianceSummary();
        System.Windows.Automation.AutomationProperties.SetName(DashboardCard,
            $"Ticket mới tất cả: {s.New}. Công việc của {userName}: {s.PersonalAssigned} phân công, " +
            $"{s.PersonalInProgress} đang thực hiện, {s.PersonalPaused} tạm ngưng, {s.PersonalClosedToday} đã đóng hôm nay. " +
            $"SLA của {userName}: {s.SlaRisk} sắp hạn, {s.SlaViolated} quá hạn, {s.PersonalMissingInfo} thiếu thông tin.");
    }

    private void RefreshSlaComplianceSummary()
    {
        var snapshots = _monitor?.GetActiveSnapshots() ?? [];
        var now = DateTimeOffset.UtcNow;
        var reports = snapshots
            .Where(t => !t.Status.IsTerminal())
            .Select(t => SlaComplianceAnalyzer.Evaluate(t, now))
            .Where(r => r.HasAnyIssue)
            .ToList();

        var totalIssues = reports.Count;
        var hasViolated = reports.Any(r => r.Severity == SlaIssueSeverity.Violated);
        var hasWarning = reports.Any(r => r.Severity is SlaIssueSeverity.Warning or SlaIssueSeverity.MissingInfo);

        SlaAlertCountText.Text = totalIssues.ToString("N0");
        if (hasViolated)
        {
            SlaAlertCountBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FEE2E2"));
            SlaAlertCountText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#B91C1C"));
        }
        else if (hasWarning)
        {
            SlaAlertCountBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FEF3C7"));
            SlaAlertCountText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#B45309"));
        }
        else
        {
            SlaAlertCountBadge.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F3F4F6"));
            SlaAlertCountText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4B5563"));
        }

        _slaComplianceWindow?.RefreshList();
        _personalTicketsWindow?.RefreshList();
    }

}
