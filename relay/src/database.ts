import { chmodSync, mkdirSync } from "node:fs";
import { dirname, isAbsolute, join, resolve } from "node:path";
import Database from "better-sqlite3";

export interface AnswerChoice {
  id: string;
  label: string;
}

export interface PendingQuestion {
  id: string;
  title: string;
  question: string;
  choices: AnswerChoice[];
  allowsFreeText: boolean;
  expiresAt: string;
}

export interface ActivityEvent {
  id: string;
  title: string;
  summary: string;
  createdAt: string;
  kind: "completed" | "stuck" | "screenshot";
  screenshotId?: string;
}

export interface ActiveTaskProgress {
  id: string;
  kind: "copilot" | "desktop";
  status: "queued" | "running";
  phase: string;
  message: string;
  output: string;
  actions: string[];
  createdAt: string;
  updatedAt: string;
}

export interface MobileCopilotSessionSummary {
  sessionId: string;
  isCurrent: boolean;
  taskCount: number;
  preview: string;
  startedAt: string;
  lastActivityAt: string;
}

export interface MobileCopilotSessionTask {
  id: string;
  instruction: string;
  status: string;
  summary: string | null;
  output: string;
  createdAt: string;
  completedAt: string | null;
}

export interface MobileCopilotSessionDetail {
  sessionId: string;
  isCurrent: boolean;
  totalTaskCount: number;
  offset: number;
  hasMore: boolean;
  tasks: MobileCopilotSessionTask[];
}

export interface MobileCopilotSessionsResult {
  currentSessionId: string | null;
  totalCount: number;
  sessions: MobileCopilotSessionSummary[];
}

export interface ClaimedCommand {
  id: string;
  kind: "copilot" | "desktop" | "screenshot";
  instruction?: string;
  sessionId?: string;
}

export interface ScreenshotRecord {
  id: string;
  fileName: string;
  sizeBytes: number;
  expiresAt: string;
}

export interface MobileDevicePresence {
  deviceId: string;
  deviceName: string;
  platform: string;
  createdAt: string;
  lastSeenAt: string | null;
}

type HostRow = { id: string };
type MobileRow = { id: string; host_id: string };
type MobilePresenceRow = {
  id: string;
  device_name: string;
  platform: string;
  created_at: string;
  last_seen_at: string | null;
};
type PairingRow = { host_id: string; expires_at: string };
type RequestRow = {
  id: string;
  title: string;
  question: string;
  choices_json: string;
  allows_free_text: number;
  status: "pending" | "answered" | "expired" | "cancelled";
  answer_text: string | null;
  choice_id: string | null;
  expires_at: string;
};
type RequestStatusRow = {
  status: "pending" | "answered" | "expired" | "cancelled";
  answer_text: string | null;
  choice_id: string | null;
};
type EventRow = {
  id: string;
  title: string;
  summary: string;
  created_at: string;
  kind: ActivityEvent["kind"];
  screenshot_id: string | null;
};
type ScreenshotRow = {
  id: string;
  file_name: string;
  size_bytes: number;
  expires_at: string;
};
type ExpiredScreenshotRow = { id: string; file_name: string };
type QueueCountRow = { count: number };
type CommandRow = {
  id: string;
  kind: "copilot" | "desktop" | "screenshot";
  instruction: string | null;
  session_id: string | null;
};
type ActiveTaskProgressRow = {
  id: string;
  kind: "copilot" | "desktop";
  status: "queued" | "running";
  phase: string | null;
  message: string | null;
  output: string | null;
  actions_json: string | null;
  created_at: string;
  updated_at: string | null;
};
type CopilotSessionSummaryRow = {
  session_id: string;
  task_count: number;
  preview: string | null;
  started_at: string;
  last_activity_at: string;
};
type CopilotSessionTaskRow = {
  id: string;
  instruction: string | null;
  status: string;
  summary: string | null;
  output: string | null;
  created_at: string;
  completed_at: string | null;
};
type PairingCountRow = { count: number };

export type PairingResult =
  | { kind: "paired"; hostId: string }
  | { kind: "invalid" }
  | { kind: "expired" }
  | { kind: "device-limit" };

export type AnswerResult =
  | "answered"
  | "not-found"
  | "expired"
  | "already-answered"
  | "invalid-answer";

export class RelayStore {
  private readonly database: InstanceType<typeof Database>;

  constructor(databasePath?: string) {
    const dataDirectory = process.env.DATA_DIR
      ? resolve(process.env.DATA_DIR)
      : resolve("data");
    const resolvedPath = databasePath
      ? databasePath === ":memory:" || isAbsolute(databasePath)
        ? databasePath
        : resolve(databasePath)
      : join(dataDirectory, "agentbridge.sqlite");

    if (resolvedPath !== ":memory:") {
      mkdirSync(dirname(resolvedPath), { recursive: true, mode: 0o700 });
    }

    this.database = new Database(resolvedPath);
    this.database.pragma("foreign_keys = ON");
    this.database.pragma("journal_mode = WAL");
    this.database.exec(`
      CREATE TABLE IF NOT EXISTS hosts (
        id TEXT PRIMARY KEY,
        token_hash TEXT NOT NULL UNIQUE,
        created_at TEXT NOT NULL,
        last_seen_at TEXT
      );
      CREATE TABLE IF NOT EXISTS pairing_codes (
        code_hash TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        expires_at TEXT NOT NULL,
        consumed_at TEXT
      );
      CREATE TABLE IF NOT EXISTS mobile_devices (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        token_hash TEXT NOT NULL UNIQUE,
        device_name TEXT NOT NULL,
        platform TEXT NOT NULL,
        push_token TEXT,
        created_at TEXT NOT NULL,
        last_seen_at TEXT
      );
      CREATE TABLE IF NOT EXISTS mobile_requests (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        title TEXT NOT NULL,
        question TEXT NOT NULL,
        choices_json TEXT NOT NULL,
        allows_free_text INTEGER NOT NULL,
        status TEXT NOT NULL,
        answer_text TEXT,
        choice_id TEXT,
        created_at TEXT NOT NULL,
        expires_at TEXT NOT NULL,
        answered_at TEXT
      );
      CREATE TABLE IF NOT EXISTS commands (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        mobile_device_id TEXT REFERENCES mobile_devices(id) ON DELETE SET NULL,
        kind TEXT NOT NULL,
        instruction TEXT,
        session_id TEXT,
        status TEXT NOT NULL,
        summary TEXT,
        created_at TEXT NOT NULL,
        started_at TEXT,
        completed_at TEXT,
        cancel_requested INTEGER NOT NULL DEFAULT 0
      );
      CREATE TABLE IF NOT EXISTS mcp_capabilities (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        command_id TEXT REFERENCES commands(id) ON DELETE CASCADE,
        token_hash TEXT NOT NULL UNIQUE,
        created_at TEXT NOT NULL,
        expires_at TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS command_progress (
        command_id TEXT PRIMARY KEY REFERENCES commands(id) ON DELETE CASCADE,
        phase TEXT NOT NULL,
        message TEXT NOT NULL,
        output TEXT NOT NULL DEFAULT '',
        actions_json TEXT NOT NULL DEFAULT '[]',
        updated_at TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS mobile_activity_cursors (
        mobile_device_id TEXT PRIMARY KEY REFERENCES mobile_devices(id) ON DELETE CASCADE,
        cleared_at TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS mobile_copilot_sessions (
        mobile_device_id TEXT PRIMARY KEY REFERENCES mobile_devices(id) ON DELETE CASCADE,
        session_id TEXT NOT NULL,
        created_at TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS activity_events (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        title TEXT NOT NULL,
        summary TEXT NOT NULL,
        kind TEXT NOT NULL,
        screenshot_id TEXT,
        created_at TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS screenshots (
        id TEXT PRIMARY KEY,
        host_id TEXT NOT NULL REFERENCES hosts(id) ON DELETE CASCADE,
        file_name TEXT NOT NULL,
        size_bytes INTEGER NOT NULL,
        created_at TEXT NOT NULL,
        expires_at TEXT NOT NULL
      );
      CREATE INDEX IF NOT EXISTS ix_mobile_devices_host
        ON mobile_devices(host_id);
      CREATE INDEX IF NOT EXISTS ix_mobile_requests_host_status
        ON mobile_requests(host_id, status, expires_at);
      CREATE INDEX IF NOT EXISTS ix_commands_host_status
        ON commands(host_id, status, created_at);
      CREATE INDEX IF NOT EXISTS ix_mcp_capabilities_expiry
        ON mcp_capabilities(expires_at);
      CREATE INDEX IF NOT EXISTS ix_activity_events_host_created
        ON activity_events(host_id, created_at);
      CREATE INDEX IF NOT EXISTS ix_screenshots_expiry
        ON screenshots(expires_at);
    `);

    const commandColumns = this.database.pragma("table_info(commands)") as Array<{
      name: string;
    }>;
    if (!commandColumns.some((column) => column.name === "session_id")) {
      this.database.exec("ALTER TABLE commands ADD COLUMN session_id TEXT");
    }
    if (!commandColumns.some((column) => column.name === "cancel_requested")) {
      this.database.exec(
        "ALTER TABLE commands ADD COLUMN cancel_requested INTEGER NOT NULL DEFAULT 0"
      );
    }

    const progressColumns = this.database.pragma("table_info(command_progress)") as Array<{
      name: string;
    }>;
    if (!progressColumns.some((column) => column.name === "actions_json")) {
      this.database.exec(
        "ALTER TABLE command_progress ADD COLUMN actions_json TEXT NOT NULL DEFAULT '[]'"
      );
    }

    const hostColumns = this.database.pragma("table_info(hosts)") as Array<{
      name: string;
    }>;
    if (!hostColumns.some((column) => column.name === "last_seen_at")) {
      this.database.exec("ALTER TABLE hosts ADD COLUMN last_seen_at TEXT");
    }

    const mobileDeviceColumns = this.database.pragma("table_info(mobile_devices)") as Array<{
      name: string;
    }>;
    if (!mobileDeviceColumns.some((column) => column.name === "last_seen_at")) {
      this.database.exec("ALTER TABLE mobile_devices ADD COLUMN last_seen_at TEXT");
    }

    if (resolvedPath !== ":memory:") {
      chmodSync(resolvedPath, 0o600);
    }
  }

  close(): void {
    this.database.close();
  }

  createHost(id: string, tokenHash: string, createdAt: string): void {
    this.database
      .prepare("INSERT INTO hosts (id, token_hash, created_at) VALUES (?, ?, ?)")
      .run(id, tokenHash, createdAt);
  }

  markHostSeen(hostId: string, seenAt: string): void {
    this.database
      .prepare("UPDATE hosts SET last_seen_at = ? WHERE id = ?")
      .run(seenAt, hostId);
  }

  markMobileDeviceSeen(deviceId: string, seenAt: string): void {
    this.database
      .prepare("UPDATE mobile_devices SET last_seen_at = ? WHERE id = ?")
      .run(seenAt, deviceId);
  }

  getHostLastSeenAt(hostId: string): string | null {
    return this.getRow<{ last_seen_at: string | null }>(
      "SELECT last_seen_at FROM hosts WHERE id = ?",
      hostId
    )?.last_seen_at ?? null;
  }

  getMobileDevicePresence(hostId: string): MobileDevicePresence[] {
    return this.getRows<MobilePresenceRow>(
      `SELECT id, device_name, platform, created_at, last_seen_at
       FROM mobile_devices WHERE host_id = ? ORDER BY created_at`,
      hostId
    ).map((device) => ({
      deviceId: device.id,
      deviceName: device.device_name,
      platform: device.platform,
      createdAt: device.created_at,
      lastSeenAt: device.last_seen_at
    }));
  }

  removeMobileDevice(hostId: string, deviceId: string): boolean {
    const result = this.database
      .prepare("DELETE FROM mobile_devices WHERE host_id = ? AND id = ?")
      .run(hostId, deviceId);
    return result.changes === 1;
  }

  createPairingCode(hostId: string, codeHash: string, expiresAt: string): void {
    const transaction = this.database.transaction(() => {
      this.database
        .prepare("DELETE FROM pairing_codes WHERE host_id = ? AND consumed_at IS NULL")
        .run(hostId);
      this.database
        .prepare(
          "INSERT INTO pairing_codes (code_hash, host_id, expires_at) VALUES (?, ?, ?)"
        )
        .run(codeHash, hostId, expiresAt);
    });
    transaction();
  }

  pairMobileDevice(input: {
    codeHash: string;
    deviceId: string;
    tokenHash: string;
    deviceName: string;
    platform: string;
    createdAt: string;
  }): PairingResult {
    const transaction = this.database.transaction((): PairingResult => {
      const pairing = this.getRow<PairingRow>(
        "SELECT host_id, expires_at FROM pairing_codes WHERE code_hash = ? AND consumed_at IS NULL",
        input.codeHash
      );
      if (!pairing) return { kind: "invalid" };
      if (Date.parse(pairing.expires_at) <= Date.parse(input.createdAt)) {
        this.database
          .prepare("DELETE FROM pairing_codes WHERE code_hash = ?")
          .run(input.codeHash);
        return { kind: "expired" };
      }

      const deviceCount = this.getRow<PairingCountRow>(
        "SELECT COUNT(*) AS count FROM mobile_devices WHERE host_id = ?",
        pairing.host_id
      );
      if ((deviceCount?.count ?? 0) >= 3) return { kind: "device-limit" };

      const consumed = this.database
        .prepare(
          "UPDATE pairing_codes SET consumed_at = ? WHERE code_hash = ? AND consumed_at IS NULL"
        )
        .run(input.createdAt, input.codeHash);
      if (consumed.changes !== 1) return { kind: "invalid" };

      this.database
        .prepare(
          `INSERT INTO mobile_devices
            (id, host_id, token_hash, device_name, platform, created_at)
           VALUES (?, ?, ?, ?, ?, ?)`
        )
        .run(
          input.deviceId,
          pairing.host_id,
          input.tokenHash,
          input.deviceName,
          input.platform,
          input.createdAt
        );
      return { kind: "paired", hostId: pairing.host_id };
    });
    return transaction();
  }

  getHostIdForTokenHash(tokenHash: string): string | undefined {
    return this.getRow<HostRow>(
      "SELECT id FROM hosts WHERE token_hash = ?",
      tokenHash
    )?.id;
  }

  createMcpCapability(input: {
    id: string;
    hostId: string;
    commandId?: string;
    tokenHash: string;
    createdAt: string;
    expiresAt: string;
  }): boolean {
    const transaction = this.database.transaction(() => {
      this.database
        .prepare("DELETE FROM mcp_capabilities WHERE expires_at <= ?")
        .run(input.createdAt);

      if (input.commandId) {
        const command = this.getRow<{ id: string }>(
          `SELECT id FROM commands
           WHERE id = ? AND host_id = ? AND kind = 'copilot' AND status = 'running'`,
          input.commandId,
          input.hostId
        );
        if (!command) return false;
      }

      this.database
        .prepare(
          `INSERT INTO mcp_capabilities
            (id, host_id, command_id, token_hash, created_at, expires_at)
           VALUES (?, ?, ?, ?, ?, ?)`
        )
        .run(
          input.id,
          input.hostId,
          input.commandId ?? null,
          input.tokenHash,
          input.createdAt,
          input.expiresAt
        );
      return true;
    });
    return transaction();
  }

  getHostIdForMcpCapabilityTokenHash(
    tokenHash: string,
    now: string
  ): string | undefined {
    return this.getRow<{ host_id: string }>(
      `SELECT capability.host_id
       FROM mcp_capabilities capability
       LEFT JOIN commands command ON command.id = capability.command_id
       WHERE capability.token_hash = ? AND capability.expires_at > ?
         AND (
           capability.command_id IS NULL OR
           (command.id IS NOT NULL AND command.host_id = capability.host_id
             AND command.kind = 'copilot' AND command.status = 'running')
         )`,
      tokenHash,
      now
    )?.host_id;
  }

  getMobileDeviceForTokenHash(
    tokenHash: string
  ): { id: string; hostId: string } | undefined {
    const row = this.getRow<MobileRow>(
      "SELECT id, host_id FROM mobile_devices WHERE token_hash = ?",
      tokenHash
    );
    return row ? { id: row.id, hostId: row.host_id } : undefined;
  }

  hasPairedMobileDevices(hostId: string): boolean {
    const row = this.getRow<QueueCountRow>(
      "SELECT COUNT(*) AS count FROM mobile_devices WHERE host_id = ?",
      hostId
    );
    return (row?.count ?? 0) > 0;
  }

  setPushToken(deviceId: string, hostId: string, pushToken: string): boolean {
    const result = this.database
      .prepare(
        "UPDATE mobile_devices SET push_token = ? WHERE id = ? AND host_id = ?"
      )
      .run(pushToken, deviceId, hostId);
    return result.changes === 1;
  }

  getPushTokens(hostId: string): string[] {
    return this.getRows<{ push_token: string }>(
      "SELECT push_token FROM mobile_devices WHERE host_id = ? AND push_token IS NOT NULL",
      hostId
    ).map((row) => row.push_token);
  }

  closeCopilotSession(mobileDeviceId: string): boolean {
    const result = this.database
      .prepare("DELETE FROM mobile_copilot_sessions WHERE mobile_device_id = ?")
      .run(mobileDeviceId);
    return result.changes === 1;
  }

  getMobileCopilotSessions(
    hostId: string,
    mobileDeviceId: string
  ): MobileCopilotSessionsResult {
    const currentSession = this.getRow<{ session_id: string }>(
      "SELECT session_id FROM mobile_copilot_sessions WHERE mobile_device_id = ?",
      mobileDeviceId
    );
    const totalCount = this.getRow<QueueCountRow>(
      `SELECT COUNT(DISTINCT session_id) AS count
       FROM commands
       WHERE host_id = ? AND mobile_device_id = ?
         AND kind = 'copilot' AND session_id IS NOT NULL`,
      hostId,
      mobileDeviceId
    );
    const currentSessionId = currentSession?.session_id ?? null;
    const sessions = this.getRows<CopilotSessionSummaryRow>(
      `SELECT c.session_id,
              COUNT(*) AS task_count,
              substr((
                SELECT c2.instruction FROM commands c2
                WHERE c2.host_id = c.host_id
                  AND c2.mobile_device_id = c.mobile_device_id
                  AND c2.session_id = c.session_id
                  AND c2.kind = 'copilot'
                ORDER BY c2.created_at, c2.id
                LIMIT 1
              ), 1, 160) AS preview,
              MIN(c.created_at) AS started_at,
              MAX(COALESCE(c.completed_at, c.created_at)) AS last_activity_at
       FROM commands c
       WHERE c.host_id = ? AND c.mobile_device_id = ?
         AND c.kind = 'copilot' AND c.session_id IS NOT NULL
       GROUP BY c.session_id
       ORDER BY last_activity_at DESC, c.session_id DESC`,
      hostId,
      mobileDeviceId
    ).map((session) => ({
      sessionId: session.session_id,
      isCurrent: session.session_id === currentSessionId,
      taskCount: session.task_count,
      preview: session.preview ?? "",
      startedAt: session.started_at,
      lastActivityAt: session.last_activity_at
    }));

    return {
      currentSessionId,
      totalCount: totalCount?.count ?? 0,
      sessions
    };
  }

  getMobileCopilotSessionDetail(
    hostId: string,
    mobileDeviceId: string,
    sessionId: string,
    offset: number,
    limit: number
  ): MobileCopilotSessionDetail | undefined {
    const totalTaskCount = this.getRow<QueueCountRow>(
      `SELECT COUNT(*) AS count
       FROM commands
       WHERE host_id = ? AND mobile_device_id = ?
         AND kind = 'copilot' AND session_id = ?`,
      hostId,
      mobileDeviceId,
      sessionId
    )?.count ?? 0;
    if (totalTaskCount === 0) return undefined;

    const currentSession = this.getRow<{ session_id: string }>(
      "SELECT session_id FROM mobile_copilot_sessions WHERE mobile_device_id = ?",
      mobileDeviceId
    );
    const tasks = this.getRows<CopilotSessionTaskRow>(
      `SELECT c.id, c.instruction, c.status, c.summary,
              COALESCE(p.output, '') AS output, c.created_at, c.completed_at
       FROM commands c
       LEFT JOIN command_progress p ON p.command_id = c.id
       WHERE c.host_id = ? AND c.mobile_device_id = ?
         AND c.kind = 'copilot' AND c.session_id = ?
       ORDER BY c.created_at DESC, c.id DESC
       LIMIT ? OFFSET ?`,
      hostId,
      mobileDeviceId,
      sessionId,
      limit,
      offset
    ).reverse().map((task) => ({
      id: task.id,
      instruction: task.instruction ?? "",
      status: task.status,
      summary: task.summary,
      output: task.output ?? "",
      createdAt: task.created_at,
      completedAt: task.completed_at
    }));

    return {
      sessionId,
      isCurrent: currentSession?.session_id === sessionId,
      totalTaskCount,
      offset,
      hasMore: offset + tasks.length < totalTaskCount,
      tasks
    };
  }

  continueMobileCopilotSession(
    hostId: string,
    mobileDeviceId: string,
    sessionId: string,
    continuedAt: string
  ): "continued" | "not-found" | "task-active" {
    const transaction = this.database.transaction(() => {
      const active = this.getRow<QueueCountRow>(
        `SELECT COUNT(*) AS count FROM commands
         WHERE host_id = ? AND mobile_device_id = ?
           AND kind IN ('copilot', 'desktop') AND status IN ('queued', 'running')`,
        hostId,
        mobileDeviceId
      );
      if ((active?.count ?? 0) > 0) return "task-active";

      const session = this.getRow<{ id: string }>(
        `SELECT id FROM commands
         WHERE host_id = ? AND mobile_device_id = ?
           AND kind = 'copilot' AND session_id = ?
         LIMIT 1`,
        hostId,
        mobileDeviceId,
        sessionId
      );
      if (!session) return "not-found";

      this.database
        .prepare(
          `INSERT INTO mobile_copilot_sessions (mobile_device_id, session_id, created_at)
           VALUES (?, ?, ?)
           ON CONFLICT(mobile_device_id) DO UPDATE SET
             session_id = excluded.session_id,
             created_at = excluded.created_at`
        )
        .run(mobileDeviceId, sessionId, continuedAt);
      return "continued";
    });
    return transaction();
  }

  createCommand(input: {
    id: string;
    hostId: string;
    mobileDeviceId: string;
    instruction: string;
    kind?: "copilot" | "desktop";
    newSessionId: string;
    createdAt: string;
  }): "created" | "queue-full" | "task-active" {
    const transaction = this.database.transaction(() => {
      const activeForDevice = this.getRow<QueueCountRow>(
        `SELECT COUNT(*) AS count FROM commands
         WHERE host_id = ? AND mobile_device_id = ?
           AND kind IN ('copilot', 'desktop') AND status IN ('queued', 'running')`,
        input.hostId,
        input.mobileDeviceId
      );
      if ((activeForDevice?.count ?? 0) > 0) return "task-active";

      const pending = this.getRow<QueueCountRow>(
        "SELECT COUNT(*) AS count FROM commands WHERE host_id = ? AND status IN ('queued', 'running')",
        input.hostId
      );
      if ((pending?.count ?? 0) >= 5) return "queue-full";

      const currentSession = this.getRow<{ session_id: string }>(
        "SELECT session_id FROM mobile_copilot_sessions WHERE mobile_device_id = ?",
        input.mobileDeviceId
      );
      const sessionId = currentSession?.session_id ?? input.newSessionId;
      if (!currentSession) {
        this.database
          .prepare(
            `INSERT INTO mobile_copilot_sessions (mobile_device_id, session_id, created_at)
             VALUES (?, ?, ?)`
          )
          .run(input.mobileDeviceId, sessionId, input.createdAt);
      }

      const kind = input.kind ?? "copilot";
      this.database
        .prepare(
          `INSERT INTO commands
            (id, host_id, mobile_device_id, kind, instruction, session_id, status, created_at)
           VALUES (?, ?, ?, ?, ?, ?, 'queued', ?)`
        )
        .run(
          input.id,
          input.hostId,
          input.mobileDeviceId,
          kind,
          input.instruction,
          sessionId,
          input.createdAt
        );
      this.database
        .prepare(
          `INSERT INTO command_progress
            (command_id, phase, message, output, actions_json, updated_at)
           VALUES (?, 'queued', 'Waiting for the Windows host to start this task.', 'Task queued.', '[]', ?)`
        )
        .run(input.id, input.createdAt);
      return "created";
    });
    return transaction();
  }

  createScreenshotCommand(input: {
    id: string;
    hostId: string;
    mobileDeviceId: string;
    createdAt: string;
  }): "created" | "queue-full" {
    const transaction = this.database.transaction(() => {
      const pending = this.getRow<QueueCountRow>(
        "SELECT COUNT(*) AS count FROM commands WHERE host_id = ? AND status IN ('queued', 'running')",
        input.hostId
      );
      if ((pending?.count ?? 0) >= 5) return "queue-full";

      this.database
        .prepare(
          `INSERT INTO commands
            (id, host_id, mobile_device_id, kind, instruction, status, created_at)
           VALUES (?, ?, ?, 'screenshot', NULL, 'queued', ?)`
        )
        .run(input.id, input.hostId, input.mobileDeviceId, input.createdAt);
      return "created";
    });
    return transaction();
  }

  claimNextCommand(
    hostId: string,
    startedAt: string,
    screenshotsOnly = false
  ): ClaimedCommand | undefined {
    const transaction = this.database.transaction((): ClaimedCommand | undefined => {
      const command = this.getRow<CommandRow>(
        `SELECT id, kind, instruction, session_id FROM commands
         WHERE host_id = ? AND status = 'queued' AND (? = 0 OR kind = 'screenshot')
         ORDER BY created_at LIMIT 1`,
        hostId,
        screenshotsOnly ? 1 : 0
      );
      if (!command) return undefined;

      const updated = this.database
        .prepare(
          "UPDATE commands SET status = 'running', started_at = ? WHERE id = ? AND host_id = ? AND status = 'queued'"
        )
        .run(startedAt, command.id, hostId);
      if (updated.changes !== 1) return undefined;
      if (command.kind !== "screenshot") {
        this.database
          .prepare(
            `UPDATE command_progress
               SET phase = 'starting', message = 'Windows accepted the task.', updated_at = ?
             WHERE command_id = ?`
          )
          .run(startedAt, command.id);
      }
      return command.kind === "screenshot"
        ? { id: command.id, kind: "screenshot" }
        : {
          id: command.id,
          kind: command.kind,
          instruction: command.instruction ?? "",
          ...(command.session_id ? { sessionId: command.session_id } : {})
        };
    });
    return transaction();
  }

  updateCommandProgress(input: {
    id: string;
    hostId: string;
    phase: string;
    message: string;
    output: string;
    actions: string[];
    updatedAt: string;
  }): { updated: boolean; cancelRequested: boolean } {
    const transaction = this.database.transaction(() => {
      const command = this.getRow<{ id: string; cancel_requested: number }>(
        `SELECT id, cancel_requested FROM commands
         WHERE id = ? AND host_id = ? AND status = 'running' AND kind IN ('copilot', 'desktop')`,
        input.id,
        input.hostId
      );
      if (!command) return { updated: false, cancelRequested: false };

      this.database
        .prepare(
          `INSERT INTO command_progress
            (command_id, phase, message, output, actions_json, updated_at)
           VALUES (?, ?, ?, ?, ?, ?)
           ON CONFLICT(command_id) DO UPDATE SET
             phase = excluded.phase,
             message = excluded.message,
             output = excluded.output,
             actions_json = excluded.actions_json,
             updated_at = excluded.updated_at`
        )
        .run(
          input.id,
          input.phase,
          input.message,
          input.output,
          JSON.stringify(input.actions),
          input.updatedAt
        );
      return { updated: true, cancelRequested: command.cancel_requested === 1 };
    });
    return transaction();
  }

  requestCommandCancellation(input: {
    id: string;
    hostId: string;
    mobileDeviceId: string;
    cancelledAt: string;
    eventId: string;
  }): "cancelled-queued" | "requested-running" | false {
    const transaction = this.database.transaction(() => {
      const command = this.getRow<{
        kind: "copilot" | "desktop";
        status: "queued" | "running";
      }>(
        `SELECT kind, status FROM commands
         WHERE id = ? AND host_id = ? AND mobile_device_id = ?
           AND kind IN ('copilot', 'desktop') AND status IN ('queued', 'running')`,
        input.id,
        input.hostId,
        input.mobileDeviceId
      );
      if (!command) return false;

      if (command.status === "running") {
        const updated = this.database
          .prepare(
            `UPDATE commands SET cancel_requested = 1
             WHERE id = ? AND host_id = ? AND mobile_device_id = ? AND status = 'running'`
          )
          .run(input.id, input.hostId, input.mobileDeviceId);
        return updated.changes === 1 ? "requested-running" : false;
      }

      const summary = "Task was stopped before the Windows host started it.";
      const updated = this.database
        .prepare(
          `UPDATE commands
           SET status = 'failed', summary = ?, completed_at = ?
           WHERE id = ? AND host_id = ? AND mobile_device_id = ? AND status = 'queued'`
        )
        .run(
          summary,
          input.cancelledAt,
          input.id,
          input.hostId,
          input.mobileDeviceId
        );
      if (updated.changes !== 1) return false;

      this.database
        .prepare(
          `UPDATE command_progress
           SET phase = 'failed', message = ?, updated_at = ?
           WHERE command_id = ?`
        )
        .run(summary, input.cancelledAt, input.id);
      this.insertEvent({
        id: input.eventId,
        hostId: input.hostId,
        title: command.kind === "copilot"
          ? "Copilot task stopped"
          : "Desktop task stopped",
        summary,
        kind: "stuck",
        createdAt: input.cancelledAt
      });
      return "cancelled-queued";
    });
    return transaction();
  }

  finishCommand(input: {
    id: string;
    hostId: string;
    status: "completed" | "failed";
    summary: string;
    completedAt: string;
    eventId: string;
  }): boolean {
    const transaction = this.database.transaction(() => {
      const command = this.getRow<{ kind: "copilot" | "desktop" | "screenshot" }>(
        "SELECT kind FROM commands WHERE id = ? AND host_id = ? AND status = 'running'",
        input.id,
        input.hostId
      );
      if (!command || (command.kind === "screenshot" && input.status !== "failed")) {
        return false;
      }

      const updated = this.database
        .prepare(
          `UPDATE commands
           SET status = ?, summary = ?, completed_at = ?
           WHERE id = ? AND host_id = ? AND status = 'running'`
        )
        .run(
          input.status,
          input.summary,
          input.completedAt,
          input.id,
          input.hostId
        );
      if (updated.changes !== 1) return false;

      this.database
        .prepare("DELETE FROM mcp_capabilities WHERE command_id = ?")
        .run(input.id);

      this.insertEvent({
        id: input.eventId,
        hostId: input.hostId,
        title: command.kind === "screenshot"
          ? "Screenshot request failed"
          : input.status === "completed"
            ? "Copilot task completed"
            : "Copilot task stopped",
        summary: input.summary,
        kind: input.status === "completed" ? "completed" : "stuck",
        createdAt: input.completedAt
      });
      return true;
    });
    return transaction();
  }

  createQuestion(input: {
    id: string;
    hostId: string;
    title: string;
    question: string;
    choices: AnswerChoice[];
    allowsFreeText: boolean;
    createdAt: string;
    expiresAt: string;
  }): void {
    this.database
      .prepare(
        `INSERT INTO mobile_requests
          (id, host_id, title, question, choices_json, allows_free_text, status, created_at, expires_at)
         VALUES (?, ?, ?, ?, ?, ?, 'pending', ?, ?)`
      )
      .run(
        input.id,
        input.hostId,
        input.title,
        input.question,
        JSON.stringify(input.choices),
        input.allowsFreeText ? 1 : 0,
        input.createdAt,
        input.expiresAt
      );
  }

  getPendingQuestions(hostId: string, now: string): PendingQuestion[] {
    this.database
      .prepare(
        "UPDATE mobile_requests SET status = 'expired' WHERE host_id = ? AND status = 'pending' AND expires_at <= ?"
      )
      .run(hostId, now);
    return this.getRows<
      Omit<RequestRow, "status" | "answer_text" | "choice_id">
    >(
      `SELECT id, title, question, choices_json, allows_free_text, expires_at
       FROM mobile_requests
       WHERE host_id = ? AND status = 'pending'
       ORDER BY created_at`,
      hostId
    ).map((request) => {
        return {
          id: request.id,
          title: request.title,
          question: request.question,
          choices: JSON.parse(request.choices_json) as AnswerChoice[],
          allowsFreeText: request.allows_free_text === 1,
          expiresAt: request.expires_at
        };
    });
  }

  answerQuestion(input: {
    requestId: string;
    hostId: string;
    choiceId?: string;
    text?: string;
    answeredAt: string;
  }): AnswerResult {
    const transaction = this.database.transaction((): AnswerResult => {
      const request = this.getRow<RequestRow>(
        `SELECT id, title, question, choices_json, allows_free_text, status,
                answer_text, choice_id, expires_at
         FROM mobile_requests WHERE id = ? AND host_id = ?`,
        input.requestId,
        input.hostId
      );
      if (!request) return "not-found";
      if (request.status !== "pending") return "already-answered";
      if (Date.parse(request.expires_at) <= Date.parse(input.answeredAt)) {
        this.database
          .prepare("UPDATE mobile_requests SET status = 'expired' WHERE id = ?")
          .run(input.requestId);
        return "expired";
      }

      if (input.choiceId) {
        const choices = JSON.parse(request.choices_json) as AnswerChoice[];
        if (!choices.some((choice) => choice.id === input.choiceId)) {
          return "invalid-answer";
        }
      } else if (!input.text || request.allows_free_text !== 1) {
        return "invalid-answer";
      }

      this.database
        .prepare(
          `UPDATE mobile_requests
           SET status = 'answered', answer_text = ?, choice_id = ?, answered_at = ?
           WHERE id = ? AND status = 'pending'`
        )
        .run(input.text ?? null, input.choiceId ?? null, input.answeredAt, input.requestId);
      return "answered";
    });
    return transaction();
  }

  getQuestionStatus(
    requestId: string,
    hostId: string,
    now: string
  ):
    | { status: "pending" }
    | { status: "expired" | "cancelled" }
    | { status: "answered"; text: string | null; choiceId: string | null }
    | undefined {
    this.database
      .prepare(
        "UPDATE mobile_requests SET status = 'expired' WHERE id = ? AND host_id = ? AND status = 'pending' AND expires_at <= ?"
      )
      .run(requestId, hostId, now);
    const row = this.getRow<RequestStatusRow>(
      "SELECT status, answer_text, choice_id FROM mobile_requests WHERE id = ? AND host_id = ?",
      requestId,
      hostId
    );
    if (!row) return undefined;
    if (row.status === "answered") {
      return { status: "answered", text: row.answer_text, choiceId: row.choice_id };
    }
    if (row.status === "pending") return { status: "pending" };
    return { status: row.status };
  }

  cancelQuestion(requestId: string, hostId: string): boolean {
    const result = this.database
      .prepare(
        "UPDATE mobile_requests SET status = 'cancelled' WHERE id = ? AND host_id = ? AND status = 'pending'"
      )
      .run(requestId, hostId);
    return result.changes === 1;
  }

  addEvent(input: {
    id: string;
    hostId: string;
    title: string;
    summary: string;
    kind: "completed" | "stuck";
    createdAt: string;
  }): void {
    this.insertEvent(input);
  }

  private insertEvent(input: {
    id: string;
    hostId: string;
    title: string;
    summary: string;
    kind: ActivityEvent["kind"];
    createdAt: string;
    screenshotId?: string;
  }): void {
    this.database
      .prepare(
        `INSERT INTO activity_events
          (id, host_id, title, summary, kind, screenshot_id, created_at)
         VALUES (?, ?, ?, ?, ?, ?, ?)`
      )
      .run(
        input.id,
        input.hostId,
        input.title,
        input.summary,
        input.kind,
        input.screenshotId ?? null,
        input.createdAt
      );
  }

  createScreenshot(input: {
    id: string;
    hostId: string;
    commandId?: string;
    fileName: string;
    sizeBytes: number;
    createdAt: string;
    expiresAt: string;
  }): boolean {
    const transaction = this.database.transaction(() => {
      if (input.commandId) {
        const completed = this.database
          .prepare(
            `UPDATE commands
             SET status = 'completed', summary = 'Desktop screenshot captured', completed_at = ?
             WHERE id = ? AND host_id = ? AND kind = 'screenshot' AND status = 'running'`
          )
          .run(input.createdAt, input.commandId, input.hostId);
        if (completed.changes !== 1) return false;
      }

      this.database
        .prepare(
          `INSERT INTO screenshots (id, host_id, file_name, size_bytes, created_at, expires_at)
           VALUES (?, ?, ?, ?, ?, ?)`
        )
        .run(
          input.id,
          input.hostId,
          input.fileName,
          input.sizeBytes,
          input.createdAt,
          input.expiresAt
        );
      this.insertEvent({
        id: input.id,
        hostId: input.hostId,
        title: "Desktop screenshot",
        summary: "Tap to view the screenshot.",
        kind: "screenshot",
        screenshotId: input.id,
        createdAt: input.createdAt
      });
      return true;
    });
    return transaction();
  }

  getScreenshot(hostId: string, id: string, now: string): ScreenshotRecord | undefined {
    const row = this.getRow<ScreenshotRow>(
      "SELECT id, file_name, size_bytes, expires_at FROM screenshots WHERE id = ? AND host_id = ? AND expires_at > ?",
      id,
      hostId,
      now
    );
    return row
      ? {
          id: row.id,
          fileName: row.file_name,
          sizeBytes: row.size_bytes,
          expiresAt: row.expires_at
        }
      : undefined;
  }

  pruneExpiredScreenshots(now: string): ExpiredScreenshotRow[] {
    const transaction = this.database.transaction(() => {
      const rows = this.getRows<ExpiredScreenshotRow>(
        "SELECT id, file_name FROM screenshots WHERE expires_at <= ?",
        now
      );
      if (rows.length > 0) {
        this.database
          .prepare("DELETE FROM screenshots WHERE expires_at <= ?")
          .run(now);
        const deleteEvent = this.database.prepare(
          "DELETE FROM activity_events WHERE id = ? AND kind = 'screenshot'"
        );
        for (const row of rows) deleteEvent.run(row.id);
      }
      return rows;
    });
    return transaction();
  }

  clearRecentEvents(mobileDeviceId: string, clearedAt: string): void {
    this.database
      .prepare(
        `INSERT INTO mobile_activity_cursors (mobile_device_id, cleared_at)
         VALUES (?, ?)
         ON CONFLICT(mobile_device_id) DO UPDATE SET cleared_at = excluded.cleared_at`
      )
      .run(mobileDeviceId, clearedAt);
  }

  getRecentEvents(
    hostId: string,
    mobileDeviceId: string,
    limit = 30
  ): ActivityEvent[] {
    return this.getRows<EventRow>(
      `SELECT id, title, summary, created_at, kind, screenshot_id
       FROM activity_events
       WHERE host_id = ?
         AND created_at > COALESCE(
           (SELECT cleared_at FROM mobile_activity_cursors WHERE mobile_device_id = ?),
           ''
         )
       ORDER BY created_at DESC LIMIT ?`,
      hostId,
      mobileDeviceId,
      limit
    ).map((event) => {
        return {
          id: event.id,
          title: event.title,
          summary: event.summary,
          createdAt: event.created_at,
          kind: event.kind,
          screenshotId: event.screenshot_id ?? undefined
        };
    });
  }

  getActiveTaskProgress(
    hostId: string,
    mobileDeviceId: string
  ): ActiveTaskProgress | undefined {
    const row = this.getRow<ActiveTaskProgressRow>(
      `SELECT c.id, c.kind, c.status, p.phase, p.message, p.output,
              p.actions_json, c.created_at, p.updated_at
       FROM commands c
       LEFT JOIN command_progress p ON p.command_id = c.id
       WHERE c.host_id = ?
         AND c.mobile_device_id = ?
         AND c.kind IN ('copilot', 'desktop')
         AND c.status IN ('queued', 'running')
       ORDER BY c.created_at DESC
       LIMIT 1`,
      hostId,
      mobileDeviceId
    );
    if (!row) return undefined;

    return {
      id: row.id,
      kind: row.kind,
      status: row.status,
      phase: row.phase ?? row.status,
      message: row.message ?? "Waiting for the Windows host.",
      output: row.output ?? "",
      actions: row.actions_json ? JSON.parse(row.actions_json) as string[] : [],
      createdAt: row.created_at,
      updatedAt: row.updated_at ?? row.created_at
    };
  }

  private getRow<T>(sql: string, ...params: unknown[]): T | undefined {
    return this.database.prepare(sql).get(...params) as T | undefined;
  }

  private getRows<T>(sql: string, ...params: unknown[]): T[] {
    return this.database.prepare(sql).all(...params) as T[];
  }
}
