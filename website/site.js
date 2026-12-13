// Screenshot filters (toggle buttons with aria-pressed). Without JavaScript every screenshot stays visible.
(() => {
  const group = document.querySelector('.filters');
  const items = [...document.querySelectorAll('.gitem')];
  if (!group || !items.length) return;
  const buttons = [...group.querySelectorAll('button[data-filter]')];
  const status = document.getElementById('gallery-status');
  // counts come from the gallery itself, so a new screenshot never leaves a stale number; empty categories are hidden
  for (const b of buttons) {
    const n = b.dataset.filter === 'all' ? items.length : items.filter((i) => i.dataset.cat === b.dataset.filter).length;
    b.querySelector('span').textContent = String(n);
    b.hidden = n === 0;
  }
  group.hidden = false;

  const show = (filter) => {
    for (const b of buttons) b.setAttribute('aria-pressed', String(b.dataset.filter === filter));
    for (const item of items) item.hidden = filter !== 'all' && item.dataset.cat !== filter;
    // one short announcement instead of reading every caption that appears
    if (status) status.textContent = `${items.filter((i) => !i.hidden).length} screenshots shown`;
  };

  group.addEventListener('click', (event) => {
    const button = event.target.closest('button[data-filter]');
    if (button && group.contains(button)) show(button.dataset.filter);
  });
})();

// Theme: System → Light → Dark. The choice is stored only in this browser (localStorage); System follows the OS.
(() => {
  const button = document.getElementById('theme-toggle');
  if (!button) return;
  const order = ['system', 'light', 'dark'];
  const names = { system: 'System', light: 'Light', dark: 'Dark' };
  const stored = () => { try { return localStorage.getItem('ipm-theme'); } catch { return null; } };
  let current = order.includes(stored()) ? stored() : 'system'; // blocked storage: the choice lasts for this page only
  const apply = (theme) => {
    if (theme === 'system') delete document.documentElement.dataset.theme;
    else document.documentElement.dataset.theme = theme;
    button.querySelector('.theme-label').textContent = names[theme];
    button.setAttribute('aria-label', `Theme: ${names[theme]}. Change theme`);
  };
  button.hidden = false;
  apply(current);
  button.addEventListener('click', () => {
    current = order[(order.indexOf(current) + 1) % order.length];
    try { if (current === 'system') localStorage.removeItem('ipm-theme'); else localStorage.setItem('ipm-theme', current); } catch { /* storage blocked */ }
    apply(current);
  });
})();
