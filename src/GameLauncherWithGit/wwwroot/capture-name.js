const namePickers = new Map();

export function watchNameField(input) {
    let composing = false;
    let pending = 0;
    input.addEventListener("compositionstart", () => {
        clearTimeout(pending);
        composing = true;
    });
    input.addEventListener("input", event => {
        // 変換途中の値が Blazor から入力欄に書き戻されないようにする。
        if (composing || event.isComposing) event.stopPropagation();
        else clearTimeout(pending);
    });
    input.addEventListener("keydown", event => {
        // 変換取消は IME に任せ、詳細を閉じる操作には渡さない。
        if (event.key === "Escape" && (composing || event.isComposing)) event.stopPropagation();
    });
    input.closest(".capture-name-field").addEventListener("keydown", event => {
        const option = event.target.closest('[role="option"]');
        if (!option || (event.key !== "ArrowDown" && event.key !== "ArrowUp")) return;
        const step = event.key === "ArrowDown" ? option.parentElement.nextElementSibling : option.parentElement.previousElementSibling;
        event.preventDefault();
        if (step) focusNameOption(step.firstElementChild);
        else if (event.key === "ArrowUp") input.focus({ preventScroll: true });
    });
    input.addEventListener("compositionend", () => {
        composing = false;
        // compositionend のあとに確定値の input を送らないブラウザーもある。
        pending = setTimeout(() => {
            if (input.isConnected) input.dispatchEvent(new Event("input", { bubbles: true }));
        }, 0);
    });
}

export function renderNamePicker(inputId, open, focusFirst) {
    if (!open) {
        namePickers.get(inputId)?.();
        namePickers.delete(inputId);
        return;
    }

    const input = document.getElementById(inputId);
    const list = document.getElementById(input.getAttribute("aria-controls"));
    if (!namePickers.has(inputId)) {
        const anchor = input.parentElement;
        const viewport = window.visualViewport;
        const reposition = () => {
            const rect = anchor.getBoundingClientRect();
            const top = viewport.offsetTop + 4;
            const bottom = viewport.offsetTop + viewport.height - 4;
            if (!anchor.checkVisibility() || rect.bottom <= top || rect.top >= bottom) {
                if (list.matches(":popover-open")) list.hidePopover();
                return;
            }

            const above = rect.top - top;
            const below = bottom - rect.bottom;
            const openAbove = above > below;
            const width = Math.min(rect.width, viewport.width - 8);
            list.style.width = `${width}px`;
            list.style.left = `${Math.max(viewport.offsetLeft + 4, Math.min(rect.left, viewport.offsetLeft + viewport.width - width - 4))}px`;
            list.style.top = `${openAbove ? rect.top : rect.bottom}px`;
            list.style.translate = openAbove ? "0 -100%" : "";
            list.style.maxHeight = `${Math.max(above, below)}px`;
            if (!list.matches(":popover-open")) list.showPopover();
        };
        const events = new AbortController();
        const options = { signal: events.signal };
        viewport.addEventListener("resize", reposition, options);
        viewport.addEventListener("scroll", reposition, options);
        document.addEventListener("scroll", event => {
            if (event.target !== list) reposition();
        }, { ...options, capture: true });
        anchor.closest("details")?.addEventListener("toggle", reposition, options);
        const size = new ResizeObserver(reposition);
        size.observe(anchor);
        namePickers.set(inputId, () => {
            events.abort();
            size.disconnect();
            if (list.matches(":popover-open")) list.hidePopover();
        });
        reposition();
    }
    if (focusFirst && list.matches(":popover-open")) focusNameOption(list.querySelector('[role="option"]'));
}

function focusNameOption(option) {
    option.focus({ preventScroll: true });
    const list = option.closest("ul");
    const { top, bottom } = option.getBoundingClientRect();
    const listTop = list.getBoundingClientRect().top + list.clientTop;
    const listBottom = listTop + list.clientHeight;
    if (top < listTop) list.scrollTop += top - listTop;
    else if (bottom > listBottom) list.scrollTop += bottom - listBottom;
}
