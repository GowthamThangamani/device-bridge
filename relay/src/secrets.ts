import { createHash, randomBytes, randomInt, randomUUID } from "node:crypto";

export function newId(): string {
  return randomUUID();
}

export function newBearerToken(): string {
  return `ab1_${randomBytes(32).toString("base64url")}`;
}

export function hashSecret(value: string): string {
  return createHash("sha256").update(value, "utf8").digest("hex");
}

export function newPairingCode(): string {
  return randomInt(0, 100_000_000).toString().padStart(8, "0");
}
