// Calls of the API /api/v1. Writes send the CSRF header; errors become
// ApiError with the code and translation key of the server.
export class ApiError extends Error {
  constructor(status, code, message) { super(message); this.status = status; this.code = code; }
}

export async function api(method, path, body, raw = false) {
  const opts = { method, headers: { 'X-Requested-With': 'feedy' }, credentials: 'same-origin' };
  if (body !== undefined) {
    opts.headers['Content-Type'] = typeof body === 'string' ? 'text/plain' : 'application/json';
    opts.body = typeof body === 'string' ? body : JSON.stringify(body);
  }
  let res;
  try {
    res = await fetch('api/v1' + path, opts);
  } catch {
    throw new ApiError(0, 'offline', 'err.offline');
  }
  const type = res.headers.get('content-type') || '';
  const data = type.includes('json') && !raw ? await res.json() : await res.text();
  if (!res.ok) {
    let e = {};
    try { e = (typeof data === 'string' ? JSON.parse(data) : data).error || {}; } catch { /* no JSON */ }
    throw new ApiError(res.status, e.code || 'internal', e.message || 'err.internal');
  }
  return data;
}

export const get = (p) => api('GET', p);
export const post = (p, b) => api('POST', p, b ?? {});
export const put = (p, b) => api('PUT', p, b);
export const del = (p) => api('DELETE', p);
