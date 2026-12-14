'use strict';
/* 앱 본체: 화면 이동, 상단 바/하단 탭, 연결 상태, 로그인, 실시간 이벤트에 따른 갱신. 설계서 2~4장 */
(function (g) {
  var GX = g.GX, Api = GX.Api, T = GX.T, RT = GX.RT, V = GX.Views, esc = V.esc;
  var $ = function (i) { return document.getElementById(i); };
  var A = { ctx: null, key: '', token: 0, unresolved: null, conn: true, lastOk: null, navCount: 0, loginMsg: '', retry: null, debounce: null };

  var TABS = [['home', '홈'], ['inspect', '검사'], ['jobs', '작업'], ['alerts', '알림'], ['more', '관리']];
  var ICON = {
    home: '<path d="M3 11l9-8 9 8v9a1 1 0 0 1-1 1h-5v-6H9v6H4a1 1 0 0 1-1-1z"/>',
    jobs: '<circle cx="12" cy="12" r="8.5"/><path d="M12 7v5.5l3.5 2"/>',
    inspect: '<path d="M9 6h11M9 12h11M9 18h11"/><path d="M3.5 6l1 1 2-2M3.5 12l1 1 2-2M3.5 18l1 1 2-2"/>',
    alerts: '<path d="M6 8a6 6 0 0 1 12 0c0 7 3 8 3 8H3s3-1 3-8"/><path d="M10 21a2 2 0 0 0 4 0"/>',
    more: '<path d="M4 6h16M4 12h16M4 18h16"/>'
  };
  var LOGO = '<span class="mk"><b>MOBLE</b><i></i></span>';

  /* ---------- 화면 이동 ---------- */
  function parseHash() {
    var raw = (location.hash || '').replace(/^#\/?/, ''), q = raw.split('?'), params = {};
    (q[1] || '').split('&').forEach(function (p) { if (!p) return; var kv = p.split('='); params[decodeURIComponent(kv[0])] = decodeURIComponent((kv[1] || '').replace(/\+/g, ' ')); });
    return { segs: (q[0] || 'home').split('/').map(decodeURIComponent), params: params, raw: raw };
  }
  function pickView(ctx) {
    if (!Api.session) return V.login;
    var s = ctx.segs[0];
    if (s === 'inspect') return ctx.segs[1] === 'cam2' && ctx.segs[3] ? V.cam2 : ctx.segs[1] ? V.detail : V.inspect;
    if (s === 'jobs') return ctx.segs[1] ? V.job : V.jobs;
    return { alerts: V.alerts, more: V.more, devices: V.devices }[s] || V.home;
  }
  function skeleton() { return '<div class="card"><div class="skel" style="width:40%"></div><div class="skel"></div><div class="skel" style="width:80%"></div></div><div class="card"><div class="skel" style="width:30%"></div><div class="skel"></div><div class="skel"></div></div>'; }
  function errBox(e) { return '<div class="card"><div class="empty"><b>' + (e.status === 0 ? '서버에 연결할 수 없습니다.' : '불러오지 못했습니다.') + '</b>' + esc(e.status === 0 ? '서버 PC와 같은 Wi-Fi에 연결되어 있는지 확인하세요.' : e.message) + '</div><a class="btn line sm" data-act="retry">다시 시도</a></div>'; }

  function render(keep) {
    var ctx = parseHash(); ctx.view = pickView(ctx); A.ctx = ctx;
    var view = ctx.view, token = ++A.token, same = keep && ctx.raw === A.key; A.key = ctx.raw;
    $('app').classList.toggle('nobar', !!view.noBar);
    renderTop(view, ctx); renderLines(view); renderTabs(view); renderConn();
    var content = $('content');
    if (!view.load) { content.innerHTML = view.render(null, ctx); if (ctx.view === V.login && A.loginMsg) { var m = $('loginErr'); m.textContent = A.loginMsg; m.hidden = false; } if (view.after) view.after(null, ctx); return; }
    if (!same) content.innerHTML = skeleton();
    var y = window.scrollY;
    view.load(ctx).then(function (data) {
      if (token !== A.token) return;
      content.innerHTML = view.render(data, ctx);
      window.scrollTo(0, same ? y : 0);
      if (view.after) view.after(data, ctx);
    }, function (e) {
      if (token !== A.token || e.status === 401) return;
      if (!same) content.innerHTML = errBox(e);                  // 이미 화면이 있으면 그대로 두고 배너로만 알린다
      else if (e.status !== 0) GX.ui.toast(e.message || '갱신하지 못했습니다.');
    });
  }

  function renderTop(view, ctx) {
    var title = view.title || (ctx.segs[1] || '');
    if (view === V.home) title = '기어 검사 ' + GX.Lines.current().name;
    if (view.noBar) { $('top').innerHTML = '<h1 style="text-align:center;color:var(--mut);font-weight:600;font-size:14px">관리자 로그인</h1>'; return; }
    $('top').innerHTML = (view.back ? '<button class="back" data-act="back" aria-label="뒤로">‹</button>' : LOGO) + '<h1>' + esc(title) + '</h1><span class="pill" id="pill"></span>';
    renderConn();
  }
  function renderLines(view) { // 상단 라인 선택 탭: 1호기(실제) + 가상 2~4호기
    var el = $('lines'), show = !view.noBar && !view.back;
    el.hidden = !show; $('app').classList.toggle('hasline', show);
    var cur = GX.Lines.current().id;
    el.innerHTML = GX.Lines.list.map(function (l) {
      return '<a class="ln' + (l.id === cur ? ' on' : '') + '" data-act="line" data-line="' + l.id + '">' + esc(l.name) + (l.virtual ? '<i>가상</i>' : '<i class="real">실제</i>') + '</a>';
    }).join('');
  }
  function renderTabs(view) {
    var t = $('tabs'); t.style.gridTemplateColumns = 'repeat(' + TABS.length + ',1fr)';
    t.innerHTML = TABS.map(function (x) {
      var n = x[0] === 'alerts' && A.unresolved > 0 ? '<span class="badge">' + (A.unresolved > 99 ? '99+' : A.unresolved) + '</span>' : '';
      return '<a class="tab' + (view.tab === x[0] ? ' on' : '') + '" href="#/' + x[0] + '" data-tab="' + x[0] + '"><svg viewBox="0 0 24 24">' + ICON[x[0]] + '</svg>' + x[1] + n + '</a>';
    }).join('');
  }
  function renderConn() { // 상단 표시, 끊김 배너, 내용 흐리게
    var pill = $('pill'), bad = !A.conn || RT.state === 'offline';
    if (pill) {
      var cls = bad ? 'bad' : RT.state === 'live' ? '' : RT.state === 'polling' ? 'poll' : 'wait';
      pill.className = 'pill ' + cls;
      pill.textContent = bad ? '● 서버 끊김' : RT.state === 'live' ? '● 실시간' : RT.state === 'polling' ? '● 5초 갱신' : '● 연결 중';
    }
    $('banner').innerHTML = bad && Api.session ? '<div class="banner">서버에 연결할 수 없습니다 · 마지막 갱신 ' + T.hms(A.lastOk) + ' · 자동으로 다시 연결합니다</div>' : '';
    $('screen').classList.toggle('dim', bad && !!Api.session);
  }
  function setConn(ok) {
    if (ok) A.lastOk = new Date();
    if (ok === A.conn) return;
    A.conn = ok; renderConn();
    if (!ok) { if (!A.retry) A.retry = setInterval(function () { if (!document.hidden) render(true); }, 8000); }
    else { clearInterval(A.retry); A.retry = null; render(true); }
  }

  /* ---------- 화면 위 보조 요소 ---------- */
  GX.ui = {
    setBadge: function (n) { if (A.unresolved === n) return; A.unresolved = n; if (A.ctx) renderTabs(A.ctx.view); },
    refresh: function (keep) { render(keep !== false ? true : false); },
    sheet: function (html) { $('sheetbg').innerHTML = '<div class="sheet">' + html + '</div>'; $('sheetbg').hidden = false; },
    closeSheet: function () { $('sheetbg').hidden = true; $('sheetbg').innerHTML = ''; },
    toast: function (msg) { var el = $('toast'); el.textContent = msg; el.hidden = false; clearTimeout(GX.ui._t); GX.ui._t = setTimeout(function () { el.hidden = true; }, 2200); }
  };
  function refreshBadge() { Api.get('/errors' + Api.q({ unresolved_only: 'true', limit: 200 })).then(function (l) { GX.ui.setBadge(l.length); }, function () {}); }

  /* ---------- 실시간 이벤트 -> 필요한 화면만 갱신 ---------- */
  function onEvents(items) {
    var kinds = {}, ids = {};
    items.forEach(function (i) { kinds[i.kind] = 1; ids[i.entity_id] = 1; if (i.payload && i.payload.inspection_id) ids[i.payload.inspection_id] = 1; });
    var has = function (arr) { return arr.some(function (k) { return kinds[k]; }); };
    // CAM2 검사 기록·사진이 새로 들어왔는지 (상단 결과는 PC 이벤트로, 판정과 사진은 전용 알림으로 온다)
    var cam2 = has(['CAM2_INSPECTION', 'CAM2_IMAGE_STORED']) || items.some(function (i) { return i.kind === 'PC_EVENT' && i.payload && i.payload.stage === '검사'; });
    if (has(['ERROR_RECORDED', 'ERROR_RESOLVED'])) refreshBadge();
    var c = A.ctx, seg = c.segs[0], need = false;
    if (!Api.session) return;
    if (seg === 'home') need = cam2 || has(['INSPECTION_STARTED', 'INSPECTION_COMPLETED', 'ERROR_RECORDED', 'ERROR_RESOLVED', 'DEVICE_REPORTED', 'DEVICE_REGISTERED', 'DEVICE_RECOVERY', 'PC_EVENT', 'JOB_UPDATE']);
    else if (seg === 'jobs' && c.segs[1]) need = !!ids[c.segs[1]] && has(['JOB_UPDATE']);
    else if (seg === 'jobs') need = has(['JOB_UPDATE']);
    else if (seg === 'inspect' && c.segs[1] === 'cam2') need = cam2;
    else if (seg === 'inspect' && c.segs[1]) need = !!ids[c.segs[1]] && has(['INSPECTION_COMPLETED', 'IMAGE_STORED']) || has(['DEFECT_LOCATION']);
    else if (seg === 'inspect') need = cam2 || has(['INSPECTION_STARTED', 'INSPECTION_COMPLETED']);
    else if (seg === 'alerts') need = has(['ERROR_RECORDED', 'ERROR_RESOLVED', 'DEVICE_REPORTED', 'DEVICE_RECOVERY']);
    else if (seg === 'devices') need = has(['DEVICE_REPORTED', 'DEVICE_REGISTERED', 'DEVICE_RECOVERY']);
    if (!need) return;
    clearTimeout(A.debounce);
    A.debounce = setTimeout(function () {
      var ae = document.activeElement;
      if (!$('sheetbg').hidden || (ae && (ae.tagName === 'INPUT' || ae.tagName === 'TEXTAREA'))) return; // 입력 중에는 화면을 바꾸지 않는다
      render(true);
    }, 400);
  }
  function startRealtime() { RT.start(onEvents, function () { renderConn(); if (A.ctx && A.ctx.view === V.more) render(true); }); }

  /* ---------- 로그인 / 세션 ---------- */
  Api.onNetwork = setConn;
  Api.onUnauthorized = function (msg) {
    if (!Api.session) return;
    Api.saveSession(null); RT.stop(); A.loginMsg = '세션이 만료되었습니다. 다시 로그인하세요.';
    A.conn = true; A.unresolved = null; GX.ui.closeSheet(); location.hash = '#/login'; render();
  };
  function doLogin(form) {
    var u = form.username.value.trim(), p = form.password.value, err = $('loginErr'), btn = $('loginBtn');
    if (!u || !p) { err.textContent = '아이디와 비밀번호를 입력하세요.'; err.hidden = false; return; }
    btn.disabled = true; btn.textContent = '로그인 중…'; err.hidden = true;
    Api.login(u, p).then(function (s) {
      if (s.role !== 'ADMIN') return Api.logout().then(function () { throw { status: -1 }; });
      GX.store.set('gear_admin_last_user', u); A.loginMsg = ''; A.navCount = 0;
      startRealtime(); refreshBadge(); location.hash = '#/home'; render();
    }).catch(function (e) {
      btn.disabled = false; btn.textContent = '로그인';
      err.textContent = e.status === -1 ? '관리자(ADMIN) 계정만 사용할 수 있습니다.' : e.status === 401 ? '아이디 또는 비밀번호가 올바르지 않습니다.' : e.status === 422 ? '입력 형식이 올바르지 않습니다.' : (e.message || '로그인하지 못했습니다.');
      err.hidden = false;
    });
  }
  function doLogout() { Api.logout().then(function () { RT.stop(); A.loginMsg = ''; A.unresolved = null; location.hash = '#/login'; render(); }); }
  function goBack(view) { if (A.navCount > 0) history.back(); else location.hash = view.back || '#/home'; }

  /* ---------- 입력 처리 (한 곳에서 위임) ---------- */
  document.addEventListener('click', function (ev) {
    if (ev.target === $('sheetbg')) { GX.ui.closeSheet(); return; }
    var el = ev.target.closest('[data-act]'); if (!el) return;
    var name = el.dataset.act;
    if (name === 'logout') doLogout();
    else if (name === 'back') goBack(A.ctx.view);
    else if (name === 'line') {
      if (el.dataset.line === GX.Lines.current().id) return;
      GX.Lines.set(el.dataset.line); A.unresolved = null; GX.ui.closeSheet();
      if (location.hash !== '#/home') location.hash = '#/home'; else render();
      if (!GX.Lines.isVirtual()) refreshBadge(); else Api.get('/errors?unresolved_only=true&limit=200').then(function (l) { GX.ui.setBadge(l.length); });
    }
    else if (V.act[name]) V.act[name](el, A.ctx);
  });
  document.addEventListener('submit', function (ev) { if (ev.target.id === 'loginForm') { ev.preventDefault(); doLogin(ev.target); } });
  document.addEventListener('keydown', function (ev) {
    if (ev.target.id === 'q' && ev.key === 'Enter') {
      var f = (A.ctx.params.f || 'ALL'), q = ev.target.value.trim();
      location.hash = '#/inspect?f=' + f + (q ? '&q=' + encodeURIComponent(q) : ''); ev.target.blur();
    }
  });
  window.addEventListener('hashchange', function () { A.navCount += 1; GX.ui.closeSheet(); render(); });
  document.addEventListener('visibilitychange', function () { if (!document.hidden && Api.session) { RT.resume(); render(true); } });

  /* ---------- 시작 ---------- */
  var s = Api.loadSession();
  if (s && s.role === 'ADMIN') {
    if (!location.hash || location.hash === '#/login') history.replaceState(null, '', '#/home');
    startRealtime(); refreshBadge();
  } else { Api.saveSession(null); history.replaceState(null, '', '#/login'); }
  render();
})(window);
