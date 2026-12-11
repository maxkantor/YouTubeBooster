using System.Globalization;

namespace YouTubeBoosterAi.Api;

public static class OutreachPolicy
{
    public const int DefaultDailyLimit = 10;
    public const int DefaultMaxLimit = 30;
    /// <summary>Hard ceiling for campaign-configured daily volume. Ramp for COOK-001 still uses DefaultMaxLimit unless a campaign override is saved.</summary>
    public const int ConfiguredMaxDailyLimit = 500;
    public const int DefaultMaxFollowUps = 2;
    public const int DefaultCooldownDays = 14;
    public const int MinSendsForRate = 30;
    /// <summary>Enforcement measurement window for bounce/complaint/unsubscribe rates (days).</summary>
    public const int EnforcementWindowDays = 30;
    /// <summary>Controlled recovery daily caps by step (1-based): 2 -> 5 -> 10.</summary>
    public static readonly int[] ControlledRecoveryCaps = [2, 5, 10];
    /// <summary>Minimum observation window (hours) per controlled recovery step before advancing.</summary>
    public const int ControlledRecoveryStepObservationHours = 72;
    public const int SendingDaysBeforeRamp = 3;
    public const int EvalMinSends = 100;
    public const int EvalMinDays = 14;
    public const double BounceStop = 0.03;
    public const double ComplaintStop = 0.001;
    public const double UnsubscribeStop = 0.02;

    public static readonly int[] Stages = [10, 20, 30];

    /// <summary>Rate reasons that set ComplaintPause and block automatic SES until owner clears.</summary>
    public static bool IsDeliverabilitySafetyReason(string? reason) =>
        reason is "bounce_rate" or "complaint_rate" or "unsubscribe_rate";

    public static int ClampDailyLimit(int requested, int maxLimit = DefaultMaxLimit)
    {
        var max = Math.Clamp(maxLimit, Stages[0], DefaultMaxLimit);
        return Math.Clamp(requested, 1, max);
    }

    /// <summary>Campaign daily limit: 1–500. Does not auto-ramp.</summary>
    public static int ClampConfiguredDailyLimit(int requested, int maxLimit = ConfiguredMaxDailyLimit)
    {
        var max = Math.Clamp(maxLimit, 1, ConfiguredMaxDailyLimit);
        return Math.Clamp(requested, 1, max);
    }

    public static int ParseInt(string? raw, int fallback)
    {
        if (int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n;
        return fallback;
    }

    public static bool ParseBool(string? raw, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return raw.Trim() is "1" or "true" or "TRUE" or "yes" or "on";
    }

    public static int ResolveDailyLimit(string? envDaily, string? cfgDaily, string? ssmDaily, int maxLimit)
    {
        var raw = FirstNonEmpty(envDaily, cfgDaily, ssmDaily);
        return ClampDailyLimit(ParseInt(raw, DefaultDailyLimit), maxLimit);
    }

    public static int ResolveMaxLimit(string? envMax, string? cfgMax, string? ssmMax) =>
        Math.Clamp(ParseInt(FirstNonEmpty(envMax, cfgMax, ssmMax), DefaultMaxLimit), Stages[0], DefaultMaxLimit);

    public static AcqDeliveryHealth HealthFromCounts(int sent, int bounced, int complaints, int unsubscribes)
    {
        var enough = sent >= MinSendsForRate;
        double? Rate(int n) => enough && sent > 0 ? n / (double)sent : null;
        var bounce = Rate(bounced);
        var complaint = Rate(complaints);
        var unsub = Rate(unsubscribes);
        var unhealthy =
            (bounce is >= BounceStop)
            || (complaint is >= ComplaintStop)
            || (unsub is >= UnsubscribeStop);
        var reason = !enough
            ? "sample_too_small"
            : bounce >= BounceStop ? "bounce_rate"
            : complaint >= ComplaintStop ? "complaint_rate"
            : unsub >= UnsubscribeStop ? "unsubscribe_rate"
            : "ok";
        return new AcqDeliveryHealth(sent, bounced, complaints, unsubscribes, bounce, complaint, unsub, enough, unhealthy, reason);
    }

    /// <summary>
    /// Deliverability rates over distinct contacted recipient identities (normalized email).
    /// Default enforcement uses a rolling <see cref="EnforcementWindowDays"/>-day window.
    /// Pass <paramref name="windowDays"/> = null for lifetime historical rates (display only).
    /// Duplicate prospect rows for the same email count once. Worst suppression wins.
    /// Cohort attribution:
    /// - Contacted: LastContactedAt in window (or any time when lifetime).
    /// - Adverse: authoritative event time in window (DeliverabilityEventAt, else UpdatedAt when
    ///   suppressed, else LastContactedAt as lower bound). Missing event time ⇒ keep in window
    ///   (fail closed; never silently drop adverse events).
    /// Delayed adverse events still count in the numerator even if the contact aged out of the
    /// contact denominator. Suppressions are never cleared by window expiration.
    /// </summary>
    public static AcqDeliveryHealth HealthFromProspects(
        IEnumerable<AcqProspectRecord> prospects,
        DateTimeOffset? nowUtc = null,
        int? windowDays = EnforcementWindowDays)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        DateTimeOffset? cutoff = windowDays is int days && days > 0
            ? now.AddDays(-days)
            : null;

        var identities = AggregateIdentities(prospects);
        var contactedKeys = new HashSet<string>(StringComparer.Ordinal);
        var bouncedKeys = new HashSet<string>(StringComparer.Ordinal);
        var complaintKeys = new HashSet<string>(StringComparer.Ordinal);
        var unsubKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, row) in identities)
        {
            var contactedInWindow = cutoff is null
                || (row.ContactedAt is DateTimeOffset c && c >= cutoff);
            if (contactedInWindow && row.ContactedAt is not null)
                contactedKeys.Add(key);

            if (!IsAdverseSuppression(row.Status)) continue;
            var eventAt = row.AdverseEventAt;
            var adverseInWindow = cutoff is null
                || eventAt is null // incomplete attribution → keep in window
                || eventAt >= cutoff;
            if (!adverseInWindow) continue;

            switch (row.Status)
            {
                case "bounced": bouncedKeys.Add(key); break;
                case "complained": complaintKeys.Add(key); break;
                case "unsubscribed": unsubKeys.Add(key); break;
            }
        }

        return HealthFromCounts(contactedKeys.Count, bouncedKeys.Count, complaintKeys.Count, unsubKeys.Count);
    }

    /// <summary>Lifetime unique-recipient rates for Admin historical visibility. Not used for pause enforcement.</summary>
    public static AcqDeliveryHealth HealthFromProspectsLifetime(IEnumerable<AcqProspectRecord> prospects) =>
        HealthFromProspects(prospects, nowUtc: null, windowDays: null);

    /// <summary>
    /// Earliest UTC instant when rolling-window health is no longer unhealthy (rates clear or
    /// sample falls below <see cref="MinSendsForRate"/>). Not authorization to resume.
    /// </summary>
    public static DateTimeOffset? EarliestPotentialRecoveryUtc(
        IEnumerable<AcqProspectRecord> prospects,
        DateTimeOffset? nowUtc = null,
        int windowDays = EnforcementWindowDays)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var current = HealthFromProspects(prospects, now, windowDays);
        if (!current.Unhealthy) return now;

        var identities = AggregateIdentities(prospects);
        var candidateInstants = new SortedSet<DateTimeOffset>();
        foreach (var row in identities.Values)
        {
            if (!IsAdverseSuppression(row.Status)) continue;
            var eventAt = row.AdverseEventAt ?? row.ContactedAt;
            if (eventAt is null) continue; // cannot age out without a timestamp
            // Inclusive window keeps the event at eventAt+windowDays; first clear instant is just after.
            candidateInstants.Add(eventAt.Value.AddDays(windowDays).AddSeconds(1));
        }

        foreach (var instant in candidateInstants)
        {
            if (instant <= now) continue;
            var at = HealthFromProspects(prospects, instant, windowDays);
            if (!at.Unhealthy) return instant;
        }

        return null; // adverse events without timestamps can hold the pause indefinitely
    }

    internal static bool IsAdverseSuppression(string? status) =>
        status is "bounced" or "complained" or "unsubscribed";

    /// <summary>
    /// Authoritative adverse-event timestamp. Does not invent clocks: prefers
    /// DeliverabilityEventAt, then UpdatedAt, then LastContactedAt (lower bound).
    /// Null means attribution is incomplete — callers must not drop the event.
    /// </summary>
    public static DateTimeOffset? ResolveAdverseEventAt(AcqProspectRecord p)
    {
        if (!IsAdverseSuppression((p.SuppressionStatus ?? "none").Trim().ToLowerInvariant()))
            return null;
        if (p.DeliverabilityEventAt is DateTimeOffset explicitAt) return explicitAt;
        if (p.UpdatedAt != default) return p.UpdatedAt;
        return p.LastContactedAt;
    }

    internal static Dictionary<string, AcqIdentityDelivery> AggregateIdentities(
        IEnumerable<AcqProspectRecord> prospects)
    {
        var byIdentity = new Dictionary<string, AcqIdentityDelivery>(StringComparer.Ordinal);
        foreach (var p in prospects)
        {
            if (p.LastContactedAt is null && !IsAdverseSuppression((p.SuppressionStatus ?? "").Trim().ToLowerInvariant()))
                continue;
            var email = AcqSendGuard.NormalizeEmail(p.PublicBusinessEmail);
            var key = email.Length > 0 ? email : ("id:" + (p.ProspectId ?? "").Trim());
            if (key.Length == 0 || key == "id:") continue;
            var status = (p.SuppressionStatus ?? "none").Trim().ToLowerInvariant();
            var contactedAt = p.LastContactedAt;
            var adverseAt = ResolveAdverseEventAt(p);
            DateTimeOffset? explicitAdverseAt = IsAdverseSuppression(status) ? p.DeliverabilityEventAt : null;

            if (!byIdentity.TryGetValue(key, out var existing))
            {
                byIdentity[key] = new AcqIdentityDelivery(key, status, contactedAt, adverseAt, explicitAdverseAt);
                continue;
            }

            var nextStatus = WorseSuppression(existing.Status, status);
            var nextContact = MaxDate(existing.ContactedAt, contactedAt);
            DateTimeOffset? nextAdverse = existing.AdverseEventAt;
            DateTimeOffset? nextExplicit = existing.ExplicitAdverseEventAt;
            if (IsAdverseSuppression(status))
            {
                nextAdverse = MinDate(existing.AdverseEventAt, adverseAt) ?? adverseAt ?? existing.AdverseEventAt;
                nextExplicit = MinDate(existing.ExplicitAdverseEventAt, explicitAdverseAt) ?? explicitAdverseAt ?? existing.ExplicitAdverseEventAt;
            }
            byIdentity[key] = new AcqIdentityDelivery(key, nextStatus, nextContact, nextAdverse, nextExplicit);
        }

        return byIdentity;
    }

    /// <summary>
    /// Capture PII-free SHA-256 baseline of already-suppressed recipient identities at recovery authorization.
    /// Prevents pre-existing historical adverse records from repeatedly re-triggering recovery stops.
    /// </summary>
    public static Dictionary<string, string> CaptureBaselineAdverseStatuses(
        IEnumerable<AcqProspectRecord> prospects)
    {
        var baseline = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, row) in AggregateIdentities(prospects))
        {
            if (!IsAdverseSuppression(row.Status)) continue;
            baseline[AcqIds.Sha256Hex(key)] = row.Status;
        }
        return baseline;
    }

    static DateTimeOffset? MaxDate(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    static DateTimeOffset? MinDate(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    /// <summary>Single-outcome ranking so one identity cannot inflate multiple rate numerators.</summary>
    internal static string WorseSuppression(string a, string b)
    {
        static int Rank(string s) => s switch
        {
            "complained" => 3,
            "bounced" => 2,
            "unsubscribed" => 1,
            "suppressed" or "rejected" => 0,
            _ => -1
        };
        return Rank(b) > Rank(a) ? b : a;
    }

    public static AcqRampDecision DecideRamp(
        int currentStage,
        int sendingDaysAtStage,
        AcqDeliveryHealth health,
        bool rampEnabled,
        int maxLimit)
    {
        var stage = Stages.Contains(currentStage) ? currentStage : Stages[0];
        if (!rampEnabled)
            return new AcqRampDecision(stage, stage, false, "ramp_disabled");
        if (stage >= Math.Min(Stages[^1], maxLimit))
            return new AcqRampDecision(stage, stage, false, "at_max_stage");
        if (!health.EnoughSample)
            return new AcqRampDecision(stage, stage, false, "sample_too_small");
        if (health.Unhealthy)
            return new AcqRampDecision(stage, stage, false, health.Reason);
        if (sendingDaysAtStage < SendingDaysBeforeRamp)
            return new AcqRampDecision(stage, stage, false, "need_3_sending_days");
        var next = Stages.First(s => s > stage);
        next = Math.Min(next, maxLimit);
        return new AcqRampDecision(stage, next, next > stage, "healthy_ramp");
    }

    public static bool InCooldown(DateTimeOffset? lastContacted, DateTimeOffset nowUtc, int cooldownDays)
    {
        if (lastContacted is null) return false;
        var days = cooldownDays <= 0 ? 36500 : cooldownDays;
        return (nowUtc - lastContacted.Value).TotalDays < days;
    }

    /// <summary>
    /// Maps internal gate/SES reason strings to stable report codes.
    /// </summary>
    public static string NormalizeSkipReason(string? raw)
    {
        var r = (raw ?? "").Trim().ToLowerInvariant();
        if (r.StartsWith("ses:", StringComparison.Ordinal))
            return r.Contains("reject", StringComparison.Ordinal) ? "SES_REJECTED" : "SES_ERROR";
        return r switch
        {
            "cooldown" => "COOLDOWN",
            "already_contacted" => "ALREADY_CONTACTED",
            "already_processing" => "ALREADY_CONTACTED",
            "already_sent_follow_up" => "ALREADY_CONTACTED",
            "idempotency" => "ALREADY_CONTACTED",
            "idempotency_claimed" => "IDEMPOTENCY_CLAIMED",
            "reconciled_prior_contact" => "RECONCILED_PRIOR_CONTACT",
            "replied" => "REPLIED",
            "converted" => "CONVERTED",
            "global_suppression_unsubscribed" => "GLOBAL_SUPPRESSION_UNSUBSCRIBED",
            "global_suppression_bounced" => "GLOBAL_SUPPRESSION_BOUNCED",
            "global_suppression_complaint" => "GLOBAL_SUPPRESSION_COMPLAINT",
            "global_suppression_manual_suppression" => "GLOBAL_SUPPRESSION_MANUAL_SUPPRESSION",
            "global_suppression_invalid_address" => "GLOBAL_SUPPRESSION_INVALID_ADDRESS",
            "public_email_unverified" => "INVALID_EMAIL",
            "invalid_or_spamtrap" => "INVALID_EMAIL",
            "suppressed" => "SUPPRESSED",
            "unsubscribed" => "SUPPRESSED",
            "hard_bounce" => "SUPPRESSED",
            "existing_customer" => "SUPPRESSED",
            "not_approved" => "MANUAL_APPROVAL_REQUIRED",
            "manual_approval_required" => "MANUAL_APPROVAL_REQUIRED",
            "approval_expired" => "MANUAL_APPROVAL_REQUIRED",
            "approval_cap" => "MANUAL_APPROVAL_REQUIRED",
            "approval_invalidated" => "MANUAL_APPROVAL_REQUIRED",
            "daily_limit_reached" => "DAILY_LIMIT_REACHED",
            "recovery_daily_cap_reached" => "DAILY_LIMIT_REACHED",
            "dry_run" => "DRY_RUN",
            "campaign_disabled" => "CAMPAIGN_DISABLED",
            "no_public_email_found" => "NO_PUBLIC_EMAIL_FOUND",
            "discovery_pending" => "DISCOVERY_PENDING",
            "discovery_backoff" => "DISCOVERY_BACKOFF",
            "needs_human_review" => "NEEDS_HUMAN_REVIEW",
            "duplicate_channel" => "DUPLICATE_CHANNEL",
            "duplicate_email" => "DUPLICATE_EMAIL",
            "ses_quota" or "ses_quota_reached" => "SES_QUOTA_REACHED",
            "safety_paused" or "complaint_pause" => "SAFETY_PAUSED",
            "bounce_rate" => "SAFETY_PAUSED_BOUNCE",
            "complaint_rate" => "SAFETY_PAUSED_COMPLAINT",
            "unsubscribe_rate" => "SAFETY_PAUSED_UNSUBSCRIBE",
            "tick_budget" => "EXECUTION_BUDGET",
            "strategic_manual_only" => "STRATEGIC_MANUAL",
            "china_not_a_priority" => "NOT_QUALIFIED",
            "marketing_sending_disabled" => "MISSING_CONFIG",
            "postal_address_missing" => "MISSING_CONFIG",
            "from_email_unconfigured" => "MISSING_CONFIG",
            "unsubscribe_signing_missing" => "MISSING_CONFIG",
            "weekend_eastern" => "MISSING_CONFIG",
            "score_below_70" => "NOT_QUALIFIED",
            "stale_upload" => "NOT_QUALIFIED",
            "weak_personalization" or "insufficient_personalization" => "INSUFFICIENT_PERSONALIZATION",
            "unsupported_private_claim" => "UNSUPPORTED_CLAIM",
            "audit_token_missing" or "audit_not_generated" => "INSUFFICIENT_PERSONALIZATION",
            "subscriber_out_of_band" => "NOT_QUALIFIED",
            "inspection_incomplete" => "NOT_QUALIFIED",
            "preview_placeholder" => "NOT_QUALIFIED",
            "draft_incomplete" => "NOT_QUALIFIED",
            "content_hash_changed" => "NOT_QUALIFIED",
            "pii_in_tags" => "NOT_QUALIFIED",
            "legacy_personal_template" => "NOT_QUALIFIED",
            _ when r.StartsWith("health_stop", StringComparison.Ordinal) => ClassifyHealthStop(r),
            _ when r.StartsWith("health_advisory", StringComparison.Ordinal) => ClassifyHealthAdvisory(r),
            _ when r.StartsWith("global_suppression", StringComparison.Ordinal) => r.ToUpperInvariant(),
            _ when string.IsNullOrEmpty(r) => "NOT_QUALIFIED",
            _ => "NOT_QUALIFIED"
        };
    }

    public static int ControlledRecoveryDailyCap(int step)
    {
        var idx = Math.Clamp(step - 1, 0, ControlledRecoveryCaps.Length - 1);
        return ControlledRecoveryCaps[idx];
    }

    /// <summary>
    /// During controlled recovery, monitor individual adverse events even when sample &lt; MinSendsForRate.
    /// Any genuine new complaint, hard bounce, or unsubscribe at or after AuthorizedAt stops the ramp immediately.
    /// Pre-existing historical adverse identities (already suppressed before AuthorizedAt, or aged out with
    /// non-deliverability UpdatedAt touches) do NOT re-terminate an authorized recovery.
    /// </summary>
    public static string? FindNewRecoveryAdverseEvent(
        IEnumerable<AcqProspectRecord> prospects,
        DateTimeOffset authorizedAtUtc,
        IReadOnlyDictionary<string, string>? baselineAdverseStatuses = null)
    {
        var hasBounce = false;
        var hasUnsub = false;
        foreach (var (key, row) in AggregateIdentities(prospects))
        {
            if (!IsAdverseSuppression(row.Status)) continue;

            // Check if this identity was already adversely suppressed at/above this severity before authorization.
            var hashedKey = AcqIds.Sha256Hex(key);
            string? baselineStatus = null;
            if (baselineAdverseStatuses is not null
                && !baselineAdverseStatuses.TryGetValue(hashedKey, out baselineStatus))
            {
                baselineAdverseStatuses.TryGetValue(key, out baselineStatus);
            }

            var wasBaselineAtSameOrHigher =
                !string.IsNullOrWhiteSpace(baselineStatus)
                && string.Equals(WorseSuppression(baselineStatus, row.Status), baselineStatus, StringComparison.Ordinal);

            if (wasBaselineAtSameOrHigher
                && (row.ContactedAt is null || row.ContactedAt.Value < authorizedAtUtc)
                && (row.ExplicitAdverseEventAt is null || row.ExplicitAdverseEventAt.Value < authorizedAtUtc))
            {
                continue;
            }

            bool isNewAdverse;
            if (row.ExplicitAdverseEventAt is DateTimeOffset explicitAt)
            {
                // Authoritative DeliverabilityEventAt recorded on bounce/complaint/unsubscribe.
                isNewAdverse = explicitAt >= authorizedAtUtc;
            }
            else if (row.ContactedAt is DateTimeOffset contactedAt && contactedAt >= authorizedAtUtc)
            {
                // Contacted during recovery and now adversely suppressed -> always halt.
                isNewAdverse = true;
            }
            else if (row.AdverseEventAt is DateTimeOffset fallbackAt && fallbackAt >= authorizedAtUtc)
            {
                // Legacy row without explicit DeliverabilityEventAt: guard against CRM metadata
                // touches (inspect/draft/rescore) bumping UpdatedAt on >30d-old historical contacts.
                var ancientPreRecoveryContact =
                    row.ContactedAt is DateTimeOffset c
                    && c < authorizedAtUtc.AddDays(-EnforcementWindowDays);
                isNewAdverse = !ancientPreRecoveryContact;
            }
            else
            {
                isNewAdverse = false;
            }

            if (!isNewAdverse) continue;
            if (row.Status == "complained") return "complaint_rate";
            if (row.Status == "bounced") hasBounce = true;
            if (row.Status == "unsubscribed") hasUnsub = true;
        }
        if (hasBounce) return "bounce_rate";
        if (hasUnsub) return "unsubscribe_rate";
        return null;
    }

    /// <summary>
    /// Requires actual delivery/engagement confirmation since step start; missing delivery
    /// feedback ("sent" only) is never treated as successful delivery.
    /// </summary>
    public static bool HasConfirmedDeliverySince(
        IEnumerable<AcqProspectRecord> prospects,
        DateTimeOffset sinceUtc)
    {
        foreach (var p in prospects)
        {
            if (p.LastContactedAt is null || p.LastContactedAt.Value < sinceUtc) continue;
            if (!string.Equals(p.SuppressionStatus ?? "none", "none", StringComparison.OrdinalIgnoreCase)) continue;
            var status = (p.OutreachStatus ?? "").Trim().ToLowerInvariant();
            if (status is "delivered" or "clicked" or "replied" or "interested" or "audit_started"
                or "audit_completed" or "pricing_viewed" or "checkout_started" or "customer")
                return true;
        }
        return false;
    }

    public static (AcqControlledRecoveryState Next, bool ExitedToNormal, string? StoppedBy) EvaluateControlledRecovery(
        AcqControlledRecoveryState current,
        IEnumerable<AcqProspectRecord> prospects,
        AcqDeliveryHealth rolling,
        DateTimeOffset nowUtc)
    {
        if (!current.Active) return (current, false, null);

        var newAdverse = FindNewRecoveryAdverseEvent(prospects, current.AuthorizedAt, current.BaselineAdverseStatuses);
        if (newAdverse is not null || rolling.Unhealthy)
        {
            var reason = newAdverse ?? rolling.Reason;
            return (current with { Active = false, StopReason = reason, StoppedAt = nowUtc }, false, reason);
        }

        if (rolling.EnoughSample && !rolling.Unhealthy)
        {
            return (
                current with { Active = false, LastAdvancedAt = nowUtc, StopReason = "graduated_to_normal" },
                true,
                null);
        }

        if (current.Step < ControlledRecoveryCaps.Length
            && (nowUtc - current.StepStartedAt).TotalHours >= ControlledRecoveryStepObservationHours
            && HasConfirmedDeliverySince(prospects, current.StepStartedAt))
        {
            return (
                current with
                {
                    Step = current.Step + 1,
                    StepStartedAt = nowUtc,
                    LastAdvancedAt = nowUtc
                },
                false,
                null);
        }

        return (current, false, null);
    }

    internal static string ClassifyHealthStop(string r)
    {
        if (r.Contains("complaint_pause", StringComparison.Ordinal) || r.Contains("latched", StringComparison.Ordinal))
            return "SAFETY_PAUSED";
        if (r.Contains("bounce", StringComparison.Ordinal)) return "SAFETY_PAUSED_BOUNCE";
        if (r.Contains("complaint", StringComparison.Ordinal)) return "SAFETY_PAUSED_COMPLAINT";
        if (r.Contains("unsubscribe", StringComparison.Ordinal)) return "SAFETY_PAUSED_UNSUBSCRIBE";
        return "SAFETY_PAUSED";
    }

    internal static string ClassifyHealthAdvisory(string r)
    {
        if (r.Contains("unsubscribe", StringComparison.Ordinal)) return "SAFETY_ADVISORY_UNSUBSCRIBE";
        if (r.Contains("bounce", StringComparison.Ordinal)) return "SAFETY_ADVISORY_BOUNCE";
        if (r.Contains("complaint", StringComparison.Ordinal)) return "SAFETY_ADVISORY_COMPLAINT";
        return "SAFETY_ADVISORY";
    }

    public static Dictionary<string, int> AggregateSkipReasons(IEnumerable<string> reasons)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in reasons)
        {
            var raw = line ?? "";
            // Prefer full-line classification so health_stop / health_advisory are not
            // sliced to a bare rate token and conflated with each other.
            if (raw.Contains("health_stop", StringComparison.OrdinalIgnoreCase))
            {
                var code = ClassifyHealthStop(raw.Trim().ToLowerInvariant());
                counts[code] = counts.GetValueOrDefault(code) + 1;
                continue;
            }
            if (raw.Contains("health_advisory", StringComparison.OrdinalIgnoreCase))
            {
                var code = ClassifyHealthAdvisory(raw.Trim().ToLowerInvariant());
                counts[code] = counts.GetValueOrDefault(code) + 1;
                continue;
            }
            var colon = raw.LastIndexOf(':');
            var codePart = colon >= 0 ? raw[(colon + 1)..] : raw;
            // prospectId:ses:message → keep ses:message
            if (colon >= 0 && raw.Contains(":ses:", StringComparison.OrdinalIgnoreCase))
            {
                var sesIdx = raw.IndexOf(":ses:", StringComparison.OrdinalIgnoreCase);
                codePart = raw[(sesIdx + 1)..];
            }
            var mapped = NormalizeSkipReason(codePart);
            counts[mapped] = counts.GetValueOrDefault(mapped) + 1;
        }
        return counts;
    }

    public static bool IsSpamTrapOrInvalid(string? email)
    {
        if (!EmailAddressHelpers.LooksLikeEmail(email)) return true;
        var e = email!.Trim().ToLowerInvariant();
        var at = e.IndexOf('@');
        var local = at > 0 ? e[..at] : e;
        var host = at > 0 ? e[(at + 1)..] : "";
        if (local is "noreply" or "no-reply" or "donotreply" or "do-not-reply" or "mailer-daemon"
            or "abuse" or "postmaster" or "spam")
            return true;
        if (host.Contains("mailinator") || host.Contains("guerrillamail") || host.Contains("tempmail")
            || host is "example.com" or "example.org" or "test")
            return true;
        return false;
    }

    public static string AssignVariant(string prospectId)
    {
        var hex = AcqIds.Sha256Hex(prospectId ?? "");
        var n = Convert.ToInt32(hex[..2], 16);
        return n < 128 ? "A" : "B";
    }

    public static string PersistVariant(string? existing, string prospectId) =>
        existing is "A" or "B" ? existing : AssignVariant(prospectId);

    public static string BuildTrackedUrl(
        string site,
        string opaqueToken,
        string prospectId,
        string variant,
        string runYmd,
        string segment = "cooking")
    {
        var root = (site ?? "https://youtubeboosterai.com").TrimEnd('/');
        var token = string.IsNullOrWhiteSpace(opaqueToken) ? "x" : opaqueToken;
        return $"{root}/api/public/acq/go/{Uri.EscapeDataString(token)}"
            + $"?utm_source=outreach&utm_medium=email&utm_campaign=COOK-001"
            + $"&utm_content={Uri.EscapeDataString(variant)}"
            + $"&utm_id={Uri.EscapeDataString(runYmd)}"
            + $"&yb_oid={Uri.EscapeDataString(token)}"
            + $"&exp=004&seg={Uri.EscapeDataString(segment)}";
    }

    public static string? ConversionRate(int numerator, int denominator)
    {
        if (denominator <= 0) return null;
        return (100.0 * numerator / denominator).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    public static string RateOrNa(int numerator, int denominator) =>
        ConversionRate(numerator, denominator) ?? "N/A";

    public static string RevenuePer100(double revenueUsd, int sent)
    {
        if (sent <= 0) return "N/A";
        return "$" + (revenueUsd * 100.0 / sent).ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static string EvaluateOutreach(
        int qualifiedSends,
        int calendarDays,
        AcqDeliveryHealth health,
        int clicks,
        int auditStarts,
        int checkouts,
        int verifiedCustomers)
    {
        if (health.Unhealthy && health.EnoughSample) return "STOP";
        if (qualifiedSends < EvalMinSends && calendarDays < EvalMinDays) return "COLLECTING";
        if (verifiedCustomers > 0 || checkouts > 0) return "KEEP";
        if (clicks == 0 && auditStarts == 0 && qualifiedSends >= EvalMinSends) return "ITERATE";
        if (qualifiedSends >= EvalMinSends || calendarDays >= EvalMinDays) return "INCONCLUSIVE";
        return "COLLECTING";
    }

    /// <summary>
    /// Reconcile recipient-level counts vs message-level counts (initial + follow-ups + SES delivery events).
    /// </summary>
    public static AcqMessageCounters ComputeMessageCounters(
        IEnumerable<AcqProspectRecord> prospects,
        AcqSesLedgerCounts? ledger = null)
    {
        static bool IsDeliveredOrBeyond(string? s) =>
            (s ?? "").Trim().ToLowerInvariant() is
                "delivered" or "clicked" or "audit_started" or "audit_completed"
                or "pricing_viewed" or "checkout_started" or "customer";

        var contactedRows = 0;
        var deliveredRows = 0;
        var maxFollowUpByEmail = new Dictionary<string, int>(StringComparer.Ordinal);
        var deliveredEmails = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in prospects)
        {
            var email = AcqSendGuard.NormalizeEmail(p.PublicBusinessEmail);
            var key = email.Length > 0 ? email : ("id:" + (p.ProspectId ?? "").Trim());
            if (key.Length == 0 || key == "id:") continue;

            if (p.LastContactedAt is not null)
            {
                contactedRows++;
                var step = Math.Max(0, p.FollowUpStep);
                if (!maxFollowUpByEmail.TryGetValue(key, out var existing) || step > existing)
                    maxFollowUpByEmail[key] = step;
            }
            if (IsDeliveredOrBeyond(p.OutreachStatus))
            {
                deliveredRows++;
                deliveredEmails.Add(key);
            }
        }

        var uniqueContacted = maxFollowUpByEmail.Count;
        var uniqueDelivered = deliveredEmails.Count;
        var initialMessages = uniqueContacted;
        var followUpFromProspects = maxFollowUpByEmail.Values.Sum();
        var followUpFromLedger = (ledger?.FollowUp1IdempotencyClaims ?? 0) + (ledger?.FollowUp2IdempotencyClaims ?? 0);
        var followUpMessages = Math.Max(followUpFromProspects, followUpFromLedger);
        var indexedSes = ledger?.SesMessageRecords ?? 0;
        var totalSesAccepted = Math.Max(indexedSes, initialMessages + followUpMessages);
        var confirmedDeliveries = ledger?.ConfirmedDeliveryEvents ?? 0;

        return new AcqMessageCounters(
            UniqueContactedRecipients: uniqueContacted,
            ContactedProspectRows: contactedRows,
            InitialOutreachMessages: initialMessages,
            FollowUpMessages: followUpMessages,
            TotalSesAcceptedMessages: totalSesAccepted,
            IndexedSesMessageRecords: indexedSes,
            ConfirmedDeliveryEvents: confirmedDeliveries,
            UniqueDeliveredRecipients: uniqueDelivered,
            DeliveredProspectRows: deliveredRows,
            ConfirmedBounceEvents: ledger?.ConfirmedBounceEvents ?? 0,
            ConfirmedComplaintEvents: ledger?.ConfirmedComplaintEvents ?? 0);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

public sealed record AcqDeliveryHealth(
    int Sent,
    int Bounced,
    int Complaints,
    int Unsubscribes,
    double? BounceRate,
    double? ComplaintRate,
    double? UnsubscribeRate,
    bool EnoughSample,
    bool Unhealthy,
    string Reason);

/// <summary>Deduped recipient identity used for rolling/lifetime deliverability math.</summary>
public sealed record AcqIdentityDelivery(
    string Key,
    string Status,
    DateTimeOffset? ContactedAt,
    DateTimeOffset? AdverseEventAt,
    DateTimeOffset? ExplicitAdverseEventAt = null);

public sealed record AcqSesLedgerCounts(
    int SesMessageRecords,
    int ConfirmedDeliveryEvents,
    int ConfirmedBounceEvents,
    int ConfirmedComplaintEvents,
    int InitialIdempotencyClaims = 0,
    int FollowUp1IdempotencyClaims = 0,
    int FollowUp2IdempotencyClaims = 0);

public sealed record AcqMessageCounters(
    int UniqueContactedRecipients,
    int ContactedProspectRows,
    int InitialOutreachMessages,
    int FollowUpMessages,
    int TotalSesAcceptedMessages,
    int IndexedSesMessageRecords,
    int ConfirmedDeliveryEvents,
    int UniqueDeliveredRecipients,
    int DeliveredProspectRows,
    int ConfirmedBounceEvents = 0,
    int ConfirmedComplaintEvents = 0);

public sealed record AcqRampDecision(int CurrentStage, int NextStage, bool Advance, string Reason);

public sealed record AcqControlledRecoveryState(
    bool Active,
    int Step,
    DateTimeOffset AuthorizedAt,
    string AuthorizedBy,
    DateTimeOffset StepStartedAt,
    DateTimeOffset? LastAdvancedAt = null,
    string? StopReason = null,
    DateTimeOffset? StoppedAt = null,
    IReadOnlyDictionary<string, string>? BaselineAdverseStatuses = null
);

public sealed record AcqRampPersist(
    int Stage,
    int SendingDaysAtStage,
    string? LastSendYmdEt,
    string? BlockReason);

/// <summary>
/// Authoritative unique-recipient deliverability snapshot for Admin recovery UI.
/// Enforcement rates use rolling <see cref="OutreachPolicy.EnforcementWindowDays"/>-day
/// <see cref="OutreachPolicy.HealthFromProspects"/>; lifetime fields are historical only.
/// </summary>
public sealed record AcqDeliverabilitySnapshot(
    string Campaign,
    DateTimeOffset EvaluatedAt,
    int UniqueContacted,
    int UniqueBounced,
    int UniqueComplaints,
    int UniqueUnsubscribed,
    double? BounceRate,
    double? ComplaintRate,
    double? UnsubscribeRate,
    bool EnoughSample,
    bool Unhealthy,
    string Reason,
    bool ComplaintPause,
    string? RampBlockReason,
    DateTimeOffset? PauseStartedAt,
    string AcquisitionStatus,
    bool ResumeEligible,
    string? ResumeBlocker,
    double BounceStop = OutreachPolicy.BounceStop,
    double ComplaintStop = OutreachPolicy.ComplaintStop,
    double UnsubscribeStop = OutreachPolicy.UnsubscribeStop,
    int MinSendsForRate = OutreachPolicy.MinSendsForRate,
    int EnforcementWindowDays = OutreachPolicy.EnforcementWindowDays,
    int LifetimeUniqueContacted = 0,
    int LifetimeUniqueBounced = 0,
    int LifetimeUniqueComplaints = 0,
    int LifetimeUniqueUnsubscribed = 0,
    double? LifetimeBounceRate = null,
    double? LifetimeComplaintRate = null,
    double? LifetimeUnsubscribeRate = null,
    DateTimeOffset? EarliestPotentialRecoveryAt = null,
    string? NextOwnerAction = null,
    int ReadyInventory = 0,
    int EffectiveDispatchCapacity = 0,
    bool ControlledRecoveryEligible = false,
    string MeasurementWindow = "rolling_30d",
    bool ControlledRecoveryActive = false,
    int? ControlledRecoveryStep = null,
    int? ControlledRecoveryDailyCap = null,
    DateTimeOffset? ControlledRecoveryAuthorizedAt = null,
    DateTimeOffset? ControlledRecoveryStepStartedAt = null
);

public static class AcqAcquisitionStatuses
{
    public const string SafetyPaused = "SAFETY_PAUSED";
    public const string OwnerPaused = "OWNER_PAUSED";
    public const string HealthyButNoInventory = "HEALTHY_BUT_NO_INVENTORY";
    public const string AwaitingApproval = "AWAITING_APPROVAL";
    public const string EligibleForOwnerAuthorizedResume = "ELIGIBLE_FOR_OWNER_AUTHORIZED_RESUME";
    public const string InsufficientSample = "INSUFFICIENT_SAMPLE";
    public const string EligibleForControlledRecovery = "ELIGIBLE_FOR_CONTROLLED_RECOVERY";
    public const string ControlledRecovery = "CONTROLLED_RECOVERY";
    public const string Healthy = "HEALTHY";
    public const string Active = "ACTIVE";
}
