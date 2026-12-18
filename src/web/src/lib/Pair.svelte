<script lang="ts">
  import { onMount } from 'svelte';
  import { LoaderCircle, RefreshCw } from '@lucide/svelte';
  import type { Remote } from './remote.svelte';

  let { remote }: { remote: Remote } = $props();
  let code = $state('');
  let remember = $state(false);
  let remaining = $state(0);
  let error = $state('');
  let retrying = $state(false);
  let ending = 0;
  let pollTimer: ReturnType<typeof setTimeout>;
  const lifetime = new AbortController();

  function fail(message: string) {
    clearTimeout(pollTimer);
    code = '';
    error = message;
  }

  async function start() {
    error = '';
    retrying = false;
    try {
      const result = await fetch('/api/pair/start', {
        method: 'POST', signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(8000)])
      });
      if (result.status === 429) return fail('Too many pairing requests. Try again in a few minutes.');
      if (!result.ok) throw Error();
      const request = await result.json();
      if (lifetime.signal.aborted) return;
      code = request.code;
      remaining = request.expiresInSeconds;
      ending = Date.now() + remaining * 1000;
      pollTimer = setTimeout(() => poll(request.ticket), 1200);
    } catch { fail('Could not get a code. Check the connection and try again.'); }
  }

  async function poll(ticket: string) {
    try {
      const result = await fetch('/api/pair/poll', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ticket, remember }),
        signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(6000)])
      });
      if (result.status === 204) return remote.paired();
      if (result.status === 410) return fail('This code has expired. Get a new code to continue.');
      if (result.status !== 202) throw Error();
      retrying = false;
    } catch { retrying = true; }
    if (lifetime.signal.aborted) return;
    if (Date.now() >= ending) return fail('This code has expired. Get a new code to continue.');
    pollTimer = setTimeout(() => poll(ticket), retrying ? 3000 : 1200);
  }

  onMount(() => {
    void start();
    const clock = setInterval(() => remaining = Math.max(0, Math.ceil((ending - Date.now()) / 1000)), 1000);
    return () => {
      lifetime.abort();
      clearTimeout(pollTimer);
      clearInterval(clock);
    };
  });
</script>

<main class="pair-page">
  <section class="pair">
    <div class="illustration" aria-hidden="true">
      <img src="/rally.svg" width="222" height="146" alt=""/>
    </div>
    <h1>Pair this device</h1>
    <p>Open <strong>Camera Pairing</strong> on the camera PC’s desktop and enter this code. Pairing grants camera access and, if enabled, control of Zoom meetings.</p>
    {#if error}
      <p class="failure" role="alert">{error}</p>
      <button class="primary" onclick={start}><RefreshCw size={17}/>Get a new code</button>
    {:else if code}
      <output class="digits" aria-label="Pairing code">
        {#each code.split('') as digit}<span>{digit}</span>{/each}
      </output>
      <div class="pair-status">
        <span role="status"><LoaderCircle size={15} class="spin"/>{retrying ? 'Reconnecting…' : 'Waiting for approval'}</span>
        <time>Expires in {Math.floor(remaining/60)}:{String(remaining%60).padStart(2,'0')}</time>
      </div>
      <label class="remember"><input type="checkbox" bind:checked={remember} /> Remember this device for 30 days</label>
    {:else}
      <div class="getting" role="status"><LoaderCircle size={17} class="spin"/>Getting a code…</div>
    {/if}
  </section>
</main>
