// Mockup scaffolding: wraps <div id="page"> in the app shell (the sidebar as proposed) and applies ?theme=light|dark.
// body data-active = the current nav entry; data-alerts = open problems shown on the Alerts link; data-stage = a dialog page.
(() => {
  const theme = new URLSearchParams(location.search).get('theme') ?? 'light'
  document.documentElement.dataset.theme = theme
  const body = document.body
  if (body.dataset.stage !== undefined) return
  const active = body.dataset.active
  const alerts = Number(body.dataset.alerts ?? 0)
  const phone = window.innerWidth < 768
  const link = (id, icon, label, extra = '') =>
    `<a class="sidebar-btn${id === active ? ' active' : ''}" href="#"><span class="s-icon">${icon}</span><span class="s-label">${label}</span>${extra}</a>`
  const page = document.getElementById('page')
  const shell = document.createElement('div')
  shell.className = 'app-layout'
  shell.innerHTML = `
    <aside class="app-sidebar ${phone ? 'collapsed' : 'expanded'}">
      <div class="sidebar-fixed-top sidebar-head">
        <button type="button" class="sidebar-btn sidebar-toggle-btn"><span class="s-icon">☰</span><span class="s-label s-brand">ASync</span></button>
        <a class="version-pill" href="#">v0.1.10</a>
      </div>
      <nav class="sidebar-scroll">
        ${link('folders', '📁', 'Folders')}
        ${link('devices', '💻', 'Devices')}
        ${link('storage', '🗄️', 'Storage')}
        ${link('alerts', '🔔', 'Alerts', alerts ? `<span class="s-count">${alerts}</span>` : '')}
        <div class="sidebar-divider"></div>
        ${link('users', '👥', 'Users')}
      </nav>
      <div class="sidebar-fixed-bottom">
        <div class="sidebar-user hide-when-collapsed"><span class="s-user-name">Alice Moreau</span><span class="pill pill-accent">admin</span></div>
        ${link('account', '👤', 'Account')}
        <button type="button" class="sidebar-btn"><span class="s-icon">🚪</span><span class="s-label">Sign out</span></button>
        <button type="button" class="sidebar-btn"><span class="s-icon">${theme === 'dark' ? '🌙' : '☀️'}</span><span class="s-label">Theme: ${theme}</span></button>
      </div>
    </aside>
    <main class="app-main"><div class="page"></div></main>`
  body.prepend(shell)
  shell.querySelector('.page').append(...page.childNodes)
  page.remove()
})()
