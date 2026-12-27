<script lang="ts">
  import { onMount } from 'svelte';
  import { Copy, UserPlus, ShieldCheck } from '@lucide/svelte';
  import type { Invitation } from './remote.svelte';

  let {owner}:{owner:boolean} = $props();
  type Grant = { id:string; invite:Invitation; online:number; controlling:boolean };
  let report = $state<{url:string;locked:boolean;grants:Grant[]}>();
  let adding = $state(false);
  let email = $state('');
  let operator = $state(false);
  let agenda = $state(false);
  let instant = $state(false);
  let endMeeting = $state(false);
  let standby = $state(false);
  let when = $state('temporary');
  let start = $state('');
  let end = $state('');
  let message = $state('');
  let busy = $state(false);
  let sequence = 0;
  const format = (value:string) => new Date(value).toLocaleString([], {dateStyle:'medium', timeStyle:'short'});
  async function refresh() {
    const id = ++sequence;
    try {
      const response = await fetch('/api/guests');
      if (!response.ok) throw Error();
      const data = await response.json();
      if (id === sequence) report = data;
    } catch { if(id===sequence) message = 'Could not load guest access. Check your owner pairing.'; }
  }
  onMount(()=>{
    if(!owner) return;
    void refresh();
    const timer = setInterval(()=>{if(!busy && !adding) void refresh()},3000);
    return ()=>clearInterval(timer);
  });
  async function change(path:string, body?:Invitation) {
    if (busy) return;
    busy = true;
    message = '';
    try {
      const response = await fetch('/api/guests'+path, {
        method: path && !path.startsWith('/lock') && path!=='/stop' ? 'DELETE' : 'POST',
        ...(body ? {headers:{'Content-Type':'application/json'},body:JSON.stringify(body)} : {})
      });
      if (!response.ok) {
        message = response.status===409 ? 'Revoke the previous invitation first.' : 'Change failed. Check your access and dates.';
        return;
      }
      if(body) {
        adding=false; email=''; operator=agenda=instant=endMeeting=standby=false; when='temporary';
        message = 'Invitation saved. Share the link with your guest.';
      }
      await refresh();
    } catch { message = 'Could not confirm this change. Check the guest list.'; }
    finally { busy=false; }
  }
  function invite() {
    const from = when==='scheduled' ? new Date(start) : new Date();
    const to = when==='scheduled' ? new Date(end) : new Date(Date.now()+7200000);
    if (when==='scheduled' && !(to>from && to>new Date())) {message='Choose a later end time.';return;}
    void change('',{email:email.trim(),operator,start:from.toISOString(),end:when==='ongoing'?null:to.toISOString(),
      agenda:operator&&agenda,instant:operator&&instant,standby:operator&&standby,endMeeting:operator&&endMeeting});
  }
</script>

{#if !owner}
  <p>Only an owner device can invite people. Unpair this browser and pair again with <strong>Owner device</strong> selected in Camera Pairing on the room PC.</p>
{:else if adding}
  <form onsubmit={e=>{e.preventDefault();invite()}}>
    <label>Email address<input type="email" required maxlength="254" bind:value={email} placeholder="name@example.com"/></label>
    <label>Role<select bind:value={operator}><option value={false}>Viewer</option><option value={true}>Room operator</option></select></label>
    {#if operator}
      <p>Operators can activate and move the camera, recall presets and control the room microphone and video in Zoom.</p>
      <label><input type="checkbox" bind:checked={agenda}/>View agenda and start scheduled meetings</label>
      <label><input type="checkbox" bind:checked={instant}/>Start instant meetings</label>
      <label><input type="checkbox" bind:checked={endMeeting}/>End meetings for everyone</label>
      <label><input type="checkbox" bind:checked={standby}/>Put the camera in standby</label>
    {/if}
    <label>Access window<select bind:value={when}><option value="temporary">Next two hours</option><option value="scheduled">Scheduled</option><option value="ongoing">Until revoked</option></select></label>
    {#if when==='scheduled'}
      <label>Start · your local time<input type="datetime-local" required bind:value={start}/></label>
      <label>End · your local time<input type="datetime-local" required bind:value={end}/></label>
    {/if}
    <div class="row"><button type="button" onclick={()=>{adding=false;message=''}}>Cancel</button><button class="primary" disabled={busy}>Save invitation</button></div>
  </form>
{:else if report}
  <p>Guests sign in with the invited email. Send them this link after saving an invitation.</p>
  <div class="row"><strong>{report.url}</strong><button aria-label="Copy guest link" onclick={async()=>{
    try {await navigator.clipboard.writeText(report!.url);message='Link copied.';} catch {message='Select the link to copy it.';}
  }}><Copy size={16}/></button></div>
  <button class="wide primary" onclick={()=>{adding=true;message=''}}><UserPlus size={17}/>Invite guest</button>
  {#each report.grants as g (g.id)}
    <article><div class="row"><strong>{g.invite.email}</strong><button class="remove" disabled={busy} onclick={()=>change('/'+g.id)}>Revoke</button></div>
      <span>{g.invite.operator?'Operator':'Viewer'} · {g.controlling?'Controlling':g.online?g.online+' online':'Offline'}</span>
      <span>{format(g.invite.start)} – {g.invite.end?format(g.invite.end):'until revoked'}</span>
      {#if g.invite.operator}<span>{[g.invite.agenda&&'Agenda',g.invite.instant&&'New meetings',g.invite.endMeeting&&'End meetings',g.invite.standby&&'Standby'].filter(Boolean).join(' · ')}</span>{/if}
    </article>
  {:else}<p>No guest invitations.</p>{/each}
  <button class="wide" disabled={busy} onclick={()=>change('/lock/'+!report!.locked)}><ShieldCheck size={17}/>{report.locked?'Unlock guest controls':'Lock guest controls'}</button>
  {#if report.grants.length}
    <button class="wide remove" disabled={busy} onclick={()=>{if(confirm('Revoke all invitations and disconnect every guest? Zoom will stay open.')) void change('/stop')}}>Revoke all and disconnect</button>
  {/if}
{:else if !message}<p>Loading guests…</p>{/if}
{#if message}<p role="status">{message}</p>{/if}

<style>
  label,article span{display:block;color:var(--muted);font-size:14px;margin:10px 0}
  article{border-top:1px solid var(--line);padding:9px 0}
  .row,button{display:flex;align-items:center;justify-content:space-between;gap:9px;font-size:14px}
  button,select,input:not([type=checkbox]){border-radius:10px;background:var(--button);color:white;padding:10px;border:1px solid var(--line)}
  input,select{accent-color:var(--mint);margin-right:8px}
  select,input:not([type=checkbox]){width:100%;margin:5px 0}
  .wide{width:100%;justify-content:center;margin:12px 0}
  .primary{background:var(--mint);color:#102724;font-weight:700}
  .remove{color:#ffaaa2}
  strong{min-width:0;user-select:text}
</style>
