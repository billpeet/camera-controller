<script lang="ts">
  import { Eye, EyeOff, LoaderCircle, VideoOff } from '@lucide/svelte';
  import { readPreview } from './preview';

  import { playWebRtc } from './webrtc';
  import type { Remote } from './remote.svelte';

  let { remote, active, ready, waking }: { remote: Remote; active: boolean; ready: boolean; waking: boolean } = $props();
  let video: HTMLVideoElement;
  let protocol = $state<'WebRTC' | 'MJPEG'>('WebRTC');
  let canvas: HTMLCanvasElement;
  let visible = $state(typeof document === 'undefined' || !document.hidden);
  let hidden = $state(false);
  let size = $state('');
  let retrying = $state(false);
  let live = $derived(active && visible && !hidden && !!size);

  $effect(() => {
    if (!active || !visible || hidden) return;
    const context = canvas.getContext('2d', { alpha: false })!;
    const lifetime = new AbortController();
    let attempt: AbortController | undefined;
    let retry: ReturnType<typeof setTimeout>;
    let timeout: ReturnType<typeof setTimeout>;
    let closed = false;

    function clear() {
      clearTimeout(timeout);
      canvas.width = 0;
      size = '';
    }

    async function connect() {
      protocol = 'WebRTC';
      try {
        await playWebRtc(remote, video, lifetime.signal, (w, h) => {
          size = w + ' × ' + h;
          retrying = false;
        });
      } catch {
        // Unsupported codec, blocked UDP or failed signaling.
      }
      if (closed) return;
      clear();
      if (remote.external) {
        retrying = true;
        retry = setTimeout(connect, 6000);
        return;
      }
      protocol = 'MJPEG';
      await mjpeg();
    }

    async function mjpeg() {
      const request = new AbortController();
      attempt = request;
      const watch = () => {
        clearTimeout(timeout);
        timeout = setTimeout(() => request.abort(), 5000);
      };
      watch();
      try {
        await readPreview(request.signal, frame => {
          watch();
          if (canvas.width !== frame.width || canvas.height !== frame.height) {
            canvas.width = frame.width;
            canvas.height = frame.height;
          }
          context.drawImage(frame, 0, 0);
          size = frame.width + ' × ' + frame.height;
          retrying = false;
        });
      } catch {
        // A dropped or stalled stream can recover independently of controls.
      }
      if (closed) return;
      clear();
      retrying = true;
      retry = setTimeout(connect, 1500);
    }
    void connect();
    return () => {
      closed = true;
      lifetime.abort();
      attempt?.abort();
      clearTimeout(retry);
      clear();
      retrying = false;
    };
  });
</script>

<svelte:document onvisibilitychange={() => visible = !document.hidden} />
<svelte:window onpagehide={() => visible = false} onpageshow={() => visible = !document.hidden} />

<section class="monitor" class:live aria-label="Camera preview">
  <video bind:this={video} muted autoplay playsinline aria-label="Live camera video" class:show={live && protocol === 'WebRTC'}></video>
  <canvas bind:this={canvas} aria-label="Live camera image" class:show={live && protocol === 'MJPEG'}></canvas>
  {#if live}
    <div class="badge"><i></i>Live</div>
    <span class="dimensions">{remote.external ? 'TURN' : protocol} · {size}</span>
  {:else}
    <div class="placeholder" role="status">
      {#if waking || (active && !hidden)}
        <LoaderCircle class="spin" size={28}/>
        {waking ? 'Waking camera…' : retrying ? 'Reconnecting preview…' : 'Starting preview…'}
      {:else if active || !ready}
        <VideoOff size={27}/>{active ? 'Preview hidden' : 'Camera unavailable'}
      {:else}
        <img src="/rally.svg" alt="" width="124" height="100"/>
        Activate to see live video
      {/if}
    </div>
  {/if}
  {#if active}
    <button aria-label={hidden ? 'Show preview' : 'Hide preview'} title={hidden ? 'Show preview' : 'Hide preview'} onclick={() => hidden = !hidden}>
      {#if hidden}<Eye size={18}/>{:else}<EyeOff size={18}/>{/if}
    </button>
  {/if}
</section>

<style>
  .monitor{border-radius:20px;overflow:hidden;background:radial-gradient(ellipse at 50% 40%,#1d282e,#111519 75%);box-shadow:inset 0 0 0 1px var(--line);position:relative;min-width:0;display:grid;place-items:center}
  .monitor.live{background:#050607}
  canvas,video{position:absolute;width:100%;height:100%;object-fit:contain;visibility:hidden}
  .show{visibility:visible}
  .placeholder{position:absolute;display:grid;justify-items:center;gap:15px;color:#b1bcc9;font-size:14px}
  img{height:clamp(72px,12vh,118px);width:auto;filter:drop-shadow(0 8px 12px #0006)}
  .badge,.dimensions,button{position:absolute;background:#0b1015cc;color:white;border:1px solid #ffffff20}
  .badge,.dimensions{left:14px;font:500 11px var(--mono);border-radius:7px;line-height:25px;padding:0 9px}
  .badge{top:14px;display:flex;align-items:center;gap:7px;text-transform:uppercase;letter-spacing:1px}
  i{width:7px;height:7px;border-radius:100%;background:var(--mint)}
  .dimensions{bottom:14px}
  button{top:10px;right:10px;width:40px}
  button:hover{background:#283138}
  @media(max-width:730px){
    .monitor{aspect-ratio:16/9;width:100%;border-radius:16px}
    .placeholder{font-size:13px;gap:9px}
    img{height:74px}
    .badge,.dimensions{left:10px;font-size:10px;line-height:22px}
    .badge{top:10px}
    .dimensions{bottom:10px}
  }
</style>
