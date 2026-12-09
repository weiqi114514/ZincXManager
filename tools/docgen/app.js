/* ZXM 技术文档前端：三条 hash 路由
   #/            65 个模块（按 11 个导航分区归组，可搜索）
   #/m/<模块号>   模块页：① 这个模块本身的类 ② 它调用的类 ③ 子模块
   #/t/<类型键>   类页：属性 / 字段 / 函数 + 与旧页的差异标注
   #/old        旧页搬过来的手写内容     #/l/<块id>  单个块
   #/s/<词>     搜索结果                #/u  未归入任何模块的类
   由 tools/docgen/gen-tech.py 生成的数据驱动，逻辑改动请改本文件后重跑生成器。 */
(function () {
  'use strict';

  var D = null;
  var TYPES = {};
  var BYMOD = {};
  var CALLEDBY = {};
  var app = document.getElementById('app');
  var crumbs = document.getElementById('crumbs');
  var hint = document.getElementById('hint');
  var qbox = document.getElementById('q');

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function typ(key) { return TYPES[key]; }

  function linkType(key, label) {
    var t = typ(key);
    if (!t) { return '<span class="dead">' + esc(label || key) + '</span>'; }
    return '<a href="#/t/' + encodeURIComponent(key) + '">' + esc(label || t.name) + '</a>';
  }

  function linkModule(id, label) {
    var m = modOf(id);
    if (!m) { return '<span class="dead">' + esc(label || id) + '</span>'; }
    return '<a href="#/m/' + encodeURIComponent(id) + '">' + esc(label || m.title) + '</a>';
  }

  function modOf(id) {
    for (var i = 0; i < D.modules.length; i++) { if (D.modules[i].id === id) { return D.modules[i]; } }
    return null;
  }

  /* 差异标注：text = 实词句不同（红），space = 只差空格（灰），new = 旧页没有 */
  function summaryBlock(m, emptyText, hideNew) {
    var out = '<div class="sum">' + (m.summary ? esc(m.summary) : '<i class="muted">' + esc(emptyText || '（源码里没写注释）') + '</i>') + '</div>';
    if (m.diff === 'text') {
      out += '<div class="old"><b>旧页：</b>' + esc(m.summaryOld) + '</div>';
    } else if (m.diff === 'space') {
      out += '<div class="old soft">旧页文字与此相同，只差空格</div>';
    } else if (m.diff === 'new' && !hideNew) {
      out += '<div class="old soft">旧页没有这一条</div>';
    }
    return out;
  }

  function diffTag(d) {
    if (d === 'text') { return '<span class="tag bad" title="源码注释与旧页写法不同，类页里给出旧页原文">旧页不同</span>'; }
    if (d === 'space') { return '<span class="tag mute" title="只差空格">差空格</span>'; }
    if (d === 'new') { return '<span class="tag mute">新增</span>'; }
    return '';
  }

  function memberCount(t) { return t.methods.length + t.props.length + t.fields.length; }

  /* ---------- 首页：65 个模块 ---------- */
  function renderIndex() {
    var mods = D.modules;
    var navs = mods.filter(function (m) { return !m.parent; });
    var html = [];
    var st = D.meta.stats, os = D.meta.oldStats;
    html.push('<section class="stats">' +
      '<div><b>' + st.modules + '</b><span>模块</span></div>' +
      '<div><b>' + st.types + '</b><span>类型（旧页 ' + os.classes + '）</span></div>' +
      '<div><b>' + st.methods + '</b><span>函数（旧页 ' + os.methods + '）</span></div>' +
      '<div><b>' + st.props + '</b><span>属性（旧页 ' + os.props + '）</span></div>' +
      '<div><b>' + st.fields + '</b><span>字段（旧页 ' + os.fields + '）</span></div>' +
      '<div><b>' + st.summaries + '</b><span>条介绍文字</span></div>' +
      '</section>');
    html.push('<p class="hintline">介绍文字取自源码 <code>/// &lt;summary&gt;</code>；与旧页写法不同的，类页里直接给出旧页原文。' +
      '统计口径：旧页 ' + (D.meta.diffStat['文字一致'] || 0) + ' 条一致、' +
      (D.meta.diffStat['只差空格'] || 0) + ' 条只差空格、' +
      (D.meta.diffStat['文字有差异'] || 0) + ' 条实词句不同、' +
      (D.meta.diffStat['旧页没有'] || 0) + ' 条旧页没有。' +
      ' <a href="#/old">旧页搬过来的手写内容（' + D.legacy.length + ' 块）</a></p>');

    navs.forEach(function (m) {
      var kids = m.children.map(modOf).filter(Boolean);
      html.push('<section class="navgroup" id="' + esc(m.id) + '">');
      html.push('<h2>' + linkModule(m.id) + ' <span class="mono sub">' + esc(m.id) + '</span>' +
        (m.locked ? ' <span class="tag mute">锁死</span>' : '') +
        ' <span class="cnt">' + m.own.length + ' 类</span></h2>');
      html.push('<div class="cards">');
      if (m.own.length) { html.push(card(m)); }
      kids.forEach(function (k) { html.push(card(k)); });
      html.push('</div></section>');
    });
    var rest = mods.filter(function (m) { return !modOf(m.parent); });
    var orphan = rest.filter(function (m) { return m.parent && !modOf(m.parent); });
    if (orphan.length) {
      html.push('<section class="navgroup"><h2>父模块不存在的（数据异常）</h2><div class="cards">');
      orphan.forEach(function (m) { html.push(card(m)); });
      html.push('</div></section>');
    }
    var unbound = D.types.filter(function (t) { return !t.module; });
    if (unbound.length) {
      html.push('<p class="hintline">还有 <a href="#/u">' + unbound.length + ' 个类没有绑定模块号</a>（工具类、契约类）。</p>');
    }
    app.innerHTML = html.join('');

    function card(m) {
      return '<a class="card" href="#/m/' + encodeURIComponent(m.id) + '">' +
        '<b>' + esc(m.title) + '</b>' +
        '<span class="mono">' + esc(m.id) + '</span>' +
        '<em>' + m.own.length + ' 类' + (m.children.length ? ' · ' + m.children.length + ' 卡片' : '') + '</em>' +
        (m.defaultOn ? '' : '<i class="tag mute">默认关</i>') +
        '</a>';
    }
  }

  /* ---------- 模块页 ---------- */
  function renderModule(id) {
    var m = modOf(id);
    if (!m) { app.innerHTML = '<p class="err">没有这个模块号：' + esc(id) + '。<a href="#/">回模块列表</a></p>'; return; }
    setCrumbs([['#/', '模块'], ['', m.title]]);
    var own = m.own.map(typ).filter(Boolean);
    var html = [];
    html.push('<h1>' + esc(m.title) + ' <span class="mono sub">' + esc(m.id) + '</span></h1>');
    html.push('<p class="meta">' + (m.parent ? '属于 ' + linkModule(m.parent) + ' · ' : '一级模块 · ') +
      (m.locked ? '锁死（控制台不可关） · ' : '') +
      (m.defaultOn ? '默认开' : '默认关') +
      (m.legacy ? ' · 旧键 ' + esc(m.legacy) : '') + '</p>');

    /* ① 本身的类 */
    html.push('<h2>① 这个模块本身的类 <span class="cnt">' + own.length + '</span></h2>');
    if (!own.length) {
      html.push('<p class="muted">该模块暂无专属类。</p>');
    } else {
      html.push('<table class="grid"><thead><tr><th>类 / 结构</th><th>访问</th><th>文件</th><th>介绍</th></tr></thead><tbody>');
      own.forEach(function (t) {
        html.push('<tr><td>' + linkType(t.key) + ' ' + diffTag(t.diff) + '</td>' +
          '<td class="mono">' + esc(t.modifiers) + '</td>' +
          '<td class="mono muted">' + esc(t.file) + '</td>' +
          '<td>' + (t.summary ? esc(t.summary) : '<i class="muted">（没写注释）</i>') + '</td></tr>');
      });
      html.push('</tbody></table>');
    }

    /* ② 它调用的类：own 里所有类型的引用，一层，不递归 */
    var same = [], other = {}, amb = [];
    own.forEach(function (t) {
      t.refs.forEach(function (r) {
        if (!r.key) { amb.push(r); return; }
        var target = typ(r.key);
        if (!target) { return; }
        if (target.module === m.id) { if (same.indexOf(r.key) < 0) { same.push(r.key); } return; }
        var k = target.module || '';
        other[k] = other[k] || [];
        if (other[k].indexOf(r.key) < 0) { other[k].push(r.key); }
      });
    });
    var modKeys = Object.keys(other).sort(function (a, b) {
      return other[b].length - other[a].length;
    });
    var total = modKeys.reduce(function (n, k) { return n + other[k].length; }, 0);
    html.push('<h2>② 它调用的类 <span class="cnt">' + total + ' 个 · 跨 ' + modKeys.length + ' 个模块</span></h2>');
    if (!total) {
      html.push('<p class="muted">这个模块的类没引用别的模块的类。</p>');
    } else {
      modKeys.forEach(function (k) {
        html.push('<h3>' + (k ? linkModule(k) : '<span class="muted">未绑定模块</span>') +
          ' <span class="mono sub">' + esc(k || '—') + '</span> <span class="cnt">' + other[k].length + '</span></h3>');
        html.push('<div class="chips">');
        other[k].forEach(function (key) { html.push('<span class="chip">' + linkType(key) + '</span>'); });
        html.push('</div>');
      });
    }
    if (same.length) {
      html.push('<h3>同模块内互调 <span class="cnt">' + same.length + '</span></h3><div class="chips">');
      same.forEach(function (key) { html.push('<span class="chip">' + linkType(key) + '</span>'); });
      html.push('</div>');
    }
    if (amb.length) {
      html.push('<h3>重名、没法自动判定 <span class="cnt">' + amb.length + '</span></h3><div class="chips">');
      amb.forEach(function (r) {
        html.push('<span class="chip dead" title="' + esc(r.n + ' 个同名类型') + '">' + esc(r.name) + '</span>');
      });
      html.push('</div>');
    }

    /* ③ 子模块 */
    if (m.children.length) {
      html.push('<h2>③ 子模块（卡片） <span class="cnt">' + m.children.length + '</span></h2><div class="cards">');
      m.children.map(modOf).filter(Boolean).forEach(function (k) {
        html.push('<a class="card small" href="#/m/' + encodeURIComponent(k.id) + '"><b>' + esc(k.title) +
          '</b><span class="mono">' + esc(k.id) + '</span><em>' + k.own.length + ' 类</em></a>');
      });
      html.push('</div>');
    }
    app.innerHTML = html.join('');
  }

  /* ---------- 类页 ---------- */
  function renderType(key) {
    var t = typ(key);
    if (!t) { app.innerHTML = '<p class="err">没有这个类：' + esc(key) + '。<a href="#/">回模块列表</a></p>'; return; }
    setCrumbs([['#/', '模块'], t.module ? ['#/m/' + encodeURIComponent(t.module), (modOf(t.module) || {}).title || t.module] : null, ['', t.name]].filter(Boolean));
    var html = [];
    html.push('<h1>' + esc(t.name) + ' <span class="mono sub">' + esc(t.kind) + '</span> ' + diffTag(t.diff) + '</h1>');
    html.push('<p class="meta mono">' + esc(t.file) + ':' + t.line + ' · ' + esc(t.program) + ' · ' + esc(t.namespace) + '</p>');
    html.push('<p class="meta">' + esc(t.modifiers) + (t.base ? ' · 基类型 ' + esc(t.base) : '') +
      ' · ' + (t.module ? '模块 ' + linkModule(t.module) : '未绑定模块') +
      (t.oldCounts && t.oldCounts.methods ? ' · 旧页 ' + t.oldCounts.props + ' 属性 / ' + t.oldCounts.fields + ' 字段 / ' + t.oldCounts.methods + ' 函数' : '') + '</p>');
    html.push(summaryBlock(t));

    var props = t.props.concat(t.fields.map(function (f) { f.__field = true; return f; }));
    if (props.length) {
      html.push('<h2>属性与字段 <span class="cnt">' + t.props.length + ' 属性 / ' + t.fields.length + ' 字段</span></h2>');
      html.push('<table class="grid"><thead><tr><th>成员</th><th>类型</th><th>访问</th><th>类别</th><th>介绍</th></tr></thead><tbody>');
      props.forEach(function (p) {
        html.push('<tr><td class="mono">' + esc(p.name) + ' ' + diffTag(p.diff) + '</td>' +
          '<td class="mono">' + esc(p.type) + '</td>' +
          '<td class="mono muted">' + esc(p.modifiers) + '</td>' +
          '<td>' + (p.__field ? '字段' : '属性') + '</td>' +
          '<td>' + summaryBlock(p, '（没写注释）', t.diff === 'new') + '</td></tr>');
      });
      html.push('</tbody></table>');
    }

    if (t.methods.length) {
      html.push('<h2>函数 <span class="cnt">' + t.methods.length + '</span></h2>');
      html.push('<table class="grid"><thead><tr><th>函数</th><th>返回</th><th>访问</th><th>参数</th><th>介绍</th></tr></thead><tbody>');
      t.methods.forEach(function (f) {
        var ps = f.params.map(function (p) {
          return '<span class="mono">' + esc(p.name) + '</span>' + (p.type ? ' <span class="mono muted">: ' + esc(p.type) + '</span>' : '') +
            (p.default ? ' <span class="mono muted">= ' + esc(p.default) + '</span>' : '');
        }).join('<br>');
        html.push('<tr><td class="mono">' + esc(f.name) + '() ' + diffTag(f.diff) + '</td>' +
          '<td class="mono">' + esc(f.returns) + '</td>' +
          '<td class="mono muted">' + esc(f.modifiers) + '</td>' +
          '<td class="params">' + (ps || '<span class="muted">—</span>') + '</td>' +
          '<td>' + summaryBlock(f, '（没写注释）', t.diff === 'new') + '</td></tr>');
      });
      html.push('</tbody></table>');
    }

    /* 调用关系 */
    if (t.refs && t.refs.length) {
      html.push('<h2>这个类用到的类 <span class="cnt">' + t.refs.length + '</span></h2><div class="chips">');
      t.refs.forEach(function (r) {
        html.push('<span class="chip' + (r.key ? '' : ' dead') + '">' + (r.key ? linkType(r.key) : esc(r.name) + '<i class="muted"> 重名</i>') + '</span>');
      });
      html.push('</div>');
    }
    var by = CALLEDBY[t.key] || [];
    if (by.length) {
      html.push('<h2>谁用到它 <span class="cnt">' + by.length + '</span></h2><div class="chips">');
      by.forEach(function (k) { html.push('<span class="chip">' + linkType(k) + '</span>'); });
      html.push('</div>');
    }
    app.innerHTML = html.join('');
  }

  /* ---------- 旧页搬运内容 ---------- */
  function renderOld() {
    setCrumbs([['#/', '模块'], ['', '旧页手写内容']]);
    var html = ['<h1>旧页搬过来的手写内容 <span class="cnt">' + D.legacy.length + ' 块</span></h1>',
      '<p class="hintline">原文照搬，没有改写；代码自动生成的三张表（类总表 / 属性与字段 / 函数）已由上文的模块页与类页接管。</p>'];
    D.legacy.forEach(function (l) {
      html.push('<h2 id="' + esc(l.id) + '">' + esc(l.title) + ' <a class="mono sub" href="#/l/' + encodeURIComponent(l.id) + '">单独看</a></h2>');
      html.push('<div class="legacy">' + l.html + '</div>');
    });
    app.innerHTML = html.join('');
  }

  function renderLegacy(id) {
    var l = null;
    for (var i = 0; i < D.legacy.length; i++) { if (D.legacy[i].id === id) { l = D.legacy[i]; } }
    if (!l) { app.innerHTML = '<p class="err">没有这一块：' + esc(id) + '。<a href="#/old">回旧页内容</a></p>'; return; }
    setCrumbs([['#/', '模块'], ['#/old', '旧页手写内容'], ['', l.title]]);
    app.innerHTML = '<h1>' + esc(l.title) + '</h1><div class="legacy">' + l.html + '</div>';
  }

  /* ---------- 搜索 ---------- */
  function renderSearch(q) {
    q = (q || '').toLowerCase();
    var ms = D.modules.filter(function (m) {
      return m.id.toLowerCase().indexOf(q) >= 0 || m.title.toLowerCase().indexOf(q) >= 0;
    });
    var ts = D.types.filter(function (t) {
      if (t.name.toLowerCase().indexOf(q) >= 0) { return true; }
      if (t.file.toLowerCase().indexOf(q) >= 0) { return true; }
      var all = t.methods.concat(t.props, t.fields);
      for (var i = 0; i < all.length; i++) {
        if (all[i].name.toLowerCase().indexOf(q) >= 0) { return true; }
      }
      return false;
    });
    var html = ['<h1>搜「' + esc(q) + '」<span class="cnt">' + ms.length + ' 模块 · ' + ts.length + ' 类</span></h1>'];
    if (ms.length) {
      html.push('<h2>模块</h2><div class="cards">');
      ms.forEach(function (m) {
        html.push('<a class="card small" href="#/m/' + encodeURIComponent(m.id) + '"><b>' + esc(m.title) +
          '</b><span class="mono">' + esc(m.id) + '</span><em>' + m.own.length + ' 类</em></a>');
      });
      html.push('</div>');
    }
    if (ts.length) {
      html.push('<h2>类</h2><table class="grid"><thead><tr><th>类</th><th>模块</th><th>文件</th></tr></thead><tbody>');
      ts.slice(0, 300).forEach(function (t) {
        html.push('<tr><td>' + linkType(t.key) + '</td><td>' + (t.module ? linkModule(t.module) : '<span class="muted">—</span>') +
          '</td><td class="mono muted">' + esc(t.file) + '</td></tr>');
      });
      html.push('</tbody></table>');
    }
    if (!ms.length && !ts.length) { html.push('<p class="muted">没搜到。换个词试试，比如 <code>ChatBridge</code>、<code>msg</code>、<code>LoginConfirm</code>。</p>'); }
    app.innerHTML = html.join('');
  }

  function renderUnbound() {
    setCrumbs([['#/', '模块'], ['', '未绑定模块的类']]);
    var us = D.types.filter(function (t) { return !t.module; });
    var html = ['<h1>未绑定模块的类 <span class="cnt">' + us.length + '</span></h1>',
      '<p class="hintline">这些类没有用 <code>base(ModuleIds.X)</code> 绑模块号（工具类、数据类、契约类），所以不出现在任何模块页里。</p>',
      '<table class="grid"><thead><tr><th>类</th><th>程序</th><th>文件</th><th>介绍</th></tr></thead><tbody>'];
    us.forEach(function (t) {
      html.push('<tr><td>' + linkType(t.key) + '</td><td>' + esc(t.program) + '</td><td class="mono muted">' + esc(t.file) +
        '</td><td>' + (t.summary ? esc(t.summary) : '<i class="muted">—</i>') + '</td></tr>');
    });
    html.push('</tbody></table>');
    app.innerHTML = html.join('');
  }

  function setCrumbs(items) {
    crumbs.innerHTML = items.map(function (it) {
      return it[0] ? '<a href="' + it[0] + '">' + esc(it[1]) + '</a>' : '<span>' + esc(it[1]) + '</span>';
    }).join(' <i class="sep">›</i> ');
  }

  /* ---------- 路由 ---------- */
  function route() {
    var h = (location.hash || '#/').replace(/^#/, '');
    var p = h.split('/').filter(function (x) { return x.length; });
    window.scrollTo(0, 0);
    crumbs.innerHTML = '';
    if (!p.length) { renderIndex(); return; }
    var k = p[0], v = p.slice(1).join('/');
    if (k === 'm') { renderModule(decodeURIComponent(v)); return; }
    if (k === 't') { renderType(decodeURIComponent(v)); return; }
    if (k === 'old') { renderOld(); return; }
    if (k === 'l') { renderLegacy(decodeURIComponent(v)); return; }
    if (k === 's') { renderSearch(decodeURIComponent(v)); return; }
    if (k === 'u') { renderUnbound(); return; }
    renderIndex();
  }

  function boot(data) {
    D = data;
    D.types.forEach(function (t) {
      TYPES[t.key] = t;
      CALLEDBY[t.key] = [];
    });
    D.types.forEach(function (t) {
      (t.refs || []).forEach(function (r) {
        if (r.key && CALLEDBY[r.key] && CALLEDBY[r.key].indexOf(t.key) < 0) { CALLEDBY[r.key].push(t.key); }
      });
    });
    var st = D.meta.stats;
    hint.textContent = st.modules + ' 模块 · ' + st.types + ' 类 · ' + st.methods + ' 函数 · ' +
      (st.props + st.fields) + ' 属性与字段';
    var timer = null;
    qbox.addEventListener('input', function () {
      var v = qbox.value.trim();
      clearTimeout(timer);
      timer = setTimeout(function () {
        if (!v) { location.hash = '#/'; return; }
        location.hash = '#/s/' + encodeURIComponent(v);
      }, 180);
    });
    window.addEventListener('hashchange', route);
    route();
  }

  function fail(msg) {
    app.innerHTML = '<p class="err">数据没载入（' + esc(msg) + '）。<a href="login.php?next=/tech.php">重新登录</a>后再来。</p>';
  }

  if (window.ZXM_DOC) { boot(window.ZXM_DOC); return; }
  fetch('tech/data.php', { credentials: 'same-origin' })
    .then(function (r) {
      if (!r.ok) { throw new Error('HTTP ' + r.status); }
      return r.text();
    })
    .then(function (txt) {
      try { return JSON.parse(txt); } catch (e) { throw new Error('返回的不是数据，登录状态可能过期'); }
    })
    .then(boot)
    .catch(function (e) { fail(e.message); });
})();