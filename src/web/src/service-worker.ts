/// <reference lib="webworker" />

const worker = self as unknown as ServiceWorkerGlobalScope;

// Only handle the app launch. Never store or replay pairing, media or control requests.
worker.addEventListener('fetch', event => {
  const request = event.request;
  if (request.method !== 'GET' || request.mode !== 'navigate') return;
  const url = new URL(request.url);
  if (url.origin !== worker.location.origin || url.pathname !== '/') return;

  event.respondWith(fetch(request).catch(() => new Response(`<!doctype html>
    <html lang="en"><head>
      <meta charset="utf-8">
      <meta name="viewport" content="width=device-width, initial-scale=1">
      <meta name="theme-color" content="#0d1013">
      <title>Room Controller · Offline</title>
      <style>
        body { background:#0d1013; color:#f4f7fa; font:16px/1.5 system-ui,sans-serif;
          margin:0; min-height:100svh; display:grid; place-items:center; text-align:center }
        main { max-width:22rem; padding:2rem }
        h1 { font-size:1.5rem }
        p { color:#b1bcc9; margin:1rem 0 2rem }
        a { display:inline-block; background:#76efd0; color:#072820; padding:.75rem 1.5rem;
          border-radius:10px; font-weight:700; text-decoration:none }
      </style>
    </head><body><main>
      <h1>Room Controller is offline</h1>
      <p>Check that the camera PC is on and you’re connected to its network or Tailscale.</p>
      <a href="/">Try again</a>
    </main></body></html>`, {
    headers: {
      'Content-Type': 'text/html; charset=utf-8',
      'Cache-Control': 'no-store',
      'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'"
    }
  })));
});
