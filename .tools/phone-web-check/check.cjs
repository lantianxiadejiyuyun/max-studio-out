const { test } = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { resolve } = require("node:path");
const { runInNewContext } = require("node:vm");

const read = name => readFileSync(resolve(__dirname, "../../src/AudioDsp.Desktop/Phone", name), "utf8");
const html = read("index.html");
const phone = read("phone.js");
const capture = read("capture.js");
const token = "ab12CD34".repeat(8);
const key = "session-key";
const disabled = { autoGainControl: false, noiseSuppression: false, echoCancellation: false };
const settle = () => new Promise(resolve => setImmediate(resolve));
const command = (state, id = 1, title = "") => ({ state, id, title });

function simulate(options = {}) {
  let now = 0;
  const storage = options.storage ?? new Map();
  const sessionStorage = {
    getItem: name => storage.get(name) ?? null,
    setItem: (name, value) => storage.set(name, value),
    removeItem: name => storage.delete(name)
  };
  const clock = { now: () => (options.start ?? 1000000) + now };
  const timers = new Set();
  function schedule(callback, delay, repeat = false) {
    const timer = { callback, at: now + delay, repeat: repeat && delay };
    timers.add(timer);
    return timer;
  }
  async function advance(milliseconds) {
    await settle();
    const target = now + milliseconds;
    for (;;) {
      const next = [...timers].sort((left, right) => left.at - right.at)[0];
      if (!next || next.at > target) break;
      now = next.at;
      if (next.repeat) next.at += next.repeat;
      else timers.delete(next);
      next.callback();
      await settle();
    }
    now = target;
  }

  const events = {};
  const addEventListener = (name, callback) => { events[name] = callback; };
  const element = () => ({
    disabled: true, textContent: "", style: {}, dataset: {}, parentElement: { setAttribute() {} },
    setAttribute() {}, classList: { toggle() {}, add() {}, remove() {} }
  });
  const elements = Object.fromEntries([...html.matchAll(/ id="([^"]+)"/g)].map(match => [match[1], element()]));
  const document = { addEventListener, getElementById: id => elements[id], querySelectorAll: () => Array.from({ length: 3 }, element) };
  const location = new URL(options.url ?? `https://computer.invalid/#${token}`);
  const history = { replaceState(state, title, url) { location.href = url; } };
  const calls = [];
  const track = { stops: 0, stop() { this.stops++; }, getSettings: () => options.settings ?? disabled };
  const stream = { getTracks: () => [track], getAudioTracks: () => [track] };
  const radio = {
    contexts: 0, constraints: [], modules: [], messages: [],
    sampleRate: options.rate ?? 48000, state: "running",
    async resume() {},
    async close() { this.state = "closed"; },
    createMediaStreamSource: () => ({
      connect(node) { radio.node = node; },
      disconnect() { radio.sourceDisconnected = true; }
    }),
    createScriptProcessor(size, channels, outputs) {
      radio.fallback = [size, channels, outputs];
      return { connect() {}, disconnect() { radio.nodeDisconnected = true; } };
    }
  };
  const worklet = {
    currentFrame: 1536, sampleRate: radio.sampleRate,
    registerProcessor(name, Processor) { worklet.name = name; worklet.Processor = Processor; },
    AudioWorkletProcessor: class {
      port = {
        postMessage(data, transfer) {
          radio.messages.push(data.id ?? "meter");
          if (radio.drop) {
            radio.drop = false;
            return;
          }
          radio.node.port.onmessage({ data: structuredClone(data, { transfer }) });
        }
      };
    }
  };
  if (!options.legacy) {
    radio.audioWorklet = {
      async addModule(url) {
        radio.modules.push(url);
        if (options.moduleFailure) throw new Error("offline");
        if (!worklet.Processor) runInNewContext(capture, worklet);
      }
    };
  }
  class AudioWorkletNode {
    constructor(context, name, config) {
      radio.config = config;
      if (worklet.name !== name) throw new Error("unregistered processor");
      radio.processor = new worklet.Processor();
      this.port = {
        postMessage: data => radio.processor.port.onmessage({ data }),
        close() { radio.portClosed = true; }
      };
    }
    disconnect() { radio.nodeDisconnected = true; }
  }
  function block(length = 128, value = 0.25) {
    const pcm = new Float32Array(length).fill(value);
    if (radio.processor) {
      radio.processor.process([length ? [pcm] : []]);
      worklet.currentFrame += length;
    } else {
      const output = new Float32Array(length).fill(1);
      radio.node.onaudioprocess({ inputBuffer: { getChannelData: () => pcm }, outputBuffer: { getChannelData: () => output } });
      assert.ok(output.every(sample => sample === 0));
    }
  }
  const replies = options.replies ?? [];
  const navigator = {
    mediaDevices: {
      async getUserMedia(constraints) {
        radio.constraints.push(constraints);
        await options.permission;
        return stream;
      }
    },
    wakeLock: { request: async () => ({ async release() { radio.released = true; } }) }
  };
  const window = { addEventListener, crypto: require("node:crypto").webcrypto, AudioContext: class {
    constructor() {
      radio.contexts++;
      radio.state = "running";
      return radio;
    }
  }, AudioWorkletNode };
  runInNewContext(phone, {
    window, document, history, location, navigator, AudioWorkletNode, AbortController,
    sessionStorage: options.noStorage ? undefined : sessionStorage, Date: clock,
    performance: { now: () => now },
    setTimeout: schedule, setInterval: (callback, delay) => schedule(callback, delay, true),
    clearTimeout: timer => timers.delete(timer), clearInterval: timer => timers.delete(timer),
    async fetch(path, init) {
      const route = path.split("?")[0];
      assert.equal(init.mode, "same-origin");
      assert.equal(init.referrerPolicy, "same-origin");
      calls.push({ path, route, at: now, ...init });
      if (options.fail === route) throw new Error("network error");
      const status = await options.status?.(route, init) ?? 200;
      const response = options.response?.(route, init) ??
        (route === "/join" || route === "/resume" ? { key } : route === "/poll" ? replies.shift() ?? command("idle") : {});
      return { status, ok: status >= 200 && status < 300, json: async () => response };
    }
  });
  const click = () => elements.action.onclick();
  function enter(value) {
    elements.code.value = value;
    elements.code.oninput();
  }
  function reload(overrides) {
    events.pagehide();
    return simulate({ ...options, storage, url: location.href, start: clock.now(), ...overrides });
  }
  async function connect() {
    await click();
    block();
    await settle();
  }
  return {
    radio, elements, document, calls, location, events, track, worklet, click, connect, block, advance, storage, enter, reload,
    requests: route => calls.filter(call => call.route === route)
  };
}

test("首次配对响应丢失后，同一标签页保留重试凭证，首个应答后清除", async () => {
  const page = simulate({ fail: "/join" });
  await page.connect();
  const first = page.requests("/join")[0].headers["X-Join-Id"];
  assert.match(first, /^[0-9a-f]{64}$/);
  const retry = page.reload({ fail: null });
  await retry.connect();
  assert.equal(retry.requests("/join")[0].headers["X-Join-Id"], first);
  assert.equal(retry.requests("/poll")[0].headers["X-Join-Id"], undefined);
  assert.ok(!retry.storage.get("AudioDSP.phone").includes(first));
  const another = simulate();
  await another.connect();
  assert.notEqual(another.requests("/join")[0].headers["X-Join-Id"], first);
});

test("页面只引用根路径脚本，未点击不会申请权限或发请求", () => {
  assert.deepEqual(html.match(/<script[^>]*>[\s\S]*?<\/script>/g), ['<script defer src="/phone.js"></script>']);
  assert.deepEqual(html.match(/<meta name="referrer"[^>]*>/g), ['<meta name="referrer" content="same-origin">']);
  assert.doesNotMatch(html, /\son\w+=|https?:\/\/|@import/i);
  const page = simulate();
  assert.equal(page.location.hash, "");
  assert.equal(page.elements.action.disabled, false);
  assert.equal(page.radio.contexts, 0);
  assert.deepEqual(page.radio.constraints, []);
  assert.deepEqual(page.calls, []);
  for (const url of [`http://example.invalid/#${token}`, "https://example.invalid/", `https://example.invalid/#${token}0`, `https://example.invalid/#${"g".repeat(64)}`]) {
    const invalid = simulate({ url });
    assert.equal(invalid.elements.action.disabled, true);
    assert.equal(invalid.location.hash, "");
    assert.equal(invalid.calls.length, 0);
  }
});

test("首块后才加入，轮换令牌，峰值按轮询周期汇总且待机不传 PCM", async () => {
  const page = simulate();
  await page.click();
  assert.deepEqual(JSON.parse(JSON.stringify(page.radio.constraints)), [{ audio: { channelCount: 1, ...disabled }, video: false }]);
  assert.deepEqual(page.radio.modules, ["/capture.js"]);
  assert.equal(page.radio.config.channelCount, 1);
  assert.equal(page.radio.config.numberOfOutputs, 0);
  page.block(0);
  assert.equal(page.calls.length, 0);
  page.block(128, -0.012);
  await settle();
  page.block(1024, -1.5);
  page.block(1024, 0.2);
  await page.advance(200);
  page.block(1024, 0);
  await page.advance(200);
  assert.deepEqual(page.calls.map(call => call.path), [
    "/join?rate=48000&processing=0", "/poll?peak=0.012000", "/poll?peak=1.000000", "/poll?peak=0.000000"
  ]);
  assert.deepEqual(page.requests("/poll").map(call => call.at), [0, 200, 400]);
  assert.ok(page.radio.messages.every(message => message === "meter"));
  page.events.pagehide();
  assert.equal(page.calls.at(-1).path, "/pause");
  assert.equal(page.calls.at(-1).keepalive, true);
  for (const request of page.calls) {
    assert.equal(request.method, "POST");
    assert.equal(request.mode, "same-origin");
    assert.equal(request.redirect, "error");
    assert.equal(request.headers["X-Pair"], request.route === "/join" ? token : key);
    assert.equal(request.body, undefined);
  }
  assert.equal(page.track.stops, 1);
  assert.equal(page.radio.state, "closed");
  assert.equal(page.radio.released, true);
});

for (const config of [{ rate: 48000 }, { rate: 44100, legacy: true }, { rate: 16000, moduleFailure: true }, { rate: 96000 }]) {
  test(`采集、尾声、单次上传和恢复轮询 ${JSON.stringify(config)}`, async () => {
    const page = simulate({
      ...config,
      replies: [command("record", 7, "第 1 次测量"), command("record", 7), command("finish", 7), command("finish", 7)]
    });
    await page.connect();
    assert.equal(page.elements.title.textContent, "第 1 次测量");
    assert.equal(page.requests("/ready").length, 0);
    if (config.legacy || config.moduleFailure) assert.deepEqual(page.radio.fallback, [1024, 1, 1]);
    page.block(128, -0.5);
    assert.equal(page.calls.at(-1).path, "/ready?id=7");
    await page.advance(200);
    page.block(256, 0.125);
    await page.advance(200);
    const tail = Math.round(config.rate * 0.35);
    page.block(tail - 1, -0.25);
    await page.advance(200);
    assert.equal(page.requests("/audio").length, 0);
    page.block(128, 0.75);
    page.block(128, 0.875);
    await page.advance(600);
    assert.equal(page.requests("/ready").length, 1);
    assert.equal(page.requests("/audio").length, 1);
    const [upload] = page.requests("/audio");
    assert.equal(upload.path, `/audio?id=7&frames=${384 + tail}&rate=${config.rate}`);
    assert.equal(upload.headers["X-Pair"], key);
    assert.equal(upload.headers["Content-Type"], "application/octet-stream");
    const data = new DataView(upload.body);
    assert.equal(data.byteLength, (384 + tail) * 4);
    for (let index = 0; index < 384 + tail; index++) {
      const expected = index < 128 ? -0.5 : index < 384 ? 0.125 : index < 383 + tail ? -0.25 : 0.75;
      assert.equal(data.getFloat32(index * 4, true), expected);
    }
    assert.equal(page.calls.at(-1).route, "/poll");
    page.click();
    page.events.pagehide();
    assert.equal(page.requests("/leave").length, 1);
  });
}

for (const config of [{ rate: 48000 }, { rate: 44100, legacy: true }, { rate: 16000 }, { rate: 96000 }]) {
  test(`实时指令触发约 32 ms 单声道小端分块，停止后只发电平 ${JSON.stringify(config)}`, async () => {
    const page = simulate({ ...config, replies: [
      command("idle", 0), command("live", 3, "手机主音源"), command("live", 3), command("idle", 0), command("live", 4)
    ] });
    const frames = Math.round(config.rate * 0.032);
    await page.connect();
    page.block(frames);
    assert.equal(page.requests("/live").length, 0);
    await page.advance(200);
    assert.match(page.elements.title.textContent, /正在传输实时音频.*手机主音源/);
    page.block(frames - 1, -0.25);
    assert.equal(page.requests("/live").length, 0);
    page.block(2, 0.5);
    await page.advance(200);
    page.block(frames - 1, -0.125);
    await page.advance(200);
    assert.equal(page.elements.status.textContent, "已连接");
    page.block(frames);
    assert.equal(page.requests("/live").length, 2);
    await page.advance(200);
    page.block(frames);
    const chunks = page.requests("/live");
    assert.deepEqual(chunks.map(call => call.path), [
      `/live?id=3&seq=0&rate=${config.rate}`, `/live?id=3&seq=1&rate=${config.rate}`, `/live?id=4&seq=0&rate=${config.rate}`
    ]);
    for (const chunk of chunks) {
      assert.equal(chunk.headers["X-Pair"], key);
      assert.equal(chunk.headers["Content-Type"], "application/octet-stream");
      assert.equal(chunk.body.byteLength, frames * 4);
      assert.equal(chunk.keepalive, false);
    }
    const first = new DataView(chunks[0].body);
    const second = new DataView(chunks[1].body);
    assert.equal(first.getFloat32(0, true), -0.25);
    assert.equal(first.getFloat32((frames - 1) * 4, true), 0.5);
    assert.equal(second.getFloat32(0, true), 0.5);
    assert.equal(second.getFloat32(4, true), -0.125);
    assert.equal(page.requests("/ready").length + page.requests("/audio").length, 0);
  });
}

test("实时请求仅一个在途，积压时只保留最新块并跳号，延迟 409 不影响后续测量", async () => {
  const first = Promise.withResolvers();
  const last = Promise.withResolvers();
  let sends = 0;
  const page = simulate({
    replies: [command("live", 1), command("record", 2, "重新测量")],
    status: route => route === "/live" ? (++sends === 1 ? first.promise : last.promise) : 200
  });
  await page.connect();
  for (let index = 0; index < 12; index++) page.block(1536, index / 16);
  assert.equal(page.requests("/live").length, 1);
  first.resolve(200);
  await settle();
  const chunks = page.requests("/live");
  assert.equal(chunks.length, 2);
  assert.equal(chunks[1].path, "/live?id=1&seq=11&rate=48000");
  assert.equal(new DataView(chunks[1].body).getFloat32(0, true), 11 / 16);
  page.block(1536);
  await page.advance(200);
  assert.equal(chunks[1].signal.aborted, true);
  last.resolve(409);
  await settle();
  assert.equal(page.elements.title.textContent, "重新测量");
  page.block();
  assert.equal(page.calls.at(-1).path, "/ready?id=2");
  assert.equal(page.requests("/live").length, 2);
  assert.equal(page.track.stops, 0);
});

test("首块网络失败继续发送下一序号，轮询断流后等待同一实时指令再续传", async () => {
  let sends = 0;
  let polls = 0;
  const page = simulate({
    replies: [command("live", 1), command("live", 1)],
    status: route => {
      if (route === "/live" && ++sends === 1) throw new Error("lost first block");
      if (route === "/poll" && ++polls === 2) throw new Error("offline");
    }
  });
  await page.connect();
  page.block(1536);
  await settle();
  page.block(1536);
  await page.advance(200);
  page.block(1536);
  assert.equal(page.requests("/live").length, 2);
  await page.advance(300);
  page.block(1536);
  assert.deepEqual(page.requests("/live").map(call => call.path),
    [0, 1, 2].map(seq => `/live?id=1&seq=${seq}&rate=48000`));
  page.document.hidden = true;
  page.events.visibilitychange();
  assert.equal(page.requests("/live").at(-1).signal.aborted, true);
  assert.equal(page.calls.at(-1).route, "/pause");
  assert.equal(page.track.stops, 1);
});

test("非法实时指令不启动音频传输", async () => {
  for (const id of [0, -2, 1.5, "1"]) {
    const page = simulate({ replies: [command("live", id)] });
    await page.connect();
    assert.equal(page.requests("/live").length, 0);
    assert.equal(page.track.stops, 1);
  }
});

test("依实际设置区分仍启用与未知，拒绝越界采样率", async () => {
  for (const [settings, result] of [[{}, 2], [{ autoGainControl: true }, 1], [{ echoCancellation: "remote-only" }, 1]]) {
    const page = simulate({ settings, rate: 44100 });
    await page.connect();
    assert.equal(page.calls[0].path, `/join?rate=44100&processing=${result}`);
    assert.equal(page.elements.noiseSuppression.textContent, "未知");
  }
  for (const rate of [15999, 96001]) {
    const page = simulate({ rate });
    await page.click();
    assert.equal(page.calls.length, 0);
    assert.equal(page.track.stops, 1);
  }
});

test("idle、换号、过期指令和尾声中取消均丢弃旧录音", async () => {
  const page = simulate({ replies: [
    command("record"), command("idle"), command("record"), command("record", 2),
    command("record", 3), command("finish", 3), command("idle", 3), command("finish", 3)
  ] });
  await page.connect();
  for (let step = 0; step < 8; step++) {
    page.block(9600);
    await page.advance(200);
  }
  assert.deepEqual(page.requests("/ready").map(request => request.path), ["/ready?id=1", "/ready?id=2", "/ready?id=3"]);
  assert.equal(page.requests("/audio").length, 0);
  assert.equal(page.track.stops, 0);
});

test("待机帧跳跃不影响首次授权", async () => {
  const page = simulate({ replies: [command("idle")] });
  await page.connect();
  page.worklet.currentFrame += 256;
  page.block();
  page.block(0);
  assert.equal(page.track.stops, 0);
  assert.equal(page.requests("/audio").length, 0);
});

test("Worklet 帧跳跃、消息丢失、空输入和非有限样本立即终止", async () => {
  for (const problem of ["frame", "message", "empty", "NaN"]) {
    const page = simulate({ replies: [command("record")] });
    await page.connect();
    page.block();
    if (problem === "frame") page.worklet.currentFrame += 128;
    if (problem === "message") page.radio.drop = true;
    page.block(problem === "empty" ? 0 : 128, problem === "NaN" ? NaN : 0);
    page.block();
    assert.equal(page.track.stops, 1, problem);
    assert.equal(page.requests("/audio").length, 0);
    assert.equal(page.calls.at(-1).path, "/pause");
  }
});

test("超过 16 秒停止，无截断上传", async () => {
  const page = simulate({ rate: 16000, replies: [command("record")] });
  await page.connect();
  page.block(16000 * 16);
  assert.equal(page.track.stops, 0);
  page.block(1);
  assert.equal(page.track.stops, 1);
  assert.equal(page.requests("/audio").length, 0);
});

test("后台、音频设备和采样中断均释放资源，保留暂停的配对", async () => {
  for (const interrupt of [
    page => page.events.pagehide(),
    page => { page.document.hidden = true; page.events.visibilitychange(); },
    page => page.track.onmute(), page => page.track.onended(), page => page.radio.node.onprocessorerror(),
    page => { page.radio.state = "interrupted"; page.radio.onstatechange(); },
    page => page.advance(1600)
  ]) {
    const page = simulate();
    await page.connect();
    await interrupt(page);
    const count = page.calls.length;
    await page.advance(1000);
    assert.equal(page.calls.length, count);
    assert.equal(page.radio.state, "closed");
    assert.equal(page.track.stops, 1);
    assert.equal(page.calls.at(-1).path, "/pause");
    assert.match(page.elements.hint.textContent, /90 秒/);
    assert.equal(page.elements.action.disabled, false);
  }
});

test("授权或加入尚未完成时离开，回调不得重新连接", async () => {
  const permission = Promise.withResolvers();
  const pending = simulate({ permission: permission.promise });
  const start = pending.click();
  pending.events.pagehide();
  permission.resolve();
  await start;
  assert.equal(pending.track.stops, 1);
  assert.equal(pending.calls.length, 0);
  const joined = Promise.withResolvers();
  const page = simulate({ response: route => route === "/join" ? joined.promise : undefined });
  await page.connect();
  page.click();
  joined.resolve({ key });
  await settle();
  assert.deepEqual(page.calls.map(call => call.route), ["/join", "/leave"]);
  assert.equal(page.calls.at(-1).headers["X-Pair"], key);
});

test("加入、ACK 和上传网络失败后可重试，不重复提交录音或误报过期", async () => {
  for (const fail of ["/join", "/ready", "/audio"]) {
    const page = simulate({ fail, replies: [command("record"), command("finish")] });
    await page.connect();
    if (fail === "/ready" || fail === "/audio") page.block();
    await page.advance(200);
    if (fail === "/audio") page.block(17000);
    await page.advance(400);
    assert.equal(page.requests(fail).length, 1);
    assert.equal(page.track.stops, 1);
    assert.match(page.elements.hint.textContent, /网络/);
    assert.doesNotMatch(page.elements.title.textContent, /过期|失效/);
    assert.equal(page.elements.action.disabled, false);
  }
});

test("无效指令和无输入超时均中止采集", async () => {
  const malformed = simulate({ replies: [command("record", "bad")] });
  await malformed.connect();
  assert.equal(malformed.track.stops, 1);
  const stalled = simulate();
  await stalled.click();
  await stalled.advance(6100);
  assert.equal(stalled.track.stops, 1);
  assert.equal(stalled.calls.length, 0);
});

test("系统仍在静音时不加入，接收到有效静音样本后可加入", async () => {
  const page = simulate();
  page.track.muted = true;
  await page.click();
  page.block(1024, 0);
  assert.equal(page.calls.length, 0);
  page.track.muted = false;
  page.block(1024, 0);
  await settle();
  assert.equal(page.requests("/join").length, 1);
  assert.equal(page.calls.at(-1).path, "/poll?peak=0.000000");
  const empty = simulate({ legacy: true });
  await empty.click();
  empty.block(0);
  assert.equal(empty.track.stops, 1);
  assert.equal(empty.calls.length, 0);
});

test("两种路径在采集期间按停止均立即断开，迟到的音频与 ACK 不触发后续操作", async () => {
  for (const legacy of [false, true]) {
    const ready = Promise.withResolvers();
    const page = simulate({
      legacy, replies: [command("record")],
      response: route => route === "/ready" ? ready.promise : undefined
    });
    await page.connect();
    page.block();
    assert.equal(page.calls.at(-1).route, "/ready");
    page.click();
    assert.equal(page.track.stops, 1);
    assert.equal(page.radio.sourceDisconnected, true);
    assert.equal(page.radio.nodeDisconnected, true);
    if (!legacy) assert.equal(page.radio.portClosed, true);
    assert.equal(page.radio.state, "closed");
    assert.equal(page.radio.released, true);
    assert.equal(page.elements.action.disabled, true);
    assert.equal(page.requests("/ready")[0].signal.aborted, true);
    page.block();
    ready.resolve({});
    await page.advance(6000);
    assert.deepEqual(page.calls.map(call => call.route), ["/join", "/poll", "/ready", "/leave"]);
  }
});

test("延迟的 ready 与 audio 应答期间不重复上传，离开页面可中断上传", async () => {
  for (const stopEarly of [true, false]) {
    const ready = Promise.withResolvers();
    const audio = Promise.withResolvers();
    const page = simulate({
      replies: [command("record"), command("finish")],
      response: route => ({ "/ready": ready.promise, "/audio": audio.promise })[route]
    });
    await page.connect();
    page.block();
    await page.advance(200);
    page.block(16800);
    await page.advance(400);
    assert.equal(page.requests("/audio").length, 0);
    ready.resolve({});
    await page.advance(200);
    assert.equal(page.calls.at(-1).route, "/audio");
    page.block(1024);
    await page.advance(600);
    assert.equal(page.requests("/poll").length, 2);
    assert.equal(page.requests("/audio").length, 1);
    if (stopEarly) {
      page.events.pagehide();
      assert.equal(page.requests("/audio")[0].signal.aborted, true);
      assert.equal(page.calls.at(-1).keepalive, true);
    }
    audio.resolve({});
    await page.advance(200);
    assert.equal(page.calls.at(-1).route, stopEarly ? "/pause" : "/poll");
    assert.equal(page.requests("/audio").length, 1);
  }
});

test("慢轮询不并发，超时后中止旧轮询并重试", async () => {
  const page = simulate({
    response: (route, init) => route === "/poll" ? new Promise((resolve, reject) => {
      init.signal.addEventListener("abort", () => reject(new Error("aborted")));
    }) : undefined
  });
  await page.connect();
  for (let step = 0; step < 5; step++) {
    page.block(48000);
    await page.advance(1000);
  }
  assert.equal(page.requests("/poll").length, 2);
  assert.equal(page.requests("/poll")[0].signal.aborted, true);
  assert.equal(page.track.stops, 0);
  page.click();
  assert.equal(page.requests("/poll")[1].signal.aborted, true);
  assert.equal(page.calls.at(-1).route, "/leave");
});

test("片段缺失或损坏时手输 8 位码，保留前导零，刷新后仍可授权", async () => {
  for (const url of ["https://computer.invalid/", "https://computer.invalid/#broken"]) {
    const page = simulate({ url });
    assert.equal(page.elements.pairing.hidden, false);
    page.enter("123a456");
    assert.equal(page.elements.action.disabled, true);
    await page.click();
    assert.equal(page.radio.contexts, 0);
    page.enter("00123456");
    assert.equal(page.elements.action.disabled, false);
    const restored = page.reload();
    assert.equal(restored.elements.code.value, "00123456");
    assert.equal(restored.calls.length, 0);
    await restored.connect();
    assert.equal(restored.requests("/join")[0].headers["X-Pair"], "00123456");
    assert.equal(restored.elements.code.value, "");
    assert.equal(restored.elements.pairing.hidden, true);
    assert.ok(restored.calls.every(call => !call.path.includes("00123456")));
    assert.ok([...restored.storage.values()].every(value => !value.includes("00123456")));
  }
});

test("拒绝权限、网络错误和刷新不丢首次令牌，成功后只保存会话密钥", async () => {
  const permission = Promise.withResolvers();
  const page = simulate({ permission: permission.promise });
  const attempt = page.click();
  permission.reject(Object.assign(new Error(), { name: "NotAllowedError" }));
  await attempt;
  assert.match(page.elements.title.textContent, /未获授权/);
  assert.match(page.elements.hint.textContent, /权限/);
  assert.equal(page.calls.length, 0);
  const offline = page.reload({ permission: undefined, fail: "/join" });
  await offline.connect();
  assert.equal(offline.calls[0].headers["X-Pair"], token);
  assert.match(offline.elements.hint.textContent, /网络/);
  const retry = offline.reload({ fail: undefined });
  await retry.connect();
  assert.equal(retry.calls[0].headers["X-Pair"], token);
  const [saved] = retry.storage.values();
  assert.ok(saved.includes(key) && !saved.includes(token));
  const blocked = simulate({ noStorage: true });
  assert.equal(blocked.location.hash, `#${token}`);
  await blocked.connect();
  assert.equal(blocked.location.hash, "");
});

test("首次配对与暂停倒计时不会因刷新、重试或重复离开而延长", async () => {
  const first = simulate();
  await first.advance(599999);
  const almost = first.reload();
  assert.equal(almost.elements.action.disabled, false);
  await almost.advance(1);
  assert.equal(almost.storage.size, 0);
  assert.equal(almost.elements.pairing.hidden, false);
  const page = simulate();
  await page.connect();
  page.document.hidden = true;
  page.events.visibilitychange();
  await page.advance(45000);
  const retry = page.reload({ fail: "/resume" });
  assert.equal(page.requests("/pause").length, 1);
  await retry.connect();
  assert.match(retry.elements.hint.textContent, /网络/);
  await retry.advance(44999);
  assert.equal(retry.elements.action.disabled, false);
  const expired = retry.reload();
  await expired.advance(1);
  assert.equal(expired.storage.size, 0);
  assert.match(expired.elements.title.textContent, /90 秒/);
  assert.equal(expired.elements.action.disabled, true);
  assert.equal(expired.elements.pairing.hidden, false);
});

test("刷新重新授权使用同一个会话密钥和最新采样参数，停止后永久清除", async () => {
  const page = simulate();
  await page.connect();
  const resumed = page.reload({ rate: 44100, settings: {} });
  assert.equal(page.requests("/pause").length, 1);
  assert.equal(page.requests("/leave").length, 0);
  assert.equal(resumed.radio.contexts, 0);
  assert.equal(resumed.calls.length, 0);
  await resumed.connect();
  assert.equal(resumed.calls[0].path, "/resume?rate=44100&processing=2");
  assert.equal(resumed.calls[0].headers["X-Pair"], key);
  assert.equal(resumed.calls[1].route, "/poll");
  resumed.click();
  assert.equal(resumed.storage.size, 0);
  assert.equal(resumed.calls.at(-1).route, "/leave");
  assert.equal(resumed.calls.at(-1).headers["X-Pair"], key);
  assert.equal(resumed.reload().elements.pairing.hidden, false);
  assert.equal(resumed.requests("/pause").length, 0);
});

test("同页后台重连屏蔽旧的权限、采样和轮询回调，暂停时也能永久断开", async () => {
  const oldPoll = Promise.withResolvers();
  let count = 0;
  const page = simulate({ response: route => route === "/poll" && !count++ ? oldPoll.promise : undefined });
  await page.connect();
  const oldMute = page.track.onmute;
  const oldMessage = page.radio.node.port.onmessage;
  page.document.hidden = true;
  page.events.visibilitychange();
  page.document.hidden = false;
  page.events.visibilitychange();
  await page.connect();
  oldMute();
  oldMessage({ data: { gap: true } });
  oldPoll.resolve(command("record", 5));
  await settle();
  page.block();
  assert.equal(page.requests("/ready").length, 0);
  assert.equal(page.requests("/resume").length, 1);
  assert.equal(page.track.stops, 1);
  page.events.pagehide();
  assert.equal(page.elements.disconnect.hidden, false);
  page.elements.disconnect.onclick();
  assert.equal(page.requests("/leave").length, 1);
  assert.equal(page.storage.size, 0);
});

test("加入过程中切到后台，迟到密钥只用于暂停和后续手动恢复", async () => {
  const joining = Promise.withResolvers();
  const page = simulate({ response: route => route === "/join" ? joining.promise : undefined });
  await page.connect();
  page.events.pagehide();
  joining.resolve({ key });
  await settle();
  assert.deepEqual(page.calls.map(call => call.route), ["/join", "/pause"]);
  assert.equal(page.track.stops, 1);
  await page.connect();
  assert.equal(page.requests("/resume")[0].headers["X-Pair"], key);
  assert.equal(page.requests("/poll").length, 1);
});

test("错误配对码、限流和会话失效的指引各自明确", async () => {
  let status = 403;
  const page = simulate({ url: "https://computer.invalid/", status: route => route === "/join" ? status : 200 });
  page.enter("12345678");
  await page.connect();
  assert.match(page.elements.title.textContent, /核对配对码/);
  assert.equal(page.elements.pairing.hidden, false);
  page.enter("00012345");
  status = 429;
  await page.connect();
  assert.match(page.elements.title.textContent, /过于频繁/);
  status = 200;
  await page.connect();
  const stale = page.reload({ status: route => route === "/resume" ? 403 : 200 });
  await stale.connect();
  assert.match(stale.elements.title.textContent, /已失效/);
  assert.equal(stale.elements.pairing.hidden, false);
  assert.equal(stale.storage.size, 0);
  assert.equal(stale.requests("/poll").length, 0);
});

test("短暂轮询失败自动恢复，断流轮次的重复指令不能触发 ACK 或上传", async () => {
  let polls = 0;
  const page = simulate({
    status: route => {
      if (route === "/poll" && ++polls === 2) throw new Error("offline");
    },
    replies: [command("record", 5), command("record", 5), command("finish", 5), command("record", 6)]
  });
  await page.connect();
  page.block();
  await page.advance(200);
  assert.match(page.elements.status.textContent, /重试/);
  await page.advance(300);
  page.block(4096);
  await page.advance(200);
  page.block(20000);
  await page.advance(200);
  page.block();
  assert.deepEqual(page.requests("/ready").map(call => call.path), ["/ready?id=5", "/ready?id=6"]);
  assert.equal(page.requests("/audio").length, 0);
  assert.equal(page.track.stops, 0);
  assert.equal(page.requests("/join").length, 1);
});

test("持续轮询失败有退避上限，释放麦克风并允许手动重连", async () => {
  const page = simulate({ fail: "/poll" });
  await page.connect();
  for (let step = 0; step < 6; step++) {
    page.block(48000);
    await page.advance(1000);
  }
  assert.deepEqual(page.requests("/poll").map(call => call.at), [0, 300, 900, 2100, 4100]);
  assert.equal(page.track.stops, 1);
  assert.equal(page.calls.at(-1).route, "/pause");
  assert.match(page.elements.hint.textContent, /网络/);
  assert.equal(page.elements.action.disabled, false);
});
