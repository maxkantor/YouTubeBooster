using System.Reflection;
using Amazon.SimpleEmail;
using Amazon.SimpleEmail.Model;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Xunit;
using YouTubeBoosterAi.Api;

namespace YouTubeBoosterAi.Api.Tests;

/// <summary>
/// Section 10 mandatory regression tests reproducing the December 10–11, 2026
/// controlled recovery bounce-pause regression and verifying permanent recovery-state precedence,
/// SES/SNS event timing, deduplication, midnight rollover, suppression enforcement,
/// and follow-up message counter reconciliation.
/// </summary>
public sealed class ControlledRecoveryRegressionTests
{
    private const string Campaign = CreatorAcquisitionCampaigns.Cook001;

    private static AcqProspectRecord MakeProspect(
        string id,
        string email,
        string handle,
        string channelId,
        string outreachStatus = "approved",
        string suppressionStatus = "none",
        DateTimeOffset? lastContactedAt = null,
        DateTimeOffset? deliverabilityEventAt = null,
        DateTimeOffset? updatedAt = null,
        int followUpStep = 0,
        string? lastSesMessageId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var token = ("tok" + id.Replace("-", "")).PadRight(32, 'a')[..32];
        var observation = "12 of your last 20 public videos have very short descriptions for search.";
        var improvement = "For example, on \"Chicken stew,\" we'd test putting the dish and main benefit earlier.";
        var copy = CreatorAcquisitionCopy.Build(
            "A", "Cooking " + id, "Cooking " + id, observation, improvement,
            $"https://youtubeboosterai.com/api/public/acq/go/{token}");
        var row = new AcqProspectRecord(
            ProspectId: id,
            ChannelName: "Cooking " + id,
            Handle: handle,
            ChannelUrl: "https://www.youtube.com/" + handle,
            ChannelId: channelId,
            PrimaryNiche: "cooking",
            Language: "en",
            Country: "US",
            SubscriberCount: 35_000,
            VideoCount: 140,
            RecentUploadAt: now.AddDays(-3),
            CadenceDays: 5,
            TypicalViewRange: "8000",
            OfficialWebsite: "https://example-cooking.test",
            PublicBusinessEmail: email,
            ContactSourceUrl: "https://example-cooking.test/contact",
            ContactVerifiedAt: now.AddDays(-2),
            ContactType: "business",
            ChannelFitScore: 25,
            AuditOpportunityScore: 25,
            PurchaseLikelihoodScore: 20,
            PriorityScore: 87,
            InspectionStatus: "completed",
            OutreachStatus: outreachStatus,
            LastContactedAt: lastContactedAt,
            SuppressionStatus: suppressionStatus,
            Campaign: Campaign,
            TrackedPath: $"/api/public/acq/go/{token}",
            OpaqueToken: token,
            InspectedUrl: "https://www.youtube.com/" + handle,
            EvidenceAt: now.AddDays(-2),
            Observation: observation,
            SuggestedImprovement: improvement,
            EvidenceSummary: "thin descriptions",
            Subject: copy.Subject,
            Body: copy.Body,
            ContentHash: null,
            ApprovalId: outreachStatus == "approved" ? "APR-AUTO" : null,
            TicketId: null,
            Notes: null,
            CreatedAt: now.AddDays(-60),
            UpdatedAt: updatedAt ?? now.AddDays(-47),
            PreviewPlaceholder: false,
            EmailVariant: "A",
            CohortRunId: null,
            LastSesMessageId: lastSesMessageId,
            WeakDescriptionCount: 6,
            TitleIssueCount: 5,
            SampleSize: 12,
            FollowUpStep: followUpStep,
            ApprovedBy: outreachStatus == "approved" ? "auto" : null,
            ApprovedAt: outreachStatus == "approved" ? now.AddDays(-1) : null,
            AdminAttestedContact: true,
            DeliverabilityEventAt: deliverabilityEventAt);
        var stamped = row with
        {
            SampleSize = 20,
            WeakDescriptionCount = 12,
            TitleIssueCount = 2,
            ExampleVideoTitle = "Chicken stew",
            FindingType = "DESCRIPTION_DEPTH",
            TemplateVersion = CreatorAcquisitionCopy.TemplateVersion,
            SubjectVariant = "A",
            MessageVariant = "personalized_audit_v1",
            AuditGeneratedAt = now,
            AnalysisTimestamp = now,
            AnalysisVersion = CreatorAcquisitionOpportunity.AnalysisVersion,
            AnalyzedVideoId = "vid-" + id,
            AnalyzedVideoTitle = "Chicken stew",
            AnalyzedVideoUrl = "https://www.youtube.com/watch?v=vid12345678"
        };
        var baseScore = CreatorAcquisitionScoring.Score(new AcqScoreInput(
            stamped.SubscriberCount, stamped.RecentUploadAt, now,
            stamped.WeakDescriptionCount, stamped.TitleIssueCount, stamped.SampleSize,
            true, true, "en", true, false, false, false, false));
        var opp = CreatorAcquisitionOpportunity.Build(
            baseScore, stamped.WeakDescriptionCount, stamped.TitleIssueCount, stamped.SampleSize,
            stamped.ExampleVideoTitle, stamped.FindingType, "en");
        stamped = stamped with
        {
            OpportunityEvidenceJson = CreatorAcquisitionOpportunity.ToJson(opp),
            PersonalizationConfidence = opp.PersonalizationConfidence,
            PrimaryOpportunity = opp.PrimaryOpportunity,
            PriorityScore = Math.Max(85, opp.Score)
        };
        return stamped with { ContentHash = CreatorAcquisitionScoring.ContentHash(stamped with { ContentHash = null }) };
    }

    private static (CreatorAcquisitionService Svc, SesProbe Ses) CreateService(ICreatorAcquisitionStore store)
    {
        var (sesClient, sesProbe) = SesProbe.Create();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:PublicSiteUrl"] = "https://youtubeboosterai.com",
                ["App:PublicApiUrl"] = "https://yri8sw6k1h.execute-api.us-east-1.amazonaws.com",
                ["CreatorAcquisition:MarketingSendingEnabled"] = "true"
            })
            .Build();
        var svc = new CreatorAcquisitionService(
            store,
            new InMemoryAppDataStore(new EphemeralDataProtectionProvider()),
            new FakeDemo(),
            sesClient,
            new SendingSecrets(),
            cfg,
            new FakeDashboard(),
            new FakeHttpFactory());
        return (svc, sesProbe);
    }

    /// <summary>
    /// Exact reproduction of the Dec 10–11, 2026 production regression:
    /// - Historical Oct 24 bounce on @itdoesnttastelikechicken across 2 duplicate rows with DeliverabilityEventAt == null.
    /// - Controlled recovery authorized (Step 1, max 2/day), 2 recovery messages delivered on Dec 10.
    /// - Scheduled job re-inspects @itdoesnttastelikechicken (formerly overwriting UpdatedAt) + runs Rescore.
    /// - Multiple consecutive weekday-send evaluations + health reconciliations run.
    /// MUST stay in CONTROLLED_RECOVERY and NEVER recreate SAFETY_PAUSED / bounce_rate.
    /// </summary>
    [Fact]
    public async Task ExactDec10Dec11Reproduction_PreExistingHistoricalBounceAndReInspect_NeverRecreatesSafetyPause()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, ses) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        // 1) Duplicate prospect rows for the 47-day-old bounced creator, both missing DeliverabilityEventAt.
        var bouncedRow1 = MakeProspect(
            "COOK-001-d90e7418",
            "sam@itdoesnttastelikechicken.com",
            "@itdoesnttastelikechicken",
            "UColdbounce1",
            outreachStatus: "bounced",
            suppressionStatus: "bounced",
            lastContactedAt: now.AddDays(-47),
            deliverabilityEventAt: null,
            updatedAt: now.AddHours(-18), // already touched earlier on Dec 10
            lastSesMessageId: "ses-oct24-bounce");
        var bouncedRow2 = MakeProspect(
            "COOK-001-37c9c167",
            "sam@itdoesnttastelikechicken.com",
            "@itdoesnttastelikechicken",
            "UColdbounce2",
            outreachStatus: "delivered",
            suppressionStatus: "bounced",
            lastContactedAt: now.AddDays(-66),
            deliverabilityEventAt: null,
            updatedAt: now.AddDays(-66),
            lastSesMessageId: "ses-oct05-delivered");
        await store.UpsertProspectAsync(bouncedRow1, CancellationToken.None);
        await store.UpsertProspectAsync(bouncedRow2, CancellationToken.None);
        await store.SaveCohortRunAsync(
            "SYSTEM",
            AcqSendGuard.SuppressionLedgerRunId("sam@itdoesnttastelikechicken.com"),
            AcqSendGuard.FormatLedger(new AcqSuppressionRecord("sam@itdoesnttastelikechicken.com", "BOUNCED", now.AddDays(-47), "ses")),
            CancellationToken.None);

        // Two Dec 10 recovery recipients already delivered cleanly.
        await store.UpsertProspectAsync(MakeProspect(
            "COOK-001-3e7833e4",
            "mummy@recipes.test",
            "@exhibitingmummysrecipes",
            "UCrec1",
            outreachStatus: "delivered",
            suppressionStatus: "none",
            lastContactedAt: now.AddHours(-10),
            deliverabilityEventAt: now.AddHours(-10),
            updatedAt: now.AddHours(-10),
            followUpStep: 2,
            lastSesMessageId: "ses-rec-1"), CancellationToken.None);
        await store.UpsertProspectAsync(MakeProspect(
            "COOK-001-5a1a46d0",
            "bacchat@kitchen.test",
            "@bacchatkitchenrecipe",
            "UCrec2",
            outreachStatus: "delivered",
            suppressionStatus: "none",
            lastContactedAt: now.AddHours(-10),
            deliverabilityEventAt: now.AddHours(-10),
            updatedAt: now.AddHours(-10),
            followUpStep: 2,
            lastSesMessageId: "ses-rec-2"), CancellationToken.None);

        // 2) Authorize controlled recovery (Step 1, max 2/day).
        var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
        Assert.True(auth.Authorized, auth.Error);
        var persistedRec = await store.GetControlledRecoveryAsync(Campaign, CancellationToken.None);
        Assert.NotNull(persistedRec);
        Assert.True(persistedRec!.Active);
        Assert.Equal(1, persistedRec.Step);
        Assert.NotNull(persistedRec.BaselineAdverseStatuses);
        Assert.NotEmpty(persistedRec.BaselineAdverseStatuses!);

        // 3) Cron re-inspects @itdoesnttastelikechicken from CSV (exact Dec 11 06:29:15Z trigger!).
        var inspected = await svc.InspectAndUpsertAsync(
            new AcqUpsertProspectRequest(
                ChannelInput: "https://www.youtube.com/@itdoesnttastelikechicken",
                PrimaryNiche: "cooking",
                Campaign: Campaign,
                Language: "en",
                OfficialWebsite: "https://itdoesnttastelikechicken.com",
                PublicBusinessEmail: "sam@itdoesnttastelikechicken.com",
                ContactSourceUrl: "https://itdoesnttastelikechicken.com/contact",
                ContactType: "public_business_email",
                Notes: "re-inspected by cron",
                SkipContactResearch: true),
            CancellationToken.None);
        Assert.Equal("bounced", inspected.SuppressionStatus);
        // Must not mutate UpdatedAt of an already-suppressed prospect!
        var row2After = await store.GetProspectAsync("COOK-001-37c9c167", CancellationToken.None);
        Assert.Equal(bouncedRow2.UpdatedAt, row2After!.UpdatedAt);

        // Also run MigrateRescoreAsync — must NOT touch suppressed records.
        await svc.MigrateRescoreAsync(200, CancellationToken.None);
        row2After = await store.GetProspectAsync("COOK-001-37c9c167", CancellationToken.None);
        Assert.Equal(bouncedRow2.UpdatedAt, row2After!.UpdatedAt);

        // 4) Run 3 consecutive scheduled executions + health reconciliations.
        for (var i = 0; i < 3; i++)
        {
            var run = await svc.RunWeekdaySendAsync(Campaign, CancellationToken.None, dryRunOverride: true);
            Assert.NotEqual("DELIVERABILITY_PAUSE", run.StopReason);
            Assert.NotEqual("bounce_rate", run.RampBlockReason);
            Assert.DoesNotContain(run.Reasons, r => r.StartsWith("health_stop:", StringComparison.OrdinalIgnoreCase));

            var deliv = await svc.EvaluateDeliverabilityAsync(Campaign, CancellationToken.None);
            Assert.True(deliv.ControlledRecoveryActive, $"Iteration {i}: recovery unexpectedly halted");
            Assert.Equal(1, deliv.ControlledRecoveryStep);
            Assert.Equal("CONTROLLED_RECOVERY", deliv.AcquisitionStatus);
            Assert.Equal(2, deliv.EffectiveDispatchCapacity);

            var flags = await store.GetCampaignFlagsAsync(Campaign, CancellationToken.None);
            Assert.False(flags.ComplaintPause, $"Iteration {i}: ComplaintPause unexpectedly latched");
            Assert.True(flags.SendingEnabled);

            var ramp = await store.GetRampAsync(Campaign, CancellationToken.None);
            Assert.Null(ramp.BlockReason);
        }

        // Historical bounce remains visible in lifetime statistics (never erased or concealed).
        var finalDeliv = await svc.EvaluateDeliverabilityAsync(Campaign, CancellationToken.None);
        Assert.Equal(1, finalDeliv.LifetimeUniqueBounced);
        Assert.Equal(0, ses.SendRawCalls); // dryRun sent nothing
    }

    [Fact]
    public async Task ControlledRecovery_WithPreExistingRollingBounce_AndInsufficientSample_RemainsActive()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, ses) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        // Pre-existing bounce 10 days ago (inside 30d rolling window!) with small sample.
        await store.UpsertProspectAsync(MakeProspect(
            "p-old-bounce",
            "oldbounce@creator.test",
            "@oldbounce",
            "UColdb",
            outreachStatus: "bounced",
            suppressionStatus: "bounced",
            lastContactedAt: now.AddDays(-10),
            deliverabilityEventAt: now.AddDays(-10),
            updatedAt: now.AddDays(-10),
            lastSesMessageId: "ses-old-b"), CancellationToken.None);

        await store.UpsertProspectAsync(MakeProspect(
            "p-ready-1",
            "fresh1@creator.test",
            "@fresh1",
            "UCfresh1"), CancellationToken.None);
        await store.UpsertProspectAsync(MakeProspect(
            "p-ready-2",
            "fresh2@creator.test",
            "@fresh2",
            "UCfresh2"), CancellationToken.None);
        await svc.PromoteAutomaticReadyDraftsAsync(Campaign, null, CancellationToken.None);

        var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
        Assert.True(auth.Authorized, auth.Error);

        // Execute weekday send: must NOT pause on the pre-existing rolling bounce; sends up to Step 1 cap (2/day).
        var run = await svc.RunWeekdaySendAsync(Campaign, CancellationToken.None, dryRunOverride: false);
        Assert.Equal(2, run.Sent);
        Assert.Equal(2, ses.SendRawCalls);
        Assert.NotEqual("DELIVERABILITY_PAUSE", run.StopReason);
        Assert.NotEqual("bounce_rate", run.RampBlockReason);

        var deliv = await svc.EvaluateDeliverabilityAsync(Campaign, CancellationToken.None);
        Assert.True(deliv.ControlledRecoveryActive);
        Assert.Equal("INSUFFICIENT_SAMPLE", deliv.Reason);
        Assert.Equal(1, deliv.UniqueBounced); // pre-existing rolling bounce preserved in rolling stats!
        Assert.Equal(1, deliv.LifetimeUniqueBounced);
        Assert.Equal("CONTROLLED_RECOVERY", deliv.AcquisitionStatus);
    }

    [Fact]
    public async Task HistoricalBounceEventReplay_AndDuplicateSnsNotifications_DoNotHaltRecoveryOrDoubleCount()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, _) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        await store.UpsertProspectAsync(MakeProspect(
            "p-hist-bounce",
            "hist@creator.test",
            "@histbounce",
            "UChistb",
            outreachStatus: "bounced",
            suppressionStatus: "bounced",
            lastContactedAt: now.AddDays(-47),
            deliverabilityEventAt: now.AddDays(-47),
            updatedAt: now.AddDays(-47),
            lastSesMessageId: "ses-hist-b"), CancellationToken.None);

        await store.UpsertProspectAsync(MakeProspect(
            "p-rec-1",
            "rec1@creator.test",
            "@rec1",
            "UCrec1",
            outreachStatus: "sent",
            suppressionStatus: "none",
            lastContactedAt: now.AddMinutes(-5),
            updatedAt: now.AddMinutes(-5),
            lastSesMessageId: "ses-rec-1"), CancellationToken.None);

        var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
        Assert.True(auth.Authorized, auth.Error);

        // 1) Replay historical bounce SNS event (47d old, already suppressed).
        var replay = await svc.ApplySesEventResolvedAsync(
            "p-hist-bounce", null, "ses-hist-b", "hist@creator.test", "bounce",
            CancellationToken.None, sesEventAt: now.AddDays(-47));
        Assert.True(replay);

        // Recovery MUST remain active!
        var rec = await store.GetControlledRecoveryAsync(Campaign, CancellationToken.None);
        Assert.NotNull(rec);
        Assert.True(rec!.Active);
        var flags = await store.GetCampaignFlagsAsync(Campaign, CancellationToken.None);
        Assert.False(flags.ComplaintPause);

        // 2) Duplicate SNS delivery notifications for the recovery message.
        await svc.ApplySesEventResolvedAsync(
            "p-rec-1", null, "ses-rec-1", "rec1@creator.test", "delivery",
            CancellationToken.None, sesEventAt: now.AddMinutes(-4));
        await svc.ApplySesEventResolvedAsync(
            "p-rec-1", null, "ses-rec-1", "rec1@creator.test", "delivery",
            CancellationToken.None, sesEventAt: now.AddMinutes(-4));

        // Delivery claim must be deduplicated to 1.
        var ledger = await store.GetSesLedgerCountsAsync(CancellationToken.None);
        Assert.Equal(1, ledger.ConfirmedDeliveryEvents);
        rec = await store.GetControlledRecoveryAsync(Campaign, CancellationToken.None);
        Assert.True(rec!.Active);
    }

    [Fact]
    public async Task DelayedAdverseEvent_Within30dWindowOnPreviouslyUnsuppressedRecipient_HaltsRecoveryConservatively()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, _) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        // Sent 3 days before recovery, was NOT bounced at authorization time.
        await store.UpsertProspectAsync(MakeProspect(
            "p-delayed",
            "delayed@creator.test",
            "@delayed",
            "UCdelayed",
            outreachStatus: "sent",
            suppressionStatus: "none",
            lastContactedAt: now.AddDays(-3),
            updatedAt: now.AddDays(-3),
            lastSesMessageId: "ses-delayed-1"), CancellationToken.None);

        var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
        Assert.True(auth.Authorized, auth.Error);

        // Delayed bounce arrives during recovery with a timestamp 2 days ago (within 30d window).
        await svc.ApplySesEventResolvedAsync(
            "p-delayed", null, "ses-delayed-1", "delayed@creator.test", "bounce",
            CancellationToken.None, sesEventAt: now.AddDays(-2));

        // Must conservatively halt recovery and permanently suppress recipient!
        var rec = await store.GetControlledRecoveryAsync(Campaign, CancellationToken.None);
        Assert.False(rec!.Active);
        Assert.Equal("bounce_rate", rec.StopReason);
        var flags = await store.GetCampaignFlagsAsync(Campaign, CancellationToken.None);
        Assert.True(flags.ComplaintPause);
        var sup = await store.GetCohortRunAsync("SYSTEM", AcqSendGuard.SuppressionLedgerRunId("delayed@creator.test"), CancellationToken.None);
        Assert.NotNull(sup);
    }

    [Fact]
    public async Task GenuineNewRecoveryPeriodBounce_Complaint_AndUnsubscribe_ImmediatelyHaltRecovery()
    {
        foreach (var (eventKind, expectedReason) in new[]
        {
            ("bounce", "bounce_rate"),
            ("complaint", "complaint_rate"),
            ("unsubscribe", "unsubscribe_rate")
        })
        {
            var store = new InMemoryCreatorAcquisitionStore();
            var (svc, _) = CreateService(store);
            await svc.EnsureCook001PersistedAsync(CancellationToken.None);
            var now = DateTimeOffset.UtcNow;

            var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
            Assert.True(auth.Authorized, auth.Error);

            var email = $"new-{eventKind}@creator.test";
            await store.UpsertProspectAsync(MakeProspect(
                "p-new",
                email,
                "@new" + eventKind,
                "UCnew" + eventKind,
                outreachStatus: "sent",
                suppressionStatus: "none",
                lastContactedAt: now.AddSeconds(1),
                updatedAt: now.AddSeconds(1),
                lastSesMessageId: "ses-new-" + eventKind), CancellationToken.None);

            if (eventKind == "unsubscribe")
            {
                await svc.UnsubscribeAsync(email, CancellationToken.None);
            }
            else
            {
                await svc.ApplySesEventResolvedAsync(
                    "p-new", null, "ses-new-" + eventKind, email, eventKind,
                    CancellationToken.None, sesEventAt: now.AddSeconds(2));
            }

            var rec = await store.GetControlledRecoveryAsync(Campaign, CancellationToken.None);
            Assert.False(rec!.Active, $"{eventKind} must halt recovery immediately");
            Assert.Equal(expectedReason, rec.StopReason);

            var flags = await store.GetCampaignFlagsAsync(Campaign, CancellationToken.None);
            Assert.True(flags.ComplaintPause, $"{eventKind} must latch ComplaintPause");

            var ramp = await store.GetRampAsync(Campaign, CancellationToken.None);
            Assert.Equal(expectedReason, ramp.BlockReason);

            var sup = await store.GetCohortRunAsync("SYSTEM", AcqSendGuard.SuppressionLedgerRunId(email), CancellationToken.None);
            Assert.NotNull(sup);
        }
    }

    [Fact]
    public void RecoveryState_AcrossMidnight_And72hStepProgression_Advances2To5To10()
    {
        var authAt = new DateTimeOffset(2026, 12, 10, 19, 54, 44, TimeSpan.Zero);
        var oldBounce = MakeProspect(
            "p-old", "old@x.test", "@old", "UCold",
            outreachStatus: "bounced", suppressionStatus: "bounced",
            lastContactedAt: authAt.AddDays(-47), deliverabilityEventAt: authAt.AddDays(-47), updatedAt: authAt.AddDays(-47));
        var baseline = OutreachPolicy.CaptureBaselineAdverseStatuses([oldBounce]);

        var state = new AcqControlledRecoveryState(
            Active: true, Step: 1, AuthorizedAt: authAt, AuthorizedBy: "owner",
            StepStartedAt: authAt, LastAdvancedAt: null, StopReason: null, StoppedAt: null,
            BaselineAdverseStatuses: baseline);

        var rec1 = MakeProspect(
            "p-r1", "r1@x.test", "@r1", "UCr1",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: authAt.AddMinutes(1), deliverabilityEventAt: authAt.AddMinutes(1), updatedAt: authAt.AddMinutes(1));
        var rec2 = MakeProspect(
            "p-r2", "r2@x.test", "@r2", "UCr2",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: authAt.AddMinutes(2), deliverabilityEventAt: authAt.AddMinutes(2), updatedAt: authAt.AddMinutes(2));

        // Next day after midnight ET (Dec 11 06:29Z — ~10.5h after auth): still Step 1, cap 2/day, active!
        var day2 = new DateTimeOffset(2026, 12, 11, 6, 29, 23, TimeSpan.Zero);
        var healthDay2 = OutreachPolicy.HealthFromProspects([oldBounce, rec1, rec2], day2);
        var (nextDay2, exitedDay2, stoppedDay2) = OutreachPolicy.EvaluateControlledRecovery(state, [oldBounce, rec1, rec2], healthDay2, day2);
        Assert.True(nextDay2.Active);
        Assert.False(exitedDay2);
        Assert.Null(stoppedDay2);
        Assert.Equal(1, nextDay2.Step);
        Assert.Equal(2, OutreachPolicy.ControlledRecoveryDailyCap(nextDay2.Step));

        // After 72h observation with confirmed delivery -> advances to Step 2 (max 5/day).
        var day4 = authAt.AddHours(73);
        var healthDay4 = OutreachPolicy.HealthFromProspects([oldBounce, rec1, rec2], day4);
        var (nextDay4, exitedDay4, stoppedDay4) = OutreachPolicy.EvaluateControlledRecovery(nextDay2, [oldBounce, rec1, rec2], healthDay4, day4);
        Assert.True(nextDay4.Active);
        Assert.False(exitedDay4);
        Assert.Null(stoppedDay4);
        Assert.Equal(2, nextDay4.Step);
        Assert.Equal(5, OutreachPolicy.ControlledRecoveryDailyCap(nextDay4.Step));

        // Step 2 delivery + another 72h -> advances to Step 3 (max 10/day).
        var rec3 = MakeProspect(
            "p-r3", "r3@x.test", "@r3", "UCr3",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: day4.AddHours(1), deliverabilityEventAt: day4.AddHours(1), updatedAt: day4.AddHours(1));
        var day7 = day4.AddHours(73);
        var healthDay7 = OutreachPolicy.HealthFromProspects([oldBounce, rec1, rec2, rec3], day7);
        var (nextDay7, exitedDay7, stoppedDay7) = OutreachPolicy.EvaluateControlledRecovery(nextDay4, [oldBounce, rec1, rec2, rec3], healthDay7, day7);
        Assert.True(nextDay7.Active);
        Assert.False(exitedDay7);
        Assert.Null(stoppedDay7);
        Assert.Equal(3, nextDay7.Step);
        Assert.Equal(10, OutreachPolicy.ControlledRecoveryDailyCap(nextDay7.Step));
    }

    [Fact]
    public async Task FollowUpMessageCounters_DistinguishRecipientsMessagesAndDeliveries_AndPreserveDedupe()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, _) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        // 2 unique recipients, 1 of them has a duplicate prospect row (mirrors COOK-001 production!).
        // Both already delivered on initial + follow-up #1, and then received follow-up #2 on Dec 10.
        var p1 = MakeProspect(
            "p1", "a@cook.test", "@a", "UCa",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: now.AddHours(-1), deliverabilityEventAt: now.AddHours(-1),
            followUpStep: 2, lastSesMessageId: "ses-a-fu2");
        var p1Dup = MakeProspect(
            "p1-dup", "a@cook.test", "@a", "UCa-dup",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: now.AddDays(-20), deliverabilityEventAt: now.AddDays(-20),
            followUpStep: 0, lastSesMessageId: "ses-a-init");
        var p2 = MakeProspect(
            "p2", "b@cook.test", "@b", "UCb",
            outreachStatus: "delivered", suppressionStatus: "none",
            lastContactedAt: now.AddHours(-1), deliverabilityEventAt: now.AddHours(-1),
            followUpStep: 2, lastSesMessageId: "ses-b-fu2");
        await store.UpsertProspectAsync(p1, CancellationToken.None);
        await store.UpsertProspectAsync(p1Dup, CancellationToken.None);
        await store.UpsertProspectAsync(p2, CancellationToken.None);

        // Apply delivery events (including a duplicate for ses-a-fu2).
        await svc.ApplySesEventResolvedAsync("p1-dup", null, "ses-a-init", "a@cook.test", "delivery", CancellationToken.None);
        await svc.ApplySesEventResolvedAsync("p1", null, "ses-a-fu2", "a@cook.test", "delivery", CancellationToken.None);
        await svc.ApplySesEventResolvedAsync("p1", null, "ses-a-fu2", "a@cook.test", "delivery", CancellationToken.None); // dup
        await svc.ApplySesEventResolvedAsync("p2", null, "ses-b-fu2", "b@cook.test", "delivery", CancellationToken.None);

        var prospects = await store.ListProspectsAsync(CancellationToken.None);
        var ledger = await store.GetSesLedgerCountsAsync(CancellationToken.None);
        var counters = OutreachPolicy.ComputeMessageCounters(prospects, ledger);

        Assert.Equal(2, counters.UniqueContactedRecipients);
        Assert.Equal(3, counters.ContactedProspectRows);
        Assert.Equal(2, counters.InitialOutreachMessages);
        Assert.Equal(4, counters.FollowUpMessages); // 2 + 2
        Assert.Equal(6, counters.TotalSesAcceptedMessages); // 2 + 4
        Assert.Equal(3, counters.IndexedSesMessageRecords);
        Assert.Equal(3, counters.ConfirmedDeliveryEvents); // duplicate collapsed!
        Assert.Equal(2, counters.UniqueDeliveredRecipients);
        Assert.Equal(3, counters.DeliveredProspectRows);
    }

    [Fact]
    public async Task PermanentSuppressionEnforcement_BlocksSuppressedRecipientsDuringControlledRecovery()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var (svc, ses) = CreateService(store);
        await svc.EnsureCook001PersistedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        await store.SaveCohortRunAsync(
            "SYSTEM",
            AcqSendGuard.SuppressionLedgerRunId("suppressed@cook.test"),
            AcqSendGuard.FormatLedger(new AcqSuppressionRecord("suppressed@cook.test", "BOUNCED", now.AddDays(-30), "ses")),
            CancellationToken.None);

        // Attempt to queue a fresh draft for the suppressed email + one clean eligible prospect.
        await store.UpsertProspectAsync(MakeProspect(
            "p-sup", "suppressed@cook.test", "@sup", "UCsup",
            outreachStatus: "approved", suppressionStatus: "none"), CancellationToken.None);
        await store.UpsertProspectAsync(MakeProspect(
            "p-ok", "allowed@cook.test", "@ok", "UCok",
            outreachStatus: "approved", suppressionStatus: "none"), CancellationToken.None);
        await svc.PromoteAutomaticReadyDraftsAsync(Campaign, null, CancellationToken.None);

        var auth = await svc.TryAuthorizeControlledRecoveryAsync(Campaign, "owner", CancellationToken.None);
        Assert.True(auth.Authorized, auth.Error);

        var run = await svc.RunWeekdaySendAsync(Campaign, CancellationToken.None, dryRunOverride: false);
        Assert.Equal(1, run.Sent);
        Assert.Equal(1, ses.SendRawCalls);

        var supAfter = await store.GetProspectAsync("p-sup", CancellationToken.None);
        Assert.Null(supAfter!.LastContactedAt);
        var okAfter = await store.GetProspectAsync("p-ok", CancellationToken.None);
        Assert.NotNull(okAfter!.LastContactedAt);
        Assert.Contains(run.Reasons, r => r.Contains("SUPPRESSION", StringComparison.OrdinalIgnoreCase) || r.Contains("suppressed", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SendingSecrets : ISecretValueProvider
    {
        public Task<string?> GetValueAsync(string name, bool secure, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(name switch
            {
                "outreach/marketing-sending-enabled" => "true",
                "ses/outreach-from-email" or "ses/from-email" => "hello@youtubeboosterai.com",
                "ses/outreach-from-name" => "YouTubeBooster AI",
                "ses/outreach-reply-to" => "hello@youtubeboosterai.com",
                "business/postal-address" => "123 Example St, Wilmington, DE 19801",
                "outreach/unsubscribe-hmac" => "test-hmac-key-for-unsubscribe-tokens-32b",
                _ => null
            });
    }

    private sealed class FakeDemo : IDemoAnalysisService
    {
        public Task<DemoAnalysisResponse> RunDemoAsync(DemoAnalysisRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new DemoAnalysisResponse(
                DemoId: "demo-1",
                ChannelInput: request.ChannelInput,
                ChannelTitle: "It Doesn't Taste Like Chicken",
                ChannelHandle: "@itdoesnttastelikechicken",
                HealthScore: 78,
                Findings: ["Short descriptions on recent cooking videos"],
                PreviewRecommendations: ["Add recipe keywords earlier in titles"],
                GatedInsights: [],
                PaywallMessage: "",
                SubscriberCount: 250_000,
                TotalViews: 10_000_000,
                VideoCount: 300,
                AvgEngagement: 0.05,
                TopVideos: [],
                ChannelId: "UColdbounce2"));
    }

    private sealed class FakeDashboard : IPublicDashboardService
    {
        public Task<PublicChannelAnalyzeResponse> AnalyzeChannelAsync(string channelInput, int days, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<IReadOnlyList<PublicVideoDto>> GetVideosAsync(string channelInput, int maxResults, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PublicVideoDto>>([]);
        public Task<PublicChannelSuggestionsResponse> GetSuggestionsAsync(string channelInput, int topN, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<PublicVideoSeoResponse> GetVideoSeoAsync(string channelInput, string videoId, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<PublicChannelTrafficToolsResponse> GetTrafficToolsAsync(string channelInput, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    private sealed class FakeHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private class SesProbe : DispatchProxy
    {
        public int SendRawCalls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name is "SendRawEmailAsync")
            {
                SendRawCalls++;
                return Task.FromResult(new SendRawEmailResponse { MessageId = "ses-reg-" + SendRawCalls });
            }
            if (targetMethod?.Name == "GetSendQuotaAsync")
                return Task.FromResult(new GetSendQuotaResponse { Max24HourSend = 50000, MaxSendRate = 14, SentLast24Hours = 0 });
            if (targetMethod?.Name == "get_Config")
                return null;
            if (targetMethod?.ReturnType == typeof(void))
                return null;
            if (targetMethod?.ReturnType.IsGenericType == true
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var t = targetMethod.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(t)
                    .Invoke(null, [t.IsValueType ? Activator.CreateInstance(t)! : null]);
            }
            if (targetMethod?.ReturnType == typeof(Task))
                return Task.CompletedTask;
            return targetMethod?.ReturnType.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }

        public static (IAmazonSimpleEmailService Client, SesProbe Probe) Create()
        {
            var client = Create<IAmazonSimpleEmailService, SesProbe>();
            return (client, (SesProbe)(object)client);
        }
    }
}
