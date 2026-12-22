// Minimal JS interop for HisobNavo. No third-party scripts.
window.hn = {
  get: (key) => localStorage.getItem(key),
  set: (key, value) => localStorage.setItem(key, value),
  remove: (key) => localStorage.removeItem(key),
  isOnline: () => navigator.onLine,
  watchOnline: (dotnetRef) => {
    const notify = () => dotnetRef.invokeMethodAsync('OnOnlineChanged', navigator.onLine);
    window.addEventListener('online', notify);
    window.addEventListener('offline', notify);
  },
  download: (fileName, contentType, base64) => {
    const bytes = Uint8Array.from(atob(base64), c => c.charCodeAt(0));
    const url = URL.createObjectURL(new Blob([bytes], { type: contentType }));
    const a = document.createElement('a');
    a.href = url; a.download = fileName; document.body.appendChild(a); a.click(); a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  },
  print: () => window.print(),
  setLang: (lang) => { document.documentElement.lang = lang; },
};

// Registered here rather than in an inline <script> so the Content-Security-Policy needs no extra hash.
if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register('service-worker.js', { updateViaCache: 'none' });
}
