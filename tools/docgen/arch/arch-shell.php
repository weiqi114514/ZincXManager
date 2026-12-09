<?php require __DIR__ . '/auth.php'; zxm_require(); ?>
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>ZincXManager 架构技术文档</title>
<link rel="stylesheet" href="arch/app.css">
</head>
<body>
<header class="top">
  <button id="drawer" class="drawer-btn" aria-label="目录">☰</button>
  <span class="brand">ZincXManager 架构技术文档</span>
  <span id="meta" class="meta"></span>
  <a class="back" href="tech.php">代码文档</a>
</header>
<div class="wrap">
  <aside id="tree" class="tree" aria-label="目录"></aside>
  <main id="main" class="main"><p class="empty">正在载入⋯⋯</p></main>
</div>
<script src="arch/app.js"></script>
</body>
</html>