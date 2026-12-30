import { existsSync, readFileSync } from "node:fs";
import {
  applicationDefault,
  getApps,
  initializeApp
} from "firebase-admin/app";
import {
  getMessaging,
  type Messaging
} from "firebase-admin/messaging";
import type { RelayStore } from "./database.js";

export type PushKind = "question" | "stuck" | "completed" | "screenshot";
export type PushStatus =
  | "sent"
  | "partial"
  | "failed"
  | "no-devices"
  | "not-configured";

export interface PushResult {
  status: PushStatus;
  sent: number;
  failed: number;
}

export class PushService {
  private readonly messaging: Messaging | undefined;

  constructor() {
    const credentialsPath = process.env.GOOGLE_APPLICATION_CREDENTIALS;
    if (!credentialsPath) {
      console.warn(
        "FCM is not configured; mobile notifications will rely on inbox polling."
      );
      return;
    }
    if (!existsSync(credentialsPath)) {
      throw new Error(
        "GOOGLE_APPLICATION_CREDENTIALS does not point to an existing file."
      );
    }

    JSON.parse(readFileSync(credentialsPath, "utf8"));
    const app =
      getApps().find((candidate) => candidate.name === "agentbridge-relay") ??
      initializeApp(
        { credential: applicationDefault() },
        "agentbridge-relay"
      );
    this.messaging = getMessaging(app);
  }

  get isConfigured(): boolean {
    return this.messaging !== undefined;
  }

  async sendToHost(
    store: RelayStore,
    hostId: string,
    kind: PushKind,
    detailId?: string
  ): Promise<PushResult> {
    if (!this.messaging) {
      return { status: "not-configured", sent: 0, failed: 0 };
    }

    const tokens = store.getPushTokens(hostId);
    if (tokens.length === 0) {
      return { status: "no-devices", sent: 0, failed: 0 };
    }

    let sent = 0;
    let failed = 0;
    for (const token of tokens) {
      try {
        await this.messaging.send({
          token,
          data: {
            kind,
            ...(kind === "question" && detailId
              ? { requestId: detailId }
              : {}),
            ...(kind === "screenshot" && detailId
              ? { screenshotId: detailId }
              : {})
          },
          android: { priority: "high" }
        });
        sent += 1;
      } catch (error) {
        failed += 1;
        const detail =
          error instanceof Error ? error.message : "Unknown FCM error.";
        console.error(`FCM delivery failed for a paired device: ${detail}`);
      }
    }

    const status: PushStatus =
      failed === 0 ? "sent" : sent === 0 ? "failed" : "partial";
    return { status, sent, failed };
  }
}
