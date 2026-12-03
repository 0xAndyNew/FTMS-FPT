using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FTMS.Domain;

namespace FTMS.Application;

public sealed class TicketMonitor(IFtmsClient client, ITicketStore store, INotificationSender sender,
    TicketChangeDetector detector, AppSettings settings)
{
    private readonly Dictionary<string, TicketSnapshot> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TicketSnapshot> _latestSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TicketSnapshot> _closedCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, string> _knownStaffNames = new();
    private readonly Dictionary<string, int> _missingMonitoredAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _terminalTombstones = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TicketStatus Status, DateTimeOffset Timestamp)> _recentStatusMutations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long AssigneeId, string? AssigneeName, DateTimeOffset Timestamp)> _recentAssignmentMutations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _recentClaims = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ClaimStatusCoalescingWindow = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private TaskCompletionSource<bool> _wakeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pendingSync;
    private DateTimeOffset _lastHistoryFetch = DateTimeOffset.MinValue;
    private bool _forceHistoryNext = true;
    private DateTimeOffset _lastCleanupTime = DateTimeOffset.MinValue;
    private int _lastCleanupDay = -1;
    public event Action<string>? StatusChanged;
    public event Action<DashboardSummary>? SummaryChanged;
    public event Action? DailyCleanupCompleted;
    public DateTimeOffset LastCleanupTime => _lastCleanupTime;
    public int LastCleanupDay => _lastCleanupDay;

    public bool TryGetTrackedStatus(string code, out TicketStatus status)
    {
        lock (_active)
        {
            if (_active.TryGetValue(code, out var snapshot))
            {
                status = snapshot.Status;
                return true;
            }
            if (_closedCache.TryGetValue(code, out var closedSnapshot))
            {
                status = closedSnapshot.Status;
                return true;
            }
        }
        status = default;
        return false;
    }

    public IReadOnlyList<TicketSnapshot> GetActiveSnapshots()
    {
        lock (_active)
        {
            return _latestSnapshots.Values.ToList();
        }
    }

    public PersonalTicketLists GetPersonalTickets(CurrentUserIdentity? currentUser, DateTimeOffset? now = null)
    {
        if (currentUser is null) return PersonalTicketLists.Empty;

        var vietnamToday = (now ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7)).Date;
        var currentUserName = NormalizeUserName(currentUser.UserName);

        lock (_active)
        {
            var assigned = _latestSnapshots.Values
                .Where(x => x.AssigneeId == currentUser.UserId && x.Status == TicketStatus.Assigned)
                .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt ?? DateTimeOffset.MinValue)
                .ToList();

            var inProgress = _latestSnapshots.Values
                .Where(x => x.AssigneeId == currentUser.UserId && x.Status == TicketStatus.InProgress)
                .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt ?? DateTimeOffset.MinValue)
                .ToList();

            var paused = _latestSnapshots.Values
                .Where(x => x.AssigneeId == currentUser.UserId && x.Status == TicketStatus.Paused)
                .OrderByDescending(x => x.UpdatedAt ?? x.CreatedAt ?? DateTimeOffset.MinValue)
                .ToList();

            var closedToday = _closedCache.Values
                .Where(x => IsPersonalClosedToday(x, currentUser, currentUserName, vietnamToday))
                .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.ClosedAt ?? DateTimeOffset.MinValue).First())
                .OrderByDescending(x => x.ClosedAt ?? x.UpdatedAt ?? DateTimeOffset.MinValue)
                .ToList();

            return new PersonalTicketLists(assigned, inProgress, paused, closedToday);
        }
    }

    private static bool IsPersonalClosedToday(TicketSnapshot x, CurrentUserIdentity currentUser,
        string? normalizedCurrentUserName, DateTime vietnamToday) =>
        x.Status == TicketStatus.Closed &&
        x.ClosedAt is not null &&
        x.ClosedAt.Value.ToOffset(TimeSpan.FromHours(7)).Date == vietnamToday &&
        (x.ClosedByUserId == currentUser.UserId ||
         x.ClosedByUserId is null && normalizedCurrentUserName is not null &&
         NormalizeUserName(x.ClosedByName) == normalizedCurrentUserName);

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await store.InitializeAsync(cancellationToken);
        foreach (var item in await store.LoadActiveSnapshotsAsync(cancellationToken))
        {
            _active[item.Key] = item.Value;
            _latestSnapshots[item.Key] = item.Value;
            if (item.Value.AssigneeId is not null and not 0 && HasAssignedName(item.Value.AssigneeName))
            {
                _knownStaffNames[item.Value.AssigneeId.Value] = item.Value.AssigneeName!;
            }
        }
        await CheckAndRunDailyCleanupAsync(cancellationToken);
    }

    public void TriggerSync(bool forceHistory = false)
    {
        if (forceHistory) _forceHistoryNext = true;
        Interlocked.Exchange(ref _pendingSync, 1);
        _wakeSignal.TrySetResult(true);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var senderTask = sender.RunAsync(cancellationToken);
        sender.Signal();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!await client.IsAuthenticatedAsync(cancellationToken))
                    {
                        await client.BeginLoginRecoveryAsync(cancellationToken);
                    }
                    else
                    {
                        await SyncNowAsync(cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (UnauthorizedAccessException)
                {
                    await client.BeginLoginRecoveryAsync(cancellationToken);
                }
                catch (Exception ex) { StatusChanged?.Invoke($"Loi: {ex.Message}"); }
                try
                {
                    var wakeTask = _wakeSignal.Task;
                    var delayTask = Task.Delay(TimeSpan.FromSeconds(Math.Max(1, settings.PollIntervalSeconds)), cancellationToken);
                    await Task.WhenAny(wakeTask, delayTask);
                    _wakeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            try { await senderTask; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    public Task SyncNowAsync(CancellationToken cancellationToken) =>
        SyncNowAsync(forceHistory: false, cancellationToken);

    public async Task SyncNowAsync(bool forceHistory, CancellationToken cancellationToken)
    {
        if (forceHistory) _forceHistoryNext = true;
        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            Interlocked.Exchange(ref _pendingSync, 1);
            return;
        }
        try
        {
            do
            {
                Interlocked.Exchange(ref _pendingSync, 0);
                var includeHistory = _forceHistoryNext;
                _forceHistoryNext = false;
                await PollOnceAsync(includeHistory, cancellationToken);
            } while (Interlocked.CompareExchange(ref _pendingSync, 0, 0) == 1 && !cancellationToken.IsCancellationRequested);
        }
        finally { _syncLock.Release(); }
    }

    public async Task ApplyConfirmedStatusMutationAsync(string code, TicketStatus newStatus,
        TicketStatus? previousStatusHint, string? actor, CancellationToken cancellationToken,
        DateTimeOffset? detectedAt = null, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(code)) return;

        var now = (detectedAt ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7));
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            _recentStatusMutations[code] = (newStatus, DateTimeOffset.UtcNow);
            TicketSnapshot? current;
            lock (_active) _active.TryGetValue(code, out current);
            if (current is null)
            {
                TriggerSync();
                return;
            }
            if (current.Status == newStatus) return;

            var email = await TicketChangeDetector.ResolveLatestEmailWithDeadlineAsync(client, code,
                cancellationToken, retryWhenMissing: false, current.LatestEmail);

            var previousStatus = current.Status;
            var isTerminal = newStatus.IsTerminal(settings.UnprocessedIsTerminal);
            var updated = current with
            {
                Status = newStatus,
                UpdatedAt = now,
                IsTerminal = isTerminal,
                ClosedAt = newStatus == TicketStatus.Closed ? now : current.ClosedAt,
                ClosedByName = newStatus == TicketStatus.Closed ? actor ?? current.ClosedByName : current.ClosedByName,
                LatestEmail = email ?? current.LatestEmail
            };
            if (isTerminal)
            {
                lock (_active) _terminalTombstones[code] = DateTimeOffset.UtcNow;
            }
            var eventType = isTerminal ? TicketEventType.Terminal : TicketEventType.StatusChanged;
            var raw = $"{code}|{eventType}|{previousStatus}|{newStatus}";
            var ticketEvent = new TicketEvent
            {
                EventKey = Hash(raw),
                TicketCode = code,
                EventType = eventType,
                PreviousStatus = previousStatus,
                CurrentStatus = newStatus,
                DetectedAt = now,
                Reason = !string.IsNullOrWhiteSpace(note) ? note : "Trạng thái ticket đã thay đổi",
                ChangedBy = actor,
                ChangedAt = now,
                LatestEmail = email ?? current.LatestEmail,
                Note = note,
                Snapshot = updated
            };
            var message = FormatIfNotifiable(ticketEvent, current);
            await store.SaveSnapshotAndEventsAsync(updated, [(ticketEvent, message)], cancellationToken);
            UpdateTrackedSnapshot(updated);
            sender.Signal();
        }
        finally { _stateLock.Release(); }

        TriggerSync();
    }

    public async Task ApplyConfirmedAssignmentMutationAsync(string code, long expectedAssigneeId,
        string? expectedAssigneeName, string? actor, TicketStatus? newStatusHint,
        CancellationToken cancellationToken, DateTimeOffset? detectedAt = null)
    {
        if (string.IsNullOrWhiteSpace(code) || expectedAssigneeId < 0) return;

        var now = (detectedAt ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7));
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            var cleanExpectedName = string.IsNullOrWhiteSpace(expectedAssigneeName) ? null : expectedAssigneeName.Trim();
            var identity = await client.GetCurrentUserAsync(cancellationToken);
            if (identity is not null && identity.UserId > 0 && !string.IsNullOrWhiteSpace(identity.UserName))
                _knownStaffNames[identity.UserId] = identity.UserName;

            string? assigneeName = null;
            if (expectedAssigneeId <= 0)
            {
                assigneeName = "Chưa nhận";
            }
            else if (HasAssignedName(cleanExpectedName))
            {
                assigneeName = cleanExpectedName;
                _knownStaffNames[expectedAssigneeId] = cleanExpectedName!;
            }
            else if (identity?.UserId == expectedAssigneeId && HasAssignedName(identity.UserName))
            {
                assigneeName = identity.UserName;
                _knownStaffNames[expectedAssigneeId] = identity.UserName!;
            }
            else if (_knownStaffNames.TryGetValue(expectedAssigneeId, out var cached) && HasAssignedName(cached))
            {
                assigneeName = cached;
            }
            else
            {
                lock (_active)
                {
                    var match = _active.Values.Concat(_closedCache.Values)
                        .FirstOrDefault(t => t.AssigneeId == expectedAssigneeId && HasAssignedName(t.AssigneeName));
                    if (match != null)
                    {
                        assigneeName = match.AssigneeName;
                        _knownStaffNames[expectedAssigneeId] = assigneeName!;
                    }
                }
            }

            _recentAssignmentMutations[code] = (expectedAssigneeId, assigneeName, DateTimeOffset.UtcNow);
            if (newStatusHint is not null)
                _recentStatusMutations[code] = (newStatusHint.Value, DateTimeOffset.UtcNow);

            TicketSnapshot? current;
            lock (_active) _active.TryGetValue(code, out current);
            if (current is null)
            {
                TriggerSync();
                return;
            }

            var effectiveStatus = newStatusHint ?? current.Status;
            var isNewClaim = current.AssigneeId is null or 0;

            if (current.AssigneeId == expectedAssigneeId && current.Status == effectiveStatus) return;

            // Nếu gán cho nhân viên (expectedAssigneeId > 0) nhưng chưa xác định được tên,
            // TUYỆT ĐỐI KHÔNG gửi thông báo sớm với tên rỗng (sẽ hiển thị "Chưa nhận" gây hiểu lầm).
            // Hãy để PollOnceAsync lấy snapshot đầy đủ từ FTMS API và gửi thông báo chuẩn.
            if (expectedAssigneeId > 0 && !HasAssignedName(assigneeName))
            {
                return;
            }

            var email = await TicketChangeDetector.ResolveLatestEmailWithDeadlineAsync(client, code,
                cancellationToken, retryWhenMissing: false, current.LatestEmail);

            var updated = current with
            {
                AssigneeId = expectedAssigneeId,
                AssigneeName = assigneeName,
                Status = effectiveStatus,
                UpdatedAt = now,
                IsTerminal = effectiveStatus.IsTerminal(settings.UnprocessedIsTerminal),
                LatestEmail = email ?? current.LatestEmail
            };
            var discriminator = $"{current.AssigneeId}>{expectedAssigneeId}|" +
                $"{current.DepartmentId}>{current.DepartmentId}|{current.Status}>{effectiveStatus}|{now:O}";
            var ticketEvent = new TicketEvent
            {
                EventKey = Hash($"{code}|{TicketEventType.AssignmentChanged}|{discriminator}"),
                TicketCode = code,
                EventType = TicketEventType.AssignmentChanged,
                PreviousStatus = current.Status,
                CurrentStatus = effectiveStatus,
                DetectedAt = now,
                Reason = "Người xử lý hoặc phòng ban đã thay đổi",
                ChangedBy = actor,
                ChangedAt = now,
                PreviousAssigneeId = current.AssigneeId,
                PreviousAssigneeName = current.AssigneeName,
                PreviousDepartmentId = current.DepartmentId,
                PreviousDepartmentName = current.DepartmentName,
                LatestEmail = email ?? current.LatestEmail,
                Snapshot = updated
            };
            var message = FormatIfNotifiable(ticketEvent, current);
            await store.SaveSnapshotAndEventsAsync(updated, [(ticketEvent, message)], cancellationToken);
            UpdateTrackedSnapshot(updated);
            if (isNewClaim)
                _recentClaims[code] = DateTimeOffset.UtcNow;
            sender.Signal();
        }
        finally { _stateLock.Release(); }

        TriggerSync();
    }

    private string? FormatIfNotifiable(TicketEvent item, TicketSnapshot? previous)
    {
        if (!TicketNotificationFilter.ShouldNotify(item, previous)) return null;
        var ihubBase = new Uri(settings.FtmsUrl).GetLeftPart(UriPartial.Authority) + "/ihub";
        return NotificationFormatter.Format(item, ihubBase);
    }

    private void UpdateTrackedSnapshot(TicketSnapshot snapshot)
    {
        lock (_active)
        {
            if (snapshot.IsTerminal)
            {
                _active.Remove(snapshot.Code);
                _latestSnapshots.Remove(snapshot.Code);
                _missingMonitoredAttempts.Remove(snapshot.Code);
                _terminalTombstones[snapshot.Code] = DateTimeOffset.UtcNow;
                if (snapshot.Status == TicketStatus.Closed) _closedCache[snapshot.Code] = snapshot;
            }
            else
            {
                _terminalTombstones.Remove(snapshot.Code);
                _active[snapshot.Code] = snapshot;
                _latestSnapshots[snapshot.Code] = snapshot;
            }
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public Task SyncUntilStatusAsync(string code, TicketStatus expectedStatus,
        CancellationToken cancellationToken) =>
        SyncUntilAsync(() => TryGetTrackedStatus(code, out var status) && status == expectedStatus,
            cancellationToken);

    public Task SyncUntilAssignmentAsync(string code, long expectedAssigneeId,
        CancellationToken cancellationToken) =>
        SyncUntilAsync(() =>
        {
            lock (_active)
            {
                return _active.TryGetValue(code, out var snapshot) &&
                    snapshot.AssigneeId == expectedAssigneeId &&
                    (expectedAssigneeId <= 0 || HasAssignedName(snapshot.AssigneeName));
            }
        }, cancellationToken);

    private async Task SyncUntilAsync(Func<bool> changeObserved, CancellationToken cancellationToken)
    {
        if (changeObserved()) return;
        foreach (var delay in new[] { 0, 500, 1500 })
        {
            if (delay > 0) await Task.Delay(delay, cancellationToken);
            await _syncLock.WaitAsync(cancellationToken);
            try
            {
                var includeHistory = _forceHistoryNext;
                _forceHistoryNext = false;
                await PollOnceAsync(includeHistory, cancellationToken);
            }
            finally { _syncLock.Release(); }
            if (changeObserved()) return;
        }
    }

    private async Task PollOnceAsync(bool forceHistoryUpfront, CancellationToken cancellationToken)
    {
        var historyDue = forceHistoryUpfront ||
            _lastHistoryFetch == DateTimeOffset.MinValue ||
            (DateTimeOffset.UtcNow - _lastHistoryFetch) >= TimeSpan.FromSeconds(Math.Max(10, settings.HistoryIntervalSeconds));

        var rawApiTickets = await client.GetTicketsAsync(includeHistory: historyDue, cancellationToken);
        var currentUser = await client.GetCurrentUserAsync(cancellationToken);
        if (currentUser is not null && currentUser.UserId > 0 && !string.IsNullOrWhiteSpace(currentUser.UserName))
            _knownStaffNames[currentUser.UserId] = currentUser.UserName;

        foreach (var item in rawApiTickets)
        {
            if (item.AssigneeId is not null and not 0 && HasAssignedName(item.AssigneeName))
                _knownStaffNames[item.AssigneeId.Value] = item.AssigneeName!;
        }

        var now = DateTimeOffset.UtcNow;
        var apiTickets = new List<TicketSnapshot>(rawApiTickets.Count);
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var item in rawApiTickets)
            {
                lock (_active)
                {
                    if (_terminalTombstones.TryGetValue(item.Code, out var tombstoneTime))
                    {
                        if (now - tombstoneTime < TimeSpan.FromMinutes(10))
                        {
                            continue;
                        }
                        _terminalTombstones.Remove(item.Code);
                    }
                }
                var ticket = item;
                if (currentUser is not null && ticket.AssigneeId == currentUser.UserId &&
                    !HasAssignedName(ticket.AssigneeName))
                {
                    ticket = ticket with { AssigneeName = currentUser.UserName };
                }
                else if (ticket.AssigneeId is not null and not 0 && !HasAssignedName(ticket.AssigneeName) &&
                    _knownStaffNames.TryGetValue(ticket.AssigneeId.Value, out var resolvedStaffName))
                {
                    ticket = ticket with { AssigneeName = resolvedStaffName };
                }

                if (_recentStatusMutations.TryGetValue(ticket.Code, out var statusMutation))
                {
                    if (ticket.Status == statusMutation.Status)
                    {
                        _recentStatusMutations.Remove(ticket.Code);
                    }
                    else if (now - statusMutation.Timestamp < TimeSpan.FromSeconds(60))
                    {
                        if (ticket.Status != statusMutation.Status)
                        {
                            ticket = ticket with
                            {
                                Status = statusMutation.Status,
                                IsTerminal = statusMutation.Status.IsTerminal(settings.UnprocessedIsTerminal)
                            };
                        }
                    }
                    else
                    {
                        _recentStatusMutations.Remove(ticket.Code);
                    }
                }
                if (_recentAssignmentMutations.TryGetValue(ticket.Code, out var assignMutation))
                {
                    if (ticket.AssigneeId == assignMutation.AssigneeId)
                    {
                        if (HasAssignedName(ticket.AssigneeName))
                        {
                            _knownStaffNames[ticket.AssigneeId.Value] = ticket.AssigneeName!;
                            _recentAssignmentMutations.Remove(ticket.Code);
                        }
                    }
                    else if (now - assignMutation.Timestamp < TimeSpan.FromSeconds(60))
                    {
                        var resolvedAssignee = assignMutation.AssigneeName;
                        if (!HasAssignedName(resolvedAssignee) && _knownStaffNames.TryGetValue(assignMutation.AssigneeId, out var cachedAssignee))
                            resolvedAssignee = cachedAssignee;

                        if (HasAssignedName(resolvedAssignee))
                        {
                            ticket = ticket with
                            {
                                AssigneeId = assignMutation.AssigneeId,
                                AssigneeName = resolvedAssignee
                            };
                        }
                    }
                    else
                    {
                        _recentAssignmentMutations.Remove(ticket.Code);
                    }
                }
                apiTickets.Add(ticket);
            }
        }
        finally { _stateLock.Release(); }

        if (historyDue)
        {
            _lastHistoryFetch = DateTimeOffset.UtcNow;
            foreach (var item in apiTickets.Where(x => x.Status == TicketStatus.Closed))
            {
                if (_active.TryGetValue(item.Code, out var existingActive))
                {
                    _closedCache[item.Code] = existingActive with
                    {
                        Status = item.Status,
                        UpdatedAt = item.UpdatedAt ?? item.ClosedAt ?? existingActive.UpdatedAt,
                        ClosedAt = item.ClosedAt ?? item.UpdatedAt ?? existingActive.UpdatedAt,
                        ClosedByName = item.ClosedByName ?? item.UpdatedBy ?? existingActive.ClosedByName,
                        ClosedByUserId = item.ClosedByUserId ?? existingActive.ClosedByUserId,
                        AssigneeId = (item.AssigneeId is not null and not 0) ? item.AssigneeId : existingActive.AssigneeId,
                        AssigneeName = (!string.IsNullOrWhiteSpace(item.AssigneeName) && item.AssigneeName.Trim() != "---" && item.AssigneeName.Trim() != "Chưa nhận")
                            ? item.AssigneeName : existingActive.AssigneeName,
                        CreatedAt = existingActive.CreatedAt ?? item.CreatedAt,
                        DepartmentId = item.DepartmentId ?? existingActive.DepartmentId,
                        DepartmentName = !string.IsNullOrWhiteSpace(item.DepartmentName) ? item.DepartmentName : existingActive.DepartmentName,
                        Title = !string.IsNullOrWhiteSpace(existingActive.Title) ? existingActive.Title : item.Title,
                        LatestEmail = TicketChangeDetector.SelectEmail(item.LatestEmail, existingActive.LatestEmail),
                        IsTerminal = true
                    };
                }
                else
                {
                    _closedCache[item.Code] = item;
                }
            }
        }

        var activeCodes = new HashSet<string>(apiTickets.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);
        var missingMonitored = _active.Keys.Where(code => !activeCodes.Contains(code)).ToList();

        if (missingMonitored.Count > 0)
        {
            if (!historyDue)
            {
                var needHistoryProbe = missingMonitored.Any(code =>
                    !_missingMonitoredAttempts.TryGetValue(code, out var attempts) || attempts <= 2);

                if (needHistoryProbe)
                {
                    var closedTickets = await client.GetClosedTicketsAsync(cancellationToken);
                    _lastHistoryFetch = DateTimeOffset.UtcNow;
                    foreach (var item in closedTickets)
                    {
                        if (_active.TryGetValue(item.Code, out var existingActive))
                        {
                            _closedCache[item.Code] = existingActive with
                            {
                                Status = item.Status,
                                UpdatedAt = item.UpdatedAt ?? item.ClosedAt ?? existingActive.UpdatedAt,
                                ClosedAt = item.ClosedAt ?? item.UpdatedAt ?? existingActive.UpdatedAt,
                                ClosedByName = item.ClosedByName ?? item.UpdatedBy ?? existingActive.ClosedByName,
                                ClosedByUserId = item.ClosedByUserId ?? existingActive.ClosedByUserId,
                                AssigneeId = (item.AssigneeId is not null and not 0) ? item.AssigneeId : existingActive.AssigneeId,
                                AssigneeName = (!string.IsNullOrWhiteSpace(item.AssigneeName) && item.AssigneeName.Trim() != "---" && item.AssigneeName.Trim() != "Chưa nhận")
                                    ? item.AssigneeName : existingActive.AssigneeName,
                                CreatedAt = existingActive.CreatedAt ?? item.CreatedAt,
                                DepartmentId = item.DepartmentId ?? existingActive.DepartmentId,
                                DepartmentName = !string.IsNullOrWhiteSpace(item.DepartmentName) ? item.DepartmentName : existingActive.DepartmentName,
                                Title = !string.IsNullOrWhiteSpace(existingActive.Title) ? existingActive.Title : item.Title,
                                LatestEmail = TicketChangeDetector.SelectEmail(item.LatestEmail, existingActive.LatestEmail),
                                IsTerminal = true
                            };
                        }
                        else
                        {
                            _closedCache[item.Code] = item;
                        }
                    }
                }
            }

            foreach (var code in missingMonitored)
            {
                _missingMonitoredAttempts[code] = _missingMonitoredAttempts.TryGetValue(code, out var count) ? count + 1 : 1;
            }
        }

        foreach (var code in activeCodes)
        {
            _missingMonitoredAttempts.Remove(code);
            // Xóa closed cache khi ticket active lại (không phải terminal), tránh stale history ghi đè
            var activeTicket = apiTickets.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
            var isTombstoned = false;
            lock (_active) isTombstoned = _terminalTombstones.ContainsKey(code);
            if (activeTicket is not null && !activeTicket.Status.IsTerminal(settings.UnprocessedIsTerminal) && !isTombstoned)
                _closedCache.Remove(code);
        }

        // Closed history is only relevant when it closes a ticket already being monitored.
        var tickets = new List<TicketSnapshot>();
        foreach (var item in apiTickets)
        {
            if (!item.Status.IsTerminal(settings.UnprocessedIsTerminal))
            {
                tickets.Add(item);
            }
            else if (_active.TryGetValue(item.Code, out var existingActive))
            {
                var closedTicket = existingActive with
                {
                    Status = item.Status,
                    UpdatedAt = item.UpdatedAt ?? item.ClosedAt ?? existingActive.UpdatedAt,
                    ClosedAt = item.ClosedAt ?? item.UpdatedAt ?? existingActive.UpdatedAt,
                    ClosedByName = item.ClosedByName ?? item.UpdatedBy ?? existingActive.ClosedByName,
                    ClosedByUserId = item.ClosedByUserId ?? existingActive.ClosedByUserId,
                    AssigneeId = (item.AssigneeId is not null and not 0) ? item.AssigneeId : existingActive.AssigneeId,
                    AssigneeName = (!string.IsNullOrWhiteSpace(item.AssigneeName) && item.AssigneeName.Trim() != "---" && item.AssigneeName.Trim() != "Chưa nhận")
                        ? item.AssigneeName : existingActive.AssigneeName,
                    CreatedAt = existingActive.CreatedAt ?? item.CreatedAt,
                    DepartmentId = item.DepartmentId ?? existingActive.DepartmentId,
                    DepartmentName = !string.IsNullOrWhiteSpace(item.DepartmentName) ? item.DepartmentName : existingActive.DepartmentName,
                    Title = !string.IsNullOrWhiteSpace(existingActive.Title) ? existingActive.Title : item.Title,
                    LatestEmail = TicketChangeDetector.SelectEmail(item.LatestEmail, existingActive.LatestEmail),
                    IsTerminal = true
                };
                tickets.Add(closedTicket);
            }
        }

        var evictedMissing = new List<string>();
        foreach (var activeCode in _active.Keys.ToList())
        {
            if (tickets.Any(x => string.Equals(x.Code, activeCode, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (_closedCache.TryGetValue(activeCode, out var closedSnapshot))
            {
                if (_active.TryGetValue(activeCode, out var existingActive))
                {
                    var closedTicket = existingActive with
                    {
                        Status = TicketStatus.Closed,
                        UpdatedAt = closedSnapshot.UpdatedAt ?? closedSnapshot.ClosedAt ?? existingActive.UpdatedAt,
                        ClosedAt = closedSnapshot.ClosedAt ?? closedSnapshot.UpdatedAt ?? existingActive.UpdatedAt,
                        ClosedByName = closedSnapshot.ClosedByName ?? existingActive.ClosedByName,
                        ClosedByUserId = closedSnapshot.ClosedByUserId ?? existingActive.ClosedByUserId,
                        AssigneeId = (closedSnapshot.AssigneeId is not null and not 0) ? closedSnapshot.AssigneeId : existingActive.AssigneeId,
                        AssigneeName = (!string.IsNullOrWhiteSpace(closedSnapshot.AssigneeName) && closedSnapshot.AssigneeName.Trim() != "---" && closedSnapshot.AssigneeName.Trim() != "Chưa nhận")
                            ? closedSnapshot.AssigneeName : existingActive.AssigneeName,
                        CreatedAt = existingActive.CreatedAt ?? closedSnapshot.CreatedAt,
                        DepartmentId = closedSnapshot.DepartmentId ?? existingActive.DepartmentId,
                        DepartmentName = !string.IsNullOrWhiteSpace(closedSnapshot.DepartmentName) ? closedSnapshot.DepartmentName : existingActive.DepartmentName,
                        Title = !string.IsNullOrWhiteSpace(existingActive.Title) ? existingActive.Title : closedSnapshot.Title,
                        LatestEmail = TicketChangeDetector.SelectEmail(closedSnapshot.LatestEmail, existingActive.LatestEmail),
                        IsTerminal = true
                    };
                    tickets.Add(closedTicket);
                }
                else
                {
                    tickets.Add(closedSnapshot);
                }
            }
            else if (_missingMonitoredAttempts.TryGetValue(activeCode, out var attempts) &&
                     _active.TryGetValue(activeCode, out var existingTracked) &&
                     (attempts == 2 || (attempts > 2 && attempts % 15 == 0)))
            {
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    probeCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
                    var history = existingTracked.Status != TicketStatus.Completed
                        ? await client.GetLatestStatusHistoryAsync(activeCode, TicketStatus.Closed, probeCts.Token)
                        : null;
                    if (history?.OccurredAt is not null)
                    {
                        var resolvedStatus = history.Status != TicketStatus.New ? history.Status : TicketStatus.Closed;
                        var isTerminal = resolvedStatus.IsTerminal(settings.UnprocessedIsTerminal);
                        var fallbackClosed = existingTracked with
                        {
                            Status = resolvedStatus,
                            UpdatedAt = history.OccurredAt,
                            ClosedAt = resolvedStatus == TicketStatus.Closed ? history.OccurredAt : existingTracked.ClosedAt,
                            ClosedByName = history.Actor,
                            IsTerminal = isTerminal
                        };
                        tickets.Add(fallbackClosed);
                        if (isTerminal) _closedCache[activeCode] = fallbackClosed;
                        if (resolvedStatus == TicketStatus.Completed)
                        {
                            _missingMonitoredAttempts[activeCode] = 0;
                        }
                    }
                    else
                    {
                        var probe = await client.ProbeMissingTicketAsync(activeCode, probeCts.Token);
                        if (probe is not null)
                        {
                            if (!probe.Exists)
                            {
                                evictedMissing.Add(activeCode);
                            }
                            else if (probe.Status is TicketStatus probedStatus &&
                                     probedStatus.IsTerminal(settings.UnprocessedIsTerminal))
                            {
                                var terminalAt = probe.UpdatedAt ?? existingTracked.UpdatedAt ?? DateTimeOffset.UtcNow;
                                var fallbackTerminal = existingTracked with
                                {
                                    Status = probedStatus,
                                    UpdatedAt = terminalAt,
                                    ClosedAt = probedStatus == TicketStatus.Closed ? terminalAt : existingTracked.ClosedAt,
                                    IsTerminal = true
                                };
                                tickets.Add(fallbackTerminal);
                                if (probedStatus == TicketStatus.Closed) _closedCache[activeCode] = fallbackTerminal;
                            }
                            else if ((probe.Status == TicketStatus.Completed || existingTracked.Status == TicketStatus.Completed) &&
                                     (probe.UpdatedAt ?? existingTracked.UpdatedAt) is DateTimeOffset completedAt &&
                                     DateTimeOffset.UtcNow - completedAt > TimeSpan.FromHours(12))
                            {
                                evictedMissing.Add(activeCode);
                            }
                            else if (!string.IsNullOrWhiteSpace(probe.DepartmentName) &&
                                     !TicketNotificationFilter.IsTargetDepartment(probe.DepartmentName))
                            {
                                evictedMissing.Add(activeCode);
                            }
                        }
                    }
                }
                catch
                {
                    // API lỗi hoặc timeout → KHÔNG tạo synthetic Closed, giữ ticket trong _active
                    // Sẽ retry ở poll kế tiếp
                }
            }
        }

        if (evictedMissing.Count > 0)
        {
            var evictedAt = DateTimeOffset.UtcNow;
            foreach (var code in evictedMissing)
            {
                lock (_active)
                {
                    _active.Remove(code);
                    _latestSnapshots.Remove(code);
                    _terminalTombstones[code] = evictedAt;
                }
                _missingMonitoredAttempts.Remove(code);
                await store.MarkTerminalAsync(code, evictedAt, cancellationToken);
            }
        }

        // 1. Immediately sync UI snapshot view and emit summary for real-time dashboard update
        lock (_active)
        {
            _latestSnapshots.Clear();
            foreach (var kvp in _active)
                _latestSnapshots[kvp.Key] = kvp.Value;

            foreach (var ticket in tickets)
            {
                if (ticket.Status.IsTerminal(settings.UnprocessedIsTerminal))
                {
                    _latestSnapshots.Remove(ticket.Code);
                }
                else
                {
                    _active.TryGetValue(ticket.Code, out var previous);
                    _latestSnapshots[ticket.Code] = previous is not null
                        ? TicketChangeDetector.PreserveKnownValues(ticket, previous)
                        : ticket;
                }
            }
        }

        IReadOnlyList<TicketSnapshot> personal = currentUser is null
            ? []
            : tickets.Where(x => x.AssigneeId == currentUser.UserId).ToList();
        var vietnamToday = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).Date;
        var currentUserName = NormalizeUserName(currentUser?.UserName);
        var personalClosedToday = currentUser is null ? 0 : _closedCache.Values
            .Where(x => IsPersonalClosedToday(x, currentUser, currentUserName, vietnamToday))
            .Select(x => x.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var evalNow = DateTimeOffset.UtcNow;
        var personalReports = personal
            .Where(x => !x.Status.IsTerminal(settings.UnprocessedIsTerminal))
            .Select(x => SlaComplianceAnalyzer.Evaluate(x, evalNow, settings.UnprocessedIsTerminal))
            .ToList();
        SummaryChanged?.Invoke(new DashboardSummary(
            tickets.Count,
            tickets.Count(x => (x.Status is TicketStatus.New or TicketStatus.Assigned) &&
                (x.AssigneeId is null or 0) && (string.IsNullOrWhiteSpace(x.AssigneeName) || x.AssigneeName.Trim() == "---")),
            tickets.Count(x => x.Status == TicketStatus.Assigned),
            tickets.Count(x => x.Status == TicketStatus.InProgress),
            tickets.Count(x => x.Status == TicketStatus.Paused),
            tickets.Count(x => x.Status == TicketStatus.Completed),
            tickets.Count(x => x.Status == TicketStatus.Closed),
            personalReports.Count(r => r.Severity == SlaIssueSeverity.Warning),
            personalReports.Count(r => r.Severity == SlaIssueSeverity.Violated),
            currentUser,
            personal.Count(x => x.Status == TicketStatus.Assigned),
            personal.Count(x => x.Status == TicketStatus.InProgress),
            personal.Count(x => x.Status == TicketStatus.Paused),
            personalClosedToday,
            personalReports.Count(r => r.MissingFields.Count > 0)));

        // 2. Enrich notification events, then persist state changes.
        Dictionary<string, TicketSnapshot> previousSnapshots;
        IReadOnlyList<TicketEvent> criticalEvents;
        List<TicketEvent> criticalList;
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            lock (_active)
            {
                previousSnapshots = new Dictionary<string, TicketSnapshot>(_active,
                    StringComparer.OrdinalIgnoreCase);
            }
            for (var i = 0; i < tickets.Count; i++)
            {
                var ticket = tickets[i];
                if (!previousSnapshots.TryGetValue(ticket.Code, out var previous)) continue;
                var keepResponseReminder = ticket.Status == TicketStatus.InProgress;
                tickets[i] = TicketChangeDetector.PreserveKnownValues(ticket, previous) with
                {
                    ResponseReminderEmailId = keepResponseReminder
                        ? ticket.ResponseReminderEmailId ?? previous.ResponseReminderEmailId
                        : null,
                    ResponseReminderSince = keepResponseReminder
                        ? ticket.ResponseReminderSince ?? previous.ResponseReminderSince
                        : null,
                    ResponseReminderBucket = keepResponseReminder
                        ? ticket.ResponseReminderBucket ?? previous.ResponseReminderBucket
                        : null
                };
            }
            criticalList = detector.DetectCritical(previousSnapshots, tickets, settings).ToList();
            foreach (var claim in criticalList.Where(item => item.EventType == TicketEventType.AssignmentChanged &&
                         item.PreviousAssigneeId is null or 0 && item.Snapshot.AssigneeId is not null and not 0))
            {
                _recentClaims[claim.TicketCode] = now;
            }
            criticalList.RemoveAll(item => item.EventType == TicketEventType.StatusChanged &&
                item.CurrentStatus == TicketStatus.Paused &&
                _recentClaims.TryGetValue(item.TicketCode, out var claimTime) &&
                now - claimTime < ClaimStatusCoalescingWindow);
            foreach (var expiredClaim in _recentClaims.Where(item => now - item.Value >= ClaimStatusCoalescingWindow)
                         .Select(item => item.Key).ToList())
            {
                _recentClaims.Remove(expiredClaim);
            }
        }
        finally { _stateLock.Release(); }

        var resolveTasks = criticalList.Select(async evt =>
        {
            var isResponseTransition = evt.EventType == TicketEventType.StatusChanged &&
                evt.PreviousStatus == TicketStatus.Paused &&
                evt.CurrentStatus == TicketStatus.InProgress;
            var shouldResolve = evt.EventType == TicketEventType.Created ||
                isResponseTransition ||
                evt.LatestEmail is not null ||
                evt.Snapshot.LatestEmail is not null;
            if (!shouldResolve)
                return (Event: evt, IsResponseTransition: false, Enriched: (LatestEmail?)null);
            try
            {
                var enriched = await TicketChangeDetector.ResolveLatestEmailForNotificationAsync(client, evt.TicketCode,
                    cancellationToken, isResponseTransition, evt.LatestEmail, evt.Snapshot.LatestEmail);
                return (Event: evt, IsResponseTransition: isResponseTransition, Enriched: enriched);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch when (evt.EventType != TicketEventType.Created)
            {
                return (Event: evt, IsResponseTransition: isResponseTransition, Enriched: evt.LatestEmail ?? evt.Snapshot.LatestEmail);
            }
        }).ToList();

        var resolvedResults = await Task.WhenAll(resolveTasks);

        for (var i = 0; i < criticalList.Count; i++)
        {
            var (evt, isResponseTransition, enriched) = resolvedResults[i];
            if (enriched is not null)
            {
                var previousEmail = previousSnapshots.GetValueOrDefault(evt.TicketCode)?.LatestEmail;
                var isNewResponse = isResponseTransition && TicketChangeDetector.IsNewEmail(previousEmail, enriched);
                criticalList[i] = evt with
                {
                    Reason = isNewResponse
                        ? "Tự động mở lại do có phản hồi mới"
                        : evt.Reason,
                    LatestEmail = enriched,
                    Snapshot = evt.Snapshot with
                    {
                        LatestEmail = enriched,
                        ResponseReminderEmailId = isNewResponse ? enriched.Id : evt.Snapshot.ResponseReminderEmailId,
                        ResponseReminderSince = isNewResponse ? (enriched.SentAt ?? evt.DetectedAt) : evt.Snapshot.ResponseReminderSince
                    }
                };
                var matchingTicketIdx = tickets.FindIndex(t => string.Equals(t.Code, evt.TicketCode, StringComparison.OrdinalIgnoreCase));
                if (matchingTicketIdx >= 0)
                {
                    tickets[matchingTicketIdx] = tickets[matchingTicketIdx] with
                    {
                        LatestEmail = enriched,
                        ResponseReminderEmailId = isNewResponse ? enriched.Id : tickets[matchingTicketIdx].ResponseReminderEmailId,
                        ResponseReminderSince = isNewResponse ? (enriched.SentAt ?? evt.DetectedAt) : tickets[matchingTicketIdx].ResponseReminderSince
                    };
                }
            }
        }

        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            criticalEvents = criticalList;
            foreach (var group in criticalEvents.GroupBy(item => item.TicketCode,
                         StringComparer.OrdinalIgnoreCase))
            {
                var snapshot = tickets.LastOrDefault(item => string.Equals(item.Code, group.Key,
                    StringComparison.OrdinalIgnoreCase)) ?? group.First().Snapshot;
                var entries = group.Select(item =>
                    (item, FormatIfNotifiable(item,
                        previousSnapshots.GetValueOrDefault(item.TicketCode))))
                    .ToList();
                await store.SaveSnapshotAndEventsAsync(snapshot, entries, cancellationToken);
                UpdateTrackedSnapshot(snapshot);
            }
            if (criticalEvents.Count > 0) sender.Signal();

            var criticalCodes = criticalEvents.Select(item => item.TicketCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nonCritical = tickets.Where(item => !criticalCodes.Contains(item.Code)).ToList();
            if (nonCritical.Count > 0)
            {
                await store.SaveSnapshotsAsync(nonCritical, cancellationToken);
                foreach (var snapshot in nonCritical)
                {
                    UpdateTrackedSnapshot(snapshot);
                }
            }
        }
        finally { _stateLock.Release(); }

        var events = await detector.DetectSupplementalAsync(previousSnapshots, tickets, client, settings, cancellationToken);
        var ihubBase = new Uri(settings.FtmsUrl).GetLeftPart(UriPartial.Authority) + "/ihub";
        foreach (var item in events)
        {
            if (await store.EventExistsAsync(item.EventKey, cancellationToken)) continue;

            // Durable one-shot guard: "TICKET MỚI" chỉ gửi đúng 1 lần cho mỗi ticket
            if (item.EventType == TicketEventType.Created &&
                await store.HasNotificationAsync(item.TicketCode, "Created", "", cancellationToken))
                continue;

            // Durable guard cho reminder: mỗi milestone chỉ gửi 1 lần
            string? ledgerType = null;
            string? ledgerDisc = null;
            if (item.EventType == TicketEventType.UnassignedReminder)
            {
                var minuteMatch = System.Text.RegularExpressions.Regex.Match(item.Reason, @"(\d+) phút");
                ledgerType = "UnassignedReminder";
                ledgerDisc = minuteMatch.Success ? $"unassigned-{int.Parse(minuteMatch.Groups[1].Value) / 5}" : "";
                if (await store.HasNotificationAsync(item.TicketCode, ledgerType, ledgerDisc, cancellationToken))
                    continue;
            }
            else if (item.EventType == TicketEventType.ResponseReminder)
            {
                var minuteMatch = System.Text.RegularExpressions.Regex.Match(item.Reason, @"(\d+) phút");
                var emailId = !string.IsNullOrWhiteSpace(item.Snapshot.ResponseReminderEmailId)
                    ? item.Snapshot.ResponseReminderEmailId
                    : item.LatestEmail?.Id;
                ledgerType = "ResponseReminder";
                ledgerDisc = minuteMatch.Success
                    ? (!string.IsNullOrWhiteSpace(emailId)
                        ? $"response-{emailId}-{int.Parse(minuteMatch.Groups[1].Value) / 5}"
                        : $"response-{int.Parse(minuteMatch.Groups[1].Value) / 5}")
                    : "";
                if (await store.HasNotificationAsync(item.TicketCode, ledgerType, ledgerDisc, cancellationToken))
                    continue;
            }

            _active.TryGetValue(item.TicketCode, out var previous);
            var message = TicketNotificationFilter.ShouldNotify(item, previous)
                ? NotificationFormatter.Format(item, ihubBase)
                : null;
            await store.SaveEventAndEnqueueNotificationAsync(item, message, cancellationToken);
            if (!string.IsNullOrWhiteSpace(message)) sender.Signal();

            // Ghi vào ledger sau khi enqueue thành công
            if (item.EventType == TicketEventType.Created)
                await store.RecordNotificationAsync(item.TicketCode, "Created", "", cancellationToken);
            else if (ledgerType is not null && ledgerDisc is not null)
                await store.RecordNotificationAsync(item.TicketCode, ledgerType, ledgerDisc, cancellationToken);
        }

        // 3. Merge supplemental email/reminder state into the tracked snapshots.
        var snapshotsToSave = new List<TicketSnapshot>(tickets.Count);
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var item in tickets)
            {
                TicketSnapshot currentTracked;
                lock (_active)
                {
                    if (!_active.TryGetValue(item.Code, out var act))
                        act = item;
                    currentTracked = act;
                }

                var eventEmail = events.LastOrDefault(x => string.Equals(x.TicketCode, item.Code,
                    StringComparison.OrdinalIgnoreCase))?.LatestEmail;
                var responseEvent = events.LastOrDefault(x =>
                    string.Equals(x.TicketCode, item.Code, StringComparison.OrdinalIgnoreCase) &&
                    x.EventType == TicketEventType.EmailReceived &&
                    currentTracked.Status == TicketStatus.InProgress);
                var keepResponseReminder = currentTracked.Status == TicketStatus.InProgress;
                var unassignedReminderEvent = events.LastOrDefault(x =>
                    string.Equals(x.TicketCode, item.Code, StringComparison.OrdinalIgnoreCase) &&
                    x.EventType == TicketEventType.UnassignedReminder);
                var responseReminderEvent = events.LastOrDefault(x =>
                    string.Equals(x.TicketCode, item.Code, StringComparison.OrdinalIgnoreCase) &&
                    x.EventType == TicketEventType.ResponseReminder);
                var snapshot = currentTracked with
                {
                    LatestEmail = eventEmail ??
                        (currentTracked.LatestEmail.IsExcluded() == true ? null : currentTracked.LatestEmail),
                    ResponseReminderEmailId = keepResponseReminder
                        ? responseEvent?.LatestEmail?.Id ?? currentTracked.ResponseReminderEmailId
                        : null,
                    ResponseReminderSince = keepResponseReminder
                        ? responseEvent?.LatestEmail?.SentAt ?? responseEvent?.DetectedAt ??
                          currentTracked.ResponseReminderSince
                        : null,
                    UnassignedReminderBucket = unassignedReminderEvent?.Snapshot.UnassignedReminderBucket ?? currentTracked.UnassignedReminderBucket,
                    ResponseReminderBucket = keepResponseReminder
                        ? responseReminderEvent?.Snapshot.ResponseReminderBucket ?? currentTracked.ResponseReminderBucket
                        : null,
                    IsTerminal = currentTracked.Status.IsTerminal(settings.UnprocessedIsTerminal)
                };
                snapshotsToSave.Add(snapshot);
                UpdateTrackedSnapshot(snapshot);
            }
            await store.SaveSnapshotsAsync(snapshotsToSave, cancellationToken);
        }
        finally { _stateLock.Release(); }

        await CheckAndRunDailyCleanupAsync(cancellationToken);
        StatusChanged?.Invoke($"Đồng bộ {tickets.Count} ticket, đang theo dõi {_active.Count}");
    }

    private async Task CheckAndRunDailyCleanupAsync(CancellationToken cancellationToken)
    {
        var vietnamNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var currentDay = vietnamNow.Year * 1000 + vietnamNow.DayOfYear;
        if (_lastCleanupDay == currentDay) return;

        try
        {
            await store.CleanupAsync(settings.TerminalRetentionDays, cancellationToken);
            _lastCleanupDay = currentDay;
            _lastCleanupTime = vietnamNow;

            var cutoff = vietnamNow.Date.AddDays(-1);
            var expired = _closedCache.Where(kvp => kvp.Value.ClosedAt is not null &&
                kvp.Value.ClosedAt.Value.ToOffset(TimeSpan.FromHours(7)).Date < cutoff)
                .Select(kvp => kvp.Key).ToList();
            foreach (var key in expired) _closedCache.Remove(key);

            DailyCleanupCompleted?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Lỗi dọn dẹp hàng ngày: {ex.Message}");
        }
    }

    private static bool HasAssignedName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != "---" &&
        !value.Trim().Equals("Chưa nhận", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeUserName(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) || normalized == "---"
            ? null
            : normalized.ToUpperInvariant();
    }

}
