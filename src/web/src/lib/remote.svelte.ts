import { HubConnectionBuilder, HubConnectionState, HttpTransportType, LogLevel } from '@microsoft/signalr';
import type { PreviewOffer } from './webrtc';

export interface Snapshot {
  revision: number;
  id: string | null;
  name: string | null;
  connected: boolean;
  active: boolean;
  moving: boolean;
  error: string | null;
  homeStatus: 'observing' | 'retrying' | 'changed' | 'unchanged' | null;
  position: {
    pan: number | null;
    tilt: number | null;
    zoom: number;
    range: { min: number; max: number; step: number; default: number };
    presets: boolean;
  } | null;
}
type Reply = { status: number; message: string };
type Link = 'checking' | 'unpaired' | 'connecting' | 'online' | 'offline' | 'ended';
export type Invitation = { email:string; start:string; end:string|null; operator:boolean; agenda:boolean;
  instant:boolean; endMeeting:boolean; standby:boolean };
type Guest = { invite:Invitation; controlling:boolean; available:boolean; locked:boolean; until:string; camera:Snapshot };

export class Remote {
  link = $state<Link>('checking');
  camera = $state<Snapshot>();
  simulation = $state(false);
  external = $state(false);
  owner = $state(false);
  configured = $state(false);
  guest = $state<Guest>();
  allowed = $derived(!this.external || !!this.guest?.controlling);
  labels = $state<string[]>([]);
  notice = $state('');
  error = $state(false);
  busy = $state('');
  ready = $derived(this.link === 'online' && !!this.camera?.connected);
  active = $derived(this.ready && !!this.camera?.active);
  canControl = $derived(this.allowed && this.active && !this.busy);
  private retry?: ReturnType<typeof setTimeout>;
  private clear?: ReturnType<typeof setTimeout>;
  private closed = false;
  private poll?: ReturnType<typeof setTimeout>;
  private connection = this.build('camera');

  private build(hub:string) {
    return new HubConnectionBuilder()
      .withUrl('/hubs/'+hub, { transport: HttpTransportType.WebSockets, skipNegotiation: true })
      .configureLogging(LogLevel.None).build();
  }

  constructor() {
    this.connection.on('StateChanged', (snapshot: Snapshot) => this.update(snapshot));
    this.connection.on('PresetNames', (id, values) => {
      if (id === this.camera?.id) this.labels = values;
    });
    this.connection.onclose(() => this.reconnect());
  }

  private update(s: Snapshot) {
    if (this.camera && s.revision <= this.camera.revision) return;
    const previous = this.camera;
    this.camera = s;
    if (previous?.active && !s.active && !this.busy) this.tell('Camera released');
    if (s.homeStatus !== previous?.homeStatus) {
      if (s.homeStatus === 'retrying') this.tell('Position unchanged. Retrying Home…');
      if (s.homeStatus === 'unchanged') this.tell('No change reported after Home. Check the framing.', true);
    }
    if (s.id && previous?.id !== s.id) void this.fetchNames(s.id);
  }

  async connect() {
    if (this.closed || this.connection.state !== HubConnectionState.Disconnected) return;
    clearTimeout(this.retry);
    try {
      const health = await fetch('/health', { signal: AbortSignal.timeout(6000) });
      if (this.closed) return;
      if (health.status === 401) { this.link = 'unpaired'; this.camera = undefined; return; }
      if (!health.ok) throw new Error();
      const info = await health.json();
      this.simulation = info.simulation;
      this.owner = !!info.owner;
      this.configured = !!info.guests;
      if (info.guest) {
        this.external = true;
        this.link = 'connecting';
        this.connection = this.build('guest');
        this.connection.onclose(() => this.endVisit());
        await this.connection.start();
        await this.session(null);
        return;
      }
      this.link = 'connecting';
      this.camera = undefined;
      await this.connection.start();
      this.update(await this.connection.invoke('GetState'));
      this.link = 'online';
    } catch {
      await this.connection.stop();
      this.reconnect();
    }
  }

  private reconnect() {
    if (this.external) { this.endVisit(); return; }
    if (this.closed) return;
    this.link = 'offline';
    this.busy = '';
    clearTimeout(this.retry);
    this.retry = setTimeout(() => void this.connect(), 2200);
  }

  private endVisit() {
    clearTimeout(this.poll);
    this.link = 'ended';
    this.guest = undefined;
    this.camera = undefined;
    this.close();
  }

  async session(take:boolean|null) {
    clearTimeout(this.poll);
    try {
      const s = await this.connection.invoke<Guest>('Session',take);
      if (this.closed) return;
      this.guest = s;
      this.update(s.camera);
      this.link = 'online';
      clearTimeout(this.poll);
      this.poll = setTimeout(()=>void this.session(null),900);
    } catch { this.endVisit(); }
  }

  ice() { return this.connection.invoke<RTCIceServer>('Ice'); }
  watch(offer:PreviewOffer, c:RTCIceCandidate) {
    return this.connection.invoke<string>('Watch',offer,c.address,c.port);
  }
  async meeting(action:string, target?:string, confirm = false) {
    const report = await this.connection.invoke('Meeting',{action:action || 'status',target,confirm});
    return Response.json(report,{status:['busy','error'].includes(report.state)?409:200});
  }

  async paired() {
    this.closed = false;
    await this.connect();
  }

  async unpair() {
    try {
      const response = await fetch('/api/unpair', { method: 'POST' });
      if (!response.ok && response.status !== 401) throw new Error();
      this.close();
      this.camera = undefined;
      this.labels = [];
      this.notice = '';
      this.link = 'unpaired';
    } catch { this.tell('Unable to sign out. Reconnect and try again.', true); }
  }

  close() {
    clearTimeout(this.poll);
    this.closed = true;
    clearTimeout(this.retry);
    clearTimeout(this.clear);
    void this.connection.stop();
  }

  tell(text: string, error = false) {
    this.notice = text;
    this.error = error;
    clearTimeout(this.clear);
    this.clear = setTimeout(() => this.notice = '', error ? 6000 : 3000);
  }

  async call(method: string, ...args: number[]): Promise<boolean> {
    if (!this.allowed || this.link !== 'online') return false;
    try {
      const reply = await this.connection.invoke<Reply>(method, ...args);
      if (reply.status !== 200) this.tell(reply.message, true);
      return reply.status === 200;
    } catch {
      this.tell('Could not confirm the command. Check the connection.', true);
      return false;
    }
  }

  async action(method: string, ...args: number[]) {
    if (this.busy) return false;
    this.busy = method;
    try { return await this.call(method, ...args); }
    finally { this.busy = ''; }
  }

  startPreview(offer: PreviewOffer) {
    return this.connection.invoke<string | null>('StartPreview', offer);
  }

  stopPreview() {
    if (this.connection.state === HubConnectionState.Connected)
      void this.connection.send('StopPreview').catch(() => {});
  }

  async renew() {
    try { return await this.connection.invoke<boolean>('KeepAlive'); }
    catch { return false; }
  }

  label(slot: number) { return this.labels[slot - 1] || 'Preset ' + slot; }

  private async fetchNames(id: string) {
    try {
      const result = await fetch('/api/presets');
      if (!result.ok) throw new Error();
      const names = await result.json();
      if (id === this.camera?.id) this.labels = names;
    } catch { this.tell('Could not load preset names.', true); }
  }

  async rename(slot: number, label: string) {
    try {
      const response = await fetch('/api/presets/' + slot, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ id: this.camera?.id, label: label.trim() })
      });
      if (!response.ok) throw new Error();
      this.labels = await response.json();
      return true;
    } catch { return false; }
  }
}
