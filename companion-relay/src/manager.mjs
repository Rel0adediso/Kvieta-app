import { DurableObject } from "cloudflare:workers";

const tokenFormat = /^[a-f0-9]{64}$/;
const idFormat = /^[a-f0-9]{32}$/;
const base64 = /^[A-Za-z0-9+/]+={0,2}$/;
const maxBody = 18_000;
const maxLifetime = 10 * 60_000;
const headers = { "Cache-Control": "no-store", "Content-Type": "application/json", "X-Content-Type-Options": "nosniff" };
const response = (status, body = null) =>
  new Response(body === null ? null : JSON.stringify(body), { status, headers });

async function hashToken(token) {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(token));
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, "0")).join("");
}

async function readBody(request) {
  if (!request.body || Number(request.headers.get("Content-Length")) > maxBody) return null;
  const reader = request.body.getReader();
  const decoder = new TextDecoder("utf-8", { fatal: true });
  let text = "";
  let count = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) return JSON.parse(text + decoder.decode());
      count += value.length;
      if (count > maxBody) {
        await reader.cancel();
        return null;
      }
      text += decoder.decode(value, { stream: true });
    }
  } catch {
    return null;
  } finally {
    reader.releaseLock();
  }
}

export async function managerResponse(request, env, path) {
  if (path === "/manager" || path === "/manager/app.js" || path === "/manager/styles.css") {
    if (request.method !== "GET" && request.method !== "HEAD") return response(405);
    const assetPath = path === "/manager" ? "/manager.html" : path.endsWith(".js") ? "/companion.js" : "/manager.css";
    const asset = await env.ASSETS.fetch(new Request(new URL(assetPath, request.url), { method: request.method }));
    const security = new Headers(asset.headers);
    security.set("Cache-Control", "no-store");
    security.set("Content-Security-Policy", "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'");
    security.set("Referrer-Policy", "no-referrer");
    security.set("X-Content-Type-Options", "nosniff");
    security.set("X-Robots-Tag", "noindex");
    return new Response(asset.body, { status: asset.status, headers: security });
  }

  const match = /^\/v1\/manager\/([a-f0-9]{64})(?:\/(requests|response)(?:\/([a-f0-9]{32}))?)?$/.exec(path);
  if (!match || new URL(request.url).search) return response(404);
  const [, room, operation, id] = match;
  const token = request.headers.get("Authorization")?.match(/^Bearer ([a-f0-9]{64})$/)?.[1];
  if (!token) return response(401);
  const ip = request.headers.get("CF-Connecting-IP") ?? "local";
  if (!(await env.MANAGER_REQUEST_LIMIT.limit({ key: ip })).success) return response(429);
  const hash = await hashToken(token);
  const box = env.MANAGER_MAILBOX.getByName(room.slice(0, 2));

  if (!operation && request.method === "PUT") {
    if (hash !== room) return response(403);
    if (!(await env.ROOM_CREATION_LIMIT.limit({ key: ip })).success) return response(429);
    const body = await readBody(request);
    const now = Date.now();
    if (!body || !tokenFormat.test(body.readerHash) || !Number.isSafeInteger(body.expiresAt) ||
        body.expiresAt <= now || body.expiresAt > now + maxLifetime) return response(400);
    return box.open(room, body.readerHash, body.expiresAt);
  }

  if (operation === "requests" && !id) {
    if (request.method === "GET") {
      if (hash !== room) return response(403);
      return box.pending(room);
    }
    if (request.method === "POST") {
      const body = await readBody(request);
      if (!body || !idFormat.test(body.id) || !isBox(body.box)) return response(400);
      return box.submit(room, hash, body.id, body.box);
    }
  }

  if (operation === "response" && id) {
    if (request.method === "GET") return box.result(room, hash, id);
    if (request.method === "PUT") {
      if (hash !== room) return response(403);
      const body = await readBody(request);
      if (!body || !isBox(body.box)) return response(400);
      return box.complete(room, id, body.box);
    }
  }
  return response(405);
}

function isBox(value) {
  return typeof value === "string" && value.length >= 40 && value.length <= 16_384 && base64.test(value);
}

export class ManagerMailbox extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.sql.exec("CREATE TABLE IF NOT EXISTS sessions (room TEXT PRIMARY KEY, reader TEXT NOT NULL, expires INTEGER NOT NULL)");
    this.sql.exec("CREATE TABLE IF NOT EXISTS messages (room TEXT NOT NULL, id TEXT NOT NULL, request TEXT NOT NULL, response TEXT, created INTEGER NOT NULL, PRIMARY KEY (room, id))");
  }

  async open(room, reader, expires) {
    this.removeExpired();
    const existing = this.session(room);
    if (existing) return response(existing.reader === reader && existing.expires === expires ? 200 : 409);
    if (this.sql.exec("SELECT COUNT(*) AS count FROM sessions").one().count >= 20) return response(503);
    this.sql.exec("INSERT INTO sessions VALUES (?, ?, ?)", room, reader, expires);
    const alarm = await this.ctx.storage.getAlarm();
    if (alarm === null || alarm > expires) await this.ctx.storage.setAlarm(expires);
    return response(201);
  }

  submit(room, reader, id, box) {
    if (this.session(room)?.reader !== reader) return response(403);
    const existing = this.sql.exec("SELECT request FROM messages WHERE room = ? AND id = ?", room, id).toArray()[0];
    if (existing) return response(existing.request === box ? 202 : 409);
    if (this.sql.exec("SELECT COUNT(*) AS count FROM messages WHERE room = ?", room).one().count >= 20) return response(429);
    this.sql.exec("INSERT INTO messages VALUES (?, ?, ?, NULL, ?)", room, id, box, Date.now());
    return response(202);
  }

  pending(room) {
    if (!this.session(room)) return response(410);
    const item = this.sql.exec("SELECT id, request AS box FROM messages WHERE room = ? AND response IS NULL ORDER BY created, id LIMIT 1", room).toArray()[0];
    return item ? response(200, item) : response(204);
  }

  complete(room, id, box) {
    if (!this.session(room)) return response(410);
    const existing = this.sql.exec("SELECT response FROM messages WHERE room = ? AND id = ?", room, id).toArray()[0];
    if (!existing) return response(404);
    if (existing.response !== null) return response(existing.response === box ? 200 : 409);
    this.sql.exec("UPDATE messages SET response = ? WHERE room = ? AND id = ?", box, room, id);
    return response(200);
  }

  result(room, reader, id) {
    if (this.session(room)?.reader !== reader) return response(403);
    const item = this.sql.exec("SELECT response AS box FROM messages WHERE room = ? AND id = ?", room, id).toArray()[0];
    return !item ? response(404) : item.box ? response(200, item) : response(204);
  }

  session(room) {
    return this.sql.exec("SELECT reader, expires FROM sessions WHERE room = ? AND expires > ?", room, Date.now()).toArray()[0];
  }

  removeExpired() {
    const now = Date.now();
    this.sql.exec("DELETE FROM messages WHERE room IN (SELECT room FROM sessions WHERE expires <= ?)", now);
    this.sql.exec("DELETE FROM sessions WHERE expires <= ?", now);
  }

  async alarm() {
    this.removeExpired();
    const expires = this.sql.exec("SELECT MIN(expires) AS expires FROM sessions").one().expires;
    if (expires !== null) await this.ctx.storage.setAlarm(expires);
  }
}
