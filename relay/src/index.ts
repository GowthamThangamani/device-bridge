import { mkdirSync } from "node:fs";
import { join, resolve } from "node:path";
import { createRelayApp, pruneExpiredScreenshots } from "./server.js";
import { RelayStore } from "./database.js";
import { PushService } from "./push.js";

process.umask(0o077);

const dataDirectory = resolve(process.env.DATA_DIR ?? "data");
mkdirSync(dataDirectory, { recursive: true, mode: 0o700 });

const store = new RelayStore(join(dataDirectory, "agentbridge.sqlite"));
const push = new PushService();
const app = createRelayApp({ store, push, dataDirectory });
const port = Number(process.env.PORT ?? "8080");
if (!Number.isInteger(port) || port < 1 || port > 65535) {
  throw new Error("PORT must be a valid TCP port.");
}
const host = process.env.HOST ?? "127.0.0.1";
const server = app.listen(port, host, () => {
  console.info(`AgentBridge relay listening on ${host}:${port}.`);
});

const cleanupTimer = setInterval(() => {
  pruneExpiredScreenshots(store, dataDirectory);
}, 60 * 60 * 1000);
cleanupTimer.unref();
pruneExpiredScreenshots(store, dataDirectory);

function shutdown(signal: string): void {
  console.info(`Received ${signal}; shutting down relay.`);
  clearInterval(cleanupTimer);
  server.close((error) => {
    store.close();
    if (error) {
      console.error(`Relay shutdown failed: ${error.message}`);
      process.exitCode = 1;
    }
  });
}

process.once("SIGINT", () => shutdown("SIGINT"));
process.once("SIGTERM", () => shutdown("SIGTERM"));
