using Xunit;
using YouTubeBoosterAi.Api;

namespace YouTubeBoosterAi.Api.Tests;

public class CreatorAcquisitionTests
{
    private static AcqProspectRecord Prospect(
        string id = "COOK-001-P001",
        long subs = 12000,
        DateTimeOffset? recent = null,
        string? email = "hello@example-creator.test",
        string contactType = "business",
        string inspection = "completed",
        int score = 80,
        string? observation = "12 of your last 20 public videos have very short descriptions for search.",
        string? subject = "One idea for Example Cook's YouTube channel",
        string suppression = "none",
        DateTimeOffset? lastContacted = null,
        bool placeholder = false,
        string? approvalId = "APR-1",
        string handle = "@examplecook")
    {
        recent ??= DateTimeOffset.UtcNow.AddDays(-7);
        var token = ("tok" + id).PadRight(32, 'a')[..32];
        var p = new AcqProspectRecord(
            id, "Example Cook", handle, "https://www.youtube.com/@examplecook", "UCexample",
            "cooking", "en", "US", subs, 100, recent, 5, "8k-20k", "https://example-creator.test",
            email, "https://example-creator.test/contact", DateTimeOffset.UtcNow, contactType,
            25, 25, 20, score, inspection, "approved", lastContacted, suppression,
            CreatorAcquisitionCampaigns.Cook001, $"/api/public/acq/go/{token}", token,
            "https://www.youtube.com/@examplecook", DateTimeOffset.UtcNow, observation,
            "For example, on \"Chicken stew,\" we'd test putting the dish and main benefit earlier in the title and adding a short search-focused description.",
            "thin descriptions",
            subject, "body", null, approvalId, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, placeholder);
        var copy = CreatorAcquisitionCopy.Build(
            "A", "Example Cook", "Example Cook", observation ?? "",
            "For example, on \"Chicken stew,\" we'd test putting the dish and main benefit earlier in the title and adding a short search-focused description.",
            $"https://youtubeboosterai.com/api/public/acq/go/{token}");
        var stamped = p with
        {
            SampleSize = 20,
            WeakDescriptionCount = 12,
            TitleIssueCount = 2,
            ExampleVideoTitle = "Chicken stew",
            FindingType = "DESCRIPTION_DEPTH",
            TemplateVersion = CreatorAcquisitionCopy.TemplateVersion,
            SubjectVariant = "A",
            MessageVariant = "personalized_audit_v1",
            Subject = copy.Subject,
            Body = copy.Body,
            AuditGeneratedAt = DateTimeOffset.UtcNow,
            AnalysisTimestamp = DateTimeOffset.UtcNow,
            AnalysisVersion = CreatorAcquisitionOpportunity.AnalysisVersion,
            AnalyzedVideoTitle = "Chicken stew",
            AnalyzedVideoUrl = "https://www.youtube.com/watch?v=example1",
            PrimaryOpportunity = "WEAK_DESCRIPTIONS"
        };
        var baseScore = CreatorAcquisitionScoring.Score(new AcqScoreInput(
            stamped.SubscriberCount, stamped.RecentUploadAt, DateTimeOffset.UtcNow,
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
            PriorityScore = Math.Max(score, opp.Score)
        };
        return stamped with { ContentHash = CreatorAcquisitionScoring.ContentHash(stamped with { ContentHash = null }) };
    }

    private static AcqCampaignState State(bool sending = true) => new(
        sending, false, 5, null, 0,
        "123 Example St, Wilmington, DE 19801",
        "hello@youtubeboosterai.com",
        "YouTubeBooster AI",
        "hello@youtubeboosterai.com",
        "yb-creator-acquisition");

    [Fact]
    public void TargetRange_ScoresInBandOnly()
    {
        var now = DateTimeOffset.UtcNow;
        var inBand = CreatorAcquisitionScoring.Score(new AcqScoreInput(5000, now, now, 12, 8, 20, true, true, "en", true, false, false, false, false));
        var tiny = CreatorAcquisitionScoring.Score(new AcqScoreInput(200, now, now, 12, 8, 20, true, true, "en", true, false, false, false, false));
        var celeb = CreatorAcquisitionScoring.Score(new AcqScoreInput(2_000_000, now, now, 12, 8, 20, true, true, "en", true, false, true, false, false));
        Assert.Equal(18, inBand.TargetRange);
        Assert.Equal(0, tiny.TargetRange);
        Assert.Equal(0, celeb.Total);
        Assert.True(inBand.Total >= 70);
    }

    [Fact]
    public void PackagingScore_DifferentiatesByRatio()
    {
        var now = DateTimeOffset.UtcNow;
        var weak = CreatorAcquisitionScoring.Score(new AcqScoreInput(8000, now, now, 18, 10, 20, true, true, "en", true, false, false, false, false));
        var mild = CreatorAcquisitionScoring.Score(new AcqScoreInput(8000, now, now, 4, 2, 20, true, true, "en", true, false, false, false, false));
        Assert.True(weak.PackagingOpportunity > mild.PackagingOpportunity);
        Assert.NotEqual(weak.Total, mild.Total);
    }

    [Fact]
    public void FollowUpDue_BypassesCooldownGate()
    {
        var now = DateTimeOffset.UtcNow;
        var p = Prospect(lastContacted: now.AddDays(-4), score: 85) with
        {
            FollowUpStep = 0,
            NextFollowUpAt = now.AddHours(-1),
            OutreachStatus = "sent"
        };
        var gate = CreatorAcquisitionScoring.ExplainSendEligibility(p, now, State(), alreadyContacted: true);
        Assert.True(gate.Ok);
        Assert.Equal("ok_follow_up", gate.Reason);
    }

    [Fact]
    public void InitialSend_RequiresApprovalWhenStandingOff()
    {
        var p = Prospect(approvalId: null, score: 85) with { ContentHash = null };
        var gate = CreatorAcquisitionScoring.ExplainSendEligibility(p, DateTimeOffset.UtcNow, State(), false);
        Assert.False(gate.Ok);
        Assert.Equal("not_approved", gate.Reason);
    }

    [Fact]
    public void IsReadyForApproval_RequiresVerifiedDraftNotApproved()
    {
        var ready = Prospect(approvalId: null, score: 85) with
        {
            OutreachStatus = "draft_ready",
            ContentHash = null,
            ContactVerifiedAt = DateTimeOffset.UtcNow
        };
        Assert.True(CreatorAcquisitionScoring.IsReadyForApproval(ready));

        var approved = ready with { OutreachStatus = "approved", ApprovalId = "APR-1" };
        Assert.False(CreatorAcquisitionScoring.IsReadyForApproval(approved));

        var noBody = ready with { Body = null };
        Assert.False(CreatorAcquisitionScoring.IsReadyForApproval(noBody));
    }

    [Fact]
    public void NextWeekdaySendEastern_IsAfterNowOnWeekdayMorning()
    {
        // Wednesday 10:00 ET → next slot 12:00 ET (daytime window 8/10/12/14/16)
        var wed = new DateTimeOffset(2026, 9, 16, 14, 0, 0, TimeSpan.Zero); // ~10am ET
        var next = CreatorAcquisitionScoring.NextWeekdaySendEastern(wed);
        Assert.True(next > CreatorAcquisitionScoring.EasternDate(wed));
        Assert.Equal(12, next.Hour);
        Assert.NotEqual(DayOfWeek.Saturday, next.DayOfWeek);
        Assert.NotEqual(DayOfWeek.Sunday, next.DayOfWeek);
    }

    [Fact]
    public void NextWeekdaySendEastern_SingleHourStillSupported()
    {
        var wed = new DateTimeOffset(2026, 9, 16, 14, 0, 0, TimeSpan.Zero);
        var next = CreatorAcquisitionScoring.NextWeekdaySendEastern(wed, hourEt: 8);
        Assert.Equal(8, next.Hour);
        Assert.Equal(DayOfWeek.Thursday, next.DayOfWeek);
    }

    [Fact]
    public void RecentActivity_RequiresUploadWithin60DaysForEligibility()
    {
        var fresh = Prospect(recent: DateTimeOffset.UtcNow.AddDays(-10));
        var stale = Prospect(recent: DateTimeOffset.UtcNow.AddDays(-90));
        Assert.True(CreatorAcquisitionScoring.ExplainSendEligibility(fresh, DateTimeOffset.UtcNow, State(), false).Ok);
        Assert.Equal("stale_upload", CreatorAcquisitionScoring.ExplainSendEligibility(stale, DateTimeOffset.UtcNow, State(), false).Reason);
    }

    [Fact]
    public async Task Dedup_ByHandleAndUrl()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        var a = Prospect();
        await store.UpsertProspectAsync(a, CancellationToken.None);
        var dup = await store.FindDuplicateAsync(null, a.ChannelUrl, a.Handle, null, CancellationToken.None);
        Assert.NotNull(dup);
        Assert.Equal(a.ProspectId, dup!.ProspectId);
    }

    [Fact]
    public void GuessedEmail_IsRejected()
    {
        Assert.True(CreatorAcquisitionContact.IsGuessed("chef@gmail.com", null));
        Assert.False(CreatorAcquisitionContact.IsGuessed("chef@gmail.com", "https://example-creator.test/contact"));
        Assert.Empty(CreatorAcquisitionContact.ExtractVisibleEmails("mail me at a@b.com", "https://socialblade.com/youtube"));
        var allowed = CreatorAcquisitionContact.ExtractVisibleEmails("Contact: <a href='mailto:hello@brand.test'>hello@brand.test</a>", "https://brand.test/contact");
        Assert.Contains("hello@brand.test", allowed);
    }

    [Fact]
    public void Observation_IsEvidenceBackedAndNotInsulting()
    {
        var obs = CreatorAcquisitionScoring.BuildObservation(2, 14, 20, "Chicken stew");
        Assert.Contains("14 of your last 20", obs);
        Assert.DoesNotContain("failing", obs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("terrible", obs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("guarantee", obs, StringComparison.OrdinalIgnoreCase);
        var fix = CreatorAcquisitionScoring.BuildImprovement(2, 14, "Chicken stew");
        Assert.Contains("For example, on \"Chicken stew,\"", fix);
    }

    [Fact]
    public void BrandCopy_HasNoPersonalSender()
    {
        var (subject, body) = CreatorAcquisitionCopy.Build(
            "A", "Pinch of Yum", "Pinch of Yum",
            "20 of your last 20 public videos have very short descriptions for search.",
            "For example, on \"Chipotle Salmon with Orange Salsa and Aji Verde,\" we'd test putting the dish and main benefit earlier in the title and adding a short search-focused description.",
            "https://youtubeboosterai.com/api/public/acq/go/tok");
        Assert.Equal("Quick idea for Pinch of Yum", subject);
        Assert.Contains("noticed", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No signup required", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("YouTubeBooster AI", body);
        Assert.DoesNotContain("Founder", body);
        Assert.False(CreatorAcquisitionCopy.LooksLikeLegacyPersonalSender(subject, body));
        Assert.True(CreatorAcquisitionCopy.LooksLikeLegacyPersonalSender(
            "x", "Hi,\n\nI ran Foo through YouTubeBooster\n\nMax\nFounder, YouTubeBooster AI"));
    }

    [Fact]
    public void Approval_InvalidatesWhenObservationChanges()
    {
        var p = Prospect();
        var hash = p.ContentHash;
        var edited = p with
        {
            Observation = "18 of your last 20 public videos have very short descriptions for search."
        };
        Assert.NotEqual(hash, CreatorAcquisitionScoring.ContentHash(edited));
        var gate = CreatorAcquisitionScoring.ExplainSendEligibility(
            edited with { ContentHash = hash }, DateTimeOffset.UtcNow, State(), false);
        Assert.Equal("content_hash_changed", gate.Reason);
    }

    [Fact]
    public async Task Idempotency_SecondClaimFails()
    {
        var store = new InMemoryCreatorAcquisitionStore();
        Assert.True(await store.TryClaimIdempotencyAsync("k1", CancellationToken.None));
        Assert.False(await store.TryClaimIdempotencyAsync("k1", CancellationToken.None));
    }

    [Fact]
    public void SuppressionAndUnsubscribe_BlockSend()
    {
        var unsub = Prospect(suppression: "unsubscribed");
        Assert.Equal("suppressed", CreatorAcquisitionScoring.ExplainSendEligibility(unsub, DateTimeOffset.UtcNow, State(), false).Reason);
        var bounce = Prospect(suppression: "bounced");
        Assert.False(CreatorAcquisitionScoring.ExplainSendEligibility(bounce, DateTimeOffset.UtcNow, State(), false).Ok);
    }

    [Fact]
    public void ComplaintPause_BlocksCampaign()
    {
        var paused = State() with { ComplaintPause = true };
        Assert.Equal("complaint_pause", CreatorAcquisitionScoring.ExplainSendEligibility(Prospect(), DateTimeOffset.UtcNow, paused, false).Reason);
    }

    [Fact]
    public void SendingDisabled_NeverSends()
    {
        var gate = CreatorAcquisitionScoring.ExplainSendEligibility(Prospect(), DateTimeOffset.UtcNow, State(false), false);
        Assert.Equal("marketing_sending_disabled", gate.Reason);
    }

    [Fact]
    public void AlreadyContacted_UsesCooldownWindow()
    {
        var p = Prospect(lastContacted: DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Equal("cooldown", CreatorAcquisitionScoring.ExplainSendEligibility(p, DateTimeOffset.UtcNow, State(), true).Reason);
        var cooled = Prospect(lastContacted: DateTimeOffset.UtcNow.AddDays(-15));
        Assert.True(CreatorAcquisitionScoring.ExplainSendEligibility(cooled, DateTimeOffset.UtcNow, State(), true).Ok);
    }

    [Fact]
    public void Automated_CooldownBlocks_ManualAdmin_Allows()
    {
        var p = Prospect(lastContacted: DateTimeOffset.UtcNow.AddDays(-2));
        var auto = CreatorAcquisitionScoring.ExplainSendEligibility(
            p, DateTimeOffset.UtcNow, State(), true, AcqSendMode.Automated);
        var manual = CreatorAcquisitionScoring.ExplainSendEligibility(
            p, DateTimeOffset.UtcNow, State(), true, AcqSendMode.ManualAdmin);
        Assert.False(auto.Ok);
        Assert.Equal("cooldown", auto.Reason);
        Assert.True(manual.Ok);
    }

    [Fact]
    public void ManualAdmin_StillBlocks_UnsubscribedSuppressedAndBounce()
    {
        var unsub = Prospect() with { SuppressionStatus = "unsubscribed" };
        var bounce = Prospect() with { SuppressionStatus = "bounced" };
        var complaint = Prospect() with { SuppressionStatus = "complained" };
        Assert.Equal("suppressed", CreatorAcquisitionScoring.ExplainSendEligibility(
            unsub, DateTimeOffset.UtcNow, State(), false, AcqSendMode.ManualAdmin).Reason);
        Assert.Equal("suppressed", CreatorAcquisitionScoring.ExplainSendEligibility(
            bounce, DateTimeOffset.UtcNow, State(), false, AcqSendMode.ManualAdmin).Reason);
        Assert.Equal("suppressed", CreatorAcquisitionScoring.ExplainSendEligibility(
            complaint, DateTimeOffset.UtcNow, State(), false, AcqSendMode.ManualAdmin).Reason);
    }

    [Fact]
    public void ManualAdmin_StillBlocks_InvalidEmail()
    {
        var p = Prospect(email: null) with { ContactVerifiedAt = null, ContactSourceUrl = null };
        Assert.Equal("public_email_unverified", CreatorAcquisitionScoring.ExplainSendEligibility(
            p, DateTimeOffset.UtcNow, State(), false, AcqSendMode.ManualAdmin).Reason);
    }

    [Fact]
    public void Automated_StillRespectsCooldown_AfterManualModeExists()
    {
        var p = Prospect(lastContacted: DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Equal("cooldown", CreatorAcquisitionScoring.ExplainSendEligibility(
            p, DateTimeOffset.UtcNow, State(), true, AcqSendMode.Automated).Reason);
        Assert.True(CreatorAcquisitionScoring.ExplainSendEligibility(
            p, DateTimeOffset.UtcNow, State(), true, AcqSendMode.ManualAdmin).Ok);
    }

    [Fact]
    public void Mime_IsUtf8AndHasUnsubscribeWithoutPiiTags()
    {
        var mime = CreatorAcquisitionMail.Build(
            Prospect(observation: "12 of your last 20 public videos have very short descriptions for search."),
            State(),
            "https://youtubeboosterai.com",
            "https://youtubeboosterai.com/api/public/acq/unsubscribe?token=abc",
            "https://youtubeboosterai.com/api/public/acq/go/tok");
        Assert.Contains("charset=UTF-8", mime.RawRfc822);
        Assert.Contains("List-Unsubscribe:", mime.RawRfc822);
        Assert.Contains("List-Unsubscribe-Post:", mime.RawRfc822);
        Assert.Contains("Hi,", mime.TextBody);
        Assert.Contains("noticed", mime.TextBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("YouTubeBooster AI", mime.TextBody);
        Assert.Contains("No signup required", mime.TextBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Founder", mime.TextBody);
        Assert.Contains("VIEW YOUR FREE YOUTUBE AUDIT", mime.HtmlBody);
        Assert.DoesNotContain(">https://youtubeboosterai.com/api/public/acq/go/tok<", mime.HtmlBody);
        Assert.Contains("href=\"https://youtubeboosterai.com/api/public/acq/go/tok\"", mime.HtmlBody);
        Assert.Contains("View your free", mime.TextBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", mime.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.False(CreatorAcquisitionMail.TagsContainPii(mime.SesTags));
        Assert.DoesNotContain("hello@example-creator.test", string.Join(',', mime.SesTags.Select(kv => kv.Key + kv.Value)));
        Assert.Equal("YouTubeBooster AI <hello@youtubeboosterai.com>", mime.FromHeader);
        Assert.Equal("hello@youtubeboosterai.com", mime.ReplyTo);
        Assert.Equal(CreatorAcquisitionMail.DefaultFromName, CreatorAcquisitionMail.ResolveFromName("Max from YouTubeBooster"));
    }

    [Fact]
    public void Html_EscapesChannelName()
    {
        var html = CreatorAcquisitionMail.BuildHtml(
            "A <b>x</b>", "Cook & Co", "obs", "fix", "https://x.test/api/public/acq/go/t", "Cook & Co", "https://u.test", "Addr");
        Assert.Contains("Cook &amp; Co", html);
        Assert.DoesNotContain("<b>x</b>", html);
        Assert.Contains("VIEW YOUR FREE YOUTUBE AUDIT", html);
    }

    [Fact]
    public void Mojibake_NeedlesIncludeCommonSequences()
    {
        Assert.Contains("â€™", CreatorAcquisitionMail.MojibakeNeedles);
        Assert.Contains("Â", CreatorAcquisitionMail.MojibakeNeedles);
    }

    [Fact]
    public void Csv_ExcludesEmails()
    {
        var csv = CreatorAcquisitionScoring.SanitizedCsvHeader() + "\n" + CreatorAcquisitionScoring.SanitizedCsvRow(Prospect());
        Assert.False(CreatorAcquisitionScoring.CsvContainsEmail(csv));
        Assert.Equal("verified_public", CreatorAcquisitionScoring.ContactStatusLabel(Prospect()));
        Assert.Contains("Contact route available", CreatorAcquisitionScoring.ContactStatusLabel(Prospect(email: null, contactType: "form_only")));
    }

    [Fact]
    public void TagsSanitize_StripsEmailShapedValues()
    {
        Assert.True(CreatorAcquisitionMail.TagsContainPii(new Dictionary<string, string> { ["to"] = "a@b.com" }));
        Assert.False(CreatorAcquisitionMail.TagsContainPii(new Dictionary<string, string> { ["campaign"] = "COOK-001", ["purpose"] = "creator_acquisition" }));
        Assert.Equal("COOK-001", CreatorAcquisitionMail.SanitizeTag("COOK-001"));
    }

    [Fact]
    public void PlaceholderAndMissingPostal_BlockSend()
    {
        Assert.Equal("preview_placeholder", CreatorAcquisitionScoring.ExplainSendEligibility(Prospect(placeholder: true), DateTimeOffset.UtcNow, State(), false).Reason);
        var noPostal = State() with { PostalAddress = null };
        Assert.Equal("postal_address_missing", CreatorAcquisitionScoring.ExplainSendEligibility(Prospect(), DateTimeOffset.UtcNow, noPostal, false).Reason);
    }

    [Fact]
    public void ParseDemoFindings_ReadsTitleDescriptionCadence()
    {
        var (titles, descriptions, cadence) = CreatorAcquisitionScoring.ParseDemoFindings(
        [
            "8 of the last 20 videos have titles that are likely under-optimized for click-through because they are too short or too long.",
            "14 recent videos have weak descriptions, which is limiting discoverability and clarity for both viewers and search.",
            "The current upload rhythm averages one video every 5.2 days, which supports momentum."
        ]);
        Assert.Equal(8, titles);
        Assert.Equal(14, descriptions);
        Assert.Equal(5.2, cadence);
    }

    [Fact]
    public void PermanentContactExhaustion_NotActionable_AndClassified()
    {
        var now = DateTimeOffset.UtcNow;
        var formOnly = Prospect(email: null) with
        {
            ContactSourceUrl = null,
            ContactVerifiedAt = null,
            ContactType = "form_only",
            ContactResearchStatus = "form_only",
            ContactDiscoveryResult = "form_only",
            ContactResearchAttempts = 2,
            ContactResearchNextAt = now.AddDays(-1)
        };
        Assert.True(CreatorAcquisitionService.IsPermanentContactExhaustion(formOnly));
        Assert.False(CreatorAcquisitionService.IsActionableEmailDiscovery(formOnly, now));
        Assert.Equal("FORM_ONLY", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(formOnly, now));

        var notFound = formOnly with
        {
            ContactType = "none",
            ContactResearchStatus = "not_found",
            ContactDiscoveryResult = "not_found"
        };
        Assert.True(CreatorAcquisitionService.IsPermanentContactExhaustion(notFound));
        Assert.False(CreatorAcquisitionService.IsActionableEmailDiscovery(notFound, now));
        Assert.Equal("CONTACT_NOT_FOUND", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(notFound, now));

        var fresh = Prospect(email: null) with
        {
            ContactSourceUrl = null,
            ContactVerifiedAt = null,
            ContactType = "none",
            ContactResearchStatus = null,
            ContactDiscoveryResult = null,
            ContactResearchAttempts = 0,
            ContactResearchNextAt = null,
            ContactResearchLastAt = null
        };
        Assert.False(CreatorAcquisitionService.IsPermanentContactExhaustion(fresh));
        Assert.True(CreatorAcquisitionService.IsActionableEmailDiscovery(fresh, now));
        Assert.Equal("EMAIL_DISCOVERY_DUE", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(fresh, now));
    }

    [Fact]
    public void TemporaryFetchFailure_RemainsActionableWhenDue()
    {
        var now = DateTimeOffset.UtcNow;
        var temp = Prospect(email: null) with
        {
            ContactSourceUrl = null,
            ContactVerifiedAt = null,
            ContactType = "none",
            ContactResearchStatus = "temporary_fetch_failure",
            ContactDiscoveryResult = "temporary_failure",
            ContactResearchAttempts = 1,
            ContactResearchNextAt = now.AddHours(-1)
        };
        Assert.False(CreatorAcquisitionService.IsPermanentContactExhaustion(temp));
        Assert.True(CreatorAcquisitionService.IsActionableEmailDiscovery(temp, now));
        Assert.Equal("RETRY_LATER", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(temp, now));

        var backoff = temp with { ContactResearchNextAt = now.AddDays(2) };
        Assert.False(CreatorAcquisitionService.IsActionableEmailDiscovery(backoff, now));
        Assert.Equal("RETRY_LATER", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(backoff, now));
    }

    [Fact]
    public void DraftLifecycle_ReconcilesSentCooldownMissingEmailDisqualified()
    {
        var now = DateTimeOffset.UtcNow;
        var state = State();
        var sent = Prospect() with
        {
            LastContactedAt = now.AddDays(-3),
            OutreachStatus = "sent",
            FollowUpStep = 0,
            NextFollowUpAt = now.AddDays(11)
        };
        Assert.Equal("COOLDOWN", AcqProspectLifecycle.ClassifyDraftLifecycle(sent, now, state));

        var followUp = sent with
        {
            LastContactedAt = now.AddDays(-16),
            NextFollowUpAt = now.AddHours(-1),
            FollowUpStep = 0
        };
        var fuBucket = AcqProspectLifecycle.ClassifyDraftLifecycle(followUp, now, state);
        Assert.True(fuBucket is "FOLLOWUP_PENDING" or "SENT" or "COOLDOWN");

        var noEmail = Prospect(email: null) with
        {
            ContactVerifiedAt = null,
            ContactSourceUrl = null,
            ContactType = "none",
            LastContactedAt = null,
            OutreachStatus = "draft_ready"
        };
        Assert.Equal("NO_VALID_EMAIL", AcqProspectLifecycle.ClassifyDraftLifecycle(noEmail, now, state));

        var disqualified = Prospect(subs: 500_000, score: 40) with
        {
            LastContactedAt = null,
            OutreachStatus = "needs_review",
            PriorityScore = 40
        };
        Assert.Equal("DISQUALIFIED", AcqProspectLifecycle.ClassifyDraftLifecycle(disqualified, now, state));

        var tallies = AcqProspectLifecycle.TallyDraftLifecycle(
            new[] { sent, noEmail, disqualified }, now, state);
        Assert.Equal(3, tallies.Values.Sum());
        Assert.True(tallies.ContainsKey("COOLDOWN") || tallies.ContainsKey("SENT"));
        Assert.Equal(1, tallies["NO_VALID_EMAIL"]);
        Assert.Equal(1, tallies["DISQUALIFIED"]);
    }

    [Fact]
    public void OutreachCopy_CtaIsFreeAudit_NotFalseFullRunClaim()
    {
        var copy = CreatorAcquisitionCopy.Build(
            "A", "Chef", "Chef Channel",
            "12 of your last 20 public videos have very short descriptions.",
            "Add search-focused descriptions.",
            "https://youtubeboosterai.com/api/public/acq/go/tok");
        Assert.DoesNotContain("I ran your channel through", copy.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("free audit", copy.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/api/public/acq/go/", copy.Body);
    }

    [Fact]
    public void TrackedUrl_CarriesCookAttribution()
    {
        var url = OutreachPolicy.BuildTrackedUrl(
            "https://youtubeboosterai.com", "opaqueToken123", "COOK-001-P1", "A", "2026-09-30");
        Assert.Contains("utm_campaign=COOK-001", url);
        Assert.Contains("utm_source=outreach", url);
        Assert.Contains("utm_medium=email", url);
        Assert.Contains("yb_oid=opaqueToken123", url);
        Assert.Contains("/api/public/acq/go/", url);
    }
}

public class OutreachPolicyTests
{
    private static AcqProspectRecord Contacted(
        string id,
        string email,
        string suppression,
        DateTimeOffset? lastContacted,
        DateTimeOffset? deliverabilityEventAt = null)
    {
        var token = ("tok" + id).PadRight(32, 'a')[..32];
        var stamp = deliverabilityEventAt ?? lastContacted ?? DateTimeOffset.UtcNow;
        var adverse = suppression is "bounced" or "complained" or "unsubscribed";
        return new AcqProspectRecord(
            id, "Cook", "@cook", "https://www.youtube.com/@cook", "UCcook",
            "cooking", "en", "US", 12000, 100, DateTimeOffset.UtcNow.AddDays(-7), 5, "8k-20k",
            "https://example-creator.test", email, "https://example-creator.test/contact",
            stamp, "business", 25, 25, 20, 80, "completed",
            suppression == "bounced" ? "bounced" : "sent",
            lastContacted, suppression, CreatorAcquisitionCampaigns.Cook001,
            $"/api/public/acq/go/{token}", token, null, null, null, null, null, null, null,
            null, null, null, null, stamp, stamp, false,
            DeliverabilityEventAt: adverse ? stamp : null);
    }

    [Fact]
    public void RollingWindow_ExcludesContactsAndEventsOlderThan30Days()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
            rows.Add(Contacted($"roll-ok{i}", $"ok{i}@ex.test", "none", now.AddDays(-i)));
        // Aged-out unsub (31d) must not keep enforcement paused by itself.
        rows.Add(Contacted("roll-old-unsub", "oldunsub@ex.test", "unsubscribed", now.AddDays(-40), now.AddDays(-31)));
        var rolling = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.Equal(30, rolling.Sent);
        Assert.Equal(0, rolling.Unsubscribes);
        Assert.Equal("ok", rolling.Reason);
        var life = OutreachPolicy.HealthFromProspectsLifetime(rows);
        Assert.Equal(31, life.Sent);
        Assert.Equal(1, life.Unsubscribes);
    }

    [Fact]
    public void RollingWindow_Boundary_IncludesEventAtExactlyCutoff()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var cutoff = now.AddDays(-30);
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
            rows.Add(Contacted($"b{i}", $"b{i}@ex.test", "none", now.AddDays(-1)));
        rows.Add(Contacted("edge", "edge@ex.test", "unsubscribed", cutoff, cutoff));
        var health = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.Equal(31, health.Sent);
        Assert.Equal(1, health.Unsubscribes);
        Assert.Equal("unsubscribe_rate", health.Reason);
    }

    [Fact]
    public void RollingWindow_DelayedUnsubscribe_CountsAfterContactAgesOut()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
            rows.Add(Contacted($"d{i}", $"d{i}@ex.test", "none", now.AddDays(-2)));
        // Contact 40d ago; unsub 5d ago — delayed event stays in numerator.
        rows.Add(Contacted("delayed", "delayed@ex.test", "unsubscribed", now.AddDays(-40), now.AddDays(-5)));
        var health = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.Equal(30, health.Sent);
        Assert.Equal(1, health.Unsubscribes);
        Assert.True(health.UnsubscribeRate is >= OutreachPolicy.UnsubscribeStop);
    }

    [Fact]
    public void RollingWindow_MissingEventTimestamp_FailClosedKeepsAdverseInWindow()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
            rows.Add(Contacted($"m{i}", $"m{i}@ex.test", "none", now.AddDays(-1)));
        var incomplete = Contacted("miss", "miss@ex.test", "unsubscribed", now.AddDays(-1)) with
        {
            DeliverabilityEventAt = null,
            UpdatedAt = default,
            LastContactedAt = now.AddDays(-1)
        };
        // Clear UpdatedAt via default — ResolveAdverseEventAt falls back to LastContactedAt.
        rows.Add(incomplete);
        var withContactFallback = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.Equal(1, withContactFallback.Unsubscribes);

        var noStamp = incomplete with { LastContactedAt = null, UpdatedAt = default, DeliverabilityEventAt = null };
        rows[^1] = noStamp;
        // No timestamps: still counted (fail closed).
        var health = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.Equal(1, health.Unsubscribes);
    }

    [Fact]
    public void RollingWindow_SuppressionRemainsAfterEventAgesOut_LifetimePreserved()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var aged = Contacted("aged", "aged@ex.test", "unsubscribed", now.AddDays(-60), now.AddDays(-45));
        var rolling = OutreachPolicy.HealthFromProspects(new[] { aged }, now);
        Assert.Equal(0, rolling.Sent);
        Assert.Equal(0, rolling.Unsubscribes);
        Assert.Equal("unsubscribed", aged.SuppressionStatus);
        var life = OutreachPolicy.HealthFromProspectsLifetime(new[] { aged });
        Assert.Equal(1, life.Sent);
        Assert.Equal(1, life.Unsubscribes);
    }

    [Fact]
    public void RollingWindow_InsufficientSample_NotHealthyAndEarliestRecoveryCalculable()
    {
        var now = DateTimeOffset.Parse("2026-12-07T12:00:00Z");
        var eventAt = now.AddDays(-10);
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 10; i++)
            rows.Add(Contacted($"s{i}", $"s{i}@ex.test", "none", now.AddDays(-2)));
        rows.Add(Contacted("u1", "u1@ex.test", "unsubscribed", eventAt, eventAt));
        var health = OutreachPolicy.HealthFromProspects(rows, now);
        Assert.False(health.EnoughSample);
        Assert.False(health.Unhealthy);
        Assert.Equal("sample_too_small", health.Reason);

        // After event ages out, still insufficient — earliest recovery is when unsub leaves window.
        var rowsPaused = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
            rowsPaused.Add(Contacted($"p{i}", $"p{i}@ex.test", "none", now.AddDays(-1)));
        rowsPaused.Add(Contacted("hold", "hold@ex.test", "unsubscribed", now.AddDays(-5), now.AddDays(-5)));
        var earliest = OutreachPolicy.EarliestPotentialRecoveryUtc(rowsPaused, now);
        Assert.NotNull(earliest);
        Assert.Equal(now.AddDays(-5).AddDays(30).AddSeconds(1), earliest);
        var atRecovery = OutreachPolicy.HealthFromProspects(rowsPaused, earliest, OutreachPolicy.EnforcementWindowDays);
        Assert.False(atRecovery.Unhealthy);
    }

    [Fact]
    public void BuildSnapshot_InsufficientSample_MarksControlledRecoveryNotFullResume()
    {
        var rolling = OutreachPolicy.HealthFromCounts(10, 0, 0, 1);
        Assert.False(rolling.EnoughSample);
        var life = OutreachPolicy.HealthFromCounts(51, 1, 0, 5);
        var state = new AcqCampaignState(
            MarketingSendingEnabled: true,
            ComplaintPause: true,
            DailyLimit: 100,
            LastSendDayEt: null,
            SentTodayEt: 0,
            PostalAddress: "x",
            FromEmail: "from@test",
            FromName: "YB",
            ReplyTo: "from@test",
            ConfigSet: "yb",
            RampBlockReason: "unsubscribe_rate");
        var snap = CreatorAcquisitionService.BuildDeliverabilitySnapshot(
            CreatorAcquisitionCampaigns.Cook001,
            rolling,
            life,
            state,
            pauseStartedAt: DateTimeOffset.UtcNow.AddDays(-1),
            readyCount: 2,
            needsApproval: 0,
            earliestRecoveryAt: DateTimeOffset.UtcNow.AddDays(20));
        Assert.Equal(AcqAcquisitionStatuses.EligibleForControlledRecovery, snap.AcquisitionStatus);
        Assert.False(snap.ResumeEligible);
        Assert.True(snap.ControlledRecoveryEligible);
        Assert.Equal(0, snap.EffectiveDispatchCapacity);
        Assert.Equal(2, snap.ReadyInventory);
        Assert.Equal(51, snap.LifetimeUniqueContacted);
        Assert.Equal(AcqAcquisitionStatuses.InsufficientSample, snap.Reason);
    }

    [Fact]
    public void DailyLimit_DefaultsToTenAndCapsAtThirty()
    {
        Assert.Equal(10, OutreachPolicy.ClampDailyLimit(10));
        Assert.Equal(30, OutreachPolicy.ClampDailyLimit(99));
        Assert.Equal(10, OutreachPolicy.ResolveDailyLimit(null, null, null, 30));
    }

    [Fact]
    public void Ramp_AdvancesAfterThreeHealthyDays()
    {
        var health = OutreachPolicy.HealthFromCounts(30, 0, 0, 0);
        var d = OutreachPolicy.DecideRamp(10, 3, health, true, 30);
        Assert.True(d.Advance);
        Assert.Equal(20, d.NextStage);
        var d2 = OutreachPolicy.DecideRamp(20, 3, health, true, 30);
        Assert.Equal(30, d2.NextStage);
        var d3 = OutreachPolicy.DecideRamp(30, 3, health, true, 30);
        Assert.False(d3.Advance);
    }

    [Fact]
    public void Ramp_BlockedByBounceAndComplaint()
    {
        var bounce = OutreachPolicy.HealthFromCounts(100, 3, 0, 0);
        Assert.True(bounce.Unhealthy);
        Assert.Equal("bounce_rate", bounce.Reason);
        Assert.False(OutreachPolicy.DecideRamp(10, 3, bounce, true, 30).Advance);
        var complaint = OutreachPolicy.HealthFromCounts(1000, 0, 1, 0);
        Assert.Equal("complaint_rate", complaint.Reason);
        Assert.False(OutreachPolicy.DecideRamp(10, 3, complaint, true, 30).Advance);
    }

    [Fact]
    public void SmallSample_DoesNotRamp()
    {
        var health = OutreachPolicy.HealthFromCounts(2, 0, 0, 0);
        Assert.False(health.EnoughSample);
        Assert.False(OutreachPolicy.DecideRamp(10, 3, health, true, 30).Advance);
        Assert.Equal("sample_too_small", OutreachPolicy.DecideRamp(10, 3, health, true, 30).Reason);
    }

    [Fact]
    public void Cook001LifetimeCounts_TripBounceRateHold_NotSampleTooSmall()
    {
        // Raw row counts (pre-dedupe) still trip bounce when numerator is not deduped.
        var health = OutreachPolicy.HealthFromCounts(sent: 58, bounced: 2, complaints: 0, unsubscribes: 5);
        Assert.True(health.EnoughSample);
        Assert.True(health.Unhealthy);
        Assert.Equal("bounce_rate", health.Reason);
        Assert.NotEqual("sample_too_small", health.Reason);
        // Unsubscribe also exceeds 2%, but bounce wins the reason priority.
        Assert.True(health.UnsubscribeRate is >= OutreachPolicy.UnsubscribeStop);
    }

    [Fact]
    public void IsDeliverabilitySafetyReason_IncludesUnsubscribe()
    {
        Assert.True(OutreachPolicy.IsDeliverabilitySafetyReason("bounce_rate"));
        Assert.True(OutreachPolicy.IsDeliverabilitySafetyReason("complaint_rate"));
        Assert.True(OutreachPolicy.IsDeliverabilitySafetyReason("unsubscribe_rate"));
        Assert.False(OutreachPolicy.IsDeliverabilitySafetyReason("ramp_disabled"));
        Assert.False(OutreachPolicy.IsDeliverabilitySafetyReason("ok"));
        Assert.False(OutreachPolicy.IsDeliverabilitySafetyReason(null));
    }

    [Fact]
    public void AggregateSkipReasons_DistinguishesAdvisoryFromHardStop()
    {
        var advisory = OutreachPolicy.AggregateSkipReasons(["health_advisory:unsubscribe_rate"]);
        Assert.Equal(1, advisory["SAFETY_ADVISORY_UNSUBSCRIBE"]);
        Assert.False(advisory.ContainsKey("SAFETY_PAUSED"));
        Assert.False(advisory.ContainsKey("SAFETY_PAUSED_UNSUBSCRIBE"));

        var hard = OutreachPolicy.AggregateSkipReasons(["health_stop:unsubscribe_rate"]);
        Assert.Equal(1, hard["SAFETY_PAUSED_UNSUBSCRIBE"]);
        Assert.False(hard.ContainsKey("SAFETY_ADVISORY_UNSUBSCRIBE"));

        var bounce = OutreachPolicy.AggregateSkipReasons(["health_stop:bounce_rate"]);
        Assert.Equal(1, bounce["SAFETY_PAUSED_BOUNCE"]);
        var complaint = OutreachPolicy.AggregateSkipReasons(["health_stop:complaint_rate"]);
        Assert.Equal(1, complaint["SAFETY_PAUSED_COMPLAINT"]);
    }

    [Fact]
    public void HealthFromProspects_DedupesDuplicateBounceRowsForSameEmail()
    {
        var contacted = DateTimeOffset.Parse("2026-10-24T21:20:00Z");
        var rows = new List<AcqProspectRecord>
        {
            // Two CRM rows / one email — production COOK-001 bounce inflation case.
            Contacted("COOK-001-37c9c167", "hello@itdoesnttastelikechicken.com", "bounced", contacted.AddDays(-19)),
            Contacted("COOK-001-d90e7418", "hello@itdoesnttastelikechicken.com", "bounced", contacted),
        };
        // 48 additional distinct contacted recipients → 49 unique identities.
        for (var i = 0; i < 48; i++)
        {
            var unsub = i < 5 ? "unsubscribed" : "none";
            rows.Add(Contacted($"COOK-001-ok{i:D3}", $"creator{i}@example-creator.test", unsub, contacted.AddDays(-i - 1)));
        }

        // Lifetime visibility: older contacts still count when windowDays is null.
        var health = OutreachPolicy.HealthFromProspectsLifetime(rows);
        Assert.Equal(49, health.Sent);
        Assert.Equal(1, health.Bounced);
        Assert.Equal(5, health.Unsubscribes);
        Assert.Equal(0, health.Complaints);
        Assert.True(health.EnoughSample);
        // 1/49 ≈ 2.04% < 3% bounce stop; 5/49 ≈ 10.2% ≥ 2% unsub stop.
        Assert.True(health.BounceRate is < OutreachPolicy.BounceStop);
        Assert.True(health.UnsubscribeRate is >= OutreachPolicy.UnsubscribeStop);
        Assert.Equal("unsubscribe_rate", health.Reason);
    }

    [Fact]
    public void HealthFromProspects_DistinctRecipientsStillTripBounceRate()
    {
        var contacted = DateTimeOffset.UtcNow.AddDays(-1);
        var rows = new List<AcqProspectRecord>();
        for (var i = 0; i < 30; i++)
        {
            var suppression = i < 2 ? "bounced" : "none";
            rows.Add(Contacted($"COOK-001-d{i:D3}", $"distinct{i}@example-creator.test", suppression, contacted));
        }

        var health = OutreachPolicy.HealthFromProspects(rows);
        Assert.Equal(30, health.Sent);
        Assert.Equal(2, health.Bounced);
        Assert.Equal("bounce_rate", health.Reason); // 2/30 ≈ 6.67% ≥ 3%
    }

    [Fact]
    public void HealthFromProspects_IgnoresNeverContactedDuplicates()
    {
        var contacted = DateTimeOffset.UtcNow.AddDays(-2);
        var list = new List<AcqProspectRecord>
        {
            Contacted("COOK-001-a", "same@example-creator.test", "bounced", contacted),
            // Never contacted duplicate must not enter denominator or numerator.
            Contacted("COOK-001-b", "same@example-creator.test", "bounced", null),
            Contacted("COOK-001-c", "other@example-creator.test", "none", contacted),
        };
        // 40 contacted identities → 1/40 = 2.5% < 3% bounce stop.
        for (var i = 0; i < 38; i++)
            list.Add(Contacted($"COOK-001-pad{i}", $"pad{i}@example-creator.test", "none", contacted));

        var health = OutreachPolicy.HealthFromProspects(list);
        Assert.Equal(40, health.Sent);
        Assert.Equal(1, health.Bounced);
        Assert.Equal("ok", health.Reason);
        Assert.True(health.BounceRate is < OutreachPolicy.BounceStop);
    }

    [Fact]
    public void Variant_PersistsAndIsDeterministic()
    {
        var a = OutreachPolicy.AssignVariant("COOK-001-P001");
        Assert.Equal(a, OutreachPolicy.AssignVariant("COOK-001-P001"));
        Assert.Equal("A", OutreachPolicy.PersistVariant("A", "COOK-001-P099"));
        Assert.Equal("B", OutreachPolicy.PersistVariant("B", "COOK-001-P001"));
        Assert.Contains(a, new[] { "A", "B" });
    }

    [Fact]
    public void TrackedUrl_HasFounderAttribution()
    {
        var url = OutreachPolicy.BuildTrackedUrl("https://youtubeboosterai.com", "tok", "COOK-001-P001", "A", "2026-08-19");
        Assert.Contains("utm_source=outreach", url);
        Assert.Contains("utm_medium=email", url);
        Assert.Contains("utm_campaign=COOK-001", url);
        Assert.Contains("utm_content=A", url);
        Assert.Contains("utm_id=2026-08-19", url);
        Assert.Contains("/api/public/acq/go/tok", url);
    }

    [Fact]
    public void ConversionRates_ZeroDenominatorIsNa()
    {
        Assert.Equal("N/A", OutreachPolicy.RateOrNa(1, 0));
        Assert.Equal("50.0%", OutreachPolicy.RateOrNa(1, 2));
        Assert.Equal("N/A", OutreachPolicy.RevenuePer100(10, 0));
        Assert.Equal("$10.00", OutreachPolicy.RevenuePer100(1, 10));
    }

    [Fact]
    public void EvaluateOutreach_StaysCollectingUntilEvidence()
    {
        var ok = OutreachPolicy.HealthFromCounts(30, 0, 0, 0);
        Assert.Equal("COLLECTING", OutreachPolicy.EvaluateOutreach(10, 6, ok, 1, 1, 0, 0));
        Assert.Equal("INCONCLUSIVE", OutreachPolicy.EvaluateOutreach(100, 14, ok, 2, 1, 0, 0));
        Assert.Equal("KEEP", OutreachPolicy.EvaluateOutreach(100, 14, ok, 5, 3, 1, 1));
        var bad = OutreachPolicy.HealthFromCounts(100, 5, 0, 0);
        Assert.Equal("STOP", OutreachPolicy.EvaluateOutreach(100, 14, bad, 0, 0, 0, 0));
    }

    [Fact]
    public void SpamTrap_AndCustomerLikeInvalid()
    {
        Assert.True(OutreachPolicy.IsSpamTrapOrInvalid("noreply@brand.com"));
        Assert.False(OutreachPolicy.IsSpamTrapOrInvalid("hello@example-creator.test"));
    }

    [Fact]
    public void Subject_EncodesUtf8Middot()
    {
        var encoded = CreatorAcquisitionMail.EncodeSubject("YouTubeBooster Growth · Distribution executed");
        Assert.StartsWith("=?UTF-8?B?", encoded);
        var b64 = encoded["=?UTF-8?B?".Length..^2];
        var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        Assert.Contains("·", decoded);
        Assert.DoesNotContain("Â", decoded);
    }

    [Fact]
    public void NormalizeSkipReason_MapsGateCodes()
    {
        Assert.Equal("COOLDOWN", OutreachPolicy.NormalizeSkipReason("cooldown"));
        Assert.Equal("INVALID_EMAIL", OutreachPolicy.NormalizeSkipReason("public_email_unverified"));
        Assert.Equal("MANUAL_APPROVAL_REQUIRED", OutreachPolicy.NormalizeSkipReason("approval_expired"));
        Assert.Equal("SES_ERROR", OutreachPolicy.NormalizeSkipReason("ses:Timeout"));
        Assert.Equal("DAILY_LIMIT_REACHED", OutreachPolicy.NormalizeSkipReason("daily_limit_reached"));
        Assert.Equal("ALREADY_CONTACTED", OutreachPolicy.NormalizeSkipReason("idempotency"));
        Assert.Equal("NOT_QUALIFIED", OutreachPolicy.NormalizeSkipReason("score_below_70"));
    }

    [Fact]
    public void AggregateSkipReasons_GroupsByCode()
    {
        var counts = OutreachPolicy.AggregateSkipReasons([
            "COOK-001-a:cooldown",
            "COOK-001-b:cooldown",
            "COOK-001-c:public_email_unverified",
            "COOK-001-d:ses:MessageRejected"
        ]);
        Assert.Equal(2, counts["COOLDOWN"]);
        Assert.Equal(1, counts["INVALID_EMAIL"]);
        Assert.Equal(1, counts["SES_REJECTED"]);
    }

    [Fact]
    public void DailyLimit_ClampStaysAt10UntilRamp()
    {
        Assert.Equal(10, OutreachPolicy.ClampDailyLimit(10, 30));
        Assert.Equal(10, OutreachPolicy.ClampDailyLimit(999, 10));
        Assert.Equal(20, OutreachPolicy.ClampDailyLimit(20, 30));
        Assert.Equal(30, OutreachPolicy.ClampDailyLimit(30, 30));
    }

    [Fact]
    public void InCooldown_UsesExclusiveDayBoundary()
    {
        var now = DateTimeOffset.Parse("2026-09-14T12:00:00Z");
        Assert.True(OutreachPolicy.InCooldown(now.AddDays(-13), now, 14));
        Assert.False(OutreachPolicy.InCooldown(now.AddDays(-14), now, 14));
    }
}

public class CreatorAcquisitionContactTests
{
    private static AcqProspectRecord Prospect(
        string? email = "hello@example-creator.test",
        string contactType = "business")
    {
        return new AcqProspectRecord(
            "COOK-001-P001", "Example Cook", "@examplecook", "https://www.youtube.com/@examplecook", "UCexample",
            "cooking", "en", "US", 12000, 100, DateTimeOffset.UtcNow.AddDays(-7), 5, "8k-20k", "https://example-creator.test",
            email, "https://example-creator.test/contact", DateTimeOffset.UtcNow, contactType,
            25, 25, 20, 80, "completed", "discovered", null, "none",
            CreatorAcquisitionCampaigns.Cook001, "/api/public/acq/go/tok", "tok",
            "https://www.youtube.com/@examplecook", DateTimeOffset.UtcNow, "obs",
            "improve", "thin descriptions", "subject", "body", null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false);
    }

    [Fact]
    public void Contact_RejectsPlaceholderAndNoreplyLocals()
    {
        Assert.True(CreatorAcquisitionContact.IsPlaceholderEmail("hello@example.com"));
        Assert.True(CreatorAcquisitionContact.IsRejectedLocalPart("noreply@brand.test"));
        Assert.True(CreatorAcquisitionContact.IsRejectedLocalPart("privacy@brand.test"));
        Assert.False(CreatorAcquisitionContact.IsRejectedLocalPart("hello@brand.test"));
        Assert.False(CreatorAcquisitionContact.IsRejectedLocalPart("collabs@brand.test"));
    }

    [Fact]
    public void Contact_PreferBusinessEmail_PicksHelloOverRandom()
    {
        var pick = CreatorAcquisitionContact.PreferBusinessEmail(["random@brand.test", "hello@brand.test"]);
        Assert.Equal("hello@brand.test", pick);
    }

    [Fact]
    public void Contact_ClassifyConfidence_ContactPageHelloIsHigh()
    {
        var conf = CreatorAcquisitionContact.ClassifyConfidence(
            "hello@cooksite.test", "https://cooksite.test/contact", "business");
        Assert.Equal("high", conf);
    }

    [Fact]
    public void Contact_ExpandPaths_IncludesCookingPartnershipPages()
    {
        var urls = CreatorAcquisitionContact.ExpandContactCandidateUrls(["https://cooksite.test"]);
        Assert.Contains(urls, u => u.EndsWith("/contact", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(urls, u => u.EndsWith("/work-with-me", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(urls, u => u.EndsWith("/partnerships", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(urls, u => u.EndsWith("/media", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Contact_ExtractVisibleEmails_IgnoresNoreplyAndPlaceholders()
    {
        var html = """
            <html><body>
            Contact: hello@cooksite.test
            Do not use noreply@cooksite.test or test@example.com
            </body></html>
            """;
        var emails = CreatorAcquisitionContact.ExtractVisibleEmails(html, "https://cooksite.test/contact");
        Assert.Contains("hello@cooksite.test", emails);
        Assert.DoesNotContain("noreply@cooksite.test", emails);
        Assert.DoesNotContain("test@example.com", emails);
    }

    [Fact]
    public async Task Contact_Research_FollowsWebsiteToContactPage_HighConfidence()
    {
        var handler = new ScriptedHttpHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://cooksite.test/"] = "<html><body>Welcome</body></html>",
            ["https://cooksite.test/contact"] =
                "<html><body>Business: <a href=\"mailto:hello@cooksite.test\">hello@cooksite.test</a></body></html>"
        });
        using var http = new HttpClient(handler);
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, "https://cooksite.test", Array.Empty<string>(), CancellationToken.None);
        Assert.Equal("verified_public", result.Status);
        Assert.Equal("high", result.Confidence);
        Assert.Equal("hello@cooksite.test", result.Email);
        Assert.Contains("/contact", result.SourceUrl);
        Assert.True(result.SourcesChecked!.Count >= 2);
    }

    [Fact]
    public async Task Contact_Research_HomepageAmbiguousEmail_IsMediumReview()
    {
        var handler = new ScriptedHttpHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://cooksite.test/"] = "<html><body>Reach me at chefname@gmail.com</body></html>"
        });
        using var http = new HttpClient(handler);
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, "https://cooksite.test", Array.Empty<string>(), CancellationToken.None);
        Assert.Equal("review_email", result.Status);
        Assert.Equal("medium", result.Confidence);
        Assert.Equal("chefname@gmail.com", result.Email);
    }

    [Fact]
    public async Task Contact_Research_NoEmail_ReturnsNotFound()
    {
        var handler = new ScriptedHttpHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://cooksite.test/"] = "<html><body>No contact here</body></html>",
            ["https://cooksite.test/contact"] = "<html><body>Use the form</body></html>"
        });
        using var http = new HttpClient(handler);
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, "https://cooksite.test", Array.Empty<string>(), CancellationToken.None);
        Assert.Equal("not_found", result.Status);
        Assert.Null(result.Email);
        Assert.Equal("NO_PUBLIC_EMAIL", result.DiscoveryReason);
    }

    [Fact]
    public void Contact_ExtractPublishedEmailsFromText_DoesNotInvent()
    {
        var emails = CreatorAcquisitionContact.ExtractPublishedEmailsFromText(
            "Collab: hello@brandcook.test — not noreply@brandcook.test or test@example.com");
        Assert.Contains("hello@brandcook.test", emails);
        Assert.DoesNotContain("noreply@brandcook.test", emails);
        Assert.DoesNotContain("test@example.com", emails);
    }

    [Fact]
    public async Task Contact_Research_FindsEmailInYoutubeDescription_WithoutWebsite()
    {
        using var http = new HttpClient(new ScriptedHttpHandler(new Dictionary<string, string>()));
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, null, ["Business: partnerships@channelcook.test"], CancellationToken.None);
        Assert.Equal("verified_public", result.Status);
        Assert.Equal("partnerships@channelcook.test", result.Email);
        Assert.Equal("EMAIL_FOUND", result.DiscoveryReason);
        Assert.Equal("youtube_description", result.SourceType);
    }

    [Fact]
    public async Task Contact_Research_FollowsSameDomainNavLink()
    {
        var handler = new ScriptedHttpHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://cooksite.test/"] =
                "<html><body><a href=\"/lets-work-together\">Work With Me</a></body></html>",
            ["https://cooksite.test/lets-work-together"] =
                "<html><body>Email <a href=\"mailto:hello@cooksite.test\">hello@cooksite.test</a></body></html>"
        });
        using var http = new HttpClient(handler);
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, "https://cooksite.test", Array.Empty<string>(), CancellationToken.None);
        Assert.Equal("hello@cooksite.test", result.Email);
        Assert.Contains("lets-work-together", result.SourceUrl);
        Assert.Equal("EMAIL_FOUND", result.DiscoveryReason);
    }

    [Fact]
    public async Task Contact_Research_WebsiteUnreachable_IsTemporary()
    {
        using var http = new HttpClient(new ScriptedHttpHandler(new Dictionary<string, string>()));
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, "https://down.cooksite.test", Array.Empty<string>(), CancellationToken.None);
        Assert.Equal("temporary_fetch_failure", result.Status);
        Assert.Equal("WEBSITE_UNREACHABLE", result.DiscoveryReason);
        Assert.Equal(3, CreatorAcquisitionContact.BackoffDaysForOutcome(result.Status, 1));
        Assert.Equal(7, CreatorAcquisitionContact.BackoffDaysForOutcome(result.Status, 2));
        Assert.Equal(14, CreatorAcquisitionContact.BackoffDaysForOutcome(result.Status, 3));
        Assert.Equal(30, CreatorAcquisitionContact.BackoffDaysForOutcome(result.Status, 4));
    }

    [Fact]
    public void TemporaryFetchFailure_ExhaustedAfterMaxAttempts()
    {
        var now = DateTimeOffset.UtcNow;
        var exhausted = Prospect(email: null) with
        {
            ContactSourceUrl = null,
            ContactVerifiedAt = null,
            ContactType = "none",
            ContactResearchStatus = "temporary_fetch_failure",
            ContactDiscoveryResult = "temporary_failure",
            ContactResearchAttempts = CreatorAcquisitionContact.MaxTemporaryFetchAttempts,
            ContactResearchNextAt = now.AddHours(-1)
        };
        Assert.True(CreatorAcquisitionService.IsPermanentContactExhaustion(exhausted));
        Assert.False(CreatorAcquisitionService.IsActionableEmailDiscovery(exhausted, now));
        Assert.Equal("TEMP_FAILURE_EXHAUSTED", CreatorAcquisitionService.ClassifyContactDiscoveryBlocker(exhausted, now));
    }

    [Fact]
    public async Task Contact_Research_NoWebsite_IsContactNeeded()
    {
        using var http = new HttpClient(new ScriptedHttpHandler(new Dictionary<string, string>()));
        var result = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, null, ["No links here, just recipes"], CancellationToken.None);
        Assert.Equal("contact_needed", result.Status);
        Assert.Equal("NO_OFFICIAL_WEBSITE", result.DiscoveryReason);
        Assert.Null(result.Email);
    }

    [Fact]
    public void ContactStatusLabel_ReviewAndNotFound()
    {
        var review = Prospect(email: "maybe@cook.test") with
        {
            ContactVerifiedAt = null,
            ContactResearchStatus = "review_email",
            ContactConfidence = "medium"
        };
        Assert.Equal("review_email", CreatorAcquisitionScoring.ContactStatusLabel(review));

        var missing = Prospect(email: null) with
        {
            ContactSourceUrl = null,
            ContactVerifiedAt = null,
            ContactResearchStatus = "not_found",
            ContactDiscoveryResult = "not_found"
        };
        Assert.Equal("not_found", CreatorAcquisitionScoring.ContactStatusLabel(missing));
        Assert.False(CreatorAcquisitionScoring.IsVerifiedPublicEmail(review));
    }

    [Fact]
    public void StrongPersonalization_AcceptsCountedTitleClarityWithoutExample()
    {
        var p = Prospect(email: "hello@cook.test") with
        {
            Observation = "14 of your last 20 public titles bury the dish or benefit later than they should.",
            SuggestedImprovement = "On the next upload, we'd test putting the dish and the payoff in the first words of the title.",
            FindingType = "TITLE_CLARITY",
            ExampleVideoTitle = null,
            SampleSize = 20,
            TitleIssueCount = 14,
            Subject = null,
            Body = null
        };
        Assert.True(CreatorAcquisitionScoring.HasStrongPersonalization(p));
    }

    [Fact]
    public void HasStrongPersonalization_GenericFallback_AllowedWithConcreteExample()
    {
        var p = Prospect() with
        {
            Observation = CreatorAcquisitionScoring.GenericObservationFallback,
            SuggestedImprovement =
                "For example, on \"Salmon for People Who Don't Like Salmon,\" we'd test putting the dish earlier in the title.",
            FindingType = "CONTENT_POSITIONING",
            ExampleVideoTitle = "Salmon for People Who Don't Like Salmon",
            Subject = null,
            Body = null
        };
        Assert.True(CreatorAcquisitionScoring.HasStrongPersonalization(p));
        var bare = p with { SuggestedImprovement = null, ExampleVideoTitle = null };
        Assert.False(CreatorAcquisitionScoring.HasStrongPersonalization(bare));
    }

    [Fact]
    public void EmailDiscoveryJob_ProgressCounters_AddUp()
    {
        var job = new AcqEmailDiscoveryJobState(
            "ed-test", CreatorAcquisitionCampaigns.Cook001, "admin@test", false, false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "completed",
            Enumerable.Range(1, 100).Select(i => $"COOK-001-P{i:D3}").ToArray(),
            Cursor: 100, Processed: 100, Found: 31, Review: 4, NotFound: 50, Failed: 5, Skipped: 10,
            Results: [], HttpFetches: 240);
        Assert.Equal(100, job.Processed);
        Assert.Equal(100, job.Found + job.Review + job.NotFound + job.Failed + job.Skipped);
        Assert.Equal(100, job.ProspectIds.Count);
    }
}

internal sealed class ScriptedHttpHandler : HttpMessageHandler
{
    private readonly Dictionary<string, string> _pages;

    public ScriptedHttpHandler(Dictionary<string, string> pages) => _pages = pages;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var candidates = new[]
        {
            request.RequestUri!.AbsoluteUri.TrimEnd('/'),
            request.RequestUri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
            request.RequestUri.GetLeftPart(UriPartial.Authority) + "/",
            request.RequestUri.GetLeftPart(UriPartial.Authority)
        };
        foreach (var c in candidates)
        {
            if (_pages.TryGetValue(c, out var html) || _pages.TryGetValue(c.TrimEnd('/'), out html))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html")
                });
            }
        }
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
