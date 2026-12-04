// Theme toggle and copy button shared by every page. Content is static HTML per language.
(function () {
    try {
        var saved = localStorage.getItem('theme');
        if (saved) document.documentElement.setAttribute('data-theme', saved);
    } catch (e) {}
})();

function toggleTheme() {
    var root = document.documentElement;
    var next = root.getAttribute('data-theme') === 'light' ? 'dark' : 'light';
    root.setAttribute('data-theme', next);
    try { localStorage.setItem('theme', next); } catch (e) {}
}

function copyCode(id, btn) {
    var code = document.getElementById(id).innerText;
    navigator.clipboard.writeText(code).then(function () {
        var original = btn.textContent;
        btn.textContent = btn.getAttribute('data-copied') || 'Copied!';
        setTimeout(function () { btn.textContent = original; }, 2000);
    });
}
