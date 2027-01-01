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
    },
    takeFiles(panel, listener) {
        const files = new Map();
        const running = new Map();
        let next = 0;
        const notify = (method, ...args) => {
            try {
                Promise.resolve(listener.invokeMethodAsync(method, ...args)).catch(() => { });
            } catch {
                // The listener is gone.
            }
        };
        const take = (picked, hasFolder) => {
            if (!picked.length && !hasFolder)
                return;
            const entries = [];
            for (const file of picked) {
                const key = ++next;
                files.set(key, file);
                entries.push({ key, name: file.name, size: file.size });
            }
            notify('OnPicked', entries, hasFolder);
        };
        const isFolder = item => {
            try {
                return item.webkitGetAsEntry?.()?.isDirectory === true;
            } catch {
                return false;
            }
        };
        const collect = dataTransfer => {
            const items = [...(dataTransfer.items ?? [])].filter(item => item.kind === 'file');
            if (!items.length || !items.some(item => typeof item.webkitGetAsEntry === 'function'))
                return { picked: [...dataTransfer.files], hasFolder: false };
            const picked = [];
            let hasFolder = false;
            for (const item of items) {
                if (isFolder(item)) {
                    hasFolder = true;
                    continue;
                }
                const file = item.getAsFile();
                if (file)
                    picked.push(file);
            }
            if (!picked.length && !hasFolder && dataTransfer.files?.length)
                picked.push(...dataTransfer.files);
            return { picked, hasFolder };
        };
        const active = () => panel.querySelector('input[type=file]') !== null;
        const hasFiles = event => event.dataTransfer?.types.includes('Files');
        const changed = event => {
            const input = event.target;
            if (!(input instanceof HTMLInputElement) || input.type !== 'file')
                return;
            const picked = [...input.files];
            input.value = '';
            take(picked, false);
        };
        const over = event => {
            if (!hasFiles(event) || !active())
                return;
            event.preventDefault();
            panel.classList.add('drop');
        };
        const left = event => {
            if (event.relatedTarget && panel.contains(event.relatedTarget))
                return;
            panel.classList.remove('drop');
        };
        const dropped = event => {
            if (!hasFiles(event))
                return;
            if (!active()) {
                panel.classList.remove('drop');
                return;
            }
            event.preventDefault();
            panel.classList.remove('drop');
            const { picked, hasFolder } = collect(event.dataTransfer);
            take(picked, hasFolder);
        };
        panel.addEventListener('change', changed);
        panel.addEventListener('dragover', over);
        panel.addEventListener('dragleave', left);
        panel.addEventListener('drop', dropped);
        const finish = (key, entry, status) => {
            if (running.get(key) !== entry)
                return;
            running.delete(key);
            entry.resolve(status);
        };
        const cancel = key => {
            const entry = running.get(key);
            if (!entry)
                return;
            entry.xhr.abort();
            finish(key, entry, 0);
        };
        const forget = key => {
            cancel(key);
            files.delete(key);
        };
        return {
            send(key, address) {
                const file = files.get(key);
                if (!file)
                    return Promise.resolve(0);
                return new Promise(resolve => {
                    const xhr = new XMLHttpRequest();
                    const entry = { xhr, resolve };
                    running.set(key, entry);
                    let percent = -1;
                    xhr.open('PUT', address);
                    xhr.setRequestHeader('X-Cloud-Agent', '1');
                    xhr.setRequestHeader('Content-Type', 'application/octet-stream');
                    const progress = value => {
                        const now = Math.max(0, Math.min(100, Math.floor(value)));
                        if (now === percent)
                            return;
                        percent = now;
                        notify('OnProgress', key, now);
                    };
                    xhr.upload.onprogress = event => {
                        if (event.lengthComputable && event.total)
                            progress(100 * event.loaded / event.total);
                    };
                    xhr.upload.onload = () => progress(100);
                    xhr.onload = () => finish(key, entry, xhr.status);
                    xhr.onerror = () => finish(key, entry, 0);
                    xhr.onabort = () => finish(key, entry, 0);
                    xhr.send(file);
                });
            },
            cancel,
            forget,
            stop() {
                panel.removeEventListener('change', changed);
                panel.removeEventListener('dragover', over);
                panel.removeEventListener('dragleave', left);
                panel.removeEventListener('drop', dropped);
                panel.classList.remove('drop');
                for (const key of running.keys())
                    cancel(key);
                files.clear();
            }
        };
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
