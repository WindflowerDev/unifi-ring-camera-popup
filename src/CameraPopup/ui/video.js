"use strict";
// Live video from Home Assistant WebRTC, with optional fisheye flattening drawn by the graphics card.
// Used by pop-ups (video.html) and by the Settings preview. The app passes Home Assistant's answers in and
// sends this page's offer out; this page never talks to Home Assistant or anything else itself.
const CameraVideo = (() => {
  // Same formula as mpv's lenscorrection filter, so the preview matches the pop-up
  const vertex = "attribute vec2 p;varying vec2 uv;void main(){uv=(p+1.0)*0.5;uv.y=1.0-uv.y;gl_Position=vec4(p,0.0,1.0);}";
  const fragment = "precision mediump float;varying vec2 uv;uniform sampler2D t;uniform vec2 size;uniform float k1;uniform float k2;" +
    "void main(){vec2 px=uv*size;vec2 off=px-size*0.5;float r2=4.0*dot(off,off)/dot(size,size);" +
    "vec2 src=(size*0.5+off*(1.0+k1*r2+k2*r2*r2))/size;" +
    "if(src.x<0.0||src.x>1.0||src.y<0.0||src.y>1.0){gl_FragColor=vec4(0.0,0.0,0.0,1.0);}else{gl_FragColor=texture2D(t,src);}}";

  function lensCanvas(video, canvas) {
    const gl = canvas.getContext("webgl", { premultipliedAlpha: false });
    if (!gl) return null;
    const sh = (type, src) => { const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s); return s; };
    const prog = gl.createProgram();
    gl.attachShader(prog, sh(gl.VERTEX_SHADER, vertex));
    gl.attachShader(prog, sh(gl.FRAGMENT_SHADER, fragment));
    gl.linkProgram(prog);
    gl.useProgram(prog);
    const buf = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buf);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
    const loc = gl.getAttribLocation(prog, "p");
    gl.enableVertexAttribArray(loc);
    gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
    const tex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, tex);
    for (const [k, v] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]]) gl.texParameteri(gl.TEXTURE_2D, k, v);
    const uSize = gl.getUniformLocation(prog, "size"), uK1 = gl.getUniformLocation(prog, "k1"), uK2 = gl.getUniformLocation(prog, "k2");
    let k1 = 0, k2 = 0, running = true;
    function draw() {
      if (!running) return;
      if (video.videoWidth) {
        if (canvas.width !== video.videoWidth) { canvas.width = video.videoWidth; canvas.height = video.videoHeight; }
        gl.viewport(0, 0, canvas.width, canvas.height);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, video);
        gl.uniform2f(uSize, canvas.width, canvas.height);
        gl.uniform1f(uK1, k1); gl.uniform1f(uK2, k2);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      }
      video.requestVideoFrameCallback(draw);
    }
    video.requestVideoFrameCallback(draw);
    return { set(a, b) { k1 = a; k2 = b; }, stop() { running = false; } };
  }

  // post: sends a message to the app. Returns { message(m), lens(k1,k2), stop() }
  function create(video, canvas, post) {
    let pc = null, lens = null, firstFrame = false, voice = null, mic = null;
    function useLens(k1, k2) {
      const on = k1 !== 0 || k2 !== 0;
      if (on && !lens) lens = lensCanvas(video, canvas);
      if (lens) lens.set(k1, k2);
      canvas.hidden = !on || !lens;   // drawn over the video, which stays playing underneath
    }
    async function start(config, k1, k2, talk) {
      useLens(k1, k2);
      pc = new RTCPeerConnection(config || {});
      pc.addTransceiver("video", { direction: "recvonly" });
      // With talking on, the audio line is offered both ways but nothing is sent until Talk is clicked:
      // the microphone is opened only then, and closed again when talking stops.
      if (talk) voice = pc.addTransceiver("audio", { direction: "sendrecv" });
      else pc.addTransceiver("audio", { direction: "recvonly" });
      pc.ontrack = e => {
        if (!video.srcObject) video.srcObject = new MediaStream();
        video.srcObject.addTrack(e.track);   // the camera's sound stays muted unless talking
      };
      pc.onicecandidate = e => { if (e.candidate) post({ candidate: e.candidate.toJSON() }); };
      pc.onconnectionstatechange = () => post({ state: pc.connectionState });
      video.requestVideoFrameCallback((now, meta) => { if (!firstFrame) { firstFrame = true; post({ frame: meta.width + "x" + meta.height }); } });
      const offer = await pc.createOffer();
      await pc.setLocalDescription(offer);
      post({ offer: offer.sdp });
    }
    let soundPlayer = null;   // test copy only: plays a recorded sentence in place of the microphone
    async function testSound(file) {
      soundPlayer = new AudioContext();
      const clip = await soundPlayer.decodeAudioData(await (await fetch(file)).arrayBuffer());
      const src = soundPlayer.createBufferSource(), out = soundPlayer.createMediaStreamDestination();
      src.buffer = clip; src.loop = true; src.connect(out); src.start();
      return out.stream;
    }
    async function setTalk(on, sound) {
      if (!voice) throw new Error("talking isn't switched on for this camera");
      if (on) {
        if (!mic) mic = sound ? await testSound(sound)
          : await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } });
        await voice.sender.replaceTrack(mic.getAudioTracks()[0]);
        video.muted = false;
        video.play().catch(() => { });
      } else {
        await voice.sender.replaceTrack(null);
        if (mic) { mic.getTracks().forEach(t => t.stop()); mic = null; }
        if (soundPlayer) { soundPlayer.close(); soundPlayer = null; }
        video.muted = true;
      }
      post({ talking: on });
    }
    return {
      async message(m) {
        try {
          if (m.start) await start(m.start.config, m.start.k1 || 0, m.start.k2 || 0, !!m.start.talk);
          else if (m.talk !== undefined) {
            try { await setTalk(!!m.talk, m.sound); }
            catch (x) { try { await setTalk(false); } catch (y) { } post({ talkError: String(x && x.name || x) }); }
          }
          else if (m.answer && pc) await pc.setRemoteDescription({ type: "answer", sdp: m.answer });
          else if (m.candidate && pc) { try { await pc.addIceCandidate(m.candidate); } catch (x) { } }
          else if (m.lens) useLens(m.lens.k1, m.lens.k2);
        } catch (x) { post({ error: String(x && x.message || x) }); }
      },
      lens: useLens,
      stop() {
        if (mic) { mic.getTracks().forEach(t => t.stop()); mic = null; }
        if (soundPlayer) { soundPlayer.close(); soundPlayer = null; }
        if (pc) { pc.close(); pc = null; }
        voice = null;
        if (lens) { lens.stop(); lens = null; }
        video.srcObject = null;
      },
    };
  }
  return { create };
})();
