<script lang="ts">
  import { onMount, tick } from 'svelte';
  import {
    ArrowLeft, ArrowUp, Camera, Check, ChevronRight, CircleAlert, Crosshair, Download, House, Keyboard, Video,
    LoaderCircle, LogOut, Maximize, Minimize, Minus, MoreHorizontal, MoveHorizontal,
    MoveVertical, MonitorDown, Pencil, Power, Save, Scan, Square, X, ZoomIn, Plus
  } from '@lucide/svelte';
  import Pair from '$lib/Pair.svelte';
  import Guests from '$lib/Guests.svelte';
  import Preview from '$lib/Preview.svelte';
  import Updates from '$lib/Updates.svelte';
  import ZoomRemote from '$lib/ZoomRemote.svelte';
  import { Remote } from '$lib/remote.svelte';
  import { Motion } from '$lib/motion.svelte';
  import './remote.css';

  const remote = new Remote();
  const motion = new Motion(remote);
  const directions = [
    [0, 1, 'Tilt up'], [1, 1, 'Up right'], [1, 0, 'Pan right'], [1, -1, 'Down right'],
    [0, -1, 'Tilt down'], [-1, -1, 'Down left'], [-1, 0, 'Pan left'], [-1, 1, 'Up left']
  ] as const;
  const keys: Record<string, [number, number]> = { ArrowUp:[0,1], ArrowDown:[0,-1], ArrowLeft:[-1,0], ArrowRight:[1,0] };
  const shortcuts = [
    ['Pan and tilt', '← ↑ ↓ →'], ['Zoom out / in', '−  +'], ['Home', 'H'],
    ['Recall preset', '1 – 8'], ['Stop movement', 'Esc'], ['Keyboard shortcuts', '?']
  ];

  let camera = $derived(remote.camera);
  let position = $derived(camera?.position);
  let range = $derived(position?.range ?? { min:100, max:1500, step:1, default:100 });
  let modal = $state<'keys' | 'menu' | 'guests' | 'updates' | 'install' | 'edit' | 'save' | 'signout'>('menu');
  let installed = $state(false);
  let installPrompt: (Event & { prompt(): Promise<void> }) | undefined;
  let installButton = $state<HTMLButtonElement>();
  let updateButton = $state<HTMLButtonElement>();
  let backButton = $state<HTMLButtonElement>();
  let dialog: HTMLDialogElement;
  let editor = $state<HTMLInputElement>();
  let slot = $state(1);
  let label = $state('');
  let modalError = $state('');
  let editing = $state(false);
  let saving = $state(false);
  let fullscreen = $state(false);
  let zoomPage = $state(false);
  let recalled = $state(0);
  let recalling: ReturnType<typeof setTimeout>;
  let draft = $state<number>();
  let zooming = false;
  let queued: number | undefined;
  let zoomTimer: ReturnType<typeof setTimeout>;
  let value = $derived(draft ?? position?.zoom ?? range.min);
  let progress = $derived((value - range.min) * 100 / Math.max(1, range.max - range.min));
  const factor = (n: number) => (n / (range.min || 100)).toFixed(2).replace(/\.00$/, '.0').replace(/(\.\d)0$/, '$1') + '×';
  const angle = (n?: number | null) => remote.active && n != null ? (n > 0 ? '+' : '') + n + '°' : '—';

  onMount(() => {
    installed = matchMedia('(display-mode: standalone)').matches ||
      !!(navigator as Navigator & { standalone?: boolean }).standalone;
    function offerInstall(event: Event) {
      event.preventDefault();
      installPrompt = event as typeof installPrompt;
    }
    function appInstalled() {
      installed = true;
      installPrompt = undefined;
      if (modal === 'install') dialog.close();
    }
    window.addEventListener('beforeinstallprompt', offerInstall);
    window.addEventListener('appinstalled', appInstalled);
    void remote.connect();
    return () => {
      window.removeEventListener('beforeinstallprompt', offerInstall);
      window.removeEventListener('appinstalled', appInstalled);
      abortInput();
      clearTimeout(recalling);
      remote.close();
    };
  });

  $effect(() => {
    if (!remote.active || zoomPage || !remote.allowed) abortInput();
    if (!remote.allowed) zoomPage = false;
    if (remote.link === 'unpaired') zoomPage = false;
    if (remote.link === 'unpaired' && modal === 'updates') dialog.close();
  });

  function abortInput() {
    motion.end();
    clearTimeout(zoomTimer);
    queued = undefined;
    draft = undefined;
  }

  function pointerStart(e: PointerEvent, x: number, y: number) {
    if (!e.isPrimary || e.button !== 0) return;
    (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
    motion.start('p' + e.pointerId, x, y);
  }

  function zoom(target: number) {
    if (!remote.canControl) return;
    const { min, max, step } = range;
    if (step < 1) return;
    draft = queued = Math.min(max, Math.max(min, min + Math.round((target-min)/step)*step));
    if (!zooming) void sendZoom();
  }

  async function sendZoom() {
    zooming = true;
    clearTimeout(zoomTimer);
    while (queued !== undefined && remote.canControl) {
      const next = queued;
      queued = undefined;
      if (!await remote.call('SetZoom', next)) {queued = undefined; break;}
      await new Promise(resolve => setTimeout(resolve, 90));
    }
    zooming = false;
    zoomTimer = setTimeout(() => draft = undefined, 450);
  }

  function zoomBy(direction: number) {
    const delta = Math.max(range.step, Math.round((range.max - range.min)/28));
    zoom(value + direction*delta);
  }
  async function home() {
    if (!remote.canControl || !position?.presets) return;
    abortInput();
    if (await remote.action('GoHome')) remote.tell('Returning home…');
  }
  async function stop() {
    abortInput();
    if (await remote.call('StopMove')) remote.tell('Stop sent');
  }
  async function recall(number: number) {
    if (!remote.canControl || !position?.presets) return;
    abortInput();
    if (await remote.action('RecallPreset', number)) {
      recalled = number;
      clearTimeout(recalling);
      recalling = setTimeout(() => recalled = 0, 2800);
      remote.tell('Recalling ' + remote.label(number));
    }
  }
  async function power() {
    abortInput();
    if (remote.active) await remote.action('Release');
    else await remote.action('Activate');
  }
  async function install() {
    abortInput();
    if (installPrompt) {
      const event = installPrompt;
      installPrompt = undefined;
      try {
        await event.prompt();
        return;
      } catch { /* The browser can withdraw its offer. Show manual steps instead. */ }
    }
    await show('install');
  }
  async function show(view: typeof modal, number = slot) {
    abortInput();
    slot = number;
    modalError = '';
    if (view === 'edit') label = remote.labels[number - 1] || '';
    const previous = modal;
    modal = view;
    await tick();
    if (!dialog.open) dialog.showModal();
    if (view === 'edit') editor?.focus();
    if (view === 'updates' || view === 'install') backButton?.focus();
    if (view === 'menu' && previous === 'updates') updateButton?.focus();
    if (view === 'menu' && previous === 'install') installButton?.focus();
  }
  async function confirm() {
    if (saving) return;
    saving = true;
    modalError = '';
    try {
      if (modal === 'edit') {
        if (!await remote.rename(slot, label)) { modalError = 'Could not rename the preset. Try again.'; return; }
        remote.tell('Preset renamed');
      } else if (modal === 'save') {
        if (!remote.active || !await remote.action('SavePreset', slot, slot)) {
          modalError = 'Save not confirmed. Check the camera before trying again.'; return;
        }
        remote.tell('Save command accepted for ' + remote.label(slot));
      } else if (modal === 'signout') {
        editing = false;
        await remote.unpair();
      }
      dialog.close();
    } finally { saving = false; }
  }

  function keydown(e: KeyboardEvent) {
    if (zoomPage || dialog?.open || remote.link !== 'online' || e.altKey || e.ctrlKey || e.metaKey) return;
    if (e.target instanceof HTMLInputElement && e.key !== 'Escape') return;
    if (e.key === '?') { void show('keys'); return; }
    if (e.key === 'Escape') {
      if (editing) editing = false;
      if (remote.ready && !e.repeat) void stop();
      return;
    }
    if (!remote.canControl) return;
    if (keys[e.key]) {
      e.preventDefault();
      if (!e.repeat) motion.start(e.key, ...keys[e.key]);
    } else if (['+', '=', '-', '_'].includes(e.key)) {
      e.preventDefault(); zoomBy(['+', '='].includes(e.key) ? 1 : -1);
    } else if (!e.repeat && e.key.toLowerCase() === 'h') void home();
    else if (!editing && !e.repeat && /^[1-8]$/.test(e.key)) void recall(Number(e.key));
  }
  async function toggleFullscreen() {
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await document.documentElement.requestFullscreen();
    } catch {remote.tell('Full screen is unavailable in this browser.', true);}
  }
</script>

<svelte:head><title>{zoomPage ? 'Zoom' : 'Camera'} · Room Controller</title></svelte:head>
<svelte:window onkeydown={keydown} onkeyup={e => motion.end(e.key, true)}
  onblur={abortInput} onpagehide={abortInput} />
<svelte:document onvisibilitychange={() => {if (document.hidden) abortInput();}}
  onfullscreenchange={() => fullscreen = !!document.fullscreenElement}/>

<header>
  <div class="bar flex items-center justify-between">
    <div class="brand flex items-center gap-2.5"><img src="/mark.svg" width="32" height="32" alt=""/>Room Controller</div>
    {#if remote.link === 'unpaired'}
      {#if !installed}<button class="install" onclick={install}><MonitorDown size={18}/>Install app</button>{/if}
    {:else if remote.link !== 'checking'}
      <nav class="switcher" aria-label="Room controls">
        <button aria-pressed={!zoomPage} onclick={()=>zoomPage=false}><Camera size={17}/>Camera</button>
        {#if remote.allowed}<button aria-pressed={zoomPage} onclick={()=>zoomPage=true}><Video size={18}/>Zoom</button>{/if}
      </nav>
      <nav class="flex items-center gap-1" aria-label="Remote options">
        {#if remote.simulation}<span class="sim">Simulator</span>{/if}
        {#if !zoomPage}<button class="icon shortcut" title="Shortcuts (?)" onclick={() => show('keys')}><Keyboard size={19}/><span>Shortcuts</span></button>{/if}
        {#if typeof document !== 'undefined' && document.fullscreenEnabled}
          <button class="icon" aria-label={fullscreen ? 'Exit full screen' : 'Full screen'} onclick={toggleFullscreen}>
            {#if fullscreen}<Minimize size={19}/>{:else}<Maximize size={19}/>{/if}
          </button>
        {/if}
        {#if remote.external}
          <a class="icon" aria-label="Sign out" href="/cdn-cgi/access/logout" data-sveltekit-reload><LogOut size={20}/></a>
        {:else}
          <button class="icon" aria-label="Device settings" onclick={() => show('menu')}><MoreHorizontal size={22}/></button>
        {/if}
      </nav>
    {/if}
  </div>
</header>

{#if remote.link === 'ended'}
  <main class="desk"><h1>Guest session ended</h1>
    <p class="hint">Check your invitation time or try again if the room was full.</p>
    <button class="power primary" onclick={()=>location.reload()}>Reconnect</button>
  </main>
{:else if remote.link === 'unpaired'}
  <Pair {remote}/>
{:else if !camera && remote.link !== 'online'}
  <main class="waiting flex items-center justify-center gap-3" role="status"><LoaderCircle class="spin" size={20}/>
    {remote.link === 'offline' ? 'Connection lost. Retrying…' : 'Connecting…'}
  </main>
{:else}
  {#if remote.guest}
    {@const g = remote.guest}
    <div class="visit">
      <div><strong>{g.controlling ? 'You have control' : g.invite.operator ? 'Guest operator' : 'View only'}</strong>
        <span>Session until {new Date(g.until).toLocaleTimeString([], {hour:'numeric',minute:'2-digit'})}</span>
      </div>
      {#if g.invite.operator}
        <button disabled={!g.available && !g.controlling} onclick={()=>remote.session(!g.controlling)}>
          {g.controlling ? 'Give up control' : g.locked ? 'Owner locked controls' : g.available ? 'Take control' : 'Controls in use'}
        </button>
      {/if}
    </div>
  {/if}
  {#if zoomPage && remote.allowed}<ZoomRemote {remote} simulation={remote.simulation} online={remote.link === 'online'}/>{/if}
  <main class="desk" hidden={zoomPage}>
    <div class="device flex items-center justify-between gap-3">
      <div>
        <div class="status" class:good={remote.ready} class:lost={!remote.ready}>
          <i></i>{remote.link !== 'online' ? 'Reconnecting' : !camera?.connected ? 'Disconnected' : remote.active ? 'Active' : 'Standby'}
        </div>
        <h1>{camera?.name || 'Rally Camera'}</h1>
      </div>
      {#if remote.allowed && (!remote.active || !remote.external || remote.guest?.invite.standby)}
      <button class="power" class:primary={!remote.active} onclick={power} disabled={!remote.ready || !!remote.busy || !!camera?.moving}>
        {#if ['Activate','Release'].includes(remote.busy)}<LoaderCircle size={17} class="spin" />
        {:else}<Power size={17}/>{/if}
        {remote.busy === 'Activate' ? 'Waking…' : remote.busy === 'Release' ? 'Releasing…' : remote.active ? 'Standby' : 'Activate'}
      </button>
      {/if}
    </div>
    {#if camera?.error || remote.link !== 'online'}
      <p class="alert flex items-center gap-2"><CircleAlert size={17}/>{remote.link !== 'online' ? 'Reconnecting to the controller…' : camera?.error}</p>
    {/if}
    <div class="panels">
      <Preview {remote} active={remote.active && !zoomPage} ready={remote.ready} waking={remote.busy === 'Activate'}/>
      <section class="panel pan" aria-label="Movement controls">
        <div class="heading">
          <h2><Crosshair/>Pan &amp; tilt</h2>
          <button class="stop" disabled={!remote.active || !remote.allowed} onclick={stop}><Square size={11} fill="currentColor"/>Stop</button>
        </div>
        <div class="dial-area">
          <div class="dial" class:sleep={!remote.active}>
            <div class="ticks"></div>
            <div class="rim"></div>
            {#each directions as [x,y,title], i}
              <button class="direction" style:--angle={i*45+'deg'} disabled={!remote.canControl}
                class:pressed={motion.direction === x+','+y} aria-label={title}
                onpointerdown={e=>pointerStart(e,x,y)}
                onpointerup={e=>motion.end('p'+e.pointerId,true)}
                onpointercancel={e=>motion.end('p'+e.pointerId)}
                onlostpointercapture={e=>motion.end('p'+e.pointerId)}
                oncontextmenu={e=>e.preventDefault()}
                onclick={e => {if (e.detail === 0) void remote.call('Nudge',x,y);}}>
                <ArrowUp size={23} strokeWidth={2.25}/>
              </button>
            {/each}
            <button class="home" disabled={!remote.canControl || !position?.presets} onclick={home} aria-label="Home">
              <House size={26}/><span>Home</span>
            </button>
          </div>
        </div>
        <div class="readouts">
          <div><MoveHorizontal size={17}/>Pan <strong>{angle(position?.pan)}</strong></div>
          <div><MoveVertical size={17}/>Tilt <strong>{angle(position?.tilt)}</strong></div>
        </div>
      </section>
      <section class="panel zoom" aria-label="Zoom controls">
        <div class="heading"><h2><ZoomIn/>Zoom</h2><output>{remote.active ? factor(value) : '—'}</output></div>
        <div class="slider">
          <button aria-label="Zoom out" disabled={!remote.canControl || value <= range.min} onclick={()=>zoomBy(-1)}><Minus/></button>
          <div class="scale">
            <input type="range" aria-label="Zoom" min={range.min} max={range.max} step={range.step}
              value={value} style:--progress={progress+'%'} aria-valuetext={factor(value)} disabled={!remote.canControl}
              oninput={e => zoom(e.currentTarget.valueAsNumber)}/>
            <div><span>{factor(range.min)}</span><span>{factor(range.max)}</span></div>
          </div>
          <button aria-label="Zoom in" disabled={!remote.canControl || value >= range.max} onclick={()=>zoomBy(1)}><Plus/></button>
        </div>
      </section>
      <section class="panel presets" aria-label="Hardware presets">
        <div class="heading">
          <h2><Scan/>Presets</h2>
          {#if !remote.external}<button class="edit" disabled={!remote.ready} aria-pressed={editing} onclick={() => editing = !editing}>
            {#if editing}<Check size={15}/>Done{:else}<Pencil size={14}/>Edit{/if}
          </button>{/if}
        </div>
        <div class="slots">
          {#each [1,2,3,4,5,6,7,8] as n}
            <button class="preset" class:selected={recalled === n && !editing}
              class:editing disabled={editing ? !remote.ready : !remote.canControl || !position?.presets}
              aria-label={(editing ? 'Edit ' : 'Recall ') + remote.label(n)}
              onclick={() => editing ? show('edit',n) : recall(n)}>
              <span class="num">{n}</span><span class="truncate">{remote.label(n)}</span>
              {#if editing}<Pencil size={15}/>{:else if recalled === n}<LoaderCircle size={16} class="spin" />{/if}
            </button>
          {/each}
        </div>
      </section>
    </div>
    <div class="hint">
      {#if !remote.ready}Controls are unavailable until the camera reconnects.
      {:else if !remote.allowed}You can watch while the room camera is active.
      {:else if !remote.active}Activate the camera to move, zoom or recall presets.
      {:else if editing}Choose a preset to rename it or save the current camera position.
      {:else}Tap an arrow to nudge. Hold to move continuously.{/if}
    </div>
  </main>
{/if}

{#if remote.notice}<div role="status" class="notice" class:failure={remote.error}>{remote.notice}</div>{/if}

<dialog bind:this={dialog} aria-labelledby="dialog-title" oncancel={e=>{if(saving)e.preventDefault()}}
  onclose={() => {if (modal === 'updates' || modal === 'install' || modal === 'guests') modal = 'menu';}}>
  <div class="heading">
    {#if modal === 'guests' || modal === 'updates' || (modal === 'install' && remote.link !== 'unpaired')}
      <button class="icon back" aria-label="Back to device settings" bind:this={backButton} onclick={()=>show('menu')}><ArrowLeft size={19}/></button>
    {/if}
    <h2 id="dialog-title" class="grow">
      {modal === 'guests' ? 'Guest access' : modal === 'keys' ? 'Keyboard shortcuts' : modal === 'menu' ? 'Device settings' : modal === 'updates' ? 'Updates' :
        modal === 'install' ? 'Install Room Controller' : modal === 'edit' ? 'Edit preset '+slot :
        modal === 'save' ? 'Overwrite preset '+slot+'?' : 'Unpair this device?'}
    </h2>
    <button class="icon" aria-label="Close" disabled={saving} onclick={()=>dialog.close()}><X size={20}/></button>
  </div>
  {#if modal === 'keys'}
    {#each shortcuts as shortcut}
      <div class="keyrow"><span>{shortcut[0]}</span><kbd>{shortcut[1]}</kbd></div>
    {/each}
  {:else if modal === 'guests'}
    <Guests owner={remote.owner}/>
  {:else if modal === 'updates'}
    <Updates/>
  {:else if modal === 'install'}
    <p><strong>Android</strong><br/>In Chrome, open the menu and choose <strong>Add to Home screen</strong>, then <strong>Install</strong>.</p>
    <p><strong>iPhone or iPad</strong><br/>In Safari, tap <strong>Share</strong>, then <strong>Add to Home Screen</strong>. Keep <strong>Open as Web App</strong> on if offered.</p>
    <p><strong>Computer</strong><br/>Use the install icon in the address bar in Chrome or Edge.</p>
    <p>If installation is unavailable, use a trusted HTTPS address such as the Tailscale URL. The app needs a connection to the camera PC and may ask you to pair again.</p>
  {:else if modal === 'menu'}
    <p>{camera?.name || 'Camera Controller'}</p>
    <p class="mono">{camera?.id || 'Connecting…'}</p>
    <p>Paired devices{remote.configured ? ' and invited guests' : ''} can view live video while the camera is active. Hiding preview affects only this screen. The camera returns to standby after 60 seconds without a control command{remote.configured ? ', unless the guest operator who activated it is still watching' : ''}.</p>
    <p>When Zoom control is enabled, paired devices can see the agenda, start and end meetings, and control the microphone and video.</p>
    {#if !installed}
      <button class="menuitem" bind:this={installButton} onclick={install}><MonitorDown size={18}/>Install app<ChevronRight size={17} class="ml-auto text-slate-400"/></button>
    {/if}
    {#if remote.configured}<button class="menuitem" onclick={()=>show('guests')}><LogOut size={18}/>Guest access<ChevronRight size={17} class="ml-auto"/></button>{/if}
    <button class="menuitem" bind:this={updateButton} onclick={()=>show('updates')}><Download size={18}/>Updates<ChevronRight size={17} class="ml-auto text-slate-400"/></button>
    {#if !zoomPage}<button class="menuitem" onclick={()=>show('keys')}><Keyboard size={18}/>Keyboard shortcuts</button>{/if}
    <button class="menuitem danger" onclick={()=>show('signout')}><LogOut size={17}/>Unpair this device</button>
  {:else}
    <form onsubmit={e=>{e.preventDefault();void confirm();}}>
      {#if modal === 'edit'}
        <label class="field">Preset name<input bind:this={editor} placeholder={'Preset '+slot} maxlength={32} bind:value={label}/></label>
        <p>Names are shared with all paired devices.</p>
        <button class="menuitem" type="button" disabled={saving || !remote.active || !position?.presets || label !== (remote.labels[slot-1] || '')} onclick={()=>show('save')}>
          <Save size={17}/>Save current camera position…
        </button>
        {#if label !== (remote.labels[slot-1] || '')}<p>Save the name before updating the camera position.</p>
        {:else if !remote.active}<p>Activate the camera first to store a position.</p>{/if}
      {:else if modal === 'save'}
        <p>Replace the position stored in <strong>{remote.label(slot)}</strong> with the camera’s current pan, tilt and zoom? This cannot be undone.</p>
      {:else}
        <p>To reconnect, enter this browser’s next code in Camera Pairing on the camera PC.</p>
      {/if}
      {#if modalError}<p role="alert" class="failure">{modalError}</p>{/if}
      <div class="actions flex justify-end gap-3">
        <button type="button" disabled={saving} onclick={()=>dialog.close()}>Cancel</button>
        <button type="submit" class:primary={modal==='edit'} class:destructive={modal!=='edit'}
          disabled={saving || (modal === 'save' && (!remote.canControl || !!camera?.moving))}>
          {saving ? 'Working…' : modal === 'edit' ? 'Save name' : modal === 'save' ? 'Overwrite preset' : 'Unpair'}
        </button>
      </div>
    </form>
  {/if}
</dialog>
