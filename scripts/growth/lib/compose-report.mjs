/**
 * Executive growth email composer (HTML + plain text).
 * Uses canonical metrics — never scoreboard-from-top-events.
 */
import {
  buildCanonicalWindowMetrics,
  formatMetricValue,
  reconcileCanonicalWindows,
  sumEventsByName,
  topEventsForDisplay
} from './canonical-metrics.mjs';
import {
  EXP_OVERLAP_POLICY,
  classifyExperiment,
  nextFutureEvaluation,
  parseActiveExperiments
} from './experiment-report.mjs';
import {
  etDateParts,
  formatDateRangeEt,
  formatEtDateTime,
  formatLongDateEt,
  formatMonthDayYear,
  ga4DataThroughYmd
} from './time.mjs';
import { validateGrowthReportConsistency } from './report-consistency.mjs';

/** Normalize punctuation only. Do not strip Unicode from UTF-8 email bodies. */
function typographicNormalize(s) {
  return String(s ?? '')
    .replace(/[\u2010-\u2015\u2212]/g, '-')
    .replace(/[\u2018\u2019]/g, "'")
    .replace(/[\u201C\u201D]/g, '"')
    .replace(/[\u2026]/g, '...');
}

/** True when a deliverability safety pause is active (excludes non-safety daily-cap-reached). */
export function isDeliverabilitySafetyPaused(dist) {
  const d = dist || {};
  const pause = String(d.automaticPauseReason || '').trim();
  if (!pause) return false;
  if (/^(DAILY LIMIT REACHED|RECOVERY_DAILY_CAP_REACHED)$/i.test(pause)) return false;
  return true;
}

/** True only when automatic sending is permitted — not merely scheduled/configured. */
export function isAcquisitionRunning(dist) {
  const d = dist || {};
  return d.automaticSending === true && !isDeliverabilitySafetyPaused(d);
}

function escapeHtml(s) {
  return String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

/** Cohort conversion for site-wide GA4 (not COOK-001 CRM). COOK-001 uses CRM prospect status. */
export const COHORT_CONVERSION_UNAVAILABLE =
  'Site-wide GA4: Unavailable (raw audit_completed ÷ audit_started is not same-cohort). COOK-001 uses CRM prospect status via opaque yb_oid.';

export const AUDIT_LANDING_DEFINITION =
  'Audit landing sessions: GA4 sessions on EXP-002 SEO/compare form pages plus EXP-003 /youtube-channel-analyzer (pagePath). Not qualified audits and not unique users.';

function stripeBuckets(attr) {
  if (!attr) {
    return {
      attributedLivePayments: 'Unknown',
      verifiedExternalCustomers: '0',
      verifiedExternalRevenue: '$0.00',
      ownerSelfPayments: 'Unknown',
      unverifiedPayments: 'Unknown'
    };
  }
  return {
    attributedLivePayments: String(attr.attributedCandidatesBeforeBaseline ?? 'Unknown'),
    verifiedExternalCustomers: String(
      attr.verifiedUniquePayingCustomers ??
        attr.baselines?.YouTubeBooster?.verifiedExternalPayingCustomers ??
        0
    ),
    verifiedExternalRevenue: `$${Number(
      attr.verifiedNetLiveRevenueUsd ??
        attr.baselines?.YouTubeBooster?.verifiedNetLiveRevenueUsd ??
        0
    ).toFixed(2)}`,
    ownerSelfPayments: String(attr.excludedOwnerOrSmokePayments ?? 'Unknown'),
    unverifiedPayments: String(attr.unattributedLivePayments ?? 'Unknown')
  };
}

/**
 * Display windows must not include the incomplete report day.
 * Prefer snapshot.ga4DataThrough; otherwise clip window.end when it equals reportDateEt.
 */
export function resolveGa4Through(snapshot, windows, reportYmd) {
  const explicit = snapshot?.ga4DataThrough;
  if (explicit && /^\d{4}-\d{2}-\d{2}$/.test(explicit)) {
    return explicit;
  }
  const end = windows['30d']?.end || windows['7d']?.end || snapshot?.reportDateEt || null;
  if (!end) return null;
  if (reportYmd && end >= reportYmd) return ga4DataThroughYmd(reportYmd);
  return end;
}

function clipRange(start, end, through) {
  if (!start || !end) return { start, end, rangeLabel: 'missing' };
  const displayEnd = through && end > through ? through : end;
  return { start, end: displayEnd, rangeLabel: formatDateRangeEt(start, displayEnd) };
}

function cell(m) {
  return formatMetricValue(m);
}

function experimentCopy(ex, snapshot) {
  if (ex.id === 'EXP-002') {
    return {
      stage: 'Acquisition / SEO (main)',
      eligible: 'SEO + compare form pages (excludes analyzer URL)',
      primary: 'Page-isolated audit_started events: Unknown until path join verified',
      sample: 'low'
    };
  }
  if (ex.id === 'EXP-003') {
    return {
      stage: 'Acquisition / SEO (nested URL)',
      eligible: '/youtube-channel-analyzer only',
      primary: 'Analyzer sessions + audit_started events: Unknown until path join verified',
      sample: 'low'
    };
  }
  if (ex.id === 'EXP-001') {
    const act = snapshot?.windows?.['7d']?.crm?.paidToEntitledWithin24h;
    const primary =
      snapshot?.sources?.crm === 'ok'
        ? `Paid-to-entitled within 24h: ${act == null ? 'Unknown (missing entitlement timestamps)' : `${act} users (Admin CRM Dynamo)`}`
        : 'Paid-to-entitled within 24h: Unavailable - Admin CRM connection required';
    return {
      stage: 'Post-purchase activation',
      eligible: 'Post-checkout guests',
      primary,
      sample: '0 verified payments'
    };
  }
  if (ex.id === 'EXP-004') {
    const collecting = ex.collecting === true;
    return {
      stage: 'Founder outreach',
      eligible: collecting
        ? '/share + /sample-report; COOK-001 weekday SES (verified public emails, saved DailyLimit 100 max)'
        : '/share and /sample-report (distribution asset; not send approval)',
      primary: collecting
        ? 'Collecting named-recipient + COOK-001 weekday outreach (drafts are not distribution)'
        : 'Outreach paused pending named-recipient approval',
      sample: collecting ? 'See experiment log for send counts; attributed conversions still 0' : 'n/a'
    };
  }
  return {
    stage: typographicNormalize(ex.funnelStage || 'see log'),
    eligible: 'see log',
    primary: 'see log',
    sample: 'low'
  };
}

function exp004OverlapNote(classified) {
  const collecting = classified.some((e) => e.id === 'EXP-004' && e.collecting);
  return collecting
    ? 'EXP-004 is ACTIVE/COLLECTING. COOK-001 weekday sending uses the persisted DailyLimit of 100 (a maximum, not a required send count). Delivery health gates remain (bounce <3%, complaint <0.1%, unsub <2%).'
    : 'EXP-004 is awaiting owner approval and is not collecting outreach data.';
}

function emptyShip() {
  return {
    change: 'none this run',
    experiment: 'n/a',
    url: 'n/a',
    primaryMetric: 'n/a',
    attribution: 'n/a',
    commit: 'n/a',
    amplify: 'n/a',
    verification: 'n/a'
  };
}

export const DEFAULT_BLOCKING_APPROVAL =
  'Approve one exact distribution action: named recipient + exact subject/body (or owned social post, consented list, partner channel, or approved ad budget). Draft packages and deployed pages are not distribution.';

export function emptyDistribution() {
  return {
    executed: false,
    channel: 'none',
    audience: 'none',
    attributedVisits: 'Unknown',
    activations: 'Unknown',
    checkoutStarts: 'Unknown',
    newCustomersThisRun: 0,
    existingCustomers: 0,
    customersObservedInWindow: 0,
    experimentAttributedCustomers: 'Unknown',
    verifiedRevenue: '$0.00',
    requiredOwnerApproval: 'none',
    // Never default to BLOCKING — requires CRM needsApproval > 0 (see normalizeDistribution).
    blockingApproval: false,
    exactActionPrepared: 'none',
    outreachFunnel: {
      drafted: 0,
      approved: 0,
      sent: 0,
      delivered: 0,
      clicked: 0,
      converted: 0
    },
    pipeline: null,
    crmBoard: null,
    needsApproval: 0,
    crmActionRequired: false,
    crmActionMessage: 'No action required.',
    approvalsUrl: 'https://youtubeboosterai.com/admin/acquisition/approvals',
    crmSummaryOk: null,
    cohort: emptyCohort(),
    deliverability: emptyDeliverability()
  };
}

/** Format a pipeline metric: number when known, Unavailable only when CRM summary failed. */
export function pipelineMetric(value, crmOk) {
  if (value != null && Number.isFinite(Number(value))) return String(Number(value));
  if (crmOk === false) return 'Unavailable';
  if (crmOk === true) return '0';
  return 'Unavailable';
}

/**
 * Build CRM-reconciled acquisition text blocks (Admin Approvals is source of truth).
 */
export function formatCrmAcquisitionText(dist) {
  const d = dist || emptyDistribution();
  const board = d.crmBoard || {};
  const pipe = d.pipeline || {};
  const inv = d.inventory || {};
  const lastRun = d.lastRun || {};
  const funnel = d.outreachFunnel || emptyDistribution().outreachFunnel;
  const skips = d.skipReasonCounts || {};
  const nr = board.notReviewable || pipe.notReviewable || {};
  const needsApproval = Number(board.needsApproval ?? pipe.needsApproval ?? d.needsApproval ?? 0) || 0;
  const readyToSend = Number(
    inv.readyToSend ?? board.readyToSend ?? pipe.readyToSend ?? d.sendEligible ?? funnel.approved ?? 0
  ) || 0;
  const sentToday = Number(d.sentToday ?? d.sesAcceptedThisRun ?? 0) || 0;
  const dailyLimit = Number(pipe.dailyLimit ?? d.dailyLimit ?? d.deliverability?.dailyLimit ?? 100) || 100;
  const remaining = Number(pipe.dailyRemaining ?? d.dailyRemaining ?? Math.max(0, dailyLimit - sentToday));
  const sesRemaining = d.sesRemaining ?? d.sesQuota?.remaining ?? null;
  const pause = isDeliverabilitySafetyPaused(d) ? d.automaticPauseReason : '';
  const automatic = isAcquisitionRunning(d);
  const recoveryActive = d.controlledRecoveryActive === true && !pause;
  const recoveryCap = d.controlledRecoveryDailyCap ?? d.effectiveDailyCapacity ?? null;
  const deliveryTracking = d.deliveryTracking || (d.deliveryTelemetryAvailable ? 'TRACKED' : 'NOT_TRACKED');
  const delivered =
    deliveryTracking === 'NOT_TRACKED'
      ? 'NOT TRACKED'
      : String(funnel.delivered ?? 'NOT TRACKED');
  const clicks = d.clicks || {};
  const draftLifecycle = d.draftLifecycle || {};
  const discoveryBlockers = d.discoveryBlockers || lastRun.discoveryBlockers || {};
  const stopReason = lastRun.stopReason || d.finalStopReason || d.stopReason || 'n/a';
  const lines = [];

  lines.push('YOUTUBEBOOSTERAI — DAILY GROWTH');
  lines.push('===============================');
  lines.push(`Campaign: ${d.campaign || 'COOK-001'}`);
  lines.push(
    `Automatic: ${
      pause
        ? `PAUSED (${pause})`
        : recoveryActive
          ? `CONTROLLED_RECOVERY (step ${d.controlledRecoveryStep ?? 1}, max ${recoveryCap ?? 2}/day; configured ceiling ${dailyLimit})`
          : automatic
            ? 'RUNNING'
            : d.sendingMode === 'automatic'
              ? 'CONFIGURED (not running)'
              : 'OFF'
    }`
  );
  lines.push(
    `Owner action: ${automatic && !d.blockingApproval ? 'NONE' : d.requiredOwnerApproval || (pause ? 'Review deliverability pause' : 'see MAX ACTION')}`
  );
  lines.push('');
  lines.push('CUSTOMERS TODAY');
  lines.push(`NEW PAID: ${d.cohort?.verifiedCustomers ?? funnel.converted ?? 0}`);
  lines.push(`REVENUE: $${Number(d.cohort?.verifiedRevenue || 0).toFixed(2)}`);
  lines.push('');
  const ea = d.emailAcquisition || {};
  const gates = d.performanceGates || {};
  lines.push('EMAIL ACQUISITION');
  lines.push('-----------------');
  lines.push(`Discovered: ${ea.discovered ?? lastRun.discovered ?? lastRun.creatorsDiscovered ?? 0}`);
  lines.push(`Contact attempts: ${ea.contactAttempts ?? lastRun.contactDiscoveryAttempted ?? lastRun.emailsAttempted ?? 0}`);
  lines.push(`Public emails found: ${ea.publicEmailsFound ?? lastRun.emailsFound ?? lastRun.publicEmailsFound ?? 0}`);
  lines.push(`Qualified: ${ea.qualified ?? inv.qualified ?? 0}`);
  lines.push(`Drafted: ${ea.drafted ?? lastRun.draftsPrepared ?? 0}`);
  lines.push(`Eligible: ${ea.eligible ?? pipe.eligibleNow ?? d.sendEligible ?? 0}`);
  lines.push(`SES accepted: ${ea.sesAccepted ?? d.sesAcceptedThisRun ?? sentToday}`);
  lines.push(
    `Delivered: ${
      deliveryTracking === 'NOT_TRACKED'
        ? 'DELIVERY_UNKNOWN / NOT TRACKED'
        : String(ea.delivered ?? funnel.delivered ?? delivered)
    }`
  );
  lines.push(`Bounced: ${ea.bounced ?? funnel.bounced ?? 0}`);
  lines.push(`Complaints: ${ea.complaints ?? 0}`);
  lines.push(
    `Clicks today/7d/lifetime: ${clicks.today ?? 'NOT TRACKED'}/${clicks.last7Days ?? ea.clicks ?? 'NOT TRACKED'}/${clicks.lifetime ?? funnel.clicked ?? 0}`
  );
  lines.push(`Audit starts: ${ea.auditStarts ?? d.cohortFunnel?.auditStarts ?? 0}`);
  lines.push(`Audit completions: ${ea.auditCompletions ?? d.cohortFunnel?.auditCompletions ?? 0}`);
  lines.push(`Signups: ${ea.signups ?? d.cohortFunnel?.accountsCreated ?? 0}`);
  lines.push(`Checkout starts: ${ea.checkoutStarts ?? d.cohortFunnel?.checkoutStarts ?? 0}`);
  lines.push(`Verified customers: ${ea.verifiedCustomers ?? funnel.converted ?? 0}`);
  lines.push(`Revenue: $${Number(ea.revenue || d.cohort?.verifiedRevenue || 0).toFixed(2)}`);
  lines.push(`Delivery tracking: ${deliveryTracking}`);
  lines.push(`Stop reason: ${stopReason}`);
  if (Object.keys(discoveryBlockers).length) {
    lines.push(
      `Prospect blockers: ${Object.entries(discoveryBlockers)
        .sort((a, b) => b[1] - a[1])
        .slice(0, 8)
        .map(([k, v]) => `${k}=${v}`)
        .join(', ')}`
    );
  }
  lines.push('');
  lines.push('ACQUISITION TODAY (legacy detail)');
  lines.push(`Discovered: ${lastRun.discovered ?? lastRun.creatorsDiscovered ?? 0}`);
  lines.push(`Public emails found: ${lastRun.emailsFound ?? lastRun.publicEmailsFound ?? 0}`);
  lines.push(`Contact attempts: ${lastRun.contactDiscoveryAttempted ?? lastRun.emailsAttempted ?? 0}`);
  lines.push(`Qualified: ${inv.qualified ?? 0}`);
  lines.push(`Drafted (this run): ${lastRun.draftsPrepared ?? 0}`);
  lines.push(`SES attempted: ${d.sesAttemptedThisRun ?? lastRun.sesAttempted ?? 0}`);
  lines.push(`SES accepted: ${d.sesAcceptedThisRun ?? sentToday}`);
  lines.push(`Delivered: ${delivered}`);
  lines.push(`Delivery tracking: ${deliveryTracking}`);
  lines.push(`Clicked today: ${clicks.today ?? 'NOT TRACKED'}`);
  lines.push(`Clicked 7d: ${clicks.last7Days ?? 'NOT TRACKED'}`);
  lines.push(`Clicked lifetime: ${clicks.lifetime ?? funnel.clicked ?? 0}`);
  lines.push(`Audit started: ${d.cohortFunnel?.auditStarts ?? d.personalizationFunnel?.auditEngaged ?? 0}`);
  lines.push(`Audit completed: ${d.cohortFunnel?.auditCompletions ?? 0}`);
  lines.push(`Signup: ${d.cohortFunnel?.accountsCreated ?? 0}`);
  lines.push(`Checkout: ${d.cohortFunnel?.checkoutStarts ?? 0}`);
  lines.push(`Paid: ${d.cohortFunnel?.paid ?? funnel.converted ?? 0}`);
  lines.push(`Stop reason: ${stopReason}`);
  if (gates.technicalAutomation || gates.acquisitionPerformance) {
    lines.push('');
    lines.push('TECHNICAL vs ACQUISITION');
    lines.push(`Automation: ${gates.technicalAutomation || 'n/a'}`);
    lines.push(`Acquisition performance: ${gates.acquisitionPerformance || 'n/a'}`);
    if (gates.firstBrokenStage) lines.push(`First broken stage: ${gates.firstBrokenStage}`);
    if (Array.isArray(gates.flags) && gates.flags.length) lines.push(`Flags: ${gates.flags.join(', ')}`);
    if (gates.rates) {
      lines.push(`Delivered→Clicked: ${gates.rates.deliveredToClicked ?? 'N/A'}`);
      lines.push(`Clicked→Audit start: ${gates.rates.clickedToAuditStarted ?? 'N/A'}`);
      lines.push(`Delivered→Paid: ${gates.rates.deliveredToPaid ?? 'N/A'}`);
      lines.push(`Revenue/100 delivered: ${gates.rates.revenuePer100Delivered ?? 'N/A'}`);
    }
  }
  if (Object.keys(discoveryBlockers).length) {
    lines.push(
      `Discovery blockers: ${Object.entries(discoveryBlockers)
        .sort((a, b) => b[1] - a[1])
        .slice(0, 6)
        .map(([k, v]) => `${k}=${v}`)
        .join(', ')}`
    );
  }
  lines.push('');
  const totalCreators = inv.totalCreators ?? board.totalProspects ?? d.prospectsEvaluated ?? 0;
  const withEmail = inv.withPublicEmail ?? board.usableEmails ?? d.contactVerified ?? 0;
  const missingEmail = inv.missingEmail ?? board.needsEmail ?? Math.max(0, totalCreators - withEmail);
  const discoveryEligible = inv.discoveryEligible ?? board.discoveryEligible ?? 0;
  const backoff = inv.backoff ?? board.backoff ?? 0;
  const noPublic = inv.noPublicEmail ?? board.noPublicEmail ?? nr.noUsableEmail ?? 0;
  const followUpsDue = pipe.followUpsDue ?? d.followUpsDue ?? 0;
  const suppressed = pipe.blockedBySuppression ?? nr.suppressed ?? 0;
  lines.push('PIPELINE');
  lines.push(`Total prospects: ${totalCreators}`);
  lines.push(`Contactable: ${withEmail}`);
  lines.push(`Ready: ${readyToSend}`);
  lines.push(`Needs approval: ${needsApproval}`);
  lines.push(`Follow-ups due: ${followUpsDue}`);
  lines.push(`Cooldown: ${pipe.blockedByCooldown ?? nr.cooldown ?? 0}`);
  lines.push(`Suppressed: ${suppressed}`);
  lines.push(`Missing email: ${missingEmail}`);
  lines.push(`Discovery backoff: ${backoff}`);
  lines.push(`Discovery eligible now: ${discoveryEligible}`);
  lines.push(`No public email (exhausted): ${noPublic}`);
  lines.push(`Daily remaining: ${remaining} / ${dailyLimit}`);
  lines.push(`SES remaining: ${sesRemaining ?? 'Unavailable'}`);
  if (Object.keys(draftLifecycle).length) {
    lines.push('Draft lifecycle (reconciles draftsGenerated):');
    for (const [k, v] of Object.entries(draftLifecycle).sort((a, b) => b[1] - a[1])) {
      lines.push(`  ${k}: ${v}`);
    }
  } else {
    lines.push(`Drafts generated (obs+subject): ${funnel.drafted} — lifecycle UNAVAILABLE until API deploy`);
  }
  lines.push('');
  const autoEligible = inv.autoEligible ?? pipe.eligibleNow ?? d.sendEligible ?? readyToSend;
  const discoveryAttempts = lastRun.emailsAttempted ?? lastRun.processed ?? lastRun.contactDiscoveryAttempted ?? 0;
  const emailsFoundToday = lastRun.emailsFound ?? 0;
  lines.push('CONTACT DISCOVERY DETAIL');
  lines.push('------------------------');
  lines.push(`Attempts this run: ${discoveryAttempts}`);
  lines.push(`Public emails found: ${emailsFoundToday}`);
  lines.push(`Creators evaluated: ${d.prospectsEvaluated ?? totalCreators}`);
  lines.push(`Valid emails: ${withEmail}`);
  lines.push(`Qualified: ${inv.qualified ?? pipe.eligibleNow ?? d.sendEligible ?? readyToSend}`);
  lines.push(`Analyzed: ${inv.analyzed ?? d.personalizationFunnel?.analyzed ?? 0}`);
  lines.push(`Insufficient personalization: ${inv.insufficientPersonalization ?? d.personalizationFunnel?.insufficientPersonalization ?? skips.INSUFFICIENT_PERSONALIZATION ?? 0}`);
  lines.push(`Audits generated: ${inv.auditsGenerated ?? d.personalizationFunnel?.auditsGenerated ?? 0}`);
  lines.push(`Auto-eligible: ${autoEligible}`);
  lines.push(`Needs approval: ${needsApproval}`);
  lines.push(`Ready to send: ${readyToSend}`);
  lines.push('');
  const pf = d.personalizationFunnel || {};
  lines.push('PERSONALIZED AUDIT FUNNEL (CRM)');
  lines.push('--------------------------------');
  lines.push(`Discovered: ${pf.discovered ?? totalCreators}`);
  lines.push(`Contact verified: ${pf.contactVerified ?? withEmail}`);
  lines.push(`Analyzed: ${pf.analyzed ?? inv.analyzed ?? 0}`);
  lines.push(`Qualified: ${pf.qualified ?? inv.qualified ?? 0}`);
  lines.push(`Insufficient personalization: ${pf.insufficientPersonalization ?? inv.insufficientPersonalization ?? 0}`);
  lines.push(`Audits generated: ${pf.auditsGenerated ?? inv.auditsGenerated ?? 0}`);
  lines.push(`Emails sent: ${pf.emailsSent ?? sentToday}`);
  lines.push(`Clicks: ${pf.clicked ?? funnel.clicked ?? 0}`);
  lines.push(`Audit views: ${pf.auditViews ?? 0}`);
  lines.push(`Audit engaged: ${pf.auditEngaged ?? 0}`);
  lines.push(`Signups: ${pf.signups ?? d.cohort?.signups ?? 0}`);
  lines.push(`Checkout starts: ${pf.checkoutStarts ?? d.cohort?.checkoutStarts ?? 0}`);
  lines.push(`Paid: ${pf.paid ?? d.cohort?.verifiedCustomers ?? 0}`);
  lines.push('');
  const topOpp = Array.isArray(d.topOpportunities) ? d.topOpportunities : [];
  if (topOpp.length) {
    lines.push('TOP DETECTED OPPORTUNITIES');
    lines.push('-------------------------');
    for (const row of topOpp.slice(0, 8)) {
      lines.push(`  ${row.type || row.Type}: ${row.count ?? row.Count ?? 0}`);
    }
    lines.push('');
  }
  const stopReasonResolved =
    d.lastRun?.stopReason ||
    d.lastRun?.StopReason ||
    stopReason ||
    d.automaticPauseReason ||
    (remaining <= 0 ? 'DAILY_LIMIT_REACHED' : null) ||
    'n/a';
  lines.push(`AUTOMATION STOP REASON: ${stopReasonResolved}`);
  lines.push('');
  lines.push('SENDABILITY');
  lines.push('-----------');
  lines.push(`Auto eligible: ${autoEligible}`);
  lines.push(`Manual review: ${needsApproval}`);
  lines.push(`Ready to send: ${readyToSend}`);
  lines.push('');
  lines.push('APPLICATION GATES (before SES)');
  lines.push('------------------------------');
  lines.push(`APP BLOCKED BEFORE SES: ${pipe.appBlockedBeforeSes ?? Object.values(skips).reduce((n, v) => n + Number(v || 0), 0)}`);
  lines.push('');
  lines.push('SES');
  lines.push('---');
  lines.push(`SES ATTEMPTED: ${d.sesAttemptedThisRun ?? pipe.sesAttempted ?? 0}`);
  lines.push(`SES ACCEPTED: ${d.sesAcceptedThisRun ?? pipe.sesAccepted ?? sentToday}`);
  lines.push(`SES REJECTED: ${pipe.sesRejected ?? d.sesRejected ?? 0}`);
  lines.push(`SES THROTTLED: ${skips.SES_QUOTA_REACHED ?? 0}`);
  if ((d.sesAttemptedThisRun ?? pipe.sesAttempted ?? 0) === 0) {
    lines.push('SES did not block sending — no SES attempt was made.');
  }
  if (pipe.executionBudgetHit) {
    lines.push('APP GATE: EXECUTION_BUDGET — tick ended; continuation cron can consume remaining capacity.');
  }
  lines.push('');
  lines.push('SKIPPED');
  lines.push('-------');
  lines.push(`Already contacted: ${skips.ALREADY_CONTACTED ?? nr.alreadyContacted ?? 0}`);
  lines.push(`Duplicate: ${(skips.DUPLICATE_EMAIL ?? 0) + (skips.DUPLICATE_CHANNEL ?? 0)}`);
  lines.push(`Invalid email: ${skips.INVALID_EMAIL ?? nr.invalidEmail ?? 0}`);
  lines.push(`No public email: ${skips.NO_PUBLIC_EMAIL_FOUND ?? nr.noUsableEmail ?? 0}`);
  lines.push(`Not qualified: ${skips.NOT_QUALIFIED ?? nr.qualificationFailed ?? 0}`);
  lines.push(`Suppressed: ${skips.SUPPRESSED ?? nr.suppressed ?? 0}`);
  lines.push('');
  lines.push('RESULTS');
  lines.push('-------');
  lines.push(`Delivered: ${delivered}`);
  lines.push(`Clicks: ${funnel.clicked ?? 0}`);
  lines.push(`Replies: ${d.replies ?? 0}`);
  lines.push(`Audits started: ${d.cohort?.auditStarts ?? 0}`);
  lines.push(`Signups: ${d.cohort?.signups ?? 0}`);
  lines.push(`Customers: ${d.cohort?.verifiedCustomers ?? funnel.converted ?? 0}`);
  lines.push(`Revenue: ${d.verifiedRevenue ?? '$0.00'}`);
  lines.push('');
  lines.push('NEXT ACTION');
  lines.push('-----------');
  if (pause) {
    lines.push(`AUTOMATIC SENDING PAUSED — ${pause}`);
  } else if (automatic) {
    lines.push('AUTOMATIC ACQUISITION: RUNNING');
    lines.push('Owner action required: NONE');
  } else if (needsApproval > 0 || d.crmActionRequired) {
    lines.push(
      d.crmActionMessage ||
        `${needsApproval} outreach draft${needsApproval === 1 ? '' : 's'} waiting for approval.`
    );
    lines.push(`OPEN APPROVALS: ${d.approvalsUrl || board.approvalsUrl || 'https://youtubeboosterai.com/admin/acquisition/approvals'}`);
  } else {
    lines.push(d.crmActionMessage || 'No action required.');
  }
  lines.push('');
  return lines;
}


export function emptyCohort() {
  return {
    runId: 'COOK-001',
    qualifiedProspects: 0,
    emailsAttempted: 0,
    emailsSent: 0,
    deliveryFailures: 0,
    hardBounces: 0,
    unsubscribes: 0,
    auditClicks: 0,
    auditStarts: 0,
    auditCompletions: 0,
    signups: 0,
    checkoutStarts: 0,
    verifiedCustomers: 0,
    verifiedRevenue: 0,
    sameCohortTracking: null,
    dailyLimit: 100,
    nextRamp: 'n/a — persisted COOK-001 uses saved DailyLimit',
    rampBlockReason: null,
    variants: { A: { sent: 0, clicks: 0 }, B: { sent: 0, clicks: 0 } }
  };
}

export function emptyDeliverability() {
  return {
    bounceRate: 'N/A',
    complaintRate: 'N/A',
    unsubscribeRate: 'N/A',
    dailyLimit: 100,
    nextRampDecision: 'Legacy 10→20→30 ramp is off for persisted COOK-001. DailyLimit 100 is a maximum.'
  };
}

export function rateOrNa(numerator, denominator) {
  const n = Number(numerator);
  const d = Number(denominator);
  if (!Number.isFinite(n) || !Number.isFinite(d) || d <= 0) return 'N/A';
  return `${((100 * n) / d).toFixed(1)}%`;
}

export function revenuePer100(revenueUsd, sent) {
  const r = Number(revenueUsd);
  const s = Number(sent);
  if (!Number.isFinite(r) || !Number.isFinite(s) || s <= 0) return 'N/A';
  return `$${((r * 100) / s).toFixed(2)}`;
}

export function cohortConversionLines(c) {
  const sent = Number(c?.emailsSent || 0);
  const clicks = Number(c?.auditClicks || 0);
  const starts = Number(c?.auditStarts || 0);
  const completes = Number(c?.auditCompletions || 0);
  const signups = Number(c?.signups || 0);
  const checkout = Number(c?.checkoutStarts || 0);
  const paid = Number(c?.verifiedCustomers || 0);
  const revenue = Number(c?.verifiedRevenue || 0);
  return {
    sendToClick: rateOrNa(clicks, sent),
    clickToStart: rateOrNa(starts, clicks),
    startToComplete: rateOrNa(completes, starts),
    completeToSignup: rateOrNa(signups, completes),
    signupToCheckout: rateOrNa(checkout, signups),
    checkoutToPaid: rateOrNa(paid, checkout),
    sendToPaid: rateOrNa(paid, sent),
    revenuePer100: revenuePer100(revenue, sent)
  };
}

/**
 * @param {object|undefined} input
 * @param {{ stripe30?: object, m7?: object }} [ctx]
 */
/**
 * Authoritative outreach send ledger fields on distribution JSON:
 * - sesAcceptedThisRun / emailsSentThisRun / cohort.emailsSent → TODAY (this run)
 * - outreachFunnel.sent → LIFETIME CRM sent (must be labeled lifetime in the report)
 * Never leave TODAY Sent=0 when sesAcceptedThisRun>0.
 */
export function normalizeDistribution(input, ctx = {}) {
  const d = { ...emptyDistribution(), ...(input || {}) };
  const stripe30 = ctx.stripe30 || {};
  if (input?.verifiedRevenue == null) d.verifiedRevenue = stripe30.verifiedExternalRevenue ?? d.verifiedRevenue;
  if (input?.existingCustomers == null) {
    const n = Number(stripe30.verifiedExternalCustomers);
    d.existingCustomers = Number.isFinite(n) ? n : 0;
  }
  if (input?.checkoutStarts == null && ctx.m7?.checkout_starts) {
    d.checkoutStarts = `${cell(ctx.m7.checkout_starts)} checkout_started events (7d window; not this-run attribution unless UTM)`;
  }
  const siteWideCheckouts7d = (() => {
    const v = ctx.m7?.checkout_starts?.value ?? ctx.m7?.checkout_starts ?? ctx.m7?.checkout_started?.value ?? ctx.m7?.checkout_started;
    const n = Number(v);
    return Number.isFinite(n) ? n : null;
  })();
  if (siteWideCheckouts7d != null && typeof d.checkoutStarts === 'string') {
    d.checkoutStarts = d.checkoutStarts.replace(
      /\(site-wide 7d GA4:\s*\d+\)/i,
      `(site-wide 7d GA4: ${siteWideCheckouts7d})`
    );
  }
  const siteWideAudits7d = (() => {
    const v = ctx.m7?.audit_starts?.value ?? ctx.m7?.audit_starts ?? ctx.m7?.audit_started?.value ?? ctx.m7?.audit_started;
    const n = Number(v);
    return Number.isFinite(n) ? n : null;
  })();
  if (siteWideAudits7d != null) d._siteWideAuditStarts7d = siteWideAudits7d;
  if (input?.activations == null && siteWideAudits7d != null) {
    d.activations = `${siteWideAudits7d} site-wide GA4 audit_started (7d; not COOK-001 attributed)`;
  } else if (siteWideAudits7d != null && typeof d.activations === 'string') {
    d.activations = d.activations.replace(
      /\(site-wide 7d GA4(?:\s+audit_starts)?:\s*\d+\)/i,
      `(site-wide 7d GA4 audit_starts: ${siteWideAudits7d})`
    );
  }
  d.executed = d.executed === true;
  // Hard rule: zero SES accepts cannot claim distribution executed.
  const todaySesCheck = Number(
    input?.sesAcceptedThisRun ?? input?.emailsSentThisRun ?? input?.cohort?.emailsSent ?? d.cohort?.emailsSent
  );
  if (Number.isFinite(todaySesCheck) && todaySesCheck <= 0) {
    d.executed = false;
  }
  d.newCustomersThisRun = Number(d.newCustomersThisRun) || 0;
  d.customersObservedInWindow = Number(d.customersObservedInWindow) || 0;
  d.outreachFunnel = { ...emptyDistribution().outreachFunnel, ...(input?.outreachFunnel || d.outreachFunnel || {}) };
  d.cohort = { ...emptyCohort(), ...(input?.cohort || d.cohort || {}) };
  d.deliverability = { ...emptyDeliverability(), ...(input?.deliverability || d.deliverability || {}) };
  d.skipReasonCounts = { ...(input?.skipReasonCounts || d.skipReasonCounts || {}) };
  d.pipeline = input?.pipeline ?? d.pipeline ?? null;
  d.crmBoard = input?.crmBoard ?? d.crmBoard ?? null;
  d.needsApproval = Number(input?.needsApproval ?? d.crmBoard?.needsApproval ?? d.needsApproval ?? 0) || 0;
  d.automaticSending = input?.automaticSending === true;
  d.sendingMode = input?.sendingMode || d.sendingMode || null;
  d.automaticPauseReason = input?.automaticPauseReason ?? d.automaticPauseReason ?? null;
  d.controlledRecoveryActive = input?.controlledRecoveryActive === true || d.controlledRecoveryActive === true;
  d.controlledRecoveryStep = input?.controlledRecoveryStep ?? d.controlledRecoveryStep ?? null;
  d.controlledRecoveryDailyCap = input?.controlledRecoveryDailyCap ?? d.controlledRecoveryDailyCap ?? null;
  d.effectiveDailyCapacity = input?.effectiveDailyCapacity ?? d.effectiveDailyCapacity ?? null;
  d.messageCounters = input?.messageCounters ?? d.messageCounters ?? null;
  d.deliverabilitySnapshot = input?.deliverabilitySnapshot ?? d.deliverabilitySnapshot ?? null;
  d.sesRemaining = input?.sesRemaining ?? d.sesRemaining ?? null;
  d.deliveryTelemetryAvailable = input?.deliveryTelemetryAvailable ?? d.deliveryTelemetryAvailable ?? false;
  // sendingMode === 'automatic' alone is NOT "RUNNING" — pause / safety hold must win.
  // Scheduler enabled ≠ distribution permitted ≠ distribution executed.
  const safetyPaused = isDeliverabilitySafetyPaused(d);
  const autoOn = isAcquisitionRunning(d);
  d.crmActionRequired =
    input?.crmActionRequired === true ||
    safetyPaused ||
    (!autoOn && d.needsApproval > 0);
  if (autoOn) d.crmActionRequired = false;
  d.crmActionMessage =
    input?.crmActionMessage ||
    (safetyPaused
      ? `AUTOMATIC SENDING PAUSED — ${d.automaticPauseReason}`
      : d.controlledRecoveryActive && autoOn
        ? `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (step ${d.controlledRecoveryStep ?? 1}, max ${d.controlledRecoveryDailyCap ?? d.effectiveDailyCapacity ?? 2}/day)`
        : autoOn
          ? 'AUTOMATIC ACQUISITION: RUNNING'
          : d.needsApproval > 0
            ? `${d.needsApproval} outreach draft${d.needsApproval === 1 ? '' : 's'} waiting for approval.`
            : d.sendingMode === 'automatic'
              ? 'AUTOMATIC ACQUISITION: NOT RUNNING (see hold reason / CRM)'
              : 'No action required.');
  d.approvalsUrl =
    input?.approvalsUrl ||
    d.crmBoard?.approvalsUrl ||
    'https://youtubeboosterai.com/admin/acquisition/approvals';
  d.crmSummaryOk = input?.crmSummaryOk ?? d.crmSummaryOk ?? null;
  d.sentToday = Number(input?.sentToday ?? d.sentToday ?? 0) || 0;
  d.sentLast7Days = Number(input?.sentLast7Days ?? d.crmBoard?.recentlySent ?? d.sentLast7Days ?? 0) || 0;
  d.dailyLimit = Number(input?.dailyLimit ?? d.pipeline?.dailyLimit ?? d.dailyLimit ?? 100) || 100;
  d.dailyRemaining = Number(input?.dailyRemaining ?? d.pipeline?.dailyRemaining ?? d.dailyRemaining ?? 0) || 0;
  d.prospectsEvaluated = Number(input?.prospectsEvaluated ?? d.prospectsEvaluated ?? 0) || 0;
  d.sesAttemptedThisRun = Number(input?.sesAttemptedThisRun ?? input?.sendAttempts ?? d.sesAttemptedThisRun ?? 0) || 0;
  d.distributionAttempted = d.distributionAttempted === true || d.prospectsEvaluated > 0 || d.sesAttemptedThisRun > 0;

  const todaySes = Number(
    input?.sesAcceptedThisRun ?? input?.emailsSentThisRun ?? input?.cohort?.emailsSent ?? d.cohort?.emailsSent
  );
  if (Number.isFinite(todaySes) && todaySes >= 0) {
    d.cohort.emailsSent = todaySes;
    d.sesAcceptedThisRun = todaySes;
  } else {
    d.sesAcceptedThisRun = Number(d.cohort.emailsSent) || 0;
  }
  if ((d.sesAcceptedThisRun || 0) <= 0) d.executed = false;
  d.lifetimeCrmSent = Number(d.outreachFunnel?.sent);
  if (!Number.isFinite(d.lifetimeCrmSent)) d.lifetimeCrmSent = null;

  // Blocking approval is CRM-authoritative only. Agent notes cannot invent it.
  const needsApproval = Number(d.needsApproval ?? d.crmBoard?.needsApproval ?? 0) || 0;
  const paused = isDeliverabilitySafetyPaused(d);
  if (paused) {
    d.blockingApproval = false;
    d.dailyRemaining = 0;
    d.requiredOwnerApproval =
      d.requiredOwnerApproval && /pause|deliverability|safety/i.test(String(d.requiredOwnerApproval))
        ? d.requiredOwnerApproval
        : 'Review deliverability pause before re-enabling sends (owner-authorized only)';
  } else if (needsApproval > 0) {
    d.blockingApproval = true;
    if (!d.requiredOwnerApproval || d.requiredOwnerApproval === 'none' || d.requiredOwnerApproval === DEFAULT_BLOCKING_APPROVAL) {
      d.requiredOwnerApproval = `${needsApproval} CRM draft${needsApproval === 1 ? '' : 's'} in Admin Approvals (eligible queue only)`;
    }
  } else {
    // Explicit false, automatic COOK-001, distribution attempted/executed, or empty queue — never invent BLOCKING.
    d.blockingApproval = false;
    // Drop invented APR-* / free-form approval text when CRM queue is empty.
    d.requiredOwnerApproval = 'none';
  }
  d.needsApproval = needsApproval;
  return d;
}

/**
 * Consolidate repeating 7d/30d quality notes into a short scan list.
 */
export function consolidateQualityWarnings({ windows, snapshot, crmUnavailable = true }) {
  const items = [];
  const seen = new Set();
  const add = (key, text) => {
    if (seen.has(key)) return;
    seen.add(key);
    items.push(text);
  };

  let completionsExceed = false;
  for (const label of ['7d', '30d']) {
    const m = windows[label]?.metrics;
    const starts = m?.audit_starts?.value;
    const dones = m?.audit_completions?.value;
    if (typeof starts === 'number' && typeof dones === 'number' && dones > starts) {
      completionsExceed = true;
    }
  }
  if (completionsExceed) {
    add(
      'cohort',
      'Audit completions exceed starts; raw events cannot form a same-cohort conversion rate.'
    );
  }

  const attr7 = snapshot?.windows?.['7d']?.stripe?.attribution;
  const attr30 = snapshot?.windows?.['30d']?.stripe?.attribution;
  if (attr7?.reconciliationComplete === false || attr30?.reconciliationComplete === false) {
    add('recon', 'Product-specific Stripe reconciliation is incomplete.');
  }

  const unattr = Number(attr30?.unattributedLivePayments || attr7?.unattributedLivePayments || 0);
  if (unattr > 0) {
    add(
      'unattr',
      `${unattr} unattributed 30-day Stripe payment${unattr === 1 ? '' : 's'} ${unattr === 1 ? 'is' : 'are'} excluded.`
    );
  }

  const other = Number(attr30?.otherAppLivePayments || 0);
  if (other > 0) {
    add('other', `${other} live payment(s) attributed to another application and excluded.`);
  }

  if (crmUnavailable) {
    add('crm', 'Admin CRM activation/entitlement data is unavailable.');
  }

  const recon = reconcileCanonicalWindows({
    '7d': windows['7d']?.metrics,
    '30d': windows['30d']?.metrics
  });
  for (const w of recon.warnings || []) add(`recon:${w}`, w);

  return items;
}

/**
 * Build decision paragraph when agent notes do not supply one.
 * Must name the ship (or none), EXP-001 result when due, and verified customers/revenue.
 */
export function defaultDecisionText({
  classified,
  health,
  shipped,
  ship,
  stripe30,
  nextFuture,
  reportYmd,
  dist
}) {
  const nCollecting = classified.filter((e) => e.collecting).length;
  const nAwaiting = classified.filter((e) => e.decision === 'Awaiting approval').length;
  const dueMissed = classified.filter((e) => e.dueUnevaluated);
  const exp001 = classified.find((e) => e.id === 'EXP-001');
  const d = dist || emptyDistribution();

  const c = d.cohort || emptyCohort();
  const rates = cohortConversionLines(c);
  const exp004 = classified.find((e) => e.id === 'EXP-004');
  const exp004State = exp004?.collecting
    ? 'COLLECTING'
    : exp004?.decision
      ? String(exp004.decision).toUpperCase()
      : d.executed
        ? 'COLLECTING'
        : 'n/a';
  const clicksToday = Number(d.clicks?.today ?? 0) || 0;
  const thisRunClicks = Number(d.sesAcceptedThisRun || c.emailsSent || 0) > 0 ? clicksToday : 0;
  const funnel = `${c.emailsSent} sent today → ${thisRunClicks} clicks today → ${c.auditCompletions} completed audit (cohort fields) → ${c.verifiedCustomers} paid`;
  const gates = d.performanceGates || {};
  // Prefer API gates (COOK-001 CRM 7d cohort). Do not re-derive from lifetime clicks or GA4.
  const firstBroken =
    gates.firstBrokenStage ||
    (() => {
      const deliveredExact = Number(d.emailAcquisition?.delivered ?? d.deliveredExact ?? 0) || 0;
      const clicks7d = Number(d.clicks?.last7Days ?? d.emailAcquisition?.clicks ?? 0) || 0;
      const tracking = d.deliveryTracking || 'NOT_TRACKED';
      if (tracking !== 'TRACKED' || deliveredExact <= 0) return 'DELIVERY_MEASUREMENT';
      if (clicks7d <= 0) return deliveredExact >= 30 ? 'DELIVERED_TO_CLICKED' : null;
      const starts = Number(d.emailAcquisition?.auditStarts ?? 0) || 0;
      const completes = Number(d.emailAcquisition?.auditCompletions ?? 0) || 0;
      const paid = Number(c.verifiedCustomers || 0) || 0;
      if (starts <= 0) return 'CLICKED_TO_AUDIT_STARTED';
      if (completes <= 0) return 'AUDIT_STARTED_TO_COMPLETED';
      if (paid <= 0) return 'AUDIT_COMPLETED_TO_PAID';
      return null;
    })();
  const acquisitionHealth =
    gates.acquisitionPerformance ||
    (Number(c.verifiedCustomers || 0) > 0
      ? 'CONVERTING'
      : d.automaticPauseReason
        ? 'SAFETY_PAUSED'
        : firstBroken
          ? 'UNDERPERFORMING'
          : 'COLLECTING');
  const compact = [
    `Decision: ${d.blockingApproval ? 'BLOCKING APPROVAL' : d.executed ? exp004State : d.distributionAttempted || (d.prospectsEvaluated || 0) > 0 ? 'DISTRIBUTION FAILED' : 'NO DISTRIBUTION'}`,
    '',
    `Production application health: ${health?.ok === false ? 'DEGRADED' : 'OK'}`,
    `Technical automation: ${gates.technicalAutomation || 'HEALTHY'}`,
    `Acquisition eligibility: ${
      isDeliverabilitySafetyPaused(d)
        ? 'SAFETY_PAUSED'
        : d.controlledRecoveryActive
          ? `CONTROLLED_RECOVERY (step ${d.controlledRecoveryStep ?? 1}, max ${d.controlledRecoveryDailyCap ?? d.effectiveDailyCapacity ?? 2}/day)`
          : d.automaticSending
            ? 'PERMITTED'
            : 'NOT RUNNING'
    }`,
    `Acquisition performance: ${acquisitionHealth}`,
    firstBroken ? `First measurable broken stage: ${firstBroken}` : 'First measurable broken stage: insufficient evidence — COLLECTING',
    Array.isArray(gates.flags) && gates.flags.length ? `Performance flags: ${gates.flags.join(', ')}` : null,
    '',
    `COOK-001 SES accepted today: ${c.emailsSent}.`,
    `${c.verifiedCustomers} verified customers / $${Number(c.verifiedRevenue || 0).toFixed(0)} revenue this run.`,
    '',
    `Current-run funnel (not lifetime):`,
    funnel,
    `COOK-001 clicks today/7d/lifetime: ${d.clicks?.today ?? '?'}/${d.clicks?.last7Days ?? '?'}/${d.clicks?.lifetime ?? d.outreachFunnel?.clicked ?? '?'}`,
    '',
    `Daily limit (maximum): ${d.deliverability?.dailyLimit ?? c.dailyLimit ?? 10}`,
    `Effective send capacity: ${isDeliverabilitySafetyPaused(d) ? 0 : d.controlledRecoveryActive ? `${d.dailyRemaining ?? 0} remaining today (cap ${d.controlledRecoveryDailyCap ?? d.effectiveDailyCapacity ?? 2}/day)` : d.dailyRemaining ?? 'see CRM'}`,
    `Next eligible ramp: ${d.deliverability?.nextRampDecision || `hold; ${c.rampBlockReason || 'sample_too_small'}`}`,
    '',
    `EXP-004 remains ${exp004State}.`
  ]
    .filter((line) => line != null)
    .join('\n');

  const diagnostics = [];

  if (d.blockingApproval) {
    diagnostics.push(`BLOCKING OWNER APPROVAL: ${d.requiredOwnerApproval}`);
    if (d.exactActionPrepared && d.exactActionPrepared !== 'none') {
      diagnostics.push(`Exact action prepared: ${d.exactActionPrepared}`);
    }
  } else if (d.executed) {
    diagnostics.push(
      `Distribution executed via ${d.channel} to ${d.audience}. New customers acquired by this run: ${d.newCustomersThisRun}.`
    );
  } else if (d.distributionAttempted || (d.sesAttemptedThisRun || 0) > 0 || (d.prospectsEvaluated || 0) > 0) {
    const counts = d.skipReasonCounts || {};
    const dominant = Object.entries(counts).sort((a, b) => b[1] - a[1])[0];
    diagnostics.push(
      `DISTRIBUTION FAILED / BLOCKED. SES accepted 0. Prospects evaluated: ${d.prospectsEvaluated || 0}. SES attempts: ${d.sesAttemptedThisRun || 0}. Dominant skip: ${dominant ? `${dominant[0]} (${dominant[1]})` : 'none'}.`
    );
  } else {
    diagnostics.push(
      'Distribution was not executed. This run is not successful unless a proven funnel blocker was removed.'
    );
  }

  diagnostics.push(
    `New customers this run: ${d.newCustomersThisRun}. Existing customers: ${d.existingCustomers}. Observed in window: ${d.customersObservedInWindow}. Experiment-attributed: ${d.experimentAttributedCustomers}. Verified net revenue: ${d.verifiedRevenue}.`
  );
  diagnostics.push(
    `Send→Click ${rates.sendToClick}; Click→Start ${rates.clickToStart}; Start→Complete ${rates.startToComplete}; Complete→Signup ${rates.completeToSignup}; Signup→Checkout ${rates.signupToCheckout}; Checkout→Paid ${rates.checkoutToPaid}; Send→Paid ${rates.sendToPaid}; Revenue/100 emails ${rates.revenuePer100}.`
  );

  if (shipped && ship?.change && ship.change !== 'none this run') {
    const owner = ship.experiment && ship.experiment !== 'n/a' ? ` under ${ship.experiment}` : '';
    diagnostics.push(`Production change (not distribution by itself): ${ship.change}${owner}.`);
  }

  if (dueMissed.length) {
    diagnostics.push(
      `${dueMissed.map((e) => e.id).join(', ')} ${dueMissed.length === 1 ? 'was' : 'were'} due on ${formatMonthDayYear(reportYmd)} and ${dueMissed.length === 1 ? 'was' : 'were'} not evaluated - this violates the run sequence.`
    );
  } else if (exp001 && (exp001.decision === 'Inconclusive' || exp001.evaluationDecision === 'Inconclusive')) {
    const reason =
      exp001.decisionReason ||
      'Admin CRM activation data remains unavailable and verified attributed payments are 0';
    diagnostics.push(
      `EXP-001 was evaluated and marked Inconclusive because ${reason}; its treatment remains unchanged.`
    );
  } else if (exp001 && exp001.decision && exp001.decision !== 'Keep' && exp001.decision !== 'Due - not evaluated') {
    diagnostics.push(`EXP-001 was evaluated as ${exp001.decision}; treatment per experiment log.`);
  }

  const outreachBit = exp004?.collecting
    ? `${nCollecting} experiment${nCollecting === 1 ? '' : 's'} ${nCollecting === 1 ? 'is' : 'are'} collecting attributable traffic. EXP-004 COOK-001 weekday outreach is enabled under send gates.`
    : nAwaiting > 0
      ? `${nCollecting} experiment${nCollecting === 1 ? '' : 's'} ${nCollecting === 1 ? 'is' : 'are'} collecting attributable traffic, while outreach remains paused pending owner approval.`
      : `${nCollecting} experiment${nCollecting === 1 ? '' : 's'} ${nCollecting === 1 ? 'is' : 'are'} collecting attributable traffic.`;
  diagnostics.push(outreachBit);

  if (health?.ok === false) {
    diagnostics.push('Production health reported a failure - see Production Health.');
  }

  if (nextFuture) {
    diagnostics.push(`The next scheduled evaluation is ${nextFuture.id} on ${nextFuture.evalDateLabel}.`);
  }

  return typographicNormalize(`${compact}\n\n${diagnostics.join(' ')}`);
}

export function buildSubject({ prefix, et, dist, paidCustomers7d }) {
  const d = dist || emptyDistribution();
  const paidCount = Number(paidCustomers7d);
  const paidCustomers =
    paidCustomers7d == null || !Number.isFinite(paidCount)
      ? 'paid customers (7d): unavailable'
      : `${paidCount} paid customer${paidCount === 1 ? '' : 's'} (7d)`;
  const ses = Number(d.sesAcceptedThisRun ?? d.cohort?.emailsSent ?? 0) || 0;
  const needs = Number(d.needsApproval ?? d.crmBoard?.needsApproval ?? 0) || 0;
  const autoOn = isAcquisitionRunning(d);
  const lead =
    isDeliverabilitySafetyPaused(d)
      ? 'Safety paused'
      : !autoOn && needs > 0
        ? `MAX — ACTION REQUIRED (${needs} need approval)`
        : ses > 0 || d.executed
          ? 'Distribution executed'
          : d.controlledRecoveryActive && autoOn
            ? `Controlled recovery (step ${d.controlledRecoveryStep ?? 1})`
            : d.blockingApproval
              ? 'Blocking approval required'
              : d.distributionAttempted || (d.prospectsEvaluated || 0) > 0 || (d.sesAttemptedThisRun || 0) > 0
                ? 'Distribution failed'
                : 'Distribution not executed';
  return typographicNormalize(
    `${prefix || 'YouTubeBooster Growth'} · ${lead} · ${paidCustomers} · ${et.date}`
  );
}

/**
 * @param {object} snapshot
 */
export function buildCanonicalFromSnapshot(snapshot) {
  /** @type {Record<string, object>} */
  const windows = {};

  for (const label of ['7d', '30d']) {
    const w = snapshot?.windows?.[label];
    const explicitMap =
      w?.canonicalEvents ||
      w?.ga4ExplicitEvents ||
      (w?.ga4 ? sumEventsByName(w.ga4) : null);

    const truncated = w?.eventsTruncated === true;
    const byEvent = truncated ? w.topEventsMap || null : explicitMap;

    const metrics = buildCanonicalWindowMetrics({
      byEvent,
      explicitQueried: !truncated && byEvent != null,
      stripe: w?.stripe || null,
      landing: w?.landing || snapshot?.landing?.[label] || null
    });

    windows[label] = {
      start: w?.start,
      end: w?.end,
      metrics,
      topEvents: topEventsForDisplay(explicitMap || {}, 10)
    };
  }

  const warnings = consolidateQualityWarnings({
    windows,
    snapshot,
    crmUnavailable: snapshot?.sources?.crm !== 'ok'
  });
  const recon = reconcileCanonicalWindows({
    '7d': windows['7d']?.metrics,
    '30d': windows['30d']?.metrics
  });

  return { windows, warnings, reconOk: recon.ok };
}

function nextActions({ classified, nextFuture, reportYmd, dist }) {
  const items = [];
  const d = dist || emptyDistribution();
  const dueMissed = classified.filter((e) => e.dueUnevaluated);
  const needs = Number(d.needsApproval ?? d.crmBoard?.needsApproval ?? 0) || 0;
  const autoOn = isAcquisitionRunning(d);

  if (isDeliverabilitySafetyPaused(d)) {
    items.push(
      `AUTOMATIC ACQUISITION: SAFETY_PAUSED — ${d.automaticPauseReason}. Preserve pause until owner-authorized resume under existing bounce (<3%) / complaint (<0.1%) / unsubscribe (<2%) thresholds with unique-email rates. Do not clear suppressions.`
    );
  } else if (d.controlledRecoveryActive && autoOn) {
    items.push(
      `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (step ${d.controlledRecoveryStep ?? 1}, max ${d.controlledRecoveryDailyCap ?? d.effectiveDailyCapacity ?? 2}/day; ceiling ${d.dailyLimit ?? 100}). Immediate stop on any new bounce/complaint/unsubscribe. Owner action required: NONE.`
    );
  } else if (autoOn) {
    items.push('AUTOMATIC ACQUISITION: RUNNING. Owner action required: NONE.');
  } else if (!autoOn && needs > 0) {
    items.push(
      `MAX — ACTION REQUIRED: ${needs} draft${needs === 1 ? '' : 's'} in Admin Approvals. Open ${d.approvalsUrl || 'https://youtubeboosterai.com/admin/acquisition/approvals'}`
    );
  } else if (d.blockingApproval) {
    items.push(
      `BLOCKING (new channel): ${d.requiredOwnerApproval}${d.exactActionPrepared && d.exactActionPrepared !== 'none' ? ` Exact action prepared: ${d.exactActionPrepared}` : ''}`
    );
  } else if (!d.executed) {
    items.push('Execute one allowed external distribution action this run. Deployed pages are not distribution.');
  }

  if (dueMissed.length) {
    items.push(
      `Evaluate ${dueMissed.map((e) => e.id).join(', ')} immediately (due ${formatMonthDayYear(reportYmd)}).`
    );
  }

  items.push(
    'Until the first newly attributed external customer: at most one experiment per funnel stage; prefer qualified distribution over additional CRO.'
  );
  const exp004 = classified.find((e) => e.id === 'EXP-004');
  const exp004Action = exp004?.collecting
    ? 'Keep EXP-002 as the main Acquisition/SEO treatment. Treat EXP-003 as a nested URL. EXP-004 COOK-001 weekday sending is automatic (DailyLimit 100 max); skip form-only contacts.'
    : 'Keep EXP-002 as the main Acquisition/SEO treatment. Treat EXP-003 as a nested URL. EXP-004 outreach stays awaiting named-recipient approval.';
  items.push(exp004Action);
  items.push('Do not launch another experiment merely to have a ship.');
  items.push('Report new customers acquired by this run separately from customers observed in the date window.');

  if (nextFuture) {
    items.push(`Next scheduled evaluation: ${nextFuture.id} on ${nextFuture.evalDateLabel}.`);
  }

  return items;
}

/**
 * @param {{
 *   snapshot: object,
 *   health: object,
 *   experiments?: object[],
 *   logMd?: string,
 *   notes?: string,
 *   decision?: string,
 *   shipped?: boolean,
 *   ship?: object,
 *   evaluations?: Record<string, { decision?: string, reason?: string }>,
 *   generatedAt?: Date|string,
 *   subjectPrefix?: string
 * }} opts
 */
export function composeGrowthReport(opts) {
  const now = opts.generatedAt ? new Date(opts.generatedAt) : new Date();
  const et = formatEtDateTime(now);
  const reportYmd = et.ymd;
  const experiments =
    opts.experiments || (opts.logMd ? parseActiveExperiments(opts.logMd) : []);
  const classified = experiments.map((ex) =>
    classifyExperiment(ex, { reportYmd, evaluations: opts.evaluations || {} })
  );
  const nextFuture = nextFutureEvaluation(classified, reportYmd);
  const { windows, warnings } = buildCanonicalFromSnapshot(opts.snapshot || {});

  const ga4Through = resolveGa4Through(opts.snapshot, windows, reportYmd);
  const range7 = clipRange(windows['7d']?.start, windows['7d']?.end, ga4Through);
  const range30 = clipRange(windows['30d']?.start, windows['30d']?.end, ga4Through);
  const throughLabel = ga4Through ? formatMonthDayYear(ga4Through) : 'Unknown';

  const stripe30 = stripeBuckets(opts.snapshot?.windows?.['30d']?.stripe?.attribution);
  const ship = { ...emptyShip(), ...(opts.ship || {}) };
  const shipped = !!opts.shipped;
  const dist = normalizeDistribution(opts.distribution, {
    stripe30,
    m7: windows['7d']?.metrics
  });
  const m7 = windows['7d']?.metrics;
  const m30 = windows['30d']?.metrics;

  let noteText = (opts.notes && opts.notes.trim()) || '';
  let decision =
    (opts.decision && opts.decision.trim()) ||
    defaultDecisionText({
      classified,
      health: opts.health,
      shipped,
      ship,
      stripe30,
      nextFuture,
      reportYmd,
      dist
    });

  const consistency = validateGrowthReportConsistency({
    dist,
    decision,
    notes: noteText,
    subject: ''
  });
  Object.assign(dist, consistency.dist || {});
  noteText = consistency.notes || noteText;
  if (!consistency.ok) {
    decision =
      defaultDecisionText({
        classified,
        health: opts.health,
        shipped,
        ship,
        stripe30,
        nextFuture,
        reportYmd,
        dist
      }) +
      `\n\nREPORT VALIDATION: sanitized unsafe recommendations.\n` +
      consistency.errors.map((e) => `- ${e}`).join('\n');
  } else if (!(opts.decision && opts.decision.trim())) {
    decision = defaultDecisionText({
      classified,
      health: opts.health,
      shipped,
      ship,
      stripe30,
      nextFuture,
      reportYmd,
      dist
    });
  }

  const subject = buildSubject({
    prefix: opts.subjectPrefix,
    et,
    dist,
    paidCustomers7d: cell(m7?.unique_paying_customers)
  });
  const actions = nextActions({ classified, nextFuture, reportYmd, dist });

  // ---- plain text ----
  const t = [];
  t.push('YouTubeBooster AI - Growth report');
  t.push('================================');
  t.push(`Generated: ${et.date} ${et.time} ${et.zone}`);
  t.push(`GA4 data through: ${throughLabel}`);
  t.push(`7d: ${range7.rangeLabel}`);
  t.push(`30d: ${range30.rangeLabel}`);
  t.push('Do not treat the report calendar day as included when GA4 processing is incomplete.');
  t.push(`Site: https://youtubeboosterai.com/`);
  t.push(`Admin: https://youtubeboosterai.com/admin/orders`);
  t.push('');
  // Strategy lock (authoritative during 7-day window)
  const lock = opts.strategyLock || null;
  if (lock?.status === 'LOCKED') {
    const day = lock.lockDay ?? '?';
    t.push('STRATEGY STATUS: LOCKED');
    t.push(`LOCK DAY: ${day} / ${lock.totalLockDays || 7}`);
    t.push(`Lock window: ${lock.lockStartYmd} → ${lock.lockEndYmdInclusive} (review ${lock.reviewYmd})`);
    t.push('Do not rewrite overall strategy until end-of-lock review.');
    t.push('');
  }
  const cohort = dist.cohort || emptyCohort();
  const rates = cohortConversionLines(cohort);
  const deliv = dist.deliverability || emptyDeliverability();

  // CRM-first acquisition board (Admin Approvals is source of truth).
  for (const line of formatCrmAcquisitionText(dist)) t.push(line);

  t.push('TODAY (this-run SES ledger)');
  t.push('---------------------------');
  t.push(`SES accepted this run: ${dist.sesAcceptedThisRun ?? cohort.emailsSent}`);
  t.push(`Lifetime CRM SENT (not today): ${dist.lifetimeCrmSent ?? dist.outreachFunnel?.sent ?? 'Unknown'}`);
  t.push(`Recently sent (last ${dist.crmBoard?.recentlySentWindowDays ?? 7}d): ${dist.sentLast7Days ?? dist.crmBoard?.recentlySent ?? 0}`);
  t.push(`Clicks today (COOK-001 CRM): ${dist.clicks?.today ?? cohort.auditClicks ?? 'NOT TRACKED'}`);
  t.push(`Clicks 7d / lifetime (COOK-001 CRM): ${dist.clicks?.last7Days ?? '?'}/${dist.clicks?.lifetime ?? dist.outreachFunnel?.clicked ?? '?'}`);
  t.push(`Audits: ${cohort.auditStarts} start / ${cohort.auditCompletions} complete`);
  t.push(`Signups: ${cohort.signups}`);
  t.push(`Customers: ${cohort.verifiedCustomers}`);
  t.push(`Revenue: $${Number(cohort.verifiedRevenue || 0).toFixed(2)}`);
  t.push(`Send → Click: ${rates.sendToClick}`);
  t.push(`Click → Audit start: ${rates.clickToStart}`);
  t.push(`Audit start → Complete: ${rates.startToComplete}`);
  t.push(`Checkout → Paid: ${rates.checkoutToPaid}`);
  t.push(`Send → Paid: ${rates.sendToPaid}`);
  t.push(`Revenue per 100 emails: ${rates.revenuePer100}`);
  t.push(`Cohort: ${cohort.runId}`);
  t.push('');
  t.push('7-DAY CUSTOMER FUNNEL (site-wide GA4 + CRM)');
  t.push('------------------------------------------');
  t.push(`External visitors (sessions): ${cell(m7?.sessions)}`);
  t.push(`Audit started: ${cell(m7?.audit_starts)}`);
  t.push(`Audit completed: ${cell(m7?.audit_completions)}`);
  t.push(`Signup / pricing: ${cell(m7?.pricing_viewers)}`);
  t.push(`Checkout: ${cell(m7?.checkout_starts)}`);
  t.push(`Paid (verified): ${cell(m7?.unique_paying_customers)}`);
  t.push('');
  t.push('SITE FUNNEL');
  t.push('-----------');
  t.push(`Qualified landing sessions: ${cell(m7?.qualified_landing_sessions)}`);
  t.push(`Audit starts: ${cell(m7?.audit_starts)}`);
  t.push(`Audit completions: ${cell(m7?.audit_completions)}`);
  t.push(`Signups: ${cell(m7?.pricing_viewers)}`);
  t.push(`Checkout starts: ${cell(m7?.checkout_starts)}`);
  t.push(`Checkout completed / verified payments: ${cell(m7?.successful_live_payments)}`);
  t.push(`Verified unique customers: ${cell(m7?.unique_paying_customers)}`);
  if (windows['7d']?.landing) {
    const lb = windows['7d'].landing;
    t.push(
      `EXP-003 nested analyzer sessions (not double-counted in portfolio): ${lb.exp003Sessions ?? 0}`
    );
  }
  t.push('');
  t.push('EMAIL ACQUISITION (CRM)');
  t.push('-----------------------');
  const ea = dist.emailAcquisition || {};
  const gates = dist.performanceGates || {};
  t.push(`Discovered: ${ea.discovered ?? dist.lastRun?.discovered ?? 0}`);
  t.push(`Contact attempts: ${ea.contactAttempts ?? dist.lastRun?.contactDiscoveryAttempted ?? 0}`);
  t.push(`Public emails found: ${ea.publicEmailsFound ?? dist.lastRun?.emailsFound ?? 0}`);
  t.push(`Qualified: ${ea.qualified ?? dist.inventory?.qualified ?? 0}`);
  t.push(`Drafted: ${ea.drafted ?? dist.lastRun?.draftsPrepared ?? 0}`);
  t.push(`Eligible: ${ea.eligible ?? dist.pipeline?.eligibleNow ?? dist.sendEligible ?? 0}`);
  t.push(`SES accepted: ${ea.sesAccepted ?? dist.sesAcceptedThisRun ?? 0}`);
  t.push(
    `Delivered: ${
      dist.deliveryTracking === 'NOT_TRACKED'
        ? 'DELIVERY_UNKNOWN / NOT TRACKED'
        : String(ea.delivered ?? dist.outreachFunnel?.delivered ?? 0)
    }`
  );
  t.push(`Bounced: ${ea.bounced ?? 0}`);
  t.push(`Complaints: ${ea.complaints ?? 0}`);
  t.push(`Clicks: ${ea.clicks ?? dist.clicks?.lifetime ?? dist.outreachFunnel?.clicked ?? 0}`);
  t.push(`Audit starts: ${ea.auditStarts ?? dist.cohortFunnel?.auditStarts ?? 0}`);
  t.push(`Audit completions: ${ea.auditCompletions ?? dist.cohortFunnel?.auditCompletions ?? 0}`);
  t.push(`Signups: ${ea.signups ?? dist.cohortFunnel?.accountsCreated ?? 0}`);
  t.push(`Checkout starts: ${ea.checkoutStarts ?? dist.cohortFunnel?.checkoutStarts ?? 0}`);
  t.push(`Verified customers: ${ea.verifiedCustomers ?? dist.outreachFunnel?.converted ?? 0}`);
  t.push(`Revenue: $${Number(ea.revenue || dist.cohort?.verifiedRevenue || 0).toFixed(2)}`);
  if (ea.prospectBlockers && typeof ea.prospectBlockers === 'object') {
    t.push(
      `Prospect blockers: ${Object.entries(ea.prospectBlockers)
        .sort((a, b) => b[1] - a[1])
        .slice(0, 8)
        .map(([k, v]) => `${k}=${v}`)
        .join(', ')}`
    );
  }
  t.push(`Automation: ${gates.technicalAutomation || 'HEALTHY'}`);
  t.push(`Acquisition performance: ${gates.acquisitionPerformance || 'n/a'}`);
  if (gates.firstBrokenStage) t.push(`First broken stage: ${gates.firstBrokenStage}`);
  if (Array.isArray(gates.flags) && gates.flags.length) t.push(`Flags: ${gates.flags.join(', ')}`);
  t.push('');
  t.push('AUTOMATION HEALTH');
  t.push('-----------------');
  t.push(`Creator discovery / CRM: ${opts.snapshot?.sources?.crm === 'ok' || dist.crmSummaryOk ? 'OK' : dist.crmSummaryOk === false ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`Contact discovery: ${dist.crmSummaryOk === true ? 'OK' : dist.crmSummaryOk === false ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`SES: ${(dist.sesAttemptedThisRun || 0) >= 0 && dist.crmSummaryOk !== false ? 'OK' : 'UNAVAILABLE'}`);
  t.push(`GA4: ${opts.snapshot?.sources?.ga4 === 'ok' ? 'OK' : opts.snapshot?.sources?.ga4 ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`Stripe: ${opts.snapshot?.sources?.stripe === 'ok' ? 'OK' : opts.snapshot?.sources?.stripe ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`Technical automation status: ${gates.technicalAutomation || 'HEALTHY'}`);
  t.push(`Acquisition performance: ${gates.acquisitionPerformance || 'UNDERPERFORMING (0 verified customers)'}`);
  t.push('');
  t.push('DELIVERABILITY');
  t.push('--------------');
  if (deliv.rolling30d) t.push(`Rolling 30d (enforcement): ${deliv.rolling30d}`);
  if (deliv.lifetimeHistorical) t.push(`Lifetime (historical only): ${deliv.lifetimeHistorical}`);
  t.push(`Bounce rate: ${deliv.bounceRate}`);
  t.push(`Complaint rate: ${deliv.complaintRate}`);
  t.push(`Unsubscribe rate: ${deliv.unsubscribeRate}`);
  t.push(`Current daily limit: ${deliv.dailyLimit}`);
  if (deliv.effectiveDailyCapacity != null) {
    t.push(`Effective daily capacity: ${deliv.effectiveDailyCapacity}`);
  }
  t.push(`Next ramp decision: ${deliv.nextRampDecision}`);
  t.push('');
  t.push('1) DECISION');
  t.push('-----------');
  t.push(decision);
  t.push('');
  t.push('EXPERIMENTS');
  t.push('-----------');
  if (!classified.length) t.push('(none marked active)');
  else {
    for (const ex of classified) {
      const copy = experimentCopy(ex, opts.snapshot);
      t.push(`${ex.id || ex.idLine}`);
      t.push(`  Stage: ${copy.stage}`);
      t.push(`  Status: ${typographicNormalize(ex.status)}`);
      t.push(`  Decision: ${ex.decision}`);
      t.push(`  Eligible traffic: ${copy.eligible}`);
      t.push(`  Primary result: ${copy.primary}`);
      t.push(`  Sample: ${copy.sample}`);
      t.push(`  Evaluation due date (from experiment log): ${ex.evalDateLabel || ex.evalDate || 'n/a'}`);
    t.push(`  Decision recorded: ${ex.decision || 'none'} ${ex.collecting ? '(COLLECTING)' : ''} ${ex.dueUnevaluated ? '(due — not yet recorded in log)' : ''}`.trim());
      t.push('');
    }
    t.push(`Overlap: ${EXP_OVERLAP_POLICY.summary}`);
    t.push(
      `At current volume, EXP-002 is the main Acquisition/SEO treatment; EXP-003 is a nested URL; ${exp004OverlapNote(classified)}`
    );
  }
  t.push('');
  if (warnings.length) {
    t.push('DATA QUALITY WARNING');
    t.push('--------------------');
    for (const w of warnings) t.push(`* ${typographicNormalize(w)}`);
    t.push('');
  }
  t.push('SCOREBOARD (raw events unless noted)');
  t.push('-'.repeat(40));
  t.push(AUDIT_LANDING_DEFINITION);
  t.push(
    `7d (${range7.rangeLabel}): sessions=${cell(m7?.sessions)} | audit_landing_sessions=${cell(m7?.qualified_landing_sessions)} | audit_starts=${cell(m7?.audit_starts)} | audit_completions=${cell(m7?.audit_completions)} | pricing=${cell(m7?.pricing_viewers)} | checkout_starts=${cell(m7?.checkout_starts)} | verified_live_payments=${cell(m7?.successful_live_payments)} | verified_unique_customers=${cell(m7?.unique_paying_customers)} | entitled_accounts=${cell(m7?.entitled_accounts) !== 'Unknown' ? cell(m7?.entitled_accounts) : cell(m7?.entitled_paid_users)} | verified_paid_crm=${cell(m7?.verified_paid_customers_crm)} | non_customer_entitlements=${cell(m7?.non_customer_entitlements)} | reason=${m7?.non_customer_reason?.value || 'n/a'} | verified_revenue=${cell(m7?.live_revenue)}`
  );
  t.push(
    `30d (${range30.rangeLabel}): sessions=${cell(m30?.sessions)} | audit_landing_sessions=${cell(m30?.qualified_landing_sessions)} | audit_starts=${cell(m30?.audit_starts)} | audit_completions=${cell(m30?.audit_completions)} | pricing=${cell(m30?.pricing_viewers)} | checkout_starts=${cell(m30?.checkout_starts)} | verified_live_payments=${cell(m30?.successful_live_payments)} | verified_unique_customers=${cell(m30?.unique_paying_customers)} | entitled_accounts=${cell(m30?.entitled_accounts) !== 'Unknown' ? cell(m30?.entitled_accounts) : cell(m30?.entitled_paid_users)} | verified_paid_crm=${cell(m30?.verified_paid_customers_crm)} | non_customer_entitlements=${cell(m30?.non_customer_entitlements)} | reason=${m30?.non_customer_reason?.value || 'n/a'} | verified_revenue=${cell(m30?.live_revenue)}`
  );
  const a30 = opts.snapshot?.windows?.['30d']?.stripe?.attribution;
  if (a30) {
    t.push(
      `Stripe 30d: attributed_live_payments=${stripe30.attributedLivePayments} | verified_external_customers=${stripe30.verifiedExternalCustomers} | verified_external_revenue=${stripe30.verifiedExternalRevenue} | owner_self_or_smoke=${stripe30.ownerSelfPayments} | unverified_unattributed=${stripe30.unverifiedPayments} | other_app=${a30.otherAppLivePayments ?? '?'} | account_wide_live_paid=${a30.accountWideLivePaidSessions ?? '?'} (diagnostic only)`
    );
  }
  t.push(`Audit start-to-completion (site-wide GA4): ${COHORT_CONVERSION_UNAVAILABLE}`);
  const cookRates = cohortConversionLines(dist.cohort || emptyCohort());
  if ((dist.cohort?.sameCohortTracking || '') === 'crm_prospect_status') {
    t.push(
      `COOK-001 same-cohort (CRM): Start→Complete ${cookRates.startToComplete}; Send→Click ${cookRates.sendToClick}; Click→Start ${cookRates.clickToStart}; Complete→Signup ${cookRates.completeToSignup}; Signup→Checkout ${cookRates.signupToCheckout}; Checkout→Paid ${cookRates.checkoutToPaid}; Send→Paid ${cookRates.sendToPaid}.`
    );
  }
  t.push('Do not divide raw site-wide audit_completed by audit_started. COOK-001 rates use CRM status progression only.');
  t.push('Experiment-attributed paid conversions: Unknown unless CRM outreach status = customer');
  t.push(
    'A $9.99 live charge is not verified external revenue unless product attribution AND external-customer checks pass. Current verified external revenue baseline is $0.00.'
  );
  t.push('');

  t.push('ACQUISITION ACTION');
  t.push('--------------------');
  t.push(`Distribution executed: ${dist.executed && (dist.sesAcceptedThisRun || 0) > 0 ? 'yes' : 'no'}`);
  t.push(`Distribution attempted: ${dist.distributionAttempted ? 'yes' : 'no'}`);
  t.push(`Audience/channel: ${dist.audience} / ${dist.channel}`);
  t.push(`Attributed visits: ${dist.attributedVisits}`);
  t.push(`Activations: ${dist.activations}`);
  t.push(`Checkout starts: ${dist.checkoutStarts}`);
  t.push(`Newly attributed external customers (this run): ${dist.newCustomersThisRun}`);
  t.push(`Verified revenue: ${dist.verifiedRevenue}`);
  t.push(
    `Channel owner approval (new distribution channel): ${dist.blockingApproval ? 'BLOCKING - ' : ''}${dist.requiredOwnerApproval}`
  );
  t.push(
    `CRM Approvals queue: ${
      isDeliverabilitySafetyPaused(dist)
        ? `AUTOMATIC ACQUISITION: SAFETY_PAUSED — ${dist.automaticPauseReason}`
        : dist.controlledRecoveryActive
          ? `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (step ${dist.controlledRecoveryStep ?? 1}, max ${dist.controlledRecoveryDailyCap ?? dist.effectiveDailyCapacity ?? 2}/day; configured ceiling ${dist.dailyLimit ?? 100})`
          : isAcquisitionRunning(dist)
            ? 'AUTOMATIC ACQUISITION: RUNNING — owner action NONE'
            : Number(dist.needsApproval ?? 0) > 0
              ? `ACTION REQUIRED — ${dist.needsApproval} need approval`
              : 'No drafts waiting'
    }`
  );
  t.push(`Exact action prepared: ${dist.exactActionPrepared}`);
  const funnel = dist.outreachFunnel || emptyDistribution().outreachFunnel;
  t.push('COOK-001 outreach funnel (CRM; a draft is not distribution):');
  t.push(`  PROSPECTS EVALUATED: ${dist.prospectsEvaluated ?? 0}`);
  t.push(`  SES ATTEMPTS (API calls): ${dist.sesAttemptedThisRun ?? dist.sendAttempts ?? 0}`);
  t.push(`  SES ACCEPTED TODAY: ${dist.sesAcceptedThisRun ?? dist.cohort?.emailsSent ?? 0}`);
  if ((dist.sesAcceptedThisRun || 0) <= 0 && dist.distributionAttempted) {
    t.push('  STATUS: DISTRIBUTION FAILED / BLOCKED');
  }
  const skipCounts = dist.skipReasonCounts || {};
  if (Object.keys(skipCounts).length) {
    t.push('  SKIPPED REASONS (all COOK-001 candidates this run):');
    for (const [code, n] of Object.entries(skipCounts).sort((a, b) => b[1] - a[1])) {
      t.push(`    ${code}: ${n}`);
    }
  } else if (Array.isArray(dist.skippedByReason) && dist.skippedByReason.length) {
    t.push(`  SKIPPED BY REASON: ${dist.skippedByReason.slice(0, 15).join('; ')}`);
  }
  if (dist.eligibleProspects != null) {
    t.push(`  ELIGIBLE PROSPECTS (run probe): ${dist.eligibleProspects}`);
  }
  const pipe = dist.pipeline || {};
  const crmOk = dist.crmSummaryOk;
  t.push(`  DRAFTS GENERATED (obs+subject, COOK-001): ${funnel.drafted}`);
  t.push(`  NEEDS APPROVAL (Admin queue): ${dist.needsApproval ?? dist.crmBoard?.needsApproval ?? 0}`);
  const inventoryReady = dist.inventory?.readyToSend ?? dist.crmBoard?.readyToSend ?? pipe.readyToSend ?? funnel.approved;
  const dispatchEligibleNow = dist.automaticPauseReason
    ? 0
    : pipelineMetric(pipe.eligibleNow, crmOk);
  const dispatchApprovedEligible = dist.automaticPauseReason
    ? 0
    : pipelineMetric(pipe.approvedEligibleNow, crmOk);
  t.push(`  READY INVENTORY (prep lane; not dispatch capacity): ${inventoryReady}`);
  t.push(`  RECENTLY SENT (last ${dist.crmBoard?.recentlySentWindowDays ?? 7}d): ${dist.sentLast7Days ?? dist.crmBoard?.recentlySent ?? 0}`);
  t.push(`  DISPATCH ELIGIBLE NOW (SES gates; 0 while safety-paused): ${dispatchEligibleNow}`);
  t.push(`  DISPATCH APPROVED ELIGIBLE NOW: ${dispatchApprovedEligible}`);
  if (dist.automaticPauseReason) {
    t.push(
      `  NOTE: Inventory may show ready drafts while effective dispatch capacity is 0 under ${dist.automaticPauseReason}.`
    );
  }
  t.push(`  BLOCKED BY COOLDOWN (approved): ${pipelineMetric(pipe.blockedByCooldown, crmOk)}`);
  t.push(`  BLOCKED BY EMAIL VALIDATION (approved): ${pipelineMetric(pipe.blockedByEmailValidation, crmOk)}`);
  t.push(`  BLOCKED BY QUALIFICATION (approved): ${pipelineMetric(pipe.blockedByQualification, crmOk)}`);
  t.push(`  BLOCKED BY SUPPRESSION (approved): ${pipelineMetric(pipe.blockedBySuppression, crmOk)}`);
  t.push(`  BLOCKED BY OTHER (approved): ${pipelineMetric(pipe.blockedByOther, crmOk)}`);
  t.push(`  DAILY REMAINING: ${pipelineMetric(pipe.dailyRemaining ?? dist.dailyRemaining, crmOk)} / limit ${pipe.dailyLimit ?? dist.deliverability?.dailyLimit ?? 100}`);
  t.push(`  EXPECTED TO ATTEMPT: ${pipelineMetric(pipe.expectedToAttempt, crmOk)}`);
  t.push(`  SENT LIFETIME (CRM): ${dist.lifetimeCrmSent ?? funnel.sent}`);
  t.push(`  DELIVERED: ${dist.deliveryTracking === 'NOT_TRACKED' ? 'NOT TRACKED' : funnel.delivered}`);
  if (dist.messageCounters) {
    const mc = dist.messageCounters;
    t.push(`  UNIQUE CONTACTED RECIPIENTS: ${mc.uniqueContactedRecipients ?? 'n/a'}`);
    t.push(`  INITIAL OUTREACH MESSAGES: ${mc.initialOutreachMessages ?? 'n/a'}`);
    t.push(`  FOLLOW-UP MESSAGES: ${mc.followUpMessages ?? 'n/a'}`);
    t.push(`  TOTAL SES-ACCEPTED MESSAGES: ${mc.totalSesAcceptedMessages ?? 'n/a'} (indexed ACQSESMSG: ${mc.indexedSesMessageRecords ?? 'n/a'})`);
    t.push(`  CONFIRMED DELIVERY EVENTS: ${mc.confirmedDeliveryEvents ?? 'n/a'}`);
    t.push(`  UNIQUE DELIVERED RECIPIENTS: ${mc.uniqueDeliveredRecipients ?? 'n/a'}`);
  }
  t.push(`  Delivery tracking: ${dist.deliveryTracking || (dist.deliveryTelemetryAvailable ? 'TRACKED' : 'NOT_TRACKED')}`);
  t.push(`  CLICKED today: ${dist.clicks?.today ?? 'NOT TRACKED'}`);
  t.push(`  CLICKED 7d: ${dist.clicks?.last7Days ?? 'NOT TRACKED'}`);
  t.push(`  CLICKED lifetime: ${dist.clicks?.lifetime ?? funnel.clicked}`);
  t.push(`  CONVERTED: ${funnel.converted}`);
  t.push(`Change deployed: ${ship.change}`);
  t.push(`Experiment: ${ship.experiment}`);
  t.push(`Production URL: ${ship.url}`);
  t.push(`Primary metric: ${ship.primaryMetric}`);
  t.push(`Attribution: ${ship.attribution}`);
  t.push(`Commit: ${ship.commit}`);
  t.push(`Amplify deployment: ${ship.amplify}`);
  t.push(`Production verification: ${ship.verification}`);
  t.push('Customer buckets:');
  t.push(`  Existing customers: ${dist.existingCustomers}`);
  t.push(`  Customers observed during the window: ${dist.customersObservedInWindow}`);
  t.push(`  Customers causally attributed to a specific experiment: ${dist.experimentAttributedCustomers}`);
  t.push(`  New customers acquired by the current run: ${dist.newCustomersThisRun}`);
  t.push('');

  t.push('NEXT ACTIONS');
  t.push('---------------');
  actions.forEach((a, i) => t.push(`${i + 1}. ${a}`));
  if (noteText) {
    t.push('');
    t.push('Agent notes:');
    t.push(noteText);
  }
  t.push('');

  t.push('TECHNICAL HEALTH');
  t.push('----------------');
  t.push(`Overall API/site: ${opts.health?.ok ? 'OK' : 'FAILED / unavailable'}`);
  for (const c of opts.health?.checks || []) {
    t.push(`- ${c.name}: ${c.ok ? 'ok' : 'FAIL'}`);
  }
  t.push(`GA4: ${opts.snapshot?.sources?.ga4 === 'ok' ? 'OK' : opts.snapshot?.sources?.ga4 ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`Stripe: ${opts.snapshot?.sources?.stripe === 'ok' ? 'OK' : opts.snapshot?.sources?.stripe ? 'ERROR' : 'UNAVAILABLE'}`);
  t.push(`SES send API: ${(dist.sesAttemptedThisRun || 0) >= 0 && dist.crmSummaryOk !== false ? 'OK' : 'UNAVAILABLE'}`);
  t.push('');
  t.push('GROWTH HEALTH');
  t.push('-------------');
  const stop = dist.lastRun?.stopReason || dist.stopReason || 'n/a';
  t.push(`Prospect discovery: ${Number(dist.lastRun?.discovered || 0) > 0 ? 'ACTIVE' : stop}`);
  t.push(`Contact discovery: ${stop}`);
  t.push(`Outbound inventory: ready=${dist.inventory?.readyToSend ?? dist.crmBoard?.readyToSend ?? 0}; needsApproval=${dist.needsApproval ?? 0}`);
  t.push(`SES delivery measurement: ${dist.deliveryTracking || (dist.deliveryTelemetryAvailable ? 'TRACKED' : 'NOT_TRACKED')}`);
  t.push(`Clicks today/7d/lifetime: ${dist.clicks?.today ?? '?'}/${dist.clicks?.last7Days ?? '?'}/${dist.clicks?.lifetime ?? dist.outreachFunnel?.clicked ?? '?'}`);
  t.push(`Audit activation (COOK-001): starts=${dist.cohortFunnel?.auditStarts ?? 0}; completes=${dist.cohortFunnel?.auditCompletions ?? 0}`);
  t.push(`Checkout conversion (site-wide 7d): ${cell(m7?.checkout_starts)} starts → ${cell(m7?.successful_live_payments)} paid`);
  t.push(
    `Reply tracking: ${dist.replyTracking || 'SES receiving → S3 → youtubebooster-inbound-mail → /api/public/acq/inbound (hello@youtubeboosterai.com)'}`
  );
  t.push('');

  t.push('DATA SOURCES');
  t.push('--------------');
  const crmSrc = opts.snapshot?.sources?.crm ?? 'unavailable';
  t.push(
    `GA4=${opts.snapshot?.sources?.ga4 ?? '?'}; Stripe=${opts.snapshot?.sources?.stripe ?? '?'}; Admin CRM entitlement=${crmSrc}`
  );
  t.push(
    'Stripe truth: only YouTubeBooster-attributed verified payments count. Account-wide Stripe is never product revenue. See docs/growth/STRIPE-PRODUCT-ALLOWLIST.md.'
  );
  t.push('Truth: GA4 is directional funnel signal.');
  t.push('');

  t.push('TECHNICAL DETAILS');
  t.push('--------------------');
  t.push(`UTC generatedAt: ${now.toISOString()}`);
  t.push(`ET calendar day: ${etDateParts(now).ymd}`);
  t.push(`GA4 data through: ${ga4Through || 'Unknown'}`);
  t.push(
    'Metric units: sessions=session_start events; audit_landing_sessions=pagePath sessions on audit landings; audit_*=raw event counts; payments/customers from Stripe.'
  );
  t.push('Top-events tables are display-only and must never feed the scoreboard.');
  if (windows['7d']?.topEvents?.length) {
    t.push('7d top events (display only):');
    for (const [n, c] of windows['7d'].topEvents) t.push(`  - ${n}: ${c}`);
  }
  if (windows['30d']?.topEvents?.length) {
    t.push('30d top events (display only):');
    for (const [n, c] of windows['30d'].topEvents) t.push(`  - ${n}: ${c}`);
  }
  t.push('Experiment log: docs/growth/EXPERIMENT-LOG.md');

  const text = t.join('\n');

  const shipRows = [
    ['Change deployed', ship.change],
    ['Experiment', ship.experiment],
    ['Production URL', ship.url],
    ['Primary metric', ship.primaryMetric],
    ['Attribution', ship.attribution],
    ['Commit', ship.commit],
    ['Amplify deployment', ship.amplify],
    ['Production verification', ship.verification]
  ]
    .map(
      ([k, v]) =>
        `<tr><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;width:180px;font-weight:600;color:#334155;">${escapeHtml(k)}</td><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;">${escapeHtml(v)}</td></tr>`
    )
    .join('');

  const autoOnHtml = isAcquisitionRunning(dist);
  const distLeadBg = dist.automaticPauseReason
    ? '#fee2e2'
    : !autoOnHtml && Number(dist.needsApproval ?? 0) > 0
      ? '#fef3c7'
      : dist.blockingApproval
        ? '#fef3c7'
        : dist.executed
          ? '#ecfdf5'
          : dist.distributionAttempted
            ? '#fee2e2'
            : '#f1f5f9';
  const distLeadBorder = dist.automaticPauseReason
    ? '#f87171'
    : !autoOnHtml && Number(dist.needsApproval ?? 0) > 0
      ? '#f59e0b'
      : dist.blockingApproval
        ? '#f59e0b'
        : dist.executed
          ? '#6ee7b7'
          : dist.distributionAttempted
            ? '#f87171'
            : '#cbd5e1';
  const distRows = [
    [
      'CRM Approvals queue',
      isDeliverabilitySafetyPaused(dist)
        ? `AUTOMATIC ACQUISITION: SAFETY_PAUSED — ${dist.automaticPauseReason}`
        : dist.controlledRecoveryActive && autoOnHtml
          ? `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (step ${dist.controlledRecoveryStep ?? 1}, max ${dist.controlledRecoveryDailyCap ?? dist.effectiveDailyCapacity ?? 2}/day; ceiling ${dist.dailyLimit ?? 100})`
          : autoOnHtml
            ? 'AUTOMATIC ACQUISITION: RUNNING — owner action NONE'
            : Number(dist.needsApproval ?? 0) > 0
              ? `ACTION REQUIRED — ${dist.needsApproval} need approval`
              : 'No drafts waiting'
    ],
    ...(autoOnHtml
      ? []
      : [['OPEN APPROVALS', String(dist.approvalsUrl || 'https://youtubeboosterai.com/admin/acquisition/approvals')]]),
    ['Distribution executed', dist.executed && (dist.sesAcceptedThisRun || 0) > 0 ? 'yes' : 'no'],
    ['Distribution attempted', dist.distributionAttempted ? 'yes' : 'no'],
    ['Audience/channel', `${dist.audience} / ${dist.channel}`],
    ['Attributed visits', String(dist.attributedVisits)],
    ['Activations', String(dist.activations)],
    ['Checkout starts', String(dist.checkoutStarts)],
    ['Newly attributed external customers (this run)', String(dist.newCustomersThisRun)],
    ['Verified revenue', String(dist.verifiedRevenue)],
    [
      'Channel owner approval (new distribution)',
      `${dist.blockingApproval ? 'BLOCKING - ' : ''}${dist.requiredOwnerApproval}`
    ],
    ['Existing customers', String(dist.existingCustomers)],
    ['Customers observed during the window', String(dist.customersObservedInWindow)],
    [
      'Customers causally attributed to a specific experiment',
      String(dist.experimentAttributedCustomers)
    ],
    ['New customers acquired by the current run', String(dist.newCustomersThisRun)],
    ['COOK-001 PROSPECTS EVALUATED', String(dist.prospectsEvaluated ?? 0)],
    ['COOK-001 SES ATTEMPTS', String(dist.sesAttemptedThisRun ?? dist.sendAttempts ?? 0)],
    ['COOK-001 DRAFTS GENERATED', String(dist.outreachFunnel?.drafted ?? 0)],
    ['COOK-001 NEEDS APPROVAL', String(dist.needsApproval ?? dist.crmBoard?.needsApproval ?? 0)],
    [
      'COOK-001 READY INVENTORY (prep; not dispatch)',
      String(dist.inventory?.readyToSend ?? dist.crmBoard?.readyToSend ?? dist.pipeline?.readyToSend ?? dist.outreachFunnel?.approved ?? 0)
    ],
    [
      `COOK-001 RECENTLY SENT (${dist.crmBoard?.recentlySentWindowDays ?? 7}d)`,
      String(dist.sentLast7Days ?? dist.crmBoard?.recentlySent ?? 0)
    ],
    [
      'COOK-001 DISPATCH ELIGIBLE NOW',
      dist.automaticPauseReason ? '0' : pipelineMetric(dist.pipeline?.eligibleNow, dist.crmSummaryOk)
    ],
    [
      'COOK-001 DISPATCH APPROVED ELIGIBLE NOW',
      dist.automaticPauseReason
        ? '0'
        : pipelineMetric(dist.pipeline?.approvedEligibleNow, dist.crmSummaryOk)
    ],
    ['COOK-001 BLOCKED BY COOLDOWN (approved)', pipelineMetric(dist.pipeline?.blockedByCooldown, dist.crmSummaryOk)],
    [
      'COOK-001 BLOCKED BY EMAIL VALIDATION (approved)',
      pipelineMetric(dist.pipeline?.blockedByEmailValidation, dist.crmSummaryOk)
    ],
    [
      'COOK-001 BLOCKED BY QUALIFICATION (approved)',
      pipelineMetric(dist.pipeline?.blockedByQualification, dist.crmSummaryOk)
    ],
    [
      'COOK-001 BLOCKED BY SUPPRESSION (approved)',
      pipelineMetric(dist.pipeline?.blockedBySuppression, dist.crmSummaryOk)
    ],
    ['COOK-001 BLOCKED BY OTHER (approved)', pipelineMetric(dist.pipeline?.blockedByOther, dist.crmSummaryOk)],
    ['COOK-001 SES ACCEPTED TODAY', String(dist.sesAcceptedThisRun ?? dist.cohort?.emailsSent ?? 0)],
    ['COOK-001 SENT LIFETIME (CRM)', String(dist.lifetimeCrmSent ?? dist.outreachFunnel?.sent ?? 0)],
    ...(dist.messageCounters
      ? [
          [
            'COOK-001 Reconciled messages',
            `unique contacted ${dist.messageCounters.uniqueContactedRecipients ?? 'n/a'} · initial ${dist.messageCounters.initialOutreachMessages ?? 'n/a'} · follow-ups ${dist.messageCounters.followUpMessages ?? 'n/a'} · total SES accepted ${dist.messageCounters.totalSesAcceptedMessages ?? 'n/a'} · confirmed delivery events ${dist.messageCounters.confirmedDeliveryEvents ?? 'n/a'} · unique delivered ${dist.messageCounters.uniqueDeliveredRecipients ?? 'n/a'}`
          ]
        ]
      : []),
    ['COOK-001 DELIVERED', dist.deliveryTracking === 'NOT_TRACKED' ? 'NOT TRACKED' : String(dist.outreachFunnel?.delivered ?? 'Unknown')],
    ['COOK-001 Delivery tracking', String(dist.deliveryTracking || 'NOT_TRACKED')],
    ['COOK-001 CLICKED today', String(dist.clicks?.today ?? 'NOT TRACKED')],
    ['COOK-001 CLICKED 7d', String(dist.clicks?.last7Days ?? 'NOT TRACKED')],
    ['COOK-001 CLICKED lifetime', String(dist.clicks?.lifetime ?? dist.outreachFunnel?.clicked ?? 'Unknown')],
    ['COOK-001 CONVERTED', String(dist.outreachFunnel?.converted ?? 0)]
  ]
    .map(
      ([k, v]) =>
        `<tr><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;width:220px;font-weight:600;color:#334155;">${escapeHtml(k)}</td><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;">${escapeHtml(v)}</td></tr>`
    )
    .join('');

  const crmBoardHtml = (() => {
    const needs = Number(dist.needsApproval ?? 0) || 0;
    const autoOn = isAcquisitionRunning(dist);
    const paused = isDeliverabilitySafetyPaused(dist);
    const recovery = dist.controlledRecoveryActive === true && autoOn && !paused;
    const bg = paused ? '#fee2e2' : !autoOn && needs > 0 ? '#fef3c7' : recovery ? '#eff6ff' : '#ecfdf5';
    const border = paused ? '#f87171' : !autoOn && needs > 0 ? '#f59e0b' : recovery ? '#60a5fa' : '#6ee7b7';
    const title = paused
      ? 'AUTOMATIC ACQUISITION: SAFETY_PAUSED'
      : recovery
        ? `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (STEP ${dist.controlledRecoveryStep ?? 1})`
        : autoOn
          ? 'AUTOMATIC ACQUISITION: RUNNING'
          : needs > 0
            ? 'MAX — ACTION REQUIRED'
            : 'OWNER ACTION';
    const msg = paused
      ? String(dist.automaticPauseReason)
      : recovery
        ? `Effective max ${dist.controlledRecoveryDailyCap ?? dist.effectiveDailyCapacity ?? 2}/day (configured ceiling ${dist.dailyLimit ?? 100}). Immediate stop on any new adverse event. Owner action required: NONE.`
        : autoOn
          ? 'Owner action required: NONE'
          : dist.crmActionMessage ||
            (needs > 0
              ? `${needs} outreach drafts waiting for approval.`
              : 'No action required.');
    const url = dist.approvalsUrl || 'https://youtubeboosterai.com/admin/acquisition/approvals';
    return `<div style="margin:0 0 20px;padding:16px 18px;background:${bg};border:1px solid ${border};border-radius:8px;">
      <div style="font-size:17px;font-weight:700;">${escapeHtml(title)}</div>
      <div style="margin-top:8px;font-size:15px;">${escapeHtml(msg)}</div>
      ${!autoOn && needs > 0 ? `<div style="margin-top:12px;"><a href="${escapeHtml(url)}" style="color:#1d4ed8;font-weight:700;">OPEN APPROVALS</a></div>` : ''}
      <div style="margin-top:12px;font-size:14px;color:#334155;">
        Needs approval <b>${needs}</b> · Ready to send <b>${escapeHtml(String(dist.crmBoard?.readyToSend ?? dist.pipeline?.readyToSend ?? dist.outreachFunnel?.approved ?? 0))}</b> · Recently sent (${escapeHtml(String(dist.crmBoard?.recentlySentWindowDays ?? 7))}d) <b>${escapeHtml(String(dist.sentLast7Days ?? dist.crmBoard?.recentlySent ?? 0))}</b> · Drafts generated <b>${escapeHtml(String(dist.outreachFunnel?.drafted ?? 0))}</b>
      </div>
    </div>`;
  })();

  const warnHtml = warnings.length
    ? `<h2 style="font-size:18px;margin:28px 0 10px;color:#9a3412;">Data quality</h2>
       <ul style="margin:0;padding:12px 12px 12px 32px;background:#fff7ed;border:1px solid #fdba74;border-radius:8px;font-size:15px;line-height:1.55;color:#9a3412;">
         ${warnings.map((w) => `<li style="margin:0 0 6px;">${escapeHtml(w)}</li>`).join('')}
       </ul>`
    : '';

  const scoreRow = (label, range, m) => `
    <tr>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;font-weight:600;">${escapeHtml(label)}<div style="font-size:13px;font-weight:400;color:#64748b;">${escapeHtml(range)}</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.sessions))}<div style="font-size:12px;color:#64748b;">sessions</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.qualified_landing_sessions))}<div style="font-size:12px;color:#64748b;">sessions</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.audit_starts))}<div style="font-size:12px;color:#64748b;">events</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.audit_completions))}<div style="font-size:12px;color:#64748b;">events</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.pricing_viewers))}<div style="font-size:12px;color:#64748b;">events</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.checkout_starts))}<div style="font-size:12px;color:#64748b;">events</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.successful_live_payments))}<div style="font-size:12px;color:#64748b;">payments</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.unique_paying_customers))}<div style="font-size:12px;color:#64748b;">customers</div></td>
      <td style="padding:10px 12px;border-bottom:1px solid #e5e7eb;text-align:right;">${escapeHtml(cell(m?.live_revenue))}<div style="font-size:12px;color:#64748b;">usd</div></td>
    </tr>`;

  const expCards = classified.length
    ? classified
        .map((ex) => {
          const copy = experimentCopy(ex, opts.snapshot);
          const decisionColor =
            ex.decision === 'Due - not evaluated'
              ? '#b91c1c'
              : ex.decision === 'Awaiting approval'
                ? '#b45309'
                : ex.decision === 'Inconclusive'
                  ? '#a16207'
                  : '#166534';
          return `<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 12px;border:1px solid #e2e8f0;border-radius:8px;border-collapse:separate;">
            <tr><td style="padding:14px 16px;">
              <div style="font-size:17px;font-weight:700;">${escapeHtml(ex.id || ex.idLine)}</div>
              <div style="margin-top:6px;font-size:15px;"><b>Decision:</b> <span style="color:${decisionColor};font-weight:700;">${escapeHtml(ex.decision)}</span></div>
              <div style="margin-top:8px;font-size:14px;line-height:1.5;color:#334155;">
                <div><b>Stage:</b> ${escapeHtml(copy.stage)}</div>
                <div><b>Status:</b> ${escapeHtml(ex.status)}</div>
                <div><b>Eligible traffic:</b> ${escapeHtml(copy.eligible)}</div>
                <div><b>Primary result:</b> ${escapeHtml(copy.primary)}</div>
                <div><b>Sample:</b> ${escapeHtml(copy.sample)}</div>
                <div><b>Evaluation date:</b> ${escapeHtml(ex.evalDateLabel || ex.evalDate || 'n/a')}</div>
              </div>
            </td></tr>
          </table>`;
        })
        .join('')
    : '<p style="font-size:15px;">(none marked active)</p>';

  const healthRows = (opts.health?.checks || [])
    .map(
      (c) =>
        `<tr><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;">${escapeHtml(c.name)}</td><td style="padding:8px 12px;border-bottom:1px solid #e5e7eb;">${c.ok ? 'OK' : 'FAIL'}</td></tr>`
    )
    .join('');

  const html = `<!DOCTYPE html>
<html>
<head><meta charset="UTF-8"><meta http-equiv="Content-Type" content="text/html; charset=UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>${escapeHtml(subject)}</title></head>
<body style="margin:0;padding:0;background:#e2e8f0;font-family:Segoe UI,Arial,sans-serif;color:#0f172a;font-size:16px;line-height:1.5;">
  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#e2e8f0;">
    <tr><td align="center" style="padding:24px 12px;">
      <table role="presentation" width="840" cellpadding="0" cellspacing="0" style="width:840px;max-width:840px;background:#ffffff;border:1px solid #cbd5e1;border-radius:12px;">
        <tr><td style="padding:22px 28px;background:#0f172a;color:#fff;border-radius:12px 12px 0 0;">
          <div style="font-size:22px;font-weight:700;line-height:1.3;">YouTubeBooster AI - Growth report</div>
          <div style="font-size:14px;opacity:0.9;margin-top:6px;">${escapeHtml(et.date)} ${escapeHtml(et.time)} ${escapeHtml(et.zone)}</div>
          <div style="margin-top:14px;font-size:14px;">
            <a href="https://youtubeboosterai.com/" style="color:#93c5fd;text-decoration:none;margin-right:16px;">Open site</a>
            <a href="https://youtubeboosterai.com/admin/orders" style="color:#93c5fd;text-decoration:none;">Admin orders</a>
          </div>
        </td></tr>
        <tr><td style="padding:24px 28px 32px;">
          ${crmBoardHtml}
          <h2 style="font-size:18px;margin:0 0 10px;">Today</h2>
          <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 16px;border:1px solid #cbd5e1;border-radius:8px;border-collapse:separate;font-size:15px;">
            <tr>
              <td style="padding:10px 12px;">SES accepted today<br/><b>${escapeHtml(String(dist.sesAcceptedThisRun ?? cohort.emailsSent))}</b></td>
              <td style="padding:10px 12px;">Clicks<br/><b>${escapeHtml(String(cohort.auditClicks))}</b></td>
              <td style="padding:10px 12px;">Audits<br/><b>${escapeHtml(String(cohort.auditStarts))}/${escapeHtml(String(cohort.auditCompletions))}</b></td>
              <td style="padding:10px 12px;">Signups<br/><b>${escapeHtml(String(cohort.signups))}</b></td>
              <td style="padding:10px 12px;">Customers<br/><b>${escapeHtml(String(cohort.verifiedCustomers))}</b></td>
              <td style="padding:10px 12px;">Revenue<br/><b>$${escapeHtml(Number(cohort.verifiedRevenue || 0).toFixed(2))}</b></td>
            </tr>
          </table>
          <h2 style="font-size:18px;margin:0 0 10px;">Deliverability</h2>
          ${deliv.rolling30d ? `<p style="margin:0 0 6px;font-size:14px;"><strong>Rolling 30d (enforcement):</strong> ${escapeHtml(deliv.rolling30d)}</p>` : ''}
          ${deliv.lifetimeHistorical ? `<p style="margin:0 0 6px;font-size:14px;color:#475569;"><strong>Lifetime (historical only):</strong> ${escapeHtml(deliv.lifetimeHistorical)}</p>` : ''}
          <p style="margin:0 0 16px;font-size:15px;">Bounce ${escapeHtml(deliv.bounceRate)} · Complaint ${escapeHtml(deliv.complaintRate)} · Unsubscribe ${escapeHtml(deliv.unsubscribeRate)} · Daily limit ${escapeHtml(String(deliv.dailyLimit))}${deliv.effectiveDailyCapacity != null ? ` · Effective capacity ${escapeHtml(String(deliv.effectiveDailyCapacity))}` : ''} · Next ramp: ${escapeHtml(deliv.nextRampDecision)}</p>
          <h2 style="font-size:18px;margin:0 0 10px;">Decision</h2>
          <p style="margin:0;padding:16px 18px;background:#ecfdf5;border:1px solid #6ee7b7;border-radius:8px;font-size:16px;line-height:1.55;white-space:pre-wrap;">${escapeHtml(decision)}</p>

          <h2 style="font-size:18px;margin:28px 0 10px;">Experiment results</h2>
          ${expCards}
          <p style="margin:8px 0 0;font-size:14px;color:#475569;">${escapeHtml(EXP_OVERLAP_POLICY.summary)} ${escapeHtml(exp004OverlapNote(classified))}</p>

          ${warnHtml}

          <h2 style="font-size:18px;margin:28px 0 10px;">Scoreboard</h2>
          <p style="margin:0 0 8px;font-size:15px;color:#334155;"><b>GA4 data through:</b> ${escapeHtml(throughLabel)}</p>
          <p style="margin:0 0 8px;font-size:14px;color:#475569;">${escapeHtml(AUDIT_LANDING_DEFINITION)}</p>
          <p style="margin:0 0 12px;font-size:14px;color:#475569;">Audit metrics are raw GA4 <b>events</b>. Stripe shows <b>verified YouTubeBooster-attributed</b> payments and customers only. Account-wide Stripe is never this product's revenue.</p>
          <div style="overflow-x:auto;">
          <table cellpadding="0" cellspacing="0" style="width:100%;border-collapse:collapse;font-size:14px;min-width:720px;">
            <thead>
              <tr style="background:#f1f5f9;">
                <th align="left" style="padding:10px 12px;">Window</th>
                <th align="right" style="padding:10px 12px;">Sessions</th>
                <th align="right" style="padding:10px 12px;">Audit landing sessions</th>
                <th align="right" style="padding:10px 12px;">Audit starts</th>
                <th align="right" style="padding:10px 12px;">Audit completions</th>
                <th align="right" style="padding:10px 12px;">Pricing</th>
                <th align="right" style="padding:10px 12px;">Checkout starts</th>
                <th align="right" style="padding:10px 12px;">Live payments</th>
                <th align="right" style="padding:10px 12px;">Unique customers</th>
                <th align="right" style="padding:10px 12px;">Net revenue</th>
              </tr>
            </thead>
            <tbody>
              ${scoreRow('7d', range7.rangeLabel, m7)}
              ${scoreRow('30d', range30.rangeLabel, m30)}
            </tbody>
          </table>
          </div>
          <p style="margin:12px 0 0;font-size:14px;color:#334155;">
            Audit start-to-completion (site-wide GA4): <b>Unavailable</b> (raw events are not same-cohort).
            COOK-001 Start→Complete: <b>${escapeHtml(cohortConversionLines(cohort).startToComplete)}</b>
            ${(cohort.sameCohortTracking || '') === 'crm_prospect_status' ? ' (CRM prospect status / yb_oid)' : ''}.
            Experiment-attributed paid: <b>${escapeHtml(String(dist.experimentAttributedCustomers ?? 'Unknown'))}</b>.
            Paid to entitled within 24h: <b>${
              opts.snapshot?.sources?.crm === 'ok'
                ? escapeHtml(
                    opts.snapshot?.windows?.['7d']?.crm?.paidToEntitledWithin24h == null
                      ? 'Unknown (missing entitlement timestamps)'
                      : String(opts.snapshot.windows['7d'].crm.paidToEntitledWithin24h)
                  )
                : 'Unavailable - Admin CRM required'
            }</b>.
          </p>
          <p style="margin:8px 0 0;font-size:14px;color:#334155;">
            Stripe 30d - attributed live payments: <b>${escapeHtml(stripe30.attributedLivePayments)}</b>;
            verified external customers: <b>${escapeHtml(stripe30.verifiedExternalCustomers)}</b>;
            verified external revenue: <b>${escapeHtml(stripe30.verifiedExternalRevenue)}</b>;
            owner/self or smoke: <b>${escapeHtml(stripe30.ownerSelfPayments)}</b>;
            unverified/unattributed: <b>${escapeHtml(stripe30.unverifiedPayments)}</b>.
          </p>

          <h2 style="font-size:18px;margin:28px 0 10px;">Acquisition action</h2>
          <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="margin:0 0 16px;border:1px solid ${distLeadBorder};background:${distLeadBg};border-radius:8px;border-collapse:separate;font-size:15px;">
            ${distRows}
          </table>
          <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="border:1px solid #e2e8f0;border-radius:8px;border-collapse:separate;font-size:15px;">
            ${shipRows}
          </table>

          <h2 style="font-size:18px;margin:28px 0 10px;">Next actions</h2>
          <ol style="margin:0;padding-left:22px;font-size:15px;line-height:1.55;">
            ${actions.map((a) => `<li style="margin:0 0 8px;">${escapeHtml(a)}</li>`).join('')}
          </ol>
          ${noteText ? `<p style="margin:16px 0 0;font-size:14px;color:#475569;"><b>Agent notes:</b> ${escapeHtml(noteText)}</p>` : ''}

          <h2 style="font-size:18px;margin:28px 0 10px;">Production health</h2>
          <p style="margin:0 0 8px;font-size:15px;"><b>Overall:</b> ${opts.health?.ok ? 'OK' : 'FAILED / unavailable'}</p>
          <table cellpadding="0" cellspacing="0" style="width:100%;border-collapse:collapse;font-size:15px;">
            <tbody>${healthRows || '<tr><td style="padding:8px 12px;">(unavailable)</td></tr>'}</tbody>
          </table>

          <h2 style="font-size:18px;margin:28px 0 10px;">Data sources</h2>
          <p style="margin:0;font-size:15px;line-height:1.5;">
            GA4=${escapeHtml(opts.snapshot?.sources?.ga4 ?? '?')};
            Stripe=${escapeHtml(opts.snapshot?.sources?.stripe ?? '?')};
            Admin CRM entitlement=${escapeHtml(opts.snapshot?.sources?.crm ?? 'unavailable')}.
            Verified YouTubeBooster Stripe only. Account-wide Stripe is diagnostic, not product revenue.
          </p>

          <p style="margin:24px 0 0;font-size:13px;color:#64748b;line-height:1.45;">
            UTC: ${escapeHtml(now.toISOString())}. Scoreboard uses explicit event maps, never truncated top-event tables.
          </p>
        </td></tr>
      </table>
    </td></tr>
  </table>
</body>
</html>`;

  return {
    subject,
    text,
    html,
    decision,
    warnings,
    consistency,
    experiments: classified,
    nextEval: nextFuture,
    windows,
    et,
    ga4Through,
    ship,
    dist
  };
}

export { formatLongDateEt, parseActiveExperiments };
