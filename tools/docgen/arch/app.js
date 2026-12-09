(function () {
  'use strict';

  var DATA = null;
  var PAGE_BY_ID = {};
  var mainEl = document.getElementById('main');
  var treeEl = document.getElementById('tree');
  var metaEl = document.getElementById('meta');

  function el(tag, cls, text) {
    var n = document.createElement(tag);
    if (cls) n.className = cls;
    if (text != null) n.textContent = text;
    return n;
  }

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  }

  var TREE_KEY = 'zxm-arch-tree-v1';   // 与代码文档那套的 key 分开
  var openState = { ch: {}, pg: {} };

  function loadState() {
    try {
      var s = JSON.parse(localStorage.getItem(TREE_KEY) || '{}');
      openState.ch = s.ch || {};
      openState.pg = s.pg || {};
    } catch (e) { openState = { ch: {}, pg: {} }; }
  }

  function saveState() {
    try { localStorage.setItem(TREE_KEY, JSON.stringify(openState)); } catch (e) {}
  }

  function setOpen(li, on, caret) {
    li.classList.toggle('open', on);
    if (caret) caret.textContent = on ? '▾' : '▸';
  }

  function renderTree() {
    treeEl.innerHTML = '';
    var root = el('ol');
    DATA.tree.forEach(function (ch) {
      var li = el('li');
      var head = el('div', 'ch');
      var caret = el('span', 'caret', '▾');
      head.appendChild(caret);
      head.appendChild(el('span', null, ch.title));
      setOpen(li, openState.ch[ch.num] !== false, caret);
      head.addEventListener('click', function () {
        var on = !li.classList.contains('open');
        setOpen(li, on, caret);
        openState.ch[ch.num] = on;
        saveState();
      });
      li.appendChild(head);
      var kids = el('ol', 'kids');
      ch.pages.forEach(function (pg) {
        var li2 = el('li');
        var row = el('div', 'pg');
        var c2 = el('span', 'caret', openState.pg[pg.id] ? '▾' : '▸');
        row.appendChild(c2);
        row.appendChild(el('span', null, pg.title));
        row.dataset.pid = pg.id;
        setOpen(li2, !!openState.pg[pg.id], c2);
        row.addEventListener('click', function () {          // 点节名只开关，不跳转
          var on = !li2.classList.contains('open');
          setOpen(li2, on, c2);
          openState.pg[pg.id] = on;
          saveState();
        });
        li2.appendChild(row);
        var page = PAGE_BY_ID[pg.id];
        if (page && page.items.length) {
          var sub = el('ol', 'items');
          page.items.forEach(function (it) {
            var b = el('a', 'it', it.title);
            b.href = '#/' + it.id.replace(/\./g, '/');
            b.dataset.pid = pg.id;
            b.dataset.iid = it.id;
            sub.appendChild(el('li')).appendChild(b);
          });
          li2.appendChild(sub);
        }
        kids.appendChild(li2);
      });
      li.appendChild(kids);
      root.appendChild(li);
    });
    treeEl.appendChild(root);
  }

  function firstPath() {
    var ch = DATA.tree[0];
    return ch.pages[0].id.replace(/\./g, '/');
  }

  function markActive(pid, iid) {
    Array.prototype.forEach.call(treeEl.querySelectorAll('div.pg'), function (a) {
      a.classList.toggle('on', a.dataset.pid === pid);
    });
    Array.prototype.forEach.call(treeEl.querySelectorAll('a.it'), function (a) {
      a.classList.toggle('on', a.dataset.iid === iid && a.dataset.pid === pid);
    });
    // 当前节自动展开，深链接进来也能看见自己在哪
    treeEl.querySelectorAll('li').forEach(function (li) {
      var row = li.querySelector('div.pg.on');
      if (row) {
        var c2 = row.querySelector('.caret');
        setOpen(li, true, c2);
        openState.pg[row.dataset.pid] = true;
        saveState();
      }
    });
    treeEl.style.visibility = 'visible';
  }

  function pageView(pid, anchor) {
    var page = PAGE_BY_ID[pid];
    if (!page) return overview();
    mainEl.innerHTML = '';
    var box = el('div');
    var chap = DATA.tree.filter(function (c) { return c.num === page.chapter; })[0];
    box.appendChild(el('div', 'crumb', (chap ? chap.title : '') + ' / ' + page.title));
    box.appendChild(el('h1', null, page.title));
    if (page.intro) {
      var intro = el('div');
      intro.innerHTML = page.intro;
      box.appendChild(intro);
    }
    page.items.forEach(function (it) {
      var h = el('h2', null, it.title);
      h.id = it.id.replace(/\./g, '-');
      box.appendChild(h);
      var d = el('div');
      d.innerHTML = it.html;
      box.appendChild(d);
    });
    mainEl.appendChild(box);
    document.title = page.title + ' · ZincXManager';
    markActive(pid);
    if (anchor) {
      var target = document.getElementById(anchor.replace(/\./g, '-'));
      if (target) { target.scrollIntoView(); return; }
    }
    window.scrollTo(0, 0);
  }

  function route() {
    var raw = (location.hash || '').replace(/^#\/?/, '');
    document.body.classList.remove('nav');
    if (!raw) return go(firstPath(), true);
    var seg = raw.split('/');
    if (seg.length === 1) {
      var ch = DATA.tree.filter(function (c) { return c.num === parseInt(seg[0], 10); })[0];
      return go(ch ? ch.pages[0].id.replace(/\./g, '/') : firstPath(), true);
    }
    if (seg.length === 2) return pageView(seg[0] + '.' + seg[1]);
    return pageView(seg[0] + '.' + seg[1], seg[0] + '.' + seg[1] + '.' + seg[2]);
  }

  // 没有中间层：空 hash 或只点到章，都直接落到那一节。
  function go(path, replace) {
    var hash = '#/' + path;
    if (location.hash === hash) return pageView(path.replace(/\//g, '.'));
    if (replace && history.replaceState) {
      history.replaceState(null, '', hash);
      return pageView(path.replace(/\//g, '.'));
    }
    location.hash = hash;
  }

  document.getElementById('drawer').addEventListener('click', function () {
    document.body.classList.toggle('nav');
  });
  window.addEventListener('hashchange', route);

  function fail(msg) {
    mainEl.innerHTML = '';
    mainEl.appendChild(el('h1', null, '数据没载入'));
    mainEl.appendChild(el('p', null, msg));
    var a = el('a', null, '重新登录');
    a.href = 'login.php?next=/arch.php';
    mainEl.appendChild(a);
  }

  function boot() {
    if (window.ZXM_ARCH) return start(window.ZXM_ARCH);
    fetch('arch/data.php', { credentials: 'same-origin' })
      .then(function (r) {
        if (!r.ok) throw new Error('HTTP ' + r.status);
        return r.json();
      })
      .then(start)
      .catch(function () {
        fail('可能是登录状态过期，或者数据文件还没生成。');
      });
  }

  function start(data) {
    DATA = data;
    data.tree.forEach(function (ch) {
      ch.pages.forEach(function (pg) { PAGE_BY_ID[pg.id] = null; });
    });
    Object.keys(data.pages).forEach(function (k) { PAGE_BY_ID[k] = data.pages[k]; });
    if (metaEl) {
      metaEl.textContent = data.meta.chapters + ' 章 ' + data.meta.pages + ' 节 · ' +
        data.meta.protocols + ' 协议 · ' + data.meta.commands + ' 命令 · ' +
        data.meta.modules + ' 模块 · ' + data.meta.version;
    }
    renderTree();
    route();
  }

  boot();
})();