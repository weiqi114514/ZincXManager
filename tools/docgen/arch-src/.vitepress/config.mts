import { defineConfig } from 'vitepress'
import sidebar from './sidebar.json'

export default defineConfig({
  lang: 'zh-CN',
  title: 'ZincXManager 架构技术文档',
  description: 'ZincXManager 的架构、协议、模块与插件说明',
  // 部署到子目录时用 ARCH_BASE=\"/sub/arch/\" npm run docs:build 可覆盖；默认输到 ZXMWeb/arch、按 /arch/ 挂载。
  base: process.env.ARCH_BASE || '/arch/',
  cleanUrls: false,
  appearance: true,
  outDir: `../../../${process.env.ZXM_SITE_ROOT || 'ZXMWeb'}/arch`,
  lastUpdated: false,
  themeConfig: {
    sidebar,
    outline: { level: [2, 3], label: '本页目录' },
    search: { provider: 'local' },
    docFooter: { prev: '上一节', next: '下一节' },
    returnToTopLabel: '回到顶部',
    sidebarMenuLabel: '目录',
    darkModeSwitchLabel: '深浅色',
  },
})