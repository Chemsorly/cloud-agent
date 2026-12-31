// The view stays where somebody is reading, and follows new messages only when it is at the end.
export function follow(box, listener) {
    const content = box.firstElementChild;
    let atEnd = true, height = 0, isLoading = false, hasOlder = true;
    const toEnd = () => { box.scrollTop = box.scrollHeight; };

    // Older messages come before somebody reaches the top. What is on the screen stays there.
    const loadOlder = async () => {
        if (isLoading || !hasOlder || box.scrollTop > 800) return;
        isLoading = true;
        try {
            hasOlder = await listener.invokeMethodAsync('OnTop');
        } finally {
            requestAnimationFrame(() => { isLoading = false; loadOlder(); });
        }
    };
    const scrolled = () => {
        const now = box.scrollHeight - box.scrollTop - box.clientHeight < 60;
        if (now !== atEnd) {
            atEnd = now;
            listener.invokeMethodAsync('OnAtEnd', atEnd);
        }
        loadOlder();
    };
    const resized = new ResizeObserver(() => {
        const grown = box.scrollHeight - height;
        height = box.scrollHeight;
        if (atEnd) toEnd();
        else if (isLoading) box.scrollTop += grown;
    });

    box.addEventListener('scroll', scrolled, { passive: true });
    resized.observe(box);
    resized.observe(content);
    toEnd();
    loadOlder();
    return {
        toEnd,
        stop() {
            hasOlder = false;
            box.removeEventListener('scroll', scrolled);
            resized.disconnect();
        }
    };
}

document.addEventListener('click', async event => {
    const button = event.target.closest?.('[data-copy]');
    if (!button) return;
    try {
        await navigator.clipboard.writeText(button.parentElement.querySelector('code').textContent);
        button.textContent = 'Copied';
    } catch {
        button.textContent = 'Not allowed';
    }
    setTimeout(() => { button.textContent = 'Copy'; }, 1500);
});
