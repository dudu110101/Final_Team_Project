'use strict';
/* 화면: 각 화면은 load(서버에서 읽기) -> render(HTML 만들기) -> after(그린 뒤 후처리). 설계서 3장 */
(function (g) {
  var GX = g.GX, Api = GX.Api, T = GX.T, L = GX.L;

  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function val(r) { return r.status === 'fulfilled' ? r.value : null; }
  function chip(r) { var c = L.result[r] || ['gray', r]; return '<span class="ch ' + c[0] + '">' + esc(c[1]) + '</span>'; }
  function empty(t, s) { return '<div class="empty"><b>' + t + '</b>' + (s || '') + '</div>'; }
  function num(n) { return n == null ? '—' : Number(n).toLocaleString('ko-KR'); }
  function pct(a, b) { return b > 0 ? (a / b * 100).toFixed(1) + '%' : '—'; }
  function errBox(e) { return '<div class="card">' + empty('불러오지 못했습니다.', esc(e && e.message || '')) + '<a class="btn line sm" data-act="retry">다시 시도</a></div>'; }

  var C = { rules: {}, reasons: {}, devices: {} };            // 가벼운 캐시
  var S = { ins: { key: '', items: [], total: 0 }, alerts: { key: '', items: [], more: false } };
  var Views = {};

  var ITEM_KO = { HOLE_PRESENT: '구멍 유무', HOLE_SIZE: '구멍 치수', TOOTH_COUNT: '치형 개수', FOREIGN_OBJECT: '이물질', THICKNESS: '두께' };
  function koText(t) { // 서버 문구 안의 영문 항목 코드를 한국어로 (예: "TOOTH_COUNT: 센서 응답 없음")
    return String(t == null ? '' : t).replace(/HEARTBEAT_TIMEOUT/g, '신호 없음(하트비트 중단)').replace(/HOLE_PRESENT|HOLE_SIZE|TOOTH_COUNT|FOREIGN_OBJECT|THICKNESS/g, function (m) { return ITEM_KO[m]; });
  }
  function defectText(d) {
    var seen = {}, out = [];
    (d.defects || []).forEach(function (x) { var n = L.defect[x.defect_code] || x.defect_code; if (!seen[n]) { seen[n] = 1; out.push(n); } });
    return out.join(' / ');
  }
  function inspRow(i) {
    var reason = C.reasons[i.inspection_id] || koText(i.failure_reason) || '';
    var sub = reason || (i.final_result === 'OK' ? '이상 없음' : i.final_result === 'PENDING' ? '측정 결과 대기' : '');
    return '<a class="row" href="#/inspect/' + encodeURIComponent(i.inspection_id) + '"><div class="main"><div class="t">' + esc(i.product_id) +
      ' <small>QR ' + esc(i.qr_number) + '번 칸</small></div><div class="s" data-reason="' + esc(i.inspection_id) + '">' + esc(sub) + '</div></div><div class="r">' +
      chip(i.final_result) + '<br>' + esc(T.short(T.utc(i.finished_at || i.started_at))) + '</div></a>';
  }
  // 작업자 PC의 CAM2(외관·높이) 기록과 예전 검사 API 기록을 한 줄 모양으로 보여 준다
  var QR_FAIL = ['NO_QR', 'UNREADABLE', 'UNREGISTERED', 'MIXED'];
  function appearanceOf(r) { return r.appearance === 'DEFECT' || QR_FAIL.indexOf(r.qr_status) >= 0 ? ['ng', '불량'] : r.appearance === 'PASS' ? ['ok', '정상'] : ['gray', '판정 보류']; }
  function heightOf(r) { // 작업자 프로그램·서버 관리자와 같은 기준
    if (!r.finished_at) return ['gray', '대기'];
    var mm = r.height_mm == null ? '' : ' ' + Number(r.height_mm).toFixed(2) + ' mm';
    if (r.height_status === 'FAIL' && r.height_mm == null) return ['gray', '측정값 확인 불가'];
    if (['DEFECT', 'FAIL', 'THIN', 'THICK', 'OUT', 'UNSURE'].indexOf(r.height_status) >= 0) return ['ng', '불량' + mm];
    if (r.height_status === 'PASS' || r.height_status === 'NORMAL') return ['ok', '정상' + mm];
    return ['gray', r.height_note || '미측정'];
  }
  function qrText(r) { return r.qr_number != null ? r.qr_number : r.qr_status ? '미인식' : '—'; }
  function oneLine(t) { return String(t == null ? '' : t).replace(/\r?\n/g, ' / '); }
  function paint(p) { return '<span style="color:var(--' + (p[0] === 'ok' ? 'ok' : p[0] === 'ng' ? 'ng' : 'mut') + ');font-weight:600">' + esc(p[1]) + '</span>'; }
  function recRow(r) {
    if (r.source !== 'cam2') return inspRow({ inspection_id: r.inspection_id, product_id: r.product_id, qr_number: r.qr_number, final_result: r.state, failure_reason: r.reason, started_at: r.inspected_at, finished_at: r.finished_at });
    var high = heightOf(r), reason = oneLine(r.reason) || (r.state === 'PENDING' ? '' : r.state === 'FAILED' ? r.height_note || '판정 보류' : '');
    if (reason === high[1]) reason = '';                        // 높이 칸과 같은 말은 한 번만
    var shown = [high[0], high[1].indexOf('높이 ') === 0 ? high[1].slice(3) : high[1]];
    return '<a class="row" data-product="' + esc(r.product_id) + '" href="#/inspect/cam2/' + encodeURIComponent(r.device_id) + '/' + encodeURIComponent(r.product_id) + '"><div class="main"><div class="t">' + esc(r.display_id || r.product_id) +
      ' <small>QR ' + esc(qrText(r)) + '</small></div><div class="s">외관 ' + paint(appearanceOf(r)) + ' · 높이 ' + paint(shown) + (r.photo_count ? ' · 사진 ' + esc(r.photo_count) : '') + '</div>' +
      (reason ? '<div class="s">' + esc(reason) + '</div>' : '') + '</div><div class="r">' + chip(r.state) + '<br>' + esc(T.short(T.utc(r.inspected_at))) + '</div></a>';
  }
  function legacyOnly(items) { return items.filter(function (r) { return r.source === 'legacy'; }).map(function (r) { return { inspection_id: r.inspection_id, final_result: r.state }; }); }
  function fillReasons(items) { // 불량 행의 사유: 목록 API에는 불량 코드가 없어 상세에서 가져온다 (설계서 5장 5번)
    var todo = items.filter(function (i) { return i.final_result === 'NG' && !C.reasons[i.inspection_id]; }).slice(0, 20), k = 0;
    function worker() {
      if (k >= todo.length) return Promise.resolve();
      var i = todo[k++];
      return Api.get('/inspections/' + encodeURIComponent(i.inspection_id)).then(function (d) {
        C.reasons[i.inspection_id] = defectText(d) || '불량';
        var el = document.querySelector('[data-reason="' + (window.CSS && CSS.escape ? CSS.escape(i.inspection_id) : i.inspection_id) + '"]');
        if (el) el.textContent = C.reasons[i.inspection_id];
      }, function () {}).then(worker);
    }
    return Promise.all([worker(), worker(), worker(), worker()]);
  }
  function latestEvents(n) { // /pc-events 는 오래된 순이라, 끝까지 읽어 마지막 n개만 쓴다
    var after = 0, last = [], guard = 6;
    function page() {
      return Api.get('/pc-events' + Api.q({ after: after, limit: 1000, exclude_event_type: 'STAGE_UPDATE' })).then(function (r) {
        last = last.concat(r.items).slice(-n); after = r.next_cursor;
        if (r.items.length >= 1000 && --guard > 0) return page();
        return last.slice().reverse();
      });
    }
    return page();
  }
  function loadDevices() { return Api.get('/devices').then(function (list) { C.devices = {}; list.forEach(function (d) { C.devices[d.device_id] = d; }); return list; }); }

  /* ===== 로그인 ===== */
  Views.login = {
    title: '', tab: null, noBar: true,
    render: function () {
      return '<form class="login" id="loginForm" novalidate><div class="brand"><span class="mk lg"><b>MOBLE</b><i></i></span><div class="co">모블공업(주)</div><p class="slogan">산업의 앞날을 여는 모블 · MOBLE \'78 신제품</p><h2>라인 관리자</h2><p>기어 검사 라인 · 관리자 전용</p></div>' +
        '<label class="field">아이디<input id="username" name="username" autocomplete="username" autocapitalize="off" spellcheck="false" maxlength="80" value="' + esc(GX.store.get('gear_admin_last_user') || '') + '"></label>' +
        '<label class="field">비밀번호<input id="password" name="password" type="password" autocomplete="current-password" maxlength="128"></label>' +
        '<p class="err" id="loginErr" role="alert" hidden></p><button class="btn navy" id="loginBtn" type="submit">로그인</button>' +
        '<div class="note" style="margin-top:14px">서버 ' + esc(location.host) + ' · <span id="loginHealth">확인 중</span></div></form>';
    },
    after: function () { Api.request('/health', { auth: false }).then(function (h) { var el = document.getElementById('loginHealth'); if (el) el.textContent = h.status === 'ok' ? '연결됨' : '상태 이상'; }, function () { var el = document.getElementById('loginHealth'); if (el) el.textContent = '연결 안 됨'; }); }
  };

  /* ===== 홈 ===== */
  Views.home = {
    title: '기어 검사 1호기', tab: 'home',
    load: function (ctx) {
      var all = ctx.params.sc === 'all';
      var sum = Api.get('/inspection-records/summary' + Api.q({ date_from: all ? undefined : T.dayStartIso() }));
      return Promise.allSettled([sum, loadDevices(), Api.get('/errors' + Api.q({ unresolved_only: 'true', limit: 200 })), Api.get('/inspection-records?limit=4'), latestEvents(5), Api.get('/work-jobs/stats')]).then(function (res) {
        if (!res.some(function (r) { return r.status === 'fulfilled'; })) throw res[0].reason;
        var errors = val(res[2]);
        if (errors) GX.ui.setBadge(errors.length);
        // 작업 통계는 v5 서버에만 있다. 없으면(404) 조용히 감춘다.
        return { all: all, sum: val(res[0]), devices: val(res[1]), errors: errors, ins: val(res[3]), events: val(res[4]), jobs: val(res[5]), at: new Date(), failed: res.slice(0, 5).filter(function (r) { return r.status === 'rejected'; }).length };
      });
    },
    render: function (d) {
      var s = d.sum, h = '';
      h += '<div class="seg"><a href="#/home" class="' + (d.all ? '' : 'on') + '">오늘</a><a href="#/home?sc=all" class="' + (d.all ? 'on' : '') + '">전체 기간</a></div>';
      h += '<div class="card"><h2>검사 현황 <small>' + T.hms(d.at) + ' 갱신</small></h2>';
      if (s) {
        var done = s.ok + s.ng;
        h += '<div class="kpis"><div class="kpi"><span>검사 수량</span><b>' + num(s.total) + '</b></div><div class="kpi"><span style="color:var(--ok)">정상</span><b style="color:var(--ok)">' + num(s.ok) + '</b></div><div class="kpi"><span style="color:var(--ng)">불량</span><b style="color:var(--ng)">' + num(s.ng) + '</b></div></div>' +
          '<div class="bar">' + (done ? '<i style="width:' + (s.ok / done * 100) + '%;background:var(--ok)"></i><i style="flex:1;background:var(--ng)"></i>' : '') + '</div><div style="font-size:12px;color:var(--sub)">정상률 ' + pct(s.ok, done) + ' (정상 + 불량 완료 건 기준)</div>';
        if (!s.total) h += empty('아직 검사 기록이 없습니다.', d.all ? '검사 결과가 저장되면 여기에 표시됩니다.' : '오늘 저장된 검사가 없습니다. "전체 기간"을 확인해 보세요.');
      } else h += empty('현황을 불러오지 못했습니다.');
      h += '</div>';
      var dev = d.devices, online = dev ? dev.filter(function (x) { return x.connection_status === 'ONLINE'; }).length : null;
      var off = dev ? dev.filter(function (x) { return x.connection_status === 'OFFLINE'; }).length : 0;
      h += '<div class="tiles">' +
        '<a class="tile" href="#/devices"><div><span>설비 온라인</span><br><b style="color:' + (off ? 'var(--warn)' : 'var(--txt)') + '">' + (dev ? (dev.length ? online + ' / ' + dev.length : '—') : '—') + '</b></div>' + (off ? '<span class="ch pend">' + off + ' 끊김</span>' : '') + '</a>' +
        '<a class="tile" href="#/alerts"><div><span>미해결 오류</span><br><b style="color:' + (d.errors && d.errors.length ? 'var(--ng)' : 'var(--txt)') + '">' + (d.errors ? d.errors.length : '—') + '</b></div></a>' +
        '<a class="tile" href="#/inspect?f=PENDING"><div><span>검사 중</span><br><b style="color:var(--warn)">' + (s ? num(s.pending) : '—') + '</b></div></a>' +
        '<div class="tile"><div><span>검사 실패</span><br><b style="color:var(--fail)">' + (s ? num(s.failed) : '—') + '</b></div></div></div>';
      if (d.jobs) h += '<div class="card flush"><h2 style="padding:11px 14px 0">오늘 작업 현황 <a href="#/jobs" style="font-size:11.5px;font-weight:400;color:var(--blue)">작업 로그 ›</a></h2>' +
        (d.jobs.stations.some(function (s) { return s.total; }) ? statsRows(d.jobs) : empty('오늘 작업 기록이 없습니다.', '작업자 PC가 기록을 보내면 표시됩니다.')) + '</div>';
      h += '<div class="card"><h2>최근 공정 이벤트 <small>PC 기록</small></h2>';
      if (!d.events) h += empty('불러오지 못했습니다.');
      else if (!d.events.length) h += empty('아직 공정 기록이 없습니다.', '공정 이벤트가 들어오면 여기에 표시됩니다.');
      else h += d.events.map(function (e) { return '<div class="row"><div class="r" style="width:58px;text-align:left">' + esc(T.hms(T.utc(e.occurred_at || e.received_at))) + '</div><span class="ch gray">' + esc(e.stage) + '</span><div class="main"><div class="s" style="margin:0;color:var(--txt);white-space:normal">' + esc(msgOf(e)) + (e.source === 'TEST' ? ' <small style="color:var(--mut)">(TEST)</small>' : '') + '</div></div></div>'; }).join('');
      h += '</div><div class="card"><h2>최근 검사 <a href="#/inspect" style="font-size:11.5px;font-weight:400;color:var(--blue)">전체 보기 ›</a></h2>';
      if (!d.ins) h += empty('불러오지 못했습니다.');
      else if (!d.ins.items.length) h += empty('아직 검사 기록이 없습니다.', '검사 결과가 저장되면 여기에 표시됩니다.');
      else h += d.ins.items.map(recRow).join('');
      h += '</div>';
      if (d.failed) h += '<div class="note">일부 항목을 불러오지 못했습니다 (' + d.failed + '건)</div>';
      return h;
    },
    after: function (d) { if (d.ins) fillReasons(legacyOnly(d.ins.items)); }
  };

  /* ===== 검사 이력 ===== */
  Views.inspect = {
    title: '검사 이력', tab: 'inspect',
    query: function (ctx, limit, offset) {
      var q = (ctx.params.q || '').trim(), f = ctx.params.f || 'ALL', o = { limit: limit, offset: offset };
      if (f === 'FAILED') f = 'ALL'; // 실패 탭은 없앴다(예전 주소로 들어와도 전체로 본다)
      if (f !== 'ALL') o.state = f;
      if (/^\d{1,3}$/.test(q)) o.qr_number = q; else if (q) o.product_id = q;
      return '/inspection-records' + Api.q(o);
    },
    load: function (ctx) {
      var key = (ctx.params.f || 'ALL') + '|' + (ctx.params.q || '');
      if (S.ins.key !== key) S.ins = { key: key, items: [], total: 0 };
      var limit = Math.min(200, Math.max(50, S.ins.items.length));
      return Api.get(Views.inspect.query(ctx, limit, 0)).then(function (r) { S.ins.items = r.items; S.ins.total = r.total; return { ctx: ctx }; });
    },
    render: function (d) {
      var f = d.ctx.params.f || 'ALL', q = d.ctx.params.q || '';
      var chips = [['ALL', '전체'], ['OK', '정상'], ['NG', '불량'], ['PENDING', '검사 중']].map(function (c) {
        return '<a href="#/inspect?f=' + c[0] + (q ? '&q=' + encodeURIComponent(q) : '') + '" class="' + (f === c[0] ? 'on' : '') + '">' + c[1] + '</a>'; }).join('');
      var it = S.ins.items, h = '<div class="chips">' + chips + '</div>' +
        '<label class="field search"><input id="q" type="search" placeholder="제품 ID(일부) 또는 QR 번호" value="' + esc(q) + '" enterkeyhint="search"></label>';
      h += '<div class="card flush">' + (it.length ? it.map(recRow).join('') : (q || f !== 'ALL' ? empty('조건에 맞는 검사가 없습니다.', '필터나 검색어를 바꿔 보세요.') : empty('아직 검사 기록이 없습니다.', '검사 결과가 저장되면 여기에 표시됩니다.'))) + '</div>';
      if (it.length) h += '<div class="note">' + it.length + ' / ' + S.ins.total + '건 표시</div>';
      if (it.length < S.ins.total) h += '<a class="btn line more" data-act="more-ins">더 보기 (50건)</a>';
      return h;
    },
    after: function () { fillReasons(legacyOnly(S.ins.items)); }
  };

  /* ===== 검사 상세 ===== */
  var ITEMS = [['HOLE_PRESENT', '구멍 유무'], ['HOLE_SIZE', '구멍 치수'], ['TOOTH_COUNT', '치형 개수'], ['FOREIGN_OBJECT', '이물질'], ['THICKNESS', '두께']];
  function fmtNum(v) { return String(+Number(v).toFixed(2)); }
  function measured(m) {
    if (!m || m.measured_value == null) return '—';
    if (m.item_code === 'HOLE_PRESENT') return m.measured_value ? '있음' : '없음';
    return fmtNum(m.measured_value) + (m.unit === 'mm' ? ' mm' : m.unit === 'count' ? ' 개' : '');
  }
  function standard(code, r) {
    if (!r) return '—';
    if (code === 'HOLE_PRESENT') return r.hole_required ? '있어야 함' : '없어야 함';
    if (code === 'HOLE_SIZE') return r.hole_required ? fmtNum(r.hole_min_mm) + ' ~ ' + fmtNum(r.hole_max_mm) + ' mm' : '해당 없음';
    if (code === 'TOOTH_COUNT') return r.expected_tooth_count + ' 개';
    if (code === 'FOREIGN_OBJECT') return (r.foreign_object_max_count != null ? r.foreign_object_max_count : 0) + ' 개 이하';
    return fmtNum(r.thickness_min_mm) + ' ~ ' + fmtNum(r.thickness_max_mm) + ' mm';
  }
  function pickImage(d) {
    var imgs = (d.images || []).filter(function (i) { return i.storage_status === 'READY' || !i.storage_status; });
    var located = (d.defects || []).filter(function (x) { return x.image_id && x.x != null; })[0];
    if (located) { var m = imgs.filter(function (i) { return i.image_id === located.image_id; })[0]; if (m) return m; }
    return imgs.filter(function (i) { return i.image_type === 'ORIGINAL'; })[0] || imgs[0] || null;
  }
  Views.detail = {
    title: '', tab: 'inspect', back: '#/inspect',
    load: function (ctx) {
      var id = ctx.segs[1];
      return Api.get('/inspections/' + encodeURIComponent(id)).then(function (d) {
        var rule = C.rules[d.rule_id] ? Promise.resolve(C.rules[d.rule_id]) : Api.get('/inspection-rules/' + encodeURIComponent(d.rule_id)).then(function (r) { C.rules[d.rule_id] = r; return r; });
        return Promise.allSettled([rule, Api.get('/products/' + encodeURIComponent(d.product_id))]).then(function (x) { return { d: d, rule: val(x[0]), prod: val(x[1]) }; });
      });
    },
    render: function (v) {
      var d = v.d, rule = v.rule, by = {};
      (d.measurements || []).forEach(function (m) { by[m.item_code] = m; });
      var reason = [defectText(d), koText(d.failure_reason)].filter(Boolean).join(' / ');
      var h = '<div class="card"><div style="display:flex;justify-content:space-between;align-items:center"><div><div style="font-size:12px;color:var(--sub)">제품</div><div style="font-size:19px;font-weight:700">' + esc(d.product_id) + '</div></div>' + chip(d.final_result) + '</div>' +
        '<div class="kv" style="margin-top:10px"><span>검사 ID</span><b>' + esc(d.inspection_id) + '</b></div>' +
        '<div class="kv"><span>QR / 팔레트 칸</span><b>' + (v.prod ? esc(v.prod.qr_number) + '번' : '—') + '</b></div>' +
        '<div class="kv"><span>품번 · 기준 버전</span><b>' + (rule ? esc(rule.part_no) + ' · v' + esc(rule.version) : '—') + '</b></div>' +
        '<div class="kv"><span>검사 시작</span><b>' + esc(T.full(T.utc(d.started_at))) + '</b></div>' +
        (d.finished_at ? '<div class="kv"><span>검사 완료</span><b>' + esc(T.full(T.utc(d.finished_at))) + '</b></div>' : '') +
        (reason ? '<div class="kv"><span>불량·실패 사유</span><b style="color:var(--ng)">' + esc(reason) + '</b></div>' : '') + '</div>';
      h += '<div class="card"><h2>측정 결과 <small>기준 대비</small></h2>';
      if (!(d.measurements || []).length) h += empty('측정 결과가 아직 없습니다.', d.final_result === 'PENDING' ? '검사가 진행 중입니다.' : '');
      else h += '<table><tr><th>항목</th><th style="text-align:right">측정값</th><th>기준</th><th>판정</th></tr>' + ITEMS.map(function (it) {
        var m = by[it[0]], r = m ? (L.item[m.result] || ['gray', m.result]) : ['gray', '—'];
        return '<tr><td>' + it[1] + '</td><td class="n">' + esc(measured(m)) + '</td><td style="color:var(--sub);font-size:12px">' + esc(standard(it[0], rule)) + '</td><td><span class="ch ' + r[0] + '">' + esc(r[1]) + '</span>' + (m && m.failure_reason ? '<small>' + esc(koText(m.failure_reason)) + '</small>' : '') + '</td></tr>';
      }).join('') + '</table>';
      h += '</div>';
      var img = pickImage(d);
      h += '<div class="card"><h2>검사 이미지 <small>' + (img ? esc(img.camera_id || img.image_type) : '') + '</small></h2>' +
        (img ? '<div class="shot load" id="shot" data-img="' + esc(img.image_id) + '">이미지를 불러오는 중…</div>' : empty('저장된 검사 이미지가 없습니다.')) + '</div>';
      return h;
    },
    after: function (v) {
      var img = pickImage(v.d), el = document.getElementById('shot');
      if (!img || !el) return;
      Api.blobUrl('/images/' + encodeURIComponent(img.image_id)).then(function (url) {
        var boxes = (v.d.defects || []).filter(function (x) { return x.image_id === img.image_id && x.x != null && x.width != null; }).map(function (x) {
          var norm = x.coordinate_system === 'NORMALIZED', w = norm ? 1 : img.width_px, hh = norm ? 1 : img.height_px;
          if (!w || !hh) return '';
          var pc = function (v, total) { return +(v / total * 100).toFixed(2); };
          return '<div class="box" style="left:' + pc(x.x, w) + '%;top:' + pc(x.y, hh) + '%;width:' + pc(x.width, w) + '%;height:' + pc(x.height, hh) + '%"><span>' + esc(L.defect[x.defect_code] || x.defect_code) + '</span></div>';
        }).join('');
        el.className = 'shot'; el.innerHTML = '<img alt="검사 이미지" src="' + url + '">' + boxes;
      }, function (e) { el.textContent = e.message || '이미지를 불러오지 못했습니다.'; });
    }
  };

  /* ===== CAM2 검사 상세: 외관·높이 사진 ===== */
  var PHOTO = [['ANNOTATED', '판정 표시'], ['ORIGINAL', '원본'], ['COLOR', '이물질 표시'], ['TEETH', '치형 표시'], ['QR', 'QR 표시']];
  var CHECK = { PASS: '정상', NORMAL: '정상', DEFECT: '불량', FAIL: '불량', CLEAR: '없음', CANDIDATE: '검출', MISSING: '없음', REVIEW: '판정 보류', CALIBRATION_MISMATCH: '보정 불일치', THIN: '낮음', THICK: '높음', OUT: '범위 초과', UNSURE: '보류' };
  var picked = { product: '', kind: '' };      // 화면이 다시 그려져도 고른 사진을 유지
  function topPhotos(d) { return PHOTO.map(function (p) { var m = (d.images || []).filter(function (i) { return i.kind === p[0]; })[0]; return m ? { kind: p[0], label: p[1], id: m.image_id } : null; }).filter(Boolean); }
  function selected(d) {
    var list = topPhotos(d);
    if (picked.product !== d.product_id) picked = { product: d.product_id, kind: '' };
    return list.filter(function (p) { return p.kind === picked.kind; })[0] || list[0] || null;
  }
  function frame(slot, id) { return '<div class="shot load" id="' + slot + '" data-img="' + esc(id) + '">이미지를 불러오는 중…</div>'; }
  function showPhoto(slot, id, alt) {
    var el = document.getElementById(slot);
    if (!el) return;
    el.setAttribute('data-img', id);
    Api.blobUrl('/cam2/images/' + encodeURIComponent(id)).then(function (url) {
      if (el.getAttribute('data-img') !== id) return;
      el.className = 'shot'; el.innerHTML = '<img alt="' + alt + '" src="' + url + '">';
    }, function (e) { el.className = 'shot load'; el.textContent = e.message || '이미지를 불러오지 못했습니다.'; });
  }
  Views.cam2 = {
    title: '검사 상세', tab: 'inspect', back: '#/inspect',
    load: function (ctx) { return Api.get('/cam2/inspections/' + encodeURIComponent(ctx.segs[2] || '') + '/' + encodeURIComponent(ctx.segs[3] || '')); },
    render: function (d) {
      var kv = function (k, v) { return v == null || v === '' ? '' : '<div class="kv"><span>' + k + '</span><b>' + v + '</b></div>'; };
      var look = appearanceOf(d), high = heightOf(d), reason = oneLine(d.reason || d.appearance_reason);
      var h = '<div class="card"><div style="display:flex;justify-content:space-between;align-items:center"><div><div style="font-size:12px;color:var(--sub)">제품</div><div style="font-size:19px;font-weight:700">' + esc(d.display_id || d.product_id) + '</div></div>' + chip(d.state) + '</div><div style="margin-top:10px">' +
        kv('검사 시각', esc(T.full(T.utc(d.captured_at)))) + kv('판정 완료', d.finished_at ? esc(T.full(T.utc(d.finished_at))) : '') +
        kv('QR', esc(qrText(d))) + kv('외관', paint(look)) + kv('높이', paint(high)) +
        (reason ? '<div class="kv"><span>불량·실패 사유</span><b style="color:var(--ng)">' + esc(reason) + '</b></div>' : '') + '</div></div>';
      h += '<div class="card"><h2>측정값</h2>' + (kv('이 개수', d.teeth_count == null ? '' : esc(d.teeth_count) + '개') +
        kv('구멍 지름', d.diameter_mm != null ? esc(Number(d.diameter_mm).toFixed(3)) + ' mm' + (d.diameter_status ? ' (' + esc(CHECK[d.diameter_status] || d.diameter_status) + ')' : '') : d.diameter_status ? esc(CHECK[d.diameter_status] || d.diameter_status) : '') +
        kv('이물질', d.contamination_status ? esc(CHECK[d.contamination_status] || d.contamination_status) : '') +
        kv('높이', d.height_mm != null ? esc(Number(d.height_mm).toFixed(3)) + ' mm' + (d.height_status ? ' (' + esc(CHECK[d.height_status] || d.height_status) + ')' : '') : '') || empty('측정값이 아직 없습니다.')) + '</div>';
      var list = topPhotos(d), now = selected(d), side = (d.images || []).filter(function (i) { return i.kind === 'SIDE'; })[0];
      h += '<div class="card"><h2>외관 검사 사진 <small>상단 카메라</small></h2>';
      if (now) h += '<div class="chips">' + list.map(function (p) { return '<a data-act="cam2-photo" data-kind="' + p.kind + '" data-id="' + esc(p.id) + '" class="' + (p.kind === now.kind ? 'on' : '') + '">' + p.label + '</a>'; }).join('') + '</div>' + frame('shotTop', now.id);
      else h += empty('아직 외관 사진이 도착하지 않았습니다.', '작업자 PC가 보내면 자동으로 표시됩니다.');
      h += '</div><div class="card"><h2>높이 검사 사진 <small>측면 카메라</small></h2>';
      if (side) h += frame('shotSide', side.image_id);
      else if (d.state === 'PENDING' && !d.side_event_id) h += empty('높이 검사 결과를 기다리는 중입니다.');
      else if (!d.side_event_id) h += empty('연결된 높이 측정이 없습니다.');
      else h += empty('아직 높이 사진이 도착하지 않았습니다.', '작업자 PC가 보내면 자동으로 표시됩니다.');
      return h + '</div>';
    },
    after: function (d) {
      var now = selected(d), side = (d.images || []).filter(function (i) { return i.kind === 'SIDE'; })[0];
      if (now) showPhoto('shotTop', now.id, '외관 검사 사진');
      if (side) showPhoto('shotSide', side.image_id, '높이 검사 사진');
    }
  };

  /* ===== 설비 (홈 타일에서 들어가는 하위 화면) ===== */
  var RECOVERY = { Connected: ['ok', '연결됨'], Disconnected: ['ng', '끊김'], Reconnecting: ['pend', '재접속 중'], Verifying: ['pend', '검증 중'], Ready: ['ok', '정상'], Faulted: ['crit', '고장'] };
  var OPERATING = { RUNNING: '가동 중', IDLE: '대기', STOPPED: '정지', ERROR: '오류', FAULT: '고장', MAINTENANCE: '점검 중', READY: '준비 완료', LINE_RUNNING: '메인 라인 운전 중' };
  var ERRCODE = { DEVICE_DISCONNECTED: '설비 연결 끊김', DEVICE_FAULTED: '설비 고장', ESTOP: '긴급 정지', WATCHDOG: '아두이노 통신 끊김', BOOT: '아두이노 재시작', SERIAL: '아두이노 USB 연결 실패', VERSION: '펌웨어 버전 불일치', AUTH: '인증 토큰 불일치' };
  var MOTOR = { OFF: '꺼짐', IDLE: '대기', MOVING: '이동 중', STOPPED: '정지됨', ERROR: '오류' };
  var CYL = { IDLE: '대기', FORWARD: '전진', BACKWARD: '후진', ABORTED: '중단' };
  function detailChips(x) { // v5: 공급부(CAM1) 하트비트 상세 7항목
    var d; try { d = x.status_detail_json ? JSON.parse(x.status_detail_json) : null; } catch (e) { d = null; }
    if (!d) return '';
    var c = function (ok, t, bad) { return '<span class="ch ' + (ok ? 'ok' : (bad || 'ng')) + '">' + esc(t) + '</span> '; }, out = '';
    if (d.pi_connected != null) out += c(d.pi_connected, d.pi_connected ? '라파 연결' : '라파 끊김');
    if (d.arduino_responding != null) out += c(d.arduino_responding, d.arduino_responding ? '아두이노 응답' : '아두이노 무응답');
    if (d.camera_live != null) out += c(d.camera_live, d.camera_live ? '카메라 수신' : '카메라 끊김');
    if (d.motor_mode) out += c(d.motor_mode !== 'ERROR', '모터 ' + (MOTOR[d.motor_mode] || d.motor_mode), d.motor_mode === 'ERROR' ? 'ng' : 'gray');
    if (d.cylinder_state) out += c(d.cylinder_state !== 'ABORTED', '실린더 ' + (CYL[d.cylinder_state] || d.cylinder_state), d.cylinder_state === 'ABORTED' ? 'ng' : 'gray');
    if (d.inlet_detected != null) out += c(true, d.inlet_detected ? '투입구 감지' : '투입구 비어 있음', 'gray');
    return '<div class="chips2">' + out + '</div>';
  }
  Views.devices = {
    title: '설비', tab: 'home', back: '#/home',
    load: function () { return loadDevices(); },
    render: function (list) {
      if (!list.length) return '<div class="card">' + empty('등록된 설비가 없습니다.', '설비가 등록되고 상태를 보고하면 여기에 표시됩니다.') + '</div>';
      return '<div class="card flush">' + list.map(function (x) {
        var c = x.connection_status === 'ONLINE' ? 'on' : x.connection_status === 'OFFLINE' ? 'off' : 'unk';
        var rc = RECOVERY[x.recovery_state];   // v4 서버만 recovery_state 를 준다. v3 에서는 비어 있어 기존 표시를 그대로 쓴다.
        var tag = rc ? '<span class="ch ' + rc[0] + '">' + rc[1] + '</span>' :
          (x.connection_status === 'OFFLINE' ? '<span class="ch ng">끊김</span>' : x.connection_status === 'UNKNOWN' ? '<span class="ch gray">미확인</span>' : '');
        var extra = '';
        if (rc && x.recovery_state === 'Reconnecting' && x.retry_count) extra = ' · 재시도 ' + esc(x.retry_count) + '회';
        if (rc && (x.recovery_state === 'Faulted' || x.recovery_state === 'Disconnected') && x.last_error) extra += ' · ' + esc(koText(x.last_error));
        return '<div class="row"><span class="dot ' + c + '"></span><div class="main"><div class="t">' + esc(x.name) + '</div><div class="s">' + esc(x.device_id) + ' · ' + esc(x.operating_status === 'UNKNOWN' ? '상태 미보고' : OPERATING[x.operating_status] || x.operating_status) + extra + '</div>' + detailChips(x) + '</div><div class="r">' +
          tag + '<br>' + esc(x.last_seen_at ? T.short(T.utc(x.last_seen_at)) : '-') + '</div></div>';
      }).join('') + '</div><div class="note">마지막 보고 시각 기준 · 라이브 영상은 이 버전에 포함하지 않음</div>';
    }
  };

  /* ===== 작업 로그 (v5: 공급부 CAM1 · 적재부 CAM3) ===== */
  var STATION = { CAM1_SUPPLY: '공급부', CAM3_LOAD: '적재부' };
  var JSTATUS = { RUNNING: ['pend', '진행 중'], COMPLETED: ['ok', '완료'], FAILED: ['ng', '실패'], STOPPED: ['fail', '중단'], ERROR: ['crit', '오류'] };
  var EVT = { OBJECT_DETECTED: '물체 감지', PALLET_CHECKED: '팔레트 확인', PICK_STARTED: '집기 시작', PICK_VERIFIED: '집기 확인', PICK_RETRY: '재시도', PLACE_STARTED: '적재 시작', PLACE_PHASE: '단계 변경', PLACE_VERIFIED: '적재 확인', JOB_FINISHED: '작업 종료', JOB_STOPPED: '정지', JOB_ERROR: '오류', SUPPLY_GEAR_DONE: '기어 공급', SUPPLY_OPERATOR_ACTION: '운영자 조작', SUPPLY_SESSION_STARTED: '운전 시작' };
  var PHASE = { VIA: '경유', ABOVE_SLOT: '칸 위', LOWERING: '내려놓기', GRIPPER_OPEN: '집게 열림', RETREAT: '후퇴' };
  var JRES = { SUCCESS: ['ok', '성공'], DETECTED: ['info', '감지'], OK: ['ok', '정상'], FULL: ['pend', '가득 참'], STARTED: ['info', '시작'], FAILED: ['ng', '실패'], UNVERIFIABLE: ['pend', '확인 불가'], RETRY: ['pend', '재시도'], PICK_FAILED: ['ng', '집기 실패'], PLACE_FAILED: ['ng', '적재 실패'], UNVERIFIED: ['pend', '확인 불가'], STOPPED: ['fail', '정지'], ERROR: ['crit', '오류'], COMPLETED: ['ok', '완료'], ABORTED: ['fail', '중단'] };
  var CAUSE = { CAMERA: '카메라', WATCHDOG: '아두이노 통신 끊김', TIMEOUT: '응답 시간 초과', CONNECTION_LOST: '통신 끊김', EMERGENCY_STOP: '긴급 정지', SENSOR_UNSTABLE: '센서 불안정', PALLET_FULL: '팔레트 가득 참', CANCELLED: '작업 취소' };
  var ACTION = { CONNECT: '장비 연결', DISCONNECT: '연결 해제', HOME_POSE: '초기 자세', RECOVER: '복구', TEACHING_FILE_CHANGED: '티칭 파일 변경' };
  var MODE = { CONTINUOUS: '연속', SINGLE: '1회', AUTO: '자동', MANUAL: '수동' };
  // 작업자 PC(CAM3)가 보내는 이벤트 이름
  Object.assign(EVT, { OPERATION_STARTED: '작업 시작', PALLET_INSPECTED: '팔레트 확인', PICKUP_STARTED: '집기 시작', PICKUP_RETRY: '재시도', PICKUP_VERIFIED: '집기 확인', PLACEMENT_STARTED: '적재 시작',
    STAGE_UPDATE: '진행', PLACEMENT_INSPECTED: '적재 칸 확인', PLACEMENT_VERIFIED: '적재 확인', OPERATION_COMPLETED: '작업 종료', AUTOMATION_STOPPED: '자동 운전 정지', PALLET_REPLACED: '팔레트 교체',
    CONNECTION_CHANGED: '연결 변경', MOTORS_ENABLED: '모터 활성화', BELT_STARTED: '벨트 시작', BELT_STOPPED: '벨트 정지' });
  Object.assign(JRES, { CONFIRMED: ['ok', '확인'], INFERRED_SUCCESS: ['ok', '추정 성공(D22)'], COMMAND_ACK: ['gray', '명령 응답'], INFO: ['gray', '정보'], CANCELLED: ['fail', '취소'], CONNECTED: ['ok', '연결'], DISCONNECTED: ['ng', '해제'], UNKNOWN: ['pend', '확인 불가'] });
  var FINAL = { SUCCESS: '성공', PROCEDURE_DONE: '절차 종료(수동)', PICK_FAILED: '집기 실패', PLACE_FAILED: '적재 실패', UNVERIFIED: '확인 불가', CANCELLED: '취소', PALLET_FULL: '팔레트 가득 참', FAILED: '실패', COMPLETED: '완료', ABORTED: '중단', STOPPED: '정지', ERROR: '오류' };
  function msgOf(e) { // PC 형식은 message 안에 JSON이 있다: 그 안의 문장을 보여 준다 (CAM2 검사 기록은 detail 없이 message 만 온다)
    if (e.detail && typeof e.detail.message === 'string' && e.detail.message) return e.detail.message;
    if (typeof e.message === 'string' && e.message.charAt(0) === '{') {
      try { var m = JSON.parse(e.message); if (m && typeof m.message === 'string' && m.message) return m.message; } catch (x) { /* 원문 표시 */ }
    }
    return e.message;
  }
  var LASTPHASE = { PICK: '집기', PICK_CHECK: '집기 확인', PICK_RETRY: '재시도', PLACE: '적재', PLACE_CHECK: '적재 확인', PALLET_CHECK: '팔레트 확인' };
  function jchip(map, k) { var c = map[k] || ['gray', k]; return '<span class="ch ' + c[0] + '">' + esc(c[1]) + '</span>'; }
  function dur(ms) { if (ms == null) return '—'; var s = Math.round(ms / 1000); return s < 60 ? s + '초' : Math.floor(s / 60) + '분 ' + (s % 60) + '초'; }
  function jobTitle(j) {
    var st = STATION[j.station] || j.station;
    return st + ' · ' + (j.station === 'CAM1_SUPPLY' ? (j.seq_no != null ? j.seq_no + '번째 기어' : j.job_id) : (j.seq_no != null ? '작업 ' + j.seq_no : j.job_id));
  }
  function jobSub(j) {
    var p = [];
    if (j.station === 'CAM3_LOAD') {
      if (j.mode) p.push(MODE[j.mode] || j.mode);
      if (j.slot_number) p.push(j.slot_number + '번 칸');
      if (j.retry_count) p.push('재시도 ' + j.retry_count + '회');
    } else if (j.mode) p.push(MODE[j.mode] || j.mode);
    var cause = j.abort_cause ? (CAUSE[j.abort_cause] || j.abort_cause) : '', why = j.status !== 'COMPLETED' ? (j.failure_reason || '') : '';
    if (cause && why.indexOf(cause) < 0) p.push(cause);
    if (why) p.push(why);
    if (j.status === 'RUNNING') p.push((LASTPHASE[j.last_phase] || PHASE[j.last_phase] || j.last_phase || '대기') + ' 단계');
    if (j.status === 'COMPLETED' && j.duration_ms != null) p.push(dur(j.duration_ms));
    return p.join(' · ') || '이상 없음';
  }
  // 진행 중인데 10분 넘게 기록이 없으면 PC 쪽 기록이 끊긴 것으로 본다
  function statusChip(j) { return j.stale ? '<span class="ch gray">기록 끊김</span>' : jchip(JSTATUS, j.status); }
  function jobRow(j) {
    return '<a class="row" href="#/jobs/' + encodeURIComponent(j.job_id) + '"><div class="main"><div class="t">' + esc(jobTitle(j)) + (j.warning ? ' <small style="color:var(--warn)">⚠</small>' : '') + (j.source === 'TEST' ? ' <small style="color:var(--mut)">TEST</small>' : '') +
      '</div><div class="s">' + esc(jobSub(j)) + '</div></div><div class="r">' + statusChip(j) + '<br>' + esc(T.short(T.utc(j.started_at || j.updated_at))) + '</div></a>';
  }
  function statsRows(stats) { // 오늘 작업 현황: 부서별 한 줄
    return stats.stations.map(function (s) {
      return '<div class="row"><div class="main"><div class="t">' + esc(STATION[s.station]) + '</div><div class="s">평균 ' + dur(s.avg_duration_ms) + (s.station === 'CAM3_LOAD' ? ' · 재시도 ' + (s.retry_rate == null ? '—' : (s.retry_rate * 100).toFixed(0) + '%') : '') + (s.manual_jobs ? ' · 수동 ' + s.manual_jobs + '건 별도' : '') + '</div></div>' +
        '<div class="r" style="width:auto;text-align:right"><b style="font-size:17px">' + num(s.total) + '건</b><br>성공 ' + (s.success_rate == null ? '—' : (s.success_rate * 100).toFixed(0) + '%') + (s.failed + s.stopped + s.error ? ' · <span style="color:var(--ng)">문제 ' + (s.failed + s.stopped + s.error) + '</span>' : '') + '</div></div>';
    }).join('');
  }
  S.jobs = { key: '', items: [], total: 0 };
  Views.jobs = {
    title: '작업 로그', tab: 'jobs',
    query: function (ctx, limit, offset) {
      var o = { limit: limit, offset: offset };
      if (ctx.params.st) o.station = ctx.params.st;
      if (ctx.params.p === '1') o.problems_only = 'true';
      return '/work-jobs' + Api.q(o);
    },
    load: function (ctx) {
      var key = (ctx.params.st || '') + '|' + (ctx.params.p || '');
      if (S.jobs.key !== key) S.jobs = { key: key, items: [], total: 0 };
      var limit = Math.min(200, Math.max(50, S.jobs.items.length));
      return Promise.all([Api.get(Views.jobs.query(ctx, limit, 0)), Api.get('/work-jobs/stats' + Api.q({ station: ctx.params.st || undefined }))]).then(function (r) {
        S.jobs.items = r[0]; S.jobs.more = r[0].length >= limit;
        return { ctx: ctx, stats: r[1] };
      });
    },
    render: function (d) {
      var st = d.ctx.params.st || '', p = d.ctx.params.p === '1';
      var seg = [['', '전체'], ['CAM1_SUPPLY', '공급부'], ['CAM3_LOAD', '적재부']].map(function (c) {
        return '<a href="#/jobs' + (c[0] || p ? '?' : '') + (c[0] ? 'st=' + c[0] : '') + (c[0] && p ? '&' : '') + (p ? 'p=1' : '') + '" class="' + (st === c[0] ? 'on' : '') + '">' + c[1] + '</a>'; }).join('');
      var chips = [[false, '전체'], [true, '문제만 (실패·중단·오류)']].map(function (c) {
        return '<a href="#/jobs' + (st || c[0] ? '?' : '') + (st ? 'st=' + st : '') + (st && c[0] ? '&' : '') + (c[0] ? 'p=1' : '') + '" class="' + (p === c[0] ? 'on' : '') + '">' + c[1] + '</a>'; }).join('');
      var h = '<div class="seg">' + seg + '</div>';
      h += '<div class="card flush"><h2 style="padding:11px 14px 0">오늘 작업 현황 <small>한국 시간 0시부터</small></h2>' + (d.stats.stations.some(function (s) { return s.total; }) ? statsRows(d.stats) : empty('오늘 작업 기록이 없습니다.', '작업자 PC가 보낸 기록이 여기에 표시됩니다.')) + '</div>';
      h += '<div class="chips">' + chips + '</div>';
      var it = S.jobs.items;
      h += '<div class="card flush">' + (it.length ? it.map(jobRow).join('') : empty(p ? '문제가 있는 작업이 없습니다.' : '작업 기록이 없습니다.', p ? '실패·중단·오류 작업이 없습니다.' : '작업자 PC가 기록을 보내면 표시됩니다.')) + '</div>';
      if (it.length) h += '<div class="note">' + it.length + '건 표시</div>';
      if (d.stats.retention_hours > 0) h += '<div class="note">' + d.stats.retention_hours + '시간이 지난 기록은 서버에 파일(CSV)로 보관한 뒤 이 목록에서 삭제됩니다.</div>';
      if (S.jobs.more) h += '<a class="btn line more" data-act="more-jobs">더 보기 (50건)</a>';
      return h;
    }
  };

  Views.job = {
    title: '작업 상세', tab: 'jobs', back: '#/jobs',
    load: function (ctx) { return Api.get('/work-jobs/' + encodeURIComponent(ctx.segs[1])); },
    render: function (j) {
      var kv = function (k, v) { return v == null || v === '' ? '' : '<div class="kv"><span>' + k + '</span><b>' + v + '</b></div>'; };
      var cam3 = j.station === 'CAM3_LOAD';
      var h = '<div class="card"><div style="display:flex;justify-content:space-between;align-items:center"><div><div style="font-size:12px;color:var(--sub)">' + esc(STATION[j.station] || j.station) + '</div><div style="font-size:19px;font-weight:700">' + esc(jobTitle(j).split(' · ')[1]) + '</div></div>' + statusChip(j) + '</div>' +
        '<div style="margin-top:10px">' +
        kv('결과', j.final_result ? esc(FINAL[j.final_result] || j.final_result) : '') +
        kv('작업 구분', cam3 ? esc(MODE[j.mode] || j.mode || '') : '') +
        kv('작업 ID', '<span class="mono" style="font-size:11.5px;word-break:break-all">' + esc(j.job_id) + '</span>') +
        kv('장비', esc(j.device_id)) +
        kv('시작', j.started_at ? esc(T.full(T.utc(j.started_at))) : '') +
        kv('종료', j.finished_at ? esc(T.full(T.utc(j.finished_at))) : '') +
        kv('소요 시간', j.duration_ms != null ? esc(dur(j.duration_ms)) : '') +
        (cam3 ? kv('팔레트 · 칸', j.slot_number ? esc((j.pallet_id ? j.pallet_id + ' · ' : '') + j.slot_number + '번 칸') : '') + kv('집기 시도', j.pick_attempts != null ? esc(j.pick_attempts + '회') : '') + kv('재시도', j.retry_count ? esc(j.retry_count + '회') : '') +
          kv('적재 확인', j.place_confirmed == null ? '' : j.place_confirmed ? '확인됨' : '확인 안 됨') + kv('마지막 단계', esc(LASTPHASE[j.last_phase] || PHASE[j.last_phase] || j.last_phase || '')) :
          kv('운전 방식', esc(MODE[j.mode] || j.mode || '')) + kv('세션', '<span class="mono" style="font-size:11px;word-break:break-all">' + esc(j.session_id || '') + '</span>')) +
        kv('중단 원인', j.abort_cause ? esc(CAUSE[j.abort_cause] || j.abort_cause) : '') +
        (j.failure_reason && j.status !== 'COMPLETED' ? '<div class="kv"><span>사유</span><b style="color:var(--ng)">' + esc(j.failure_reason) + '</b></div>' : '') +
        kv('연결된 오류', j.error_id ? esc(j.error_id) : '') + '</div></div>';
      if (j.warning) h += '<div class="card"><h2>확인할 점</h2><div style="font-size:13px;color:var(--warn)">' + esc(j.warning) + '</div>' +
        (j.missing_seq && j.missing_seq.length ? '<div class="note" style="text-align:left;margin-top:6px">빠진 순번: ' + j.missing_seq.join(', ') + '</div>' : '') + '</div>';
      else if (j.missing_seq && j.missing_seq.length) h += '<div class="note">빠진 순번: ' + j.missing_seq.join(', ') + '</div>';
      h += '<div class="card"><h2>진행 기록 <small>' + (j.events || []).length + '건</small></h2>';
      h += (j.events || []).map(function (e) {
        var d = e.detail || {}, extra = '';
        if (e.event_type === 'PLACE_PHASE') extra = ' · ' + (PHASE[d.phase] || d.phase);
        if (e.event_type === 'SUPPLY_OPERATOR_ACTION') extra = ' · ' + (ACTION[d.action] || d.action);
        var res = e.event_type === 'PLACE_PHASE' || e.event_type === 'STAGE_UPDATE' || e.result === 'DETECTED' || e.result === 'STARTED' ? '' : JRES[e.result] ? jchip(JRES, e.result) : '<span class="ch gray">' + esc(e.result) + '</span>';
        return '<div class="row"><div class="r" style="width:58px;text-align:left">' + esc(T.hms(T.utc(e.occurred_at || e.received_at))) + '</div><div class="main"><div class="t" style="font-size:13.5px">' + esc(EVT[e.event_type] || e.event_type || e.stage) + esc(extra) + ' ' + res + '</div><div class="s" style="white-space:normal">' + esc(msgOf(e)) + '</div></div></div>';
      }).join('');
      return h + '</div>';
    }
  };

  /* ===== 알림 ===== */
  Views.alerts = {
    title: '알림', tab: 'alerts',
    load: function (ctx) {
      var all = ctx.params.a === 'all', key = all ? 'all' : 'open';
      if (S.alerts.key !== key) S.alerts = { key: key, items: [], more: false };
      var limit = all ? Math.min(200, Math.max(50, S.alerts.items.length)) : 200;
      return Promise.all([Api.get('/errors' + Api.q({ unresolved_only: all ? undefined : 'true', limit: limit })), Api.get('/errors' + Api.q({ unresolved_only: 'true', limit: 200 })), loadDevices().catch(function () { return null; })]).then(function (r) {
        S.alerts.items = r[0];
        GX.ui.setBadge(r[1].length);
        return { all: all, open: r[1].length };
      });
    },
    render: function (d) {
      var items = S.alerts.items;
      var h = '<div class="seg"><a href="#/alerts" class="' + (d.all ? '' : 'on') + '">미해결 ' + d.open + '</a><a href="#/alerts?a=all" class="' + (d.all ? 'on' : '') + '">전체</a></div>';
      if (!items.length) return h + '<div class="card">' + empty(d.all ? '오류 기록이 없습니다.' : '미해결 오류가 없습니다.', '라인이 정상 상태입니다.') + '</div>';
      h += items.map(function (x) {
        var s = L.severity[x.severity] || ['gray', x.severity], dev = C.devices[x.device_id], open = !x.resolved_at;
        return '<div class="card"' + (open ? ' data-act="resolve-open" data-id="' + esc(x.error_id) + '" style="cursor:pointer"' : '') + '><div style="display:flex;justify-content:space-between;align-items:center"><span class="ch ' + s[0] + '">' + esc(s[1]) + '</span><span style="font-size:11.5px;color:var(--mut)">' + esc(T.short(T.utc(x.occurred_at))) + '</span></div>' +
          '<div style="font-weight:700;margin:8px 0 3px">' + esc(x.description) + '</div><div style="font-size:12px;color:var(--sub)">' + esc(dev ? dev.name : (x.device_id || '설비 없음')) + ' · ' + esc(ERRCODE[x.error_code] ? ERRCODE[x.error_code] + ' (' + x.error_code + ')' : x.error_code) + '</div>' +
          (open ? '<div style="text-align:right;margin-top:8px"><span class="btn sm">해결 처리</span></div>' :
            '<div class="kv" style="margin-top:8px"><span>조치</span><b>' + esc(x.resolution) + '</b></div><div class="kv"><span>해결 시각</span><b>' + esc(T.full(T.utc(x.resolved_at))) + '</b></div>') + '</div>';
      }).join('');
      return h;
    }
  };

  /* ===== 관리 ===== */
  Views.more = {
    title: '관리', tab: 'more',
    load: function () {
      return Promise.allSettled([Api.request('/health', { auth: false }), Api.get('/server/network'), Api.get('/auth/me')]).then(function (r) {
        if (!r.some(function (x) { return x.status === 'fulfilled'; })) throw r[0].reason;
        return { health: val(r[0]), net: val(r[1]), me: val(r[2]) };
      });
    },
    render: function (d) {
      var s = Api.session || {}, rt = GX.RT.state, h = d.health;
      var live = { live: '실시간 연결', polling: '5초마다 조회', offline: '끊김', connecting: '연결 중', idle: '-' }[rt] || rt;
      var out = '<div class="card"><h2>서버 연결 <small>' + (h ? '연결됨' : '확인 필요') + '</small></h2>' +
        '<div class="kv"><span>앱이 쓰는 주소</span><b class="mono">' + esc(location.host) + '</b></div>';
      if (d.net && d.net.addresses) out += '<div class="kv"><span>서버 접속 주소</span><b class="mono">' + d.net.addresses.map(function (a) { return esc(a.address + ':' + d.net.port) + (a.interface ? ' <small style="font-family:inherit;color:var(--mut)">' + esc(a.interface) + '</small>' : ''); }).join('<br>') + '</b></div>' +
        (d.net.warnings && d.net.warnings.length ? '<div class="kv"><span>망 경고</span><b style="color:var(--warn);font-weight:500">' + d.net.warnings.map(esc).join('<br>') + '</b></div>' : '');
      out += '<div class="kv"><span>DB · 스키마</span><b>' + (h ? esc(h.database === 'connected' ? '연결됨' : h.database) + ' · v' + esc(h.schema_version) : '—') + '</b></div>' +
        '<div class="kv"><span>서버 시각</span><b>' + (h ? esc(T.full(T.utc(h.time_utc))) : '—') + '</b></div>' +
        '<div class="kv"><span>실시간 갱신</span><b>' + esc(live) + '</b></div></div>';
      out += '<div class="card"><h2>계정</h2><div class="kv"><span>사용자</span><b>' + esc(s.username || s.user_id) + '</b></div><div class="kv"><span>권한</span><b>' + esc(s.role) + '</b></div>' +
        '<div class="kv"><span>세션 만료</span><b>' + esc(T.full(T.utc(s.expires_at_utc))) + '</b></div></div>';
      out += '<a class="btn red" data-act="logout">로그아웃</a><div class="note" style="margin-top:12px">라인 관리자 앱 v1</div>';
      return out;
    }
  };

  /* ===== 화면 안의 동작 (data-act) ===== */
  var act = {};
  act.retry = function () { GX.ui.refresh(); };
  act['more-ins'] = function (el, ctx) {
    el.setAttribute('disabled', ''); el.textContent = '불러오는 중…';
    Api.get(Views.inspect.query(ctx, 50, S.ins.items.length)).then(function (r) {
      S.ins.items = S.ins.items.concat(r.items); S.ins.total = r.total; GX.ui.refresh(true);
    }, function (e) { el.removeAttribute('disabled'); el.textContent = '더 보기 (50건)'; GX.ui.toast(e.message); });
  };
  act['resolve-open'] = function (el) {
    var id = el.dataset.id, x = S.alerts.items.filter(function (e) { return e.error_id === id; })[0];
    if (!x) return;
    var s = L.severity[x.severity] || ['gray', x.severity], dev = C.devices[x.device_id];
    GX.ui.sheet('<div class="grab"></div><h3>오류 해결 처리</h3><div style="margin:6px 0 12px"><span class="ch ' + s[0] + '">' + esc(s[1]) + '</span> <span style="font-size:12px;color:var(--sub)">' + esc(dev ? dev.name : x.device_id || '') + ' · ' + esc(x.error_code) + '</span></div>' +
      '<div style="font-size:13px;margin-bottom:12px">' + esc(x.description) + '</div><label class="field">조치 내용<textarea id="resolution" rows="3" maxlength="2000" placeholder="예: 케이블 재체결 후 영상 복구 확인"></textarea></label>' +
      '<p class="err" id="sheetErr" role="alert" hidden></p><div style="display:flex;gap:8px"><a class="btn line" data-act="sheet-close" style="flex:1">취소</a><button class="btn" id="resolveBtn" data-act="resolve-save" data-id="' + esc(id) + '" style="flex:1.4">해결 처리</button></div>');
  };
  act['resolve-save'] = function (el) {
    var text = (document.getElementById('resolution').value || '').trim(), err = document.getElementById('sheetErr');
    if (!text) { err.textContent = '조치 내용을 입력하세요.'; err.hidden = false; return; }
    el.setAttribute('disabled', ''); err.hidden = true;
    Api.request('/errors/' + encodeURIComponent(el.dataset.id) + '/resolve', { method: 'PATCH', body: { resolution: text } }).then(function () {
      GX.ui.closeSheet(); GX.ui.toast('해결 처리했습니다.'); GX.ui.refresh();
    }, function (e) {
      el.removeAttribute('disabled');
      err.textContent = e.status === 409 ? '이미 다른 내용으로 해결 처리된 오류입니다.' : e.status === 0 ? '서버에 연결할 수 없습니다. 잠시 후 다시 시도하세요.' : (e.message || '저장하지 못했습니다.');
      err.hidden = false;
    });
  };
  act['more-jobs'] = function (el, ctx) {
    el.setAttribute('disabled', ''); el.textContent = '불러오는 중…';
    Api.get(Views.jobs.query(ctx, 50, S.jobs.items.length)).then(function (r) {
      S.jobs.items = S.jobs.items.concat(r); S.jobs.more = r.length >= 50; GX.ui.refresh(true);
    }, function (e) { el.removeAttribute('disabled'); el.textContent = '더 보기 (50건)'; GX.ui.toast(e.message); });
  };
  act['sheet-close'] = function () { GX.ui.closeSheet(); };
  act['cam2-photo'] = function (el) {
    picked.kind = el.dataset.kind;
    Array.prototype.forEach.call(el.parentNode.children, function (a) { a.className = a === el ? 'on' : ''; });
    showPhoto('shotTop', el.dataset.id, '외관 검사 사진');
  };

  Views.act = act;
  Views.chip = chip; Views.esc = esc;
  GX.Views = Views;
})(window);
