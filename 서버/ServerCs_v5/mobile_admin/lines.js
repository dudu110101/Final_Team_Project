'use strict';
/* 가상 라인(2~4호기): 화면 시연용. 서버에 아무것도 보내지 않고, 이 파일이 가짜 응답을 직접 만들어 준다.
   1호기는 진짜 서버 그대로. 가상 라인 화면은 1호기와 같은 화면 코드를 쓰고 데이터만 다르다. */
(function (g) {
  var GX = g.GX, Api = GX.Api;
  var KEY = 'gear_admin_line';
  var LINES = [
    { id: 'L1', name: '1호기', virtual: false },
    { id: 'L2', name: '2호기', virtual: true, n: 2, seed: 20, ng: 0.06, fail: 0.02, pending: 1, note: '안정 운전' },
    { id: 'L3', name: '3호기', virtual: true, n: 3, seed: 31, ng: 0.17, fail: 0.06, pending: 2, note: '불량 많음 · 외관 PC 끊김' },
    { id: 'L4', name: '4호기', virtual: true, n: 4, seed: 47, ng: 0.10, fail: 0.04, pending: 4, note: 'AGV 고장 · 알림 많음' }
  ];
  var cur = GX.store.get(KEY);
  if (!LINES.some(function (l) { return l.id === cur; })) cur = 'L1';

  var Lines = { list: LINES, current: function () { return LINES.filter(function (l) { return l.id === cur; })[0]; }, isVirtual: function () { return Lines.current().virtual; } };
  Lines.set = function (id) { if (LINES.some(function (l) { return l.id === id; })) { cur = id; GX.store.set(KEY, id); } };
  GX.Lines = Lines;

  /* ---------- 도구 ---------- */
  function rng(seed) { var a = seed >>> 0; return function () { a = (a + 0x6D2B79F5) >>> 0; var t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; }; }
  function p2(n) { return (n < 10 ? '0' : '') + n; }
  function utc(ms) { var d = new Date(ms); return d.getUTCFullYear() + '-' + p2(d.getUTCMonth() + 1) + '-' + p2(d.getUTCDate()) + ' ' + p2(d.getUTCHours()) + ':' + p2(d.getUTCMinutes()) + ':' + p2(d.getUTCSeconds()); }
  var MIN = 60000;
  var cache = {};

  function build(line) {
    var r = rng(line.seed), n = line.n, now = Date.now();
    var pick = function (a) { return a[Math.floor(r() * a.length)]; };
    var D = { line: line, now: now };
    var cam2 = 'CAM2-INSPECTION-V' + n, cam1 = 'CAM1-SUPPLY-V' + n, cam3 = 'CAM3-LOAD-V' + n, agv = 'AGV2-V' + n;

    /* 검사 기록 (최신순) */
    D.ins = [];
    var t = now - 2 * MIN;
    for (var i = 0; i < 80; i++) {
      var pid = 'G' + n + '-' + (6000 - i), qr = (i % 30) + 1, x = r();
      var rec = { source: 'cam2', inspection_id: 'V' + n + 'I' + (6000 - i), product_id: pid, qr_number: qr, qr_status: 'OK', device_id: cam2, photo_count: 2 + Math.floor(r() * 3), inspected_at: utc(t), finished_at: utc(t + 40000) };
      if (i < line.pending) { rec.state = 'PENDING'; rec.finished_at = null; rec.appearance = null; rec.height_status = null; rec.height_mm = null; rec.photo_count = 1; }
      else if (x < line.ng) {
        rec.state = 'NG';
        if (r() < 0.6) { rec.appearance = 'DEFECT'; rec.reason = pick(['치형 개수 불일치', '이물질 검출', '구멍 지름 범위 이탈', '치형 개수 불일치\n이물질 검출']); rec.height_status = 'PASS'; rec.height_mm = +(10 + (r() - 0.5) * 0.08).toFixed(3); }
        else { rec.appearance = 'PASS'; rec.height_status = pick(['THIN', 'THICK']); rec.height_mm = +(rec.height_status === 'THIN' ? 9.7 + r() * 0.1 : 10.3 + r() * 0.1).toFixed(3); rec.reason = '높이 범위 이탈'; }
      } else if (x < line.ng + line.fail) { rec.state = 'FAILED'; rec.appearance = null; rec.height_status = 'FAIL'; rec.height_mm = null; rec.height_note = '측정값 확인 불가'; rec.reason = '측면 카메라 응답 없음'; }
      else { rec.state = 'OK'; rec.appearance = 'PASS'; rec.height_status = 'PASS'; rec.height_mm = +(10 + (r() - 0.5) * 0.08).toFixed(3); }
      rec.teeth_count = 24; rec.diameter_mm = +(8 + (r() - 0.5) * 0.04).toFixed(3); rec.diameter_status = rec.reason === '구멍 지름 범위 이탈' ? 'DEFECT' : 'PASS';
      rec.contamination_status = (rec.reason || '').indexOf('이물질') >= 0 ? 'CANDIDATE' : 'CLEAR';
      D.ins.push(rec); t -= (4 + Math.floor(r() * 5)) * MIN;
    }

    /* 작업 (공급부·적재부) */
    D.jobs = []; var ids = 0;
    ['CAM1_SUPPLY', 'CAM3_LOAD'].forEach(function (st) {
      var tj = now - 3 * MIN;
      for (var k = 0; k < 26; k++) {
        var seq = 26 - k, y = r(), cam = st === 'CAM3_LOAD';
        var j = { job_id: 'v' + n + (cam ? '-cam3-' : '-cam1-') + seq, station: st, seq_no: seq, mode: cam ? (r() < 0.9 ? 'CONTINUOUS' : 'SINGLE') : 'CONTINUOUS', device_id: cam ? cam3 : cam1, source: 'LIVE', session_id: 'S-V' + n + '-' + st.slice(0, 4),
          started_at: utc(tj), updated_at: utc(tj + 30000), stale: false, retry_count: 0, status: 'COMPLETED', final_result: cam ? 'SUCCESS' : 'COMPLETED', duration_ms: Math.round((cam ? 21000 : 9000) + r() * 7000) };
        j.finished_at = utc(tj + j.duration_ms);
        if (cam) { j.slot_number = (seq % 30) + 1; j.pallet_id = 'PAL-V' + n + '-1'; j.pick_attempts = 1; j.place_confirmed = true; j.last_phase = 'PLACE_CHECK'; }
        var bad = y < (cam ? line.ng * 0.9 : line.ng * 0.4);
        if (k === 0 && line.pending > 1) { j.status = 'RUNNING'; j.final_result = null; j.finished_at = null; j.duration_ms = null; j.last_phase = cam ? 'PLACE' : null; }
        else if (bad) {
          var which = pick(['FAILED', 'STOPPED', 'ERROR']); j.status = which; j.final_result = cam ? (which === 'FAILED' ? 'PICK_FAILED' : which === 'STOPPED' ? 'CANCELLED' : 'FAILED') : 'FAILED';
          j.failure_reason = which === 'FAILED' ? '집기 확인 실패' : which === 'STOPPED' ? '운영자 정지' : '아두이노 통신 끊김'; j.abort_cause = which === 'STOPPED' ? 'EMERGENCY_STOP' : which === 'ERROR' ? 'WATCHDOG' : null; j.place_confirmed = false;
        } else if (cam && y > 0.7) { j.retry_count = 1 + Math.floor(r() * 2); j.pick_attempts = j.retry_count + 1; j.duration_ms += 6000 * j.retry_count; }
        if (n === 3 && cam && seq === 14) { j.warning = '순번 13번 기록이 빠져 있습니다.'; j.missing_seq = [13]; }
        D.jobs.push(j); tj -= (3 + Math.floor(r() * 4)) * MIN;
      }
    });
    D.jobs.sort(function (a, b) { return a.started_at < b.started_at ? 1 : -1; });

    /* 설비 */
    var seen = function (m) { return utc(now - m * 1000); };
    D.devices = [
      { device_id: cam1, name: '공급부 PC ' + n + '호기', connection_status: 'ONLINE', operating_status: 'RUNNING', last_seen_at: seen(8), recovery_state: 'Connected',
        status_detail_json: JSON.stringify({ pi_connected: true, arduino_responding: true, camera_live: true, motor_mode: 'IDLE', cylinder_state: 'IDLE', inlet_detected: true }) },
      { device_id: cam2, name: '외관·높이 검사 PC ' + n + '호기', connection_status: 'ONLINE', operating_status: 'RUNNING', last_seen_at: seen(15), recovery_state: 'Connected' },
      { device_id: cam3, name: '적재 로봇팔 ' + n + '호기', connection_status: 'ONLINE', operating_status: 'RUNNING', last_seen_at: seen(20), recovery_state: 'Connected' },
      { device_id: agv, name: 'AGV 2 (' + n + '호기)', connection_status: 'ONLINE', operating_status: 'IDLE', last_seen_at: seen(5), recovery_state: 'Connected' }
    ];
    if (n === 3) { Object.assign(D.devices[1], { connection_status: 'OFFLINE', operating_status: 'STOPPED', last_seen_at: seen(1260), recovery_state: 'Reconnecting', retry_count: 4, last_error: 'DEVICE_DISCONNECTED' }); }
    if (n === 4) {
      Object.assign(D.devices[3], { connection_status: 'ONLINE', operating_status: 'FAULT', recovery_state: 'Faulted', last_error: 'ESTOP' });
      Object.assign(D.devices[0], { operating_status: 'STOPPED', status_detail_json: JSON.stringify({ pi_connected: true, arduino_responding: false, camera_live: true, motor_mode: 'ERROR', cylinder_state: 'ABORTED', inlet_detected: false }) });
    }

    /* 알림 */
    var er = function (id, sev, minAgo, desc, dev, code, res) { return { error_id: 'V' + n + '-E' + id, severity: sev, occurred_at: utc(now - minAgo * MIN), description: desc, device_id: dev, error_code: code, resolved_at: res ? utc(now - (minAgo - res[0]) * MIN) : null, resolution: res ? res[1] : null }; };
    D.errors = [];
    if (n === 2) D.errors = [er(2, 'WARNING', 300, '적재 로봇팔 통신이 잠시 끊겼다가 복구됨', cam3, 'DEVICE_DISCONNECTED', [4, '케이블 재체결 후 복구 확인']), er(1, 'INFO', 900, '아두이노 재시작', cam1, 'BOOT', [1, '정전 후 자동 복구'])];
    if (n === 3) D.errors = [er(3, 'ERROR', 21, '외관·높이 검사 PC 연결 끊김', cam2, 'DEVICE_DISCONNECTED'), er(2, 'WARNING', 45, '아두이노 통신 끊김', cam1, 'WATCHDOG'), er(1, 'WARNING', 700, '펌웨어 버전 불일치', cam1, 'VERSION', [12, '펌웨어 재설치'])];
    if (n === 4) D.errors = [er(4, 'CRITICAL', 12, 'AGV 긴급 정지', agv, 'ESTOP'), er(3, 'ERROR', 18, '공급부 아두이노 무응답', cam1, 'WATCHDOG'), er(2, 'ERROR', 95, '설비 고장 감지', agv, 'DEVICE_FAULTED'), er(1, 'WARNING', 600, 'USB 연결 실패', cam1, 'SERIAL', [30, 'USB 케이블 교체'])];

    /* 공정 이벤트 (오래된 순) */
    D.events = [];
    var msgs = [['투입', '기어 투입 감지'], ['QR 인식', 'QR ' + 7 + '번 칸 인식'], ['검사', '외관 검사 정상'], ['검사', '높이 검사 정상'], ['분류', '정상품 분류'], ['적재', '적재 완료'], ['운반', 'AGV 분류부로 출발'], ['운반', 'AGV 분류부 도착']];
    for (var e = 0; e < 40; e++) { var mm = msgs[e % msgs.length]; D.events.push({ occurred_at: utc(now - (40 - e) * 90000), received_at: utc(now - (40 - e) * 90000), stage: mm[0], message: mm[1] + ' (' + n + '호기)', source: 'LIVE' }); }

    /* AGV */
    var states = ['COMPLETED', 'COMPLETED', 'COMPLETED', 'STOPPED', 'COMPLETED', 'COMPLETED', 'FAULT', 'COMPLETED'];
    D.agv = []; var ta = now - 6 * MIN;
    for (var a = 0; a < 12; a++) {
      var stt = n === 4 && a === 0 ? 'FAULT' : n === 2 && a === 0 ? 'RUNNING' : (n === 3 ? states[a % 8] : 'COMPLETED');
      var reach = stt === 'COMPLETED' ? 4 : stt === 'RUNNING' ? 2 : 1 + Math.floor(r() * 3);
      var run = { device_id: agv, job_id: 'v' + n + '-agv-' + (12 - a), started_at: utc(ta), status: stt, updated_at: utc(ta + 150000), last_kind: 'completed' };
      for (var s = 1; s <= 4; s++) run['step' + s + '_at'] = s <= reach ? utc(ta + s * 35000) : null;
      D.agv.push(run); ta -= (9 + Math.floor(r() * 6)) * MIN;
    }
    return D;
  }
  function data() { var l = Lines.current(); return cache[l.id] || (cache[l.id] = build(l)); }

  /* ---------- 가짜 사진 (SVG) ---------- */
  function gearSvg(kind, rec) {
    var teeth = '', bad = rec.state === 'NG', side = kind === 'SIDE';
    if (side) return 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 320 200"><rect width="320" height="200" fill="#1E2A3A"/><rect x="40" y="' + (rec.height_status === 'THIN' ? 92 : 78) + '" width="240" height="' + (rec.height_status === 'THIN' ? 20 : rec.height_status === 'THICK' ? 46 : 32) + '" fill="#9AA7B6"/><line x1="20" y1="100" x2="300" y2="100" stroke="#4DB6AC" stroke-dasharray="4 4"/><text x="160" y="170" fill="#fff" font-size="14" text-anchor="middle">높이 ' + (rec.height_mm == null ? '—' : rec.height_mm.toFixed(2)) + ' mm (가상)</text></svg>');
    for (var i = 0; i < 24; i++) teeth += '<rect x="153" y="22" width="14" height="22" fill="#B8C2CE" transform="rotate(' + i * 15 + ' 160 100)"/>';
    return 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 320 200"><rect width="320" height="200" fill="#1E2A3A"/><g>' + teeth + '<circle cx="160" cy="100" r="58" fill="#B8C2CE"/><circle cx="160" cy="100" r="18" fill="#1E2A3A"/></g>' +
      (bad ? '<rect x="196" y="58" width="44" height="40" fill="none" stroke="#FF5252" stroke-width="3"/>' : '') + '<text x="160" y="190" fill="#fff" font-size="12" text-anchor="middle">' + rec.product_id + ' · 가상 사진</text></svg>');
  }

  /* ---------- 가짜 응답 ---------- */
  function qs(path) { var q = path.indexOf('?'), o = {}; if (q >= 0) path.slice(q + 1).split('&').forEach(function (p) { if (p) { var kv = p.split('='); o[decodeURIComponent(kv[0])] = decodeURIComponent((kv[1] || '').replace(/\+/g, ' ')); } }); return { path: q >= 0 ? path.slice(0, q) : path, q: o }; }
  function page(list, q) { var off = +q.offset || 0, lim = +q.limit || 50; return list.slice(off, off + lim); }
  function dayStartMs() { var d = new Date(); d.setHours(0, 0, 0, 0); return d.getTime(); }
  function toMs(text) { return text ? new Date(text.replace(' ', 'T') + 'Z').getTime() : 0; }
  function stat(D, station, list) {
    var mine = list.filter(function (j) { return j.station === station; }), done = mine.filter(function (j) { return j.status === 'COMPLETED'; });
    var cnt = function (s) { return mine.filter(function (j) { return j.status === s; }).length; };
    return { station: station, total: mine.length, avg_duration_ms: done.length ? Math.round(done.reduce(function (a, j) { return a + j.duration_ms; }, 0) / done.length) : null,
      retry_rate: station === 'CAM3_LOAD' && mine.length ? mine.filter(function (j) { return j.retry_count > 0; }).length / mine.length : null, manual_jobs: mine.filter(function (j) { return j.mode === 'SINGLE'; }).length,
      success_rate: mine.length ? done.length / mine.length : null, failed: cnt('FAILED'), stopped: cnt('STOPPED'), error: cnt('ERROR') };
  }
  function jobEvents(j) {
    var t = toMs(j.started_at), cam = j.station === 'CAM3_LOAD', out = [];
    var add = function (dt, type, stage, result, message) { out.push({ occurred_at: utc(t + dt), received_at: utc(t + dt), event_type: type, stage: stage, result: result, message: message, detail: { message: message } }); };
    if (cam) {
      add(0, 'OPERATION_STARTED', '적재', 'STARTED', '작업 시작');
      add(3000, 'PALLET_INSPECTED', '적재', 'OK', '팔레트 확인 · ' + j.slot_number + '번 칸 비어 있음');
      add(7000, 'PICKUP_STARTED', '적재', 'STARTED', '집기 시작');
      for (var k = 0; k < j.retry_count; k++) add(9000 + k * 3000, 'PICKUP_RETRY', '적재', 'RETRY', '집기 재시도 ' + (k + 1) + '회');
      if (j.status === 'FAILED') { add(15000, 'PICKUP_VERIFIED', '적재', 'PICK_FAILED', j.failure_reason); return out; }
      add(12000 + j.retry_count * 3000, 'PICKUP_VERIFIED', '적재', 'CONFIRMED', '집기 확인');
      add(15000 + j.retry_count * 3000, 'PLACEMENT_STARTED', '적재', 'STARTED', j.slot_number + '번 칸에 적재 시작');
      if (j.status === 'RUNNING') return out;
      if (j.status === 'STOPPED' || j.status === 'ERROR') { add(18000, j.status === 'STOPPED' ? 'AUTOMATION_STOPPED' : 'OPERATION_COMPLETED', '적재', j.status, j.failure_reason); return out; }
      add(20000 + j.retry_count * 3000, 'PLACEMENT_VERIFIED', '적재', 'CONFIRMED', '적재 확인');
      add(22000 + j.retry_count * 3000, 'OPERATION_COMPLETED', '적재', 'SUCCESS', '작업 종료');
    } else {
      add(0, 'SUPPLY_SESSION_STARTED', '투입', 'STARTED', '운전 시작');
      if (j.status === 'COMPLETED') add(j.duration_ms, 'SUPPLY_GEAR_DONE', '투입', 'SUCCESS', j.seq_no + '번째 기어 공급 완료');
      else if (j.status !== 'RUNNING') add(5000, 'JOB_ERROR', '투입', 'ERROR', j.failure_reason);
    }
    return out;
  }
  function agvLive(D) {
    var l = D.line.n, ago = 1 + (Date.now() % 2000) / 1000, prog = ((Date.now() / 1000) % 40) / 40;
    var dev = D.devices[3];
    if (l === 4) return [{ device_id: dev.device_id, state: 'fault', position: 'outbound', position_text: '분류부 가는 길 · 정지', action_text: '긴급 정지 상태', online: 1, progress: 0.4, reported_at: utc(Date.now() - 4000) }];
    var steps = ['적재부 출발 위치', '이동 중 (분류부 방향)', '분류부 도착', '파레트 비우는 중', '복귀 중'];
    var i = Math.floor(prog * steps.length);
    return [{ device_id: dev.device_id, state: l === 3 ? 'idle' : 'running', position: 'moving', position_text: l === 3 ? '대기 위치 (홈)' : steps[i], action_text: l === 3 ? '다음 작업 대기' : '자동 운행 중', online: 1, progress: l === 3 ? null : prog, reported_at: utc(Date.now() - ago * 1000) }];
  }

  var ROUTES = [
    [/^\/inspection-records\/summary$/, function (D, q) {
      var from = q.date_from ? new Date(q.date_from).getTime() : 0, l = D.ins.filter(function (x) { return toMs(x.inspected_at) >= from; });
      var c = function (s) { return l.filter(function (x) { return x.state === s; }).length; };
      return { total: l.length, ok: c('OK'), ng: c('NG'), failed: c('FAILED'), pending: c('PENDING') };
    }],
    [/^\/inspection-records$/, function (D, q) {
      var l = D.ins;
      if (q.state) l = l.filter(function (x) { return x.state === q.state; });
      if (q.qr_number) l = l.filter(function (x) { return String(x.qr_number) === q.qr_number; });
      if (q.product_id) l = l.filter(function (x) { return x.product_id.toLowerCase().indexOf(q.product_id.toLowerCase()) >= 0; });
      return { items: page(l, q), total: l.length };
    }],
    [/^\/cam2\/inspections\/[^/]+\/([^/]+)$/, function (D, q, m) {
      var pid = decodeURIComponent(m[1]), x = D.ins.filter(function (r) { return r.product_id === pid; })[0];
      if (!x) throw { status: 404, message: '검사 기록을 찾을 수 없습니다.' };
      var d = Object.assign({}, x, { captured_at: x.inspected_at, side_event_id: x.state === 'PENDING' ? null : 'v-side-' + pid, appearance_reason: x.reason });
      d.images = x.state === 'PENDING' ? [{ kind: 'ORIGINAL', image_id: 'vimg-ORIGINAL-' + pid }] : [{ kind: 'ANNOTATED', image_id: 'vimg-ANNOTATED-' + pid }, { kind: 'ORIGINAL', image_id: 'vimg-ORIGINAL-' + pid }, { kind: 'SIDE', image_id: 'vimg-SIDE-' + pid }];
      return d;
    }],
    [/^\/devices$/, function (D) { return D.devices; }],
    [/^\/errors$/, function (D, q) { var l = D.errors.filter(function (e) { return q.unresolved_only !== 'true' || !e.resolved_at; }); return page(l, { limit: q.limit || 200, offset: q.offset }); }],
    [/^\/pc-events$/, function (D, q) { var after = +q.after || 0, l = D.events.slice(after, after + (+q.limit || 1000)); return { items: l, next_cursor: after + l.length }; }],
    [/^\/work-jobs\/stats$/, function (D, q) {
      var from = dayStartMs(), l = D.jobs.filter(function (j) { return toMs(j.started_at) >= from; }), st = q.station ? [q.station] : ['CAM1_SUPPLY', 'CAM3_LOAD'];
      return { stations: st.map(function (s) { return stat(D, s, l); }), retention_hours: 6 };
    }],
    [/^\/work-jobs$/, function (D, q) {
      var l = D.jobs;
      if (q.station) l = l.filter(function (j) { return j.station === q.station; });
      if (q.problems_only === 'true') l = l.filter(function (j) { return ['FAILED', 'STOPPED', 'ERROR'].indexOf(j.status) >= 0; });
      return page(l, q);
    }],
    [/^\/work-jobs\/([^/]+)$/, function (D, q, m) {
      var id = decodeURIComponent(m[1]), j = D.jobs.filter(function (x) { return x.job_id === id; })[0];
      if (!j) throw { status: 404, message: '작업을 찾을 수 없습니다.' };
      return Object.assign({}, j, { events: jobEvents(j) });
    }],
    [/^\/agv-runs\/summary$/, function (D) {
      var l = D.agv, c = function (s) { return l.filter(function (x) { return x.status === s; }).length; }, r = function (n) { return l.filter(function (x) { return x['step' + n + '_at']; }).length; };
      return { total: l.length, completed: c('COMPLETED'), running: c('RUNNING'), problem: c('STOPPED') + c('FAULT'), s1: r(1), s2: r(2), s3: r(3), s4: r(4) };
    }],
    [/^\/agv-runs$/, function (D, q) { return { items: page(D.agv, { limit: q.limit || 100 }) }; }],
    [/^\/agv-live$/, function (D) { return { items: agvLive(D) }; }]
  ];

  var realRequest = Api.request, realBlob = Api.blobUrl;
  function delay(fn) { return new Promise(function (ok, no) { setTimeout(function () { try { ok(fn()); } catch (e) { no(e); } }, 90); }); }
  Api.request = function (path, opt) {
    if (!Lines.isVirtual()) return realRequest(path, opt);
    opt = opt || {};
    var p = qs(path), method = opt.method || 'GET';
    if (method === 'PATCH') {
      var m = /^\/errors\/([^/]+)\/resolve$/.exec(p.path);
      if (m) return delay(function () {
        var e = data().errors.filter(function (x) { return x.error_id === decodeURIComponent(m[1]); })[0];
        if (e) { e.resolved_at = utc(Date.now()); e.resolution = opt.body && opt.body.resolution; }
        return {};
      });
    }
    if (method !== 'GET') return realRequest(path, opt);
    for (var i = 0; i < ROUTES.length; i++) {
      var mm = ROUTES[i][0].exec(p.path);
      if (mm) return delay(function () { return JSON.parse(JSON.stringify(ROUTES[i][1](data(), p.q, mm))); });
    }
    return realRequest(path, opt);          // 서버 상태·실시간·로그인 등은 진짜 서버에 그대로 묻는다
  };
  Api.blobUrl = function (path) {
    var m = /\/cam2\/images\/vimg-([A-Z]+)-(.+)$/.exec(decodeURIComponent(path));
    if (!m) return realBlob(path);
    var rec = data().ins.filter(function (r) { return r.product_id === m[2]; })[0];
    return rec ? Promise.resolve(gearSvg(m[1], rec)) : Promise.reject({ status: 404, message: '이미지를 불러오지 못했습니다.' });
  };
})(window);
