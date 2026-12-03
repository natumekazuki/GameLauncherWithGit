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
        if (step) step.firstElementChild.focus();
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

export function focusFirstOption(list) {
    list.querySelector('[role="option"]')?.focus();
}
