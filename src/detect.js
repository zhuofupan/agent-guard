const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const os = require('node:os');
const { DatabaseSync } = require('node:sqlite');
const { execFileSync } = require('node:child_process');

const log = message => process.stderr.write(message + '\n');

const DEFAULT_CONFIG = {
  nodePath: '',
  zstdPath: '',
  eventsLogPath: '',
  idleMinutes: 15,
  staleBusyHours: 6,
  codexBusyLookbackHours: 2,
  useTranscriptFallback: true,
  magpie: {
    enabled: true,
    host: '127.0.0.1',
    port: 3425,
  },
  directories: {
    codex: '~/.codex',
    claudeCode: '~/.claude',
    claudeDesktop: '%LOCALAPPDATA%',
    deepseekHarness: '~/.dsh',
    workBuddy: ['~/.workbuddy', '~/.workbuddy-ai'],
    t3: '~/.t3',
    antigravity: '~/.gemini/antigravity',
  },
};

function expandPath(raw, env = {}) {
  if (typeof raw !== 'string') return '';
  let text = raw.trim();
  if (!text) return '';
  const home = env.home || os.homedir();
  const localAppData = env.localAppData || process.env.LOCALAPPDATA || path.join(home, 'AppData', 'Local');
  const appData = env.appData || process.env.APPDATA || path.join(home, 'AppData', 'Roaming');
  if (text === '~') text = home;
  else if (text.startsWith('~/') || text.startsWith('~\\')) text = path.join(home, text.slice(2));
  text = text
    .replace(/%USERPROFILE%/gi, home)
    .replace(/%HOME%/gi, home)
    .replace(/%LOCALAPPDATA%/gi, localAppData)
    .replace(/%APPDATA%/gi, appData);
  const baseDir = env.baseDir || __dirname;
  return path.isAbsolute(text) ? path.normalize(text) : path.resolve(baseDir, text);
}

function loadConfig(configPath = process.env.AGENT_GUARD_CONFIG || path.join(__dirname, 'config.json'), env = {}) {
  let raw = {};
  try {
    if (fs.existsSync(configPath)) {
      raw = JSON.parse(fs.readFileSync(configPath, 'utf8')) || {};
    }
  } catch (error) {
    throw new Error(`配置文件读取失败 (${path.basename(configPath)}): ${error.message}`);
  }
  const mergedDirs = {
    ...DEFAULT_CONFIG.directories,
    ...(raw.directories && typeof raw.directories === 'object' ? raw.directories : {}),
  };
  const mergedMagpie = {
    ...DEFAULT_CONFIG.magpie,
    ...(raw.magpie && typeof raw.magpie === 'object' ? raw.magpie : {}),
  };
  const merged = {
    ...DEFAULT_CONFIG,
    ...raw,
    magpie: mergedMagpie,
    directories: mergedDirs,
  };
  const resolveEnv = { ...env, baseDir: path.dirname(configPath) };
  return { config: merged, env: resolveEnv, configPath };
}

function resolveCodexPaths(cfg, env) {
  const explicit = cfg.codexSessionsDir ? expandPath(cfg.codexSessionsDir, env) : '';
  const base = expandPath(cfg.directories?.codex || '', env);
  if (explicit) {
    return { sessionsDir: explicit, homeDir: path.dirname(explicit) };
  }
  if (!base) return { sessionsDir: '', homeDir: '' };
  if (path.basename(base).toLowerCase() === 'sessions') {
    return { sessionsDir: base, homeDir: path.dirname(base) };
  }
  return { sessionsDir: path.join(base, 'sessions'), homeDir: base };
}

function resolveClaudeCodeProjectsDir(cfg, env) {
  const base = expandPath(cfg.directories?.claudeCode || '', env);
  if (!base) return '';
  if (path.basename(base).toLowerCase() === 'projects') return base;
  return path.join(base, 'projects');
}

function resolveTranscriptDirs(cfg, env) {
  const dirs = [];
  if (Array.isArray(cfg.transcriptDirs) && cfg.transcriptDirs.length) {
    for (const item of cfg.transcriptDirs) {
      const p = expandPath(item, env);
      if (p) dirs.push(p);
    }
  } else {
    const claudeProjects = resolveClaudeCodeProjectsDir(cfg, env);
    const codex = resolveCodexPaths(cfg, env);
    if (claudeProjects) dirs.push(claudeProjects);
    if (codex.sessionsDir) dirs.push(codex.sessionsDir);
  }
  return [...new Set(dirs)];
}

function resolveClaudeDesktopRoots(cfg, env) {
  const raw = cfg.directories?.claudeDesktop;
  const bases = (Array.isArray(raw) ? raw : [raw]).map(item => expandPath(item || '', env)).filter(Boolean);
  const roots = [];
  const kinds = ['claude-code-sessions', 'local-agent-mode-sessions'];
  for (const base of bases) {
    const baseName = path.basename(base).toLowerCase();
    if (kinds.includes(baseName)) {
      roots.push(base);
      continue;
    }
    const directMatches = kinds.map(kind => path.join(base, kind)).filter(p => fs.existsSync(p));
    if (directMatches.length) {
      roots.push(...directMatches);
      continue;
    }
    for (const profile of ['Claude-3p', 'Claude']) {
      for (const kind of kinds) {
        roots.push(path.join(base, profile, kind));
      }
    }
  }
  return [...new Set(roots)];
}

function resolveDshPaths(cfg, env) {
  const base = expandPath(cfg.directories?.deepseekHarness || '', env);
  const projectionDir = cfg.dshProjectionDir
    ? expandPath(cfg.dshProjectionDir, env)
    : (base ? path.join(base, 'storages', 'session_projcache', 'sessions') : '');
  const sessionsDir = cfg.dshSessionsDir
    ? expandPath(cfg.dshSessionsDir, env)
    : (base ? path.join(base, 'sessions') : '');
  return { projectionDir, sessionsDir };
}

function resolveWorkBuddyDbs(cfg, env) {
  const raw = cfg.directories?.workBuddy;
  const list = (Array.isArray(raw) ? raw : [raw]).map(item => expandPath(item || '', env)).filter(Boolean);
  const dbs = [];
  for (const item of list) {
    const isFile = item.toLowerCase().endsWith('.db') || item.toLowerCase().endsWith('.sqlite');
    const file = isFile ? item : path.join(item, 'workbuddy.db');
    const folderName = path.basename(isFile ? path.dirname(item) : item).toLowerCase();
    const profile = folderName === '.workbuddy' ? 'desktop'
      : folderName === '.workbuddy-ai' ? 'ai'
      : folderName.replace(/^\./, '') || 'default';
    dbs.push({ profile, file });
  }
  return dbs;
}

function resolveT3Db(cfg, env) {
  const base = expandPath(cfg.directories?.t3 || '', env);
  if (!base) return '';
  if (base.toLowerCase().endsWith('.sqlite') || base.toLowerCase().endsWith('.db')) return base;
  const direct = path.join(base, 'statev2.sqlite');
  if (fs.existsSync(direct)) return direct;
  return path.join(base, 'userdata', 'statev2.sqlite');
}

function resolveAntigravityDb(cfg, env) {
  const base = expandPath(cfg.directories?.antigravity || '', env);
  if (!base) return '';
  if (base.toLowerCase().endsWith('.db') || base.toLowerCase().endsWith('.sqlite')) return base;
  const direct = path.join(base, 'conversation_summaries.db');
  if (fs.existsSync(direct)) return direct;
  const nested = path.join(base, 'antigravity', 'conversation_summaries.db');
  if (fs.existsSync(nested)) return nested;
  return direct;
}

function latestTranscriptTime(cfg, env) {
  if (!cfg.useTranscriptFallback) return 0;

  let latest = 0;
  for (const root of resolveTranscriptDirs(cfg, env)) {
    let entries;
    try {
      entries = fs.readdirSync(root, { withFileTypes: true, recursive: true });
    } catch (_) {
      continue;
    }
    for (const entry of entries) {
      if (!entry.isFile() || !entry.name.endsWith('.jsonl')) continue;
      const full = path.join(entry.parentPath || entry.path || root, entry.name);
      try {
        const stat = fs.statSync(full);
        if (stat.mtimeMs > latest) latest = stat.mtimeMs;
      } catch (_) {}
    }
  }
  return latest;
}

function codexBusySessions(cfg, env) {
  if (!cfg.useTranscriptFallback) return [];

  const { sessionsDir: root } = resolveCodexPaths(cfg, env);
  if (!root) return [];
  const cutoff = Date.now() - (cfg.codexBusyLookbackHours || 2) * 3600000;
  let entries;
  try {
    entries = fs.readdirSync(root, { withFileTypes: true, recursive: true });
  } catch (_) {
    return [];
  }

  const busy = [];
  for (const entry of entries) {
    if (!entry.isFile() || !entry.name.endsWith('.jsonl')) continue;
    const full = path.join(entry.parentPath || entry.path || root, entry.name);

    let stat;
    try {
      stat = fs.statSync(full);
    } catch (_) {
      continue;
    }
    if (stat.mtimeMs < cutoff) continue;

    let tail = '';
    try {
      const fd = fs.openSync(full, 'r');
      const size = fs.fstatSync(fd).size;
      const start = Math.max(0, size - 65536);
      const buffer = Buffer.alloc(size - start);
      fs.readSync(fd, buffer, 0, buffer.length, start);
      fs.closeSync(fd);
      tail = buffer.toString('utf8');
    } catch (_) {
      continue;
    }

    const lines = tail.split(/\r?\n/).filter(Boolean);
    let status = null;
    let edge = 0;
    let completed = 0;
    let ongoing = null;
    for (let i = lines.length - 1; i >= 0; i--) {
      let item;
      try {
        item = JSON.parse(lines[i]);
      } catch (_) {
        continue;
      }
      const payload = item && item.payload;
      if (!ongoing && payload?.turn_id && (item.type === 'token_usage_record' ||
        (item.type === 'event_msg' && payload.type === 'item_completed'))) {
        ongoing = { turn: payload.turn_id, edge: Date.parse(item.timestamp) || 0 };
      }
      if (item && item.type === 'event_msg' && payload) {
        if (['task_complete', 'turn_completed', 'turn_aborted'].includes(payload.type)) {
          status = 'idle';
          edge = Date.parse(item.timestamp) || 0;
          if (payload.type !== 'turn_aborted') completed = edge;
          break;
        }
        if (
          payload.type === 'user_message' ||
          payload.type === 'task_started' ||
          payload.type === 'turn_started' ||
          (payload.type === 'item_completed' &&
            payload.item &&
            payload.item.type === 'UserMessage')
        ) {
          status = 'busy';
          edge = Date.parse(item.timestamp) || 0;
          break;
        }
      }
      if (item && item.type === 'response_item' && payload && payload.role === 'user') {
        status = 'busy';
        edge = Date.parse(item.timestamp) || 0;
        break;
      }
    }

    const match = entry.name.match(
      /([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/
    );
    busy.push({
      key: `codex:${match ? match[1] : entry.name}`,
      last: stat.mtimeMs,
      busy: status === 'busy' || (!status && !!ongoing),
      edge: !status && ongoing ? ongoing.edge : edge,
      inferredTurn: !status ? ongoing?.turn : undefined,
      completed,
    });
  }

  return busy;
}

function runningProcesses() {
  const output = execFileSync(path.join(process.env.SystemRoot, 'System32/tasklist.exe'), ['/FO', 'CSV', '/NH'], {
    encoding: 'utf8', windowsHide: true, timeout: 5000,
  });
  const processes = [...output.matchAll(/^"([^"]+)","(\d+)",/gm)]
    .map(match => ({ image: match[1].toLowerCase(), pid: Number(match[2]) }));
  if (!processes.length) throw new Error('无法读取 Windows 进程状态');
  return processes;
}

function codexStopEvidence(sessions, pids, home) {
  if (!home) return;
  const pending = [...sessions.values()].filter(row => row.key.startsWith('codex:') && (row.busy || row.unknown));
  if (!pending.length) return;
  for (const [file, query, interpret] of [
    ['thread_history_1.sqlite', 'SELECT status, completed_at FROM thread_turns WHERE thread_id=? ORDER BY rollout_ordinal DESC LIMIT 1',
      (row, session) => ['completed', 'failed', 'interrupted'].includes(row.status) &&
        (session.inferredTurn || row.completed_at * 1000 >= session.edge) ? 'codex-turn-ended' : null],
    ['logs_2.sqlite', 'SELECT process_uuid, ts, ts_nanos FROM logs WHERE thread_id=? ORDER BY ts DESC, ts_nanos DESC, id DESC LIMIT 1',
      (row, session) => {
        const owner = /^pid:(\d+):/.exec(row.process_uuid || '');
        if (!owner || !(row.ts * 1000 + Math.floor(row.ts_nanos / 1000000) >= session.edge) || pids.has(Number(owner[1]))) return null;
        try { process.kill(Number(owner[1]), 0); }
        catch (error) { if (error.code === 'ESRCH') return 'codex-process-exited'; }
        return null;
      }],
  ]) {
    let db;
    try {
      db = new DatabaseSync(path.join(home, file), { readOnly: true });
      const lookup = db.prepare(query);
      const lookupTurn = file === 'thread_history_1.sqlite'
        ? db.prepare('SELECT status, completed_at FROM thread_turns WHERE thread_id=? AND turn_id=? ORDER BY rollout_ordinal DESC LIMIT 1')
        : null;
      for (const session of pending) {
        if (!session.busy && !session.unknown) continue;
        const id = session.key.slice(6);
        const row = lookupTurn && session.inferredTurn ? lookupTurn.get(id, session.inferredTurn) : lookup.get(id);
        const evidence = row && interpret(row, session);
        if (evidence) {
          Object.assign(session, { busy: false, unknown: false, evidence });
          if (evidence === 'codex-turn-ended' && row.status === 'completed')
            session.completed = Number(row.completed_at) * 1000 || 0;
        }
      }
    } catch (_) {
    } finally { if (db) db.close(); }
  }
}

function dshBusySessions(running, dshPaths) {
  if (!dshPaths.projectionDir) return [];
  let entries;
  try {
    entries = fs.readdirSync(dshPaths.projectionDir, { withFileTypes: true });
  } catch (_) {
    if (!running) return [];
    throw new Error('DeepSeek Harness 会话状态不可读');
  }

  const busy = [];
  for (const entry of entries) {
    if (!entry.isFile() || !/^session-.*\.json$/.test(entry.name)) continue;

    const full = path.join(dshPaths.projectionDir, entry.name);
    let stat;
    try {
      stat = fs.statSync(full);
    } catch (_) {
      if (_.code === 'ENOENT') continue;
      throw _;
    }

    let data;
    try {
      data = JSON.parse(fs.readFileSync(full, 'utf8'));
    } catch (_) {
      if (_.code === 'ENOENT') continue;
      throw new Error('DeepSeek Harness 会话状态无法确认');
    }

    const rows = data && data.record && data.record.rows;
    const turn = rows && rows.turnBoundary && rows.turnBoundary.val;
    const stats = rows && rows.sessionStats && rows.sessionStats.val;
    const goal = rows && rows.goal && rows.goal.val && rows.goal.val.current;
    const openTurn = turn && turn.openTurnStartSeq != null;
    const openStep = stats && stats.openStep != null;
    const goalActive =
      goal &&
      goal.status &&
      !['completed', 'blocked', 'cancelled', 'failed'].includes(String(goal.status).toLowerCase());

    const sid = entry.name.replace(/^session-/, '').replace(/\.json$/, '');
    const completionVersion = !openTurn && !openStep && !goalActive && turn?.lastStepBoundary?.kind === 'end'
      ? Number(turn.lastTurn) || 0 : 0;
    busy.push({
      key: `dsh:${sid}`,
      title: rows?.title?.val,
      last: stat.mtimeMs,
      busy: running && !!(openTurn || openStep || goalActive),
      completionVersion,
      completionNotBefore: Number(rows?.sessionListMetadata?.val?.lastPromptAt) || 0,
    });
  }

  return busy;
}

function latestDshActivityTime(dshPaths) {
  let latest = 0;
  for (const root of [dshPaths.sessionsDir, dshPaths.projectionDir]) {
    if (!root) continue;

    let entries;
    try {
      entries = fs.readdirSync(root, { withFileTypes: true, recursive: true });
    } catch (_) {
      continue;
    }

    for (const entry of entries) {
      if (!entry.isFile()) continue;
      if (!/\.(json|jsonl|zstd)$/.test(entry.name)) continue;
      const full = path.join(entry.parentPath || entry.path || root, entry.name);
      try {
        const stat = fs.statSync(full);
        if (stat.mtimeMs > latest) latest = stat.mtimeMs;
      } catch (_) {}
    }
  }
  return latest;
}

function zstdDecompressFile(file, cfg, env) {
  const configured = cfg.zstdPath ? expandPath(cfg.zstdPath, env) : '';
  const candidates = [configured, 'zstd'].filter(Boolean);
  let lastError;
  for (const executable of candidates) {
    try {
      return execFileSync(executable, ['-d', '-c', file], {
        encoding: 'utf8',
        maxBuffer: 128 * 1024 * 1024,
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'ignore'],
      });
    } catch (error) {
      lastError = error;
    }
  }
  throw lastError || new Error('zstd decompressor unavailable');
}

function dshPendingJobs(running, dshPaths, cfg, env) {
  if (!running || !dshPaths.sessionsDir) return [];

  let entries;
  try {
    entries = fs.readdirSync(dshPaths.sessionsDir, { withFileTypes: true, recursive: true });
  } catch (_) {
    throw new Error('DeepSeek Harness 后台任务状态不可读');
  }

  const pending = [];
  for (const entry of entries) {
    if (!entry.isFile() || !entry.name.endsWith('.jsonl.zstd')) continue;

    const full = path.join(entry.parentPath || entry.path || dshPaths.sessionsDir, entry.name);
    try {
      fs.statSync(full);
    } catch (_) {
      if (_.code === 'ENOENT') continue;
      throw _;
    }

    let text;
    try {
      text = zstdDecompressFile(full, cfg, env);
    } catch (error) {
      throw new Error('DeepSeek Harness 后台任务无法确认', { cause: error });
    }

    const openJobs = new Map();
    for (const line of text.split(/\r?\n/)) {
      if (!line.trim()) continue;
      let event;
      try {
        event = JSON.parse(line);
      } catch (_) {
        continue;
      }
      if (event.type === 'job/registered') {
        const data = event.data || {};
        if (data.jobId) openJobs.set(String(data.jobId), String(data.label || data.kind || 'job'));
      } else if (event.type === 'job/settled') {
        const data = event.data || {};
        if (data.jobId) openJobs.delete(String(data.jobId));
      }
    }

    for (const [jobId, label] of openJobs) {
      pending.push(`dsh:${path.basename(path.dirname(full))}:${jobId}:${label.slice(0, 80)}`);
    }
  }

  return pending;
}

function parseEvents(cfg, env) {
  const eventsPath = cfg.eventsLogPath ? expandPath(cfg.eventsLogPath, env) : '';
  if (!eventsPath) return [];
  let text = '';
  try {
    text = fs.readFileSync(eventsPath, 'utf8');
  } catch (error) {
    if (error.code === 'ENOENT') return [];
    throw new Error('Agent hook log unavailable', { cause: error });
  }
  const events = [];
  for (const line of text.split(/\r?\n/)) {
    if (!line.trim()) continue;
    try {
      const event = JSON.parse(line);
      if (event && typeof event.t === 'number') events.push(event);
    } catch (_) {}
  }
  return events;
}

function buildState(events, now, cfg) {
  const sessions = new Map();
  let lastActivity = 0;

  for (const event of events) {
    const sid = String(event.sid || 'default');
    const key = `${event.tool || 'unknown'}:${sid}`;
    let session = sessions.get(key);
    if (!session) {
      session = { busy: false, last: 0, tool: event.tool || 'unknown', sid };
      sessions.set(key, session);
    }
    session.last = Math.max(session.last, event.t);

    const name = String(event.event || '');
    if (['UserPromptSubmit', 'Stop', 'SessionEnd', 'SessionStart'].includes(name) && event.t >= (session.edge || 0)) {
      session.edge = event.t;
      session.busy = name === 'UserPromptSubmit';
      if (name === 'Stop') session.completed = event.t;
      else if (name === 'UserPromptSubmit') session.completed = 0;
    }

    if (event.t > lastActivity) lastActivity = event.t;
  }

  const staleMs = (cfg.staleBusyHours || 6) * 3600000;
  for (const session of sessions.values()) {
    if (session.tool !== 'claude' && session.busy && now.getTime() - session.last > staleMs) {
      session.busy = false;
    }
  }

  const busy = [...sessions.values()]
    .filter((s) => s.busy)
    .map((s) => `${s.tool}:${s.sid}`);

  return { sessions, lastActivity, busy };
}

function getMagpieJson(endpoint, magpieCfg) {
  return new Promise((resolve) => {
    const req = http.get(
      { host: magpieCfg.host || '127.0.0.1', port: Number(magpieCfg.port) || 3425, path: endpoint, timeout: 1500 },
      (res) => {
        if (res.statusCode !== 200) {
          res.resume();
          resolve(null);
          return;
        }
        let body = '';
        res.on('data', (chunk) => (body += chunk));
        res.on('error', () => resolve(null));
        res.on('end', () => {
          try {
            resolve(JSON.parse(body));
          } catch (_) {
            resolve(null);
          }
        });
      }
    );
    req.on('timeout', () => {
      req.destroy();
      resolve(null);
    });
    req.on('error', () => resolve(null));
  });
}

async function magpieLiveCount(cfg) {
  if (cfg.magpie && cfg.magpie.enabled === false) {
    return { count: 0, available: false, disabled: true };
  }
  const magpieCfg = cfg.magpie || DEFAULT_CONFIG.magpie;
  const [concurrency, snapshot] = await Promise.all([
    getMagpieJson('/v1/magpie/concurrency', magpieCfg),
    getMagpieJson('/v1/magpie/route-events/snapshot', magpieCfg),
  ]);
  return magpieState(concurrency, snapshot);
}

function magpieState(concurrency, snapshot) {
  const validCount = value => Number.isSafeInteger(value) && value >= 0;
  const concurrencyActive = concurrency
    ? Math.max(
        Number(concurrency.requests) || 0,
        Number(concurrency.waiting) || 0,
        Array.isArray(concurrency.active) ? concurrency.active.length : 0
      )
    : 0;
  const snapshotActive = snapshot
    ? Math.max(
        Number(snapshot.active) || 0,
        Array.isArray(snapshot.routes) ? snapshot.routes.length : 0
      )
    : 0;

  const available = !!(concurrency && validCount(concurrency.requests) && validCount(concurrency.waiting)
    && Array.isArray(concurrency.active) && snapshot && validCount(snapshot.active) && Array.isArray(snapshot.routes));
  return { count: concurrencyActive + snapshotActive, available };
}

function gatewayWarning(claude, dsh, magpie) {
  if (magpie.disabled) return null;
  return !magpie.available && (claude || dsh) ? 'Magpie 状态不可用 · 暂停自动关机' : null;
}

const workBuddyTerminal = new Set(['completed', 'archived', 'error', 'terminated', 'cancelled', 'canceled', 'failed', 'success', 'succeeded', 'skipped', 'stopped', 'aborted', 'timeout']);
const t3ActiveStatuses = new Set(['preparing', 'queued', 'starting', 'running', 'waiting']);
const t3WorkflowActiveStatuses = new Set(['pending', 'queued', 'starting', 'running', 'waiting']);
const antigravityIdleStatuses = new Set(['', 'cascade_run_status_idle', 'cascade_run_status_done', 'run_state_idle', 'idle', 'completed', 'cancelled', 'canceled', 'failed', 'error']);

function parseStampMs(value) {
  if (typeof value === 'number') return Number.isFinite(value) ? value : 0;
  if (typeof value !== 'string') return 0;
  const trimmed = value.trim();
  if (!trimmed || trimmed.startsWith('0001-01-01')) return 0;
  const normalized = trimmed.includes('T') ? trimmed : trimmed.replace(' ', 'T');
  const parsed = Date.parse(normalized.replace(/(\.\d{3})\d+/, '$1'));
  return Number.isFinite(parsed) && parsed > 946684800000 ? parsed : 0;
}

function t3State(running, dbPathOrHome = os.homedir()) {
  const file = dbPathOrHome.toLowerCase().endsWith('.sqlite') || dbPathOrHome.toLowerCase().endsWith('.db')
    ? dbPathOrHome
    : (fs.existsSync(path.join(dbPathOrHome, 'statev2.sqlite'))
      ? path.join(dbPathOrHome, 'statev2.sqlite')
      : path.join(dbPathOrHome, '.t3', 'userdata', 'statev2.sqlite'));
  if (!file) return { rows: [], jobs: 0, last: 0 };
  try { fs.statSync(file); }
  catch (error) {
    if (error.code === 'ENOENT') {
      if (running) throw new Error('T3 Code 已打开，但找不到本机会话库');
      return { rows: [], jobs: 0, last: 0 };
    }
    throw error;
  }
  const db = new DatabaseSync(file, { readOnly: true });
  const rows = [];
  let jobs = 0;
  let last = 0;
  try {
    db.exec('PRAGMA busy_timeout = 2000');
    const threadQuery = `
      WITH latest_runs AS (
        SELECT thread_id, ordinal, status AS run_status, requested_at, completed_at,
               ROW_NUMBER() OVER (PARTITION BY thread_id ORDER BY ordinal DESC) AS rn
        FROM orchestration_v2_projection_runs
      )
      SELECT t.thread_id, t.title, t.updated_at, r.ordinal, r.run_status, r.requested_at, r.completed_at
      FROM orchestration_v2_projection_threads t
      LEFT JOIN latest_runs r ON t.thread_id = r.thread_id AND r.rn = 1
      WHERE t.deleted_at IS NULL
        AND t.archived_at IS NULL
        AND (t.thread_id NOT LIKE 'import:%' OR r.run_status IS NOT NULL)
      ORDER BY t.updated_at DESC
    `;
    for (const row of db.prepare(threadQuery).all()) {
      const updatedMs = parseStampMs(row.updated_at);
      const requestedMs = parseStampMs(row.requested_at);
      const completedMs = parseStampMs(row.completed_at);
      const stamp = Math.max(updatedMs, requestedMs, completedMs);
      last = Math.max(last, stamp);
      const status = String(row.run_status || 'idle').toLowerCase();
      const busy = running && t3ActiveStatuses.has(status);
      const isCompleted = !busy && status === 'completed';
      rows.push({
        key: `t3:${row.thread_id}`,
        title: row.title,
        last: stamp,
        busy,
        completed: isCompleted ? (completedMs || updatedMs) : 0,
        completionVersion: isCompleted ? (Number(row.ordinal) || 0) : 0,
        completionNotBefore: requestedMs,
        completedAfterBusy: isCompleted,
      });
    }
    if (running) {
      for (const row of db.prepare('SELECT status, updated_at FROM orchestration_v2_projection_subagents WHERE completed_at IS NULL').all()) {
        if (t3ActiveStatuses.has(String(row.status || '').toLowerCase())) jobs++;
        last = Math.max(last, parseStampMs(row.updated_at));
      }
      for (const row of db.prepare('SELECT status, updated_at FROM workflow_runs WHERE ended_at IS NULL').all()) {
        if (t3WorkflowActiveStatuses.has(String(row.status || '').toLowerCase())) jobs++;
        last = Math.max(last, parseStampMs(row.updated_at));
      }
    }
  } finally {
    db.close();
  }
  return { rows, jobs, last };
}

function antigravityState(running, dbPathOrHome = os.homedir()) {
  const file = dbPathOrHome.toLowerCase().endsWith('.db') || dbPathOrHome.toLowerCase().endsWith('.sqlite')
    ? dbPathOrHome
    : (fs.existsSync(path.join(dbPathOrHome, 'conversation_summaries.db'))
      ? path.join(dbPathOrHome, 'conversation_summaries.db')
      : path.join(dbPathOrHome, '.gemini', 'antigravity', 'conversation_summaries.db'));
  if (!file) return { rows: [], jobs: 0, last: 0 };
  try { fs.statSync(file); }
  catch (error) {
    if (error.code === 'ENOENT') {
      if (running) throw new Error('Antigravity 已打开，但找不到本机会话库');
      return { rows: [], jobs: 0, last: 0 };
    }
    throw error;
  }
  const db = new DatabaseSync(file, { readOnly: true });
  const rows = [];
  let jobs = 0;
  let last = 0;
  try {
    db.exec('PRAGMA busy_timeout = 2000');
    const query = `
      SELECT conversation_id, title, preview, status, not_fully_idle, killed,
             step_count, last_modified_time, last_user_input_time, parent_conversation_id
      FROM conversation_summaries
      ORDER BY last_modified_time DESC
    `;
    for (const row of db.prepare(query).all()) {
      const modifiedMs = parseStampMs(row.last_modified_time);
      const userInputMs = parseStampMs(row.last_user_input_time);
      const stamp = Math.max(modifiedMs, userInputMs);
      if (stamp <= 0 && Number(row.step_count || 0) <= 0) continue;
      last = Math.max(last, stamp);
      const status = String(row.status || '').toLowerCase();
      const killed = Boolean(Number(row.killed));
      const notFullyIdle = Boolean(Number(row.not_fully_idle));
      const busy = running && !killed && (notFullyIdle || !antigravityIdleStatuses.has(status));
      const isChild = typeof row.parent_conversation_id === 'string' && row.parent_conversation_id.trim().length > 0;
      if (isChild) {
        if (busy) jobs++;
        continue;
      }
      const finished = !busy && !killed && Number(row.step_count || 0) > 0;
      rows.push({
        key: `antigravity:${row.conversation_id}`,
        title: (row.title && String(row.title).trim()) || (row.preview && String(row.preview).trim()) || null,
        last: stamp,
        busy,
        completedAfterBusy: finished,
        completionNotBefore: userInputMs,
      });
    }
  } finally {
    db.close();
  }
  return { rows, jobs, last };
}

function workBuddyState(running, dbsOrHome = os.homedir()) {
  const targets = Array.isArray(dbsOrHome)
    ? dbsOrHome
    : [
        { profile: 'desktop', file: path.join(dbsOrHome, '.workbuddy', 'workbuddy.db') },
        { profile: 'ai', file: path.join(dbsOrHome, '.workbuddy-ai', 'workbuddy.db') },
      ];
  const rows = [];
  let stores = 0;
  let jobs = 0;
  let last = 0;
  for (const { profile, file } of targets) {
    try { fs.statSync(file); }
    catch (error) { if (error.code === 'ENOENT') continue; throw error; }
    const db = new DatabaseSync(file, { readOnly: true });
    try {
      stores++;
      db.exec('BEGIN');
      for (const row of db.prepare('SELECT id, title, custom_title, status, created_at, updated_at, last_activity_at FROM sessions WHERE deleted_at IS NULL').all()) {
        const stamp = Math.max(Number(row.updated_at) || 0, Number(row.last_activity_at) || 0);
        last = Math.max(last, stamp);
        const status = String(row.status).toLowerCase();
        const busy = !workBuddyTerminal.has(status);
        rows.push({
          key: `workbuddy:${profile}/${row.id}`,
          title: row.custom_title || row.title,
          last: stamp,
          busy,
          completedAfterBusy: ['completed', 'success', 'succeeded'].includes(status),
          completionNotBefore: Number(row.created_at) || 0,
        });
      }
      for (const row of db.prepare('SELECT status, updated_at FROM automation_runs').all()) {
        if (!workBuddyTerminal.has(String(row.status).toLowerCase())) jobs++;
        last = Math.max(last, Number(row.updated_at) || 0);
      }
      jobs += Number(db.prepare('SELECT count(*) AS count FROM automation_runtime_state WHERE running IS NOT 0').get().count);
    } finally { db.close(); }
  }
  if (running && !stores) throw new Error('WorkBuddy 已打开，但找不到本机任务库');
  return { rows, jobs, last };
}

function claudeDesktopRows(now, running, roots) {
  const rows = [];
  let last = 0;
  for (const root of roots) {
    let entries;
    try { entries = fs.readdirSync(root, { recursive: true, withFileTypes: true }); }
    catch (error) { if (error.code === 'ENOENT') continue; throw error; }
    for (const entry of entries) {
      if (!entry.isFile() || !/^local_.*\.json$/.test(entry.name)) continue;
      const file = path.join(entry.parentPath || entry.path || root, entry.name);
      const stamp = fs.statSync(file).mtimeMs;
      last = Math.max(last, stamp);
      let info;
      try { info = JSON.parse(fs.readFileSync(file, 'utf8')); } catch (_) {}
      rows.push({
        key: `desktop:${entry.name.slice(6, -5)}`,
        title: info?.title,
        last: stamp,
        busy: false,
        unknown: running && stamp >= now - 86400000,
        cliSession: info?.cliSessionId,
        completionVersion: Number(info?.completedTurns) || 0,
        completionNotBefore: Number(info?.createdAt) || Date.parse(info?.createdAt) || 0,
      });
    }
  }
  return { rows, last };
}

function readCodexTitles(rows, home) {
  if (!home) return;
  const titles = new Map();
  try {
    for (const line of fs.readFileSync(path.join(home, 'session_index.jsonl'), 'utf8').split(/\r?\n/)) {
      try {
        const entry = JSON.parse(line);
        if (typeof entry.thread_name === 'string' && entry.thread_name.trim()) titles.set(entry.id, entry.thread_name.trim());
      } catch (_) {}
    }
  } catch (_) {}
  let db;
  try {
    db = new DatabaseSync(path.join(home, 'state_5.sqlite'), { readOnly: true });
    const lookup = db.prepare('SELECT name, title, preview, has_user_event FROM threads WHERE id = ?');
    for (const row of rows) {
      if (!row.key.startsWith('codex:')) continue;
      const id = row.key.slice(6);
      const thread = lookup.get(id);
      row.title = [thread?.name, titles.get(id), thread?.title, thread?.preview].find(text => typeof text === 'string' && text.trim());
      if (!row.title && (!thread || !thread.has_user_event)) row.hidden = !row.busy && !row.unknown;
    }
  } catch (_) {
  } finally { if (db) db.close(); }
}

function readClaudeTitle(sessionId, projectsDir) {
  if (!projectsDir || !/^[0-9a-f-]{36}$/i.test(sessionId)) return null;
  let projects;
  try { projects = fs.readdirSync(projectsDir, { withFileTypes: true }); } catch (_) { return null; }
  for (const project of projects) {
    if (!project.isDirectory()) continue;
    const file = path.join(projectsDir, project.name, sessionId + '.jsonl');
    try {
      const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
      for (let index = lines.length - 1; index >= 0; index--) {
        if (!lines[index].includes('"custom-title"')) continue;
        const event = JSON.parse(lines[index]);
        if (event.type === 'custom-title' && event.customTitle) return event.customTitle;
      }
    } catch (_) {}
  }
  return null;
}

async function snapshot() {
  const { config, env } = loadConfig();
  const now = new Date();
  const codexPaths = resolveCodexPaths(config, env);
  const claudeProjectsDir = resolveClaudeCodeProjectsDir(config, env);
  const dshPaths = resolveDshPaths(config, env);
  const wbDbs = resolveWorkBuddyDbs(config, env);
  const t3Db = resolveT3Db(config, env);
  const agyDb = resolveAntigravityDb(config, env);
  const desktopRoots = resolveClaudeDesktopRoots(config, env);

  const hooks = buildState(parseEvents(config, env), now, config);
  const processes = runningProcesses();
  const images = processes.map(process => process.image);
  const claude = images.some(image => /^claude(?:[- .].*)?\.exe$/.test(image) || image === 'claude.exe');
  const dsh = images.some(image => /^(deepseek harness|dsh desktop|dsh)\.exe$/.test(image));
  const workBuddy = images.some(image => /^work[ -]?buddy.*\.exe$/.test(image));
  const t3 = images.some(image => /^t3(?:[ -]?code)?(?: \(.*\))?\.exe$/.test(image));
  const antigravity = images.some(image => /^antigravity(?:[- .].*)?\.exe$/.test(image));
  const antigravityCli = antigravity || images.some(image => image === 'agy.exe');

  const unknown = [];
  let wb = { last: 0, rows: [], jobs: 0 };
  try { wb = workBuddyState(workBuddy, wbDbs); }
  catch (_) { unknown.push('WorkBuddy 任务状态无法确认'); }

  let t3Data = { last: 0, rows: [], jobs: 0 };
  if (t3Db) {
    try { t3Data = t3State(t3, t3Db); }
    catch (error) { unknown.push(error.message || 'T3 Code 任务状态无法确认'); }
  }

  let agyData = { last: 0, rows: [], jobs: 0 };
  if (agyDb) {
    try { agyData = antigravityState(antigravityCli, agyDb); }
    catch (error) { if (antigravity) unknown.push(error.message || 'Antigravity 任务状态无法确认'); }
  }

  let dshRows = [], dshJobs = [];
  try {
    dshRows = dshBusySessions(dsh, dshPaths);
    dshJobs = dshPendingJobs(dsh, dshPaths, config, env);
  } catch (error) { unknown.push(error.message); }

  const magpie = await magpieLiveCount(config);
  const warning = gatewayWarning(claude, dsh, magpie);
  if (warning) unknown.push(warning);

  let desktop = { rows: [], last: 0 };
  try { desktop = claudeDesktopRows(+now, claude && (!magpie.available || magpie.count > 0), desktopRoots); }
  catch (_) {}

  const codexRows = new Map(codexBusySessions(config, env).map(row => [row.key, row]));
  const sessions = new Map([...hooks.sessions].map(([key, row]) => {
    const codexCandidate = row.tool === 'codex' && row.busy;
    const local = codexRows.get(key);
    const expired = codexCandidate && !local && +now - row.last >= (config.idleMinutes || 15) * 60000;
    return [key, {
      key,
      last: row.last,
      edge: row.edge,
      completed: row.completed,
      unknown: !!expired,
      busy: row.busy && !expired && (row.tool !== 'claude' || claude || +now - row.last <= (config.staleBusyHours || 6) * 3600000),
    }];
  }));

  for (const row of [...codexRows.values(), ...dshRows, ...wb.rows, ...t3Data.rows, ...agyData.rows, ...desktop.rows]) {
    const old = sessions.get(row.key);
    const busy = row.key.startsWith('codex:') && old && (old.edge || 0) > (row.edge || 0) ? old.busy : row.busy;
    const completed = (old?.edge || 0) > (row.edge || 0) ? old?.completed : row.completed;
    sessions.set(row.key, { ...row, busy, completed, edge: Math.max(row.edge || 0, old?.edge || 0), last: Math.max(row.last, old?.last || 0) });
  }

  for (const row of desktop.rows) {
    if (!row.cliSession) continue;
    const hook = sessions.get(`claude:${row.cliSession}`);
    if (!hook?.completed) continue;
    if (!row.completionVersion) sessions.get(row.key).completed = hook.completed;
    hook.completed = 0;
  }

  for (const row of sessions.values()) {
    if (row.key.startsWith('claude:') && row.completed > +now - 120000)
      row.title = readClaudeTitle(row.key.slice(7), claudeProjectsDir);
  }

  codexStopEvidence(sessions, new Set(processes.map(process => process.pid)), codexPaths.homeDir);

  const last = Math.max(
    hooks.lastActivity,
    latestTranscriptTime(config, env),
    latestDshActivityTime(dshPaths),
    wb.last,
    t3Data.last,
    agyData.last,
    desktop.last
  );

  const history = new Map();
  const rows = [...sessions.values()].sort((first, second) => second.last - first.last).filter(row => {
    if (row.busy || row.last >= +now - 86400000) return true;
    const source = row.key.split(':', 1)[0];
    const count = history.get(source) || 0;
    history.set(source, count + 1);
    return count < 10;
  });

  rows.sort((first, second) => Number(second.busy) - Number(first.busy) || second.last - first.last);
  readCodexTitles(rows, codexPaths.homeDir);

  console.log(JSON.stringify({
    last: Math.ceil(last),
    rows: rows.map(row => ({
      ...row,
      title: typeof row.title === 'string' ? row.title.trim().slice(0, 300) : null,
      last: Math.ceil(row.last),
    })),
    jobs: dshJobs.length + wb.jobs + t3Data.jobs + agyData.jobs,
    magpie: magpie.count,
    magpieAvailable: magpie.available,
    uncertain: unknown.length ? unknown.join('；') : null,
  }));
}

if (require.main === module) snapshot().catch(error => { log(error.message); process.exitCode = 1; });

module.exports = {
  DEFAULT_CONFIG,
  expandPath,
  loadConfig,
  resolveCodexPaths,
  resolveClaudeCodeProjectsDir,
  resolveClaudeDesktopRoots,
  resolveDshPaths,
  resolveWorkBuddyDbs,
  resolveT3Db,
  resolveAntigravityDb,
  workBuddyState,
  t3State,
  antigravityState,
  magpieState,
  gatewayWarning,
  codexStopEvidence,
};
