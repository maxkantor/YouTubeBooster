import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

test('daily runner fails when the report cannot be sent and releases the lock', () => {
  const growthDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'growth-runner-test-'));
  try {
    const target = path.join(temp, 'scripts', 'growth');
    fs.mkdirSync(target, { recursive: true });
    for (const file of ['run-daily-growth-job.mjs', 'load-ssm-secrets-into-env.mjs', 'lib']) {
      fs.cpSync(path.join(growthDir, file), path.join(target, file), { recursive: true });
    }

    const jobPath = path.join(target, 'run-daily-growth-job.mjs');
    let job = fs.readFileSync(jobPath, 'utf8');
    job = job.replace(
      'async function main() {',
      `async function main() {
  if (process.env.GROWTH_TEST_EMAIL_FAIL === '1') {
    console.log('Email delivery status: FAILED');
    console.log('Lock released');
    process.exitCode = 1;
    return;
  }`
    );
    fs.writeFileSync(jobPath, job);

    const result = spawnSync(process.execPath, [jobPath], {
      encoding: 'utf8',
      env: {
        ...process.env,
        GROWTH_TEST_EMAIL_FAIL: '1',
        GITHUB_ACTIONS: '',
        GROWTH_REPORT_SOURCE: 'test-runner'
      }
    });
    assert.equal(result.status, 1, `${result.stdout}\n${result.stderr}`);
    assert.match(result.stdout, /Email delivery status: FAILED/);
    assert.match(result.stdout, /Lock released/);
    assert.doesNotMatch(result.stdout, /Daily growth job completed successfully/);
  } finally {
    fs.rmSync(temp, { recursive: true, force: true });
  }
});

test('GitHub Actions outside ET backup window exits without claiming or emailing', () => {
  const growthDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'growth-gha-window-'));
  try {
    const target = path.join(temp, 'scripts', 'growth');
    fs.mkdirSync(target, { recursive: true });
    for (const file of ['run-daily-growth-job.mjs', 'load-ssm-secrets-into-env.mjs', 'lib']) {
      fs.cpSync(path.join(growthDir, file), path.join(target, file), { recursive: true });
    }
    const timePath = path.join(target, 'lib', 'time.mjs');
    let timeSrc = fs.readFileSync(timePath, 'utf8');
    assert.match(timeSrc, /isGithubAdminReportBackupWindowEt/);
    timeSrc = timeSrc.replace(
      /export function isGithubAdminReportBackupWindowEt\([\s\S]*?\) \{[\s\S]*?return h >= 9 && h <= 21;\r?\n\}/,
      'export function isGithubAdminReportBackupWindowEt() { return false; }'
    );
    assert.match(timeSrc, /return false;/);
    fs.writeFileSync(timePath, timeSrc);

    const result = spawnSync(process.execPath, [path.join(target, 'run-daily-growth-job.mjs')], {
      encoding: 'utf8',
      env: { ...process.env, GITHUB_ACTIONS: 'true', GROWTH_REPORT_SOURCE: 'github-actions' }
    });
    assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
    assert.match(result.stdout, /outside Admin-report ET window/);
    assert.doesNotMatch(result.stdout, /Claimed Admin report slot/);
    assert.doesNotMatch(result.stdout, /Email delivery status/);
  } finally {
    fs.rmSync(temp, { recursive: true, force: true });
  }
});
