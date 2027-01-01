// Applies the theme chosen in the console before the first paint, so a dark choice does not flash light.
// A classic script in <head>: the modules load after the page is parsed.
(function () {
  try {
    var theme = localStorage.getItem('switchboard.theme');
    if (theme === 'light' || theme === 'dark') document.documentElement.dataset.theme = theme;
  } catch (e) { /* storage blocked: follow the system */ }
})();
