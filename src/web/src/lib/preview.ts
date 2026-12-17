// Read the controller's length-delimited MJPEG parts. Network chunks may
// contain partial headers, partial JPEGs, or several complete frames.
export async function readPreview(signal: AbortSignal, draw: (frame: ImageBitmap) => void) {
  const response = await fetch('/api/camera/preview', { signal, cache: 'no-store' });
  if (!response.ok || !response.body) throw Error('Preview unavailable');
  const reader = response.body.getReader();
  try {
    let header = '';
    let jpeg: Uint8Array<ArrayBuffer> | undefined;
    let offset = 0;
    while (!signal.aborted) {
      const { value, done } = await reader.read();
      if (done) return;
      let i = 0;
      while (i < value.length) {
        if (!jpeg) {
          header += String.fromCharCode(value[i++]);
          if (header.length > 512) throw Error('Invalid preview header');
          if (!header.endsWith('\r\n\r\n')) continue;
          const length = Number(/\r\nContent-Length: (\d+)\r\n/i.exec(header)?.[1]);
          if (!length || length > 4 * 1024 * 1024) throw Error('Invalid preview size');
          jpeg = new Uint8Array(length);
          header = '';
          offset = 0;
        }
        const count = Math.min(value.length - i, jpeg.length - offset);
        jpeg.set(value.subarray(i, i + count), offset);
        offset += count;
        i += count;
        if (offset === jpeg.length) {
          const frame = await createImageBitmap(new Blob([jpeg], { type: 'image/jpeg' }));
          try { if (!signal.aborted) draw(frame); }
          finally { frame.close(); }
          jpeg = undefined;
        }
      }
    }
  } finally {
    await reader.cancel();
  }
}
