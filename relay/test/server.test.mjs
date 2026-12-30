import assert from "node:assert/strict";
import { createServer } from "node:http";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, test } from "node:test";
import Database from "better-sqlite3";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { RelayStore } from "../dist/database.js";
import { createRelayApp } from "../dist/server.js";

const previousNodeEnv = process.env.NODE_ENV;
process.env.NODE_ENV = "test";
after(() => {
  if (previousNodeEnv === undefined) {
    delete process.env.NODE_ENV;
  } else {
    process.env.NODE_ENV = previousNodeEnv;
  }
});

async function createFixture(t) {
  const dataDirectory = mkdtempSync(join(tmpdir(), "agentbridge-relay-test-"));
  const store = new RelayStore(join(dataDirectory, "relay.sqlite"));
  const push = {
    isConfigured: false,
    async sendToHost() {
      return { status: "not-configured", sent: 0, failed: 0 };
    }
  };
  const server = createServer(
    createRelayApp({ store, push, dataDirectory })
  );
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  const address = server.address();
  assert.ok(address && typeof address === "object");

  t.after(async () => {
    await new Promise((resolve) => server.close(resolve));
    store.close();
    rmSync(dataDirectory, { recursive: true, force: true });
  });

  return {
    baseUrl: `http://127.0.0.1:${address.port}`,
    store
  };
}

async function registerHost(baseUrl) {
  const response = await fetch(`${baseUrl}/v1/host/register`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: "{}"
  });
  assert.equal(response.status, 201);
  return response.json();
}

async function pairPhone(baseUrl, pairingCode, deviceName = "Test phone") {
  const response = await fetch(`${baseUrl}/v1/mobile/pair`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({
      pairingCode,
      deviceName,
      platform: "android"
    })
  });
  assert.equal(response.status, 201);
  return response.json();
}

function authHeaders(token, additional = {}) {
  return {
    authorization: `Bearer ${token}`,
    ...additional
  };
}

test("pairs a phone once and processes a queued Copilot task", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const secondPair = await fetch(`${baseUrl}/v1/mobile/pair`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({
      pairingCode: host.pairingCode,
      deviceName: "Second phone",
      platform: "android"
    })
  });
  assert.equal(secondPair.status, 401);

  const unauthorized = await fetch(`${baseUrl}/v1/host/commands/next`);
  assert.equal(unauthorized.status, 401);

  const queued = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction: "Review the current project structure." })
  });
  assert.equal(queued.status, 202);
  const { taskId } = await queued.json();

  const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal(next.status, 200);
  const command = (await next.json()).command;
  assert.equal(command.id, taskId);
  assert.equal(command.kind, "copilot");
  assert.equal(command.instruction, "Review the current project structure.");
  assert.match(
    command.sessionId,
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
  );

  const result = await fetch(
    `${baseUrl}/v1/host/commands/${taskId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        status: "completed",
        summary: "Copilot completed the task."
      })
    }
  );
  assert.equal(result.status, 200);

  const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  const snapshot = await inbox.json();
  assert.equal(snapshot.recentEvents[0].kind, "completed");
  assert.equal(snapshot.recentEvents[0].summary, "Copilot completed the task.");
});

test("reuses a mobile Copilot session until the phone closes it", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const submitTask = async (instruction) => {
    const response = await fetch(`${baseUrl}/v1/mobile/tasks`, {
      method: "POST",
      headers: {
        ...authHeaders(phone.accessToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ instruction })
    });
    assert.equal(response.status, 202);
    return response.json();
  };
  const claimTask = async (taskId) => {
    const response = await fetch(`${baseUrl}/v1/host/commands/next`, {
      headers: authHeaders(host.hostToken)
    });
    assert.equal(response.status, 200);
    const command = (await response.json()).command;
    assert.equal(command.id, taskId);
    return command;
  };

  const firstTask = await submitTask("Inspect the project.");
  const firstCommand = await claimTask(firstTask.taskId);
  assert.match(
    firstCommand.sessionId,
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
  );

  const secondTask = await submitTask("Continue with the next step.");
  const secondCommand = await claimTask(secondTask.taskId);
  assert.equal(secondCommand.sessionId, firstCommand.sessionId);

  const unauthenticatedClose = await fetch(
    `${baseUrl}/v1/mobile/session/close`,
    { method: "POST" }
  );
  assert.equal(unauthenticatedClose.status, 401);

  const close = await fetch(`${baseUrl}/v1/mobile/session/close`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  assert.equal(close.status, 200);
  assert.deepEqual(await close.json(), { closed: true });

  const thirdTask = await submitTask("Start a fresh session.");
  const thirdCommand = await claimTask(thirdTask.taskId);
  assert.notEqual(thirdCommand.sessionId, firstCommand.sessionId);
});

test("adds the Copilot session column to an existing commands table", (t) => {
  const dataDirectory = mkdtempSync(join(tmpdir(), "agentbridge-relay-migration-"));
  const databasePath = join(dataDirectory, "relay.sqlite");
  const legacyDatabase = new Database(databasePath);
  legacyDatabase.exec(`
    CREATE TABLE commands (
      id TEXT PRIMARY KEY,
      host_id TEXT NOT NULL,
      mobile_device_id TEXT,
      kind TEXT NOT NULL,
      instruction TEXT,
      status TEXT NOT NULL,
      summary TEXT,
      created_at TEXT NOT NULL,
      started_at TEXT,
      completed_at TEXT
    );
  `);
  legacyDatabase.close();

  const store = new RelayStore(databasePath);
  t.after(() => {
    store.close();
    rmSync(dataDirectory, { recursive: true, force: true });
  });

  const createdAt = new Date().toISOString();
  const expiresAt = new Date(Date.now() + 60_000).toISOString();
  store.createHost("host-id", "host-token-hash", createdAt);
  store.createPairingCode("host-id", "pairing-code-hash", expiresAt);
  assert.deepEqual(
    store.pairMobileDevice({
      codeHash: "pairing-code-hash",
      deviceId: "device-id",
      tokenHash: "device-token-hash",
      deviceName: "Test phone",
      platform: "android",
      createdAt
    }),
    { kind: "paired", hostId: "host-id" }
  );

  assert.equal(
    store.createCommand({
      id: "task-id",
      hostId: "host-id",
      mobileDeviceId: "device-id",
      instruction: "Test migration",
      newSessionId: "5b01b775-4a14-47c3-8c43-963e1df8b290",
      createdAt
    }),
    "created"
  );
  assert.equal(
    store.claimNextCommand("host-id", createdAt).sessionId,
    "5b01b775-4a14-47c3-8c43-963e1df8b290"
  );
});

test("returns a phone answer to the authenticated Windows host", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const created = await fetch(`${baseUrl}/v1/host/requests`, {
    method: "POST",
    headers: {
      ...authHeaders(host.hostToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({
      title: "Choose an approach",
      question: "Which option should Copilot use?",
      choices: [
        { id: "simple", label: "Keep it simple" },
        { id: "robust", label: "Add retries" }
      ],
      allowsFreeText: true,
      timeoutSeconds: 30
    })
  });
  assert.equal(created.status, 201);
  const { requestId } = await created.json();

  const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  assert.equal((await inbox.json()).pendingRequests[0].id, requestId);

  const answer = await fetch(
    `${baseUrl}/v1/mobile/requests/${requestId}/answer`,
    {
      method: "POST",
      headers: {
        ...authHeaders(phone.accessToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ choiceId: "robust" })
    }
  );
  assert.equal(answer.status, 200);

  const status = await fetch(`${baseUrl}/v1/host/requests/${requestId}`, {
    headers: authHeaders(host.hostToken)
  });
  assert.deepEqual(await status.json(), {
    status: "answered",
    text: null,
    choiceId: "robust"
  });
});

test("keeps the MCP request open until the paired phone answers", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const client = new Client({ name: "relay-integration-test", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(
    new URL(`${baseUrl}/mcp`),
    { requestInit: { headers: authHeaders(host.hostToken) } }
  );
  await client.connect(transport);

  try {
    const answerPromise = client.callTool({
      name: "request_mobile_input",
      arguments: {
        title: "Choose an approach",
        question: "Should the task continue?",
        choices: [{ id: "continue", label: "Continue" }],
        allowsFreeText: false,
        timeoutSeconds: 30
      }
    });

    let question;
    for (let attempt = 0; attempt < 80 && !question; attempt += 1) {
      const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
        headers: authHeaders(phone.accessToken)
      });
      question = (await inbox.json()).pendingRequests[0];
      if (!question) {
        await new Promise((resolve) => setTimeout(resolve, 25));
      }
    }
    assert.ok(question, "MCP question should appear in the phone inbox");

    const answer = await fetch(
      `${baseUrl}/v1/mobile/requests/${question.id}/answer`,
      {
        method: "POST",
        headers: {
          ...authHeaders(phone.accessToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({ choiceId: "continue" })
      }
    );
    assert.equal(answer.status, 200);

    const result = await answerPromise;
    assert.notEqual(result.isError, true);
    assert.equal(result.content[0].text, "Continue");
  } finally {
    await client.close();
  }
});

test("authorizes screenshot retrieval by paired phone and enforces expiry", async (t) => {
  const { baseUrl, store } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const otherHost = await registerHost(baseUrl);
  const otherPhone = await pairPhone(baseUrl, otherHost.pairingCode, "Other phone");

  const requested = await fetch(`${baseUrl}/v1/mobile/screenshots/request`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  assert.equal(requested.status, 202);
  const { commandId } = await requested.json();

  const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await next.json()).command.kind, "screenshot");

  const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  const upload = await fetch(`${baseUrl}/v1/host/screenshots`, {
    method: "POST",
    headers: authHeaders(host.hostToken, {
      "content-type": "image/png",
      "x-command-id": commandId
    }),
    body: png
  });
  assert.equal(upload.status, 201);
  const { screenshotId } = await upload.json();

  const unauthenticated = await fetch(
    `${baseUrl}/v1/mobile/screenshots/${screenshotId}`
  );
  assert.equal(unauthenticated.status, 401);

  const crossHost = await fetch(
    `${baseUrl}/v1/mobile/screenshots/${screenshotId}`,
    { headers: authHeaders(otherPhone.accessToken) }
  );
  assert.equal(crossHost.status, 404);

  const download = await fetch(
    `${baseUrl}/v1/mobile/screenshots/${screenshotId}`,
    { headers: authHeaders(phone.accessToken) }
  );
  assert.equal(download.status, 200);
  assert.equal(download.headers.get("content-type"), "image/png");
  assert.deepEqual(Buffer.from(await download.arrayBuffer()), png);

  const future = new Date(Date.now() + 25 * 60 * 60 * 1000).toISOString();
  assert.equal(store.getScreenshot(host.hostId, screenshotId, future), undefined);
});

test("marks a failed screenshot request and surfaces the event", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const requested = await fetch(`${baseUrl}/v1/mobile/screenshots/request`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  const { commandId } = await requested.json();
  const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await next.json()).command.id, commandId);

  const result = await fetch(
    `${baseUrl}/v1/host/commands/${commandId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        status: "failed",
        summary: "Screenshot could not be uploaded."
      })
    }
  );
  assert.equal(result.status, 200);

  const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  const event = (await inbox.json()).recentEvents[0];
  assert.equal(event.title, "Screenshot request failed");
  assert.equal(event.kind, "stuck");
});
