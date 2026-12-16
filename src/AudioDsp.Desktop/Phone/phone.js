(() => {
  "use strict";

  const element = id => document.getElementById(id);
  const action = element("action");
  const code = element("code");
  const pairing = element("pairing");
  const disconnect = element("disconnect");
  const steps = document.querySelectorAll(".steps span");
  const AudioContext = window.AudioContext || window.webkitAudioContext;
  const storageName = "AudioDSP.phone";
  const pairLifetime = 600000;
  const resumeLifetime = 90000;
  const validPair = value => /^(?:[0-9a-f]{64}|\d{8})$/i.test(value);
  const validKey = value => typeof value === "string" && /^[!-~]+$/.test(value);
  const manualHint = "请在电脑的配对页面查看 8 位数字码，或重新扫码。配对码有效期为 10 分钟。";
  const connectedHint = "请保持页面在前台。校准时请将手机固定在听音位。";
  const resumeHint = "麦克风已释放。请在暂停后 90 秒内重新授权，已中断的测量需要重新开始。";
  const networkHint = "请检查手机和电脑是否在同一网络，并确认电脑端仍在运行，然后重试。";
  const interrupted = "麦克风采样已中断";
  const requests = new Set();
  let pair, key, expires, expiryTimer, joinId;
  let active, pending;
  let context, stream, source, node, wakeLock;
  let rate, processing, lastInput, monitor, pollTimer;
  let meterPeak = 0;
  let pollPeak = 0;
  let take = null;
  let live = null;
  let lastId = -1;

  function show(status, title, step = 0, tone = "live") {
    element("status").dataset.tone = tone;
    element("progress").dataset.tone = tone;
    element("progress").dataset.live = String(!!live);
    if (element("status").textContent !== status) element("status").textContent = status;
    if (element("title").textContent !== title) element("title").textContent = title;
    steps.forEach((label, index) => label.classList.toggle("active", index < step));
    if (step !== 2) element("time").textContent = "";
  }

  function removeFragment() {
    try {
      if (location.hash) history.replaceState(null, "", location.href.split("#")[0]);
    } catch {}
  }

  function remember(initial, session, until) {
    if (!initial) joinId = null;
    else if (!joinId && window.crypto?.getRandomValues) {
      joinId = Array.from(window.crypto.getRandomValues(new Uint8Array(32)),
        value => value.toString(16).padStart(2, "0")).join("");
    }
    pair = initial;
    key = session;
    expires = until;
    clearTimeout(expiryTimer);
    if (expires && !active?.connected) expiryTimer = setTimeout(expire, Math.max(0, expires - Date.now()));
    try {
      if (pair || key) sessionStorage.setItem(storageName, JSON.stringify({ pair, key, expires, joinId }));
      else sessionStorage.removeItem(storageName);
    } catch {
      if (pair) return;
    }
    removeFragment();
  }

  function prompt(status, title, hint, tone = "") {
    pairing.hidden = !!key || pair?.length === 64;
    code.value = pairing.hidden ? "" : pair || "";
    disconnect.hidden = !key;
    action.classList.remove("running");
    action.disabled = !!pending || !(key || pair);
    element("actionText").textContent = key ? "重新授权并连接" : "授权麦克风并连接";
    element("hint").textContent = hint;
    show(status, title, 0, tone);
  }

  function expire() {
    if (!expires || active?.connected || Date.now() < expires) return false;
    invalidate(key ? "已超过 90 秒重连时间" : "已超过 10 分钟配对时间");
    return true;
  }

  function restore() {
    const fragment = location.hash.slice(1);
    if (/^[0-9a-f]{64}$/i.test(fragment)) {
      remember(fragment, null, Date.now() + pairLifetime);
    } else {
      try {
        const saved = JSON.parse(sessionStorage.getItem(storageName));
        if (saved && Number.isFinite(saved.expires) &&
            saved.expires <= Date.now() + (saved.key ? resumeLifetime : pairLifetime) &&
            (saved.key ? validKey(saved.key) : typeof saved.pair === "string" && validPair(saved.pair))) {
          if (saved.pair && /^[0-9a-f]{64}$/.test(saved.joinId)) joinId = saved.joinId;
          remember(saved.key ? null : saved.pair, saved.key, saved.expires);
          if (expire()) return;
        }
      } catch {}
      if (!key && !pair) remember(null, null, 0);
    }
    if (key) prompt("已暂停", "等待重新授权", resumeHint);
    else if (pair) prompt("待授权", "等待麦克风授权", connectedHint);
    else prompt("待配对", "请输入电脑上的 8 位配对码", manualHint);
  }

  function displayPeak(peak) {
    const decibels = 20 * Math.log10(peak);
    const reading = Math.max(-60, decibels);
    const angle = (reading + 60) * 3;
    const radians = angle * Math.PI / 180;
    const endX = 180 - 156 * Math.cos(radians);
    const endY = 166 - 156 * Math.sin(radians);
    const level = element("level");
    level.textContent = peak ? decibels.toFixed(1).replace("-", "−") : "−∞";
    level.style.color = decibels >= -1 ? "var(--red)" : decibels >= -6 ? "var(--amber)" : "";
    level.parentElement.setAttribute("aria-valuenow", reading.toFixed(1));
    element("sector").setAttribute("d", `M180 166H24A156 156 0 0 1 ${endX} ${endY}Z`);
    element("needle").style.transform = `rotate(${angle - 90}deg)`;
  }

  function showSettings(track) {
    const settings = track.getSettings?.() || {};
    const states = ["autoGainControl", "noiseSuppression", "echoCancellation"].map(name => {
      const value = settings[name];
      const enabled = value === true || value === "all" || value === "remote-only";
      const state = value === false ? 0 : enabled ? 1 : 2;
      element(name).textContent = ["已关闭", "仍启用", "未知"][state];
      element(name).dataset.state = state;
      return state;
    });
    element("rate").textContent = `${rate / 1000} kHz`;
    return states.includes(1) ? 1 : states.includes(2) ? 2 : 0;
  }

  async function post(path, token, body, controller = new AbortController()) {
    const keepalive = path === "/leave" || path === "/pause";
    const headers = { "X-Pair": token };
    if (joinId && path.startsWith("/join?")) headers["X-Join-Id"] = joinId;
    if (body) headers["Content-Type"] = "application/octet-stream";
    if (!keepalive && !/^\/(join|resume)\?/.test(path)) requests.add(controller);
    const timeout = setTimeout(() => controller.abort(), path.startsWith("/live?") ? 1500 : body ? 15000 : 5000);
    try {
      const response = await fetch(path, {
        method: "POST", headers, body, mode: "same-origin", referrerPolicy: "same-origin", redirect: "error",
        cache: "no-store", credentials: "omit", keepalive, signal: controller.signal
      });
      if (!response.ok) throw Object.assign(new Error(), { status: response.status });
      if (response.status === 204) return {};
      const result = await response.json();
      if (!result || typeof result !== "object" || Array.isArray(result)) throw new Error();
      return result;
    } finally {
      clearTimeout(timeout);
      requests.delete(controller);
    }
  }

  function notify(path, token) {
    if (token) post(path, token).catch(() => {});
  }

  function release() {
    if (!active) return;
    active = null;
    clearInterval(monitor);
    clearTimeout(pollTimer);
    discard();
    for (const request of requests) request.abort();
    stream?.getTracks().forEach(track => track.stop());
    source?.disconnect();
    node?.disconnect();
    node?.port?.close();
    if (context) context.onstatechange = null;
    context?.close().catch(() => {});
    wakeLock?.release().catch(() => {});
    source = node = stream = context = wakeLock = null;
    lastInput = undefined;
    meterPeak = pollPeak = 0;
    displayPeak(0);
  }

  function stop() {
    if (pending) pending.stopped = true;
    release();
    notify("/leave", key);
    remember(null, null, 0);
    code.value = "";
    pairing.hidden = disconnect.hidden = true;
    action.classList.remove("running");
    action.disabled = true;
    action.onclick = null;
    element("actionText").textContent = "已停止";
    element("hint").textContent = "已清除配对。如需再次使用，请在电脑上重新生成二维码并扫码。";
    show("已停止", "麦克风已释放", 0, "");
  }

  function pause(reason, hint) {
    if (!active) return;
    const connected = active.connected;
    release();
    if (connected) {
      remember(null, key, Date.now() + resumeLifetime);
      notify("/pause", key);
    }
    prompt(reason ? "连接中断" : "已暂停", reason || "等待重新授权",
      hint || (key ? resumeHint : "请保持页面在前台，检查麦克风后重试。"), reason ? "error" : "");
  }

  function invalidate(title) {
    if (pending) pending.stopped = true;
    release();
    remember(null, null, 0);
    prompt("需重新配对", title, manualHint, "error");
  }

  function rejected(error) {
    return [401, 403, 410].includes(error.status);
  }

  function failed(error) {
    if (rejected(error)) {
      invalidate(key ? "连接密钥已失效，请重新配对" : "配对未通过，请核对配对码或重新扫码");
    } else if (error.status === 429) {
      pause("配对尝试过于频繁", "请核对电脑上的配对码，一分钟后再试，或重新扫码。");
    } else if (error.status === 409) {
      pause("电脑已暂停本次采集");
    } else if (error.status === 400 || error.status === 404) {
      pause("电脑未接受请求", "请核对电脑端版本和音频设置后重试。");
    } else {
      pause("无法连接电脑", networkHint);
    }
  }

  async function keepScreenOn(run) {
    if (!navigator.wakeLock) return;
    const lock = await navigator.wakeLock.request("screen");
    if (active === run) wakeLock = lock;
    else await lock.release();
  }

  function discard() {
    if (take || live) node.port?.postMessage(null);
    take?.request?.abort();
    live?.request?.abort();
    take = live = null;
  }

  async function sendLive(output) {
    if (output.request || !output.waiting) return;
    const { seq, body } = output.waiting;
    output.waiting = null;
    output.request = new AbortController();
    try {
      await post(`/live?id=${output.id}&seq=${seq}&rate=${rate}`, key, body, output.request);
    } catch (error) {
      if (output !== live) return;
      if (error.status === 409) {
        discard();
        return show("已连接", "等待电脑指令", 1);
      }
      if (rejected(error) || error.status === 400 || error.status === 404) return failed(error);
      show("正在重试", "实时音频丢块，正在继续传输", 1, "error");
    }
    output.request = null;
    if (output === live) sendLive(output);
  }

  function streamSamples(pcm) {
    for (let index = 0; index < pcm.length; index++) {
      live.data.setFloat32(live.offset, pcm[index], true);
      live.offset += 4;
      if (live.offset !== live.data.byteLength) continue;
      live.waiting = { seq: active.nextSeq++, body: live.data.buffer };
      live.data = new DataView(new ArrayBuffer(live.offset));
      live.offset = 0;
      sendLive(live);
    }
  }

  function command({ state, id, title }) {
    if (!Number.isSafeInteger(id) || (state !== "idle" && id <= 0) ||
        !["idle", "record", "finish", "live"].includes(state) || typeof title !== "string") {
      return pause("电脑返回了无效的采集指令");
    }
    if (state === "live") {
      if (live?.id !== id) {
        discard();
        if (active.liveId !== id) {
          active.liveId = id;
          active.nextSeq = 0;
        }
        live = { id, offset: 0, data: new DataView(new ArrayBuffer(Math.round(rate * 0.032) * 4)) };
        node.port?.postMessage({ id, live: true });
        element("time").textContent = "";
      }
      show("实时传输中", title ? `正在传输实时音频 · ${title}` : "正在传输实时音频", 2);
      return;
    }
    if (live || state === "idle" || take?.id !== id) discard();
    active.liveId = null;
    if (state === "record" && id > lastId) {
      lastId = id;
      take = {
        id, data: new DataView(new ArrayBuffer(rate * 16 * 4)), frames: 0,
        nextFrame: null, ready: false, end: null, done: false, request: new AbortController()
      };
      node.port?.postMessage({ id, live: false });
    }
    if (!take) {
      show("已连接", state === "idle" ? title || "等待电脑指令" : "本轮录音已结束，请等待电脑发起新测量", 1);
      return;
    }
    if (state === "finish" && take.end === null) {
      if (!take.frames) return pause("未收到有效的测量录音");
      take.end = take.frames + Math.round(rate * 0.35);
    }
    if (take.end !== null) show("收尾中", title || "正在采集尾声", 2);
    else show("测量中", title || "正在采集声音", 2);
  }

  async function poll(run) {
    if (active !== run) return;
    const start = performance.now();
    const uploading = take?.done && take.ready;
    let delay = 200;
    try {
      if (take?.done) {
        if (take.ready) {
          const { id, frames, data } = take;
          show("上传中", "正在上传测量录音", 3);
          await post(`/audio?id=${id}&frames=${frames}&rate=${rate}`, key, data.buffer.slice(0, frames * 4));
          if (active !== run) return;
          discard();
          show("已连接", "录音已上传", 3);
        }
      } else {
        const peak = pollPeak;
        pollPeak = 0;
        const reply = await post(`/poll?peak=${peak.toFixed(6)}`, key);
        if (active !== run) return;
        command(reply);
      }
      if (active !== run) return;
      run.failures = 0;
      if (expires - Date.now() < 60000) remember(null, key, Date.now() + resumeLifetime);
    } catch (error) {
      if (active !== run) return;
      discard();
      if (uploading || rejected(error) || error.status === 400 || error.status === 404 ||
          error.status === 409 || ++run.failures >= 5) {
        return failed(error);
      }
      show("正在重试", "连接不稳定，已中断的录音将丢弃", 1, "error");
      delay = Math.min(2000, 300 * 2 ** (run.failures - 1));
    }
    pollTimer = setTimeout(() => poll(run), Math.max(0, delay - (performance.now() - start)));
  }

  async function join(run) {
    if (expire()) return;
    pending = run;
    const resume = !!key;
    show("连接中", "正在连接电脑");
    try {
      const reply = await post(`/${resume ? "resume" : "join"}?rate=${rate}&processing=${processing}`, key || pair);
      if (!validKey(reply.key)) throw new Error();
      pending = null;
      if (run.stopped) {
        if (!resume) notify("/leave", reply.key);
        return;
      }
      run.connected = active === run;
      remember(null, reply.key, Date.now() + resumeLifetime);
      code.value = "";
      if (!run.connected) {
        notify("/pause", key);
        return prompt("已暂停", "等待重新授权", resumeHint);
      }
      show("已连接", "等待电脑指令", 1);
      keepScreenOn(run).catch(() => {});
      poll(run);
    } catch (error) {
      pending = null;
      if (active === run) failed(error);
      else if (!run.stopped) prompt("已暂停", "连接未完成，请重试", networkHint);
    }
  }

  function input(peak) {
    if (!Number.isFinite(peak)) return pause(interrupted);
    const first = lastInput === undefined;
    if (first && stream.getAudioTracks()[0].muted) return;
    if (context.state !== "running") return pause(interrupted);
    lastInput = performance.now();
    meterPeak = Math.max(meterPeak, Math.min(1, peak));
    pollPeak = Math.max(pollPeak, Math.min(1, peak));
    if (first) join(active);
  }

  function samples(pcm, recording, frame) {
    if (!pcm.length) return pause(interrupted);
    let peak = 0;
    for (let index = 0; index < pcm.length; index++) peak = Math.max(peak, Math.abs(pcm[index]));
    input(peak);
    if (live) return streamSamples(pcm);
    if (!active || !recording || recording.done) return;
    if (node.port) {
      if (!Number.isSafeInteger(frame) ||
          (recording.nextFrame !== null && recording.nextFrame !== frame)) {
        return pause("录音采样帧不连续");
      }
      recording.nextFrame = frame + pcm.length;
    }
    const first = recording.frames === 0;
    const count = recording.end === null ? pcm.length : Math.min(pcm.length, recording.end - recording.frames);
    if (recording.frames + count > rate * 16) return pause("单次录音超过 16 秒");
    for (let index = 0; index < count; index++) {
      recording.data.setFloat32(recording.frames++ * 4, pcm[index], true);
    }
    if (first) {
      post(`/ready?id=${recording.id}`, key, undefined, recording.request).then(() => {
        recording.ready = true;
      }).catch(error => {
        if (recording !== take) return;
        if (error.status === 409) discard();
        else failed(error);
      });
    }
    if (recording.frames === recording.end) {
      recording.done = true;
      node.port?.postMessage(null);
    }
  }

  async function createCapture(run, interrupt) {
    if (context.audioWorklet && window.AudioWorkletNode) {
      try {
        await context.audioWorklet.addModule("/capture.js");
        if (active !== run) return;
        const worklet = new AudioWorkletNode(context, "microphone-capture", {
          channelCount: 1, channelCountMode: "explicit", numberOfOutputs: 0
        });
        worklet.onprocessorerror = worklet.port.onmessageerror = interrupt;
        worklet.port.onmessage = ({ data }) => {
          if (active !== run) return;
          if (data.gap) return pause("录音采样帧不连续");
          if (data.pcm) {
            if ((data.live ? live : take)?.id === data.id) samples(data.pcm, take, data.frame);
          } else {
            input(data.peak);
          }
        };
        return worklet;
      } catch {
        if (active !== run) return;
      }
    }
    const fallback = context.createScriptProcessor(1024, 1, 1);
    fallback.onaudioprocess = event => {
      event.outputBuffer.getChannelData(0).fill(0);
      if (active === run) samples(event.inputBuffer.getChannelData(0), take);
    };
    fallback.connect(context.destination);
    return fallback;
  }

  async function start() {
    if (active || pending || document.hidden || expire() || !(key || pair)) return;
    const run = active = { connected: false, failures: 0 };
    const interrupt = () => {
      if (active === run) pause(interrupted);
    };
    pairing.hidden = disconnect.hidden = true;
    action.classList.add("running");
    element("actionText").textContent = "停止并断开";
    element("hint").textContent = connectedHint;
    show("授权中", "请允许浏览器使用麦克风");
    try {
      context = new AudioContext();
      context.resume().catch(() => {});
      const media = await navigator.mediaDevices.getUserMedia({
        audio: { channelCount: 1, autoGainControl: false, noiseSuppression: false, echoCancellation: false },
        video: false
      });
      if (active !== run) return media.getTracks().forEach(track => track.stop());
      stream = media;
      const track = stream.getAudioTracks()[0];
      if (!track || track.readyState === "ended" || document.hidden) return interrupt();
      track.onended = track.onmute = stream.oninactive = interrupt;
      show("检测中", "正在检查麦克风采样");
      const started = performance.now();
      monitor = setInterval(() => {
        const now = performance.now();
        if (lastInput === undefined ? now - started > 6000 : now - lastInput > 1500) {
          return interrupt();
        }
        displayPeak(meterPeak);
        meterPeak = meterPeak > 0.001 ? meterPeak * 0.55 : 0;
        if (take && !take.done) element("time").textContent = `${(take.frames / rate).toFixed(1)} 秒`;
      }, 60);
      if (context.state !== "running") await context.resume();
      if (active !== run) return;
      context.onstatechange = () => {
        if (active === run && context.state !== "running") interrupt();
      };
      rate = context.sampleRate;
      if (!Number.isInteger(rate) || rate < 16000 || rate > 96000) return pause("不支持此采样率");
      processing = showSettings(track);
      source = context.createMediaStreamSource(stream);
      const capture = await createCapture(run, interrupt);
      if (active !== run) return;
      node = capture;
      source.connect(node);
    } catch (error) {
      if (active !== run) return;
      if (error.name === "NotAllowedError" || error.name === "SecurityError") {
        pause("麦克风未获授权", "请在浏览器的网站权限和系统设置中允许使用麦克风，再点授权重试。");
      } else pause("无法启动麦克风");
    }
  }

  if (location.protocol !== "https:") {
    removeFragment();
    show("无法连接", "请使用电脑显示的 HTTPS 配对二维码", 0, "error");
  } else if (!AudioContext || !navigator.mediaDevices?.getUserMedia) {
    removeFragment();
    show("无法连接", "请使用支持麦克风的浏览器扫码", 0, "error");
  } else {
    restore();
    code.oninput = () => {
      if (pairing.hidden || active || pending) return;
      code.value = code.value.replace(/\D/g, "").slice(0, 8);
      const value = code.value.length === 8 ? code.value : null;
      if (value !== pair) remember(value, null, value ? Date.now() + pairLifetime : 0);
      action.disabled = !value;
    };
    action.onclick = () => active ? stop() : start();
    disconnect.onclick = stop;
    window.addEventListener("pagehide", () => pause());
    window.addEventListener("pageshow", expire);
    document.addEventListener("visibilitychange", () => {
      if (document.hidden) pause();
      else expire();
    });
    return;
  }
  element("hint").textContent = "请用支持麦克风的浏览器打开电脑显示的 HTTPS 地址。";
  element("actionText").textContent = "请重新扫码";
})();
