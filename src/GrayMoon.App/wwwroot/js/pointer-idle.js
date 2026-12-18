// Puts "pointer-idle" on <html> while the mouse is still, so a stylesheet can fade what only a moving
// pointer needs (the Settings page scrollbar). Scrolling and keys count too: keyboard scrolling and a
// dragged scrollbar thumb send no mousemove.
(function () {
    const IDLE_MS = 1500;
    let timer;

    function wake() {
        document.documentElement.classList.remove('pointer-idle');
        clearTimeout(timer);
        timer = setTimeout(() => document.documentElement.classList.add('pointer-idle'), IDLE_MS);
    }

    ['mousemove', 'mousedown', 'wheel', 'keydown', 'touchstart', 'scroll'].forEach((name) =>
        document.addEventListener(name, wake, { capture: true, passive: true }));
    wake();
})();
