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

/** 区間所属の変更でページを再構成する前に、表示先頭の本文と相対位置を控える。 */
export function rangeReadingAnchor(element) {
    if (!canScroll(element)) return null;
    const top = element.getBoundingClientRect().top + element.clientTop;
    const row = Array.from(element.querySelectorAll("[data-range-reading-row]"))
        .find(item => item.getBoundingClientRect().bottom > top);
    if (!row) return null;
    return { itemId: row.dataset.rangeReadingRow, offset: row.getBoundingClientRect().top - top, scrollTop: element.scrollTop };
}

/** 同じ本文がページに残っていれば相対位置を、残っていなければ元のスクロール量を復元する。 */
export function restoreRangeReadingAnchor(element, anchor) {
    if (!canScroll(element)) return;
    const row = Array.from(element.querySelectorAll("[data-range-reading-row]"))
        .find(item => item.dataset.rangeReadingRow === anchor.itemId);
    element.scrollTop = row
        ? element.scrollTop + row.getBoundingClientRect().top - element.getBoundingClientRect().top - element.clientTop - anchor.offset
        : anchor.scrollTop;
}
