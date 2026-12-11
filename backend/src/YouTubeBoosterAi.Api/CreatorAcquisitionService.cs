using System.Net;
using Amazon.SimpleEmail;
using Amazon.SimpleEmail.Model;

namespace YouTubeBoosterAi.Api;

public sealed partial class CreatorAcquisitionService : ICreatorAcquisitionService
{
    public const int MaxBatchApprove = 500;
    public const int DefaultDailyLimit = OutreachPolicy.DefaultDailyLimit;
    public const int DispatchTickBudgetSeconds = 20;
    public const int DispatchBatchSize = 8;

    private readonly ICreatorAcquisitionStore _store;
    public ICreatorAcquisitionStore Store => _store;
    private readonly IAppDataStore _appDataStore;
    private readonly IDemoAnalysisService _demo;
    private readonly IAmazonSimpleEmailService _ses;
    private readonly ISecretValueProvider _secrets;
    private readonly IConfiguration _configuration;
    private readonly IPublicDashboardService _dashboard;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IYouTubeChannelSearch? _channelSearch;

    public CreatorAcquisitionService(
        ICreatorAcquisitionStore store,
        IAppDataStore appDataStore,
        IDemoAnalysisService demo,
        IAmazonSimpleEmailService ses,
        ISecretValueProvider secrets,
        IConfiguration configuration,
        IPublicDashboardService dashboard,
        IHttpClientFactory httpClientFactory,
        IYouTubeChannelSearch? channelSearch = null)
    {
        _store = store;
        _appDataStore = appDataStore;
        _demo = demo;
        _ses = ses;
        _secrets = secrets;
        _configuration = configuration;
        _dashboard = dashboard;
        _httpClientFactory = httpClientFactory;
        _channelSearch = channelSearch;
    }

    internal async Task PersistDeliverabilitySnapshotAsync(
        string campaign,
        AcqDeliveryHealth health,
        AcqCampaignState state,
        CancellationToken cancellationToken)
    {
        var all = await _store.ListProspectsAsync(cancellationToken);
        var lifetime = OutreachPolicy.HealthFromProspectsLifetime(all);
        var earliest = OutreachPolicy.EarliestPotentialRecoveryUtc(all);
        var pauseStarted = await _store.GetPauseStartedAtAsync(campaign, cancellationToken);
        var recovery = await _store.GetControlledRecoveryAsync(campaign, cancellationToken);
        var snap = BuildDeliverabilitySnapshot(
            campaign, health, lifetime, state, pauseStarted, readyCount: null, needsApproval: null, earliest, recovery);
        await _store.SaveDeliverabilitySnapshotAsync(campaign, snap, cancellationToken);
    }

    public static AcqDeliverabilitySnapshot BuildDeliverabilitySnapshot(
        string campaign,
        AcqDeliveryHealth health,
        AcqCampaignState state,
        DateTimeOffset? pauseStartedAt,
        int? readyCount,
        int? needsApproval) =>
        BuildDeliverabilitySnapshot(
            campaign, health, lifetime: health, state, pauseStartedAt, readyCount, needsApproval, earliestRecoveryAt: null, recovery: null);

    public static AcqDeliverabilitySnapshot BuildDeliverabilitySnapshot(
        string campaign,
        AcqDeliveryHealth rolling,
        AcqDeliveryHealth lifetime,
        AcqCampaignState state,
        DateTimeOffset? pauseStartedAt,
        int? readyCount,
        int? needsApproval,
        DateTimeOffset? earliestRecoveryAt,
        AcqControlledRecoveryState? recovery = null)
    {
        var safetyPaused = state.ComplaintPause || OutreachPolicy.IsDeliverabilitySafetyReason(state.RampBlockReason);
        var ownerPaused = !state.MarketingSendingEnabled && !safetyPaused;
        var recoveryActive = recovery is { Active: true } && !safetyPaused && !ownerPaused && !rolling.Unhealthy;
        var recoveryCap = recoveryActive ? OutreachPolicy.ControlledRecoveryDailyCap(recovery!.Step) : (int?)null;
        var ready = readyCount ?? 0;
        string status;
        bool resumeEligible;
        bool controlledRecoveryEligible;
        string? resumeBlocker;
        string nextOwnerAction;

        if (safetyPaused && rolling.Unhealthy)
        {
            status = AcqAcquisitionStatuses.SafetyPaused;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker =
                $"Rolling {OutreachPolicy.EnforcementWindowDays}d unique-recipient {rolling.Reason} still above threshold " +
                $"(unsub {rolling.Unsubscribes}/{rolling.Sent}; bounce {rolling.Bounced}/{rolling.Sent}; complaint {rolling.Complaints}/{rolling.Sent}). " +
                "Suppressions are preserved; owner resume is blocked until rolling rates are healthy with sufficient sample.";
            nextOwnerAction = earliestRecoveryAt is DateTimeOffset when
                ? $"Wait for rolling-window recovery (earliest potential {when:yyyy-MM-dd} UTC) or approve controlled-recovery policy. Do not clear pause yet."
                : "Rolling rates remain breached; adverse events without timestamps may block natural aging. Do not clear pause.";
        }
        else if (safetyPaused && !rolling.EnoughSample)
        {
            status = AcqAcquisitionStatuses.EligibleForControlledRecovery;
            resumeEligible = false;
            controlledRecoveryEligible = true;
            resumeBlocker =
                "Rolling sample below MinSendsForRate after adverse events aged out (INSUFFICIENT_SAMPLE). Full resume blocked; controlled recovery requires separate owner authorization.";
            nextOwnerAction =
                "Authorize controlled recovery (2 -> 5 -> 10/day ramp; 72h observation + confirmed delivery per step; immediate stop on any new adverse event).";
        }
        else if (safetyPaused && !rolling.Unhealthy)
        {
            status = AcqAcquisitionStatuses.EligibleForOwnerAuthorizedResume;
            resumeEligible = true;
            controlledRecoveryEligible = false;
            resumeBlocker = null;
            nextOwnerAction =
                "Rolling rates are healthy with sufficient sample. Owner may authorize resume (fail-closed revalidation). Earliest potential recovery date is not itself authorization.";
        }
        else if (ownerPaused)
        {
            status = AcqAcquisitionStatuses.OwnerPaused;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker = "Marketing sending disabled (owner pause).";
            nextOwnerAction = "Re-enable marketing sending when ready.";
        }
        else if (recoveryActive)
        {
            status = AcqAcquisitionStatuses.ControlledRecovery;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker = null;
            nextOwnerAction =
                $"Controlled recovery step {recovery!.Step} active (max {recoveryCap}/day; configured ceiling {state.DailyLimit}). " +
                "Monitoring individual adverse events; progresses after >=72h with confirmed delivery.";
        }
        else if ((needsApproval ?? 0) > 0 && ready <= 0)
        {
            status = AcqAcquisitionStatuses.AwaitingApproval;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker = null;
            nextOwnerAction = "Review Admin Approvals queue.";
        }
        else if (ready <= 0)
        {
            status = AcqAcquisitionStatuses.HealthyButNoInventory;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker = null;
            nextOwnerAction = "Continue prep (discover / contact / draft) until ready inventory is available.";
        }
        else
        {
            status = AcqAcquisitionStatuses.Active;
            resumeEligible = false;
            controlledRecoveryEligible = false;
            resumeBlocker = null;
            nextOwnerAction = "None — automatic acquisition may dispatch within capacity.";
        }

        var effectiveCap = safetyPaused || ownerPaused
            ? 0
            : recoveryActive
                ? Math.Min(Math.Max(0, state.DailyLimit), recoveryCap!.Value)
                : Math.Max(0, state.DailyLimit);

        return new AcqDeliverabilitySnapshot(
            Campaign: campaign,
            EvaluatedAt: DateTimeOffset.UtcNow,
            UniqueContacted: rolling.Sent,
            UniqueBounced: rolling.Bounced,
            UniqueComplaints: rolling.Complaints,
            UniqueUnsubscribed: rolling.Unsubscribes,
            BounceRate: rolling.BounceRate,
            ComplaintRate: rolling.ComplaintRate,
            UnsubscribeRate: rolling.UnsubscribeRate,
            EnoughSample: rolling.EnoughSample,
            Unhealthy: rolling.Unhealthy,
            Reason: rolling.EnoughSample ? rolling.Reason : AcqAcquisitionStatuses.InsufficientSample,
            ComplaintPause: state.ComplaintPause,
            RampBlockReason: state.RampBlockReason,
            PauseStartedAt: pauseStartedAt,
            AcquisitionStatus: status,
            ResumeEligible: resumeEligible,
            ResumeBlocker: resumeBlocker,
            LifetimeUniqueContacted: lifetime.Sent,
            LifetimeUniqueBounced: lifetime.Bounced,
            LifetimeUniqueComplaints: lifetime.Complaints,
            LifetimeUniqueUnsubscribed: lifetime.Unsubscribes,
            LifetimeBounceRate: lifetime.BounceRate,
            LifetimeComplaintRate: lifetime.ComplaintRate,
            LifetimeUnsubscribeRate: lifetime.UnsubscribeRate,
            EarliestPotentialRecoveryAt: earliestRecoveryAt,
            NextOwnerAction: nextOwnerAction,
            ReadyInventory: ready,
            EffectiveDispatchCapacity: effectiveCap,
            ControlledRecoveryEligible: controlledRecoveryEligible,
            ControlledRecoveryActive: recoveryActive,
            ControlledRecoveryStep: recoveryActive ? recovery!.Step : null,
            ControlledRecoveryDailyCap: recoveryCap,
            ControlledRecoveryAuthorizedAt: recoveryActive ? recovery!.AuthorizedAt : null,
            ControlledRecoveryStepStartedAt: recoveryActive ? recovery!.StepStartedAt : null);
    }

    public async Task<AcqDeliverabilitySnapshot> EvaluateDeliverabilityAsync(
        string campaign,
        CancellationToken cancellationToken)
    {
        var state = await LoadStateAsync(campaign, cancellationToken);
        var all = await _store.ListProspectsAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var health = OutreachPolicy.HealthFromProspects(all, now);
        var lifetime = OutreachPolicy.HealthFromProspectsLifetime(all);
        var earliest = OutreachPolicy.EarliestPotentialRecoveryUtc(all, now);
        var recovery = await _store.GetControlledRecoveryAsync(campaign, cancellationToken);
        var cfg = await ResolveCampaignConfigAsync(campaign, cancellationToken);
        var ready = all.Count(p =>
            string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
            && MatchesCampaignAudience(p, cfg)
            && SendLaneFor(p, now, state, all) == "ready_to_send");
        var needs = all.Count(p =>
            string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
            && MatchesCampaignAudience(p, cfg)
            && SendLaneFor(p, now, state, all) == "needs_approval");
        var pauseStarted = await _store.GetPauseStartedAtAsync(campaign, cancellationToken);
        var snap = BuildDeliverabilitySnapshot(campaign, health, lifetime, state, pauseStarted, ready, needs, earliest, recovery);
        await _store.SaveDeliverabilitySnapshotAsync(campaign, snap, cancellationToken);
        return snap;
    }

    public async Task<(AcqDeliverabilitySnapshot Snapshot, bool Authorized, string? Error)> TryAuthorizeControlledRecoveryAsync(
        string campaign,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var snap = await EvaluateDeliverabilityAsync(campaign, cancellationToken);
        if (snap.Unhealthy)
        {
            await _store.SaveAdminActionAsync(
                campaign,
                "controlled_recovery_denied",
                adminEmail,
                System.Text.Json.JsonSerializer.Serialize(snap, AcqJson.Options),
                cancellationToken);
            return (snap, false, snap.ResumeBlocker ?? "Rolling 30d deliverability rates are unhealthy; controlled recovery denied.");
        }

        // Clear obsolete campaign-level pause latch and ramp block; never alter recipient suppressions.
        var all = await _store.ListProspectsAsync(cancellationToken);
        var baselineAdverse = OutreachPolicy.CaptureBaselineAdverseStatuses(all);
        var state = await LoadStateAsync(campaign, cancellationToken);
        await _store.SaveCampaignFlagsAsync(campaign, true, false, cancellationToken);
        var ramp = await _store.GetRampAsync(campaign, cancellationToken);
        if (OutreachPolicy.IsDeliverabilitySafetyReason(ramp.BlockReason))
        {
            await _store.SaveRampAsync(campaign, ramp with { BlockReason = null }, cancellationToken);
        }

        var recovery = new AcqControlledRecoveryState(
            Active: true,
            Step: 1,
            AuthorizedAt: now,
            AuthorizedBy: string.IsNullOrWhiteSpace(adminEmail) ? "owner" : adminEmail.Trim(),
            StepStartedAt: now,
            BaselineAdverseStatuses: baselineAdverse);
        await _store.SaveControlledRecoveryAsync(campaign, recovery, cancellationToken);
        await _store.SaveAdminActionAsync(
            campaign,
            "controlled_recovery_authorized",
            recovery.AuthorizedBy,
            System.Text.Json.JsonSerializer.Serialize(recovery, AcqJson.Options),
            cancellationToken);

        var after = await EvaluateDeliverabilityAsync(campaign, cancellationToken);
        return (after, true, null);
    }

    public async Task<(AcqDeliverabilitySnapshot Snapshot, bool Resumed, string? Error)> TryResumeDeliverabilityAsync(
        string campaign,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var snap = await EvaluateDeliverabilityAsync(campaign, cancellationToken);
        // Fail closed: insufficient-sample / controlled-recovery eligibility is not full resume.
        if (!snap.ResumeEligible || snap.ControlledRecoveryEligible || snap.Unhealthy || !snap.EnoughSample)
        {
            await _store.SaveAdminActionAsync(
                campaign,
                "deliverability_resume_denied",
                adminEmail,
                System.Text.Json.JsonSerializer.Serialize(snap, AcqJson.Options),
                cancellationToken);
            return (snap, false, snap.ResumeBlocker ?? "Resume not eligible.");
        }

        var state = await LoadStateAsync(campaign, cancellationToken);
        await _store.SaveCampaignFlagsAsync(campaign, state.MarketingSendingEnabled, false, cancellationToken);
        var ramp = await _store.GetRampAsync(campaign, cancellationToken);
        if (OutreachPolicy.IsDeliverabilitySafetyReason(ramp.BlockReason))
        {
            await _store.SaveRampAsync(
                campaign,
                ramp with { BlockReason = null },
                cancellationToken);
        }

        await _store.SaveAdminActionAsync(
            campaign,
            "deliverability_resume_authorized",
            adminEmail,
            System.Text.Json.JsonSerializer.Serialize(snap, AcqJson.Options),
            cancellationToken);

        // Re-evaluate after clear — fail closed if rates flipped unhealthy during the window.
        var after = await EvaluateDeliverabilityAsync(campaign, cancellationToken);
        if (after.Unhealthy)
        {
            await _store.SaveCampaignFlagsAsync(campaign, state.MarketingSendingEnabled, true, cancellationToken);
            await _store.SaveRampAsync(
                campaign,
                new AcqRampPersist(state.RampStage, 0, CreatorAcquisitionScoring.EasternDate(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd"), after.Reason),
                cancellationToken);
            after = await EvaluateDeliverabilityAsync(campaign, cancellationToken);
            await _store.SaveAdminActionAsync(
                campaign,
                "deliverability_resume_reverted",
                adminEmail,
                System.Text.Json.JsonSerializer.Serialize(after, AcqJson.Options),
                cancellationToken);
            return (after, false, after.ResumeBlocker ?? "Health became unhealthy during resume; pause restored.");
        }

        return (after, true, null);
    }

    public async Task<AcqCampaignState> LoadStateAsync(string campaign, CancellationToken cancellationToken)
    {
        var flags = await _store.GetCampaignFlagsAsync(campaign, cancellationToken);
        var sendingSecret = await _secrets.GetValueAsync("outreach/marketing-sending-enabled", secure: false, cancellationToken);
        var cfgSending = _configuration["CreatorAcquisition:MarketingSendingEnabled"];
        var sending = flags.SendingEnabled
            && string.Equals(sendingSecret?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            && string.Equals(cfgSending, "true", StringComparison.OrdinalIgnoreCase);

        var from = (await _secrets.GetValueAsync("ses/outreach-from-email", secure: true, cancellationToken))
            ?? await _secrets.GetValueAsync("ses/from-email", secure: true, cancellationToken);
        var fromNameRaw = (await _secrets.GetValueAsync("ses/outreach-from-name", secure: false, cancellationToken))
            ?? CreatorAcquisitionMail.DefaultFromName;
        var fromName = CreatorAcquisitionMail.ResolveFromName(fromNameRaw);
        var reply = (await _secrets.GetValueAsync("ses/outreach-reply-to", secure: true, cancellationToken))
            ?? "hello@youtubeboosterai.com";
        var postal = await _secrets.GetValueAsync("business/postal-address", secure: false, cancellationToken);
        var pauseSecret = await _secrets.GetValueAsync("outreach/complaint-pause", secure: false, cancellationToken);
        var pause = flags.ComplaintPause || string.Equals(pauseSecret?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var maxLimit = OutreachPolicy.ResolveMaxLimit(
            Environment.GetEnvironmentVariable("YTB_OUTREACH_MAX_LIMIT"),
            _configuration["CreatorAcquisition:MaxDailyLimit"],
            await _secrets.GetValueAsync("outreach/max-limit", secure: false, cancellationToken));
        var rampEnabled = OutreachPolicy.ParseBool(
            Environment.GetEnvironmentVariable("YTB_OUTREACH_RAMP_ENABLED")
                ?? _configuration["CreatorAcquisition:RampEnabled"]
                ?? await _secrets.GetValueAsync("outreach/ramp-enabled", secure: false, cancellationToken),
            true);
        var cooldown = OutreachPolicy.ParseInt(
            Environment.GetEnvironmentVariable("YTB_OUTREACH_COOLDOWN_DAYS")
                ?? _configuration["CreatorAcquisition:CooldownDays"]
                ?? await _secrets.GetValueAsync("outreach/cooldown-days", secure: false, cancellationToken),
            OutreachPolicy.DefaultCooldownDays);
        var allowWeekends = OutreachPolicy.ParseBool(
            Environment.GetEnvironmentVariable("YTB_OUTREACH_ALLOW_WEEKENDS")
                ?? _configuration["CreatorAcquisition:AllowWeekends"]
                ?? await _secrets.GetValueAsync("outreach/allow-weekends", secure: false, cancellationToken),
            true);
        var ramp = await _store.GetRampAsync(campaign, cancellationToken);
        var stage = OutreachPolicy.Stages.Contains(ramp.Stage) ? ramp.Stage : OutreachPolicy.Stages[0];
        if (string.Equals(campaign, CreatorAcquisitionCampaigns.Cook001, StringComparison.OrdinalIgnoreCase))
            await EnsureCook001PersistedAsync(cancellationToken);
        var saved = await FindCampaignConfigAsync(campaign, cancellationToken);
        int daily;
        var standing = false;
        var useSavedLimit = saved is not null;
        if (useSavedLimit)
        {
            daily = OutreachPolicy.ClampConfiguredDailyLimit(saved!.DailyLimit);
            maxLimit = Math.Max(maxLimit, daily);
            standing = string.Equals(saved.SendingMode, "automatic", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            daily = rampEnabled
                ? OutreachPolicy.ClampDailyLimit(stage, maxLimit)
                : OutreachPolicy.ResolveDailyLimit(
                    Environment.GetEnvironmentVariable("YTB_OUTREACH_DAILY_LIMIT"),
                    _configuration["CreatorAcquisition:DailyLimit"],
                    await _secrets.GetValueAsync("outreach/daily-limit", secure: false, cancellationToken),
                    maxLimit);
        }

        return new AcqCampaignState(
            MarketingSendingEnabled: sending,
            ComplaintPause: pause,
            DailyLimit: daily,
            LastSendDayEt: null,
            SentTodayEt: 0,
            PostalAddress: postal?.Trim(),
            FromEmail: from?.Trim(),
            FromName: fromName.Trim(),
            ReplyTo: reply?.Trim(),
            ConfigSet: await ResolveConfigSetAsync(cancellationToken),
            MaxDailyLimit: maxLimit,
            RampEnabled: useSavedLimit && standing ? false : rampEnabled,
            CooldownDays: cooldown,
            RampStage: stage,
            StandingCampaignApproval: standing,
            RampBlockReason: ramp.BlockReason,
            AllowWeekends: allowWeekends
        );
    }

    /// <summary>
    /// SES Configuration Set that fans Delivery/Bounce/Complaint to SNS → /api/public/acq/ses-events.
    /// Without this name on SendRawEmail, CRM delivery stays NOT_TRACKED / DELIVERY_UNKNOWN.
    /// </summary>
    internal async Task<string> ResolveConfigSetAsync(CancellationToken cancellationToken)
    {
        var fromConfig = _configuration["CreatorAcquisition:ConfigSet"]?.Trim();
        if (!string.IsNullOrWhiteSpace(fromConfig)) return fromConfig;
        var fromEnv = Environment.GetEnvironmentVariable("YTB_SES_CONFIG_SET")?.Trim();
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;
        var fromSecrets = (await _secrets.GetValueAsync("ses/config-set", secure: false, cancellationToken))?.Trim()
            ?? (await _secrets.GetValueAsync("outreach/ses-config-set", secure: false, cancellationToken))?.Trim();
        if (!string.IsNullOrWhiteSpace(fromSecrets)) return fromSecrets;
        return "yb-creator-acquisition";
    }

    public async Task<AcqProspectRecord> InspectAndUpsertAsync(AcqUpsertProspectRequest request, CancellationToken cancellationToken)
    {
        var demo = await _demo.RunDemoAsync(new DemoAnalysisRequest(request.ChannelInput, null), cancellationToken);
        var placeholder = demo.Findings.Any(f => f.Contains("placeholders", StringComparison.OrdinalIgnoreCase))
            || demo.SubscriberCount == 0;
        var handle = string.IsNullOrWhiteSpace(demo.ChannelHandle) ? request.ChannelInput : demo.ChannelHandle;
        if (!handle.StartsWith('@') && !handle.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            handle = "@" + handle.TrimStart('@');
        var url = handle.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? handle
            : "https://www.youtube.com/" + (handle.StartsWith('@') ? handle : "@" + handle.TrimStart('@'));

        var videos = await TryLoadVideosAsync(handle, cancellationToken);
        DateTimeOffset? recent = videos.Count > 0 ? videos[0].publishedAt : null;
        var (titles, descriptions, cadence) = CreatorAcquisitionScoring.ParseDemoFindings(demo.Findings);
        if (cadence <= 0 && videos.Count >= 2)
        {
            var span = (videos[0].publishedAt - videos[^1].publishedAt).TotalDays;
            cadence = span / Math.Max(1, videos.Count - 1);
        }

        var sampleSize = Math.Max(1, videos.Count > 0 ? videos.Count : 20);

        var email = request.PublicBusinessEmail?.Trim();
        var contactSourceUrl = request.ContactSourceUrl?.Trim();
        var contactType = string.IsNullOrWhiteSpace(request.ContactType) ? "none" : request.ContactType;
        var officialWebsite = request.OfficialWebsite?.Trim();
        if (CreatorAcquisitionContact.IsGuessed(email, contactSourceUrl))
            email = null;
        if (!string.IsNullOrWhiteSpace(email) && !EmailAddressHelpers.LooksLikeEmail(email))
            email = null;

        // Prefer the admin-requested handle/URL before email matching. Demo resolution often
        // rewrites @skinnytaste → @skinnytastegina; email-only dedupe would overwrite the sibling row
        // and leave the clicked placeholder untouched (Prepare Draft no-op).
        var inputHandle = request.ChannelInput?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(inputHandle)
            && !inputHandle.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && !inputHandle.StartsWith('@'))
            inputHandle = "@" + inputHandle.TrimStart('@');
        var inputUrl = !string.IsNullOrWhiteSpace(inputHandle) && !inputHandle.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? "https://www.youtube.com/" + (inputHandle.StartsWith('@') ? inputHandle : "@" + inputHandle.TrimStart('@'))
            : (inputHandle.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? inputHandle : null);
        var resolvedChannelId = demo.ChannelId;
        if (string.IsNullOrWhiteSpace(resolvedChannelId))
        {
            var idMatch = System.Text.RegularExpressions.Regex.Match(request.ChannelInput ?? "", @"UC[a-zA-Z0-9_-]{20,}");
            if (idMatch.Success) resolvedChannelId = idMatch.Value;
        }
        var dup = await _store.FindDuplicateAsync(resolvedChannelId, inputUrl ?? url, string.IsNullOrWhiteSpace(inputHandle) ? handle : inputHandle, null, cancellationToken)
                  ?? await _store.FindDuplicateAsync(resolvedChannelId, url, handle, email, cancellationToken);
        // Never mutate, re-draft, or bump UpdatedAt on an already adversely suppressed prospect
        // (bounced / complained / unsubscribed). Doing so destroys historical attribution and
        // falsely makes historical bounces appear as brand-new recovery-period events.
        if (dup is not null && OutreachPolicy.IsAdverseSuppression((dup.SuppressionStatus ?? "none").Trim().ToLowerInvariant()))
            return dup;
        var now = DateTimeOffset.UtcNow;
        var contactAttempts = dup?.ContactResearchAttempts ?? 0;
        var contactStatus = dup?.ContactResearchStatus;
        var contactNextAt = dup?.ContactResearchNextAt;
        var contactLastAt = dup?.ContactResearchLastAt;

        var alreadyVerified = EmailAddressHelpers.LooksLikeEmail(email)
            && !string.IsNullOrWhiteSpace(contactSourceUrl)
            && contactType is "business" or "partnership" or "media" or "general";

        // Parse already-fetched YouTube/demo text even when HTTP website crawl is skipped.
        if (!alreadyVerified && !placeholder)
        {
            var descTexts = videos
                .SelectMany(v => new[] { v.title, v.description })
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Take(20)
                .ToList();
            descTexts.AddRange(demo.Findings.Take(5));
            if (!string.IsNullOrWhiteSpace(demo.ChannelTitle))
                descTexts.Add(demo.ChannelTitle);
            if (!string.IsNullOrWhiteSpace(request.Notes))
                descTexts.Add(request.Notes);

            officialWebsite ??= CreatorAcquisitionContact.ExtractCandidateSiteUrls(
                string.Join('\n', descTexts), officialWebsite).FirstOrDefault();

            var fromDescriptions = ExtractEmailsFromPlainText(string.Join('\n', descTexts));
            if (fromDescriptions.Count > 0 && string.IsNullOrWhiteSpace(email))
            {
                email = PreferBusinessEmailLocal(fromDescriptions);
                contactSourceUrl ??= url;
                contactType = "business";
                contactStatus = "verified_public";
                contactAttempts += 1;
                contactLastAt = now;
                contactNextAt = null;
                alreadyVerified = true;
            }

            var due = contactNextAt is null || contactNextAt <= now;
            if (!alreadyVerified && !request.SkipContactResearch && due && contactAttempts < 5)
            {
                using var http = _httpClientFactory.CreateClient();
                http.Timeout = TimeSpan.FromSeconds(12);
                var research = await CreatorAcquisitionContact.ResearchPublicContactAsync(
                    http,
                    officialWebsite,
                    descTexts,
                    cancellationToken);

                    contactAttempts += 1;
                    contactLastAt = now;
                    contactStatus = research.Status;
                    officialWebsite ??= research.OfficialWebsite;

                    if (string.Equals(research.Status, "verified_public", StringComparison.OrdinalIgnoreCase)
                        && EmailAddressHelpers.LooksLikeEmail(research.Email)
                        && !string.IsNullOrWhiteSpace(research.SourceUrl))
                    {
                        email = research.Email;
                        contactSourceUrl = research.SourceUrl;
                        contactType = research.ContactType;
                        contactNextAt = null;
                    }
                    else if (string.Equals(research.Status, "review_email", StringComparison.OrdinalIgnoreCase)
                             && EmailAddressHelpers.LooksLikeEmail(research.Email)
                             && !string.IsNullOrWhiteSpace(research.SourceUrl))
                    {
                        email = research.Email;
                        contactSourceUrl = research.SourceUrl;
                        contactType = research.ContactType;
                        contactStatus = "review_email";
                        contactNextAt = now.AddDays(CreatorAcquisitionContact.BackoffDaysForOutcome(research.Status, contactAttempts));
                    }
                    else
                    {
                        if (string.Equals(research.ContactType, "form_only", StringComparison.OrdinalIgnoreCase))
                        {
                            contactType = "form_only";
                            contactSourceUrl = research.SourceUrl ?? contactSourceUrl;
                        }
                        else if (!string.IsNullOrWhiteSpace(research.SourceUrl) && string.IsNullOrWhiteSpace(contactSourceUrl))
                        {
                            contactSourceUrl = research.SourceUrl;
                            contactType = string.IsNullOrWhiteSpace(research.ContactType) ? "source_recorded_unverified" : research.ContactType;
                        }
                        contactStatus = research.Status;
                        contactNextAt = now.AddDays(CreatorAcquisitionContact.BackoffDaysForOutcome(research.Status, contactAttempts));
                    }
            }
            else if (!request.SkipContactResearch && !due)
            {
                contactStatus ??= "contact_needed_backoff";
            }
        }

        var language = AcquisitionTaxonomy.NormalizeLanguage(
            !string.IsNullOrWhiteSpace(dup?.Language)
                ? dup!.Language
                : string.IsNullOrWhiteSpace(request.Language) ? GuessLanguage(demo.ChannelTitle, videos) : request.Language!);
        var niche = dup is not null && !string.IsNullOrWhiteSpace(dup.PrimaryNiche)
            ? AcquisitionTaxonomy.NormalizeCategory(dup.PrimaryNiche)
            : AcquisitionTaxonomy.NormalizeCategory(request.PrimaryNiche);
        var market = AcquisitionTaxonomy.NormalizeMarket(
            !string.IsNullOrWhiteSpace(dup?.Market) ? dup.Market : (request.Market ?? dup?.Country));
        var format = AcquisitionTaxonomy.GuessContentFormat(
            (demo.TopVideos ?? []).Select(v => v.Title).Concat(videos.Select(v => v.title)));
        var strategic = request.Strategic || (dup?.Strategic == true);
        var tier = AcquisitionTaxonomy.DeriveTier(demo.SubscriberCount, strategic);
        var independent = !IsNetworkName(demo.ChannelTitle);
        var children = IsChildren(demo.ChannelTitle, demo.Findings);
        var inactive = recent is null || (DateTimeOffset.UtcNow - recent.Value).TotalDays > 180;
        var celebrity = demo.SubscriberCount > 1000000;
        var emailVerified = EmailAddressHelpers.LooksLikeEmail(email) && !string.IsNullOrWhiteSpace(contactSourceUrl)
            && (contactType is "business" or "partnership" or "media" or "general"
                || (contactType == "admin_attested" && (dup?.AdminAttestedContact == true || request.ContactType == "admin_attested")));

        var score = CreatorAcquisitionScoring.Score(new AcqScoreInput(
            demo.SubscriberCount,
            recent,
            DateTimeOffset.UtcNow,
            descriptions,
            titles,
            sampleSize,
            emailVerified,
            independent,
            language,
            independent && demo.SubscriberCount is >= 1000 and <= 100000,
            placeholder,
            celebrity,
            children,
            inactive
        ));

        var prospectId = dup?.ProspectId ?? $"{request.Campaign}-{Guid.NewGuid().ToString("N")[..8]}";
        var token = dup?.OpaqueToken ?? AcqIds.NewOpaqueToken();
        var example = demo.TopVideos?.FirstOrDefault()?.Title;
        var exampleVideo = demo.TopVideos?.FirstOrDefault();
        var observation = placeholder ? null : CreatorAcquisitionScoring.BuildObservation(titles, descriptions, sampleSize, example);
        var improvement = placeholder ? null : CreatorAcquisitionScoring.BuildImprovement(titles, descriptions, example);
        var findingType = placeholder ? null : CreatorAcquisitionScoring.ResolveFindingType(titles, descriptions, sampleSize, example);
        var opportunity = placeholder
            ? null
            : CreatorAcquisitionOpportunity.Build(
                score,
                descriptions,
                titles,
                sampleSize,
                example,
                findingType,
                language,
                (demo.TopVideos ?? []).Select(v => v.Title),
                videos.Select(v => v.description ?? ""));
        var tracked = $"/api/public/acq/go/{token}";
        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(contactSourceUrl) && contactType != "form_only"
            && contactType is not "business" and not "partnership" and not "media" and not "general")
            contactType = "source_recorded_unverified";

        // Preserve approval only when draft identity is unchanged.
        string? keepApproval = null;
        string? keepHash = dup?.ContentHash;
        string? keepSubject = dup?.Subject;
        string? keepBody = dup?.Body;
        if (dup is not null
            && !string.IsNullOrWhiteSpace(dup.ApprovalId)
            && string.Equals(dup.Observation, observation, StringComparison.Ordinal)
            && EmailAddressHelpers.LooksLikeEmail(email)
            && string.Equals(dup.PublicBusinessEmail, email, StringComparison.OrdinalIgnoreCase))
        {
            keepApproval = dup.ApprovalId;
        }

        var record = new AcqProspectRecord(
            ProspectId: prospectId,
            ChannelName: placeholder ? request.ChannelInput : demo.ChannelTitle,
            Handle: handle,
            ChannelUrl: url,
            ChannelId: resolvedChannelId ?? dup?.ChannelId,
            PrimaryNiche: niche,
            Language: language,
            Country: string.IsNullOrWhiteSpace(dup?.Country) ? null : dup.Country,
            SubscriberCount: demo.SubscriberCount,
            VideoCount: demo.VideoCount,
            RecentUploadAt: recent,
            CadenceDays: cadence > 0 ? cadence : null,
            TypicalViewRange: demo.TopVideos is { Count: > 0 } ? demo.TopVideos[0].ViewCount.ToString() : null,
            OfficialWebsite: officialWebsite,
            PublicBusinessEmail: email?.ToLowerInvariant(),
            ContactSourceUrl: contactSourceUrl,
            ContactVerifiedAt: emailVerified ? now : null,
            ContactType: contactType,
            ChannelFitScore: score.TargetRange + score.Independent + score.OfferFit,
            AuditOpportunityScore: score.PackagingOpportunity,
            PurchaseLikelihoodScore: score.PublicEmail + score.RecentActivity,
            PriorityScore: score.Total,
            InspectionStatus: placeholder ? "failed" : "completed",
            OutreachStatus: dup?.OutreachStatus ?? "discovered",
            LastContactedAt: dup?.LastContactedAt,
            SuppressionStatus: dup?.SuppressionStatus ?? "none",
            Campaign: string.IsNullOrWhiteSpace(dup?.Campaign) ? request.Campaign : dup.Campaign,
            TrackedPath: tracked,
            OpaqueToken: token,
            InspectedUrl: url,
            EvidenceAt: placeholder ? null : now,
            Observation: observation,
            SuggestedImprovement: improvement,
            EvidenceSummary: placeholder ? "Public YouTube data could not be loaded." : string.Join(" ", demo.Findings.Take(3)),
            Subject: keepSubject,
            Body: keepBody,
            ContentHash: keepHash,
            ApprovalId: keepApproval,
            TicketId: dup?.TicketId,
            Notes: request.Notes,
            CreatedAt: dup?.CreatedAt ?? now,
            UpdatedAt: now,
            PreviewPlaceholder: placeholder,
            EmailVariant: dup?.EmailVariant,
            CohortRunId: dup?.CohortRunId,
            LastSesMessageId: dup?.LastSesMessageId,
            WeakDescriptionCount: descriptions,
            TitleIssueCount: titles,
            SampleSize: sampleSize,
            ContactResearchAttempts: contactAttempts,
            ContactResearchNextAt: contactNextAt,
            ContactResearchLastAt: contactLastAt,
            ContactResearchStatus: contactStatus ?? (emailVerified ? "verified_public" : "contact_needed"),
            FollowUpStep: dup?.FollowUpStep ?? 0,
            NextFollowUpAt: dup?.NextFollowUpAt,
            ScoreBreakdownJson: CreatorAcquisitionScoring.ScoreBreakdownJson(score),
            ApprovedBy: keepApproval is not null ? dup?.ApprovedBy : null,
            ApprovedAt: keepApproval is not null ? dup?.ApprovedAt : null,
            CooldownOverrideUntil: dup?.CooldownOverrideUntil,
            AdminAttestedContact: string.Equals(contactType, "admin_attested", StringComparison.OrdinalIgnoreCase)
                || (dup?.AdminAttestedContact == true && EmailAddressHelpers.LooksLikeEmail(email)),
            TemplateVersion: dup?.TemplateVersion,
            SubjectVariant: dup?.SubjectVariant,
            MessageVariant: dup?.MessageVariant,
            FindingType: findingType ?? dup?.FindingType,
            ExampleVideoTitle: placeholder ? dup?.ExampleVideoTitle : (example ?? dup?.ExampleVideoTitle),
            ContactConfidence: contactStatus == "review_email" ? "medium" : (emailVerified ? "high" : dup?.ContactConfidence),
            ContactDiscoveryResult: contactStatus == "review_email" ? "review" : (emailVerified ? "found" : dup?.ContactDiscoveryResult),
            ContactDiscoveryDetail: dup?.ContactDiscoveryDetail,
            Market: string.IsNullOrWhiteSpace(market) ? dup?.Market : market,
            CreatorTier: tier,
            ContentFormat: format == "unknown" ? (dup?.ContentFormat ?? "unknown") : format,
            Strategic: strategic,
            StrategicGoal: string.IsNullOrWhiteSpace(request.StrategicGoal) ? dup?.StrategicGoal : request.StrategicGoal,
            OpportunityEvidenceJson: opportunity is null ? dup?.OpportunityEvidenceJson : CreatorAcquisitionOpportunity.ToJson(opportunity),
            PrimaryOpportunity: opportunity?.PrimaryOpportunity ?? dup?.PrimaryOpportunity,
            PersonalizationConfidence: opportunity?.PersonalizationConfidence ?? dup?.PersonalizationConfidence,
            AnalyzedVideoId: placeholder ? dup?.AnalyzedVideoId : (exampleVideo?.VideoId ?? dup?.AnalyzedVideoId),
            AnalyzedVideoTitle: placeholder ? dup?.AnalyzedVideoTitle : (example ?? dup?.AnalyzedVideoTitle),
            AnalyzedVideoUrl: placeholder
                ? dup?.AnalyzedVideoUrl
                : (exampleVideo is null || string.IsNullOrWhiteSpace(exampleVideo.VideoId)
                    ? dup?.AnalyzedVideoUrl
                    : $"https://www.youtube.com/watch?v={exampleVideo.VideoId}"),
            AnalyzedThumbnailUrl: placeholder
                ? dup?.AnalyzedThumbnailUrl
                : (exampleVideo is null || string.IsNullOrWhiteSpace(exampleVideo.VideoId)
                    ? dup?.AnalyzedThumbnailUrl
                    : $"https://i.ytimg.com/vi/{exampleVideo.VideoId}/hqdefault.jpg"),
            AnalysisTimestamp: placeholder ? dup?.AnalysisTimestamp : now,
            AnalysisVersion: opportunity?.AnalysisVersion ?? dup?.AnalysisVersion,
            AuditGeneratedAt: dup?.AuditGeneratedAt,
            FirstClickedAt: dup?.FirstClickedAt,
            DeliverabilityEventAt: dup?.DeliverabilityEventAt
        );

        if (dup is not null && (dup.LastContactedAt is not null || !string.Equals(dup.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase)))
        {
            record = record with
            {
                LastContactedAt = dup.LastContactedAt,
                SuppressionStatus = dup.SuppressionStatus,
                OutreachStatus = dup.OutreachStatus,
                TicketId = dup.TicketId,
                FollowUpStep = dup.FollowUpStep,
                NextFollowUpAt = dup.NextFollowUpAt,
                FirstClickedAt = dup.FirstClickedAt,
                DeliverabilityEventAt = dup.DeliverabilityEventAt
            };
        }

        record = await ApplyGlobalSuppressionToProspectAsync(record, cancellationToken);
        var known = await _store.ListProspectsAsync(cancellationToken);
        record = AcqSendGuard.InheritPriorContact(record, known);
        await _store.UpsertProspectAsync(record, cancellationToken);
        return record;
    }

    public async Task<AcqDraftPrepareResult> PrepareDraftAsync(string prospectId, CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null)
            return new AcqDraftPrepareResult(null, false, "not_found");

        var requestedHandle = p.Handle;
        var requestedUrl = p.ChannelUrl;

        if (!string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase))
            return new AcqDraftPrepareResult(p, false, "suppressed:" + p.SuppressionStatus);

        if (!EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail))
            return new AcqDraftPrepareResult(p, false, "missing_email");

        // Idempotent: already has a complete draft that clears auto-send personalization gates.
        if (!p.PreviewPlaceholder
            && !string.IsNullOrWhiteSpace(p.Subject)
            && !string.IsNullOrWhiteSpace(p.Body)
            && !string.IsNullOrWhiteSpace(p.Observation)
            && CreatorAcquisitionScoring.HasStrongPersonalization(p)
            && CreatorAcquisitionOpportunity.MeetsAutoSendThreshold(p)
            && (string.Equals(p.OutreachStatus, "draft_ready", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase)))
        {
            return new AcqDraftPrepareResult(p, true, "already_complete");
        }

        // Placeholder / missing analysis: re-inspect, then merge sibling evidence onto THIS prospect id.
        if (p.PreviewPlaceholder
            || string.Equals(p.InspectionStatus, "failed", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(p.Observation)
            || p.PriorityScore <= 0)
        {
            try
            {
                var inspected = await InspectAndUpsertAsync(new AcqUpsertProspectRequest(
                    ChannelInput: p.Handle ?? p.ChannelUrl,
                    PrimaryNiche: string.IsNullOrWhiteSpace(p.PrimaryNiche) ? "cooking" : p.PrimaryNiche,
                    Campaign: p.Campaign,
                    Language: p.Language,
                    OfficialWebsite: p.OfficialWebsite,
                    PublicBusinessEmail: p.PublicBusinessEmail,
                    ContactSourceUrl: p.ContactSourceUrl,
                    ContactType: string.IsNullOrWhiteSpace(p.ContactType) || p.ContactType == "none" ? "business" : p.ContactType,
                    Notes: p.Notes
                ), cancellationToken);

                // Inspect may land on a duplicate sibling (same email). Always continue on the requested id.
                if (!string.Equals(inspected.ProspectId, prospectId, StringComparison.OrdinalIgnoreCase))
                {
                    var original = await _store.GetProspectAsync(prospectId, cancellationToken) ?? p;
                    p = await MergeSiblingEvidenceAsync(original, cancellationToken);
                    // Also pull fresh fields from the inspect result explicitly.
                    p = MergeEvidenceFrom(p, inspected);
                }
                else
                {
                    p = inspected;
                    p = await MergeSiblingEvidenceAsync(p, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                p = await MergeSiblingEvidenceAsync(p, cancellationToken);
                if (p.PreviewPlaceholder || string.IsNullOrWhiteSpace(p.Observation))
                    return new AcqDraftPrepareResult(p, false, "inspect_failed:" + TrimPreview(ex.Message));
            }

            await _store.UpsertProspectAsync(p with
            {
                ProspectId = prospectId,
                Handle = string.IsNullOrWhiteSpace(requestedHandle) ? p.Handle : requestedHandle,
                ChannelUrl = string.IsNullOrWhiteSpace(requestedUrl) ? p.ChannelUrl : requestedUrl,
                UpdatedAt = DateTimeOffset.UtcNow
            }, cancellationToken);
            p = await _store.GetProspectAsync(prospectId, cancellationToken) ?? p;
        }
        else
        {
            // Still allow sibling merge when observation exists but personalization is weak.
            var merged = await MergeSiblingEvidenceAsync(p, cancellationToken);
            if (!ReferenceEquals(merged, p)
                || merged.SampleSize != p.SampleSize
                || !string.Equals(merged.Observation, p.Observation, StringComparison.Ordinal)
                || !string.Equals(merged.ExampleVideoTitle, p.ExampleVideoTitle, StringComparison.Ordinal))
            {
                p = merged with
                {
                    ProspectId = prospectId,
                    Handle = string.IsNullOrWhiteSpace(requestedHandle) ? merged.Handle : requestedHandle,
                    ChannelUrl = string.IsNullOrWhiteSpace(requestedUrl) ? merged.ChannelUrl : requestedUrl
                };
                await _store.UpsertProspectAsync(p, cancellationToken);
            }
        }

        if (p.PreviewPlaceholder)
            return new AcqDraftPrepareResult(p, false, "placeholder_inspection");

        // Refresh observation/improvement from stored evidence counts when available.
        var exampleTitle = p.ExampleVideoTitle;
        var sampleSize = p.SampleSize;
        var weakDescriptions = p.WeakDescriptionCount;
        var titleIssues = p.TitleIssueCount;
        string? observation = p.Observation;
        string? improvement = p.SuggestedImprovement;
        string? findingType = p.FindingType;

        if (string.IsNullOrWhiteSpace(exampleTitle)
            && !string.IsNullOrWhiteSpace(improvement))
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                improvement,
                @"For example,\s+on\s+""([^""]+)""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
                exampleTitle = m.Groups[1].Value.Trim();
        }
        if (string.IsNullOrWhiteSpace(findingType) && !string.IsNullOrWhiteSpace(observation))
        {
            findingType = observation.Contains("description", StringComparison.OrdinalIgnoreCase)
                ? "DESCRIPTION_OPPORTUNITY"
                : "TITLE_CLARITY";
        }

        if (CreatorAcquisitionScoring.TryParseObservationEvidence(
                p.Observation, out var parsedCount, out var parsedSample, out var parsedExample, out var isDesc))
        {
            if (sampleSize <= 0) sampleSize = parsedSample;
            if (isDesc) weakDescriptions = Math.Max(weakDescriptions, parsedCount);
            else titleIssues = Math.Max(titleIssues, parsedCount);
            if (string.IsNullOrWhiteSpace(exampleTitle)) exampleTitle = parsedExample;
        }

        if (string.IsNullOrWhiteSpace(exampleTitle)
            && CreatorAcquisitionScoring.TryParseObservationEvidence(
                (p.Observation ?? "") + "\n" + (p.SuggestedImprovement ?? ""), out _, out _, out var legacyExample, out _))
        {
            exampleTitle = legacyExample;
        }

        if (sampleSize > 0 && (weakDescriptions > 0 || titleIssues > 0))
        {
            observation = CreatorAcquisitionScoring.BuildObservation(
                titleIssues, weakDescriptions, sampleSize, exampleTitle);
            improvement = CreatorAcquisitionScoring.BuildImprovement(
                titleIssues, weakDescriptions, exampleTitle);
            findingType = CreatorAcquisitionScoring.ResolveFindingType(
                titleIssues, weakDescriptions, sampleSize, exampleTitle);
        }
        else if (!string.IsNullOrWhiteSpace(observation))
        {
            if (string.IsNullOrWhiteSpace(improvement)
                || !improvement.Contains("For example", StringComparison.OrdinalIgnoreCase)
                || !improvement.Contains("we'd test", StringComparison.OrdinalIgnoreCase))
            {
                improvement = CreatorAcquisitionScoring.BuildImprovement(
                    Math.Max(1, titleIssues), Math.Max(1, weakDescriptions), exampleTitle);
            }
            findingType ??= observation.Contains("description", StringComparison.OrdinalIgnoreCase)
                ? (string.IsNullOrWhiteSpace(exampleTitle) ? "DESCRIPTION_OPPORTUNITY" : "DESCRIPTION_DEPTH")
                : (string.IsNullOrWhiteSpace(exampleTitle) ? "TITLE_CLARITY" : "TITLE_OPPORTUNITY");
        }

        if (string.IsNullOrWhiteSpace(observation))
        {
            var weak = p with
            {
                OutreachStatus = "needs_review",
                Subject = null,
                Body = null,
                ApprovalId = null,
                ContentHash = null,
                ApprovedBy = null,
                ApprovedAt = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _store.UpsertProspectAsync(weak, cancellationToken);
            return new AcqDraftPrepareResult(weak, false, "missing_observation");
        }

        var draftProbe = p with
        {
            Observation = observation,
            SuggestedImprovement = improvement,
            FindingType = findingType,
            ExampleVideoTitle = exampleTitle,
            SampleSize = sampleSize > 0 ? sampleSize : p.SampleSize,
            WeakDescriptionCount = weakDescriptions > 0 ? weakDescriptions : p.WeakDescriptionCount,
            TitleIssueCount = titleIssues > 0 ? titleIssues : p.TitleIssueCount,
            Body = null,
            Subject = null,
            TemplateVersion = CreatorAcquisitionCopy.TemplateVersion,
            PreviewPlaceholder = false
        };
        if (!CreatorAcquisitionScoring.HasStrongPersonalization(draftProbe))
        {
            // Prefer TITLE_CLARITY / DESCRIPTION_OPPORTUNITY so counted evidence without example title still qualifies.
            draftProbe = draftProbe with
            {
                FindingType = observation!.Contains("description", StringComparison.OrdinalIgnoreCase)
                    ? "DESCRIPTION_OPPORTUNITY"
                    : "TITLE_CLARITY",
                SuggestedImprovement = improvement ?? CreatorAcquisitionScoring.BuildImprovement(
                    Math.Max(1, titleIssues), Math.Max(1, weakDescriptions), exampleTitle),
                ExampleVideoTitle = string.IsNullOrWhiteSpace(draftProbe.ExampleVideoTitle)
                    ? exampleTitle
                    : draftProbe.ExampleVideoTitle
            };
        }

        // Last chance: observation + concrete For-example improvement is enough to stamp a draft.
        if (!CreatorAcquisitionScoring.HasStrongPersonalization(draftProbe)
            && !string.IsNullOrWhiteSpace(observation)
            && !string.IsNullOrWhiteSpace(draftProbe.SuggestedImprovement)
            && draftProbe.SuggestedImprovement.Contains("For example", StringComparison.OrdinalIgnoreCase))
        {
            draftProbe = draftProbe with
            {
                FindingType = string.IsNullOrWhiteSpace(draftProbe.FindingType) ? "TITLE_CLARITY" : draftProbe.FindingType,
                ExampleVideoTitle = string.IsNullOrWhiteSpace(draftProbe.ExampleVideoTitle)
                    ? (exampleTitle ?? "recent upload")
                    : draftProbe.ExampleVideoTitle
            };
        }

        if (!CreatorAcquisitionScoring.HasStrongPersonalization(draftProbe))
        {
            var weak = draftProbe with
            {
                OutreachStatus = "needs_review",
                Subject = null,
                Body = null,
                ApprovalId = null,
                ContentHash = null,
                ApprovedBy = null,
                ApprovedAt = null,
                TemplateVersion = CreatorAcquisitionCopy.TemplateVersion,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _store.UpsertProspectAsync(weak, cancellationToken);
            return new AcqDraftPrepareResult(weak, false, "insufficient_personalization");
        }

        var site = TrackedSite();
        var trackedPath = string.IsNullOrWhiteSpace(p.TrackedPath)
            ? $"/api/public/acq/go/{p.OpaqueToken}"
            : p.TrackedPath!;
        var tracked = trackedPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? trackedPath
            : $"{site}{(trackedPath.StartsWith('/') ? trackedPath : "/" + trackedPath)}";
        var variant = OutreachPolicy.PersistVariant(p.EmailVariant, p.ProspectId);
        var subjectVariant = CreatorAcquisitionCopy.SubjectVariantCode(variant);
        var (subject, body) = CreatorAcquisitionCopy.Build(
            variant,
            p.ChannelName,
            p.ChannelName,
            observation!,
            draftProbe.SuggestedImprovement ?? improvement ?? "",
            tracked);

        var known = await _store.ListProspectsAsync(cancellationToken);
        p = AcqSendGuard.InheritPriorContact(p, known);

        // Keep already-contacted creators out of the first-touch approval queue.
        var nextStatus = p.LastContactedAt is not null
            ? (string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.OutreachStatus, "sent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.OutreachStatus, "delivered", StringComparison.OrdinalIgnoreCase)
                    ? (string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase) ? "sent" : p.OutreachStatus)
                    : "sent")
            : "draft_ready";

        var next = p with
        {
            Handle = string.IsNullOrWhiteSpace(requestedHandle) ? p.Handle : requestedHandle,
            ChannelUrl = string.IsNullOrWhiteSpace(requestedUrl) ? p.ChannelUrl : requestedUrl,
            Observation = observation,
            SuggestedImprovement = draftProbe.SuggestedImprovement ?? improvement,
            FindingType = draftProbe.FindingType ?? findingType,
            ExampleVideoTitle = exampleTitle,
            SampleSize = sampleSize > 0 ? sampleSize : p.SampleSize,
            WeakDescriptionCount = weakDescriptions > 0 ? weakDescriptions : p.WeakDescriptionCount,
            TitleIssueCount = titleIssues > 0 ? titleIssues : p.TitleIssueCount,
            Subject = subject,
            Body = body,
            EmailVariant = variant,
            SubjectVariant = subjectVariant,
            MessageVariant = "personalized_audit_v1",
            TemplateVersion = CreatorAcquisitionCopy.TemplateVersion,
            OutreachStatus = nextStatus,
            PreviewPlaceholder = false,
            InspectionStatus = string.Equals(p.InspectionStatus, "failed", StringComparison.OrdinalIgnoreCase)
                ? "completed"
                : p.InspectionStatus,
            ApprovalId = null,
            ContentHash = null,
            ApprovedBy = null,
            ApprovedAt = null,
            AnalyzedVideoTitle = exampleTitle ?? p.AnalyzedVideoTitle,
            AuditGeneratedAt = DateTimeOffset.UtcNow,
            AnalysisTimestamp = p.AnalysisTimestamp ?? DateTimeOffset.UtcNow,
            AnalysisVersion = p.AnalysisVersion ?? CreatorAcquisitionOpportunity.AnalysisVersion,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        if (string.IsNullOrWhiteSpace(next.OpportunityEvidenceJson)
            || next.PersonalizationConfidence is null
            || !CreatorAcquisitionOpportunity.MeetsAutoSendThreshold(next))
        {
            var baseScore = CreatorAcquisitionScoring.Score(new AcqScoreInput(
                next.SubscriberCount,
                next.RecentUploadAt,
                DateTimeOffset.UtcNow,
                next.WeakDescriptionCount,
                next.TitleIssueCount,
                next.SampleSize,
                CreatorAcquisitionScoring.IsVerifiedPublicEmail(next),
                true,
                next.Language ?? "en",
                true,
                false,
                false,
                false,
                false));
            var opp = CreatorAcquisitionOpportunity.Build(
                baseScore,
                next.WeakDescriptionCount,
                next.TitleIssueCount,
                next.SampleSize,
                next.ExampleVideoTitle,
                next.FindingType,
                next.Language ?? "en");
            // Prefer rebuilt evidence when it clears the auto-send bar; otherwise keep prior JSON.
            var rebuilt = next with
            {
                OpportunityEvidenceJson = CreatorAcquisitionOpportunity.ToJson(opp),
                PrimaryOpportunity = opp.PrimaryOpportunity,
                PersonalizationConfidence = opp.PersonalizationConfidence,
                PriorityScore = Math.Max(next.PriorityScore, opp.Score),
                AuditGeneratedAt = next.AuditGeneratedAt ?? DateTimeOffset.UtcNow
            };
            if (CreatorAcquisitionOpportunity.MeetsAutoSendThreshold(rebuilt)
                || string.IsNullOrWhiteSpace(next.OpportunityEvidenceJson)
                || next.PersonalizationConfidence is null)
                next = rebuilt;
        }
        next = next with { ContentHash = CreatorAcquisitionScoring.ContentHash(next) };
        var state = await LoadStateAsync(next.Campaign, cancellationToken);
        var cfg = await ResolveCampaignConfigAsync(next.Campaign, cancellationToken);
        next = StampAutomaticApprovalIfEligible(next, state, cfg, known);
        await _store.UpsertProspectAsync(next, cancellationToken);
        return new AcqDraftPrepareResult(next, true, null);
    }

    private static AcqProspectRecord MergeEvidenceFrom(AcqProspectRecord target, AcqProspectRecord source) =>
        target with
        {
            ChannelName = string.IsNullOrWhiteSpace(target.ChannelName) || target.ChannelName.StartsWith('@')
                ? source.ChannelName
                : target.ChannelName,
            ChannelId = target.ChannelId ?? source.ChannelId,
            SubscriberCount = target.SubscriberCount > 0 ? target.SubscriberCount : source.SubscriberCount,
            VideoCount = target.VideoCount > 0 ? target.VideoCount : source.VideoCount,
            RecentUploadAt = target.RecentUploadAt ?? source.RecentUploadAt,
            CadenceDays = target.CadenceDays ?? source.CadenceDays,
            TypicalViewRange = target.TypicalViewRange ?? source.TypicalViewRange,
            OfficialWebsite = target.OfficialWebsite ?? source.OfficialWebsite,
            ChannelFitScore = Math.Max(target.ChannelFitScore, source.ChannelFitScore),
            AuditOpportunityScore = Math.Max(target.AuditOpportunityScore, source.AuditOpportunityScore),
            PurchaseLikelihoodScore = Math.Max(target.PurchaseLikelihoodScore, source.PurchaseLikelihoodScore),
            PriorityScore = Math.Max(target.PriorityScore, source.PriorityScore),
            InspectionStatus = source.PreviewPlaceholder ? target.InspectionStatus : "completed",
            PreviewPlaceholder = target.PreviewPlaceholder && source.PreviewPlaceholder,
            Observation = string.IsNullOrWhiteSpace(target.Observation) ? source.Observation : target.Observation,
            SuggestedImprovement = string.IsNullOrWhiteSpace(target.SuggestedImprovement) ? source.SuggestedImprovement : target.SuggestedImprovement,
            EvidenceSummary = string.IsNullOrWhiteSpace(target.EvidenceSummary) ? source.EvidenceSummary : target.EvidenceSummary,
            EvidenceAt = target.EvidenceAt ?? source.EvidenceAt,
            WeakDescriptionCount = Math.Max(target.WeakDescriptionCount, source.WeakDescriptionCount),
            TitleIssueCount = Math.Max(target.TitleIssueCount, source.TitleIssueCount),
            SampleSize = Math.Max(target.SampleSize, source.SampleSize),
            FindingType = string.IsNullOrWhiteSpace(target.FindingType) ? source.FindingType : target.FindingType,
            ExampleVideoTitle = string.IsNullOrWhiteSpace(target.ExampleVideoTitle) ? source.ExampleVideoTitle : target.ExampleVideoTitle,
            ScoreBreakdownJson = string.IsNullOrWhiteSpace(target.ScoreBreakdownJson) ? source.ScoreBreakdownJson : target.ScoreBreakdownJson,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    /// <summary>
    /// Copy analysis fields from a better sibling prospect onto a thin/placeholder row.
    /// Match by verified email first, then exact handle only — never loose substring handles
    /// (e.g. detoxinista ↛ detoxinistarecipes celebrity sibling).
    /// </summary>
    private async Task<AcqProspectRecord> MergeSiblingEvidenceAsync(
        AcqProspectRecord p,
        CancellationToken cancellationToken)
    {
        if (!p.PreviewPlaceholder
            && !string.IsNullOrWhiteSpace(p.Observation)
            && p.SampleSize > 0
            && p.PriorityScore >= 70)
            return p;

        var all = await _store.ListProspectsAsync(cancellationToken);
        var email = p.PublicBusinessEmail?.Trim().ToLowerInvariant();
        var handleKey = InMemoryCreatorAcquisitionStore.NormalizeHandle(p.Handle);

        AcqProspectRecord? Pick(IEnumerable<AcqProspectRecord> pool) =>
            pool
                .Where(o => !string.Equals(o.ProspectId, p.ProspectId, StringComparison.OrdinalIgnoreCase))
                .Where(o => !o.PreviewPlaceholder)
                .Where(o => !string.IsNullOrWhiteSpace(o.Observation) && o.PriorityScore > 0)
                .OrderByDescending(o => o.PriorityScore >= 70)
                .ThenByDescending(o => o.SubscriberCount is >= 1000 and <= 100000)
                .ThenByDescending(o => o.PriorityScore)
                .ThenByDescending(o => o.SampleSize)
                .FirstOrDefault();

        AcqProspectRecord? sib = null;
        if (!string.IsNullOrWhiteSpace(email))
        {
            sib = Pick(all.Where(o =>
                string.Equals(o.PublicBusinessEmail?.Trim(), email, StringComparison.OrdinalIgnoreCase)));
        }
        if (sib is null && !string.IsNullOrWhiteSpace(handleKey))
        {
            sib = Pick(all.Where(o =>
                string.Equals(InMemoryCreatorAcquisitionStore.NormalizeHandle(o.Handle), handleKey, StringComparison.OrdinalIgnoreCase)));
        }

        if (sib is null) return p;
        return MergeEvidenceFrom(p, sib);
    }

    public async Task<AcqDraftPrepareBatchResult> PrepareDraftBatchAsync(
        AcqDraftPrepareBatchRequest request,
        CancellationToken cancellationToken)
    {
        var campaign = string.IsNullOrWhiteSpace(request.Campaign)
            ? CreatorAcquisitionCampaigns.Cook001
            : request.Campaign!.Trim();
        var all = await _store.ListProspectsAsync(cancellationToken);
        IEnumerable<AcqProspectRecord> candidates = all;

        if (request.ProspectIds is { Count: > 0 })
        {
            var idSet = request.ProspectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            candidates = all.Where(p => idSet.Contains(p.ProspectId));
        }
        else
        {
            candidates = all.Where(p =>
                string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase));
            // COOK-001 automatic prep must not burn the tick on non-cooking pollution.
            if (string.Equals(campaign, CreatorAcquisitionCampaigns.Cook001, StringComparison.OrdinalIgnoreCase))
            {
                var cfg = await ResolveCampaignConfigAsync(campaign, cancellationToken);
                candidates = candidates.Where(p => MatchesCampaignAudience(p, cfg));
            }
            var filter = (request.Filter ?? "email_found").Trim().ToLowerInvariant();
            // Automatic prep: only verified sendable contacts. Prefer first drafts.
            // Do NOT endlessly re-stamp every weak draft (that produced 50 drafts / 0 emails).
            candidates = candidates.Where(p =>
                EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail)
                && string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase)
                && p.PriorityScore >= 0
                && p.LastContactedAt is null);
            if (filter is "email_found" or "verified")
            {
                candidates = candidates.Where(CreatorAcquisitionScoring.IsVerifiedPublicEmail);
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var material = candidates.ToList();
            static bool NeedsFirstDraft(AcqProspectRecord p) =>
                p.PreviewPlaceholder
                || string.IsNullOrWhiteSpace(p.Subject)
                || string.IsNullOrWhiteSpace(p.Body)
                || string.Equals(p.OutreachStatus, "needs_review", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.OutreachStatus, "discovered", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(p.OutreachStatus, "draft_ready", StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(p.Subject) || string.IsNullOrWhiteSpace(p.Body)));

            static bool NeedsLimitedRefresh(AcqProspectRecord p, DateTimeOffset now) =>
                !NeedsFirstDraft(p)
                && !string.IsNullOrWhiteSpace(p.Subject)
                && !string.IsNullOrWhiteSpace(p.Body)
                && (
                    p.AuditGeneratedAt is null
                    || string.IsNullOrWhiteSpace(p.OpportunityEvidenceJson)
                    || !CreatorAcquisitionScoring.HasStrongPersonalization(p)
                    || !CreatorAcquisitionOpportunity.MeetsAutoSendThreshold(p))
                && (p.AuditGeneratedAt is null || (now - p.AuditGeneratedAt.Value).TotalDays >= 7);

            if (request.Force)
            {
                candidates = material;
            }
            else
            {
                var first = material.Where(NeedsFirstDraft)
                    .OrderByDescending(p => p.PriorityScore)
                    .Take(8);
                var refresh = material.Where(p => NeedsLimitedRefresh(p, nowUtc))
                    .OrderByDescending(p => p.PriorityScore)
                    .Take(3);
                candidates = first.Concat(refresh)
                    .GroupBy(p => p.ProspectId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First());
            }
        }

        var list = candidates
            .OrderByDescending(p => p.PriorityScore)
            .Take(request.Force || request.ProspectIds is { Count: > 0 } ? 100 : 11)
            .ToList();

        var results = new List<AcqDraftPrepareBatchItem>();
        var prepared = 0;
        var failed = 0;
        var skipped = 0;
        foreach (var c in list)
        {
            // Skip NOT QUALIFIED unless force / explicit ids
            if (request.ProspectIds is null or { Count: 0 }
                && !request.Force
                && !c.PreviewPlaceholder
                && c.PriorityScore > 0
                && c.PriorityScore < 70
                && !string.IsNullOrWhiteSpace(c.Subject)
                && !string.IsNullOrWhiteSpace(c.Body))
            {
                skipped++;
                results.Add(new AcqDraftPrepareBatchItem(c.ProspectId, c.Handle, false, "not_qualified", null));
                continue;
            }

            var result = await PrepareDraftAsync(c.ProspectId, cancellationToken);
            // Do not count idempotent already_complete as newly drafted (inflates draftsPrepared).
            if (result.DraftPrepared
                && !string.Equals(result.Reason, "already_complete", StringComparison.OrdinalIgnoreCase))
            {
                prepared++;
                results.Add(new AcqDraftPrepareBatchItem(
                    c.ProspectId, c.Handle, true, result.Reason, result.Prospect?.Subject));
            }
            else if (result.DraftPrepared)
            {
                skipped++;
                results.Add(new AcqDraftPrepareBatchItem(
                    c.ProspectId, c.Handle, false, "already_complete", result.Prospect?.Subject));
            }
            else
            {
                failed++;
                results.Add(new AcqDraftPrepareBatchItem(
                    c.ProspectId, c.Handle, false, result.Reason ?? "failed", null));
            }
        }

        return new AcqDraftPrepareBatchResult(list.Count, prepared, failed, skipped, results);
    }

    public async Task<(AcqApprovalRecord? Approval, string? Error)> ApproveBatchAsync(
        AcqApproveBatchRequest request,
        string approver,
        CancellationToken cancellationToken)
    {
        if (request.ProspectIds.Count is <= 0 or > MaxBatchApprove)
            return (null, $"Batch must contain 1–{MaxBatchApprove} recipients.");

        var included = new List<string>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in request.ProspectIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var p = await _store.GetProspectAsync(id, cancellationToken);
            if (p is null) return (null, $"Unknown prospect {id}.");
            if (p.PreviewPlaceholder) return (null, $"{id} is a placeholder and cannot be approved.");
            if (string.IsNullOrWhiteSpace(p.Subject) || string.IsNullOrWhiteSpace(p.Body) || string.IsNullOrWhiteSpace(p.Observation))
                return (null, $"{id} has no draft.");
            if (CreatorAcquisitionCopy.LooksLikeLegacyPersonalSender(p.Subject, p.Body))
                return (null, $"{id} still uses the legacy personal-name template. Regenerate the draft first.");
            if (!CreatorAcquisitionScoring.HasStrongPersonalization(p))
                return (null, $"{id} personalization is too weak for outreach (needs_review).");
            if (!CreatorAcquisitionScoring.IsVerifiedPublicEmail(p))
                return (null, $"{id} has no verified public business email.");
            // Admin Approvals is the human gate — score / band / stale are automation-only.
            if (!string.Equals(p.InspectionStatus, "completed", StringComparison.OrdinalIgnoreCase)
                && !p.PreviewPlaceholder
                && string.IsNullOrWhiteSpace(p.Observation))
                return (null, $"{id} inspection is incomplete.");
            if (!string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase))
                return (null, $"{id} is suppressed.");
            if (OutreachPolicy.IsSpamTrapOrInvalid(p.PublicBusinessEmail))
                return (null, $"{id} email looks invalid or spamtrap.");
            if (p.LastContactedAt is not null)
                return (null, $"{id} was already contacted — use Ready to Send / follow-up, not re-approve.");
            var hash = CreatorAcquisitionScoring.ContentHash(p);
            included.Add(p.ProspectId);
            hashes[p.ProspectId] = hash;
        }

        var approval = new AcqApprovalRecord(
            AcqIds.NewApprovalId(),
            approver,
            DateTimeOffset.UtcNow,
            request.Campaign,
            included,
            hashes,
            request.AudienceQueryVersion ?? "v1",
            Math.Clamp(Math.Max(request.MaximumSends, included.Count), 1, OutreachPolicy.ConfiguredMaxDailyLimit),
            DateTimeOffset.UtcNow.AddDays(7)
        );
        await _store.SaveApprovalAsync(approval, cancellationToken);
        foreach (var id in included)
        {
            var p = await _store.GetProspectAsync(id, cancellationToken);
            if (p is null) continue;
            await _store.UpsertProspectAsync(p with
            {
                ApprovalId = approval.ApprovalId,
                ContentHash = hashes[id],
                OutreachStatus = "approved",
                ApprovedBy = approver,
                ApprovedAt = approval.ApprovedAt,
                UpdatedAt = DateTimeOffset.UtcNow
            }, cancellationToken);
        }
        return (approval, null);
    }

    public async Task<AcqWeekdaySendResult> RunWeekdaySendAsync(string campaign, CancellationToken cancellationToken, bool? dryRunOverride = null)
    {
        var reasons = new List<string>();
        var state = await LoadStateAsync(campaign, cancellationToken);
        if (!state.AllowWeekends && !CreatorAcquisitionScoring.IsWeekdayEastern(DateTimeOffset.UtcNow))
            return new AcqWeekdaySendResult(
                state.MarketingSendingEnabled, 0, 0, 0, ["weekend_eastern"],
                state.DailyLimit, null, null, 0, 0, null, false, 0, 0, 0, 0,
                null, campaign, false, "WEEKEND_HOLD");
        if (!state.MarketingSendingEnabled)
            return new AcqWeekdaySendResult(false, 0, 0, 0, ["marketing_sending_disabled"]);

        var hmac = await _secrets.GetValueAsync("outreach/unsubscribe-hmac", secure: true, cancellationToken);
        if (string.IsNullOrWhiteSpace(hmac))
            return new AcqWeekdaySendResult(state.MarketingSendingEnabled, 0, 0, 0, ["unsubscribe_signing_missing"]);

        var unsubOk = true;
        if (!unsubOk)
            return new AcqWeekdaySendResult(state.MarketingSendingEnabled, 0, 0, 0, ["unsubscribe_endpoint_unhealthy"]);

        var all = await _store.ListProspectsAsync(cancellationToken);
        var today = CreatorAcquisitionScoring.EasternDate(DateTimeOffset.UtcNow).Date;
        var runYmd = today.ToString("yyyy-MM-dd");
        var cohortRunId = $"{campaign}-{runYmd}";
        var sentToday = all.Count(p =>
            string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
            && p.LastContactedAt is not null
            && CreatorAcquisitionScoring.EasternDate(p.LastContactedAt.Value).Date == today);
        var remaining = Math.Max(0, state.DailyLimit - sentToday);
        if (remaining == 0)
            return new AcqWeekdaySendResult(true, 0, 0, 0, ["daily_limit_reached"], state.DailyLimit, cohortRunId, state.RampBlockReason);

        // Distinct contacted emails (not prospect rows) — duplicate CRM rows for one recipient
        // must not inflate bounce/complaint/unsub rates past the safety thresholds.
        var health = OutreachPolicy.HealthFromProspects(all);
        // Full daily capacity drives replenishment/continuation. Soft health reduce only caps SES
        // volume when ramp is enabled — automatic COOK-001 with saved DailyLimit 100 must not be
        // silently reduced to RampStage/2 while the UI shows Remaining = DailyLimit - sentToday.
        var dailyCapacityRemaining = remaining;
        var deliverabilityPaused = false;
        if (health.Unhealthy)
        {
            await _store.SaveRampAsync(campaign, new AcqRampPersist(state.RampStage, 0, runYmd, health.Reason), cancellationToken);
            // Hard stop for all rate thresholds (bounce 3%, complaint 0.1%, unsubscribe 2%).
            // Uses existing ComplaintPause + ramp blockReason; owner must clear — no auto-resume.
            // Dispatch capacity is held at 0, but safe upstream prep (discover / contact / draft)
            // continues so the pipeline does not starve while paused.
            if (OutreachPolicy.IsDeliverabilitySafetyReason(health.Reason))
            {
                await _store.SaveCampaignFlagsAsync(campaign, state.MarketingSendingEnabled, true, cancellationToken);
                deliverabilityPaused = true;
                remaining = 0;
                dailyCapacityRemaining = 0;
                reasons.Add($"health_stop:{health.Reason}");
                state = await LoadStateAsync(campaign, cancellationToken);
            }
            else if (state.RampEnabled)
            {
                remaining = Math.Min(remaining, Math.Max(1, state.RampStage / 2));
                reasons.Add($"health_reduce:{health.Reason}");
            }
            else
            {
                reasons.Add($"health_advisory:{health.Reason}");
            }
        }
        // Latched safety pause must keep SES at 0 even after the rolling window ages to
        // INSUFFICIENT_SAMPLE / non-unhealthy. Only owner-authorized resume clears this.
        if (!deliverabilityPaused
            && (state.ComplaintPause || OutreachPolicy.IsDeliverabilitySafetyReason(state.RampBlockReason)))
        {
            deliverabilityPaused = true;
            remaining = 0;
            dailyCapacityRemaining = 0;
            reasons.Add(
                state.ComplaintPause
                    ? "health_stop:complaint_pause_latched"
                    : $"health_stop:{state.RampBlockReason}");
        }

        // Controlled recovery: monitor individual adverse events even below MinSendsForRate,
        // enforce conservative 2 -> 5 -> 10/day caps, and progress only after >=72h + confirmed delivery.
        var recovery = await _store.GetControlledRecoveryAsync(campaign, cancellationToken);
        if (!deliverabilityPaused && recovery is { Active: true })
        {
            var (nextRecovery, exitedToNormal, stoppedBy) = OutreachPolicy.EvaluateControlledRecovery(
                recovery, all, health, DateTimeOffset.UtcNow);
            if (stoppedBy is not null)
            {
                await _store.SaveControlledRecoveryAsync(campaign, nextRecovery, cancellationToken);
                await _store.SaveCampaignFlagsAsync(campaign, state.MarketingSendingEnabled, true, cancellationToken);
                await _store.SaveRampAsync(campaign, new AcqRampPersist(state.RampStage, 0, runYmd, stoppedBy), cancellationToken);
                deliverabilityPaused = true;
                remaining = 0;
                dailyCapacityRemaining = 0;
                reasons.Add($"health_stop:{stoppedBy}");
                state = await LoadStateAsync(campaign, cancellationToken);
            }
            else
            {
                if (exitedToNormal || nextRecovery != recovery)
                    await _store.SaveControlledRecoveryAsync(campaign, nextRecovery, cancellationToken);
                if (nextRecovery.Active)
                {
                    var recoveryCap = OutreachPolicy.ControlledRecoveryDailyCap(nextRecovery.Step);
                    var recoveryRemaining = Math.Max(0, recoveryCap - sentToday);
                    remaining = Math.Min(remaining, recoveryRemaining);
                    dailyCapacityRemaining = Math.Min(dailyCapacityRemaining, recoveryRemaining);
                    if (remaining == 0)
                    {
                        await PersistDeliverabilitySnapshotAsync(campaign, health, state, cancellationToken);
                        return new AcqWeekdaySendResult(
                            true, 0, 0, 0, ["recovery_daily_cap_reached"],
                            state.DailyLimit, cohortRunId, null, 0, 0, null,
                            dryRunOverride ?? false, 0, 0, 0, 0,
                            null, campaign, false, "RECOVERY_DAILY_CAP_REACHED");
                    }
                }
            }
        }
        await PersistDeliverabilitySnapshotAsync(campaign, health, state, cancellationToken);

        var cfg = await ResolveCampaignConfigAsync(campaign, cancellationToken);
        var dryRun = dryRunOverride ?? cfg.DryRun;
        if (!string.Equals(cfg.SendingMode, "automatic", StringComparison.OrdinalIgnoreCase) || !cfg.AutoSend)
        {
            var prepBudget = deliverabilityPaused ? ReadyInventoryTarget : remaining;
            var replenished = prepBudget > 0
                ? await ReplenishCampaignInventoryAsync(cfg, prepBudget, cancellationToken)
                : new AcqReplenishStats(0, 0, 0);
            var manualReasons = new List<string> { "manual_approval_mode" };
            if (deliverabilityPaused) manualReasons.Add($"health_stop:{health.Reason}");
            return new AcqWeekdaySendResult(
                state.MarketingSendingEnabled, 0, 0, 0,
                manualReasons,
                state.DailyLimit, cohortRunId,
                deliverabilityPaused ? health.Reason : state.RampBlockReason,
                0, 0, null,
                dryRun, 0, replenished.Discovered, replenished.EmailsFound, replenished.DraftsPrepared,
                cfg.SendingMode, campaign, false,
                deliverabilityPaused ? "DELIVERABILITY_PAUSE" : null);
        }

        remaining = await CapRemainingByProviderAsync(remaining, cancellationToken);
        dailyCapacityRemaining = await CapRemainingByProviderAsync(dailyCapacityRemaining, cancellationToken);
        await PromoteAutomaticReadyDraftsAsync(campaign, state, cancellationToken);
        all = await _store.ListProspectsAsync(cancellationToken);
        var replenish = new AcqReplenishStats(0, 0, 0);
        var deadline = DateTime.UtcNow.AddSeconds(DispatchTickBudgetSeconds);

        // Capacity-first: replenish toward ReadyInventoryTarget while daily capacity remains.
        // Dry-run still replenishes (no SES); only the send loop is simulated.
        // Safety pause holds SES at 0 but still tops up prep inventory.
        var prepSlots = deliverabilityPaused
            ? ReadyInventoryTarget
            : dailyCapacityRemaining;
        if (prepSlots > 0)
        {
            var readyBefore = CountReadyToSend(all.ToList(), cfg, state, DateTimeOffset.UtcNow);
            if (readyBefore < ReadyInventoryTarget)
                replenish = await ReplenishCampaignInventoryAsync(
                    cfg,
                    Math.Max(prepSlots, ReadyInventoryTarget - readyBefore),
                    cancellationToken,
                    deadline);
            all = await _store.ListProspectsAsync(cancellationToken);
        }

        if (deliverabilityPaused)
        {
            // Persist prep-only run evidence. Prior pause early-return skipped SaveCohortRun,
            // so Dynamo had no ACQRUN even when discovery/contact/draft work executed.
            var pausePersistKey = dryRun ? cohortRunId + "-dry" : cohortRunId;
            await _store.SaveCohortRunAsync(campaign, pausePersistKey, System.Text.Json.JsonSerializer.Serialize(new
            {
                runId = pausePersistKey,
                sent = 0,
                wouldSend = 0,
                dryRun,
                evaluated = 0,
                sesAttempted = 0,
                attempted = 0,
                skipped = 0,
                dailyLimit = state.DailyLimit,
                reasonCounts = reasons
                    .GroupBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
                creatorsDiscovered = replenish.Discovered,
                discovered = replenish.Discovered,
                contactDiscoveryAttempted = replenish.ContactDiscoveryAttempted,
                emailsAttempted = replenish.ContactDiscoveryAttempted,
                processed = replenish.ContactDiscoveryAttempted,
                publicEmailsFound = replenish.EmailsFound,
                emailsFound = replenish.EmailsFound,
                invalidEmails = replenish.InvalidEmails,
                noPublicEmail = replenish.NoPublicEmail,
                draftsPrepared = replenish.DraftsPrepared,
                ready = CountReadyToSend(all.ToList(), cfg, state, DateTimeOffset.UtcNow),
                readyBeforeSend = replenish.ReadyAfter,
                stopReason = "DELIVERABILITY_PAUSE",
                dailyCapacityRemaining = 0,
                sendCapacityRemaining = 0,
                dispatchBlocked = true
            }), cancellationToken);

            // Keep configured DailyLimit in the result (do not report 0 — that confuses
            // "effective capacity held at 0" with "campaign limit misconfigured to 0").
            return new AcqWeekdaySendResult(
                state.MarketingSendingEnabled, 0, 0, 0,
                reasons,
                state.DailyLimit, cohortRunId, health.Reason,
                0, 0, null, dryRun, 0,
                replenish.Discovered, replenish.EmailsFound, replenish.DraftsPrepared,
                cfg.SendingMode, campaign, false, "DELIVERABILITY_PAUSE",
                replenish.ContactDiscoveryAttempted, replenish.InvalidEmails, replenish.NoPublicEmail);
        }

        var nowSend = DateTimeOffset.UtcNow;
        var candidates = all
            .Where(p => string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase))
            .Where(p => MatchesCampaignAudience(p, cfg))
            .Where(p =>
                SendLaneFor(p, nowSend, state, all) == "ready_to_send"
                || CreatorAcquisitionScoring.IsFollowUpDue(p, nowSend))
            .OrderByDescending(p => SendLaneFor(p, nowSend, state, all) == "ready_to_send")
            .ThenByDescending(p => CreatorAcquisitionScoring.IsFollowUpDue(p, nowSend))
            .ThenByDescending(p => p.PriorityScore)
            .ToList();

        var sent = 0;
        var skipped = 0;
        var evaluated = 0;
        var sesAttempted = 0;
        var initialSesAttempted = 0;
        var initialSesAccepted = 0;
        var followupSesAttempted = 0;
        var followupSesAccepted = 0;
        var wouldSend = 0;
        var sentThisRunByApproval = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Skip(string prospectId, string reason)
        {
            skipped++;
            reasons.Add($"{prospectId}:{reason}");
        }

        foreach (var candidate in candidates)
        {
            if ((dryRun ? wouldSend : sent) >= remaining) break;
            evaluated++;
            var p = candidate;
            var outreach = EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail)
                ? await _appDataStore.GetOutreachContactAsync(p.PublicBusinessEmail!, cancellationToken)
                : null;
            if (outreach is not null && string.Equals(outreach.Status, "unsubscribed", StringComparison.OrdinalIgnoreCase))
            {
                Skip(p.ProspectId, "unsubscribed");
                continue;
            }
            if (outreach is not null && outreach.Status.Contains("bounce", StringComparison.OrdinalIgnoreCase))
            {
                Skip(p.ProspectId, "hard_bounce");
                continue;
            }
            if (EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail))
            {
                var user = await _appDataStore.GetUserByEmailAsync(p.PublicBusinessEmail!, cancellationToken);
                var entitled = user is not null && await _appDataStore.UserHasActiveEntitlementAsync(user.UserId, "premium", cancellationToken);
                if (user is not null && (user.Purchased || entitled))
                {
                    Skip(p.ProspectId, "existing_customer");
                    continue;
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                Skip(p.ProspectId, "tick_budget");
                break;
            }

            var history = AcqSendGuard.HistoryBlockReason(all, p, CreatorAcquisitionScoring.IsFollowUpDue(p, DateTimeOffset.UtcNow));
            if (history is not null)
            {
                var inherited = AcqSendGuard.InheritPriorContact(p, all);
                if (!ReferenceEquals(inherited, p)
                    && (inherited.LastContactedAt is not null
                        || !string.Equals(inherited.OutreachStatus, p.OutreachStatus, StringComparison.OrdinalIgnoreCase)))
                {
                    await _store.UpsertProspectAsync(inherited, cancellationToken);
                    p = inherited;
                }
                Skip(p.ProspectId, history);
                continue;
            }
            var ledgerBlock = await GlobalSuppressionBlockAsync(p.PublicBusinessEmail, cancellationToken);
            if (ledgerBlock is not null)
            {
                Skip(p.ProspectId, ledgerBlock);
                continue;
            }

            if (p.Strategic)
            {
                Skip(p.ProspectId, "strategic_manual_only");
                continue;
            }
            if (AcquisitionTaxonomy.IsChinaPriorityBlocked(p.Market ?? p.Country))
            {
                Skip(p.ProspectId, "china_not_a_priority");
                continue;
            }

            var gate = CreatorAcquisitionScoring.ExplainSendEligibility(p, DateTimeOffset.UtcNow, state, alreadyContacted: p.LastContactedAt is not null);
            if (!gate.Ok)
            {
                Skip(p.ProspectId, gate.Reason);
                continue;
            }

            var followUpDue = CreatorAcquisitionScoring.IsFollowUpDue(p, DateTimeOffset.UtcNow);
            if (followUpDue && (!cfg.AutoFollowUps || p.FollowUpStep >= Math.Clamp(cfg.MaxFollowUps, 0, OutreachPolicy.DefaultMaxFollowUps)))
            {
                Skip(p.ProspectId, followUpDue ? "follow_up_cap" : "follow_up_disabled");
                continue;
            }
            var extraThisRun = 0;
            if (!state.StandingCampaignApproval && !followUpDue)
            {
                var approval = p.ApprovalId is null ? null : await _store.GetApprovalAsync(p.ApprovalId, cancellationToken);
                if (approval is null || approval.ExpiresAt < DateTimeOffset.UtcNow)
                {
                    Skip(p.ProspectId, "approval_expired");
                    continue;
                }
                var priorForApproval = all.Count(x =>
                    string.Equals(x.ApprovalId, approval.ApprovalId, StringComparison.OrdinalIgnoreCase)
                    && x.LastContactedAt is not null);
                extraThisRun = sentThisRunByApproval.GetValueOrDefault(approval.ApprovalId);
                if (priorForApproval + extraThisRun >= approval.MaximumSends)
                {
                    Skip(p.ProspectId, "approval_cap");
                    continue;
                }
                if (!approval.ContentHashes.TryGetValue(p.ProspectId, out var approvedHash)
                    || !string.Equals(approvedHash, CreatorAcquisitionScoring.ContentHash(p), StringComparison.Ordinal))
                {
                    Skip(p.ProspectId, "approval_invalidated");
                    continue;
                }
            }

            var variant = OutreachPolicy.PersistVariant(p.EmailVariant, p.ProspectId);
            if (followUpDue)
            {
                var siteFu = TrackedSite();
                var trackedFu = OutreachPolicy.BuildTrackedUrl(siteFu, p.OpaqueToken, p.ProspectId, variant, runYmd, p.PrimaryNiche ?? "cooking");
                var (fuSubject, fuBody) = CreatorAcquisitionCopy.BuildFollowUp(
                    p.FollowUpStep,
                    p.ChannelName,
                    p.ChannelName,
                    p.Observation ?? "",
                    trackedFu);
                p = p with { Subject = fuSubject, Body = fuBody, EmailVariant = variant, UpdatedAt = DateTimeOffset.UtcNow };
                await _store.UpsertProspectAsync(p, cancellationToken);
            }
            else if (!string.Equals(p.EmailVariant, variant, StringComparison.Ordinal))
            {
                p = p with { EmailVariant = variant, UpdatedAt = DateTimeOffset.UtcNow };
                await _store.UpsertProspectAsync(p, cancellationToken);
            }
            if (dryRun)
            {
                wouldSend++;
                continue;
            }
            if (!await ClaimOutreachIdentityAsync(p, followUpDue, cancellationToken))
            {
                var (reconciled, claimed, skipReason) =
                    await ReconcileFailedIdentityClaimAsync(p, followUpDue, all.ToList(), cancellationToken);
                p = reconciled;
                if (!claimed)
                {
                    Skip(p.ProspectId, skipReason ?? AcqSendGuard.ReasonAlreadyContacted);
                    continue;
                }
            }

            var unsub = UnsubscribeUrl(p.PublicBusinessEmail!, hmac);
            var site = TrackedSite();
            var tracked = OutreachPolicy.BuildTrackedUrl(site, p.OpaqueToken, p.ProspectId, variant, runYmd, p.PrimaryNiche ?? "cooking");
            var prepared = p with { EmailVariant = variant, CohortRunId = cohortRunId, Subject = p.Subject, Body = p.Body };
            var mime = CreatorAcquisitionMail.Build(prepared, state, Site(), unsub, tracked);
            if (CreatorAcquisitionMail.TagsContainPii(mime.SesTags))
            {
                await ReleaseOutreachIdentityAsync(p, followUpDue, cancellationToken);
                Skip(p.ProspectId, "pii_in_tags");
                continue;
            }

            // Only SES API calls count as send attempts — gate evaluations do not.
            sesAttempted++;
            if (followUpDue) followupSesAttempted++;
            else initialSesAttempted++;
            string? sesMessageId = null;
            try
            {
                var sendReq = new SendRawEmailRequest
                {
                    Source = mime.FromHeader,
                    Destinations = [p.PublicBusinessEmail!],
                    RawMessage = new RawMessage { Data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mime.RawRfc822)) },
                    Tags = mime.SesTags.Select(kv => new MessageTag { Name = kv.Key, Value = kv.Value }).ToList(),
                    ConfigurationSetName = string.IsNullOrWhiteSpace(state.ConfigSet)
                        ? "yb-creator-acquisition"
                        : state.ConfigSet
                };
                var sesRes = await _ses.SendRawEmailAsync(sendReq, cancellationToken);
                sesMessageId = sesRes.MessageId;
                var sentAt = DateTimeOffset.UtcNow;
                // Use the lane decision that claimed identity — do not re-derive IsFollowUpDue
                // after SES or a successful follow-up can persist FollowUpStep=0 and re-queue forever.
                string? ticketId = null;
                try
                {
                    ticketId = await _appDataStore.SaveSupportTicketAsync(
                        new SupportTicketRequest(
                            Email: p.PublicBusinessEmail!,
                            Name: p.ChannelName,
                            Subject: p.Subject!,
                            Message: p.Body ?? "",
                            ProductArea: "creator_acquisition",
                            ChannelUrl: p.ChannelUrl,
                            OrderReference: p.ProspectId,
                            AccountEmail: null,
                            Source: "founder_outreach"),
                        linkedUserId: null,
                        cancellationToken);
                    await _appDataStore.SaveSupportReplyAsync(ticketId, p.Subject!, p.Body ?? "", sesRes.MessageId, "queued", cancellationToken);
                    await _appDataStore.MarkOutreachSentAsync(p.PublicBusinessEmail!, sentAt, cancellationToken);
                }
                catch
                {
                    // SES already accepted — persist the MessageId even if ticket write fails.
                }

                await _store.UpsertProspectAsync(prepared with
                {
                    OutreachStatus = "sent",
                    LastContactedAt = sentAt,
                    TicketId = ticketId,
                    EmailVariant = variant,
                    CohortRunId = cohortRunId,
                    LastSesMessageId = sesRes.MessageId,
                    FollowUpStep = followUpDue
                        ? Math.Min(2, p.FollowUpStep + 1)
                        : 0,
                    NextFollowUpAt = followUpDue
                        ? (p.FollowUpStep + 1 >= 2 ? null : sentAt.AddDays(5))
                        : sentAt.AddDays(4),
                    UpdatedAt = sentAt
                }, cancellationToken);
                try
                {
                    await _appDataStore.TrackEventAsync("acq_email_sent", p.ProspectId, new Dictionary<string, string?>
                    {
                        ["campaign"] = campaign,
                        ["token"] = p.OpaqueToken,
                        ["variant"] = variant,
                        ["run"] = cohortRunId
                    }, cancellationToken);
                }
                catch
                {
                }
                sent++;
                if (followUpDue) followupSesAccepted++;
                else initialSesAccepted++;
                if (p.ApprovalId is not null)
                    sentThisRunByApproval[p.ApprovalId] = extraThisRun + 1;
                await Task.Delay(120, cancellationToken);
            }
            catch (Exception ex)
            {
                // Never release after SES accepted — that enables duplicate retries.
                if (string.IsNullOrWhiteSpace(sesMessageId))
                    await ReleaseOutreachIdentityAsync(p, followUpDue, cancellationToken);
                Skip(p.ProspectId, string.IsNullOrWhiteSpace(sesMessageId)
                    ? $"ses:{ex.Message}"
                    : $"ses_persist:{ex.Message}");
            }
        }

        // READY=0 still replenishes. Do not end the run because the send list was empty.
        var usedAfterSend = dryRun ? wouldSend : sent;
        var stillNeed = Math.Max(0, dailyCapacityRemaining - usedAfterSend);
        if (stillNeed > 0 && DateTime.UtcNow < deadline)
        {
            var post = await ReplenishCampaignInventoryAsync(cfg, stillNeed, cancellationToken, deadline);
            replenish = new AcqReplenishStats(
                replenish.Discovered + post.Discovered,
                replenish.EmailsFound + post.EmailsFound,
                replenish.DraftsPrepared + post.DraftsPrepared,
                replenish.ContactDiscoveryAttempted + post.ContactDiscoveryAttempted,
                replenish.InvalidEmails + post.InvalidEmails,
                replenish.NoPublicEmail + post.NoPublicEmail,
                post.ReadyAfter);
        }

        // Second send pass if replenishment produced ready inventory and tick budget remains.
        // SES volume still respects health-capped `remaining`.
        if (!dryRun && DateTime.UtcNow < deadline && sent < remaining && replenish.ReadyAfter > 0)
        {
            await PromoteAutomaticReadyDraftsAsync(campaign, state, cancellationToken);
            all = await _store.ListProspectsAsync(cancellationToken);
            // Second pass is initial-send only — exclude follow-ups (they already ran above).
            var secondPass = all
                .Where(p => string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase))
                .Where(p => MatchesCampaignAudience(p, cfg))
                .Where(p => !CreatorAcquisitionScoring.IsFollowUpDue(p, DateTimeOffset.UtcNow))
                .Where(p => SendLaneFor(p, DateTimeOffset.UtcNow, state, all) == "ready_to_send")
                .OrderByDescending(p => p.PriorityScore)
                .ToList();
            foreach (var candidate in secondPass)
            {
                if (sent >= remaining || DateTime.UtcNow >= deadline) break;
                evaluated++;
                var p = candidate;
                if (AcqSendGuard.HistoryBlockReason(all, p, followUpDue: false) is { } hist)
                {
                    var inherited = AcqSendGuard.InheritPriorContact(p, all);
                    if (!ReferenceEquals(inherited, p)
                        && (inherited.LastContactedAt is not null
                            || !string.Equals(inherited.OutreachStatus, p.OutreachStatus, StringComparison.OrdinalIgnoreCase)))
                    {
                        await _store.UpsertProspectAsync(inherited, cancellationToken);
                        p = inherited;
                    }
                    Skip(p.ProspectId, hist);
                    continue;
                }
                var ledgerBlock = await GlobalSuppressionBlockAsync(p.PublicBusinessEmail, cancellationToken);
                if (ledgerBlock is not null)
                {
                    Skip(p.ProspectId, ledgerBlock);
                    continue;
                }
                var gate = CreatorAcquisitionScoring.ExplainSendEligibility(
                    p, DateTimeOffset.UtcNow, state, alreadyContacted: p.LastContactedAt is not null);
                if (!gate.Ok)
                {
                    Skip(p.ProspectId, gate.Reason);
                    continue;
                }
                if (!await ClaimOutreachIdentityAsync(p, followUpDue: false, cancellationToken))
                {
                    var (reconciled, claimed, skipReason) =
                        await ReconcileFailedIdentityClaimAsync(p, followUpDue: false, all.ToList(), cancellationToken);
                    p = reconciled;
                    if (!claimed)
                    {
                        Skip(p.ProspectId, skipReason ?? AcqSendGuard.ReasonAlreadyContacted);
                        continue;
                    }
                }
                var variant = OutreachPolicy.PersistVariant(p.EmailVariant, p.ProspectId);
                var unsub = UnsubscribeUrl(p.PublicBusinessEmail!, hmac);
                var site = TrackedSite();
                var tracked = OutreachPolicy.BuildTrackedUrl(site, p.OpaqueToken, p.ProspectId, variant, runYmd, p.PrimaryNiche ?? "cooking");
                var prepared = p with { EmailVariant = variant, CohortRunId = cohortRunId };
                var mime = CreatorAcquisitionMail.Build(prepared, state, Site(), unsub, tracked);
                if (CreatorAcquisitionMail.TagsContainPii(mime.SesTags))
                {
                    await ReleaseOutreachIdentityAsync(p, followUpDue: false, cancellationToken);
                    Skip(p.ProspectId, "pii_in_tags");
                    continue;
                }
                sesAttempted++;
                initialSesAttempted++;
                string? sesMessageId = null;
                try
                {
                    var sendReq = new SendRawEmailRequest
                    {
                        Source = mime.FromHeader,
                        Destinations = [p.PublicBusinessEmail!],
                        RawMessage = new RawMessage { Data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mime.RawRfc822)) },
                        Tags = mime.SesTags.Select(kv => new MessageTag { Name = kv.Key, Value = kv.Value }).ToList(),
                        ConfigurationSetName = string.IsNullOrWhiteSpace(state.ConfigSet)
                            ? "yb-creator-acquisition"
                            : state.ConfigSet
                    };
                    var sesRes = await _ses.SendRawEmailAsync(sendReq, cancellationToken);
                    sesMessageId = sesRes.MessageId;
                    var sentAt = DateTimeOffset.UtcNow;
                    string? ticketId = null;
                    try
                    {
                        ticketId = await _appDataStore.SaveSupportTicketAsync(
                            new SupportTicketRequest(
                                Email: p.PublicBusinessEmail!,
                                Name: p.ChannelName,
                                Subject: p.Subject!,
                                Message: p.Body ?? "",
                                ProductArea: "creator_acquisition",
                                ChannelUrl: p.ChannelUrl,
                                OrderReference: p.ProspectId,
                                AccountEmail: null,
                                Source: "founder_outreach"),
                            linkedUserId: null,
                            cancellationToken);
                        await _appDataStore.SaveSupportReplyAsync(ticketId, p.Subject!, p.Body ?? "", sesRes.MessageId, "queued", cancellationToken);
                        await _appDataStore.MarkOutreachSentAsync(p.PublicBusinessEmail!, sentAt, cancellationToken);
                    }
                    catch { /* SES accepted — persist MessageId anyway */ }
                    await _store.UpsertProspectAsync(prepared with
                    {
                        OutreachStatus = "sent",
                        LastContactedAt = sentAt,
                        TicketId = ticketId,
                        EmailVariant = variant,
                        CohortRunId = cohortRunId,
                        LastSesMessageId = sesRes.MessageId,
                        FollowUpStep = 0,
                        NextFollowUpAt = sentAt.AddDays(4),
                        UpdatedAt = sentAt
                    }, cancellationToken);
                    sent++;
                    initialSesAccepted++;
                    await Task.Delay(120, cancellationToken);
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrWhiteSpace(sesMessageId))
                        await ReleaseOutreachIdentityAsync(p, followUpDue: false, cancellationToken);
                    Skip(p.ProspectId, string.IsNullOrWhiteSpace(sesMessageId)
                        ? $"ses:{ex.Message}"
                        : $"ses_persist:{ex.Message}");
                }
            }
        }

        usedAfterSend = dryRun ? wouldSend : sent;
        stillNeed = Math.Max(0, dailyCapacityRemaining - usedAfterSend);

        var ramp = await _store.GetRampAsync(campaign, cancellationToken);
        // Recompute from store so newly contacted rows and duplicate emails stay deduped.
        var healthAfter = OutreachPolicy.HealthFromProspects(await _store.ListProspectsAsync(cancellationToken));
        var days = string.Equals(ramp.LastSendYmdEt, runYmd, StringComparison.Ordinal) ? ramp.SendingDaysAtStage : ramp.SendingDaysAtStage + (sent > 0 ? 1 : 0);
        var decision = OutreachPolicy.DecideRamp(state.RampStage, days, healthAfter, state.RampEnabled && !dryRun, state.MaxDailyLimit);
        if (!dryRun)
        {
            await _store.SaveRampAsync(campaign, new AcqRampPersist(
                decision.Advance ? decision.NextStage : decision.CurrentStage,
                decision.Advance ? 0 : days,
                sent > 0 ? runYmd : ramp.LastSendYmdEt,
                decision.Advance ? null : decision.Reason), cancellationToken);
        }
        var reasonCounts = OutreachPolicy.AggregateSkipReasons(reasons);
        var allAfter = await _store.ListProspectsAsync(cancellationToken);
        // Reconcile with post-send eligibility — replenish.ReadyAfter is pre-send and can keep
        // moreWork=true after the only "ready" item was sent or proven unsendable this tick.
        var readyAfterSend = CountReadyToSend(allAfter.ToList(), cfg, state, DateTimeOffset.UtcNow);
        var actionableDiscovery = allAfter.Count(p =>
            string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
            && MatchesCampaignAudience(p, cfg)
            && IsActionableEmailDiscovery(p, DateTimeOffset.UtcNow));
        var discoveryBlockers = allAfter
            .Where(p => string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase))
            .Where(p => MatchesCampaignAudience(p, cfg))
            .Where(p => !CreatorAcquisitionScoring.IsVerifiedPublicEmail(p))
            .GroupBy(p => ClassifyContactDiscoveryBlocker(p, DateTimeOffset.UtcNow))
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var upstreamProgress = replenish.Discovered + replenish.EmailsFound + replenish.DraftsPrepared
            + replenish.ContactDiscoveryAttempted;
        var capacityLeft = Math.Max(0, dailyCapacityRemaining - usedAfterSend);
        var budgetHit = DateTime.UtcNow >= deadline && capacityLeft > 0;
        if (budgetHit)
            reasonCounts["EXECUTION_BUDGET"] = reasonCounts.GetValueOrDefault("EXECUTION_BUDGET") + 1;
        // CountReadyToSend said ready, but this tick sent nothing and did not hit the tick budget —
        // the "ready" item is not actually consumable (history/suppression/customer/etc.).
        var stuckReady = readyAfterSend > 0 && usedAfterSend == 0 && !budgetHit;
        // Continue only when sendable work remains. Do NOT CONTINUE solely because contact
        // attempts / draft re-stamps / discovery churn happened with 0 emails and 0 ready —
        // that burned CONTINUATION_INVOCATION_CAP (12) without acquisition progress.
        var fruitlessUpstream = replenish.EmailsFound == 0
            && readyAfterSend == 0
            && usedAfterSend == 0
            && (replenish.ContactDiscoveryAttempted > 0
                || replenish.DraftsPrepared > 0
                || replenish.Discovered > 0);
        var inventoryStarved = capacityLeft > 0 && readyAfterSend < ReadyInventoryTarget;
        var moreWork = capacityLeft > 0
            && !fruitlessUpstream
            && !stuckReady
            && (
                readyAfterSend > 0
                || replenish.EmailsFound > 0);
        string stopReason;
        if (capacityLeft <= 0)
            stopReason = "DAILY_CAPACITY_REACHED";
        else if (remaining <= usedAfterSend && usedAfterSend > 0 && remaining < dailyCapacityRemaining)
            stopReason = "HEALTH_SEND_CAP";
        else if (budgetHit && readyAfterSend > 0)
            stopReason = "EXECUTION_BUDGET";
        else if (stuckReady)
        {
            var historyBlocked =
                reasonCounts.GetValueOrDefault("ALREADY_CONTACTED")
                + reasonCounts.GetValueOrDefault("DUPLICATE_EMAIL")
                + reasonCounts.GetValueOrDefault("DUPLICATE_CHANNEL")
                + reasonCounts.GetValueOrDefault("IDEMPOTENCY_CLAIMED")
                + reasonCounts.GetValueOrDefault("RECONCILED_PRIOR_CONTACT");
            stopReason = sesAttempted > 0
                ? "READY_SEND_FAILED"
                : historyBlocked > 0
                    ? "READY_BLOCKED_BY_IDENTITY"
                    : "STUCK_READY_NO_PROGRESS";
        }
        else if (moreWork)
            stopReason = "CONTINUE";
        else if (fruitlessUpstream && replenish.ContactDiscoveryAttempted > 0 && replenish.EmailsFound == 0)
            stopReason = actionableDiscovery > 0 ? "CONTACT_DISCOVERY_NO_PROGRESS" : "CONTACT_SOURCES_EXHAUSTED";
        else if (fruitlessUpstream && replenish.DraftsPrepared > 0 && replenish.EmailsFound == 0)
            stopReason = "DRAFT_REFRESH_ONLY";
        else if (actionableDiscovery > 0 && replenish.ContactDiscoveryAttempted > 0 && replenish.EmailsFound == 0)
            stopReason = "CONTACT_SOURCES_EXHAUSTED";
        else if (actionableDiscovery > 0 && upstreamProgress == 0)
            stopReason = "CONTACT_DISCOVERY_NO_PROGRESS";
        else if (readyAfterSend == 0 && usedAfterSend == 0)
            stopReason = inventoryStarved ? "READY_INVENTORY_LOW" : "NO_READY_INVENTORY";
        else
            stopReason = "COMPLETE";
        if (stopReason is "CONTACT_DISCOVERY_NO_PROGRESS" or "CONTACT_SOURCES_EXHAUSTED" or "DRAFT_REFRESH_ONLY"
            or "STUCK_READY_NO_PROGRESS" or "READY_SEND_FAILED" or "READY_BLOCKED_BY_IDENTITY")
        {
            foreach (var kv in discoveryBlockers.OrderByDescending(x => x.Value).Take(8))
                reasonCounts[$"DISCOVERY_{kv.Key}"] = kv.Value;
        }
        static int CountKeys(Dictionary<string, int> counts, params string[] keys) =>
            keys.Sum(k => counts.GetValueOrDefault(k));
        var suppressedCount = CountKeys(reasonCounts,
            "SUPPRESSED", "GLOBAL_SUPPRESSION_UNSUBSCRIBED", "GLOBAL_SUPPRESSION_BOUNCED",
            "GLOBAL_SUPPRESSION_COMPLAINT", "GLOBAL_SUPPRESSION_MANUAL_SUPPRESSION", "GLOBAL_SUPPRESSION_INVALID_ADDRESS");
        var duplicatesCount = CountKeys(reasonCounts, "ALREADY_CONTACTED", "DUPLICATE_CHANNEL", "DUPLICATE_EMAIL");
        var cooldownCount = CountKeys(reasonCounts, "COOLDOWN");
        var notQualifiedCount = CountKeys(reasonCounts, "NOT_QUALIFIED");
        var qualifiedCount = initialSesAccepted + followupSesAccepted + replenish.DraftsPrepared;
        var sesRejected = CountKeys(reasonCounts, "SES_REJECTED", "SES_ERROR");
        // Never imply SES was blocked when SES was never called.
        if (sesAttempted == 0)
        {
            reasonCounts.Remove("SES_QUOTA_REACHED");
            reasonCounts.Remove("SES_REJECTED");
            reasonCounts.Remove("SES_ERROR");
            sesRejected = 0;
        }
        var persistKey = dryRun ? cohortRunId + "-dry" : cohortRunId;
        var priorJson = await _store.GetCohortRunAsync(campaign, persistKey, cancellationToken);
        var priorSent = 0;
        var priorWould = 0;
        var priorEval = 0;
        var priorSes = 0;
        var priorSkipped = 0;
        var priorDiscovered = 0;
        var priorContact = 0;
        var priorEmails = 0;
        var priorInvalid = 0;
        var priorNoPublic = 0;
        var priorDrafts = 0;
        var priorQualified = 0;
        var priorNotQualified = 0;
        var priorSuppressed = 0;
        var priorDuplicates = 0;
        var priorCooldown = 0;
        var priorInitialAttempted = 0;
        var priorInitialAccepted = 0;
        var priorFollowAttempted = 0;
        var priorFollowAccepted = 0;
        var priorSesRejected = 0;
        var priorReasonCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(priorJson))
        {
            try
            {
                using var priorDoc = System.Text.Json.JsonDocument.Parse(priorJson);
                var root = priorDoc.RootElement;
                static int IntProp(System.Text.Json.JsonElement el, string name) =>
                    el.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : 0;
                priorSent = IntProp(root, "sent");
                priorWould = IntProp(root, "wouldSend");
                priorEval = IntProp(root, "evaluated");
                priorSes = IntProp(root, "sesAttempted");
                priorSkipped = IntProp(root, "skipped");
                priorDiscovered = IntProp(root, "creatorsDiscovered");
                if (priorDiscovered == 0) priorDiscovered = IntProp(root, "discovered");
                priorContact = IntProp(root, "contactDiscoveryAttempted");
                priorEmails = IntProp(root, "publicEmailsFound");
                if (priorEmails == 0) priorEmails = IntProp(root, "emailsFound");
                priorInvalid = IntProp(root, "invalidEmails");
                priorNoPublic = IntProp(root, "noPublicEmail");
                priorDrafts = IntProp(root, "draftsPrepared");
                priorQualified = IntProp(root, "qualified");
                priorNotQualified = IntProp(root, "notQualified");
                priorSuppressed = IntProp(root, "suppressed");
                priorDuplicates = IntProp(root, "duplicates");
                priorCooldown = IntProp(root, "cooldown");
                priorInitialAttempted = IntProp(root, "initialSesAttempted");
                priorInitialAccepted = IntProp(root, "initialSesAccepted");
                priorFollowAttempted = IntProp(root, "followupSesAttempted");
                priorFollowAccepted = IntProp(root, "followupSesAccepted");
                priorSesRejected = IntProp(root, "sesRejected");
                if (root.TryGetProperty("reasonCounts", out var rc) && rc.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var prop in rc.EnumerateObject())
                    {
                        if (prop.Value.TryGetInt32(out var n) && n > 0)
                            priorReasonCounts[prop.Name] = n;
                    }
                }
            }
            catch
            {
                // Fresh counters if prior blob is corrupt.
            }
        }
        foreach (var kv in reasonCounts)
            priorReasonCounts[kv.Key] = priorReasonCounts.GetValueOrDefault(kv.Key) + kv.Value;
        var mergedSent = priorSent + sent;
        var sentTodayNow = allAfter.Count(p =>
            string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
            && p.LastContactedAt is not null
            && CreatorAcquisitionScoring.EasternDate(p.LastContactedAt.Value).Date == today);
        // Keep lastRun.sent coherent if an earlier same-day overwrite lost SES accepts.
        mergedSent = Math.Max(mergedSent, sentTodayNow);
        var mergedSes = Math.Max(priorSes + sesAttempted, mergedSent);
        var mergedContact = priorContact + replenish.ContactDiscoveryAttempted;
        var mergedEmails = priorEmails + replenish.EmailsFound;
        await _store.SaveCohortRunAsync(campaign, persistKey, System.Text.Json.JsonSerializer.Serialize(new
        {
            runId = persistKey,
            sent = mergedSent,
            wouldSend = priorWould + wouldSend,
            dryRun,
            evaluated = priorEval + evaluated,
            sesAttempted = mergedSes,
            attempted = mergedSes,
            skipped = priorSkipped + skipped,
            dailyLimit = state.DailyLimit,
            reasonCounts = priorReasonCounts,
            creatorsDiscovered = priorDiscovered + replenish.Discovered,
            discovered = priorDiscovered + replenish.Discovered,
            contactDiscoveryAttempted = mergedContact,
            emailsAttempted = mergedContact,
            processed = mergedContact,
            publicEmailsFound = mergedEmails,
            emailsFound = mergedEmails,
            invalidEmails = priorInvalid + replenish.InvalidEmails,
            noPublicEmail = priorNoPublic + replenish.NoPublicEmail,
            draftsPrepared = priorDrafts + replenish.DraftsPrepared,
            qualified = priorQualified + qualifiedCount,
            notQualified = priorNotQualified + notQualifiedCount,
            suppressed = priorSuppressed + suppressedCount,
            duplicates = priorDuplicates + duplicatesCount,
            cooldown = priorCooldown + cooldownCount,
            ready = readyAfterSend,
            readyBeforeSend = replenish.ReadyAfter,
            stuckReady,
            initialSesAttempted = priorInitialAttempted + initialSesAttempted,
            initialSesAccepted = priorInitialAccepted + initialSesAccepted,
            followupSesAttempted = priorFollowAttempted + followupSesAttempted,
            followupSesAccepted = priorFollowAccepted + followupSesAccepted,
            sesRejected = priorSesRejected + sesRejected,
            executionBudgetHit = budgetHit,
            moreWork,
            stopReason,
            dailyCapacityRemaining,
            sendCapacityRemaining = Math.Max(0, remaining - usedAfterSend),
            actionableDiscoveryRemaining = actionableDiscovery,
            discoveryBlockers,
            variantSplit = true,
            lastInvocationSent = sent,
            lastInvocationContactDiscoveryAttempted = replenish.ContactDiscoveryAttempted
        }), cancellationToken);

        return new AcqWeekdaySendResult(
            true,
            sesAttempted,
            sent,
            skipped,
            reasons,
            state.DailyLimit,
            cohortRunId,
            dryRun ? "dry_run" : (decision.Advance ? null : decision.Reason),
            evaluated,
            sesAttempted,
            reasonCounts,
            dryRun,
            wouldSend,
            replenish.Discovered,
            replenish.EmailsFound,
            replenish.DraftsPrepared,
            cfg.SendingMode,
            campaign,
            moreWork,
            stopReason,
            replenish.ContactDiscoveryAttempted,
            replenish.InvalidEmails,
            replenish.NoPublicEmail);
    }

    public async Task UnsubscribeAsync(string email, CancellationToken cancellationToken)
    {
        var normalized = AcqSendGuard.NormalizeEmail(email);
        if (string.IsNullOrWhiteSpace(normalized)) return;
        await _appDataStore.UnsubscribeOutreachAsync(normalized, DateTimeOffset.UtcNow, cancellationToken);
        await SaveSuppressionLedgerAsync(normalized, "UNSUBSCRIBED", "unsubscribe", cancellationToken);
        var all = await _store.ListProspectsAsync(cancellationToken);
        foreach (var p in all.Where(x => string.Equals(AcqSendGuard.NormalizeEmail(x.PublicBusinessEmail), normalized, StringComparison.Ordinal)))
        {
            var eventAt = DateTimeOffset.UtcNow;
            var wasAlreadyUnsub = string.Equals(p.SuppressionStatus, "unsubscribed", StringComparison.OrdinalIgnoreCase);
            await _store.UpsertProspectAsync(p with
            {
                OutreachStatus = "unsubscribed",
                SuppressionStatus = "unsubscribed",
                NextFollowUpAt = null,
                DeliverabilityEventAt = p.DeliverabilityEventAt ?? eventAt,
                UpdatedAt = wasAlreadyUnsub ? p.UpdatedAt : eventAt
            }, cancellationToken);
            if (!wasAlreadyUnsub)
                await HaltControlledRecoveryOnAdverseEventAsync(p.Campaign, "unsubscribe_rate", eventAt, cancellationToken);
        }
    }

    internal async Task HaltControlledRecoveryOnAdverseEventAsync(
        string campaign,
        string reason,
        DateTimeOffset eventAt,
        CancellationToken cancellationToken,
        bool allowDelayedWithinWindow = false)
    {
        var recovery = await _store.GetControlledRecoveryAsync(campaign, cancellationToken);
        if (recovery is not { Active: true }) return;
        var now = DateTimeOffset.UtcNow;
        var inWindow = allowDelayedWithinWindow && eventAt >= now.AddDays(-OutreachPolicy.EnforcementWindowDays);
        if (eventAt < recovery.AuthorizedAt && !inWindow) return;
        await _store.SaveControlledRecoveryAsync(
            campaign,
            recovery with { Active = false, StopReason = reason, StoppedAt = now },
            cancellationToken);
        var flags = await _store.GetCampaignFlagsAsync(campaign, cancellationToken);
        await _store.SaveCampaignFlagsAsync(campaign, flags.SendingEnabled, true, cancellationToken);
        var ramp = await _store.GetRampAsync(campaign, cancellationToken);
        await _store.SaveRampAsync(
            campaign,
            ramp with { BlockReason = reason, LastSendYmdEt = CreatorAcquisitionScoring.EasternDate(now).ToString("yyyy-MM-dd") },
            cancellationToken);
    }

    public async Task<AcqProspectRecord?> RecordInboundAsync(string email, string subject, string preview, string? messageId, string? inReplyTo, CancellationToken cancellationToken)
    {
        var normalized = AcqSendGuard.NormalizeEmail(email);
        var all = await _store.ListProspectsAsync(cancellationToken);
        var matches = all.Where(x => string.Equals(AcqSendGuard.NormalizeEmail(x.PublicBusinessEmail), normalized, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0) return null;
        AcqProspectRecord? last = null;
        foreach (var p in matches)
        {
            var ticketId = p.TicketId;
            if (string.IsNullOrWhiteSpace(ticketId))
            {
                try
                {
                    ticketId = await _appDataStore.SaveSupportTicketAsync(
                        new SupportTicketRequest(
                            Email: p.PublicBusinessEmail!,
                            Name: p.ChannelName,
                            Subject: string.IsNullOrWhiteSpace(subject) ? $"Reply from {p.ChannelName}" : subject,
                            Message: preview,
                            ProductArea: "creator_acquisition",
                            ChannelUrl: p.ChannelUrl,
                            OrderReference: p.ProspectId,
                            AccountEmail: null,
                            Source: "founder_outreach"),
                        linkedUserId: null,
                        cancellationToken);
                }
                catch
                {
                    ticketId = p.TicketId;
                }
            }

            if (!string.IsNullOrWhiteSpace(ticketId))
                await _appDataStore.SaveSupportInboundAsync(ticketId, subject, preview, cancellationToken);

            last = p with
            {
                OutreachStatus = "replied",
                TicketId = ticketId ?? p.TicketId,
                NextFollowUpAt = null,
                UpdatedAt = DateTimeOffset.UtcNow,
                Notes = TrimPreview(preview)
            };
            await _store.UpsertProspectAsync(last, cancellationToken);
        }
        _ = messageId;
        _ = inReplyTo;
        return last;
    }

    public async Task ApplySesEventAsync(string prospectId, string eventType, CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return;
        await ApplySesEventToProspectAsync(p, eventType, cancellationToken);
    }

    public async Task<bool> ApplySesEventResolvedAsync(
        string? prospectId,
        string? opaqueToken,
        string? sesMessageId,
        string? destinationEmail,
        string eventType,
        CancellationToken cancellationToken,
        DateTimeOffset? sesEventAt = null)
    {
        AcqProspectRecord? p = null;
        if (!string.IsNullOrWhiteSpace(prospectId))
            p = await _store.GetProspectAsync(prospectId.Trim(), cancellationToken);
        if (p is null && !string.IsNullOrWhiteSpace(opaqueToken))
            p = await _store.GetByTokenAsync(opaqueToken.Trim(), cancellationToken);
        if (p is null && !string.IsNullOrWhiteSpace(sesMessageId))
            p = await _store.GetBySesMessageIdAsync(sesMessageId, cancellationToken);
        if (p is null && EmailAddressHelpers.LooksLikeEmail(destinationEmail))
            p = await _store.GetByEmailAsync(destinationEmail!.Trim(), cancellationToken);
        if (p is null) return false;
        await ApplySesEventToProspectAsync(p, eventType, sesMessageId, cancellationToken, sesEventAt);
        return true;
    }

    private async Task ApplySesEventToProspectAsync(
        AcqProspectRecord p,
        string eventType,
        CancellationToken cancellationToken) =>
        await ApplySesEventToProspectAsync(p, eventType, sesMessageId: null, cancellationToken, sesEventAt: null);

    private async Task ApplySesEventToProspectAsync(
        AcqProspectRecord p,
        string eventType,
        string? sesMessageId,
        CancellationToken cancellationToken,
        DateTimeOffset? sesEventAt = null)
    {
        var normalizedType = eventType.ToLowerInvariant();
        // Idempotent dedupe for duplicate SNS deliveries of the same SES event.
        var mid = InMemoryCreatorAcquisitionStore.NormalizeSesMessageId(sesMessageId ?? p.LastSesMessageId);
        if (!string.IsNullOrWhiteSpace(mid) && normalizedType is "delivery" or "bounce" or "complaint" or "reject")
        {
            var claimed = await _store.TryClaimIdempotencyAsync($"ses:{mid}:{normalizedType}", cancellationToken);
            if (!claimed)
            {
                // Already applied this exact event — treat as success without rewriting history.
                return;
            }
        }

        var priorSuppression = (p.SuppressionStatus ?? "none").Trim().ToLowerInvariant();
        var nextStatus = normalizedType switch
        {
            "delivery" => AdvanceOutreachStatus(p.OutreachStatus, "delivered"),
            "bounce" => "bounced",
            "complaint" => "complained",
            "reject" => "rejected",
            "click" => p.OutreachStatus, // open/click from SES is not our attributable CTA
            _ => p.OutreachStatus
        };
        var suppression = normalizedType switch
        {
            "bounce" => "bounced",
            "complaint" => "complained",
            _ => p.SuppressionStatus
        };
        if (normalizedType == "complaint")
            await _store.SaveCampaignFlagsAsync(p.Campaign, false, true, cancellationToken);
        if (normalizedType == "bounce" && EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail))
            await SaveSuppressionLedgerAsync(p.PublicBusinessEmail!, "BOUNCED", "ses", cancellationToken);
        if (normalizedType == "complaint" && EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail))
            await SaveSuppressionLedgerAsync(p.PublicBusinessEmail!, "COMPLAINT", "ses", cancellationToken);

        // Out-of-order: never downgrade funnel (AdvanceOutreachStatus) or wipe LastSesMessageId.
        var keepMessageId = string.IsNullOrWhiteSpace(p.LastSesMessageId) && !string.IsNullOrWhiteSpace(mid)
            ? mid
            : p.LastSesMessageId;
        var now = DateTimeOffset.UtcNow;
        var effectiveEventAt = sesEventAt ?? now;
        var stampAdverse = normalizedType is "bounce" or "complaint";
        var wasAlreadySameOrWorse = stampAdverse
            && OutreachPolicy.IsAdverseSuppression(priorSuppression)
            && string.Equals(OutreachPolicy.WorseSuppression(priorSuppression, suppression), priorSuppression, StringComparison.Ordinal);

        await _store.UpsertProspectAsync(p with
        {
            OutreachStatus = nextStatus,
            SuppressionStatus = suppression,
            LastSesMessageId = keepMessageId,
            NextFollowUpAt = normalizedType is "bounce" or "complaint" or "reject"
                ? null
                : p.NextFollowUpAt,
            DeliverabilityEventAt = stampAdverse
                ? (p.DeliverabilityEventAt ?? effectiveEventAt)
                : p.DeliverabilityEventAt,
            UpdatedAt = wasAlreadySameOrWorse ? p.UpdatedAt : now
        }, cancellationToken);

        if (normalizedType == "complaint")
        {
            if (!wasAlreadySameOrWorse)
                await HaltControlledRecoveryOnAdverseEventAsync(p.Campaign, "complaint_rate", effectiveEventAt, cancellationToken, allowDelayedWithinWindow: true);
        }
        else if (normalizedType == "bounce")
        {
            // Genuine new bounce OR newly discovered delayed bounce within the rolling window halts recovery.
            // Duplicate / historical replay of an already-bounced recipient does NOT re-halt recovery.
            if (!wasAlreadySameOrWorse)
                await HaltControlledRecoveryOnAdverseEventAsync(p.Campaign, "bounce_rate", effectiveEventAt, cancellationToken, allowDelayedWithinWindow: true);
        }
    }

    public async Task RecordFunnelAsync(string token, string eventName, CancellationToken cancellationToken)
    {
        var p = await _store.GetByTokenAsync(token, cancellationToken);
        if (p is null) return;
        var mapped = eventName.ToLowerInvariant() switch
        {
            "acq_click" => "clicked",
            "audit_viewed" => "clicked",
            "audit_engaged" => "audit_started",
            "audit_started" or "demo_started" => "audit_started",
            "audit_completed" or "demo_completed" => "audit_completed",
            "pricing_viewed" or "signup_completed" => "pricing_viewed",
            "checkout_started" => "checkout_started",
            "checkout_paid" or "checkout_return_success" or "purchase_completed" => "customer",
            _ => null
        };
        if (mapped is null) return;
        var status = AdvanceOutreachStatus(p.OutreachStatus, mapped);
        var firstClick = p.FirstClickedAt;
        if (firstClick is null && status is "clicked" or "audit_started" or "audit_completed"
            or "pricing_viewed" or "checkout_started" or "customer")
            firstClick = DateTimeOffset.UtcNow;
        await _store.UpsertProspectAsync(p with
        {
            OutreachStatus = status,
            FirstClickedAt = firstClick,
            UpdatedAt = DateTimeOffset.UtcNow
        }, cancellationToken);
        await _appDataStore.TrackEventAsync(eventName, p.ProspectId, new Dictionary<string, string?>
        {
            ["campaign"] = p.Campaign,
            ["token"] = token,
            ["yb_oid"] = token
        }, cancellationToken);
    }

    /// <summary>
    /// Public personalized audit payload for /audit/{opaque-token}.
    /// Never includes email, Dynamo keys, or internal prospect IDs.
    /// </summary>
    public async Task<object?> GetPersonalizedAuditAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16 || token.Length > 80)
            return null;
        if (!System.Text.RegularExpressions.Regex.IsMatch(token, @"^[A-Za-z0-9_-]+$"))
            return null;
        var p = await _store.GetByTokenAsync(token.Trim(), cancellationToken);
        if (p is null) return null;
        if (string.IsNullOrWhiteSpace(p.Observation) && string.IsNullOrWhiteSpace(p.SuggestedImprovement))
            return null;

        await RecordFunnelAsync(token, "audit_viewed", cancellationToken);

        var evidence = CreatorAcquisitionOpportunity.TryParse(p.OpportunityEvidenceJson);
        var primary = p.PrimaryOpportunity
                      ?? evidence?.PrimaryOpportunity
                      ?? p.FindingType
                      ?? "CONTENT_POSITIONING";
        var videoTitle = p.AnalyzedVideoTitle ?? p.ExampleVideoTitle;
        var observation = p.Observation ?? "";
        var improvement = p.SuggestedImprovement ?? "";
        var topActions = new List<string>();
        if (!string.IsNullOrWhiteSpace(improvement)) topActions.Add(improvement.Trim());
        if (evidence is not null)
        {
            foreach (var c in evidence.Components.OrderByDescending(x => x.Points).Take(3))
            {
                if (!topActions.Any(a => a.Contains(c.Evidence, StringComparison.OrdinalIgnoreCase)))
                    topActions.Add(c.Evidence);
            }
        }
        while (topActions.Count < 3)
        {
            if (topActions.Count == 0)
                topActions.Add("Clarify the payoff earlier in the next title.");
            else if (topActions.Count == 1)
                topActions.Add("Add a short search-focused description: dish + ingredients + who it is for.");
            else
                topActions.Add("Keep packaging consistent across the next 5 uploads before changing niches.");
        }

        var demoHref = $"/demo?channel={Uri.EscapeDataString(p.Handle.StartsWith('@') ? p.Handle : "@" + p.Handle)}"
                       + $"&utm_source=outreach_audit&utm_medium=audit_page&utm_campaign={Uri.EscapeDataString(p.Campaign)}"
                       + $"&yb_oid={Uri.EscapeDataString(token)}&exp=004";

        return new
        {
            token,
            channelName = p.ChannelName,
            handle = p.Handle.StartsWith('@') ? p.Handle : "@" + p.Handle.TrimStart('@'),
            campaign = p.Campaign,
            niche = p.PrimaryNiche,
            language = p.Language,
            analyzedVideoTitle = videoTitle,
            analyzedVideoUrl = p.AnalyzedVideoUrl,
            analyzedThumbnailUrl = p.AnalyzedThumbnailUrl,
            primaryOpportunity = primary,
            opportunityScore = evidence?.Score ?? p.PriorityScore,
            personalizationConfidence = evidence?.PersonalizationConfidence ?? p.PersonalizationConfidence,
            observation,
            suggestedImprovement = improvement,
            findingType = p.FindingType,
            components = evidence?.Components ?? Array.Empty<AcqOpportunityComponent>(),
            sections = new
            {
                channelSnapshot = new
                {
                    subscriberRange = AcqIds.SubscriberRange(p.SubscriberCount),
                    recentUploadAt = p.RecentUploadAt,
                    contentFormat = p.ContentFormat,
                    language = p.Language
                },
                discovery = new
                {
                    summary = observation,
                    languageLocalization = evidence?.Components.Any(c => c.Type == "MIXED_LANGUAGE_METADATA") == true
                        ? evidence.Components.First(c => c.Type == "MIXED_LANGUAGE_METADATA").Evidence
                        : null
                },
                click = new
                {
                    titleOpportunity = evidence?.Components.FirstOrDefault(c => c.Type is "WEAK_TITLE_PACKAGING")?.Evidence
                                       ?? (p.FindingType?.Contains("TITLE", StringComparison.OrdinalIgnoreCase) == true ? observation : null)
                },
                watch = new
                {
                    note = "Recommendations below use public packaging signals only — not private retention or CTR analytics."
                },
                convert = new
                {
                    descriptionOpportunity = evidence?.Components.FirstOrDefault(c => c.Type is "WEAK_DESCRIPTIONS")?.Evidence
                                             ?? (observation.Contains("description", StringComparison.OrdinalIgnoreCase) ? observation : null),
                    ctaHint = "Add a clear next-step in the description (recipe card, related video, or email list) when it fits the video."
                }
            },
            topActions = topActions.Take(3).ToArray(),
            numberOneFix = topActions[0],
            offer = new
            {
                priceLabel = "$9.99 one-time",
                headline = "Get the full YouTubeBooster AI audit",
                body = "Unpack titles, descriptions, and packaging opportunities across more of your public videos — same product creators already use for a one-time growth audit.",
                demoHref
            },
            analysisVersion = p.AnalysisVersion ?? CreatorAcquisitionOpportunity.AnalysisVersion,
            requiresAuth = false,
            requiresPayment = false
        };
    }

    private static int StatusRank(string? status) => status?.ToLowerInvariant() switch
    {
        "sent" => 1,
        "delivered" => 2,
        "clicked" => 3,
        "audit_started" => 4,
        "audit_completed" => 5,
        "pricing_viewed" => 6,
        "checkout_started" => 7,
        "customer" => 8,
        "approved" => 0,
        "bounced" or "complained" or "rejected" => -1,
        _ => 0
    };

    /// <summary>Never downgrade funnel status (e.g. delivered must not overwrite clicked).</summary>
    private static string AdvanceOutreachStatus(string? current, string candidate)
    {
        if (StatusRank(current) < 0) return current ?? candidate;
        return StatusRank(candidate) >= StatusRank(current) ? candidate : (current ?? candidate);
    }

    public string Site() =>
        (_configuration["App:PublicSiteUrl"] ?? _configuration["PUBLIC_SITE_URL"] ?? "https://youtubeboosterai.com").TrimEnd('/');

    /// <summary>
    /// Host for tracked acquisition click URLs. Must hit API Gateway (Amplify static hosting does not serve /api/*).
    /// </summary>
    public string TrackedSite() =>
        (_configuration["App:PublicApiUrl"]
         ?? _configuration["PUBLIC_API_URL"]
         ?? "https://yri8sw6k1h.execute-api.us-east-1.amazonaws.com").TrimEnd('/');

    public string UnsubscribeUrl(string email, string hmac) =>
        $"{TrackedSite()}/api/public/acq/unsubscribe?token={WebUtility.UrlEncode(OutreachUnsubscribeToken.Create(email, hmac))}";

    private async Task<IReadOnlyList<(DateTimeOffset publishedAt, string title, string description)>> TryLoadVideosAsync(
        string handle,
        CancellationToken cancellationToken)
    {
        try
        {
            var videos = await _dashboard.GetVideosAsync(handle, 8, cancellationToken);
            return videos
                .Select(v =>
                {
                    DateTimeOffset.TryParse(v.PublishedAt, out var dt);
                    return (dt, v.Title ?? "", v.Description ?? "");
                })
                .Where(v => v.dt != default)
                .OrderByDescending(v => v.dt)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string PreferBusinessEmailLocal(IReadOnlyList<string> emails) =>
        CreatorAcquisitionContact.PreferBusinessEmail(emails);

    public async Task<AcqEmailDiscoveryJobState> StartEmailDiscoveryAsync(
        AcqEmailDiscoveryStartRequest request,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var campaign = string.IsNullOrWhiteSpace(request.Campaign)
            ? CreatorAcquisitionCampaigns.Cook001
            : request.Campaign!.Trim();
        var all = await _store.ListProspectsAsync(cancellationToken);
        IEnumerable<AcqProspectRecord> candidates;

        if (request.ProspectIds is { Count: > 0 })
        {
            var idSet = request.ProspectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            candidates = all.Where(p => idSet.Contains(p.ProspectId));
        }
        else
        {
            var cfg = await ResolveCampaignConfigAsync(campaign, cancellationToken);
            candidates = all.Where(p =>
                string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
                && MatchesCampaignAudience(p, cfg));
            var filter = (request.Filter ?? "email_required").Trim().ToLowerInvariant();
            candidates = filter switch
            {
                "review_email" or "email_review" => candidates.Where(p =>
                    string.Equals(p.ContactResearchStatus, "review_email", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.ContactDiscoveryResult, "review", StringComparison.OrdinalIgnoreCase)),
                "not_found" => candidates.Where(p =>
                    string.Equals(p.ContactDiscoveryResult, "not_found", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.ContactResearchStatus, "not_found", StringComparison.OrdinalIgnoreCase)),
                "force_exhausted" when request.ForceRetry => candidates.Where(p =>
                    !CreatorAcquisitionScoring.IsVerifiedPublicEmail(p)
                    && IsPermanentContactExhaustion(p)),
                _ => candidates.Where(p =>
                    NeedsEmailDiscovery(p)
                    && (request.ForceRetry
                        || p.ContactResearchNextAt is null
                        || p.ContactResearchNextAt <= DateTimeOffset.UtcNow))
            };
        }

        var ids = candidates
            // Prefer creators with an official website seed (higher chance of public business email).
            // Permanently exhausted prospects are excluded by NeedsEmailDiscovery.
            .OrderBy(p => string.IsNullOrWhiteSpace(p.OfficialWebsite) ? 1 : 0)
            .ThenBy(p => p.ContactResearchAttempts > 0 ? 1 : 0)
            .ThenBy(p => p.ContactResearchAttempts)
            .ThenBy(p =>
                string.Equals(p.ContactResearchStatus, "temporary_fetch_failure", StringComparison.OrdinalIgnoreCase)
                    ? 1  // deprioritize repeated temp failures vs first-time website prospects
                    : 0)
            .ThenBy(p => p.ContactResearchNextAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(p => p.PriorityScore)
            .Select(p => p.ProspectId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .ToList();

        var job = new AcqEmailDiscoveryJobState(
            JobId: "ed-" + Guid.NewGuid().ToString("N")[..12],
            Campaign: campaign,
            AdminEmail: adminEmail,
            DryRun: request.DryRun,
            ForceRetry: request.ForceRetry,
            StartedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            Status: ids.Count == 0 ? "completed" : "running",
            ProspectIds: ids,
            Cursor: 0,
            Processed: 0,
            Found: 0,
            Review: 0,
            NotFound: 0,
            Failed: 0,
            Skipped: 0,
            Results: [],
            HttpFetches: 0);

        await SaveDiscoveryJobAsync(job, cancellationToken);
        await _appDataStore.TrackEventAsync("EMAIL_DISCOVERY_STARTED", job.JobId, new Dictionary<string, string?>
        {
            ["admin"] = adminEmail,
            ["campaign"] = campaign,
            ["count"] = ids.Count.ToString(),
            ["dryRun"] = request.DryRun ? "true" : "false",
            ["forceRetry"] = request.ForceRetry ? "true" : "false"
        }, cancellationToken);

        if (ids.Count == 0) return job;
        return await TickEmailDiscoveryAsync(job.JobId, Math.Clamp(request.BatchSize, 1, 10), cancellationToken);
    }

    public async Task<AcqEmailDiscoveryJobState?> GetEmailDiscoveryJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var json = await _store.GetCohortRunAsync(CreatorAcquisitionCampaigns.Cook001, "email-discovery-" + jobId, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<AcqEmailDiscoveryJobState>(json, AcqJson.Options);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AcqEmailDiscoveryJobState> TickEmailDiscoveryAsync(
        string jobId,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var job = await GetEmailDiscoveryJobAsync(jobId, cancellationToken)
            ?? throw new InvalidOperationException("discovery_job_not_found");
        if (!string.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase))
            return job;

        batchSize = Math.Clamp(batchSize, 1, 10);
        var results = job.Results.ToList();
        var processed = job.Processed;
        var found = job.Found;
        var review = job.Review;
        var notFound = job.NotFound;
        var failed = job.Failed;
        var skipped = job.Skipped;
        var fetches = job.HttpFetches;
        var cursor = job.Cursor;

        while (batchSize > 0 && cursor < job.ProspectIds.Count)
        {
            batchSize--;
            var prospectId = job.ProspectIds[cursor++];
            try
            {
                var item = await DiscoverEmailForProspectAsync(
                    prospectId, job.ForceRetry, job.DryRun, job.AdminEmail, cancellationToken);
                results.Add(item.Result);
                fetches += item.HttpFetches;
                processed++;
                switch (item.Result.Outcome)
                {
                    case "found": found++; break;
                    case "review": review++; break;
                    case "not_found":
                    case "no_website":
                    case "form_only": notFound++; break;
                    case "temporary_failure":
                    case "failed": failed++; break;
                    default: skipped++; break;
                }
            }
            catch (Exception ex)
            {
                processed++;
                failed++;
                results.Add(new AcqEmailDiscoveryItemResult(
                    prospectId, prospectId, "failed", null, null, null, null, ex.Message[..Math.Min(ex.Message.Length, 180)]));
            }
        }

        var done = cursor >= job.ProspectIds.Count;
        var next = job with
        {
            Cursor = cursor,
            Processed = processed,
            Found = found,
            Review = review,
            NotFound = notFound,
            Failed = failed,
            Skipped = skipped,
            Results = results,
            HttpFetches = fetches,
            UpdatedAt = DateTimeOffset.UtcNow,
            Status = done ? "completed" : "running"
        };
        await SaveDiscoveryJobAsync(next, cancellationToken);
        return next;
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> AcceptDiscoveredEmailAsync(
        string prospectId,
        bool accept,
        string adminEmail,
        string? reason,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        if (!string.Equals(p.ContactResearchStatus, "review_email", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(p.ContactDiscoveryResult, "review", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(CreatorAcquisitionScoring.ContactStatusLabel(p), "review_email", StringComparison.OrdinalIgnoreCase))
            return (null, "not_in_review");

        if (!accept)
        {
            var rejected = p with
            {
                PublicBusinessEmail = null,
                ContactVerifiedAt = null,
                ContactResearchStatus = "not_found",
                ContactDiscoveryResult = "rejected",
                ContactConfidence = null,
                UpdatedAt = DateTimeOffset.UtcNow,
                Notes = TrimPreview($"Email review rejected by {adminEmail}: {reason ?? "no reason"}")
            };
            await _store.UpsertProspectAsync(rejected, cancellationToken);
            await _appDataStore.TrackEventAsync("EMAIL_DISCOVERY_FAILED", prospectId, new Dictionary<string, string?>
            {
                ["admin"] = adminEmail,
                ["reason"] = reason ?? "rejected"
            }, cancellationToken);
            return (rejected, null);
        }

        if (!EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail) || string.IsNullOrWhiteSpace(p.ContactSourceUrl))
            return (null, "review_email_incomplete");

        var accepted = p with
        {
            ContactType = string.IsNullOrWhiteSpace(p.ContactType) || p.ContactType == "none" ? "business" : p.ContactType,
            ContactVerifiedAt = DateTimeOffset.UtcNow,
            ContactResearchStatus = "verified_public",
            ContactDiscoveryResult = "found",
            ContactConfidence = "high",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _store.UpsertProspectAsync(accepted, cancellationToken);
        await _appDataStore.TrackEventAsync("EMAIL_MANUALLY_ACCEPTED", prospectId, new Dictionary<string, string?>
        {
            ["admin"] = adminEmail,
            ["source"] = accepted.ContactSourceUrl
        }, cancellationToken);

        if (ShouldAutoPrepareDraft(accepted))
        {
            var drafted = await PrepareDraftAsync(prospectId, cancellationToken);
            return (drafted.Prospect ?? accepted, null);
        }
        return (accepted, null);
    }

    private static bool NeedsEmailDiscovery(AcqProspectRecord p)
    {
        if (CreatorAcquisitionScoring.IsVerifiedPublicEmail(p)) return false;
        if (string.Equals(p.ContactType, "form_only", StringComparison.OrdinalIgnoreCase)) return false;
        // Medium-confidence candidates wait for human Accept/Reject — do not auto-research again.
        if (string.Equals(p.ContactResearchStatus, "review_email", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ContactDiscoveryResult, "review", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(p.OutreachStatus, "rejected", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase)) return false;
        // Permanent exhaustion outcomes must not recycle every backoff cycle and starve fresh prospects.
        if (IsPermanentContactExhaustion(p)) return false;
        return true;
    }

    /// <summary>
    /// form_only / not_found / no_website are permanent for automation until ForceRetry.
    /// temporary_fetch_failure remains eligible when NextAt is due — until attempt cap, then suppressed.
    /// </summary>
    public static bool IsPermanentContactExhaustion(AcqProspectRecord p)
    {
        var status = (p.ContactResearchStatus ?? "").Trim().ToLowerInvariant();
        var result = (p.ContactDiscoveryResult ?? "").Trim().ToLowerInvariant();
        if (status is "temporary_fetch_failure" || result is "temporary_failure")
        {
            // Bound unproductive temporary-failure churn (was re-queueing every day).
            return p.ContactResearchAttempts >= CreatorAcquisitionContact.MaxTemporaryFetchAttempts;
        }
        if (status is "form_only" or "not_found")
            return true;
        if (result is "form_only" or "not_found" or "no_website" or "no_public_email")
            return true;
        return false;
    }

    /// <summary>Eligible for an automatic contact-discovery attempt right now (respects backoff).</summary>
    public static bool IsActionableEmailDiscovery(AcqProspectRecord p, DateTimeOffset now) =>
        NeedsEmailDiscovery(p)
        && (p.ContactResearchNextAt is null || p.ContactResearchNextAt <= now);

    /// <summary>Classify why a missing-email prospect is not progressing for reports/stop reasons.</summary>
    public static string ClassifyContactDiscoveryBlocker(AcqProspectRecord p, DateTimeOffset now)
    {
        if (CreatorAcquisitionScoring.IsVerifiedPublicEmail(p)) return "CONTACT_FOUND";
        if (!string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase))
            return "SUPPRESSED";
        if (EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail)
            && OutreachPolicy.IsSpamTrapOrInvalid(p.PublicBusinessEmail))
            return "INVALID_EMAIL";
        if (string.Equals(p.ContactResearchStatus, "review_email", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ContactDiscoveryResult, "review", StringComparison.OrdinalIgnoreCase))
            return "NEEDS_REVIEW";
        if (IsPermanentContactExhaustion(p))
        {
            var result = (p.ContactDiscoveryResult ?? p.ContactResearchStatus ?? "").Trim().ToLowerInvariant();
            return result switch
            {
                "form_only" => "FORM_ONLY",
                "no_website" => "NO_WEBSITE",
                "not_found" or "no_public_email" => "CONTACT_NOT_FOUND",
                "temporary_failure" or "temporary_fetch_failure" => "TEMP_FAILURE_EXHAUSTED",
                _ => "PERMANENTLY_UNCONTACTABLE"
            };
        }
        if (p.ContactResearchNextAt is not null && p.ContactResearchNextAt > now)
            return "RETRY_LATER";
        if (p.ContactResearchAttempts <= 0
            && string.IsNullOrWhiteSpace(p.ContactDiscoveryResult)
            && p.ContactResearchLastAt is null)
            return "EMAIL_DISCOVERY_DUE";
        if (string.Equals(p.ContactResearchStatus, "temporary_fetch_failure", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ContactDiscoveryResult, "temporary_failure", StringComparison.OrdinalIgnoreCase))
            return "RETRY_LATER";
        if (IsActionableEmailDiscovery(p, now)) return "EMAIL_DISCOVERY_DUE";
        return "OTHER";
    }

    private static bool ShouldAutoPrepareDraft(AcqProspectRecord p) =>
        CreatorAcquisitionScoring.IsVerifiedPublicEmail(p)
        && !string.IsNullOrWhiteSpace(p.Observation)
        && p.PriorityScore >= 70
        && string.Equals(p.InspectionStatus, "completed", StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(p.Subject) || string.IsNullOrWhiteSpace(p.Body)
            || string.Equals(p.OutreachStatus, "contact_needed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.OutreachStatus, "discovered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.OutreachStatus, "draft_ready", StringComparison.OrdinalIgnoreCase));

    public async Task<AcqCreatorDiscoveryJobState> StartCreatorDiscoveryAsync(
        AcqCreatorDiscoveryStartRequest request,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        if (_channelSearch is null)
            throw new InvalidOperationException("youtube_search_unavailable");
        var category = AcquisitionTaxonomy.NormalizeCategory(request.Category);
        var language = string.IsNullOrWhiteSpace(request.Language) ? "" : AcquisitionTaxonomy.NormalizeLanguage(request.Language);
        var market = AcquisitionTaxonomy.NormalizeMarket(request.Market);
        var target = AcquisitionDiscoveryQueries.ClampTarget(request.Target);
        var campaign = string.IsNullOrWhiteSpace(request.Campaign)
            ? AcquisitionDiscoveryQueries.ResolveDiscoveryCampaign(category)
            : request.Campaign.Trim();
        var queries = AcquisitionDiscoveryQueries.QueriesFor(category, language, market);
        var job = new AcqCreatorDiscoveryJobState(
            JobId: "cd-" + Guid.NewGuid().ToString("N")[..12],
            Category: category,
            Language: language,
            Market: market,
            Tier: request.Tier,
            Campaign: campaign,
            AdminEmail: adminEmail,
            Target: target,
            StartedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            Status: "running",
            Queries: queries,
            QueryIndex: 0,
            PageToken: null,
            Queue: [],
            QueueIndex: 0,
            SourcesEvaluated: 0,
            Qualified: 0,
            DuplicatesSkipped: 0,
            Added: 0,
            Failed: 0,
            Results: []);
        await SaveCreatorDiscoveryJobAsync(job, cancellationToken);
        return job;
    }

    public async Task<AcqCreatorDiscoveryJobState?> GetCreatorDiscoveryJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var json = await _store.GetCohortRunAsync(CreatorAcquisitionCampaigns.Cook001, "creator-discovery-" + jobId, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<AcqCreatorDiscoveryJobState>(json, AcqJson.Options);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AcqCreatorDiscoveryJobState> TickCreatorDiscoveryAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await GetCreatorDiscoveryJobAsync(jobId, cancellationToken)
            ?? throw new InvalidOperationException("creator_discovery_job_not_found");
        if (string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase) && job.Added >= job.Target)
            return job;
        if (string.Equals(job.Status, "failed", StringComparison.OrdinalIgnoreCase) && job.Added <= 0)
            return job;
        if (_channelSearch is null)
            return await SaveInterruptedAsync(job, "youtube_search_unavailable", "503", cancellationToken);
        if (!string.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase))
        {
            job = job with { Status = "running", LastError = null, LastErrorStatus = null, UpdatedAt = DateTimeOffset.UtcNow };
            await SaveCreatorDiscoveryJobAsync(job, cancellationToken);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await TickCreatorDiscoveryCoreAsync(job, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return await SaveInterruptedAsync(job, "tick_timeout", "503", cancellationToken);
        }
        catch (Exception ex) when (IsTransientDiscoveryException(ex))
        {
            return await SaveInterruptedAsync(
                job,
                ex.Message[..Math.Min(ex.Message.Length, 180)],
                InferDiscoveryHttpStatus(ex),
                cancellationToken);
        }
    }

    public Task<AcqCreatorDiscoveryJobState> ResumeCreatorDiscoveryAsync(string jobId, CancellationToken cancellationToken)
        => TickCreatorDiscoveryAsync(jobId, cancellationToken);

    private async Task<AcqCreatorDiscoveryJobState> TickCreatorDiscoveryCoreAsync(
        AcqCreatorDiscoveryJobState job,
        CancellationToken cancellationToken)
    {
        var queue = job.Queue.ToList();
        var queueIndex = job.QueueIndex;
        var queryIndex = job.QueryIndex;
        var pageToken = job.PageToken;
        var evaluated = job.SourcesEvaluated;
        var qualified = job.Qualified;
        var duplicates = job.DuplicatesSkipped;
        var added = job.Added;
        var failed = job.Failed;
        var results = job.Results.ToList();

        if (queueIndex >= queue.Count)
        {
            if (queryIndex >= job.Queries.Count)
            {
                var doneEmpty = job with
                {
                    Status = "completed",
                    LastError = null,
                    LastErrorStatus = null,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Queue = queue,
                    QueueIndex = queueIndex
                };
                await SaveCreatorDiscoveryJobAsync(doneEmpty, cancellationToken);
                return doneEmpty;
            }

            var page = await SearchWithRetryAsync(
                job.Queries[queryIndex],
                AcquisitionDiscoveryQueries.RelevanceLanguage(job.Language),
                AcquisitionDiscoveryQueries.RegionCode(job.Market),
                15,
                pageToken,
                cancellationToken);
            queue = page.Hits.ToList();
            queueIndex = 0;
            pageToken = page.NextPageToken;
            if (page.Hits.Count == 0 || string.IsNullOrWhiteSpace(pageToken))
                queryIndex++;
            var afterSearch = job with
            {
                QueryIndex = queryIndex,
                PageToken = pageToken,
                Queue = queue,
                QueueIndex = queueIndex,
                LastError = null,
                LastErrorStatus = null,
                UpdatedAt = DateTimeOffset.UtcNow,
                Status = queryIndex >= job.Queries.Count && queue.Count == 0 ? "completed" : "running"
            };
            await SaveCreatorDiscoveryJobAsync(afterSearch, cancellationToken);
            return afterSearch;
        }

        var hit = queue[queueIndex];
        try
        {
            var skip = AcquisitionDiscoveryQueries.Qualify(
                job.Category, job.Language, job.Market, hit.Title, hit.Description, hit.Country,
                hit.SubscriberCount, hit.VideoCount);
            if (skip is not null)
            {
                results.Add(new AcqCreatorDiscoveryItem(hit.ChannelId, hit.Handle, hit.Title, "skipped", skip, null));
            }
            else
            {
                qualified++;
                var handle = string.IsNullOrWhiteSpace(hit.Handle) ? hit.ChannelId : hit.Handle;
                var url = "https://www.youtube.com/channel/" + hit.ChannelId;
                var existing = await _store.FindDuplicateAsync(hit.ChannelId, url, handle, null, cancellationToken);
                if (existing is not null)
                {
                    duplicates++;
                    results.Add(new AcqCreatorDiscoveryItem(hit.ChannelId, existing.Handle, hit.Title, "duplicate", existing.ProspectId, existing.ProspectId));
                }
                else
                {
                    var market = AcquisitionDiscoveryQueries.ReliableMarket(job.Market, hit.Country);
                    var siteFromAbout = CreatorAcquisitionContact.ExtractCandidateSiteUrls(hit.Description, null)
                        .FirstOrDefault();
                    var created = await InspectAndUpsertAsync(new AcqUpsertProspectRequest(
                        ChannelInput: hit.ChannelId,
                        PrimaryNiche: job.Category,
                        Campaign: job.Campaign,
                        Language: string.IsNullOrWhiteSpace(job.Language)
                            ? AcquisitionDiscoveryQueries.DetectScriptLanguage(hit.Title + " " + (hit.Description ?? ""))
                            : job.Language,
                        OfficialWebsite: siteFromAbout,
                        PublicBusinessEmail: null,
                        ContactSourceUrl: null,
                        ContactType: "none",
                        Notes: $"creator-discovery {job.Category}/{job.Language}/{job.Market} {DateTime.UtcNow:yyyy-MM-dd}\n{hit.Description}",
                        Market: string.IsNullOrWhiteSpace(market) ? null : market,
                        SkipContactResearch: true
                    ), cancellationToken);
                    added++;
                    results.Add(new AcqCreatorDiscoveryItem(
                        hit.ChannelId, created.Handle, created.ChannelName, "added", null, created.ProspectId));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsTransientDiscoveryException(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            failed++;
            results.Add(new AcqCreatorDiscoveryItem(
                hit.ChannelId, hit.Handle, hit.Title, "failed",
                ex.Message[..Math.Min(ex.Message.Length, 180)], null));
        }

        queueIndex++;
        evaluated++;
        var exhausted = queryIndex >= job.Queries.Count && queueIndex >= queue.Count;
        var next = job with
        {
            QueryIndex = queryIndex,
            PageToken = pageToken,
            Queue = queue,
            QueueIndex = queueIndex,
            SourcesEvaluated = evaluated,
            Qualified = qualified,
            DuplicatesSkipped = duplicates,
            Added = added,
            Failed = failed,
            Results = results,
            LastError = null,
            LastErrorStatus = null,
            UpdatedAt = DateTimeOffset.UtcNow,
            Status = added >= job.Target || exhausted ? "completed" : "running"
        };
        await SaveCreatorDiscoveryJobAsync(next, cancellationToken);
        return next;
    }

    public async Task<IReadOnlyList<AcqCampaignConfig>> ListCampaignConfigsAsync(CancellationToken cancellationToken)
    {
        await EnsureCook001PersistedAsync(cancellationToken);
        return await ReadCampaignRegistryAsync(cancellationToken);
    }

    public async Task<AcqCampaignConfig> UpsertCampaignConfigAsync(AcqCampaignConfigRequest request, CancellationToken cancellationToken)
    {
        var category = AcquisitionTaxonomy.NormalizeCategory(request.Category);
        var language = AcquisitionTaxonomy.NormalizeLanguage(request.Language);
        var market = AcquisitionTaxonomy.NormalizeMarket(request.Market);
        var existing = (await ListCampaignConfigsAsync(cancellationToken)).ToList();
        var id = string.IsNullOrWhiteSpace(request.CampaignId)
            ? BuildCampaignId(request.Name, category, language, existing)
            : request.CampaignId.Trim().ToUpperInvariant();
        if (string.Equals(id, CreatorAcquisitionCampaigns.Cook001, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("cook_001_is_not_replaceable");
        var prior = existing.FirstOrDefault(c => string.Equals(c.CampaignId, id, StringComparison.OrdinalIgnoreCase));
        var sending = request.SendingEnabled == true;
        var mode = NormalizeSendingMode(request.SendingMode, prior?.SendingMode ?? "manual");
        var row = new AcqCampaignConfig(
            CampaignId: id,
            Name: string.IsNullOrWhiteSpace(request.Name) ? id : request.Name.Trim(),
            Category: category,
            Language: language,
            Market: market,
            Tier: request.Tier,
            DailyLimit: OutreachPolicy.ClampConfiguredDailyLimit(request.DailyLimit ?? 10),
            SendingEnabled: sending,
            CreatedAt: prior?.CreatedAt ?? DateTimeOffset.UtcNow,
            SendingMode: mode,
            DryRun: request.DryRun ?? prior?.DryRun ?? true,
            MaxFollowUps: Math.Clamp(request.MaxFollowUps ?? prior?.MaxFollowUps ?? OutreachPolicy.DefaultMaxFollowUps, 0, OutreachPolicy.DefaultMaxFollowUps),
            AutoDiscover: request.AutoDiscover ?? prior?.AutoDiscover ?? true,
            AutoFindEmails: request.AutoFindEmails ?? prior?.AutoFindEmails ?? true,
            AutoPrepareDrafts: request.AutoPrepareDrafts ?? prior?.AutoPrepareDrafts ?? true,
            AutoSend: mode == "automatic" && (request.AutoSend ?? prior?.AutoSend ?? false),
            AutoFollowUps: request.AutoFollowUps ?? prior?.AutoFollowUps ?? true);
        existing.RemoveAll(c => string.Equals(c.CampaignId, id, StringComparison.OrdinalIgnoreCase));
        existing.Add(row);
        await _store.SaveCohortRunAsync("SYSTEM", "campaign-registry",
            System.Text.Json.JsonSerializer.Serialize(existing, AcqJson.Options), cancellationToken);
        await _store.SaveCampaignFlagsAsync(id, sending, false, cancellationToken);
        return row;
    }

    private static string BuildCampaignId(string? name, string category, string language, IReadOnlyList<AcqCampaignConfig> existing)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            var cleaned = new string(name.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
            if (cleaned.Length >= 4) return cleaned.Length <= 16 ? cleaned : cleaned[..16];
        }
        var prefix = category.ToUpperInvariant() switch
        {
            "TECHNOLOGY" => "TECH",
            "FITNESS" => "FIT",
            "BUSINESS" => "BIZ",
            "EDUCATION" => "EDU",
            "ENTERTAINMENT" => "ENT",
            "COOKING" => "COOK",
            _ => category.ToUpperInvariant()[..Math.Min(4, category.Length)]
        };
        var lang = string.IsNullOrWhiteSpace(language) ? "XX" : language.ToUpperInvariant();
        var n = 1;
        string id;
        do
        {
            id = $"{prefix}-{lang}-{n:000}";
            n++;
        } while (existing.Any(c => string.Equals(c.CampaignId, id, StringComparison.OrdinalIgnoreCase)));
        return id;
    }

    private async Task SaveCreatorDiscoveryJobAsync(AcqCreatorDiscoveryJobState job, CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(job, AcqJson.Options);
        await _store.SaveCohortRunAsync(CreatorAcquisitionCampaigns.Cook001, "creator-discovery-" + job.JobId, json, cancellationToken);
    }

    private async Task<AcqCreatorDiscoveryJobState> SaveInterruptedAsync(
        AcqCreatorDiscoveryJobState job,
        string message,
        string status,
        CancellationToken cancellationToken)
    {
        var next = job with
        {
            Status = job.Added > 0 ? "interrupted" : "failed",
            LastError = message,
            LastErrorStatus = status,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await SaveCreatorDiscoveryJobAsync(next, cancellationToken);
        return next;
    }

    private async Task<AcqYoutubeSearchPage> SearchWithRetryAsync(
        string query,
        string? relevanceLanguage,
        string? regionCode,
        int maxResults,
        string? pageToken,
        CancellationToken cancellationToken)
    {
        var delayMs = 400;
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                return await _channelSearch!.SearchAsync(
                    query, relevanceLanguage, regionCode, maxResults, pageToken, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 3 && IsTransientDiscoveryException(ex))
            {
                last = ex;
                await Task.Delay(delayMs, cancellationToken);
                delayMs *= 2;
            }
        }
        throw last ?? new InvalidOperationException("youtube_search_failed");
    }

    private static bool IsTransientDiscoveryException(Exception ex)
    {
        if (ex is HttpRequestException or TimeoutException)
            return true;
        if (ex is TaskCanceledException)
            return true;
        var msg = ex.Message ?? "";
        return msg.Contains("429", StringComparison.Ordinal)
            || msg.Contains("500", StringComparison.Ordinal)
            || msg.Contains("502", StringComparison.Ordinal)
            || msg.Contains("503", StringComparison.Ordinal)
            || msg.Contains("504", StringComparison.Ordinal)
            || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferDiscoveryHttpStatus(Exception ex)
    {
        var msg = ex.Message ?? "";
        if (msg.Contains("429", StringComparison.Ordinal) || msg.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase))
            return "429";
        if (msg.Contains("504", StringComparison.Ordinal)) return "504";
        if (msg.Contains("502", StringComparison.Ordinal)) return "502";
        if (msg.Contains("500", StringComparison.Ordinal)) return "500";
        return "503";
    }

    private async Task SaveDiscoveryJobAsync(AcqEmailDiscoveryJobState job, CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(job, AcqJson.Options);
        await _store.SaveCohortRunAsync(CreatorAcquisitionCampaigns.Cook001, "email-discovery-" + job.JobId, json, cancellationToken);
    }

    private async Task<string?> TryTrackEmailDiscoveryAsync(
        string eventName,
        string scope,
        Dictionary<string, string?> metadata,
        CancellationToken cancellationToken)
    {
        try
        {
            await _appDataStore.TrackEventAsync(eventName, scope, metadata, cancellationToken);
            return null;
        }
        catch (Exception)
        {
            return "Post-discovery telemetry failed";
        }
    }

    private async Task<(AcqEmailDiscoveryItemResult Result, int HttpFetches)> DiscoverEmailForProspectAsync(
        string prospectId,
        bool forceRetry,
        bool dryRun,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null)
            return (new AcqEmailDiscoveryItemResult(prospectId, "?", "failed", null, null, null, null, "not_found"), 0);

        if (CreatorAcquisitionScoring.IsVerifiedPublicEmail(p) && !forceRetry)
        {
            return (new AcqEmailDiscoveryItemResult(
                p.ProspectId, p.Handle, "skipped_existing", p.PublicBusinessEmail, p.ContactSourceUrl,
                null, p.ContactConfidence, "Existing verified email preserved."), 0);
        }

        var now = DateTimeOffset.UtcNow;
        if (!forceRetry && p.ContactResearchNextAt is not null && p.ContactResearchNextAt > now)
        {
            return (new AcqEmailDiscoveryItemResult(
                p.ProspectId, p.Handle, "skipped_backoff", null, null, null, null,
                $"Backoff until {p.ContactResearchNextAt:u}"), 0);
        }

        // Suppression / unsubscribe hard check
        if (!string.Equals(p.SuppressionStatus, "none", StringComparison.OrdinalIgnoreCase))
        {
            return (new AcqEmailDiscoveryItemResult(
                p.ProspectId, p.Handle, "skipped_suppressed", null, null, null, null, p.SuppressionStatus), 0);
        }

        var descTexts = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.ChannelName)) descTexts.Add(p.ChannelName);
        if (!string.IsNullOrWhiteSpace(p.OfficialWebsite)) descTexts.Add(p.OfficialWebsite);
        if (!string.IsNullOrWhiteSpace(p.Notes)) descTexts.Add(p.Notes);

        // Light YouTube metadata pull for website links in recent titles/descriptions when possible.
        try
        {
            var videos = await TryLoadVideosAsync(p.Handle, cancellationToken);
            descTexts.AddRange(videos.Select(v => v.title + " " + v.description).Take(12));
        }
        catch
        {
            /* continue with website seed only */
        }

        var seed = string.Join('\n', descTexts);
        var website = p.OfficialWebsite
                      ?? CreatorAcquisitionContact.ExtractCandidateSiteUrls(seed, p.OfficialWebsite).FirstOrDefault();
        var channelSource = !string.IsNullOrWhiteSpace(p.ChannelUrl)
            ? p.ChannelUrl
            : (!string.IsNullOrWhiteSpace(p.Handle) ? "https://www.youtube.com/" + p.Handle.TrimStart('@').Insert(0, "@") : null);

        using var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        var research = await CreatorAcquisitionContact.ResearchPublicContactAsync(
            http, website, descTexts, cancellationToken);
        if (string.Equals(research.SourceType, "youtube_description", StringComparison.OrdinalIgnoreCase)
            || string.Equals(research.SourceUrl, "youtube-channel-metadata", StringComparison.OrdinalIgnoreCase))
        {
            research = research with
            {
                SourceUrl = channelSource ?? research.SourceUrl,
                OfficialWebsite = website ?? research.OfficialWebsite,
                SourceType = "youtube_description"
            };
        }
        var fetches = research.SourcesChecked?.Count ?? 0;
        var attempts = p.ContactResearchAttempts + 1;
        var retryAfter = now.AddDays(CreatorAcquisitionContact.BackoffDaysForOutcome(research.Status, attempts));
        var detailJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            creatorId = p.ProspectId,
            channelId = p.ChannelId,
            handle = p.Handle,
            attemptedAt = now,
            sourcesChecked = research.SourcesChecked,
            officialWebsiteFound = !string.IsNullOrWhiteSpace(website ?? research.OfficialWebsite),
            officialWebsiteUrl = website ?? research.OfficialWebsite,
            pagesChecked = research.SourcesChecked?.Count ?? 0,
            mailtoLinksFound = research.MailtoCount,
            candidateEmailsFound = research.CandidateEmailCount,
            validationResult = research.Status,
            discoveryOutcome = research.Status,
            discoveryReason = research.DiscoveryReason,
            retryAfter,
            detail = research.Detail,
            confidence = research.Confidence,
            sourceType = research.SourceType
        });

        if (string.Equals(research.Status, "verified_public", StringComparison.OrdinalIgnoreCase)
            && EmailAddressHelpers.LooksLikeEmail(research.Email)
            && !string.IsNullOrWhiteSpace(research.SourceUrl)
            && !CreatorAcquisitionContact.IsPlaceholderEmail(research.Email!)
            && !CreatorAcquisitionContact.IsRejectedLocalPart(research.Email!))
        {
            var dup = await _store.FindDuplicateAsync(null, null, null, research.Email, cancellationToken);
            if (dup is not null && !string.Equals(dup.ProspectId, p.ProspectId, StringComparison.OrdinalIgnoreCase))
            {
                await TryTrackEmailDiscoveryAsync(
                    "EMAIL_DISCOVERY_FAILED",
                    p.ProspectId,
                    new Dictionary<string, string?>
                    {
                        ["admin"] = adminEmail,
                        ["reason"] = "duplicate_email",
                        ["detail"] = $"Duplicate of {dup.Handle}",
                        ["email"] = research.Email
                    },
                    cancellationToken);
                return (new AcqEmailDiscoveryItemResult(
                    p.ProspectId, p.Handle, "failed", research.Email, research.SourceUrl, research.SourceType,
                    research.Confidence, $"Duplicate of {dup.Handle}"), fetches);
            }

            if (EmailAddressHelpers.LooksLikeEmail(research.Email))
            {
                var outreach = await _appDataStore.GetOutreachContactAsync(research.Email!, cancellationToken);
                if (outreach is not null && (
                    string.Equals(outreach.Status, "unsubscribed", StringComparison.OrdinalIgnoreCase)
                    || outreach.Status.Contains("bounce", StringComparison.OrdinalIgnoreCase)))
                {
                    await TryTrackEmailDiscoveryAsync(
                        "EMAIL_DISCOVERY_FAILED",
                        p.ProspectId,
                        new Dictionary<string, string?>
                        {
                            ["admin"] = adminEmail,
                            ["reason"] = "suppressed_outreach",
                            ["detail"] = outreach.Status,
                            ["email"] = research.Email
                        },
                        cancellationToken);
                    return (new AcqEmailDiscoveryItemResult(
                        p.ProspectId, p.Handle, "failed", research.Email, research.SourceUrl, research.SourceType,
                        research.Confidence, $"Suppressed outreach status: {outreach.Status}"), fetches);
                }
            }

            if (!dryRun)
            {
                var next = p with
                {
                    PublicBusinessEmail = research.Email!.Trim().ToLowerInvariant(),
                    ContactSourceUrl = research.SourceUrl,
                    ContactType = research.ContactType,
                    ContactVerifiedAt = now,
                    OfficialWebsite = p.OfficialWebsite ?? website ?? research.OfficialWebsite,
                    ContactResearchAttempts = attempts,
                    ContactResearchLastAt = now,
                    ContactResearchNextAt = null,
                    ContactResearchStatus = "verified_public",
                    ContactConfidence = research.Confidence,
                    ContactDiscoveryDetail = detailJson,
                    ContactDiscoveryResult = "found",
                    UpdatedAt = now
                };
                await _store.UpsertProspectAsync(next, cancellationToken);
                var warning = await TryTrackEmailDiscoveryAsync(
                    "EMAIL_DISCOVERED",
                    p.ProspectId,
                    new Dictionary<string, string?>
                    {
                        ["admin"] = adminEmail,
                        ["confidence"] = research.Confidence,
                        ["source"] = research.SourceUrl,
                        ["dryRun"] = "false"
                    },
                    cancellationToken);

                var drafted = false;
                if (ShouldAutoPrepareDraft(next))
                {
                    try
                    {
                        await PrepareDraftAsync(p.ProspectId, cancellationToken);
                        drafted = true;
                    }
                    catch (Exception)
                    {
                        warning = string.IsNullOrWhiteSpace(warning)
                            ? "Draft preparation failed"
                            : warning + "; draft preparation failed";
                    }
                }

                return (new AcqEmailDiscoveryItemResult(
                    p.ProspectId, p.Handle, "found", research.Email, research.SourceUrl, research.SourceType,
                    research.Confidence, research.Detail, drafted, warning), fetches);
            }

            return (new AcqEmailDiscoveryItemResult(
                p.ProspectId, p.Handle, "found", research.Email, research.SourceUrl, research.SourceType,
                research.Confidence, "[dry-run] " + research.Detail), fetches);
        }

        if (string.Equals(research.Status, "review_email", StringComparison.OrdinalIgnoreCase)
            && EmailAddressHelpers.LooksLikeEmail(research.Email)
            && !string.IsNullOrWhiteSpace(research.SourceUrl))
        {
            if (!dryRun)
            {
                var next = p with
                {
                    PublicBusinessEmail = research.Email!.Trim().ToLowerInvariant(),
                    ContactSourceUrl = research.SourceUrl,
                    ContactType = research.ContactType,
                    ContactVerifiedAt = null,
                    OfficialWebsite = p.OfficialWebsite ?? website ?? research.OfficialWebsite,
                    ContactResearchAttempts = attempts,
                    ContactResearchLastAt = now,
                    ContactResearchNextAt = retryAfter,
                    ContactResearchStatus = "review_email",
                    ContactConfidence = research.Confidence,
                    ContactDiscoveryDetail = detailJson,
                    ContactDiscoveryResult = "review",
                    UpdatedAt = now
                };
                await _store.UpsertProspectAsync(next, cancellationToken);
                await TryTrackEmailDiscoveryAsync(
                    "EMAIL_DISCOVERY_REVIEW_REQUIRED",
                    p.ProspectId,
                    new Dictionary<string, string?>
                    {
                        ["admin"] = adminEmail,
                        ["source"] = research.SourceUrl,
                        ["confidence"] = research.Confidence
                    },
                    cancellationToken);
            }

            return (new AcqEmailDiscoveryItemResult(
                p.ProspectId, p.Handle, "review", research.Email, research.SourceUrl, research.SourceType,
                research.Confidence, (dryRun ? "[dry-run] " : "") + research.Detail), fetches);
        }

        var missOutcome = research.Status switch
        {
            "contact_needed" => "no_website",
            "temporary_fetch_failure" => "temporary_failure",
            "form_only" => "form_only",
            "low_confidence" => "not_found",
            _ => "not_found"
        };
        if (!dryRun)
        {
            var next = p with
            {
                ContactResearchAttempts = attempts,
                ContactResearchLastAt = now,
                ContactResearchNextAt = retryAfter,
                ContactResearchStatus = research.Status,
                ContactType = research.ContactType is "form_only" ? "form_only" : p.ContactType,
                ContactSourceUrl = research.SourceUrl is "youtube-channel-metadata" ? p.ContactSourceUrl : (research.SourceUrl ?? p.ContactSourceUrl),
                OfficialWebsite = p.OfficialWebsite ?? website ?? research.OfficialWebsite,
                ContactConfidence = null,
                ContactDiscoveryDetail = detailJson,
                ContactDiscoveryResult = missOutcome,
                UpdatedAt = now
            };
            await _store.UpsertProspectAsync(next, cancellationToken);
            await TryTrackEmailDiscoveryAsync(
                "EMAIL_DISCOVERY_FAILED",
                p.ProspectId,
                new Dictionary<string, string?>
                {
                    ["admin"] = adminEmail,
                    ["detail"] = research.Detail
                },
                cancellationToken);
        }

        return (new AcqEmailDiscoveryItemResult(
            p.ProspectId, p.Handle, missOutcome, null, research.SourceUrl, research.SourceType, null,
            (dryRun ? "[dry-run] " : "") + (research.DiscoveryReason + " — " + research.Detail).Trim(' ', '—')), fetches);
    }

    private static IReadOnlyList<string> ExtractEmailsFromPlainText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     text,
                     @"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var email = m.Value.Trim().TrimEnd('.').ToLowerInvariant();
            if (!EmailAddressHelpers.LooksLikeEmail(email)) continue;
            if (CreatorAcquisitionContact.IsRejectedLocalPart(email) || CreatorAcquisitionContact.IsPlaceholderEmail(email))
                continue;
            if (email.EndsWith(".png", StringComparison.Ordinal) || email.EndsWith(".jpg", StringComparison.Ordinal))
                continue;
            found.Add(email);
        }
        return found.ToArray();
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> RejectAsync(
        string prospectId,
        string adminEmail,
        string? reason,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        var old = p.OutreachStatus;
        var next = p with
        {
            OutreachStatus = "rejected",
            ApprovalId = null,
            ContentHash = null,
            NextFollowUpAt = null,
            Notes = string.IsNullOrWhiteSpace(reason) ? p.Notes : TrimPreview($"Rejected: {reason}"),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_status_change", prospectId, adminEmail, old, "rejected", reason, cancellationToken);
        return (next, null);
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> UnapproveAsync(
        string prospectId,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        if (p.LastContactedAt is not null)
            return (null, "already_sent");
        if (!string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(p.ApprovalId))
            return (null, "not_approved");
        var old = p.OutreachStatus;
        var next = p with
        {
            OutreachStatus = "draft_ready",
            ApprovalId = null,
            ContentHash = null,
            ApprovedBy = null,
            ApprovedAt = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_unapprove", prospectId, adminEmail, old, "draft_ready", null, cancellationToken);
        return (next, null);
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> OverrideCooldownAsync(
        string prospectId,
        string adminEmail,
        string? reason,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        if (p.LastContactedAt is null)
            return (null, "not_in_cooldown");
        var old = p.OutreachStatus;
        var next = p with
        {
            CooldownOverrideUntil = DateTimeOffset.UtcNow.AddHours(24),
            OutreachStatus = string.IsNullOrWhiteSpace(p.ApprovalId) ? "draft_ready" : "approved",
            Notes = TrimPreview($"Cooldown override by {adminEmail}: {reason ?? "admin override"}"),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_cooldown_override", prospectId, adminEmail, old, next.OutreachStatus, reason, cancellationToken);
        return (next, null);
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> UpdateDraftAsync(
        string prospectId,
        string? subject,
        string? body,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        if (p.LastContactedAt is not null)
            return (null, "already_sent");
        var next = p with
        {
            Subject = string.IsNullOrWhiteSpace(subject) ? p.Subject : subject.Trim(),
            Body = string.IsNullOrWhiteSpace(body) ? p.Body : body.Trim(),
            // Editing invalidates prior approval hash — require re-approve.
            ApprovalId = null,
            ContentHash = null,
            ApprovedBy = null,
            ApprovedAt = null,
            OutreachStatus = "draft_ready",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        next = next with { ContentHash = CreatorAcquisitionScoring.ContentHash(next) };
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_draft_edit", prospectId, adminEmail, p.OutreachStatus, "draft_ready", null, cancellationToken);
        return (next, null);
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> SetManualContactAsync(
        string prospectId,
        string email,
        string sourceUrl,
        bool attested,
        string adminEmail,
        string? contactName,
        string? notes,
        CancellationToken cancellationToken)
    {
        if (!attested) return (null, "attestation_required");
        if (!EmailAddressHelpers.LooksLikeEmail(email)) return (null, "invalid_email");
        if (string.IsNullOrWhiteSpace(sourceUrl) || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out _))
            return (null, "source_url_required");
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        var old = p.OutreachStatus;
        var next = p with
        {
            PublicBusinessEmail = email.Trim().ToLowerInvariant(),
            ContactSourceUrl = sourceUrl.Trim(),
            ContactType = "admin_attested",
            ContactVerifiedAt = DateTimeOffset.UtcNow,
            AdminAttestedContact = true,
            ContactResearchStatus = "admin_attested",
            Notes = TrimPreview($"Admin attested contact ({contactName ?? adminEmail}): {notes ?? "manual entry"}"),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_manual_contact", prospectId, adminEmail, old, next.OutreachStatus, notes, cancellationToken);
        if (string.IsNullOrWhiteSpace(next.Subject) || string.IsNullOrWhiteSpace(next.Body))
        {
            var drafted = await PrepareDraftAsync(prospectId, cancellationToken);
            next = drafted.Prospect ?? next;
        }
        return (next, null);
    }

    public async Task<(AcqProspectRecord? Prospect, string? Error)> SetStatusAsync(
        string prospectId,
        string newStatus,
        string adminEmail,
        string? reason,
        CancellationToken cancellationToken)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "discovered", "contact_needed", "draft_ready", "approved", "rejected",
            "not_qualified", "suppressed"
        };
        if (!allowed.Contains(newStatus))
            return (null, "invalid_status");
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (null, "not_found");
        var old = p.OutreachStatus;
        // Dangerous: don't allow jumping to sent/customer manually.
        if (newStatus is "sent" or "customer" or "delivered")
            return (null, "dangerous_transition");
        var next = p with
        {
            OutreachStatus = newStatus.ToLowerInvariant(),
            ApprovalId = string.Equals(newStatus, "approved", StringComparison.OrdinalIgnoreCase) ? p.ApprovalId : null,
            ApprovedBy = string.Equals(newStatus, "approved", StringComparison.OrdinalIgnoreCase) ? adminEmail : null,
            ApprovedAt = string.Equals(newStatus, "approved", StringComparison.OrdinalIgnoreCase) ? DateTimeOffset.UtcNow : null,
            UpdatedAt = DateTimeOffset.UtcNow,
            Notes = string.IsNullOrWhiteSpace(reason) ? p.Notes : TrimPreview($"Status→{newStatus}: {reason}")
        };
        if (string.Equals(newStatus, "rejected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(newStatus, "not_qualified", StringComparison.OrdinalIgnoreCase))
        {
            next = next with { NextFollowUpAt = null, ApprovalId = null, ContentHash = null };
        }
        await _store.UpsertProspectAsync(next, cancellationToken);
        await AuditAsync("acq_status_change", prospectId, adminEmail, old, newStatus, reason, cancellationToken);
        return (next, null);
    }

    public async Task<(bool Ok, string? Error, string? MessageId)> SendNowAsync(
        string prospectId,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var p = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (p is null) return (false, "not_found", null);
        var state = await LoadStateAsync(p.Campaign, cancellationToken);
        if (!state.MarketingSendingEnabled)
            return (false, "marketing_sending_disabled", null);
        var hmac = await _secrets.GetValueAsync("outreach/unsubscribe-hmac", secure: true, cancellationToken);
        if (string.IsNullOrWhiteSpace(hmac))
            return (false, "unsubscribe_signing_missing", null);

        // Hard unsubscribe / bounce from outreach contact ledger (manual cannot bypass).
        if (EmailAddressHelpers.LooksLikeEmail(p.PublicBusinessEmail))
        {
            var outreach = await _appDataStore.GetOutreachContactAsync(p.PublicBusinessEmail!, cancellationToken);
            if (outreach is not null && string.Equals(outreach.Status, "unsubscribed", StringComparison.OrdinalIgnoreCase))
                return (false, "unsubscribed", null);
            if (outreach is not null && outreach.Status.Contains("bounce", StringComparison.OrdinalIgnoreCase))
                return (false, "hard_bounce", null);
        }

        var now = DateTimeOffset.UtcNow;
        var cooldownDays = state.CooldownDays > 0 ? state.CooldownDays : OutreachPolicy.DefaultCooldownDays;
        var inAutomationCooldown = OutreachPolicy.InCooldown(p.LastContactedAt, now, cooldownDays)
            && !CreatorAcquisitionScoring.HasActiveCooldownOverride(p, now)
            && !CreatorAcquisitionScoring.IsFollowUpDue(p, now);
        DateTimeOffset? previousCooldownExpiration = null;
        if (inAutomationCooldown && p.LastContactedAt is not null)
            previousCooldownExpiration = p.LastContactedAt.Value.AddDays(cooldownDays);

        var gate = CreatorAcquisitionScoring.ExplainSendEligibility(
            p, now, state, alreadyContacted: p.LastContactedAt is not null, AcqSendMode.ManualAdmin);
        if (!gate.Ok)
            return (false, gate.Reason, null);

        // Same daily pacing cap as weekday automation — approved leftovers stay Ready to Send.
        var allForLimit = await _store.ListProspectsAsync(cancellationToken);
        var todayEt = CreatorAcquisitionScoring.EasternDate(now).Date;
        var sentTodayCount = allForLimit.Count(x =>
            x.LastContactedAt is not null
            && CreatorAcquisitionScoring.EasternDate(x.LastContactedAt.Value).Date == todayEt);
        if (sentTodayCount >= state.DailyLimit)
            return (false, "daily_limit_reached", null);
        if (await CapRemainingByProviderAsync(1, cancellationToken) <= 0)
            return (false, "daily_limit_reached", null);

        var ledgerBlock = await GlobalSuppressionBlockAsync(p.PublicBusinessEmail, cancellationToken);
        if (ledgerBlock is not null)
            return (false, ledgerBlock, null);
        var history = AcqSendGuard.HistoryBlockReason(allForLimit, p, CreatorAcquisitionScoring.IsFollowUpDue(p, now));
        if (history is not null)
            return (false, history, null);

        var followUpDue = CreatorAcquisitionScoring.IsFollowUpDue(p, now);
        if (!followUpDue && !state.StandingCampaignApproval)
        {
            var approval = p.ApprovalId is null ? null : await _store.GetApprovalAsync(p.ApprovalId, cancellationToken);
            if (approval is null || approval.ExpiresAt < now)
                return (false, "approval_expired", null);
            if (!approval.ContentHashes.TryGetValue(p.ProspectId, out var approvedHash)
                || !string.Equals(approvedHash, CreatorAcquisitionScoring.ContentHash(p), StringComparison.Ordinal))
                return (false, "approval_invalidated", null);
        }

        var today = CreatorAcquisitionScoring.EasternDate(now).Date;
        var runYmd = today.ToString("yyyy-MM-dd");
        var cohortRunId = $"{p.Campaign}-{runYmd}-manual";
        var variant = OutreachPolicy.PersistVariant(p.EmailVariant, p.ProspectId);
        if (!await ClaimOutreachIdentityAsync(p, followUpDue, cancellationToken))
            return (false, followUpDue ? AcqSendGuard.ReasonAlreadyFollowUp : AcqSendGuard.ReasonAlreadyProcessing, null);

        if (followUpDue)
        {
            var siteFu = TrackedSite();
            var trackedFu = OutreachPolicy.BuildTrackedUrl(siteFu, p.OpaqueToken, p.ProspectId, variant, runYmd, p.PrimaryNiche ?? "cooking");
            var (fuSubject, fuBody) = CreatorAcquisitionCopy.BuildFollowUp(
                p.FollowUpStep, p.ChannelName, p.ChannelName, p.Observation ?? "", trackedFu);
            p = p with { Subject = fuSubject, Body = fuBody, EmailVariant = variant };
        }

        var unsub = UnsubscribeUrl(p.PublicBusinessEmail!, hmac);
        var site = TrackedSite();
        var tracked = OutreachPolicy.BuildTrackedUrl(site, p.OpaqueToken, p.ProspectId, variant, runYmd, p.PrimaryNiche ?? "cooking");
        var mime = CreatorAcquisitionMail.Build(p with { EmailVariant = variant, CohortRunId = cohortRunId }, state, Site(), unsub, tracked);
        if (CreatorAcquisitionMail.TagsContainPii(mime.SesTags))
            return (false, "pii_in_tags", null);

        try
        {
            var sendReq = new SendRawEmailRequest
            {
                Source = mime.FromHeader,
                Destinations = [p.PublicBusinessEmail!],
                RawMessage = new RawMessage { Data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mime.RawRfc822)) },
                Tags = mime.SesTags.Select(kv => new MessageTag { Name = kv.Key, Value = kv.Value }).ToList(),
                ConfigurationSetName = string.IsNullOrWhiteSpace(state.ConfigSet)
                    ? "yb-creator-acquisition"
                    : state.ConfigSet
            };
            var sesRes = await _ses.SendRawEmailAsync(sendReq, cancellationToken);

            var ticketId = await _appDataStore.SaveSupportTicketAsync(
                new SupportTicketRequest(
                    Email: p.PublicBusinessEmail!,
                    Name: p.ChannelName,
                    Subject: p.Subject!,
                    Message: p.Body ?? "",
                    ProductArea: "creator_acquisition",
                    ChannelUrl: p.ChannelUrl,
                    OrderReference: p.ProspectId,
                    AccountEmail: null,
                    Source: "founder_outreach"),
                linkedUserId: null,
                cancellationToken);
            await _appDataStore.SaveSupportReplyAsync(ticketId, p.Subject!, p.Body ?? "", sesRes.MessageId, "queued", cancellationToken);
            await _appDataStore.MarkOutreachSentAsync(p.PublicBusinessEmail!, DateTimeOffset.UtcNow, cancellationToken);
            await _store.UpsertProspectAsync(p with
            {
                OutreachStatus = "sent",
                LastContactedAt = DateTimeOffset.UtcNow,
                TicketId = ticketId,
                EmailVariant = variant,
                CohortRunId = cohortRunId,
                LastSesMessageId = sesRes.MessageId,
                CooldownOverrideUntil = null,
                FollowUpStep = followUpDue ? Math.Min(2, p.FollowUpStep + 1) : 0,
                NextFollowUpAt = followUpDue
                    ? (p.FollowUpStep + 1 >= 2 ? null : DateTimeOffset.UtcNow.AddDays(5))
                    : DateTimeOffset.UtcNow.AddDays(4),
                UpdatedAt = DateTimeOffset.UtcNow
            }, cancellationToken);
            await _appDataStore.TrackEventAsync("acq_manual_send", prospectId, new Dictionary<string, string?>
            {
                ["sendMode"] = "manual_admin",
                ["admin"] = adminEmail,
                ["creator"] = prospectId,
                ["campaign"] = p.Campaign,
                ["recipientDomain"] = p.PublicBusinessEmail!.Contains('@')
                    ? p.PublicBusinessEmail[(p.PublicBusinessEmail.IndexOf('@') + 1)..]
                    : null,
                ["cooldownBypassed"] = inAutomationCooldown ? "true" : "false",
                ["previousCooldownExpiration"] = previousCooldownExpiration?.ToString("O"),
                ["messageId"] = sesRes.MessageId,
                ["oldStatus"] = "approved",
                ["newStatus"] = "sent",
                ["at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["note"] = inAutomationCooldown
                    ? "MANUAL SEND — Admin manually sent approved outreach. Automation cooldown overridden."
                    : "MANUAL SEND — Admin manually sent approved outreach."
            }, cancellationToken);
            await AuditAsync("acq_send_now", prospectId, adminEmail, "approved", "sent",
                inAutomationCooldown ? "manual_admin;cooldown_bypassed" : "manual_admin", cancellationToken);
            return (true, null, sesRes.MessageId);
        }
        catch (Exception ex)
        {
            return (false, $"ses:{ex.Message}", null);
        }
    }

    public async Task<AcqApproveAndSendResult> ApproveAndSendAsync(
        string prospectId,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var existing = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (existing is null)
            return new AcqApproveAndSendResult(false, false, false, "not_found", null, null);

        var alreadyApproved = string.Equals(existing.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(existing.ApprovalId);
        if (!alreadyApproved)
        {
            var (approval, error) = await ApproveBatchAsync(
                new AcqApproveBatchRequest(
                    existing.Campaign,
                    [prospectId],
                    1,
                    "v1"),
                adminEmail,
                cancellationToken);
            if (error is not null || approval is null)
                return new AcqApproveAndSendResult(false, false, false, error ?? "approve_failed", null, existing);
        }

        var (ok, sendError, messageId) = await SendNowAsync(prospectId, adminEmail, cancellationToken);
        var row = await _store.GetProspectAsync(prospectId, cancellationToken);
        if (!ok)
            return new AcqApproveAndSendResult(false, true, false, sendError, null, row);
        return new AcqApproveAndSendResult(true, true, true, null, messageId, row);
    }

    public async Task<AcqSendApprovedBatchResult> SendApprovedBatchAsync(
        string campaign,
        IReadOnlyList<string>? prospectIds,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var state = await LoadStateAsync(campaign, cancellationToken);
        var all = await _store.ListProspectsAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        IEnumerable<AcqProspectRecord> candidates;
        if (prospectIds is { Count: > 0 })
        {
            var idSet = prospectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            candidates = all.Where(p => idSet.Contains(p.ProspectId));
        }
        else
        {
            candidates = all.Where(p =>
                string.Equals(p.Campaign, campaign, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase));
        }

        var results = new List<AcqSendApprovedItemResult>();
        var sent = 0;
        var skipped = 0;
        var todayEt = CreatorAcquisitionScoring.EasternDate(now).Date;
        var sentTodayCount = all.Count(x =>
            x.LastContactedAt is not null
            && CreatorAcquisitionScoring.EasternDate(x.LastContactedAt.Value).Date == todayEt);
        var remaining = Math.Max(0, state.DailyLimit - sentTodayCount);
        foreach (var p in candidates)
        {
            if (!string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                results.Add(new AcqSendApprovedItemResult(p.ProspectId, false, "not_approved", null));
                continue;
            }
            if (sent >= remaining)
            {
                skipped++;
                results.Add(new AcqSendApprovedItemResult(p.ProspectId, false, "daily_limit_reached", null));
                continue;
            }
            var gate = CreatorAcquisitionScoring.ExplainSendEligibility(
                p, now, state, alreadyContacted: p.LastContactedAt is not null, AcqSendMode.ManualAdmin);
            if (!gate.Ok)
            {
                skipped++;
                results.Add(new AcqSendApprovedItemResult(p.ProspectId, false, gate.Reason, null));
                continue;
            }
            var (ok, error, messageId) = await SendNowAsync(p.ProspectId, adminEmail, cancellationToken);
            if (ok)
            {
                sent++;
                results.Add(new AcqSendApprovedItemResult(p.ProspectId, true, null, messageId));
            }
            else
            {
                skipped++;
                results.Add(new AcqSendApprovedItemResult(p.ProspectId, false, error, null));
            }
        }
        return new AcqSendApprovedBatchResult(sent, skipped, results);
    }

    private async Task AuditAsync(
        string eventName,
        string prospectId,
        string adminEmail,
        string? oldStatus,
        string? newStatus,
        string? reason,
        CancellationToken cancellationToken)
    {
        await _appDataStore.TrackEventAsync(eventName, prospectId, new Dictionary<string, string?>
        {
            ["admin"] = adminEmail,
            ["creator"] = prospectId,
            ["oldStatus"] = oldStatus,
            ["newStatus"] = newStatus,
            ["reason"] = reason,
            ["at"] = DateTimeOffset.UtcNow.ToString("O")
        }, cancellationToken);
    }

    /// <summary>Re-inspect existing prospects to re-score and research public contacts (preserves IDs).</summary>
    public async Task<object> MigrateRescoreAsync(int limit, CancellationToken cancellationToken)
    {
        var all = await _store.ListProspectsAsync(cancellationToken);
        var targets = all
            .Where(p => !p.PreviewPlaceholder)
            .Where(p => p.LastContactedAt is null)
            .Where(p => string.Equals(p.SuppressionStatus ?? "none", "none", StringComparison.OrdinalIgnoreCase))
            .Where(p => !CreatorAcquisitionScoring.IsVerifiedPublicEmail(p)
                        || string.IsNullOrWhiteSpace(p.ScoreBreakdownJson)
                        || p.PriorityScore <= 0)
            .OrderByDescending(p => p.UpdatedAt)
            .Take(Math.Clamp(limit, 1, 40))
            .ToList();

        var ok = 0;
        var failed = 0;
        var verified = 0;
        foreach (var p in targets)
        {
            try
            {
                var next = await InspectAndUpsertAsync(new AcqUpsertProspectRequest(
                    ChannelInput: string.IsNullOrWhiteSpace(p.Handle) ? p.ChannelUrl : p.Handle,
                    PrimaryNiche: string.IsNullOrWhiteSpace(p.PrimaryNiche) ? "cooking" : p.PrimaryNiche,
                    Campaign: string.IsNullOrWhiteSpace(p.Campaign) ? CreatorAcquisitionCampaigns.Cook001 : p.Campaign,
                    Language: p.Language,
                    OfficialWebsite: p.OfficialWebsite,
                    PublicBusinessEmail: p.PublicBusinessEmail,
                    ContactSourceUrl: p.ContactSourceUrl,
                    ContactType: string.IsNullOrWhiteSpace(p.ContactType) ? "none" : p.ContactType,
                    Notes: p.Notes
                ), cancellationToken);
                ok++;
                if (CreatorAcquisitionScoring.IsVerifiedPublicEmail(next)) verified++;
                if (CreatorAcquisitionScoring.IsVerifiedPublicEmail(next)
                    && string.IsNullOrWhiteSpace(next.Subject))
                {
                    await PrepareDraftAsync(next.ProspectId, cancellationToken);
                }
            }
            catch
            {
                failed++;
            }
        }

        return new { inspected = ok, failed, contactVerified = verified, considered = targets.Count };
    }

    /// <summary>
    /// Invalidate unsent outreach that still uses the legacy Max/Founder template,
    /// regenerate brand-led drafts, and return them to needs-approval (draft_ready / needs_review).
    /// Does not re-approve or re-queue already-sent emails. When includeAlreadyContacted is true,
    /// contacted prospects get brand copy regenerated for CRM preview / follow-up only.
    /// </summary>
    public async Task<object> MigrateBrandCopyAsync(CancellationToken cancellationToken, bool includeAlreadyContacted = false)
    {
        var all = await _store.ListProspectsAsync(cancellationToken);
        var candidates = all
            .Where(p => !p.PreviewPlaceholder)
            .Where(p =>
            {
                var status = (p.OutreachStatus ?? "").ToLowerInvariant();
                if (status is "customer" or "unsubscribed" or "bounced" or "complained" or "suppressed")
                    return false;
                if (!includeAlreadyContacted && p.LastContactedAt is not null)
                    return false;
                if (!includeAlreadyContacted
                    && status is "sent" or "delivered" or "clicked" or "replied" or "interested")
                    return false;

                var legacy = CreatorAcquisitionCopy.LooksLikeLegacyPersonalSender(p.Subject, p.Body)
                    || !string.Equals(p.TemplateVersion, CreatorAcquisitionCopy.TemplateVersion, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status, "needs_review", StringComparison.OrdinalIgnoreCase);
                if (!legacy && string.IsNullOrWhiteSpace(p.TemplateVersion)
                    && (!string.IsNullOrWhiteSpace(p.Body) || !string.IsNullOrWhiteSpace(p.ApprovalId)))
                    legacy = true;
                return legacy;
            })
            .ToList();

        var regenerated = new List<object>();
        foreach (var p in candidates)
        {
            var wasApproved = !string.IsNullOrWhiteSpace(p.ApprovalId)
                || string.Equals(p.OutreachStatus, "approved", StringComparison.OrdinalIgnoreCase);
            var alreadyContacted = p.LastContactedAt is not null;
            var priorStatus = p.OutreachStatus;

            var cleared = p with
            {
                ApprovalId = null,
                ContentHash = null,
                ApprovedBy = null,
                ApprovedAt = null,
                OutreachStatus = alreadyContacted ? (priorStatus ?? "sent") : "draft_ready",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _store.UpsertProspectAsync(cleared, cancellationToken);

            var drafted = await PrepareDraftAsync(p.ProspectId, cancellationToken);
            var next = drafted.Prospect ?? cleared;

            if (alreadyContacted)
            {
                // Keep funnel status; never put contacted creators back into approved send queue.
                var keepStatus = priorStatus is "approved" ? "sent" : (priorStatus ?? "sent");
                if (string.Equals(next.OutreachStatus, "needs_review", StringComparison.OrdinalIgnoreCase))
                    keepStatus = "needs_review";
                else if (string.Equals(next.OutreachStatus, "draft_ready", StringComparison.OrdinalIgnoreCase)
                         && keepStatus is "sent" or "delivered" or "clicked" or "replied" or "interested" or "approved")
                    keepStatus = keepStatus == "approved" ? "sent" : keepStatus;

                next = next with
                {
                    ApprovalId = null,
                    ApprovedBy = null,
                    ApprovedAt = null,
                    OutreachStatus = keepStatus,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                await _store.UpsertProspectAsync(next, cancellationToken);
            }

            regenerated.Add(new
            {
                prospectId = next.ProspectId,
                channelName = next.ChannelName,
                wasApproved,
                alreadyContacted,
                outreachStatus = next.OutreachStatus,
                templateVersion = next.TemplateVersion,
                subject = next.Subject,
                findingType = next.FindingType,
                hadLegacyCopy = CreatorAcquisitionCopy.LooksLikeLegacyPersonalSender(p.Subject, p.Body)
            });
        }

        return new
        {
            considered = candidates.Count,
            regenerated = regenerated.Count,
            items = regenerated
        };
    }

    private static string GuessLanguage(string title, IReadOnlyList<(DateTimeOffset publishedAt, string title, string description)> videos)
    {
        var blob = title + " " + string.Join(' ', videos.Select(v => v.title + " " + v.description));
        if (blob.Any(c => c is >= '\u0900' and <= '\u097F'))
            return "hi";
        if (blob.Any(c => c is >= '\u0400' and <= '\u04FF'))
            return blob.Contains('і') || blob.Contains('ї') || blob.Contains('є') ? "uk" : "ru";
        return "en";
    }

    private static bool IsNetworkName(string title)
    {
        var t = title.ToLowerInvariant();
        return t.Contains("records") || t.Contains("network") || t.Contains("tv ") || t.Contains("official vevo");
    }

    private static bool IsChildren(string title, IReadOnlyList<string> findings)
    {
        var t = (title + " " + string.Join(' ', findings)).ToLowerInvariant();
        return t.Contains("nursery") || t.Contains("cocomelon") || t.Contains("kids songs") || t.Contains("for kids");
    }

    private static string TrimPreview(string preview)
    {
        var t = preview.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return t.Length <= 240 ? t : t[..237] + "…";
    }
}
