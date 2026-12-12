import DefaultTheme from 'vitepress/theme'
import './custom.css'

export default {
  extends: DefaultTheme,
  enhanceApp() {
    if (typeof window === 'undefined') return

    // 同页锚点只触发 hashchange，点击原按钮以同步抽屉状态和滚动锁。
    window.addEventListener('hashchange', () => {
      const sidebar = document.querySelector('.VPSidebar.open')
      if (sidebar) {
        document.querySelector<HTMLElement>('.VPBackdrop')?.click()
        return
      }
      const burger = document.querySelector<HTMLButtonElement>(
        '.VPNavBarHamburger[aria-expanded="true"]',
      )
      if (burger) {
        burger.click()
        return
      }
      document.querySelector<HTMLButtonElement>(
        '.VPLocalNavOutlineDropdown > button.open',
      )?.click()
    }, { passive: true })
  },
}