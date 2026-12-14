'use strict';
/* 서버 통신: 로그인 세션, API 호출, 이미지 받기, 시간 변환, 실시간(WebSocket + 조회 대체). 설계서 4.3~4.5 */
(function (g) {
  var SESSION_KEY = 'gear_admin_session';

  function safeGet(k) { try { return localStorage.getItem(k); } catch (e) { return null; } }
  function safeSet(k, v) { try { if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v); } catch (e) {} }

  /* ---------- 시간: 서버는 UTC 'YYYY-MM-DD HH:MM:SS' ---------- */
  function p2(n) { return (n < 10 ? '0' : '') + n; }
  var T = {
    utc: function (text) { return text ? new Date(String(text).replace(' ', 'T') + 'Z') : null; },
    hms: function (d) { return d ? p2(d.getHours()) + ':' + p2(d.getMinutes()) + ':' + p2(d.getSeconds()) : '-'; },
    md: function (d) { return d ? p2(d.getMonth() + 1) + '-' + p2(d.getDate()) : '-'; },
    // 오늘이면 시각만, 아니면 월-일 시:분
    short: function (d) {
      if (!d) return '-';
      var n = new Date();
      if (d.toDateString() === n.toDateString()) return T.hms(d);
      return T.md(d) + ' ' + p2(d.getHours()) + ':' + p2(d.getMinutes());
    },
    full: function (d) { return d ? d.getFullYear() + '-' + T.md(d) + ' ' + T.hms(d) : '-'; },
    // 오늘 00:00 (이 휴대폰의 시간대 포함) — 서버는 시간대 없는 날짜를 거부한다
    dayStartIso: function () {
      var d = new Date(); d.setHours(0, 0, 0, 0);
      var off = -d.getTimezoneOffset(), sign = off >= 0 ? '+' : '-'; off = Math.abs(off);
      return d.getFullYear() + '-' + p2(d.getMonth() + 1) + '-' + p2(d.getDate()) + 'T00:00:00' + sign + p2(Math.floor(off / 60)) + ':' + p2(off % 60);
    }
  };

  /* ---------- 표시 문구 (서버 값 -> 한국어) ---------- */
  var L = {
    result: { OK: ['ok', '정상'], NG: ['ng', '불량'], FAILED: ['fail', '실패'], PENDING: ['pend', '검사 중'] },
    item: { NG: ['ng', '불량'], OK: ['ok', '정상'], FAILED: ['fail', '실패'], NOT_APPLICABLE: ['gray', '해당 없음'], PENDING: ['pend', '대기'] },
    severity: { INFO: ['info', '정보'], WARNING: ['pend', '주의'], ERROR: ['ng', '오류'], CRITICAL: ['crit', '치명'] },
    defect: { HOLE_SIZE_OUT_OF_RANGE: '구멍 치수 범위 이탈', HOLE_MISSING: '구멍 누락', UNEXPECTED_HOLE: '비규격 구멍',
      TOOTH_COUNT_MISMATCH: '치형 개수 불일치', THICKNESS_OUT_OF_RANGE: '두께 범위 이탈', FOREIGN_OBJECT: '이물질' },
    stage: ['투입', 'QR 인식', '검사', '분류', '적재', '운반', '통신']
  };

  /* ---------- API ---------- */
  function ApiError(status, detail) { this.status = status; this.message = detail; }
  ApiError.prototype = Object.create(Error.prototype);

  var Api = { session: null, onUnauthorized: function () {}, onNetwork: function () {} };

  Api.loadSession = function () {
    try {
      var s = JSON.parse(safeGet(SESSION_KEY) || 'null');
      if (s && s.token && T.utc(s.expires_at_utc) > new Date()) { Api.session = s; return s; }
    } catch (e) {}
    Api.session = null; return null;
  };
  Api.saveSession = function (s) { Api.session = s; safeSet(SESSION_KEY, s ? JSON.stringify(s) : null); };

  Api.request = function (path, opt) {
    opt = opt || {};
    var headers = { Accept: 'application/json' };
    if (opt.body !== undefined) headers['Content-Type'] = 'application/json';
    if (opt.auth !== false && Api.session) headers.Authorization = 'Bearer ' + Api.session.token;
    var ctrl = new AbortController();
    var timer = setTimeout(function () { ctrl.abort(); }, opt.timeout || 8000);
    return fetch(path, { method: opt.method || 'GET', headers: headers, cache: 'no-store', signal: ctrl.signal,
      body: opt.body === undefined ? undefined : JSON.stringify(opt.body) })
      .then(function (res) {
        clearTimeout(timer); Api.onNetwork(true);
        return res.json().catch(function () { return null; }).then(function (data) {
          if (!res.ok) {
            var detail = data && typeof data.detail === 'string' ? data.detail : 'HTTP ' + res.status;
            if (res.status === 401 && opt.auth !== false) Api.onUnauthorized(detail);
            throw new ApiError(res.status, detail);
          }
          return data;
        });
      }, function () {
        clearTimeout(timer); Api.onNetwork(false);
        throw new ApiError(0, '서버에 연결할 수 없습니다.');
      });
  };
  Api.get = function (path) { return Api.request(path); };
  Api.q = function (obj) { // 값이 있는 항목만 쿼리 문자열로
    var out = [];
    Object.keys(obj).forEach(function (k) { if (obj[k] !== undefined && obj[k] !== null && obj[k] !== '') out.push(encodeURIComponent(k) + '=' + encodeURIComponent(obj[k])); });
    return out.length ? '?' + out.join('&') : '';
  };

  Api.login = function (username, password) {
    return Api.request('/auth/login', { method: 'POST', body: { username: username, password: password }, auth: false })
      .then(function (r) {
        var s = { token: r.access_token, user_id: r.user_id, role: r.role, expires_at_utc: r.expires_at_utc, username: username };
        Api.saveSession(s); return s;
      });
  };
  Api.logout = function () {
    var done = function () { Api.saveSession(null); };
    if (!Api.session) return Promise.resolve();
    return Api.request('/auth/logout', { method: 'POST' }).then(done, done);
  };

  // 이미지는 로그인이 필요해 <img src>로 바로 못 쓴다: 토큰을 붙여 받은 뒤 blob 주소로 표시
  var blobs = {};
  Api.blobUrl = function (path) {
    if (blobs[path]) return Promise.resolve(blobs[path]);
    return fetch(path, { headers: { Authorization: 'Bearer ' + (Api.session ? Api.session.token : '') }, cache: 'no-store' })
      .then(function (res) { if (!res.ok) throw new ApiError(res.status, '이미지를 불러오지 못했습니다.'); return res.blob(); })
      .then(function (b) { blobs[path] = URL.createObjectURL(b); return blobs[path]; });
  };

  /* ---------- 실시간: WebSocket /ws/notifications, 안 되면 /server-events 5초 조회 ---------- */
  var RT = { state: 'idle', cursor: 0, ws: null, poll: null, retry: null, onEvents: null, onState: null, run: 0 };
  function setState(s) { if (RT.state !== s) { RT.state = s; if (RT.onState) RT.onState(s); } }
  function deliver(items) { if (items && items.length && RT.onEvents) RT.onEvents(items); }

  function findLatest(guard) { // 접속 시점의 마지막 순번을 찾아, 지난 이벤트를 다시 받지 않게 한다
    return Api.get('/server-events' + Api.q({ after: RT.cursor, limit: 1000 })).then(function (r) {
      RT.cursor = r.next_cursor;
      if (r.items.length >= 1000 && guard > 0) return findLatest(guard - 1);
    });
  }
  function pollOnce(run) {
    return Api.get('/server-events' + Api.q({ after: RT.cursor, limit: 200 })).then(function (r) {
      if (run !== RT.run) return;
      if (RT.state !== 'live') setState('polling');
      RT.cursor = r.next_cursor; deliver(r.items);
    }, function (e) { if (run === RT.run && e.status === 0) setState('offline'); });
  }
  function startPolling(run) {
    if (RT.poll) return;
    pollOnce(run);
    RT.poll = setInterval(function () { if (!document.hidden) pollOnce(run); }, 5000);
  }
  function stopPolling() { if (RT.poll) { clearInterval(RT.poll); RT.poll = null; } }
  function connect(run) {
    if (run !== RT.run || RT.ws || !Api.session) return;
    var ws;
    try { ws = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws/notifications'); }
    catch (e) { startPolling(run); RT.retry = setTimeout(function () { connect(run); }, 10000); return; }
    RT.ws = ws; var first = true;
    ws.onopen = function () { ws.send(JSON.stringify({ after: RT.cursor, access_token: Api.session.token })); };
    ws.onmessage = function (m) {
      var d; try { d = JSON.parse(m.data); } catch (e) { return; }
      if (d.type !== 'events') return;
      if (first) { first = false; stopPolling(); setState('live'); }
      RT.cursor = d.next_cursor; deliver(d.items);
    };
    ws.onclose = function (ev) {
      if (RT.ws === ws) RT.ws = null;
      if (run !== RT.run) return;
      if (ev.code === 1008) { Api.onUnauthorized(ev.reason || '세션이 만료되었습니다.'); return; }
      if (RT.state === 'live' || RT.state === 'connecting') setState('polling');
      startPolling(run);
      RT.retry = setTimeout(function () { connect(run); }, 10000);
    };
  }
  RT.start = function (onEvents, onState) {
    RT.stop(); RT.run += 1; var run = RT.run;
    RT.onEvents = onEvents; RT.onState = onState; RT.cursor = 0; setState('connecting');
    findLatest(30).then(function () { connect(run); }, function () { startPolling(run); RT.retry = setTimeout(function () { connect(run); }, 10000); });
  };
  RT.stop = function () {
    RT.run += 1; stopPolling();
    if (RT.retry) { clearTimeout(RT.retry); RT.retry = null; }
    if (RT.ws) { var w = RT.ws; RT.ws = null; try { w.close(); } catch (e) {} }
    setState('idle');
  };
  RT.resume = function () { // 화면이 다시 보일 때: 끊겨 있으면 바로 다시 시도
    if (RT.run && Api.session && !RT.ws) { if (RT.retry) clearTimeout(RT.retry); connect(RT.run); }
  };

  g.GX = { Api: Api, ApiError: ApiError, T: T, L: L, RT: RT, store: { get: safeGet, set: safeSet } };
})(window);
