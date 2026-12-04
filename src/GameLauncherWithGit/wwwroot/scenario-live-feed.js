const canScroll = element => element?.isConnected && element.getClientRects().length > 0
    && !element.closest("[hidden], [data-play-recording-stale]")
    && getComputedStyle(element).visibility === "visible";

/** ダイアログの背後も含め、この更新を描画済みの一覧だけを末尾へスクロールする。 */
export function scrollLatest(element, revision) {
    if (!canScroll(element) || element.dataset.scenarioFeedRevision !== String(revision)) return false;
    scroll(element, true);
    return true;
}

/** 明示的な移動操作で、表示中の一覧のスクロール位置を変える。 */
export function scroll(element, end) {
    if (canScroll(element)) element.scrollTop = end ? element.scrollHeight : 0;
}

/** フローへ明示的に切り替える前に、現在のスクロール位置を記録する。 */
export function position(element) { return element?.scrollTop ?? 0; }

/** 現在のページを変えず、明示操作で指定したスクロール位置を復元する。 */
export function restore(element, top) {
    if (canScroll(element)) element.scrollTop = top;
}

const historyReaders = new WeakMap();

export function observeOlderText(element, receiver) {
    const events = new AbortController();
    historyReaders.set(element, events);
    let reading = false;
    element.addEventListener("scroll", async () => {
        if (reading || element.scrollTop > 120 || element.dataset.scenarioOlder !== "true" || !canScroll(element)) return;
        reading = true;
        try { await receiver.invokeMethodAsync("ReadOlderTextAsync"); }
        finally { reading = false; }
    }, { signal: events.signal, passive: true });
}

export function unobserveOlderText(element) {
    historyReaders.get(element)?.abort();
    historyReaders.delete(element);
}

/** 表示先頭の本文と相対位置を控える。 */
export function rangeReadingAnchor(element) {
    if (!canScroll(element)) return null;
    const top = element.getBoundingClientRect().top + element.clientTop;
    const row = Array.from(element.querySelectorAll("[data-scenario-range-row]"))
        .find(item => item.getBoundingClientRect().bottom > top);
    if (!row) return null;
    return { itemId: row.dataset.scenarioRangeRow, offset: row.getBoundingClientRect().top - top, scrollTop: element.scrollTop };
}

/** 同じ本文がページに残っていれば相対位置を、残っていなければ元のスクロール量を復元する。 */
export function restoreRangeReadingAnchor(element, anchor) {
    if (!canScroll(element)) return;
    const row = Array.from(element.querySelectorAll("[data-scenario-range-row]"))
        .find(item => item.dataset.scenarioRangeRow === anchor.itemId);
    element.scrollTop = row
        ? element.scrollTop + row.getBoundingClientRect().top - element.getBoundingClientRect().top - element.clientTop - anchor.offset
        : anchor.scrollTop;
}

const rangeEdgeListeners = new WeakMap();

export function watchRangeEdges(element, receiver) {
    const listeners = new AbortController();
    const options = { signal: listeners.signal };
    rangeEdgeListeners.set(element, listeners);
    let gesture;
    let suppressClick = false;

    function end() {
        gesture?.row?.removeAttribute("data-range-drop");
        gesture = undefined;
    }

    element.addEventListener("pointerdown", event => {
        suppressClick = false;
        const handle = event.target.closest("[data-scenario-range-edge]:not(:disabled)");
        if (!handle || event.button !== 0) return;
        gesture = { handle, pointer: event.pointerId, y: event.clientY };
        handle.setPointerCapture(event.pointerId);
    }, options);
    element.addEventListener("pointermove", event => {
        if (gesture?.pointer !== event.pointerId) return;
        if (!suppressClick && Math.abs(event.clientY - gesture.y) < 5) return;
        suppressClick = true;
        const row = document.elementFromPoint(event.clientX, event.clientY)?.closest("[data-scenario-range-row]");
        gesture.row?.removeAttribute("data-range-drop");
        gesture.row = row && element.contains(row) ? row : undefined;
        gesture.row?.setAttribute("data-range-drop", "");
    }, options);
    element.addEventListener("pointerup", event => {
        if (gesture?.pointer !== event.pointerId) return;
        const { handle, row } = gesture;
        if (suppressClick && row && element.contains(row))
            receiver.invokeMethodAsync("DropRangeEdge", handle.dataset.scenarioRangeId,
                row.dataset.scenarioRangeRow, handle.dataset.scenarioRangeEdge === "start");
        end();
    }, options);
    element.addEventListener("pointercancel", end, options);
    element.addEventListener("lostpointercapture", end, options);
    element.addEventListener("click", event => {
        if (!suppressClick || event.detail === 0) return;
        suppressClick = false;
        event.preventDefault();
        event.stopPropagation();
    }, { ...options, capture: true });
}

export function unwatchRangeEdges(element) {
    rangeEdgeListeners.get(element)?.abort();
    rangeEdgeListeners.delete(element);
}

export function focusRangeControl(element, rangeId, edge) {
    const control = edge
        ? element.querySelector(`[data-scenario-range-id="${rangeId}"][data-scenario-range-edge="${edge}"]`)
        : element.querySelector(`[data-scenario-range-edit="${rangeId}"]`);
    (control ?? element).focus({ preventScroll: true });
}
