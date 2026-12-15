// Talks to the API with a short-lived access token held in memory. The refresh token is an HttpOnly cookie the
// browser sends only to /api/auth, so a 401 triggers one refresh and a retry.

let accessToken = null;
let refreshing = null;
let onSignedOut = () => {};

export function setAccessToken(token) {
  accessToken = token;
}

export function onSessionEnded(handler) {
  onSignedOut = handler;
}

export class ApiError extends Error {
  constructor(status, message, body) {
    super(message);
    this.status = status;
    this.body = body;
  }
}

export async function refreshSession() {
  refreshing ??= fetch("/api/auth/refresh", { method: "POST", credentials: "same-origin" })
    .then(async (r) => {
      if (!r.ok) return null;
      const body = await r.json();
      accessToken = body.accessToken;
      return body;
    })
    .finally(() => {
      refreshing = null;
    });
  return refreshing;
}

async function errorFrom(response) {
  let body = null;
  try {
    body = await response.json();
  } catch {
    /* not JSON */
  }
  const message =
    body?.detail || body?.title || (body?.errors && Object.values(body.errors).flat().join(" ")) || response.statusText;
  return new ApiError(response.status, message, body);
}

export async function api(path, { method = "GET", body, retry = true } = {}) {
  const headers = { Accept: "application/json" };
  const isForm = body instanceof FormData;
  if (body !== undefined && !isForm) headers["Content-Type"] = "application/json";
  if (accessToken) headers.Authorization = `Bearer ${accessToken}`;

  const response = await fetch(path, {
    method,
    headers,
    credentials: "same-origin",
    body: body === undefined ? undefined : isForm ? body : JSON.stringify(body),
  });

  if (response.status === 401 && retry && !path.startsWith("/api/auth/")) {
    const session = await refreshSession();
    if (session) return api(path, { method, body, retry: false });
    accessToken = null;
    onSignedOut();
  }

  if (!response.ok) throw await errorFrom(response);
  if (response.status === 204 || response.status === 202) {
    return response.headers.get("content-type")?.includes("json") ? response.json() : null;
  }
  return response.json();
}

export function query(params) {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && v !== "") q.set(k, v);
  }
  return q.toString();
}
