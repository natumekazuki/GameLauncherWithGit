const reconnectPanel = document.getElementById("components-reconnect-modal");
const reconnectStatus = document.getElementById("play-web-reconnect-status");
const reconnectError = reconnectPanel.querySelector(".play-web-reconnect-error");
let wasDisconnected = false;

// Blazor changes the panel's classes; keep the live region outside the hidden panel.
new MutationObserver(() => {
    const classes = reconnectPanel.classList;
    const reconnecting = classes.contains("components-reconnect-show");
    const failed = classes.contains("components-reconnect-failed") || classes.contains("components-reconnect-rejected");
    const disconnected = reconnecting || failed;
    if (disconnected && !wasDisconnected) {
        // The keyed workspace is replaced only after the panel has refreshed its connection version.
        const workspace = document.querySelector("#play-recording-content [data-play-recording-workspace]");
        if (workspace) {
            workspace.setAttribute("data-play-recording-stale", "");
            for (const detail of workspace.querySelectorAll("[popover]")) {
                if (typeof detail.hidePopover === "function" && detail.matches(":popover-open")) detail.hidePopover();
            }
        }
    }
    wasDisconnected = disconnected;
    if (!failed) reconnectError.open = false;
    const message = reconnecting
        ? reconnectPanel.querySelector(".play-web-reconnecting").textContent
        : failed ? reconnectError.dataset.statusMessage : "";
    if (reconnectStatus.textContent !== message) {
        reconnectStatus.textContent = message;
    }
}).observe(reconnectPanel, { attributes: true, attributeFilter: ["class"] });

window.playRecordingText = {
    copy(text) {
        return navigator.clipboard.writeText(text);
    },
    /** 記録対象の状態とは独立して、狭幅レイアウトを監視する。 */
    watchCompact(panel) {
        const media = matchMedia("(width < 48rem)");
        const changed = event => panel.invokeMethodAsync("SetCompactLayout", event.matches).catch(() => {});
        media.addEventListener("change", changed);
        let stopFeed = () => {};
        return {
            matches: () => media.matches,
            watchFeed(feed) {
                stopFeed();
                const atEnd = () => feed.scrollHeight - feed.clientHeight - feed.scrollTop <= 2;
                let height = feed.clientHeight;
                let keepEnd = atEnd();
                const scrolled = () => {
                    if (feed.clientHeight === height && getComputedStyle(feed).visibility === "visible") keepEnd = atEnd();
                };
                const resize = new ResizeObserver(() => {
                    if (height === feed.clientHeight || getComputedStyle(feed).visibility !== "visible") return;
                    // ブラウザーのバーなどで表示領域が変わったときは、もともと末尾を表示していた場合だけ末尾を維持し、手動で選んだ閲覧位置は動かさない。
                    if (media.matches && keepEnd) feed.scrollTop = feed.scrollHeight;
                    height = feed.clientHeight;
                    keepEnd = atEnd();
                });
                feed.addEventListener("scroll", scrolled);
                resize.observe(feed);
                stopFeed = () => { resize.disconnect(); feed.removeEventListener("scroll", scrolled); };
            },
            stop() {
                stopFeed();
                media.removeEventListener("change", changed);
            }
        };
    },
    /** 操作が受理された後に、本文の補助操作を閉じる。 */
    closeTextTools() {
        const tools = document.querySelector("#play-text-tools:popover-open");
        tools?.hidePopover();
    }
};

Blazor.start({
    circuit: {
        // WebSocket is the only transport that sends Origin on every browser connection.
        configureSignalR: builder => builder.withUrl("/_blazor", { transport: 1 })
    }
});
