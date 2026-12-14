#!/usr/bin/env node
/**
 * Compose a full Admin growth-run email from snapshot + health + experiment log, then send via SES.
 *
 * Usage:
 *   node scripts/growth/compose-and-send-growth-email.mjs
 *   node scripts/growth/compose-and-send-growth-email.mjs --notes "..."
 *   node scripts/growth/compose-and-send-growth-email.mjs --dry-run
 *   node scripts/growth/compose-and-send-growth-email.mjs --subject-prefix "[TEST] YouTubeBooster Growth Report"
 *
 * Optional flags:
 *   --notes "..."     Extra agent notes
 *   --notes-file path
 *   --decision "..."  Overrides default Decision section
 *   --snapshot path   Default: latest docs/growth/snapshots/funnel-*.json
 *   --dry-run         Print body to stdout; do not send
 *   --preview-dir path  Write text+html previews
 *   --shipped         Mark that a production change shipped this run
 *   --ship-file path  JSON: change, experiment, url, primaryMetric, attribution, commit, amplify, verification, kind
 *   --distribution-file path  JSON acquisition lead: executed, channel, audience, attributedVisits, activations, checkoutStarts, newCustomersThisRun, existingCustomers, customersObservedInWindow, experimentAttributedCustomers, verifiedRevenue, requiredOwnerApproval, blockingApproval, exactActionPrepared
 *   --subject-prefix  Override subject prefix
 *   --force-email     Send even if today's Admin report was already sent (ET)
 */
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import {
  getAdminReportSentToday,
  markAdminReportSentToday,
  releaseAdminReportClaim,
  tryClaimAdminReportSlot
} from './lib/admin-report-once.mjs';
import { composeGrowthReport } from './lib/compose-report.mjs';
import { parseActiveExperiments } from './lib/experiment-report.mjs';
import { loadCrmAcquisitionSummary } from './lib/load-crm-acquisition.mjs';
import { validateGrowthReportConsistency } from './lib/report-consistency.mjs';
import { loadSsmSecretsIntoEnv } from './load-ssm-secrets-into-env.mjs';
import { etDateParts } from './lib/time.mjs';
import { sendAdminGrowthEmail } from './notify-admin-email.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.join(__dirname, '../..');
const SNAP_DIR = path.join(ROOT, 'docs/growth/snapshots');
const LOG_PATH = path.join(ROOT, 'docs/growth/EXPERIMENT-LOG.md');

function parseArgs(argv) {
  const out = {
    notes: '',
    notesFile: null,
    decision: '',
    snapshot: null,
    dryRun: false,
    previewDir: null,
    shipped: false,
    shipFile: null,
    evaluationsFile: null,
    distributionFile: null,
    subjectPrefix: 'YouTubeBooster Growth',
    skipCollect: false,
    forceEmail: false,
    resumeClaimId: null
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--notes') out.notes = argv[++i] ?? '';
    else if (a === '--notes-file') out.notesFile = argv[++i];
    else if (a === '--decision') out.decision = argv[++i] ?? '';
    else if (a === '--snapshot') out.snapshot = argv[++i];
    else if (a === '--dry-run') out.dryRun = true;
    else if (a === '--preview-dir') out.previewDir = argv[++i];
    else if (a === '--shipped') out.shipped = true;
    else if (a === '--ship-file') out.shipFile = argv[++i];
    else if (a === '--evaluations-file') out.evaluationsFile = argv[++i];
    else if (a === '--distribution-file') out.distributionFile = argv[++i];
    else if (a === '--subject-prefix') out.subjectPrefix = argv[++i] ?? out.subjectPrefix;
    else if (a === '--skip-collect') out.skipCollect = true;
    else if (a === '--force-email') out.forceEmail = true;
    else if (a === '--resume-claim') out.resumeClaimId = argv[++i] ?? null;
  }
  return out;
}

function latestSnapshotPath() {
  if (!fs.existsSync(SNAP_DIR)) return null;
  const files = fs
    .readdirSync(SNAP_DIR)
    .filter((f) => /^funnel-\d{4}-\d{2}-\d{2}\.json$/.test(f))
    .sort();
  if (!files.length) return null;
  return path.join(SNAP_DIR, files[files.length - 1]);
}

function runHealth() {
  const r = spawnSync(process.execPath, [path.join(__dirname, 'check-production-health.mjs')], {
    encoding: 'utf8',
    cwd: ROOT
  });
  try {
    return JSON.parse(r.stdout || '{}');
  } catch {
    return { ok: false, checks: [], parseError: true, exit: r.status };
  }
}

function ensureSnapshot() {
  loadSsmSecretsIntoEnv();
  const r = spawnSync(process.execPath, [path.join(__dirname, 'collect-funnel-snapshot.mjs')], {
    encoding: 'utf8',
    cwd: ROOT
  });
  if (r.status !== 0) {
    return { error: (r.stderr || r.stdout || '').slice(0, 500) };
  }
  try {
    return JSON.parse(r.stdout || '{}');
  } catch {
    return { error: 'snapshot stdout not JSON' };
  }
}

/** @deprecated use composeGrowthReport — kept for import compatibility in tests */
export function composeGrowthEmailBody(args) {
  const report = composeGrowthReport({
    snapshot: args.snapshot,
    health: args.health,
    experiments: args.experiments,
    notes: args.notes,
    generatedAt: args.generatedAt
  });
  return { text: report.text, html: report.html, subject: report.subject };
}

const invokedAsCli =
  process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href;

if (invokedAsCli) {
  (async () => {
  const args = parseArgs(process.argv.slice(2));
  const todayYmd = etDateParts().ymd;
  const resumeClaimId = args.resumeClaimId || process.env.GROWTH_REPORT_CLAIM_ID || null;
  let heldClaimId = null;
  if (!args.dryRun) {
    const claim = tryClaimAdminReportSlot({
      ymd: todayYmd,
      source: process.env.GROWTH_REPORT_SOURCE || 'compose-and-send',
      force: args.forceEmail === true,
      resumeClaimId: resumeClaimId || undefined
    });
    if (!claim.ok) {
      console.log(
        JSON.stringify({
          ok: true,
          skipped: true,
          reason: claim.ssmUnavailable
            ? claim.reason || 'ssm_unavailable'
            : 'admin_report_already_sent_today',
          ymd: todayYmd,
          prior: claim.record || null,
          source: claim.source || null,
          ssmUnavailable: claim.ssmUnavailable === true
        })
      );
      process.exit(0);
    }
    heldClaimId = claim.claim?.claimId || resumeClaimId || null;
  } else {
    const prior = getAdminReportSentToday(todayYmd);
    if (prior.alreadySent && !args.forceEmail) {
      console.log(
        JSON.stringify({
          ok: true,
          dryRun: true,
          note: 'prior report marker exists for today',
          prior: prior.record
        })
      );
    }
  }

  let notes = args.notes;
  if (args.notesFile) notes = fs.readFileSync(args.notesFile, 'utf8');

  const health = runHealth();
  let collectMeta = {};
  if (!args.skipCollect && !args.snapshot) {
    collectMeta = ensureSnapshot();
  }

  const snapPath = args.snapshot || latestSnapshotPath();
  let snapshot = null;
  if (snapPath && fs.existsSync(snapPath)) {
    snapshot = JSON.parse(fs.readFileSync(snapPath, 'utf8'));
  } else if (collectMeta?.error) {
    snapshot = { error: collectMeta.error, sources: {}, windows: {} };
  } else {
    snapshot = { error: 'missing snapshot', sources: {}, windows: {} };
  }

  const logMd = fs.existsSync(LOG_PATH) ? fs.readFileSync(LOG_PATH, 'utf8') : '';
  const experiments = parseActiveExperiments(logMd);
  const now = new Date();
  const ship = args.shipFile ? JSON.parse(fs.readFileSync(args.shipFile, 'utf8')) : undefined;
  const evaluations = args.evaluationsFile
    ? JSON.parse(fs.readFileSync(args.evaluationsFile, 'utf8'))
    : undefined;
  let distribution = args.distributionFile
    ? JSON.parse(fs.readFileSync(args.distributionFile, 'utf8'))
    : undefined;

  const crmSummary = await loadCrmAcquisitionSummary();
  if (crmSummary.ok) {
    const base = distribution || {};
    const needsApproval = Number(crmSummary.needsApproval ?? crmSummary.crmBoard?.needsApproval ?? 0) || 0;
    const approvalsUrl =
      crmSummary.crmBoard?.approvalsUrl || 'https://youtubeboosterai.com/admin/acquisition/approvals';
    const automaticSending = crmSummary.automaticSending === true;
    const crmDeliv = crmSummary.deliverability || base.deliverabilitySnapshot || null;
    const controlledRecoveryActive = crmDeliv?.controlledRecoveryActive === true || base.controlledRecoveryActive === true;
    const controlledRecoveryStep = crmDeliv?.controlledRecoveryStep ?? base.controlledRecoveryStep ?? null;
    const controlledRecoveryDailyCap = Number(crmDeliv?.controlledRecoveryDailyCap ?? base.controlledRecoveryDailyCap ?? 0) || null;
    const effectiveDailyCapacity =
      crmDeliv?.effectiveDispatchCapacity != null
        ? Number(crmDeliv.effectiveDispatchCapacity)
        : base.effectiveDailyCapacity;
    const fmtDelivPct = (v) =>
      v == null || !Number.isFinite(Number(v)) ? 'n/a (INSUFFICIENT_SAMPLE)' : `${(Number(v) * 100).toFixed(2)}%`;
    distribution = {
      ...base,
      outreachFunnel: {
        ...(base.outreachFunnel || {}),
        ...crmSummary.outreachFunnel
      },
      // Authoritative CRM pipeline — never leave ELIGIBLE NOW as Unknown when /summary works.
      pipeline: crmSummary.pipeline || base.pipeline || null,
      crmBoard: crmSummary.crmBoard || base.crmBoard || null,
      inventory: crmSummary.inventory || base.inventory || null,
      lastRun: crmSummary.lastRun || base.lastRun || null,
      needsApproval,
      sentToday: crmSummary.sentToday ?? base.sentToday,
      sentLast7Days: crmSummary.sentLast7Days ?? base.sentLast7Days,
      dailyLimit: crmSummary.dailyLimit ?? base.dailyLimit,
      dailyRemaining: crmSummary.dailyRemaining ?? base.dailyRemaining,
      dailyCapReached: crmSummary.dailyCapReached === true || base.dailyCapReached === true,
      crmSummaryOk: true,
      automaticSending,
      sendingMode: crmSummary.sendingMode || base.sendingMode,
      dryRun: crmSummary.dryRun === true,
      automaticPauseReason: crmSummary.automaticPauseReason ?? null,
      controlledRecoveryActive,
      controlledRecoveryStep,
      controlledRecoveryDailyCap,
      effectiveDailyCapacity,
      acquisitionMode: crmSummary.automaticPauseReason && /DELIVERABILITY|SAFETY/i.test(crmSummary.automaticPauseReason)
        ? 'SAFETY_PAUSED'
        : controlledRecoveryActive
          ? 'CONTROLLED_RECOVERY'
          : automaticSending
            ? 'NORMAL_AUTOMATIC'
            : 'PAUSED',
      deliverabilitySnapshot: crmDeliv,
      messageCounters: crmSummary.messageCounters || base.messageCounters || null,
      deliverability: crmDeliv
        ? {
            ...(base.deliverability || {}),
            measurementWindow: crmDeliv.measurementWindow || 'rolling_30d',
            rolling30d: `${crmDeliv.uniqueContacted ?? 0} contacted; unsub ${crmDeliv.uniqueUnsubscribed ?? 0} (${fmtDelivPct(crmDeliv.unsubscribeRate)}); bounce ${crmDeliv.uniqueBounced ?? 0} (${fmtDelivPct(crmDeliv.bounceRate)}); complaint ${crmDeliv.uniqueComplaints ?? 0} (${fmtDelivPct(crmDeliv.complaintRate)}); status=${crmDeliv.acquisitionStatus || 'n/a'}`,
            lifetimeHistorical: `${crmDeliv.lifetimeUniqueContacted ?? 0} contacted; unsub ${crmDeliv.lifetimeUniqueUnsubscribed ?? 0} (${fmtDelivPct(crmDeliv.lifetimeUnsubscribeRate)}); bounce ${crmDeliv.lifetimeUniqueBounced ?? 0} (${fmtDelivPct(crmDeliv.lifetimeBounceRate)}); complaint ${crmDeliv.lifetimeUniqueComplaints ?? 0}`,
            bounceRate: fmtDelivPct(crmDeliv.bounceRate),
            complaintRate: fmtDelivPct(crmDeliv.complaintRate),
            unsubscribeRate: fmtDelivPct(crmDeliv.unsubscribeRate),
            dailyLimit: crmSummary.dailyLimit ?? base.dailyLimit ?? 100,
            effectiveDailyCapacity: effectiveDailyCapacity ?? (crmSummary.dailyLimit ?? 100),
            nextRampDecision: controlledRecoveryActive
              ? `CONTROLLED_RECOVERY step ${controlledRecoveryStep ?? 1} — effective max ${controlledRecoveryDailyCap ?? effectiveDailyCapacity ?? 2}/day (configured ceiling ${crmSummary.dailyLimit ?? 100}); immediate stop on any new bounce/complaint/unsub`
              : base.deliverability?.nextRampDecision
          }
        : base.deliverability,
      sesRemaining: crmSummary.sesRemaining ?? base.sesRemaining,
      crmActionRequired: automaticSending ? false : needsApproval > 0,
      crmActionMessage: automaticSending
        ? crmSummary.automaticPauseReason
          ? `AUTOMATIC SENDING PAUSED — ${crmSummary.automaticPauseReason}`
          : controlledRecoveryActive
            ? `AUTOMATIC ACQUISITION: CONTROLLED_RECOVERY (step ${controlledRecoveryStep ?? 1}, max ${controlledRecoveryDailyCap ?? effectiveDailyCapacity ?? 2}/day)`
            : 'AUTOMATIC ACQUISITION: RUNNING'
        : needsApproval > 0
          ? `${needsApproval} outreach draft${needsApproval === 1 ? '' : 's'} waiting for approval.`
          : 'No action required.',
      approvalsUrl,
      // Keep channel-level requiredOwnerApproval from distribution file when present;
      // do not invent a second approval CRM.
      skipReasonCountsAllCandidates:
        crmSummary.skipReasonCounts || base.skipReasonCountsAllCandidates || base.skipReasonCounts || {},
      deliveryTracking: crmSummary.deliveryTracking || base.deliveryTracking,
      deliveryTelemetryAvailable: crmSummary.deliveryTelemetryAvailable ?? base.deliveryTelemetryAvailable,
      emailDeliveryStatus: crmSummary.emailDeliveryStatus || base.emailDeliveryStatus || null,
      emailAcquisition: crmSummary.emailAcquisition || base.emailAcquisition || null,
      performanceGates: crmSummary.performanceGates || base.performanceGates || null,
      sesConfigSet: crmSummary.sesConfigSet || base.sesConfigSet || null,
      clicks: crmSummary.clicks || base.clicks || null,
      draftLifecycle: crmSummary.draftLifecycle || base.draftLifecycle || null,
      discoveryBlockers: crmSummary.discoveryBlockers || base.discoveryBlockers || null,
      cohortFunnel: crmSummary.cohortFunnel || base.cohortFunnel || null,
      personalizationFunnel: crmSummary.personalizationFunnel || base.personalizationFunnel || null,
      stopReason: crmSummary.stopReason || base.stopReason || null
    };
  } else if (!distribution) {
    distribution = undefined;
  } else {
    distribution = {
      ...distribution,
      crmSummaryOk: false,
      crmSummaryError: crmSummary.error || 'crm_unavailable'
    };
  }


  const lockPath = path.join(ROOT, 'docs/growth/strategy-lock.json');
  let strategyLock = undefined;
  if (fs.existsSync(lockPath)) {
    const raw = JSON.parse(fs.readFileSync(lockPath, 'utf8'));
    if (raw.status === 'LOCKED') {
      const etYmd = new Intl.DateTimeFormat('en-CA', {
        timeZone: raw.timezone || 'America/New_York',
        year: 'numeric',
        month: '2-digit',
        day: '2-digit'
      }).format(now);
      const start = Date.parse(`${raw.lockStartYmd}T12:00:00Z`);
      const today = Date.parse(`${etYmd}T12:00:00Z`);
      const day =
        Number.isFinite(start) && Number.isFinite(today)
          ? Math.max(1, Math.floor((today - start) / 86400000) + 1)
          : 1;
      strategyLock = { ...raw, lockDay: Math.min(day, raw.totalLockDays || 7), etYmd };
    }
  }

  const report = composeGrowthReport({
    snapshot,
    health,
    experiments,
    notes,
    decision: args.decision,
    shipped: args.shipped,
    ship,
    evaluations,
    distribution,
    strategyLock,
    generatedAt: now,
    subjectPrefix: args.subjectPrefix
  });

  if (args.previewDir) {
    fs.mkdirSync(args.previewDir, { recursive: true });
    fs.writeFileSync(path.join(args.previewDir, 'growth-report.txt'), report.text, 'utf8');
    fs.writeFileSync(path.join(args.previewDir, 'growth-report.html'), report.html, 'utf8');
    fs.writeFileSync(
      path.join(args.previewDir, 'growth-report.meta.json'),
      JSON.stringify(
        {
          subject: report.subject,
          warnings: report.warnings,
          decision: report.decision,
          et: report.et
        },
        null,
        2
      ),
      'utf8'
    );
  }

  if (args.dryRun) {
    console.log(report.subject);
    console.log('--- TEXT ---');
    console.log(report.text);
    process.exit(0);
  }

  let sesAccepted = false;
  try {
    const result = sendAdminGrowthEmail({
      subject: report.subject,
      body: report.text,
      htmlBody: report.html
    });
    sesAccepted = true;
    // Persist messageId before anything else so retries cannot duplicate after SES accept.
    const marker = markAdminReportSentToday({
      ymd: todayYmd,
      messageId: result.messageId,
      messageIds: result.messageIds,
      subject: result.subjectSent ?? report.subject,
      source: process.env.GROWTH_REPORT_SOURCE || 'compose-and-send',
      claimId: heldClaimId || undefined
    });
    console.log(
      JSON.stringify(
        {
          ok: true,
          messageId: result.messageId,
          messageIds: result.messageIds || (result.messageId ? [result.messageId] : []),
          recipients: result.recipients || (result.to ? [result.to] : []),
          subject: result.subjectSent ?? report.subject,
          snapshotPath: snapPath,
          warnings: report.warnings,
          activeExperiments: experiments.map((e) => e.idLine),
          dedupeMarked: marker
        },
        null,
        2
      )
    );
  } catch (e) {
    // Pre-SES failure: release claiming so an authorized retry can proceed.
    // After SES accept, release is a no-op when messageId is present.
    if (!sesAccepted && heldClaimId) {
      releaseAdminReportClaim({
        ymd: todayYmd,
        claimId: heldClaimId,
        source: process.env.GROWTH_REPORT_SOURCE || 'compose-and-send'
      });
    }
    console.error(JSON.stringify({ ok: false, error: e instanceof Error ? e.message : String(e) }));
    process.exit(1);
  }
  })().catch((e) => {
    console.error(JSON.stringify({ ok: false, error: e instanceof Error ? e.message : String(e) }));
    process.exit(1);
  });
}
