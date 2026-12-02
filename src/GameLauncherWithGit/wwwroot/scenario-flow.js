const readers = new WeakMap();
const diagrams = new WeakMap();

export function openReader(dialog, receiver) {
    dialog.addEventListener("cancel", event => {
        event.preventDefault();
        receiver.invokeMethodAsync("CloseAsync").catch(() => {});
    }, { once: true });
    dialog.showModal();
}

export function closeReader(dialog, scroller) {
    if (scroller) readers.get(scroller)?.disconnect();
    if (dialog?.open) dialog.close();
}

export function observeEnd(scroller, end, receiver) {
    if (!scroller || !end) return;
    readers.get(scroller)?.disconnect();
    const observer = new IntersectionObserver(entries => {
        if (!entries.some(entry => entry.isIntersecting)) return;
        observer.disconnect();
        receiver.invokeMethodAsync("ReadNextAsync").catch(() => {});
    }, { root: scroller, rootMargin: "0px 0px 160px" });
    readers.set(scroller, observer);
    observer.observe(end);
}

export function returnToText(anchor) {
    const button = document.getElementById(anchor);
    button?.scrollIntoView({ block: "nearest" });
    button?.focus({ preventScroll: true });
}

export function observeDiagram(root, receiver) {
    const controller = new AbortController();
    const options = { signal: controller.signal };
    diagrams.set(root, controller);
    let gesture, suppressClick = false;
    const nodeAt = target => target instanceof Element ? target.closest("button[data-flow-node-id]") : null;

    function draw(x, y) {
        const button = gesture.button;
        const svg = button.closest("svg");
        const line = svg.querySelector("[data-flow-drag-line]");
        const matrix = svg.getScreenCTM();
        if (!line || !matrix) return;
        const bounds = button.getBoundingClientRect();
        const point = (x, y) => new DOMPoint(x, y).matrixTransform(matrix.inverse());
        const from = point(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2);
        const to = point(x, y);
        for (const [name, value] of Object.entries({ x1: from.x, y1: from.y, x2: to.x, y2: to.y }))
            line.setAttribute(name, value);
        root.classList.add("flow-dragging");
        button.classList.add("flow-node-drag");
    }

    function finish(x, y, drop) {
        if (!gesture) return;
        const { button, active, timer } = gesture;
        gesture = null;
        clearTimeout(timer);
        root.classList.remove("flow-dragging");
        button.classList.remove("flow-node-drag");
        if (!active) return;
        suppressClick = true;
        if (!drop) return;
        const target = nodeAt(document.elementFromPoint(x, y));
        if (target && root.contains(target) && target !== button)
            receiver.invokeMethodAsync("ConnectNodesAsync", button.dataset.flowNodeId, target.dataset.flowNodeId).catch(() => {});
    }

    root.addEventListener("pointerdown", event => {
        if (event.pointerType === "touch" || event.button !== 0) return;
        suppressClick = false;
        if (!root.hasAttribute("data-flow-drag-enabled")) return;
        const button = nodeAt(event.target);
        if (button) gesture = { button, x: event.clientX, y: event.clientY, pointer: event.pointerId };
    }, options);
    window.addEventListener("pointermove", event => {
        if (!gesture || gesture.pointer !== event.pointerId) return;
        if (!gesture.active && Math.hypot(event.clientX - gesture.x, event.clientY - gesture.y) < 6) return;
        gesture.active = true;
        draw(event.clientX, event.clientY);
    }, options);
    window.addEventListener("pointerup", event => {
        if (gesture?.pointer === event.pointerId) finish(event.clientX, event.clientY, true);
    }, options);
    window.addEventListener("pointercancel", event => {
        if (gesture?.pointer === event.pointerId) finish(0, 0, false);
    }, options);

    root.addEventListener("touchstart", event => {
        if (event.touches.length !== 1) { finish(0, 0, false); return; }
        suppressClick = false;
        if (!root.hasAttribute("data-flow-drag-enabled")) return;
        const button = nodeAt(event.target);
        if (!button) return;
        const touch = event.touches[0];
        gesture = { button, x: touch.clientX, y: touch.clientY };
        gesture.timer = setTimeout(() => {
            gesture.active = true;
            draw(touch.clientX, touch.clientY);
        }, 440);
    }, { ...options, passive: true });
    root.addEventListener("touchmove", event => {
        if (!gesture || gesture.pointer !== undefined) return;
        const touch = event.touches[0];
        if (!gesture.active) {
            if (Math.hypot(touch.clientX - gesture.x, touch.clientY - gesture.y) > 10)
                finish(0, 0, false);
            return;
        }
        event.preventDefault();
        draw(touch.clientX, touch.clientY);
    }, { ...options, passive: false });
    root.addEventListener("touchend", event => {
        if (!gesture || gesture.pointer !== undefined) return;
        const touch = event.changedTouches[0];
        finish(touch.clientX, touch.clientY, true);
    }, options);
    root.addEventListener("touchcancel", () => finish(0, 0, false), options);
    root.addEventListener("contextmenu", event => {
        if (nodeAt(event.target)) event.preventDefault();
    }, options);
    root.addEventListener("click", event => {
        if (!suppressClick || event.detail === 0) return;
        suppressClick = false;
        event.preventDefault();
        event.stopImmediatePropagation();
    }, { ...options, capture: true });
    root.addEventListener("keydown", event => {
        if (event.key === " " && event.target.closest(".flow-edge-action")) event.preventDefault();
    }, options);
}

export function unobserveDiagram(root) {
    diagrams.get(root)?.abort();
    diagrams.delete(root);
}
