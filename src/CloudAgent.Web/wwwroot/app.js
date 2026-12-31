// The few things only JavaScript can do.
window.cloudAgent = {
    // Says no when no call has worked since the last time, so a browser that refuses the cookie doesn't go round in circles.
    signIn(address) {
        if (sessionStorage.getItem('signingIn'))
            return false;
        sessionStorage.setItem('signingIn', 'yes');
        location.assign(address);
        return true;
    },
    signedIn() {
        sessionStorage.removeItem('signingIn');
        return true;
    },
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
