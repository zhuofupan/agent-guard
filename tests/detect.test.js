const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');
const { DatabaseSync } = require('node:sqlite');
const detect = require('../src/detect.js');

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'agent-guard-test-'));

try {
  // 1. Path expansion & JSON config loading
  const env = {
    home: path.join(tmp, 'home'),
    localAppData: path.join(tmp, 'local'),
    appData: path.join(tmp, 'roaming'),
    baseDir: tmp,
  };
  assert.equal(detect.expandPath('~/.t3', env), path.join(env.home, '.t3'));
  assert.equal(detect.expandPath('%LOCALAPPDATA%/Claude', env), path.join(env.localAppData, 'Claude'));

  const cfgPath = path.join(tmp, 'config.json');
  fs.writeFileSync(cfgPath, JSON.stringify({
    directories: {
      t3: '~/custom-t3',
      antigravity: '~/custom-agy',
      codex: '~/custom-codex',
      workBuddy: ['~/wb1', '~/wb2'],
    },
  }));
  const loaded = detect.loadConfig(cfgPath, env);
  assert.equal(detect.resolveCodexPaths(loaded.config, loaded.env).sessionsDir, path.join(env.home, 'custom-codex', 'sessions'));
  assert.equal(detect.resolveT3Db(loaded.config, loaded.env), path.join(env.home, 'custom-t3', 'userdata', 'statev2.sqlite'));
  assert.equal(detect.resolveAntigravityDb(loaded.config, loaded.env), path.join(env.home, 'custom-agy', 'conversation_summaries.db'));
  assert.equal(detect.resolveWorkBuddyDbs(loaded.config, loaded.env).length, 2);

  // 2. T3 Code state detection
  const t3Dir = path.join(tmp, 't3', 'userdata');
  fs.mkdirSync(t3Dir, { recursive: true });
  const t3DbPath = path.join(t3Dir, 'statev2.sqlite');
  const t3Db = new DatabaseSync(t3DbPath);
  t3Db.exec(`
    CREATE TABLE orchestration_v2_projection_threads (
      thread_id TEXT PRIMARY KEY, title TEXT, updated_at TEXT, archived_at TEXT, deleted_at TEXT
    );
    CREATE TABLE orchestration_v2_projection_runs (
      run_id TEXT PRIMARY KEY, thread_id TEXT, ordinal INTEGER, status TEXT, requested_at TEXT, completed_at TEXT
    );
    CREATE TABLE orchestration_v2_projection_subagents (
      subagent_id TEXT PRIMARY KEY, status TEXT, updated_at TEXT, completed_at TEXT
    );
    CREATE TABLE workflow_runs (
      run_id TEXT PRIMARY KEY, status TEXT, updated_at TEXT, ended_at TEXT
    );
    INSERT INTO orchestration_v2_projection_threads VALUES
      ('t-running', 'Active T3 Thread', '2026-11-27T16:36:00.000Z', NULL, NULL),
      ('t-done', 'Completed T3 Thread', '2026-11-27T16:30:00.000Z', NULL, NULL),
      ('import:codex:old', 'Imported Idle', '2026-11-20T10:00:00.000Z', NULL, NULL);
    INSERT INTO orchestration_v2_projection_runs VALUES
      ('r1', 't-running', 1, 'running', '2026-11-27T16:35:00.000Z', NULL),
      ('r2', 't-done', 2, 'completed', '2026-11-27T16:28:00.000Z', '2026-11-27T16:30:00.000Z');
    INSERT INTO orchestration_v2_projection_subagents VALUES
      ('sub-1', 'running', '2026-11-27T16:36:05.000Z', NULL);
  `);
  t3Db.close();

  const t3Active = detect.t3State(true, t3DbPath);
  assert.equal(t3Active.rows.length, 2, 'skips pure imported idle sessions');
  assert.equal(t3Active.jobs, 1, 'counts running subagent');
  assert.equal(t3Active.rows.find(r => r.key === 't3:t-running').busy, true);
  assert.equal(t3Active.rows.find(r => r.key === 't3:t-done').busy, false);
  assert.equal(t3Active.rows.find(r => r.key === 't3:t-done').completionVersion, 2);

  // 3. Antigravity state detection
  const agyDir = path.join(tmp, 'agy');
  fs.mkdirSync(agyDir, { recursive: true });
  const agyDbPath = path.join(agyDir, 'conversation_summaries.db');
  const agyDb = new DatabaseSync(agyDbPath);
  agyDb.exec(`
    CREATE TABLE conversation_summaries (
      conversation_id TEXT PRIMARY KEY, title TEXT, preview TEXT, status TEXT,
      not_fully_idle NUMERIC, killed NUMERIC, step_count INTEGER,
      last_modified_time DATETIME, last_user_input_time DATETIME, parent_conversation_id TEXT
    );
    INSERT INTO conversation_summaries VALUES
      ('c-run', 'Running AGY', '', 'CASCADE_RUN_STATUS_RUNNING', 1, 0, 10, '2026-11-27 16:36:54.4539279+00:00', '2026-11-27 16:35:00+00:00', ''),
      ('c-idle', 'Finished AGY', '', 'CASCADE_RUN_STATUS_IDLE', 0, 0, 15, '2026-11-27 16:20:00+00:00', '2026-11-27 16:15:00+00:00', ''),
      ('c-sub', 'Child AGY', '', 'CASCADE_RUN_STATUS_RUNNING', 1, 0, 3, '2026-11-27 16:36:50+00:00', '2026-11-27 16:36:00+00:00', 'c-run'),
      ('c-empty', '', '', 'CASCADE_RUN_STATUS_IDLE', 0, 0, 0, '0001-01-01 00:00:00+00:00', '0001-01-01 00:00:00+00:00', '');
  `);
  agyDb.close();

  const agyActive = detect.antigravityState(true, agyDbPath);
  assert.equal(agyActive.rows.length, 2);
  assert.equal(agyActive.jobs, 1);
  assert.equal(agyActive.rows.find(r => r.key === 'antigravity:c-run').busy, true);
  assert.equal(agyActive.rows.find(r => r.key === 'antigravity:c-idle').completedAfterBusy, true);

  const agyStopped = detect.antigravityState(false, agyDbPath);
  assert.equal(agyStopped.rows.every(r => !r.busy), true);
  assert.equal(agyStopped.jobs, 0);

  console.log('All detect.js tests passed!');
} finally {
  fs.rmSync(tmp, { recursive: true, force: true });
}
