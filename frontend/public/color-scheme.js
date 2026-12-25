// 儲存空間被停用時沿用系統配色。
try {
  document.querySelector('meta[name="color-scheme"]').content = localStorage.getItem('color-scheme') ?? 'light dark'
} catch {}
