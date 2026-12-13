import { defineConfig } from 'vitepress'
import { withMermaid } from 'vitepress-plugin-mermaid'
import sidebar from './sidebar.json'

export default withMermaid(defineConfig({
  lang: 'zh-CN',
  title: 'ZincXManager 架构技术文档',
  description: 'ZincXManager 的架构、协议、模块与插件说明',
  // 部署到子目录时用 ARCH_BASE=\"/sub/arch/\" npm run docs:build 可覆盖；默认输到 ZXMWeb/arch、按 /arch/ 挂载。
  base: process.env.ARCH_BASE || '/arch/',
  cleanUrls: false,
  appearance: true,
  outDir: '../../../ZXMWeb/arch',
  lastUpdated: false,
  markdown: {
    config(md) {
      const renderLink = md.renderer.rules.link_open
      md.renderer.rules.link_open = (tokens, index, options, env, renderer) => {
        if (tokens[index].attrGet('class') === 'header-anchor') {
          tokens[index].attrSet('aria-label', '章节永久链接')
        }
        return renderLink
          ? renderLink(tokens, index, options, env, renderer)
          : renderer.renderToken(tokens, index, options)
      }
    },
  },
  mermaid: {
    theme: 'default',
    securityLevel: 'strict',
  },
  themeConfig: {
    // 主站链接必须用绝对 URL，避免 VitePress 补上 /arch/。
    nav: [
      { text: '使用教程', link: '/guide/install' },
      { text: 'ZXMS 框架', link: '/zxms/01-overview' },
      { text: 'ZXMC 框架', link: '/zxmc/01-overview' },
      { text: 'ZXMM 框架', link: '/zxmm/01-overview' },
      { text: '插件参考', link: '/plugins/index' },
      { text: '文档中心', link: 'http://zxm.zincms.top/help.html' },
    ],
    sidebar,
    outline: { level: [2, 3], label: '本页目录' },
    search: {
      provider: 'local',
      options: {
        translations: {
          button: {
            buttonText: '搜索',
            buttonAriaLabel: '搜索文档',
          },
          modal: {
            noResultsText: '无结果，换个关键词重试',
            resetButtonTitle: '清除搜索',
            footer: {
              selectText: '选择',
              selectKeyAriaLabel: '确定',
              navigateText: '切换',
              navigateUpKeyAriaLabel: '向上',
              navigateDownKeyAriaLabel: '向下',
              closeText: '关闭',
              closeKeyAriaLabel: '退出',
            },
          },
        },
      },
    },
    skipToContentLabel: '跳到正文',
    docFooter: { prev: '上一节', next: '下一节' },
    returnToTopLabel: '回到顶部',
    sidebarMenuLabel: '目录',
    darkModeSwitchLabel: '深浅色',
  },
}))