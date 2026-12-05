// Paint the right theme before first render. Applying this from React instead would
// show a white flash on every load for anyone using night mode.
(function () {
  try {
    var stored = localStorage.getItem('frontly-theme')
    var mode = stored ? JSON.parse(stored).state.mode : 'system'
    var dark =
      mode === 'dark' ||
      (mode === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches)
    if (dark) {
      document.documentElement.classList.add('dark')
      document.querySelector('meta[name="theme-color"]').setAttribute('content', '#101b1f')
    }
  } catch (e) {
    /* Corrupt or blocked storage just means the default light theme. */
  }
})()
