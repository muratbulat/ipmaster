// Screenshot filters (toggle buttons with aria-pressed). Without JavaScript every screenshot stays visible.
(() => {
  const group = document.querySelector('.filters');
  const items = [...document.querySelectorAll('.gitem')];
  if (!group || !items.length) return;
  const buttons = [...group.querySelectorAll('button[data-filter]')];
  const status = document.getElementById('gallery-status');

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
