const root = document.documentElement;
const toggle = document.getElementById('themeToggle');
const icon = document.getElementById('themeIcon');

const saved = localStorage.getItem('fpkgz-theme');
if (saved === 'light' || saved === 'dark') root.dataset.theme = saved;

function syncIcon() {
  icon.textContent = root.dataset.theme === 'light' ? '☀' : '☾';
}
syncIcon();

toggle.addEventListener('click', () => {
  const next = root.dataset.theme === 'light' ? 'dark' : 'light';
  root.dataset.theme = next;
  localStorage.setItem('fpkgz-theme', next);
  syncIcon();
});

document.getElementById('year').textContent = new Date().getFullYear();
