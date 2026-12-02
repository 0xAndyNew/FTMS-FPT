using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FTMS.Domain;

namespace FTMS.Application;

public sealed class TicketChangeDetector
{
    public IReadOnlyList<TicketEvent> DetectCritical(
        IReadOnlyDictionary<string, TicketSnapshot> previous,
        IReadOnlyList<TicketSnapshot> current,
        AppSettings settings)
    {
        var events = new List<TicketEvent>();
        foreach (var snapshot in current)
        {
            previous.TryGetValue(snapshot.Code, out var old);
            var effectiveSnapshot = PreserveKnownValues(snapshot, old);

            if (old is null)
            {
                if (snapshot.Status.IsTerminal(settings.UnprocessedIsTerminal) ||
                    (!IsCreatedToday(snapshot) && snapshot.Status is TicketStatus.InProgress or TicketStatus.Paused)) continue;
                var email = effectiveSnapshot.LatestEmail.IsExcluded() ? null : effectiveSnapshot.LatestEmail;
                events.Add(Create(effectiveSnapshot with { LatestEmail = email }, TicketEventType.Created, null,
                    "Phát hiện ticket mới", email));
                continue;
            }

            var statusChanged = old.Status != effectiveSnapshot.Status;
            var assignmentChanged = old.AssigneeId != effectiveSnapshot.AssigneeId ||
                old.DepartmentId != effectiveSnapshot.DepartmentId;
            var changedAt = effectiveSnapshot.UpdatedAt ?? DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));

            if (statusChanged && effectiveSnapshot.Status.IsTerminal(settings.UnprocessedIsTerminal))
            {
                events.Add(Create(effectiveSnapshot with { IsTerminal = true },
                    TicketEventType.Terminal, old.Status, "Trạng thái ticket đã thay đổi", effectiveSnapshot.LatestEmail,
                    changedAt.ToString("O"), effectiveSnapshot.UpdatedBy, changedAt));
                continue;
            }

            if (assignmentChanged && !effectiveSnapshot.Status.IsTerminal(settings.UnprocessedIsTerminal))
            {
                var discriminator = $"{old.AssigneeId}>{effectiveSnapshot.AssigneeId}|" +
                    $"{old.DepartmentId}>{effectiveSnapshot.DepartmentId}|{old.Status}>{effectiveSnapshot.Status}|{changedAt:O}";
                events.Add(Create(effectiveSnapshot, TicketEventType.AssignmentChanged,
                    old.Status, "Người xử lý hoặc phòng ban đã thay đổi", effectiveSnapshot.LatestEmail, discriminator,
                    effectiveSnapshot.UpdatedBy, changedAt, old.AssigneeId, old.AssigneeName,
                    old.DepartmentId, old.DepartmentName));
                continue;
            }

            if (statusChanged)
            {
                events.Add(Create(effectiveSnapshot, TicketEventType.StatusChanged,
                    old.Status, "Trạng thái ticket đã thay đổi", effectiveSnapshot.LatestEmail, changedAt.ToString("O"),
                    effectiveSnapshot.UpdatedBy, changedAt));
            }
        }
        return events;
    }

    public async Task<IReadOnlyList<TicketEvent>> DetectAsync(
        IReadOnlyDictionary<string, TicketSnapshot> previous,
        IReadOnlyList<TicketSnapshot> current, IFtmsClient client, AppSettings settings,
        CancellationToken cancellationToken)
    {
        var criticalEvents = DetectCritical(previous, current, settings);
        var result = new List<TicketEvent>(criticalEvents);
        var enrichedCurrent = current.ToList();
        var tasks = result.Select(async evt =>
        {
            if (evt.EventType is not (TicketEventType.Created or TicketEventType.StatusChanged or TicketEventType.Terminal or TicketEventType.AssignmentChanged))
                return (Event: evt, IsResponseTransition: false, Enriched: (LatestEmail?)null);

            var isResponseTransition = evt.EventType == TicketEventType.StatusChanged &&
                evt.PreviousStatus == TicketStatus.Paused &&
                evt.CurrentStatus == TicketStatus.InProgress;
            var enriched = await ResolveLatestEmailForNotificationAsync(client, evt.TicketCode, cancellationToken,
                isResponseTransition, evt.LatestEmail, evt.Snapshot.LatestEmail);
            return (Event: evt, IsResponseTransition: isResponseTransition, Enriched: enriched);
        }).ToList();

        var resolved = await Task.WhenAll(tasks);
        for (var i = 0; i < result.Count; i++)
        {
            var (evt, isResponseTransition, enriched) = resolved[i];
            if (enriched is null) continue;

            previous.TryGetValue(evt.TicketCode, out var previousSnapshot);
            var isNewResponse = isResponseTransition && IsNewEmail(previousSnapshot?.LatestEmail, enriched);
            var reason = isNewResponse
                ? "Tự động mở lại do có phản hồi mới"
                : evt.Reason;
            var enrichedSnapshot = evt.Snapshot with
            {
                LatestEmail = enriched,
                ResponseReminderEmailId = isNewResponse ? enriched.Id : evt.Snapshot.ResponseReminderEmailId,
                ResponseReminderSince = isNewResponse ? (enriched.SentAt ?? evt.DetectedAt) : evt.Snapshot.ResponseReminderSince
            };
            result[i] = evt with
            {
                Reason = reason,
                LatestEmail = enriched,
                Snapshot = enrichedSnapshot
            };
            var currentIndex = enrichedCurrent.FindIndex(item =>
                string.Equals(item.Code, evt.TicketCode, StringComparison.OrdinalIgnoreCase));
            if (currentIndex >= 0)
                enrichedCurrent[currentIndex] = enrichedCurrent[currentIndex] with
                {
                    LatestEmail = enriched,
                    ResponseReminderEmailId = isNewResponse ? enriched.Id : enrichedCurrent[currentIndex].ResponseReminderEmailId,
                    ResponseReminderSince = isNewResponse ? (enriched.SentAt ?? evt.DetectedAt) : enrichedCurrent[currentIndex].ResponseReminderSince
                };
        }
        var supplementalEvents = await DetectSupplementalAsync(previous, enrichedCurrent, client, settings, cancellationToken);
        result.AddRange(supplementalEvents);
        return result;
    }

    public async Task<IReadOnlyList<TicketEvent>> DetectSupplementalAsync(
        IReadOnlyDictionary<string, TicketSnapshot> previous,
        IReadOnlyList<TicketSnapshot> current, IFtmsClient client, AppSettings settings,
        CancellationToken cancellationToken)
    {
        var events = new List<TicketEvent>();
        foreach (var snapshot in current)
        {
            previous.TryGetValue(snapshot.Code, out var old);
            if (old is null)
            {
                if (snapshot.Status.IsTerminal(settings.UnprocessedIsTerminal) ||
                    (!IsCreatedToday(snapshot) && snapshot.Status is TicketStatus.InProgress or TicketStatus.Paused)) continue;
                var initialSlaReason = SlaReason(snapshot, settings.SlaThresholds);
                if (initialSlaReason is not null)
                {
                    var email = snapshot.LatestEmail.IsExcluded() ? null : snapshot.LatestEmail;
                    events.Add(Create(snapshot with { LatestEmail = email },
                        TicketEventType.SlaThresholdReached, null, initialSlaReason, email,
                        discriminator: snapshot.SlaType == 3 ? "overdue" : $"risk-{snapshot.SlaDeviationMinutes}"));
                }
                continue;
            }

            LatestEmail? fetchedEmail = null;
            var emailFetched = false;
            var isStateTransition = old.Status != snapshot.Status || old.AssigneeId != snapshot.AssigneeId;
            var emailIncludedInEvent = old.AssigneeId != snapshot.AssigneeId;
            async Task<LatestEmail?> LatestEmailAsync()
            {
                if (emailFetched) return fetchedEmail;
                fetchedEmail = await ResolveLatestEmailForNotificationAsync(client, snapshot.Code,
                    cancellationToken, snapshot.LatestEmail, old.LatestEmail);
                emailFetched = true;
                return fetchedEmail;
            }


            var isWaitingForReceiver = snapshot.Status is TicketStatus.New or TicketStatus.Assigned &&
                snapshot.AssigneeId is null or 0 &&
                (string.IsNullOrWhiteSpace(snapshot.AssigneeName) || snapshot.AssigneeName.Trim() == "---");
            if (isWaitingForReceiver && snapshot.CreatedAt is not null)
            {
                var unassignedMinutes = Math.Max(0, (int)(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)) - snapshot.CreatedAt.Value).TotalMinutes);
                var reminderBucket = unassignedMinutes / 5;
                if (reminderBucket >= 1 && reminderBucket <= 6 && old.UnassignedReminderBucket != reminderBucket) // Chỉ nhắc tối đa 6 mốc: 5, 10, 15, 20, 25, 30 phút
                {
                    var email = await LatestEmailAsync();
                    var enriched = snapshot with { LatestEmail = email, UnassignedReminderBucket = reminderBucket };
                    events.Add(Create(enriched, TicketEventType.UnassignedReminder, old.Status,
                        $"Ticket chưa được nhận sau {unassignedMinutes} phút", email,
                        discriminator: $"unassigned-{reminderBucket}"));
                    emailIncludedInEvent |= IsNewEmail(old.LatestEmail, email);
                }
            }

            if (snapshot.Status == TicketStatus.InProgress &&
                !string.IsNullOrWhiteSpace(old.ResponseReminderEmailId) && old.ResponseReminderSince is not null)
            {
                var responseMinutes = Math.Max(0, (int)(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)) - old.ResponseReminderSince.Value).TotalMinutes);
                var responseBucket = responseMinutes / 5;
                if (responseBucket >= 1 && responseBucket <= 6 && old.ResponseReminderBucket != responseBucket) // Chỉ nhắc tối đa 6 mốc: 5, 10, 15, 20, 25, 30 phút
                {
                    var email = await LatestEmailAsync();
                    var enriched = snapshot with
                    {
                        LatestEmail = email,
                        ResponseReminderEmailId = old.ResponseReminderEmailId,
                        ResponseReminderSince = old.ResponseReminderSince,
                        ResponseReminderBucket = responseBucket
                    };
                    events.Add(Create(enriched, TicketEventType.ResponseReminder, old.Status,
                        $"Ticket đã có phản hồi mới {responseMinutes} phút", email,
                        discriminator: $"response-{old.ResponseReminderEmailId}-{responseBucket}"));
                    emailIncludedInEvent |= IsNewEmail(old.LatestEmail, email);
                }
            }

            var isSlaActive = !snapshot.Status.IsTerminal(settings.UnprocessedIsTerminal) &&
                              snapshot.Status is not (TicketStatus.Paused or TicketStatus.Completed);

            var crossedThreshold = isSlaActive && snapshot.SlaType == 2 && snapshot.SlaDeviationMinutes is > 0
                ? settings.SlaThresholds.Where(threshold => snapshot.SlaDeviationMinutes <= threshold &&
                    (old.SlaType != 2 || old.SlaDeviationMinutes is null || old.SlaDeviationMinutes > threshold))
                    .OrderBy(threshold => threshold)
                    .FirstOrDefault()
                : 0;
            if (crossedThreshold > 0)
            {
                var email = SelectEmail(await FetchLatestEmailAsync(client, snapshot.Code, cancellationToken),
                    snapshot.LatestEmail, old.LatestEmail);
                var enriched = snapshot with { LatestEmail = email };
                events.Add(Create(enriched, TicketEventType.SlaThresholdReached, old.Status,
                    $"Sắp vi phạm SLA: còn {snapshot.SlaDeviationMinutes} phút", enriched.LatestEmail,
                    discriminator: $"risk-{crossedThreshold}"));
            }

            if (isSlaActive && snapshot.SlaType == 3 && old.SlaType != 3)
            {
                var email = SelectEmail(await FetchLatestEmailAsync(client, snapshot.Code, cancellationToken),
                    snapshot.LatestEmail, old.LatestEmail);
                var enriched = snapshot with { LatestEmail = email };
                events.Add(Create(enriched, TicketEventType.SlaThresholdReached, old.Status, "Đã vi phạm SLA",
                    enriched.LatestEmail, "overdue"));
            }

            if (!snapshot.Status.IsTerminal(settings.UnprocessedIsTerminal) && !emailIncludedInEvent)
            {
                var listHasNewEmail = IsNewEmail(old.LatestEmail, snapshot.LatestEmail);
                if (listHasNewEmail)
                {
                    var email = await LatestEmailAsync();
                    if (IsNewEmail(old.LatestEmail, email) && email is not null)
                    {
                        var enriched = snapshot with { LatestEmail = email };
                        events.Add(Create(enriched, TicketEventType.EmailReceived, old.Status,
                            "FTMS có email mới", email,
                            discriminator: email.Id ?? email.SentAt?.ToString("O") ?? string.Empty,
                            changedBy: snapshot.UpdatedBy,
                            changedAt: snapshot.UpdatedAt ?? email.SentAt ?? DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7))));
                    }
                }
            }

        }
        return events;
    }

    private static string? SlaReason(TicketSnapshot snapshot, IReadOnlyCollection<int> thresholds)
    {
        if (snapshot.Status is TicketStatus.Paused or TicketStatus.Completed) return null;
        if (snapshot.SlaType == 3) return "Đã vi phạm SLA";
        if (snapshot.SlaType != 2 || snapshot.SlaDeviationMinutes is not > 0) return null;
        var highestThreshold = thresholds.Count == 0 ? 0 : thresholds.Max();
        return snapshot.SlaDeviationMinutes <= highestThreshold
            ? $"Sắp vi phạm SLA: còn {snapshot.SlaDeviationMinutes} phút"
            : null;
    }

    public static bool IsCreatedToday(TicketSnapshot snapshot, DateTimeOffset? now = null)
    {
        var vnNow = (now ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7));
        var today = vnNow.Date;
        if (snapshot.CreatedAt is not null && snapshot.CreatedAt.Value.ToOffset(TimeSpan.FromHours(7)).Date == today)
            return true;

        var match = Regex.Match(snapshot.Code, @"^(?:RQ|CA|AL|IN|PR|CR)(\d{4})(\d{2})(\d{2})", RegexOptions.IgnoreCase);
        if (match.Success &&
            int.TryParse(match.Groups[1].Value, out var y) &&
            int.TryParse(match.Groups[2].Value, out var m) &&
            int.TryParse(match.Groups[3].Value, out var d))
        {
            try
            {
                return new DateTime(y, m, d) == today;
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    internal static bool IsNewEmail(LatestEmail? old, LatestEmail? current)
    {
        if (current is null || current.IsExcluded()) return false;
        if (old is null) return true;
        if (current.SentAt is not null && old.SentAt is not null)
        {
            if (current.SentAt > old.SentAt) return true;
            if (current.SentAt < old.SentAt) return false;
        }
        return !string.IsNullOrWhiteSpace(current.Id) && current.Id != old.Id &&
            (!long.TryParse(current.Id, out var currentId) || !long.TryParse(old.Id, out var oldId) || currentId > oldId);
    }

    internal static async Task<LatestEmail?> ResolveLatestEmailWithDeadlineAsync(IFtmsClient client,
        string code, CancellationToken cancellationToken, bool retryWhenMissing,
        params LatestEmail?[] cachedCandidates)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await ResolveLatestEmailAsync(client, code, timeout.Token, retryWhenMissing,
                true, cachedCandidates);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return SelectEmail(cachedCandidates);
        }
        catch
        {
            return SelectEmail(cachedCandidates);
        }
    }

    internal static Task<LatestEmail?> ResolveLatestEmailForNotificationAsync(IFtmsClient client,
        string code, CancellationToken cancellationToken, params LatestEmail?[] cachedCandidates) =>
        ResolveLatestEmailForNotificationAsync(client, code, cancellationToken,
            refreshEvenWhenComplete: false, cachedCandidates);

    internal static async Task<LatestEmail?> ResolveLatestEmailForNotificationAsync(IFtmsClient client,
        string code, CancellationToken cancellationToken, bool refreshEvenWhenComplete,
        params LatestEmail?[] cachedCandidates)
    {
        var cachedLatest = SelectEmail(cachedCandidates);
        if (!refreshEvenWhenComplete && IsCompleteEmail(cachedLatest)) return cachedLatest;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(refreshEvenWhenComplete ? 5 : 4));
        LatestEmail? first = null;
        Exception? firstError = null;
        try
        {
            first = await client.GetLatestEmailAsync(code, timeout.Token);
            var shouldRetry = !IsCompleteEmail(first) ||
                (refreshEvenWhenComplete && cachedLatest is not null && !IsNewEmail(cachedLatest, first));
            if (!shouldRetry) return SelectEmail(first, cachedLatest);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            firstError = ex;
        }

        try
        {
            await Task.Delay(200, timeout.Token);
            var retry = await client.GetLatestEmailAsync(code, timeout.Token);
            var resolved = SelectEmail(first, retry, cachedLatest);
            if (resolved is null || IsCompleteEmail(resolved)) return resolved;
            if (IsCompleteEmail(cachedLatest)) return cachedLatest;
            return resolved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (IsCompleteEmail(cachedLatest)) return cachedLatest;
            throw new TimeoutException($"FTMS không phản hồi email của {code}.", firstError);
        }
        catch when (IsCompleteEmail(cachedLatest))
        {
            return cachedLatest;
        }
    }

    internal static async Task<LatestEmail?> ResolveLatestEmailAsync(IFtmsClient client, string code,
        CancellationToken cancellationToken, bool retryWhenMissing = true, bool retryWhenUnchanged = false,
        params LatestEmail?[] cachedCandidates)
    {
        var cachedLatest = SelectEmail(cachedCandidates);
        var fetched = await FetchLatestEmailAsync(client, code, cancellationToken, retryWhenMissing,
            retryWhenUnchanged ? cachedLatest : null);
        return SelectEmail(fetched, cachedLatest);
    }

    private static async Task<LatestEmail?> FetchLatestEmailAsync(IFtmsClient client, string code, CancellationToken ct,
        bool retryWhenMissing = true, LatestEmail? retryWhenSameAs = null)
    {
        var first = await client.GetLatestEmailAsync(code, ct);
        var shouldRetry = !IsCompleteEmail(first) && (first is not null || retryWhenMissing) ||
            retryWhenSameAs is not null && !IsNewEmail(retryWhenSameAs, first);
        if (!shouldRetry) return first;

        await Task.Delay(300, ct);
        var retry = await client.GetLatestEmailAsync(code, ct);
        return SelectEmail(first, retry);
    }

    internal static bool IsCompleteEmail(LatestEmail? email) => email is not null &&
        !email.IsExcluded() &&
        !string.IsNullOrWhiteSpace(email.From) && email.SentAt is not null &&
        !string.IsNullOrWhiteSpace(email.Body) && !IsTruncatedPreview(email.Body);

    private static bool IsTruncatedPreview(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var trimmed = body.TrimEnd();
        if (trimmed.EndsWith("...") || trimmed.EndsWith("…") ||
            trimmed.EndsWith("&nb...", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("&nb…", StringComparison.OrdinalIgnoreCase))
            return true;
        var singleLine = System.Text.RegularExpressions.Regex.Replace(trimmed, @"\s+", " ");
        if (singleLine.Length <= 80 &&
            System.Text.RegularExpressions.Regex.IsMatch(singleLine, @"^(?:dear|hi|hello|chao|chào|xin chao|xin chào)\s+\S+(?:\s+\S+){0,5}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return true;
        return false;
    }

    public static LatestEmail? SelectEmail(params LatestEmail?[] candidates)
    {
        var valid = candidates.Where(email => email is not null && !email.IsExcluded()).Select(email => email!).ToList();
        if (valid.Count == 0) return null;

        var newest = valid
            .OrderByDescending(e => e.SentAt)
            .ThenByDescending(e => long.TryParse(e.Id, out var id) ? id : 0)
            .First();
        var fullMatchForNewest = valid
            .Where(e => !string.IsNullOrWhiteSpace(e.Body) && !IsTruncatedPreview(e.Body) &&
                (!string.IsNullOrWhiteSpace(e.Id) && !string.IsNullOrWhiteSpace(newest.Id) &&
                 string.Equals(e.Id, newest.Id, StringComparison.OrdinalIgnoreCase) ||
                 (string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(newest.Id)) &&
                 e.SentAt is not null && newest.SentAt is not null &&
                 Math.Abs((e.SentAt.Value - newest.SentAt.Value).TotalSeconds) < 60))
            .OrderByDescending(e => e.Body?.Length ?? 0)
            .FirstOrDefault();

        return fullMatchForNewest ?? newest;
    }

    internal static TicketSnapshot PreserveKnownValues(TicketSnapshot snapshot, TicketSnapshot? previous) =>
        snapshot with
        {
            LatestEmail = SelectEmail(snapshot.LatestEmail, previous?.LatestEmail),
            AssigneeId = snapshot.AssigneeId is not null and not 0
                ? snapshot.AssigneeId : previous?.AssigneeId,
            AssigneeName = HasAssignedName(snapshot.AssigneeName)
                ? snapshot.AssigneeName : previous?.AssigneeName,
            CreatedAt = previous?.CreatedAt ?? snapshot.CreatedAt,
            DepartmentId = snapshot.DepartmentId ?? previous?.DepartmentId,
            DepartmentName = !string.IsNullOrWhiteSpace(snapshot.DepartmentName)
                ? snapshot.DepartmentName : previous?.DepartmentName,
            Title = !string.IsNullOrWhiteSpace(previous?.Title) ? previous.Title : snapshot.Title,
            ContractNumber = snapshot.HasComplianceMetadata ? snapshot.ContractNumber : (snapshot.ContractNumber ?? previous?.ContractNumber),
            RequestCatalogName = snapshot.HasComplianceMetadata ? snapshot.RequestCatalogName : (snapshot.RequestCatalogName ?? previous?.RequestCatalogName),
            RequestDetailCatalogName = snapshot.HasComplianceMetadata ? snapshot.RequestDetailCatalogName : (snapshot.RequestDetailCatalogName ?? previous?.RequestDetailCatalogName),
            CustomerName = snapshot.HasComplianceMetadata ? snapshot.CustomerName : (snapshot.CustomerName ?? previous?.CustomerName),
            Source = snapshot.HasComplianceMetadata ? snapshot.Source : (snapshot.Source ?? previous?.Source),
            RequestLevel = snapshot.HasComplianceMetadata ? snapshot.RequestLevel : (snapshot.RequestLevel ?? previous?.RequestLevel),
            SlaTimeMinutes = snapshot.SlaTimeMinutes ?? previous?.SlaTimeMinutes,
            LastResponseMinutes = snapshot.HasComplianceMetadata ? snapshot.LastResponseMinutes : (snapshot.LastResponseMinutes ?? previous?.LastResponseMinutes),
            HasComplianceMetadata = snapshot.HasComplianceMetadata || (previous?.HasComplianceMetadata ?? false),
            UnassignedReminderBucket = snapshot.UnassignedReminderBucket ?? previous?.UnassignedReminderBucket,
            ResponseReminderBucket = snapshot.ResponseReminderBucket ?? previous?.ResponseReminderBucket
        };

    private static bool HasAssignedName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != "---" &&
        !value.Trim().Equals("Chưa nhận", StringComparison.OrdinalIgnoreCase);

    private static TicketEvent Create(TicketSnapshot snapshot, TicketEventType type, TicketStatus? previous,
        string reason, LatestEmail? email, string discriminator = "", string? changedBy = null, DateTimeOffset? changedAt = null,
        long? previousAssigneeId = null, string? previousAssigneeName = null,
        long? previousDepartmentId = null, string? previousDepartmentName = null, string? note = null)
    {
        var emailIdentity = type == TicketEventType.EmailReceived
            ? email?.Id ?? email?.SentAt?.ToString("O")
            : null;
        var raw = type is TicketEventType.StatusChanged or TicketEventType.Terminal
            ? $"{snapshot.Code}|{type}|{previous}|{snapshot.Status}"
            : type == TicketEventType.EmailReceived
                ? $"{snapshot.Code}|{type}|{emailIdentity}"
                : $"{snapshot.Code}|{type}|{previous}|{snapshot.Status}|{emailIdentity}|{discriminator}";
        return new TicketEvent
        {
            EventKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))),
            TicketCode = snapshot.Code, EventType = type, PreviousStatus = previous,
            CurrentStatus = snapshot.Status, DetectedAt = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)), Reason = reason,
            ChangedBy = changedBy, ChangedAt = changedAt,
            PreviousAssigneeId = previousAssigneeId, PreviousAssigneeName = previousAssigneeName,
            PreviousDepartmentId = previousDepartmentId, PreviousDepartmentName = previousDepartmentName,
            LatestEmail = email, Note = note, Snapshot = snapshot
        };
    }
}
