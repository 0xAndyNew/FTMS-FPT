using FTMS.Application;
using FTMS.Domain;
using Xunit;

namespace FTMS.Companion.Tests;

public sealed class TicketMonitorTests
{
    [Fact]
    public async Task CountsTicketsClosedTodayByLoggedInCloser()
    {
        var user = new CurrentUserIdentity(42, "closer.user", null, null);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var client = new FakeFtmsClient(user,
        [
            Closed("RQ-1", now, 42, "closer.user", assigneeId: 10),
            Closed("RQ-2", now, 99, "other.user", assigneeId: 42),
            Closed("rq-1", now, 42, "closer.user", assigneeId: 10),
            Closed("RQ-3", now.AddDays(-1), 42, "closer.user", assigneeId: 42)
        ]);
        var monitor = CreateMonitor(client);
        DashboardSummary? summary = null;
        monitor.SummaryChanged += value => summary = value;

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.PersonalClosedToday);
    }

    [Fact]
    public async Task Summary_ComputesPersonalSlaRiskViolatedAndMissingInfoOnlyForLoggedInUser()
    {
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var client = new FakeFtmsClient(user,
        [
            new TicketSnapshot
            {
                Code = "RQ-MY-WARN",
                Status = TicketStatus.InProgress,
                AssigneeId = 42,
                Title = "Warn",
                ContractNumber = "HD1",
                RequestCatalogName = "Cat1",
                RequestDetailCatalogName = "Det1",
                CustomerName = "Cust",
                Source = 2,
                RequestLevel = 1,
                DepartmentId = 86016,
                SlaType = 2,
                SlaDeviationMinutes = 4,
                HasComplianceMetadata = true
            },
            new TicketSnapshot
            {
                Code = "RQ-MY-VIOLATED-MISSING",
                Status = TicketStatus.InProgress,
                AssigneeId = 42,
                Title = "Violated",
                DepartmentId = 86016,
                SlaType = 3,
                SlaDeviationMinutes = -10,
                HasComplianceMetadata = true
            },
            new TicketSnapshot
            {
                Code = "RQ-MY-MISSING-ONLY",
                Status = TicketStatus.Paused,
                AssigneeId = 42,
                Title = "Paused missing",
                DepartmentId = 86016,
                SlaType = 4,
                HasComplianceMetadata = true
            },
            new TicketSnapshot
            {
                Code = "RQ-OTHER-VIOLATED",
                Status = TicketStatus.InProgress,
                AssigneeId = 99,
                Title = "Other user",
                SlaType = 3,
                HasComplianceMetadata = true
            }
        ]);
        var monitor = CreateMonitor(client);
        DashboardSummary? summary = null;
        monitor.SummaryChanged += value => summary = value;

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.SlaRisk);
        Assert.Equal(1, summary.SlaViolated);
        Assert.Equal(2, summary.PersonalMissingInfo);
    }

    [Fact]
    public async Task Poll_WhenMissingTicketNoLongerExistsOnFtms_EvictsFromActiveAndMarksTerminalWithoutAlert()
    {
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var ghost = new TicketSnapshot
        {
            Code = "IN202611300029",
            Status = TicketStatus.InProgress,
            AssigneeId = 42,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            SlaType = 3,
            SlaDeviationMinutes = 11
        };
        var client = new FakeFtmsClient(user, [])
        {
            ProbeHandler = (_, _) => Task.FromResult<MissingTicketProbe?>(new MissingTicketProbe(false))
        };
        var store = new MemoryStore();
        store.InitialSnapshots[ghost.Code] = ghost;
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());
        DashboardSummary? latestSummary = null;
        monitor.SummaryChanged += s => latestSummary = s;

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None); // attempts = 1
        Assert.Single(monitor.GetActiveSnapshots());

        await monitor.SyncNowAsync(CancellationToken.None); // attempts = 2 -> probes & evicts

        Assert.Empty(monitor.GetActiveSnapshots());
        Assert.Contains("IN202611300029", store.MarkedTerminalCodes);
        Assert.NotNull(latestSummary);
        Assert.Equal(0, latestSummary.SlaViolated);
        Assert.Empty(store.SavedMessages);
    }

    [Fact]
    public async Task Poll_WhenMissingTicketProbeIsIndeterminate_KeepsTicketInActive()
    {
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var active = new TicketSnapshot
        {
            Code = "IN202612010001",
            Status = TicketStatus.InProgress,
            AssigneeId = 42,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center"
        };
        var client = new FakeFtmsClient(user, [])
        {
            ProbeHandler = (_, _) => Task.FromResult<MissingTicketProbe?>(null)
        };
        var store = new MemoryStore();
        store.InitialSnapshots[active.Code] = active;
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Single(monitor.GetActiveSnapshots());
        Assert.Empty(store.MarkedTerminalCodes);
    }

    [Fact]
    public async Task Poll_WhenMissingTicketTransferredToOtherDept_EvictsFromActive()
    {
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var moved = new TicketSnapshot
        {
            Code = "IN202612010002",
            Status = TicketStatus.InProgress,
            AssigneeId = 42,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            SlaType = 2
        };
        var client = new FakeFtmsClient(user, [])
        {
            ProbeHandler = (_, _) => Task.FromResult<MissingTicketProbe?>(
                new MissingTicketProbe(true, TicketStatus.InProgress, "Phòng Hỗ Trợ Khác"))
        };
        var store = new MemoryStore();
        store.InitialSnapshots[moved.Code] = moved;
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Empty(monitor.GetActiveSnapshots());
        Assert.Contains("IN202612010002", store.MarkedTerminalCodes);
    }

    [Fact]
    public async Task FallsBackToCloserNameOnlyWhenCloserIdIsMissing()
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var client = new FakeFtmsClient(new CurrentUserIdentity(42, " Closer.User ", null, null),
        [
            Closed("RQ-1", now, null, "closer.user", assigneeId: 99),
            Closed("RQ-2", now, 99, "closer.user", assigneeId: 42)
        ]);
        var monitor = CreateMonitor(client);
        DashboardSummary? summary = null;
        monitor.SummaryChanged += value => summary = value;

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, summary?.PersonalClosedToday);
    }

    [Fact]
    public async Task GetPersonalTickets_ReturnsInProgressPausedAndClosedTodayForCurrentUser()
    {
        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(7));
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var client = new FakeFtmsClient(user,
        [
            new TicketSnapshot { Code = "RQ-ASSIGNED", Status = TicketStatus.Assigned, AssigneeId = 42, UpdatedAt = now },
            new TicketSnapshot { Code = "RQ-INPROG-1", Status = TicketStatus.InProgress, AssigneeId = 42, UpdatedAt = now.AddMinutes(-5) },
            new TicketSnapshot { Code = "RQ-INPROG-2", Status = TicketStatus.InProgress, AssigneeId = 42, UpdatedAt = now },
            new TicketSnapshot { Code = "RQ-INPROG-OTHER", Status = TicketStatus.InProgress, AssigneeId = 99, UpdatedAt = now },
            new TicketSnapshot { Code = "RQ-PAUSED-1", Status = TicketStatus.Paused, AssigneeId = 42, UpdatedAt = now },
            new TicketSnapshot { Code = "RQ-PAUSED-OTHER", Status = TicketStatus.Paused, AssigneeId = 99, UpdatedAt = now },
            Closed("RQ-CLOSED-TODAY-ID", now.AddMinutes(-10), 42, "HieuDX2", assigneeId: 42),
            Closed("RQ-CLOSED-TODAY-NAME", now, null, "hieudx2", assigneeId: 99),
            Closed("RQ-CLOSED-YESTERDAY", now.AddDays(-1), 42, "HieuDX2", assigneeId: 42),
            Closed("RQ-CLOSED-OTHER", now, 99, "OtherUser", assigneeId: 42)
        ]);
        var monitor = CreateMonitor(client);

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var lists = monitor.GetPersonalTickets(user, now);

        Assert.Equal(["RQ-ASSIGNED"], lists.Assigned.Select(t => t.Code).ToArray());
        Assert.Equal(["RQ-INPROG-2", "RQ-INPROG-1"], lists.InProgress.Select(t => t.Code).ToArray());
        Assert.Equal(["RQ-PAUSED-1"], lists.Paused.Select(t => t.Code).ToArray());
        Assert.Equal(["RQ-CLOSED-TODAY-NAME", "RQ-CLOSED-TODAY-ID"], lists.ClosedToday.Select(t => t.Code).ToArray());
    }

    [Fact]
    public async Task GetPersonalTickets_MatchesSummaryImmediatelyWhenSummaryChangedFires()
    {
        var now = new DateTimeOffset(2026, 12, 3, 9, 13, 0, TimeSpan.FromHours(7));
        var user = new CurrentUserIdentity(42, "HieuDX2", null, null);
        var client = new FakeFtmsClient(user,
        [
            new TicketSnapshot { Code = "RQ-INPROG-LIVE", Status = TicketStatus.InProgress, AssigneeId = 42, UpdatedAt = now },
            new TicketSnapshot { Code = "RQ-PAUSED-LIVE", Status = TicketStatus.Paused, AssigneeId = 42, UpdatedAt = now }
        ]);
        var monitor = CreateMonitor(client);
        PersonalTicketLists? capturedDuringSummary = null;
        DashboardSummary? capturedSummary = null;
        monitor.SummaryChanged += summary =>
        {
            capturedSummary = summary;
            capturedDuringSummary = monitor.GetPersonalTickets(user, now);
        };

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.NotNull(capturedSummary);
        Assert.NotNull(capturedDuringSummary);
        Assert.Equal(1, capturedSummary!.PersonalInProgress);
        Assert.Equal(1, capturedSummary.PersonalPaused);
        Assert.Equal(["RQ-INPROG-LIVE"], capturedDuringSummary!.InProgress.Select(t => t.Code).ToArray());
        Assert.Equal(["RQ-PAUSED-LIVE"], capturedDuringSummary.Paused.Select(t => t.Code).ToArray());
    }

    [Fact]
    public async Task RunsDailyCleanupOnlyOncePerDayAcrossMultiplePolls()
    {
        var store = new MemoryStore();
        var client = new FakeFtmsClient(null, []);
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        var cleanupCompletedFired = 0;
        monitor.DailyCleanupCompleted += () => cleanupCompletedFired++;

        await monitor.InitializeAsync(CancellationToken.None);
        Assert.Equal(1, store.CleanupCallCount);
        Assert.Equal(1, cleanupCompletedFired);

        // Multiple subsequent syncs on the same day should NOT trigger CleanupAsync again
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, store.CleanupCallCount);
        Assert.Equal(1, cleanupCompletedFired);
        Assert.True(monitor.LastCleanupDay > 0);
    }

    [Fact]
    public async Task Poll_ActiveOnly_WhenNoMissingTicketsAndIntervalNotElapsed()
    {
        var user = new CurrentUserIdentity(42, "closer.user", null, null);
        var activeTicket = new TicketSnapshot { Code = "RQ-ACTIVE", Status = TicketStatus.InProgress };
        var client = new FakeFtmsClient(user, [activeTicket], []);
        var monitor = CreateMonitor(client);

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, client.GetTicketsWithHistoryCount);
        Assert.Equal(0, client.GetTicketsActiveOnlyCount);

        // Second sync immediately after
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.Equal(1, client.GetTicketsWithHistoryCount);
        Assert.Equal(1, client.GetTicketsActiveOnlyCount);
        Assert.Equal(0, client.GetClosedTicketsCallCount);
    }

    [Fact]
    public async Task Poll_WhenMonitoredTicketDisappears_ImmediatelyFetchesHistoryAndEmitsTerminal()
    {
        var user = new CurrentUserIdentity(42, "closer.user", null, null);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var activeTicket = new TicketSnapshot { Code = "RQ-100", Status = TicketStatus.InProgress, DepartmentName = "TOC - Phòng Dịch vụ Data Center" };
        var client = new FakeFtmsClient(user, [activeTicket], []);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        // Now RQ-100 disappears from active list and appears in closed history
        client.CurrentTickets = [];
        client.CurrentClosedTickets = [Closed("RQ-100", now, 42, "closer.user", assigneeId: 42)];

        await monitor.SyncNowAsync(CancellationToken.None);

        // History was immediately probed
        Assert.Equal(1, client.GetClosedTicketsCallCount);
        Assert.Contains(store.SavedEvents, e => e.TicketCode == "RQ-100" && e.EventType == TicketEventType.Terminal);
    }

    [Fact]
    public async Task Poll_WhenActiveTicketClosesInHistory_PreservesActiveMetadataAndEmail()
    {
        var user = new CurrentUserIdentity(42, "AnhHVN3", null, null);
        var createdAt = new DateTimeOffset(2026, 10, 7, 16, 48, 0, TimeSpan.FromHours(7));
        var email = new LatestEmail("202610070240", createdAt.AddMinutes(5), "customer@unilever.com",
            "Tiêu đề", "Nội dung email");
        var activeTicket = new TicketSnapshot
        {
            Code = "RQ202610070240",
            Status = TicketStatus.InProgress,
            AssigneeId = 42,
            AssigneeName = "AnhHVN3 - TOC - Phòng Dịch vụ Data Center",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            CreatedAt = createdAt,
            UpdatedAt = createdAt.AddMinutes(10),
            LatestEmail = email
        };
        var client = new FakeFtmsClient(user, [activeTicket], []);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        // Next poll: ticket is now Closed in history with null assignee and null email
        var rawClosedFromHistory = new TicketSnapshot
        {
            Code = "RQ202610070240",
            Status = TicketStatus.Closed,
            AssigneeId = null,
            AssigneeName = null, // raw history has null
            CreatedAt = new DateTimeOffset(2026, 7, 10, 16, 48, 0, TimeSpan.FromHours(7)), // inverted US date
            UpdatedAt = createdAt.AddMinutes(30),
            ClosedAt = createdAt.AddMinutes(30),
            ClosedByName = "AnhHVN3",
            LatestEmail = null // raw history has null
        };
        client.CurrentTickets = [rawClosedFromHistory];

        await monitor.SyncNowAsync(forceHistory: true, CancellationToken.None);

        var terminalEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == "RQ202610070240" && e.EventType == TicketEventType.Terminal);
        Assert.Equal("AnhHVN3 - TOC - Phòng Dịch vụ Data Center", terminalEvent.Snapshot.AssigneeName);
        Assert.Equal(createdAt, terminalEvent.Snapshot.CreatedAt);
        Assert.NotNull(terminalEvent.Snapshot.LatestEmail);
        Assert.Equal("202610070240", terminalEvent.Snapshot.LatestEmail.Id);
    }

    [Fact]
    public async Task Poll_TransientEmailFailure_DoesNotPersistCreatedUntilNextPollSucceeds()
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var ticket = new TicketSnapshot
        {
            Code = "RQ-CREATED-RECOVERY",
            Status = TicketStatus.New,
            Title = "Tiêu đề kiểm thử",
            CreatedAt = now,
            UpdatedAt = now,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = null,
            AssigneeName = "---"
        };
        var email = new LatestEmail("201", now, "customer@example.com",
            ticket.Title, "Nội dung email sau khi FTMS phục hồi");
        var client = new FakeFtmsClient(null, [ticket])
        {
            LatestEmailByCall = (call, _) => call <= 2
                ? Task.FromException<LatestEmail?>(new InvalidOperationException("FTMS email API unavailable"))
                : Task.FromResult<LatestEmail?>(email)
        };
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            monitor.SyncNowAsync(CancellationToken.None));

        Assert.Empty(store.SavedEvents);
        Assert.Empty(store.SavedMessages);
        Assert.DoesNotContain(store.SavedSnapshots, item => item.Code == ticket.Code);

        await monitor.SyncNowAsync(CancellationToken.None);

        var createdEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == ticket.Code && item.EventType == TicketEventType.Created);
        Assert.Equal(email.Body, createdEvent.LatestEmail?.Body);
        var message = Assert.Single(store.SavedMessages);
        Assert.Contains(email.Body!, message);
    }

    [Fact]
    public async Task Poll_NullListEmail_PreservesTrackedEmailAndResponseReminderState()
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var email = new LatestEmail("301", now.AddMinutes(-1), "customer@example.com",
            "Tiêu đề kiểm thử", "Nội dung email đã lưu");
        var tracked = new TicketSnapshot
        {
            Code = "RQ-PRESERVE-EMAIL",
            Status = TicketStatus.InProgress,
            Title = email.Subject,
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 42,
            AssigneeName = "closer.user",
            LatestEmail = email,
            ResponseReminderEmailId = email.Id,
            ResponseReminderSince = now.AddMinutes(-1)
        };
        var rawListTicket = tracked with
        {
            LatestEmail = null,
            ResponseReminderEmailId = null,
            ResponseReminderSince = null
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(42, "closer.user", null, null), [rawListTicket]);
        var store = new MemoryStore();
        store.InitialSnapshots[tracked.Code] = tracked;
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var preserved = Assert.Single(monitor.GetActiveSnapshots(), item => item.Code == tracked.Code);
        Assert.Equal(email.Body, preserved.LatestEmail?.Body);
        Assert.Equal(email.Id, preserved.ResponseReminderEmailId);
        Assert.Equal(tracked.ResponseReminderSince, preserved.ResponseReminderSince);
        Assert.Equal(0, client.GetLatestEmailCallCount);
    }

    [Fact]
    public async Task SyncNow_WithForceHistory_ImmediatelyFetchesHistory()
    {
        var user = new CurrentUserIdentity(42, "closer.user", null, null);
        var client = new FakeFtmsClient(user, [], []);
        var monitor = CreateMonitor(client);

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None); // initial sync (history)

        Assert.Equal(1, client.GetTicketsWithHistoryCount);

        await monitor.SyncNowAsync(forceHistory: true, CancellationToken.None);

        Assert.Equal(2, client.GetTicketsWithHistoryCount);
    }

    [Fact]
    public async Task RunAsync_PollsContinuouslyIndependentOfVisibleUserActivity()
    {
        var client = new FakeFtmsClient(null, []);
        var settings = new AppSettings { PollIntervalSeconds = 1 };
        var monitor = new TicketMonitor(client, new MemoryStore(), new NullSender(), new TicketChangeDetector(), settings);

        using var cts = new CancellationTokenSource();
        var runTask = monitor.RunAsync(cts.Token);

        await Task.Delay(150);
        Assert.True(client.GetTicketsCallCount > 0);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task SyncUntilAssignment_RetriesUntilExpectedAssigneeAppears()
    {
        var unassigned = new TicketSnapshot
        {
            Code = "RQ-ASSIGNMENT-SYNC",
            Status = TicketStatus.InProgress,
            AssigneeId = null,
            AssigneeName = "---",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center"
        };
        var assigned = unassigned with { AssigneeId = 42, AssigneeName = "hieu.user" };
        var client = new FakeFtmsClient(new CurrentUserIdentity(42, "hieu.user", null, null), [unassigned]);
        var store = new MemoryStore();
        var sender = new NullSender();
        var monitor = new TicketMonitor(client, store, sender, new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        client.TicketsByCall = call => call >= 3 ? [assigned] : [unassigned];

        await monitor.SyncUntilAssignmentAsync(unassigned.Code, 42, CancellationToken.None);

        Assert.Equal(3, client.GetTicketsCallCount);
        var assignmentEvent = Assert.Single(store.SavedEvents);
        Assert.Equal(TicketEventType.AssignmentChanged, assignmentEvent.EventType);
        Assert.Equal(42, assignmentEvent.Snapshot.AssigneeId);
        Assert.True(sender.SendPendingCallCount >= 1);
    }

    [Fact]
    public async Task ExistingPausedTicketIsBaselinedWithoutCreatedAlertAndEmitsStatusChangedWhenResumed()
    {
        var user = new CurrentUserIdentity(42, "hieu.user", null, null);
        var initialPaused = new TicketSnapshot
        {
            Code = "RQ-EXISTING",
            Status = TicketStatus.Paused,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 42,
            AssigneeName = "hieu.user",
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        };
        var client = new FakeFtmsClient(user, [initialPaused], []);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        Assert.DoesNotContain(store.SavedEvents, e => e.TicketCode == "RQ-EXISTING");

        var resumedInProgress = initialPaused with
        {
            Status = TicketStatus.InProgress,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        client.CurrentTickets = [resumedInProgress];

        await monitor.SyncNowAsync(CancellationToken.None);

        var transition = Assert.Single(store.SavedEvents, e => e.TicketCode == "RQ-EXISTING");
        Assert.Equal(TicketEventType.StatusChanged, transition.EventType);
        Assert.Equal(TicketStatus.Paused, transition.PreviousStatus);
        Assert.Equal(TicketStatus.InProgress, transition.CurrentStatus);
    }

    [Fact]
    public async Task Poll_ResponseStatusUsesNewestEmailFromHistoryInsteadOfCompleteCachedEmail()
    {
        var oldEmail = new LatestEmail("2952340",
            new DateTimeOffset(2026, 10, 9, 12, 47, 57, TimeSpan.FromHours(7)),
            "DuyBD4@fpt.com", "Tiêu đề phản hồi cũ", "Nội dung phản hồi cũ của Duy");
        var newEmail = new LatestEmail("2952401",
            new DateTimeOffset(2026, 10, 9, 13, 44, 9, TimeSpan.FromHours(7)),
            "chiennh29@ghtk.co", "Tiêu đề phản hồi mới", "Nội dung phản hồi mới nhất của Chien");
        var changedAt = new DateTimeOffset(2026, 10, 9, 13, 44, 26, TimeSpan.FromHours(7));
        var paused = new TicketSnapshot
        {
            Code = "RQ202610090190",
            Status = TicketStatus.Paused,
            Title = "Tiêu đề ticket",
            CreatedAt = changedAt.AddHours(-1),
            UpdatedAt = changedAt.AddMinutes(-5),
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 42,
            AssigneeName = "HieuDX2",
            LatestEmail = oldEmail
        };
        var resumed = paused with
        {
            Status = TicketStatus.InProgress,
            UpdatedAt = changedAt
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(42, "HieuDX2", null, null), [resumed])
        {
            LatestEmail = newEmail
        };
        var store = new MemoryStore();
        store.InitialSnapshots[paused.Code] = paused;
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var statusEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == paused.Code && item.EventType == TicketEventType.StatusChanged);
        Assert.Equal(1, client.GetLatestEmailCallCount);
        Assert.Equal("Tự động mở lại do có phản hồi mới", statusEvent.Reason);
        Assert.Equal(newEmail, statusEvent.LatestEmail);
        Assert.Equal(newEmail, statusEvent.Snapshot.LatestEmail);
        var emailEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == paused.Code && item.EventType == TicketEventType.EmailReceived);
        Assert.Equal(newEmail, emailEvent.LatestEmail);
        Assert.Equal(newEmail, monitor.GetActiveSnapshots().Single(item =>
            item.Code == paused.Code).LatestEmail);

        Assert.Equal(2, store.SavedMessages.Count);
        var statusMsg = Assert.Single(store.SavedMessages, m => m.Contains("CHUYỂN TRẠNG THÁI TICKET"));
        Assert.Contains("Chuyển trạng thái:</b> Tạm ngưng ➔ Đang thực hiện", statusMsg);
        Assert.Contains("Tự động mở lại do c&#243; phản hồi mới", statusMsg);
        Assert.Contains("<blockquote>", statusMsg);

        var emailMsg = Assert.Single(store.SavedMessages, m => m.Contains("CÓ EMAIL PHẢN HỒI MỚI"));
        Assert.Contains("From: chiennh29@ghtk.co", emailMsg);
        Assert.Contains("Time: 13:44:09 09/10/2026", emailMsg);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(newEmail.Body!), emailMsg);
        Assert.DoesNotContain("DuyBD4@fpt.com", emailMsg);
        Assert.DoesNotContain(System.Net.WebUtility.HtmlEncode(oldEmail.Body!), emailMsg);
    }

    [Fact]
    public async Task ApplyConfirmedStatusMutation_ImmediatelyEnqueuesEventAndPreventsRollback()
    {
        var ticket = new TicketSnapshot
        {
            Code = "RQ-MUT-STATUS",
            Status = TicketStatus.InProgress,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 42,
            AssigneeName = "duy.user"
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(42, "duy.user", null, null), [ticket]);
        var store = new MemoryStore();
        var sender = new NullSender();
        var monitor = new TicketMonitor(client, store, sender, new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        var initialSendCount = sender.SendPendingCallCount;

        // Technician changes status to Paused via browser
        await monitor.ApplyConfirmedStatusMutationAsync(ticket.Code, TicketStatus.Paused, TicketStatus.InProgress, "duy.user", CancellationToken.None);

        Assert.True(monitor.TryGetTrackedStatus(ticket.Code, out var currentStatus));
        Assert.Equal(TicketStatus.Paused, currentStatus);
        Assert.True(sender.SendPendingCallCount > initialSendCount);
        var statusEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == ticket.Code && e.EventType == TicketEventType.StatusChanged);
        Assert.Equal(TicketStatus.Paused, statusEvent.CurrentStatus);
        Assert.Equal(TicketStatus.InProgress, statusEvent.PreviousStatus);
        Assert.Equal("duy.user", statusEvent.ChangedBy);

        // Subsequent poll where FTMS API still returns old status (eventual consistency)
        await monitor.SyncNowAsync(CancellationToken.None);

        // Must NOT roll back to InProgress and must NOT emit duplicate events
        Assert.True(monitor.TryGetTrackedStatus(ticket.Code, out var preservedStatus));
        Assert.Equal(TicketStatus.Paused, preservedStatus);
        Assert.Single(store.SavedEvents, e => e.TicketCode == ticket.Code && e.EventType == TicketEventType.StatusChanged);
    }

    [Fact]
    public async Task ApplyConfirmedStatusMutation_EmitsImmediateStatusAndEnrichesEmailOnNextSync()
    {
        var sentAt = DateTimeOffset.UtcNow;
        var oldEmail = new LatestEmail("100", sentAt.AddMinutes(-38), "TrungNT105@fpt.com",
            "Tiêu đề kiểm thử", "Nội dung phản hồi cũ");
        var newEmail = new LatestEmail("101", sentAt, "tunglamtu94@gmail.com",
            "Tiêu đề kiểm thử", "Nội dung phản hồi mới nhất");
        var ticket = new TicketSnapshot
        {
            Code = "RQ202610070261",
            Status = TicketStatus.Paused,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 42,
            AssigneeName = "HieuDX2",
            LatestEmail = oldEmail
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(42, "HieuDX2", null, null), [ticket])
        {
            LatestEmail = newEmail
        };
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.ApplyConfirmedStatusMutationAsync(ticket.Code, TicketStatus.InProgress,
            TicketStatus.Paused, "HieuDX2", CancellationToken.None);

        var statusEvent = Assert.Single(store.SavedEvents, e =>
            e.TicketCode == ticket.Code && e.EventType == TicketEventType.StatusChanged);
        Assert.Equal("101", statusEvent.LatestEmail?.Id);
        Assert.Equal(newEmail.Body, statusEvent.LatestEmail?.Body);

        // The latest email is included in the status notification, so the next sync must not duplicate it.
        await monitor.SyncNowAsync(CancellationToken.None);
        Assert.DoesNotContain(store.SavedEvents, e =>
            e.TicketCode == ticket.Code && e.EventType == TicketEventType.EmailReceived);
    }

    [Fact]
    public async Task Poll_ClaimWithDelayedMetadata_EmitsOneRecipientNotification()
    {
        var departmentName = "TOC - Phòng Dịch vụ Data Center";
        var unassigned = new TicketSnapshot
        {
            Code = "RQ202610090244",
            Status = TicketStatus.Assigned,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = null,
            AssigneeName = null
        };
        var assignedWithoutMetadata = unassigned with
        {
            AssigneeId = 2962,
            DepartmentId = null,
            DepartmentName = null
        };
        var assignedWithNameAndPause = unassigned with
        {
            Status = TicketStatus.Paused,
            AssigneeId = 2962,
            AssigneeName = "HieuDX2"
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(2962, "HieuDX2", 86016, departmentName), [unassigned]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        store.SavedEvents.Clear();
        store.SavedMessages.Clear();

        client.CurrentTickets = [assignedWithoutMetadata];
        await monitor.SyncNowAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        client.CurrentTickets = [assignedWithNameAndPause];
        await monitor.SyncNowAsync(CancellationToken.None);

        var claimEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == unassigned.Code && item.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(2962, claimEvent.Snapshot.AssigneeId);
        Assert.Equal("HieuDX2", claimEvent.Snapshot.AssigneeName);
        Assert.Equal(86016, claimEvent.Snapshot.DepartmentId);
        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET ĐÃ CÓ NGƯỜI NHẬN", message);
        Assert.Contains("Chưa nhận ➔ HieuDX2", message);
        Assert.DoesNotContain("TICKET ĐÃ CHUYỂN PHÒNG BAN", message);
        Assert.DoesNotContain("🏢 <b>Phòng ban:</b>", message);
        Assert.DoesNotContain(store.SavedEvents, item =>
            item.TicketCode == unassigned.Code && item.EventType == TicketEventType.StatusChanged);
    }

    [Fact]
    public async Task Poll_GenuineDepartmentChange_StillEmitsDepartmentNotification()
    {
        var tocDepartment = "TOC - Phòng Dịch vụ Data Center";
        var previous = new TicketSnapshot
        {
            Code = "RQ-DEPARTMENT-TRANSFER",
            Status = TicketStatus.InProgress,
            DepartmentId = 86017,
            DepartmentName = "Phòng ban khác",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2"
        };
        var transferred = previous with
        {
            DepartmentId = 86016,
            DepartmentName = tocDepartment
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(2962, "HieuDX2", 86016, tocDepartment), [transferred]);
        var store = new MemoryStore();
        store.InitialSnapshots[previous.Code] = previous;
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var assignmentEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == previous.Code && item.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(86017, assignmentEvent.PreviousDepartmentId);
        Assert.Equal(86016, assignmentEvent.Snapshot.DepartmentId);
        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET ĐÃ CHUYỂN PHÒNG BAN", message);
        Assert.Contains("Phòng ban:</b>", message);
    }

    [Fact]
    public async Task Poll_GenuineAssigneeTransfer_StillEmitsHandlerNotification()
    {
        var departmentName = "TOC - Phòng Dịch vụ Data Center";
        var previous = new TicketSnapshot
        {
            Code = "RQ-ASSIGNEE-TRANSFER",
            Status = TicketStatus.InProgress,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = 100,
            AssigneeName = "OldUser"
        };
        var transferred = previous with
        {
            AssigneeId = 200,
            AssigneeName = "NewUser"
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(2962, "HieuDX2", 86016, departmentName), [transferred]);
        var store = new MemoryStore();
        store.InitialSnapshots[previous.Code] = previous;
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var assignmentEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == previous.Code && item.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(100, assignmentEvent.PreviousAssigneeId);
        Assert.Equal(200, assignmentEvent.Snapshot.AssigneeId);
        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET ĐÃ CHUYỂN NGƯỜI XỬ LÝ", message);
        Assert.DoesNotContain("TICKET ĐÃ CHUYỂN PHÒNG BAN", message);
    }

    [Fact]
    public async Task ApplyConfirmedAssignmentMutation_ImmediatelyEnqueuesAssignmentEventAndPreventsRollback()
    {
        var ticket = new TicketSnapshot
        {
            Code = "RQ-MUT-CLAIM",
            Status = TicketStatus.Assigned,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = null,
            AssigneeName = "---"
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(42, "duy.user", null, null), [ticket]);
        var store = new MemoryStore();
        var sender = new NullSender();
        var monitor = new TicketMonitor(client, store, sender, new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        var initialSendCount = sender.SendPendingCallCount;

        // Technician claims ticket in browser
        await monitor.ApplyConfirmedAssignmentMutationAsync(ticket.Code, 42, "duy.user", "duy.user", TicketStatus.InProgress, CancellationToken.None);

        Assert.True(monitor.TryGetTrackedStatus(ticket.Code, out var currentStatus));
        Assert.Equal(TicketStatus.InProgress, currentStatus);
        Assert.True(sender.SendPendingCallCount > initialSendCount);
        var claimEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == ticket.Code && e.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(42, claimEvent.Snapshot.AssigneeId);
        Assert.Equal("duy.user", claimEvent.Snapshot.AssigneeName);
        Assert.Equal(TicketStatus.InProgress, claimEvent.CurrentStatus);

        // Eventual consistency poll where FTMS API still returns unassigned
        await monitor.SyncNowAsync(CancellationToken.None);

        // Must NOT roll back
        Assert.Single(store.SavedEvents, e => e.TicketCode == ticket.Code && e.EventType == TicketEventType.AssignmentChanged);
    }

    [Fact]
    public async Task ApplyConfirmedAssignmentMutation_TelegramClaimCoalescesAutomaticPause()
    {
        var departmentName = "TOC - Phòng Dịch vụ Data Center";
        var ticket = new TicketSnapshot
        {
            Code = "RQ-MUT-TELEGRAM-CLAIM",
            Status = TicketStatus.Assigned,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = null,
            AssigneeName = "---"
        };
        var paused = ticket with
        {
            Status = TicketStatus.Paused,
            AssigneeId = 42,
            AssigneeName = "duy.user"
        };
        var client = new FakeFtmsClient(
            new CurrentUserIdentity(42, "duy.user", 86016, departmentName), [ticket]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        store.SavedEvents.Clear();
        store.SavedMessages.Clear();

        await monitor.ApplyConfirmedAssignmentMutationAsync(ticket.Code, 42,
            null, null, null, CancellationToken.None);
        client.CurrentTickets = [paused];
        await monitor.SyncNowAsync(CancellationToken.None);

        var claimEvent = Assert.Single(store.SavedEvents, item =>
            item.TicketCode == ticket.Code && item.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal("duy.user", claimEvent.Snapshot.AssigneeName);
        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET ĐÃ CÓ NGƯỜI NHẬN", message);
        Assert.DoesNotContain("TICKET ĐÃ CHUYỂN PHÒNG BAN", message);
        Assert.DoesNotContain(store.SavedEvents, item =>
            item.TicketCode == ticket.Code && item.EventType == TicketEventType.StatusChanged);
    }

    [Fact]
    public async Task ApplyConfirmedAssignmentMutation_TransferWithKnownStaff_ResolvesNameAndNotifiesImmediately()
    {
        var departmentName = "TOC - Phòng Dịch vụ Data Center";
        var ticket1 = new TicketSnapshot
        {
            Code = "RQ-TRANSFER-1",
            Status = TicketStatus.InProgress,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = 2962,
            AssigneeName = "HieuDX2"
        };
        var ticket2 = new TicketSnapshot
        {
            Code = "RQ-OTHER-STAFF",
            Status = TicketStatus.InProgress,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = 2540,
            AssigneeName = "ChanhTX"
        };

        var client = new FakeFtmsClient(
            new CurrentUserIdentity(2962, "HieuDX2", 86016, departmentName),
            [ticket1, ticket2]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        store.SavedEvents.Clear();
        store.SavedMessages.Clear();

        // User transfers RQ-TRANSFER-1 to staff 2540 with NO name in payload
        await monitor.ApplyConfirmedAssignmentMutationAsync(ticket1.Code, 2540, null, "HieuDX2", null, CancellationToken.None);

        var assignmentEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == ticket1.Code && e.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(2962, assignmentEvent.PreviousAssigneeId);
        Assert.Equal("HieuDX2", assignmentEvent.PreviousAssigneeName);
        Assert.Equal(2540, assignmentEvent.Snapshot.AssigneeId);
        Assert.Equal("ChanhTX", assignmentEvent.Snapshot.AssigneeName);

        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("HieuDX2", message);
        Assert.Contains("ChanhTX", message);
        Assert.DoesNotContain("Chưa nhận", message);

        // FTMS API lags and still returns 2962 for RQ-TRANSFER-1
        await monitor.SyncNowAsync(CancellationToken.None);

        // Must NOT roll back or send duplicate event
        Assert.Single(store.SavedEvents, e => e.TicketCode == ticket1.Code && e.EventType == TicketEventType.AssignmentChanged);
    }

    [Fact]
    public async Task ApplyConfirmedAssignmentMutation_TransferWithUnknownStaff_DoesNotNotifyChuaNhanAndWaitsForApi()
    {
        var departmentName = "TOC - Phòng Dịch vụ Data Center";
        var ticket = new TicketSnapshot
        {
            Code = "RQ-TRANSFER-UNKNOWN",
            Status = TicketStatus.InProgress,
            DepartmentId = 86016,
            DepartmentName = departmentName,
            AssigneeId = 2962,
            AssigneeName = "HieuDX2"
        };

        var client = new FakeFtmsClient(
            new CurrentUserIdentity(2962, "HieuDX2", 86016, departmentName),
            [ticket]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(),
            new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);
        store.SavedEvents.Clear();
        store.SavedMessages.Clear();

        // Transfer to unknown staff 9999 without name
        await monitor.ApplyConfirmedAssignmentMutationAsync(ticket.Code, 9999, null, "HieuDX2", null, CancellationToken.None);

        // MUST NOT send premature notification with "Chưa nhận"
        Assert.Empty(store.SavedEvents);
        Assert.Empty(store.SavedMessages);

        // FTMS API now returns the updated ticket with resolved name
        var updatedFromApi = ticket with
        {
            AssigneeId = 9999,
            AssigneeName = "NewTechnician"
        };
        client.CurrentTickets = [updatedFromApi];
        await monitor.SyncNowAsync(CancellationToken.None);

        // Now sends accurate notification with the real name
        var assignmentEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == ticket.Code && e.EventType == TicketEventType.AssignmentChanged);
        Assert.Equal(2962, assignmentEvent.PreviousAssigneeId);
        Assert.Equal(9999, assignmentEvent.Snapshot.AssigneeId);
        Assert.Equal("NewTechnician", assignmentEvent.Snapshot.AssigneeName);

        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("HieuDX2", message);
        Assert.Contains("NewTechnician", message);
        Assert.DoesNotContain("Chưa nhận", message);
    }

    [Fact]
    public async Task TriggerSync_WakesUpRunAsyncImmediatelyWithoutWaitingInterval()
    {
        var client = new FakeFtmsClient(null, []);
        var settings = new AppSettings { PollIntervalSeconds = 60 };
        var monitor = new TicketMonitor(client, new MemoryStore(), new NullSender(), new TicketChangeDetector(), settings);

        using var cts = new CancellationTokenSource();
        var runTask = monitor.RunAsync(cts.Token);

        // Wait for first poll to complete
        while (client.GetTicketsCallCount == 0)
            await Task.Delay(20);

        var countBeforeTrigger = client.GetTicketsCallCount;

        // Trigger sync should wake RunAsync within milliseconds instead of 60s
        monitor.TriggerSync();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (client.GetTicketsCallCount == countBeforeTrigger && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(20);

        Assert.True(client.GetTicketsCallCount > countBeforeTrigger);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task TicketCreatedToday_WhenObservedFirstTimeAsInProgress_EmitsCreatedEvent()
    {
        var vnNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var todayTicket = new TicketSnapshot
        {
            Code = $"RQ{vnNow:yyyyMMdd}0045",
            Status = TicketStatus.InProgress,
            Title = "Ticket tạo hôm nay nhưng đã InProgress trong thời gian tắt app",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2",
            CreatedAt = vnNow.AddMinutes(-30),
            UpdatedAt = vnNow.AddMinutes(-10)
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(2962, "HieuDX2", 86016, todayTicket.DepartmentName), [todayTicket]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var createdEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == todayTicket.Code && e.EventType == TicketEventType.Created);
        Assert.Equal(TicketStatus.InProgress, createdEvent.Snapshot.Status);
        Assert.Equal(2962, createdEvent.Snapshot.AssigneeId);
        Assert.Equal("HieuDX2", createdEvent.Snapshot.AssigneeName);

        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET MỚI", message);
        Assert.Contains("Trạng thái:</b> Đang thực hiện", message);
        Assert.Contains("Người xử lý:</b> HieuDX2", message);
    }

    [Fact]
    public async Task TicketCreatedToday_WhenObservedFirstTimeAsPaused_EmitsCreatedEvent()
    {
        var vnNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var todayPaused = new TicketSnapshot
        {
            Code = $"RQ{vnNow:yyyyMMdd}0050",
            Status = TicketStatus.Paused,
            Title = "Ticket tạo hôm nay nhưng đã tạm ngưng",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2",
            CreatedAt = vnNow.AddMinutes(-20),
            UpdatedAt = vnNow.AddMinutes(-5)
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(2962, "HieuDX2", 86016, todayPaused.DepartmentName), [todayPaused]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        var createdEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == todayPaused.Code && e.EventType == TicketEventType.Created);
        Assert.Equal(TicketStatus.Paused, createdEvent.Snapshot.Status);

        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET MỚI", message);
        Assert.Contains("Trạng thái:</b> Tạm ngưng", message);
        Assert.Contains("Người xử lý:</b> HieuDX2", message);
    }

    [Fact]
    public async Task TicketCreatedYesterday_WhenObservedFirstTimeAsInProgress_DoesNotEmitCreated_EmitsStatusChangedWhenResumed()
    {
        var vnNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var yesterday = vnNow.AddDays(-1);
        var yesterdayTicket = new TicketSnapshot
        {
            Code = $"RQ{yesterday:yyyyMMdd}0099",
            Status = TicketStatus.InProgress,
            Title = "Ticket từ hôm trước đang InProgress khi cold start",
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2",
            CreatedAt = yesterday,
            UpdatedAt = vnNow.AddHours(-2)
        };
        var client = new FakeFtmsClient(new CurrentUserIdentity(2962, "HieuDX2", 86016, yesterdayTicket.DepartmentName), [yesterdayTicket]);
        var store = new MemoryStore();
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        // Cold start of older InProgress ticket must be baselined: NO Created event emitted
        Assert.Empty(store.SavedEvents);
        Assert.Empty(store.SavedMessages);

        // Subsequent poll: status changes to Paused -> MUST emit StatusChanged
        var pausedTicket = yesterdayTicket with
        {
            Status = TicketStatus.Paused,
            UpdatedAt = vnNow
        };
        client.CurrentTickets = [pausedTicket];

        await monitor.SyncNowAsync(CancellationToken.None);

        var statusEvent = Assert.Single(store.SavedEvents, e => e.TicketCode == yesterdayTicket.Code);
        Assert.Equal(TicketEventType.StatusChanged, statusEvent.EventType);
        Assert.Equal(TicketStatus.InProgress, statusEvent.PreviousStatus);
        Assert.Equal(TicketStatus.Paused, statusEvent.CurrentStatus);

        var message = Assert.Single(store.SavedMessages);
        Assert.Contains("CHUYỂN TRẠNG THÁI TICKET", message);
        Assert.Contains("Chuyển trạng thái:</b> Đang thực hiện ➔ Tạm ngưng", message);
    }

    [Fact]
    public async Task Poll_UnpausingEmail_ArmsResponseReminderAndFiresAtFiveMinutes()
    {
        var sentAt = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).AddMinutes(-6);
        var oldEmail = new LatestEmail("1001", sentAt.AddHours(-2), "customer@example.com", "Tiêu đề cũ", "Nội dung cũ");
        var newEmail = new LatestEmail("1002", sentAt, "customer@example.com", "Tiêu đề phản hồi", "Khách hàng phản hồi mở lại ticket");

        var paused = new TicketSnapshot
        {
            Code = "RQ-UNPAUSE-REMINDER",
            Status = TicketStatus.Paused,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2",
            LatestEmail = oldEmail,
            CreatedAt = sentAt.AddHours(-3),
            UpdatedAt = sentAt.AddHours(-1)
        };
        var resumed = paused with
        {
            Status = TicketStatus.InProgress,
            UpdatedAt = sentAt
        };

        var client = new FakeFtmsClient(new CurrentUserIdentity(2962, "HieuDX2", null, null), [resumed])
        {
            LatestEmail = newEmail
        };
        var store = new MemoryStore();
        store.InitialSnapshots[paused.Code] = paused;
        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());

        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        // Transition from Paused to InProgress with new email should arm ResponseReminder
        var activeSnapshot = monitor.GetActiveSnapshots().Single(s => s.Code == paused.Code);
        Assert.Equal("1002", activeSnapshot.ResponseReminderEmailId);
        Assert.Equal(sentAt, activeSnapshot.ResponseReminderSince);

        // Next poll: 6 minutes have passed since sentAt -> should fire ResponseReminder at 5-minute milestone
        store.SavedEvents.Clear();
        store.SavedMessages.Clear();

        await monitor.SyncNowAsync(CancellationToken.None);

        var reminder = Assert.Single(store.SavedEvents, e => e.TicketCode == paused.Code && e.EventType == TicketEventType.ResponseReminder);
        Assert.Contains("6 phút", reminder.Reason);
        Assert.Contains((paused.Code, "ResponseReminder", "response-1002-1"), store.RecordedNotifications);

        var reminderMsg = Assert.Single(store.SavedMessages);
        Assert.Contains("TICKET ĐÃ CÓ PHẢN HỒI MỚI", reminderMsg);
        Assert.Contains("Thời gian từ lúc có phản hồi mới:</b> 6 phút", reminderMsg);
    }

    [Fact]
    public async Task Poll_SubsequentEmailOnSameTicket_DoesNotGetBlockedByLedgerOfFirstEmail()
    {
        var vnNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        var ticketCode = "RQ-MULTI-EMAIL";
        var email1 = new LatestEmail("2001", vnNow.AddHours(-2), "customer@example.com", "Email 1", "Nội dung 1");
        var email2 = new LatestEmail("2002", vnNow.AddMinutes(-7), "customer@example.com", "Email 2", "Nội dung 2");

        var client = new FakeFtmsClient(new CurrentUserIdentity(2962, "HieuDX2", null, null), []);
        var store = new MemoryStore();

        // Simulate that email 1 already triggered and recorded milestone 1 in ledger
        await store.RecordNotificationAsync(ticketCode, "ResponseReminder", "response-2001-1", CancellationToken.None);

        var tracked = new TicketSnapshot
        {
            Code = ticketCode,
            Status = TicketStatus.InProgress,
            DepartmentName = "TOC - Phòng Dịch vụ Data Center",
            AssigneeId = 2962,
            AssigneeName = "HieuDX2",
            LatestEmail = email2,
            ResponseReminderEmailId = email2.Id,
            ResponseReminderSince = email2.SentAt
        };
        client.CurrentTickets = [tracked];
        store.InitialSnapshots[ticketCode] = tracked;

        var monitor = new TicketMonitor(client, store, new NullSender(), new TicketChangeDetector(), new AppSettings());
        await monitor.InitializeAsync(CancellationToken.None);
        await monitor.SyncNowAsync(CancellationToken.None);

        // Because discriminator is "response-2002-1" and NOT "response-2001-1", it must NOT be blocked!
        var reminder = Assert.Single(store.SavedEvents, e => e.TicketCode == ticketCode && e.EventType == TicketEventType.ResponseReminder);
        Assert.Contains("7 phút", reminder.Reason);
        Assert.Contains((ticketCode, "ResponseReminder", "response-2002-1"), store.RecordedNotifications);
    }

    private static TicketSnapshot Closed(string code, DateTimeOffset closedAt, long? closedById,
        string? closedByName, long? assigneeId) => new()
    {
        Code = code,
        Status = TicketStatus.Closed,
        UpdatedAt = closedAt,
        ClosedAt = closedAt,
        ClosedByUserId = closedById,
        ClosedByName = closedByName,
        AssigneeId = assigneeId,
        IsTerminal = true
    };

    private static TicketMonitor CreateMonitor(IFtmsClient client) => new(client, new MemoryStore(),
        new NullSender(), new TicketChangeDetector(), new AppSettings());

    private sealed class FakeFtmsClient(CurrentUserIdentity? user, IReadOnlyList<TicketSnapshot> tickets,
        IReadOnlyList<TicketSnapshot>? closedTickets = null) : IFtmsClient
    {
        public int GetTicketsCallCount { get; private set; }
        public int GetTicketsWithHistoryCount { get; private set; }
        public int GetTicketsActiveOnlyCount { get; private set; }
        public int GetClosedTicketsCallCount { get; private set; }
        public IReadOnlyList<TicketSnapshot> CurrentTickets { get; set; } = tickets;
        public IReadOnlyList<TicketSnapshot> CurrentClosedTickets { get; set; } = closedTickets ?? [];
        public Func<int, IReadOnlyList<TicketSnapshot>>? TicketsByCall { get; set; }
        public LatestEmail? LatestEmail { get; set; }
        public Func<int, CancellationToken, Task<LatestEmail?>>? LatestEmailByCall { get; set; }
        public int GetLatestEmailCallCount { get; private set; }

        public Task<bool> IsAuthenticatedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<CurrentUserIdentity?> GetCurrentUserAsync(CancellationToken cancellationToken) => Task.FromResult(user);

        public Task<IReadOnlyList<TicketSnapshot>> GetTicketsAsync(CancellationToken cancellationToken) =>
            GetTicketsAsync(includeHistory: true, cancellationToken);

        public Task<IReadOnlyList<TicketSnapshot>> GetTicketsAsync(bool includeHistory, CancellationToken cancellationToken)
        {
            GetTicketsCallCount++;
            var currentTickets = TicketsByCall?.Invoke(GetTicketsCallCount) ?? CurrentTickets;
            if (includeHistory)
            {
                GetTicketsWithHistoryCount++;
                var merged = currentTickets.Concat(CurrentClosedTickets).ToList();
                return Task.FromResult<IReadOnlyList<TicketSnapshot>>(merged);
            }
            GetTicketsActiveOnlyCount++;
            return Task.FromResult(currentTickets);
        }

        public Task<IReadOnlyList<TicketSnapshot>> GetClosedTicketsAsync(CancellationToken cancellationToken)
        {
            GetClosedTicketsCallCount++;
            return Task.FromResult(CurrentClosedTickets);
        }

        public Task<TicketClaimResult> ClaimTicketAsync(string ticketCode, long expectedUserId, CancellationToken cancellationToken) =>
            Task.FromResult(new TicketClaimResult(TicketClaimStatus.Claimed, "ok"));
        public Task<LatestEmail?> GetLatestEmailAsync(string ticketCode, CancellationToken cancellationToken)
        {
            GetLatestEmailCallCount++;
            return LatestEmailByCall?.Invoke(GetLatestEmailCallCount, cancellationToken) ??
                Task.FromResult(LatestEmail);
        }
        public Func<string, CancellationToken, Task<MissingTicketProbe?>>? ProbeHandler { get; set; }
        public Task<StatusHistoryEntry?> GetLatestStatusHistoryAsync(string ticketCode, TicketStatus status, CancellationToken cancellationToken) =>
            Task.FromResult<StatusHistoryEntry?>(null);
        public Task<MissingTicketProbe?> ProbeMissingTicketAsync(string ticketCode, CancellationToken cancellationToken) =>
            ProbeHandler?.Invoke(ticketCode, cancellationToken) ?? Task.FromResult<MissingTicketProbe?>(null);
        public Task BeginLoginRecoveryAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MemoryStore : ITicketStore
    {
        public int CleanupCallCount { get; private set; }
        public Dictionary<string, TicketSnapshot> InitialSnapshots { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public List<TicketEvent> SavedEvents { get; } = [];
        public List<TicketSnapshot> SavedSnapshots { get; } = [];
        public List<string> SavedMessages { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<string, TicketSnapshot>> LoadActiveSnapshotsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, TicketSnapshot>>(
                new Dictionary<string, TicketSnapshot>(InitialSnapshots, StringComparer.OrdinalIgnoreCase));
        public Task SaveSnapshotAsync(TicketSnapshot snapshot, CancellationToken cancellationToken)
        {
            SavedSnapshots.Add(snapshot);
            return Task.CompletedTask;
        }
        public Task SaveSnapshotsAsync(IReadOnlyList<TicketSnapshot> snapshots, CancellationToken cancellationToken)
        {
            SavedSnapshots.AddRange(snapshots);
            return Task.CompletedTask;
        }
        public Task SaveEventAsync(TicketEvent ticketEvent, CancellationToken cancellationToken)
        {
            SavedEvents.Add(ticketEvent);
            return Task.CompletedTask;
        }
        public Task<bool> EventExistsAsync(string eventKey, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task EnqueueNotificationAsync(TicketEvent ticketEvent, string message, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveEventAndEnqueueNotificationAsync(TicketEvent ticketEvent, string? message, CancellationToken cancellationToken)
        {
            SavedEvents.Add(ticketEvent);
            if (!string.IsNullOrWhiteSpace(message)) SavedMessages.Add(message);
            return Task.CompletedTask;
        }
        public Task SaveSnapshotAndEventsAsync(TicketSnapshot snapshot,
            IReadOnlyList<(TicketEvent Event, string? Message)> events, CancellationToken cancellationToken)
        {
            SavedSnapshots.Add(snapshot);
            SavedEvents.AddRange(events.Select(item => item.Event));
            SavedMessages.AddRange(events.Where(item => !string.IsNullOrWhiteSpace(item.Message))
                .Select(item => item.Message!));
            return Task.CompletedTask;
        }
        public HashSet<(string Code, string Type, string Disc)> RecordedNotifications { get; } = [];
        public List<string> MarkedTerminalCodes { get; } = [];
        public Task MarkTerminalAsync(string code, DateTimeOffset terminalAt, CancellationToken cancellationToken)
        {
            MarkedTerminalCodes.Add(code);
            return Task.CompletedTask;
        }
        public Task<bool> HasNotificationAsync(string ticketCode, string notificationType, string discriminator, CancellationToken cancellationToken) =>
            Task.FromResult(RecordedNotifications.Contains((ticketCode, notificationType, discriminator)));
        public Task RecordNotificationAsync(string ticketCode, string notificationType, string discriminator, CancellationToken cancellationToken)
        {
            RecordedNotifications.Add((ticketCode, notificationType, discriminator));
            return Task.CompletedTask;
        }
        public Task CleanupAsync(int retentionDays, CancellationToken cancellationToken)
        {
            CleanupCallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class NullSender : INotificationSender
    {
        public int SendPendingCallCount { get; private set; }

        public void Signal() => SendPendingCallCount++;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }
}
