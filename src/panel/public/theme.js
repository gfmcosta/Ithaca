// Runs before the page is drawn, so the light mode does not flash dark. A file of its own because the CSP blocks inline scripts.
try { document.documentElement.dataset.theme = localStorage.getItem('theme') === 'light' ? 'light' : 'dark'; } catch { document.documentElement.dataset.theme = 'dark'; }
