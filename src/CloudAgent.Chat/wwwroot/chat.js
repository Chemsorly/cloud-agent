// The view stays where somebody is reading, and follows new messages only when it is at the end.
export function follow(box, listener) {
    const content = box.firstElementChild;
    let atEnd = true, height = 0, space = 0, isLoading = false, hasOlder = true;
    const toEnd = () => { box.scrollTop = box.scrollHeight; };

    // Older messages come before somebody reaches the top. What is on the screen stays there.
    const loadOlder = () => {
        if (isLoading || !hasOlder || box.scrollTop > 800) return;
        isLoading = true;
        const loaded = isMore => {
            hasOlder = isMore;
            requestAnimationFrame(() => { isLoading = false; loadOlder(); });
        };
        // It fails when the page was left meanwhile. Trying again would then never end.
        listener.invokeMethodAsync('OnTop').then(loaded, () => loaded(false));
    };
    const fit = () => {
        const grown = box.scrollHeight - height;
        [height, space] = [box.scrollHeight, box.clientHeight];
        if (atEnd) toEnd();
        else if (isLoading) box.scrollTop += grown;
    };
    const scrolled = () => {
        // The end has moved away, nobody has scrolled: the browser tells about the scrolling before it tells about the new size.
        if (atEnd && (box.scrollHeight !== height || box.clientHeight !== space)) return fit();
        const now = box.scrollHeight - box.scrollTop - box.clientHeight < 60;
        if (now !== atEnd) {
            atEnd = now;
            listener.invokeMethodAsync('OnAtEnd', atEnd);
        }
        loadOlder();
    };
    const resized = new ResizeObserver(fit);

    box.addEventListener('scroll', scrolled, { passive: true });
    resized.observe(box);
    resized.observe(content);
    const line = box.querySelector('.since');
    if (line) {
        atEnd = false;
        box.scrollTop = line.offsetTop - 90;
        scrolled();
    } else {
        toEnd();
    }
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

// Files come by the button, by pasting them, and by dropping them anywhere on the page. They don't go through .NET: that would hold
// all of a file in memory more than once.
export function attach(form, listener) {
    const input = form.querySelector('input[type=file]');
    const take = async files => {
        const uploads = [];
        for (const file of [...files])
            uploads.push([file, await listener.invokeMethodAsync('OnFile', file.name, file.type, file.size)]);
        for (const [file, address] of uploads) {
            if (!address) continue;
            let status = 0;
            try {
                const type = file.type || 'application/octet-stream';
                status = (await fetch(address, { method: 'PUT', body: file, headers: { 'X-Cloud-Agent': '1', 'Content-Type': type } })).status;
            } catch {
                // No connection.
            }
            await listener.invokeMethodAsync('OnStored', address, status);
        }
    };
    const hasFiles = event => event.dataTransfer?.types.includes('Files');
    const picked = () => { take(input.files); input.value = ''; };
    const pasted = event => {
        // Office programs add a picture of the text.
        if (!event.clipboardData.files.length || event.clipboardData.types.includes('text/plain')) return;
        event.preventDefault();
        take(event.clipboardData.files);
    };
    // Without this, the browser would leave the page and open the file.
    const over = event => {
        if (event.defaultPrevented) {
            form.classList.remove('drop');
            return;
        }
        if (!hasFiles(event)) return;
        event.preventDefault();
        form.classList.add('drop');
    };
    const left = event => { if (!event.relatedTarget) form.classList.remove('drop'); };
    const dropped = event => {
        if (event.defaultPrevented) {
            form.classList.remove('drop');
            return;
        }
        if (!hasFiles(event)) return;
        event.preventDefault();
        form.classList.remove('drop');
        take(event.dataTransfer.files);
    };
    input.addEventListener('change', picked);
    form.addEventListener('paste', pasted);
    document.addEventListener('dragover', over);
    document.addEventListener('dragleave', left);
    document.addEventListener('drop', dropped);
    // Somebody was faster than this script.
    if (input.files.length) picked();
    return {
        stop() {
            document.removeEventListener('dragover', over);
            document.removeEventListener('dragleave', left);
            document.removeEventListener('drop', dropped);
        }
    };
}

// Enter sends, except on a phone: its keyboard has no other way to begin a new line.
document.addEventListener('keydown', event => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing && event.target.matches?.('[data-send]')
        && matchMedia('(pointer: fine)').matches) {
        event.preventDefault();
        event.target.form.requestSubmit();
    }
});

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
