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

test("requires a task to finish before the phone can submit its next prompt", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const submitTask = (instruction) => fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction })
  });

  const first = await submitTask("Complete the first job.");
  assert.equal(first.status, 202);
  const firstTaskId = (await first.json()).taskId;
  const rejected = await submitTask("Start the second job.");
  assert.equal(rejected.status, 409);

  const claimed = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  const firstCommand = (await claimed.json()).command;
  assert.equal(firstCommand.id, firstTaskId);
  const finished = await fetch(
    `${baseUrl}/v1/host/commands/${firstTaskId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ status: "completed", summary: "First job done." })
    }
  );
  assert.equal(finished.status, 200);

  const second = await submitTask("Start the second job.");
  assert.equal(second.status, 202);
  const secondTaskId = (await second.json()).taskId;
  const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  const secondCommand = (await next.json()).command;
  assert.equal(secondCommand.id, secondTaskId);
  assert.equal(secondCommand.sessionId, firstCommand.sessionId);
});

test("lists Copilot session history and resumes a selected prior session", async (t) => {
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
    return (await response.json()).taskId;
  };
  const finishTask = async (taskId, summary, output) => {
    const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
      headers: authHeaders(host.hostToken)
    });
    const command = (await next.json()).command;
    assert.equal(command.id, taskId);

    const progress = await fetch(
      `${baseUrl}/v1/host/commands/${taskId}/progress`,
      {
        method: "POST",
        headers: {
          ...authHeaders(host.hostToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({
          phase: "completed",
          message: "Copilot task completed.",
          output,
          actions: []
        })
      }
    );
    assert.equal(progress.status, 200);

    const result = await fetch(
      `${baseUrl}/v1/host/commands/${taskId}/result`,
      {
        method: "POST",
        headers: {
          ...authHeaders(host.hostToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({ status: "completed", summary })
      }
    );
    assert.equal(result.status, 200);
    return command;
  };
  const getSessions = async () => {
    const response = await fetch(`${baseUrl}/v1/mobile/sessions`, {
      headers: authHeaders(phone.accessToken)
    });
    assert.equal(response.status, 200);
    return response.json();
  };

  const firstTaskId = await submitTask("Build the first feature.");
  const firstCommand = await finishTask(
    firstTaskId,
    "First feature completed.",
    "First task output."
  );
  const firstSessionId = firstCommand.sessionId;

  let history = await getSessions();
  assert.equal(history.currentSessionId, firstSessionId);
  assert.equal(history.totalCount, 1);
  assert.equal(history.sessions[0].isCurrent, true);
  assert.equal(history.sessions[0].taskCount, 1);
  assert.equal(history.sessions[0].preview, "Build the first feature.");

  const detailResponse = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstSessionId}`,
    { headers: authHeaders(phone.accessToken) }
  );
  assert.equal(detailResponse.status, 200);
  const detail = await detailResponse.json();
  assert.equal(detail.sessionId, firstSessionId);
  assert.equal(detail.isCurrent, true);
  assert.equal(detail.totalTaskCount, 1);
  assert.equal(detail.hasMore, false);
  assert.equal(detail.tasks[0].instruction, "Build the first feature.");
  assert.equal(detail.tasks[0].summary, "First feature completed.");
  assert.equal(detail.tasks[0].output, "First task output.");

  const close = await fetch(`${baseUrl}/v1/mobile/session/close`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  assert.equal(close.status, 200);
  assert.deepEqual(await close.json(), { closed: true });

  history = await getSessions();
  assert.equal(history.currentSessionId, null);
  assert.equal(history.sessions.length, 1);
  assert.equal(history.sessions[0].isCurrent, false);

  const secondTaskId = await submitTask("Build a separate feature.");
  const secondCommand = await finishTask(
    secondTaskId,
    "Second feature completed.",
    "Second task output."
  );
  assert.notEqual(secondCommand.sessionId, firstSessionId);

  const resume = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstSessionId}/continue`,
    {
      method: "POST",
      headers: authHeaders(phone.accessToken)
    }
  );
  assert.equal(resume.status, 200);
  assert.deepEqual(await resume.json(), {
    continued: true,
    sessionId: firstSessionId
  });

  const thirdTaskId = await submitTask("Continue the first feature.");
  const thirdCommand = await finishTask(
    thirdTaskId,
    "First feature continued.",
    "Third task output."
  );
  assert.equal(thirdCommand.sessionId, firstSessionId);

  history = await getSessions();
  assert.equal(history.currentSessionId, firstSessionId);
  const resumedDetailResponse = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstSessionId}`,
    { headers: authHeaders(phone.accessToken) }
  );
  const resumedDetail = await resumedDetailResponse.json();
  assert.equal(resumedDetail.isCurrent, true);
  assert.equal(resumedDetail.totalTaskCount, 2);
  assert.deepEqual(
    resumedDetail.tasks.map((task) => task.instruction),
    ["Build the first feature.", "Continue the first feature."]
  );
  const olderPageResponse = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstSessionId}?offset=1`,
    { headers: authHeaders(phone.accessToken) }
  );
  assert.equal(olderPageResponse.status, 200);
  const olderPage = await olderPageResponse.json();
  assert.equal(olderPage.offset, 1);
  assert.deepEqual(
    olderPage.tasks.map((task) => task.instruction),
    ["Build the first feature."]
  );
});

test("session history is device-scoped and switching is blocked during a task", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const nextPairingResponse = await fetch(`${baseUrl}/v1/host/pairing`, {
    method: "POST",
    headers: authHeaders(host.hostToken)
  });
  assert.equal(nextPairingResponse.status, 200);
  const secondPhone = await pairPhone(
    baseUrl,
    (await nextPairingResponse.json()).pairingCode,
    "Second phone"
  );

  const firstTask = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction: "Create a session for this phone." })
  });
  assert.equal(firstTask.status, 202);
  const firstTaskId = (await firstTask.json()).taskId;
  const claimed = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  const firstCommand = (await claimed.json()).command;
  assert.equal(firstCommand.id, firstTaskId);

  const finish = await fetch(
    `${baseUrl}/v1/host/commands/${firstTaskId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        status: "completed",
        summary: "First task completed."
      })
    }
  );
  assert.equal(finish.status, 200);

  const hiddenDetail = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstCommand.sessionId}`,
    { headers: authHeaders(secondPhone.accessToken) }
  );
  assert.equal(hiddenDetail.status, 404);
  const secondPhoneHistory = await fetch(`${baseUrl}/v1/mobile/sessions`, {
    headers: authHeaders(secondPhone.accessToken)
  });
  assert.equal(secondPhoneHistory.status, 200);
  const secondPhoneSessions = await secondPhoneHistory.json();
  assert.equal(secondPhoneSessions.currentSessionId, null);
  assert.equal(secondPhoneSessions.totalCount, 0);
  assert.deepEqual(secondPhoneSessions.sessions, []);
  const hiddenContinue = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstCommand.sessionId}/continue`,
    {
      method: "POST",
      headers: authHeaders(secondPhone.accessToken)
    }
  );
  assert.equal(hiddenContinue.status, 404);

  const close = await fetch(`${baseUrl}/v1/mobile/session/close`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  assert.equal(close.status, 200);
  const activeTask = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction: "Keep this task running." })
  });
  assert.equal(activeTask.status, 202);

  const blockedContinue = await fetch(
    `${baseUrl}/v1/mobile/sessions/${firstCommand.sessionId}/continue`,
    {
      method: "POST",
      headers: authHeaders(phone.accessToken)
    }
  );
  assert.equal(blockedContinue.status, 409);
});

test("phone stop signal reaches running tasks and cancels queued tasks before start", async (t) => {
  const { baseUrl, store } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const secondPairing = await fetch(`${baseUrl}/v1/host/pairing`, {
    method: "POST",
    headers: {
      ...authHeaders(host.hostToken),
      "content-type": "application/json"
    },
    body: "{}"
  });
  const secondPhone = await pairPhone(
    baseUrl,
    (await secondPairing.json()).pairingCode,
    "Second phone"
  );
  const submitTask = async (accessToken, instruction) => {
    const response = await fetch(`${baseUrl}/v1/mobile/tasks`, {
      method: "POST",
      headers: {
        ...authHeaders(accessToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ instruction })
    });
    assert.equal(response.status, 202);
    return (await response.json()).taskId;
  };
  const runningTaskId = await submitTask(phone.accessToken, "Run the first task.");
  const queuedTaskId = await submitTask(secondPhone.accessToken, "Run the second task.");
  const claimed = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await claimed.json()).command.id, runningTaskId);

  const stopRunning = await fetch(
    `${baseUrl}/v1/mobile/tasks/${runningTaskId}/cancel`,
    {
      method: "POST",
      headers: authHeaders(phone.accessToken)
    }
  );
  assert.equal(stopRunning.status, 202);

  const progress = await fetch(
    `${baseUrl}/v1/host/commands/${runningTaskId}/progress`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        phase: "cancelling",
        message: "Stopping after phone request.",
        output: "",
        actions: []
      })
    }
  );
  assert.deepEqual(await progress.json(), {
    updated: true,
    cancelRequested: true
  });

  const stoppedResult = await fetch(
    `${baseUrl}/v1/host/commands/${runningTaskId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ status: "failed", summary: "Stopped from phone." })
    }
  );
  assert.equal(stoppedResult.status, 200);

  const stopQueued = await fetch(
    `${baseUrl}/v1/mobile/tasks/${queuedTaskId}/cancel`,
    {
      method: "POST",
      headers: authHeaders(secondPhone.accessToken)
    }
  );
  assert.equal(stopQueued.status, 202);

  const next = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await next.json()).command, null);
  assert.ok(
    store.getRecentEvents(host.hostId, secondPhone.deviceId)
      .some((event) => event.summary.includes("stopped before the Windows host started"))
  );
});

test("streams desktop progress, accepts phone cancellation, and clears local activity", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const queued = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({
      instruction: "Open Notepad and type Hello World.",
      controlDesktop: true
    })
  });
  assert.equal(queued.status, 202);
  const { taskId } = await queued.json();

  let inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  let snapshot = await inbox.json();
  assert.equal(snapshot.activeTask.id, taskId);
  assert.equal(snapshot.activeTask.status, "queued");
  assert.equal(snapshot.activeTask.phase, "queued");

  const claimed = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await claimed.json()).command.id, taskId);

  const progress = await fetch(
    `${baseUrl}/v1/host/commands/${taskId}/progress`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        phase: "planning",
        message: "Copilot is inspecting the current screen.",
        output: "{\"action\":\"click\"",
        actions: ["Proposed: Open Notepad."]
      })
    }
  );
  assert.equal(progress.status, 200);
  assert.equal((await progress.json()).cancelRequested, false);

  inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  snapshot = await inbox.json();
  assert.equal(snapshot.activeTask.phase, "planning");
  assert.equal(snapshot.activeTask.output, "{\"action\":\"click\"");
  assert.deepEqual(snapshot.activeTask.actions, ["Proposed: Open Notepad."]);

  const cancel = await fetch(`${baseUrl}/v1/mobile/tasks/${taskId}/cancel`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: "{}"
  });
  assert.equal(cancel.status, 202);

  const cancellationCheck = await fetch(
    `${baseUrl}/v1/host/commands/${taskId}/progress`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        phase: "cancelling",
        message: "Phone requested that the task stop.",
        output: "{\"action\":\"click\"",
        actions: ["Proposed: Open Notepad."]
      })
    }
  );
  assert.equal(cancellationCheck.status, 200);
  assert.equal((await cancellationCheck.json()).cancelRequested, true);

  const finished = await fetch(
    `${baseUrl}/v1/host/commands/${taskId}/result`,
    {
      method: "POST",
      headers: {
        ...authHeaders(host.hostToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({
        status: "failed",
        summary: "Task cancelled from the phone."
      })
    }
  );
  assert.equal(finished.status, 200);

  const cleared = await fetch(`${baseUrl}/v1/mobile/activity/clear`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  assert.equal(cleared.status, 200);

  inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  snapshot = await inbox.json();
  assert.equal(snapshot.activeTask, null);
  assert.deepEqual(snapshot.recentEvents, []);
});

test("reports recent host and phone activity", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const beforePhoneActivity = await fetch(`${baseUrl}/v1/host/status`, {
    headers: authHeaders(host.hostToken)
  });
  const initialStatus = await beforePhoneActivity.json();
  assert.equal(initialStatus.mobileDevices[0].online, false);
  assert.equal(initialStatus.mobileDevices[0].lastSeenAt, null);

  const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  assert.equal((await inbox.json()).hostStatus.online, true);

  const afterPhoneActivity = await fetch(`${baseUrl}/v1/host/status`, {
    headers: authHeaders(host.hostToken)
  });
  const updatedStatus = await afterPhoneActivity.json();
  assert.equal(updatedStatus.mobileDevices[0].online, true);
  assert.equal(updatedStatus.mobileDevices[0].deviceName, "Test phone");
  assert.equal(typeof updatedStatus.mobileDevices[0].createdAt, "string");
});

test("paired phone registrations can be revoked to free pairing slots", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phones = [];
  let pairingCode = host.pairingCode;

  for (let index = 0; index < 3; index += 1) {
    if (index > 0) {
      const nextCode = await fetch(`${baseUrl}/v1/host/pairing`, {
        method: "POST",
        headers: authHeaders(host.hostToken)
      });
      assert.equal(nextCode.status, 200);
      pairingCode = (await nextCode.json()).pairingCode;
    }
    phones.push(await pairPhone(baseUrl, pairingCode, `Test phone ${index + 1}`));
  }

  const replacementCodeResponse = await fetch(`${baseUrl}/v1/host/pairing`, {
    method: "POST",
    headers: authHeaders(host.hostToken)
  });
  assert.equal(replacementCodeResponse.status, 200);
  const replacementCode = (await replacementCodeResponse.json()).pairingCode;
  const limitedPair = await fetch(`${baseUrl}/v1/mobile/pair`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({
      pairingCode: replacementCode,
      deviceName: "Replacement phone",
      platform: "android"
    })
  });
  assert.equal(limitedPair.status, 409);
  assert.match((await limitedPair.json()).message, /3 paired phone registrations/);

  const otherHost = await registerHost(baseUrl);
  const crossHostDelete = await fetch(
    `${baseUrl}/v1/host/mobile-devices/${phones[1].deviceId}`,
    {
      method: "DELETE",
      headers: authHeaders(otherHost.hostToken)
    }
  );
  assert.equal(crossHostDelete.status, 404);

  const hostDelete = await fetch(
    `${baseUrl}/v1/host/mobile-devices/${phones[1].deviceId}`,
    {
      method: "DELETE",
      headers: authHeaders(host.hostToken)
    }
  );
  assert.equal(hostDelete.status, 200);
  assert.deepEqual(await hostDelete.json(), { disconnected: true });

  const revokedPhone = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phones[1].accessToken)
  });
  assert.equal(revokedPhone.status, 401);

  const replacement = await pairPhone(baseUrl, replacementCode, "Replacement phone");
  assert.ok(replacement.accessToken);

  const mobileDisconnect = await fetch(`${baseUrl}/v1/mobile/device`, {
    method: "DELETE",
    headers: authHeaders(phones[0].accessToken)
  });
  assert.equal(mobileDisconnect.status, 200);
  assert.deepEqual(await mobileDisconnect.json(), { disconnected: true });

  const selfRevokedPhone = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phones[0].accessToken)
  });
  assert.equal(selfRevokedPhone.status, 401);

  const status = await fetch(`${baseUrl}/v1/host/status`, {
    headers: authHeaders(host.hostToken)
  });
  assert.deepEqual(
    (await status.json()).mobileDevices.map((device) => device.deviceName).sort(),
    ["Replacement phone", "Test phone 3"]
  );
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
  const finishTask = async (taskId) => {
    const response = await fetch(
      `${baseUrl}/v1/host/commands/${taskId}/result`,
      {
        method: "POST",
        headers: {
          ...authHeaders(host.hostToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({ status: "completed", summary: "Task complete." })
      }
    );
    assert.equal(response.status, 200);
  };

  const firstTask = await submitTask("Inspect the project.");
  const firstCommand = await claimTask(firstTask.taskId);
  assert.match(
    firstCommand.sessionId,
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
  );
  await finishTask(firstTask.taskId);

  const secondTask = await submitTask("Continue with the next step.");
  const secondCommand = await claimTask(secondTask.taskId);
  assert.equal(secondCommand.sessionId, firstCommand.sessionId);
  await finishTask(secondTask.taskId);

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

test("queues desktop-control tasks only when the phone explicitly requests them", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const submitTask = async (instruction, controlDesktop) => {
    const response = await fetch(`${baseUrl}/v1/mobile/tasks`, {
      method: "POST",
      headers: {
        ...authHeaders(phone.accessToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ instruction, controlDesktop })
    });
    assert.equal(response.status, 202);
    return response.json();
  };
  const claimTask = async () => {
    const response = await fetch(`${baseUrl}/v1/host/commands/next`, {
      headers: authHeaders(host.hostToken)
    });
    assert.equal(response.status, 200);
    return (await response.json()).command;
  };
  const finishTask = async (taskId) => {
    const response = await fetch(
      `${baseUrl}/v1/host/commands/${taskId}/result`,
      {
        method: "POST",
        headers: {
          ...authHeaders(host.hostToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({ status: "completed", summary: "Task complete." })
      }
    );
    assert.equal(response.status, 200);
  };

  const desktopTask = await submitTask("Open the calculator.", true);
  const desktopCommand = await claimTask();
  assert.equal(desktopCommand.id, desktopTask.taskId);
  assert.equal(desktopCommand.kind, "desktop");
  assert.equal(desktopCommand.instruction, "Open the calculator.");
  assert.match(
    desktopCommand.sessionId,
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
  );
  await finishTask(desktopTask.taskId);

  const regularTask = await submitTask("Review a file.", false);
  const regularCommand = await claimTask();
  assert.equal(regularCommand.id, regularTask.taskId);
  assert.equal(regularCommand.kind, "copilot");
  assert.equal(regularCommand.sessionId, desktopCommand.sessionId);
});

test("adds status and session columns to existing relay tables", (t) => {
  const dataDirectory = mkdtempSync(join(tmpdir(), "agentbridge-relay-migration-"));
  const databasePath = join(dataDirectory, "relay.sqlite");
  const legacyDatabase = new Database(databasePath);
  legacyDatabase.exec(`
    CREATE TABLE hosts (
      id TEXT PRIMARY KEY,
      token_hash TEXT NOT NULL UNIQUE,
      created_at TEXT NOT NULL
    );
    CREATE TABLE mobile_devices (
      id TEXT PRIMARY KEY,
      host_id TEXT NOT NULL,
      token_hash TEXT NOT NULL UNIQUE,
      device_name TEXT NOT NULL,
      platform TEXT NOT NULL,
      push_token TEXT,
      created_at TEXT NOT NULL
    );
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
  store.markHostSeen("host-id", createdAt);
  store.markMobileDeviceSeen("device-id", createdAt);
  assert.equal(store.getHostLastSeenAt("host-id"), createdAt);
  assert.equal(store.getMobileDevicePresence("host-id")[0].lastSeenAt, createdAt);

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

test("lets the authenticated Windows host cancel a pending mobile approval", async (t) => {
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
      title: "Approve mouse click",
      question: "Approve click at (100, 100)?",
      choices: [{ id: "approve", label: "Approve" }],
      allowsFreeText: false,
      timeoutSeconds: 30
    })
  });
  assert.equal(created.status, 201);
  const { requestId } = await created.json();

  const unauthorized = await fetch(
    `${baseUrl}/v1/host/requests/${requestId}/cancel`,
    { method: "POST" }
  );
  assert.equal(unauthorized.status, 401);

  const cancelled = await fetch(
    `${baseUrl}/v1/host/requests/${requestId}/cancel`,
    {
      method: "POST",
      headers: authHeaders(host.hostToken)
    }
  );
  assert.equal(cancelled.status, 200);
  assert.deepEqual(await cancelled.json(), { cancelled: true });

  const status = await fetch(`${baseUrl}/v1/host/requests/${requestId}`, {
    headers: authHeaders(host.hostToken)
  });
  assert.deepEqual(await status.json(), { status: "cancelled" });

  const answer = await fetch(
    `${baseUrl}/v1/mobile/requests/${requestId}/answer`,
    {
      method: "POST",
      headers: {
        ...authHeaders(phone.accessToken),
        "content-type": "application/json"
      },
      body: JSON.stringify({ choiceId: "approve" })
    }
  );
  assert.equal(answer.status, 409);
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

test("rejects mobile MCP questions that exceed the five-minute wait", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const client = new Client({ name: "timeout-limit-test", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(
    new URL(`${baseUrl}/mcp`),
    { requestInit: { headers: authHeaders(host.hostToken) } }
  );
  await client.connect(transport);

  try {
    const result = await client.callTool({
      name: "request_mobile_input",
      arguments: {
        title: "Choose an approach",
        question: "Should I continue?",
        timeoutSeconds: 301
      }
    });
    assert.equal(result.isError, true);
  } finally {
    await client.close();
  }
});

test("task-scoped MCP capability expires when the Copilot task completes", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const queued = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction: "Ask before choosing an approach." })
  });
  assert.equal(queued.status, 202);
  const { taskId } = await queued.json();

  const claimed = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await claimed.json()).command.id, taskId);

  const issued = await fetch(`${baseUrl}/v1/host/mcp-capability`, {
    method: "POST",
    headers: {
      ...authHeaders(host.hostToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ commandId: taskId })
  });
  assert.equal(issued.status, 201);
  const { token } = await issued.json();

  const hostEndpoint = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(token)
  });
  assert.equal(hostEndpoint.status, 401);

  const client = new Client({ name: "scoped-mcp-test", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(
    new URL(`${baseUrl}/mcp`),
    { requestInit: { headers: authHeaders(token) } }
  );
  await client.connect(transport);

  try {
    const answerPromise = client.callTool({
      name: "request_mobile_input",
      arguments: {
        title: "Choose an approach",
        question: "Should I update the existing implementation?",
        choices: [{ id: "yes", label: "Yes" }],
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
        body: JSON.stringify({ choiceId: "yes" })
      }
    );
    assert.equal(answer.status, 200);
    assert.equal((await answerPromise).content[0].text, "Yes");

    const completed = await fetch(
      `${baseUrl}/v1/host/commands/${taskId}/result`,
      {
        method: "POST",
        headers: {
          ...authHeaders(host.hostToken),
          "content-type": "application/json"
        },
        body: JSON.stringify({ status: "completed", summary: "Task complete." })
      }
    );
    assert.equal(completed.status, 200);
  } finally {
    await client.close();
  }

  const revoked = await fetch(`${baseUrl}/mcp`, {
    headers: authHeaders(token)
  });
  assert.equal(revoked.status, 401);
});

test("host can issue an unbound MCP capability for a local Copilot session", async (t) => {
  const { baseUrl, store } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const issued = await fetch(`${baseUrl}/v1/host/mcp-capability`, {
    method: "POST",
    headers: {
      ...authHeaders(host.hostToken),
      "content-type": "application/json"
    },
    body: "{}"
  });
  assert.equal(issued.status, 201);
  const { token } = await issued.json();

  const client = new Client({ name: "local-scoped-mcp-test", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(
    new URL(`${baseUrl}/mcp`),
    { requestInit: { headers: authHeaders(token) } }
  );
  await client.connect(transport);
  try {
    const update = await client.callTool({
      name: "send_mobile_update",
      arguments: {
        kind: "completed",
        title: "Local task complete",
        summary: "The local Copilot task completed."
      }
    });
    assert.notEqual(update.isError, true);
    assert.ok(
      store.getRecentEvents(host.hostId, phone.deviceId)
        .some((event) => event.title === "Local task complete")
    );
  } finally {
    await client.close();
  }
});

test("host can claim screenshots without claiming queued Copilot tasks", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);

  const task = await fetch(`${baseUrl}/v1/mobile/tasks`, {
    method: "POST",
    headers: {
      ...authHeaders(phone.accessToken),
      "content-type": "application/json"
    },
    body: JSON.stringify({ instruction: "Review the project." })
  });
  const { taskId } = await task.json();

  const screenshot = await fetch(`${baseUrl}/v1/mobile/screenshots/request`, {
    method: "POST",
    headers: authHeaders(phone.accessToken)
  });
  const { commandId } = await screenshot.json();

  const screenshotCommand = await fetch(
    `${baseUrl}/v1/host/commands/next?screenshotOnly=true`,
    { headers: authHeaders(host.hostToken) }
  );
  assert.equal((await screenshotCommand.json()).command.kind, "screenshot");

  const copilotCommand = await fetch(`${baseUrl}/v1/host/commands/next`, {
    headers: authHeaders(host.hostToken)
  });
  assert.equal((await copilotCommand.json()).command.id, taskId);
  assert.notEqual(taskId, commandId);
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

test("delivers a final desktop screenshot without a separate screenshot request", async (t) => {
  const { baseUrl } = await createFixture(t);
  const host = await registerHost(baseUrl);
  const phone = await pairPhone(baseUrl, host.pairingCode);
  const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

  const upload = await fetch(`${baseUrl}/v1/host/screenshots`, {
    method: "POST",
    headers: authHeaders(host.hostToken, { "content-type": "image/png" }),
    body: png
  });
  assert.equal(upload.status, 201);
  const { screenshotId } = await upload.json();

  const inbox = await fetch(`${baseUrl}/v1/mobile/inbox`, {
    headers: authHeaders(phone.accessToken)
  });
  const events = (await inbox.json()).recentEvents;
  const screenshotEvent = events.find((event) => event.screenshotId === screenshotId);
  assert.ok(screenshotEvent);
  assert.equal(screenshotEvent.kind, "screenshot");

  const download = await fetch(
    `${baseUrl}/v1/mobile/screenshots/${screenshotId}`,
    { headers: authHeaders(phone.accessToken) }
  );
  assert.equal(download.status, 200);
  assert.deepEqual(Buffer.from(await download.arrayBuffer()), png);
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
