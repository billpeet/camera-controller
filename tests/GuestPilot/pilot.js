const statusLine = document.querySelector('[role=status]');
const video = document.querySelector('video');
const join = document.querySelector('#join');
const leave = document.querySelector('#leave');
const zoom = document.querySelector('#zoom');

join.onclick = async () => {
  join.disabled = true;
  statusLine.textContent = 'Checking access and connecting through TURN…';
  const hub = new signalR.HubConnectionBuilder().withUrl('/pilot', {
    transport: signalR.HttpTransportType.WebSockets, skipNegotiation: true
  }).configureLogging(signalR.LogLevel.None).build();
  let peer, meeting, closed = false;
  const timeout = setTimeout(() => close('Relay timed out. Check TURN connectivity.'), 25000);
  function close(message) {
    if (closed) return;
    closed = true;
    clearTimeout(timeout);
    peer?.close();
    video.srcObject = null;
    void hub.stop();
    statusLine.textContent = message;
    join.disabled = false;
    zoom.hidden = leave.hidden = true;
    window.removeEventListener('pagehide', leave.onclick);
  }
  hub.onclose(() => close('Session ended. Reload to verify access again.'));
  leave.hidden = false;
  leave.onclick = () => close('Disconnected.');
  window.addEventListener('pagehide', leave.onclick);
  try {
    await hub.start();
    const ice = await hub.invoke('Begin');
    if (closed) return;
    peer = new RTCPeerConnection({ iceTransportPolicy: 'relay', iceServers: [ice] });
    peer.onconnectionstatechange = () => {
      if (['disconnected','failed','closed'].includes(peer.connectionState)) close('Media disconnected.');
    };
    peer.ontrack = ({track}) => {
      video.srcObject = new MediaStream([track]);
      video.requestVideoFrameCallback(async () => {
        const stats = await peer.getStats();
        if (closed) return;
        const transport = [...stats.values()].find(s => s.type === 'transport' && s.selectedCandidatePairId);
        const pair = transport && stats.get(transport.selectedCandidatePairId);
        if (!pair || [pair.localCandidateId,pair.remoteCandidateId].some(id => stats.get(id)?.candidateType !== 'relay'))
          return close('Could not verify the relay path.');
        clearTimeout(timeout);
        statusLine.textContent = 'Live · TURN verified at both ends · ' + video.videoWidth + ' × ' + video.videoHeight;
        zoom.hidden = false;
        zoom.textContent = 'Start simulated meeting';
        zoom.onclick = async () => {
          zoom.disabled = true;
          try {
            const run = (action, confirm = false) => hub.invoke('DemoZoom', {action, target:meeting?.session, confirm});
            if (!meeting) {
              meeting = await run('status');
              meeting = await run('startInstant', true);
              meeting = await run('confirmStart', true);
            } else meeting = await run(meeting.mic === 'muted' ? 'unmute' : 'mute');
            zoom.textContent = (meeting.mic === 'muted' ? 'Unmute' : 'Mute') + ' simulated mic';
          } catch { close('Simulation command failed.'); }
          finally { zoom.disabled = false; }
        };
      });
    };
    const relay = new Promise((resolve, reject) => {
      peer.onicecandidate = ({candidate:c}) => {
        if (!c) reject(Error('No relay candidate'));
        else if (c.type === 'relay' && c.protocol === 'udp' && !c.address.includes(':')) resolve(c);
      };
    });
    peer.addTransceiver('video', {direction:'recvonly'});
    const offer = await peer.createOffer();
    await peer.setLocalDescription(offer);
    const c = await relay;
    const fields = {
      ufrag: /^a=ice-ufrag:(\S+)/m.exec(offer.sdp)[1],
      password: /^a=ice-pwd:(\S+)/m.exec(offer.sdp)[1],
      fingerprint: /^a=fingerprint:sha-256 (\S+)/mi.exec(offer.sdp)[1],
      payload: Number(/^a=rtpmap:(\d+) VP8\/90000/mi.exec(offer.sdp)[1])
    };
    const sdp = await hub.invoke('Watch', fields, c.address, c.port);
    await peer.setRemoteDescription({type:'answer',sdp});
  } catch { close('Connection failed. Check sign-in and TURN availability.'); }
};
