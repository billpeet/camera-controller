import type { Remote } from './remote.svelte';

export interface PreviewOffer {
  ufrag: string;
  password: string;
  fingerprint: string;
  payload: number;
}

// Only the browser initiates connectivity checks. Local device addresses
// and ICE candidates are never sent to the server over the signaling link.
function videoOffer(sdp: string): PreviewOffer {
  const ufrag = /^a=ice-ufrag:(\S+)/m.exec(sdp)?.[1];
  const password = /^a=ice-pwd:(\S+)/m.exec(sdp)?.[1];
  const fingerprint = /^a=fingerprint:sha-256 (\S+)/mi.exec(sdp)?.[1];
  const payload = Number(/^a=rtpmap:(\d+) VP8\/90000/mi.exec(sdp)?.[1]);
  if (!ufrag || !password || !fingerprint || !payload) throw Error('VP8 unavailable');
  return { ufrag, password, fingerprint, payload };
}

export async function playWebRtc(remote: Remote, video: HTMLVideoElement, signal: AbortSignal,
  onFrame: (width: number, height: number) => void) {
  if (!window.RTCPeerConnection || !video.requestVideoFrameCallback) return;
  const config:RTCConfiguration = remote.external ?
    { iceTransportPolicy:'relay', iceServers:[await remote.ice()] } : { iceServers:[] };
  if (signal.aborted) return;
  const peer = new RTCPeerConnection(config);
  let finish!: () => void;
  const ended = new Promise<void>(resolve => finish = resolve);
  let timer: ReturnType<typeof setTimeout>;
  let callback = 0;
  let started = false;
  let disposed = false;

  function watch() {
    clearTimeout(timer);
    timer = setTimeout(finish, remote.external && !video.srcObject ? 20000 : 4500);
  }
  function frame() {
    if (disposed) return;
    watch();
    onFrame(video.videoWidth, video.videoHeight);
    callback = video.requestVideoFrameCallback(frame);
  }
  async function negotiate() {
    peer.addTransceiver('video', { direction: 'recvonly' });
    const offer = await peer.createOffer();
    const relay = new Promise<RTCIceCandidate|null>(resolve=>{
      if (!remote.external) { resolve(null); return; }
      peer.onicecandidate = ({candidate:c}) => {
        if (!c || (c.type === 'relay' && c.protocol === 'udp' && !c.address?.includes(':'))) resolve(c);
      };
    });
    await peer.setLocalDescription(offer);
    const candidate = await relay;
    if (disposed) return;
    const fields = videoOffer(offer.sdp!);
    started = true;
    const sdp = remote.external ? (candidate && await remote.watch(fields, candidate)) : await remote.startPreview(fields);
    if (!sdp || disposed) return;
    await peer.setRemoteDescription({ type: 'answer', sdp });
    await ended;
  }

  peer.ontrack = e => {
    if (disposed) return;
    e.track.onended = finish;
    video.srcObject = new MediaStream([e.track]);
    callback = video.requestVideoFrameCallback(frame);
    void video.play().catch(finish);
  };
  peer.onconnectionstatechange = () => {
    if (['disconnected', 'failed', 'closed'].includes(peer.connectionState)) finish();
  };
  signal.addEventListener('abort', finish, { once: true });
  watch();
  try {
    await Promise.race([negotiate(), ended]);
  } finally {
    disposed = true;
    clearTimeout(timer!);
    signal.removeEventListener('abort', finish);
    video.cancelVideoFrameCallback(callback);
    video.srcObject = null;
    peer.close();
    if (started) remote.stopPreview();
  }
}
