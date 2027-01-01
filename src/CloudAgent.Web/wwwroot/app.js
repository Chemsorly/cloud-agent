// The few things only JavaScript can do.

// The chosen theme is set before anything is drawn, so the other one doesn't flash.
try {
    const theme = localStorage.getItem('theme');
    if (theme === 'light' || theme === 'dark')
        document.documentElement.dataset.theme = theme;
} catch {
    // Not allowed, so the device decides.
}

window.cloudAgent = {
    showDialog(dialog) {
        dialog.showModal();
    },
    save(name, text) {
        const link = document.createElement('a');
        link.href = URL.createObjectURL(new Blob([text], { type: 'text/markdown' }));
        link.download = name;
        link.click();
        URL.revokeObjectURL(link.href);
    },
    onAwake(listener) {
        document.addEventListener('visibilitychange', () => listener.invokeMethodAsync(document.hidden ? 'OnHidden' : 'OnAwake'));
        window.addEventListener('online', () => { if (!document.hidden) listener.invokeMethodAsync('OnAwake'); });
        return !document.hidden;
    },
    isDark() {
        const theme = document.documentElement.dataset.theme;
        return theme ? theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
    },
    setTheme(theme) {
        document.documentElement.dataset.theme = theme;
        try {
            localStorage.setItem('theme', theme);
        } catch {
            // Not allowed, so only until the page is loaded again.
        }
    },
    onScheme(listener) {
        const device = matchMedia('(prefers-color-scheme: dark)');
        const changed = () => listener.invokeMethodAsync('OnScheme');
        device.addEventListener('change', changed);
        return { stop: () => device.removeEventListener('change', changed) };
    },
    forgetTexts() {
        for (const key of Object.keys(localStorage))
            if (key !== 'theme')
                localStorage.removeItem(key);
    }
};

// During an update two versions of the API run side by side, and a file can be asked from the one that doesn't have it. The page
// then loads once more. Only once, so a real mistake doesn't end in a loop.
window.addEventListener('error', event => {
    if (event.target instanceof HTMLScriptElement || event.target instanceof HTMLLinkElement)
        window.cloudAgent.loadAgain();
}, true);
window.cloudAgent.loadAgain = () => {
    if (sessionStorage.getItem('loadedAgain'))
        return;
    sessionStorage.setItem('loadedAgain', 'yes');
    location.reload();
};
window.addEventListener('DOMContentLoaded', () =>
    Blazor.start().then(() => sessionStorage.removeItem('loadedAgain'), window.cloudAgent.loadAgain));
