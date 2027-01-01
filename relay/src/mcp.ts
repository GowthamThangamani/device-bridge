import { setTimeout as sleep } from "node:timers/promises";
import type { Request, Response } from "express";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StreamableHTTPServerTransport } from "@modelcontextprotocol/sdk/server/streamableHttp.js";
import { z } from "zod";
import type { RelayStore } from "./database.js";
import { newId } from "./secrets.js";
import { PushService } from "./push.js";

const choiceSchema = z.object({
  id: z.string().trim().min(1).max(100),
  label: z.string().trim().min(1).max(200)
}).strict();

export async function handleMcpRequest(
  request: Request,
  response: Response,
  hostId: string,
  store: RelayStore,
  push: PushService
): Promise<void> {
  const server = createMcpServer(hostId, store, push);
  const transport = new StreamableHTTPServerTransport({
    sessionIdGenerator: undefined
  });
  response.on("close", () => {
    void transport.close();
    void server.close();
  });
  await server.connect(transport);
  await transport.handleRequest(request, response, request.body);
}

function createMcpServer(
  hostId: string,
  store: RelayStore,
  push: PushService
): McpServer {
  const server = new McpServer({
    name: "agentbridge-mobile",
    version: "0.1.0"
  });

  server.registerTool(
    "request_mobile_input",
    {
      title: "Ask the user on Android",
      description:
        "Ask one concise question only when a user decision is necessary. Wait up to five minutes for the paired Android app. If it expires, do not repeat the same question; continue with a low-risk reversible assumption or stop at a safe checkpoint and explain the blocker. Never include passwords, tokens, private keys, or other secrets.",
      inputSchema: {
        title: z.string().trim().min(1).max(120),
        question: z.string().trim().min(1).max(8000),
        choices: z.array(choiceSchema).max(8).optional(),
        allowsFreeText: z.boolean().default(true),
        timeoutSeconds: z.number().int().min(30).max(300).default(300)
      }
    },
    async (
      { title, question, choices, allowsFreeText, timeoutSeconds },
      context
    ) => {
      const options = choices ?? [];
      if (options.length === 0 && !allowsFreeText) {
        return toolError("Provide at least one choice or allow a text answer.");
      }
      if (new Set(options.map((choice) => choice.id)).size !== options.length) {
        return toolError("Choice IDs must be unique.");
      }
      if (!store.hasPairedMobileDevices(hostId)) {
        return toolError("No Android phone is paired with this Windows host.");
      }

      const requestId = newId();
      const createdAt = new Date();
      const expiresAt = new Date(
        createdAt.getTime() + timeoutSeconds * 1000
      ).toISOString();
      store.createQuestion({
        id: requestId,
        hostId,
        title,
        question,
        choices: options,
        allowsFreeText,
        createdAt: createdAt.toISOString(),
        expiresAt
      });

      await push.sendToHost(
        store,
        hostId,
        "question",
        requestId
      );

      const result = await waitForAnswer(
        store,
        hostId,
        requestId,
        timeoutSeconds,
        context.signal
      );
      if (result.status === "answered") {
        const answer =
          result.text ??
          options.find((choice) => choice.id === result.choiceId)?.label ??
          result.choiceId ??
          "The user submitted an empty answer.";
        return {
          content: [{ type: "text", text: answer }]
        };
      }
      if (result.status === "cancelled") {
        store.cancelQuestion(requestId, hostId);
        return toolError("Waiting for the mobile answer was cancelled.");
      }
      return toolError("The mobile question expired before the user answered.");
    }
  );

  server.registerTool(
    "send_mobile_update",
    {
      title: "Send a Copilot update to Android",
      description:
        "Send a short completion or stuck update to the paired Android app. Keep the summary concise and omit secrets.",
      inputSchema: {
        kind: z.enum(["completed", "stuck"]),
        title: z.string().trim().min(1).max(120),
        summary: z.string().trim().min(1).max(1000)
      }
    },
    async ({ kind, title, summary }) => {
      store.addEvent({
        id: newId(),
        hostId,
        title,
        summary,
        kind,
        createdAt: new Date().toISOString()
      });
      const result = await push.sendToHost(store, hostId, kind);
      return {
        content: [{
          type: "text",
          text: `Update recorded. Mobile push status: ${result.status}.`
        }]
      };
    }
  );

  return server;
}

async function waitForAnswer(
  store: RelayStore,
  hostId: string,
  requestId: string,
  timeoutSeconds: number,
  signal: AbortSignal
): Promise<
  | { status: "answered"; text: string | null; choiceId: string | null }
  | { status: "expired" | "cancelled" }
> {
  const deadline = Date.now() + timeoutSeconds * 1000;
  while (Date.now() < deadline) {
    if (signal.aborted) {
      store.cancelQuestion(requestId, hostId);
      return { status: "cancelled" };
    }

    const result = store.getQuestionStatus(
      requestId,
      hostId,
      new Date().toISOString()
    );
    if (!result) return { status: "expired" };
    if (result.status !== "pending") return result;

    try {
      await sleep(1500, undefined, { signal });
    } catch (error) {
      if (!signal.aborted) throw error;
    }
  }

  const finalStatus = store.getQuestionStatus(
    requestId,
    hostId,
    new Date().toISOString()
  );
  if (finalStatus?.status === "answered") return finalStatus;
  if (finalStatus?.status === "cancelled") return finalStatus;
  return { status: "expired" };
}

function toolError(message: string) {
  return {
    isError: true,
    content: [{ type: "text" as const, text: message }]
  };
}
