<script lang="ts">
  import { onMount } from 'svelte';
  import {
    CircleAlert, CircleCheck, Clock3, Download, Info, LoaderCircle, RefreshCw, Undo2
  } from '@lucide/svelte';

  type UpdateStatus = {
    installed: string;
    latest: string | null;
    status: string;
    checkedUtc: string | null;
    automatic: boolean | null;
    quarantined: string | null;
  };

  const date = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  const lifetime = new AbortController();
  let data = $state<UpdateStatus>();
  let busy = $state(false);
  let failed = $state(false);
  let timer: ReturnType<typeof setTimeout>;

  function describe(info: UpdateStatus) {
    const skipped = info.quarantined ? 'v' + info.quarantined : 'This release';
    switch (info.status) {
      case 'Installed':
      case 'Current':
        return { icon: CircleCheck, tone: 'good', title: 'Up to date',
          text: info.automatic ? 'The controller checks for updates every 15 minutes.' : 'The last check found no newer stable release.' };
      case 'WaitingForIdle':
        return { icon: Clock3, tone: 'pending', title: 'Waiting for standby',
          text: 'Updates wait for Camera Pairing to close, five minutes of standby and any detected Zoom meeting or preview to finish.' };
      case 'Downloading':
        return { icon: Download, tone: 'good', title: 'Downloading update', text: 'The controller will verify the download before installing it.' };
      case 'Installing':
        return { icon: LoaderCircle, tone: 'good', title: 'Installing update', text: 'The remote will reconnect when the controller restarts.' };
      case 'RolledBack':
      case 'Quarantined':
        return { icon: Undo2, tone: 'warning', title: info.status === 'RolledBack' ? 'Previous version restored' : 'Update skipped',
          text: skipped + ' failed to install. The controller will wait for a newer release.' };
      case 'RecoveryWaitingForPairing':
        return { icon: CircleAlert, tone: 'warning', title: 'Recovery paused', text: 'Close Camera Pairing on the camera PC so the updater can restore the previous version.' };
      case 'RecoveryRequired':
        return { icon: CircleAlert, tone: 'warning', title: 'Recovery needed', text: 'Ask an administrator to check the updater on the camera PC.' };
      case 'Failed':
        return { icon: CircleAlert, tone: 'warning', title: 'Update check failed', text: 'The updater could not complete its last run. It will try again at the next scheduled check.' };
      case 'Stale':
        return { icon: Clock3, tone: 'warning', title: 'No recent check', text: 'The last report is out of date. Check the scheduled task on the camera PC.' };
      case 'Disabled':
        return { icon: Info, tone: 'neutral', title: 'Automatic updates are off', text: 'An administrator can enable updates on the camera PC.' };
      case 'Simulation':
        return { icon: Info, tone: 'neutral', title: 'Simulator', text: 'The simulator does not check for or install updates.' };
      case 'Pending':
        return { icon: Clock3, tone: 'pending', title: 'Waiting for first check', text: 'The controller will check for a stable release automatically.' };
      default:
        return { icon: CircleAlert, tone: 'warning', title: 'Status unavailable', text: 'The controller could not read the update status. Try refreshing in a moment.' };
    }
  }

  let summary = $derived(data && describe(data));

  async function refresh() {
    if (busy || document.hidden || lifetime.signal.aborted) return;
    clearTimeout(timer);
    busy = true;
    try {
      const response = await fetch('/api/updates', {
        signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(6000)])
      });
      if (!response.ok) throw new Error();
      data = await response.json();
      failed = false;
    } catch {
      failed = true;
    } finally {
      busy = false;
      if (!lifetime.signal.aborted) {
        const updating = data?.status === 'Downloading' || data?.status === 'Installing';
        timer = setTimeout(refresh, updating || failed ? 4000 : 15000);
      }
    }
  }

  onMount(() => {
    void refresh();
    return () => {
      lifetime.abort();
      clearTimeout(timer);
    };
  });
</script>

<svelte:document onvisibilitychange={refresh} />

<div class="summary" role="status">
  {#if failed}
    <span class="symbol warning"><CircleAlert size={23}/></span>
    <div><h3>Can’t reach the controller</h3><p>{data ? 'Showing the last report. ' : ''}Retrying automatically…</p></div>
  {:else if summary}
    <span class="symbol {summary.tone}"><summary.icon size={23} class={data?.status === 'Installing' ? 'spin' : ''}/></span>
    <div><h3>{summary.title}</h3><p>{summary.text}</p></div>
  {:else}
    <span class="symbol neutral"><LoaderCircle class="spin" size={23}/></span>
    <h3>Loading update status…</h3>
  {/if}
</div>

{#if data}
  <dl>
    <div><dt>Installed version</dt><dd class="version">v{data.installed}</dd></div>
    <div><dt>Latest version</dt><dd class:version={!!data.latest}>{data.latest ? 'v' + data.latest : 'Unknown'}</dd></div>
    <div><dt>Automatic updates</dt><dd class:enabled={data.automatic === true}>{data.automatic === null ? 'Unconfirmed' : data.automatic ? 'On' : 'Off'}</dd></div>
    <div>
      <dt>Last checked</dt>
      <dd>{#if data.checkedUtc}<time datetime={data.checkedUtc}>{date.format(new Date(data.checkedUtc))}</time>{:else}{data.status === 'Unknown' ? 'Unknown' : 'Never'}{/if}</dd>
    </div>
  </dl>
{/if}
<button class="refresh" disabled={busy} onclick={refresh}><RefreshCw size={16} class={busy ? 'spin' : ''}/>Refresh status</button>

<style>
  .summary { display:flex; gap:13px; align-items:flex-start; padding:3px 0 20px }
  .symbol { display:grid; place-items:center; flex:none; width:42px; height:42px; border-radius:50%; background:color-mix(in srgb,currentColor 10%,transparent) }
  .good,.enabled { color:var(--mint) }
  .pending { color:#ffd18e }
  .warning { color:#ff9b8e }
  .neutral { color:#bbc6d4 }
  h3 { font-size:16px; font-weight:750; letter-spacing:-.35px; margin-top:1px }
  p { margin:4px 0 0; line-height:1.5; font-size:13px }
  dl { border-top:1px solid var(--line) }
  dl div { display:flex; justify-content:space-between; align-items:baseline; gap:14px; padding:12px 0; font-size:14px }
  dl div + div { border-top:1px solid var(--line) }
  dt { color:var(--muted); flex:none }
  dd { text-align:right; font-weight:650; overflow-wrap:anywhere }
  .version { font:500 13px var(--mono) }
  .refresh { width:100%; background:var(--button); border:1px solid #373e46; min-height:44px; margin-top:12px }
  .refresh:enabled:hover { background:#2b3239 }
</style>
