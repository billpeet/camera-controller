import type { Remote } from './remote.svelte';

interface Press {
  id: string;
  timer?: ReturnType<typeof setTimeout>;
  pulse?: ReturnType<typeof setInterval>;
  held: boolean;
  started: boolean;
}

export class Motion {
  private press?: Press;
  direction = $state('');
  private remote: Remote;
  constructor(remote: Remote) { this.remote = remote; }

  start(id: string, pan: number, tilt: number) {
    if (this.press || !this.remote.canControl) return;
    this.direction = pan + ',' + tilt;
    const press: Press = { id, held: false, started: false };
    this.press = press;
    press.timer = setTimeout(async () => {
      if (this.press !== press) return;
      press.held = true;
      const accepted = await this.remote.call('StartMove', pan, tilt);
      // Release may arrive while the server is acknowledging the start.
      if (this.press !== press) {
        if (accepted) void this.remote.call('StopMove');
        return;
      }
      if (!accepted) { this.end(); return; }
      press.started = true;
      let renewing = false;
      press.pulse = setInterval(async () => {
        if (renewing || this.press !== press) return;
        renewing = true;
        const renewed = await this.remote.renew();
        renewing = false;
        if (this.press === press && !renewed) this.end();
      }, 140);
    }, 155);
  }

  end(id?: string, tap = false) {
    const press = this.press;
    if (!press || (id && press.id !== id)) return;
    this.press = undefined;
    clearTimeout(press.timer);
    clearInterval(press.pulse);
    const direction = this.direction.split(',').map(Number);
    this.direction = '';
    if (press.started) void this.remote.call('StopMove');
    else if (tap && !press.held) void this.remote.call('Nudge', ...direction);
  }
}
