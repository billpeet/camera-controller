<script lang="ts">
  import { onMount, tick } from 'svelte';
  import {
    AudioLines, CalendarDays, Check, CircleAlert, CircleCheck, Clock3, Headphones,
    LoaderCircle, Mic, MicOff, Music2, PhoneOff, Plus, RefreshCw, Users, Video, VideoOff, X
  } from '@lucide/svelte';

  type Meeting = { key:string; title:string; date:string; start:string; end:string; button:'Start'|'Join' };
  type Report = {
    state:string; session:string|null; canStart:boolean; mic:string|null; video:string|null;
    profile:string|null; lastProfile:string|null; participants:number|null; meetings:Meeting[]|null;
  };
  type Confirmation = { action:string; target:string; title:string; label:string; meeting?:Meeting };
  import type { Remote } from './remote.svelte';
  let { remote, simulation, online }: { remote:Remote; simulation:boolean; online:boolean } = $props();
  let grant = $derived(remote.guest?.invite);
  let report = $state<Report>();
  let meetings = $state<Meeting[]>();
  let busy = $state('');
  let error = $state('');
  let confirmation = $state<Confirmation>();
  let dialog: HTMLDialogElement;
  const lifetime = new AbortController();
  let timer: ReturnType<typeof setTimeout>;
  let generation = 0;

  const messages: Record<string, [string,string]> = {
    disabled: ['Zoom controls are off', 'An administrator can enable the Zoom helper on the camera PC.'],
    unavailable: ['Desktop helper unavailable', 'Sign in to the camera PC and check that the Zoom helper is running.'],
    locked: ['Desktop locked', 'Unlock the Zoom PC to resume meeting controls.'],
    closed: ['Open Zoom Workplace', 'Open Zoom on the PC and sign in to see the meeting controls.'],
    offline: ['Controller disconnected', 'Waiting for the connection to return…'],
    error: ['Zoom controls unavailable', 'Check the Zoom window on the PC and close any open prompts.']
  };
  const modes = [
    { label:'Speaking', action:'speaking', detail:'Noise removal', icon:AudioLines },
    { label:'Singing', action:'singing', detail:'Original sound for musicians', icon:Music2 }
  ];
  const day = new Intl.DateTimeFormat(undefined,{weekday:'short',month:'short',day:'numeric'});
  const dateLabel = (value:string) => day.format(new Date(value+'T12:00:00'));
  let phase = $derived(!online ? 'offline' : report?.state ?? 'loading');
  let active = $derived(phase === 'meeting');
  let muted = $derived(report?.mic === 'muted');
  let video = $derived(report?.video === 'on');
  let micKnown = $derived(muted || report?.mic === 'live');
  let videoKnown = $derived(video || report?.video === 'off');
  let message = $derived(messages[phase] ?? messages.error);

  async function request(action = '', target?:string, confirm = false) {
    if (busy || lifetime.signal.aborted || document.hidden) return;
    const id = ++generation;
    clearTimeout(timer);
    if (action) {
      busy = action;
      error = '';
      if (action === 'agenda') meetings = undefined;
    }
    try {
      const response = remote.external ? await remote.meeting(action,target,confirm) : await fetch('/api/zoom', {
        ...(action ? {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({action,target,confirm})} : {}),
        signal:AbortSignal.any([lifetime.signal, AbortSignal.timeout(action ? 27000 : 5000)])
      });
      if (id !== generation || lifetime.signal.aborted) return;
      const next:Report = await response.json();
      if (id !== generation || lifetime.signal.aborted) return;
      if (next.state === 'busy') {
        if (action) error = 'Zoom is busy. Check the current state and try again.';
        return;
      }
      if (!response.ok && action) {
        error = 'Zoom didn’t confirm the action. Check the meeting on the PC before retrying.';
        if (action === 'startScheduled') meetings = undefined;
        return;
      }
      if (action && next.state === 'unavailable') error = 'Connection interrupted. Check Zoom before retrying.';
      if (!action && (!report || next.session !== report.session)) error = '';
      if (next.state === 'agenda') {
        meetings = next.meetings ?? [];
      } else {
        if (next.session !== report?.session || next.state !== 'desktop') meetings = undefined;
        if (confirmation && next.session !== report?.session) dialog.close();
        report = next;
      }
    } catch {
      if (id !== generation || lifetime.signal.aborted) return;
      report = undefined;
      meetings = undefined;
      error = action ? 'Connection interrupted. Check Zoom before retrying.' : 'Unable to reach Zoom. Retrying…';
      if (dialog.open) dialog.close();
    } finally {
      if (id === generation && !lifetime.signal.aborted) {
        busy = '';
        timer = setTimeout(() => void request(), action ? 850 : 2500);
      }
    }
  }

  async function ask(action:string, title:string, label:string, meeting?:Meeting) {
    const target = meeting?.key ?? report?.session;
    if (busy || !target) return;
    confirmation = {action, target, title, label, meeting};
    await tick();
    dialog.showModal();
  }
  function accept() {
    const pending = confirmation;
    dialog.close();
    if (pending && online) void request(pending.action,pending.target,true);
  }
  onMount(() => {
    void request();
    return () => { clearTimeout(timer); lifetime.abort(); };
  });
</script>

<svelte:document onvisibilitychange={() => { if (!document.hidden) void request(); }} />

<main class="desk zoom-remote">
  <div class="device flex items-center justify-between gap-3">
    <div>
      <div class="status" class:live={active}><i></i>{simulation ? 'Simulator · ' : ''}{active ? 'In meeting' : phase === 'desktop' ? 'Ready' : phase === 'preview' ? 'Preview' : 'Zoom Workplace'}</div>
      <h1>{active ? 'Zoom meeting' : 'Zoom meetings'}</h1>
    </div>
    {#if active && (!grant || grant.endMeeting)}
      <button class="end" disabled={!!busy} onclick={()=>ask('end','End meeting for everyone?', 'End for everyone')}><PhoneOff size={17}/>End</button>
    {:else if phase === 'desktop'}
      {#if report?.canStart && (!grant || grant.instant)}
        <button class="primary new" disabled={!!busy} onclick={()=>ask('startInstant','Start a new meeting?', 'Start meeting')}><Plus size={18}/>New meeting</button>
      {/if}
    {/if}
  </div>
  {#if error}<p class="alert flex items-center gap-2" role="alert"><CircleAlert size={17}/>{error}</p>{/if}
  {#if busy}<div class="activity" role="status"><LoaderCircle size={16} class="spin"/>{busy === 'agenda' ? 'Reading the Zoom calendar…' : 'Waiting for Zoom…'}</div>{/if}

  {#if active && report}
    <div class="meeting-grid">
      <section class="panel">
        <div class="heading">
          <h2><Video/>Meeting controls</h2>
          {#if report.participants != null}
            <span class="count"><Users size={16}/>{report.participants} {report.participants === 1 ? 'participant' : 'participants'}</span>
          {/if}
        </div>
        <div class="tiles">
          <button disabled={!!busy || !micKnown} class:on={micKnown && !muted}
            onclick={()=>{if(!grant || !muted || window.confirm('Unmute the room microphone?')) void request(muted?'unmute':'mute',report?.session ?? undefined)}}>
            {#if muted}<MicOff/>{:else}<Mic/>{/if}
            <span>Microphone · {micKnown ? muted ? 'Muted' : 'Live' : 'Unknown'}</span>
            {micKnown ? muted ? 'Unmute' : 'Mute' : 'Unavailable'}
          </button>
          <button disabled={!!busy || !videoKnown} class:on={video}
            onclick={()=>{if(!grant || video || window.confirm('Start room video in Zoom?')) void request(video?'videoOff':'videoOn',report?.session ?? undefined)}}>
            {#if video}<Video/>{:else}<VideoOff/>{/if}
            <span>Video · {videoKnown ? video ? 'On' : 'Off' : 'Unknown'}</span>
            {videoKnown ? video ? 'Stop video' : 'Start video' : 'Unavailable'}
          </button>
        </div>
      </section>
      <section class="panel">
        <div class="heading">
          <h2><Headphones/>Microphone mode</h2>
          <button class="icon" aria-label="Check microphone mode" disabled={!!busy} onclick={()=>request('readMode',report?.session ?? undefined)}><RefreshCw size={17}/></button>
        </div>
        {#each modes as mode}
          <button class="mode" aria-pressed={report.profile === mode.label} disabled={!!busy}
            onclick={()=>request(mode.action,report?.session ?? undefined)}>
            <mode.icon size={22}/>
            <span>{mode.label}<small>{mode.detail}</small></span>
            {#if report.profile === mode.label}<CircleCheck size={19}/>{/if}
          </button>
        {/each}
        {#if !['Singing','Speaking'].includes(report.profile ?? '')}
          <p class="note">{report.profile === 'Isolation' ? 'Personalized audio isolation is on.' : report.lastProfile ? 'Last verified mode was ' + report.lastProfile + '. Refresh to check again.' : 'Mode unknown. Refresh to check Zoom’s audio menu.'}</p>
        {/if}
      </section>
    </div>
    <p class="hint">Switch back to Speaking after singing. Zoom remembers the microphone mode.</p>
  {:else if phase === 'desktop'}
    {#if grant && !grant.agenda}<p class="hint">Scheduled meetings are private for this invitation.</p>
    {:else}
    <section class="panel agenda">
      <div class="heading">
        <h2><CalendarDays/>Scheduled meetings</h2>
        {#if meetings}<button class="icon" disabled={!!busy} aria-label="Refresh meetings" onclick={()=>request('agenda')}><RefreshCw size={18}/></button>{/if}
      </div>
      {#if meetings?.length}
        {#each meetings as meeting (meeting.key)}
          <div class="event">
            <div>
              <h3>{meeting.title}</h3>
              <small><Clock3 size={14}/>{dateLabel(meeting.date)} · {meeting.start} – {meeting.end}</small>
            </div>
            <button class="action" disabled={!!busy} onclick={()=>ask('startScheduled',meeting.button + ' this meeting?',meeting.button + ' meeting',meeting)}>{meeting.button}</button>
          </div>
        {/each}
        <p class="note">Times are shown in the Zoom PC’s time zone.</p>
      {:else}
        <div class="empty">
          <CalendarDays size={32}/>
          <h3>{meetings ? 'No upcoming meetings in this agenda' : 'Find your meeting'}</h3>
          <p>Load the agenda from Zoom’s Meetings tab on the PC.</p>
          <button class="action" disabled={!!busy} onclick={()=>request('agenda')}><RefreshCw size={16}/>{meetings ? 'Reload agenda' : 'Load meetings'}</button>
        </div>
      {/if}
    </section>
    {/if}
    {#if !report?.canStart && (!grant || grant.instant)}<p class="hint">To start an instant meeting, open the Home tab in Zoom on the PC.</p>{/if}
  {:else if phase === 'preview' && (!grant || grant.instant || grant.agenda)}
    <section class="panel empty">
      <VideoOff size={30}/><h2>Zoom preview</h2>
      <p>The helper will check that your microphone and video are off before continuing.</p>
      <button class="primary action" disabled={!!busy} onclick={()=>ask('confirmStart','Continue from preview?', 'Continue muted')}><Check size={17}/>Continue muted</button>
    </section>
  {:else if phase === 'loading'}
    <div class="activity"><LoaderCircle class="spin" size={18}/>Checking Zoom…</div>
  {:else}
    <section class="panel empty">
      <VideoOff size={32}/><h2>{message[0]}</h2><p>{message[1]}</p>
      {#if phase === 'closed'}
        {#if !grant}<button class="action" disabled={!!busy} onclick={()=>request('open')}>Open Zoom on PC</button>{/if}
      {/if}
    </section>
  {/if}
</main>

<dialog bind:this={dialog} aria-labelledby="meeting-title" onclose={()=>confirmation=undefined}>
  {#if confirmation}
    <div class="heading">
      <h2 id="meeting-title">{confirmation.title}</h2>
      <button class="icon" aria-label="Close" onclick={()=>dialog.close()}><X size={18}/></button>
    </div>
    {#if confirmation.meeting}
      {@const event = confirmation.meeting}
      <p><strong>{event.title}</strong><br/>{dateLabel(event.date)} · {event.start} – {event.end}</p>
    {/if}
    {#if confirmation.action === 'end'}
      <p>Everyone in the current Zoom meeting will be disconnected.</p>
    {:else}
      <p>Zoom may start cloud recording automatically. {confirmation.action === 'confirmStart' ? 'The camera and microphone will start off.' : 'Depending on Zoom settings, your microphone and video may turn on immediately.'}</p>
    {/if}
    <div class="actions flex justify-end gap-3">
      <button onclick={()=>dialog.close()}>Cancel</button>
      <button class:destructive={confirmation.action==='end'} class:primary={confirmation.action!=='end'} disabled={!online || !!busy} onclick={accept}>{confirmation.label}</button>
    </div>
  {/if}
</dialog>

<style>
  .zoom-remote{max-width:940px}
  .status{color:var(--muted)}
  .live,.mode[aria-pressed=true],.tiles button.on{color:var(--mint)}
  .meeting-grid,.tiles{display:grid;grid-template-columns:1fr 1fr;gap:16px}
  .tiles{gap:12px;margin-top:14px}
  .tiles button,.mode,.action{background:var(--button);border:1px solid #363d46;border-radius:13px}
  .tiles button{flex-direction:column;min-height:162px;gap:4px;font-size:16px}
  .tiles button :global(svg){height:28px;width:28px;margin-bottom:12px}
  .tiles span,.count,small,.note{color:var(--muted);font-size:13px;font-weight:550}
  .count,small,.activity{display:flex;align-items:center;gap:6px}
  .mode{width:100%;justify-content:flex-start;text-align:left;padding:12px 15px;margin-top:10px;gap:14px;font-size:15px}
  .mode span{flex:1}
  .mode[aria-pressed=true],.tiles button.on{border-color:#397763;background:#1a302b}
  .mode[aria-pressed=true] small,.tiles button.on span{color:#b0d3c9}
  .end,.new,.action{padding:0 17px;min-height:44px}
  .end{background:#412526;color:#ffa296;border:1px solid #633638}
  .note{margin:13px 0 3px}
  .activity{font-size:14px;color:var(--muted);justify-content:center;min-height:42px}
  .empty{display:flex;flex-direction:column;align-items:center;text-align:center;gap:7px;padding:48px 12px}
  .empty > :global(svg){margin-bottom:9px;color:var(--mint)}
  .empty p{font-size:14px;color:var(--muted);max-width:390px}
  .empty button{margin-top:13px}
  .event{display:flex;justify-content:space-between;align-items:center;gap:14px;padding:17px 0;border-block-end:1px solid var(--line)}
  .event small{margin-top:5px}
  .event button{color:var(--mint)}
  h3{font-size:16px;font-weight:720;overflow-wrap:anywhere}
  .mode:hover:enabled,.action:hover:enabled,.tiles button:hover:enabled{border-color:var(--mint)}
  @media(max-width:800px){
    .meeting-grid{grid-template-columns:1fr;gap:12px}
    .tiles{margin:7px 0 3px;gap:10px}
    .tiles button{min-height:129px;font-size:15px}
    .tiles span,.count,small{font-size:12px}
    .mode{padding:12px;gap:12px}
    .new,.action{font-size:13px;padding-inline:12px}
    .event small{display:block}
    .event small :global(svg){display:none}
    .event{gap:8px}
    .event button{flex-shrink:0}
  }
  @media(max-width:375px){
    .new :global(svg){display:none}
    .count{font-size:11px}
    .tiles span{font-size:11px}
    .actions button{padding:0 10px}
  }
</style>
