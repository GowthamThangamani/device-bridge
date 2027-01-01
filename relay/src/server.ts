import { randomUUID } from "node:crypto";
import {
  existsSync,
  mkdirSync,
  readFileSync,
  unlinkSync,
  writeFileSync
} from "node:fs";
import { join, resolve } from "node:path";
import express, {
  type ErrorRequestHandler,
  type Request,
  type RequestHandler,
} from "express";
import { z } from "zod";
import {
  type AnswerChoice,
  RelayStore
} from "./database.js";
import { hashSecret, newBearerToken, newId, newPairingCode } from "./secrets.js";
import { PushService } from "./push.js";
import { handleMcpRequest } from "./mcp.js";

const PAIRING_CODE_TTL_MS = 10 * 60 * 1000;
const MCP_CAPABILITY_TTL_MS = 8 * 60 * 60 * 1000;
const MAX_SCREENSHOT_BYTES = 25 * 1024 * 1024;
const SCREENSHOT_RETENTION_MS = 24 * 60 * 60 * 1000;
const HOST_ONLINE_WINDOW_MS = 45_000;
const MOBILE_ONLINE_WINDOW_MS = 90_000;
const COPILOT_SESSION_TASK_PAGE_SIZE = 25;
const PNG_SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

const pairSchema = z.object({
  pairingCode: z.string().regex(/^\d{8}$/),
  deviceName: z.string().trim().min(1).max(100),
  platform: z.literal("android")
}).strict();

const pushTokenSchema = z.object({
  token: z.string().trim().min(1).max(4096),
  platform: z.literal("android")
}).strict();

const taskSchema = z.object({
  instruction: z.string().trim().min(1).max(20_000),
  controlDesktop: z.boolean().default(false)
}).strict();

const copilotSessionIdSchema = z.string().uuid();
const copilotSessionPageSchema = z.object({
  offset: z.coerce.number().int().min(0).max(100_000).default(0)
}).strict();

const mcpCapabilitySchema = z.object({
  commandId: z.string().uuid().optional()
}).strict();

const answerSchema = z.union([
  z.object({ choiceId: z.string().trim().min(1).max(100) }).strict(),
  z.object({ text: z.string().trim().min(1).max(10_000) }).strict()
]);

const questionSchema = z.object({
  title: z.string().trim().min(1).max(120),
  question: z.string().trim().min(1).max(8_000),
  choices: z.array(
    z.object({
      id: z.string().trim().min(1).max(100),
      label: z.string().trim().min(1).max(200)
    }).strict()
  ).max(8).default([]),
  allowsFreeText: z.boolean().default(true),
  timeoutSeconds: z.number().int().min(30).max(1800).optional()
}).strict();

const eventSchema = z.object({
  kind: z.enum(["completed", "stuck"]),
  title: z.string().trim().min(1).max(120),
  summary: z.string().trim().min(1).max(1000)
}).strict();

const commandResultSchema = z.object({
  status: z.enum(["completed", "failed"]),
  summary: z.string().trim().min(1).max(1000)
}).strict();

const commandProgressSchema = z.object({
  phase: z.enum([
    "queued",
    "starting",
    "capturing",
    "planning",
    "waiting_for_approval",
    "executing",
    "verifying",
    "uploading",
    "cancelling",
    "completed",
    "failed"
  ]),
  message: z.string().trim().min(1).max(500),
  output: z.string().max(16_000).default(""),
  actions: z.array(z.string().trim().min(1).max(400)).max(12).default([])
}).strict();

export interface RelayAppOptions {
  store: RelayStore;
  push: PushService;
  dataDirectory?: string;
}

export function createRelayApp(options: RelayAppOptions): express.Express {
  const { store, push } = options;
  const dataDirectory = resolve(options.dataDirectory ?? process.env.DATA_DIR ?? "data");
  const screenshotDirectory = join(dataDirectory, "screenshots");
  mkdirSync(screenshotDirectory, { recursive: true, mode: 0o700 });

  const app = express();
  app.disable("x-powered-by");
  app.set("trust proxy", "loopback");
  app.use(express.json({ limit: "64kb" }));
  app.use((_request, response, next) => {
    response.setHeader("X-Content-Type-Options", "nosniff");
    response.setHeader("Cache-Control", "no-store");
    next();
  });
  app.use((request, response, next) => {
    if (process.env.NODE_ENV === "production" && !request.secure) {
      response.status(400).json({ message: "HTTPS is required." });
      return;
    }
    next();
  });

  app.get("/healthz", (_request, response) => {
    response.json({ status: "ok", pushConfigured: push.isConfigured });
  });

  app.post(
    "/v1/host/register",
    rateLimit(5, 60 * 60 * 1000),
    (request, response) => {
      const hostId = newId();
      const hostToken = newBearerToken();
      const pairing = createPairingCode();
      store.createHost(hostId, hashSecret(hostToken), new Date().toISOString());
      store.createPairingCode(hostId, pairing.hash, pairing.expiresAt);
      response.status(201).json({
        hostId,
        hostToken,
        pairingCode: pairing.code,
        pairingExpiresAt: pairing.expiresAt
      });
    }
  );

  app.post(
    "/v1/host/pairing",
    hostAuth(store),
    (_request, response) => {
      const pairing = createPairingCode();
      store.createPairingCode(
        response.locals.hostId,
        pairing.hash,
        pairing.expiresAt
      );
      response.json({
        pairingCode: pairing.code,
        pairingExpiresAt: pairing.expiresAt
      });
    }
  );

  app.post(
    "/v1/host/mcp-capability",
    hostAuth(store),
    (request, response) => {
      const parsed = mcpCapabilitySchema.safeParse(request.body ?? {});
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid MCP capability request." });
        return;
      }

      const token = newBearerToken();
      const createdAt = new Date();
      const expiresAt = new Date(
        createdAt.getTime() + MCP_CAPABILITY_TTL_MS
      ).toISOString();
      const created = store.createMcpCapability({
        id: newId(),
        hostId: response.locals.hostId as string,
        commandId: parsed.data.commandId,
        tokenHash: hashSecret(token),
        createdAt: createdAt.toISOString(),
        expiresAt
      });
      if (!created) {
        response.status(409).json({
          message: "MCP capabilities can only be issued for a running Copilot task."
        });
        return;
      }

      response.status(201).json({ token, expiresAt });
    }
  );

  app.post(
    "/v1/mobile/pair",
    rateLimit(10, 10 * 60 * 1000),
    (request, response) => {
      const parsed = pairSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid pairing request." });
        return;
      }

      const accessToken = newBearerToken();
      const deviceId = newId();
      const pairing = store.pairMobileDevice({
        codeHash: hashSecret(parsed.data.pairingCode),
        deviceId,
        tokenHash: hashSecret(accessToken),
        deviceName: parsed.data.deviceName,
        platform: parsed.data.platform,
        createdAt: new Date().toISOString()
      });
      if (pairing.kind === "invalid") {
        response.status(401).json({ message: "Pairing code is invalid." });
        return;
      }
      if (pairing.kind === "expired") {
        response.status(410).json({ message: "Pairing code has expired." });
        return;
      }
      if (pairing.kind === "device-limit") {
        response.status(409).json({
          message: "This host has reached its limit of 3 paired phone registrations. Disconnect a phone or remove an inactive pairing from the Windows host."
        });
        return;
      }

      response.status(201).json({ accessToken, deviceId });
    }
  );

  app.get("/v1/mobile/inbox", mobileAuth(store), (_request, response) => {
    const hostId = response.locals.hostId as string;
    const mobileDeviceId = response.locals.deviceId as string;
    const now = new Date();
    const hostLastSeenAt = store.getHostLastSeenAt(hostId);
    response.json({
      hostStatus: {
        online: isRecentlySeen(hostLastSeenAt, now, HOST_ONLINE_WINDOW_MS),
        lastSeenAt: hostLastSeenAt
      },
      pendingRequests: store.getPendingQuestions(hostId, new Date().toISOString()),
      recentEvents: store.getRecentEvents(hostId, mobileDeviceId),
      activeTask: store.getActiveTaskProgress(hostId, mobileDeviceId) ?? null
    });
  });

  app.delete("/v1/mobile/device", mobileAuth(store), (_request, response) => {
    const removed = store.removeMobileDevice(
      response.locals.hostId as string,
      response.locals.deviceId as string
    );
    if (!removed) {
      response.status(404).json({ message: "Paired phone was not found." });
      return;
    }
    response.json({ disconnected: true });
  });

  app.post("/v1/mobile/activity/clear", mobileAuth(store), (_request, response) => {
    store.clearRecentEvents(
      response.locals.deviceId as string,
      new Date().toISOString()
    );
    response.json({ cleared: true });
  });

  app.post(
    "/v1/mobile/devices/push-token",
    mobileAuth(store),
    (request, response) => {
      const parsed = pushTokenSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid push token request." });
        return;
      }
      const updated = store.setPushToken(
        response.locals.deviceId as string,
        response.locals.hostId as string,
        parsed.data.token
      );
      if (!updated) {
        response.status(404).json({ message: "Paired device was not found." });
        return;
      }
      response.json({ registered: true });
    }
  );

  app.post("/v1/mobile/tasks", mobileAuth(store), (request, response) => {
    const parsed = taskSchema.safeParse(request.body);
    if (!parsed.success) {
      response.status(400).json({ message: "Enter a valid Copilot instruction." });
      return;
    }

    const taskId = randomUUID();
    const createdAt = new Date().toISOString();
    const result = store.createCommand({
      id: taskId,
      hostId: response.locals.hostId as string,
      mobileDeviceId: response.locals.deviceId as string,
      instruction: parsed.data.instruction,
      kind: parsed.data.controlDesktop ? "desktop" : "copilot",
      newSessionId: randomUUID(),
      createdAt
    });
    if (result === "task-active") {
      response.status(409).json({
        message: "This phone already has a queued or running task. Wait for it to finish before sending another instruction."
      });
      return;
    }
    if (result === "queue-full") {
      response.status(429).json({ message: "The Windows host has a full task queue." });
      return;
    }
    response.status(202).json({ taskId, status: "queued" });
  });

  app.get("/v1/mobile/sessions", mobileAuth(store), (_request, response) => {
    response.json(
      store.getMobileCopilotSessions(
        response.locals.hostId as string,
        response.locals.deviceId as string
      )
    );
  });

  app.get(
    "/v1/mobile/sessions/:sessionId",
    mobileAuth(store),
    (request, response) => {
      const sessionId = copilotSessionIdSchema.safeParse(
        routeParam(request.params.sessionId)
      );
      if (!sessionId.success) {
        response.status(400).json({ message: "Invalid Copilot session ID." });
        return;
      }

      const query = copilotSessionPageSchema.safeParse(request.query);
      if (!query.success) {
        response.status(400).json({ message: "Invalid session history page." });
        return;
      }

      const detail = store.getMobileCopilotSessionDetail(
        response.locals.hostId as string,
        response.locals.deviceId as string,
        sessionId.data,
        query.data.offset,
        COPILOT_SESSION_TASK_PAGE_SIZE
      );
      if (!detail) {
        response.status(404).json({ message: "Copilot session was not found." });
        return;
      }
      response.json(detail);
    }
  );

  app.post(
    "/v1/mobile/sessions/:sessionId/continue",
    mobileAuth(store),
    (request, response) => {
      const sessionId = copilotSessionIdSchema.safeParse(
        routeParam(request.params.sessionId)
      );
      if (!sessionId.success) {
        response.status(400).json({ message: "Invalid Copilot session ID." });
        return;
      }

      const result = store.continueMobileCopilotSession(
        response.locals.hostId as string,
        response.locals.deviceId as string,
        sessionId.data,
        new Date().toISOString()
      );
      if (result === "not-found") {
        response.status(404).json({ message: "Copilot session was not found." });
        return;
      }
      if (result === "task-active") {
        response.status(409).json({
          message: "Wait for the current task to finish before switching Copilot sessions."
        });
        return;
      }
      response.json({ continued: true, sessionId: sessionId.data });
    }
  );

  app.post("/v1/mobile/session/close", mobileAuth(store), (_request, response) => {
    const closed = store.closeCopilotSession(
      response.locals.deviceId as string
    );
    response.json({ closed });
  });

  app.post(
    "/v1/mobile/screenshots/request",
    mobileAuth(store),
    (_request, response) => {
      const commandId = newId();
      const result = store.createScreenshotCommand({
        id: commandId,
        hostId: response.locals.hostId as string,
        mobileDeviceId: response.locals.deviceId as string,
        createdAt: new Date().toISOString()
      });
      if (result === "queue-full") {
        response.status(429).json({ message: "The Windows host has a full task queue." });
        return;
      }
      response.status(202).json({ commandId, status: "queued" });
    }
  );

  app.post(
    "/v1/mobile/requests/:requestId/answer",
    mobileAuth(store),
    (request, response) => {
      const parsed = answerSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Enter a valid answer." });
        return;
      }

      const result = store.answerQuestion({
        requestId: routeParam(request.params.requestId),
        hostId: response.locals.hostId as string,
        ...( "choiceId" in parsed.data
          ? { choiceId: parsed.data.choiceId }
          : { text: parsed.data.text }),
        answeredAt: new Date().toISOString()
      });
      if (result === "not-found") {
        response.status(404).json({ message: "Question was not found." });
      } else if (result === "expired") {
        response.status(410).json({ message: "Question has expired." });
      } else if (result === "already-answered") {
        response.status(409).json({ message: "Question is no longer waiting for an answer." });
      } else if (result === "invalid-answer") {
        response.status(400).json({ message: "The answer does not match the available options." });
      } else {
        response.json({ answered: true });
      }
    }
  );

  app.get("/v1/host/status", hostAuth(store), (_request, response) => {
    const now = new Date();
    const mobileDevices = store.getMobileDevicePresence(
      response.locals.hostId as string
    ).map((device) => ({
      ...device,
      online: isRecentlySeen(device.lastSeenAt, now, MOBILE_ONLINE_WINDOW_MS)
    }));
    response.json({ mobileDevices });
  });

  app.delete(
    "/v1/host/mobile-devices/:deviceId",
    hostAuth(store),
    (request, response) => {
      const removed = store.removeMobileDevice(
        response.locals.hostId as string,
        routeParam(request.params.deviceId)
      );
      if (!removed) {
        response.status(404).json({ message: "Paired phone was not found." });
        return;
      }
      response.json({ disconnected: true });
    }
  );

  app.get("/v1/host/commands/next", hostAuth(store), (request, response) => {
    const command = store.claimNextCommand(
      response.locals.hostId as string,
      new Date().toISOString(),
      request.query.screenshotOnly === "true"
    );
    response.json({ command: command ?? null });
  });

  app.post(
    "/v1/host/commands/:commandId/result",
    hostAuth(store),
    async (request, response) => {
      const parsed = commandResultSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid task result." });
        return;
      }

      const completedAt = new Date().toISOString();
      const updated = store.finishCommand({
        id: routeParam(request.params.commandId),
        hostId: response.locals.hostId as string,
        status: parsed.data.status,
        summary: parsed.data.summary,
        completedAt,
        eventId: newId()
      });
      if (!updated) {
        response.status(409).json({ message: "Task is not running on this host." });
        return;
      }

      const pushResult = await push.sendToHost(
        store,
        response.locals.hostId as string,
        parsed.data.status === "completed" ? "completed" : "stuck"
      );
      response.json({ updated: true, pushStatus: pushResult.status });
    }
  );

  app.post(
    "/v1/host/commands/:commandId/progress",
    hostAuth(store),
    (request, response) => {
      const parsed = commandProgressSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid task progress update." });
        return;
      }

      const result = store.updateCommandProgress({
        id: routeParam(request.params.commandId),
        hostId: response.locals.hostId as string,
        phase: parsed.data.phase,
        message: parsed.data.message,
        output: parsed.data.output,
        actions: parsed.data.actions,
        updatedAt: new Date().toISOString()
      });
      if (!result.updated) {
        response.status(409).json({ message: "Task is not running on this host." });
        return;
      }
      response.json({
        updated: true,
        cancelRequested: result.cancelRequested
      });
    }
  );

  app.post(
    "/v1/mobile/tasks/:taskId/cancel",
    mobileAuth(store),
    async (request, response) => {
      const cancellation = store.requestCommandCancellation({
        id: routeParam(request.params.taskId),
        hostId: response.locals.hostId as string,
        mobileDeviceId: response.locals.deviceId as string,
        cancelledAt: new Date().toISOString(),
        eventId: newId()
      });
      if (!cancellation) {
        response.status(409).json({ message: "Task is no longer active." });
        return;
      }
      if (cancellation === "cancelled-queued") {
        await push.sendToHost(
          store,
          response.locals.hostId as string,
          "stuck"
        );
      }
      response.status(202).json({ cancelRequested: true });
    }
  );

  app.post(
    "/v1/host/requests",
    hostAuth(store),
    async (request, response) => {
      const parsed = questionSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid mobile question." });
        return;
      }
      const questionId = newId();
      const createdAt = new Date();
      const expiresAt = new Date(
        createdAt.getTime() +
          (parsed.data.timeoutSeconds ?? 1800) * 1000
      ).toISOString();
      store.createQuestion({
        id: questionId,
        hostId: response.locals.hostId as string,
        title: parsed.data.title,
        question: parsed.data.question,
        choices: parsed.data.choices as AnswerChoice[],
        allowsFreeText: parsed.data.allowsFreeText,
        createdAt: createdAt.toISOString(),
        expiresAt
      });
      const pushResult = await push.sendToHost(
        store,
        response.locals.hostId as string,
        "question",
        questionId
      );
      response.status(201).json({
        requestId: questionId,
        expiresAt,
        pushStatus: pushResult.status
      });
    }
  );

  app.get(
    "/v1/host/requests/:requestId",
    hostAuth(store),
    (request, response) => {
      const status = store.getQuestionStatus(
        routeParam(request.params.requestId),
        response.locals.hostId as string,
        new Date().toISOString()
      );
      if (!status) {
        response.status(404).json({ message: "Question was not found." });
        return;
      }
      response.json(status);
    }
  );

  app.post(
    "/v1/host/requests/:requestId/cancel",
    hostAuth(store),
    (request, response) => {
      const cancelled = store.cancelQuestion(
        routeParam(request.params.requestId),
        response.locals.hostId as string
      );
      response.json({ cancelled });
    }
  );

  app.post(
    "/v1/host/events",
    hostAuth(store),
    async (request, response) => {
      const parsed = eventSchema.safeParse(request.body);
      if (!parsed.success) {
        response.status(400).json({ message: "Invalid mobile update." });
        return;
      }
      store.addEvent({
        id: newId(),
        hostId: response.locals.hostId as string,
        title: parsed.data.title,
        summary: parsed.data.summary,
        kind: parsed.data.kind,
        createdAt: new Date().toISOString()
      });
      const pushResult = await push.sendToHost(
        store,
        response.locals.hostId as string,
        parsed.data.kind
      );
      response.status(201).json({ sent: true, pushStatus: pushResult.status });
    }
  );

  app.post(
    "/v1/host/screenshots",
    hostAuth(store),
    express.raw({ type: "image/png", limit: MAX_SCREENSHOT_BYTES }),
    async (request, response) => {
      if (!Buffer.isBuffer(request.body) || request.body.length < PNG_SIGNATURE.length) {
        response.status(400).json({ message: "A PNG screenshot is required." });
        return;
      }
      if (!request.body.subarray(0, PNG_SIGNATURE.length).equals(PNG_SIGNATURE)) {
        response.status(400).json({ message: "Screenshot content is not a PNG image." });
        return;
      }

      const screenshotId = newId();
      const fileName = `${screenshotId}.png`;
      const filePath = join(screenshotDirectory, fileName);
      const commandId = request.header("x-command-id");
      const createdAt = new Date();
      const expiresAt = new Date(
        createdAt.getTime() + SCREENSHOT_RETENTION_MS
      ).toISOString();
      writeFileSync(filePath, request.body, { flag: "wx", mode: 0o600 });
      try {
        const created = store.createScreenshot({
          id: screenshotId,
          hostId: response.locals.hostId as string,
          ...(commandId ? { commandId } : {}),
          fileName,
          sizeBytes: request.body.length,
          createdAt: createdAt.toISOString(),
          expiresAt
        });
        if (!created) {
          unlinkSync(filePath);
          response.status(409).json({ message: "Screenshot request is no longer active." });
          return;
        }
      } catch (error) {
        if (existsSync(filePath)) unlinkSync(filePath);
        throw error;
      }
      const pushResult = await push.sendToHost(
        store,
        response.locals.hostId as string,
        "screenshot",
        screenshotId
      );
      response.status(201).json({
        screenshotId,
        expiresAt,
        pushStatus: pushResult.status
      });
    }
  );

  app.get(
    "/v1/mobile/screenshots/:screenshotId",
    mobileAuth(store),
    (request, response) => {
      const screenshot = store.getScreenshot(
        response.locals.hostId as string,
        routeParam(request.params.screenshotId),
        new Date().toISOString()
      );
      if (!screenshot) {
        response.status(404).json({ message: "Screenshot is missing or expired." });
        return;
      }

      try {
        const content = readFileSync(join(screenshotDirectory, screenshot.fileName));
        response.type("png").send(content);
      } catch (error) {
        if (isFileNotFound(error)) {
          response.status(410).json({ message: "Screenshot file has expired." });
          return;
        }
        throw error;
      }
    }
  );

  app.all("/mcp", mcpAuth(store), async (request, response) => {
    await handleMcpRequest(
      request,
      response,
      response.locals.hostId as string,
      store,
      push
    );
  });

  const errorHandler: ErrorRequestHandler = (error, _request, response, _next) => {
    const statusCode =
      typeof error === "object" &&
      error !== null &&
      "status" in error &&
      typeof error.status === "number"
        ? error.status
        : 500;
    const name = error instanceof Error ? error.name : "UnknownError";
    console.error(`Relay request failed (${name}, HTTP ${statusCode}).`);
    if (!response.headersSent) {
      response.status(statusCode).json({
        message: statusCode === 413 ? "Request body is too large." : "Relay request failed."
      });
    }
  };
  app.use(errorHandler);

  return app;
}

export function pruneExpiredScreenshots(
  store: RelayStore,
  dataDirectory: string
): void {
  const screenshots = store.pruneExpiredScreenshots(new Date().toISOString());
  for (const screenshot of screenshots) {
    try {
      unlinkSync(join(dataDirectory, "screenshots", screenshot.file_name));
    } catch (error) {
      if (!isFileNotFound(error)) {
        const detail = error instanceof Error ? error.message : "Unknown file error.";
        console.error(`Could not remove expired screenshot: ${detail}`);
      }
    }
  }
}

function createPairingCode(): { code: string; hash: string; expiresAt: string } {
  const code = newPairingCode();
  return {
    code,
    hash: hashSecret(code),
    expiresAt: new Date(Date.now() + PAIRING_CODE_TTL_MS).toISOString()
  };
}

function hostAuth(store: RelayStore): RequestHandler {
  return (request, response, next) => {
    const token = readBearerToken(request);
    const hostId = token
      ? store.getHostIdForTokenHash(hashSecret(token))
      : undefined;
    if (!hostId) {
      response.status(401).json({ message: "Host authorization required." });
      return;
    }
    store.markHostSeen(hostId, new Date().toISOString());
    response.locals.hostId = hostId;
    next();
  };
}

function mcpAuth(store: RelayStore): RequestHandler {
  return (request, response, next) => {
    const token = readBearerToken(request);
    const tokenHash = token ? hashSecret(token) : undefined;
    const now = new Date().toISOString();
    const hostId = tokenHash
      ? store.getHostIdForTokenHash(tokenHash) ??
        store.getHostIdForMcpCapabilityTokenHash(tokenHash, now)
      : undefined;
    if (!hostId) {
      response.status(401).json({ message: "MCP authorization required." });
      return;
    }
    store.markHostSeen(hostId, now);
    response.locals.hostId = hostId;
    next();
  };
}

function mobileAuth(store: RelayStore): RequestHandler {
  return (request, response, next) => {
    const token = readBearerToken(request);
    const device = token
      ? store.getMobileDeviceForTokenHash(hashSecret(token))
      : undefined;
    if (!device) {
      response.status(401).json({ message: "Mobile device authorization required." });
      return;
    }
    store.markMobileDeviceSeen(device.id, new Date().toISOString());
    response.locals.hostId = device.hostId;
    response.locals.deviceId = device.id;
    next();
  };
}

function isRecentlySeen(
  lastSeenAt: string | null,
  now: Date,
  windowMs: number
): boolean {
  if (!lastSeenAt) return false;
  const timestamp = Date.parse(lastSeenAt);
  return Number.isFinite(timestamp) && timestamp >= now.getTime() - windowMs;
}

function readBearerToken(request: Request): string | undefined {
  const header = request.header("authorization");
  if (!header?.startsWith("Bearer ")) return undefined;
  const token = header.slice("Bearer ".length).trim();
  return token.length > 0 && token.length <= 256 ? token : undefined;
}

function routeParam(value: string | string[]): string {
  return Array.isArray(value) ? value[0] ?? "" : value;
}

function rateLimit(limit: number, windowMs: number): RequestHandler {
  const buckets = new Map<string, { count: number; expiresAt: number }>();
  return (request, response, next) => {
    const now = Date.now();
    const key = request.ip || request.socket.remoteAddress || "unknown";
    let bucket = buckets.get(key);
    if (!bucket || bucket.expiresAt <= now) {
      bucket = { count: 0, expiresAt: now + windowMs };
      buckets.set(key, bucket);
    }
    bucket.count += 1;
    if (bucket.count > limit) {
      response.status(429).json({ message: "Too many attempts. Try again later." });
      return;
    }
    if (buckets.size > 2000) {
      for (const [bucketKey, value] of buckets) {
        if (value.expiresAt <= now) buckets.delete(bucketKey);
      }
    }
    next();
  };
}

function isFileNotFound(error: unknown): boolean {
  return (
    typeof error === "object" &&
    error !== null &&
    "code" in error &&
    error.code === "ENOENT"
  );
}
